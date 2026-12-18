// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assume.assumeTrue;

import android.content.Context;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

/**
 * Manual two-step reboot check (run seedForReboot, run {@code adb reboot}, wait for boot, then
 * verifyAfterReboot in a *separate* instrumentation invocation). The methods are deliberately not
 * ordered in the same invocation: the point is to prove the periodic job, the D4 plan and the D3
 * alarm survive a real device reboot without the Activity/WebView running. Both methods are
 * skipped in an ordinary suite run unless {@code -e d7reboot seed|verify} is passed, so the
 * normal instrumentation suite never depends on the order of a manual reboot step.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderRebootInstrumentedTest {

    @Test
    public void seedForReboot() throws Exception {
        assumeTrue("manual reboot step",
                "seed".equals(InstrumentationRegistry.getArguments().getString("d7reboot")));
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderIntegration.install(context);
        ReminderDeviceCredentialStore store = ReminderIntegration.credentials();
        assertNotNull(store);
        assertNotNull(ReminderIntegration.currentEngine());

        ReminderIntegration.currentEngine().clearAccount(System.currentTimeMillis());
        ReminderRuntimeAccess.cancelAll(context);
        store.clearToken();
        ReminderRefreshScheduler.cancel(context);

        StringBuilder tokenBuilder = new StringBuilder("srd_");
        for (int i = 0; i < 43; i++) tokenBuilder.append((char) ('a' + (i % 26)));
        String token = tokenBuilder.toString();
        long now = System.currentTimeMillis();
        assertTrue(store.saveCredential(token, now + 30L * 24L * 60L * 60L * 1000L));
        assertTrue(ReminderRefreshScheduler.ensureScheduled(context));

        long start = now + 2L * 60L * 60L * 1000L;
        long end = start + 50L * 60L * 1000L;
        long coverageEnd = now + 14L * 24L * 60L * 60L * 1000L;
        assertNotNull(ReminderIntegration.acceptBackgroundSnapshot(
                snapshot(now, coverageEnd, start, end), now, token,
                now + 30L * 24L * 60L * 60L * 1000L));
        assertEquals("account:7", ReminderIntegration.currentEngine().snapshotState().accountScope);
        assertEquals(1, ReminderRuntimeAccess.status(context).getInt("pendingCount"));
    }

    @Test
    public void verifyAfterReboot() throws Exception {
        assumeTrue("manual reboot step",
                "verify".equals(InstrumentationRegistry.getArguments().getString("d7reboot")));
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderIntegration.install(context);
        ReminderDeviceCredentialStore store = ReminderIntegration.credentials();
        assertNotNull(store);
        assertNotNull(ReminderIntegration.currentEngine());

        // The D4 state file survived; the Keystore-backed credential survived; the persisted
        // JobScheduler job survived; the D3 BOOT_COMPLETED restore re-armed the alarm from D4.
        assertEquals("account:7", ReminderIntegration.currentEngine().snapshotState().accountScope);
        assertTrue(store.hasCredential());
        assertEquals(1, ReminderIntegration.currentEngine().snapshotState().occurrences.size());
        assertTrue(ReminderRefreshScheduler.isScheduled(context));
        long deadline = System.currentTimeMillis() + 30_000L;
        JSONObject status = ReminderRuntimeAccess.status(context);
        while (status.getInt("pendingCount") < 1 && System.currentTimeMillis() < deadline) {
            Thread.sleep(500L);
            status = ReminderRuntimeAccess.status(context);
        }
        assertEquals(1, status.getInt("pendingCount"));
        assertEquals("account:7", ReminderIntegration.currentEngine().snapshotState().accountScope);

        // Leave the isolated test device/app data clean.
        ReminderIntegration.currentEngine().clearAccount(System.currentTimeMillis());
        ReminderRuntimeAccess.cancelAll(context);
        store.clearAll();
        ReminderRefreshScheduler.cancel(context);
    }

    /** Tiny indirection so the seed can use ReminderIntegration's package-private composition. */
    private static final class ReminderRuntimeAccess {
        static JSONObject status(Context context) throws Exception {
            return io.studyos.app.bells.ReminderRuntime.getStatus(context);
        }

        static void cancelAll(Context context) {
            io.studyos.app.bells.ReminderRuntime.cancelAll(context);
        }
    }

    private static String snapshot(long now, long coverageEnd, long start, long end) {
        String occurrence = "session:801";
        return "{"
                + "\"schema\":1,"
                + "\"accountScope\":\"account:7\","
                + "\"planVersion\":\"v1-d7-reboot\","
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
}
