// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared.CoreOnly;

namespace StudyLife.Shared.Tests.CoreOnly;

public class ReminderReconciliationTests
{
    [Fact]
    public void Same_plan_same_version_is_all_unchanged()
    {
        var first = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0));
        var second = ClassroomClock.PlanReminders(D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0));
        var diff = ClassroomClock.Reconcile(first, second, D2TestData.At(18, 9, 0));

        Assert.Empty(diff.Added);
        Assert.Empty(diff.Updated);
        Assert.Empty(diff.Removed);
        Assert.Equal(first.Events.Count, diff.Unchanged.Count);
        Assert.False(diff.CoverageChanged);
        Assert.False(diff.CoverageGap);
    }

    [Fact]
    public void Version_bump_updates_versions_but_never_creates_added_events_for_identical_facts()
    {
        var previous = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(version: 42), D2TestData.At(18, 9, 0));
        var current = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(version: 43), D2TestData.At(18, 9, 0));
        var diff = ClassroomClock.Reconcile(previous, current, D2TestData.At(18, 9, 0));

        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        Assert.Empty(diff.Unchanged);
        Assert.Equal(previous.Events.Count, diff.Updated.Count);
        Assert.Equal(previous.Events.Select(e => e.EventId), diff.Updated.Select(e => e.EventId));
        Assert.All(diff.Updated, e => Assert.Equal(43, e.Version));
        Assert.Equal(previous.Events.Select(e => e.EventId), diff.Current.Events.Select(e => e.EventId));
    }

    [Fact]
    public void Changed_end_time_removes_old_fact_triggers_and_adds_the_new_ones()
    {
        var previous = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(version: 42), D2TestData.At(18, 9, 0));
        var shiftedClass = D2TestData.Math(end: D2TestData.At(18, 10, 52));
        var current = ClassroomClock.PlanReminders(
            D2TestData.Snapshot([shiftedClass, D2TestData.English()], version: 43),
            D2TestData.At(18, 9, 0));
        var diff = ClassroomClock.Reconcile(previous, current, D2TestData.At(18, 9, 0));

        var oldEnd = previous.Events.Single(e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId);
        var oldWrapUp = previous.Events.Single(e => e.Type == ReminderEventType.WrapUp
            && e.SourceClassId == D2TestData.MathId);
        var newEnd = current.Events.Single(e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId);
        var newWrapUp = current.Events.Single(e => e.Type == ReminderEventType.WrapUp
            && e.SourceClassId == D2TestData.MathId);

        Assert.Equal(D2TestData.At(18, 10, 50), oldEnd.TriggerAt);
        Assert.Equal(D2TestData.At(18, 10, 52), newEnd.TriggerAt);
        Assert.Equal(D2TestData.At(18, 10, 45), oldWrapUp.TriggerAt);
        Assert.Equal(D2TestData.At(18, 10, 47), newWrapUp.TriggerAt);
        Assert.Contains(diff.Removed, e => e.EventId == oldEnd.EventId);
        Assert.Contains(diff.Removed, e => e.EventId == oldWrapUp.EventId);
        Assert.Contains(diff.Added, e => e.EventId == newEnd.EventId);
        Assert.Contains(diff.Added, e => e.EventId == newWrapUp.EventId);
        Assert.DoesNotContain(diff.Current.Events, e => e.TriggerAt == D2TestData.At(18, 10, 50));
        Assert.DoesNotContain(diff.Added, e => e.EventId == oldEnd.EventId);
        Assert.Contains(diff.Updated, e => e.Type == ReminderEventType.ClassStart
            && e.SourceClassId == D2TestData.MathId);
        Assert.Equal(2, diff.Added.Count);
        Assert.Equal(2, diff.Removed.Count);
    }

    [Fact]
    public void Cancelled_class_invalidates_all_of_its_old_events_and_never_adds_them_back()
    {
        var previous = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(version: 42), D2TestData.At(18, 9, 0));
        var current = ClassroomClock.PlanReminders(
            D2TestData.Snapshot([D2TestData.English()], version: 43),
            D2TestData.At(18, 9, 0));
        var diff = ClassroomClock.Reconcile(previous, current, D2TestData.At(18, 9, 0));

        var oldMathEvents = previous.Events
            .Where(e => e.SourceClassId == D2TestData.MathId)
            .ToArray();
        Assert.Equal(4, oldMathEvents.Length);
        Assert.All(oldMathEvents, old => Assert.Contains(diff.Removed, e => e.EventId == old.EventId));
        Assert.All(oldMathEvents, old => Assert.DoesNotContain(diff.Added, e => e.EventId == old.EventId));
        var added = Assert.Single(diff.Added);
        Assert.Equal(ReminderEventType.Preparation, added.Type);
        Assert.Equal(D2TestData.EnglishId, added.TargetClassId);
        Assert.Equal(D2TestData.At(18, 10, 50), added.TriggerAt);
        Assert.Equal(3, diff.Updated.Count);
        Assert.All(diff.Current.Events, e => Assert.Equal(D2TestData.EnglishId, e.SourceClassId));
    }

    [Fact]
    public void Coverage_gap_removes_old_events_and_new_plan_starts_from_a_new_fact()
    {
        var oldClass = D2TestData.Math(
            start: D2TestData.At(18, 10, 0), end: D2TestData.At(18, 10, 15), id: "old-class");
        var oldSnapshot = D2TestData.Snapshot(
            [oldClass],
            coverageStart: D2TestData.At(18, 9, 50),
            coverageEnd: D2TestData.At(18, 10, 18));
        var newClass = D2TestData.English(
            start: D2TestData.At(18, 10, 30), end: D2TestData.At(18, 10, 50), id: "new-class");
        var newSnapshot = D2TestData.Snapshot(
            [newClass],
            coverageStart: D2TestData.At(18, 10, 20),
            coverageEnd: D2TestData.At(18, 11, 0));
        var previous = ClassroomClock.PlanReminders(oldSnapshot, D2TestData.At(18, 9, 50));
        var current = ClassroomClock.PlanReminders(newSnapshot, D2TestData.At(18, 10, 25));
        var diff = ClassroomClock.Reconcile(previous, current, D2TestData.At(18, 10, 25));

        Assert.True(diff.CoverageChanged);
        Assert.True(diff.CoverageGap);
        Assert.Equal(previous.Events.Count, diff.Removed.Count);
        Assert.Equal(current.Events.Count, diff.Added.Count);
        Assert.All(diff.Added, e => Assert.True(e.TriggerAt > D2TestData.At(18, 10, 25)));
        Assert.DoesNotContain(diff.Added, e => e.TriggerAt <= D2TestData.At(18, 10, 18));
        Assert.DoesNotContain(diff.Current.Events, e => e.TriggerAt < D2TestData.At(18, 10, 20));
    }

    [Fact]
    public void Coverage_truncation_interrupts_old_events_without_turning_past_triggers_into_new_ones()
    {
        var oldShort = D2TestData.Math(
            start: D2TestData.At(18, 10, 0), end: D2TestData.At(18, 10, 15), id: "old-short");
        var longClass = D2TestData.English(
            start: D2TestData.At(18, 10, 30), end: D2TestData.At(18, 10, 50), id: "still-valid");
        var oldSnapshot = D2TestData.Snapshot(
            [oldShort, longClass],
            coverageStart: D2TestData.At(18, 9, 0),
            coverageEnd: D2TestData.At(18, 11, 0));
        var newSnapshot = D2TestData.Snapshot(
            [longClass],
            version: 43,
            coverageStart: D2TestData.At(18, 10, 17),
            coverageEnd: D2TestData.At(18, 11, 0));
        var previous = ClassroomClock.PlanReminders(oldSnapshot, D2TestData.At(18, 9, 0));
        var current = ClassroomClock.PlanReminders(newSnapshot, D2TestData.At(18, 10, 20));
        var diff = ClassroomClock.Reconcile(previous, current, D2TestData.At(18, 10, 20));

        Assert.True(diff.CoverageChanged);
        Assert.False(diff.CoverageGap); // bounds overlap, yet the older part is still interrupted
        var oldEvents = previous.Events.Where(e => e.SourceClassId == "old-short").ToArray();
        Assert.NotEmpty(oldEvents);
        Assert.All(oldEvents, old => Assert.Contains(diff.Removed, e => e.EventId == old.EventId));
        Assert.All(oldEvents, old => Assert.DoesNotContain(diff.Added, e => e.EventId == old.EventId));
        Assert.DoesNotContain(diff.Added, e => e.TriggerAt <= D2TestData.At(18, 10, 20));
        Assert.All(diff.Added, e => Assert.True(e.TriggerAt > D2TestData.At(18, 10, 20)));
        Assert.DoesNotContain(diff.Current.Events, e => e.SourceClassId == "old-short");
        Assert.Contains(diff.Updated, e => e.SourceClassId == "still-valid");
    }

    [Fact]
    public void Reconcile_guards_against_calling_old_plan_events_new_when_called_late()
    {
        var oldPlan = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0));
        var diff = ClassroomClock.Reconcile(null, oldPlan, D2TestData.At(18, 10, 20));

        Assert.Equal(5, diff.Added.Count);
        Assert.All(diff.Added, e => Assert.True(e.TriggerAt > D2TestData.At(18, 10, 20)));
        Assert.Equal(2, diff.IgnoredCurrentEvents.Count);
        Assert.Contains(diff.IgnoredCurrentEvents, e => e.Type == ReminderEventType.Preparation
            && e.SourceClassId == D2TestData.MathId);
        Assert.Contains(diff.IgnoredCurrentEvents, e => e.Type == ReminderEventType.ClassStart
            && e.SourceClassId == D2TestData.MathId);
        Assert.DoesNotContain(diff.Added, e => e.TriggerAt == D2TestData.At(18, 10, 0));
    }

    [Fact]
    public void Expired_current_plan_removes_every_old_event_and_adds_nothing()
    {
        var previous = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0));
        var expired = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(), D2TestData.CoverageEnd);
        var diff = ClassroomClock.Reconcile(previous, expired, D2TestData.CoverageEnd);

        Assert.Equal(SnapshotValidity.Expired, expired.Validity);
        Assert.Empty(expired.Events);
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Updated);
        Assert.Empty(diff.Unchanged);
        Assert.Equal(previous.Events.Count, diff.Removed.Count);
        Assert.False(diff.CoverageGap);
    }

    [Fact]
    public void Different_account_plans_cannot_be_reconciled()
    {
        var previous = ClassroomClock.PlanReminders(
            D2TestData.SharedSnapshot(), D2TestData.At(18, 9, 0));
        var other = ClassroomClock.PlanReminders(
            D2TestData.Snapshot([D2TestData.Math()], accountId: 8),
            D2TestData.At(18, 9, 0));
        Assert.Throws<ArgumentException>(() =>
            ClassroomClock.Reconcile(previous, other, D2TestData.At(18, 9, 0)));
    }
}
