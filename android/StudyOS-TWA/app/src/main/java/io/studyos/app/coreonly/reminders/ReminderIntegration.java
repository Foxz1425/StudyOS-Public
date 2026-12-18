// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.content.ActivityNotFoundException;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.webkit.WebView;

import androidx.annotation.Nullable;
import androidx.annotation.VisibleForTesting;

import org.json.JSONObject;

import java.io.File;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.LinkedHashMap;
import java.util.Map;

import javax.net.ssl.HttpsURLConnection;

import io.studyos.app.bells.ReminderApplyResult;
import io.studyos.app.bells.ReminderChannels;
import io.studyos.app.bells.ReminderModes;
import io.studyos.app.bells.ReminderPlan;
import io.studyos.app.bells.ReminderRuntime;
import io.studyos.app.bells.ReminderTestScheduler;
import io.studyos.app.bells.ReminderType;
import io.studyos.app.StudyServerConfig;
import io.studyos.app.reminders.sync.MiniJson;
import io.studyos.app.reminders.sync.ReminderStore;
import io.studyos.app.reminders.sync.ReminderSyncEngine;
import io.studyos.app.reminders.sync.ReminderSyncState;
import io.studyos.app.reminders.sync.ReminderWebBridge;

/**
 * D6/D7 composition root for the native core-only reminder loop:
 * D4 store/engine + D3 alarms/notifications + the origin-restricted WebView bridge + the
 * independent, revocable device credential used by the periodic background refresh.
 *
 * <p>It is installed from {@link io.studyos.app.StudyOSApplication} before any receiver
 * or Activity, so alarm delivery, boot restore and the JobService read the persisted D4 state even
 * when the WebView is not running. No WebView session token is read: the page registers a separate
 * minimal-scope device token through the trusted bridge, and native code only ever stores it
 * encrypted (see {@link ReminderDeviceCredentialStore}). No page text or token is logged.
 */
public final class ReminderIntegration {
    private static final Object LOCK = new Object();
    /** Serialises accept-snapshot/replay/clear sequences across the page and background threads. */
    private static final Object SYNC_LOCK = new Object();

    /**
     * Native shell callbacks for the new bridge messages. Implementations must be short and must
     * marshal any UI work themselves if they are not already on the main thread; the integration
     * dispatches these on the main/UI thread.
     */
    public interface ShellListener {
        void onOpenNative(String target);

        void onMotionActiveChanged(boolean active);
    }

    @Nullable
    private static Context appContext;
    @Nullable
    private static ReminderSyncEngine engine;
    @Nullable
    private static D3ReminderRegistrationPort port;
    @Nullable
    private static ReminderDeviceCredentialStore credentialStore;
    @Nullable
    private static ReminderWebBridge bridge;
    @Nullable
    private static ShellListener shellListener;

    private ReminderIntegration() {}

    public static void install(Context context) {
        synchronized (LOCK) {
            Context app = context.getApplicationContext();
            if (app == null) app = context;
            if (appContext == app && engine != null) return;

            appContext = app;
            engine = null;
            port = null;
            credentialStore = null;
            bridge = null;

            final ReminderSyncEngine[] holder = new ReminderSyncEngine[1];
            D3ReminderRegistrationPort registrationPort = new D3ReminderRegistrationPort(
                    app, new D3ReminderRegistrationPort.StateSource() {
                        @Override
                        public ReminderSyncState snapshotState() {
                            return holder[0].snapshotState();
                        }
                    });
            ReminderSyncEngine syncEngine = new ReminderSyncEngine(
                    new ReminderStore(new File(app.getFilesDir(), "reminder-sync")),
                    registrationPort,
                    System::currentTimeMillis);
            holder[0] = syncEngine;
            port = registrationPort;
            engine = syncEngine;
            credentialStore = new ReminderDeviceCredentialStore(app);

            ReminderRuntime.install(
                    app,
                    new io.studyos.app.bells.PlanTruthProvider() {
                        @Override
                        public ReminderPlan currentPlan() {
                            ReminderSyncEngine current = engine;
                            return current == null
                                    ? null
                                    : ReminderPlanMapper.toD3Plan(current.snapshotState());
                        }
                    },
                    new io.studyos.app.bells.ReminderRestoreDelegate() {
                        @Override
                        public void restoreReminders(Context restoreContext, String reason) {
                            restore(restoreContext, reason);
                        }
                    });
        }
    }

    /** The single credential store owned by this composition root. */
    @Nullable
    static ReminderDeviceCredentialStore credentials() {
        synchronized (LOCK) {
            return credentialStore;
        }
    }

    /** The single D4 engine owned by this composition root (JobService reuses it). */
    @Nullable
    static ReminderSyncEngine currentEngine() {
        synchronized (LOCK) {
            return engine;
        }
    }

    /**
     * Registers the Activity's shell listener. Only one listener is kept; the UI must call
     * {@link #clearShellListener(ShellListener)} with the same instance when it goes away.
     */
    public static void setShellListener(@Nullable ShellListener listener) {
        synchronized (LOCK) {
            shellListener = listener;
        }
    }

    /**
     * Clears the listener only when it is still the current one, so a destroyed old Activity can
     * never detach a newer Activity's listener after a configuration change or recreation.
     */
    public static void clearShellListener(@Nullable ShellListener listener) {
        synchronized (LOCK) {
            if (shellListener == listener) shellListener = null;
        }
    }

    @VisibleForTesting
    @Nullable
    static ShellListener shellListenerForTests() {
        synchronized (LOCK) {
            return shellListener;
        }
    }

    /**
     * The same safe status object returned to the trusted page for {@code status-requested}:
     * {@code native}, {@code sync}, {@code background}, {@code audibility} and {@code test}.
     * It contains only non-secret metadata/timestamps/outcome codes (never a token or snapshot).
     * The periodic job is not triggered from here; callers may invoke it on any thread.
     */
    public static Map<String, Object> shellStatus(@Nullable Context context, long nowMillis) {
        Map<String, Object> empty = new LinkedHashMap<>();
        if (context == null) return empty;
        install(context);
        Context app;
        ReminderSyncEngine runner;
        ReminderDeviceCredentialStore creds;
        synchronized (LOCK) {
            app = appContext;
            runner = engine;
            creds = credentialStore;
        }
        if (app == null || runner == null || creds == null) return empty;
        return buildStatus(app, runner, creds, nowMillis);
    }

    /**
     * Attaches the bridge to the existing WebView. A null return means the installed WebView
     * does not support WebMessageListener; there is deliberately no broad JS-interface fallback.
     */
    @Nullable
    public static ReminderWebBridge attachToWebView(WebView webView) {
        if (webView == null) return null;
        install(webView.getContext());
        synchronized (LOCK) {
            if (appContext == null || engine == null) return null;
            ReminderWebBridge attached = ReminderWebBridge.attach(webView, new ReminderWebBridge.Host() {
                @Override
                public String onSnapshot(String snapshotJson, long receivedAtMillis) {
                    ReminderSyncEngine.SyncResult result =
                            acceptSnapshotInternal(snapshotJson, receivedAtMillis);
                    return result == null ? "unavailable" : result.outcome;
                }

                @Override
                public void onSessionEnded(long receivedAtMillis) {
                    synchronized (SYNC_LOCK) {
                        ReminderSyncEngine runner;
                        Context context;
                        ReminderDeviceCredentialStore creds;
                        synchronized (LOCK) {
                            runner = engine;
                            context = appContext;
                            creds = credentialStore;
                        }
                        if (runner != null) runner.clearAccount(receivedAtMillis);
                        // Also clear any orphaned pending alarms if D4's state file had been lost.
                        if (context != null) ReminderRuntime.cancelAll(context);
                        if (context != null) {
                            ReminderBackgroundPreference.setDisabledByUser(context, false);
                        }
                        forgetDeviceCredentialLocked(context, creds, true);
                        if (context != null) ClassroomLiveActivity.refresh(context);
                    }
                }

                @Override
                public void onSyncFailed(String reason, long receivedAtMillis) {
                    ReminderSyncEngine runner;
                    synchronized (LOCK) {
                        runner = engine;
                    }
                    if (runner != null) runner.recordSyncFailure(receivedAtMillis, reason);
                }

                @Override
                public ReminderWebBridge.DeviceKeyInfo onDeviceKeyRequested() {
                    ReminderDeviceCredentialStore creds;
                    Context context;
                    synchronized (LOCK) {
                        creds = credentialStore;
                        context = appContext;
                    }
                    if (creds == null || context == null) return null;
                    String deviceKey = creds.getOrCreateDeviceKey();
                    boolean hasCredential = creds.hasCredential();
                    long expiresAt = hasCredential ? creds.getExpiresAtEpochMs() : 0L;
                    boolean scheduled = ReminderRefreshScheduler.isScheduled(context);
                    boolean disabledByUser = ReminderBackgroundPreference.isDisabledByUser(context);
                    ReminderBackgroundStatus.recordCredential(context, hasCredential, expiresAt);
                    ReminderBackgroundStatus.recordScheduled(context, scheduled);
                    return new ReminderWebBridge.DeviceKeyInfo(
                            deviceKey, hasCredential, expiresAt, scheduled, disabledByUser);
                }

                @Override
                public String onDeviceCredential(String token, long expiresAtEpochMs,
                                                 long receivedAtMillis) {
                    Context context;
                    ReminderDeviceCredentialStore creds;
                    synchronized (LOCK) {
                        context = appContext;
                        creds = credentialStore;
                    }
                    if (context == null || creds == null) return "credential_store_failed";
                    if (ReminderBackgroundPreference.isDisabledByUser(context)) {
                        // Respect an explicit revocation even if an old page still tries to
                        // register a new credential; only "background-enable" may clear this.
                        return "background_disabled";
                    }
                    if (!ReminderRefreshPolicy.isValidDeviceToken(token)) {
                        return "credential_invalid";
                    }
                    if (expiresAtEpochMs <= 0L || expiresAtEpochMs <= receivedAtMillis) {
                        return "credential_expired";
                    }
                    if (!creds.saveCredential(token, expiresAtEpochMs)) {
                        return "credential_store_failed";
                    }
                    ReminderRefreshScheduler.ensureScheduled(context);
                    return "credential_stored";
                }

                @Override
                public Map<String, Object> onStatusRequested(long nowMillis) {
                    Context context;
                    ReminderSyncEngine runner;
                    ReminderDeviceCredentialStore creds;
                    synchronized (LOCK) {
                        context = appContext;
                        runner = engine;
                        creds = credentialStore;
                    }
                    if (context == null || runner == null || creds == null) return null;
                    return buildStatus(context, runner, creds, nowMillis);
                }

                @Override
                public boolean onPreview(String reminderType) {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return false;
                    ReminderType type = ReminderType.fromWire(reminderType);
                    if (type == null) return false;
                    return ReminderTestScheduler.OUTCOME_POSTED.equals(
                            ReminderTestScheduler.instantTest(context, type));
                }

                @Override
                public String onOpenSettings(String target) {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return "failed";
                    return openSettings(context, target);
                }

                @Override
                public String onBackgroundDisabled(long receivedAtMillis) {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    return context == null ? "failed"
                            : disableBackground(context, receivedAtMillis);
                }

                @Override
                public String onBackgroundEnabled() {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return "failed";
                    return enableBackground(context);
                }

                @Override
                public boolean onChannelUpgrade() {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return false;
                    return upgradeChannels(context);
                }

                @Override
                public void onMotionState(boolean active) {
                    dispatchMotionState(active);
                }

                @Override
                public String onOpenNative(String target) {
                    return dispatchOpenNative(target);
                }

                @Override
                public String onDelayedTest(int delaySeconds) {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return "failed";
                    return ReminderTestScheduler.scheduleDelayed(context, delaySeconds);
                }

                @Override
                public String onCancelDelayedTest() {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return "failed";
                    return ReminderTestScheduler.cancelDelayed(context);
                }

                @Override
                public String onTestAck(String field) {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return "no_test";
                    return ReminderTestScheduler.recordTestAck(context, field);
                }

                @Override
                public String onReminderModeSet(String mode, String scope) {
                    Context context;
                    synchronized (LOCK) {
                        context = appContext;
                    }
                    if (context == null) return "failed";
                    // Deliberately does not call onForeground/restore/applyPlan: a mode change is
                    // read at delivery time and must not re-register courses or re-post alerts.
                    return ReminderModes.select(context, mode, scope, System.currentTimeMillis())
                            ? "saved" : "failed";
                }
            });
            bridge = attached;
            return attached;
        }
    }

    /** Activity onResume hook: prune/retry locally, align D3's version, then request page sync. */
    public static void onForeground() {
        installIfPossible();
        ReminderWebBridge attached;
        synchronized (SYNC_LOCK) {
            ReminderSyncEngine runner;
            D3ReminderRegistrationPort localPort;
            Context context;
            ReminderDeviceCredentialStore creds;
            synchronized (LOCK) {
                runner = engine;
                localPort = port;
                context = appContext;
                creds = credentialStore;
                attached = bridge;
            }
            if (runner == null) return;
            if (context != null && creds != null && creds.hasCredential()
                    && !ReminderBackgroundPreference.isDisabledByUser(context)) {
                // App foreground start: make sure the periodic job exists without replacing it.
                ReminderRefreshScheduler.ensureScheduled(context);
                ReminderBackgroundStatus.recordCredential(
                        context, true, creds.getExpiresAtEpochMs());
            }
            applyCurrentPlanIfVersionChanged(runner, localPort);
            runner.reconcile(System.currentTimeMillis(), false);
        }
        if (attached != null) attached.requestSync();
        Context liveContext = appContext;
        if (liveContext != null) ClassroomLiveActivity.refresh(liveContext);
    }

    /**
     * Clears everything bound to the previous server before the runtime origin changes: native
     * course plan, alarms, notifications, test state, background job and the device credential.
     * The old token is revoked best-effort against the origin it was issued by (captured before
     * the caller switches the configuration), never against the new server.
     */
    public static void onServerChanged(Context context) {
        if (context == null) return;
        Context app = context.getApplicationContext();
        if (app == null) app = context;
        final String oldOrigin = StudyServerConfig.currentOrigin();
        install(app);
        synchronized (SYNC_LOCK) {
            ReminderSyncEngine runner;
            ReminderDeviceCredentialStore creds;
            synchronized (LOCK) {
                runner = engine;
                creds = credentialStore;
            }
            long now = System.currentTimeMillis();
            if (runner != null) runner.clearAccount(now);
            ReminderRuntime.cancelAll(app);
            ReminderTestScheduler.clearForServerChange(app);
            ReminderBackgroundPreference.setDisabledByUser(app, false);
            forgetDeviceCredentialLocked(app, creds, true, oldOrigin);
            ReminderRefreshScheduler.cancel(app);
            ClassroomLiveActivity.refresh(app);
        }
    }

    /** D3 restore delegate: boot/update/time/timezone/permission change, local only. */
    private static void restore(Context context, String reason) {
        install(context);
        synchronized (SYNC_LOCK) {
            ReminderSyncEngine runner;
            ReminderDeviceCredentialStore creds;
            synchronized (LOCK) {
                runner = engine;
                creds = credentialStore;
            }
            if (runner == null) return;
            // Boot/unlock/update recovery: the persisted JobScheduler job normally survives a
            // reboot by itself, but if the platform dropped it, re-assert it here. This call is
            // idempotent and never replaces/reschedules an already pending periodic job. The
            // credential is read only after unlock because BOOT_COMPLETED is not direct-boot
            // aware and the Keystore key is unlocked with the user's credential.
            if (creds != null && creds.hasCredential()
                    && !ReminderBackgroundPreference.isDisabledByUser(context)) {
                ReminderRefreshScheduler.ensureScheduled(context);
                ReminderBackgroundStatus.recordCredential(
                        context, true, creds.getExpiresAtEpochMs());
            }
            ReminderSyncState state = runner.snapshotState();
            if (state.accountScope == null || state.accountScope.isEmpty()) {
                ReminderRuntime.cancelAll(context);
                ClassroomLiveActivity.refresh(context);
                return;
            }
            runner.reconcile(System.currentTimeMillis(), true);
            ClassroomLiveActivity.refresh(context);
        }
    }

    private static void installIfPossible() {
        Context current;
        synchronized (LOCK) {
            current = appContext;
        }
        if (current != null) install(current);
    }

    /**
     * Accepts a page snapshot, then replays the whole D3 plan when the D4 version moved. A plain
     * D4 snapshot on account switch must not leave a device token bound to the previous account,
     * so that token is forgotten (with a best-effort self-revoke) before the new account syncs.
     */
    @Nullable
    private static ReminderSyncEngine.SyncResult acceptSnapshotInternal(String snapshotJson,
                                                                        long receivedAtMillis) {
        synchronized (SYNC_LOCK) {
            ReminderSyncEngine runner;
            D3ReminderRegistrationPort localPort;
            Context context;
            ReminderDeviceCredentialStore creds;
            synchronized (LOCK) {
                runner = engine;
                localPort = port;
                context = appContext;
                creds = credentialStore;
            }
            if (runner == null) return null;
            ReminderSyncEngine.SyncResult result = runner.acceptSnapshot(snapshotJson, receivedAtMillis);
            if (result.accepted) {
                applyCurrentPlanIfVersionChanged(runner, localPort);
                if (ReminderSyncEngine.ACCOUNT_SWITCH.equals(result.outcome) && context != null) {
                    ReminderBackgroundPreference.setDisabledByUser(context, false);
                    forgetDeviceCredentialLocked(context, creds, true);
                }
            }
            if (context != null) ClassroomLiveActivity.refresh(context);
            return result;
        }
    }

    /**
     * Background refresh entry: under the same serialisation lock as the page bridge, verify that
     * the credential used for this response is still the current one (logout/login may have
     * happened while the network call was in flight), hand the body to D4, slide the credential
     * expiry when the server sent one, and replay D3 when the plan version changed.
     */
    @Nullable
    static ReminderSyncEngine.SyncResult acceptBackgroundSnapshot(String snapshotJson, long now,
                                                                  String expectedToken,
                                                                  long expiryHeaderMs) {
        synchronized (SYNC_LOCK) {
            ReminderSyncEngine runner;
            D3ReminderRegistrationPort localPort;
            ReminderDeviceCredentialStore creds;
            synchronized (LOCK) {
                runner = engine;
                localPort = port;
                creds = credentialStore;
            }
            if (runner == null || creds == null) return null;
            Context context = appContext;
            if (context != null && ReminderBackgroundPreference.isDisabledByUser(context)) {
                return null;
            }
            String current = creds.getToken();
            if (expectedToken == null || current == null || !current.equals(expectedToken)) {
                return null;
            }
            ReminderSyncEngine.SyncResult result = runner.acceptSnapshot(snapshotJson, now);
            if (expiryHeaderMs > 0L) creds.updateExpiry(expiryHeaderMs);
            if (result.accepted) applyCurrentPlanIfVersionChanged(runner, localPort);
            if (context != null) ClassroomLiveActivity.refresh(context);
            return result;
        }
    }

    /**
     * Background 401 handling. Only the credential that actually received 401 is cleared; a new
     * login that replaced the token meanwhile is left alone. Local plan and D3 alarms are cleared
     * so a revoked credential stops ringing on the very next background run.
     *
     * @return true when the rejected credential was still current and has been cleared.
     */
    static boolean handleBackgroundAuthRejected(String expectedToken, long now) {
        synchronized (SYNC_LOCK) {
            ReminderSyncEngine runner;
            Context context;
            ReminderDeviceCredentialStore creds;
            synchronized (LOCK) {
                runner = engine;
                context = appContext;
                creds = credentialStore;
            }
            if (creds == null) return false;
            String current = creds.getToken();
            if (expectedToken == null || current == null || !current.equals(expectedToken)) {
                return false;
            }
            creds.clearToken();
            if (runner != null) runner.clearAccount(now);
            if (context != null) {
                ReminderRuntime.cancelAll(context);
                ReminderRefreshScheduler.cancel(context);
                ClassroomLiveActivity.refresh(context);
            }
            return true;
        }
    }

    /**
     * Drops the device token (keeping the stable device key) and cancels the periodic job. Must be
     * called while holding {@link #SYNC_LOCK}. The token is returned to nobody and never logged.
     */
    private static void forgetDeviceCredentialLocked(@Nullable Context context,
                                                     @Nullable ReminderDeviceCredentialStore creds,
                                                     boolean revokeBestEffort) {
        forgetDeviceCredentialLocked(context, creds, revokeBestEffort,
                StudyServerConfig.currentOrigin());
    }

    private static void forgetDeviceCredentialLocked(@Nullable Context context,
                                                     @Nullable ReminderDeviceCredentialStore creds,
                                                     boolean revokeBestEffort,
                                                     @Nullable String revokeOrigin) {
        String oldToken = null;
        if (creds != null) {
            oldToken = creds.getToken();
            creds.clearToken();
        }
        if (context != null) ReminderRefreshScheduler.cancel(context);
        if (revokeBestEffort && oldToken != null) {
            revokeDeviceTokenBestEffort(oldToken, revokeOrigin);
        }
    }

    /**
     * Best-effort POST /api/reminder-sync/devices/current/revoke with the old device token. Runs on
     * a detached short-timeout thread; local logout never waits for it, and the token/response is
     * never logged or persisted. TLS is the platform default (no custom trust or hostname check).
     */
    private static void revokeDeviceTokenBestEffort(final String token,
                                                    @Nullable final String revokeOrigin) {
        if (!ReminderRefreshPolicy.isValidDeviceToken(token) || revokeOrigin == null) return;
        try {
            Thread thread = new Thread(new Runnable() {
                @Override
                public void run() {
                    HttpURLConnection connection = null;
                    try {
                        URL url = new URL(revokeOrigin
                                + "/api/reminder-sync/devices/current/revoke");
                        connection = (HttpURLConnection) url.openConnection();
                        if (!(connection instanceof HttpsURLConnection)) return;
                        connection.setInstanceFollowRedirects(false);
                        connection.setUseCaches(false);
                        connection.setConnectTimeout(ReminderRefreshPolicy.REVOKE_CONNECT_TIMEOUT_MS);
                        connection.setReadTimeout(ReminderRefreshPolicy.REVOKE_READ_TIMEOUT_MS);
                        connection.setRequestMethod("POST");
                        connection.setDoOutput(true);
                        connection.setFixedLengthStreamingMode(0);
                        connection.setRequestProperty(
                                ReminderRefreshPolicy.DEVICE_TOKEN_HEADER, token);
                        connection.setRequestProperty("Accept", "application/json");
                        connection.getOutputStream().close();
                        connection.getResponseCode();
                    } catch (Exception ignored) {
                        // Best effort only: local cleanup already happened.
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
            }, "studyos-reminder-revoke");
            thread.setDaemon(true);
            thread.start();
        } catch (RuntimeException ignored) {
            // Unable to start the best-effort revoke thread; local cleanup stands.
        }
    }

    private static Map<String, Object> nativeStatusMap(Context context) {
        try {
            JSONObject nativeStatus = ReminderRuntime.getStatus(context);
            return MiniJson.parseObject(nativeStatus.toString());
        } catch (Exception e) {
            return null;
        }
    }

    /**
     * Builds the status payload shared by the bridge's {@code status-requested} reply and
     * {@link #shellStatus(Context, long)}. Existing top-level keys are unchanged; {@code test}
     * is appended. No token, ciphertext, device key or snapshot body is included.
     */
    private static Map<String, Object> buildStatus(Context context, ReminderSyncEngine runner,
                                                   ReminderDeviceCredentialStore creds,
                                                   long nowMillis) {
        Map<String, Object> status = new LinkedHashMap<>();
        Map<String, Object> nativeStatus = nativeStatusMap(context);
        if (nativeStatus != null) {
            // Capability metadata mirrors the trusted document-start signal. It is nested under
            // "native" so the established top-level status sections (native/sync/background/
            // audibility/test) stay unchanged for existing consumers and contract tests.
            nativeStatus.put("shell", shellCapabilities());
        }
        status.put("native", nativeStatus);
        status.put("sync", syncStatusMap(runner.getStatus(nowMillis)));
        boolean hasCredential = creds.hasCredential();
        long expiresAt = hasCredential ? creds.getExpiresAtEpochMs() : 0L;
        status.put("background",
                ReminderBackgroundStatus.snapshot(context, hasCredential, expiresAt));
        Map<String, Object> audibility = new LinkedHashMap<>();
        // The OS gives no "actually heard" confirmation; these are only registration,
        // dispatch-ledger and channel settings. Never claim audible delivery.
        audibility.put("verified", false);
        audibility.put("evidenceLevel", "registration_and_delivery_only");
        status.put("audibility", audibility);
        status.put("test", ReminderTestScheduler.status(context));
        return status;
    }

    /** Non-secret native shell capabilities; mirrors window.StudyOSNativeCapabilities. */
    private static Map<String, Object> shellCapabilities() {
        Map<String, Object> shell = new LinkedHashMap<>();
        shell.put("fluidCloudMerged", true);
        shell.put("shell", "studyos-android");
        shell.put("version", 2L);
        return shell;
    }

    // ------------------------------------------------------------------ shell listener dispatch

    private static boolean isMainThread() {
        Looper main = Looper.getMainLooper();
        return main != null && Looper.myLooper() == main;
    }

    private static boolean postToMain(Runnable runnable) {
        Looper main = Looper.getMainLooper();
        if (main == null) return false;
        try {
            return new Handler(main).post(runnable);
        } catch (RuntimeException e) {
            return false;
        }
    }

    private static String dispatchOpenNative(final String target) {
        final ShellListener listener;
        synchronized (LOCK) {
            listener = shellListener;
        }
        if (listener == null) return "unsupported";
        if (isMainThread()) {
            try {
                listener.onOpenNative(target);
                return "opened";
            } catch (RuntimeException e) {
                return "failed";
            }
        }
        // The bridge callback normally arrives on the UI thread; if a caller is elsewhere, the
        // listener still runs on the main thread. There is no result callback from the listener,
        // so "opened" means the request was handed to the live shell listener.
        boolean posted = postToMain(new Runnable() {
            @Override
            public void run() {
                ShellListener current;
                synchronized (LOCK) {
                    current = shellListener;
                }
                if (current == null) return;
                try {
                    current.onOpenNative(target);
                } catch (RuntimeException ignored) {
                    // The shell overlay failed to open; the listener already owns its UI state.
                }
            }
        });
        return posted ? "opened" : "failed";
    }

    private static void dispatchMotionState(final boolean active) {
        final ShellListener listener;
        synchronized (LOCK) {
            listener = shellListener;
        }
        if (listener == null) return;
        if (isMainThread()) {
            try {
                listener.onMotionActiveChanged(active);
            } catch (RuntimeException ignored) {
                // A stale Activity window is not allowed to break bridge message handling.
            }
            return;
        }
        postToMain(new Runnable() {
            @Override
            public void run() {
                ShellListener current;
                synchronized (LOCK) {
                    current = shellListener;
                }
                if (current == null) return;
                try {
                    current.onMotionActiveChanged(active);
                } catch (RuntimeException ignored) {
                    // Best effort hint only.
                }
            }
        });
    }

    private static Map<String, Object> syncStatusMap(ReminderSyncEngine.Status status) {
        Map<String, Object> out = new LinkedHashMap<>();
        out.put("accountScope", status.accountScope);
        out.put("planVersion", status.planVersion);
        out.put("syncedAt", status.syncedAt);
        out.put("coverageStart", status.coverageStart);
        out.put("coverageEnd", status.coverageEnd);
        out.put("validUntil", status.validUntil);
        out.put("occurrenceCount", (long) status.occurrenceCount);
        out.put("eventCount", (long) status.eventCount);
        out.put("futureEventCount", (long) status.futureEventCount);
        out.put("registeredCount", (long) status.registered);
        out.put("pendingCount", (long) status.pending);
        out.put("failedCount", (long) status.failed);
        out.put("expired", status.coverageExpired);
        out.put("active", status.hasValidPlan);
        out.put("lastFailure", status.lastFailure);
        return out;
    }

    private static String openSettings(Context context, String target) {
        try {
            Intent primary = settingsIntent(context, target);
            if (primary == null) return "unsupported";
            if (tryStartSettings(context, primary)) return "opened";
            if (!"app_details".equals(target)) {
                Intent fallback = appDetailsIntent(context);
                if (fallback != null && tryStartSettings(context, fallback)) return "opened";
            }
            return "unsupported";
        } catch (SecurityException e) {
            return "failed";
        } catch (RuntimeException e) {
            return "failed";
        }
    }

    private static boolean tryStartSettings(Context context, Intent intent) {
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        try {
            context.startActivity(intent);
            return true;
        } catch (ActivityNotFoundException e) {
            return false;
        }
    }

    @Nullable
    private static Intent settingsIntent(Context context, String target) {
        if ("notifications".equals(target)) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                return new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                        .putExtra(Settings.EXTRA_APP_PACKAGE, context.getPackageName());
            }
            return appDetailsIntent(context);
        }
        if ("exact_alarms".equals(target)) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                return new Intent(Settings.ACTION_REQUEST_SCHEDULE_EXACT_ALARM,
                        Uri.fromParts("package", context.getPackageName(), null));
            }
            return appDetailsIntent(context);
        }
        if ("core_channel".equals(target) || "aux_channel".equals(target)) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                return new Intent(Settings.ACTION_CHANNEL_NOTIFICATION_SETTINGS)
                        .putExtra(Settings.EXTRA_APP_PACKAGE, context.getPackageName())
                        .putExtra(Settings.EXTRA_CHANNEL_ID,
                                ReminderModes.channelIdFor(context,
                                        "core_channel".equals(target)
                                                ? ReminderType.CLASS_START
                                                : ReminderType.WRAP_UP));
            }
            return appDetailsIntent(context);
        }
        if ("app_details".equals(target)) return appDetailsIntent(context);
        if ("battery_optimization".equals(target)) {
            // Only the system battery-optimisation list; never ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS.
            return new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS);
        }
        return null;
    }

    private static Intent appDetailsIntent(Context context) {
        return new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                Uri.fromParts("package", context.getPackageName(), null));
    }

    /**
     * D4 intentionally does not re-register unchanged events on a version-only change, while D3
     * compares the plan version immediately before ringing. Applying the current whole plan when
     * the versions differ keeps D3's pending payload in the same version without re-ringing
     * (handled identity excludes the version).
     */
    private static void applyCurrentPlanIfVersionChanged(@Nullable ReminderSyncEngine runner,
                                                          @Nullable D3ReminderRegistrationPort appliedPort) {
        Context context;
        synchronized (LOCK) {
            context = appContext;
        }
        if (runner == null || appliedPort == null || context == null) return;
        ReminderSyncState state = runner.snapshotState();
        if (state.accountScope == null || state.accountScope.isEmpty()
                || state.planVersion == null || state.planVersion.isEmpty()) return;
        if (state.planVersion.equals(appliedPort.lastAppliedPlanVersion)) return;
        ReminderPlan plan = ReminderPlanMapper.toD3Plan(state);
        if (plan == null) return;
        ReminderApplyResult result = ReminderRuntime.applyPlan(context, plan);
        if (result != null && result.planAccepted) appliedPort.lastAppliedPlanVersion = state.planVersion;
    }

    /**
     * U4 explicit background revocation from the settings component. The caller has already
     * revoked the server-side device authorization. Clears the local plan/alarms/credential/job
     * now (same result as the next background 401) and remembers the opt-out across page reloads.
     */
    static String disableBackground(Context context, long nowMillis) {
        install(context);
        synchronized (SYNC_LOCK) {
            ReminderSyncEngine runner;
            ReminderDeviceCredentialStore creds;
            synchronized (LOCK) {
                runner = engine;
                creds = credentialStore;
            }
            if (context == null) return "failed";
            ReminderBackgroundPreference.setDisabledByUser(context, true);
            if (runner != null) runner.clearAccount(nowMillis);
            ReminderRuntime.cancelAll(context);
            forgetDeviceCredentialLocked(context, creds, false);
            ReminderBackgroundStatus.recordScheduled(context, false);
            return "disabled";
        }
    }

    /** Clears the local opt-out; the page then registers a fresh one-time credential. */
    static String enableBackground(Context context) {
        if (context == null) return "failed";
        ReminderBackgroundPreference.setDisabledByUser(context, false);
        return "enabled";
    }

    /** Explicit "use the new ringtone" switch; reapplies the plan against the new channels. */
    static boolean upgradeChannels(Context context) {
        if (context == null) return false;
        if (!ReminderChannels.upgradeToNewChannels(context)) return false;
        ReminderRuntime.requestRestore(context, "CHANNEL_UPGRADED");
        return true;
    }
}
