package io.studyos.app.bells;

import android.app.Notification;
import android.app.PendingIntent;
import android.content.Context;
import android.os.Build;

import androidx.annotation.Nullable;
import androidx.core.app.NotificationCompat;

import io.studyos.app.R;

/**
 * Builds system notifications. Sound comes from the notification channel on Android 8+ and from
 * NotificationCompat on older releases; there is no MediaPlayer, WebView audio or polling.
 */
public final class ReminderNotifications {
    private ReminderNotifications() {}

    private static final int ACCENT = 0xFF284536;
    /** Test-only notification copy built in Java so no extra string resources are needed. */
    public static final String TEST_TITLE = "StudyOS · 测试提醒";
    private static final String TEST_INSTANT_CORE_BODY =
            "【测试】核心铃试听；点击返回提醒设置。";
    private static final String TEST_INSTANT_AUX_BODY =
            "【测试】辅助铃试听；点击返回提醒设置。";
    private static final String TEST_DELAYED_BODY =
            "【测试】延时测试提醒已送达；点击返回提醒设置。";
    private static final String TEST_PUBLIC_BODY =
            "【测试】这是一条测试提醒，点击查看提醒设置。";

    /** Pure test copy helpers (JVM-testable). */
    public static String testTitle() {
        return TEST_TITLE;
    }

    public static String testInstantBody(boolean auxiliary) {
        return auxiliary ? TEST_INSTANT_AUX_BODY : TEST_INSTANT_CORE_BODY;
    }

    public static String testDelayedBody() {
        return TEST_DELAYED_BODY;
    }

    public static String testPublicBody() {
        return TEST_PUBLIC_BODY;
    }

    public static Notification buildForEvent(Context context, ReminderEvent event,
                                             @Nullable PendingIntent contentIntent) {
        return buildForEvent(context, event, contentIntent,
                ReminderModes.currentMode(context, System.currentTimeMillis()));
    }

    /** Builds with an already-resolved mode so channel validation and posting agree. */
    public static Notification buildForEvent(Context context, ReminderEvent event,
                                             @Nullable PendingIntent contentIntent,
                                             ReminderMode mode) {
        ReminderModes.ensureChannels(context);
        boolean auxiliary = event.type != null && event.type.auxiliary;
        String channelId = ReminderModes.channelIdFor(context, mode, event.type);
        NotificationCompat.Builder builder = new NotificationCompat.Builder(context, channelId)
                .setSmallIcon(R.drawable.study_notice)
                .setColor(ACCENT)
                .setContentTitle(ReminderText.title(event))
                .setContentText(ReminderText.collapsedBody(event))
                .setStyle(new NotificationCompat.BigTextStyle().bigText(ReminderText.body(event)))
                .setWhen(event.triggerAtEpochMs)
                .setShowWhen(true)
                .setAutoCancel(true)
                .setCategory(Notification.CATEGORY_REMINDER)
                .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
                .setPriority(auxiliary
                        ? NotificationCompat.PRIORITY_DEFAULT
                        : NotificationCompat.PRIORITY_HIGH)
                .setPublicVersion(publicVersion(context, channelId, contentIntent));
        if (contentIntent != null) builder.setContentIntent(contentIntent);
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            ReminderModePolicy.ChannelRole role =
                    ReminderModePolicy.channelRoleFor(mode, event.type);
            builder.setSound(ReminderModes.soundUriFor(context, role));
            builder.setVibrate(ReminderModePolicy.vibrationPattern(role));
        }
        return builder.build();
    }

    /**
     * Instant test post through the real channel, so channel mute/DND/volume rules still apply.
     * Explicitly labelled as a test, private on the lock screen with a generic public version,
     * and (when given) clicking it routes to the test click action.
     */
    public static Notification buildTestInstant(Context context, @Nullable ReminderType type,
                                                @Nullable PendingIntent contentIntent) {
        return buildTestInstant(context, type, contentIntent,
                ReminderModes.currentMode(context, System.currentTimeMillis()));
    }

    public static Notification buildTestInstant(Context context, @Nullable ReminderType type,
                                                @Nullable PendingIntent contentIntent,
                                                ReminderMode mode) {
        ReminderModes.ensureChannels(context);
        boolean auxiliary = type != null && type.auxiliary;
        ReminderType channelType = type == null ? ReminderType.CLASS_START : type;
        String channelId = ReminderModes.channelIdFor(context, mode, channelType);
        return buildTest(context, channelId, TEST_TITLE, testInstantBody(auxiliary),
                auxiliary, auxiliary ? 4500L : 10000L, contentIntent, mode, channelType);
    }

    /**
     * Delayed lock-screen test post on the real core channel. It stays until tapped/dismissed or
     * explicitly cancelled so the user can inspect it and self-report seeing/hearing it.
     */
    public static Notification buildTestDelayed(Context context,
                                                @Nullable PendingIntent contentIntent) {
        ReminderMode mode = ReminderModes.currentMode(context, System.currentTimeMillis());
        return buildTestDelayed(context, contentIntent, mode);
    }

    public static Notification buildTestDelayed(Context context,
                                                @Nullable PendingIntent contentIntent,
                                                ReminderMode mode) {
        ReminderModes.ensureChannels(context);
        String channelId = ReminderModes.channelIdFor(context, mode, ReminderType.CLASS_START);
        return buildTest(context, channelId, TEST_TITLE, TEST_DELAYED_BODY, false, 0L,
                contentIntent, mode, ReminderType.CLASS_START);
    }

    private static Notification buildTest(Context context, String channelId, String title,
                                          String body, boolean auxiliary, long timeoutMs,
                                          @Nullable PendingIntent contentIntent,
                                          ReminderMode mode, ReminderType soundType) {
        NotificationCompat.Builder builder = new NotificationCompat.Builder(context, channelId)
                .setSmallIcon(R.drawable.study_notice)
                .setColor(ACCENT)
                .setContentTitle(title)
                .setContentText(body)
                .setStyle(new NotificationCompat.BigTextStyle().bigText(body))
                .setAutoCancel(true)
                .setCategory(Notification.CATEGORY_REMINDER)
                .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
                .setPriority(auxiliary
                        ? NotificationCompat.PRIORITY_DEFAULT
                        : NotificationCompat.PRIORITY_HIGH)
                .setPublicVersion(testPublicVersion(context, channelId, contentIntent));
        // The instant core chime is 6.4 s; keep the preview notification long enough for the
        // system channel to play the whole file once. There is deliberately no MediaPlayer /
        // WebView audio here: Android plays the channel sound exactly once.
        if (timeoutMs > 0L) builder.setTimeoutAfter(timeoutMs);
        if (contentIntent != null) builder.setContentIntent(contentIntent);
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            ReminderModePolicy.ChannelRole role =
                    ReminderModePolicy.channelRoleFor(mode, soundType);
            builder.setSound(ReminderModes.soundUriFor(context, role));
            builder.setVibrate(ReminderModePolicy.vibrationPattern(role));
        }
        return builder.build();
    }

    private static Notification testPublicVersion(Context context, String channelId,
                                                  @Nullable PendingIntent contentIntent) {
        NotificationCompat.Builder builder = new NotificationCompat.Builder(context, channelId)
                .setSmallIcon(R.drawable.study_notice)
                .setContentTitle(TEST_TITLE)
                .setContentText(TEST_PUBLIC_BODY)
                .setAutoCancel(true)
                .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
                .setPriority(NotificationCompat.PRIORITY_DEFAULT);
        if (contentIntent != null) builder.setContentIntent(contentIntent);
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            builder.setSound(null);
            builder.setVibrate(null);
        }
        return builder.build();
    }

    /** Preview post through the real channel; kept as the D3 preview entry point. */
    public static Notification buildPreview(Context context, ReminderType type) {
        return buildTestInstant(context, type, null);
    }

    private static Notification publicVersion(Context context, String channelId,
                                              @Nullable PendingIntent contentIntent) {
        NotificationCompat.Builder builder = new NotificationCompat.Builder(context, channelId)
                .setSmallIcon(R.drawable.study_notice)
                .setContentTitle(ReminderText.publicTitle())
                .setContentText(ReminderText.publicBody())
                .setAutoCancel(true)
                .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
                .setPriority(NotificationCompat.PRIORITY_DEFAULT);
        if (contentIntent != null) builder.setContentIntent(contentIntent);
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            builder.setSound(null);
            builder.setVibrate(null);
        }
        return builder.build();
    }
}
