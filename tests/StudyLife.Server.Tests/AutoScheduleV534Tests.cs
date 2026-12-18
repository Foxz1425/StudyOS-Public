// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// V5.3.4 acceptance for the user-enabled automatic rolling schedule. These are real HTTP/DB
/// integration tests (temp SQLite per factory) and drive the same service the 05:00 hosted
/// check uses. No AI provider is configured anywhere: generation must work without one.
/// </summary>
public class AutoScheduleV534Tests
{
    [Fact]
    public async Task Fixed_seven_period_policy_is_kept_and_auto_schedule_fills_350_minutes_per_day()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _) = await SetupPlanAsync(factory);
        var enableResponse = await client.PostAsync("/api/studyplan/auto-schedule/enable", null);
        Assert.True(enableResponse.StatusCode == HttpStatusCode.OK, await enableResponse.Content.ReadAsStringAsync());
        var enabled = (await enableResponse.Content.ReadFromJsonAsync<AutoScheduleStatusDto>())!;
        Assert.True(enabled.Enabled);
        Assert.Equal("filled", enabled.LastStatus);
        Assert.Equal(350, enabled.ExpectedDailyMinutes);
        Assert.Equal(2450, enabled.ExpectedWeeklyMinutes);
        Assert.Equal("10:00", enabled.StartTime);

        using (var settings = JsonDocument.Parse(await client.GetStringAsync("/api/settings")))
        {
            Assert.Equal("10:00", settings.RootElement.GetProperty("planStartTime").GetString());
            Assert.Equal("18:00", settings.RootElement.GetProperty("planEndTime").GetString());
            Assert.Equal(350, settings.RootElement.GetProperty("planNormalDayMinutes").GetInt32());
            Assert.Equal(2450, settings.RootElement.GetProperty("planWeeklyMinutes").GetInt32());
        }

        var today = DateTime.Today;
        var tomorrow = today.AddDays(1);
        var end = today.AddDays(14);
        var sessions = await SessionsAsync(factory, userId, tomorrow, end.AddDays(1));
        for (var date = tomorrow; date <= end; date = date.AddDays(1))
        {
            var tasks = sessions.Where(s => s.StartTime.Date == date).OrderBy(s => s.StartTime).ToList();
            Assert.Equal(7, tasks.Count);
            Assert.Equal(350, tasks.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
            Assert.All(tasks, s =>
            {
                Assert.Equal(50, (int)(s.EndTime - s.StartTime).TotalMinutes);
                Assert.Contains(EffectivePlanPolicy.Current.Periods, p =>
                    s.StartTime == date + p.StartsAt.ToTimeSpan() && s.EndTime == date + p.EndsAt.ToTimeSpan());
            });
            Assert.Equal(6, tasks.Select(s => s.CourseName).Distinct().Count());
            for (var i = 1; i < tasks.Count; i++) Assert.True(tasks[i - 1].EndTime <= tasks[i].StartTime);
        }
        var monday = tomorrow;
        while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(1);
        if (monday.AddDays(6) <= end)
        {
            var week = sessions.Where(s => s.StartTime >= monday && s.StartTime < monday.AddDays(7)).ToList();
            Assert.Equal(2450, week.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
        }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static async Task<(HttpClient Client, int UserId, StudyPlanOverviewDto Overview)> SetupPlanAsync(
        CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var preview = await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>();
        Assert.NotNull(preview);
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview!.SeedHash });
        Assert.True(applied.StatusCode == HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var userId = await factory.WithDbAsync(async db => await db.AuthUsers.AsNoTracking()
            .OrderBy(u => u.Id).Select(u => u.Id).FirstAsync());
        return (client, userId, overview);
    }

    private static async Task EnableDirectStateAsync(CustomWebApplicationFactory factory, int userId)
    {
        var now = DateTime.Now;
        await factory.WithDbAsync(async db =>
        {
            if (await db.PlanAutoScheduleStates.AnyAsync(s => s.AuthUserId == userId)) return;
            db.PlanAutoScheduleStates.Add(new PlanAutoScheduleStateEntity
            {
                AuthUserId = userId,
                Enabled = true,
                FirstEnabledAt = now,
                EnabledAt = now,
                DraftTakeoverAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        });
    }

    private static async Task<AutoScheduleRunResult> RunAsync(
        CustomWebApplicationFactory factory, int userId, DateTime now)
    {
        using var scope = factory.Services.CreateScope();
        using var ambient = CurrentUserAccessor.BeginBackgroundScope(userId);
        var scheduler = scope.ServiceProvider.GetRequiredService<IPlanAutoScheduleService>();
        return await scheduler.RunAsync(userId, now);
    }

    private static async Task<List<StudySessionEntity>> SessionsAsync(
        CustomWebApplicationFactory factory, int userId, DateTime from, DateTime toExclusive) =>
        await factory.WithDbAsync(async db => await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.StartTime >= from && s.StartTime < toExclusive)
            .OrderBy(s => s.StartTime).ThenBy(s => s.Id).ToListAsync());

    private static void AssertNoOverlapAndTotal(
        IReadOnlyList<StudySessionEntity> sessions, DateTime date, int expectedMinutes)
    {
        var ordered = sessions.Where(s => s.StartTime.Date == date).OrderBy(s => s.StartTime).ToList();
        Assert.Equal(expectedMinutes, ordered.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
        for (var i = 1; i < ordered.Count; i++)
            Assert.True(ordered[i - 1].EndTime <= ordered[i].StartTime,
                $"overlap {ordered[i - 1].StartTime:HH:mm}-{ordered[i - 1].EndTime:HH:mm} / {ordered[i].StartTime:HH:mm}");
        Assert.All(ordered, s =>
        {
            var minutes = (int)(s.EndTime - s.StartTime).TotalMinutes;
            Assert.Equal(50, minutes);
            Assert.True(s.EndTime <= date.AddHours(18), $"task ends after 18:00: {s.StartTime:HH:mm}-{s.EndTime:HH:mm}");
        });
    }

    [Fact]
    public async Task Enable_fills_the_14_day_horizon_then_a_second_check_is_an_idempotent_noop()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, overview) = await SetupPlanAsync(factory);

        var enableResponse = await client.PostAsync("/api/studyplan/auto-schedule/enable", null);
        Assert.True(enableResponse.StatusCode == HttpStatusCode.OK, await enableResponse.Content.ReadAsStringAsync());
        var enabled = (await enableResponse.Content.ReadFromJsonAsync<AutoScheduleStatusDto>())!;
        Assert.True(enabled.Enabled);
        Assert.Equal("filled", enabled.LastStatus);
        Assert.Equal(14, enabled.FutureDaysRequired);
        Assert.Equal(enabled.FutureDaysRequired, enabled.FutureDaysCovered);
        Assert.Equal(350, enabled.ExpectedDailyMinutes);
        Assert.Equal(2450, enabled.ExpectedWeeklyMinutes);
        Assert.Equal("10:00", enabled.StartTime);
        var change = Assert.Single(enabled.Changes);
        Assert.Equal("applied", change.Status);
        Assert.True(change.ItemCount > 0);
        Assert.NotNull(change.AppliedAt);

        using (var settings = JsonDocument.Parse(await client.GetStringAsync("/api/settings")))
        {
            Assert.Equal("10:00", settings.RootElement.GetProperty("planStartTime").GetString());
            Assert.Equal(350, settings.RootElement.GetProperty("planNormalDayMinutes").GetInt32());
            Assert.Equal(2450, settings.RootElement.GetProperty("planWeeklyMinutes").GetInt32());
            Assert.Equal("0,1,2,3,4,5,6", settings.RootElement.GetProperty("studyDays").GetString());
        }

        var today = DateTime.Today;
        var tomorrow = today.AddDays(1);
        var end = today.AddDays(14);
        var before = await SessionsAsync(factory, userId, tomorrow, end.AddDays(1));
        for (var date = tomorrow; date <= end; date = date.AddDays(1))
            AssertNoOverlapAndTotal(before, date, 350);
        Assert.Equal(14 * 350, before.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
        Assert.All(before, s => Assert.False(s.IsCompleted));
        Assert.All(before, s => Assert.False(string.IsNullOrWhiteSpace(s.Topic)));
        Assert.Equal(6, before.Where(s => s.StartTime.Date == tomorrow)
            .Select(s => s.CourseName).Distinct().Count());
        Assert.Equal(TimeSpan.FromHours(10), before.Where(s => s.StartTime.Date == tomorrow).Min(s => s.StartTime.TimeOfDay));

        // The first full Monday-Sunday week in the horizon is exactly 3780 minutes.
        var monday = tomorrow;
        while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(1);
        if (monday.AddDays(6) <= end)
        {
            var week = await SessionsAsync(factory, userId, monday, monday.AddDays(7));
            Assert.Equal(2450, week.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
        }

        // Planning never fabricates learning evidence: only planned sessions are created.
        var tasks = await factory.WithDbAsync(async db => await db.PlanLaunchTasks.AsNoTracking()
            .Where(t => t.AuthUserId == userId && t.SessionId != null
                        && db.Sessions.Any(s => s.Id == t.SessionId && s.StartTime >= today && s.StartTime < end.AddDays(1)))
            .ToListAsync());
        Assert.NotEmpty(tasks);
        Assert.All(tasks, t =>
        {
            Assert.Null(t.ActualMinutes);
            Assert.Null(t.CorrectCount);
            Assert.Null(t.RawScore);
            Assert.Null(t.CompletedAt);
            Assert.Equal("", t.SelfFeedback);
        });

        // A second daily check with the horizon already complete creates no task and no change set.
        var second = await client.PostAsync("/api/studyplan/auto-schedule/run", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var afterSecond = (await second.Content.ReadFromJsonAsync<AutoScheduleStatusDto>())!;
        Assert.Equal("up_to_date", afterSecond.LastStatus);
        Assert.Equal(change.Id, afterSecond.LastChangeSetId);
        Assert.Single(afterSecond.Changes);
        var after = await SessionsAsync(factory, userId, tomorrow, end.AddDays(1));
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes),
            after.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
    }

    [Fact]
    public async Task Pause_stops_writes_and_undo_rolls_back_untouched_auto_tasks_then_resume_refills()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _) = await SetupPlanAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/studyplan/auto-schedule/enable", null)).StatusCode);
        var enabled = (await client.GetFromJsonAsync<AutoScheduleStatusDto>("/api/studyplan/auto-schedule"))!;
        var changeId = Assert.Single(enabled.Changes).Id;
        var originalCount = (await SessionsAsync(factory, userId, DateTime.Today, DateTime.Today.AddDays(20))).Count;
        Assert.True(originalCount > 0);

        var pause = await client.PostAsync("/api/studyplan/auto-schedule/pause", null);
        Assert.True(pause.StatusCode == HttpStatusCode.OK, await pause.Content.ReadAsStringAsync());
        var paused = (await pause.Content.ReadFromJsonAsync<AutoScheduleStatusDto>())!;
        Assert.False(paused.Enabled);
        Assert.Equal("paused", paused.LastStatus);
        Assert.Null(paused.NextCheckAt);

        var pausedRun = await RunAsync(factory, userId, DateTime.Today.AddDays(25).AddHours(6));
        Assert.Equal("paused", pausedRun.Status);
        Assert.True(pausedRun.Skipped);
        Assert.Equal(originalCount, (await SessionsAsync(factory, userId, DateTime.Today, DateTime.Today.AddDays(30))).Count);

        var undoResponse = await client.PostAsync($"/api/studyplan/auto-schedule/changes/{changeId}/undo", null);
        Assert.True(undoResponse.StatusCode == HttpStatusCode.OK, await undoResponse.Content.ReadAsStringAsync());
        var undo = (await undoResponse.Content.ReadFromJsonAsync<AutoScheduleUndoResultDto>())!;
        Assert.True(undo.Rollback.RemovedCount > 0);
        Assert.False(undo.Status.Enabled);
        Assert.Empty(await SessionsAsync(factory, userId, DateTime.Today, DateTime.Today.AddDays(30)));
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal("rolled_back", (await db.AiChangeSets.SingleAsync(c => c.Id == changeId)).Status);
        });

        // Re-enable: mode state persisted, new fill works again; the old batch cannot be applied twice.
        var reenable = await client.PostAsync("/api/studyplan/auto-schedule/enable", null);
        Assert.Equal(HttpStatusCode.OK, reenable.StatusCode);
        var again = (await reenable.Content.ReadFromJsonAsync<AutoScheduleStatusDto>())!;
        Assert.True(again.Enabled);
        Assert.Equal("filled", again.LastStatus);
        Assert.True((await SessionsAsync(factory, userId, DateTime.Today, DateTime.Today.AddDays(20))).Count > 0);
        Assert.NotEqual(changeId, again.LastChangeSetId);
    }

    [Fact]
    public async Task Existing_completed_started_and_manual_tasks_are_never_modified_or_removed()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, overview) = await SetupPlanAsync(factory);
        var math = overview.Subjects.Single(s => s.Name == "数学");
        var english = overview.Subjects.Single(s => s.Name == "英语");
        var physics = overview.Subjects.Single(s => s.Name == "物理");
        var tomorrow = DateTime.Today.AddDays(1);
        var protectedIds = await factory.WithDbAsync(async db =>
        {
            var manual = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = math.CourseId, CourseName = math.Name, CourseColor = math.Color,
                StartTime = tomorrow.AddHours(10), EndTime = tomorrow.AddHours(10).AddMinutes(50),
                Topic = "手工锁定：数学补漏", IsCompleted = false, TimerModeId = 0,
            };
            var completed = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = english.CourseId, CourseName = english.Name, CourseColor = english.Color,
                StartTime = tomorrow.AddHours(14), EndTime = tomorrow.AddHours(14).AddMinutes(50),
                Topic = "已完成英语", IsCompleted = true, TimerModeId = 0,
            };
            var started = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = physics.CourseId, CourseName = physics.Name, CourseColor = physics.Color,
                StartTime = tomorrow.AddHours(16).AddMinutes(10), EndTime = tomorrow.AddHours(17),
                Topic = "已开始计时物理", IsCompleted = false, TimerModeId = 0,
            };
            db.Sessions.AddRange(manual, completed, started);
            await db.SaveChangesAsync();
            db.PlanLaunchTasks.AddRange(
                new PlanLaunchTaskEntity
                {
                    AuthUserId = userId, TaskKey = "v4-launch-protect-completed", SessionId = completed.Id,
                    SubjectId = "english", CourseId = english.CourseId, TaskType = "practice",
                    Instructions = "真实完成", CompletionEvidence = "已完成", ActualMinutes = 60,
                    CompletedAt = tomorrow.AddHours(14).AddMinutes(50), SelfFeedback = "mastered",
                    UpdatedAt = DateTime.Now,
                },
                new PlanLaunchTaskEntity
                {
                    AuthUserId = userId, TaskKey = "v4-launch-protect-started", SessionId = started.Id,
                    SubjectId = "physics", CourseId = physics.CourseId, TaskType = "practice",
                    Instructions = "已经开始", CompletionEvidence = "", AccumulatedSeconds = 30,
                    UpdatedAt = DateTime.Now,
                });
            await db.SaveChangesAsync();
            return new[] { manual.Id, completed.Id, started.Id };
        });

        var enable = await client.PostAsync("/api/studyplan/auto-schedule/enable", null);
        Assert.True(enable.StatusCode == HttpStatusCode.OK, await enable.Content.ReadAsStringAsync());
        var day = await SessionsAsync(factory, userId, tomorrow, tomorrow.AddDays(1));
        AssertNoOverlapAndTotal(day, tomorrow, 350);
        var today = DateTime.Today;
        Assert.Equal(3, day.Count(s => protectedIds.Contains(s.Id)));
        var manualAfter = day.Single(s => s.Id == protectedIds[0]);
        Assert.Equal("手工锁定：数学补漏", manualAfter.Topic);
        Assert.Equal(tomorrow.AddHours(10), manualAfter.StartTime);
        Assert.Equal(tomorrow.AddHours(10).AddMinutes(50), manualAfter.EndTime);
        Assert.False(manualAfter.IsCompleted);
        var completedAfter = day.Single(s => s.Id == protectedIds[1]);
        Assert.True(completedAfter.IsCompleted);
        Assert.Equal("已完成英语", completedAfter.Topic);
        var startedAfter = day.Single(s => s.Id == protectedIds[2]);
        Assert.Equal(tomorrow.AddHours(16).AddMinutes(10), startedAfter.StartTime);
        Assert.Equal("已开始计时物理", startedAfter.Topic);

        await factory.WithDbAsync(async db =>
        {
            var completedTask = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.TaskKey == "v4-launch-protect-completed");
            Assert.Equal(60, completedTask.ActualMinutes);
            Assert.Equal("mastered", completedTask.SelfFeedback);
            Assert.NotNull(completedTask.CompletedAt);
            var startedTask = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.TaskKey == "v4-launch-protect-started");
            Assert.Equal(30, startedTask.AccumulatedSeconds);
            Assert.Null(startedTask.CompletedAt);
        });
        Assert.Contains(day, s => !protectedIds.Contains(s.Id));
        Assert.Contains(day, s => protectedIds.Contains(s.Id));
    }

    [Fact]
    public async Task Horizon_crosses_month_week_and_phase_boundaries_and_stops_before_the_exam()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, overview) = await SetupPlanAsync(factory);
        await EnableDirectStateAsync(factory, userId);

        // Monday 28 Dec 2026: the 15-date window spans Dec -> Jan and two natural weeks.
        var run1 = await RunAsync(factory, userId, new DateTime(2026, 12, 28, 6, 0, 0));
        Assert.True(run1.Status == "filled", run1.Message);
        var dec28 = new DateTime(2026, 12, 28);
        var jan11 = new DateTime(2027, 1, 11);
        var first = await SessionsAsync(factory, userId, dec28, jan11.AddDays(1));
        for (var d = dec28; d <= jan11; d = d.AddDays(1))
            AssertNoOverlapAndTotal(first, d, 350);
        Assert.Equal(2450, first.Where(s => s.StartTime >= new DateTime(2026, 12, 28) && s.StartTime < new DateTime(2027, 1, 4))
            .Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
        Assert.Equal(2450, first.Where(s => s.StartTime >= new DateTime(2027, 1, 4) && s.StartTime < new DateTime(2027, 1, 11))
            .Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
        // Demo rolling topics cover the last week of 2026, then the imported W05/W06 goals from
        // 1 Jan. (They are spread across the week's blocks instead of being repeated every day.)
        var decWeekMath = first.Where(s => s.CourseName == "数学"
            && s.StartTime.Date >= new DateTime(2026, 12, 28) && s.StartTime.Date <= new DateTime(2026, 12, 31)).ToList();
        Assert.Contains(decWeekMath, s => (s.Topic ?? "").Length > 0
            && (s.Topic ?? "").Contains("立体几何初步", StringComparison.Ordinal));
        var janWeekMath = first.Where(s => s.CourseName == "数学"
            && s.StartTime.Date >= new DateTime(2027, 1, 4) && s.StartTime.Date <= new DateTime(2027, 1, 10)).ToList();
        Assert.Contains(janWeekMath, s => (s.Topic ?? "").Contains("三角函数", StringComparison.Ordinal));
        Assert.All(first, s => Assert.False(string.IsNullOrWhiteSpace(s.Topic)));

        // 25 Feb -> 11 Mar crosses the demo plan's phase II 一轮覆盖 (ends 1 Mar) into
        // phase III 专题强化 (starts 2 Mar).
        var run2 = await RunAsync(factory, userId, new DateTime(2027, 2, 25, 6, 0, 0));
        Assert.True(run2.Status == "filled", run2.Message);
        var transition = await SessionsAsync(factory, userId, new DateTime(2027, 2, 25), new DateTime(2027, 3, 12));
        for (var d = new DateTime(2027, 2, 25); d <= new DateTime(2027, 3, 11); d = d.AddDays(1))
            AssertNoOverlapAndTotal(transition, d, 350);
        Assert.Contains(transition.Where(s => s.StartTime.Date == new DateTime(2027, 2, 28)),
            s => (s.Notes ?? "").Contains("II 一轮覆盖", StringComparison.Ordinal));
        Assert.Contains(transition.Where(s => s.StartTime.Date == new DateTime(2027, 3, 2)),
            s => (s.Notes ?? "").Contains("III 专题强化", StringComparison.Ordinal));

        // 1 June 2027: horizon is capped at the day before the (provisional) 7 June exam date.
        var run3 = await RunAsync(factory, userId, new DateTime(2027, 6, 1, 6, 0, 0));
        Assert.True(run3.Status == "filled", run3.Message);
        var last = await SessionsAsync(factory, userId, new DateTime(2027, 6, 1), new DateTime(2027, 6, 10));
        var dates = last.Select(s => s.StartTime.Date).Distinct().OrderBy(d => d).ToList();
        Assert.Equal(Enumerable.Range(1, 6).Select(d => new DateTime(2027, 6, d)).ToList(), dates);
        foreach (var d in dates) AssertNoOverlapAndTotal(last, d, 350);
        Assert.Equal(6 * 350, last.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
        Assert.DoesNotContain(last, s => s.StartTime.Date >= new DateTime(2027, 6, 7));
    }

    [Fact]
    public async Task Low_independent_accuracy_and_ai_teacher_summary_move_weak_topics_ahead_while_mastered_topic_yields()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, overview) = await SetupPlanAsync(factory);
        await EnableDirectStateAsync(factory, userId);
        var math = overview.Subjects.Single(s => s.Name == "数学");
        var dayBefore = new DateTime(2027, 3, 1);
        await factory.WithDbAsync(async db =>
        {
            var weak = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = math.CourseId, CourseName = math.Name, CourseColor = math.Color,
                StartTime = dayBefore.AddHours(8), EndTime = dayBefore.AddHours(9), Topic = "导数", IsCompleted = true, TimerModeId = 0,
            };
            var strong = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = math.CourseId, CourseName = math.Name, CourseColor = math.Color,
                StartTime = dayBefore.AddHours(9).AddMinutes(10), EndTime = dayBefore.AddHours(10).AddMinutes(10),
                Topic = "数列", IsCompleted = true, TimerModeId = 0,
            };
            db.Sessions.AddRange(weak, strong);
            await db.SaveChangesAsync();
            db.PlanLaunchTasks.AddRange(
                new PlanLaunchTaskEntity
                {
                    AuthUserId = userId, TaskKey = "ai-adapt-weak", SessionId = weak.Id, SubjectId = "math",
                    CourseId = weak.CourseId, TaskType = "practice", Instructions = "导数检测", CompletionEvidence = "记录对错",
                    ActualMinutes = 60, CorrectCount = 1, TotalCount = 10, SelfFeedback = "not_understood",
                    CompletedAt = dayBefore.AddHours(9), UpdatedAt = DateTime.Now,
                },
                new PlanLaunchTaskEntity
                {
                    AuthUserId = userId, TaskKey = "ai-adapt-strong", SessionId = strong.Id, SubjectId = "math",
                    CourseId = strong.CourseId, TaskType = "practice", Instructions = "数列检测", CompletionEvidence = "记录对错",
                    ActualMinutes = 60, CorrectCount = 9, TotalCount = 10, SelfFeedback = "mastered",
                    CompletedAt = dayBefore.AddHours(10).AddMinutes(10), UpdatedAt = DateTime.Now,
                });
            db.AiTeachingSummaries.Add(new AiTeachingSummaryEntity
            {
                AuthUserId = userId, AiCoachSessionId = 0, IdempotencyKey = "v534-physics-summary",
                RoleId = "physics", SubjectId = "physics", Topic = "静电场", StudentFeedback = "shaky",
                AiWeakPointsJson = "[\"静电场\"]", AiRecommendationsJson = "[]", Source = "fallback",
                CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
        });

        var run = await RunAsync(factory, userId, new DateTime(2027, 3, 2, 6, 0, 0));
        Assert.True(run.Status == "filled", run.Message);
        var mathDay = (await SessionsAsync(factory, userId, new DateTime(2027, 3, 2), new DateTime(2027, 3, 3)))
            .Where(s => s.CourseName == "数学").ToList();
        Assert.NotEmpty(mathDay);
        Assert.Contains(mathDay, s => (s.Topic ?? "").Contains("导数", StringComparison.Ordinal));
        Assert.DoesNotContain(mathDay, s => (s.Topic ?? "").Contains("数列", StringComparison.Ordinal));
        var physicsDay = (await SessionsAsync(factory, userId, new DateTime(2027, 3, 2), new DateTime(2027, 3, 3)))
            .Where(s => s.CourseName == "物理").ToList();
        Assert.Contains(physicsDay, s => (s.Topic ?? "").Contains("静电场", StringComparison.Ordinal));

        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(0, await db.MasteryRecords.CountAsync(m => m.AuthUserId == userId));
            var autoTasks = await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.TaskKey.StartsWith("ai-") && t.TaskKey != "ai-adapt-weak" && t.TaskKey != "ai-adapt-strong")
                .ToListAsync();
            Assert.NotEmpty(autoTasks);
            Assert.All(autoTasks, t =>
            {
                Assert.Null(t.ActualMinutes);
                Assert.Null(t.CorrectCount);
                Assert.Null(t.CompletedAt);
            });
        });
    }

    [Fact]
    public async Task A_missed_task_replaces_a_weaker_future_slot_only_on_the_next_day_and_within_90_minutes()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, overview) = await SetupPlanAsync(factory);
        await EnableDirectStateAsync(factory, userId);
        var first = await RunAsync(factory, userId, new DateTime(2027, 3, 10, 6, 0, 0));
        Assert.True(first.Status == "filled", first.Message);
        var missedDay = new DateTime(2027, 3, 12);
        var math = overview.Subjects.Single(s => s.Name == "数学");
        await factory.WithDbAsync(async db =>
        {
            var sessions = new[]
            {
                ("math", "导数", math), ("physics", "静电场", overview.Subjects.Single(s => s.Name == "物理")),
                ("chem", "氧化还原", overview.Subjects.Single(s => s.Name == "化学")),
                ("english", "虚拟语气", overview.Subjects.Single(s => s.Name == "英语")),
            };
            var index = 0;
            foreach (var (subjectId, topic, subject) in sessions)
            {
                var start = missedDay.AddHours(8 + index * 2);
                var missed = new StudySessionEntity
                {
                    AuthUserId = userId, CourseId = subject.CourseId, CourseName = subject.Name, CourseColor = subject.Color,
                    StartTime = start, EndTime = start.AddMinutes(90), Topic = topic, IsCompleted = false, TimerModeId = 0,
                };
                db.Sessions.Add(missed);
                await db.SaveChangesAsync();
                db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
                {
                    AuthUserId = userId, TaskKey = $"ai-missed-{index}", SessionId = missed.Id, SubjectId = subjectId,
                    CourseId = subject.CourseId, TaskType = "practice", Instructions = "未完成", CompletionEvidence = "记录结果",
                    UpdatedAt = DateTime.Now,
                });
                await db.SaveChangesAsync();
                index++;
            }
        });

        var second = await RunAsync(factory, userId, new DateTime(2027, 3, 13, 6, 0, 0));
        Assert.True(second.Status == "filled", second.Message);
        var payload = await factory.WithDbAsync(async db =>
        {
            var change = await db.AiChangeSets.AsNoTracking()
                .Where(c => c.AuthUserId == userId && c.Model == PlanAutoScheduleService.AutoModel)
                .OrderByDescending(c => c.Id).FirstAsync();
            return change.PayloadJson;
        });
        using var doc = JsonDocument.Parse(payload);
        var replaced = doc.RootElement.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("action").GetString() == "replace").ToList();
        Assert.NotEmpty(replaced);
        var overdueReplaced = replaced
            .Where(i => i.GetProperty("reason").GetString()!.Contains("未完成任务", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(overdueReplaced);
        Assert.All(overdueReplaced, i =>
        {
            var start = DateTime.Parse(i.GetProperty("start").GetString()!);
            Assert.Equal(new DateTime(2027, 3, 14), start.Date);
        });
        // A long missed topic may be split across two consecutive 50-minute periods (real break
        // between them); carry stays bounded at two periods, never an unbounded debt.
        Assert.InRange(overdueReplaced.Sum(i => i.GetProperty("minutes").GetInt32()), 1, 100);

        var nextDay = await SessionsAsync(factory, userId, new DateTime(2027, 3, 14), new DateTime(2027, 3, 15));
        AssertNoOverlapAndTotal(nextDay, new DateTime(2027, 3, 14), 350);
        // Re-adding the missed four 90-minute tasks does not push the day over 540 minutes.
        Assert.Equal(350, nextDay.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
    }

    [Fact]
    public void Daily_background_check_is_scheduled_for_the_next_local_0500()
    {
        Assert.Equal(new DateTime(2026, 12, 17, 5, 0, 0),
            PlanAutoScheduleService.NextDailyCheck(new DateTime(2026, 12, 17, 4, 59, 0)));
        Assert.Equal(new DateTime(2026, 12, 18, 5, 0, 0),
            PlanAutoScheduleService.NextDailyCheck(new DateTime(2026, 12, 17, 5, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 18, 5, 0, 0),
            PlanAutoScheduleService.NextDailyCheck(new DateTime(2026, 12, 17, 22, 30, 0)));
    }

    [Fact]
    public async Task D5_feedback_on_a_real_past_lesson_is_read_by_the_automatic_scheduler()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _) = await SetupPlanAsync(factory);
        var enable = await client.PostAsync("/api/studyplan/auto-schedule/enable", null);
        Assert.True(enable.StatusCode == HttpStatusCode.OK, await enable.Content.ReadAsStringAsync());

        var today = DateTime.Today;
        var tomorrow = today.AddDays(1);
        var future = await SessionsAsync(factory, userId, tomorrow, today.AddDays(15));
        var removed = future.OrderBy(s => s.StartTime).First();
        Assert.Equal(tomorrow, removed.StartTime.Date);
        var removedTopic = removed.Topic ?? "";
        Assert.False(string.IsNullOrWhiteSpace(removedTopic));
        string subjectId = "math";
        DateTime UtcWall(DateTime localWall) =>
            new DateTimeOffset(DateTime.SpecifyKind(localWall, DateTimeKind.Unspecified), TimeSpan.FromHours(8))
                .UtcDateTime;

        await factory.WithDbAsync(async db =>
        {
            var session = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == removed.Id);
            var task = await db.PlanLaunchTasks.IgnoreQueryFilters()
                .FirstOrDefaultAsync(t => t.SessionId == removed.Id);
            subjectId = task?.SubjectId ?? "math";
            db.Sessions.Remove(session);
            if (task is not null) db.PlanLaunchTasks.Remove(task);

            // A real past lesson on the same subject/topic, with a D5 explicit record: 1/10 and
            // not_understood are strong scheduling evidence that must reach the auto planner.
            var pastStart = today.AddDays(-1).AddHours(10);
            var past = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = removed.CourseId, CourseName = removed.CourseName,
                CourseColor = removed.CourseColor, StartTime = pastStart, EndTime = pastStart.AddMinutes(50),
                Topic = removedTopic, TimerModeId = 0,
            };
            db.Sessions.Add(past);
            await db.SaveChangesAsync();
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = userId, TaskKey = "d7-past-feedback", SessionId = past.Id, SubjectId = subjectId,
                CourseId = removed.CourseId, TaskType = "practice", Instructions = "过去真实课次",
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
            db.CoreOnlyFeedbackRecords.Add(new CoreOnlyFeedbackRecordEntity
            {
                AuthUserId = userId, LessonId = "s:" + past.Id, PlanVersion = "d7-test",
                LessonStartsAtUtc = UtcWall(past.StartTime), LessonEndsAtUtc = UtcWall(past.EndTime),
                SubjectId = subjectId, Topic = removedTopic,
                RegistrationKind = (int)FeedbackRegistrationKind.Partial, ActualMinutes = 20,
                CorrectCount = 1, TotalCount = 10, SelfFeedback = "not_understood", Blocker = "D7卡点",
                Revision = 1, ConfirmedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });

        var run = await RunAsync(factory, userId, DateTime.Now);
        Assert.True(run.Status == "filled", run.Status + ": " + run.Message);
        var payload = await factory.WithDbAsync(async db => await db.AiChangeSets.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule"
                        && c.Model == PlanAutoScheduleService.AutoModel)
            .OrderByDescending(c => c.Id).Select(c => c.PayloadJson).FirstAsync());
        // The generated item reason names the D5 evidence (independent 1/10 + blocker), proving
        // the new record reached planning rather than only being stored.
        Assert.Contains("最近独立练习 1/10", payload);
        Assert.Contains("D7卡点", payload);
        Assert.Contains(subjectId, payload);
    }

    [Fact]
    public async Task A_future_auto_task_with_only_a_D5_record_is_never_a_replacement_target()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _) = await SetupPlanAsync(factory);
        var enable = await client.PostAsync("/api/studyplan/auto-schedule/enable", null);
        Assert.True(enable.StatusCode == HttpStatusCode.OK, await enable.Content.ReadAsStringAsync());

        var today = DateTime.Today;
        var future = await SessionsAsync(factory, userId, today.AddDays(1), today.AddDays(15));
        var target = future.OrderBy(s => s.StartTime).First();
        var targetTopic = target.Topic ?? "";
        var other = future.Where(s => s.CourseId == target.CourseId && s.Id != target.Id
                                      && !string.IsNullOrWhiteSpace(s.Topic)
                                      && !string.Equals(s.Topic, targetTopic, StringComparison.Ordinal))
            .OrderBy(s => s.StartTime).First();
        var otherTopic = other.Topic!;
        DateTime UtcWall(DateTime localWall) =>
            new DateTimeOffset(DateTime.SpecifyKind(localWall, DateTimeKind.Unspecified), TimeSpan.FromHours(8))
                .UtcDateTime;

        await factory.WithDbAsync(async db =>
        {
            var targetTask = await db.PlanLaunchTasks.IgnoreQueryFilters()
                .FirstOrDefaultAsync(t => t.SessionId == target.Id);
            var subjectId = targetTask?.SubjectId ?? "math";

            // The target has ONLY a D5 record (no legacy ActualMinutes/CompletedAt/timer flags).
            db.CoreOnlyFeedbackRecords.Add(new CoreOnlyFeedbackRecordEntity
            {
                AuthUserId = userId, LessonId = "s:" + target.Id, PlanVersion = "d7-test",
                LessonStartsAtUtc = UtcWall(target.StartTime), LessonEndsAtUtc = UtcWall(target.EndTime),
                SubjectId = subjectId, Topic = targetTopic,
                RegistrationKind = (int)FeedbackRegistrationKind.Partial, ActualMinutes = 10,
                SelfFeedback = "shaky", Revision = 1,
                ConfirmedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            });

            // Two past lessons with explicit D5 feedback: the target's topic scores badly and a
            // different candidate of the same subject scores very well. Without the D5 protection
            // the replacement pass would have every incentive to replace the target.
            var pastStart = today.AddDays(-1).AddHours(10);
            var pastWeak = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = target.CourseId, CourseName = target.CourseName,
                CourseColor = target.CourseColor, StartTime = pastStart, EndTime = pastStart.AddMinutes(50),
                Topic = targetTopic, TimerModeId = 0,
            };
            var pastStrong = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = target.CourseId, CourseName = target.CourseName,
                CourseColor = target.CourseColor, StartTime = pastStart.AddHours(2),
                EndTime = pastStart.AddHours(2).AddMinutes(50), Topic = otherTopic, TimerModeId = 0,
            };
            db.Sessions.AddRange(pastWeak, pastStrong);
            await db.SaveChangesAsync();
            db.PlanLaunchTasks.AddRange(
                new PlanLaunchTaskEntity
                {
                    AuthUserId = userId, TaskKey = "d7-past-weak", SessionId = pastWeak.Id, SubjectId = subjectId,
                    CourseId = target.CourseId, TaskType = "practice", Instructions = "过去薄弱课",
                    UpdatedAt = DateTime.Now,
                },
                new PlanLaunchTaskEntity
                {
                    AuthUserId = userId, TaskKey = "d7-past-strong", SessionId = pastStrong.Id, SubjectId = subjectId,
                    CourseId = target.CourseId, TaskType = "practice", Instructions = "过去已掌握课",
                    UpdatedAt = DateTime.Now,
                });
            await db.SaveChangesAsync();
            db.CoreOnlyFeedbackRecords.AddRange(
                new CoreOnlyFeedbackRecordEntity
                {
                    AuthUserId = userId, LessonId = "s:" + pastWeak.Id, PlanVersion = "d7-test",
                    LessonStartsAtUtc = UtcWall(pastWeak.StartTime), LessonEndsAtUtc = UtcWall(pastWeak.EndTime),
                    SubjectId = subjectId, Topic = targetTopic,
                    RegistrationKind = (int)FeedbackRegistrationKind.Partial, ActualMinutes = 10,
                    CorrectCount = 1, TotalCount = 10, SelfFeedback = "not_understood",
                    Blocker = "D7弱点", Revision = 1,
                    ConfirmedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
                },
                new CoreOnlyFeedbackRecordEntity
                {
                    AuthUserId = userId, LessonId = "s:" + pastStrong.Id, PlanVersion = "d7-test",
                    LessonStartsAtUtc = UtcWall(pastStrong.StartTime), LessonEndsAtUtc = UtcWall(pastStrong.EndTime),
                    SubjectId = subjectId, Topic = otherTopic,
                    RegistrationKind = (int)FeedbackRegistrationKind.Partial, ActualMinutes = 40,
                    CorrectCount = 10, TotalCount = 10, SelfFeedback = "mastered",
                    Revision = 1, ConfirmedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
                });
            await db.SaveChangesAsync();
        });

        var run = await RunAsync(factory, userId, DateTime.Now);
        Assert.True(run.Status is "filled" or "up_to_date", run.Status + ": " + run.Message);
        var payload = await factory.WithDbAsync(async db => await db.AiChangeSets.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule"
                        && c.Model == PlanAutoScheduleService.AutoModel)
            .OrderByDescending(c => c.Id).Select(c => c.PayloadJson).FirstAsync());
        using var doc = JsonDocument.Parse(payload);
        var replacedTargetIds = doc.RootElement.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("action").GetString() == "replace")
            .Select(i => i.TryGetProperty("targetSessionId", out var id) && id.ValueKind == JsonValueKind.Number
                ? id.GetInt32() : 0)
            .ToList();
        Assert.DoesNotContain(target.Id, replacedTargetIds);
        var stillThere = await factory.WithDbAsync(async db => await db.Sessions.AsNoTracking()
            .SingleAsync(s => s.Id == target.Id));
        Assert.Equal(targetTopic, stillThere.Topic);
        Assert.Equal(target.StartTime, stillThere.StartTime);
        Assert.Equal(target.EndTime, stillThere.EndTime);
        // The D5 record was not rewritten/deleted by planning.
        await factory.WithDbAsync(async db =>
        {
            var record = await db.CoreOnlyFeedbackRecords.IgnoreQueryFilters()
                .SingleAsync(r => r.LessonId == "s:" + target.Id);
            Assert.Equal(10, record.ActualMinutes);
            Assert.Equal((int)FeedbackRegistrationKind.Partial, record.RegistrationKind);
        });
    }
}
