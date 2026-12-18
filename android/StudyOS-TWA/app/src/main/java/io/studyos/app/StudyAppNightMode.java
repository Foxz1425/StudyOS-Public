// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.app.UiModeManager;
import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;

/**
 * Android 12+ application-scoped night mode. The web client's explicit light/dark choice (stored
 * as shell-theme + shell-theme-source=app) is mirrored into the application's own configuration, so
 * the next system starting window resolves the same paper/night resources as the native overlay.
 * When the web follows the system (source=system) the application follows the system too (AUTO).
 * No system-wide setting is touched; this API only affects this application.
 */
final class StudyAppNightMode {

    private static final String KEY_APPLIED = "shell-app-night-mode";
    private static final int UNSET = Integer.MIN_VALUE;

    private StudyAppNightMode() {}

    static void applyStored(Context context) {
        if (context == null || Build.VERSION.SDK_INT < Build.VERSION_CODES.S) return;
        SharedPreferences prefs = context.getSharedPreferences(
                StudyThemeChoice.PREFS, Context.MODE_PRIVATE);
        String theme = StudyThemeChoice.normalize(prefs.getString(StudyThemeChoice.KEY_THEME, null));
        boolean explicitApp = theme != null
                && "app".equals(prefs.getString("shell-theme-source", null));
        apply(context, explicitApp, StudyThemeChoice.DARK.equals(theme));
    }

    static void sync(Context context, boolean explicitApp, boolean dark) {
        apply(context, explicitApp, dark);
    }

    private static void apply(Context context, boolean explicitApp, boolean dark) {
        if (context == null || Build.VERSION.SDK_INT < Build.VERSION_CODES.S) return;
        try {
            UiModeManager manager = context.getSystemService(UiModeManager.class);
            if (manager == null) return;
            int desired = explicitApp
                    ? (dark ? UiModeManager.MODE_NIGHT_YES : UiModeManager.MODE_NIGHT_NO)
                    : UiModeManager.MODE_NIGHT_AUTO;
            SharedPreferences prefs = context.getSharedPreferences(
                    StudyThemeChoice.PREFS, Context.MODE_PRIVATE);
            if (prefs.getInt(KEY_APPLIED, UNSET) == desired) return;
            manager.setApplicationNightMode(desired);
            prefs.edit().putInt(KEY_APPLIED, desired).apply();
        } catch (RuntimeException ignored) {
            // Vendor restricted or service unavailable: the stored palette still drives the view.
        }
    }
}
