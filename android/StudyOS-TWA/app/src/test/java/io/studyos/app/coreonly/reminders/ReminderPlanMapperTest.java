// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

import java.util.Collections;
import java.util.HashSet;

import io.studyos.app.bells.ReminderEvent;
import io.studyos.app.bells.ReminderPlan;
import io.studyos.app.bells.ReminderPolicy;
import io.studyos.app.bells.ReminderText;
import io.studyos.app.bells.ReminderType;
import io.studyos.app.reminders.sync.ReminderSyncState;

public class ReminderPlanMapperTest {
    private static final long T = 1_797_530_000_000L; // arbitrary positive epoch base
    private static final long MIN = 60_000L;

    private static ReminderSyncState.StoredOccurrence occ(String id, long start, long end,
                                                           String subject, String action) {
        ReminderSyncState.StoredOccurrence o = new ReminderSyncState.StoredOccurrence();
        o.occurrenceId = id;
        o.startAt = start;
        o.endAt = end;
        o.subject = subject;
        o.teacher = "";
        o.topic = "topic";
        o.actionText = action;
        o.version = "v-old";
        o.coveredUntil = end + 14 * 24 * 60 * MIN;
        return o;
    }

    private static ReminderSyncState.StoredEvent ev(String identity, String occurrenceId,
                                                     String type, long trigger, String target) {
        ReminderSyncState.StoredEvent e = new ReminderSyncState.StoredEvent();
        e.identity = identity;
        e.occurrenceId = occurrenceId;
        e.eventType = type;
        e.triggerAt = trigger;
        e.targetOccurrenceId = target;
        e.coveredUntil = trigger + 14 * 24 * 60 * MIN;
        return e;
    }

    private static ReminderSyncState stateAt1056() {
        ReminderSyncState s = new ReminderSyncState();
        s.accountScope = "account:7";
        s.planVersion = "v1-new";
        s.syncedAt = T + 56 * MIN; // 10:56
        s.coverageStart = T;
        s.coverageEnd = T + 14 * 24 * 60 * MIN;
        s.generatedAt = s.syncedAt - 1000L;
        s.occurrences.add(occ("session:101", T, T + 50 * MIN, "数学", "先读题干，标出已知条件。"));
        s.occurrences.add(occ("session:102", T + 55 * MIN, T + 90 * MIN, "英语", "先朗读单词表 10 分钟。"));
        // At 10:56 only future English reminders remain in D4's state.
        s.events.add(ev("e-wrap", "session:102", "wrap_up", T + 85 * MIN, "session:102"));
        s.events.add(ev("e-end", "session:102", "class_end", T + 90 * MIN, "session:102"));
        return s;
    }

    @Test
    public void endedOccurrenceLocatorResolvesOldMathNotificationAfterVersionChange() {
        ReminderSyncState state = stateAt1056();
        ReminderPlan plan = ReminderPlanMapper.toD3Plan(state);
        assertNotNull(plan);

        ReminderEvent oldMathEnd = new ReminderEvent(
                "account:7", "v1-old", "101", ReminderType.CLASS_END, T + 50 * MIN,
                T, T + 50 * MIN, "数学", "", "topic", "先读题干，标出已知条件。");
        assertNotNull(ReminderPlanMapper.mapEvent(state, ev("old", "session:101",
                "class_end", T + 50 * MIN, "session:101")));

        // The new version dropped Math's public events, but the ended-occurrence locator must keep
        // the original session in the plan's event list for D3's safe click resolver.
        assertTrue(plan.containsSession(oldMathEnd));
        assertEquals("/today?session=101",
                ReminderPolicy.safeSessionLocatorPath(oldMathEnd, plan, T + 56 * MIN, true));
        assertEquals(3, plan.events.size()); // locator + English wrap/end
    }

    @Test
    public void removalExclusionAlsoRemovesEndedLocator() {
        ReminderSyncState state = stateAt1056();
        ReminderPlan full = ReminderPlanMapper.toD3Plan(state);
        ReminderEvent locator = null;
        for (ReminderEvent event : full.events) {
            if ("101".equals(event.sessionId)
                    && event.type == ReminderType.CLASS_END
                    && event.triggerAtEpochMs == T + 50 * MIN) {
                locator = event;
            }
        }
        assertNotNull(locator);
        assertEquals(ReminderType.CLASS_END, locator.type);
        assertEquals("101", locator.sessionId);

        ReminderPlan withoutMathLocator = ReminderPlanMapper.toD3Plan(
                state, new HashSet<>(Collections.singletonList(locator.eventKey())));
        assertNotNull(withoutMathLocator);
        assertFalse(withoutMathLocator.containsSession(locator));
        assertEquals(2, withoutMathLocator.events.size());
    }

    @Test
    public void backToBackBoundaryIsOneFormalStartBellForTheNextClass() {
        ReminderSyncState s = new ReminderSyncState();
        s.accountScope = "account:7";
        s.planVersion = "v1-backtoback";
        s.syncedAt = T - MIN;
        s.coverageStart = T - MIN;
        s.coverageEnd = T + 2 * 60 * MIN;
        s.occurrences.add(occ("session:201", T, T + 50 * MIN, "数学", "数学动作"));
        s.occurrences.add(occ("session:202", T + 50 * MIN, T + 90 * MIN, "英语", "英语动作"));
        s.events.add(ev("e-switch", "session:201", "class_end_and_start",
                T + 50 * MIN, "session:202"));

        ReminderPlan plan = ReminderPlanMapper.toD3Plan(s);
        assertNotNull(plan);
        ReminderEvent event = null;
        for (ReminderEvent candidate : plan.events) {
            if ("202".equals(candidate.sessionId)) event = candidate;
        }
        assertNotNull(event);
        assertEquals(ReminderType.CLASS_START, event.type);
        assertEquals("英语", event.subject);
        assertEquals(T + 50 * MIN, event.triggerAtEpochMs);
        assertEquals("202", event.sessionId);
    }

    @Test
    public void preparationAndLunchEndAreSupportedAsTheirOwnAuxiliaryTypes() {
        ReminderSyncState s = stateAt1056();
        ReminderSyncState.StoredEvent prep = ev("prep", "session:102", "preparation",
                T + 50 * MIN, "session:102");
        ReminderSyncState.StoredEvent lunch = ev("lunch", "session:102", "lunch_end",
                T + 51 * MIN, "session:102");
        prep.title = "英语 · 先朗读单词表";
        prep.body = "10:55–11:30 上课，还有 5 分钟。";
        lunch.title = "英语 · 午休结束";
        lunch.body = "午休 10:50 结束。下一课：英语 10:55–11:30 上课。";
        assertTrue(ReminderPlanMapper.isSupportedEventType("preparation"));
        assertTrue(ReminderPlanMapper.isSupportedEventType("lunch_end"));
        assertTrue(ReminderPlanMapper.isSupportedEventType("wrap_up"));
        assertTrue(ReminderPlanMapper.isSupportedEventType("class_start"));
        assertTrue(ReminderPlanMapper.isSupportedEventType("class_end"));
        assertTrue(ReminderPlanMapper.isSupportedEventType("class_end_and_start"));
        assertFalse(ReminderPlanMapper.isSupportedEventType(null));
        assertFalse(ReminderPlanMapper.isSupportedEventType(""));
        assertFalse(ReminderPlanMapper.isSupportedEventType("preparation_unknown"));

        ReminderEvent mappedPrep = ReminderPlanMapper.mapEvent(s, prep);
        assertNotNull(mappedPrep);
        assertEquals(ReminderType.PREPARATION, mappedPrep.type);
        assertTrue(mappedPrep.type.auxiliary);
        assertEquals("英语", mappedPrep.subject);
        assertEquals("英语 · 先朗读单词表", mappedPrep.title);
        assertEquals("10:55–11:30 上课，还有 5 分钟。", mappedPrep.body);
        assertNotNull(mappedPrep.eventKey());

        ReminderEvent mappedLunch = ReminderPlanMapper.mapEvent(s, lunch);
        assertNotNull(mappedLunch);
        assertEquals(ReminderType.LUNCH_END, mappedLunch.type);
        assertTrue(mappedLunch.type.auxiliary);
        assertEquals("英语 · 午休结束", mappedLunch.title);
        assertEquals("午休 10:50 结束。下一课：英语 10:55–11:30 上课。", mappedLunch.body);

        s.events.add(prep);
        s.events.add(lunch);
        ReminderPlan plan = ReminderPlanMapper.toD3Plan(s);
        assertNotNull(plan);
        boolean sawPreparation = false;
        boolean sawLunchEnd = false;
        for (ReminderEvent event : plan.events) {
            if (event.type == ReminderType.PREPARATION) {
                sawPreparation = true;
                assertEquals(T + 50 * MIN, event.triggerAtEpochMs);
            }
            if (event.type == ReminderType.LUNCH_END) {
                sawLunchEnd = true;
                assertEquals(T + 51 * MIN, event.triggerAtEpochMs);
            }
        }
        assertTrue(sawPreparation);
        assertTrue(sawLunchEnd);
        // preparation + lunch_end + wrap_up + class_end + the ended-occurrence locator
        assertEquals(5, plan.events.size());
    }

    @Test
    public void d2TitleAndBodyOverrideNativeCopyAndMissingOverrideFallsBack() {
        ReminderSyncState s = stateAt1056();
        ReminderSyncState.StoredEvent prep = ev("prep", "session:102", "preparation",
                T + 50 * MIN, "session:102");
        prep.title = "英语 · 先朗读单词表";
        prep.body = "10:55–11:30 上课，还有 5 分钟。下一课：数学 11:35–12:15。";
        ReminderEvent overridden = ReminderPlanMapper.mapEvent(s, prep);
        assertNotNull(overridden);
        assertEquals("英语 · 先朗读单词表", ReminderText.title(overridden));
        assertEquals("10:55–11:30 上课，还有 5 分钟。下一课：数学 11:35–12:15。"
                        + "\n先做：先朗读单词表 10 分钟。",
                ReminderText.body(overridden));

        prep.title = null;
        prep.body = null;
        ReminderEvent fallback = ReminderPlanMapper.mapEvent(s, prep);
        assertNotNull(fallback);
        assertEquals("", fallback.title);
        assertEquals("", fallback.body);
        assertEquals("英语 · 先朗读单词表 10 分钟。", ReminderText.title(fallback));
        assertTrue(ReminderText.body(fallback).startsWith(
                ReminderText.formatTime(fallback.sessionEndEpochMs) + " 下课"));
        assertTrue(ReminderText.body(fallback).contains("先做：先朗读单词表 10 分钟。"));

        // D2's own body already carrying the action must not get a duplicate instruction.
        prep.body = "10:55–11:30 上课，还有 5 分钟。请先朗读单词表 10 分钟。";
        ReminderEvent withAction = ReminderPlanMapper.mapEvent(s, prep);
        assertNotNull(withAction);
        assertFalse(ReminderText.body(withAction).contains("先做："));
    }

    @Test
    public void titleAndBodyAreNotPartOfD3Identity() {
        ReminderSyncState s = stateAt1056();
        ReminderSyncState.StoredEvent first = ev("e1", "session:102", "wrap_up",
                T + 85 * MIN, "session:102");
        first.title = "旧文案";
        first.body = "旧正文";
        ReminderSyncState.StoredEvent second = ev("e2", "session:102", "wrap_up",
                T + 85 * MIN, "session:102");
        second.title = "新文案";
        second.body = "新正文";
        ReminderEvent a = ReminderPlanMapper.mapEvent(s, first);
        ReminderEvent b = ReminderPlanMapper.mapEvent(s, second);
        assertNotNull(a);
        assertNotNull(b);
        assertEquals(a.eventKey(), b.eventKey());
        assertEquals(a.requestCode(), b.requestCode());
        assertFalse(a.equals(b));
    }

    @Test
    public void planVersionAndD3IdentityDoNotUseD4HashAsSessionId() {
        ReminderPlan plan = ReminderPlanMapper.toD3Plan(stateAt1056());
        assertNotNull(plan);
        assertEquals("v1-new", plan.planVersion);
        for (ReminderEvent event : plan.events) {
            assertTrue(event.sessionId.equals("101") || event.sessionId.equals("102"));
            assertEquals("v1-new", event.planVersion);
        }
    }
}
