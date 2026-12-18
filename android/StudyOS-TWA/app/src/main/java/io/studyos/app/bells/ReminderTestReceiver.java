package io.studyos.app.bells;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/**
 * Manifest-declared, non-exported target of the delayed test alarm PendingIntent only. Every
 * delivery is matched by action, unique plan id and the persisted scheduledAt before anything is
 * posted; stale, cancelled or duplicate broadcasts are ignored by the scheduler.
 */
public final class ReminderTestReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        ReminderTestScheduler.handleAlarm(context, intent);
    }
}
