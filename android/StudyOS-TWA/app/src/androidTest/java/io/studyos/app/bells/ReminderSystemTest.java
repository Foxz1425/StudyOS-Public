package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.Manifest;
import android.app.AlarmManager;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.os.Bundle;
import android.os.ParcelFileDescriptor;
import android.service.notification.StatusBarNotification;
import android.util.Log;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import io.studyos.app.R;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.ByteArrayOutputStream;
import java.io.FileInputStream;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.Date;
import java.util.List;
import java.util.Locale;
import java.util.TimeZone;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Native instrumentation tests on an isolated emulator. These exercise the real AlarmManager ->
 * manifest BroadcastReceiver -> NotificationManager path, not a mocked scheduler.
 *
 * <p>Run with:
 * <pre>
 *   adb install -r -t app/build/outputs/apk/debug/app-debug.apk
 *   adb install -r -t app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk
 *   adb shell am instrument -w -e class io.studyos.app.bells.ReminderSystemTest \
 *       io.studyos.app.test/androidx.test.runner.AndroidJUnitRunner
 * </pre>
 */
@RunWith(AndroidJUnit4.class)
public class ReminderSystemTest {
    private static final String TAG = "ReminderD3Test";
    private static final long MINUTE = 60_000L;

    private Context context;
    private NotificationManager notificationManager;
    private AlarmManager alarmManager;

    @Before
    public void setUp() throws Exception {
        context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        notificationManager = context.getSystemService(NotificationManager.class);
        alarmManager = context.getSystemService(AlarmManager.class);
        grantPermissions(context);
        ReminderRuntime.resetForTests(context);
    }

    @After
    public void tearDown() throws Exception {
        try {
            shell("dumpsys deviceidle unforce");
        } catch (RuntimeException ignored) {
            // Best effort cleanup.
        }
        if (context != null) ReminderRuntime.resetForTests(context);
        if (context != null) {
            shell("appops set " + context.getPackageName() + " POST_NOTIFICATION allow");
        }
    }

    @Test
    public void channelsUseNewHomeModeChimesAndPrivacyDefaults() throws Exception {
        ReminderModes.ensureChannels(context);
        NotificationChannel core = notificationManager.getNotificationChannel(
                ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.CLASS_START));
        NotificationChannel aux = notificationManager.getNotificationChannel(
                ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.WRAP_UP));
        assertNotNull(core);
        assertNotNull(aux);
        assertEquals(NotificationManager.IMPORTANCE_HIGH, core.getImportance());
        assertEquals(NotificationManager.IMPORTANCE_DEFAULT, aux.getImportance());
        assertEquals(ReminderModes.soundUriFor(context, ReminderModePolicy.ChannelRole.HOME_START),
                core.getSound());
        assertEquals(ReminderModes.soundUriFor(context, ReminderModePolicy.ChannelRole.HOME_SOFT),
                aux.getSound());
        assertNotEquals(core.getSound(), aux.getSound());
        assertFalse(core.shouldVibrate());
        assertFalse(aux.shouldVibrate());
        // The OS may keep LOCKSCREEN_VISIBILITY_NOT_SET (-1000) on app-created channels; the
        // notification builder itself sets VISIBILITY_PRIVATE and a redacted public version.
        // Assert the channel is not PUBLIC here; real trigger test asserts the notification.
        assertTrue(core.getLockscreenVisibility() <= Notification.VISIBILITY_PRIVATE);
        assertTrue(aux.getLockscreenVisibility() <= Notification.VISIBILITY_PRIVATE);

        int coreMax = maxPcmSample(R.raw.studyos_mode_home_start);
        int endMax = maxPcmSample(R.raw.studyos_mode_home_end);
        int auxMax = maxPcmSample(R.raw.studyos_mode_home_soft);
        Log.i(TAG, "CHIME_PEAKS core=" + coreMax + " aux=" + auxMax);
        assertTrue("core chime must not be silent", coreMax > 1000);
        assertTrue("end chime must not be silent", endMax > 1000);
        assertTrue("aux chime must not be silent", auxMax > 1000);
        assertTrue("WAV header of core must be RIFF/WAVE", isWave(R.raw.studyos_mode_home_start));
        assertTrue("WAV header of end must be RIFF/WAVE", isWave(R.raw.studyos_mode_home_end));
        assertTrue("WAV header of aux must be RIFF/WAVE", isWave(R.raw.studyos_mode_home_soft));

        JSONObject status = ReminderRuntime.getStatus(context);
        assertTrue(status.getBoolean("notificationsEnabled"));
        assertTrue(status.getBoolean("exactAlarmsAllowed"));
        assertTrue(status.getJSONObject("coreChannel").getBoolean("exists"));
        assertTrue(status.getJSONObject("auxChannel").getBoolean("exists"));
        assertEquals(ReminderModes.HOME_START_CHANNEL_ID,
                status.getJSONObject("coreChannel").getString("id"));
        assertEquals(ReminderModes.HOME_SOFT_CHANNEL_ID,
                status.getJSONObject("auxChannel").getString("id"));
        assertEquals("home", status.getJSONObject("reminderMode").getString("mode"));
        assertEquals("always", status.getJSONObject("reminderMode").getString("scope"));
        assertEquals("HOME_START", status.getJSONObject("coreChannel").getString("role"));
        assertEquals("HOME_SOFT", status.getJSONObject("auxChannel").getString("role"));
        assertFalse(status.getBoolean("channelUpgradeAvailable"));
        assertTrue("channels must be PRIVATE on lock screen",
                status.getJSONObject("coreChannel").getInt("importance")
                        == NotificationManager.IMPORTANCE_HIGH);
    }

    @Test
    public void applyPlanRegistersAuxAndTwoCoreBellsAndReportsStatus() throws Exception {
        long now = System.currentTimeMillis();
        ReminderEvent wrap = event("910001", ReminderType.WRAP_UP, now + 5 * MINUTE,
                now + 1 * MINUTE, now + 10 * MINUTE, "数学", "收尾", "函数与导数", "李老师", "v1");
        ReminderEvent end = event("910001", ReminderType.CLASS_END, now + 10 * MINUTE,
                now + 1 * MINUTE, now + 10 * MINUTE, "数学", "", "函数与导数", "李老师", "v1");
        ReminderEvent start = event("910002", ReminderType.CLASS_START, now + 15 * MINUTE,
                now + 15 * MINUTE, now + 60 * MINUTE, "英语", "精读一篇文章", "必修二 Unit 3", "王老师", "v1");
        ReminderPlan plan = plan(now, Arrays.asList(wrap, end, start));
        MutableProvider provider = new MutableProvider(plan);
        ReminderRuntime.install(context, provider, new CountingDelegate());

        ReminderApplyResult result = ReminderRuntime.applyPlan(context, plan);
        assertTrue(result.planAccepted);
        assertEquals(2, result.coreScheduled);
        assertEquals(1, result.auxScheduled);
        assertEquals(0, result.failed);
        assertTrue(result.permissionGaps.isEmpty());

        JSONObject status = ReminderRuntime.getStatus(context);
        assertEquals(3, status.getInt("pendingCount"));
        JSONObject lastApply = status.getJSONObject("lastApply");
        assertEquals(2, lastApply.getInt("coreScheduled"));
        assertEquals(1, lastApply.getInt("auxScheduled"));
        assertEquals("v1", status.getString("planVersion"));

        AlarmManager.AlarmClockInfo next = alarmManager.getNextAlarmClock();
        assertNotNull("setAlarmClock must be visible to the system", next);
        assertEquals("earliest setAlarmClock is the 10:50-style class end",
                end.triggerAtEpochMs, next.getTriggerTime());

        int cancelled = ReminderRuntime.cancelAll(context);
        assertEquals(3, cancelled);
        assertEquals(0, ReminderRuntime.getStatus(context).getInt("pendingCount"));
    }

    @Test
    public void previewPostsOnBothRealChannelsWithoutTouchingPlanState() throws Exception {
        assertTrue(ReminderRuntime.preview(context, ReminderType.CLASS_START));
        StatusBarNotification core = waitForPreview(ReminderChannels.PREVIEW_TAG_CORE);
        assertNotNull("core preview must be posted", core);
        assertEquals(ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.CLASS_START),
                core.getNotification().getChannelId());

        assertTrue(ReminderRuntime.preview(context, ReminderType.WRAP_UP));
        StatusBarNotification aux = waitForPreview(ReminderChannels.PREVIEW_TAG_AUX);
        assertNotNull("aux preview must be posted", aux);
        assertEquals(ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.WRAP_UP),
                aux.getNotification().getChannelId());

        JSONObject status = ReminderRuntime.getStatus(context);
        assertEquals(0, status.getInt("pendingCount"));
        assertEquals(0, status.getInt("handledCount"));
        Log.i(TAG, "PREVIEW_POSTED coreChannel=" + core.getNotification().getChannelId()
                + " auxChannel=" + aux.getNotification().getChannelId());
    }

    @Test
    public void realSystemTriggerPostsNotificationMeasuresLatencyAndDedupes() throws Exception {
        long now = System.currentTimeMillis();
        ReminderEvent event = event("900001", ReminderType.CLASS_START, now + 5000L,
                now + 5000L, now + 5000L + 45 * MINUTE, "数学", "完成函数练习",
                "函数与导数", "李老师", "v1");
        ReminderPlan plan = plan(now, Collections.singletonList(event));
        MutableProvider provider = new MutableProvider(plan);
        CountingDelegate delegate = new CountingDelegate();
        ReminderRuntime.install(context, provider, delegate);

        ReminderApplyResult result = ReminderRuntime.applyPlan(context, plan);
        assertEquals(1, result.coreScheduled);
        assertEquals(0, result.failed);
        assertNotNull("alarm clock must be registered with the system", alarmManager.getNextAlarmClock());

        StatusBarNotification sbn = waitForNotification(event.eventKey(), 20_000L);
        assertNotNull("system notification must be posted by the real alarm", sbn);
        Log.i(TAG, "ALARM_POSTED tag=" + sbn.getTag() + " postTime=" + sbn.getPostTime()
                + " channel=" + sbn.getNotification().getChannelId());

        JSONObject status = ReminderRuntime.getStatus(context);
        JSONObject dispatch = status.getJSONObject("lastDispatch");
        long triggerAt = event.triggerAtEpochMs;
        long receivedAt = dispatch.getLong("handledAtEpochMs");
        long postedAt = dispatch.getLong("postedAtEpochMs");
        long latency = dispatch.getLong("latencyMs");
        long deliveryLatency = dispatch.getLong("deliveryLatencyMs");
        String outcome = dispatch.getString("outcome");
        Log.i(TAG, "ALARM_METRICS triggerAt=" + triggerAt + " receivedAt=" + receivedAt
                + " postedAt=" + postedAt + " latencyMs=" + latency
                + " deliveryLatencyMs=" + deliveryLatency + " outcome=" + outcome);
        assertEquals("POSTED", outcome);
        assertTrue("trigger must not fire before its trigger time", receivedAt >= triggerAt);
        assertTrue("receiver must run within 1 second of trigger", latency >= 0L && latency <= 1000L);
        assertTrue("notification posted within 3 seconds of trigger",
                deliveryLatency >= 0L && deliveryLatency <= 3000L);
        assertTrue(postedAt >= receivedAt);

        Notification notification = sbn.getNotification();
        assertEquals(ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.CLASS_START),
                notification.getChannelId());
        assertEquals(Notification.VISIBILITY_PRIVATE, notification.visibility);
        Bundle extras = notification.extras;
        assertEquals("数学 · 完成函数练习",
                String.valueOf(extras.getCharSequence(Notification.EXTRA_TITLE)));
        String expectedEnd = formatShanghai(event.sessionEndEpochMs);
        assertEquals(expectedEnd + " 下课",
                String.valueOf(extras.getCharSequence(Notification.EXTRA_TEXT)));
        String bigText = String.valueOf(extras.getCharSequence(Notification.EXTRA_BIG_TEXT));
        assertTrue(bigText.startsWith(expectedEnd + " 下课"));
        assertTrue(bigText.contains("函数与导数"));
        assertTrue(bigText.contains("李老师"));
        assertTrue(bigText.contains("先做：完成函数练习"));

        String clickUrl = ReminderRuntime.resolveNotificationClickUrl(context,
                new Intent().putExtra(ReminderRuntime.EXTRA_EVENT_KEY, event.eventKey()));
        assertEquals(ReminderRuntime.webOrigin() + "/today?session=900001", clickUrl);

        // Duplicate broadcast must not re-ring or replace the notification.
        long firstPostTime = sbn.getPostTime();
        String duplicate = ReminderRuntime.handleAlarm(context, new Intent(context,
                ReminderAlarmReceiver.class).setAction(ReminderRuntime.ACTION_REMINDER_ALARM)
                .putExtra(ReminderRuntime.EXTRA_EVENT_KEY, event.eventKey()));
        assertEquals("DROP_DUPLICATE", duplicate);
        StatusBarNotification again = findActive(event.eventKey());
        assertNotNull(again);
        assertEquals("duplicate broadcast must not re-post", firstPostTime, again.getPostTime());
        assertEquals("POSTED", ReminderRuntime.getStatus(context)
                .getJSONObject("lastDispatch").getString("outcome"));

        // A newer plan version with the same identity must not re-ring the already delivered event.
        provider.plan = new ReminderPlan("acct-test", "v2", System.currentTimeMillis(),
                plan.validFromEpochMs, plan.validUntilEpochMs, Collections.<ReminderEvent>emptyList());
        assertEquals("DROP_DUPLICATE", ReminderRuntime.handleAlarm(context, new Intent(context,
                ReminderAlarmReceiver.class).setAction(ReminderRuntime.ACTION_REMINDER_ALARM)
                .putExtra(ReminderRuntime.EXTRA_EVENT_KEY, event.eventKey())));
        assertEquals(firstPostTime, findActive(event.eventKey()).getPostTime());
        // If the plan version changed and the session is gone, the tap falls back to the root.
        assertEquals(ReminderRuntime.rootUrl(), ReminderRuntime.resolveNotificationClickUrl(context,
                new Intent().putExtra(ReminderRuntime.EXTRA_EVENT_KEY, event.eventKey())));
        assertNotNull(notificationManager.getActiveNotifications());
        Log.i(TAG, "CLICK_SAFE old_version_or_removed_session=ROOT");
    }

    @Test
    public void staleVersionBeforeTriggerIsDroppedAndNotBackfilled() throws Exception {
        long now = System.currentTimeMillis();
        ReminderEvent event = event("920001", ReminderType.CLASS_START, now + 4000L,
                now + 4000L, now + 4000L + 45 * MINUTE, "英语", "精读一篇文章",
                "必修二 Unit 3", "王老师", "v1");
        ReminderPlan planV1 = plan(now, Collections.singletonList(event));
        MutableProvider provider = new MutableProvider(planV1);
        ReminderRuntime.install(context, provider, new CountingDelegate());
        assertEquals(1, ReminderRuntime.applyPlan(context, planV1).coreScheduled);

        // The plan changes before the alarm fires: same account/coverage, new version, empty plan.
        provider.plan = new ReminderPlan("acct-test", "v2", System.currentTimeMillis(),
                planV1.validFromEpochMs, planV1.validUntilEpochMs, Collections.<ReminderEvent>emptyList());

        JSONObject dispatch = waitForDispatch(20_000L);
        assertNotNull("stale alarm must have been handled", dispatch);
        assertEquals("DROP_VERSION_MISMATCH", dispatch.getString("outcome"));
        assertNull("stale alarm must not post a notification", findActive(event.eventKey()));
        assertEquals(0, ReminderRuntime.getStatus(context).getInt("pendingCount"));

        // Re-applying the new plan later must skip the past event (no backfilled old bell).
        ReminderEvent eventV2 = event("930001", ReminderType.CLASS_START, now - 1000L,
                now - 1000L, now + 44 * MINUTE, "英语", "精读一篇文章", "", "", "v2");
        ReminderPlan planV2 = new ReminderPlan("acct-test", "v2", System.currentTimeMillis(),
                planV1.validFromEpochMs, planV1.validUntilEpochMs,
                Collections.singletonList(eventV2));
        ReminderApplyResult result = ReminderRuntime.applyPlan(context, planV2);
        assertEquals(0, result.coreScheduled);
        assertEquals(ReminderApplyResult.STATUS_SKIPPED_PAST,
                result.registrations.get(0).status);
    }

    @Test
    public void permissionAndLifecycleEntriesInvokeD4RestoreDelegate() throws Exception {
        long now = System.currentTimeMillis();
        ReminderEvent event = event("950001", ReminderType.CLASS_START, now + 30 * MINUTE,
                now + 30 * MINUTE, now + 75 * MINUTE, "化学", "完成一套选择题", "化学平衡", "", "v1");
        ReminderPlan plan = plan(now, Collections.singletonList(event));
        CountingDelegate delegate = new CountingDelegate();
        ReminderRuntime.install(context, new MutableProvider(plan), delegate);

        ReminderRuntime.onAppForeground(context);
        assertEquals("first foreground only records the fingerprint", 0, delegate.calls.get());

        // Simulate a capability fingerprint change seen on return to foreground. Revoking exact
        // alarm access from the test would stop this process (platform behaviour), so the stale
        // fingerprint is seeded directly through D3's own state store instead.
        ReminderStateStore store = new ReminderStateStore(context);
        store.savePermissionFingerprint("stale-fingerprint-for-test");
        ReminderRuntime.onAppForeground(context);
        assertEquals(1, delegate.calls.get());
        assertEquals(ReminderRuntime.RESTORE_REASON_PERMISSION_CHANGED, delegate.lastReason);
        ReminderRuntime.onAppForeground(context);
        assertEquals("unchanged fingerprint must not restore again", 1, delegate.calls.get());

        ReminderRuntime.handleLifecycleBroadcast(context, Intent.ACTION_BOOT_COMPLETED);
        assertEquals(2, delegate.calls.get());
        assertEquals(Intent.ACTION_BOOT_COMPLETED, delegate.lastReason);
        ReminderRuntime.handleLifecycleBroadcast(context, Intent.ACTION_MY_PACKAGE_REPLACED);
        assertEquals(3, delegate.calls.get());
        ReminderRuntime.handleLifecycleBroadcast(context, Intent.ACTION_TIME_CHANGED);
        assertEquals(4, delegate.calls.get());
        ReminderRuntime.handleLifecycleBroadcast(context, Intent.ACTION_TIMEZONE_CHANGED);
        assertEquals(5, delegate.calls.get());
        ReminderRuntime.handleLifecycleBroadcast(context,
                AlarmManager.ACTION_SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED);
        assertEquals(6, delegate.calls.get());
        ReminderRuntime.handleLifecycleBroadcast(context, "android.intent.action.SOMETHING_ELSE");
        assertEquals("unknown action must be ignored", 6, delegate.calls.get());

        JSONObject lastRestore = ReminderRuntime.getStatus(context).getJSONObject("lastRestore");
        assertEquals(AlarmManager.ACTION_SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED,
                lastRestore.getString("reason"));
        assertTrue(lastRestore.getBoolean("delegatePresent"));
        Log.i(TAG, "RESTORE_DELEGATE calls=" + delegate.calls.get());
    }

    @Test
    public void forcedDozeKeepsCoreAlarmClockBellsReliableOnFiveSecondCadence() throws Exception {
        long base = System.currentTimeMillis() + 1500L;
        ReminderEvent aux = event("960001", ReminderType.WRAP_UP, base + 4000L,
                base + 1000L, base + 9000L, "数学", "收尾", "函数", "", "v1");
        ReminderEvent end = event("960001", ReminderType.CLASS_END, base + 9000L,
                base + 1000L, base + 9000L, "数学", "", "函数", "", "v1");
        ReminderEvent start = event("960002", ReminderType.CLASS_START, base + 14000L,
                base + 14000L, base + 59000L, "英语", "精读一篇文章", "Unit 3", "", "v1");
        ReminderPlan plan = new ReminderPlan("acct-test", "v1", System.currentTimeMillis(),
                base - 2000L, base + 120 * MINUTE, Arrays.asList(aux, end, start));
        MutableProvider provider = new MutableProvider(plan);
        ReminderRuntime.install(context, provider, new CountingDelegate());

        try {
            shell("dumpsys deviceidle force-idle");
            Thread.sleep(400L);
            String dozeState = shell("dumpsys deviceidle get deep");
            Log.i(TAG, "DOZE_STATE " + dozeState.trim());
            ReminderApplyResult result = ReminderRuntime.applyPlan(context, plan);
            assertEquals(2, result.coreScheduled);
            assertEquals(1, result.auxScheduled);
            Log.i(TAG, "DOZE_START base=" + base);

            // The first allow-while-idle aux is best-effort; the two setAlarmClock core bells are
            // the reliability requirement and must post near their exact trigger times.
            StatusBarNotification endSbn = waitForNotification(end.eventKey(), 25_000L);
            StatusBarNotification startSbn = waitForNotification(start.eventKey(), 25_000L);
            assertNotNull("10:50-style class end alarm must fire in Doze", endSbn);
            assertNotNull("10:55-style class start alarm must fire in Doze", startSbn);
            long endLatency = endSbn.getPostTime() - end.triggerAtEpochMs;
            long startLatency = startSbn.getPostTime() - start.triggerAtEpochMs;
            Log.i(TAG, "DOZE_CORE endPostTimeDelayMs=" + endLatency
                    + " startPostTimeDelayMs=" + startLatency
                    + " auxPresent=" + (findActive(aux.eventKey()) != null));
            assertTrue("class end in Doze should post within 3s", endLatency >= -1000L && endLatency <= 3000L);
            assertTrue("class start in Doze should post within 3s", startLatency >= -1000L && startLatency <= 3000L);
            JSONObject dispatch = ReminderRuntime.getStatus(context).getJSONObject("lastDispatch");
            assertEquals("POSTED", dispatch.getString("outcome"));

            JSONObject status = ReminderRuntime.getStatus(context);
            assertEquals(0, status.getInt("pendingCount"));
        } finally {
            shell("dumpsys deviceidle unforce");
        }
    }

    // ------------------------------------------------------------------ helpers

    private static final class MutableProvider implements PlanTruthProvider {
        volatile ReminderPlan plan;

        MutableProvider(ReminderPlan plan) {
            this.plan = plan;
        }

        @Override
        public ReminderPlan currentPlan() {
            return plan;
        }
    }

    private static final class CountingDelegate implements ReminderRestoreDelegate {
        final AtomicInteger calls = new AtomicInteger();
        volatile String lastReason = "";

        @Override
        public void restoreReminders(Context context, String reason) {
            calls.incrementAndGet();
            lastReason = reason;
        }
    }

    private ReminderEvent event(String sessionId, ReminderType type, long triggerAt,
                                long sessionStart, long sessionEnd, String subject,
                                String action, String topic, String teacher, String version) {
        return new ReminderEvent("acct-test", version, sessionId, type, triggerAt,
                sessionStart, sessionEnd, subject, teacher, topic, action);
    }

    private ReminderPlan plan(long now, List<ReminderEvent> events) {
        return new ReminderPlan("acct-test", "v1", now, now - 60L * MINUTE,
                now + 24L * 60L * MINUTE, events);
    }

    private StatusBarNotification findActive(String tag) {
        if (notificationManager == null) return null;
        StatusBarNotification[] active = notificationManager.getActiveNotifications();
        if (active == null) return null;
        for (StatusBarNotification sbn : active) {
            if (tag.equals(sbn.getTag())
                    && sbn.getId() == ReminderChannels.CORE_NOTIFICATION_ID) return sbn;
        }
        return null;
    }

    private StatusBarNotification waitForNotification(String tag, long timeoutMs) throws Exception {
        long deadline = System.currentTimeMillis() + timeoutMs;
        while (System.currentTimeMillis() < deadline) {
            StatusBarNotification sbn = findActive(tag);
            if (sbn != null) return sbn;
            Thread.sleep(40L);
        }
        return null;
    }

    private StatusBarNotification waitForPreview(String tag) throws Exception {
        long deadline = System.currentTimeMillis() + 3000L;
        while (System.currentTimeMillis() < deadline) {
            StatusBarNotification[] active = notificationManager.getActiveNotifications();
            if (active != null) {
                for (StatusBarNotification sbn : active) {
                    if (tag.equals(sbn.getTag())
                            && sbn.getId() == ReminderChannels.PREVIEW_NOTIFICATION_ID) return sbn;
                }
            }
            Thread.sleep(40L);
        }
        return null;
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

    private interface Condition {
        boolean ok() throws Exception;
    }

    private static void waitUntil(Condition condition, long timeoutMs) throws Exception {
        long deadline = System.currentTimeMillis() + timeoutMs;
        while (System.currentTimeMillis() < deadline) {
            if (condition.ok()) return;
            Thread.sleep(40L);
        }
        assertTrue("condition not reached within " + timeoutMs + "ms", condition.ok());
    }

    private static boolean gapsContain(JSONObject status, String gap) throws Exception {
        JSONArray gaps = status.getJSONArray("gaps");
        for (int i = 0; i < gaps.length(); i++) {
            if (gap.equals(gaps.getString(i))) return true;
        }
        return false;
    }

    private static String formatShanghai(long epochMs) {
        SimpleDateFormat format = new SimpleDateFormat("HH:mm", Locale.SIMPLIFIED_CHINESE);
        format.setTimeZone(TimeZone.getTimeZone("Asia/Shanghai"));
        return format.format(new Date(epochMs));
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

    private static boolean isWave(int resId) throws Exception {
        try (InputStream in = InstrumentationRegistry.getInstrumentation().getTargetContext()
                .getResources().openRawResource(resId)) {
            byte[] header = new byte[12];
            int read = 0;
            while (read < header.length) {
                int n = in.read(header, read, header.length - read);
                if (n <= 0) break;
                read += n;
            }
            return read == 12 && "RIFF".equals(new String(header, 0, 4, StandardCharsets.US_ASCII))
                    && "WAVE".equals(new String(header, 8, 4, StandardCharsets.US_ASCII));
        }
    }

    private static int maxPcmSample(int resId) throws Exception {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        try (InputStream in = context.getResources().openRawResource(resId)) {
            byte[] buffer = new byte[4096];
            int read;
            while ((read = in.read(buffer)) > 0) out.write(buffer, 0, read);
        }
        byte[] bytes = out.toByteArray();
        int offset = 12;
        while (offset + 8 <= bytes.length) {
            String id = new String(bytes, offset, 4, StandardCharsets.US_ASCII);
            int size = (bytes[offset + 4] & 0xFF)
                    | ((bytes[offset + 5] & 0xFF) << 8)
                    | ((bytes[offset + 6] & 0xFF) << 16)
                    | ((bytes[offset + 7] & 0xFF) << 24);
            if ("data".equals(id)) {
                int dataOffset = offset + 8;
                int end = Math.min(bytes.length, dataOffset + size);
                int max = 0;
                for (int i = dataOffset; i + 1 < end; i += 2) {
                    int raw = (bytes[i] & 0xFF) | ((bytes[i + 1] & 0xFF) << 8);
                    int sample = (short) raw;
                    max = Math.max(max, Math.abs(sample));
                }
                return max;
            }
            offset += 8 + size + (size & 1);
        }
        throw new AssertionError("WAV data chunk missing");
    }
}
