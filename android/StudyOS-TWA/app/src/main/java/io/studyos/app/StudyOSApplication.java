// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.app.Application;

import io.studyos.app.coreonly.reminders.ReminderIntegration;

/**
 * D6 early startup. D3's alarm and boot receivers can run without an Activity, so the D4 truth
 * provider and restore delegate must be installed here rather than in MainActivity.
 */
public final class StudyOSApplication extends Application {
    @Override
    public void onCreate() {
        super.onCreate();
        // The server origin must be known before any broadcast receiver, JobService or Activity
        // can derive a URL. The saved value overrides the build-time default.
        StudyServerStore.initialize(this);
        if (!StudyServerConfig.isUserConfigured()) {
            // Fail safe after an upgrade from a build with no saved origin: do not keep ringing
            // or fetching with reminders/credentials bound to an unknown server.
            ReminderIntegration.onServerChanged(this);
        }
        StudyAppNightMode.applyStored(this);
        ReminderIntegration.install(this);
    }
}
