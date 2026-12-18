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
/// V5.2: the coach may now adjust what is already planned (replace / defer) instead of only adding,
/// consumes the resource group's catalogue for future topics beyond the launch week, and the plan
/// overview shows the V5 teacher/budget/timetable instead of the V4 school-style leftovers.
/// </summary>
public class AiCoachV52Tests
{
    private const string DisplayName = "V52 coach user";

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

    private static DateTime FreeStudyDate(int daysAhead = 7)
    {
        var day = DateTime.Today.AddDays(daysAhead);
        while (day.DayOfWeek == DayOfWeek.Sunday) day = day.AddDays(1);
        return day.Date;
    }

    /// <summary>Inserts a V5-style planned task (session + launch task) the way the import does.</summary>
    private static async Task<int> SeedLaunchTaskAsync(
        CustomWebApplicationFactory factory, int userId, int courseId, string courseName, string subjectId,
        DateTime start, DateTime end, string topic, string taskKey, bool completed = false,
        bool withRecord = false, bool manual = false, bool started = false)
    {
        return await factory.WithDbAsync(async db =>
        {
            var session = new StudySessionEntity
            {
                AuthUserId = userId,
                CourseId = courseId,
                CourseName = courseName,
                CourseColor = "#4E79DE",
                StartTime = start,
                EndTime = end,
                Topic = topic,
                IsCompleted = completed,
                TimerModeId = 1,
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            if (manual) return session.Id;
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = userId,
                TaskKey = taskKey,
                SessionId = session.Id,
                SubjectId = subjectId,
                CourseId = courseId,
                TaskType = "independent_practice",
                Instructions = "先独立做题，再订正。",
                CompletionEvidence = "独立完成并订正。",
                StarterMinutes = 5,
                EntryState = "pending_binding_or_confirmed_fallback",
                AttemptState = "not_started",
                RunStartedAt = started ? DateTime.Now.AddMinutes(-5) : null,
                AccumulatedSeconds = started ? 300 : 0,
                ActualMinutes = withRecord ? 20 : null,
                CorrectCount = withRecord ? 2 : null,
                TotalCount = withRecord ? 6 : null,
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
            return session.Id;
        });
    }

    private static string ActionReply(DateTime date, object session)
    {
        return JsonSerializer.Serialize(new
        {
            reply = "调整好了。",
            summary = "增量调整",
            sessions = new[] { session },
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });
    }

    private static async Task<AiCoachResponseDto> AskAsync(HttpClient client, string message = "调整一下")
    {
        var response = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = message, RequestSchedule = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
    }

    // ── replace / rollback ────────────────────────────────────────────────

    [Fact]
    public async Task A_future_task_can_be_replaced_and_the_original_is_restored_on_rollback()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, courseIds) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();
        var oldStart = day.AddHours(15);
        await SeedLaunchTaskAsync(factory, userId, courseIds["数学"], "数学", "math",
            oldStart, oldStart.AddMinutes(60), "旧任务：立体几何选填", "v4-launch-test-01");

        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            action = "replace",
            targetKey = "v4-launch-test-01",
            course = "数学",
            subject = "math",
            topic = "立体几何补漏与复测",
            date = day.ToString("yyyy-MM-dd"),
            start = "15:00",
            minutes = 60,
            taskType = "independent_practice",
            instructions = "先重做昨天的错题，再做 5 道同类新题。",
            acceptance = "独立完成 5 题并对 4 题",
            mappingKeys = new[] { "math-map-03" },
            resources = new object[] { new { key = "m-geo1", role = "primary" } },
        }));
        await ConfigureProviderAsync(client, provider);

        var coach = await AskAsync(client);
        var item = Assert.Single(coach.Proposal!.Items);
        Assert.Equal("replace", item.Action);
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        Assert.Contains(item.Changes, c => c.Contains("删除", StringComparison.Ordinal));
        Assert.Contains(item.Changes, c => c.Contains("新增/调整", StringComparison.Ordinal));
        Assert.Equal("math-map-03", Assert.Single(item.MappingKeys));

        var applied = (await (await client.PostAsJsonAsync("/api/ai/schedule/apply",
                new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId }))
            .Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(1, applied.ReplacedCount);

        await factory.WithDbAsync(async db =>
        {
            // The old task is gone, the replacement is a full V5 task with its resource link.
            Assert.False(await db.PlanLaunchTasks.AnyAsync(t => t.TaskKey == "v4-launch-test-01"));
            var replacement = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.TaskKey.StartsWith("ai-"));
            Assert.Equal("math", replacement.SubjectId);
            Assert.Equal("m-geo1", (await db.PlanTaskAssets.AsNoTracking().SingleAsync()).AssetKey);
        });

        var rollback = (await (await client.PostAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", null))
            .Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.Equal(1, rollback.RemovedCount);
        Assert.Equal(1, rollback.RestoredCount);

        await factory.WithDbAsync(async db =>
        {
            // The original arrangement is back, with its own task key and resource link.
            var restored = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.TaskKey == "v4-launch-test-01");
            var session = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == restored.SessionId);
            Assert.Equal(oldStart, session.StartTime);
            Assert.Equal("旧任务：立体几何选填", session.Topic);
            Assert.False(await db.PlanLaunchTasks.AnyAsync(t => t.TaskKey.StartsWith("ai-")));
        });
    }

    [Fact]
    public async Task A_task_can_be_deferred_and_put_back()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, courseIds) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();
        var sessionId = await SeedLaunchTaskAsync(factory, userId, courseIds["物理"], "物理", "physics",
            day.AddHours(15), day.AddHours(16), "旧任务：静电场", "v4-launch-test-02");

        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            action = "defer",
            targetKey = "v4-launch-test-02",
            date = day.ToString("yyyy-MM-dd"),
            start = "17:00",
        }));
        await ConfigureProviderAsync(client, provider);

        var coach = await AskAsync(client, "下午有事，把物理挪到 17 点");
        var item = Assert.Single(coach.Proposal!.Items);
        Assert.Equal("defer", item.Action);
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        Assert.Equal(60, item.Minutes);

        var applied = (await (await client.PostAsJsonAsync("/api/ai/schedule/apply",
                new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId }))
            .Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(1, applied.DeferredCount);

        await factory.WithDbAsync(async db =>
        {
            var moved = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            Assert.Equal(day.AddHours(17), moved.StartTime);
            Assert.Equal(day.AddHours(18), moved.EndTime);
            // A defer keeps the task itself and its resources.
            Assert.True(await db.PlanLaunchTasks.AnyAsync(t => t.TaskKey == "v4-launch-test-02"));
        });

        var rollback = (await (await client.PostAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", null))
            .Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.Equal(1, rollback.RestoredCount);
        await factory.WithDbAsync(async db =>
        {
            var restored = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            Assert.Equal(day.AddHours(15), restored.StartTime);
        });
    }

    // ── protection ────────────────────────────────────────────────────────

    [Fact]
    public async Task Hand_made_completed_started_or_recorded_tasks_are_never_adjusted()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();
        var mathId = courseIds["数学"];

        var manualSession = await SeedLaunchTaskAsync(factory, userId, mathId, "数学", "math",
            day.AddHours(15), day.AddHours(16), "手工任务", "manual", manual: true);
        var completedSession = await SeedLaunchTaskAsync(factory, userId, mathId, "数学", "math",
            day.AddHours(17), day.AddHours(18), "已完成任务", "v4-launch-test-03", completed: true);
        var recordedSession = await SeedLaunchTaskAsync(factory, userId, mathId, "数学", "math",
            day.AddHours(19), day.AddHours(20), "有记录任务", "v4-launch-test-04", withRecord: true);
        var startedAt = DateTime.Now.AddMinutes(-10);
        var startedSession = await SeedLaunchTaskAsync(factory, userId, mathId, "数学", "math",
            startedAt, startedAt.AddMinutes(60), "已开始任务", "v4-launch-test-05", started: true);

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();

        var items = new List<ScheduleProposalItemDto>
        {
            new() { Action = "replace", TargetSessionId = manualSession, Topic = "新内容", Start = day.AddHours(15), Minutes = 60 },
            new() { Action = "replace", TargetSessionId = completedSession, Topic = "新内容", Start = day.AddHours(17), Minutes = 60 },
            new() { Action = "replace", TargetSessionId = recordedSession, Topic = "新内容", Start = day.AddHours(19), Minutes = 60 },
            new() { Action = "replace", TargetSessionId = startedSession, Topic = "新内容", Start = day.AddHours(20), Minutes = 60 },
        };
        await validator.ValidateAsync(userId, profileId, items);

        Assert.All(items, item => Assert.False(item.Valid));
        Assert.Contains(items[0].Errors, e => e.Contains("手工", StringComparison.Ordinal));
        Assert.Contains(items[1].Errors, e => e.Contains("已完成", StringComparison.Ordinal));
        Assert.Contains(items[2].Errors, e => e.Contains("真实学习记录", StringComparison.Ordinal));
        Assert.Contains(items[3].Errors, e => e.Contains("已经开始计时", StringComparison.Ordinal));
    }

    // ── capacity after adjustments ────────────────────────────────────────

    [Fact]
    public async Task Replacing_a_task_frees_its_slot_so_a_full_day_stays_legal()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();
        var mathId = courseIds["数学"];

        // 90 + 60 = 150 planned minutes on that day; two 120-minute additions (240) exceed 350.
        await SeedLaunchTaskAsync(factory, userId, mathId, "数学", "math",
            day.AddHours(15), day.AddHours(16).AddMinutes(30), "数学专题", "v4-launch-test-06");
        var replaceTarget = await SeedLaunchTaskAsync(factory, userId, courseIds["英语"], "英语", "english",
            day.AddMinutes(16 * 60 + 45), day.AddMinutes(17 * 60 + 45), "英语词汇", "v4-launch-test-07");

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();

        var asAdd = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, Topic = "立体几何独立训练", Start = day.AddHours(10), Minutes = 120 },
            new() { CourseId = mathId, Topic = "立体几何综合训练", Start = day.AddHours(12).AddMinutes(10), Minutes = 120 },
        };
        await validator.ValidateAsync(userId, profileId, asAdd);
        Assert.All(asAdd, item => Assert.False(item.Valid));
        Assert.Contains(asAdd[0].Errors, e => e.Contains("上限 350"));

        var asReplace = new List<ScheduleProposalItemDto>
        {
            new() { Action = "replace", TargetSessionId = replaceTarget, CourseId = mathId, Topic = "立体几何独立训练",
                Start = day.AddHours(10), Minutes = 120 },
        };
        await validator.ValidateAsync(userId, profileId, asReplace);
        Assert.True(asReplace[0].Valid, string.Join("; ", asReplace[0].Errors));
    }

    // ── concurrency / version conflict ────────────────────────────────────

    [Fact]
    public async Task A_target_changed_after_the_preview_is_refused_instead_of_overwritten()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, courseIds) = await SetupPlanAsync(factory);
        var day = FreeStudyDate();
        var sessionId = await SeedLaunchTaskAsync(factory, userId, courseIds["数学"], "数学", "math",
            day.AddHours(15), day.AddHours(16), "旧任务", "v4-launch-test-08");

        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            action = "replace",
            targetKey = "v4-launch-test-08",
            course = "数学",
            subject = "math",
            topic = "新任务",
            date = day.ToString("yyyy-MM-dd"),
            start = "15:00",
            minutes = 60,
            taskType = "independent_practice",
        }));
        await ConfigureProviderAsync(client, provider);
        var coach = await AskAsync(client);
        Assert.True(Assert.Single(coach.Proposal!.Items).Valid);

        // Another device moves the same task between preview and confirmation.
        await factory.WithDbAsync(async db =>
        {
            var session = await db.Sessions.SingleAsync(s => s.Id == sessionId);
            session.StartTime = day.AddHours(18);
            session.EndTime = day.AddHours(19);
            await db.SaveChangesAsync();
        });

        var apply = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId });
        Assert.Equal(HttpStatusCode.BadRequest, apply.StatusCode);

        await factory.WithDbAsync(async db =>
        {
            // Nothing was overwritten and the moved original is still there.
            var session = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            Assert.Equal(day.AddHours(18), session.StartTime);
            Assert.False(await db.PlanLaunchTasks.AnyAsync(t => t.TaskKey.StartsWith("ai-")));
        });
    }

    // ── resource catalogue ────────────────────────────────────────────────

    [Fact]
    public async Task Future_topics_are_planned_with_real_resource_ids_and_honest_states()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        await client.GetFromJsonAsync<List<StudyAssetDto>>("/api/studyplan/assets");

        using var scope = factory.Services.CreateScope();
        var resources = scope.ServiceProvider.GetRequiredService<IStudyResourceService>();
        var physics = await resources.QueryCatalogAsync(userId, new StudyResourceQueryDto { Subject = "physics", Q = "带电粒子" });
        var mapping = Assert.Single(physics.Mappings);
        Assert.Equal("physics-map-20", mapping.Key);
        Assert.Equal("filename_or_directory_label_not_verified_link", mapping.EvidenceState);
        Assert.Equal("unbound", mapping.BindingState);
        Assert.False(mapping.HasFolderEntry);

        var chemistry = await resources.QueryCatalogAsync(userId, new StudyResourceQueryDto { Subject = "chem", Topic = "反应速率" });
        Assert.Contains(chemistry.Mappings, m => m.Key == "chem-map-03");
        Assert.Contains(chemistry.Mappings, m => m.AssetKeys.Contains("c-rate78"));
        var mathUnseen = await resources.QueryCatalogAsync(userId, new StudyResourceQueryDto { Q = "备用检测卷" });
        Assert.Contains(mathUnseen.Assets, a => a.Key == "m-unseen" && a.EvidenceState == "topic_only");

        var day = FreeStudyDate(10);
        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            course = "物理",
            subject = "physics",
            topic = "带电粒子在磁场中的运动",
            date = day.ToString("yyyy-MM-dd"),
            start = "15:00",
            minutes = 60,
            taskType = "independent_practice",
            instructions = "先看讲义第 13–15 节，再做 4 道题。",
            acceptance = "独立完成 4 题并对 3 题",
            mappingKeys = new[] { "physics-map-20", "physics-map-99" },
            resources = new object[] { new { key = "m-unseen", role = "primary" } },
        }));
        await ConfigureProviderAsync(client, provider);
        var coach = await AskAsync(client, "下周物理带电粒子怎么排");

        var item = Assert.Single(coach.Proposal!.Items);
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        // The invented mapping key is dropped, the real one survives.
        Assert.Equal("physics-map-20", Assert.Single(item.MappingKeys));
        Assert.Contains(item.Warnings, w => w.Contains("physics-map-99", StringComparison.Ordinal));
        // m-circle is only a topic-level label with no address; the preview says so.
        var resource = Assert.Single(item.Resources);
        Assert.Equal("topic_only", resource.EvidenceState);
        Assert.Equal("unbound", resource.BindingState);
        Assert.False(resource.HasFolderEntry);
        Assert.Contains(item.Warnings, w => w.Contains("待绑定", StringComparison.Ordinal));
    }

    // ── topic authority beyond the V5 December table ──────────────────────

    [Fact]
    public async Task Beyond_the_rolling_horizon_the_validator_does_not_fall_back_to_the_v1_weeks()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        var horizonEnd = EffectivePlanPolicy.Current.RollingHorizonEnd!.Value.ToDateTime(TimeOnly.MinValue);

        var beyond = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = courseIds["数学"], SubjectId = "math", Topic = "三角函数图像变换",
                Start = horizonEnd.AddDays(5).AddHours(15), Minutes = 60, TaskType = "video" },
        };
        await validator.ValidateAsync(userId, profileId, beyond);
        Assert.True(beyond[0].Valid, string.Join("; ", beyond[0].Errors));
        Assert.Contains(beyond[0].Warnings, w => w.Contains("超出 V5 十二月滚动专题表", StringComparison.Ordinal));
        Assert.DoesNotContain(beyond[0].Warnings, w => w.Contains("章节目标", StringComparison.Ordinal));

        // Inside the horizon the rolling table is the reference (W02 of the V1 table would say
        // 函数性质/指数与对数 - the V5 window says 直线与圆、椭圆基础).
        var inside = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = courseIds["数学"], SubjectId = "math", Topic = "函数性质",
                Start = new DateTime(2026, 12, 15).AddHours(15), Minutes = 60, TaskType = "video" },
        };
        if (inside[0].Start.Date >= DateTime.Today)
        {
            await validator.ValidateAsync(userId, profileId, inside);
            Assert.Contains(inside[0].Warnings, w => w.Contains("本周滚动专题", StringComparison.Ordinal));
        }
    }

    // ── plan unification ──────────────────────────────────────────────────

    [Fact]
    public async Task The_plan_overview_shows_the_v5_teacher_budget_and_timetable()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, _) = await SetupPlanAsync(factory);
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;

        var physics = overview.Subjects.Single(s => s.Name == "物理");
        Assert.Equal("示例主讲", physics.TeacherMain);
        Assert.Equal("示例主讲", physics.TeacherMainLegacy);
        Assert.Equal(240, physics.WeeklyStandardMinutes);
        Assert.Equal(360, physics.WeeklyStandardMinutesLegacy);
        var chemistry = overview.Subjects.Single(s => s.Name == "化学");
        Assert.Equal("示例主讲", chemistry.TeacherMain);
        Assert.Equal("示例主讲", chemistry.TeacherMainLegacy);

        Assert.Equal(2450, overview.StandardWeeklyMinutes);
        Assert.Equal(1800, overview.StandardWeeklyMinutesLegacy);
        Assert.Equal("5.0.0-demo", overview.EffectivePlanVersion);
        Assert.NotNull(overview.RollingHorizonEnd);
        Assert.Equal(4, overview.RollingTargets.Count);
        Assert.Equal("三角函数图像与性质", overview.RollingTargets[1].Topics["math"]);
        Assert.Contains(overview.Rules, r => r.Contains("10:00", StringComparison.Ordinal) && r.Contains("18:00"));
        Assert.Contains(overview.Rules, r => r.Contains("350", StringComparison.Ordinal) && r.Contains("2450"));

        // The timetable in force is V5's, the 08:00 school tables are history.
        Assert.NotEmpty(overview.Timetables);
        Assert.All(overview.Timetables, t => Assert.StartsWith("固定七节作息", t.Name, StringComparison.Ordinal));
        Assert.All(overview.Timetables, t => Assert.Equal(350, t.StandardMinutes));
        Assert.Equal(2, overview.HistoricalTimetables.Count);
        Assert.Equal(TimeSpan.FromHours(8), overview.HistoricalTimetables[0].Slots[0].StartTime);
    }

    // ── V5.2 final acceptance: weekly budget honesty ──────────────────────

    private static DateTime NextMonday(DateTime from)
    {
        while (from.DayOfWeek != DayOfWeek.Monday) from = from.AddDays(1);
        return from.Date;
    }

    private static string MultiReply(IEnumerable<object> sessions, string summary = "周计划") =>
        JsonSerializer.Serialize(new
        {
            reply = "按你给的范围排了一版。",
            summary,
            sessions = sessions.ToArray(),
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });

    [Fact]
    public async Task A_clearly_short_multi_day_week_needs_explicit_confirmation_before_apply()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, courseIds) = await SetupPlanAsync(factory);
        var monday = NextMonday(DateTime.Today.AddDays(14));
        var sessions = Enumerable.Range(0, 4).Select(i => (object)new
        {
            action = "add",
            course = "数学",
            subject = "math",
            topic = $"函数与导数专题{i + 1}",
            date = monday.AddDays(i).ToString("yyyy-MM-dd"),
            start = "15:00",
            minutes = 60,
            taskType = "independent_practice",
            instructions = "先独立完成 8 道题，再订正。",
            acceptance = "独立完成并订正。",
            mappingKeys = new[] { "math-map-03" },
        }).ToArray();
        using var provider = new FakeOpenAiProvider(MultiReply(sessions, "下周整周方案"));
        await ConfigureProviderAsync(client, provider);

        var coach = await AskAsync(client, "帮我把下周整周排一下");
        var proposal = coach.Proposal!;
        Assert.True(proposal.RequiresBudgetConfirmation,
            string.Join("; ", proposal.Warnings));
        var budget = Assert.Single(proposal.WeeklyBudgets);
        Assert.Equal(monday, budget.WeekStart);
        Assert.Equal(2450, budget.TargetMinutes);
        Assert.Equal(240, budget.PlannedMinutes);
        Assert.Equal(2210, budget.GapMinutes);
        Assert.Equal(4, budget.CoveredStudyDays);
        Assert.Contains(proposal.Warnings, w => w.Contains("缺口 2210 分钟", StringComparison.Ordinal));

        // Applying without the explicit confirmation is refused and writes nothing.
        var refused = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = proposal.ChangeSetId });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        await factory.WithDbAsync(async db =>
            Assert.False(await db.Sessions.AnyAsync(s => s.StartTime >= monday && s.StartTime < monday.AddDays(7))));

        // With the confirmation the same draft applies (it was never consumed by the refusal).
        var applied = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = proposal.ChangeSetId, ConfirmShortWeek = true });
        var body = await applied.Content.ReadAsStringAsync();
        Assert.True(applied.StatusCode == HttpStatusCode.OK, body);
        var result = (await applied.Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(4, result.AppliedCount);
    }

    [Fact]
    public async Task A_week_over_the_v5_budget_is_refused_as_a_conflict()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);
        var monday = NextMonday(DateTime.Today.AddDays(14));
        // Legacy rows may exceed the daily budget; the weekly cap must still reject additions.
        for (var i = 0; i < 5; i++)
            for (var j = 0; j < 2; j++)
                await SeedLaunchTaskAsync(factory, userId, courseIds["数学"], "数学", "math",
                    monday.AddDays(i).AddHours(8 + j * 4),
                    monday.AddDays(i).AddHours(8 + j * 4).AddMinutes(280),
                    $"旧任务 {i + 1}-{j + 1}", $"v4-launch-week-{i + 1:00}-{j + 1}");

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        var items = new List<ScheduleProposalItemDto>
        {
            new()
            {
                CourseId = courseIds["数学"], CourseName = "数学", SubjectId = "math",
                Topic = "函数与导数综合练习", Start = monday.AddDays(5).AddHours(15), Minutes = 60,
                TaskType = "independent_practice",
            },
        };
        var validation = await validator.ValidateAsync(userId, profileId, items);
        var item = Assert.Single(validation.Items);
        Assert.False(item.Valid);
        Assert.Contains(item.Errors, e => e.Contains("超过固定七节作息的每周容量", StringComparison.Ordinal));
        Assert.Contains(validation.Conflicts, c => c.Contains("超过", StringComparison.Ordinal));
        var budget = Assert.Single(validation.WeeklyBudgets);
        Assert.Equal(2860, budget.PlannedMinutes);
        Assert.Equal(410, budget.OverageMinutes);
        Assert.Equal(0, budget.GapMinutes);
    }

    [Fact]
    public async Task Lesson_section_mismatch_is_demoted_instead_of_passed_off_as_companion_material()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);
        // A future study slot: this test is about section matching, not a fixed calendar date.
        var day = DateTime.Today.AddDays(1).AddHours(15);
        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();

        var items = new List<ScheduleProposalItemDto>
        {
            new()
            {
                CourseId = courseIds["化学"], CourseName = "化学", SubjectId = "chem",
                Topic = "反应速率与气体平衡11–13节", Start = day, Minutes = 60, TaskType = "video",
                Instructions = "先看第11–13节讲义，再做例题。",
                MappingKeys = ["chem-map-03", "chem-map-03"],
                Resources =
                [
                    new ScheduleProposalResourceDto { Key = "c-rate910", Role = "primary" },
                    new ScheduleProposalResourceDto { Key = "c-rate78", Role = "fallback" },
                ],
            },
        };
        await validator.ValidateAsync(userId, profileId, items);
        var item = items[0];
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        Assert.Equal("fallback", item.Resources.Single(r => r.Key == "c-rate910").Role);
        Assert.Equal("fallback", item.Resources.Single(r => r.Key == "c-rate78").Role);
        Assert.Contains(item.Warnings, w => w.Contains("不直接配套", StringComparison.Ordinal));
        Assert.Contains(item.Warnings, w => w.Contains("9–10", StringComparison.Ordinal));

        // A task that really covers 7-8 keeps the 7-8 material as its primary resource.
        var matching = new List<ScheduleProposalItemDto>
        {
            new()
            {
                CourseId = courseIds["化学"], CourseName = "化学", SubjectId = "chem",
                Topic = "反应速率与气体平衡7–8节", Start = day.AddDays(1), Minutes = 60, TaskType = "video",
                Resources = [new ScheduleProposalResourceDto { Key = "c-rate78", Role = "primary" }],
            },
        };
        await validator.ValidateAsync(userId, profileId, matching);
        Assert.Equal("primary", matching[0].Resources.Single(r => r.Key == "c-rate78").Role);
        Assert.DoesNotContain(matching[0].Warnings, w => w.Contains("不直接配套", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_different_change_sets_confirmed_at_once_do_not_double_book_a_slot()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, _) = await SetupPlanAsync(factory);
        var day = FreeStudyDate(21);   // beyond the seeded launch week: the slot is genuinely free
        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            action = "add",
            course = "数学",
            subject = "math",
            topic = "导数专题：同槽并发",
            date = day.ToString("yyyy-MM-dd"),
            start = "15:00",
            minutes = 60,
            taskType = "independent_practice",
            instructions = "先独立完成 6 道题，再订正。",
            acceptance = "独立完成并订正。",
            mappingKeys = new[] { "math-map-03" },
        }));
        await ConfigureProviderAsync(client, provider);

        // Two separate proposals for the same free slot - e.g. two tabs / two devices.
        var first = await AskAsync(client, "排一节数学");
        var second = await AskAsync(client, "再排一节数学");
        Assert.NotNull(first.Proposal);
        Assert.NotNull(second.Proposal);
        var firstId = first.Proposal!.ChangeSetId;
        var secondId = second.Proposal!.ChangeSetId;
        Assert.NotEqual(firstId, secondId);

        var one = client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = firstId });
        var two = client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = secondId });
        var responses = await Task.WhenAll(one, two);

        // The serializable write lock makes the second confirmation re-validate AFTER the first
        // commit: it sees the occupied slot and is refused instead of writing a duplicate task.
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.BadRequest);

        await factory.WithDbAsync(async db =>
        {
            var sessions = await db.Sessions.AsNoTracking()
                .Where(s => s.StartTime >= day && s.StartTime < day.AddDays(1)).ToListAsync();
            var single = Assert.Single(sessions);
            Assert.Equal(day.AddHours(15), single.StartTime);
            Assert.Equal(day.AddHours(16), single.EndTime);
            Assert.Equal(1, await db.PlanLaunchTasks.CountAsync(t => t.SessionId == single.Id));

            var statuses = await db.AiChangeSets.AsNoTracking()
                .Where(c => c.Id == firstId || c.Id == secondId)
                .Select(c => c.Status).ToListAsync();
            Assert.Single(statuses, s => s == "applied");
            Assert.Single(statuses, s => s == "draft");   // the refused one can still be regenerated
        });
    }
}
