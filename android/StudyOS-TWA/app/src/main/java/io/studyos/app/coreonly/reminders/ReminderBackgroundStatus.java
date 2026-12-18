// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.content.Context;
import android.content.SharedPreferences;

import java.util.LinkedHashMap;
import java.util.Map;
import java.util.regex.Pattern;

/**
 * App-private record of the last background refresh attempt and of the credential/JobScheduler
 * metadata shown by the status bridge. It stores only safe outcome codes, HTTP status, timestamps
 * and booleans - never a token, response body or snapshot content.
 */
public final class ReminderBackgroundStatus {
    private ReminderBackgroundStatus() {}

    private static final String PREFS = "studyos_reminder_background_status";
    private static final String KEY_LAST_ATTEMPT = "lastAttemptAtEpochMs";
    private static final String KEY_LAST_SUCCESS = "lastSuccessAtEpochMs";
    private static final String KEY_LAST_HTTP = "lastHttpStatus";
    private static final String KEY_LAST_OUTCOME = "lastOutcome";
    private static final String KEY_LAST_FAILURE = "lastFailure";
    private static final String KEY_CREDENTIAL_PRESENT = "credentialPresent";
    private static final String KEY_CREDENTIAL_EXPIRES = "credentialExpiresAtEpochMs";
    private static final String KEY_SCHEDULED = "backgroundScheduled";
    private static final Pattern SAFE_CODE = Pattern.compile("[a-z0-9_:-]{1,40}");

    private static SharedPreferences prefs(Context context) {
        Context app = context.getApplicationContext();
        if (app == null) app = context;
        return app.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    static String safeCode(String code) {
        return code != null && SAFE_CODE.matcher(code).matches() ? code : null;
    }

    /**
     * Records the final result of one background run. {@code lastSuccessAtEpochMs} only advances
     * when {@code success} is true; a failure never masquerades as a success.
     */
    public static void recordAttempt(Context context, long attemptedAtEpochMs, int httpStatus,
                                     String outcome, String failure, boolean success,
                                     boolean credentialPresent, long credentialExpiresAtEpochMs) {
        if (context == null) return;
        SharedPreferences p = prefs(context);
        SharedPreferences.Editor editor = p.edit();
        editor.putLong(KEY_LAST_ATTEMPT, attemptedAtEpochMs);
        if (success) editor.putLong(KEY_LAST_SUCCESS, attemptedAtEpochMs);
        if (httpStatus > 0) editor.putInt(KEY_LAST_HTTP, httpStatus);
        else editor.remove(KEY_LAST_HTTP);
        String safeOutcome = safeCode(outcome);
        if (safeOutcome == null) editor.remove(KEY_LAST_OUTCOME);
        else editor.putString(KEY_LAST_OUTCOME, safeOutcome);
        String safeFailure = safeCode(failure);
        if (safeFailure == null) editor.remove(KEY_LAST_FAILURE);
        else editor.putString(KEY_LAST_FAILURE, safeFailure);
        editor.putBoolean(KEY_CREDENTIAL_PRESENT, credentialPresent);
        if (credentialPresent && credentialExpiresAtEpochMs > 0L) {
            editor.putLong(KEY_CREDENTIAL_EXPIRES, credentialExpiresAtEpochMs);
        } else {
            editor.remove(KEY_CREDENTIAL_EXPIRES);
        }
        editor.putBoolean(KEY_SCHEDULED, ReminderRefreshScheduler.isScheduled(context));
        editor.apply();
    }

    public static void recordCredential(Context context, boolean present, long expiresAtEpochMs) {
        if (context == null) return;
        SharedPreferences.Editor editor = prefs(context).edit();
        editor.putBoolean(KEY_CREDENTIAL_PRESENT, present);
        if (present && expiresAtEpochMs > 0L) {
            editor.putLong(KEY_CREDENTIAL_EXPIRES, expiresAtEpochMs);
        } else {
            editor.remove(KEY_CREDENTIAL_EXPIRES);
        }
        editor.apply();
    }

    public static void recordScheduled(Context context, boolean scheduled) {
        if (context == null) return;
        prefs(context).edit().putBoolean(KEY_SCHEDULED, scheduled).apply();
    }

    /**
     * Stable {@code background} object for the status bridge. Credential presence/expiry and the
     * scheduled flag are read live (the store and JobScheduler are the truth); the attempt fields
     * come from this store.
     */
    public static Map<String, Object> snapshot(Context context, boolean credentialPresent,
                                               long credentialExpiresAtEpochMs) {
        SharedPreferences p = prefs(context);
        Map<String, Object> out = new LinkedHashMap<>();
        out.put("scheduled", ReminderRefreshScheduler.isScheduled(context));
        out.put("lastAttemptAtEpochMs",
                p.contains(KEY_LAST_ATTEMPT) ? (Object) p.getLong(KEY_LAST_ATTEMPT, 0L) : null);
        out.put("lastSuccessAtEpochMs",
                p.contains(KEY_LAST_SUCCESS) ? (Object) p.getLong(KEY_LAST_SUCCESS, 0L) : null);
        out.put("lastHttpStatus",
                p.contains(KEY_LAST_HTTP) ? (Object) (long) p.getInt(KEY_LAST_HTTP, 0) : null);
        out.put("lastOutcome", p.contains(KEY_LAST_OUTCOME)
                ? safeCode(p.getString(KEY_LAST_OUTCOME, null)) : null);
        out.put("lastFailure", p.contains(KEY_LAST_FAILURE)
                ? safeCode(p.getString(KEY_LAST_FAILURE, null)) : null);
        out.put("credentialPresent", credentialPresent);
        out.put("credentialExpiresAtEpochMs",
                credentialPresent && credentialExpiresAtEpochMs > 0L
                        ? (Object) credentialExpiresAtEpochMs : null);
        out.put("disabledByUser", ReminderBackgroundPreference.isDisabledByUser(context));
        return out;
    }
}
