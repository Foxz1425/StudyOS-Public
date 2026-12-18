// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.content.Context;
import android.content.SharedPreferences;

import androidx.annotation.VisibleForTesting;

/**
 * Local opt-out for the 6-hour background snapshot refresh (U4). Revoking the current device's
 * authorization in the reminder settings UI must not be undone by the automatic onboarding on
 * the very next page load, so the opt-out is persisted app-privately. Logging out clears it (the
 * next signed-in account on this device onboards again); enabling background sync explicitly
 * clears it too. This preference never grants anything: the server authorization list remains the
 * authority, and revoked tokens stay invalid.
 */
public final class ReminderBackgroundPreference {
    private ReminderBackgroundPreference() {}

    private static final String PREFS = "studyos_reminder_background_pref";
    private static final String KEY_DISABLED = "disabledByUser";

    private static SharedPreferences prefs(Context context) {
        Context app = context.getApplicationContext();
        return (app == null ? context : app).getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    public static boolean isDisabledByUser(Context context) {
        return context != null && prefs(context).getBoolean(KEY_DISABLED, false);
    }

    public static void setDisabledByUser(Context context, boolean disabled) {
        if (context == null) return;
        prefs(context).edit().putBoolean(KEY_DISABLED, disabled).apply();
    }

    @VisibleForTesting
    public static void resetForTests(Context context) {
        if (context != null) prefs(context).edit().clear().apply();
    }
}
