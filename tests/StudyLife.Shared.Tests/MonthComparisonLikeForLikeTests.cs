// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared;

namespace StudyLife.Shared.Tests;

/// <summary>
/// "This month vs. last month" is like-for-like (owner decision 2026-11-29): the month in progress
/// is compared with the SAME day range of the previous month, never with the whole finished month.
/// </summary>
public class MonthComparisonLikeForLikeTests
{
    private static StudySessionDto Studied(int year, int month, int day, double hours) => new()
    {
        StartTime = new DateTime(year, month, day, 9, 0, 0),
        EndTime = new DateTime(year, month, day, 9, 0, 0).AddHours(hours),
        IsCompleted = true,
    };

    [Fact]
    public void MidMonth_ComparesTheFirstNDaysOfBothMonths()
    {
        var history = new[]
        {
            Studied(2026, 10, 3, 2),   // in range (day <= 15)
            Studied(2026, 10, 15, 1),  // the boundary day is in range
            Studied(2026, 10, 16, 40), // the rest of October is NOT part of the comparison
            Studied(2026, 11, 4, 5),
            Studied(2026, 11, 15, 1),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2026, 11, 15));

        Assert.Equal(6, result.CurrentMonthHours);
        Assert.Equal(3, result.PreviousMonthHours);
        Assert.Equal(3, result.DeltaVsPreviousMonth);
    }

    [Fact]
    public void FirstDayOfTheMonth_ComparesOnlyTheFirstDay()
    {
        var history = new[]
        {
            Studied(2026, 10, 1, 2),
            Studied(2026, 10, 2, 30),
            Studied(2026, 11, 1, 1),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2026, 11, 1));

        Assert.Equal(1, result.CurrentMonthHours);
        Assert.Equal(2, result.PreviousMonthHours);
        Assert.Equal(-1, result.DeltaVsPreviousMonth);
    }

    [Fact]
    public void The31st_AgainstA30DayMonth_ComparesTheWholePreviousMonth()
    {
        var history = new[]
        {
            Studied(2026, 11, 30, 4), // November has 30 days: the 30th is still in range
            Studied(2026, 12, 10, 6),
            Studied(2026, 12, 31, 1),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2026, 12, 31));

        Assert.Equal(7, result.CurrentMonthHours);
        Assert.Equal(4, result.PreviousMonthHours);
    }

    [Fact]
    public void March31_AgainstFebruary_ComparesTheWholeOfFebruary()
    {
        var history = new[]
        {
            Studied(2026, 2, 28, 3),
            Studied(2026, 3, 31, 2),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2026, 3, 31));

        Assert.Equal(3, result.PreviousMonthHours);
        Assert.Equal(2, result.CurrentMonthHours);
    }

    [Fact]
    public void March31_InALeapYear_ComparesAll29DaysOfFebruary()
    {
        var history = new[]
        {
            Studied(2028, 2, 29, 3), // leap day
            Studied(2028, 3, 31, 2),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2028, 3, 31));

        Assert.Equal(3, result.PreviousMonthHours);
    }

    [Fact]
    public void March29_InANonLeapYear_StillCountsFebruary28_AndNothingBeyondDay29()
    {
        var history = new[]
        {
            Studied(2027, 2, 28, 3),
            Studied(2027, 3, 29, 2),
            Studied(2027, 3, 30, 50), // after "today": not part of the comparison
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2027, 3, 29));

        Assert.Equal(3, result.PreviousMonthHours);
        Assert.Equal(2, result.CurrentMonthHours);
    }

    [Fact]
    public void February29_AgainstJanuary_ComparesJanuary1To29()
    {
        var history = new[]
        {
            Studied(2028, 1, 29, 1),
            Studied(2028, 1, 30, 40), // outside the range
            Studied(2028, 2, 29, 2),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2028, 2, 29));

        Assert.Equal(2, result.CurrentMonthHours);
        Assert.Equal(1, result.PreviousMonthHours);
    }

    [Fact]
    public void January_ComparesAgainstDecemberOfThePreviousYear()
    {
        var history = new[]
        {
            Studied(2025, 12, 5, 3),
            Studied(2025, 12, 20, 40),
            Studied(2026, 1, 10, 2),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2026, 1, 10));

        Assert.Equal(3, result.PreviousMonthHours);
        Assert.Equal(2, result.CurrentMonthHours);
    }

    [Fact]
    public void YearOverYear_UsesTheSameDayRangeOfTheSameMonthLastYear()
    {
        var history = new[]
        {
            Studied(2025, 10, 1, 1),   // history reaches back over the whole of last year's November
            Studied(2025, 11, 2, 4),
            Studied(2025, 11, 25, 40), // later in last year's November: not compared
            Studied(2026, 11, 8, 6),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2026, 11, 10));

        Assert.True(result.HasYearData);
        Assert.Equal(4, result.SameMonthLastYearHours);
        Assert.Equal(2, result.DeltaVsLastYear);
    }

    [Fact]
    public void YearOverYear_OnLeapDay_AgainstAShorterFebruary_ComparesTheWholeMonth()
    {
        var history = new[]
        {
            Studied(2027, 2, 1, 1),
            Studied(2027, 2, 28, 2),
            Studied(2028, 2, 29, 5),
        };

        var result = StudyMetrics.CalcMonthComparison(history, new DateTime(2028, 2, 29));

        Assert.True(result.HasYearData);
        Assert.Equal(3, result.SameMonthLastYearHours); // 28 days of 2027, capped at the month length
    }

    [Fact]
    public void EmptyHistory_IsZeroEverywhere()
    {
        var result = StudyMetrics.CalcMonthComparison([], new DateTime(2026, 11, 15));

        Assert.Equal(0, result.CurrentMonthHours);
        Assert.Equal(0, result.PreviousMonthHours);
        Assert.Equal(0, result.DeltaVsPreviousMonth);
        Assert.False(result.HasYearData);
    }
}
