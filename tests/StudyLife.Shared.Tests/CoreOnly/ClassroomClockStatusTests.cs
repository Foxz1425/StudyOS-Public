// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Shared.Tests.CoreOnly;

public class ClassroomClockStatusTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [Fact]
    public void Shared_case_1020_is_math_with_30_minutes_left()
    {
        var result = ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 20));
        var status = result.Status;

        Assert.Equal(SnapshotValidity.Valid, status.Validity);
        Assert.Equal(ClassPhase.InClass, status.Phase);
        Assert.Equal(D2TestData.MathId, status.CurrentClass?.ClassId);
        Assert.Equal(D2TestData.EnglishId, status.NextClass?.ClassId);
        Assert.Null(status.PreviousClass);
        Assert.Equal(TimeSpan.FromMinutes(30), status.CurrentClass!.EndsAt - status.AsOf);
        Assert.Equal(D2TestData.At(18, 10, 45), status.NextBoundary);
        Assert.False(status.DayIsComplete);
        Assert.False(status.DayHasLunchWindow);

        Assert.DoesNotContain(result.Plan.Events, e => e.TriggerAt <= status.AsOf);
        Assert.DoesNotContain(result.Plan.Events, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.MathId);
    }

    [Fact]
    public void Shared_case_1050_is_break_because_colliding_preparation_is_degraded()
    {
        var status = ClassroomClock.GetStatus(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 50));

        Assert.Equal(ClassPhase.Break, status.Phase);
        Assert.Null(status.CurrentClass);
        Assert.Equal(D2TestData.MathId, status.PreviousClass?.ClassId);
        Assert.Equal(D2TestData.EnglishId, status.NextClass?.ClassId);
        Assert.Equal(D2TestData.At(18, 10, 55), status.NextBoundary);

        var allEvents = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0)).Events;
        Assert.Contains(allEvents, e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId
            && e.TriggerAt == D2TestData.At(18, 10, 50));
        Assert.DoesNotContain(allEvents, e => e.Type == ReminderEventType.Preparation
            && e.TargetClassId == D2TestData.EnglishId);
    }

    [Fact]
    public void Shared_case_1055_enters_english_uncoditionally_and_1056_is_still_english()
    {
        var before = ClassroomClock.GetStatus(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 54, 59));
        var atStart = ClassroomClock.GetStatus(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 55));
        var late = ClassroomClock.GetStatus(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 56));

        Assert.Equal(ClassPhase.Break, before.Phase);
        Assert.Equal(D2TestData.EnglishId, before.NextClass?.ClassId);
        Assert.Equal(ClassPhase.InClass, atStart.Phase);
        Assert.Equal(D2TestData.EnglishId, atStart.CurrentClass?.ClassId);
        Assert.Equal(ClassPhase.InClass, late.Phase);
        Assert.Equal(D2TestData.EnglishId, late.CurrentClass?.ClassId);
        Assert.Equal(D2TestData.MathId, late.PreviousClass?.ClassId);
    }

    [Fact]
    public void Boundary_checks_are_exact_to_the_second()
    {
        var cases = new (DateTimeOffset At, ClassPhase Phase, string? Current)[]
        {
            (D2TestData.At(18, 9, 54, 59), ClassPhase.Unknown, null),
            (D2TestData.At(18, 9, 55, 0), ClassPhase.Preparation, null),
            (D2TestData.At(18, 9, 59, 59), ClassPhase.Preparation, null),
            (D2TestData.At(18, 10, 0, 0), ClassPhase.InClass, D2TestData.MathId),
            (D2TestData.At(18, 10, 0, 1), ClassPhase.InClass, D2TestData.MathId),
            (D2TestData.At(18, 10, 44, 59), ClassPhase.InClass, D2TestData.MathId),
            (D2TestData.At(18, 10, 45, 0), ClassPhase.WrapUp, D2TestData.MathId),
            (D2TestData.At(18, 10, 49, 59), ClassPhase.WrapUp, D2TestData.MathId),
            (D2TestData.At(18, 10, 50, 0), ClassPhase.Break, null),
            (D2TestData.At(18, 10, 50, 1), ClassPhase.Break, null),
            (D2TestData.At(18, 10, 54, 59), ClassPhase.Break, null),
            (D2TestData.At(18, 10, 55, 0), ClassPhase.InClass, D2TestData.EnglishId),
            (D2TestData.At(18, 11, 24, 59), ClassPhase.InClass, D2TestData.EnglishId),
            (D2TestData.At(18, 11, 25, 0), ClassPhase.WrapUp, D2TestData.EnglishId),
            (D2TestData.At(18, 11, 29, 59), ClassPhase.WrapUp, D2TestData.EnglishId),
            (D2TestData.At(18, 11, 30, 0), ClassPhase.Unknown, null),
            (D2TestData.At(18, 11, 30, 1), ClassPhase.Unknown, null),
        };

        foreach (var item in cases)
        {
            var status = ClassroomClock.GetStatus(D2TestData.SharedSnapshot(), item.At);
            Assert.Equal(item.Phase, status.Phase);
            Assert.Equal(item.Current, status.CurrentClass?.ClassId);
        }
    }

    [Fact]
    public void Next_boundary_is_the_next_effective_phase_or_class_change()
    {
        var cases = new (DateTimeOffset Now, DateTimeOffset Next)[]
        {
            (D2TestData.At(18, 9, 50), D2TestData.At(18, 9, 55)),
            (D2TestData.At(18, 9, 55), D2TestData.At(18, 10, 0)),
            (D2TestData.At(18, 10, 20), D2TestData.At(18, 10, 45)),
            (D2TestData.At(18, 10, 45), D2TestData.At(18, 10, 50)),
            (D2TestData.At(18, 10, 50), D2TestData.At(18, 10, 55)),
            (D2TestData.At(18, 10, 55), D2TestData.At(18, 11, 25)),
            (D2TestData.At(18, 11, 25), D2TestData.At(18, 11, 30)),
            (D2TestData.At(18, 11, 30), D2TestData.CoverageEnd),
        };

        foreach (var item in cases)
        {
            var status = ClassroomClock.GetStatus(D2TestData.SharedSnapshot(), item.Now);
            Assert.Equal(item.Next, status.NextBoundary);
            Assert.True(status.NextBoundary > status.AsOf);
        }
    }

    [Fact]
    public void Late_arrival_keeps_the_period_and_never_reemits_a_past_start()
    {
        var fullDay = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0)).Events;
        var late = ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 56));

        Assert.Equal(D2TestData.EnglishId, late.Status.CurrentClass?.ClassId);
        Assert.Contains(fullDay, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.EnglishId
            && e.TriggerAt == D2TestData.At(18, 10, 55));
        Assert.Single(fullDay, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.EnglishId);
        Assert.DoesNotContain(late.Plan.Events, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.EnglishId);
        Assert.All(late.Plan.Events, e => Assert.True(e.TriggerAt > late.Status.AsOf));
    }

    [Fact]
    public void Old_timer_paused_timer_and_missing_feedback_do_not_change_D2_facts()
    {
        // D2 has no timer/feedback input by design: the old math timer may still be running and the
        // English timer may never have been started or may be paused, while no feedback exists.
        // The absolute-time result at 10:56 must still be the English period.
        var first = ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 56));
        var second = ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 56));

        Assert.Equal(ClassPhase.InClass, first.Status.Phase);
        Assert.Equal(D2TestData.EnglishId, first.Status.CurrentClass?.ClassId);
        Assert.Equal(D2TestData.MathId, first.Status.PreviousClass?.ClassId);
        Assert.Equal(
            JsonSerializer.Serialize(first, JsonOptions),
            JsonSerializer.Serialize(second, JsonOptions));
        var json = JsonSerializer.Serialize(first, JsonOptions);
        Assert.DoesNotContain("mastery", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("feedback", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("timer", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("掌握", json);
        Assert.DoesNotContain("达成率", json);
    }

    [Fact]
    public void Short_class_removes_unreasonable_auxiliary_hints_until_options_allow_them()
    {
        var shortClass = D2TestData.Math(
            start: D2TestData.At(18, 10, 0),
            end: D2TestData.At(18, 10, 15),
            id: "short-math");
        var snapshot = D2TestData.Snapshot([shortClass]);

        var defaultPlan = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0));
        Assert.Equal(
            [ReminderEventType.ClassStart, ReminderEventType.ClassEnd],
            defaultPlan.Events.Select(e => e.Type).ToArray());
        Assert.Equal(ClassPhase.InClass,
            ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 10, 12)).Phase);
        Assert.DoesNotContain(defaultPlan.Events, e => e.Type is ReminderEventType.Preparation or ReminderEventType.WrapUp);

        var permissive = new ReminderOptions(5, 5, 5, 10);
        var withAux = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0), permissive);
        Assert.Contains(withAux.Events, e => e.Type == ReminderEventType.Preparation
            && e.TriggerAt == D2TestData.At(18, 9, 55));
        Assert.Contains(withAux.Events, e => e.Type == ReminderEventType.WrapUp
            && e.TriggerAt == D2TestData.At(18, 10, 10));
        Assert.Equal(ClassPhase.WrapUp,
            ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 10, 12), permissive).Phase);
    }

    [Fact]
    public void Custom_leads_move_auxiliary_events_only()
    {
        var custom = new ReminderOptions(10, 3, 7, 20);
        var events = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 8, 0), custom).Events;

        Assert.Contains(events, e => e.Type == ReminderEventType.Preparation
            && e.TargetClassId == D2TestData.MathId && e.TriggerAt == D2TestData.At(18, 9, 50));
        Assert.Contains(events, e => e.Type == ReminderEventType.WrapUp
            && e.TargetClassId == D2TestData.MathId && e.TriggerAt == D2TestData.At(18, 10, 47));
        Assert.Contains(events, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.MathId && e.TriggerAt == D2TestData.At(18, 10, 0));
        Assert.Contains(events, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == D2TestData.EnglishId && e.TriggerAt == D2TestData.At(18, 10, 55));
        Assert.Contains(events, e => e.Type == ReminderEventType.ClassEnd
            && e.TargetClassId == D2TestData.EnglishId && e.TriggerAt == D2TestData.At(18, 11, 30));
        // The 10-minute English preparation would start inside math and is dropped, not squeezed in.
        Assert.DoesNotContain(events, e => e.Type == ReminderEventType.Preparation
            && e.TargetClassId == D2TestData.EnglishId);
    }

    [Fact]
    public void Lunch_marker_gives_lunch_phase_and_lunch_end_hint_but_missing_marker_only_says_break()
    {
        var physics = new ClassOccurrence(
            "physics-20261218", D2TestData.At(18, 14, 0), D2TestData.At(18, 15, 0),
            "物理", null, "电场", "先看教材例题。");
        var lunch = new LunchWindow(D2TestData.At(18, 12, 0), D2TestData.At(18, 13, 45));
        var withLunch = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English(), physics],
            [new TimetableDay(D2TestData.Day, false, lunch)]);
        var withoutLunch = D2TestData.Snapshot([D2TestData.Math(), D2TestData.English(), physics]);

        var lunchStatus = ClassroomClock.GetStatus(withLunch, D2TestData.At(18, 12, 30));
        Assert.Equal(ClassPhase.LunchBreak, lunchStatus.Phase);
        Assert.True(lunchStatus.DayHasLunchWindow);
        Assert.Equal(D2TestData.At(18, 13, 45), lunchStatus.NextBoundary);

        var lunchPlan = ClassroomClock.PlanReminders(withLunch, D2TestData.At(18, 9, 0)).Events;
        var lunchEndEvent = lunchPlan.Single(e => e.Type == ReminderEventType.LunchEnd);
        Assert.Equal(D2TestData.At(18, 13, 40), lunchEndEvent.TriggerAt);
        Assert.Equal("physics-20261218", lunchEndEvent.TargetClassId);
        Assert.Equal("物理 · 先看教材例题", lunchEndEvent.Title);
        Assert.Contains("午休 13:45 结束。下一课：物理 14:00–15:00 上课。", lunchEndEvent.Body);

        var breakStatus = ClassroomClock.GetStatus(withoutLunch, D2TestData.At(18, 12, 30));
        Assert.Equal(ClassPhase.Break, breakStatus.Phase);
        Assert.False(breakStatus.DayHasLunchWindow);
        Assert.DoesNotContain(
            ClassroomClock.PlanReminders(withoutLunch, D2TestData.At(18, 9, 0)).Events,
            e => e.Type == ReminderEventType.LunchEnd);
    }

    [Fact]
    public void Lunch_end_hint_is_not_invented_when_no_class_follows_lunch()
    {
        var lunch = new LunchWindow(D2TestData.At(18, 12, 0), D2TestData.At(18, 13, 45));
        var snapshot = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English()],
            [new TimetableDay(D2TestData.Day, false, lunch)]);

        var status = ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 12, 30));
        var plan = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0));
        Assert.Equal(ClassPhase.LunchBreak, status.Phase);
        Assert.DoesNotContain(plan.Events, e => e.Type == ReminderEventType.LunchEnd);
    }

    [Fact]
    public void Complete_day_before_between_after_school_and_confirmed_no_class()
    {
        var complete = D2TestData.CompleteSharedSnapshot();
        var morning = ClassroomClock.GetStatus(complete, D2TestData.At(18, 9, 0));
        var breakTime = ClassroomClock.GetStatus(complete, D2TestData.At(18, 10, 50));
        var evening = ClassroomClock.GetStatus(complete, D2TestData.At(18, 11, 30));
        var after = ClassroomClock.GetStatus(complete, D2TestData.At(18, 11, 30, 1));

        Assert.Equal(ClassPhase.BeforeClass, morning.Phase);
        Assert.True(morning.DayIsComplete);
        Assert.Equal(ClassPhase.Break, breakTime.Phase);
        Assert.Equal(ClassPhase.AfterSchool, evening.Phase);
        Assert.Equal(ClassPhase.AfterSchool, after.Phase);
        Assert.Equal(D2TestData.EnglishId, evening.PreviousClass?.ClassId);

        var events = ClassroomClock.PlanReminders(complete, D2TestData.At(18, 9, 0)).Events;
        var dismissal = events.Single(e => e.IsDismissal);
        Assert.Equal(ReminderEventType.ClassEnd, dismissal.Type);
        Assert.Equal(D2TestData.EnglishId, dismissal.SourceClassId);
        Assert.Equal(D2TestData.At(18, 11, 30), dismissal.TriggerAt);
        Assert.Contains("放学", dismissal.Body);
        Assert.Equal(1, events.Count(e => e.TriggerAt == D2TestData.At(18, 11, 30)));
        Assert.DoesNotContain(events, e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId && e.IsDismissal);

        var noClass = D2TestData.Snapshot([], [new TimetableDay(D2TestData.Day, true)]);
        var free = ClassroomClock.GetStatus(noClass, D2TestData.At(18, 10, 20));
        Assert.Equal(ClassPhase.NoClass, free.Phase);
        Assert.True(free.DayIsComplete);
        Assert.Empty(ClassroomClock.PlanReminders(noClass, D2TestData.At(18, 9, 0)).Events);
    }

    [Fact]
    public void After_school_follows_the_last_lesson_end_not_the_policy_dismissal_clock()
    {
        // A policy dismissal metadata point (18:00) must not delay 放学 when the last effective
        // lesson of a complete day already ended. No fixed clock time participates.
        var snapshot = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English(end: D2TestData.At(18, 11, 40))],
            [new TimetableDay(D2TestData.Day, true, DismissalAt: D2TestData.At(18, 18, 0))]);

        var lastSecond = ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 11, 39, 59));
        var atEnd = ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 11, 40));
        var lateEvening = ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 17, 30));

        Assert.True(lastSecond.Phase is ClassPhase.InClass or ClassPhase.WrapUp);
        Assert.Equal(D2TestData.EnglishId, lastSecond.CurrentClass?.ClassId);
        Assert.Equal(ClassPhase.AfterSchool, atEnd.Phase);
        Assert.Equal(ClassPhase.AfterSchool, lateEvening.Phase);
        Assert.Equal(D2TestData.EnglishId, atEnd.PreviousClass?.ClassId);
        Assert.Null(atEnd.NextClass);
    }

    [Fact]
    public void Adjusting_the_timetable_rejudges_after_school_from_the_new_last_lesson()
    {
        var physics = new ClassOccurrence(
            "physics-evening", D2TestData.At(18, 15, 0), D2TestData.At(18, 16, 0),
            "物理", null, "电磁感应", "先看例题。");
        var original = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English(), physics],
            [new TimetableDay(D2TestData.Day, true)]);
        var shortened = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English()],
            [new TimetableDay(D2TestData.Day, true)], version: D2TestData.Version + 1);

        var beforeEdit = ClassroomClock.GetStatus(original, D2TestData.At(18, 14, 0));
        var afterEdit = ClassroomClock.GetStatus(shortened, D2TestData.At(18, 14, 0));

        Assert.Equal(ClassPhase.Break, beforeEdit.Phase);
        Assert.Equal(ClassPhase.AfterSchool, afterEdit.Phase);
        Assert.Equal(D2TestData.EnglishId, afterEdit.PreviousClass?.ClassId);
        Assert.Null(afterEdit.NextClass);
    }

    [Fact]
    public void After_school_returns_to_before_class_logic_on_the_next_day()
    {
        var tomorrow = new DateOnly(2026, 12, 19);
        var nextDayMath = new ClassOccurrence(
            "math-20261219", D2TestData.At(19, 10, 0), D2TestData.At(19, 10, 50),
            "数学", null, "导数", "先看例题。");
        var snapshot = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English(), nextDayMath],
            [new TimetableDay(D2TestData.Day, true), new TimetableDay(tomorrow, true)],
            coverageEnd: D2TestData.At(20, 0, 0));

        var lateEvening = ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 23, 59, 59));
        var midnight = ClassroomClock.GetStatus(snapshot, D2TestData.At(19, 0, 0));
        var morning = ClassroomClock.GetStatus(snapshot, D2TestData.At(19, 9, 0));

        Assert.Equal(ClassPhase.AfterSchool, lateEvening.Phase);
        Assert.Equal(tomorrow, midnight.Date);
        Assert.Equal(ClassPhase.BeforeClass, midnight.Phase);
        Assert.Equal(ClassPhase.BeforeClass, morning.Phase);
        Assert.Equal("math-20261219", midnight.NextClass?.ClassId);
    }

    [Fact]
    public void Incomplete_day_never_claims_after_school_or_dismissal()
    {
        var shared = D2TestData.SharedSnapshot();
        var afterLast = ClassroomClock.GetStatus(shared, D2TestData.At(18, 11, 30));
        var muchLater = ClassroomClock.GetStatus(shared, D2TestData.At(18, 15, 0));
        Assert.Equal(ClassPhase.Unknown, afterLast.Phase);
        Assert.Equal(ClassPhase.Unknown, muchLater.Phase);
        Assert.False(afterLast.DayIsComplete);

        var events = ClassroomClock.PlanReminders(shared, D2TestData.At(18, 9, 0)).Events;
        Assert.DoesNotContain(events, e => e.IsDismissal);
        Assert.DoesNotContain(events, e => e.Body.Contains("放学", StringComparison.Ordinal));
    }

    [Fact]
    public void Day_completeness_is_ignored_when_the_whole_local_day_is_not_covered()
    {
        var snapshot = D2TestData.Snapshot(
            [new ClassOccurrence(
                "afternoon", D2TestData.At(18, 14, 0), D2TestData.At(18, 15, 0),
                "物理", null, "电场", "先看教材例题。")],
            [new TimetableDay(D2TestData.Day, true)],
            coverageStart: D2TestData.At(18, 12, 0),
            coverageEnd: D2TestData.At(19, 0, 0));

        var validation = TimetableSnapshotValidator.Validate(snapshot);
        Assert.True(validation.IsValid);
        Assert.Contains(validation.Issues, i => i.Code == TimetableIssueCode.DayCompletenessNotCovered);
        Assert.False(validation.Days.Single().IsComplete);

        var status = ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 15, 30));
        Assert.Equal(ClassPhase.Unknown, status.Phase);
        Assert.False(status.DayIsComplete);
        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 13, 0)).Events;
        Assert.DoesNotContain(events, e => e.IsDismissal);
    }

    [Fact]
    public void Cross_midnight_class_uses_absolute_time_and_does_not_reset_at_midnight()
    {
        var night = new ClassOccurrence(
            "night-math", D2TestData.At(18, 23, 30), D2TestData.At(19, 0, 30),
            "数学", null, "夜自习", "先整理错题。");
        var early = new ClassOccurrence(
            "early-english", D2TestData.At(19, 0, 30), D2TestData.At(19, 1, 0),
            "英语", null, "晨读", "先朗读单词。");
        var snapshot = D2TestData.Snapshot(
            [night, early],
            coverageStart: D2TestData.At(18, 20, 0),
            coverageEnd: D2TestData.At(19, 4, 0));

        Assert.Equal(ClassPhase.InClass,
            ClassroomClock.GetStatus(snapshot, D2TestData.At(18, 23, 45)).Phase);
        var midnight = ClassroomClock.GetStatus(snapshot, D2TestData.At(19, 0, 0));
        Assert.Equal(ClassPhase.InClass, midnight.Phase);
        Assert.Equal("night-math", midnight.CurrentClass?.ClassId);
        Assert.Equal(D2TestData.Day.AddDays(1), midnight.Date);

        var nearEnd = ClassroomClock.GetStatus(snapshot, D2TestData.At(19, 0, 29));
        Assert.Equal(ClassPhase.WrapUp, nearEnd.Phase);
        var boundary = ClassroomClock.GetStatus(snapshot, D2TestData.At(19, 0, 30));
        Assert.Equal(ClassPhase.InClass, boundary.Phase);
        Assert.Equal("early-english", boundary.CurrentClass?.ClassId);
        Assert.Equal("night-math", boundary.PreviousClass?.ClassId);

        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 23, 0)).Events;
        var merged = events.Single(e => e.Type == ReminderEventType.ClassEndAndStart);
        Assert.Equal(D2TestData.At(19, 0, 30), merged.TriggerAt);
        Assert.Equal("night-math", merged.SourceClassId);
        Assert.Equal("early-english", merged.TargetClassId);
        Assert.Equal(["night-math", "early-english"], merged.RelatedClassIds.ToArray());
        Assert.Contains("23:30–12-19 00:30", merged.Body);
        Assert.Contains("00:30–01:00", merged.Body);
        Assert.DoesNotContain(events, e => e.Type == ReminderEventType.ClassStart
            && e.TargetClassId == "early-english");
    }

    [Fact]
    public void Timezone_offsets_are_accepted_but_display_is_asia_shanghai()
    {
        var beijing = D2TestData.SharedSnapshot();
        var utc = new TimetableSnapshot(
            D2TestData.AccountId,
            D2TestData.Version,
            new DateTimeOffset(2026, 12, 17, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 17, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 18, 16, 0, 0, TimeSpan.Zero),
            [
                new ClassOccurrence(
                    D2TestData.MathId,
                    new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 12, 18, 2, 50, 0, TimeSpan.Zero),
                    "数学", null, "函数", D2TestData.MathAction),
                new ClassOccurrence(
                    D2TestData.EnglishId,
                    new DateTimeOffset(2026, 12, 18, 2, 55, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 12, 18, 3, 30, 0, TimeSpan.Zero),
                    "英语", null, "Unit 3 单词", D2TestData.EnglishAction),
            ],
            []);
        var asOfWithOffset = new DateTimeOffset(2026, 12, 18, 11, 20, 0, TimeSpan.FromHours(9));

        var beijingResult = ClassroomClock.Evaluate(beijing, D2TestData.At(18, 10, 20));
        var utcResult = ClassroomClock.Evaluate(utc, asOfWithOffset);
        Assert.Equal(ClassPhase.InClass, utcResult.Status.Phase);
        Assert.Equal(D2TestData.MathId, utcResult.Status.CurrentClass?.ClassId);
        Assert.Equal(
            beijingResult.Plan.Events.Select(e => e.EventId).ToArray(),
            utcResult.Plan.Events.Select(e => e.EventId).ToArray());
        Assert.All(utcResult.Plan.Events, e => Assert.Equal(TimeSpan.Zero, e.TriggerAt.Offset));
        var first = utcResult.Plan.Events.First();
        Assert.Equal("10:00–10:50 上课，还有 5 分钟下课。下一课：英语 10:55。", first.Body);
        Assert.Equal("数学 · 先读题干，标出已知条件", first.Title);
        Assert.DoesNotContain("03:00", first.Body);
        Assert.DoesNotContain("11:00–11:50", first.Body);
    }

    [Fact]
    public void Unknown_before_coverage_and_expired_at_coverage_end()
    {
        var snapshot = D2TestData.SharedSnapshot();

        var before = ClassroomClock.Evaluate(snapshot, D2TestData.At(17, 23, 59, 59));
        Assert.Equal(SnapshotValidity.Unknown, before.Status.Validity);
        Assert.Equal(ClassPhase.Unknown, before.Status.Phase);
        Assert.Null(before.Status.NextBoundary);
        Assert.Empty(before.Plan.Events);
        Assert.Contains(before.Status.Issues, i => i.Code == TimetableIssueCode.CoverageNotStarted);

        var validStart = ClassroomClock.Evaluate(snapshot, D2TestData.CoverageStart);
        Assert.Equal(SnapshotValidity.Valid, validStart.Status.Validity);

        var lastSecond = ClassroomClock.Evaluate(snapshot, D2TestData.CoverageEnd.AddSeconds(-1));
        Assert.Equal(SnapshotValidity.Valid, lastSecond.Status.Validity);

        var expired = ClassroomClock.Evaluate(snapshot, D2TestData.CoverageEnd);
        Assert.Equal(SnapshotValidity.Expired, expired.Status.Validity);
        Assert.Equal(ClassPhase.Expired, expired.Status.Phase);
        Assert.Equal(SnapshotValidity.Expired, expired.Plan.Validity);
        Assert.Empty(expired.Plan.Events);
        Assert.Null(expired.Status.NextBoundary);
        Assert.Null(expired.Status.CurrentClass);
        Assert.Null(expired.Status.NextClass);

        var expiredLater = ClassroomClock.Evaluate(snapshot, D2TestData.CoverageEnd.AddSeconds(1));
        Assert.Equal(SnapshotValidity.Expired, expiredLater.Status.Validity);
    }

    [Fact]
    public void Null_snapshot_is_unknown_and_never_emits_events()
    {
        var result = ClassroomClock.Evaluate(null, D2TestData.At(18, 10, 20));
        Assert.Equal(SnapshotValidity.Unknown, result.Status.Validity);
        Assert.Equal(ClassPhase.Unknown, result.Status.Phase);
        Assert.Empty(result.Plan.Events);
        Assert.Contains(result.Status.Issues, i => i.Code == TimetableIssueCode.SnapshotMissing);
        Assert.Null(result.Status.NextBoundary);
    }

    [Fact]
    public void Offline_time_passes_without_resync_and_snapshot_does_not_expire_by_age()
    {
        var snapshot = D2TestData.SharedSnapshot(syncedAt: D2TestData.At(16, 9, 0));

        var first = ClassroomClock.Evaluate(snapshot, D2TestData.At(18, 10, 20));
        var later = ClassroomClock.Evaluate(snapshot, D2TestData.At(18, 10, 56));
        Assert.Equal(SnapshotValidity.Valid, first.Status.Validity);
        Assert.Equal(SnapshotValidity.Valid, later.Status.Validity);
        Assert.Equal(ClassPhase.InClass, first.Status.Phase);
        Assert.Equal(D2TestData.EnglishId, later.Status.CurrentClass?.ClassId);
        Assert.True(later.Status.NextBoundary > later.Status.AsOf);
    }

    [Fact]
    public void Evaluations_are_pure_and_do_not_mutate_the_snapshot_lists()
    {
        var classes = new List<ClassOccurrence> { D2TestData.Math(), D2TestData.English() };
        var days = new List<TimetableDay>();
        var snapshot = D2TestData.Snapshot(classes, days);

        var first = ClassroomClock.Evaluate(snapshot, D2TestData.At(18, 10, 20));
        var second = ClassroomClock.Evaluate(snapshot, D2TestData.At(18, 10, 20));

        Assert.Equal(2, classes.Count);
        Assert.Empty(days);
        Assert.Equal(
            JsonSerializer.Serialize(first, JsonOptions),
            JsonSerializer.Serialize(second, JsonOptions));
        Assert.All(first.Plan.Events, e => Assert.Equal(SnapshotValidity.Valid, first.Plan.Validity));
    }

    [Fact]
    public void Invalid_options_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 20),
                new ReminderOptions(PreparationLeadMinutes: -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClassroomClock.Evaluate(D2TestData.SharedSnapshot(), D2TestData.At(18, 10, 20),
                new ReminderOptions(MinimumAuxiliaryClassMinutes: 1441)));
    }
}
