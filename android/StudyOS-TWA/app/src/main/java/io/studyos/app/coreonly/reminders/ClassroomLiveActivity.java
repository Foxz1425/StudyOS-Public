// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.drawable.Icon;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Log;

import androidx.annotation.Nullable;
import androidx.annotation.RequiresApi;

import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.List;

import io.studyos.app.MainActivity;
import io.studyos.app.R;
import io.studyos.app.StudyServerConfig;
import io.studyos.app.reminders.sync.ReminderSyncEngine;
import io.studyos.app.reminders.sync.ReminderSyncState;

/**
 * Single silent ongoing classroom live notification built from D4 state plus a small per-plan
 * day cache. One notification id/tag/channel is updated in place; there is no second service,
 * activity, overlay window, custom RemoteViews or group summary.
 *
 * <p>The notification uses the standard Android 16 Live Updates path already working on this
 * ColorOS device: promoted-ongoing request via reflection, ongoing + category progress, system
 * native countdown chronometer, and API 36 {@link Notification.ProgressStyle} with a warm-gold
 * 100-unit segment. Pre-36 and no-interval phases fall back to BigTextStyle. Updates are silent
 * ({@code setOnlyAlertOnce(true)} and a soundless/vibration-free channel); progress is refreshed
 * in-process at a coarse cadence only while a real interval is live. All timers are main-looper
 * Handler callbacks and are cancelled when disabled, denied, dismissed or expired.
 */
public final class ClassroomLiveActivity {
    private static final String TAG = "StudyOSLive";
    private static final String PREFS = "studyos_class_live";
    private static final String KEY_ENABLED = "enabled";
    private static final String KEY_TOKEN = "live-token";
    private static final String KEY_DISMISSED = "dismissed-token";
    private static final String KEY_DAY_CACHE = "day-cache";
    private static final String CHANNEL_ID = "studyos_class_live_v1";
    private static final int NOTIFICATION_ID = 7310;
    private static final String NOTIFICATION_TAG = "studyos-class-live";
    public static final String ACTION_DISMISS =
            "io.studyos.app.action.DISMISS_LIVE_CLASS";
    public static final String ACTION_OPEN_CLASS =
            "io.studyos.app.action.OPEN_LIVE_CLASS";
    public static final String EXTRA_OCCURRENCE_ID =
            "io.studyos.app.extra.live.occurrenceId";
    public static final String EXTRA_CLASS_ID =
            "io.studyos.app.extra.live.classId";
    public static final String EXTRA_TARGET_START_AT =
            "io.studyos.app.extra.live.targetStartAt";
    public static final String EXTRA_TARGET_DATE =
            "io.studyos.app.extra.live.date";
    private static final int CLICK_REQUEST_CODE = 7311;
    private static final int DISMISS_REQUEST_CODE = 7312;
    /** Warm gold from the fluid-cloud design; used only for the progress/style accent. */
    private static final int LIVE_GOLD = 0xFFE7B67F;
    private static final Object LOCK = new Object();
    private static final Object SCHEDULE_TOKEN = new Object();
    private static final Handler MAIN = new Handler(Looper.getMainLooper());

    private ClassroomLiveActivity() {}

    public static boolean isEnabled(Context context) {
        if (context == null) return false;
        return prefs(context).getBoolean(KEY_ENABLED, false);
    }

    /** Explicit user toggle. Refreshes immediately (posts or cancels) and clears dismissals. */
    public static void setEnabled(Context context, boolean enabled) {
        if (context == null) return;
        Context app = app(context);
        synchronized (LOCK) {
            SharedPreferences.Editor edit = prefs(app).edit().putBoolean(KEY_ENABLED, enabled);
            if (enabled) {
                // Re-enabling the master switch is an explicit request to show the live activity
                // again, so an earlier "stop this display" choice is cleared.
                edit.remove(KEY_DISMISSED).apply();
            } else {
                edit.remove(KEY_TOKEN).remove(KEY_DISMISSED).apply();
                cancelNotification(app);
                cancelCallbacks();
                Log.i(TAG, "live disabled; notification and callbacks cancelled");
                return;
            }
        }
        refresh(app);
    }

    /** Called after plan/alarm/boot/foreground/time updates; cheap no-op while disabled. */
    public static void refresh(Context context) {
        if (context == null) return;
        Context app = app(context);
        synchronized (LOCK) {
            if (!isEnabled(app)) {
                cancelCallbacks();
                cancelNotification(app);
                return;
            }
            try {
                refreshInner(app);
            } catch (RuntimeException e) {
                Log.w(TAG, "refresh failed", e);
                cancelCallbacks();
            }
        }
    }

    /** User stopped the current live activity: do not re-post until the phase token changes. */
    public static void dismissCurrent(Context context) {
        if (context == null) return;
        Context app = app(context);
        synchronized (LOCK) {
            SharedPreferences p = prefs(app);
            String token = p.getString(KEY_TOKEN, null);
            Log.i(TAG, "dismiss requested token=" + token);
            if (token != null && !token.isEmpty()) {
                p.edit().putString(KEY_DISMISSED, token).remove(KEY_TOKEN).apply();
                cancelNotification(app);
                cancelCallbacks();
                if (isEnabled(app)) {
                    try {
                        // Re-evaluates the current phase only to schedule its next boundary so a
                        // later phase can show again. The matching token stays suppressed.
                        refreshInner(app);
                    } catch (RuntimeException e) {
                        Log.w(TAG, "dismiss refresh failed", e);
                        cancelCallbacks();
                    }
                }
            } else {
                cancelNotification(app);
                cancelCallbacks();
            }
        }
    }

    private static void refreshInner(Context app) {
        ReminderSyncEngine engine = ReminderIntegration.currentEngine();
        if (engine == null) {
            cancelAll(app, "no_engine");
            return;
        }
        ReminderSyncState state = engine.snapshotState();
        long now = System.currentTimeMillis();
        if (state == null || state.accountScope == null || state.accountScope.trim().isEmpty()) {
            clearDayCache(app);
            cancelAll(app, "no_account");
            return;
        }
        NotificationManager manager = app.getSystemService(NotificationManager.class);
        if (manager == null || !manager.areNotificationsEnabled()) {
            cancelAll(app, "notifications_disabled");
            return;
        }

        ClassroomLiveState.DayCache oldCache = loadDayCache(app);
        ClassroomLiveState.DayCache cache =
                ClassroomLiveState.reconcileDayCache(oldCache, state, now);
        saveDayCache(app, cache);
        ClassroomLiveState.Result result = ClassroomLiveState.evaluate(
                state, cache, now, ClassroomLiveState.BELL_WINDOW_MS);
        SharedPreferences p = prefs(app);
        if (result.phase == ClassroomLiveState.Phase.CANCELLED) {
            p.edit().remove(KEY_TOKEN).apply();
            cancelAll(app, "no_live_phase");
            return;
        }

        String dismissed = p.getString(KEY_DISMISSED, "");
        if (result.token.equals(dismissed)) {
            cancelNotification(app);
            long wake = nextWakeAt(result, now, false);
            cancelCallbacks();
            scheduleAt(app, wake, now);
            Log.i(TAG, "live dismissed phase=" + result.phase + " wakeScheduled="
                    + (wake != Long.MAX_VALUE));
            return;
        }

        ensureChannel(app, manager);
        Notification notification = buildNotification(app, result);
        try {
            manager.notify(NOTIFICATION_TAG, NOTIFICATION_ID, notification);
            p.edit().putString(KEY_TOKEN, result.token).apply();
            boolean promoted = (notification.flags & Notification.FLAG_PROMOTED_ONGOING) != 0;
            boolean canPost = Build.VERSION.SDK_INT >= 36
                    && manager.canPostPromotedNotifications();
            boolean promotable = Build.VERSION.SDK_INT >= 36
                    && notification.hasPromotableCharacteristics();
            Log.i(TAG, "live posted phase=" + result.phase + " token=" + result.token
                    + " icon=" + result.icon + " break=" + result.breakKind
                    + " progress=" + (result.hasProgress ? result.progressPercent() : -1)
                    + " canPostPromoted=" + canPost + " promotable=" + promotable
                    + " promoted=" + promoted);
        } catch (SecurityException e) {
            Log.w(TAG, "live notify denied", e);
            cancelAll(app, "notify_denied");
            return;
        } catch (RuntimeException e) {
            Log.w(TAG, "live notify failed", e);
            cancelAll(app, "notify_failed");
            return;
        }
        long wake = nextWakeAt(result, now, true);
        cancelCallbacks();
        scheduleAt(app, wake, now);
    }

    // ------------------------------------------------------------------ timers (main looper)

    /**
     * Next instant worth re-evaluating: bell-window end, class start/end, next class start, and a
     * coarse 15 s progress cadence only while a real interval is live and progress updates are
     * allowed. There is no per-second work.
     */
    private static long nextWakeAt(ClassroomLiveState.Result result, long now,
                                   boolean allowProgress) {
        long boundary;
        switch (result.phase) {
            case START_BELL:
            case END_BELL:
                boundary = result.progressStartAt + ClassroomLiveState.BELL_WINDOW_MS;
                break;
            case IN_CLASS:
            case BREAK:
            case BEFORE_FIRST:
                boundary = result.countdownTargetAt;
                break;
            case CANCELLED:
            default:
                return Long.MAX_VALUE;
        }
        if (boundary <= 0L) return Long.MAX_VALUE;
        if (allowProgress && result.hasProgress) {
            long cadence = now + ClassroomLiveState.PROGRESS_REFRESH_MS;
            if (cadence < boundary) boundary = cadence;
        }
        return boundary;
    }

    private static void scheduleAt(final Context app, long wakeAtEpochMs, long nowEpochMs) {
        if (wakeAtEpochMs == Long.MAX_VALUE) return;
        long delayMs = wakeAtEpochMs - nowEpochMs;
        if (delayMs < 1L) delayMs = 1L;
        MAIN.postAtTime(new Runnable() {
            @Override
            public void run() {
                refresh(app);
            }
        }, SCHEDULE_TOKEN, SystemClock.uptimeMillis() + delayMs);
    }

    private static void cancelCallbacks() {
        MAIN.removeCallbacksAndMessages(SCHEDULE_TOKEN);
    }

    private static void cancelAll(Context app, String reason) {
        cancelCallbacks();
        cancelNotification(app);
        Log.i(TAG, "live cancelled reason=" + reason);
    }

    // ------------------------------------------------------------------ notification building

    private static Notification buildNotification(Context app, ClassroomLiveState.Result result) {
        Notification.Builder b = newBuilder(app);
        int icon = iconResource(result.icon);
        b.setSmallIcon(icon);
        b.setContentTitle(result.title);
        b.setContentText(result.text);
        b.setWhen(result.countdownTargetAt);
        b.setShowWhen(true);
        b.setUsesChronometer(true);
        b.setChronometerCountDown(true);
        b.setOngoing(true);
        b.setOnlyAlertOnce(true);
        b.setCategory(Notification.CATEGORY_PROGRESS);
        b.setVisibility(Notification.VISIBILITY_PRIVATE);
        b.setColor(LIVE_GOLD);
        b.setContentIntent(clickIntent(app, result));
        PendingIntent dismiss = dismissIntent(app);
        b.setDeleteIntent(dismiss);
        b.addAction(new Notification.Action.Builder(
                android.R.drawable.ic_menu_close_clear_cancel, "停止本次显示", dismiss).build());

        if (Build.VERSION.SDK_INT >= 36 && result.hasProgress) {
            b.setStyle(progressStyle(app, result, icon));
        } else {
            b.setStyle(new Notification.BigTextStyle().bigText(result.bigText));
        }
        // Public lock-screen fallback carries only generic text: no subject/topic/teacher/task,
        // no times, countdown, progress, click extras or actions.
        b.setPublicVersion(publicNotification(app, icon, result.publicTitle, result.publicText));
        if (Build.VERSION.SDK_INT >= 36) {
            if (!requestPromotedOngoing(b)) {
                Log.w(TAG, "setRequestPromotedOngoing unavailable; posting normal ongoing");
            }
        }
        return b.build();
    }

    private static Notification.Builder newBuilder(Context app) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            return new Notification.Builder(app, CHANNEL_ID);
        }
        return new Notification.Builder(app);
    }

    @RequiresApi(api = 36)
    private static Notification.ProgressStyle progressStyle(Context app,
                                                            ClassroomLiveState.Result result,
                                                            int icon) {
        Notification.ProgressStyle style = new Notification.ProgressStyle();
        style.setStyledByProgress(true);
        style.setProgress(result.progressPercent());
        Notification.ProgressStyle.Segment segment =
                new Notification.ProgressStyle.Segment(100);
        segment.setColor(LIVE_GOLD);
        List<Notification.ProgressStyle.Segment> segments = new ArrayList<>();
        segments.add(segment);
        style.setProgressSegments(segments);
        style.setProgressTrackerIcon(Icon.createWithResource(app, icon));
        return style;
    }

    private static Notification publicNotification(Context app, int icon, String publicTitle,
                                                     String publicText) {
        Notification.Builder b = newBuilder(app);
        b.setSmallIcon(icon);
        b.setContentTitle(publicTitle);
        b.setContentText(publicText);
        b.setShowWhen(false);
        b.setOngoing(true);
        b.setOnlyAlertOnce(true);
        b.setCategory(Notification.CATEGORY_PROGRESS);
        b.setVisibility(Notification.VISIBILITY_PRIVATE);
        b.setColor(LIVE_GOLD);
        b.setStyle(new Notification.BigTextStyle().bigText(publicTitle + " · " + publicText));
        return b.build();
    }

    private static boolean requestPromotedOngoing(Notification.Builder builder) {
        try {
            Method method = Notification.Builder.class.getMethod(
                    "setRequestPromotedOngoing", boolean.class);
            method.invoke(builder, true);
            return true;
        } catch (Throwable ignored) {
            return false;
        }
    }

    private static int iconResource(ClassroomLiveState.IconKind icon) {
        switch (icon) {
            case BELL:
                return R.drawable.ic_study_live_bell;
            case BREAK:
                return R.drawable.ic_study_live_break;
            case LESSON:
            default:
                return R.drawable.ic_study_live_lesson;
        }
    }

    private static void ensureChannel(Context app, NotificationManager manager) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return;
        if (manager.getNotificationChannel(CHANNEL_ID) != null) return;
        NotificationChannel channel = new NotificationChannel(CHANNEL_ID, "课堂实时活动",
                NotificationManager.IMPORTANCE_LOW);
        channel.setDescription("正在上的课、课间休息与倒计时；无声、无震动。");
        channel.setSound(null, null);
        channel.enableVibration(false);
        channel.setShowBadge(false);
        channel.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        manager.createNotificationChannel(channel);
    }

    private static PendingIntent clickIntent(Context app, ClassroomLiveState.Result result) {
        Intent intent = new Intent(app, MainActivity.class);
        intent.setAction(ACTION_OPEN_CLASS);
        intent.putExtra(EXTRA_OCCURRENCE_ID, result.targetOccurrenceId);
        intent.putExtra(EXTRA_CLASS_ID, result.targetClassId);
        intent.putExtra(EXTRA_TARGET_START_AT, result.targetStartAt);
        intent.putExtra(EXTRA_TARGET_DATE, result.targetDate);
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP
                | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return PendingIntent.getActivity(app, CLICK_REQUEST_CODE, intent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    private static PendingIntent dismissIntent(Context app) {
        Intent intent = new Intent(app, ClassroomLiveDismissReceiver.class);
        intent.setAction(ACTION_DISMISS);
        return PendingIntent.getBroadcast(app, DISMISS_REQUEST_CODE, intent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    private static void cancelNotification(Context app) {
        NotificationManager manager = app.getSystemService(NotificationManager.class);
        if (manager != null) manager.cancel(NOTIFICATION_TAG, NOTIFICATION_ID);
    }

    // ------------------------------------------------------------------ click resolution

    /**
     * Resolves the live notification's explicit MainActivity intent at tap time. Returns null
     * for intents that are not live-notification clicks so existing deep-link/reminder paths are
     * untouched. Root URL is returned when no current class can be resolved.
     */
    @Nullable
    public static String resolveClickUrl(Context context, @Nullable Intent intent) {
        if (context == null || intent == null) return null;
        boolean ours = ACTION_OPEN_CLASS.equals(intent.getAction())
                || intent.hasExtra(EXTRA_OCCURRENCE_ID) || intent.hasExtra(EXTRA_CLASS_ID);
        if (!ours) return null;
        Context app = app(context);
        long now = System.currentTimeMillis();
        ReminderSyncEngine engine = ReminderIntegration.currentEngine();
        ReminderSyncState state = engine == null ? null : engine.snapshotState();
        if (state == null || state.accountScope == null || state.accountScope.trim().isEmpty()) {
            return StudyServerConfig.rootUrl();
        }
        List<ClassroomLiveState.ClassOccurrence> current =
                ClassroomLiveState.currentOccurrences(state);
        ClassroomLiveState.DayCache cache = loadDayCache(app);
        if (cache != null && !cache.planVersion.equals(state.planVersion)) cache = null;
        ClassroomLiveState.ClickTarget target = new ClassroomLiveState.ClickTarget(
                intent.getStringExtra(EXTRA_OCCURRENCE_ID),
                intent.getStringExtra(EXTRA_CLASS_ID),
                intent.getStringExtra(EXTRA_TARGET_DATE),
                intent.getLongExtra(EXTRA_TARGET_START_AT, 0L));
        String url = ClassroomLiveState.resolveClickUrl(current, cache, target, now);
        Log.i(TAG, "live click resolved -> " + url);
        return url;
    }

    // ------------------------------------------------------------------ persistence helpers

    private static SharedPreferences prefs(Context context) {
        return context.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    private static ClassroomLiveState.DayCache loadDayCache(Context app) {
        String json = prefs(app).getString(KEY_DAY_CACHE, null);
        return ClassroomLiveState.decodeCache(json);
    }

    private static void saveDayCache(Context app, ClassroomLiveState.DayCache cache) {
        prefs(app).edit().putString(KEY_DAY_CACHE, ClassroomLiveState.encodeCache(cache)).apply();
    }

    private static void clearDayCache(Context app) {
        prefs(app).edit().remove(KEY_DAY_CACHE).apply();
    }

    private static Context app(Context context) {
        Context application = context.getApplicationContext();
        return application == null ? context : application;
    }
}
