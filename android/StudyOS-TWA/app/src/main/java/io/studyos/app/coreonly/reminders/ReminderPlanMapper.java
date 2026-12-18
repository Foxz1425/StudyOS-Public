// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import androidx.annotation.Nullable;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

import io.studyos.app.bells.ReminderEvent;
import io.studyos.app.bells.ReminderPlan;
import io.studyos.app.bells.ReminderType;
import io.studyos.app.reminders.sync.ReminderSyncState;

/**
 * D6 adapter from the D4 persisted plan to D3's native registration model.
 *
 * <p>D2 owns reminder policy. Every D2 event kind is mapped to its own D3 delivery kind: formal
 * class start/end, the auxiliary wrap-up / preparation / lunch-end reminders, and a back-to-back
 * end/start boundary as one start bell for the next class (never two bells at the same instant).
 * D2's generated title/body are carried through to D3 as optional notification copy. Ended
 * occurrences kept in D4's day coverage also contribute a past-only locator event so tapping an
 * older notification still resolves to the ORIGINAL class; D3 never schedules past events.
 */
public final class ReminderPlanMapper {
    public static final String TYPE_CLASS_END = "class_end";
    public static final String TYPE_CLASS_START = "class_start";
    public static final String TYPE_WRAP_UP = "wrap_up";
    public static final String TYPE_PREPARATION = "preparation";
    public static final String TYPE_LUNCH_END = "lunch_end";
    public static final String TYPE_CLASS_END_AND_START = "class_end_and_start";

    private ReminderPlanMapper() {}

    public static boolean isSupportedEventType(@Nullable String eventType) {
        return TYPE_CLASS_END.equals(eventType)
                || TYPE_CLASS_START.equals(eventType)
                || TYPE_WRAP_UP.equals(eventType)
                || TYPE_PREPARATION.equals(eventType)
                || TYPE_LUNCH_END.equals(eventType)
                || TYPE_CLASS_END_AND_START.equals(eventType);
    }

    @Nullable
    public static ReminderPlan toD3Plan(@Nullable ReminderSyncState state) {
        return toD3Plan(state, Collections.<String>emptySet());
    }

    /**
     * @param excludedD3Keys events being removed in the current D4 reconcile pass. They must not
     *                       be reintroduced by the ended-occurrence locator either.
     */
    @Nullable
    public static ReminderPlan toD3Plan(@Nullable ReminderSyncState state, Set<String> excludedD3Keys) {
        if (state == null || isBlank(state.accountScope) || isBlank(state.planVersion)) return null;
        if (excludedD3Keys == null) excludedD3Keys = Collections.emptySet();

        List<ReminderEvent> events = new ArrayList<>();
        Set<String> keys = new HashSet<>();
        for (ReminderSyncState.StoredEvent stored : state.events) {
            ReminderEvent mapped = mapEvent(state, stored);
            if (mapped == null) continue;
            String key = mapped.eventKey();
            if (excludedD3Keys.contains(key) || !keys.add(key)) continue;
            events.add(mapped);
        }

        long referenceNow = state.syncedAt > 0L ? state.syncedAt : state.coverageStart;
        for (ReminderSyncState.StoredOccurrence occurrence : state.occurrences) {
            if (occurrence.endAt > referenceNow) continue;
            if (occurrence.coveredUntil > 0L && referenceNow >= occurrence.coveredUntil) continue;
            String sessionId = sessionIdFromOccurrence(occurrence.occurrenceId);
            if (sessionId == null || isBlank(occurrence.subject)) continue;
            ReminderEvent locator = new ReminderEvent(
                    state.accountScope,
                    state.planVersion,
                    sessionId,
                    ReminderType.CLASS_END,
                    occurrence.endAt,
                    occurrence.startAt,
                    occurrence.endAt,
                    occurrence.subject,
                    occurrence.teacher,
                    occurrence.topic,
                    occurrence.actionText);
            String key = locator.eventKey();
            if (excludedD3Keys.contains(key) || !keys.add(key)) continue;
            events.add(locator);
        }

        long validFrom = state.syncedAt > 0L ? state.syncedAt : state.coverageStart;
        long validUntil = validUntil(state);
        if (validUntil <= validFrom) validUntil = validFrom + 1L;
        return new ReminderPlan(
                state.accountScope,
                state.planVersion,
                state.syncedAt,
                validFrom,
                validUntil,
                events);
    }

    @Nullable
    public static ReminderEvent mapEvent(ReminderSyncState state, ReminderSyncState.StoredEvent stored) {
        if (state == null || stored == null || stored.eventType == null || stored.eventType.trim().isEmpty()) {
            return null;
        }
        ReminderType type;
        String targetOccurrenceId;
        switch (stored.eventType) {
            case TYPE_CLASS_END:
                type = ReminderType.CLASS_END;
                targetOccurrenceId = firstNonBlank(stored.targetOccurrenceId, stored.occurrenceId);
                break;
            case TYPE_CLASS_START:
                type = ReminderType.CLASS_START;
                targetOccurrenceId = firstNonBlank(stored.targetOccurrenceId, stored.occurrenceId);
                break;
            case TYPE_WRAP_UP:
                type = ReminderType.WRAP_UP;
                targetOccurrenceId = firstNonBlank(stored.targetOccurrenceId, stored.occurrenceId);
                break;
            case TYPE_PREPARATION:
                type = ReminderType.PREPARATION;
                targetOccurrenceId = firstNonBlank(stored.targetOccurrenceId, stored.occurrenceId);
                break;
            case TYPE_LUNCH_END:
                type = ReminderType.LUNCH_END;
                targetOccurrenceId = firstNonBlank(stored.targetOccurrenceId, stored.occurrenceId);
                break;
            case TYPE_CLASS_END_AND_START:
                // One formal bell at a back-to-back boundary. D3 has no combined type; ringing a
                // synthetic end + start at the same instant would double-ring, so target the
                // starting class and keep D2's "next class" semantics.
                type = ReminderType.CLASS_START;
                targetOccurrenceId = firstNonBlank(stored.targetOccurrenceId, stored.occurrenceId);
                break;
            default:
                return null;
        }

        ReminderSyncState.StoredOccurrence occurrence = state.findOccurrence(targetOccurrenceId);
        if (occurrence == null || isBlank(occurrence.subject)) return null;
        String sessionId = sessionIdFromOccurrence(occurrence.occurrenceId);
        if (sessionId == null) return null;
        return new ReminderEvent(
                state.accountScope,
                state.planVersion,
                sessionId,
                type,
                stored.triggerAt,
                occurrence.startAt,
                occurrence.endAt,
                occurrence.subject,
                occurrence.teacher,
                occurrence.topic,
                occurrence.actionText,
                stored.title,
                stored.body);
    }

    @Nullable
    public static String d3EventKey(ReminderSyncState state, ReminderSyncState.StoredEvent event) {
        ReminderEvent mapped = mapEvent(state, event);
        return mapped == null ? null : mapped.eventKey();
    }

    public static long validUntil(ReminderSyncState state) {
        long max = Math.max(0L, state.coverageEnd);
        for (ReminderSyncState.StoredEvent event : state.events) {
            if (event.coveredUntil > max) max = event.coveredUntil;
        }
        for (ReminderSyncState.StoredOccurrence occurrence : state.occurrences) {
            if (occurrence.coveredUntil > max) max = occurrence.coveredUntil;
        }
        return max;
    }

    @Nullable
    public static String sessionIdFromOccurrence(@Nullable String occurrenceId) {
        if (occurrenceId == null || !occurrenceId.startsWith("session:")) return null;
        String raw = occurrenceId.substring("session:".length());
        try {
            int value = Integer.parseInt(raw);
            return value > 0 ? Integer.toString(value) : null;
        } catch (NumberFormatException e) {
            return null;
        }
    }

    private static String firstNonBlank(@Nullable String first, @Nullable String fallback) {
        return isBlank(first) ? (fallback == null ? "" : fallback) : first;
    }

    private static boolean isBlank(@Nullable String value) {
        return value == null || value.trim().isEmpty();
    }
}
