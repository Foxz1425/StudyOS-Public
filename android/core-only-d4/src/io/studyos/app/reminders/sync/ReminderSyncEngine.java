// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.LongSupplier;

/**
 * D4 core: validates snapshots, merges them into the account-local plan, computes a diff of
 * stable reminder events and reports exactly what the D3 registration port confirmed.
 *
 * <p>Invariants implemented here:
 * <ul>
 *   <li>a snapshot older than the applied one (older {@code generatedAt}, lower numeric plan
 *       version, or a same-version packet with different content) never changes anything;</li>
 *   <li>a duplicate packet only extends local coverage; it cannot resurrect a removed event;</li>
 *   <li>a partial snapshot is authoritative only inside its declared coverage window: old
 *       classes/events beyond that window stay valid until their own coveredUntil;</li>
 *   <li>event identity is account + occurrence + type + triggerAt. A new plan version with the
 *       same identity never re-adds or re-rings it - only metadata changes yield UPDATE;</li>
 *   <li>an event is "registered" only after the D3 port reports it; local plan presence is
 *       never counted as registered;</li>
 *   <li>logout/account switch removes that account's plan and issues REMOVE for its events;</li>
 *   <li>restart/recovery re-registers from persisted state; expired coverage removes events
 *       and the validity check refuses them even before the next reconcile.</li>
 * </ul>
 */
public final class ReminderSyncEngine {

    public static final long DEFAULT_LATE_WINDOW_MS = 10L * 60 * 1000;
    public static final long EARLY_WINDOW_MS = 60L * 1000;

    public static final String APPLIED = "applied";
    public static final String ACCOUNT_SWITCH = "account_switch";
    public static final String REJECTED_INVALID = "rejected_invalid";
    public static final String REJECTED_STALE = "rejected_stale";
    public static final String REJECTED_VERSION_REGRESSION = "rejected_version_regression";
    public static final String REJECTED_VERSION_CONFLICT = "rejected_version_conflict";
    public static final String STORAGE_ERROR = "storage_error";

    private final ReminderStore store;
    private final ReminderRegistrationPort port;
    private final LongSupplier clock;
    private ReminderSyncState state;
    private boolean recoveredFromBackup;
    private boolean corruptFileFound;
    private String loadFailure;

    public ReminderSyncEngine(ReminderStore store, ReminderRegistrationPort port, LongSupplier clock) {
        if (store == null) throw new IllegalArgumentException("store");
        this.store = store;
        this.port = port;
        this.clock = clock;
        ReminderSyncState loaded = new ReminderSyncState();
        try {
            ReminderStore.LoadResult result = store.load();
            if (result.state != null) loaded = result.state;
            recoveredFromBackup = result.recoveredFromBackup;
            corruptFileFound = result.corruptFileFound;
        } catch (IOException e) {
            loadFailure = "storage_read_error";
        }
        this.state = loaded;
    }

    public boolean recoveredFromBackup() {
        return recoveredFromBackup;
    }

    public boolean corruptFileFound() {
        return corruptFileFound;
    }

    public String loadFailure() {
        return loadFailure;
    }

    // ------------------------------------------------------------------ results

    public static final class SyncResult {
        public final String outcome;
        public final String reason;
        public final boolean accepted;
        public final boolean persisted;
        public final int added;
        public final int updated;
        public final int retried;
        public final int removed;
        public final int unchanged;
        public final int registered;
        public final int pending;
        public final int failed;
        public final int pendingRemovals;
        public final boolean coverageShrank;
        public final long coverageEnd;

        SyncResult(String outcome, String reason, boolean accepted, boolean persisted,
                   int added, int updated, int retried, int removed, int unchanged,
                   int registered, int pending, int failed, int pendingRemovals,
                   boolean coverageShrank, long coverageEnd) {
            this.outcome = outcome;
            this.reason = reason;
            this.accepted = accepted;
            this.persisted = persisted;
            this.added = added;
            this.updated = updated;
            this.retried = retried;
            this.removed = removed;
            this.unchanged = unchanged;
            this.registered = registered;
            this.pending = pending;
            this.failed = failed;
            this.pendingRemovals = pendingRemovals;
            this.coverageShrank = coverageShrank;
            this.coverageEnd = coverageEnd;
        }
    }

    public static final class ReconcileResult {
        public final int removed;
        public final int expired;
        public final int reRegistered;
        public final int registered;
        public final int pending;
        public final int failed;
        public final int pendingRemovals;
        public final long validUntil;
        public final boolean persisted;

        ReconcileResult(int removed, int expired, int reRegistered, int registered, int pending, int failed,
                        int pendingRemovals, long validUntil, boolean persisted) {
            this.removed = removed;
            this.expired = expired;
            this.reRegistered = reRegistered;
            this.registered = registered;
            this.pending = pending;
            this.failed = failed;
            this.pendingRemovals = pendingRemovals;
            this.validUntil = validUntil;
            this.persisted = persisted;
        }
    }

    public static final class ClearResult {
        public final int removed;
        public final int cancelled;
        public final int pendingRemovals;
        public final boolean persisted;

        ClearResult(int removed, int cancelled, int pendingRemovals, boolean persisted) {
            this.removed = removed;
            this.cancelled = cancelled;
            this.pendingRemovals = pendingRemovals;
            this.persisted = persisted;
        }
    }

    public static final class Status {
        public final String accountScope;
        public final String planVersion;
        public final long generatedAt;
        public final long syncedAt;
        public final long lastAttemptAt;
        public final long lastSuccessAt;
        public final String lastFailure;
        public final long coverageStart;
        public final long coverageEnd;
        public final long validUntil;
        public final int occurrenceCount;
        public final int eventCount;
        public final int futureEventCount;
        public final int registered;
        public final int pending;
        public final int failed;
        public final int pendingRemovals;
        public final boolean coverageExpired;
        public final boolean hasValidPlan;

        Status(String accountScope, String planVersion, long generatedAt, long syncedAt, long lastAttemptAt,
               long lastSuccessAt, String lastFailure, long coverageStart, long coverageEnd, long validUntil,
               int occurrenceCount, int eventCount, int futureEventCount, int registered, int pending, int failed,
               int pendingRemovals, boolean coverageExpired, boolean hasValidPlan) {
            this.accountScope = accountScope;
            this.planVersion = planVersion;
            this.generatedAt = generatedAt;
            this.syncedAt = syncedAt;
            this.lastAttemptAt = lastAttemptAt;
            this.lastSuccessAt = lastSuccessAt;
            this.lastFailure = lastFailure;
            this.coverageStart = coverageStart;
            this.coverageEnd = coverageEnd;
            this.validUntil = validUntil;
            this.occurrenceCount = occurrenceCount;
            this.eventCount = eventCount;
            this.futureEventCount = futureEventCount;
            this.registered = registered;
            this.pending = pending;
            this.failed = failed;
            this.pendingRemovals = pendingRemovals;
            this.coverageExpired = coverageExpired;
            this.hasValidPlan = hasValidPlan;
        }
    }

    public static final class Validity {
        public final boolean valid;
        public final String reason;

        Validity(boolean valid, String reason) {
            this.valid = valid;
            this.reason = reason;
        }
    }

    // ------------------------------------------------------------------ sync

    /**
     * Accept one snapshot handed over by the trusted page. The snapshot text is validated in
     * full before any state is read or changed. Never logs its content.
     */
    public synchronized SyncResult acceptSnapshot(String json, long receivedAtMillis) {
        ReminderSnapshot snapshot;
        try {
            snapshot = ReminderSnapshot.parse(json);
        } catch (ReminderSnapshot.InvalidSnapshotException e) {
            state.lastAttemptAt = receivedAtMillis;
            state.lastFailure = e.code;
            boolean persisted = persistQuietly();
            return new SyncResult(REJECTED_INVALID, e.code, false, persisted,
                    0, 0, 0, 0, state.events.size(), countState("registered"), countState("pending"),
                    countState("failed"), state.pendingRemovals.size(), false, state.coverageEnd);
        }

        ReminderSyncState old = state;
        boolean accountSwitch = old.accountScope.length() > 0 && !old.accountScope.equals(snapshot.accountScope);

        if (!accountSwitch && old.accountScope.length() > 0) {
            if (snapshot.generatedAt < old.generatedAt) {
                old.lastAttemptAt = receivedAtMillis;
                old.lastFailure = "stale_response";
                boolean persisted = persistQuietly();
                return rejected(old, REJECTED_STALE, "stale_response", receivedAtMillis, persisted);
            }
            if (snapshot.planVersion.equals(old.planVersion)) {
                if (!snapshot.contentDigest.equals(old.lastSnapshotDigest)) {
                    old.lastAttemptAt = receivedAtMillis;
                    old.lastFailure = "version_conflict";
                    boolean persisted = persistQuietly();
                    return rejected(old, REJECTED_VERSION_CONFLICT, "version_conflict", receivedAtMillis, persisted);
                }
            } else {
                Long inV = numericVersion(snapshot.planVersion);
                Long curV = numericVersion(old.planVersion);
                if (inV != null && curV != null && inV.longValue() < curV.longValue()) {
                    old.lastAttemptAt = receivedAtMillis;
                    old.lastFailure = "version_regression";
                    boolean persisted = persistQuietly();
                    return rejected(old, REJECTED_VERSION_REGRESSION, "version_regression", receivedAtMillis, persisted);
                }
            }
        }

        boolean coverageShrank = !accountSwitch && old.accountScope.length() > 0
                && snapshot.coverageEnd < old.coverageEnd;
        ReminderSyncState work = merge(snapshot, old, receivedAtMillis, accountSwitch);

        // Plan calculations (before touching registration).
        Map<String, ReminderSyncState.StoredEvent> oldEvents = new HashMap<>();
        if (!accountSwitch) for (ReminderSyncState.StoredEvent e : old.events) oldEvents.put(e.identity, e);
        List<PlanOperation> addsOrUpdates = new ArrayList<>();
        int added = 0, updated = 0, retried = 0, unchanged = 0;
        for (ReminderSyncState.StoredEvent e : work.events) {
            ReminderSyncState.StoredEvent prior = oldEvents.get(e.identity);
            if (prior == null) {
                addsOrUpdates.add(PlanOperation.add(e));
                added++;
            } else if (!sameMetadata(prior, e)) {
                addsOrUpdates.add(PlanOperation.update(e));
                updated++;
            } else if (!RegistrationResult.REGISTERED.equals(prior.registrationState)) {
                addsOrUpdates.add(PlanOperation.update(e));
                retried++;
            } else {
                unchanged++;
            }
        }
        List<PlanOperation> removals = new ArrayList<>();
        Set<String> workIds = new HashSet<>();
        for (ReminderSyncState.StoredEvent e : work.events) workIds.add(e.identity);
        for (ReminderSyncState.StoredEvent e : old.events) {
            if (!workIds.contains(e.identity)) removals.add(PlanOperation.remove(e.identity));
        }
        int removed = removals.size();

        // 1) cancel stale alarms first, 2) persist the new plan (pending), 3) register, 4) persist outcomes.
        List<String> pending = new ArrayList<>(work.pendingRemovals);
        for (String key : workIds) pending.remove(key);
        applyRemovals(pending, removals, receivedAtMillis);
        work.pendingRemovals = pending;

        work.lastAdded = added;
        work.lastUpdated = updated;
        work.lastRemoved = removed;
        work.lastAttemptAt = receivedAtMillis;
        work.lastSuccessAt = receivedAtMillis;
        work.lastFailure = null;
        state = work;
        try {
            store.save(work);
        } catch (IOException e) {
            state.lastFailure = "storage_write_error";
            return new SyncResult(STORAGE_ERROR, "storage_write_error", true, false,
                    added, updated, retried, removed, unchanged, countState("registered"),
                    countState("pending"), countState("failed"), pending.size(), coverageShrank, work.coverageEnd);
        }

        applyRegistrations(addsOrUpdates, receivedAtMillis);
        boolean persisted = true;
        try {
            store.save(state);
        } catch (IOException e) {
            state.lastFailure = "storage_write_error";
            persisted = false;
        }
        String outcome = accountSwitch ? ACCOUNT_SWITCH : APPLIED;
        return new SyncResult(outcome, state.lastFailure, true, persisted,
                added, updated, retried, removed, unchanged, countState("registered"),
                countState("pending"), countState("failed"), state.pendingRemovals.size(), coverageShrank,
                state.coverageEnd);
    }

    private SyncResult rejected(ReminderSyncState old, String outcome, String reason, long now, boolean persisted) {
        return new SyncResult(outcome, reason, false, persisted,
                0, 0, 0, 0, old.events.size(), countState("registered"), countState("pending"),
                countState("failed"), old.pendingRemovals.size(), false, old.coverageEnd);
    }

    /** Only purely numeric opaque versions are ordered; content hashes are not comparable. */
    private static Long numericVersion(String version) {
        if (version == null || version.length() == 0 || version.length() > 18) return null;
        for (int i = 0; i < version.length(); i++) {
            char c = version.charAt(i);
            if (c < '0' || c > '9') return null;
        }
        try {
            return Long.valueOf(Long.parseLong(version));
        } catch (NumberFormatException e) {
            return null;
        }
    }

    // ------------------------------------------------------------------ merge

    private ReminderSyncState merge(ReminderSnapshot snap, ReminderSyncState old, long now, boolean accountSwitch) {
        ReminderSyncState work = new ReminderSyncState();
        work.accountScope = snap.accountScope;
        work.planVersion = snap.planVersion;
        work.lastSnapshotDigest = snap.contentDigest;
        work.generatedAt = snap.generatedAt;
        work.syncedAt = now;
        work.coverageStart = snap.coverageStart;
        work.coverageEnd = snap.coverageEnd;
        work.pendingRemovals = new ArrayList<>(old.pendingRemovals);
        work.lastAttemptAt = now;
        work.lastSuccessAt = now;

        List<ReminderSyncState.StoredOccurrence> priorOccurrences = accountSwitch
                ? new ArrayList<>() : old.occurrences;
        List<ReminderSyncState.StoredEvent> priorEvents = accountSwitch
                ? new ArrayList<>() : old.events;

        Map<String, ReminderSnapshot.Occurrence> incoming = new LinkedHashMap<>();
        for (ReminderSnapshot.Occurrence o : snap.occurrences) incoming.put(o.occurrenceId, o);

        // --- occurrences ---
        for (ReminderSyncState.StoredOccurrence prior : priorOccurrences) {
            ReminderSnapshot.Occurrence inc = incoming.get(prior.occurrenceId);
            if (inc != null) {
                ReminderSyncState.StoredOccurrence so = storedOccurrence(inc, snap.planVersion);
                boolean same = sameOccurrence(prior, so);
                so.coveredUntil = same ? Math.max(prior.coveredUntil, snap.coverageEnd) : snap.coverageEnd;
                work.occurrences.add(so);
            } else if (!overlaps(prior.startAt, prior.endAt, snap.coverageStart, snap.coverageEnd)) {
                // Outside the incoming coverage window the old snapshot is still our only
                // information: keep it until its own coveredUntil expires.
                if (prior.endAt > now) work.occurrences.add(copyOccurrence(prior));
            }
            // else: inside the covered window and absent => the class was removed/moved away.
        }
        Set<String> presentOccurrenceIds = new HashSet<>();
        for (ReminderSyncState.StoredOccurrence o : work.occurrences) presentOccurrenceIds.add(o.occurrenceId);
        for (ReminderSnapshot.Occurrence inc : snap.occurrences) {
            if (!presentOccurrenceIds.contains(inc.occurrenceId)) {
                ReminderSyncState.StoredOccurrence so = storedOccurrence(inc, snap.planVersion);
                so.coveredUntil = snap.coverageEnd;
                work.occurrences.add(so);
                presentOccurrenceIds.add(inc.occurrenceId);
            }
        }

        // --- events ---
        Map<String, ReminderSnapshot.Event> incomingEvents = new LinkedHashMap<>();
        for (ReminderSnapshot.Event e : snap.events) {
            if (e.triggerAt <= now) continue; // never (re)create a reminder that is already due/past
            incomingEvents.put(e.identity, e);
        }
        Map<String, ReminderSyncState.StoredOccurrence> priorOccById = new HashMap<>();
        for (ReminderSyncState.StoredOccurrence o : priorOccurrences) priorOccById.put(o.occurrenceId, o);
        Map<String, ReminderSyncState.StoredEvent> priorEventById = new HashMap<>();
        for (ReminderSyncState.StoredEvent e : priorEvents) priorEventById.put(e.identity, e);

        for (ReminderSyncState.StoredEvent prior : priorEvents) {
            if (incomingEvents.containsKey(prior.identity)) continue; // rebuilt from incoming below
            if (now >= prior.coveredUntil) continue; // coverage already exhausted
            if (now > prior.triggerAt + DEFAULT_LATE_WINDOW_MS) continue; // alarm already due/past
            ReminderSyncState.StoredOccurrence po = priorOccById.get(prior.occurrenceId);
            if (po == null) {
                // The class ended and was purged or the occurrence disappeared -> not desired anymore.
                if (!presentOccurrenceIds.contains(prior.occurrenceId)) continue;
                // occurrence exists in work (new snapshot) but event isn't listed -> drop only when
                // that occurrence is inside the incoming coverage window (checked below via prior).
                ReminderSnapshot.Occurrence inc = incoming.get(prior.occurrenceId);
                if (inc != null) continue;
            }
            boolean confirmedOrChanged = po != null
                    && (incoming.containsKey(prior.occurrenceId)
                        || overlaps(po.startAt, po.endAt, snap.coverageStart, snap.coverageEnd));
            if (confirmedOrChanged) continue; // authoritative snapshot lists no such event -> cancelled
            if (!presentOccurrenceIds.contains(prior.occurrenceId)) continue;
            work.events.add(copyEvent(prior)); // provisional: beyond coverage, keep old event
        }

        for (ReminderSnapshot.Event inc : snap.events) {
            if (inc.triggerAt <= now) continue;
            if (now >= snap.coverageEnd) continue;
            ReminderSyncState.StoredEvent se = storedEvent(inc, snap.planVersion, snap.coverageEnd);
            ReminderSyncState.StoredEvent prior = priorEventById.get(inc.identity);
            if (prior != null) {
                se.registrationState = prior.registrationState;
                se.registrationDetail = prior.registrationDetail;
                // An unchanged event confirmed again by a shorter partial snapshot keeps the
                // longer validity guarantee of the older snapshot it is identical to.
                if (sameMetadata(prior, se)) {
                    se.coveredUntil = Math.max(prior.coveredUntil, snap.coverageEnd);
                }
            }
            work.events.add(se);
        }

        // --- lunch windows ---
        // Inside the incoming coverage the accepted snapshot is authoritative: old windows that
        // overlap it are replaced by whatever the snapshot lists. Outside coverage a still-future
        // old window stays useful until it ends. An account switch keeps nothing from the old
        // account. Reconcile later prunes windows whose endAt has passed.
        Set<String> seenLunches = new HashSet<>();
        List<ReminderSyncState.LunchWindow> mergedLunches = new ArrayList<>();
        for (ReminderSnapshot.LunchWindow inc : snap.lunches) {
            if (seenLunches.add(lunchKey(inc.startAt, inc.endAt))) {
                mergedLunches.add(storedLunch(inc));
            }
        }
        if (!accountSwitch) {
            for (ReminderSyncState.LunchWindow prior : old.lunches) {
                if (prior.endAt <= now) continue;
                if (overlaps(prior.startAt, prior.endAt, snap.coverageStart, snap.coverageEnd)) continue;
                if (seenLunches.add(lunchKey(prior.startAt, prior.endAt))) {
                    mergedLunches.add(copyLunch(prior));
                }
            }
        }
        Collections.sort(mergedLunches, new Comparator<ReminderSyncState.LunchWindow>() {
            @Override
            public int compare(ReminderSyncState.LunchWindow a, ReminderSyncState.LunchWindow b) {
                int c = Long.compare(a.startAt, b.startAt);
                return c != 0 ? c : Long.compare(a.endAt, b.endAt);
            }
        });
        work.lunches = mergedLunches;

        // pending removal keys that are again desired must not be cancelled
        Set<String> workIds = new HashSet<>();
        for (ReminderSyncState.StoredEvent e : work.events) workIds.add(e.identity);
        List<String> pending = new ArrayList<>();
        for (String key : work.pendingRemovals) if (!workIds.contains(key)) pending.add(key);
        work.pendingRemovals = pending;
        return work;
    }

    private void applyRemovals(List<String> pendingRemovals, List<PlanOperation> removals, long now) {
        List<PlanOperation> all = new ArrayList<>(removals);
        Set<String> keys = new HashSet<>();
        for (PlanOperation op : removals) keys.add(op.eventKey);
        for (String key : new ArrayList<>(pendingRemovals)) {
            if (!keys.contains(key)) {
                all.add(PlanOperation.remove(key));
                keys.add(key);
            }
        }
        if (all.isEmpty()) return;
        RegistrationReport report = applyPort(all, now);
        Set<String> confirmed = new HashSet<>();
        for (PlanOperation op : all) {
            RegistrationResult r = report == null ? null : report.find(op.eventKey);
            if (r != null && RegistrationResult.CANCELLED.equals(r.state)) confirmed.add(op.eventKey);
        }
        for (PlanOperation op : all) {
            if (confirmed.contains(op.eventKey)) pendingRemovals.remove(op.eventKey);
            else if (!pendingRemovals.contains(op.eventKey)) pendingRemovals.add(op.eventKey);
        }
    }

    private void applyRegistrations(List<PlanOperation> ops, long now) {
        if (ops.isEmpty()) return;
        RegistrationReport report = applyPort(ops, now);
        for (PlanOperation op : ops) {
            ReminderSyncState.StoredEvent e = state.findEvent(op.eventKey);
            if (e == null) continue;
            RegistrationResult r = report == null ? null : report.find(op.eventKey);
            if (r == null) {
                e.registrationState = RegistrationResult.PENDING;
            } else {
                e.registrationState = r.state;
                e.registrationDetail = r.detail;
            }
        }
    }

    private RegistrationReport applyPort(List<PlanOperation> ops, long now) {
        if (port == null) return null;
        try {
            return port.apply(ops, now);
        } catch (RuntimeException e) {
            return null;
        }
    }

    // ------------------------------------------------------------------ reconcile / clear / query

    /**
     * Recovery entry point for foreground resume, reboot, app update, time/timezone change and
     * permission recovery. Removes expired events (issuing REMOVE), retries unconfirmed
     * cancellations and re-registers pending/failed (or, with {@code reRegisterAll}, every still
     * valid future) event idempotently. Timezones never matter here: all comparisons are epoch ms.
     */
    public synchronized ReconcileResult reconcile(long nowMillis, boolean reRegisterAll) {
        if (state.accountScope.length() == 0) {
            List<String> pending = new ArrayList<>(state.pendingRemovals);
            applyRemovals(pending, new ArrayList<PlanOperation>(), nowMillis);
            state.pendingRemovals = pending;
            state.lunches = new ArrayList<>();
            boolean persisted = persistQuietly();
            return new ReconcileResult(0, 0, 0, 0, 0, 0, pending.size(), 0, persisted);
        }

        int removed = 0, expired = 0;
        List<PlanOperation> removals = new ArrayList<>();
        List<ReminderSyncState.StoredEvent> keepEvents = new ArrayList<>();
        for (ReminderSyncState.StoredEvent e : state.events) {
            boolean coverageExpired = nowMillis >= e.coveredUntil;
            boolean pastDue = nowMillis > e.triggerAt + DEFAULT_LATE_WINDOW_MS;
            if (coverageExpired || pastDue) {
                if (e.triggerAt > nowMillis) {
                    removals.add(PlanOperation.remove(e.identity));
                    removed++;
                    if (coverageExpired) expired++;
                } else {
                    removed++;
                    if (coverageExpired) expired++;
                }
            } else {
                keepEvents.add(e);
            }
        }
        List<ReminderSyncState.StoredOccurrence> keepOcc = new ArrayList<>();
        for (ReminderSyncState.StoredOccurrence o : state.occurrences) {
            if (o.endAt > nowMillis) keepOcc.add(o);
        }
        List<ReminderSyncState.LunchWindow> keepLunches = new ArrayList<>();
        for (ReminderSyncState.LunchWindow l : state.lunches) {
            if (l.endAt > nowMillis) keepLunches.add(l);
        }
        state.events = keepEvents;
        state.occurrences = keepOcc;
        state.lunches = keepLunches;

        List<String> pending = new ArrayList<>(state.pendingRemovals);
        Set<String> desired = new HashSet<>();
        for (ReminderSyncState.StoredEvent e : state.events) desired.add(e.identity);
        for (int i = pending.size() - 1; i >= 0; i--) if (desired.contains(pending.get(i))) pending.remove(i);
        applyRemovals(pending, removals, nowMillis);
        state.pendingRemovals = pending;

        List<PlanOperation> ops = new ArrayList<>();
        for (ReminderSyncState.StoredEvent e : state.events) {
            if (e.triggerAt <= nowMillis) continue; // fired within the late window; never re-register
            if (nowMillis >= e.coveredUntil) continue;
            if (reRegisterAll || !RegistrationResult.REGISTERED.equals(e.registrationState)) {
                ops.add(PlanOperation.update(e));
            }
        }
        // Persist pruning first, then apply registrations, then persist outcomes.
        persistQuietly();
        applyRegistrations(ops, nowMillis);
        boolean persisted = persistQuietly();
        return new ReconcileResult(removed, expired, ops.size(), countState("registered"),
                countState("pending"), countState("failed"), state.pendingRemovals.size(),
                computeValidUntil(nowMillis), persisted);
    }

    /**
     * Record a failed sync attempt reported by the page (offline, HTTP error, ...). The local
     * plan and its registrations are intentionally left untouched.
     */
    public synchronized void recordSyncFailure(long failedAtMillis, String reason) {
        state.lastAttemptAt = failedAtMillis;
        state.lastFailure = sanitizeReason(reason);
        persistQuietly();
    }

    private static String sanitizeReason(String reason) {
        if (reason == null || reason.length() == 0 || reason.length() > 40) return "unknown";
        for (int i = 0; i < reason.length(); i++) {
            char c = reason.charAt(i);
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == ':' || c == '_' || c == '-')) {
                return "unknown";
            }
        }
        return reason;
    }

    /** Logout / account removal: cancel every desired event and erase the account's plan. */
    public synchronized ClearResult clearAccount(long nowMillis) {
        int count = state.events.size();
        List<PlanOperation> removals = new ArrayList<>();
        List<String> pending = new ArrayList<>(state.pendingRemovals);
        for (ReminderSyncState.StoredEvent e : state.events) {
            removals.add(PlanOperation.remove(e.identity));
            if (!pending.contains(e.identity)) pending.add(e.identity);
        }
        applyRemovals(pending, removals, nowMillis);
        int cancelled = 0;
        for (ReminderSyncState.StoredEvent e : state.events) {
            if (!pending.contains(e.identity)) cancelled++;
        }
        ReminderSyncState cleared = new ReminderSyncState();
        cleared.pendingRemovals = pending;
        cleared.lastAttemptAt = nowMillis;
        state = cleared;
        boolean persisted = persistQuietly();
        return new ClearResult(count, cancelled, pending.size(), persisted);
    }

    public synchronized Status getStatus(long nowMillis) {
        int registered = countState("registered");
        int pending = countState("pending");
        int failed = countState("failed");
        int future = 0;
        for (ReminderSyncState.StoredEvent e : state.events) if (e.triggerAt > nowMillis) future++;
        boolean expired = state.accountScope.length() == 0 || nowMillis >= state.coverageEnd;
        long validUntil = computeValidUntil(nowMillis);
        return new Status(state.accountScope, state.planVersion, state.generatedAt, state.syncedAt,
                state.lastAttemptAt, state.lastSuccessAt, state.lastFailure, state.coverageStart,
                state.coverageEnd, validUntil, state.occurrences.size(), state.events.size(), future,
                registered, pending, failed, state.pendingRemovals.size(), expired, validUntil > nowMillis);
    }

    /**
     * Called by D3 immediately before it makes a sound / posts a notification. Returns false for
     * an event that was removed, belongs to another account, or whose coverage has run out.
     */
    public synchronized Validity isEventValid(String accountScope, String eventKey, long nowMillis,
                                               long lateWindowMillis) {
        if (state.accountScope.length() == 0) return new Validity(false, "no_plan");
        if (accountScope == null || !state.accountScope.equals(accountScope)) {
            return new Validity(false, "account_mismatch");
        }
        ReminderSyncState.StoredEvent e = state.findEvent(eventKey);
        if (e == null) return new Validity(false, "unknown_event");
        if (nowMillis >= e.coveredUntil) return new Validity(false, "coverage_expired");
        if (nowMillis < e.triggerAt - EARLY_WINDOW_MS) return new Validity(false, "too_early");
        long late = lateWindowMillis >= 0 ? lateWindowMillis : DEFAULT_LATE_WINDOW_MS;
        if (nowMillis > e.triggerAt + late) return new Validity(false, "too_late");
        return new Validity(true, "valid");
    }

    public synchronized Validity isEventValid(String accountScope, String eventKey, long nowMillis) {
        return isEventValid(accountScope, eventKey, nowMillis, DEFAULT_LATE_WINDOW_MS);
    }

    public synchronized List<ReminderSyncState.StoredEvent> events(long nowMillis) {
        List<ReminderSyncState.StoredEvent> copy = new ArrayList<>();
        for (ReminderSyncState.StoredEvent e : state.events) {
            if (nowMillis < e.coveredUntil) copy.add(copyEvent(e));
        }
        return copy;
    }

    public synchronized List<ReminderSyncState.StoredOccurrence> occurrences() {
        List<ReminderSyncState.StoredOccurrence> copy = new ArrayList<>();
        for (ReminderSyncState.StoredOccurrence o : state.occurrences) copy.add(copyOccurrence(o));
        return copy;
    }

    public synchronized ReminderSyncState snapshotState() {
        return state.copy();
    }

    // ------------------------------------------------------------------ helpers

    private long computeValidUntil(long now) {
        long max = 0;
        for (ReminderSyncState.StoredEvent e : state.events) {
            if (e.coveredUntil > now && e.coveredUntil > max) max = e.coveredUntil;
        }
        for (ReminderSyncState.StoredOccurrence o : state.occurrences) {
            if (o.endAt > now && o.coveredUntil > max) max = o.coveredUntil;
        }
        return max;
    }

    private int countState(String registrationState) {
        int n = 0;
        for (ReminderSyncState.StoredEvent e : state.events) {
            if (registrationState.equals(e.registrationState)) n++;
        }
        return n;
    }

    private boolean persistQuietly() {
        try {
            store.save(state);
            return true;
        } catch (IOException e) {
            state.lastFailure = "storage_write_error";
            return false;
        }
    }

    private static boolean overlaps(long start, long end, long windowStart, long windowEnd) {
        return end > windowStart && start < windowEnd;
    }

    private static boolean sameOccurrence(ReminderSyncState.StoredOccurrence a, ReminderSyncState.StoredOccurrence b) {
        return eq(a.subject, b.subject) && eq(a.teacher, b.teacher) && eq(a.topic, b.topic)
                && eq(a.actionText, b.actionText) && a.startAt == b.startAt && a.endAt == b.endAt;
    }

    private static boolean sameMetadata(ReminderSyncState.StoredEvent a, ReminderSyncState.StoredEvent b) {
        return a.triggerAt == b.triggerAt && eq(a.occurrenceId, b.occurrenceId)
                && eq(a.eventType, b.eventType) && eq(a.title, b.title) && eq(a.body, b.body)
                && eq(a.targetOccurrenceId, b.targetOccurrenceId);
    }

    private static boolean eq(String a, String b) {
        return a == null ? b == null : a.equals(b);
    }

    private static ReminderSyncState.StoredOccurrence storedOccurrence(ReminderSnapshot.Occurrence inc, String version) {
        ReminderSyncState.StoredOccurrence so = new ReminderSyncState.StoredOccurrence();
        so.occurrenceId = inc.occurrenceId;
        so.startAt = inc.startAt;
        so.endAt = inc.endAt;
        so.subject = inc.subject;
        so.teacher = inc.teacher;
        so.topic = inc.topic;
        so.actionText = inc.actionText;
        so.version = version;
        return so;
    }

    private static ReminderSyncState.StoredEvent storedEvent(ReminderSnapshot.Event inc, String snapshotVersion,
                                                             long coveredUntil) {
        ReminderSyncState.StoredEvent se = new ReminderSyncState.StoredEvent();
        se.identity = inc.identity;
        se.occurrenceId = inc.occurrenceId;
        se.eventType = inc.eventType;
        se.triggerAt = inc.triggerAt;
        se.version = inc.version == null || inc.version.isEmpty() ? snapshotVersion : inc.version;
        se.title = inc.title;
        se.body = inc.body;
        se.targetOccurrenceId = inc.targetOccurrenceId;
        se.coveredUntil = coveredUntil;
        return se;
    }

    private static ReminderSyncState.StoredOccurrence copyOccurrence(ReminderSyncState.StoredOccurrence o) {
        ReminderSyncState.StoredOccurrence n = new ReminderSyncState.StoredOccurrence();
        n.occurrenceId = o.occurrenceId; n.startAt = o.startAt; n.endAt = o.endAt; n.subject = o.subject;
        n.teacher = o.teacher; n.topic = o.topic; n.actionText = o.actionText; n.version = o.version;
        n.coveredUntil = o.coveredUntil;
        return n;
    }

    private static ReminderSyncState.LunchWindow storedLunch(ReminderSnapshot.LunchWindow inc) {
        ReminderSyncState.LunchWindow l = new ReminderSyncState.LunchWindow();
        l.startAt = inc.startAt;
        l.endAt = inc.endAt;
        return l;
    }

    private static ReminderSyncState.LunchWindow copyLunch(ReminderSyncState.LunchWindow source) {
        ReminderSyncState.LunchWindow l = new ReminderSyncState.LunchWindow();
        l.startAt = source.startAt;
        l.endAt = source.endAt;
        return l;
    }

    private static String lunchKey(long startAt, long endAt) {
        return startAt + ":" + endAt;
    }

    private static ReminderSyncState.StoredEvent copyEvent(ReminderSyncState.StoredEvent e) {
        ReminderSyncState.StoredEvent n = new ReminderSyncState.StoredEvent();
        n.identity = e.identity; n.occurrenceId = e.occurrenceId; n.eventType = e.eventType;
        n.triggerAt = e.triggerAt; n.version = e.version; n.title = e.title; n.body = e.body;
        n.targetOccurrenceId = e.targetOccurrenceId; n.coveredUntil = e.coveredUntil;
        n.registrationState = e.registrationState; n.registrationDetail = e.registrationDetail;
        return n;
    }
}
