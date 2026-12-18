// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

/** Pure URL-path checks used by routing / session-expiry handling. */
public final class StudyPaths {

    private StudyPaths() {}

    /** Extracts the normalized path from a full URL or a path (query / fragment stripped). */
    public static String pathOf(String urlOrPath) {
        if (urlOrPath == null) return "";
        String s = urlOrPath.trim();
        int query = s.indexOf('?');
        if (query >= 0) s = s.substring(0, query);
        int fragment = s.indexOf('#');
        if (fragment >= 0) s = s.substring(0, fragment);
        int scheme = s.indexOf("://");
        if (scheme >= 0) {
            int slash = s.indexOf('/', scheme + 3);
            s = slash >= 0 ? s.substring(slash) : "/";
        }
        while (s.length() > 1 && s.endsWith("/")) s = s.substring(0, s.length() - 1);
        if (s.isEmpty()) s = "/";
        return s;
    }

    /** Sign-in / account-entry routes that must never trap the user behind native chrome. */
    public static boolean isSignIn(String urlOrPath) {
        String path = pathOf(urlOrPath);
        return "/login".equals(path) || "/register".equals(path) || "/link".equals(path)
                || "/forgot-password".equals(path) || "/reset-password".equals(path);
    }

    public static boolean isLogin(String urlOrPath) {
        return "/login".equals(pathOf(urlOrPath));
    }

    public static boolean isReminders(String urlOrPath) {
        return "/reminders".equals(pathOf(urlOrPath));
    }
}
