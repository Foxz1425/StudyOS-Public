// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// V5.3.2: continuous weekly use. The launch week is imported once; later weeks are produced as
/// reviewable head-coach drafts, survive a reload, and are written only when the student confirms.
/// These tests also pin the scheduling-context budget and the all-or-nothing apply contract.
/// </summary>
public class TimetableRollingV532Tests
{
    private const string DisplayName = "V532 rolling user";

    private static async Task<(HttpClient Client, int UserId, int ProfileId, Dictionary<string, int> CourseIds)>
        SetupPlanAsync(CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, DisplayName, new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);

        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);

        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var userId = await factory.WithDbAsync(async db =>
            (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.DisplayName == DisplayName)).Id);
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

    private static DateTime NextMonday()
    {
        var today = DateTime.Today;
        var diff = ((int)today.DayOfWeek + 6) % 7;
        return today.Date.AddDays(-diff + 7);
    }

    /// <summary>Seven fixed 50-minute periods per day: 49 tasks / 2450 minutes across all seven days.</summary>
    private static string FullWeekReply(DateTime monday)
    {
        var templates = new (string Subject, string Course, string Topic, string Type, string Steps)[]
        {
            ("math", "数学", "双曲线基础：定义与标准方程", "video", "先诊断1题，再按错因看定义与标准方程讲解，最后独立做3题。"),
            ("english", "英语", "语法填空：动词时态", "practice", "限时完成1篇语法填空并逐空标出判断依据。"),
            ("physics", "物理", "恒定电流与电路基本规律", "diagnose_then_learn", "先用3道基础题诊断串并联和欧姆定律，再选听对应讲解。"),
            ("chem", "化学", "反应速率与平衡图像：平衡移动", "diagnose_then_learn", "先做2道平衡图像题，再补看平衡移动判断并补练。"),
            ("math", "数学", "双曲线基础：焦点与几何性质", "independent_practice", "独立完成6道基础题，再订正并标出错因。"),
            ("bio", "生物", "遗传与稳态薄弱专题：基础诊断", "practice", "选8道基础选择题限时完成并记录薄弱点。"),
            ("chinese", "语文", "文学类文本：小说阅读", "practice", "限时完成1篇阅读并对照答案订正。"),
        };
        var sessions = new List<object>();
        var periods = EffectivePlanPolicy.Current.Periods;
        for (var offset = 0; offset < 7; offset++)
        {
            var date = monday.AddDays(offset);
            for (var index = 0; index < periods.Count; index++)
            {
                var item = templates[index];
                sessions.Add(new
                {
                    action = "add",
                    course = item.Course,
                    subject = item.Subject,
                    topic = $"{item.Topic}·第{offset + 1}日",
                    date = date.ToString("yyyy-MM-dd"),
                    start = periods[index].StartsAt.ToString("HH:mm"),
                    minutes = 50,
                    taskType = item.Type,
                    instructions = item.Steps,
                    acceptance = "完成本项任务并记录独立正确率与卡点。",
                    reason = "按目标周专题和每日容量安排。",
                    mappingKeys = Array.Empty<string>(),
                    resources = Array.Empty<object>(),
                });
            }
        }
        Assert.Equal(2450, sessions.Count * 50);
        return JsonSerializer.Serialize(new
        {
            reply = "已排出下一周 7 天 49 节固定课节建议，合计 2450 分钟；请预览后确认，不会自动写入。",
            summary = "下一周完整排课建议",
            sessions,
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });
    }

    private static JsonElement SchedulingContext(FakeOpenAiProvider provider)
    {
        using var request = JsonDocument.Parse(provider.Requests[^1]);
        var user = request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        var start = user.IndexOf('{');
        var end = user.LastIndexOf("}\n\n用户问题：", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "scheduling context JSON not found in request");
        return JsonDocument.Parse(user[start..(end + 1)]).RootElement.Clone();
    }

    private static async Task<int> SeedLaunchTaskAsync(
        CustomWebApplicationFactory factory, int userId, int courseId, string courseName, string subjectId,
        DateTime start, DateTime end, string topic, string taskKey)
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
                IsCompleted = false,
                TimerModeId = 1,
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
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
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
            return session.Id;
        });
    }

    private static string ActionReply(DateTime date, object session) => JsonSerializer.Serialize(new
    {
        reply = "调整好了。",
        summary = "增量调整",
        sessions = new[] { session },
        mastery = Array.Empty<object>(),
        warnings = Array.Empty<string>(),
    });

    [Fact]
    public async Task The_day_view_distinguishes_an_imported_first_week_from_an_unscheduled_later_day()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, "V532 day view user", new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);

        var before = await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-17");
        Assert.NotNull(before);
        Assert.False(before!.PlanInitialized);

        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var after = await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-17");
        Assert.NotNull(after);
        Assert.True(after!.PlanInitialized);
        Assert.False(after.HasLaunchPlan);
        Assert.Empty(after.Tasks);
    }

    [Fact]
    public void Scheduling_budget_keeps_rolling_targets_calendar_feedback_and_editable_tasks()
    {
        var root = new JsonObject
        {
            ["today"] = "2026-12-17",
            ["plan"] = new JsonObject { ["weeklyMinutes"] = 1440 },
            ["learner"] = new JsonObject { ["scores"] = "historical" },
            ["calendar"] = new JsonArray(new JsonObject { ["date"] = "2026-12-21" }),
            ["rollingTargets"] = new JsonObject
            {
                ["upcoming"] = new JsonArray(new JsonObject { ["start"] = "2026-12-18", ["topics"] = "math" }),
            },
            ["topicAuthority"] = new JsonObject { ["rollingHorizonEnd"] = "2026-12-31" },
            ["recentRecords"] = new JsonArray(new JsonObject { ["subject"] = "chem", ["selfFeedback"] = "shaky" }),
            ["overdueOpenSessions"] = new JsonArray(new JsonObject { ["title"] = "overdue" }),
            ["editableUpcomingTasks"] = new JsonArray(new JsonObject { ["title"] = "editable" }),
            ["resourceCatalog"] = new JsonObject
            {
                ["assets"] = new JsonArray(Enumerable.Range(0, 30)
                    .Select(i => (JsonNode)new JsonObject { ["name"] = new string('y', 900) + i }).ToArray()),
                ["mappings"] = new JsonArray(Enumerable.Range(0, 40)
                    .Select(i => (JsonNode)new JsonObject { ["topic"] = new string('m', 400) + i }).ToArray()),
            },
        };
        var json = root.ToJsonString();

        var ok = AiRequestBudget.TryTrimSchedulingContext(json, budgetTokens: 3500, charsPerToken: 2, out var trimmed, out _);
        Assert.True(ok);
        Assert.True(trimmed.Length <= 7000, $"trimmed length {trimmed.Length}");
        using var doc = JsonDocument.Parse(trimmed);
        var kept = doc.RootElement;
        Assert.True(kept.TryGetProperty("rollingTargets", out _));
        Assert.True(kept.TryGetProperty("topicAuthority", out _));
        Assert.True(kept.TryGetProperty("calendar", out _));
        Assert.True(kept.TryGetProperty("recentRecords", out _));
        Assert.True(kept.TryGetProperty("overdueOpenSessions", out _));
        Assert.True(kept.TryGetProperty("editableUpcomingTasks", out _));
        Assert.Contains("selfFeedback", trimmed);
        if (kept.TryGetProperty("resourceCatalog", out var catalog))
            Assert.True(catalog.GetProperty("assets").GetArrayLength() <= 12);
    }

    [Fact]
    public async Task Next_week_action_creates_a_reviewable_persisted_draft_applies_it_and_rolls_back()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        // Import the first week and preserve one real completed record through the whole flow.
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });
        await factory.WithDbAsync(async db =>
        {
            var task = await db.PlanLaunchTasks.FirstAsync(t => t.TaskKey == "demo-launch-2026-12-05-06");
            task.ActualMinutes = 23;
            task.CompletedAt = DateTime.Now;
            task.SelfFeedback = "mastered";
            var session = await db.Sessions.FirstAsync(s => s.Id == task.SessionId);
            session.IsCompleted = true;
            await db.SaveChangesAsync();
        });

        var monday = NextMonday();
        using var provider = new FakeOpenAiProvider(FullWeekReply(monday));
        await ConfigureProviderAsync(client, provider);

        var startedResponse = await client.PostAsJsonAsync("/api/ai/schedule/next-week", new { });
        Assert.Equal(HttpStatusCode.OK, startedResponse.StatusCode);
        var started = (await startedResponse.Content.ReadFromJsonAsync<WeeklyScheduleStartDto>())!;
        Assert.Equal(monday, started.WeekStart.Date);
        Assert.Equal(monday.AddDays(6), started.WeekEnd.Date);
        Assert.True(started.SessionId > 0);
        var proposal = started.Turn?.Proposal;
        Assert.NotNull(proposal);
        Assert.Equal(49, proposal!.Items.Count);
        Assert.All(proposal.Items, i => Assert.True(i.Valid, string.Join("; ", i.Errors)));
        Assert.True(proposal.CanApply);
        Assert.Equal(7, proposal.Items.Select(i => i.Start.Date).Distinct().Count());
        Assert.Contains(proposal.Items, i => i.Start.DayOfWeek == DayOfWeek.Saturday);
        Assert.Contains(proposal.Items, i => i.Start.DayOfWeek == DayOfWeek.Sunday);
        Assert.Equal(2450, proposal.WeeklyBudgets.Single().PlannedMinutes);
        Assert.False(proposal.RequiresBudgetConfirmation);

        // The request must carry the full 14-day calendar and the authoritative rolling topics;
        // V5.3.1 dropped rollingTargets/topicAuthority before shrinking the bulky catalogue.
        var context = SchedulingContext(provider);
        Assert.Equal(14, context.GetProperty("calendar").GetArrayLength());
        Assert.True(context.TryGetProperty("rollingTargets", out var rolling));
        Assert.True(rolling.TryGetProperty("upcoming", out _));
        Assert.True(context.TryGetProperty("topicAuthority", out _));
        Assert.True(context.TryGetProperty("recentRecords", out var recent));
        Assert.True(recent.GetArrayLength() >= 1);
        Assert.True(context.TryGetProperty("overdueOpenSessions", out _));
        Assert.Contains(monday.ToString("yyyy-MM-dd"), provider.Requests[^1]);

        // Reloading the thread restores the draft card and its current status.
        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{started.SessionId}"))!;
        var assistant = detail.Messages.Single(m => m.Author == "assistant");
        Assert.NotNull(assistant.Proposal);
        Assert.Equal(proposal.ChangeSetId, assistant.Proposal!.ChangeSetId);
        Assert.Equal("draft", assistant.Proposal.Status);

        var apply = await client.PostAsJsonAsync("/api/ai/schedule/apply", new ApplyScheduleRequestDto
        {
            ChangeSetId = proposal.ChangeSetId,
        });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
        var applied = (await apply.Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(49, applied.AppliedCount);
        Assert.DoesNotContain(applied.TaskIds, id => string.IsNullOrEmpty(id));

        detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{started.SessionId}"))!;
        Assert.Equal("applied", detail.Messages.Single(m => m.Author == "assistant").Proposal!.Status);

        var day = await client.GetFromJsonAsync<StudyDayDto>($"/api/studyplan/day?date={monday:yyyy-MM-dd}");
        Assert.NotNull(day);
        Assert.True(day!.PlanInitialized);
        Assert.True(day.HasLaunchPlan);
        Assert.Equal(7, day.Tasks.Count);
        Assert.Equal(350, day.PlannedMinutes);

        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(80, await db.Sessions.CountAsync());
            Assert.Equal(80, await db.PlanLaunchTasks.CountAsync());
            var preserved = await db.PlanLaunchTasks.SingleAsync(t => t.TaskKey == "demo-launch-2026-12-05-06");
            Assert.Equal(23, preserved.ActualMinutes);
            Assert.NotNull(preserved.CompletedAt);
            Assert.Equal("mastered", preserved.SelfFeedback);
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == preserved.SessionId && s.IsCompleted));
        });

        var rollback = await client.PostAsJsonAsync($"/api/ai/schedule/{proposal.ChangeSetId}/rollback", new { });
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        var rolledBack = (await rollback.Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.Equal(49, rolledBack.RemovedCount);

        detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{started.SessionId}"))!;
        Assert.Equal("rolled_back", detail.Messages.Single(m => m.Author == "assistant").Proposal!.Status);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(31, await db.Sessions.CountAsync());
            Assert.Equal(31, await db.PlanLaunchTasks.CountAsync());
            var preserved = await db.PlanLaunchTasks.SingleAsync(t => t.TaskKey == "demo-launch-2026-12-05-06");
            Assert.Equal(23, preserved.ActualMinutes);
            Assert.NotNull(preserved.CompletedAt);
        });
    }

    [Fact]
    public async Task A_proposal_with_any_invalid_item_writes_nothing_and_stays_draft()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, courseIds) = await SetupPlanAsync(factory);

        var day = NextMonday();
        var proposal = new ScheduleProposalDto
        {
            Title = "一好一坏",
            RequestText = "测试部分失败",
            Model = "mock",
            Items =
            [
                new ScheduleProposalItemDto
                {
                    TempId = "ai-1", CourseId = courseIds["数学"], CourseName = "数学", SubjectId = "math",
                    Topic = "有效基础题", Start = day.AddHours(15), Minutes = 60, TaskType = "practice",
                },
                new ScheduleProposalItemDto
                {
                    TempId = "ai-2", CourseId = courseIds["英语"], CourseName = "英语", SubjectId = "english",
                    Topic = "太晚的英语任务", Start = day.AddHours(23), Minutes = 60, TaskType = "practice",
                },
            ],
        };
        var id = await factory.WithDbAsync(async db =>
        {
            var entity = new AiChangeSetEntity
            {
                AuthUserId = userId,
                Kind = "schedule",
                Status = "draft",
                Title = proposal.Title,
                RequestText = proposal.RequestText,
                Model = "mock",
                PayloadJson = JsonSerializer.Serialize(proposal, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                }),
                CreatedAt = DateTime.Now,
            };
            db.AiChangeSets.Add(entity);
            await db.SaveChangesAsync();
            return entity.Id;
        });

        var response = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = id });
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var message = await response.Content.ReadAsStringAsync();
        Assert.Contains("未写入任何任务", message);
        Assert.Contains("未通过", message);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(0, await db.Sessions.CountAsync());
            Assert.Equal(0, await db.PlanLaunchTasks.CountAsync());
            Assert.Equal("draft", (await db.AiChangeSets.SingleAsync(c => c.Id == id)).Status);
        });
    }

    [Fact]
    public async Task An_invalid_replace_does_not_free_its_old_slot_for_another_item()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, courseIds) = await SetupPlanAsync(factory);

        var day = NextMonday();
        var existingSessionId = await SeedLaunchTaskAsync(factory, userId, courseIds["数学"], "数学", "math",
            day.AddHours(15), day.AddHours(16), "原有数学任务", "v4-launch-test-01");

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        var items = new List<ScheduleProposalItemDto>
        {
            new()
            {
                TempId = "ai-1", Action = "replace", TargetSessionId = existingSessionId,
                CourseId = courseIds["数学"], CourseName = "数学", SubjectId = "math",
                Topic = "无效的替换", Start = day.AddHours(23), Minutes = 30, TaskType = "practice",
            },
            new()
            {
                TempId = "ai-2", Action = "add",
                CourseId = courseIds["物理"], CourseName = "物理", SubjectId = "physics",
                Topic = "占用同一时段的物理任务", Start = day.AddHours(15), Minutes = 30, TaskType = "practice",
            },
        };
        await validator.ValidateAsync(userId, profileId, items);

        Assert.False(items[0].Valid);
        Assert.NotEmpty(items[0].Errors);
        Assert.False(items[1].Valid);
        Assert.Contains(items[1].Errors, e => e.Contains("时间冲突"));
    }

    [Fact]
    public async Task Three_consecutive_weeks_including_month_and_year_rollover_can_be_applied_and_stay_deduplicated()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider("{}");
        await ConfigureProviderAsync(client, provider);
        var monday = NextMonday();
        var firstChangeSet = 0;

        for (var week = 0; week < 3; week++)
        {
            var weekStart = monday.AddDays(7 * week);
            provider.ReplyContent = FullWeekReply(weekStart);
            var response = await client.PostAsJsonAsync("/api/ai/coach",
                new AiCoachRequestDto { Message = $"排 {weekStart:yyyy-MM-dd} 这一周的课表", RequestSchedule = true });
            Assert.True(response.StatusCode == HttpStatusCode.OK,
                $"week {week}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var coach = (await response.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
            Assert.NotNull(coach.Proposal);
            Assert.All(coach.Proposal!.Items, i => Assert.True(i.Valid, string.Join("; ", i.Errors)));
            Assert.Equal(49, coach.Proposal.Items.Count);
            Assert.Equal(7, coach.Proposal.Items.Select(i => i.Start.Date).Distinct().Count());
            Assert.Contains(coach.Proposal.Items, i => i.Start.DayOfWeek == DayOfWeek.Saturday);
            Assert.Contains(coach.Proposal.Items, i => i.Start.DayOfWeek == DayOfWeek.Sunday);
            Assert.Equal(2450, coach.Proposal.WeeklyBudgets.Single().PlannedMinutes);
            if (week == 0) firstChangeSet = coach.Proposal.ChangeSetId;

            var apply = await client.PostAsJsonAsync("/api/ai/schedule/apply",
                new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId });
            Assert.True(apply.StatusCode == HttpStatusCode.OK,
                $"week {week}: {(int)apply.StatusCode} {await apply.Content.ReadAsStringAsync()}");
            var applied = (await apply.Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
            Assert.Equal(49, applied.AppliedCount);
        }

        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(147, await db.Sessions.CountAsync());
            Assert.Equal(147, await db.PlanLaunchTasks.CountAsync());
            var allDates = await db.Sessions.Select(s => s.StartTime.Date).Distinct().ToListAsync();
            Assert.Equal(21, allDates.Count);
            Assert.All(allDates, d => Assert.True(d >= monday && d <= monday.AddDays(20)));
            if (monday.Year == 2026 && monday.Month == 12)
                Assert.Contains(new DateTime(2027, 1, 1), allDates); // crosses month + year
            var keys = await db.PlanLaunchTasks.Select(t => t.TaskKey).ToListAsync();
            Assert.Equal(keys.Count, keys.Distinct().Count());
        });

        // Confirming the same draft twice must never duplicate its 49 tasks.
        var again = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = firstChangeSet });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        await factory.WithDbAsync(async db => Assert.Equal(147, await db.Sessions.CountAsync()));
    }

    [Fact]
    public async Task Rollback_keeps_a_deferred_task_that_received_a_real_record_before_undo()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, courseIds) = await SetupPlanAsync(factory);
        var day = NextMonday();
        var sessionId = await SeedLaunchTaskAsync(factory, userId, courseIds["数学"], "数学", "math",
            day.AddHours(15), day.AddHours(15).AddMinutes(50), "原有数学任务", "v4-launch-test-defer");

        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            action = "defer",
            targetSessionId = sessionId,
            course = "数学",
            subject = "math",
            topic = "原有数学任务",
            date = day.ToString("yyyy-MM-dd"),
            start = "17:10",
            minutes = 50,
            taskType = "practice",
        }));
        await ConfigureProviderAsync(client, provider);
        var asked = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = "把这个数学任务顺延到 17:10", RequestSchedule = true });
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var coach = (await asked.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        Assert.NotNull(coach.Proposal);
        Assert.True(coach.Proposal!.CanApply, string.Join("; ", coach.Proposal.Items.SelectMany(i => i.Errors)));
        var apply = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);

        var moved = await client.GetFromJsonAsync<StudyDayDto>($"/api/studyplan/day?date={day:yyyy-MM-dd}");
        var task = Assert.Single(moved!.Tasks);
        Assert.Equal(17, task.Start.Hour);
        Assert.Equal(10, task.Start.Minute);
        // The student really studied the moved task before pressing undo: protect that record.
        await factory.WithDbAsync(async db =>
        {
            var row = await db.PlanLaunchTasks.SingleAsync(t => t.SessionId == sessionId);
            row.ActualMinutes = 10;
            row.SelfFeedback = "shaky";
            row.Blocker = "方向判断仍不稳";
            await db.SaveChangesAsync();
        });

        var rollback = await client.PostAsJsonAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", new { });
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        var result = (await rollback.Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.Equal(0, result.RestoredCount);
        Assert.Contains(result.KeptReasons, r => r.Contains("学习记录") || r.Contains("计时"));
        await factory.WithDbAsync(async db =>
        {
            var target = await db.Sessions.SingleAsync(s => s.Id == sessionId);
            Assert.Equal(17, target.StartTime.Hour);
            Assert.Equal(10, target.StartTime.Minute);
            var row = await db.PlanLaunchTasks.SingleAsync(t => t.SessionId == sessionId);
            Assert.Equal(10, row.ActualMinutes);
            Assert.Equal("shaky", row.SelfFeedback);
        });
    }

    [Fact]
    public async Task Rollback_restores_the_original_task_when_the_untouched_replacement_was_deleted_by_the_user()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, courseIds) = await SetupPlanAsync(factory);
        var day = NextMonday();
        var originalSessionId = await SeedLaunchTaskAsync(factory, userId, courseIds["数学"], "数学", "math",
            day.AddHours(15), day.AddHours(16), "原有数学任务", "v4-launch-test-replace");

        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            action = "replace",
            targetSessionId = originalSessionId,
            course = "数学",
            subject = "math",
            topic = "替换后的数学任务",
            date = day.ToString("yyyy-MM-dd"),
            start = "15:00",
            minutes = 60,
            taskType = "practice",
        }));
        await ConfigureProviderAsync(client, provider);
        var asked = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = "把数学任务替换成新内容", RequestSchedule = true });
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var coach = (await asked.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        Assert.NotNull(coach.Proposal);
        Assert.True(coach.Proposal!.CanApply, string.Join("; ", coach.Proposal.Items.SelectMany(i => i.Errors)));
        var apply = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
        var applied = (await apply.Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        var replacementId = Assert.Single(applied.SessionIds);
        Assert.NotEqual(originalSessionId, replacementId);

        // The user removes the untouched replacement manually before rollback.
        await factory.WithDbAsync(async db =>
        {
            var replacement = await db.Sessions.SingleAsync(s => s.Id == replacementId);
            var row = await db.PlanLaunchTasks.FirstOrDefaultAsync(t => t.SessionId == replacementId);
            if (row is not null) db.PlanLaunchTasks.Remove(row);
            db.Sessions.Remove(replacement);
            await db.SaveChangesAsync();
        });

        var rollback = await client.PostAsJsonAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", new { });
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        var result = (await rollback.Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.True(result.RestoredCount >= 1, string.Join("；", result.KeptReasons));
        await factory.WithDbAsync(async db =>
        {
            var restored = await db.Sessions.SingleAsync(s => s.Topic == "原有数学任务");
            Assert.Equal(15, restored.StartTime.Hour);
            Assert.True(await db.PlanLaunchTasks.AnyAsync(t => t.TaskKey == "v4-launch-test-replace" && t.SessionId == restored.Id));
        });
    }

    [Fact]
    public async Task An_unknown_model_action_is_rejected_instead_of_silently_creating_a_new_task()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _) = await SetupPlanAsync(factory);
        var day = NextMonday();
        using var provider = new FakeOpenAiProvider(ActionReply(day, new
        {
            action = "cancel",
            course = "数学",
            subject = "math",
            topic = "模型想取消任务",
            date = day.ToString("yyyy-MM-dd"),
            start = "15:00",
            minutes = 60,
            taskType = "practice",
        }));
        await ConfigureProviderAsync(client, provider);

        var asked = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = "取消这条数学任务", RequestSchedule = true });
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var coach = (await asked.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        Assert.NotNull(coach.Proposal);
        var item = Assert.Single(coach.Proposal!.Items);
        Assert.False(item.Valid);
        Assert.False(coach.Proposal.CanApply);
        Assert.Contains(item.Errors, e => e.Contains("未知操作"));
        var apply = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId });
        Assert.Equal(HttpStatusCode.BadRequest, apply.StatusCode);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(0, await db.Sessions.CountAsync());
            Assert.Equal(0, await db.PlanLaunchTasks.CountAsync());
        });
    }
}
