// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;
import org.junit.After;
import org.junit.Before;

import java.time.LocalDateTime;
import java.time.ZoneOffset;
import java.util.List;

import io.studyos.app.StudyServerConfig;
import io.studyos.app.reminders.sync.ReminderSyncState;

/**
 * Pure JVM tests for the live-class state machine, day cache and click resolution. No Android
 * framework classes are loaded here.
 */
public final class ClassroomLiveStateTest {
    private static final ZoneOffset SHANGHAI = ZoneOffset.ofHours(8);
    private static final long BELL = ClassroomLiveState.BELL_WINDOW_MS;

    @Before
    public void useTestServer() {
        StudyServerConfig.initialize("https://study.example.test", null);
    }

    @After
    public void resetServer() {
        StudyServerConfig.initialize(StudyServerConfig.FALLBACK_ORIGIN, null);
    }

    private static long at(int day, int hour, int minute) {
        return at(day, hour, minute, 0);
    }

    private static long at(int day, int hour, int minute, int second) {
        return LocalDateTime.of(2026, 12, day, hour, minute, second)
                .toInstant(SHANGHAI).toEpochMilli();
    }

    private static long atMs(int day, int hour, int minute, int second, int millis) {
        return at(day, hour, minute, second) + millis;
    }

    private static ReminderSyncState.StoredOccurrence occurrence(
            int id, long startAt, long endAt, String subject, String topic, String action,
            long coveredUntil) {
        ReminderSyncState.StoredOccurrence o = new ReminderSyncState.StoredOccurrence();
        o.occurrenceId = "session:" + id;
        o.startAt = startAt;
        o.endAt = endAt;
        o.subject = subject;
        o.topic = topic;
        o.actionText = action;
        o.version = "v";
        o.coveredUntil = coveredUntil;
        return o;
    }

    private static ReminderSyncState state(String planVersion, long coverageEnd,
                                           ReminderSyncState.StoredOccurrence... occurrences) {
        ReminderSyncState state = new ReminderSyncState();
        state.accountScope = "account-a";
        state.planVersion = planVersion;
        state.coverageStart = at(18, 0, 0);
        state.coverageEnd = coverageEnd;
        for (ReminderSyncState.StoredOccurrence o : occurrences) state.occurrences.add(o);
        return state;
    }

    private static void addLunch(ReminderSyncState state, long startAt, long endAt) {
        ReminderSyncState.LunchWindow lunch = new ReminderSyncState.LunchWindow();
        lunch.startAt = startAt;
        lunch.endAt = endAt;
        state.lunches.add(lunch);
    }

    private static ClassroomLiveState.DayCache cache(ReminderSyncState state, long now) {
        return ClassroomLiveState.reconcileDayCache(null, state, now);
    }

    private static ClassroomLiveState.Result eval(ReminderSyncState state,
                                                  ClassroomLiveState.DayCache cache,
                                                  long now) {
        return ClassroomLiveState.evaluate(state, cache, now, BELL);
    }

    private static ReminderSyncState fullDayState() {
        long coverage = at(18, 23, 59, 59);
        return state("plan-1", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "练习", coverage),
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "阅读", "背单词", coverage));
    }

    @Test
    public void mathToEnglishFullDayStateTableAndAfterSchoolCancels() {
        ReminderSyncState state = fullDayState();
        ClassroomLiveState.DayCache cache = cache(state, at(18, 7, 0));

        ClassroomLiveState.Result before = eval(state, cache, at(18, 7, 30));
        assertEquals(ClassroomLiveState.Phase.BEFORE_FIRST, before.phase);
        assertEquals(ClassroomLiveState.IconKind.LESSON, before.icon);
        assertEquals("下一节 · 数学", before.title);
        assertEquals("08:00 上课", before.text);
        assertEquals("before:session:1:" + at(18, 8, 0), before.token);
        assertEquals(at(18, 8, 0), before.countdownTargetAt);
        assertTrue(before.hasCountdown);
        assertFalse(before.hasProgress);
        assertEquals(0.0, before.progress, 0.0);
        assertEquals(0L, before.progressStartAt);
        assertEquals(0L, before.progressEndAt);
        assertEquals("session:1", before.targetOccurrenceId);
        assertEquals("s:1", before.targetClassId);
        assertEquals("2026-12-18", before.targetDate);
        assertEquals(at(18, 8, 0), before.targetStartAt);

        ClassroomLiveState.Result startBell = eval(state, cache, at(18, 8, 0));
        assertEquals(ClassroomLiveState.Phase.START_BELL, startBell.phase);
        assertEquals(ClassroomLiveState.IconKind.BELL, startBell.icon);
        assertEquals("数学 上课", startBell.title);
        assertEquals("class:session:1:" + at(18, 8, 0), startBell.token);
        assertEquals(at(18, 8, 45), startBell.countdownTargetAt);
        assertTrue(startBell.hasCountdown);
        assertTrue(startBell.hasProgress);
        assertEquals(at(18, 8, 0), startBell.progressStartAt);
        assertEquals(at(18, 8, 45), startBell.progressEndAt);
        assertEquals("session:1", startBell.targetOccurrenceId);
        assertEquals("课堂进行中", startBell.publicText);

        ClassroomLiveState.Result stillStartBell = eval(state, cache, atMs(18, 8, 0, 3, 999));
        assertEquals(ClassroomLiveState.Phase.START_BELL, stillStartBell.phase);
        assertEquals(startBell.token, stillStartBell.token);

        ClassroomLiveState.Result inClass = eval(state, cache, at(18, 8, 0, 4));
        assertEquals(ClassroomLiveState.Phase.IN_CLASS, inClass.phase);
        assertEquals(ClassroomLiveState.IconKind.LESSON, inClass.icon);
        assertEquals("数学 · 函数", inClass.title);
        assertEquals("08:45 下课", inClass.text);
        assertEquals(startBell.token, inClass.token);
        assertEquals(at(18, 8, 45), inClass.countdownTargetAt);
        assertTrue(inClass.hasProgress);
        assertEquals(4000.0 / (45.0 * 60.0 * 1000.0), inClass.progress, 1e-9);
        assertTrue(inClass.bigText.contains("函数"));
        assertTrue(inClass.bigText.contains("练习"));
        assertTrue(inClass.bigText.contains("08:45 下课"));
        assertTrue(inClass.bigText.contains("下一节 09:00 英语"));
        assertEquals("s:1", inClass.targetClassId);

        ClassroomLiveState.Result midway = eval(state, cache, at(18, 8, 22, 30));
        assertEquals(ClassroomLiveState.Phase.IN_CLASS, midway.phase);
        assertEquals(0.5, midway.progress, 1e-9);
        assertEquals(50, midway.progressPercent());

        ClassroomLiveState.Result endBell = eval(state, cache, at(18, 8, 45));
        assertEquals(ClassroomLiveState.Phase.END_BELL, endBell.phase);
        assertEquals(ClassroomLiveState.IconKind.BELL, endBell.icon);
        assertEquals("数学 下课", endBell.title);
        assertEquals("休息 15 分钟，09:00 上英语", endBell.text);
        assertEquals("gap:session:1:" + at(18, 8, 45) + "->session:2:" + at(18, 9, 0),
                endBell.token);
        assertEquals(at(18, 9, 0), endBell.countdownTargetAt);
        assertTrue(endBell.hasCountdown);
        assertTrue(endBell.hasProgress);
        assertEquals(at(18, 8, 45), endBell.progressStartAt);
        assertEquals(at(18, 9, 0), endBell.progressEndAt);
        assertEquals(0.0, endBell.progress, 0.0);
        assertEquals("session:2", endBell.targetOccurrenceId);
        assertEquals("s:2", endBell.targetClassId);
        assertEquals(at(18, 9, 0), endBell.targetStartAt);
        assertEquals("即将上课", endBell.publicText);

        ClassroomLiveState.Result stillEndBell = eval(state, cache, atMs(18, 8, 45, 3, 999));
        assertEquals(ClassroomLiveState.Phase.END_BELL, stillEndBell.phase);
        assertEquals(endBell.token, stillEndBell.token);

        ClassroomLiveState.Result breakStart = eval(state, cache, at(18, 8, 45, 4));
        assertEquals(ClassroomLiveState.Phase.BREAK, breakStart.phase);
        assertEquals(ClassroomLiveState.IconKind.BREAK, breakStart.icon);
        assertEquals(ClassroomLiveState.BreakKind.SHORT, breakStart.breakKind);
        assertEquals("课间休息", breakStart.title);
        assertEquals("09:00 上英语", breakStart.text);
        assertEquals(endBell.token, breakStart.token);
        assertEquals(at(18, 9, 0), breakStart.countdownTargetAt);
        assertTrue(breakStart.hasProgress);
        assertEquals(at(18, 8, 45), breakStart.progressStartAt);
        assertEquals(at(18, 9, 0), breakStart.progressEndAt);
        assertEquals("session:2", breakStart.targetOccurrenceId);

        ClassroomLiveState.Result breakMid = eval(state, cache, at(18, 8, 52, 30));
        assertEquals(ClassroomLiveState.Phase.BREAK, breakMid.phase);
        assertEquals(0.5, breakMid.progress, 1e-9);
        assertTrue(breakMid.bigText.contains("休息 15 分钟，09:00 上英语"));
        assertTrue(breakMid.bigText.contains("数学 下课"));
        assertTrue(breakMid.bigText.contains("下一节 英语"));

        ClassroomLiveState.Result englishBell = eval(state, cache, at(18, 9, 0));
        assertEquals(ClassroomLiveState.Phase.START_BELL, englishBell.phase);
        assertEquals(ClassroomLiveState.IconKind.BELL, englishBell.icon);
        assertEquals("英语 上课", englishBell.title);
        assertEquals("class:session:2:" + at(18, 9, 0), englishBell.token);
        assertFalse(endBell.token.equals(englishBell.token));
        assertEquals(at(18, 9, 45), englishBell.countdownTargetAt);
        assertEquals("session:2", englishBell.targetOccurrenceId);
        assertEquals(0.0, englishBell.progress, 1e-9);

        ClassroomLiveState.Result englishClass = eval(state, cache, at(18, 9, 0, 4));
        assertEquals(ClassroomLiveState.Phase.IN_CLASS, englishClass.phase);
        assertEquals(ClassroomLiveState.IconKind.LESSON, englishClass.icon);
        assertEquals("英语 · 阅读", englishClass.title);
        assertEquals(englishBell.token, englishClass.token);
        assertEquals(at(18, 9, 45), englishClass.countdownTargetAt);
        assertFalse(englishClass.bigText.contains("下一节"));

        ClassroomLiveState.Result afterSchool = eval(state, cache, at(18, 9, 45));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, afterSchool.phase);
        assertEquals(ClassroomLiveState.IconKind.NONE, afterSchool.icon);
        assertEquals(ClassroomLiveState.BreakKind.NONE, afterSchool.breakKind);
        assertEquals("", afterSchool.token);
        assertEquals("", afterSchool.title);
        assertEquals("", afterSchool.text);
        assertEquals("", afterSchool.targetOccurrenceId);
        assertEquals("", afterSchool.targetClassId);
        assertEquals("", afterSchool.targetDate);
        assertEquals(0L, afterSchool.countdownTargetAt);
        assertFalse(afterSchool.hasCountdown);
        assertFalse(afterSchool.hasProgress);
        assertEquals(0.0, afterSchool.progress, 0.0);
        assertEquals(0L, afterSchool.progressStartAt);
        assertEquals(0L, afterSchool.progressEndAt);
        assertEquals("", afterSchool.publicTitle);
        assertEquals("", afterSchool.publicText);
    }

    /**
     * StudyOS Sunset / ColorOS fluid cloud: the last lesson of the real seven-period day ends at
     * 18:00. The live card must end there even though D4 still holds tomorrow's classes, even if
     * the day cache is stale, and even if the occurrence was already pruned from the sync state.
     * Its countdown never goes negative and tomorrow's lesson is never attached to today's card.
     */
    @Test
    public void lastLessonBoundaryCancelsWithTomorrowInStateAndNeverShowsNegativeOrNextDay() {
        long coverage = at(19, 23, 59, 59);
        long tomorrowStart = at(19, 10, 0);
        long tomorrowEnd = at(19, 10, 50);
        ReminderSyncState state = state("plan-next-day", coverage,
                occurrence(1, at(18, 17, 30), at(18, 18, 0), "生物", "江西卷", "整理错题", coverage),
                occurrence(2, tomorrowStart, tomorrowEnd, "数学", "导数", "复习", coverage));
        ClassroomLiveState.DayCache cache = cache(state, at(18, 17, 30));

        long lastMs = atMs(18, 17, 59, 59, 999);
        ClassroomLiveState.Result last = eval(state, cache, lastMs);
        assertEquals(ClassroomLiveState.Phase.IN_CLASS, last.phase);
        assertEquals(at(18, 18, 0), last.countdownTargetAt);
        assertTrue("countdown target is in the future, never negative",
                last.countdownTargetAt - lastMs > 0L);
        assertTrue(last.hasCountdown && last.hasProgress);
        assertFalse(last.bigText.contains("下一节 "));

        ClassroomLiveState.Result boundary = eval(state, cache, at(18, 18, 0));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, boundary.phase);
        assertEquals("", boundary.token);
        assertEquals("", boundary.title);
        assertEquals("", boundary.text);
        assertEquals("", boundary.targetOccurrenceId);
        assertEquals("", boundary.targetDate);
        assertEquals(0L, boundary.countdownTargetAt);
        assertFalse(boundary.hasCountdown);
        assertFalse(boundary.countdownTargetAt > 0L);
        assertFalse(boundary.targetStartAt > 0L);

        ClassroomLiveState.Result later = eval(state, cache, at(18, 23, 0));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, later.phase);
        assertEquals("", later.targetOccurrenceId);

        // D4 prunes ended occurrences: the persisted same-plan day cache still has today's last
        // lesson. Re-evaluating at/after the boundary must cancel, never wake the old token.
        ReminderSyncState pruned = state("plan-next-day", coverage,
                occurrence(2, tomorrowStart, tomorrowEnd, "数学", "导数", "复习", coverage));
        ClassroomLiveState.DayCache mergedCache =
                ClassroomLiveState.reconcileDayCache(cache, pruned, at(18, 18, 0));
        ClassroomLiveState.Result prunedBoundary = eval(pruned, mergedCache, at(18, 18, 0));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, prunedBoundary.phase);
        assertEquals("", prunedBoundary.targetOccurrenceId);
        assertEquals(at(18, 18, 0), at(18, 18, 0));
        // A stale cache from the same plan on the next day is ignored and never leaks into
        // tomorrow's legitimate BEFORE_FIRST card.
        ClassroomLiveState.Result nextMorning = eval(pruned, mergedCache, at(19, 9, 0));
        assertEquals(ClassroomLiveState.Phase.BEFORE_FIRST, nextMorning.phase);
        assertEquals("下一节 · 数学", nextMorning.title);
        assertEquals(tomorrowStart, nextMorning.countdownTargetAt);
        assertEquals("2026-12-19", nextMorning.targetDate);

        // Cold path (no cache at all, D4 already pruned): still cancelled after school.
        ClassroomLiveState.Result cold = eval(pruned, null, at(18, 18, 30));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, cold.phase);
        assertEquals("", cold.targetOccurrenceId);
    }

    @Test
    public void blankTopicIsOmittedFromInClassTitleAndBeforeFirstIsReady() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState state = state("plan-blank", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "   ", "", coverage));
        ClassroomLiveState.DayCache cache = cache(state, at(18, 7, 0));

        ClassroomLiveState.Result before = eval(state, cache, at(18, 7, 50));
        assertEquals(ClassroomLiveState.Phase.BEFORE_FIRST, before.phase);
        assertEquals("下一节 · 数学", before.title);
        assertEquals("08:00 上课", before.text);
        assertFalse(before.hasProgress);
        assertFalse(before.bigText.contains("  \n"));

        ClassroomLiveState.Result inClass = eval(state, cache, at(18, 8, 10));
        assertEquals(ClassroomLiveState.Phase.IN_CLASS, inClass.phase);
        assertEquals("数学", inClass.title);
        assertFalse(inClass.title.contains("·"));
        assertEquals("", inClass.topic);
        assertEquals("08:45 下课", inClass.text);
    }

    @Test
    public void breakLabelsUseActualLunchWindowsAndRelativeGapLengths() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState state = state("plan-breaks", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "", "", coverage),
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "", "", coverage),
                occurrence(3, at(18, 10, 0), at(18, 10, 45), "物理", "", "", coverage),
                occurrence(4, at(18, 11, 45), at(18, 12, 30), "化学", "", "", coverage),
                occurrence(5, at(18, 14, 0), at(18, 14, 45), "生物", "", "", coverage));
        addLunch(state, at(18, 12, 30), at(18, 14, 0));
        ClassroomLiveState.DayCache earlyCache = cache(state, at(18, 7, 0));

        // A 15-minute gap is the day's shortest non-lunch gap, so it is a normal break.
        ClassroomLiveState.Result normal = eval(state, earlyCache, at(18, 8, 47));
        assertEquals(ClassroomLiveState.Phase.BREAK, normal.phase);
        assertEquals(ClassroomLiveState.BreakKind.SHORT, normal.breakKind);
        assertEquals("课间休息", normal.title);
        assertEquals("09:00 上英语", normal.text);
        assertEquals(ClassroomLiveState.IconKind.BREAK, normal.icon);
        assertEquals(at(18, 9, 0), normal.countdownTargetAt);

        // A 60-minute gap is >= 2x the 15-minute smallest non-lunch gap: 大课间.
        ClassroomLiveState.Result longBreak = eval(state, earlyCache, at(18, 11, 0));
        assertEquals(ClassroomLiveState.Phase.BREAK, longBreak.phase);
        assertEquals(ClassroomLiveState.BreakKind.LONG, longBreak.breakKind);
        assertEquals("大课间", longBreak.title);
        assertEquals("11:45 上化学", longBreak.text);
        assertEquals(at(18, 11, 45), longBreak.countdownTargetAt);
        assertEquals(at(18, 10, 45), longBreak.progressStartAt);
        assertEquals(at(18, 11, 45), longBreak.progressEndAt);
        assertEquals(0.25, longBreak.progress, 1e-9);
        assertTrue(longBreak.bigText.contains("休息 60 分钟，11:45 上化学"));

        // D4 prunes the ended occurrence and the ended lunch window; the day cache retains both.
        ReminderSyncState pruned = state("plan-breaks", coverage,
                occurrence(5, at(18, 14, 0), at(18, 14, 45), "生物", "", "", coverage));
        ClassroomLiveState.DayCache prunedCache =
                ClassroomLiveState.reconcileDayCache(earlyCache, pruned, at(18, 13, 15));
        assertEquals(1, prunedCache.lunches.size());
        assertEquals(at(18, 12, 30), prunedCache.lunches.get(0).startAt);
        assertTrue(prunedCache.occurrences.size() >= 1);

        ClassroomLiveState.Result lunch = eval(pruned, prunedCache, at(18, 13, 15));
        assertEquals(ClassroomLiveState.Phase.BREAK, lunch.phase);
        assertEquals(ClassroomLiveState.BreakKind.LUNCH, lunch.breakKind);
        assertEquals("午休", lunch.title);
        assertEquals("14:00 上生物", lunch.text);
        assertEquals(at(18, 14, 0), lunch.countdownTargetAt);
        assertEquals(at(18, 12, 30), lunch.progressStartAt);
        assertEquals(at(18, 14, 0), lunch.progressEndAt);
        assertEquals(0.5, lunch.progress, 1e-9);
        assertEquals("session:5", lunch.targetOccurrenceId);
        assertTrue(lunch.bigText.contains("休息 90 分钟，14:00 上生物"));

        // After the lunch window ends, the gap that started exactly at lunch.startAt stays 午休.
        ClassroomLiveState.Result afterLunchWindow = eval(pruned, prunedCache, at(18, 13, 45));
        assertEquals(ClassroomLiveState.Phase.BREAK, afterLunchWindow.phase);
        assertEquals(ClassroomLiveState.BreakKind.LUNCH, afterLunchWindow.breakKind);
        assertEquals("午休", afterLunchWindow.title);

        // Without lunch data the same 90-minute gap is classified from gap lengths, never 午休.
        ReminderSyncState noLunch = state("plan-breaks", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "", "", coverage),
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "", "", coverage),
                occurrence(3, at(18, 10, 0), at(18, 10, 45), "物理", "", "", coverage),
                occurrence(4, at(18, 11, 45), at(18, 12, 30), "化学", "", "", coverage),
                occurrence(5, at(18, 14, 0), at(18, 14, 45), "生物", "", "", coverage));
        ClassroomLiveState.Result notLunch = eval(noLunch, cache(noLunch, at(18, 7, 0)),
                at(18, 13, 15));
        assertEquals(ClassroomLiveState.Phase.BREAK, notLunch.phase);
        assertEquals(ClassroomLiveState.BreakKind.LONG, notLunch.breakKind);
        assertEquals("大课间", notLunch.title);
        assertFalse("午休".equals(notLunch.title));
    }

    @Test
    public void lunchWindowLabelsLunchEvenWhenGapStartedBeforeLunch() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState state = state("plan-lunch-mid", coverage,
                occurrence(1, at(18, 11, 0), at(18, 11, 30), "数学", "", "", coverage),
                occurrence(2, at(18, 14, 0), at(18, 14, 45), "英语", "", "", coverage));
        addLunch(state, at(18, 12, 0), at(18, 13, 30));
        ClassroomLiveState.DayCache cache = cache(state, at(18, 7, 0));

        ClassroomLiveState.Result insideLunch = eval(state, cache, at(18, 12, 30));
        assertEquals(ClassroomLiveState.Phase.BREAK, insideLunch.phase);
        assertEquals(ClassroomLiveState.BreakKind.LUNCH, insideLunch.breakKind);
        assertEquals("午休", insideLunch.title);
        assertEquals(at(18, 11, 30), insideLunch.progressStartAt);
        assertEquals(at(18, 14, 0), insideLunch.progressEndAt);
        assertEquals(at(18, 14, 0), insideLunch.targetStartAt);
    }

    @Test
    public void expiredCoverageAndUnreliableTimesCancelEverything() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState active = state("plan-1", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "", coverage));
        ClassroomLiveState.DayCache activeCache = cache(active, at(18, 7, 0));
        assertEquals(ClassroomLiveState.Phase.IN_CLASS,
                eval(active, activeCache, at(18, 8, 10)).phase);

        // Expired state coverage cancels even while a class interval would otherwise be active.
        ReminderSyncState expired = state("plan-1", at(18, 8, 9),
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "", coverage));
        ClassroomLiveState.Result expiredResult = eval(expired, activeCache, at(18, 8, 10));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, expiredResult.phase);
        assertEquals(ClassroomLiveState.IconKind.NONE, expiredResult.icon);
        assertFalse(expiredResult.hasProgress);
        assertFalse(expiredResult.hasCountdown);

        // A class in progress whose own coveredUntil expired is not trustworthy: cancel, do not
        // fall through to a fake break or countdown.
        ReminderSyncState activeUnreliable = state("plan-1", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "",
                        at(18, 8, 5)),
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "", "", coverage));
        ClassroomLiveState.Result unreliableActive =
                eval(activeUnreliable, cache(activeUnreliable, at(18, 7, 0)), at(18, 8, 10));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, unreliableActive.phase);

        // An upcoming class with expired coverage is not a reliable next class.
        ReminderSyncState unreliableNext = state("plan-1", coverage,
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "", "", at(18, 8, 5)));
        ClassroomLiveState.Result unreliable =
                eval(unreliableNext, cache(unreliableNext, at(18, 7, 0)), at(18, 8, 30));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, unreliable.phase);

        // Empty account cancels regardless of leftover occurrences.
        ReminderSyncState noAccount = state("plan-1", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "", "", coverage));
        noAccount.accountScope = "";
        assertEquals(ClassroomLiveState.Phase.CANCELLED,
                eval(noAccount, activeCache, at(18, 8, 10)).phase);
    }

    @Test
    public void cacheKeepsEndedTodayAcrossPruneAndResetsOnPlanOrDayChange() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState beforeEnd = state("plan-1", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "", coverage),
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "阅读", "", coverage));
        ClassroomLiveState.DayCache cache1 =
                ClassroomLiveState.reconcileDayCache(null, beforeEnd, at(18, 7, 0));
        assertEquals(2, cache1.occurrences.size());
        assertEquals("plan-1", cache1.planVersion);
        assertEquals("2026-12-18", cache1.date);

        // Simulate D4 reconcile after Math ended: occurrences list no longer has Math.
        ReminderSyncState pruned = state("plan-1", coverage,
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "阅读", "", coverage));
        ClassroomLiveState.DayCache cache2 =
                ClassroomLiveState.reconcileDayCache(cache1, pruned, at(18, 8, 45, 2));
        assertEquals(2, cache2.occurrences.size());
        ClassroomLiveState.Result endBell = eval(pruned, cache2, at(18, 8, 45, 2));
        assertEquals(ClassroomLiveState.Phase.END_BELL, endBell.phase);
        assertEquals("数学 下课", endBell.title);
        assertEquals("休息 15 分钟，09:00 上英语", endBell.text);
        ClassroomLiveState.Result afterBell = eval(pruned, cache2, at(18, 8, 45, 10));
        assertEquals(ClassroomLiveState.Phase.BREAK, afterBell.phase);
        assertTrue(afterBell.bigText.contains("数学 下课"));
        assertEquals("英语", afterBell.subject);

        // A new planVersion resets the cache to fresh state occurrences; an old ended class that
        // the new plan no longer lists must not be carried over.
        ReminderSyncState newPlan = state("plan-2", coverage,
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "阅读", "", coverage));
        ClassroomLiveState.DayCache cache3 =
                ClassroomLiveState.reconcileDayCache(cache2, newPlan, at(18, 8, 45, 10));
        assertEquals("plan-2", cache3.planVersion);
        assertEquals(1, cache3.occurrences.size());
        assertEquals("session:2", cache3.occurrences.get(0).occurrenceId);
        ClassroomLiveState.Result reset = eval(newPlan, cache3, at(18, 8, 45, 10));
        assertEquals(ClassroomLiveState.Phase.BEFORE_FIRST, reset.phase);
        assertEquals("下一节 · 英语", reset.title);

        // A cancelled class disappears from fresh state and, with the same planVersion, is not
        // resurrected because the cache only preserves ended-today occurrences.
        ReminderSyncState cancelledNext = state("plan-1", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "", coverage));
        ClassroomLiveState.DayCache cacheCancelled =
                ClassroomLiveState.reconcileDayCache(cache1, cancelledNext, at(18, 8, 30));
        assertEquals(1, cacheCancelled.occurrences.size());
        ClassroomLiveState.Result noNext = eval(cancelledNext, cacheCancelled, at(18, 8, 30));
        assertEquals(ClassroomLiveState.Phase.IN_CLASS, noNext.phase);
        assertEquals("数学 · 函数", noNext.title);
        ClassroomLiveState.Result gone = eval(cancelledNext, cacheCancelled, at(18, 8, 45));
        assertEquals(ClassroomLiveState.Phase.CANCELLED, gone.phase);

        // The next Shanghai day resets the cache and never carries yesterday's ended class.
        ReminderSyncState nextDay = state("plan-1", at(19, 23, 59, 59),
                occurrence(3, at(19, 9, 0), at(19, 9, 45), "语文", "", "",
                        at(19, 23, 59, 59)));
        ClassroomLiveState.DayCache cacheNextDay =
                ClassroomLiveState.reconcileDayCache(cache1, nextDay, at(19, 8, 0));
        assertEquals("2026-12-19", cacheNextDay.date);
        assertEquals(1, cacheNextDay.occurrences.size());
        assertEquals("session:3", cacheNextDay.occurrences.get(0).occurrenceId);
        ClassroomLiveState.Result nextMorning = eval(nextDay, cacheNextDay, at(19, 8, 0));
        assertEquals(ClassroomLiveState.Phase.BEFORE_FIRST, nextMorning.phase);
        assertEquals("下一节 · 语文", nextMorning.title);

        // Overnight classes (ending after midnight or starting before today) are excluded.
        ReminderSyncState overnight = state("plan-over", coverage,
                occurrence(7, at(18, 23, 30), at(19, 0, 15), "夜间课", "", "", coverage),
                occurrence(8, at(17, 23, 30), at(18, 0, 15), "凌晨课", "", "", coverage));
        ClassroomLiveState.DayCache overnightCache =
                ClassroomLiveState.reconcileDayCache(null, overnight, at(18, 23, 40));
        assertEquals(0, overnightCache.occurrences.size());
        assertEquals(ClassroomLiveState.Phase.CANCELLED,
                eval(overnight, overnightCache, at(18, 23, 40)).phase);
    }

    @Test
    public void cacheJsonRoundTripPreservesOccurrencesAndLunches() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState state = state("plan-codec", coverage,
                occurrence(1, at(18, 12, 0), at(18, 12, 45), "数学", "函数", "练习", coverage),
                occurrence(2, at(18, 14, 0), at(18, 14, 45), "英语", "阅读", "背单词", coverage));
        addLunch(state, at(18, 12, 45), at(18, 14, 0));
        ClassroomLiveState.DayCache original = cache(state, at(18, 7, 0));

        String json = ClassroomLiveState.encodeCache(original);
        assertNotNull(json);
        assertFalse(json.contains("token"));
        ClassroomLiveState.DayCache decoded = ClassroomLiveState.decodeCache(json);
        assertNotNull(decoded);
        assertEquals(original.planVersion, decoded.planVersion);
        assertEquals(original.date, decoded.date);
        assertEquals(2, decoded.occurrences.size());
        assertEquals("session:1", decoded.occurrences.get(0).occurrenceId);
        assertEquals("数学", decoded.occurrences.get(0).subject);
        assertEquals("函数", decoded.occurrences.get(0).topic);
        assertEquals("练习", decoded.occurrences.get(0).actionText);
        assertEquals(coverage, decoded.occurrences.get(0).coveredUntil);
        assertEquals(1, decoded.lunches.size());
        assertEquals(at(18, 12, 45), decoded.lunches.get(0).startAt);
        assertEquals(at(18, 14, 0), decoded.lunches.get(0).endAt);

        // Decoded cache evaluates exactly like the original.
        assertEquals(eval(state, original, at(18, 13, 0)).breakKind,
                eval(state, decoded, at(18, 13, 0)).breakKind);
        assertNull(ClassroomLiveState.decodeCache(null));
        assertNull(ClassroomLiveState.decodeCache("not json"));
        assertNull(ClassroomLiveState.decodeCache("{\"planVersion\":"));
    }

    @Test
    public void movedNextClassReplacesOldCountdownAndTargetOnPlanChange() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState oldPlan = state("plan-old", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "", coverage),
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "阅读", "", coverage));
        ClassroomLiveState.DayCache oldCache = cache(oldPlan, at(18, 7, 0));
        ClassroomLiveState.Result oldNext = eval(oldPlan, oldCache, at(18, 8, 50));
        assertEquals(ClassroomLiveState.Phase.BREAK, oldNext.phase);
        assertEquals(at(18, 9, 0), oldNext.countdownTargetAt);
        assertEquals("session:2", oldNext.targetOccurrenceId);

        // New plan version: next class moved from 09:00 to 09:30 and now has a new topic.
        ReminderSyncState moved = state("plan-moved", coverage,
                occurrence(2, at(18, 9, 30), at(18, 10, 15), "英语", "听力", "", coverage));
        ClassroomLiveState.DayCache movedCache =
                ClassroomLiveState.reconcileDayCache(oldCache, moved, at(18, 8, 50));
        assertEquals("plan-moved", movedCache.planVersion);
        assertEquals(1, movedCache.occurrences.size());
        ClassroomLiveState.Result beforeMoved = eval(moved, movedCache, at(18, 8, 50));
        assertEquals(ClassroomLiveState.Phase.BEFORE_FIRST, beforeMoved.phase);
        assertEquals("下一节 · 英语", beforeMoved.title);
        assertEquals(at(18, 9, 30), beforeMoved.countdownTargetAt);
        assertEquals(at(18, 9, 30), beforeMoved.targetStartAt);
        assertEquals("session:2", beforeMoved.targetOccurrenceId);
        assertTrue(beforeMoved.bigText.contains("听力"));
        assertFalse(beforeMoved.token.equals(oldNext.token));
        assertFalse(beforeMoved.hasProgress);

        // The old 09:00 start no longer triggers a class; the moved 09:30 start does.
        assertEquals(ClassroomLiveState.Phase.BEFORE_FIRST, eval(moved, movedCache, at(18, 9, 0)).phase);
        ClassroomLiveState.Result movedStart = eval(moved, movedCache, at(18, 9, 30));
        assertEquals(ClassroomLiveState.Phase.START_BELL, movedStart.phase);
        assertEquals("英语 上课", movedStart.title);
        assertEquals(at(18, 10, 15), movedStart.countdownTargetAt);
        ClassroomLiveState.Result movedClass = eval(moved, movedCache, at(18, 9, 30, 4));
        assertEquals(ClassroomLiveState.Phase.IN_CLASS, movedClass.phase);
        assertEquals("英语 · 听力", movedClass.title);
        assertEquals(movedStart.token, movedClass.token);
    }

    @Test
    public void clickResolutionMovesExpiredCancelledAndEscapesClassId() {
        long coverage = at(18, 23, 59, 59);
        ReminderSyncState state = state("plan-1", coverage,
                occurrence(1, at(18, 8, 0), at(18, 8, 45), "数学", "函数", "", coverage),
                occurrence(2, at(18, 9, 0), at(18, 9, 45), "英语", "阅读", "", coverage));
        ClassroomLiveState.DayCache cache = cache(state, at(18, 7, 0));
        List<ClassroomLiveState.ClassOccurrence> current =
                ClassroomLiveState.currentOccurrences(state);
        String expectedMath =
                "https://study.example.test/timetable?date=2026-12-18&lesson=s:1";
        String expectedEnglish =
                "https://study.example.test/timetable?date=2026-12-18&lesson=s:2";
        String root = "https://study.example.test/";

        ClassroomLiveState.ClickTarget math =
                new ClassroomLiveState.ClickTarget("session:1", "s:1", "2026-12-18", at(18, 8, 0));
        assertEquals(expectedMath,
                ClassroomLiveState.resolveClickUrl(current, cache, math, at(18, 7, 30)));
        // Expired Math while in the gap: fall back to the next class today.
        assertEquals(expectedEnglish,
                ClassroomLiveState.resolveClickUrl(current, cache, math, at(18, 8, 50)));
        // Expired Math while English is active: choose the active class.
        assertEquals(expectedEnglish,
                ClassroomLiveState.resolveClickUrl(current, cache, math, at(18, 9, 10)));
        // Everything ended: safe app root, even though the day cache still holds ended classes.
        assertEquals(root,
                ClassroomLiveState.resolveClickUrl(current, cache, math, at(18, 9, 50)));

        // Cancelled target (id no longer exists): active, else next today, else root.
        ClassroomLiveState.ClickTarget cancelled =
                new ClassroomLiveState.ClickTarget("session:9", "s:9", "2026-12-18", 0L);
        assertEquals(expectedMath,
                ClassroomLiveState.resolveClickUrl(current, cache, cancelled, at(18, 8, 10)));
        assertEquals(expectedEnglish,
                ClassroomLiveState.resolveClickUrl(current, cache, cancelled, at(18, 8, 50)));
        assertEquals(root,
                ClassroomLiveState.resolveClickUrl(current, cache, cancelled, at(18, 9, 50)));

        // Break click target is the next class: its target still exists until it ends, so a tap
        // during the gap opens the next class preview.
        ClassroomLiveState.ClickTarget english =
                new ClassroomLiveState.ClickTarget("session:2", "s:2", "2026-12-18", at(18, 9, 0));
        assertEquals(expectedEnglish,
                ClassroomLiveState.resolveClickUrl(current, cache, english, at(18, 8, 50)));

        // A moved class uses its current occurrence date, even when that date is another day.
        ReminderSyncState movedState = state("plan-2", coverage,
                occurrence(2, at(19, 10, 0), at(19, 10, 45), "英语", "阅读", "", coverage));
        ClassroomLiveState.ClickTarget movedTarget =
                new ClassroomLiveState.ClickTarget("session:2", "s:2", "2026-12-18", at(18, 9, 0));
        assertEquals("https://study.example.test/timetable?date=2026-12-19&lesson=s:2",
                ClassroomLiveState.resolveClickUrl(
                        ClassroomLiveState.currentOccurrences(movedState), null,
                        movedTarget, at(18, 9, 10)));

        // Moved later on the same day still opens the recorded occurrence by its class id.
        ReminderSyncState movedSameDay = state("plan-3", coverage,
                occurrence(2, at(18, 10, 0), at(18, 10, 45), "英语", "阅读", "", coverage));
        assertEquals(expectedEnglish,
                ClassroomLiveState.resolveClickUrl(
                        ClassroomLiveState.currentOccurrences(movedSameDay), cache,
                        movedTarget, at(18, 9, 10)));

        // Class ids are query-escaped; ':' stays readable. No token/extra data can enter.
        ClassroomLiveState.ClassOccurrence odd = new ClassroomLiveState.ClassOccurrence(
                "session:abc/def?x=1", at(18, 8, 0), at(18, 8, 45), "数学", "", "", coverage);
        assertEquals("https://study.example.test/timetable?date=2026-12-18&lesson=s:abc%2Fdef%3Fx%3D1",
                ClassroomLiveState.clickUrl(odd, null));
        ClassroomLiveState.ClassOccurrence custom = new ClassroomLiveState.ClassOccurrence(
                "custom id", at(18, 8, 0), at(18, 8, 45), "数学", "", "", coverage);
        assertEquals("https://study.example.test/timetable?date=2026-12-18&lesson=s:9",
                ClassroomLiveState.clickUrl(custom, "s:9"));
    }

    @Test
    public void publicFieldsAreGenericAndNeverLeakClassContentOrTimes() {
        ReminderSyncState state = fullDayState();
        ClassroomLiveState.DayCache cache = cache(state, at(18, 7, 0));
        long[] instants = {
                at(18, 7, 30), at(18, 8, 0), at(18, 8, 10), at(18, 8, 45),
                at(18, 8, 45, 4), at(18, 9, 0), at(18, 9, 10)
        };
        for (long now : instants) {
            ClassroomLiveState.Result r = eval(state, cache, now);
            assertEquals("StudyOS", r.publicTitle);
            assertTrue("课堂进行中".equals(r.publicText) || "即将上课".equals(r.publicText));
            if (r.phase == ClassroomLiveState.Phase.START_BELL
                    || r.phase == ClassroomLiveState.Phase.IN_CLASS) {
                assertEquals("课堂进行中", r.publicText);
            } else {
                assertEquals("即将上课", r.publicText);
            }
            String pub = r.publicTitle + " " + r.publicText;
            assertFalse(pub, pub.contains("数学"));
            assertFalse(pub, pub.contains("英语"));
            assertFalse(pub, pub.contains("函数"));
            assertFalse(pub, pub.contains("阅读"));
            assertFalse(pub, pub.contains("练习"));
            assertFalse(pub, pub.contains("背单词"));
            assertFalse(pub, pub.contains("08:"));
            assertFalse(pub, pub.contains("09:"));
            assertFalse(pub, pub.contains(":"));
            assertFalse(pub, pub.contains("分钟"));
            assertFalse(pub, pub.contains("下课"));
            assertFalse(pub, pub.contains("课间"));
            assertFalse(pub, pub.contains("午休"));
        }
    }
}
