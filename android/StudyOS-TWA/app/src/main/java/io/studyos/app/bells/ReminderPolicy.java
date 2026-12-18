package io.studyos.app.bells;

import androidx.annotation.Nullable;

import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

/**
 * Pure decision logic for D3. No Android framework types are used here so the timing, identity,
 * validation and Doze-spacing rules are exercised by plain JVM tests.
 */
public final class ReminderPolicy {
    private ReminderPolicy() {}

    /**
     * An alarm delivered after this window is treated as an old bell and is not rung. Must match
     * the host UI's expectation that a tap at 10:56 still locates the 10:50 Math session; the
     * notification stays in the shade, only the sound is suppressed after the window.
     */
    public static final long MAX_LATENESS_MS = 120_000L;

    /**
     * setExactAndAllowWhileIdle is throttled by the platform while idle (the first-party docs say
     * at most once per nine minutes, and the API reference warns it can be "such as 15 minutes").
     * Auxiliary wrap-ups closer than this to an earlier wrap-up are not registered; core bells are
     * on setAlarmClock and are not affected by this spacing.
     */
    public static final long AUX_MIN_SPACING_MS = 15L * 60_000L;

    public enum Validation {
        OK,
        INVALID_EVENT,
        PLAN_UNAVAILABLE,
        PLAN_INVALID,
        EARLY,
        LATE,
        ACCOUNT_MISMATCH,
        VERSION_MISMATCH,
        OUTSIDE_COVERAGE
    }

    /**
     * Trigger-time check: current account, current plan version and timeliness. Membership of the
     * event list is intentionally not re-checked here: the version is the invalidation signal and
     * D4 may present a future-only list; D4 must bump the version on any plan change.
     */
    public static Validation validateForDispatch(@Nullable ReminderEvent event,
                                                 @Nullable ReminderPlan plan,
                                                 long now) {
        if (event == null || event.validateShape() != null) return Validation.INVALID_EVENT;
        if (plan == null) return Validation.PLAN_UNAVAILABLE;
        if (plan.validateShape() != null) return Validation.PLAN_INVALID;
        if (now < event.triggerAtEpochMs) return Validation.EARLY;
        if (now - event.triggerAtEpochMs > MAX_LATENESS_MS) return Validation.LATE;
        if (!event.accountScope.equals(plan.accountScope)) return Validation.ACCOUNT_MISMATCH;
        if (!event.planVersion.equals(plan.planVersion)) return Validation.VERSION_MISMATCH;
        if (!plan.covers(now)) return Validation.OUTSIDE_COVERAGE;
        return Validation.OK;
    }

    /**
     * Click-time safe locator. Reuses the existing {@code /today?session=<int>} entry, and
     * returns null when the notification was never posted, the account differs, the plan is
     * unavailable/expired, the session was removed by a newer plan version, or the session id is
     * not the integer id the existing Today page selects by. The plan version alone is enough to
     * locate the original session while it is unchanged; after a version change the session must
     * still exist in the current plan with the same id and absolute start/end.
     */
    @Nullable
    public static String safeSessionLocatorPath(@Nullable ReminderEvent event,
                                                @Nullable ReminderPlan plan,
                                                long now,
                                                boolean wasPosted) {
        if (!wasPosted || event == null || plan == null) return null;
        if (plan.validateShape() != null) return null;
        if (!event.accountScope.equals(plan.accountScope)) return null;
        if (!plan.covers(now)) return null;
        if (!event.planVersion.equals(plan.planVersion) && !plan.containsSession(event)) return null;
        try {
            int sessionId = Integer.parseInt(event.sessionId);
            if (sessionId <= 0) return null;
            return "/today?session=" + sessionId;
        } catch (NumberFormatException e) {
            return null;
        }
    }

    public enum ApplyAction {
        SET_ALARM_CLOCK,
        SET_EXACT_ALLOW_WHILE_IDLE,
        SKIP_PAST,
        SKIP_ALREADY_HANDLED,
        SKIP_AUX_SPACING,
        SKIP_INVALID,
        SKIP_OUTSIDE_COVERAGE,
        SKIP_DUPLICATE
    }

    public static final class ApplyDecision {
        public final ReminderEvent event;
        public final ApplyAction action;
        @Nullable
        public final String detail;

        ApplyDecision(ReminderEvent event, ApplyAction action, @Nullable String detail) {
            this.event = event;
            this.action = action;
            this.detail = detail;
        }
    }

    /**
     * Decides what D3 should register for a plan snapshot. Events already handled are never
     * scheduled again (identity excludes version). Past events are not backfilled. Auxiliary
     * auxiliary reminders (wrap-up, preparation, lunch-end) within {@link #AUX_MIN_SPACING_MS} of
     * an earlier valid auxiliary are dropped to keep the idle-throttled channel usable; all core
     * boundaries use setAlarmClock and are never affected by this spacing.
     */
    public static List<ApplyDecision> planApply(ReminderPlan plan,
                                                Set<String> handledKeys,
                                                long now) {
        List<ApplyDecision> decisions = new ArrayList<>();
        List<ReminderEvent> auxiliary = new ArrayList<>();
        for (ReminderEvent event : plan.events) {
            if (event == null) continue;
            if (event.validateShape() != null) continue;
            if (!event.accountScope.equals(plan.accountScope)
                    || !event.planVersion.equals(plan.planVersion)) continue;
            if (event.type.auxiliary) auxiliary.add(event);
        }

        Set<String> allowedAux = allowedAuxKeys(auxiliary);
        Set<String> seen = new HashSet<>();
        for (ReminderEvent event : plan.events) {
            if (event == null) {
                decisions.add(new ApplyDecision(null, ApplyAction.SKIP_INVALID, "EVENT_NULL"));
                continue;
            }
            String shape = event.validateShape();
            if (shape != null) {
                decisions.add(new ApplyDecision(event, ApplyAction.SKIP_INVALID, shape));
                continue;
            }
            if (!event.accountScope.equals(plan.accountScope)
                    || !event.planVersion.equals(plan.planVersion)) {
                decisions.add(new ApplyDecision(event, ApplyAction.SKIP_INVALID, "PLAN_MISMATCH"));
                continue;
            }
            String key = event.eventKey();
            if (!seen.add(key)) {
                decisions.add(new ApplyDecision(event, ApplyAction.SKIP_DUPLICATE, "DUPLICATE_KEY"));
                continue;
            }
            if (event.triggerAtEpochMs < now) {
                decisions.add(new ApplyDecision(event, ApplyAction.SKIP_PAST, "TRIGGER_IN_PAST"));
                continue;
            }
            if (!plan.covers(event.triggerAtEpochMs)) {
                decisions.add(new ApplyDecision(event, ApplyAction.SKIP_OUTSIDE_COVERAGE,
                        "TRIGGER_OUTSIDE_COVERAGE"));
                continue;
            }
            if (handledKeys.contains(key)) {
                decisions.add(new ApplyDecision(event, ApplyAction.SKIP_ALREADY_HANDLED,
                        "ALREADY_HANDLED"));
                continue;
            }
            if (event.type.auxiliary && !allowedAux.contains(key)) {
                decisions.add(new ApplyDecision(event, ApplyAction.SKIP_AUX_SPACING,
                        "AUX_WITHIN_" + AUX_MIN_SPACING_MS + "MS_OF_EARLIER_AUX"));
                continue;
            }
            ApplyAction action = event.type.auxiliary
                    ? ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE
                    : ApplyAction.SET_ALARM_CLOCK;
            decisions.add(new ApplyDecision(event, action, null));
        }
        return decisions;
    }

    /**
     * Greedy deterministic spacing: sort by trigger (then eventKey) and accept an auxiliary only
     * when it is at least {@link #AUX_MIN_SPACING_MS} after the last ACCEPTED auxiliary. A
     * rejected auxiliary must not shadow a later one (a 10:46 rejected wrap-up does not block an
     * 11:00 one that is 15 minutes after the accepted 10:45 wrap-up). Past/handled auxiliaries
     * still count as accepted for spacing because their idle dispatch may already have consumed
     * the platform quota.
     */
    private static Set<String> allowedAuxKeys(List<ReminderEvent> auxiliaries) {
        List<ReminderEvent> sorted = new ArrayList<>(auxiliaries);
        java.util.Collections.sort(sorted, (a, b) -> {
            int byTime = Long.compare(a.triggerAtEpochMs, b.triggerAtEpochMs);
            return byTime != 0 ? byTime : a.eventKey().compareTo(b.eventKey());
        });
        Set<String> allowed = new HashSet<>();
        long lastAccepted = Long.MIN_VALUE;
        boolean any = false;
        for (ReminderEvent aux : sorted) {
            if (!any || aux.triggerAtEpochMs - lastAccepted >= AUX_MIN_SPACING_MS) {
                allowed.add(aux.eventKey());
                lastAccepted = aux.triggerAtEpochMs;
                any = true;
            }
        }
        return allowed;
    }
}
