package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.Manifest;
import android.app.AlarmManager;
import android.app.Notification;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.os.Bundle;
import android.os.ParcelFileDescriptor;
import android.service.notification.StatusBarNotification;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import io.studyos.app.MainActivity;

import org.json.JSONObject;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.ByteArrayOutputStream;
import java.io.FileInputStream;
import java.util.Arrays;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;

/**
 * Instrumentation tests on an isolated emulator for the instant test, delayed test, click
 * resolution and self-report ledger. The delayed test uses the real AlarmManager ->
 * ReminderTestReceiver -> NotificationManager path (one 15 s wait) and never touches a real
 * reminder plan/ledger.
 *
 * <p>Not run in this stage if no emulator/device is available; compile-checked with
 * {@code compileDebugAndroidTestJavaWithJavac}.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderTestSchedulerInstrumentedTest {
    private static final Set<String> TEST_FIELDS = new HashSet<>(Arrays.asList(
            "pending", "delayedAtEpochMs", "delaySeconds", "lastKind", "planAtEpochMs",
            "triggerAtEpochMs", "postedAtEpochMs", "systemActiveAtEpochMs",
            "userSawAtEpochMs", "userHeardAtEpochMs", "clickAtEpochMs", "clickTarget",
            "outcome", "notificationId", "tag"));

    private Context context;
    private NotificationManager notificationManager;
    private AlarmManager alarmManager;

    @Before
    public void setUp() throws Exception {
        context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        notificationManager = context.getSystemService(NotificationManager.class);
        alarmManager = context.getSystemService(AlarmManager.class);
        grantPermissions(context);
        ReminderTestScheduler.resetForTests(context);
        ReminderRuntime.resetForTests(context);
        ReminderTestScheduler.resetForTests(context);
    }

    @After
    public void tearDown() throws Exception {
        if (context != null) {
            ReminderTestScheduler.resetForTests(context);
            ReminderRuntime.resetForTests(context);
        }
    }

    @Test
    public void instantTestPostsLabelledPrivacySafeNotificationRecordsTimelineAndNeedsExplicitAck()
            throws Exception {
        JSONObject realBefore = ReminderRuntime.getStatus(context);
        assertEquals(0, realBefore.getInt("pendingCount"));
        assertEquals(0, realBefore.getInt("handledCount"));

        assertEquals(ReminderTestScheduler.OUTCOME_POSTED,
                ReminderTestScheduler.instantTest(context, ReminderType.CLASS_START));
        StatusBarNotification core =
                waitForActive(ReminderChannels.PREVIEW_NOTIFICATION_ID,
                        ReminderChannels.PREVIEW_TAG_CORE, 3000L);
        assertNotNull("instant core test must post on the preview tag/id", core);
        assertTestNotification(core.getNotification(),
                ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.CLASS_START));

        Map<String, Object> status = ReminderTestScheduler.status(context);
        assertEquals(TEST_FIELDS, status.keySet());
        assertEquals(Boolean.FALSE, status.get("pending"));
        assertNull(status.get("delayedAtEpochMs"));
        assertNull(status.get("delaySeconds"));
        assertEquals(ReminderTestScheduler.KIND_INSTANT, status.get("lastKind"));
        long planAt = longValue(status, "planAtEpochMs");
        long triggerAt = longValue(status, "triggerAtEpochMs");
        long postedAt = longValue(status, "postedAtEpochMs");
        long systemActiveAt = longValue(status, "systemActiveAtEpochMs");
        assertTrue(planAt > 0L);
        assertTrue(triggerAt >= planAt);
        assertTrue(postedAt >= triggerAt);
        assertTrue("systemActiveAt must come from getActiveNotifications",
                systemActiveAt >= postedAt);
        assertNull("seen must stay null before self-report", status.get("userSawAtEpochMs"));
        assertNull("heard must stay null before self-report", status.get("userHeardAtEpochMs"));
        assertNull(status.get("clickAtEpochMs"));
        assertNull(status.get("clickTarget"));
        assertEquals(ReminderTestScheduler.OUTCOME_POSTED, status.get("outcome"));
        assertEquals(Integer.valueOf(7302), status.get("notificationId"));
        assertEquals(ReminderChannels.PREVIEW_TAG_CORE, status.get("tag"));

        JSONObject realAfter = ReminderRuntime.getStatus(context);
        assertEquals("instant test must not touch real pending alarms", 0,
                realAfter.getInt("pendingCount"));
        assertEquals("instant test must not touch the handled ledger", 0,
                realAfter.getInt("handledCount"));

        // Explicit self-report only; first timestamp is kept.
        assertEquals("recorded", ReminderTestScheduler.recordTestAck(context, "seen"));
        long sawAt = longValue(ReminderTestScheduler.status(context), "userSawAtEpochMs");
        assertNull(ReminderTestScheduler.status(context).get("userHeardAtEpochMs"));
        assertEquals("recorded", ReminderTestScheduler.recordTestAck(context, "seen"));
        assertEquals(sawAt, longValue(ReminderTestScheduler.status(context), "userSawAtEpochMs"));
        assertEquals("recorded", ReminderTestScheduler.recordTestAck(context, "heard"));
        assertTrue(longValue(ReminderTestScheduler.status(context), "userHeardAtEpochMs")
                >= sawAt);
        assertEquals("invalid_field", ReminderTestScheduler.recordTestAck(context, "clicked"));
        assertEquals("invalid_field", ReminderTestScheduler.recordTestAck(context, null));

        // Click routing: only our PendingIntent extras count; stale plan ids do not record.
        String planId = ReminderTestScheduler.lastPlanIdForTests(context);
        assertNotNull(planId);
        Intent stale = testClickIntent("old-plan-id");
        assertEquals(ReminderTestScheduler.remindersUrl(),
                ReminderTestScheduler.resolveClickUrl(context, stale));
        assertNull("stale test click must not be attributed to the current test",
                ReminderTestScheduler.status(context).get("clickAtEpochMs"));

        Intent click = testClickIntent(planId);
        assertEquals(ReminderTestScheduler.remindersUrl(),
                ReminderTestScheduler.resolveClickUrl(context, click));
        Map<String, Object> clicked = ReminderTestScheduler.status(context);
        long clickAt = longValue(clicked, "clickAtEpochMs");
        assertEquals(ReminderTestScheduler.CLICK_TARGET, clicked.get("clickTarget"));
        assertEquals("second click keeps first timestamp", ReminderTestScheduler.remindersUrl(),
                ReminderTestScheduler.resolveClickUrl(context, click));
        assertEquals(clickAt, longValue(ReminderTestScheduler.status(context), "clickAtEpochMs"));

        // Real reminder intents and unrelated intents are left to existing routing.
        assertNull(ReminderTestScheduler.resolveClickUrl(context,
                new Intent().putExtra(ReminderRuntime.EXTRA_EVENT_KEY, "real-event-key")));
        assertNull(ReminderTestScheduler.resolveClickUrl(context, null));
        assertNull(ReminderTestScheduler.resolveClickUrl(context, new Intent(Intent.ACTION_MAIN)));
        Intent missingTarget = testClickIntent(planId);
        missingTarget.removeExtra(ReminderTestScheduler.EXTRA_TEST_TARGET);
        assertNull(ReminderTestScheduler.resolveClickUrl(context, missingTarget));

        // An auxiliary instant test replaces the last result and resets self-report fields.
        assertEquals(ReminderTestScheduler.OUTCOME_POSTED,
                ReminderTestScheduler.instantTest(context, ReminderType.WRAP_UP));
        StatusBarNotification aux =
                waitForActive(ReminderChannels.PREVIEW_NOTIFICATION_ID,
                        ReminderChannels.PREVIEW_TAG_AUX, 3000L);
        assertNotNull("instant aux test must post on the aux preview tag/id", aux);
        assertTestNotification(aux.getNotification(),
                ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.WRAP_UP));
        Map<String, Object> fresh = ReminderTestScheduler.status(context);
        assertEquals(ReminderTestScheduler.KIND_INSTANT, fresh.get("lastKind"));
        assertNull(fresh.get("userSawAtEpochMs"));
        assertNull(fresh.get("userHeardAtEpochMs"));
        assertNull(fresh.get("clickAtEpochMs"));
        assertEquals(ReminderChannels.PREVIEW_TAG_AUX, fresh.get("tag"));

        JSONObject realEnd = ReminderRuntime.getStatus(context);
        assertEquals(0, realEnd.getInt("pendingCount"));
        assertEquals(0, realEnd.getInt("handledCount"));
    }

    @Test
    public void delayedTestSchedulesExactAlarmPostsOnceAndCancelOrStaleDeliveryIsIgnored()
            throws Exception {
        assertEquals("unsupported_delay", ReminderTestScheduler.scheduleDelayed(context, 20));
        assertFalse(ReminderTestScheduler.status(context).get("pending").equals(Boolean.TRUE));

        long before = System.currentTimeMillis();
        assertEquals("scheduled", ReminderTestScheduler.scheduleDelayed(context, 15));
        long after = System.currentTimeMillis();
        Map<String, Object> scheduled = ReminderTestScheduler.status(context);
        assertEquals(TEST_FIELDS, scheduled.keySet());
        assertEquals(Boolean.TRUE, scheduled.get("pending"));
        assertEquals(Integer.valueOf(15), scheduled.get("delaySeconds"));
        long targetAt = longValue(scheduled, "delayedAtEpochMs");
        assertTrue("target must be ~15s after the schedule request",
                targetAt >= before + 15_000L && targetAt <= after + 15_000L);
        assertEquals(ReminderTestScheduler.KIND_DELAYED, scheduled.get("lastKind"));
        assertEquals(targetAt, longValue(scheduled, "triggerAtEpochMs"));
        assertTrue(longValue(scheduled, "planAtEpochMs") <= targetAt);
        assertNull(scheduled.get("postedAtEpochMs"));
        assertNull(scheduled.get("systemActiveAtEpochMs"));
        assertNull(scheduled.get("userSawAtEpochMs"));
        assertNull(scheduled.get("userHeardAtEpochMs"));
        assertNull(scheduled.get("outcome"));
        assertEquals(Integer.valueOf(7303), scheduled.get("notificationId"));
        assertEquals(ReminderTestScheduler.DELAYED_TAG, scheduled.get("tag"));
        assertNull("delayed test must not post before its trigger",
                findActive(ReminderTestScheduler.DELAYED_NOTIFICATION_ID,
                        ReminderTestScheduler.DELAYED_TAG));
        assertEquals("test-ack before delivery has nothing to confirm",
                "no_test", ReminderTestScheduler.recordTestAck(context, "seen"));

        Intent captured = ReminderTestScheduler.pendingAlarmIntentForTests(context);
        assertNotNull(captured);
        assertEquals(ReminderTestScheduler.ACTION_TEST_ALARM, captured.getAction());
        assertTrue(alarmManager.canScheduleExactAlarms());

        StatusBarNotification delayed =
                waitForActive(ReminderTestScheduler.DELAYED_NOTIFICATION_ID,
                        ReminderTestScheduler.DELAYED_TAG, 25_000L);
        assertNotNull("delayed test must be posted by the real exact alarm", delayed);
        assertTestNotification(delayed.getNotification(),
                ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.CLASS_START));

        Map<String, Object> done = ReminderTestScheduler.status(context);
        assertEquals(Boolean.FALSE, done.get("pending"));
        assertEquals(ReminderTestScheduler.KIND_DELAYED, done.get("lastKind"));
        assertEquals(Integer.valueOf(15), done.get("delaySeconds"));
        assertEquals("delayedAt remains the scheduled target", targetAt,
                longValue(done, "delayedAtEpochMs"));
        long triggerAt = longValue(done, "triggerAtEpochMs");
        long postedAt = longValue(done, "postedAtEpochMs");
        long systemActiveAt = longValue(done, "systemActiveAtEpochMs");
        assertTrue("alarm must not be handled before its target", triggerAt >= targetAt - 100L);
        assertTrue(postedAt >= triggerAt);
        assertTrue(systemActiveAt >= postedAt);
        assertEquals(ReminderTestScheduler.OUTCOME_POSTED, done.get("outcome"));
        assertEquals(Integer.valueOf(7303), done.get("notificationId"));
        assertEquals(ReminderTestScheduler.DELAYED_TAG, done.get("tag"));
        assertNull("seen still needs explicit self-report", done.get("userSawAtEpochMs"));
        assertNull("heard still needs explicit self-report", done.get("userHeardAtEpochMs"));
        assertEquals("recorded", ReminderTestScheduler.recordTestAck(context, "heard"));

        // Duplicate delivery of the same captured alarm must not re-post or re-trigger.
        long firstPostTime = delayed.getPostTime();
        long recordedTrigger = triggerAt;
        ReminderTestScheduler.handleAlarm(context, captured);
        StatusBarNotification again = findActive(ReminderTestScheduler.DELAYED_NOTIFICATION_ID,
                ReminderTestScheduler.DELAYED_TAG);
        assertNotNull(again);
        assertEquals("duplicate delivery must not repost", firstPostTime, again.getPostTime());
        Map<String, Object> afterDuplicate = ReminderTestScheduler.status(context);
        assertEquals(recordedTrigger, longValue(afterDuplicate, "triggerAtEpochMs"));
        assertEquals(ReminderTestScheduler.OUTCOME_POSTED, afterDuplicate.get("outcome"));
        assertNotNull(afterDuplicate.get("userHeardAtEpochMs"));

        // Delayed click records /reminders for the delayed test.
        String delayedPlanId = ReminderTestScheduler.lastPlanIdForTests(context);
        assertNotNull(delayedPlanId);
        assertEquals(ReminderTestScheduler.remindersUrl(), ReminderTestScheduler.resolveClickUrl(
                context, testClickIntent(delayedPlanId)));
        Map<String, Object> clicked = ReminderTestScheduler.status(context);
        assertNotNull(clicked.get("clickAtEpochMs"));
        assertEquals("/reminders", clicked.get("clickTarget"));

        // Cancel removes the pending alarm, pending state and delayed notification.
        assertEquals("scheduled", ReminderTestScheduler.scheduleDelayed(context, 30));
        Intent cancelledAlarm = ReminderTestScheduler.pendingAlarmIntentForTests(context);
        assertNotNull(cancelledAlarm);
        assertEquals("cancelled", ReminderTestScheduler.cancelDelayed(context));
        Map<String, Object> cancelled = ReminderTestScheduler.status(context);
        assertEquals(Boolean.FALSE, cancelled.get("pending"));
        assertEquals(ReminderTestScheduler.OUTCOME_CANCELLED, cancelled.get("outcome"));
        assertTrue(cancelled.get("userSawAtEpochMs") == null);
        assertNull("cancel must remove the delayed notification",
                findActive(ReminderTestScheduler.DELAYED_NOTIFICATION_ID,
                        ReminderTestScheduler.DELAYED_TAG));
        ReminderTestScheduler.handleAlarm(context, cancelledAlarm);
        assertNull("a cancelled alarm delivered late must not post",
                findActive(ReminderTestScheduler.DELAYED_NOTIFICATION_ID,
                        ReminderTestScheduler.DELAYED_TAG));
        Map<String, Object> afterLate = ReminderTestScheduler.status(context);
        assertEquals(ReminderTestScheduler.OUTCOME_CANCELLED, afterLate.get("outcome"));
        assertEquals(Boolean.FALSE, afterLate.get("pending"));
        assertEquals("not_scheduled", ReminderTestScheduler.cancelDelayed(context));

        // Re-scheduling replaces the prior pending test; the old alarm is stale.
        assertEquals("scheduled", ReminderTestScheduler.scheduleDelayed(context, 30));
        Intent oldAlarm = ReminderTestScheduler.pendingAlarmIntentForTests(context);
        long oldTarget = longValue(ReminderTestScheduler.status(context), "delayedAtEpochMs");
        assertEquals("scheduled", ReminderTestScheduler.scheduleDelayed(context, 60));
        Map<String, Object> replaced = ReminderTestScheduler.status(context);
        assertEquals(Boolean.TRUE, replaced.get("pending"));
        assertEquals(Integer.valueOf(60), replaced.get("delaySeconds"));
        assertTrue(longValue(replaced, "delayedAtEpochMs") > oldTarget);
        ReminderTestScheduler.handleAlarm(context, oldAlarm);
        assertEquals("stale alarm from the replaced schedule must be ignored",
                Boolean.TRUE, ReminderTestScheduler.status(context).get("pending"));
        assertEquals(Integer.valueOf(60),
                ReminderTestScheduler.status(context).get("delaySeconds"));
        assertEquals("cancelled", ReminderTestScheduler.cancelDelayed(context));
        assertNull(findActive(ReminderTestScheduler.DELAYED_NOTIFICATION_ID,
                ReminderTestScheduler.DELAYED_TAG));

        JSONObject real = ReminderRuntime.getStatus(context);
        assertEquals("test alarms must not change the real pending count", 0,
                real.getInt("pendingCount"));
        assertEquals("test alarms must not change the real handled ledger", 0,
                real.getInt("handledCount"));
        assertTrue("test alarms must not register a real AlarmClock",
                alarmManager.getNextAlarmClock() == null);
    }

    private Intent testClickIntent(String planId) {
        Intent intent = new Intent(context, MainActivity.class);
        intent.setAction(ReminderTestScheduler.ACTION_OPEN_TEST_REMINDER);
        intent.putExtra(ReminderTestScheduler.EXTRA_TEST_CLICK, true);
        intent.putExtra(ReminderTestScheduler.EXTRA_TEST_PLAN_ID, planId);
        intent.putExtra(ReminderTestScheduler.EXTRA_TEST_TARGET,
                ReminderTestScheduler.CLICK_TARGET);
        return intent;
    }

    private void assertTestNotification(Notification notification, String expectedChannel) {
        assertEquals("test notifications must use the real current channel",
                expectedChannel, notification.getChannelId());
        assertEquals(Notification.VISIBILITY_PRIVATE, notification.visibility);
        Bundle extras = notification.extras;
        String title = String.valueOf(extras.getCharSequence(Notification.EXTRA_TITLE));
        String text = String.valueOf(extras.getCharSequence(Notification.EXTRA_TEXT));
        String bigText = String.valueOf(extras.getCharSequence(Notification.EXTRA_BIG_TEXT));
        assertEquals("StudyOS · 测试提醒", title);
        assertTrue("body must be explicitly test-labelled: " + text, text.contains("【测试】"));
        assertTrue("expanded body must be test-labelled: " + bigText, bigText.contains("【测试】"));
        assertFalse("test copy must not contain course/task content", text.contains("下课"));
        assertFalse(title.contains("数学"));

        Notification publicVersion = notification.publicVersion;
        assertNotNull("privacy-safe public version is required for lock-screen redaction",
                publicVersion);
        assertEquals(Notification.VISIBILITY_PUBLIC, publicVersion.visibility);
        Bundle publicExtras = publicVersion.extras;
        String publicTitle =
                String.valueOf(publicExtras.getCharSequence(Notification.EXTRA_TITLE));
        String publicText = String.valueOf(publicExtras.getCharSequence(Notification.EXTRA_TEXT));
        assertTrue(publicTitle.contains("测试"));
        assertTrue("public version must be generic test copy", publicText.contains("【测试】"));
        assertFalse(publicText.contains("数学"));
        assertFalse(publicText.contains("下课"));
        assertFalse(publicText.contains("先做"));
        assertNotNull("public version must keep the same click target",
                publicVersion.contentIntent);

        PendingIntent click = notification.contentIntent;
        assertNotNull("test notification must have a click PendingIntent", click);
        assertTrue("click target must be an Activity PendingIntent", click.isActivity());
    }

    private static long longValue(Map<String, Object> map, String key) {
        Object value = map.get(key);
        assertNotNull(key + " must be recorded", value);
        assertTrue(key + " must be numeric", value instanceof Number);
        return ((Number) value).longValue();
    }

    private StatusBarNotification findActive(int id, String tag) {
        try {
            StatusBarNotification[] active = notificationManager.getActiveNotifications();
            if (active == null) return null;
            for (StatusBarNotification sbn : active) {
                if (sbn != null && sbn.getId() == id && tag.equals(sbn.getTag())) return sbn;
            }
        } catch (SecurityException ignored) {
            // Treated as "cannot read" by the caller.
        }
        return null;
    }

    private StatusBarNotification waitForActive(int id, String tag, long timeoutMs)
            throws Exception {
        long deadline = System.currentTimeMillis() + timeoutMs;
        while (System.currentTimeMillis() < deadline) {
            StatusBarNotification sbn = findActive(id, tag);
            if (sbn != null) return sbn;
            Thread.sleep(50L);
        }
        return null;
    }

    private static void grantPermissions(Context context) throws Exception {
        String pkg = context.getPackageName();
        shell("pm grant " + pkg + " " + Manifest.permission.POST_NOTIFICATIONS);
        shell("appops set " + pkg + " POST_NOTIFICATION allow");
        shell("appops set " + pkg + " SCHEDULE_EXACT_ALARM allow");
        Thread.sleep(250L);
        AlarmManager manager = context.getSystemService(AlarmManager.class);
        if (!manager.canScheduleExactAlarms()) {
            shell("appops set " + pkg + " SCHEDULE_EXACT_ALARM allow");
            Thread.sleep(400L);
        }
        assertTrue("exact alarm access must be available for the instrumentation run",
                manager.canScheduleExactAlarms());
        assertTrue("notification permission must be available for the instrumentation run",
                ReminderPermissions.notificationsEnabled(context));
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
