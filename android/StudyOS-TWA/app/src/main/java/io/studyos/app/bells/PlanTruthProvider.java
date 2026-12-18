package io.studyos.app.bells;

import androidx.annotation.Nullable;

/**
 * Implemented by D4/D2: returns the plan snapshot that is currently authoritative for the signed-in
 * account, or {@code null} when no valid plan is available. D3 calls this at alarm delivery and
 * notification click time; it must be cheap and must not perform network I/O.
 */
public interface PlanTruthProvider {
    @Nullable
    ReminderPlan currentPlan();
}
