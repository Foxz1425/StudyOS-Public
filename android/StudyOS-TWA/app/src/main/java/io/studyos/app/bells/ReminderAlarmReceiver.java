package io.studyos.app.bells;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

import io.studyos.app.coreonly.reminders.ClassroomLiveActivity;

/** Manifest-declared, non-exported target of D3's own alarm PendingIntents. */
public final class ReminderAlarmReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        ReminderRuntime.handleAlarm(context, intent);
        ClassroomLiveActivity.refresh(context);
    }
}
