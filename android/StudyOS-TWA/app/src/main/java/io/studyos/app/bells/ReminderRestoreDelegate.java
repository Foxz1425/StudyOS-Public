package io.studyos.app.bells;

import android.content.Context;

/**
 * Implemented by D4: rebuilds/loads the valid local plan snapshot and calls
 * {@link ReminderRuntime#applyPlan(Context, ReminderPlan)}. Invoked by D3 on boot, package
 * update, wall-clock/time-zone change, exact-alarm permission grant, and when the app returns to
 * the foreground with a changed permission/channel fingerprint. It must be local-only (no
 * network) so the broadcast receiver can finish promptly.
 */
public interface ReminderRestoreDelegate {
    void restoreReminders(Context context, String reason);
}
