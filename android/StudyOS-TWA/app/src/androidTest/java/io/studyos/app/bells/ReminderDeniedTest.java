package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import android.app.AlarmManager;
import android.app.NotificationManager;
import android.content.Context;
import android.os.ParcelFileDescriptor;
import android.util.Log;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.ByteArrayOutputStream;
import java.io.FileInputStream;
import java.util.Collections;

/**
 * Run only after revoking POST_NOTIFICATIONS for the app, so the instrumentation process starts
 * and stays alive with notifications denied:
 *
 * <pre>
 *   adb shell pm revoke io.studyos.app android.permission.POST_NOTIFICATIONS
 *   adb shell am instrument -w -e class io.studyos.app.bells.ReminderDeniedTest \
 *       io.studyos.app.test/androidx.test.runner.AndroidJUnitRunner
 *   adb shell pm grant io.studyos.app android.permission.POST_NOTIFICATIONS
 * </pre>
 *
 * <p>Changing the POST_NOTIFICATION app-op alone is not usable on Android 15: a granted runtime
 * permission overrides the app-op back to allow (verified on the API 35 emulator), and pm revoke
 * kills a running app, so denial is exercised in its own process run.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderDeniedTest {
    private static final String TAG = "ReminderD3Test";

    private Context context;
    private NotificationManager notificationManager;

    @Before
    public void setUp() throws Exception {
        context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        notificationManager = context.getSystemService(NotificationManager.class);
        shell("appops set " + context.getPackageName() + " SCHEDULE_EXACT_ALARM allow");
        Thread.sleep(350L);
        AlarmManager manager = context.getSystemService(AlarmManager.class);
        assertTrue("exact alarm access is needed for this denial test", manager.canScheduleExactAlarms());
        ReminderRuntime.resetForTests(context);
    }

    @Test
    public void deniedPermissionSchedulesButSuppressesSoundAndIsQueryable() throws Exception {
        assertFalse("run this class only after pm revoke POST_NOTIFICATIONS",
                ReminderPermissions.notificationsEnabled(context));
        long now = System.currentTimeMillis();
        ReminderEvent event = new ReminderEvent("acct-test", "v1", "940001",
                ReminderType.CLASS_START, now + 4000L, now + 4000L, now + 4000L + 45L * 60_000L,
                "物理", "", "力学", "完成一道受力分析");
        ReminderPlan plan = new ReminderPlan("acct-test", "v1", now, now - 60_000L,
                now + 24L * 60L * 60_000L, Collections.singletonList(event));
        ReminderRuntime.install(context, new PlanTruthProvider() {
            @Override
            public ReminderPlan currentPlan() {
                return plan;
            }
        }, new ReminderRestoreDelegate() {
            @Override
            public void restoreReminders(Context c, String reason) {
                // Not needed for this denial test.
            }
        });

        JSONObject status = ReminderRuntime.getStatus(context);
        assertFalse(status.getBoolean("notificationsEnabled"));
        assertFalse(status.getBoolean("postNotificationsGranted"));
        JSONArray gaps = status.getJSONArray("gaps");
        boolean hasPost = false;
        boolean hasAppDisabled = false;
        for (int i = 0; i < gaps.length(); i++) {
            String gap = gaps.getString(i);
            if (ReminderPermissions.GAP_POST_NOTIFICATIONS.equals(gap)) hasPost = true;
            if (ReminderPermissions.GAP_APP_NOTIFICATIONS_DISABLED.equals(gap)) hasAppDisabled = true;
        }
        assertTrue("permission gap must be queryable", hasPost);
        assertTrue("disabled app notifications must be queryable", hasAppDisabled);
        Log.i(TAG, "DENIED_GAPS " + gaps);

        ReminderApplyResult result = ReminderRuntime.applyPlan(context, plan);
        assertTrue("alarm registration is independent of notification permission", result.planAccepted);
        assertEquals(1, result.coreScheduled);
        assertTrue(result.permissionGaps.contains(ReminderPermissions.GAP_POST_NOTIFICATIONS));
        assertTrue(result.permissionGaps.contains(ReminderPermissions.GAP_APP_NOTIFICATIONS_DISABLED));

        JSONObject dispatch = waitForDispatch(20_000L);
        assertNotNull("alarm must still be triggered by the system", dispatch);
        assertEquals("SUPPRESSED_NOTIFICATIONS_DISABLED", dispatch.getString("outcome"));
        assertEquals(0, dispatch.getLong("postedAtEpochMs"));
        assertTrue("suppressed outcome must record receiver latency", dispatch.getLong("latencyMs") >= 0L);
        assertEquals(0, ReminderRuntime.getStatus(context).getInt("pendingCount"));
        try {
            int active = notificationManager.getActiveNotifications().length;
            assertEquals("no notification may be posted without permission", 0, active);
        } catch (SecurityException ignored) {
            // Reading active notifications may itself require permission on some builds; absence of
            // a postedAt timestamp and the SUPPRESSED outcome are the primary evidence.
        }
        Log.i(TAG, "DENIED_DISPATCH outcome=SUPPRESSED_NOTIFICATIONS_DISABLED latencyMs="
                + dispatch.getLong("latencyMs"));
    }

    private JSONObject waitForDispatch(long timeoutMs) throws Exception {
        long deadline = System.currentTimeMillis() + timeoutMs;
        while (System.currentTimeMillis() < deadline) {
            JSONObject status = ReminderRuntime.getStatus(context);
            if (!status.isNull("lastDispatch")) return status.getJSONObject("lastDispatch");
            Thread.sleep(50L);
        }
        return null;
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
