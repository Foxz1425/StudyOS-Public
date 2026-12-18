package io.studyos.app.bells;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/**
 * Manifest-declared system entry points. Each one delegates to D4's restore logic; D3 does not
 * rebuild the plan itself.
 */
public final class ReminderLifecycleReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        ReminderRuntime.handleLifecycleBroadcast(context, intent == null ? null : intent.getAction());
    }
}
