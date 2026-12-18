package io.studyos.app.bells;

import static org.junit.Assert.assertArrayEquals;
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
import android.content.Context;
import android.media.AudioAttributes;
import android.net.Uri;
import android.os.Build;
import android.os.ParcelFileDescriptor;
import android.service.notification.StatusBarNotification;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import io.studyos.app.R;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.FileInputStream;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/**
 * Real Android channel/notification coverage for the three reminder modes. Runs on an isolated
 * emulator. It checks what Android actually stores and posts (sound URI, vibration pattern,
 * channel id, AlarmManager delivery), never human hearing or the feel of a vibration.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderModesInstrumentedTest {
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
        ReminderModes.resetSelectionForTests(context);
        ReminderModes.ensureChannels(context);
    }

    @After
    public void tearDown() throws Exception {
        if (context != null) {
            ReminderRuntime.resetForTests(context);
            ReminderModes.resetSelectionForTests(context);
        }
    }

    @Test
    public void sevenModeChannelsHaveExactSoundAndVibrationAndLegacyChannelsStayUntouched()
            throws Exception {
        // Ensure an existing old-generation channel with custom-ish behaviour is present. If the
        // emulator already had one, snapshot it exactly instead; we never rewrite user settings.
        NotificationChannel oldCore = notificationManager.getNotificationChannel(
                ReminderChannels.CORE_CHANNEL_ID);
        if (oldCore == null) {
            NotificationChannel legacy = new NotificationChannel(ReminderChannels.CORE_CHANNEL_ID,
                    "保留的旧版上课铃", NotificationManager.IMPORTANCE_HIGH);
            legacy.setSound(ReminderChannels.coreSoundUri(context),
                    new AudioAttributes.Builder()
                            .setUsage(AudioAttributes.USAGE_NOTIFICATION_EVENT).build());
            legacy.enableVibration(true);
            legacy.setVibrationPattern(new long[]{0L, 90L, 70L, 90L});
            notificationManager.createNotificationChannel(legacy);
            oldCore = notificationManager.getNotificationChannel(ReminderChannels.CORE_CHANNEL_ID);
        }
        assertNotNull(oldCore);
        String oldSound = String.valueOf(oldCore.getSound());
        int oldImportance = oldCore.getImportance();
        long[] oldPattern = oldCore.getVibrationPattern();
        long now = System.currentTimeMillis();

        ReminderModes.select(context, ReminderMode.HOME, "always", now);
        for (ReminderType type : ReminderType.values()) {
            NotificationChannel channel = notificationManager.getNotificationChannel(
                    ReminderModes.channelId(ReminderModePolicy.channelRoleFor(
                            ReminderMode.HOME, type)));
            assertNotNull("home channel missing for " + type, channel);
            assertNotNull("home channel must have sound for " + type, channel.getSound());
            assertFalse("home must not vibrate for " + type, channel.shouldVibrate());
            if (type == ReminderType.CLASS_START) {
                assertEquals(ReminderModes.HOME_START_CHANNEL_ID, channel.getId());
                assertEquals(NotificationManager.IMPORTANCE_HIGH, channel.getImportance());
                assertEquals(ReminderModes.soundUriFor(context,
                        ReminderModePolicy.ChannelRole.HOME_START), channel.getSound());
            } else if (type == ReminderType.CLASS_END) {
                assertEquals(ReminderModes.HOME_END_CHANNEL_ID, channel.getId());
                assertEquals(NotificationManager.IMPORTANCE_HIGH, channel.getImportance());
                assertEquals(ReminderModes.soundUriFor(context,
                        ReminderModePolicy.ChannelRole.HOME_END), channel.getSound());
            } else {
                assertEquals(ReminderModes.HOME_SOFT_CHANNEL_ID, channel.getId());
                assertEquals(NotificationManager.IMPORTANCE_DEFAULT, channel.getImportance());
                assertEquals(ReminderModes.soundUriFor(context,
                        ReminderModePolicy.ChannelRole.HOME_SOFT), channel.getSound());
            }
        }
        assertNotEquals(
                ReminderModes.soundUriFor(context, ReminderModePolicy.ChannelRole.HOME_START),
                ReminderModes.soundUriFor(context, ReminderModePolicy.ChannelRole.HOME_END));

        ReminderModes.select(context, ReminderMode.LIBRARY, "always", now);
        for (ReminderType type : ReminderType.values()) {
            ReminderModePolicy.ChannelRole role =
                    ReminderModePolicy.channelRoleFor(ReminderMode.LIBRARY, type);
            NotificationChannel channel = notificationManager.getNotificationChannel(
                    ReminderModes.channelId(role));
            assertNotNull("library channel missing for " + type, channel);
            assertNull("library channel must never have a sound for " + type,
                    channel.getSound());
            assertTrue(channel.getImportance() > NotificationManager.IMPORTANCE_NONE);
            if (role == ReminderModePolicy.ChannelRole.LIBRARY_DOUBLE) {
                assertEquals(ReminderModes.LIBRARY_DOUBLE_CHANNEL_ID, channel.getId());
                assertTrue(channel.shouldVibrate());
                assertArrayEquals(new long[]{0L, 45L, 120L, 45L},
                        channel.getVibrationPattern());
            } else if (role == ReminderModePolicy.ChannelRole.LIBRARY_SINGLE) {
                assertEquals(ReminderModes.LIBRARY_SINGLE_CHANNEL_ID, channel.getId());
                assertTrue(channel.shouldVibrate());
                assertArrayEquals(new long[]{0L, 35L}, channel.getVibrationPattern());
            } else {
                assertEquals(ReminderModes.LIBRARY_QUIET_CHANNEL_ID, channel.getId());
                assertFalse("prep/wrap library reminders are visual only", channel.shouldVibrate());
            }
        }

        ReminderModes.select(context, ReminderMode.SILENT, "always", now);
        for (ReminderType type : ReminderType.values()) {
            NotificationChannel channel = notificationManager.getNotificationChannel(
                    ReminderModes.channelId(ReminderModePolicy.channelRoleFor(
                            ReminderMode.SILENT, type)));
            assertNotNull("silent channel missing for " + type, channel);
            assertEquals(ReminderModes.SILENT_VISUAL_CHANNEL_ID, channel.getId());
            assertNull("silent channel must never have a sound", channel.getSound());
            assertFalse("silent channel must never vibrate", channel.shouldVibrate());
            assertEquals(NotificationManager.IMPORTANCE_DEFAULT, channel.getImportance());
        }

        // The legacy v2 channel is still present with the exact same settings after all switches.
        NotificationChannel oldAfter = notificationManager.getNotificationChannel(
                ReminderChannels.CORE_CHANNEL_ID);
        assertNotNull("legacy channel must be preserved, not deleted", oldAfter);
        assertEquals(oldSound, String.valueOf(oldAfter.getSound()));
        assertEquals(oldImportance, oldAfter.getImportance());
        assertArrayEquals(oldPattern, oldAfter.getVibrationPattern());
        for (ReminderMode mode : ReminderMode.values()) {
            for (ReminderType type : ReminderType.values()) {
                String activeId = ReminderModes.channelIdFor(context, mode, type);
                assertNotEquals(ReminderChannels.CORE_CHANNEL_ID, activeId);
                assertNotEquals(ReminderChannels.AUX_CHANNEL_ID, activeId);
                assertNotEquals(ReminderChannels.LEGACY_CORE_CHANNEL_ID, activeId);
                assertNotEquals(ReminderChannels.LEGACY_AUX_CHANNEL_ID, activeId);
            }
        }
    }

    @Test
    public void modeSwitchPersistsImmediatelyAndNeverReRegistersOrPosts() throws Exception {
        long now = System.currentTimeMillis();
        long base = now + 70 * MINUTE;
        ReminderPlan plan = plan(now, Arrays.asList(
                event("992001", ReminderType.PREPARATION, base + 10 * MINUTE,
                        base + 20 * MINUTE, base + 65 * MINUTE),
                event("992001", ReminderType.CLASS_START, base + 20 * MINUTE,
                        base + 20 * MINUTE, base + 65 * MINUTE),
                event("992001", ReminderType.WRAP_UP, base + 55 * MINUTE,
                        base + 20 * MINUTE, base + 65 * MINUTE),
                event("992001", ReminderType.CLASS_END, base + 65 * MINUTE,
                        base + 20 * MINUTE, base + 65 * MINUTE),
                event("992002", ReminderType.LUNCH_END, base + 100 * MINUTE,
                        base + 105 * MINUTE, base + 150 * MINUTE)));
        ReminderRuntime.install(context, new PlanTruthProvider() {
            @Override
            public ReminderPlan currentPlan() { return plan; }
        }, null);
        ReminderApplyResult applied = ReminderRuntime.applyPlan(context, plan);
        assertTrue(applied.planAccepted);
        assertEquals(2, applied.coreScheduled);
        assertEquals(3, applied.auxScheduled);
        assertEquals(0, applied.failed);
        JSONObject before = ReminderRuntime.getStatus(context);
        assertEquals(5, before.getInt("pendingCount"));
        long firstAlarmAt = alarmManager.getNextAlarmClock().getTriggerTime();
        long lastApplyAt = before.getJSONObject("lastApply").getLong("appliedAtEpochMs");
        int activeBefore = notificationManager.getActiveNotifications().length;

        assertTrue(ReminderModes.select(context, "library", "today", now));
        ReminderModes.State library = ReminderModes.current(context, now);
        assertEquals(ReminderMode.LIBRARY, library.mode);
        assertEquals("today", library.scope);
        assertTrue(library.expiresAtEpochMs > now);
        assertEquals(ReminderModePolicy.nextShanghaiBoundary(now), library.expiresAtEpochMs);

        JSONObject after = ReminderRuntime.getStatus(context);
        assertEquals("D3 plan must not be re-applied or duplicated", 5,
                after.getInt("pendingCount"));
        assertEquals("alarm timing must not move on mode switch",
                firstAlarmAt, alarmManager.getNextAlarmClock().getTriggerTime());
        assertEquals("no notification may be posted by a switch",
                activeBefore, notificationManager.getActiveNotifications().length);
        assertEquals("mode switch must not invoke applyPlan",
                lastApplyAt, after.getJSONObject("lastApply").getLong("appliedAtEpochMs"));
        JSONObject mode = after.getJSONObject("reminderMode");
        assertEquals("library", mode.getString("mode"));
        assertEquals("today", mode.getString("scope"));
        assertEquals(library.expiresAtEpochMs, mode.getLong("expiresAtEpochMs"));
        assertEquals("LIBRARY_DOUBLE", after.getJSONObject("coreChannel").getString("role"));
        assertEquals("LIBRARY_QUIET", after.getJSONObject("auxChannel").getString("role"));
        assertFalse(after.getJSONObject("coreChannel").getBoolean("soundPresent"));
        assertTrue(after.getJSONObject("coreChannel").getBoolean("vibrates"));
        assertFalse(after.getJSONObject("auxChannel").getBoolean("soundPresent"));
        assertFalse(after.getJSONObject("auxChannel").getBoolean("vibrates"));

        // Another process reads SharedPreferences from disk; no in-memory cache is involved.
        assertEquals("library", ReminderModes.current(context, now).mode.wireName);
        // An expired "today" selection resolves to home/always without changing the plan.
        ReminderModes.State expired = ReminderModes.current(
                context, library.expiresAtEpochMs);
        assertEquals(ReminderMode.HOME, expired.mode);
        assertEquals("always", expired.scope);
        assertTrue(expired.expiredOverride);
        assertEquals(5, ReminderRuntime.getStatus(context).getInt("pendingCount"));

        assertTrue(ReminderModes.select(context, "silent", "always", now));
        assertEquals(ReminderMode.SILENT, ReminderModes.current(
                context, now + 1_000_000_000L).mode);
        JSONObject silent = ReminderRuntime.getStatus(context);
        assertEquals("SILENT_VISUAL", silent.getJSONObject("coreChannel").getString("role"));
        assertEquals("SILENT_VISUAL", silent.getJSONObject("auxChannel").getString("role"));
        assertFalse(silent.getJSONObject("coreChannel").getBoolean("soundPresent"));
        assertFalse(silent.getJSONObject("coreChannel").getBoolean("vibrates"));
        assertEquals(5, silent.getInt("pendingCount"));
        assertEquals(firstAlarmAt, alarmManager.getNextAlarmClock().getTriggerTime());
        assertEquals(activeBefore, notificationManager.getActiveNotifications().length);
        ReminderRuntime.cancelAll(context);
    }

    @Test
    public void realAlarmDeliveryRoutesHomeLibraryAndSilentToTheirOwnChannels() throws Exception {
        runDelivery(ReminderMode.HOME, false);
        runDelivery(ReminderMode.LIBRARY, false);
        runDelivery(ReminderMode.SILENT, true);
    }

    private void runDelivery(ReminderMode mode, boolean singleEvent) throws Exception {
        ReminderRuntime.resetForTests(context);
        ReminderModes.resetSelectionForTests(context);
        ReminderModes.ensureChannels(context);
        long now = System.currentTimeMillis();
        assertTrue(ReminderModes.select(context, mode, "always", now));
        long base = now + 3200L;
        List<ReminderEvent> events = new ArrayList<>();
        events.add(event("994001", ReminderType.CLASS_START, base, base, base + 45 * MINUTE));
        if (!singleEvent) {
            events.add(event("994002", ReminderType.CLASS_END, base + 700L,
                    base - 45 * MINUTE, base + 700L));
            long prepAt = base + 1400L;
            events.add(event("994003", ReminderType.PREPARATION, prepAt,
                    prepAt + MINUTE, prepAt + 45 * MINUTE));
        }
        ReminderPlan plan = plan(now, events);
        ReminderRuntime.install(context, new PlanTruthProvider() {
            @Override
            public ReminderPlan currentPlan() { return plan; }
        }, null);
        ReminderApplyResult result = ReminderRuntime.applyPlan(context, plan);
        assertTrue("plan accepted in " + mode, result.planAccepted);
        assertEquals("all events registered in " + mode,
                singleEvent ? 1 : 2, result.coreScheduled);
        assertEquals(singleEvent ? 0 : 1, result.auxScheduled);
        assertEquals(0, result.failed);

        for (ReminderEvent event : events) {
            StatusBarNotification sbn = waitForEvent(event.eventKey(), 20_000L);
            assertNotNull("alarm must deliver in " + mode + " for " + event.type,
                    sbn);
            String expectedChannel = ReminderModes.channelIdFor(context, mode, event.type);
            assertEquals("delivered channel in " + mode + " for " + event.type,
                    expectedChannel, sbn.getNotification().getChannelId());
            NotificationChannel channel = notificationManager.getNotificationChannel(
                    sbn.getNotification().getChannelId());
            assertNotNull(channel);
            if (mode == ReminderMode.HOME) {
                assertNotNull("home delivery must be audible-capable", channel.getSound());
                assertFalse(channel.shouldVibrate());
            } else if (mode == ReminderMode.LIBRARY) {
                assertNull("library delivery must never use a sound channel",
                        channel.getSound());
                if (event.type == ReminderType.CLASS_START
                        || event.type == ReminderType.PREPARATION) {
                    // Library is explicitly tested for its double/single/quiet routes here.
                    if (event.type == ReminderType.CLASS_START) {
                        assertTrue(channel.shouldVibrate());
                        assertArrayEquals(new long[]{0L, 45L, 120L, 45L},
                                channel.getVibrationPattern());
                    } else {
                        assertFalse("prep is visual only", channel.shouldVibrate());
                    }
                }
                if (event.type == ReminderType.CLASS_END) {
                    assertTrue(channel.shouldVibrate());
                    assertArrayEquals(new long[]{0L, 35L}, channel.getVibrationPattern());
                }
            } else {
                assertNull("silent delivery must never use a sound channel", channel.getSound());
                assertFalse("silent delivery must never vibrate", channel.shouldVibrate());
            }
            Notification posted = sbn.getNotification();
            assertEquals(Notification.VISIBILITY_PRIVATE, posted.visibility);
            assertTrue("dynamic notification title must carry the real subject",
                    String.valueOf(posted.extras.getCharSequence(Notification.EXTRA_TITLE))
                            .startsWith("数学 · "));
            // Lock-screen publicVersion is the redacted copy the system displays while locked.
            assertNotNull("lockscreen public version must be present", posted.publicVersion);
            assertEquals("StudyOS 课程提醒",
                    String.valueOf(posted.publicVersion.extras.getCharSequence(
                            Notification.EXTRA_TITLE)));
        }
        JSONObject status = ReminderRuntime.getStatus(context);
        assertEquals(0, status.getInt("pendingCount"));
        assertEquals(events.size(), status.getInt("handledCount"));
        assertEquals(mode.wireName, status.getJSONObject("reminderMode").getString("mode"));
        // Non-home modes can never fall back to the home audible channel.
        if (mode != ReminderMode.HOME) {
            assertFalse(ReminderModes.channelIdFor(context, mode, ReminderType.CLASS_START)
                    .equals(ReminderModes.HOME_START_CHANNEL_ID));
        }
        ReminderRuntime.resetForTests(context);
        ReminderModes.resetSelectionForTests(context);
    }

    private static ReminderEvent event(String sessionId, ReminderType type, long triggerAt,
                                       long startAt, long endAt) {
        return new ReminderEvent("acct-modes", "v-modes", sessionId, type, triggerAt, startAt,
                endAt, "数学", "李老师", "函数", "完成练习", "", "");
    }

    private static ReminderPlan plan(long now, List<ReminderEvent> events) {
        return new ReminderPlan("acct-modes", "v-modes", now, now - 1000L,
                now + 8 * 60 * MINUTE, events);
    }

    private StatusBarNotification waitForEvent(String tag, long timeoutMs) throws Exception {
        long deadline = System.currentTimeMillis() + timeoutMs;
        while (System.currentTimeMillis() < deadline) {
            StatusBarNotification[] active = notificationManager.getActiveNotifications();
            if (active != null) {
                for (StatusBarNotification sbn : active) {
                    if (tag.equals(sbn.getTag())
                            && sbn.getId() == ReminderChannels.CORE_NOTIFICATION_ID) return sbn;
                }
            }
            Thread.sleep(40L);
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
            byte[] buffer = new byte[256];
            while (in.read(buffer) > 0) { /* drain */ }
            return "";
        } catch (Exception e) {
            throw new RuntimeException("shell failed: " + command, e);
        } finally {
            try { pfd.close(); } catch (Exception ignored) { }
        }
    }
}
