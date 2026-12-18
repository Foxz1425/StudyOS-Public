// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.content.SharedPreferences;

/**
 * App-private persistence for the user's StudyOS server origin. The build-time default lives in
 * {@code BuildConfig.DEFAULT_SERVER_ORIGIN}; a saved value always wins.
 */
final class StudyServerStore {
    static final String PREFS = "studyos_server";
    static final String KEY_ORIGIN = "origin";

    private StudyServerStore() {}

    private static SharedPreferences prefs(Context context) {
        Context app = context.getApplicationContext();
        return (app == null ? context : app).getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    /** Must run from {@code Application.onCreate()} before any receiver, job or Activity. */
    static void initialize(Context context) {
        StudyServerConfig.initialize(BuildConfig.DEFAULT_SERVER_ORIGIN,
                prefs(context).getString(KEY_ORIGIN, null));
    }

    static boolean save(Context context, String canonicalOrigin) {
        try {
            return prefs(context).edit().putString(KEY_ORIGIN, canonicalOrigin).commit();
        } catch (RuntimeException e) {
            return false;
        }
    }

}
