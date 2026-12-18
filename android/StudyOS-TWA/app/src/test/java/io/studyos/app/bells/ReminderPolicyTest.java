package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;
import org.json.JSONObject;

import java.time.LocalDateTime;
import java.time.ZoneId;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TimeZone;

/** Pure JVM tests for the shared 2026-12-18 Math/English case and D3 decisions. */
public class ReminderPolicyTest {
    private static final ZoneId SHANGHAI = ZoneId.of("Asia/Shanghai");

    private static long at(int hour, int minute) {
        return LocalDateTime.of(2026, 12, 18, hour, minute)
                .atZone(SHANGHAI).toInstant().toEpochMilli();
    }

    private static long at(int hour, int minute, int second, int millis) {
        return LocalDateTime.of(2026, 12, 18, hour, minute, second)
                .atZone(SHANGHAI).toInstant().toEpochMilli() + millis;
    }

    private static ReminderEvent mathEnd(String version) {
        return new ReminderEvent("acct-a", version, "101", ReminderType.CLASS_END,
                at(10, 50), at(10, 0), at(10, 50), "数学", "李老师", "函数与导数", "整理错题");
    }

    private static ReminderEvent mathWrap(String version) {
        return new ReminderEvent("acct-a", version, "101", ReminderType.WRAP_UP,
                at(10, 45), at(10, 0), at(10, 50), "数学", "李老师", "函数与导数", "整理错题");
    }

    private static ReminderEvent mathPreparation(String version) {
        return new ReminderEvent("acct-a", version, "101", ReminderType.PREPARATION,
                at(9, 55), at(10, 0), at(10, 50), "数学", "李老师", "函数与导数", "整理错题");
    }

    private static ReminderEvent mathLunchEnd(String version) {
        return new ReminderEvent("acct-a", version, "101", ReminderType.LUNCH_END,
                at(9, 10), at(10, 0), at(10, 50), "数学", "", "", "整理错题");
    }

    private static ReminderEvent englishStart(String version) {
        return new ReminderEvent("acct-a", version, "102", ReminderType.CLASS_START,
                at(10, 55), at(10, 55), at(11, 30), "英语", "王老师", "必修二 Unit 3", "精读一篇文章并整理生词");
    }

    private static ReminderPlan plan(ReminderEvent... events) {
        return new ReminderPlan("acct-a", "v1", at(10, 0), at(0, 0), at(23, 59),
                Arrays.asList(events));
    }

    @Test
    public void eventIdentityExcludesVersionAndIsStable() {
        ReminderEvent v1 = mathEnd("v1");
        ReminderEvent v2 = mathEnd("v2");
        assertEquals(v1.eventKey(), v2.eventKey());
        assertEquals(v1.requestCode(), v2.requestCode());
        assertNotEquals(v1.eventKey(), englishStart("v1").eventKey());
        assertNotEquals(v1.eventKey(), mathWrap("v1").eventKey());
        ReminderEvent anotherAccount = new ReminderEvent("acct-b", "v1", "101",
                ReminderType.CLASS_END, at(10, 50), at(10, 0), at(10, 50), "数学", "", "", "");
        assertNotEquals(v1.eventKey(), anotherAccount.eventKey());
        ReminderEvent anotherTime = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.CLASS_END, at(10, 51), at(10, 0), at(10, 50), "数学", "", "", "");
        assertNotEquals(v1.eventKey(), anotherTime.eventKey());
    }

    @Test
    public void dispatchValidatesCurrentAccountVersionTimeAndCoverage() {
        ReminderEvent event = mathEnd("v1");
        ReminderPlan current = plan(mathWrap("v1"), event, englishStart("v1"));

        assertEquals(ReminderPolicy.Validation.OK,
                ReminderPolicy.validateForDispatch(event, current, at(10, 50)));
        assertEquals(ReminderPolicy.Validation.OK,
                ReminderPolicy.validateForDispatch(event, current, at(10, 50, 0, 650)));
        assertEquals(ReminderPolicy.Validation.OK,
                ReminderPolicy.validateForDispatch(event, current, at(10, 52)));
        assertEquals(ReminderPolicy.Validation.LATE,
                ReminderPolicy.validateForDispatch(event, current, at(10, 52, 0, 1)));
        assertEquals(ReminderPolicy.Validation.EARLY,
                ReminderPolicy.validateForDispatch(event, current, at(10, 49, 59, 999)));
        assertEquals(ReminderPolicy.Validation.PLAN_UNAVAILABLE,
                ReminderPolicy.validateForDispatch(event, null, at(10, 50)));

        ReminderPlan newVersion = new ReminderPlan("acct-a", "v2", at(10, 0),
                at(0, 0), at(23, 59), current.events);
        assertEquals(ReminderPolicy.Validation.VERSION_MISMATCH,
                ReminderPolicy.validateForDispatch(event, newVersion, at(10, 50)));

        ReminderPlan newAccount = new ReminderPlan("acct-b", "v1", at(10, 0),
                at(0, 0), at(23, 59), current.events);
        assertEquals(ReminderPolicy.Validation.ACCOUNT_MISMATCH,
                ReminderPolicy.validateForDispatch(event, newAccount, at(10, 50)));

        ReminderPlan endsAtTrigger = new ReminderPlan("acct-a", "v1", at(10, 0),
                at(0, 0), at(10, 50), Collections.<ReminderEvent>emptyList());
        assertEquals(ReminderPolicy.Validation.OUTSIDE_COVERAGE,
                ReminderPolicy.validateForDispatch(event, endsAtTrigger, at(10, 50)));

        ReminderEvent broken = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.CLASS_END, at(10, 50), at(10, 0), at(10, 50), " ", "", "", "");
        assertEquals(ReminderPolicy.Validation.INVALID_EVENT,
                ReminderPolicy.validateForDispatch(broken, current, at(10, 50)));
    }

    @Test
    public void planApplyRegistersCoreAlarmsAndAuxiliaryBestEffort() {
        ReminderEvent wrap = mathWrap("v1");
        ReminderEvent end = mathEnd("v1");
        ReminderEvent start = englishStart("v1");
        List<ReminderPolicy.ApplyDecision> decisions = ReminderPolicy.planApply(
                plan(wrap, end, start), Collections.<String>emptySet(), at(10, 40));

        Map<String, ReminderPolicy.ApplyDecision> byKey = byKey(decisions);
        assertEquals(3, decisions.size());
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                byKey.get(wrap.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                byKey.get(end.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                byKey.get(start.eventKey()).action);

        // After 10:45 the wrap-up is past and is not backfilled; the two core bells remain.
        List<ReminderPolicy.ApplyDecision> afterWrap = ReminderPolicy.planApply(
                plan(wrap, end, start), Collections.<String>emptySet(), at(10, 46));
        Map<String, ReminderPolicy.ApplyDecision> afterMap = byKey(afterWrap);
        assertEquals(ReminderPolicy.ApplyAction.SKIP_PAST, afterMap.get(wrap.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                afterMap.get(end.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                afterMap.get(start.eventKey()).action);

        // A handled core event is not registered again, even if the plan version changes.
        Set<String> handled = new HashSet<>(Collections.singletonList(end.eventKey()));
        Map<String, ReminderPolicy.ApplyDecision> handledMap = byKey(
                ReminderPolicy.planApply(plan(wrap, end, start), handled, at(10, 40)));
        assertEquals(ReminderPolicy.ApplyAction.SKIP_ALREADY_HANDLED,
                handledMap.get(end.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                handledMap.get(start.eventKey()).action);
    }

    @Test
    public void auxiliarySpacingPreventsTwoIdleThrottledBellsWithinFifteenMinutes() {
        ReminderEvent firstAux = mathWrap("v1");
        ReminderEvent closeAux = new ReminderEvent("acct-a", "v1", "102", ReminderType.WRAP_UP,
                at(10, 46), at(9, 55), at(10, 51), "英语", "", "", "收尾");
        ReminderEvent exactFifteenLater = new ReminderEvent("acct-a", "v1", "103",
                ReminderType.WRAP_UP, at(11, 0), at(10, 10), at(11, 5), "物理", "", "", "收尾");
        List<ReminderPolicy.ApplyDecision> decisions = ReminderPolicy.planApply(
                plan(firstAux, closeAux, exactFifteenLater, englishStart("v1")),
                Collections.<String>emptySet(), at(10, 40));
        Map<String, ReminderPolicy.ApplyDecision> map = byKey(decisions);
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                map.get(firstAux.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SKIP_AUX_SPACING,
                map.get(closeAux.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                map.get(exactFifteenLater.eventKey()).action);
        assertEquals(4, decisions.size());
    }

    @Test
    public void planApplySkipsOutsideCoverageDuplicatesInvalidAndPast() {
        ReminderEvent end = mathEnd("v1");
        ReminderEvent duplicate = mathEnd("v1");
        ReminderEvent outside = new ReminderEvent("acct-a", "v1", "103",
                ReminderType.CLASS_END, at(10, 45), at(10, 0), at(10, 45), "物理", "", "", "");
        ReminderPlan earlyCoverage = new ReminderPlan("acct-a", "v1", at(10, 0),
                at(10, 46), at(23, 59), Arrays.asList(end, duplicate, outside));
        List<ReminderPolicy.ApplyDecision> coverageDecisions = ReminderPolicy.planApply(
                earlyCoverage, Collections.<String>emptySet(), at(10, 40));
        int scheduled = 0;
        int duplicates = 0;
        int outsideCount = 0;
        for (ReminderPolicy.ApplyDecision decision : coverageDecisions) {
            if (decision.action == ReminderPolicy.ApplyAction.SET_ALARM_CLOCK) scheduled++;
            if (decision.action == ReminderPolicy.ApplyAction.SKIP_DUPLICATE) duplicates++;
            if (decision.action == ReminderPolicy.ApplyAction.SKIP_OUTSIDE_COVERAGE) outsideCount++;
        }
        assertEquals(3, coverageDecisions.size());
        assertEquals(1, scheduled);
        assertEquals(1, duplicates);
        assertEquals(1, outsideCount);

        ReminderEvent invalid = new ReminderEvent("acct-a", "v1", "104",
                ReminderType.CLASS_END, at(10, 50), at(10, 0), at(10, 0), "化学", "", "", "");
        ReminderPolicy.ApplyDecision invalidDecision =
                ReminderPolicy.planApply(plan(invalid), Collections.<String>emptySet(), at(10, 40))
                        .get(0);
        assertEquals(ReminderPolicy.ApplyAction.SKIP_INVALID, invalidDecision.action);

        Map<String, ReminderPolicy.ApplyDecision> pastMap = byKey(
                ReminderPolicy.planApply(plan(end), Collections.<String>emptySet(), at(10, 51)));
        assertEquals(ReminderPolicy.ApplyAction.SKIP_PAST, pastMap.get(end.eventKey()).action);
    }

    @Test
    public void notificationTextIsAlwaysShanghaiTimeAndUsesRealActionText() {
        TimeZone previous = TimeZone.getDefault();
        try {
            TimeZone.setDefault(TimeZone.getTimeZone("America/New_York"));
            ReminderEvent start = englishStart("v1");
            assertEquals("英语 · 精读一篇文章并整理生词", ReminderText.title(start));
            assertTrue(ReminderText.body(start).startsWith("11:30 下课"));
            assertTrue(ReminderText.body(start).contains("必修二 Unit 3"));
            assertTrue(ReminderText.body(start).contains("王老师"));
            assertTrue(ReminderText.body(start).contains("先做：精读一篇文章并整理生词"));
            assertEquals("11:30 下课", ReminderText.collapsedBody(start));

            ReminderEvent end = mathEnd("v1");
            assertEquals("数学 · 下课", ReminderText.title(end));
            assertEquals("10:50 下课", ReminderText.body(end));
            assertEquals("10:50", ReminderText.formatTime(at(10, 50)));

            ReminderEvent bareStart = new ReminderEvent("acct-a", "v1", "102",
                    ReminderType.CLASS_START, at(10, 55), at(10, 55), at(11, 30),
                    "英语", null, null, null);
            assertEquals("英语 · 上课", ReminderText.title(bareStart));
            assertEquals("11:30 下课", ReminderText.body(bareStart));

            ReminderEvent bareWrap = new ReminderEvent("acct-a", "v1", "101",
                    ReminderType.WRAP_UP, at(10, 45), at(10, 0), at(10, 50),
                    "数学", "", "", "");
            assertEquals("数学 · 收尾", ReminderText.title(bareWrap));
            assertEquals("10:50 下课", ReminderText.body(bareWrap));
            assertFalse(ReminderText.body(bareWrap).contains("先做"));
        } finally {
            TimeZone.setDefault(previous);
        }
    }

    @Test
    public void clickLocatorReusesTodayOnlyForValidPostedNotification() {
        ReminderEvent start = englishStart("v1");
        ReminderPlan current = plan(mathEnd("v1"), start);

        assertEquals("/today?session=102",
                ReminderPolicy.safeSessionLocatorPath(start, current, at(10, 56), true));
        assertNull(ReminderPolicy.safeSessionLocatorPath(start, current, at(10, 56), false));
        assertNull(ReminderPolicy.safeSessionLocatorPath(start, null, at(10, 56), true));
        assertNull(ReminderPolicy.safeSessionLocatorPath(start, current, at(23, 59), true));

        ReminderPlan otherVersionSameSession = new ReminderPlan("acct-a", "v2", at(10, 0),
                at(0, 0), at(23, 59), Collections.singletonList(englishStart("v2")));
        assertEquals("/today?session=102",
                ReminderPolicy.safeSessionLocatorPath(start, otherVersionSameSession,
                        at(10, 56), true));

        ReminderPlan otherVersionRemoved = new ReminderPlan("acct-a", "v2", at(10, 0),
                at(0, 0), at(23, 59), Collections.<ReminderEvent>emptyList());
        assertNull(ReminderPolicy.safeSessionLocatorPath(start, otherVersionRemoved,
                at(10, 56), true));

        ReminderPlan otherAccount = new ReminderPlan("acct-b", "v1", at(10, 0),
                at(0, 0), at(23, 59), Collections.singletonList(start));
        assertNull(ReminderPolicy.safeSessionLocatorPath(start, otherAccount, at(10, 56), true));

        ReminderEvent nonNumeric = new ReminderEvent("acct-a", "v1", "sess-guid",
                ReminderType.CLASS_START, at(10, 55), at(10, 55), at(11, 30),
                "英语", "", "", "精读");
        ReminderPlan nonNumericPlan = plan(nonNumeric);
        assertNull(ReminderPolicy.safeSessionLocatorPath(nonNumeric, nonNumericPlan,
                at(10, 56), true));
    }

    @Test
    public void jsonRoundTripsRetainAllSharedInputs() throws Exception {
        ReminderEvent start = englishStart("v1");
        assertEquals(start, ReminderEvent.fromJson(start.toJsonString()));
        JSONObject withNullOptionals = start.toJson();
        withNullOptionals.put("teacher", JSONObject.NULL);
        withNullOptionals.put("topic", JSONObject.NULL);
        withNullOptionals.put("actionText", JSONObject.NULL);
        ReminderEvent parsedNulls = ReminderEvent.fromJson(withNullOptionals);
        assertEquals("", parsedNulls.teacher);
        assertEquals("", parsedNulls.topic);
        assertEquals("", parsedNulls.actionText);
        ReminderPlan current = plan(mathWrap("v1"), mathEnd("v1"), start);
        ReminderPlan restored = ReminderPlan.fromJson(current.toJsonString());
        assertEquals(current.planVersion, restored.planVersion);
        assertEquals(current.events, restored.events);

        ReminderApplyResult result = new ReminderApplyResult(at(10, 40), true, null,
                Collections.singletonList("POST_NOTIFICATIONS_NOT_GRANTED"),
                Collections.singletonList(new ReminderApplyResult.Registration(
                        start.eventKey(), "class_start", "英语", start.triggerAtEpochMs,
                        ReminderApplyResult.STATUS_ALARM_CLOCK, "setAlarmClock")));
        ReminderApplyResult restoredResult = ReminderApplyResult.fromJson(result.toJsonString());
        assertEquals(1, restoredResult.coreScheduled);
        assertEquals(0, restoredResult.failed);
        assertEquals("POST_NOTIFICATIONS_NOT_GRANTED", restoredResult.permissionGaps.get(0));
        assertEquals(start.eventKey(), restoredResult.registrations.get(0).eventKey);
        assertNotNull(restoredResult.registrations.get(0).detail);
    }

    @Test
    public void preparationAndLunchEndAreAuxiliaryAndShareTheFifteenMinuteSpacing() {
        ReminderEvent prep = mathPreparation("v1");
        ReminderEvent lunch = mathLunchEnd("v1");
        ReminderEvent wrap = mathWrap("v1");
        ReminderEvent end = mathEnd("v1");
        ReminderEvent start = englishStart("v1");
        List<ReminderPolicy.ApplyDecision> decisions = ReminderPolicy.planApply(
                plan(prep, lunch, wrap, end, start), Collections.<String>emptySet(), at(9, 0));
        Map<String, ReminderPolicy.ApplyDecision> map = byKey(decisions);
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                map.get(prep.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                map.get(lunch.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                map.get(wrap.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                map.get(end.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                map.get(start.eventKey()).action);

        // Cross-type spacing: an earlier wrap-up consumes the auxiliary quota for preparation,
        // but a rejected auxiliary never shadows a later one at least 15 minutes after the
        // accepted one. Core bells stay unconditional.
        ReminderEvent closePreparation = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "", "", "背单词");
        ReminderEvent exactFifteenLater = new ReminderEvent("acct-a", "v1", "103",
                ReminderType.LUNCH_END, at(11, 0), at(12, 0), at(12, 40),
                "物理", "", "", "翻课本");
        Map<String, ReminderPolicy.ApplyDecision> mixed = byKey(ReminderPolicy.planApply(
                plan(wrap, closePreparation, exactFifteenLater, start),
                Collections.<String>emptySet(), at(10, 40)));
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                mixed.get(wrap.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SKIP_AUX_SPACING,
                mixed.get(closePreparation.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_EXACT_ALLOW_WHILE_IDLE,
                mixed.get(exactFifteenLater.eventKey()).action);
        assertEquals(ReminderPolicy.ApplyAction.SET_ALARM_CLOCK,
                mixed.get(start.eventKey()).action);
    }

    @Test
    public void shapeRejectsPreparationAndLunchAfterStartAndKeepsClassStartCheck() {
        assertEquals(null, mathPreparation("v1").validateShape());
        assertEquals(null, mathLunchEnd("v1").validateShape());
        assertEquals(null, mathWrap("v1").validateShape());

        ReminderEvent prepAfterStart = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.PREPARATION, at(10, 0, 0, 1), at(10, 0), at(10, 50),
                "数学", "", "", "");
        assertEquals("AUX_AFTER_START", prepAfterStart.validateShape());
        ReminderEvent lunchAfterStart = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.LUNCH_END, at(10, 1), at(10, 0), at(10, 50), "数学", "", "", "");
        assertEquals("AUX_AFTER_START", lunchAfterStart.validateShape());
        ReminderEvent lunchAtStart = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.LUNCH_END, at(10, 0), at(10, 0), at(10, 50), "数学", "", "", "");
        assertEquals(null, lunchAtStart.validateShape());
        ReminderEvent prepAfterEnd = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.PREPARATION, at(10, 51), at(10, 0), at(10, 50), "数学", "", "", "");
        assertEquals("AUX_AFTER_END", prepAfterEnd.validateShape());
        ReminderEvent wrapAfterEnd = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.WRAP_UP, at(10, 51), at(10, 0), at(10, 50), "数学", "", "", "");
        assertEquals("AUX_AFTER_END", wrapAfterEnd.validateShape());
        ReminderEvent startAfterEnd = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.CLASS_START, at(11, 30, 0, 1), at(10, 55), at(11, 30),
                "英语", "", "", "");
        assertEquals("START_AFTER_END", startAfterEnd.validateShape());
    }

    @Test
    public void notificationTextUsesD2CopyAndAppendsMissingInstruction() {
        String action = "先朗读单词表 10 分钟。";
        String d2Body = "10:55–11:30 上课，还有 5 分钟。下一课：数学 11:35–12:15。";
        ReminderEvent preparation = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "", "Unit 3", action, "英语 · 先朗读单词表", d2Body);
        assertEquals("英语 · 先朗读单词表", ReminderText.title(preparation));
        assertEquals(d2Body + "\n先做：" + action, ReminderText.body(preparation));
        assertTrue(ReminderText.title(preparation).startsWith("英语"));
        assertTrue(ReminderText.body(preparation).contains("11:30"));

        ReminderEvent lunch = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.LUNCH_END, at(10, 50), at(10, 55), at(11, 30),
                "英语", "", "Unit 3", action, "英语 · 午休结束", "午休 10:50 结束。下一课：英语 10:55–11:30 上课。");
        assertEquals("午休 10:50 结束。下一课：英语 10:55–11:30 上课。\n先做：" + action,
                ReminderText.body(lunch));

        ReminderEvent end = new ReminderEvent("acct-a", "v1", "101",
                ReminderType.CLASS_END, at(10, 50), at(10, 0), at(10, 50),
                "数学", "", "函数", "整理错题", "数学 · 下课", "10:00–10:50 上课，已下课。");
        assertEquals("数学 · 下课", ReminderText.title(end));
        assertEquals("10:00–10:50 上课，已下课。\n先做：整理错题", ReminderText.body(end));

        ReminderEvent alreadyContains = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "", "Unit 3", action, "英语 · 先朗读单词表",
                "10:55–11:30 上课，请先朗读单词表 10 分钟。");
        assertEquals("10:55–11:30 上课，请先朗读单词表 10 分钟。",
                ReminderText.body(alreadyContains));
        assertFalse(ReminderText.body(alreadyContains).contains("\n先做："));

        ReminderEvent emptyOverride = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "", "Unit 3", action, "", "");
        assertEquals("英语 · 先朗读单词表 10 分钟。", ReminderText.title(emptyOverride));
        assertTrue(ReminderText.body(emptyOverride).startsWith("11:30 下课"));
        assertTrue(ReminderText.body(emptyOverride).contains("\n先做：" + action));

        StringBuilder actionBuilder = new StringBuilder("长指令");
        for (int i = 0; i < 100; i++) actionBuilder.append("一二三四五六七八九十");
        String longAction = actionBuilder.toString(); // far more than 120 code points
        ReminderEvent longInstruction = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "", "Unit 3", longAction, "英语 · 长指令", "10:55–11:30 上课。");
        String body = ReminderText.body(longInstruction);
        String marker = "\n先做：";
        int at = body.indexOf(marker);
        assertTrue(at > 0);
        String appended = body.substring(at + marker.length());
        assertTrue(appended.codePointCount(0, appended.length()) <= 120);
        assertTrue(appended.endsWith("…"));

        ReminderEvent noAction = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "", "Unit 3", "", "英语 · 准备", "10:55–11:30 上课。");
        assertEquals("10:55–11:30 上课。", ReminderText.body(noAction));
        assertFalse(ReminderText.body(noAction).contains("先做"));
    }

    @Test
    public void jsonRoundTripCarriesOptionalCopyAndLegacyEventsStayReadable() throws Exception {
        ReminderEvent start = englishStart("v1");
        ReminderEvent withCopy = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "王老师", "必修二 Unit 3", "精读一篇文章并整理生词",
                "英语 · 精读一篇文章", "10:55–11:30 上课，还有 5 分钟。下一课：数学 11:35。");
        assertEquals(withCopy, ReminderEvent.fromJson(withCopy.toJsonString()));
        ReminderEvent restored = ReminderEvent.fromJson(withCopy.toJsonString());
        assertEquals("英语 · 精读一篇文章", restored.title);
        assertEquals("10:55–11:30 上课，还有 5 分钟。下一课：数学 11:35。", restored.body);

        JSONObject legacy = start.toJson();
        legacy.remove("title");
        legacy.remove("body");
        ReminderEvent oldEvent = ReminderEvent.fromJson(legacy);
        assertEquals("", oldEvent.title);
        assertEquals("", oldEvent.body);
        assertEquals(start, oldEvent);
        assertEquals(start.eventKey(), oldEvent.eventKey());
        assertEquals(start.requestCode(), oldEvent.requestCode());
        ReminderPlan legacyPlan = new ReminderPlan("acct-a", "v1", at(10, 0), at(0, 0),
                at(23, 59), Collections.singletonList(start));
        ReminderPlan legacyRestored = ReminderPlan.fromJson(legacyPlan.toJsonString());
        assertEquals(start, legacyRestored.events.get(0));

        JSONObject withNulls = withCopy.toJson();
        withNulls.put("title", JSONObject.NULL);
        withNulls.put("body", JSONObject.NULL);
        ReminderEvent nulls = ReminderEvent.fromJson(withNulls);
        assertEquals("", nulls.title);
        assertEquals("", nulls.body);

        ReminderEvent onlyCopyChanged = new ReminderEvent("acct-a", "v1", "102",
                ReminderType.PREPARATION, at(10, 50), at(10, 55), at(11, 30),
                "英语", "王老师", "必修二 Unit 3", "精读一篇文章并整理生词",
                "英语 · 另一版本文案", "10:55–11:30 上课。");
        assertEquals(withCopy.eventKey(), onlyCopyChanged.eventKey());
        assertEquals(withCopy.requestCode(), onlyCopyChanged.requestCode());
        assertNotEquals(withCopy, onlyCopyChanged);
        assertNotEquals(withCopy.hashCode(), onlyCopyChanged.hashCode());

        ReminderPlan plan = plan(mathPreparation("v10"), withCopy);
        ReminderPlan roundTripped = ReminderPlan.fromJson(plan.toJsonString());
        assertEquals(plan.events, roundTripped.events);
    }

    private static Map<String, ReminderPolicy.ApplyDecision> byKey(
            List<ReminderPolicy.ApplyDecision> decisions) {
        Map<String, ReminderPolicy.ApplyDecision> map = new HashMap<>();
        for (ReminderPolicy.ApplyDecision decision : decisions) {
            if (decision.event == null) continue;
            // For duplicate keys, keep the first decision (the scheduling one).
            if (!map.containsKey(decision.event.eventKey())) {
                map.put(decision.event.eventKey(), decision);
            }
        }
        return map;
    }
}
