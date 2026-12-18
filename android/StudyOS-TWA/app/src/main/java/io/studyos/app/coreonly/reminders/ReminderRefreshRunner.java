// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.content.Context;
import android.os.Handler;
import android.os.Looper;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

import javax.net.ssl.HttpsURLConnection;

import io.studyos.app.reminders.sync.ReminderSyncEngine;

/**
 * One background refresh attempt, executed off the main thread by
 * {@link ReminderRefreshJobService}.
 *
 * <p>Network policy: only the fixed HTTPS snapshot endpoint; default platform TLS verification
 * (no custom trust manager/hostname verifier); no redirects; only the device credential header -
 * never the WebView session token. The response body is capped and handed to the single D4
 * engine installed by {@link ReminderIntegration}; it is never logged, persisted or returned.
 *
 * @return true when JobScheduler should retry later (network error / timeout / 408 / 429 / 5xx).
 */
public final class ReminderRefreshRunner {
    private ReminderRefreshRunner() {}

    private interface MainTask<T> {
        T run();
    }

    private static final class MainResult<T> {
        final boolean ran;
        final T value;

        MainResult(boolean ran, T value) {
            this.ran = ran;
            this.value = value;
        }
    }

    /**
     * Runs the D4/D3 mutation on the main thread and waits for it. All other D4/D3 entry points
     * (page bridge, alarm dispatch, restore, foreground) execute on the main thread; keeping the
     * background refresh on that same thread avoids an ABBA lock inversion between the D4 engine
     * monitor and ReminderRuntime's lock. The network itself always stays on the worker thread.
     */
    private static <T> MainResult<T> callOnMain(final MainTask<T> task) {
        if (Looper.myLooper() == Looper.getMainLooper()) {
            try {
                return new MainResult<>(true, task.run());
            } catch (RuntimeException e) {
                return new MainResult<>(false, null);
            }
        }
        final Object[] value = new Object[1];
        final boolean[] ran = new boolean[1];
        final CountDownLatch latch = new CountDownLatch(1);
        Handler handler = new Handler(Looper.getMainLooper());
        boolean posted = handler.post(new Runnable() {
            @Override
            public void run() {
                try {
                    value[0] = task.run();
                    ran[0] = true;
                } catch (RuntimeException ignored) {
                    ran[0] = false;
                } finally {
                    latch.countDown();
                }
            }
        });
        if (!posted) return new MainResult<>(false, null);
        try {
            if (!latch.await(30, TimeUnit.SECONDS)) return new MainResult<>(false, null);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            return new MainResult<>(false, null);
        }
        @SuppressWarnings("unchecked")
        T result = ran[0] ? (T) value[0] : null;
        return new MainResult<>(ran[0], result);
    }

    private static final class ResponseTooLargeException extends IOException {
        ResponseTooLargeException() {
            super("response_too_large");
        }
    }

    public static boolean run(Context context, long now) {
        if (context == null) return false;
        Context app = context.getApplicationContext();
        if (app == null) app = context;
        ReminderIntegration.install(app);
        if (ReminderBackgroundPreference.isDisabledByUser(app)) {
            // The user revoked this device's background authorization in the settings component.
            // A stale system wake-up must never fetch again or report a success.
            ReminderRefreshScheduler.cancel(app);
            ReminderBackgroundStatus.recordAttempt(app, now, 0, "disabled_by_user", null,
                    false, false, 0L);
            return false;
        }
        ReminderDeviceCredentialStore credentials = ReminderIntegration.credentials();
        if (credentials == null) {
            ReminderBackgroundStatus.recordAttempt(app, now, 0, "unavailable", "unavailable",
                    false, false, 0L);
            return false;
        }

        String token = credentials.getToken();
        if (token == null) {
            // No credential: no network request and never a reported success.
            ReminderBackgroundStatus.recordAttempt(app, now, 0, "no_credential", null,
                    false, false, 0L);
            return false;
        }
        long localExpiry = credentials.getExpiresAtEpochMs();
        ReminderBackgroundStatus.recordCredential(app, true, localExpiry);

        HttpURLConnection connection = null;
        try {
            URL url = new URL(ReminderRefreshPolicy.snapshotUrl());
            connection = (HttpURLConnection) url.openConnection();
            if (!(connection instanceof HttpsURLConnection)) {
                ReminderBackgroundStatus.recordAttempt(app, now, 0, "https_required",
                        "https_required", false, true, localExpiry);
                return false;
            }
            connection.setInstanceFollowRedirects(false);
            connection.setUseCaches(false);
            connection.setConnectTimeout(ReminderRefreshPolicy.CONNECT_TIMEOUT_MS);
            connection.setReadTimeout(ReminderRefreshPolicy.READ_TIMEOUT_MS);
            connection.setRequestMethod("GET");
            connection.setRequestProperty(ReminderRefreshPolicy.DEVICE_TOKEN_HEADER, token);
            connection.setRequestProperty("Accept", "application/json");
            connection.setRequestProperty("Cache-Control", "no-store");

            int status = connection.getResponseCode();
            ReminderRefreshPolicy.HttpAction action =
                    ReminderRefreshPolicy.classifyHttpStatus(status);

            if (action == ReminderRefreshPolicy.HttpAction.AUTH_REJECTED) {
                MainResult<Boolean> handled = callOnMain(new MainTask<Boolean>() {
                    @Override
                    public Boolean run() {
                        return ReminderIntegration.handleBackgroundAuthRejected(token, now);
                    }
                });
                if (!handled.ran) {
                    ReminderBackgroundStatus.recordAttempt(app, now, 401, "internal_error",
                            "main_thread_unavailable", false, credentials.hasCredential(),
                            credentials.hasCredential() ? credentials.getExpiresAtEpochMs() : 0L);
                    return true;
                }
                boolean cleared = Boolean.TRUE.equals(handled.value);
                if (cleared) {
                    ReminderBackgroundStatus.recordAttempt(app, now, 401, "auth_rejected",
                            "auth_rejected", false, false, 0L);
                } else {
                    // Logout/login replaced the credential while the request was in flight. Never
                    // clear the newer credential because an old token got 401.
                    boolean present = credentials.hasCredential();
                    long expiry = present ? credentials.getExpiresAtEpochMs() : 0L;
                    ReminderBackgroundStatus.recordAttempt(app, now, 401, "credential_changed",
                            "credential_changed", false, present, expiry);
                }
                return false;
            }

            if (action == ReminderRefreshPolicy.HttpAction.RETRY_LATER) {
                String outcome = "http_" + status;
                ReminderBackgroundStatus.recordAttempt(app, now, status, outcome, outcome,
                        false, true, localExpiry);
                return true;
            }

            if (action == ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY) {
                // Redirects (disabled), 4xx other than 401/408/429: keep plan and token.
                String outcome = "http_" + status;
                ReminderBackgroundStatus.recordAttempt(app, now, status, outcome, outcome,
                        false, true, localExpiry);
                return false;
            }

            // 200: local-only validation of the sliding credential expiry header.
            long refreshedExpiry = ReminderRefreshPolicy.parseExpiryHeader(
                    connection.getHeaderField(ReminderRefreshPolicy.CREDENTIAL_EXPIRES_HEADER));
            String body;
            try {
                body = readBody(connection);
            } catch (ResponseTooLargeException e) {
                boolean present = credentials.hasCredential();
                ReminderBackgroundStatus.recordAttempt(app, now, 200, "response_too_large",
                        "response_too_large", false, present,
                        present ? credentials.getExpiresAtEpochMs() : 0L);
                return false;
            }

            final String snapshotBody = body;
            MainResult<ReminderSyncEngine.SyncResult> handled = callOnMain(
                    new MainTask<ReminderSyncEngine.SyncResult>() {
                        @Override
                        public ReminderSyncEngine.SyncResult run() {
                            return ReminderIntegration.acceptBackgroundSnapshot(
                                    snapshotBody, now, token, refreshedExpiry);
                        }
                    });
            if (!handled.ran) {
                boolean present = credentials.hasCredential();
                ReminderBackgroundStatus.recordAttempt(app, now, 200, "internal_error",
                        "main_thread_unavailable", false, present,
                        present ? credentials.getExpiresAtEpochMs() : 0L);
                return true;
            }
            ReminderSyncEngine.SyncResult result = handled.value;
            if (result == null) {
                // The credential was cleared/replaced while the response was in flight; the stale
                // snapshot must not resurrect a plan that logout just cleared.
                boolean present = credentials.hasCredential();
                ReminderBackgroundStatus.recordAttempt(app, now, 200, "credential_changed",
                        "credential_changed", false, present,
                        present ? credentials.getExpiresAtEpochMs() : 0L);
                return false;
            }
            boolean present = credentials.hasCredential();
            long expiry = present ? credentials.getExpiresAtEpochMs() : 0L;
            if (ReminderRefreshPolicy.decideAfterSnapshot(result.accepted)
                    == ReminderRefreshPolicy.SnapshotAction.APPLY_AND_RECORD_SUCCESS) {
                ReminderBackgroundStatus.recordAttempt(app, now, 200, result.outcome,
                        result.reason, true, present, expiry);
            } else {
                // Malformed/stale/conflicting snapshot: D4 kept the last good plan; no success, no
                // immediate retry. The next period or the next app foreground can recover.
                String failure = result.reason != null ? result.reason : result.outcome;
                ReminderBackgroundStatus.recordAttempt(app, now, 200, result.outcome,
                        failure, false, present, expiry);
            }
            return false;
        } catch (SocketTimeoutException e) {
            boolean present = credentials.hasCredential();
            ReminderBackgroundStatus.recordAttempt(app, now, 0, "timeout", "timeout",
                    false, present, present ? credentials.getExpiresAtEpochMs() : 0L);
            return true;
        } catch (IOException e) {
            boolean present = credentials.hasCredential();
            ReminderBackgroundStatus.recordAttempt(app, now, 0, "network_error", "network_error",
                    false, present, present ? credentials.getExpiresAtEpochMs() : 0L);
            return true;
        } catch (RuntimeException e) {
            boolean present = credentials.hasCredential();
            ReminderBackgroundStatus.recordAttempt(app, now, 0, "internal_error", "internal_error",
                    false, present, present ? credentials.getExpiresAtEpochMs() : 0L);
            return true;
        } finally {
            if (connection != null) {
                try {
                    connection.disconnect();
                } catch (RuntimeException ignored) {
                    // Nothing to do.
                }
            }
        }
    }

    private static String readBody(HttpURLConnection connection) throws IOException {
        String declared = connection.getHeaderField("Content-Length");
        if (declared != null) {
            try {
                if (Long.parseLong(declared.trim())
                        > ReminderRefreshPolicy.MAX_RESPONSE_BYTES) {
                    throw new ResponseTooLargeException();
                }
            } catch (NumberFormatException ignored) {
                // Fall through to the hard byte cap enforced while reading.
            }
        }
        InputStream in = connection.getInputStream();
        try {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = in.read(buffer)) > 0) {
                if (out.size() + read > ReminderRefreshPolicy.MAX_RESPONSE_BYTES) {
                    throw new ResponseTooLargeException();
                }
                out.write(buffer, 0, read);
            }
            return new String(out.toByteArray(), StandardCharsets.UTF_8);
        } finally {
            try {
                in.close();
            } catch (IOException ignored) {
                // Closing the body stream is best effort.
            }
        }
    }
}
