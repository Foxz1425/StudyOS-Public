// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import java.util.Locale;

/**
 * Pure theme-choice rules for the native shell. The web client is the source of truth for its
 * computed effective theme (explicit {@code data-theme} or the system preference); the shell
 * persists the last confirmed value in {@code studyos-shell/shell-theme} and uses it for the next
 * cold start. When nothing has been confirmed yet the system night configuration decides.
 */
public final class StudyThemeChoice {

    public static final String PREFS = "studyos-shell";
    public static final String KEY_THEME = "shell-theme";
    public static final String LIGHT = "light";
    public static final String DARK = "dark";

    private StudyThemeChoice() {}

    /** Stored Web-confirmed value wins; otherwise follow the system night flag. */
    public static boolean initialDark(String storedTheme, boolean systemNight) {
        String normalized = normalize(storedTheme);
        if (DARK.equals(normalized)) return true;
        if (LIGHT.equals(normalized)) return false;
        return systemNight;
    }

    public static String normalize(String value) {
        if (value == null) return null;
        String v = value.trim().toLowerCase(Locale.ROOT);
        if (DARK.equals(v) || LIGHT.equals(v)) return v;
        return null;
    }

    /**
     * Mirrors the web's {@code u2CurrentTheme()}: an explicit {@code data-theme} wins, otherwise
     * the page follows the system preference through {@code prefers-color-scheme}.
     */
    public static String effective(String dataTheme, boolean prefersLight) {
        String explicit = normalize(dataTheme);
        if (explicit != null) return explicit;
        return prefersLight ? LIGHT : DARK;
    }

    /**
     * Small fallback heuristic for a reported CSS {@code --bg} colour (same threshold the old
     * shell used for the status-bar icons), kept pure for unit tests.
     */
    public static boolean isLightCssColor(String cssColor) {
        if (cssColor == null) return false;
        String hex = cssColor.trim();
        if (hex.startsWith("#")) hex = hex.substring(1);
        try {
            int r;
            int g;
            int b;
            if (hex.length() == 3) {
                r = Integer.parseInt(hex.substring(0, 1) + hex.substring(0, 1), 16);
                g = Integer.parseInt(hex.substring(1, 2) + hex.substring(1, 2), 16);
                b = Integer.parseInt(hex.substring(2, 3) + hex.substring(2, 3), 16);
            } else if (hex.length() >= 6) {
                r = Integer.parseInt(hex.substring(0, 2), 16);
                g = Integer.parseInt(hex.substring(2, 4), 16);
                b = Integer.parseInt(hex.substring(4, 6), 16);
            } else {
                return false;
            }
            double luminance = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            return luminance > 0.55;
        } catch (NumberFormatException e) {
            return false;
        }
    }
}
