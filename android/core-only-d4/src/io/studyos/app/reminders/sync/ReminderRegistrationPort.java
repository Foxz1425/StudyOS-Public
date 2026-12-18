// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.util.List;

/**
 * D3 seam. D3 owns AlarmManager, receivers, permissions and notifications; D4 hands it a diff of
 * stable event identities and records exactly what D3 reports back. D4 never assumes a local
 * plan was successfully registered without a "registered" result from this port.
 */
public interface ReminderRegistrationPort {

    /**
     * Apply the operations in order. Implementations should be idempotent: the same ADD/UPDATE
     * for the same eventKey always addresses the same PendingIntent (stable request code) and
     * must not notify immediately; REMOVE of an unknown key is a successful "cancelled".
     *
     * @param operations plan diff (may be empty)
     * @param nowMillis  device clock at the time of the call
     * @return per-key outcomes; never null (return an empty report if D3 could not run)
     */
    RegistrationReport apply(List<PlanOperation> operations, long nowMillis);
}
