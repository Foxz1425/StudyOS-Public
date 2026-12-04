// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// The V5.3.1 acceptance suite for personalised teaching and schedule handling:
/// the six historical scores and per-subject targets are actually in the prompt, the difference
/// between the reference score (historical), the historical best and the unknown current level is
/// explicit,
/// real learning feedback reaches the teacher, overdue-but-unstarted tasks can be deferred, Sunday
/// is plannable, duplicates are refused, an ordinary question never produces a proposal, and a
/// reply never leaks internal fields.
/// </summary>
public class AiScheduleIntentTests
{
    [Theory]
    [InlineData("把周四的英语调到 15:00", true)]
    [InlineData("帮我把物理顺延到明天晚上", true)]
    [InlineData("明天怎么安排", true)]
    [InlineData("排一节课", true)]
    [InlineData("再排两节数学", true)]
    [InlineData("帮我加一节数学练习", true)]
    [InlineData("明天学什么", true)]
    [InlineData("帮我排到明晚七点", true)]
    [InlineData("这周的课表帮我重新排一下", true)]
    [InlineData("我最近好累，数学怎么提分", false)]
    [InlineData("历史 378 分能上 620 吗", false)]
    [InlineData("帮我看看这周学得怎么样", false)]
    [InlineData("三角函数总是算错怎么办", false)]
    [InlineData("化学和生物的赋分是怎么回事", false)]
    [InlineData("", false)]
    public void The_intent_gate_only_accepts_explicit_schedule_requests(string message, bool expected) =>
        Assert.Equal(expected, AiScheduleIntent.HasExplicitIntent(message));
}

public class AiUserFacingTextTests
{
    [Fact]
    public void Internal_codes_and_task_ids_are_replaced_with_natural_chinese()
    {
        var cleaned = AiUserFacingText.Clean(
            "你的 selfFeedback 是 shaky，subject 是 math，任务 taskKey=v4-launch-2026-12-05-02 已顺延，" +
            "专题 math-map-03 的 binding 是 unbound。");

        Assert.Contains("还不熟练", cleaned);
        Assert.Contains("数学", cleaned);
        Assert.Contains("原有任务", cleaned);
        Assert.DoesNotContain("shaky", cleaned);
        Assert.DoesNotContain("selfFeedback", cleaned);
        Assert.DoesNotContain("math", cleaned);
        Assert.DoesNotContain("taskKey", cleaned);
        Assert.DoesNotContain("v4-launch-2026-12-05-02", cleaned);
        Assert.DoesNotContain("unbound", cleaned);
    }

    [Fact]
    public void A_json_answer_is_reduced_to_its_reply_and_code_fences_are_removed()
    {
        var cleaned = AiUserFacingText.Clean(
            "{\"reply\":\"先把错题重做一遍。\",\"sessions\":[],\"summary\":\"x\"}");
        Assert.Equal("先把错题重做一遍。", cleaned);

        var fenced = AiUserFacingText.Clean("先复习。\n```json\n{\"a\":1}\n```");
        Assert.Equal("先复习。", fenced.Trim());
    }

    [Fact]
    public void English_teaching_content_is_not_turned_into_chinese_field_labels()
    {
        const string text = "Write a summary of the passage, then practice reading it. The subject is math.";
        Assert.Equal(text, AiUserFacingText.Clean(text));
    }

    [Fact]
    public void Plain_chinese_is_not_changed()
    {
        const string text = "先做 6 道三角函数题，再订正错因；做完后告诉我正确率。";
        Assert.Equal(text, AiUserFacingText.Clean(text));
    }
}

public class AiLearningV531Tests
{
    private const string DisplayName = "V531 learning student";

    private static async Task<HttpClient> RegisterAsync(CustomWebApplicationFactory factory, string name = DisplayName)
    {
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
        });
        client.DefaultRequestHeaders.Remove("X-Session-Token");
        using var passkey = new FakePasskey();
        var token = await PasskeyHttp.RegisterAsync(factory, client, name, passkey);
        client.DefaultRequestHeaders.Add("X-Session-Token", token);
        return client;
    }

    private static async Task<int> UserIdAsync(CustomWebApplicationFactory factory, string name = DisplayName) =>
        await factory.WithDbAsync(async db =>
            (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.DisplayName == name)).Id);

    private static async Task ImportPlanAsync(HttpClient client)
    {
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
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

    private static string LastRequestBodyText(FakeOpenAiProvider provider)
    {
        using var doc = JsonDocument.Parse(provider.Requests[^1]);
        var sb = new StringBuilder();
        foreach (var message in doc.RootElement.GetProperty("messages").EnumerateArray())
            sb.AppendLine(message.GetProperty("content").GetString());
        return sb.ToString();
    }

    private static async Task<AiCoachSessionDto> CreateSessionAsync(HttpClient client, string roleId, string? taskKey = null)
    {
        var response = await client.PostAsJsonAsync("/api/ai/sessions", new CreateAiCoachSessionRequestDto
        {
            RoleId = roleId,
            TaskKey = taskKey,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AiCoachSessionDto>())!;
    }

    private static async Task<AiCoachTurnResponseDto> SendAsync(
        HttpClient client, int sessionId, string content, bool schedule = false)
    {
        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{sessionId}/messages",
            new AiCoachTurnRequestDto { Content = content, RequestSchedule = schedule });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AiCoachTurnResponseDto>())!;
    }

    private static async Task<int> SeedTaskAsync(
        CustomWebApplicationFactory factory, int userId, string subjectId, string courseName,
        string taskKey, string topic, DateTime start, int minutes,
        int? actualMinutes = null, string selfFeedback = "", string? selfNote = null,
        string? blocker = null, bool completed = false)
    {
        return await factory.WithDbAsync(async db =>
        {
            var session = new StudySessionEntity
            {
                AuthUserId = userId,
                CourseId = 1,
                CourseName = courseName,
                CourseColor = "#4E79DE",
                StartTime = start,
                EndTime = start.AddMinutes(minutes),
                Topic = topic,
                IsCompleted = completed,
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
                CourseId = 1,
                TaskType = "independent_practice",
                Instructions = "先独立做题，再订正。",
                CompletionEvidence = "独立完成并订正。",
                StarterMinutes = 5,
                EntryState = "ready",
                AttemptState = "not_started",
                ActualMinutes = actualMinutes,
                SelfFeedback = selfFeedback,
                SelfNote = selfNote,
                Blocker = blocker,
                CompletedAt = completed ? DateTime.Now : null,
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
            return session.Id;
        });
    }

    private static DateTime FreeStudyDate(int daysAhead = 9)
    {
        var day = DateTime.Today.AddDays(daysAhead);
        while (day.DayOfWeek == DayOfWeek.Sunday) day = day.AddDays(1);
        return day.Date;
    }

    private static string DeferReply(string targetKey, DateTime date, string start) =>
        JsonSerializer.Serialize(new
        {
            reply = "把原来的任务挪到新时间，内容不变。",
            summary = "顺延原任务",
            sessions = new[]
            {
                new
                {
                    action = "defer",
                    targetKey,
                    date = date.ToString("yyyy-MM-dd"),
                    start,
                    topic = "原任务",
                    reason = "原计划时间已经过去但没有执行，先顺延而不是新增。",
                },
            },
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });

    private static async Task<AiCoachResponseDto> CoachAsync(
        HttpClient client, string message, bool schedule = true)
    {
        var response = await client.PostAsJsonAsync("/api/ai/coach",
            new AiCoachRequestDto { Message = message, RequestSchedule = schedule });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
    }

    // ── 1/2/3: the head coach knows the student ───────────────────────────

    [Fact]
    public async Task The_head_coach_sees_all_six_scores_targets_and_the_historical_framing()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        using var provider = new FakeOpenAiProvider("先补数学和物理。");
        await ConfigureProviderAsync(client, provider);

        var head = await CreateSessionAsync(client, "head_coach");
        await SendAsync(client, head.Id, "不用我再介绍，你知道我六科考了多少分吗？");
        var body = LastRequestBodyText(provider);

        // All six historical reference scores - not only the 378 total.
        foreach (var score in new[] { "历史参考\":96", "历史参考\":58", "历史参考\":92", "历史参考\":34", "历史参考\":38", "历史参考\":60" })
            Assert.Contains(score, body);
        Assert.Contains("历史参考总分\":378", body);
        // Per-subject target and the deterministic point gap.
        Assert.Contains("高考\":129", body);      // math target
        Assert.Contains("提分空间\":71", body);    // 129 - 58
        // Historical vs current: the 430-460 level is history, the current level is unknown.
        Assert.Contains("430", body);
        Assert.Contains("不是当前水平", body);
        Assert.Contains("当前水平", body);
        Assert.Contains("还没有", body);
        // Score semantics: chemistry/biology raw vs scaled is unverified.
        Assert.Contains("赋分", body);
    }

    [Fact]
    public async Task The_head_coach_has_the_whole_week_with_per_day_capacity_including_sunday()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        using var provider = new FakeOpenAiProvider("按课表执行。");
        await ConfigureProviderAsync(client, provider);

        var head = await CreateSessionAsync(client, "head_coach");
        await SendAsync(client, head.Id, "这周整体怎么安排？");
        var body = LastRequestBodyText(provider);

        // The chat path carries the same week picture as the scheduling path: every day, with the
        // day's budget, what is already planned and what is still free.
        Assert.Contains("\"每天安排\"", body);
        Assert.Contains("\"预算分钟\":240", body);
        Assert.Contains("\"剩余分钟\"", body);
        // No fixed rest day: Sunday is a normal day and not dropped from the week.
        Assert.Contains("周日", body);
        Assert.DoesNotContain("周日休息", body);
        Assert.Contains("无固定休息日", body);
    }

    // ── 4: each subject teacher reads its own record ──────────────────────

    [Fact]
    public async Task A_subject_teacher_sees_its_own_score_and_target_only()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        using var provider = new FakeOpenAiProvider("先补基础。");
        await ConfigureProviderAsync(client, provider);

        var math = await CreateSessionAsync(client, "math");
        await SendAsync(client, math.Id, "我数学到底差在哪？");
        var mathBody = LastRequestBodyText(provider);

        Assert.Contains("历史参考\":58", mathBody);
        Assert.Contains("高考\":129", mathBody);
        Assert.Contains("本科成绩与目标", mathBody);
        // Another subject's score must not be in the maths teacher's prompt.
        Assert.DoesNotContain("历史参考\":34", mathBody);

        var physics = await CreateSessionAsync(client, "physics");
        await SendAsync(client, physics.Id, "物理从哪里开始？");
        var physicsBody = LastRequestBodyText(provider);
        Assert.Contains("历史参考\":34", physicsBody);
        Assert.Contains("高考\":72", physicsBody);
        Assert.DoesNotContain("历史参考\":58", physicsBody);
    }

    // ── 5: real learning feedback changes the teaching context ────────────

    [Fact]
    public async Task The_students_own_feedback_and_blocker_reach_the_subject_teacher()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        var userId = await UserIdAsync(factory);
        var day = DateTime.Today.AddDays(-14);
        var sessionId = await SeedTaskAsync(factory, userId, "chem", "化学", "v4-launch-v531-feedback-01",
            "化学平衡计算", day.AddHours(15), 45);
        var saved = await client.PutAsJsonAsync($"/api/studyplan/tasks/{sessionId}/record",
            new StudyTaskRecordRequestDto
            {
                ActualMinutes = 25,
                CorrectCount = 3,
                TotalCount = 8,
                Blocker = "BLOCKER-5544 平衡常数单位总算错",
                SelfFeedback = AiTeachingFeedback.Shaky,
                SelfNote = "NOTE-2211 计算时总丢单位",
                Completed = false,
            });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        using var provider = new FakeOpenAiProvider("先把单位换算单独练 10 分钟。");
        await ConfigureProviderAsync(client, provider);
        var chem = await CreateSessionAsync(client, "chem");
        await SendAsync(client, chem.Id, "我还是不会算平衡常数。");
        var body = LastRequestBodyText(provider);

        Assert.Contains("还不熟练", body);
        Assert.Contains("BLOCKER-5544", body);
        Assert.Contains("NOTE-2211", body);
        Assert.Contains("3", body);
        Assert.Contains("8", body);
    }

    // ── 6/7/9: deferring an overdue task does not double count, and the flow is reversible ──

    [Fact]
    public async Task An_overdue_unstarted_task_is_deferred_and_not_counted_twice()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        var userId = await UserIdAsync(factory);
        var target = DateTime.Today.AddDays(-1).AddHours(15);
        var sessionId = await SeedTaskAsync(factory, userId, "english", "英语", "v4-launch-v531-defer-01",
            "词汇与句型复习", target, 60);
        var newStart = FreeStudyDate().AddHours(17);

        // The old slot is in the past; the task was never started and has no record, so a defer is
        // the legal action (replacing its content is not).
        using var provider = new FakeOpenAiProvider(DeferReply("v4-launch-v531-defer-01", newStart.Date, "17:00"));
        await ConfigureProviderAsync(client, provider);

        var coach = await CoachAsync(client, "昨天英语没做，帮我顺延到明天下午五点");
        Assert.NotNull(coach.Proposal);
        var item = Assert.Single(coach.Proposal!.Items);
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        Assert.Equal("defer", item.Action);
        Assert.Contains(item.Changes, change => change.Contains("原计划时间已过", StringComparison.Ordinal));
        Assert.Contains("顺延", item.Changes[0]);
        // The moved task frees its old slot: the day total is the task's 60 minutes, not 120.
        var load = Assert.Single(coach.Proposal.DayLoads);
        Assert.Equal(60, load.PlannedMinutes);
        Assert.Equal(60, load.TotalMinutes);

        var apply = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = coach.Proposal.ChangeSetId });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
        await factory.WithDbAsync(async db =>
        {
            var moved = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            Assert.Equal(newStart, moved.StartTime);
            var daySessions = await db.Sessions.AsNoTracking()
                .Where(s => s.AuthUserId == userId && s.StartTime >= newStart.Date && s.StartTime < newStart.Date.AddDays(1))
                .ToListAsync();
            Assert.Single(daySessions);
            Assert.Equal(60, (int)(daySessions[0].EndTime - daySessions[0].StartTime).TotalMinutes);
        });

        var rollback = await client.PostAsync($"/api/ai/schedule/{coach.Proposal.ChangeSetId}/rollback", null);
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        var rollbackResult = (await rollback.Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.Equal(1, rollbackResult.RestoredCount);
        await factory.WithDbAsync(async db =>
        {
            var restored = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            Assert.Equal(target, restored.StartTime);
        });
    }

    [Fact]
    public async Task Replacing_a_task_past_its_planned_time_is_refused_but_defer_is_allowed()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        var userId = await UserIdAsync(factory);
        await ImportPlanAsync(client);
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var profileId = overview.PlanProfileId;

        var target = DateTime.Today.AddDays(-2).AddHours(15);
        var sessionId = await SeedTaskAsync(factory, userId, "english", "英语", "v4-launch-v531-replace-01",
            "英语阅读", target, 45);

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        var replace = new List<ScheduleProposalItemDto>
        {
            new() { Action = "replace", TargetSessionId = sessionId, Topic = "新内容", Start = FreeStudyDate().AddHours(15), Minutes = 45 },
        };
        await validator.ValidateAsync(userId, profileId, replace);
        Assert.False(replace[0].Valid);
        Assert.Contains(replace[0].Errors, e => e.Contains("只能顺延", StringComparison.Ordinal));

        var defer = new List<ScheduleProposalItemDto>
        {
            new() { Action = "defer", TargetSessionId = sessionId, Start = FreeStudyDate().AddHours(15) },
        };
        await validator.ValidateAsync(userId, profileId, defer);
        Assert.True(defer[0].Valid, string.Join("; ", defer[0].Errors));
    }

    [Fact]
    public async Task The_same_task_cannot_be_added_twice_on_the_same_day()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        var userId = await UserIdAsync(factory);
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var day = FreeStudyDate();
        var mathId = overview.Subjects.Single(s => s.Name == "数学").CourseId;
        await SeedTaskAsync(factory, userId, "math", "数学", "v4-launch-v531-dup-01",
            "三角函数图像", day.AddHours(15), 60);

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        var items = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, CourseName = "数学", Topic = "三角函数图像", Start = day.AddHours(19), Minutes = 60 },
        };
        await validator.ValidateAsync(userId, overview.PlanProfileId, items);

        Assert.False(items[0].Valid);
        Assert.Contains(items[0].Errors, e => e.Contains("不要重复添加", StringComparison.Ordinal));
    }

    // ── 8: Sunday is a normal day ─────────────────────────────────────────

    [Fact]
    public async Task The_scheduling_context_shows_sunday_as_a_normal_day()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        using var provider = new FakeOpenAiProvider(JsonSerializer.Serialize(new
        {
            reply = "先按课表执行。",
            summary = "",
            sessions = Array.Empty<object>(),
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        }));
        await ConfigureProviderAsync(client, provider);

        var coach = await CoachAsync(client, "这周的安排看一下", false);
        var body = LastRequestBodyText(provider);
        Assert.Contains("\"rest\":false", body);
        Assert.DoesNotContain("\"rest\":true", body);
        // A Sunday appears in the ten-day calendar as a normal day with the normal budget.
        Assert.Contains("周日", body);
        Assert.Contains("\"restDay\":\"none\"", body);
        Assert.Null(coach.Proposal);
    }

    // ── 10: ordinary consultation never creates a proposal ────────────────

    [Fact]
    public async Task An_ordinary_question_with_the_schedule_switch_on_is_still_just_an_answer()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        using var provider = new FakeOpenAiProvider("先睡够，再把数学基础题做 20 分钟。");
        await ConfigureProviderAsync(client, provider);

        var head = await CreateSessionAsync(client, "head_coach");
        var turn = await SendAsync(client, head.Id, "我最近好累，数学一直提不上来，怎么办？", schedule: true);

        Assert.Null(turn.Proposal);
        Assert.Contains("按普通咨询回答", turn.AssistantMessage.Content);
        Assert.Equal(0, await factory.WithDbAsync(async db => await db.AiChangeSets.CountAsync()));
        // The model was invoked as a consultation (the scheduling prompt forces sessions, so this
        // also proves the turn went through the teaching path).
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task An_explicit_schedule_request_still_produces_a_draft()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        using var provider = new FakeOpenAiProvider(JsonSerializer.Serialize(new
        {
            reply = "明晚加一节数学练习。",
            summary = "加一节数学",
            sessions = new[]
            {
                new
                {
                    action = "add",
                    course = "数学",
                    subject = "math",
                    topic = "三角函数独立练习",
                    date = FreeStudyDate().ToString("yyyy-MM-dd"),
                    start = "19:00",
                    minutes = 45,
                    taskType = "independent_practice",
                    instructions = "先做 6 道同类题，再订正。",
                    acceptance = "独立完成并订正。",
                    reason = "数学离目标分差最大，先加基础练习。",
                },
            },
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        }));
        await ConfigureProviderAsync(client, provider);

        var head = await CreateSessionAsync(client, "head_coach");
        var turn = await SendAsync(client, head.Id, "帮我把数学练习排到明晚七点", schedule: true);

        Assert.NotNull(turn.Proposal);
        var item = Assert.Single(turn.Proposal!.Items);
        Assert.True(item.Valid, string.Join("; ", item.Errors));
        Assert.Contains("基础练习", item.Reason);
        Assert.NotEmpty(turn.Proposal.DayLoads);
        Assert.Equal(item.Minutes, turn.Proposal.DayLoads[0].PlannedMinutes);
        Assert.Equal(45, turn.Proposal.DayLoads[0].TotalMinutes);
    }

    // ── 11: missing data is reported honestly ─────────────────────────────

    [Fact]
    public async Task Without_a_plan_the_coach_says_the_data_is_missing_instead_of_inventing_it()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        using var provider = new FakeOpenAiProvider("还没有你的成绩记录，先导入计划并做一次检测。");
        await ConfigureProviderAsync(client, provider);

        var head = await CreateSessionAsync(client, "head_coach");
        await SendAsync(client, head.Id, "我的六科成绩是多少？");
        var body = LastRequestBodyText(provider);

        Assert.Contains("还没有任何考试成绩记录", body);
        Assert.Contains("\"历史参考总分\":0", body);
        Assert.Contains("当前水平", body);
    }

    // ── reply sanitising end to end ───────────────────────────────────────

    [Fact]
    public async Task A_reply_that_echoes_internal_fields_is_stored_as_natural_chinese()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory);
        await ImportPlanAsync(client);
        using var provider = new FakeOpenAiProvider(
            "你的 selfFeedback=shaky，subject=math，任务 taskKey=v4-launch-2026-12-05-02 需要重做。");
        await ConfigureProviderAsync(client, provider);

        var math = await CreateSessionAsync(client, "math");
        var turn = await SendAsync(client, math.Id, "接下来做什么？");
        var content = turn.AssistantMessage.Content;

        Assert.Contains("还不熟练", content);
        Assert.Contains("数学", content);
        Assert.Contains("原有任务", content);
        Assert.DoesNotContain("shaky", content);
        Assert.DoesNotContain("taskKey", content);
        Assert.DoesNotContain("v4-launch", content);
        // The stored transcript is the cleaned text, not the raw model output.
        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"api/ai/sessions/{math.Id}"))!;
        Assert.Equal(content, detail.Messages[^1].Content);
    }
}
