// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import java.util.regex.Pattern;

import io.studyos.app.StudyServerConfig;

/**
 * Pure decision logic for the D7 background refresh. No Android types are referenced so the HTTP
 * result mapping, credential format rules and snapshot-result handling are covered by plain JVM
 * tests. The Android job, credential store and network runner only execute these decisions.
 */
public final class ReminderRefreshPolicy {
    private ReminderRefreshPolicy() {}

    /** Fixed JobScheduler id. Reusing it makes ensure() idempotent across process restarts. */
    public static final int JOB_ID = 73011;
    public static final long PERIOD_MS = 6L * 60L * 60L * 1000L;
    public static final int MAX_RESPONSE_BYTES = 640 * 1024;
    public static final int CONNECT_TIMEOUT_MS = 10_000;
    public static final int READ_TIMEOUT_MS = 20_000;
    public static final int REVOKE_CONNECT_TIMEOUT_MS = 3_000;
    public static final int REVOKE_READ_TIMEOUT_MS = 3_000;

    /**
     * The only network endpoints the native background code may contact, resolved against the
     * configured HTTPS origin at call time (so a server switch cannot leave a stale cached URL).
     */
    public static String snapshotUrl() {
        return StudyServerConfig.url("/api/reminder-sync/snapshot");
    }

    public static String selfRevokeUrl() {
        return StudyServerConfig.url("/api/reminder-sync/devices/current/revoke");
    }

    public static final String DEVICE_TOKEN_HEADER = "X-Reminder-Device-Token";
    public static final String CREDENTIAL_EXPIRES_HEADER =
            "X-Reminder-Credential-Expires-At-Ms";

    private static final Pattern DEVICE_TOKEN =
            Pattern.compile("srd_[A-Za-z0-9_-]{40,120}");
    private static final Pattern DEVICE_KEY =
            Pattern.compile("[A-Za-z0-9_-]{16,100}");

    public enum HttpAction {
        /** 200: hand the body to D4 and let its accepted/rejected result decide the outcome. */
        PROCESS_SNAPSHOT,
        /** 401: the credential is expired/revoked; clear token + local plan and stop ringing. */
        AUTH_REJECTED,
        /** 408/429/5xx: keep the local plan and token, ask JobScheduler to retry later. */
        RETRY_LATER,
        /** Everything else: keep the local plan and token, record the failure, no immediate retry. */
        FAIL_WITHOUT_RETRY
    }

    public enum SnapshotAction {
        /** Apply the plan (version replay lives in ReminderIntegration) and record success. */
        APPLY_AND_RECORD_SUCCESS,
        /** Malformed/stale/conflicting snapshot: keep the last good plan, record, no retry. */
        KEEP_PLAN_AND_RECORD_REJECTED
    }

    public static HttpAction classifyHttpStatus(int status) {
        if (status == 200) return HttpAction.PROCESS_SNAPSHOT;
        if (status == 401) return HttpAction.AUTH_REJECTED;
        if (status == 408 || status == 429 || (status >= 500 && status <= 599)) {
            return HttpAction.RETRY_LATER;
        }
        return HttpAction.FAIL_WITHOUT_RETRY;
    }

    public static SnapshotAction decideAfterSnapshot(boolean accepted) {
        return accepted
                ? SnapshotAction.APPLY_AND_RECORD_SUCCESS
                : SnapshotAction.KEEP_PLAN_AND_RECORD_REJECTED;
    }

    /** Accepts only {@code srd_} followed by 40..120 URL-safe characters. */
    public static boolean isValidDeviceToken(String token) {
        return token != null && DEVICE_TOKEN.matcher(token).matches();
    }

    /** Stable opaque device key: 16..100 URL-safe characters (a UUID is 36). */
    public static boolean isValidDeviceKey(String deviceKey) {
        return deviceKey != null && DEVICE_KEY.matcher(deviceKey).matches();
    }

    /** @return the positive epoch-millisecond expiry from the response header, or 0 when absent/invalid. */
    public static long parseExpiryHeader(String value) {
        if (value == null) return 0L;
        String trimmed = value.trim();
        if (trimmed.isEmpty() || trimmed.length() > 19) return 0L;
        for (int i = 0; i < trimmed.length(); i++) {
            char c = trimmed.charAt(i);
            if (c < '0' || c > '9') return 0L;
        }
        try {
            long parsed = Long.parseLong(trimmed);
            return parsed > 0L ? parsed : 0L;
        } catch (NumberFormatException e) {
            return 0L;
        }
    }
}
