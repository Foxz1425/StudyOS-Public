// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared.CoreOnly;

namespace StudyLife.Shared.Tests.CoreOnly;

public class TimetableSnapshotValidationTests
{
    [Fact]
    public void Exact_duplicate_class_is_collapsed_without_duplicate_events()
    {
        var snapshot = D2TestData.Snapshot([D2TestData.Math(), D2TestData.Math(), D2TestData.English()]);
        var validation = TimetableSnapshotValidator.Validate(snapshot);

        Assert.True(validation.IsValid);
        Assert.Equal(2, validation.Classes.Count);
        Assert.Contains(validation.Issues, i => i.Code == TimetableIssueCode.DuplicateClassCollapsed && !i.IsFatal);
        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0)).Events;
        Assert.Single(events, e => e.Type == ReminderEventType.ClassStart && e.TargetClassId == D2TestData.MathId);
    }

    [Fact]
    public void Same_id_with_conflicting_fields_invalidates_the_whole_snapshot()
    {
        var changed = D2TestData.Math() with { Topic = "数列" };
        var snapshot = D2TestData.Snapshot([D2TestData.Math(), changed, D2TestData.English()]);
        var validation = TimetableSnapshotValidator.Validate(snapshot);

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Issues,
            i => i.Code == TimetableIssueCode.ConflictingClassId && i.IsFatal);
        var result = ClassroomClock.Evaluate(snapshot, D2TestData.At(18, 10, 20));
        Assert.Equal(SnapshotValidity.Invalid, result.Status.Validity);
        Assert.Equal(ClassPhase.Unknown, result.Status.Phase);
        Assert.Null(result.Status.CurrentClass);
        Assert.Null(result.Status.NextBoundary);
        Assert.Empty(result.Plan.Events);
    }

    [Fact]
    public void Different_ids_overlapping_or_starting_together_are_rejected()
    {
        var overlapping = D2TestData.Snapshot([
            D2TestData.Math(),
            D2TestData.English(start: D2TestData.At(18, 10, 40)),
        ]);
        var validation = TimetableSnapshotValidator.Validate(overlapping);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Issues, i => i.Code == TimetableIssueCode.OverlappingClasses);
        Assert.Empty(ClassroomClock.PlanReminders(overlapping, D2TestData.At(18, 9, 0)).Events);

        var sameStart = D2TestData.Snapshot([
            D2TestData.Math(),
            D2TestData.Math(id: "math-copy", start: D2TestData.At(18, 10, 0), end: D2TestData.At(18, 10, 30)),
        ]);
        Assert.False(TimetableSnapshotValidator.Validate(sameStart).IsValid);
    }

    [Fact]
    public void Adjacent_classes_are_valid_and_only_exact_adjacency_is_merged()
    {
        var snapshot = D2TestData.Snapshot([
            D2TestData.Math(),
            D2TestData.English(start: D2TestData.At(18, 10, 50), end: D2TestData.At(18, 11, 30)),
        ]);
        var validation = TimetableSnapshotValidator.Validate(snapshot);
        Assert.True(validation.IsValid);
        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0)).Events;
        Assert.Contains(events, e => e.Type == ReminderEventType.ClassEndAndStart
            && e.SourceClassId == D2TestData.MathId
            && e.TargetClassId == D2TestData.EnglishId
            && e.TriggerAt == D2TestData.At(18, 10, 50));
        Assert.DoesNotContain(events, e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == D2TestData.MathId);
        Assert.DoesNotContain(events, e => e.Type == ReminderEventType.Preparation
            && e.TargetClassId == D2TestData.EnglishId);
    }

    [Fact]
    public void Missing_id_subject_or_invalid_interval_is_fatal()
    {
        var cases = new[]
        {
            D2TestData.Math(id: ""),
            D2TestData.Math(subject: " "),
            D2TestData.Math(start: D2TestData.At(18, 10, 0), end: D2TestData.At(18, 10, 0)),
            D2TestData.Math(start: D2TestData.At(18, 10, 5), end: D2TestData.At(18, 10, 0)),
        };
        var expected = new[]
        {
            TimetableIssueCode.MissingClassId,
            TimetableIssueCode.MissingSubject,
            TimetableIssueCode.InvalidClassInterval,
            TimetableIssueCode.InvalidClassInterval,
        };

        for (var i = 0; i < cases.Length; i++)
        {
            var validation = TimetableSnapshotValidator.Validate(D2TestData.Snapshot([cases[i]]));
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Issues, x => x.Code == expected[i] && x.IsFatal);
        }
    }

    [Fact]
    public void Class_partly_or_wholly_outside_coverage_is_fatal()
    {
        var snapshot = D2TestData.Snapshot(
            [D2TestData.Math(start: D2TestData.At(17, 23, 50), end: D2TestData.At(18, 0, 10))],
            coverageStart: D2TestData.At(18, 0, 0),
            coverageEnd: D2TestData.At(19, 0, 0));
        var validation = TimetableSnapshotValidator.Validate(snapshot);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Issues, i => i.Code == TimetableIssueCode.ClassOutsideCoverage);
    }

    [Fact]
    public void Invalid_or_overlapping_lunch_marker_is_ignored_but_does_not_invalidate_classes()
    {
        var oneBound = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English()],
            [new TimetableDay(D2TestData.Day, false, new LunchWindow(D2TestData.At(18, 12, 0), D2TestData.At(18, 12, 0)))]);
        var oneBoundResult = ClassroomClock.Evaluate(oneBound, D2TestData.At(18, 12, 30));
        Assert.True(TimetableSnapshotValidator.Validate(oneBound).IsValid);
        Assert.Contains(TimetableSnapshotValidator.Validate(oneBound).Issues,
            i => i.Code == TimetableIssueCode.InvalidDayLunchMarker && !i.IsFatal);
        Assert.Equal(ClassPhase.Unknown, oneBoundResult.Status.Phase);
        Assert.False(oneBoundResult.Status.DayHasLunchWindow);

        var overlapping = D2TestData.Snapshot(
            [D2TestData.Math(), D2TestData.English()],
            [new TimetableDay(D2TestData.Day, false, new LunchWindow(D2TestData.At(18, 10, 30), D2TestData.At(18, 11, 0)))]);
        var validation = TimetableSnapshotValidator.Validate(overlapping);
        Assert.True(validation.IsValid);
        Assert.Contains(validation.Issues, i => i.Code == TimetableIssueCode.InvalidDayLunchMarker);
        Assert.Null(validation.Days.Single().Lunch);
        Assert.Equal(ClassPhase.InClass, ClassroomClock.GetStatus(overlapping, D2TestData.At(18, 10, 40)).Phase);
    }

    [Fact]
    public void Conflicting_day_records_invalidate_and_exact_duplicate_days_collapse()
    {
        var day = new TimetableDay(D2TestData.Day, true);
        var duplicate = D2TestData.Snapshot([D2TestData.Math()], [day, day]);
        var duplicateValidation = TimetableSnapshotValidator.Validate(duplicate);
        Assert.True(duplicateValidation.IsValid);
        Assert.Single(duplicateValidation.Days);
        Assert.Contains(duplicateValidation.Issues, i => i.Code == TimetableIssueCode.DuplicateDayCollapsed);

        var conflicting = D2TestData.Snapshot([D2TestData.Math()], [day, new TimetableDay(D2TestData.Day, false)]);
        var validation = TimetableSnapshotValidator.Validate(conflicting);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Issues, i => i.Code == TimetableIssueCode.ConflictingDay && i.IsFatal);
    }

    [Fact]
    public void Missing_optional_fields_are_preserved_as_empty_not_invented()
    {
        var bare = new ClassOccurrence(
            "bare", D2TestData.At(18, 10, 0), D2TestData.At(18, 10, 50),
            "数学", null, null, null);
        var snapshot = D2TestData.Snapshot([bare]);
        var validation = TimetableSnapshotValidator.Validate(snapshot);
        Assert.True(validation.IsValid);
        Assert.Null(validation.Classes.Single().Teacher);
        Assert.Null(validation.Classes.Single().Topic);
        Assert.Null(validation.Classes.Single().ActionText);

        var events = ClassroomClock.PlanReminders(snapshot, D2TestData.At(18, 9, 0)).Events;
        var start = events.Single(e => e.Type == ReminderEventType.ClassStart);
        Assert.Equal("数学", start.Title);
        Assert.Null(start.FirstStep);
        Assert.Null(start.Topic);
        Assert.Null(start.OriginalActionText);
    }

    [Fact]
    public void Invalid_metadata_is_fatal()
    {
        var wrongAccount = D2TestData.SharedSnapshot() with { AccountId = 0 };
        Assert.Contains(TimetableSnapshotValidator.Validate(wrongAccount).Issues,
            i => i.Code == TimetableIssueCode.InvalidAccountId);
        var negativeVersion = D2TestData.SharedSnapshot() with { Version = -1 };
        Assert.Contains(TimetableSnapshotValidator.Validate(negativeVersion).Issues,
            i => i.Code == TimetableIssueCode.InvalidVersion);
        var emptyCoverage = D2TestData.SharedSnapshot() with { CoverageEnd = D2TestData.CoverageStart };
        Assert.Contains(TimetableSnapshotValidator.Validate(emptyCoverage).Issues,
            i => i.Code == TimetableIssueCode.InvalidCoverage);
    }
}
