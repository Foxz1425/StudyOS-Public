// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Shared;

namespace StudyLife.Server.Tests.CoreOnly.D5;

public class LegacyPlanLaunchFeedbackAdapterTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 18, 12, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public async Task Existing_plan_launch_records_are_read_without_reclassifying_or_recalculating_them()
    {
        using var factory = new CustomWebApplicationFactory();
        await SeedAsync(factory, async db =>
        {
            var completed = await AddSessionAsync(db, "d5-legacy-complete",
                new DateTime(2026, 12, 18, 10, 0, 0), new DateTime(2026, 12, 18, 10, 50, 0));
            completed.ActualMinutes = 22;
            completed.CompletedAt = new DateTime(2026, 12, 18, 10, 49, 0);
            completed.CorrectCount = 4;
            completed.TotalCount = 6;
            completed.SelfFeedback = AiTeachingFeedback.Shaky;
            completed.SelfNote = "最后一步还不稳";
            completed.Blocker = "步骤不熟";
            completed.AccumulatedSeconds = 420;
            await db.SaveChangesAsync();
        });

        var view = await ReadAsync(factory, 1, "d5-legacy-complete");
        var stats = await StatsAsync(factory, 1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.NotNull(view);
        Assert.Equal(FeedbackState.LegacyRecorded, view!.State);
        Assert.Null(view.Record!.RegistrationKind);
        Assert.Equal(22, view.ConfirmedMinutes);
        Assert.True(view.CountsAsConfirmedRecord);
        Assert.True(view.Record.Completed);
        Assert.Equal(4, view.Record.CorrectCount);
        Assert.Equal(6, view.Record.TotalCount);
        Assert.Equal("shaky", view.Record.SelfFeedback);
        Assert.Equal("最后一步还不稳", view.Record.SelfNote);
        Assert.Equal("math", view.Record.SubjectId);
        Assert.Equal(new DateOnly(2026, 12, 18), StudyTime.StudyDate(view.Record.LessonStartsAt));
        Assert.Equal(22, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(1, stats.StudiedRecordCount);
    }

    [Fact]
    public async Task A_running_legacy_timer_is_reported_as_timed_but_not_counted_as_confirmed_minutes()
    {
        using var factory = new CustomWebApplicationFactory();
        await SeedAsync(factory, async db =>
        {
            var timed = await AddSessionAsync(db, "d5-legacy-timed",
                new DateTime(2026, 12, 18, 11, 0, 0), new DateTime(2026, 12, 18, 11, 50, 0));
            // Existing rows store Beijing wall-clock time without an offset.
            timed.RunStartedAt = new DateTime(2026, 12, 18, 11, 55, 0);
            timed.AccumulatedSeconds = 120;
            await db.SaveChangesAsync();
        });

        var view = await ReadAsync(factory, 1, "d5-legacy-timed", new FixedTimeProvider(Now));
        var stats = await StatsAsync(factory, 1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackState.Timed, view!.State);
        Assert.Null(view.ConfirmedMinutes);
        Assert.False(view.CountsAsConfirmedRecord);
        Assert.True(view.TimerRunning);
        Assert.InRange(view.TimerSeconds, 415, 425);
        Assert.Null(view.Record);
        Assert.Equal(0, stats.ConfirmedMinutes);
        Assert.Equal(0, stats.RecordCount);
    }

    [Fact]
    public async Task A_legacy_task_whose_session_was_removed_keeps_its_record_but_cannot_be_placed_on_a_study_day()
    {
        using var factory = new CustomWebApplicationFactory();
        await SeedAsync(factory, async db =>
        {
            var task = await AddSessionAsync(db, "d5-legacy-withdrawn",
                new DateTime(2026, 12, 18, 14, 0, 0), new DateTime(2026, 12, 18, 14, 50, 0));
            task.ActualMinutes = 30;
            await db.SaveChangesAsync();
            db.Sessions.Remove(await db.Sessions.SingleAsync(s => s.Id == task.SessionId!.Value));
            await db.SaveChangesAsync();
        });

        var view = await ReadAsync(factory, 1, "d5-legacy-withdrawn", new FixedTimeProvider(Now));
        var stats = await StatsAsync(factory, 1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.NotNull(view);
        Assert.True(view!.Lesson.IsWithdrawn);
        Assert.Equal(FeedbackState.LegacyRecorded, view.State);
        Assert.Equal(30, view.ConfirmedMinutes);
        Assert.Equal(0, stats.ConfirmedMinutes);
        Assert.Equal(0, stats.RecordCount);
    }

    [Fact]
    public async Task A_task_from_another_account_is_not_visible()
    {
        using var factory = new CustomWebApplicationFactory();
        await SeedAsync(factory, async db =>
        {
            var other = await AddSessionAsync(db, "d5-legacy-other",
                new DateTime(2026, 12, 18, 16, 0, 0), new DateTime(2026, 12, 18, 16, 50, 0), accountId: 2);
            other.ActualMinutes = 25;
            await db.SaveChangesAsync();
        });

        Assert.Null(await ReadAsync(factory, 1, "d5-legacy-other"));
        var owner = await ReadAsync(factory, 2, "d5-legacy-other");
        Assert.NotNull(owner);
        Assert.Equal(25, owner!.ConfirmedMinutes);
    }

    private static async Task SeedAsync(CustomWebApplicationFactory factory, Func<StudyLifeDb, Task> action) =>
        await factory.WithDbAsync(action);

    private static Task<FeedbackLessonView?> ReadAsync(
        CustomWebApplicationFactory factory, int accountId, string lessonId, TimeProvider? clock = null) =>
        factory.WithDbAsync(db => new PlanLaunchFeedbackAdapter(db, clock).ReadLessonAsync(accountId, lessonId));

    private static Task<FeedbackStats> StatsAsync(
        CustomWebApplicationFactory factory, int accountId, DateOnly from, DateOnly to) =>
        factory.WithDbAsync(db => new PlanLaunchFeedbackAdapter(db).GetStatsAsync(accountId, from, to));

    private static async Task<PlanLaunchTaskEntity> AddSessionAsync(
        StudyLifeDb db, string taskKey, DateTime start, DateTime end, int accountId = 1)
    {
        var session = new StudySessionEntity
        {
            AuthUserId = accountId,
            CourseId = 1,
            CourseName = "数学",
            CourseColor = "#4E79DE",
            StartTime = start,
            EndTime = end,
            Topic = "原课次主题",
            IsCompleted = false,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        var task = new PlanLaunchTaskEntity
        {
            AuthUserId = accountId,
            TaskKey = taskKey,
            SessionId = session.Id,
            SubjectId = "math",
            TaskType = "practice",
            Instructions = "原任务原文",
            UpdatedAt = Now.DateTime,
        };
        db.PlanLaunchTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }
}
