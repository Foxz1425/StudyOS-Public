// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Tests.CoreOnly.D5;

public class FeedbackStatisticsTests
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    private static FeedbackRecord Record(
        string lessonId,
        DateTimeOffset start,
        int minutes,
        FeedbackRegistrationKind? kind = FeedbackRegistrationKind.Partial,
        long revision = 1,
        string subject = "math",
        int account = 1) =>
        new()
        {
            AccountId = account,
            LessonId = lessonId,
            PlanVersion = "plan-v1",
            LessonStartsAt = start,
            LessonEndsAt = start.AddMinutes(50),
            SubjectId = subject,
            Teacher = "老师",
            Topic = "主题",
            RegistrationKind = kind,
            ActualMinutes = minutes,
            Revision = revision,
            UpdatedAt = start,
            ConfirmedAt = start,
        };

    [Fact]
    public void Weekly_buckets_run_monday_through_sunday_and_daily_rows_include_zero_days()
    {
        var friday = new DateTimeOffset(2026, 12, 18, 10, 0, 0, Beijing);
        var sunday = new DateTimeOffset(2026, 12, 20, 10, 0, 0, Beijing);
        var records = new[]
        {
            Record("fri", friday, 50),
            Record("sun", sunday, 0, FeedbackRegistrationKind.NotStudied),
        };

        var stats = FeedbackStatistics.Build(records, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 27));

        Assert.Equal(14, stats.Days.Count);
        Assert.Equal(new DateOnly(2026, 12, 14), stats.Days[0].Date);
        Assert.Equal(2, stats.RecordCount);
        Assert.Equal(1, stats.StudiedRecordCount);
        Assert.Equal(50, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 18)).RecordCount);
        Assert.Equal(1, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 20)).RecordCount);
        Assert.Equal(0, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 20)).ConfirmedMinutes);
        Assert.Equal(2, stats.Weeks.Count);
        var first = stats.Weeks[0];
        Assert.Equal(new DateOnly(2026, 12, 14), first.WeekStart);
        Assert.Equal(new DateOnly(2026, 12, 20), first.WeekEnd);
        Assert.Equal(2, first.RecordCount);
        Assert.Equal(50, first.ConfirmedMinutes);
        Assert.Equal(new DateOnly(2026, 12, 21), stats.Weeks[1].WeekStart);
        Assert.Equal(0, stats.Weeks[1].RecordCount);
    }

    [Fact]
    public void Duplicate_records_for_the_same_original_lesson_are_deduplicated_by_latest_revision()
    {
        var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, Beijing);
        var records = new[]
        {
            Record("math-1", start, 50, FeedbackRegistrationKind.WholeSession, revision: 1),
            Record("math-1", start, 20, FeedbackRegistrationKind.Partial, revision: 2),
            Record("english-1", start.AddMinutes(60), 35,
                FeedbackRegistrationKind.WholeSession, revision: 1, subject: "english"),
        };

        var stats = FeedbackStatistics.Build(records, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(55, stats.ConfirmedMinutes);
        Assert.Equal(2, stats.RecordCount);
        var math = stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 18)).Subjects
            .Single(s => s.SubjectId == "math");
        Assert.Equal(20, math.ConfirmedMinutes);
        Assert.Equal(1, math.RecordCount);
    }

    [Fact]
    public void Records_for_other_accounts_or_days_outside_the_range_are_ignored()
    {
        var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, Beijing);
        var records = new[]
        {
            Record("mine", start, 50),
            Record("other-account", start, 90, account: 2),
            Record("outside", start.AddDays(-7), 40),
        };

        var stats = FeedbackStatistics.Build(records.Where(r => r.AccountId == 1),
            new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(50, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
    }

    [Fact]
    public void Beijing_day_and_monday_week_start_are_derived_from_the_absolute_instant()
    {
        var utcSundayEvening = new DateTimeOffset(2026, 12, 20, 16, 30, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 12, 21), StudyTime.StudyDate(utcSundayEvening));
        Assert.Equal(new DateOnly(2026, 12, 21), StudyTime.MondayOf(new DateOnly(2026, 12, 21)));
        Assert.Equal(new DateOnly(2026, 12, 14), StudyTime.MondayOf(new DateOnly(2026, 12, 20)));
        Assert.Equal(new DateOnly(2026, 12, 14), StudyTime.MondayOf(new DateOnly(2026, 12, 14)));
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 16, 0, 0, TimeSpan.Zero),
            StudyTime.StartOfDayUtc(new DateOnly(2026, 12, 21)));
    }

    [Fact]
    public void An_invalid_date_range_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FeedbackStatistics.Build([], new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 20)));
    }
}
