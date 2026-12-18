// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.app.job.JobParameters;
import android.app.job.JobService;
import android.content.Context;

import java.util.concurrent.atomic.AtomicBoolean;

/**
 * JobScheduler entry for the periodic background reminder refresh. The network work runs on a
 * worker thread; {@code Application.onCreate} has already installed the single D4/D3 composition
 * root before this service is created. Only one run may execute at a time in the process.
 */
public final class ReminderRefreshJobService extends JobService {
    private static final AtomicBoolean RUNNING = new AtomicBoolean(false);

    @Override
    public boolean onStartJob(final JobParameters params) {
        if (!RUNNING.compareAndSet(false, true)) return false;
        final Context app = getApplicationContext();
        try {
            // Application.onCreate already installed the composition root; this call is the same
            // idempotent singleton (never a second engine/store) and stays on the main thread.
            ReminderIntegration.install(app);
            Thread worker = new Thread(new Runnable() {
                @Override
                public void run() {
                    boolean retry = true;
                    try {
                        retry = ReminderRefreshRunner.run(app, System.currentTimeMillis());
                    } catch (RuntimeException e) {
                        // The runner records its own failures; never crash the job process.
                        retry = true;
                    } finally {
                        RUNNING.set(false);
                        try {
                            jobFinished(params, retry);
                        } catch (RuntimeException ignored) {
                            // Job already stopped/replaced by the system.
                        }
                    }
                }
            }, "studyos-reminder-refresh");
            worker.start();
            return true;
        } catch (RuntimeException e) {
            RUNNING.set(false);
            return false;
        }
    }

    @Override
    public boolean onStopJob(JobParameters params) {
        // Ask JobScheduler to reschedule; the local plan stays untouched.
        return true;
    }
}
