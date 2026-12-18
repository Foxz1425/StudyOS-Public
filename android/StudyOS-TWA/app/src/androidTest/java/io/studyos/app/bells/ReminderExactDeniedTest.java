package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import android.app.AlarmManager;
import android.content.Context;
import android.util.Log;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.util.Collections;

/**
 * Run only after denying the exact-alarm special access, so the process starts with it denied:
 *
 * <pre>
 *   adb shell appops set io.studyos.app SCHEDULE_EXACT_ALARM ignore
 *   adb shell am instrument -w -e class io.studyos.app.bells.ReminderExactDeniedTest \
 *       io.studyos.app.test/androidx.test.runner.AndroidJUnitRunner
 *   adb shell appops set io.studyos.app SCHEDULE_EXACT_ALARM allow
 * </pre>
 *
 * <p>Revoking this access kills a running app process, so denial is exercised in a dedicated
 * process run rather than toggled from inside the main suite.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderExactDeniedTest {
    private static final String TAG = "ReminderD3Test";

    @Test
    public void exactAlarmDeniedFailsRegistrationReportsGapAndDoesNotSchedule() throws Exception {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AlarmManager alarmManager = context.getSystemService(AlarmManager.class);
        assertFalse("run this class only after denying SCHEDULE_EXACT_ALARM app-op",
                alarmManager.canScheduleExactAlarms());
        ReminderRuntime.resetForTests(context);

        long now = System.currentTimeMillis();
        ReminderEvent event = new ReminderEvent("acct-test", "v1", "970001",
                ReminderType.CLASS_START, now + 30L * 60_000L, now + 30L * 60_000L,
                now + 75L * 60_000L, "化学", "", "化学平衡", "完成一套选择题");
        final ReminderPlan plan = new ReminderPlan("acct-test", "v1", now, now - 60_000L,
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
        assertFalse(status.getBoolean("exactAlarmsAllowed"));
        JSONArray gaps = status.getJSONArray("gaps");
        boolean hasExactGap = false;
        for (int i = 0; i < gaps.length(); i++) {
            if (ReminderPermissions.GAP_EXACT_ALARM.equals(gaps.getString(i))) hasExactGap = true;
        }
        assertTrue("exact-alarm gap must be queryable", hasExactGap);
        Log.i(TAG, "EXACT_DENIED_GAPS " + gaps);

        ReminderApplyResult result = ReminderRuntime.applyPlan(context, plan);
        assertTrue("plan itself is valid", result.planAccepted);
        assertEquals(0, result.coreScheduled);
        assertEquals(0, result.auxScheduled);
        assertEquals(1, result.failed);
        assertEquals(ReminderApplyResult.STATUS_FAILED_EXACT_PERMISSION,
                result.registrations.get(0).status);
        assertEquals(0, ReminderRuntime.getStatus(context).getInt("pendingCount"));
        Log.i(TAG, "EXACT_DENIED_RESULT status=" + result.registrations.get(0).status
                + " failed=" + result.failed + " pending=0");
    }
}
