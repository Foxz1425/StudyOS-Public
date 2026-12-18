// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

/**
 * One plan-diff instruction for D3's registration layer (AlarmManager / notifications).
 * D4 never touches AlarmManager itself.
 *
 * <ul>
 *   <li>{@link #ADD} - a new stable event identity must be registered.</li>
 *   <li>{@link #UPDATE} - the identity is unchanged (same account+occurrence+type+triggerAt);
 *       re-register idempotently to refresh its payload/copy. This must NOT ring now: D3 keys
 *       its PendingIntent by {@code eventKey}, and {@code triggerAt} is unchanged.</li>
 *   <li>{@link #REMOVE} - cancel the registration for {@code eventKey} (old class moved,
 *       cancelled or coverage expired). {@code event} is null.</li>
 * </ul>
 */
public final class PlanOperation {

    public static final String ADD = "add";
    public static final String UPDATE = "update";
    public static final String REMOVE = "remove";

    public final String kind;
    public final String eventKey;
    public final ReminderSyncState.StoredEvent event;

    private PlanOperation(String kind, String eventKey, ReminderSyncState.StoredEvent event) {
        this.kind = kind;
        this.eventKey = eventKey;
        this.event = event;
    }

    public static PlanOperation add(ReminderSyncState.StoredEvent event) {
        return new PlanOperation(ADD, event.identity, event);
    }

    public static PlanOperation update(ReminderSyncState.StoredEvent event) {
        return new PlanOperation(UPDATE, event.identity, event);
    }

    public static PlanOperation remove(String eventKey) {
        return new PlanOperation(REMOVE, eventKey, null);
    }
}
