package io.studyos.app.bells;

import android.app.AlarmManager;
import android.app.Notification;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.os.Build;
import android.os.Looper;
import android.service.notification.StatusBarNotification;

import androidx.annotation.Nullable;
import androidx.annotation.VisibleForTesting;

import io.studyos.app.MainActivity;
import io.studyos.app.StudyServerConfig;

import java.util.LinkedHashMap;
import java.util.Map;

/**
 * Native core of the user-initiated reminder tests: an instant test on the existing preview
 * channels and a single-shot delayed lock-screen test.
 *
 * <p>Both use the real, currently selected notification channel and therefore the user's own
 * importance/sound/DND choices. Nothing here plays audio itself (no MediaPlayer, no WebView audio),
 * touches real reminder alarms, the handled ledger, the D4 plan/snapshot, study data or channel
 * settings. The notifications are explicitly labelled as tests, carry a privacy-safe public
 * version and have their own ids/tags (7302 instant preview tags, 7303 delayed).
 *
 * <p>The ledger stores only timestamps, safe outcome codes, notification ids/tags and the fixed
 * click target ({@code /reminders}); no course, task or credential content is persisted.
 * {@code userSawAtEpochMs}/{@code userHeardAtEpochMs} stay null until an explicit
 * {@link #recordTestAck(Context, String)} self-report; we never infer hearing from logs.
 *
 * <p>Status timestamps use epoch milliseconds or null:
 * <ul>
 *   <li>{@code pending}: a delayed test alarm is currently scheduled;</li>
 *   <li>{@code delayedAtEpochMs}/{@code delaySeconds}: target and delay of the pending delayed
 *       test, or of the last delayed test when none is pending;</li>
 *   <li>{@code lastKind}: {@code instant} or {@code delayed} for the last requested test;</li>
 *   <li>{@code planAtEpochMs}: when that test was requested/scheduled;</li>
 *   <li>{@code triggerAtEpochMs}: when the alarm was handled (delayed) / invocation time
 *       (instant); for a pending delayed test it initially holds the planned target;</li>
 *   <li>{@code postedAtEpochMs}: immediately after the single {@code notify()} returned;</li>
 *   <li>{@code systemActiveAtEpochMs}: a real {@code getActiveNotifications()} match (API 23+),
 *       null when the check could not confirm it;</li>
 *   <li>{@code clickAtEpochMs}/{@code clickTarget}: first tap of a test notification through our
 *       own PendingIntent; target is the path {@code /reminders};</li>
 *   <li>{@code outcome}: {@code posted}, {@code notifications_disabled},
 *       {@code channel_blocked}, {@code failed}, {@code cancelled} or null.</li>
 * </ul>
 */
public final class ReminderTestScheduler {
    private ReminderTestScheduler() {}

    private static final Object LOCK = new Object();
    private static final String PREFS = "studyos_reminder_test_state";

    public static final String ACTION_TEST_ALARM =
            "io.studyos.app.bells.ACTION_TEST_ALARM";
    public static final String ACTION_OPEN_TEST_REMINDER =
            "io.studyos.app.bells.ACTION_OPEN_TEST_REMINDER";
    public static final String EXTRA_TEST_SCHEDULED_AT_EPOCH_MS =
            "io.studyos.app.bells.EXTRA_TEST_SCHEDULED_AT_EPOCH_MS";
    public static final String EXTRA_TEST_PLAN_ID =
            "io.studyos.app.bells.EXTRA_TEST_PLAN_ID";
    public static final String EXTRA_TEST_CLICK =
            "io.studyos.app.bells.EXTRA_TEST_CLICK";
    public static final String EXTRA_TEST_TARGET =
            "io.studyos.app.bells.EXTRA_TEST_TARGET";

    public static final int INSTANT_NOTIFICATION_ID = ReminderChannels.PREVIEW_NOTIFICATION_ID;
    public static final String INSTANT_TAG_CORE = ReminderChannels.PREVIEW_TAG_CORE;
    public static final String INSTANT_TAG_AUX = ReminderChannels.PREVIEW_TAG_AUX;
    public static final int DELAYED_NOTIFICATION_ID = 7303;
    public static final String DELAYED_TAG = "studyos-test-delayed";

    /** Runtime reminders URL; follows the configured server origin. */
    public static String remindersUrl() {
        return StudyServerConfig.url("/reminders");
    }

    /** Stored in the click ledger; a path relative to the configured server origin. */
    public static final String CLICK_TARGET = "/reminders";

    public static final String KIND_INSTANT = "instant";
    public static final String KIND_DELAYED = "delayed";

    public static final String OUTCOME_POSTED = "posted";
    public static final String OUTCOME_NOTIFICATIONS_DISABLED = "notifications_disabled";
    public static final String OUTCOME_CHANNEL_BLOCKED = "channel_blocked";
    public static final String OUTCOME_FAILED = "failed";
    public static final String OUTCOME_CANCELLED = "cancelled";

    private static final long NONE = -1L;
    private static final int ALARM_REQUEST_BASE = 0x73540000;
    private static final int CLICK_REQUEST_CORE = 0x73540101;
    private static final int CLICK_REQUEST_AUX = 0x73540102;
    private static final int CLICK_REQUEST_DELAYED = 0x73540103;

    private static final String KEY_PENDING = "pending";
    private static final String KEY_PENDING_SCHEDULED_AT = "pendingScheduledAtEpochMs";
    private static final String KEY_PENDING_TARGET_AT = "pendingTargetAtEpochMs";
    private static final String KEY_PENDING_DELAY_SECONDS = "pendingDelaySeconds";
    private static final String KEY_PENDING_REQUEST_CODE = "pendingRequestCode";
    private static final String KEY_PENDING_PLAN_ID = "pendingPlanId";
    private static final String KEY_SEQUENCE = "sequence";

    private static final String KEY_LAST_KIND = "lastKind";
    private static final String KEY_LAST_PLAN_ID = "lastPlanId";
    private static final String KEY_LAST_PLAN_AT = "lastPlanAtEpochMs";
    private static final String KEY_LAST_TRIGGER_AT = "lastTriggerAtEpochMs";
    private static final String KEY_LAST_POSTED_AT = "lastPostedAtEpochMs";
    private static final String KEY_LAST_SYSTEM_ACTIVE_AT = "lastSystemActiveAtEpochMs";
    private static final String KEY_LAST_USER_SAW_AT = "lastUserSawAtEpochMs";
    private static final String KEY_LAST_USER_HEARD_AT = "lastUserHeardAtEpochMs";
    private static final String KEY_LAST_CLICK_AT = "lastClickAtEpochMs";
    private static final String KEY_LAST_CLICK_TARGET = "lastClickTarget";
    private static final String KEY_LAST_OUTCOME = "lastOutcome";
    private static final String KEY_LAST_NOTIFICATION_ID = "lastNotificationId";
    private static final String KEY_LAST_TAG = "lastTag";
    private static final String KEY_LAST_DELAYED_AT = "lastDelayedAtEpochMs";
    private static final String KEY_LAST_DELAY_SECONDS = "lastDelaySeconds";

    @Nullable
    private static Context app(Context context) {
        if (context == null) return null;
        Context app = context.getApplicationContext();
        return app == null ? context : app;
    }

    private static SharedPreferences prefs(Context app) {
        return app.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    /** Pure validation used by the bridge, the host and JVM tests. */
    public static boolean isSupportedDelaySeconds(int seconds) {
        return seconds == 15 || seconds == 30 || seconds == 60;
    }

    /** Pure validation for the explicit seen/heard self-report fields. */
    public static boolean isSupportedAckField(@Nullable String field) {
        return "seen".equals(field) || "heard".equals(field);
    }

    /**
     * Instant test on the existing preview id/tags and the real, current channel for
     * {@code type}. Posts exactly once. {@code userSaw}/{@code userHeard} remain unset.
     *
     * @return posted / notifications_disabled / channel_blocked / failed.
     */
    public static String instantTest(Context context, @Nullable ReminderType type) {
        final Context app = app(context);
        if (app == null) return OUTCOME_FAILED;
        synchronized (LOCK) {
            final long requestedAt = System.currentTimeMillis();
            ReminderModes.ensureChannels(app);
            boolean auxiliary = type != null && type.auxiliary;
            ReminderType channelType = type == null ? ReminderType.CLASS_START : type;
            String tag = auxiliary ? INSTANT_TAG_AUX : INSTANT_TAG_CORE;
            SharedPreferences p = prefs(app);
            long seq = nextSequence(p);
            long triggeredAt = System.currentTimeMillis();
            String planId = "i" + requestedAt + "-" + seq;
            SharedPreferences.Editor start = p.edit();
            resetLastResult(start, KIND_INSTANT, planId, requestedAt, triggeredAt,
                    INSTANT_NOTIFICATION_ID, tag);
            start.remove(KEY_LAST_DELAYED_AT).remove(KEY_LAST_DELAY_SECONDS);
            start.commit();

            if (!ReminderPermissions.notificationsEnabled(app)) {
                finishOutcome(p, OUTCOME_NOTIFICATIONS_DISABLED);
                return OUTCOME_NOTIFICATIONS_DISABLED;
            }
            ReminderMode mode = ReminderModes.currentMode(app, System.currentTimeMillis());
            ReminderModes.ChannelInfo channel = ReminderModes.channelInfo(app, mode, channelType);
            if (!channel.exists || channel.blocked) {
                finishOutcome(p, OUTCOME_CHANNEL_BLOCKED);
                return OUTCOME_CHANNEL_BLOCKED;
            }
            NotificationManager manager = app.getSystemService(NotificationManager.class);
            if (manager == null) {
                finishOutcome(p, OUTCOME_FAILED);
                return OUTCOME_FAILED;
            }
            PendingIntent click = clickIntent(app,
                    auxiliary ? CLICK_REQUEST_AUX : CLICK_REQUEST_CORE, planId);
            Notification notification = ReminderNotifications.buildTestInstant(app, type, click, mode);
            try {
                manager.notify(tag, INSTANT_NOTIFICATION_ID, notification);
            } catch (SecurityException e) {
                finishOutcome(p, OUTCOME_NOTIFICATIONS_DISABLED);
                return OUTCOME_NOTIFICATIONS_DISABLED;
            } catch (RuntimeException e) {
                finishOutcome(p, OUTCOME_FAILED);
                return OUTCOME_FAILED;
            }
            long postedAt = System.currentTimeMillis();
            Long activeAt = findSystemActiveAt(manager, tag, INSTANT_NOTIFICATION_ID);
            SharedPreferences.Editor done = p.edit()
                    .putLong(KEY_LAST_POSTED_AT, postedAt)
                    .putString(KEY_LAST_OUTCOME, OUTCOME_POSTED);
            if (activeAt != null) done.putLong(KEY_LAST_SYSTEM_ACTIVE_AT, activeAt.longValue());
            done.commit();
            return OUTCOME_POSTED;
        }
    }

    /**
     * Schedules one exact, single-shot delayed test after 15/30/60 seconds. Any prior pending test
     * is cancelled first. The alarm targets {@link ReminderTestReceiver} explicitly with a fresh
     * request code and immutable PendingIntent.
     *
     * @return scheduled / notifications_disabled / exact_alarm_denied / unsupported_delay /
     *         failed.
     */
    public static String scheduleDelayed(Context context, int seconds) {
        final Context app = app(context);
        if (app == null) return "failed";
        if (!isSupportedDelaySeconds(seconds)) return "unsupported_delay";
        synchronized (LOCK) {
            ReminderModes.ensureChannels(app);
            if (!ReminderPermissions.notificationsEnabled(app)) return "notifications_disabled";
            ReminderMode mode = ReminderModes.currentMode(app, System.currentTimeMillis());
            ReminderModes.ChannelInfo core =
                    ReminderModes.channelInfo(app, mode, ReminderType.CLASS_START);
            if (!core.exists || core.blocked) return "notifications_disabled";
            if (!ReminderPermissions.exactAlarmsAllowed(app)) return "exact_alarm_denied";
            AlarmManager alarmManager = app.getSystemService(AlarmManager.class);
            if (alarmManager == null) return "failed";
            SharedPreferences p = prefs(app);

            // Replace any previous pending test first (alarm + its delayed notification).
            cancelPendingLocked(app, alarmManager, p, false, false);

            long now = System.currentTimeMillis();
            long seq = nextSequence(p);
            long targetAt = now + seconds * 1000L;
            int requestCode = ALARM_REQUEST_BASE + (int) (seq % 100000L);
            String planId = "d" + now + "-" + seq;
            Intent alarmIntent = new Intent(app, ReminderTestReceiver.class);
            alarmIntent.setAction(ACTION_TEST_ALARM);
            alarmIntent.putExtra(EXTRA_TEST_SCHEDULED_AT_EPOCH_MS, now);
            alarmIntent.putExtra(EXTRA_TEST_PLAN_ID, planId);
            PendingIntent operation = PendingIntent.getBroadcast(app, requestCode, alarmIntent,
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
            try {
                alarmManager.setExactAndAllowWhileIdle(
                        AlarmManager.RTC_WAKEUP, targetAt, operation);
            } catch (SecurityException e) {
                operation.cancel();
                return "exact_alarm_denied";
            } catch (RuntimeException e) {
                operation.cancel();
                return "failed";
            }

            SharedPreferences.Editor editor = p.edit();
            editor.putBoolean(KEY_PENDING, true)
                    .putLong(KEY_PENDING_SCHEDULED_AT, now)
                    .putLong(KEY_PENDING_TARGET_AT, targetAt)
                    .putInt(KEY_PENDING_DELAY_SECONDS, seconds)
                    .putInt(KEY_PENDING_REQUEST_CODE, requestCode)
                    .putString(KEY_PENDING_PLAN_ID, planId);
            resetLastResult(editor, KIND_DELAYED, planId, now, targetAt,
                    DELAYED_NOTIFICATION_ID, DELAYED_TAG);
            editor.putLong(KEY_LAST_DELAYED_AT, targetAt)
                    .putInt(KEY_LAST_DELAY_SECONDS, seconds);
            if (!editor.commit()) {
                // Could not persist the pending state; remove the just-scheduled alarm so it
                // cannot fire as an orphan.
                try {
                    alarmManager.cancel(operation);
                    operation.cancel();
                } catch (RuntimeException ignored) {
                    // Best effort; without persisted pending state the receiver drops it.
                }
                finishOutcome(prefs(app), OUTCOME_FAILED);
                return "failed";
            }
            return "scheduled";
        }
    }

    /**
     * Cancels the pending delayed test, its alarm, the delayed test notification and any active
     * instant test notifications. Returns {@code cancelled}, {@code not_scheduled} or
     * {@code failed}. Real reminders are never touched.
     */
    public static String cancelDelayed(Context context) {
        final Context app = app(context);
        if (app == null) return "failed";
        synchronized (LOCK) {
            SharedPreferences p = prefs(app);
            if (!p.getBoolean(KEY_PENDING, false)) return "not_scheduled";
            try {
                AlarmManager alarmManager = app.getSystemService(AlarmManager.class);
                cancelPendingLocked(app, alarmManager, p, true, true);
            } catch (RuntimeException e) {
                return "failed";
            }
            return "cancelled";
        }
    }

    /** Entry called by {@link ReminderTestReceiver} for the alarm PendingIntent. */
    public static void handleAlarm(Context context, @Nullable Intent intent) {
        final Context app = app(context);
        if (app == null || intent == null) return;
        if (!ACTION_TEST_ALARM.equals(intent.getAction())) return;
        synchronized (LOCK) {
            SharedPreferences p = prefs(app);
            if (!p.getBoolean(KEY_PENDING, false)) return;
            long scheduledAt = intent.getLongExtra(EXTRA_TEST_SCHEDULED_AT_EPOCH_MS, NONE);
            String planId = intent.getStringExtra(EXTRA_TEST_PLAN_ID);
            long pendingScheduledAt = p.getLong(KEY_PENDING_SCHEDULED_AT, NONE);
            String pendingPlanId = p.getString(KEY_PENDING_PLAN_ID, null);
            if (scheduledAt != pendingScheduledAt || planId == null
                    || !planId.equals(pendingPlanId) || pendingScheduledAt <= 0L) {
                // Stale delivery from a replaced/cancelled schedule, or a duplicate after the
                // pending state was already claimed. Drop silently, post nothing.
                return;
            }
            long targetAt = p.getLong(KEY_PENDING_TARGET_AT, NONE);
            int delaySeconds = p.getInt(KEY_PENDING_DELAY_SECONDS, -1);
            long handledAt = System.currentTimeMillis();

            // Claim before posting: clear pending and record the trigger in one commit so a second
            // broadcast can never post the same test twice.
            SharedPreferences.Editor claim = p.edit();
            clearPending(claim);
            resetLastResult(claim, KIND_DELAYED, planId, pendingScheduledAt, handledAt,
                    DELAYED_NOTIFICATION_ID, DELAYED_TAG);
            if (targetAt > 0L) claim.putLong(KEY_LAST_DELAYED_AT, targetAt);
            if (delaySeconds > 0) claim.putInt(KEY_LAST_DELAY_SECONDS, delaySeconds);
            claim.commit();

            ReminderModes.ensureChannels(app);
            if (!ReminderPermissions.notificationsEnabled(app)) {
                finishOutcome(p, OUTCOME_NOTIFICATIONS_DISABLED);
                return;
            }
            ReminderMode mode = ReminderModes.currentMode(app, System.currentTimeMillis());
            ReminderModes.ChannelInfo core =
                    ReminderModes.channelInfo(app, mode, ReminderType.CLASS_START);
            if (!core.exists || core.blocked) {
                finishOutcome(p, OUTCOME_CHANNEL_BLOCKED);
                return;
            }
            NotificationManager manager = app.getSystemService(NotificationManager.class);
            if (manager == null) {
                finishOutcome(p, OUTCOME_FAILED);
                return;
            }
            PendingIntent click = clickIntent(app, CLICK_REQUEST_DELAYED, planId);
            Notification notification = ReminderNotifications.buildTestDelayed(app, click, mode);
            try {
                manager.notify(DELAYED_TAG, DELAYED_NOTIFICATION_ID, notification);
            } catch (SecurityException e) {
                finishOutcome(p, OUTCOME_NOTIFICATIONS_DISABLED);
                return;
            } catch (RuntimeException e) {
                finishOutcome(p, OUTCOME_FAILED);
                return;
            }
            long postedAt = System.currentTimeMillis();
            Long activeAt = findSystemActiveAt(manager, DELAYED_TAG, DELAYED_NOTIFICATION_ID);
            SharedPreferences.Editor done = p.edit()
                    .putLong(KEY_LAST_POSTED_AT, postedAt)
                    .putString(KEY_LAST_OUTCOME, OUTCOME_POSTED);
            if (activeAt != null) done.putLong(KEY_LAST_SYSTEM_ACTIVE_AT, activeAt.longValue());
            done.commit();
        }
    }

    /**
     * Records the user's explicit "I saw it" / "I heard it" self-report for the last posted test.
     * Never called automatically. First confirmation timestamp is kept.
     *
     * @return recorded / no_test / invalid_field.
     */
    public static String recordTestAck(Context context, @Nullable String field) {
        if (!isSupportedAckField(field)) return "invalid_field";
        final Context app = app(context);
        if (app == null) return "no_test";
        synchronized (LOCK) {
            SharedPreferences p = prefs(app);
            String kind = p.getString(KEY_LAST_KIND, null);
            String outcome = p.getString(KEY_LAST_OUTCOME, null);
            long triggerAt = p.getLong(KEY_LAST_TRIGGER_AT, NONE);
            if (kind == null || !OUTCOME_POSTED.equals(outcome) || triggerAt <= 0L) {
                return "no_test";
            }
            String key = "seen".equals(field) ? KEY_LAST_USER_SAW_AT : KEY_LAST_USER_HEARD_AT;
            if (p.getLong(key, NONE) <= 0L) {
                p.edit().putLong(key, System.currentTimeMillis()).commit();
            }
            return "recorded";
        }
    }

    /**
     * Resolves a tap on one of our test notification PendingIntents. Only our action plus our
     * extras are accepted; real reminder intents return null so existing routing is unchanged.
     * A matching tap records the first click timestamp and {@code /reminders} as the target, then
     * returns the absolute reminders URL.
     */
    @Nullable
    public static String resolveClickUrl(Context context, @Nullable Intent intent) {
        if (intent == null) return null;
        if (!ACTION_OPEN_TEST_REMINDER.equals(intent.getAction())) return null;
        if (!intent.getBooleanExtra(EXTRA_TEST_CLICK, false)) return null;
        String planId = intent.getStringExtra(EXTRA_TEST_PLAN_ID);
        if (planId == null || planId.isEmpty() || planId.length() > 64) return null;
        if (!CLICK_TARGET.equals(intent.getStringExtra(EXTRA_TEST_TARGET))) return null;
        final Context app = app(context);
        if (app != null) {
            synchronized (LOCK) {
                SharedPreferences p = prefs(app);
                String lastKind = p.getString(KEY_LAST_KIND, null);
                String lastPlanId = p.getString(KEY_LAST_PLAN_ID, null);
                if (lastKind != null && planId.equals(lastPlanId)
                        && p.getLong(KEY_LAST_CLICK_AT, NONE) <= 0L) {
                    p.edit()
                            .putLong(KEY_LAST_CLICK_AT, System.currentTimeMillis())
                            .putString(KEY_LAST_CLICK_TARGET, CLICK_TARGET)
                            .commit();
                }
            }
        }
        return remindersUrl();
    }

    /**
     * Test status map with exactly the CONTRACT fields. Missing timestamps are null; nothing in
     * this map is secret or contains learning content.
     */
    public static Map<String, Object> status(@Nullable Context context) {
        Map<String, Object> out = new LinkedHashMap<>();
        final Context app = app(context);
        synchronized (LOCK) {
            SharedPreferences p = app == null ? null : prefs(app);
            boolean pending = p != null && p.getBoolean(KEY_PENDING, false)
                    && p.getLong(KEY_PENDING_TARGET_AT, NONE) > 0L;
            String lastKind = p == null ? null : p.getString(KEY_LAST_KIND, null);
            if (!KIND_INSTANT.equals(lastKind) && !KIND_DELAYED.equals(lastKind)) lastKind = null;
            long pendingTarget = p == null ? NONE : p.getLong(KEY_PENDING_TARGET_AT, NONE);
            int pendingDelay = p == null ? -1 : p.getInt(KEY_PENDING_DELAY_SECONDS, -1);
            long lastDelayedAt = p == null ? NONE : p.getLong(KEY_LAST_DELAYED_AT, NONE);
            int lastDelay = p == null ? -1 : p.getInt(KEY_LAST_DELAY_SECONDS, -1);
            Object delayedAt = null;
            Object delaySeconds = null;
            if (pending) {
                delayedAt = Long.valueOf(pendingTarget);
                if (pendingDelay > 0) delaySeconds = Integer.valueOf(pendingDelay);
            } else if (KIND_DELAYED.equals(lastKind) && lastDelayedAt > 0L) {
                delayedAt = Long.valueOf(lastDelayedAt);
                if (lastDelay > 0) delaySeconds = Integer.valueOf(lastDelay);
            }
            out.put("pending", Boolean.valueOf(pending));
            out.put("delayedAtEpochMs", delayedAt);
            out.put("delaySeconds", delaySeconds);
            out.put("lastKind", lastKind);
            out.put("planAtEpochMs",
                    lastKind == null ? null : epochOrNull(p, KEY_LAST_PLAN_AT));
            out.put("triggerAtEpochMs",
                    lastKind == null ? null : epochOrNull(p, KEY_LAST_TRIGGER_AT));
            out.put("postedAtEpochMs",
                    lastKind == null ? null : epochOrNull(p, KEY_LAST_POSTED_AT));
            out.put("systemActiveAtEpochMs",
                    lastKind == null ? null : epochOrNull(p, KEY_LAST_SYSTEM_ACTIVE_AT));
            out.put("userSawAtEpochMs",
                    lastKind == null ? null : epochOrNull(p, KEY_LAST_USER_SAW_AT));
            out.put("userHeardAtEpochMs",
                    lastKind == null ? null : epochOrNull(p, KEY_LAST_USER_HEARD_AT));
            out.put("clickAtEpochMs",
                    lastKind == null ? null : epochOrNull(p, KEY_LAST_CLICK_AT));
            String clickTarget = lastKind == null ? null : p.getString(KEY_LAST_CLICK_TARGET, null);
            out.put("clickTarget", CLICK_TARGET.equals(clickTarget) ? CLICK_TARGET : null);
            out.put("outcome", lastKind == null ? null
                    : safeOutcome(p.getString(KEY_LAST_OUTCOME, null)));
            Integer notificationId = null;
            if (lastKind != null) {
                int storedId = p.getInt(KEY_LAST_NOTIFICATION_ID, -1);
                if (storedId > 0) notificationId = Integer.valueOf(storedId);
            }
            out.put("notificationId", notificationId);
            String tag = lastKind == null ? null : p.getString(KEY_LAST_TAG, null);
            out.put("tag", isKnownTestTag(tag) ? tag : null);
        }
        return out;
    }

    // ------------------------------------------------------------------ internals

    private static long nextSequence(SharedPreferences p) {
        long seq = p.getLong(KEY_SEQUENCE, 0L) + 1L;
        p.edit().putLong(KEY_SEQUENCE, seq).apply();
        return seq;
    }

    private static void resetLastResult(SharedPreferences.Editor e, String kind, String planId,
                                        long planAt, long triggerAt, int notificationId,
                                        String tag) {
        e.putString(KEY_LAST_KIND, kind)
                .putString(KEY_LAST_PLAN_ID, planId)
                .putLong(KEY_LAST_PLAN_AT, planAt)
                .putLong(KEY_LAST_TRIGGER_AT, triggerAt)
                .putLong(KEY_LAST_POSTED_AT, NONE)
                .putLong(KEY_LAST_SYSTEM_ACTIVE_AT, NONE)
                .putLong(KEY_LAST_USER_SAW_AT, NONE)
                .putLong(KEY_LAST_USER_HEARD_AT, NONE)
                .putLong(KEY_LAST_CLICK_AT, NONE)
                .remove(KEY_LAST_CLICK_TARGET)
                .remove(KEY_LAST_OUTCOME)
                .putInt(KEY_LAST_NOTIFICATION_ID, notificationId)
                .putString(KEY_LAST_TAG, tag);
    }

    private static void clearPending(SharedPreferences.Editor e) {
        e.putBoolean(KEY_PENDING, false)
                .remove(KEY_PENDING_SCHEDULED_AT)
                .remove(KEY_PENDING_TARGET_AT)
                .remove(KEY_PENDING_DELAY_SECONDS)
                .remove(KEY_PENDING_REQUEST_CODE)
                .remove(KEY_PENDING_PLAN_ID);
    }

    /**
     * Cancels the pending delayed alarm (if any), its delayed notification, and optionally active
     * instant test notifications; clears pending state. When {@code recordCancel} is true the
     * last delayed result is marked cancelled (unless a newer instant result superseded it).
     */
    private static void cancelPendingLocked(Context app, @Nullable AlarmManager alarmManager,
                                            SharedPreferences p, boolean recordCancel,
                                            boolean includeInstantNotifications) {
        if (!p.getBoolean(KEY_PENDING, false)) return;
        int requestCode = p.getInt(KEY_PENDING_REQUEST_CODE, -1);
        if (alarmManager != null && requestCode >= 0) {
            try {
                Intent alarmIntent = new Intent(app, ReminderTestReceiver.class);
                alarmIntent.setAction(ACTION_TEST_ALARM);
                PendingIntent operation = PendingIntent.getBroadcast(app, requestCode, alarmIntent,
                        PendingIntent.FLAG_NO_CREATE | PendingIntent.FLAG_IMMUTABLE);
                if (operation != null) {
                    alarmManager.cancel(operation);
                    operation.cancel();
                }
            } catch (RuntimeException ignored) {
                // Clearing persisted pending state below still makes any late delivery a no-op.
            }
        }
        NotificationManager manager = app.getSystemService(NotificationManager.class);
        if (manager != null) {
            try {
                manager.cancel(DELAYED_TAG, DELAYED_NOTIFICATION_ID);
                if (includeInstantNotifications) {
                    manager.cancel(INSTANT_TAG_CORE, INSTANT_NOTIFICATION_ID);
                    manager.cancel(INSTANT_TAG_AUX, INSTANT_NOTIFICATION_ID);
                }
            } catch (RuntimeException ignored) {
                // Notifications can be removed by the user/system at any time.
            }
        }
        String pendingPlanId = p.getString(KEY_PENDING_PLAN_ID, null);
        SharedPreferences.Editor editor = p.edit();
        clearPending(editor);
        if (recordCancel) {
            String lastKind = p.getString(KEY_LAST_KIND, null);
            String lastPlanId = p.getString(KEY_LAST_PLAN_ID, null);
            if (KIND_DELAYED.equals(lastKind) && pendingPlanId != null
                    && pendingPlanId.equals(lastPlanId)) {
                editor.putString(KEY_LAST_OUTCOME, OUTCOME_CANCELLED);
            }
        }
        editor.commit();
    }

    private static void finishOutcome(SharedPreferences p, String outcome) {
        p.edit().putString(KEY_LAST_OUTCOME, outcome).commit();
    }

    private static PendingIntent clickIntent(Context app, int requestCode, String planId) {
        Intent intent = new Intent(app, MainActivity.class);
        intent.setAction(ACTION_OPEN_TEST_REMINDER);
        intent.putExtra(EXTRA_TEST_CLICK, true);
        intent.putExtra(EXTRA_TEST_PLAN_ID, planId);
        intent.putExtra(EXTRA_TEST_TARGET, CLICK_TARGET);
        intent.addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return PendingIntent.getActivity(app, requestCode, intent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    /**
     * Real system-visible evidence: only a matching active StatusBarNotification satisfies this
     * check. Returns null when the platform cannot be read; never invents a timestamp.
     */
    @Nullable
    private static Long findSystemActiveAt(NotificationManager manager, String tag, int id) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.M) return null;
        // Avoid sleeping on the UI thread (instant tests arrive from the WebView message
        // callback); off-main callers (receiver) get two short retries for binder settle time.
        int attempts = Looper.myLooper() == Looper.getMainLooper() ? 1 : 3;
        for (int attempt = 0; attempt < attempts; attempt++) {
            try {
                StatusBarNotification[] active = manager.getActiveNotifications();
                long now = System.currentTimeMillis();
                if (active != null) {
                    for (StatusBarNotification sbn : active) {
                        if (sbn != null && sbn.getId() == id && tag.equals(sbn.getTag())) {
                            return Long.valueOf(now);
                        }
                    }
                }
            } catch (RuntimeException e) {
                return null;
            }
            if (attempt + 1 < attempts) {
                try {
                    Thread.sleep(40L);
                } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                    return null;
                }
            }
        }
        return null;
    }

    private static Object epochOrNull(SharedPreferences p, String key) {
        long value = p.getLong(key, NONE);
        return value > 0L ? (Object) Long.valueOf(value) : null;
    }

    @Nullable
    private static String safeOutcome(@Nullable String outcome) {
        if (OUTCOME_POSTED.equals(outcome) || OUTCOME_NOTIFICATIONS_DISABLED.equals(outcome)
                || OUTCOME_CHANNEL_BLOCKED.equals(outcome) || OUTCOME_FAILED.equals(outcome)
                || OUTCOME_CANCELLED.equals(outcome)) {
            return outcome;
        }
        return null;
    }

    private static boolean isKnownTestTag(@Nullable String tag) {
        return DELAYED_TAG.equals(tag) || INSTANT_TAG_CORE.equals(tag)
                || INSTANT_TAG_AUX.equals(tag);
    }

    // ------------------------------------------------------------------ test helpers

    /** Clears the test ledger, cancels any pending test alarm and removes test notifications. */
    @VisibleForTesting
    public static void resetForTests(Context context) {
        final Context app = app(context);
        if (app == null) return;
        synchronized (LOCK) {
            SharedPreferences p = prefs(app);
            try {
                AlarmManager alarmManager = app.getSystemService(AlarmManager.class);
                cancelPendingLocked(app, alarmManager, p, false, true);
            } catch (RuntimeException ignored) {
                // Best effort test cleanup.
            }
            NotificationManager manager = app.getSystemService(NotificationManager.class);
            if (manager != null) {
                try {
                    manager.cancel(DELAYED_TAG, DELAYED_NOTIFICATION_ID);
                    manager.cancel(INSTANT_TAG_CORE, INSTANT_NOTIFICATION_ID);
                    manager.cancel(INSTANT_TAG_AUX, INSTANT_NOTIFICATION_ID);
                } catch (RuntimeException ignored) {
                    // Best effort test cleanup.
                }
            }
            p.edit().clear().commit();
        }
    }

    /** Clears the test ledger, pending test alarm and test notifications after a server switch. */
    public static void clearForServerChange(Context context) {
        resetForTests(context);
    }

    @VisibleForTesting
    static Intent pendingAlarmIntentForTests(Context context) {
        final Context app = app(context);
        if (app == null) return null;
        synchronized (LOCK) {
            SharedPreferences p = prefs(app);
            if (!p.getBoolean(KEY_PENDING, false)) return null;
            Intent intent = new Intent(app, ReminderTestReceiver.class);
            intent.setAction(ACTION_TEST_ALARM);
            intent.putExtra(EXTRA_TEST_SCHEDULED_AT_EPOCH_MS,
                    p.getLong(KEY_PENDING_SCHEDULED_AT, NONE));
            intent.putExtra(EXTRA_TEST_PLAN_ID, p.getString(KEY_PENDING_PLAN_ID, null));
            return intent;
        }
    }

    @VisibleForTesting
    static String lastPlanIdForTests(Context context) {
        final Context app = app(context);
        if (app == null) return null;
        synchronized (LOCK) {
            return prefs(app).getString(KEY_LAST_PLAN_ID, null);
        }
    }
}
