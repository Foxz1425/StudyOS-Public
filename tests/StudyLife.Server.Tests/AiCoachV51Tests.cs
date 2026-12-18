// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// V5.1: the effective plan is the V5 document, not the V1 leftovers. These tests pin the policy
/// numbers and the two facts the audit found to be wrong: the coach read the old 08:00–21:00
/// window / 480-minute day, and applied AI tasks never became V5 launch tasks, so they were
/// invisible on /today and carried no resource ids.
/// </summary>
public class EffectivePlanPolicyTests
{
    [Fact]
    public void The_effective_plan_is_the_V5_document()
    {
        var policy = EffectivePlanPolicy.Current;

        Assert.Equal("5.0.0-demo", policy.Version);
        Assert.Equal(new TimeOnly(10, 0), policy.StartAnchor);
        Assert.Equal(new TimeOnly(18, 0), policy.LatestEnd);
        Assert.Equal(350, policy.NormalDayMinutes);
        Assert.Equal(2450, policy.WeeklyMinutes);
        Assert.Equal(118, policy.CatalogMappings);
        Assert.Equal(44, policy.KnownAssetKeys.Count);
        Assert.True(policy.IsKnownAsset("m-geo1"));
        Assert.False(policy.IsKnownAsset("not-a-plan-asset"));
    }

    [Fact]
    public void The_v5_teachers_win_over_the_v1_selection()
    {
        var policy = EffectivePlanPolicy.Current;

        // The demonstration plan uses neutral teacher placeholders for every subject.
        Assert.Equal("示例主讲", policy.Subject("physics")!.Teacher);
        Assert.Equal("示例主讲", policy.Subject("chem")!.Teacher);
        // V4's chemistry/biology ids are the same subjects as V5's chem/bio, not new ones.
        Assert.Equal("chem", EffectivePlanPolicy.LegacySubjectAliases["chemistry"]);
        Assert.Equal("示例主讲", policy.Subject("chemistry")!.Teacher);
        Assert.Equal("生物", EffectivePlanPolicy.CourseNameFor("biology"));
    }

    [Fact]
    public void The_day_budgets_follow_the_v5_policy_and_there_is_no_fixed_rest_day()
    {
        var policy = EffectivePlanPolicy.Current;

        // 2026-12-04: the student cancelled the fixed weekend rest. Sunday is a normal day; a rest
        // day only exists when that day's mode is explicitly set to "rest".
        Assert.False(policy.HasFixedRestDay);
        Assert.False(policy.IsRestDate(new DateTime(2026, 12, 6)));
        Assert.False(policy.IsRestDate(new DateTime(2026, 12, 5)));

        Assert.Equal(350, policy.BudgetForDate(new DateTime(2026, 12, 6), null));
        Assert.Equal(350, policy.BudgetForDate(new DateTime(2026, 12, 5), null));
        Assert.Equal(0, policy.BudgetForDate(new DateTime(2026, 12, 6), "rest"));
        Assert.Equal(150, policy.BudgetForDate(new DateTime(2026, 12, 5), "reduced"));
        Assert.Equal(50, policy.BudgetForDate(new DateTime(2026, 12, 5), "minimum"));
        Assert.Equal(0, policy.BudgetForDate(new DateTime(2026, 12, 5), "rest"));
        Assert.Equal(350, policy.BudgetForDate(new DateTime(2026, 12, 5), "shift"));
    }

    [Fact]
    public void The_rolling_december_targets_supersede_the_v1_week_goals()
    {
        var policy = EffectivePlanPolicy.Current;

        Assert.Equal("立体几何选填与证明", policy.RollingTopicFor(new DateTime(2026, 12, 5), "math"));
        // Second week of December (the week after the launch week) - the case the audit called out.
        Assert.Equal("三角函数图像与性质", policy.RollingTopicFor(new DateTime(2026, 12, 11), "math"));
        Assert.Equal("牛顿运动定律", policy.RollingTopicFor(new DateTime(2026, 12, 15), "physics"));
        Assert.Null(policy.RollingTopicFor(new DateTime(2027, 2, 1), "math"));
    }
}

/// <summary>The V5.1 AI coach: V5 context, real execution records, V5 validation and the dual
/// write (Session + launch task + resource links) with a rollback that protects real records.</summary>
public class AiCoachV51Tests
{
    private const string DisplayName = "V51 coach user";

    private static async Task<(HttpClient Client, int UserId, int ProfileId, Dictionary<string, int> CourseIds)>
        SetupPlanAsync(CustomWebApplicationFactory factory, string displayName = DisplayName)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, displayName, new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);

        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);

        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var userId = await factory.WithDbAsync(async db =>
            (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.DisplayName == displayName)).Id);
        var courseIds = overview.Subjects.ToDictionary(s => s.Name, s => s.CourseId, StringComparer.Ordinal);
        return (client, userId, overview.PlanProfileId, courseIds);
    }

    private static async Task ConfigureProviderAsync(HttpClient client, FakeOpenAiProvider provider)
    {
        var response = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = provider.BaseUrl,
            Model = "mock",
            ApiKey = "sk-test-mock-key",
            TimeoutSeconds = 15,
            Enabled = true,
            ConsentGiven = true,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>A study date a week out: no V5 launch task sits there and no Sunday is picked.</summary>
    private static DateTime FreeStudyDate()
    {
        var day = DateTime.Today.AddDays(7);
        while (day.DayOfWeek == DayOfWeek.Sunday) day = day.AddDays(1);
        return day.Date;
    }

    private static string ScheduleReply(DateTime date, params (string Course, string Topic, string Start, int Minutes)[] items)
    {
        var sessions = items.Select(i => new
        {
            course = i.Course,
            topic = i.Topic,
            date = date.ToString("yyyy-MM-dd"),
            start = i.Start,
            minutes = i.Minutes,
            taskType = "independent_practice",
            instructions = "先独立做 5 道未见题，再订正错因。",
            acceptance = "独立完成并订正",
            resources = Array.Empty<object>(),
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            reply = "这样安排。",
            summary = "V5.1 安排",
            sessions,
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });
    }

    private static string Prompt(FakeOpenAiProvider provider)
    {
        var body = Assert.Single(provider.Requests);
        using var requestJson = JsonDocument.Parse(body);
        return requestJson.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
    }

    // ── Q1/Q2: the coach reads the V5 plan ─────────────────────────────────

    [Fact]
    public async Task The_coach_context_is_the_v5_plan_not_the_v1_timetable()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider("今天按 V5 计划走。");
        await ConfigureProviderAsync(client, provider);

        var response = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto { Message = "今天学什么" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var prompt = Prompt(provider);

        // V5 numbers and teachers, not the V1 leftovers.
        Assert.Contains("\"window\":\"10:00-18:00\"", prompt, StringComparison.Ordinal);
        Assert.Contains("\"periodMinutes\":50", prompt, StringComparison.Ordinal);
        Assert.Contains("\"normalDayMinutes\":350", prompt, StringComparison.Ordinal);
        Assert.Contains("\"weeklyMinutes\":2450", prompt, StringComparison.Ordinal);
        Assert.Contains("示例主讲", prompt, StringComparison.Ordinal);
        Assert.Contains("立体几何", prompt, StringComparison.Ordinal);
        // The old window the coach used to send came straight from Settings (08:00–21:00).
        Assert.DoesNotContain("08:00-21:00", prompt, StringComparison.Ordinal);
        // No assessment evidence yet: the coach must say "unevaluated" rather than invent mastery.
        Assert.Contains("\"masteryUnknown\":true", prompt, StringComparison.Ordinal);
        // The secret never travels in the prompt.
        Assert.DoesNotContain("sk-test-mock-key", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_coach_reads_real_v5_execution_records()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, courseIds) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider("数学先补漏。");
        await ConfigureProviderAsync(client, provider);

        // The exact case of acceptance A: 2 of 8 independent questions right and the video only
        // half watched - the coach used to see only "session not completed" and nothing else.
        var yesterday = DateTime.Today.AddDays(-1).AddHours(15);
        await factory.WithDbAsync(async db =>
        {
            var session = new StudySessionEntity
            {
                AuthUserId = userId,
                CourseId = courseIds["数学"],
                CourseName = "数学",
                CourseColor = "#4E79DE",
                StartTime = yesterday,
                EndTime = yesterday.AddMinutes(90),
                Topic = "立体几何选填（一）",
                IsCompleted = false,
                TimerModeId = 1,
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = userId,
                TaskKey = "v4-launch-2026-12-03-02",
                SessionId = session.Id,
                SubjectId = "math",
                CourseId = courseIds["数学"],
                TaskType = "diagnose_then_learn",
                Instructions = "先做 20 分钟未见题。",
                CompletionEvidence = "记录前测正确率。",
                ActualMinutes = 35,
                CorrectCount = 2,
                TotalCount = 8,
                Blocker = "二面角判定错误",
                VideoResumeSeconds = 750,
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
        });

        var response = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = "数学昨天没做对，明天怎么排" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var prompt = Prompt(provider);

        Assert.Contains("\"actualMinutes\":35", prompt, StringComparison.Ordinal);
        Assert.Contains("\"correct\":2", prompt, StringComparison.Ordinal);
        Assert.Contains("\"total\":8", prompt, StringComparison.Ordinal);
        Assert.Contains("二面角判定错误", prompt, StringComparison.Ordinal);
        Assert.Contains("\"videoResumeSeconds\":750", prompt, StringComparison.Ordinal);
    }

    // ── H: request size and desensitisation ───────────────────────────────

    [Fact]
    public async Task The_context_stays_small_and_carries_no_private_addresses()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        // Seed the 44 plan resources (and 17 roots) so the resource index is really in the prompt.
        var assets = (await client.GetFromJsonAsync<List<StudyAssetDto>>("/api/studyplan/assets"))!;
        Assert.Equal(44, assets.Count);
        await factory.WithDbAsync(async db =>
        {
            // A bound private netdisk URL exists in the database; it must never reach the model.
            var asset = await db.PlanResourceAssets.FirstAsync(a => a.AuthUserId == userId && a.Key == "m-geo1");
            asset.FileUrl = "https://pan.baidu.com/s/private-share?pwd=abcd";
            asset.LocalPath = @"C:\Users\student\materials\private.pdf";
            asset.BindingState = "bound";
            await db.SaveChangesAsync();
        });

        using var provider = new FakeOpenAiProvider("知道了。");
        await ConfigureProviderAsync(client, provider);
        var response = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto { Message = "今天学什么" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var prompt = Prompt(provider);

        Assert.True(prompt.Length < 24_000, $"prompt was {prompt.Length} chars");
        Assert.Contains("\"key\":\"m-geo1\"", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("pan.baidu.com", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("pwd=abcd", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("materials", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("http", prompt, StringComparison.Ordinal);
    }

    // ── C: V5 day budget ───────────────────────────────────────────────────

    [Fact]
    public async Task A_day_reduced_to_150_minutes_refuses_a_180_minute_plan()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, profileId, courseIds) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();

        var mode = await client.PutAsJsonAsync("/api/studyplan/day/mode",
            new SetStudyDayModeRequestDto { Date = day, Mode = "reduced" });
        Assert.Equal(HttpStatusCode.OK, mode.StatusCode);

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();

        var tooMuch = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = courseIds["数学"], Topic = "立体几何补漏", Start = day.AddHours(15), Minutes = 60 },
            new() { CourseId = courseIds["英语"], Topic = "词汇复习", Start = day.AddHours(16), Minutes = 60 },
            new() { CourseId = courseIds["生物"], Topic = "真题订正", Start = day.AddHours(17), Minutes = 60 },
        };
        await validator.ValidateAsync(userId, profileId, tooMuch);
        Assert.All(tooMuch, item =>
        {
            Assert.False(item.Valid);
            Assert.Contains(item.Errors, e => e.Contains("上限 150"));
        });

        var fitting = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = courseIds["英语"], Topic = "词汇复习", Start = day.AddHours(15), Minutes = 50 },
            new() { CourseId = courseIds["数学"], Topic = "立体几何补漏", Start = day.AddHours(16).AddMinutes(10), Minutes = 50 },
            new() { CourseId = courseIds["数学"], Topic = "立体几何独立练习", Start = day.AddHours(17).AddMinutes(10), Minutes = 50 },
        };
        await validator.ValidateAsync(userId, profileId, fitting);
        Assert.All(fitting, item => Assert.True(item.Valid, string.Join("; ", item.Errors)));
    }

    // ── Q2: the V5 evening window replaces the old 21:00 cut-off ───────────

    [Fact]
    public async Task A_task_after_1800_is_refused_while_an_earlier_fixed_period_is_open()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();

        // A whole 50-minute period inside the fixed day is open.
        var inDay = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = courseIds["物理"], Topic = "静电场复测", Start = day.AddHours(10), Minutes = 50 },
        };
        await validator.ValidateAsync(userId, profileId, inDay);
        Assert.True(inDay[0].Valid, string.Join("; ", inDay[0].Errors));

        var tooLate = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = courseIds["数学"], Topic = "立体几何大题", Start = day.AddHours(18), Minutes = 50 },
        };
        await validator.ValidateAsync(userId, profileId, tooLate);
        Assert.False(tooLate[0].Valid);
        Assert.Contains(tooLate[0].Errors, e => e.Contains("学习窗口"));
    }

    // ── Q3/G: apply writes both surfaces, rollback removes both ────────────

    [Fact]
    public async Task An_applied_task_also_becomes_a_v5_task_with_its_resources()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        await client.GetFromJsonAsync<List<StudyAssetDto>>("/api/studyplan/assets");
        var day = FreeStudyDate();

        var reply = JsonSerializer.Serialize(new
        {
            reply = "先补漏再复测。",
            summary = "数学补漏",
            sessions = new[]
            {
                new
                {
                    course = "数学",
                    subject = "math",
                    topic = "立体几何补漏与复测",
                    date = day.ToString("yyyy-MM-dd"),
                    start = "15:00",
                    minutes = 60,
                    taskType = "independent_practice",
                    instructions = "先做检测卷第 1、2 题，再订正。",
                    acceptance = "独立完成 6 题并对 5 题以上",
                    resources = new object[]
                    {
                        new { key = "m-geo1", role = "primary" },
                        new { key = "m-geo-video", role = "after_attempt" },
                    },
                },
            },
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });
        using var provider = new FakeOpenAiProvider(reply);
        await ConfigureProviderAsync(client, provider);

        var coach = (await (await client.PostAsJsonAsync("/api/ai/coach",
                new AiCoachRequestDto { Message = "补漏", RequestSchedule = true }))
            .Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        Assert.NotNull(coach.Proposal);
        var item = Assert.Single(coach.Proposal!.Items);
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        Assert.Equal("math", item.SubjectId);
        Assert.Equal(2, item.Resources.Count);
        Assert.All(item.Resources, r => Assert.Equal("unbound", r.BindingState));

        var applied = (await (await client.PostAsJsonAsync("/api/ai/schedule/apply",
                new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId }))
            .Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(1, applied.AppliedCount);
        Assert.Single(applied.TaskIds);

        await factory.WithDbAsync(async db =>
        {
            var task = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.AuthUserId == userId);
            Assert.Equal(applied.TaskIds[0], task.TaskKey);
            Assert.Equal("math", task.SubjectId);
            Assert.Equal("independent_practice", task.TaskType);
            Assert.Contains("先做检测卷", task.Instructions, StringComparison.Ordinal);
            Assert.Equal(2, await db.PlanTaskAssets.CountAsync(l => l.AuthUserId == userId));
        });

        // The two surfaces agree: /today (launch tasks) now lists the AI task with its resources.
        var dayView = (await client.GetFromJsonAsync<StudyDayDto>($"/api/studyplan/day?date={day:yyyy-MM-dd}"))!;
        var dayTask = Assert.Single(dayView.Tasks);
        Assert.Equal("立体几何补漏与复测", dayTask.Title);
        Assert.Equal("math", dayTask.SubjectId);
        Assert.Equal("m-geo1", Assert.Single(dayTask.Primary).Key);
        Assert.Single(dayTask.AfterAttempt);

        // ...and the calendar surface (Sessions) lists it too.
        var sessions = (await client.GetFromJsonAsync<List<StudySessionDto>>("/api/sessions"))!;
        Assert.Contains(sessions, s => s.Topic == "立体几何补漏与复测");

        // Rollback removes the untouched task from both surfaces.
        var rollback = (await (await client.PostAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", null))
            .Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.Equal(1, rollback.RemovedCount);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(0, await db.Sessions.CountAsync());
            Assert.Equal(0, await db.PlanLaunchTasks.CountAsync());
            Assert.Equal(0, await db.PlanTaskAssets.CountAsync());
        });
        var afterRollback = (await client.GetFromJsonAsync<StudyDayDto>($"/api/studyplan/day?date={day:yyyy-MM-dd}"))!;
        Assert.Empty(afterRollback.Tasks);
        // The calendar list is cached behind a version key: an undo that bypasses the session
        // service leaves the task visible here until the process restarts.
        var sessionsAfterRollback = (await client.GetFromJsonAsync<List<StudySessionDto>>("/api/sessions"))!;
        Assert.DoesNotContain(sessionsAfterRollback, s => s.Topic == "立体几何补漏与复测");
    }

    [Fact]
    public async Task Rollback_keeps_a_task_that_has_a_real_record()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();
        using var provider = new FakeOpenAiProvider(ScheduleReply(day,
            ("数学", "立体几何补漏", "15:00", 45),
            ("英语", "词汇复习", "16:00", 20)));
        await ConfigureProviderAsync(client, provider);

        var coach = (await (await client.PostAsJsonAsync("/api/ai/coach",
                new AiCoachRequestDto { Message = "排两节", RequestSchedule = true }))
            .Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        var applied = (await (await client.PostAsJsonAsync("/api/ai/schedule/apply",
                new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal!.ChangeSetId }))
            .Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(2, applied.AppliedCount);

        // The user really studied the first one: 12 minutes and 2 of 6 correct.
        var firstSession = applied.SessionIds.Min();
        await factory.WithDbAsync(async db =>
        {
            var task = await db.PlanLaunchTasks.SingleAsync(t => t.SessionId == firstSession);
            task.ActualMinutes = 12;
            task.CorrectCount = 2;
            task.TotalCount = 6;
            task.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
        });

        var rollback = (await (await client.PostAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", null))
            .Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;

        Assert.Equal(1, rollback.RemovedCount);
        Assert.Single(rollback.KeptReasons);
        Assert.Contains("学习记录", rollback.KeptReasons[0], StringComparison.Ordinal);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.Sessions.CountAsync());
            // Only the untouched vocabulary task was rolled back; the studied one stayed.
            var kept = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.AuthUserId == userId);
            Assert.Equal(12, kept.ActualMinutes);
            Assert.Equal(2, kept.CorrectCount);
            Assert.Equal(6, kept.TotalCount);
            Assert.Equal(0, await db.PlanTaskAssets.CountAsync());
        });
    }

    [Fact]
    public async Task Rollback_keeps_a_task_whose_only_record_is_self_report_or_blocker()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();
        using var provider = new FakeOpenAiProvider(ScheduleReply(day,
            ("数学", "立体几何补漏", "15:00", 45),
            ("英语", "词汇复习", "16:00", 20)));
        await ConfigureProviderAsync(client, provider);

        var coach = (await (await client.PostAsJsonAsync("/api/ai/coach",
                new AiCoachRequestDto { Message = "排两节", RequestSchedule = true }))
            .Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        var applied = (await (await client.PostAsJsonAsync("/api/ai/schedule/apply",
                new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal!.ChangeSetId }))
            .Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(2, applied.AppliedCount);

        // U5: RecordAsync has always been able to save only the self report/blocker/note/resume
        // point (no confirmed minutes, no completion, no running timer). Rollback must treat that
        // as real study evidence instead of deleting the lesson with the untouched planning row.
        var firstSession = applied.SessionIds.Min();
        await factory.WithDbAsync(async db =>
        {
            var task = await db.PlanLaunchTasks.SingleAsync(t => t.SessionId == firstSession);
            task.ActualMinutes = null;
            task.CompletedAt = null;
            task.CorrectCount = null;
            task.TotalCount = 8;
            task.RawScore = null;
            task.SelfFeedback = "shaky";
            task.SelfNote = "note-only";
            task.Blocker = "blocker-only";
            task.VideoResumeSeconds = 42;
            task.RunStartedAt = null;
            task.AccumulatedSeconds = 0;
            task.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
        });

        var rollback = (await (await client.PostAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", null))
            .Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;

        Assert.Equal(1, rollback.RemovedCount);
        Assert.Single(rollback.KeptReasons);
        Assert.Contains("学习记录", rollback.KeptReasons[0], StringComparison.Ordinal);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.Sessions.CountAsync());
            var kept = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.AuthUserId == userId);
            Assert.Null(kept.ActualMinutes);
            Assert.Null(kept.CompletedAt);
            Assert.Equal("shaky", kept.SelfFeedback);
            Assert.Equal("note-only", kept.SelfNote);
            Assert.Equal("blocker-only", kept.Blocker);
            Assert.Equal(42, kept.VideoResumeSeconds);
            Assert.Equal(8, kept.TotalCount);
        });
    }

    [Fact]
    public async Task An_unknown_resource_key_is_dropped_instead_of_written()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        await client.GetFromJsonAsync<List<StudyAssetDto>>("/api/studyplan/assets");
        var day = FreeStudyDate();

        var reply = JsonSerializer.Serialize(new
        {
            reply = "安排。",
            summary = "资源校验",
            sessions = new[]
            {
                new
                {
                    course = "数学",
                    topic = "立体几何补漏",
                    date = day.ToString("yyyy-MM-dd"),
                    start = "15:00",
                    minutes = 45,
                    taskType = "independent_practice",
                    instructions = "先做题。",
                    acceptance = "独立完成",
                    resources = new object[]
                    {
                        new { key = "invented-key", role = "primary" },
                        new { key = "m-geo1", role = "primary" },
                    },
                },
            },
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });
        using var provider = new FakeOpenAiProvider(reply);
        await ConfigureProviderAsync(client, provider);

        var coach = (await (await client.PostAsJsonAsync("/api/ai/coach",
                new AiCoachRequestDto { Message = "排课", RequestSchedule = true }))
            .Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        var item = Assert.Single(coach.Proposal!.Items);
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        Assert.Equal("m-geo1", Assert.Single(item.Resources).Key);
        Assert.Contains(item.Warnings, w => w.Contains("invented-key", StringComparison.Ordinal));

        var applied = (await (await client.PostAsJsonAsync("/api/ai/schedule/apply",
                new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId }))
            .Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(1, applied.AppliedCount);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.PlanTaskAssets.CountAsync());
            Assert.Equal("m-geo1", (await db.PlanTaskAssets.AsNoTracking().SingleAsync()).AssetKey);
        });
    }

    // ── F: invalid / truncated model output writes nothing ────────────────

    [Fact]
    public async Task A_truncated_json_answer_becomes_a_clear_message_and_writes_nothing()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider(
            "{\"reply\":\"先说结论：12/11 每天 240 分钟\",\"sessions\":[{\"course\":\"数学\",\"topic\":\"立体几何")
        {
            FinishReason = "length",
        };
        await ConfigureProviderAsync(client, provider);

        var response = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = "排一周", RequestSchedule = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var coach = (await response.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;

        Assert.False(coach.Parsed);
        Assert.Null(coach.Proposal);
        Assert.Contains("长度上限", coach.Reply, StringComparison.Ordinal);
        Assert.Contains("没有生成可确认的排课建议", coach.Reply, StringComparison.Ordinal);
        await factory.WithDbAsync(async db => Assert.Equal(0, await db.AiChangeSets.CountAsync()));
    }

    [Fact]
    public async Task An_invalid_json_answer_writes_nothing()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider("{\"reply\":\"没有闭合的 JSON");
        await ConfigureProviderAsync(client, provider);

        var response = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = "排一周", RequestSchedule = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var coach = (await response.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;

        Assert.False(coach.Parsed);
        Assert.Null(coach.Proposal);
        Assert.Contains("没有生成可确认的排课建议", coach.Reply, StringComparison.Ordinal);
        await factory.WithDbAsync(async db => Assert.Equal(0, await db.AiChangeSets.CountAsync()));
    }

    // ── D: the week after the launch week ─────────────────────────────────

    [Fact]
    public async Task The_week_after_the_launch_week_can_be_proposed_with_the_rolling_targets()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);

        // Use the next natural Monday so the fixture stays meaningful after the launch week and
        // after the December rolling horizon: inside the horizon each date uses its own rolling
        // topic; beyond it the validator must say the topic needs confirmation instead of
        // falling back to the V1 weekly chapters.
        var weekStart = DateTime.Today.AddDays(7);
        while (weekStart.DayOfWeek != DayOfWeek.Monday) weekStart = weekStart.AddDays(1);
        var policy = EffectivePlanPolicy.Current;

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        var items = new List<ScheduleProposalItemDto>();
        for (var offset = 0; offset < 7; offset++)
        {
            var date = weekStart.AddDays(offset);
            var topic = policy.RollingTopicFor(date, "math") ?? "数学基础综合复习";
            items.Add(new ScheduleProposalItemDto
            {
                CourseId = courseIds["数学"],
                SubjectId = "math",
                Topic = topic,
                Start = date.AddHours(15),
                Minutes = 60,
                TaskType = "video",
            });
        }

        var weekValidation = await validator.ValidateAsync(userId, profileId, items);

        Assert.Equal(7, items.Count);
        Assert.All(items, item => Assert.True(item.Valid, string.Join("; ", item.Errors)));
        if (policy.TopicAuthorityFor(weekStart) == "v5_rolling")
        {
            // Inside the V5 rolling table, each date's own window is the alignment reference.
            Assert.All(items, item => Assert.DoesNotContain(item.Warnings, w => w.Contains("不在本周滚动专题")));
        }
        else
        {
            // Past 2026-12-31 the plan has no rolling topic authority; the proposal must say so.
            Assert.All(items, item => Assert.Contains(item.Warnings, w => w.Contains("超出 V5 十二月滚动专题表")));
        }
        // V5.2: the proposal states the real minutes per day against the V5 budget instead of
        // claiming "the whole week is planned" without numbers.
        Assert.Contains(weekValidation.Warnings, w => w.Contains("本次覆盖", StringComparison.Ordinal));
    }
}
