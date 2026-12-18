// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Shared.Tests.CoreOnly;

public class ReminderEventPlanningTests
{
    [Fact]
    public void Shared_case_adjacent_reminder_list_has_one_stable_fact_per_trigger()
    {
        var plan = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0));

        var actual = plan.Events
            .Select(e => (e.TriggerAt, e.Type, e.SourceClassId, e.TargetClassId))
            .ToArray();
        var expected = new[]
        {
            (D2TestData.At(18, 9, 55), ReminderEventType.Preparation, D2TestData.MathId, D2TestData.MathId),
            (D2TestData.At(18, 10, 0), ReminderEventType.ClassStart, D2TestData.MathId, D2TestData.MathId),
            (D2TestData.At(18, 10, 45), ReminderEventType.WrapUp, D2TestData.MathId, D2TestData.MathId),
            (D2TestData.At(18, 10, 50), ReminderEventType.ClassEnd, D2TestData.MathId, D2TestData.MathId),
            (D2TestData.At(18, 10, 55), ReminderEventType.ClassStart, D2TestData.EnglishId, D2TestData.EnglishId),
            (D2TestData.At(18, 11, 25), ReminderEventType.WrapUp, D2TestData.EnglishId, D2TestData.EnglishId),
            (D2TestData.At(18, 11, 30), ReminderEventType.ClassEnd, D2TestData.EnglishId, D2TestData.EnglishId),
        };
        Assert.Equal(expected, actual);
        Assert.Equal(7, plan.Events.Count);
        Assert.Equal(4, plan.Events.Count(e => e.IsPrimary));
        Assert.Equal(3, plan.Events.Count(e => !e.IsPrimary));

        // The English preparation at 10:50 collides with the formal math end and is degraded away.
        Assert.DoesNotContain(plan.Events, e => e.TriggerAt == D2TestData.At(18, 10, 50)
            && e.Type == ReminderEventType.Preparation);
        Assert.Equal(1, plan.Events.Count(e => e.TriggerAt == D2TestData.At(18, 10, 50)));

        // No two surviving events share an instant, so D3 cannot have two bells fighting there.
        Assert.Equal(plan.Events.Count, plan.Events.Select(e => e.TriggerAt).Distinct().Count());
        Assert.True(plan.Events.Zip(plan.Events.Skip(1)).All(pair => pair.First.TriggerAt < pair.Second.TriggerAt));
    }

    [Fact]
    public void Plan_from_1020_has_only_future_events_and_starts_with_the_math_wrap_up()
    {
        var result = ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 20));
        var events = result.Plan.Events;

        Assert.Equal(D2TestData.At(18, 10, 45), events[0].TriggerAt);
        Assert.Equal(ReminderEventType.WrapUp, events[0].Type);
        Assert.All(events, e => Assert.True(e.TriggerAt > result.Status.AsOf));
        Assert.Equal(5, events.Count);
        Assert.Equal(0, events.Count(e => e.TriggerAt <= D2TestData.At(18, 10, 20)));
        var end = events.Single(e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId);
        Assert.Equal("10:00–10:50 上课，已下课。下一课：英语 10:55。", end.Body);
        Assert.Equal("数学 · 先读题干，标出已知条件", end.Title);
        Assert.False(end.IsDismissal);
    }

    [Fact]
    public void Next_class_start_is_emitted_once_and_disappears_when_it_becomes_current()
    {
        var all = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0)).Events;
        Assert.Equal(1, all.Count(e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.MathId));
        Assert.Equal(1, all.Count(e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.EnglishId));

        var at1049 = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 49));
        var at1055 = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 55));
        Assert.Single(at1049.Events, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.EnglishId);
        Assert.DoesNotContain(at1055.Events, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.EnglishId);
    }

    [Fact]
    public void Simultaneous_end_and_start_merges_information_and_keeps_both_class_links()
    {
        var snapshot = D2TestData.Snapshot([
            D2TestData.Math(),
            D2TestData.English(start: D2TestData.At(18, 10, 50), end: D2TestData.At(18, 11, 30)),
        ]);
        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0)).Events;
        var merged = events.Single(e => e.Type == ReminderEventType.ClassEndAndStart);

        Assert.Equal(D2TestData.At(18, 10, 50), merged.TriggerAt);
        Assert.True(merged.IsPrimary);
        Assert.Equal(D2TestData.MathId, merged.SourceClassId);
        Assert.Equal(D2TestData.EnglishId, merged.TargetClassId);
        Assert.Equal(new[] { D2TestData.MathId, D2TestData.EnglishId }, merged.RelatedClassIds.ToArray());
        Assert.Equal("英语 · 先朗读单词表 10 分钟", merged.Title);
        Assert.Equal("10:00–10:50 数学 下课；10:50–11:30 英语 上课。可登记实际学习情况。", merged.Body);
        Assert.Contains("换课：数学 下课 → 英语 10:50 上课", merged.ShortText);
        Assert.Equal(1, events.Count(e => e.TriggerAt == D2TestData.At(18, 10, 50)));
        Assert.DoesNotContain(events, e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId);
    }

    [Fact]
    public void Last_class_end_is_merged_with_dismissal_and_never_emits_a_second_dismissal_event()
    {
        var events = ClassroomClock.PlanReminders(
            D2TestData.CompleteSharedSnapshot(), D2TestData.At(18, 9, 0)).Events;
        var dismissal = events.Single(e => e.IsDismissal);

        Assert.Equal(ReminderEventType.ClassEnd, dismissal.Type);
        Assert.Equal(D2TestData.EnglishId, dismissal.SourceClassId);
        Assert.Equal(D2TestData.At(18, 11, 30), dismissal.TriggerAt);
        Assert.Contains("放学。今天课程结束。", dismissal.Body);
        Assert.Contains("放学", dismissal.ShortText);
        Assert.Equal(1, events.Count(e => e.TriggerAt == D2TestData.At(18, 11, 30)));
        Assert.DoesNotContain(events, e => e.IsDismissal && e.SourceClassId != D2TestData.EnglishId);
    }

    [Fact]
    public void Title_prefers_first_real_step_falls_back_to_topic_and_clips_long_text_but_keeps_original()
    {
        var longAction = "先看例题一并圈出未知量，再合上答案独立重做一遍，最后核对步骤和理由。";
        var longClass = D2TestData.Math(action: longAction, topic: "函数");
        var events = ClassroomClock.PlanReminders(D2TestData.Snapshot([longClass]), D2TestData.At(18, 9, 0)).Events;
        var start = events.Single(e => e.Type == ReminderEventType.ClassStart);
        var firstStep = longAction.TrimEnd('。');

        Assert.Equal("数学 · " + ReminderTextBuilder.ClipRunes(firstStep, 18), start.Title);
        Assert.EndsWith("…", start.Title);
        Assert.Equal(5 + 18 + 1, start.Title.EnumerateRunes().Count());
        Assert.Equal(firstStep, start.FirstStep);
        Assert.Equal(longAction, start.OriginalActionText);
        Assert.Equal("函数", start.Topic);
        Assert.Equal(
            longAction,
            Assert.Single(ClassroomClock.PlanReminders(
                D2TestData.Snapshot([longClass]), D2TestData.At(18, 9, 0)).Events,
                e => e.Type == ReminderEventType.ClassStart).OriginalActionText);

        var topicOnly = D2TestData.Math(action: null, topic: "函数单调性");
        var topicStart = ClassroomClock.PlanReminders(
            D2TestData.Snapshot([topicOnly]), D2TestData.At(18, 9, 0)).Events
            .Single(e => e.Type == ReminderEventType.ClassStart);
        Assert.Equal("数学 · 函数单调性", topicStart.Title);
        Assert.Equal("函数单调性", topicStart.FirstStep);
        Assert.Null(topicStart.OriginalActionText);

        var neither = D2TestData.Math(action: null, topic: null);
        var neitherStart = ClassroomClock.PlanReminders(
            D2TestData.Snapshot([neither]), D2TestData.At(18, 9, 0)).Events
            .Single(e => e.Type == ReminderEventType.ClassStart);
        Assert.Equal("数学", neitherStart.Title);
        Assert.Null(neitherStart.FirstStep);
    }

    [Fact]
    public void Every_body_contains_the_class_times_and_a_next_class_or_feedback_hint()
    {
        var snapshots = new[]
        {
            D2TestData.SharedSnapshot(),
            D2TestData.CompleteSharedSnapshot(),
            D2TestData.Snapshot([
                D2TestData.Math(),
                D2TestData.English(start: D2TestData.At(18, 10, 50), end: D2TestData.At(18, 11, 30)),
            ]),
        };
        foreach (var snapshot in snapshots)
        {
            var result = ClassroomClock.Evaluate(snapshot, D2TestData.At(18, 9, 0));
            foreach (var item in result.Plan.Events)
            {
                Assert.Contains(ClassroomTime.FormatClock(item.ClassStartsAt), item.Body);
                Assert.Contains(ClassroomTime.FormatClock(item.ClassEndsAt), item.Body);
                Assert.True(
                    item.Body.Contains("下一课：", StringComparison.Ordinal)
                    || item.Body.Contains("可登记实际学习情况", StringComparison.Ordinal)
                    || item.Body.Contains("今天课程结束", StringComparison.Ordinal));
                Assert.Contains(item.Subject, item.Title);
                Assert.StartsWith(item.Subject, item.Title, StringComparison.Ordinal);
                foreach (var text in new[] { item.Title, item.ShortText, item.Body })
                {
                    Assert.DoesNotContain("掌握", text);
                    Assert.DoesNotContain("达成率", text);
                    Assert.DoesNotContain("目标达成", text);
                    Assert.DoesNotContain("自动开始", text);
                    Assert.DoesNotContain("签到", text);
                }
            }
        }
    }

    [Fact]
    public void Event_ids_are_stable_across_versions_but_shifted_triggers_get_new_ids()
    {
        var v42 = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(version: 42), D2TestData.At(18, 9, 0)).Events;
        var v43 = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(version: 43), D2TestData.At(18, 9, 0)).Events;

        Assert.Equal(v42.Select(e => e.EventId), v43.Select(e => e.EventId));
        Assert.All(v43, e => Assert.Equal(43, e.Version));
        var shiftedClass = D2TestData.Math(end: D2TestData.At(18, 10, 52));
        var shifted = ClassroomClock.PlanReminders(
            D2TestData.Snapshot([shiftedClass, D2TestData.English()], version: 43),
            D2TestData.At(18, 9, 0)).Events;
        var oldMathStart = v42.Single(e => e.Type == ReminderEventType.ClassStart
            && e.SourceClassId == D2TestData.MathId);
        var oldMathEnd = v42.Single(e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId);
        Assert.Contains(shifted, e => e.EventId == oldMathStart.EventId);
        Assert.DoesNotContain(shifted, e => e.EventId == oldMathEnd.EventId);
        Assert.Contains(shifted, e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId
            && e.TriggerAt == D2TestData.At(18, 10, 52));
    }

    [Fact]
    public void Coverage_end_is_exclusive_so_an_event_at_exactly_coverage_end_is_not_promised()
    {
        var snapshot = D2TestData.Snapshot(
            [D2TestData.Math(start: D2TestData.At(18, 10, 0), end: D2TestData.At(18, 11, 0))],
            coverageStart: D2TestData.At(18, 0, 0),
            coverageEnd: D2TestData.At(18, 11, 0));
        var validation = TimetableSnapshotValidator.Validate(snapshot);
        Assert.True(validation.IsValid);

        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0)).Events;
        Assert.Contains(events, e => e.Type == ReminderEventType.ClassStart);
        Assert.Contains(events, e => e.Type == ReminderEventType.WrapUp
            && e.TriggerAt == D2TestData.At(18, 10, 55));
        Assert.DoesNotContain(events, e => e.Type == ReminderEventType.ClassEnd);
        Assert.All(events, e => Assert.True(e.TriggerAt < snapshot.CoverageEnd));
        Assert.Equal(ClassPhase.WrapUp,
            ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 10, 59, 59)).Phase);
        Assert.Equal(SnapshotValidity.Expired,
            ClassroomClock.Evaluate(snapshot, D2TestData.At(18, 11, 0)).Status.Validity);
    }

    [Fact]
    public void Auxiliary_leads_are_configurable_for_lunch_end_too()
    {
        var lunch = new LunchWindow(D2TestData.At(18, 12, 0), D2TestData.At(18, 13, 45));
        var physics = new ClassOccurrence(
            "physics", D2TestData.At(18, 14, 0), D2TestData.At(18, 15, 0),
            "物理", null, "电场", "先看教材例题。");
        var snapshot = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English(), physics],
            [new TimetableDay(D2TestData.Day, false, lunch)]);
        var options = new ReminderOptions(LunchEndLeadMinutes: 7);
        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0), options).Events;
        Assert.Equal(D2TestData.At(18, 13, 38), events.Single(e => e.Type == ReminderEventType.LunchEnd).TriggerAt);
        Assert.Equal(D2TestData.At(18, 14, 0), events.Single(e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == "physics").TriggerAt);
    }

    [Fact]
    public void Serialized_plan_is_readable_and_contract_enums_are_strings()
    {
        var result = ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 20));
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        Assert.Contains("\"phase\":\"InClass\"", json);
        Assert.Contains("\"type\":\"WrapUp\"", json);
        Assert.Contains("\"validity\":\"Valid\"", json);
    }
}
