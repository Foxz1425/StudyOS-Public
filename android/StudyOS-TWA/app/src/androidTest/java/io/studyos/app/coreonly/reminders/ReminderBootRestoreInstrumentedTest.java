// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import android.app.AlarmManager;
import android.content.Context;
import android.content.Intent;
import android.os.ParcelFileDescriptor;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import io.studyos.app.bells.ReminderPermissions;
import io.studyos.app.bells.ReminderRuntime;

import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.ByteArrayOutputStream;
import java.io.FileInputStream;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

/**
 * Instrumented assertion for the BOOT_COMPLETED restore chain without rebooting:
 * lifecycle broadcast -> ReminderIntegration.restore -> D4 reconcile(true) -> D3 applyPlan, and
 * the persisted periodic JobScheduler job being re-asserted if it was dropped.
 *
 * <p>A real reboot/unlock verification remains the manual two-step
 * {@link ReminderRebootInstrumentedTest}; this test proves the same restore path rebuilds future
 * alarms and the periodic job from persisted state after they were cleared, with no Activity or
 * WebView running.
 *
 * <p>The D4/D3 scenario runs on the main thread, exactly like the production bridge/restore/alarm
 * entry points. If it ran on the instrumentation thread while the real periodic JobService ran
 * its own 401 handling on the main thread, the engine monitor and ReminderRuntime lock could be
 * acquired in opposite orders between the two test-injected threads (an ABBA that cannot happen
 * in production because all D4/D3 mutations are serialized on the main thread).
 */
@RunWith(AndroidJUnit4.class)
public class ReminderBootRestoreInstrumentedTest {

    @Test
    public void bootCompletedRestoreRearmsFutureAlarmsAndRecreatesThePeriodicJob() throws Exception {
        final Context app = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderIntegration.install(app);
        String pkg = app.getPackageName();
        shell("appops set " + pkg + " SCHEDULE_EXACT_ALARM allow");
        Thread.sleep(300L);
        AlarmManager alarmManager = app.getSystemService(AlarmManager.class);
        assertTrue("exact alarm access is needed to seed a future real reminder",
                alarmManager != null && ReminderPermissions.exactAlarmsAllowed(app));

        final Throwable[] failure = new Throwable[1];
        InstrumentationRegistry.getInstrumentation().runOnMainSync(new Runnable() {
            @Override
            public void run() {
                try {
                    runBootScenarioOnMain(app);
                } catch (Throwable t) {
                    failure[0] = t;
                }
            }
        });
        if (failure[0] instanceof AssertionError) throw (AssertionError) failure[0];
        if (failure[0] instanceof Exception) throw (Exception) failure[0];
        if (failure[0] != null) throw new RuntimeException(failure[0]);
    }

    private static void runBootScenarioOnMain(Context app) throws Exception {
        ReminderDeviceCredentialStore store = ReminderIntegration.credentials();
        assertNotNull(store);
        assertNotNull(ReminderIntegration.currentEngine());

        // Isolated seed: no previous account plan, credential, job or alarm.
        ReminderIntegration.currentEngine().clearAccount(System.currentTimeMillis());
        ReminderRuntime.cancelAll(app);
        ReminderRefreshScheduler.cancel(app);
        store.clearToken();

        StringBuilder tokenBuilder = new StringBuilder("srd_");
        for (int i = 0; i < 43; i++) tokenBuilder.append((char) ('a' + (i % 26)));
        String token = tokenBuilder.toString();
        long now = System.currentTimeMillis();
        long expiry = now + 30L * 24L * 60L * 60L * 1000L;
        assertTrue(store.saveCredential(token, expiry));
        assertTrue(ReminderRefreshScheduler.ensureScheduled(app));

        long start = now + 2L * 60L * 60L * 1000L;
        long end = start + 50L * 60L * 1000L;
        long coverageEnd = now + 14L * 24L * 60L * 60L * 1000L;
        io.studyos.app.reminders.sync.ReminderSyncEngine.SyncResult seeded =
                ReminderIntegration.acceptBackgroundSnapshot(
                        snapshot(now, coverageEnd, start, end), now, token, expiry);
        assertNotNull("seed snapshot must be accepted", seeded);
        assertTrue("seed snapshot must be accepted", seeded.accepted);
        assertEquals("seed must schedule one future real reminder", 1,
                ReminderRuntime.getStatus(app).getInt("pendingCount"));
        assertTrue(ReminderRefreshScheduler.isScheduled(app));

        // Simulate the volatile state lost across reboot while persisted D4 state, encrypted
        // credential and the pending JobScheduler job survive (the job itself is then dropped
        // to prove the boot restore re-asserts it).
        ReminderRuntime.cancelAll(app);
        ReminderRefreshScheduler.cancel(app);
        assertEquals(0, ReminderRuntime.getStatus(app).getInt("pendingCount"));
        assertFalse(ReminderRefreshScheduler.isScheduled(app));

        // What ReminderLifecycleReceiver does after BOOT_COMPLETED (delivered after unlock):
        ReminderRuntime.handleLifecycleBroadcast(app, Intent.ACTION_BOOT_COMPLETED);

        assertEquals("future alarms must be rebuilt from the persisted D4 snapshot", 1,
                ReminderRuntime.getStatus(app).getInt("pendingCount"));
        assertTrue("the persisted periodic refresh job must exist after boot restore",
                ReminderRefreshScheduler.isScheduled(app));
        JSONObject restore = ReminderRuntime.getStatus(app).getJSONObject("lastRestore");
        assertEquals(Intent.ACTION_BOOT_COMPLETED, restore.getString("reason"));
        assertTrue(restore.getBoolean("delegatePresent"));

        // Leave the shared application state clean.
        ReminderIntegration.currentEngine().clearAccount(System.currentTimeMillis());
        ReminderRuntime.cancelAll(app);
        store.clearAll();
        ReminderRefreshScheduler.cancel(app);
    }

    private static String snapshot(long now, long coverageEnd, long start, long end) {
        String occurrence = "session:801";
        return "{"
                + "\"schema\":1,"
                + "\"accountScope\":\"account:7\","
                + "\"planVersion\":\"v1-stage1-boot-restore\","
                + "\"generatedAt\":\"" + iso(now) + "\","
                + "\"coverageStart\":\"" + iso(now - 60_000L) + "\","
                + "\"coverageEnd\":\"" + iso(coverageEnd) + "\","
                + "\"occurrences\":[{\"occurrenceId\":\"" + occurrence
                + "\",\"startAt\":\"" + iso(start) + "\",\"endAt\":\"" + iso(end)
                + "\",\"subject\":\"数学\",\"teacher\":null,\"topic\":\"函数\","
                + "\"actionText\":\"先读题干。\"}],"
                + "\"events\":[{\"occurrenceId\":\"" + occurrence
                + "\",\"eventType\":\"class_start\",\"triggerAt\":\"" + iso(start)
                + "\",\"version\":\"\",\"title\":\"数学 · 先读题干。\",\"body\":\"10:00–10:50 上课。\","
                + "\"targetOccurrenceId\":\"" + occurrence + "\"}]"
                + "}";
    }

    private static String iso(long millis) {
        SimpleDateFormat format = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US);
        format.setTimeZone(TimeZone.getTimeZone("UTC"));
        return format.format(new Date(millis));
    }

    private static String shell(String command) {
        ParcelFileDescriptor pfd = InstrumentationRegistry.getInstrumentation()
                .getUiAutomation().executeShellCommand(command);
        try (FileInputStream in = new FileInputStream(pfd.getFileDescriptor())) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[1024];
            int read;
            while ((read = in.read(buffer)) > 0) out.write(buffer, 0, read);
            return out.toString("UTF-8");
        } catch (Exception e) {
            throw new RuntimeException("shell failed: " + command, e);
        } finally {
            try {
                pfd.close();
            } catch (Exception ignored) {
                // best effort
            }
        }
    }
}
