// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.app.job.JobInfo;
import android.app.job.JobScheduler;
import android.content.ComponentName;
import android.content.Context;
import android.util.Log;

/**
 * Fixed-id, persisted periodic JobScheduler entry (every 6 hours, any network). No WorkManager or
 * other dependency is used. {@link #ensureScheduled(Context)} is idempotent and never replaces an
 * already-pending job, so calling it on foreground start does not reset the period.
 */
public final class ReminderRefreshScheduler {
    private ReminderRefreshScheduler() {}

    private static final String TAG = "StudyOSReminders";
    public static final int JOB_ID = ReminderRefreshPolicy.JOB_ID;

    private static Context app(Context context) {
        Context app = context.getApplicationContext();
        return app == null ? context : app;
    }

    public static boolean ensureScheduled(Context context) {
        if (context == null) return false;
        Context app = app(context);
        try {
            if (ReminderBackgroundPreference.isDisabledByUser(app)) {
                ReminderBackgroundStatus.recordScheduled(app, false);
                return false;
            }
            JobScheduler scheduler = app.getSystemService(JobScheduler.class);
            if (scheduler == null) {
                ReminderBackgroundStatus.recordScheduled(app, false);
                return false;
            }
            if (scheduler.getPendingJob(JOB_ID) != null) {
                ReminderBackgroundStatus.recordScheduled(app, true);
                return true;
            }
            JobInfo job = new JobInfo.Builder(JOB_ID,
                    new ComponentName(app, ReminderRefreshJobService.class))
                    .setPeriodic(ReminderRefreshPolicy.PERIOD_MS)
                    .setPersisted(true)
                    .setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY)
                    .build();
            boolean ok = scheduler.schedule(job) == JobScheduler.RESULT_SUCCESS;
            Log.i(TAG, "D7_JOB_SCHEDULE scheduled=" + ok);
            ReminderBackgroundStatus.recordScheduled(app, ok && isScheduled(app));
            return ok;
        } catch (RuntimeException e) {
            Log.w(TAG, "D7_JOB_SCHEDULE_FAILED " + e.getClass().getSimpleName()
                    + ": " + e.getMessage());
            try {
                ReminderBackgroundStatus.recordScheduled(app, false);
            } catch (RuntimeException ignored) {
                // Recording is best effort; the schedule result is still "not scheduled".
            }
            return false;
        }
    }

    public static void cancel(Context context) {
        if (context == null) return;
        Context app = app(context);
        try {
            JobScheduler scheduler = app.getSystemService(JobScheduler.class);
            if (scheduler != null) scheduler.cancel(JOB_ID);
        } catch (RuntimeException ignored) {
            // Nothing else to cancel; the credential is cleared independently.
        } finally {
            ReminderBackgroundStatus.recordScheduled(app, false);
        }
    }

    public static boolean isScheduled(Context context) {
        if (context == null) return false;
        try {
            Context app = app(context);
            JobScheduler scheduler = app.getSystemService(JobScheduler.class);
            return scheduler != null && scheduler.getPendingJob(JOB_ID) != null;
        } catch (RuntimeException e) {
            return false;
        }
    }
}
