// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.content.Context;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.junit.Test;
import org.junit.runner.RunWith;

import java.util.Map;

import io.studyos.app.reminders.sync.ReminderSyncEngine;

/**
 * U4 tests for the explicit background-sync opt-out used by the device-authorization revoke
 * action: local credential, job, plan and alarms are cleared, the opt-out survives until the user
 * enables background sync again (or logs out, handled by the bridge session-ended path), and a
 * stale JobScheduler wake-up neither fetches nor reports success while disabled.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderBackgroundOptOutInstrumentedTest {

    @Test
    public void revokingLocalBackgroundClearsCredentialJobPlanAndBlocksStaleWakeups() {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderIntegration.install(context);
        ReminderBackgroundPreference.resetForTests(context);
        context.getSharedPreferences("studyos_reminder_background_status",
                Context.MODE_PRIVATE).edit().clear().apply();
        ReminderDeviceCredentialStore store = ReminderIntegration.credentials();
        ReminderSyncEngine engine = ReminderIntegration.currentEngine();
        assertNotNull(store);
        assertNotNull(engine);
        store.clearToken();
        ReminderRefreshScheduler.cancel(context);

        StringBuilder tokenBuilder = new StringBuilder("srd_");
        for (int i = 0; i < 43; i++) tokenBuilder.append((char) ('a' + (i % 26)));
        String token = tokenBuilder.toString();
        long now = System.currentTimeMillis();
        assertTrue(store.saveCredential(token, now + 24L * 60L * 60L * 1000L));
        assertTrue(ReminderRefreshScheduler.ensureScheduled(context));
        assertNotNull(context.getSystemService(android.app.job.JobScheduler.class)
                .getPendingJob(ReminderRefreshScheduler.JOB_ID));

        assertEquals("disabled", ReminderIntegration.disableBackground(context, now));
        assertTrue(ReminderBackgroundPreference.isDisabledByUser(context));
        assertNull("device credential must be cleared", store.getToken());
        assertFalse("periodic job must be cancelled", ReminderRefreshScheduler.isScheduled(context));
        assertEquals("", engine.snapshotState().accountScope);
        Map<String, Object> background = ReminderBackgroundStatus.snapshot(context, false, 0L);
        assertEquals(Boolean.TRUE, background.get("disabledByUser"));
        assertEquals(Boolean.FALSE, background.get("scheduled"));

        // A stale system wake-up must not fetch with any old credential and must not record success.
        assertFalse(ReminderRefreshRunner.run(context, now + 1_000L));
        Map<String, Object> afterRun = ReminderBackgroundStatus.snapshot(context, false, 0L);
        assertEquals("disabled_by_user", afterRun.get("lastOutcome"));
        assertNull("disabled run must not claim a successful refresh",
                afterRun.get("lastSuccessAtEpochMs"));
        assertFalse("disabled user cannot schedule the job",
                ReminderRefreshScheduler.ensureScheduled(context));

        // Explicit re-enable clears only the local opt-out; no credential is created locally.
        assertEquals("enabled", ReminderIntegration.enableBackground(context));
        assertFalse(ReminderBackgroundPreference.isDisabledByUser(context));
        assertNull(store.getToken());
        assertTrue(ReminderRefreshScheduler.ensureScheduled(context));
        ReminderRefreshScheduler.cancel(context);
    }
}
