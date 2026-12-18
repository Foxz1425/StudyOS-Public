// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/** Non-exported target of the live activity's "stop" action and delete intent. */
public final class ClassroomLiveDismissReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent != null
                && ClassroomLiveActivity.ACTION_DISMISS.equals(intent.getAction())) {
            ClassroomLiveActivity.dismissCurrent(context);
        }
    }
}
