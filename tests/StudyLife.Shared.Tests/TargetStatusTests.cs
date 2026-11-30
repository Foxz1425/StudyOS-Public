// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared;

namespace StudyLife.Shared.Tests;

/// <summary>
/// The single definition of "where am I against my target" (owner decision 2026-11-29): progress
/// is studied time only, "remaining" is the distance to the MINIMUM, planned sessions are a
/// separate figure.
/// </summary>
public class TargetStatusTests
{
    // Wednesday 2026-09-09 14:00; the week runs Mon 07.09. - Sun 13.09.
    private static readonly DateTime Now = new(2026, 9, 9, 14, 0, 0);
    private static readonly DateTime WeekStart = new(2026, 9, 7);
    private static readonly DateTime WeekEnd = new(2026, 9, 14);

    private static StudySessionDto Studied(DateTime day, double hours) => new()
    {
        StartTime = day.AddHours(8),
        EndTime = day.AddHours(8 + hours),
        IsCompleted = true,
    };

    private static StudySessionDto Planned(DateTime day, double hours) => new()
    {
        StartTime = day.AddHours(18),
        EndTime = day.AddHours(18 + hours),
        IsCompleted = false,
    };

    private static TargetStatus Week(params StudySessionDto[] sessions) =>
        StudyMetrics.CalcTargetStatus(sessions, WeekStart, WeekEnd, Now, 25, 30);

    [Fact]
    public void EmptyWeek_NeedsTheFullMinimum_AndIsNotOnTarget()
    {
        var status = Week();

        Assert.Equal(0, status.StudiedHours);
        Assert.Equal(0, status.PlannedHours);
        Assert.Equal(25, status.RemainingToMinHours);
        Assert.Equal(25, status.UnscheduledToMinHours);
        Assert.False(status.OnTarget);
        Assert.False(status.ReachedMax);
    }

    [Fact]
    public void BelowTheMinimum_RemainingIsMeasuredToTheMinimum_NotTheMaximum()
    {
        var status = Week(Studied(WeekStart, 10), Studied(WeekStart.AddDays(1), 7));

        Assert.Equal(17, status.StudiedHours);
        Assert.Equal(8, status.RemainingToMinHours); // 25 - 17, not 30 - 17 = 13
        Assert.False(status.OnTarget);
    }

    [Fact]
    public void BetweenMinimumAndMaximum_IsOnTarget_WithNothingRemaining()
    {
        var status = Week(Studied(WeekStart, 14), Studied(WeekStart.AddDays(1), 14));

        Assert.Equal(28, status.StudiedHours);
        Assert.Equal(0, status.RemainingToMinHours);
        Assert.True(status.OnTarget);
        Assert.False(status.ReachedMax);
    }

    [Fact]
    public void ExactlyTheMinimum_IsOnTarget()
    {
        var status = Week(Studied(WeekStart, 12.5), Studied(WeekStart.AddDays(1), 12.5));

        Assert.True(status.OnTarget);
        Assert.Equal(0, status.RemainingToMinHours);
    }

    [Fact]
    public void AboveTheMaximum_StaysOnTarget_AndReachesMax()
    {
        var status = Week(Studied(WeekStart, 16), Studied(WeekStart.AddDays(1), 16));

        Assert.Equal(32, status.StudiedHours);
        Assert.True(status.OnTarget);
        Assert.True(status.ReachedMax);
        Assert.Equal(0, status.RemainingToMinHours);
    }

    [Fact]
    public void PlannedSessions_NeverCountTowardProgress()
    {
        // The reported bug: 14h studied + 3h planned read as "17h of 25-30h".
        var status = Week(Studied(WeekStart, 8), Studied(WeekStart.AddDays(1), 6), Planned(WeekStart.AddDays(3), 3));

        Assert.Equal(14, status.StudiedHours);
        Assert.Equal(3, status.PlannedHours);
        Assert.Equal(11, status.RemainingToMinHours); // 25 - 14: planned time does not shrink it
        Assert.False(status.OnTarget);
    }

    [Fact]
    public void EnoughPlannedToReachTheMinimum_IsStillNotOnTarget_ButNothingIsLeftToSchedule()
    {
        var status = Week(Studied(WeekStart, 14), Planned(WeekStart.AddDays(3), 6), Planned(WeekStart.AddDays(4), 6));

        Assert.False(status.OnTarget);
        Assert.Equal(11, status.RemainingToMinHours);
        Assert.Equal(0, status.UnscheduledToMinHours); // 25 - 14 - 12 < 0: the plan generator adds nothing
    }

    [Fact]
    public void UnscheduledToMin_IsWhatIsNeitherStudiedNorPlanned()
    {
        var status = Week(Studied(WeekStart, 10), Planned(WeekStart.AddDays(3), 5));

        Assert.Equal(15, status.RemainingToMinHours);
        Assert.Equal(10, status.UnscheduledToMinHours);
    }

    [Fact]
    public void ASessionWhoseEndHasPassed_CountsAsStudied_EvenWithoutTheTimer()
    {
        var offlineReading = new StudySessionDto
        {
            StartTime = new DateTime(2026, 9, 8, 9, 0, 0),
            EndTime = new DateTime(2026, 9, 8, 11, 0, 0),
            IsCompleted = false,
        };

        var status = Week(offlineReading);

        Assert.Equal(2, status.StudiedHours);
        Assert.Equal(0, status.PlannedHours);
    }

    [Fact]
    public void ASessionRunningRightNow_IsPlanned_UntilItEnds()
    {
        var running = new StudySessionDto
        {
            StartTime = new DateTime(2026, 9, 9, 13, 0, 0),
            EndTime = new DateTime(2026, 9, 9, 15, 0, 0),
            IsCompleted = false,
        };

        var status = Week(running);

        Assert.Equal(0, status.StudiedHours);
        Assert.Equal(2, status.PlannedHours);
    }

    [Fact]
    public void SessionsOutsideTheWindow_AreIgnored()
    {
        var status = Week(Studied(WeekStart.AddDays(-1), 5), Studied(WeekEnd, 5), Studied(WeekEnd.AddDays(-1), 1));

        Assert.Equal(1, status.StudiedHours); // Sunday of the week itself is in, the days around it are out
    }

    [Fact]
    public void AnOpenUpperBound_CountsEverythingFromTheStart_LikeTheMonthWindow()
    {
        var monthStart = new DateTime(2026, 9, 1);
        var status = StudyMetrics.CalcTargetStatus(
            [Studied(new DateTime(2026, 9, 2), 2), Planned(new DateTime(2026, 11, 2), 4)],
            monthStart, DateTime.MaxValue, Now, 100, 130);

        Assert.Equal(2, status.StudiedHours);
        Assert.Equal(4, status.PlannedHours);
        Assert.Equal(98, status.RemainingToMinHours);
    }

    [Fact]
    public void WithoutAConfiguredTarget_ThereIsNothingToMiss()
    {
        var status = StudyMetrics.CalcTargetStatus([Studied(WeekStart, 2)], WeekStart, WeekEnd, Now, 0, 0);

        Assert.False(status.HasTarget);
        Assert.True(status.OnTarget);
        Assert.Equal(0, status.RemainingToMinHours);
        Assert.Equal(0, status.UnscheduledToMinHours);
    }

    [Fact]
    public void Quota_IsComputedFromStudiedHours_NotFromPlanned()
    {
        var status = Week(Studied(WeekStart, 12.5), Planned(WeekStart.AddDays(3), 12.5));

        var quota = StudyMetrics.CalcQuota(status);

        Assert.Equal(12.5 / (30 * 1.15) * 100, quota.Percent, 6);
        Assert.False(quota.Warning); // Wednesday afternoon: 2 completed days expect 25 x 2/7 = 7.1 h, 12.5 h is ahead
        Assert.Equal(12.5, quota.MissingHours, 6); // "still need" stays the plain distance to the minimum
    }

    // ---- Pace rule (owner decision 2026-11-30): the warning follows the completed days ----

    private static TargetStatus WeekAt(DateTime now, double studiedHours, double min = 25, double max = 30) =>
        StudyMetrics.CalcTargetStatus(studiedHours > 0 ? [Studied(WeekStart, studiedHours)] : [], WeekStart, WeekEnd, now, min, max);

    private static TargetStatus MonthAt(DateTime now, double studiedHours, double min = 70, double max = 90)
    {
        var monthStart = new DateTime(now.Year, now.Month, 1);
        return StudyMetrics.CalcTargetStatus(studiedHours > 0 ? [Studied(monthStart, studiedHours)] : [],
            monthStart, DateTime.MaxValue, now, min, max);
    }

    [Theory]
    [InlineData(8, 0)]   // Monday 08:31-like morning: nothing expected yet
    [InlineData(0, 5)]
    public void MondayMorning_NeverWarns_EvenWithNothingStudied(int hour, int minute)
    {
        var status = WeekAt(WeekStart.AddHours(hour).AddMinutes(minute), 0);

        Assert.Equal(0, status.ExpectedToDateHours);
        Assert.False(status.IsBehind);
        Assert.False(status.OnTarget);               // the minimum is still open...
        Assert.Equal(25, status.RemainingToMinHours); // ...and "still need" says so, unchanged
        Assert.False(StudyMetrics.CalcQuota(status).Warning);
    }

    [Theory]
    [InlineData(1, 3.5, true)]   // Tuesday: expects 25/7 = 3.57 h, 3.5 h is just behind
    [InlineData(1, 3.6, false)]
    [InlineData(2, 7.1, true)]   // Wednesday: two completed days expect 7.14 h
    [InlineData(2, 7.15, false)]
    [InlineData(6, 21.4, true)]  // Sunday, the last day: expects 6/7 of the minimum, 21.43 h
    [InlineData(6, 21.5, false)]
    public void MidWeek_WarnsOnlyWhenBehindThePaceOfTheCompletedDays(int dayOffset, double studied, bool behind)
    {
        var status = WeekAt(WeekStart.AddDays(dayOffset).AddHours(12), studied);

        Assert.Equal(behind, status.IsBehind);
        Assert.Equal(behind, StudyMetrics.CalcQuota(status).Warning);
        Assert.Equal(25 - studied, status.RemainingToMinHours, 6);
    }

    [Fact]
    public void ReachingTheMinimum_NeverWarns_AtAnyTime()
    {
        var status = WeekAt(WeekEnd.AddMinutes(-1), 25);

        Assert.True(status.OnTarget);
        Assert.False(status.IsBehind);
    }

    [Fact]
    public void AWindowThatIsOver_KeepsThePlainRule()
    {
        var nextMonday = WeekEnd.AddHours(9);

        var behind = WeekAt(nextMonday, 24.9);
        var done = WeekAt(nextMonday, 25);

        Assert.Equal(25, behind.ExpectedToDateHours);
        Assert.True(behind.IsBehind);
        Assert.False(done.IsBehind);
    }

    [Fact]
    public void AWindowThatHasNotStarted_ExpectsNothing()
    {
        Assert.False(WeekAt(WeekStart.AddDays(-3), 0).IsBehind);
    }

    [Theory]
    [InlineData(2026, 2, 28)]   // 28-day month
    [InlineData(2026, 11, 30)]  // 30-day month
    [InlineData(2026, 12, 31)]  // 31-day month
    public void Month_UsesTheRealDayCount(int year, int month, int days)
    {
        var first = new DateTime(year, month, 1);

        // The 1st: nothing expected, no warning.
        Assert.False(MonthAt(first.AddHours(0).AddMinutes(5), 0).IsBehind);
        Assert.Equal(0, MonthAt(first.AddHours(9), 0).ExpectedToDateHours);

        // The 11th: ten completed days.
        var eleventh = MonthAt(first.AddDays(10).AddHours(9), 0);
        Assert.Equal(70.0 * 10 / days, eleventh.ExpectedToDateHours, 9);
        Assert.True(eleventh.IsBehind);
        Assert.False(MonthAt(first.AddDays(10).AddHours(9), 70.0 * 10 / days + 0.01).IsBehind);

        // The last day: days - 1 completed days.
        var last = MonthAt(first.AddDays(days - 1).AddHours(20), 0);
        Assert.Equal(70.0 * (days - 1) / days, last.ExpectedToDateHours, 9);
        Assert.True(last.IsBehind);
    }

    [Fact]
    public void WithoutAMinimumOrTarget_ThereIsNeverAWarning()
    {
        var unset = WeekAt(WeekStart.AddDays(4), 0, min: 0, max: 0);
        var zeroMin = WeekAt(WeekStart.AddDays(4), 0, min: 0, max: 10);

        Assert.False(unset.IsBehind);
        Assert.False(zeroMin.IsBehind);
        Assert.False(StudyMetrics.CalcQuota(unset).Warning);
    }

    [Fact]
    public void AStatusBuiltWithoutAWindow_UsesThePlainRule()
    {
        var status = new TargetStatus(10, 0, 25, 30);

        Assert.Equal(25, status.ExpectedToDateHours);
        Assert.True(status.IsBehind);
    }
}
