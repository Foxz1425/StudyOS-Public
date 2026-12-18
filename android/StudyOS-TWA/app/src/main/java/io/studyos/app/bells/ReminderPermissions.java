package io.studyos.app.bells;

import android.Manifest;
import android.app.AlarmManager;
import android.app.NotificationManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;

import java.util.ArrayList;
import java.util.List;

/** Read-only native capability checks and the system settings intents a future UI may use. */
public final class ReminderPermissions {
    private ReminderPermissions() {}

    public static final String GAP_POST_NOTIFICATIONS = "POST_NOTIFICATIONS_NOT_GRANTED";
    public static final String GAP_APP_NOTIFICATIONS_DISABLED = "APP_NOTIFICATIONS_DISABLED";
    public static final String GAP_EXACT_ALARM = "EXACT_ALARM_NOT_ALLOWED";

    public static boolean postNotificationsGranted(Context context) {
        if (Build.VERSION.SDK_INT < 33) return true;
        return context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS)
                == PackageManager.PERMISSION_GRANTED;
    }

    public static boolean notificationsEnabled(Context context) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        return manager != null && manager.areNotificationsEnabled() && postNotificationsGranted(context);
    }

    public static boolean exactAlarmsAllowed(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) return true;
        AlarmManager manager = context.getSystemService(AlarmManager.class);
        return manager != null && manager.canScheduleExactAlarms();
    }

    /** Permission-only gaps. Channel gaps are appended by {@link ReminderChannels#gaps(Context)}. */
    public static List<String> permissionGaps(Context context) {
        List<String> gaps = new ArrayList<>();
        if (!postNotificationsGranted(context)) gaps.add(GAP_POST_NOTIFICATIONS);
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager == null || !manager.areNotificationsEnabled()) {
            gaps.add(GAP_APP_NOTIFICATIONS_DISABLED);
        }
        if (!exactAlarmsAllowed(context)) gaps.add(GAP_EXACT_ALARM);
        return gaps;
    }

    /** System "Alarms & reminders" special-access screen for this package. */
    public static Intent exactAlarmSettingsIntent(Context context) {
        return new Intent(Settings.ACTION_REQUEST_SCHEDULE_EXACT_ALARM,
                Uri.parse("package:" + context.getPackageName()));
    }

    /** System notification settings for this app. The app never flips a switch itself. */
    public static Intent notificationSettingsIntent(Context context) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            return new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                    .putExtra(Settings.EXTRA_APP_PACKAGE, context.getPackageName());
        }
        return new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                Uri.parse("package:" + context.getPackageName()));
    }
}
