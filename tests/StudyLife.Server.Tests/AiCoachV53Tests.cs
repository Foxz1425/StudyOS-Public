// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Auth;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// V5.3 AI teaching core: seven fixed roles, persistent conversations, per-role/per-user isolation,
/// budgeted context (real HTTP capture of the request body), one call per message, idempotent
/// summaries and the reused head-coach schedule draft. The fake provider is the same local
/// OpenAI-compatible server the V5.2 tests use; no provider is ever called for real.
/// </summary>
public class AiCoachV53Tests
{
    private const string DisplayName = "V53 student";

    private sealed class SmallBudgetFactory : CustomWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("AiContext:InputTokenBudget", "2600");
            builder.UseSetting("AiContext:HistoryTokenBudget", "500");
            builder.UseSetting("AiContext:MaxHistoryMessages", "8");
            base.ConfigureWebHost(builder);
        }
    }

    private static async Task<HttpClient> RegisterAsync(CustomWebApplicationFactory factory, string name, string? token = null)
    {
        // No shared cookie jar: WebApplicationFactory clients otherwise share cookies, and a
        // second registration would be treated as "link another device" to the first account
        // instead of creating a genuinely separate user.
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
        });
        // CustomWebApplicationFactory.ConfigureClient attaches the seeded test user's session
        // token to every new client; registration must be anonymous, so drop it first.
        client.DefaultRequestHeaders.Remove("X-Session-Token");
        using var passkey = new FakePasskey();
        var issued = await PasskeyHttp.RegisterAsync(factory, client, name, passkey);
        client.DefaultRequestHeaders.Add("X-Session-Token", token ?? issued);
        return client;
    }

    private static async Task<int> UserIdAsync(CustomWebApplicationFactory factory, string displayName) =>
        await factory.WithDbAsync(async db =>
            (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.DisplayName == displayName)).Id);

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

    /// <summary>All message contents of the last captured request, with JSON escapes decoded so
    /// Chinese prompts and instructions can be asserted literally.</summary>
    private static string LastRequestBodyText(FakeOpenAiProvider provider)
    {
        var raw = provider.Requests[^1];
        using var doc = JsonDocument.Parse(raw);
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
        HttpClient client, int sessionId, string content, bool schedule = false, string? clientMessageId = null)
    {
        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{sessionId}/messages",
            new AiCoachTurnRequestDto { Content = content, RequestSchedule = schedule, ClientMessageId = clientMessageId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AiCoachTurnResponseDto>())!;
    }

    private static async Task<int> SeedTaskAsync(
        CustomWebApplicationFactory factory, int userId, string subjectId, string courseName,
        string taskKey, string topic, string instructions, string assetKey = "m-v53-asset")
    {
        return await factory.WithDbAsync(async db =>
        {
            var start = DateTime.Today.AddDays(7).AddHours(15);
            var session = new StudySessionEntity
            {
                AuthUserId = userId,
                CourseId = 1,
                CourseName = courseName,
                CourseColor = "#4E79DE",
                StartTime = start,
                EndTime = start.AddMinutes(60),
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
                CourseId = 1,
                TaskType = "independent_practice",
                Instructions = instructions,
                CompletionEvidence = "独立完成并订正",
                StarterMinutes = 5,
                EntryState = "ready",
                AttemptState = "not_started",
                UpdatedAt = DateTime.Now,
            });
            db.PlanTaskAssets.Add(new PlanTaskAssetEntity
            {
                AuthUserId = userId,
                TaskKey = taskKey,
                SessionId = session.Id,
                AssetKey = assetKey,
                Role = "primary",
                SortOrder = 0,
            });
            db.PlanResourceAssets.Add(new PlanResourceAssetEntity
            {
                AuthUserId = userId,
                Key = assetKey,
                SubjectId = subjectId,
                DisplayName = "V5.3 测试资源",
                MediaKind = "practice",
                BindingState = "unbound",
                EvidenceState = "visible_label",
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
            return session.Id;
        });
    }

    private static DateTime FreeStudyDate(int daysAhead = 7)
    {
        var day = DateTime.Today.AddDays(daysAhead);
        while (day.DayOfWeek == DayOfWeek.Sunday) day = day.AddDays(1);
        return day.Date;
    }

    // ── roles and isolation ───────────────────────────────────────────────

    [Fact]
    public async Task The_seven_fixed_roles_are_served_and_only_the_head_coach_can_schedule()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);

        var roles = (await client.GetFromJsonAsync<List<AiCoachRoleDto>>("/api/ai/coaches"))!;
        Assert.Equal(7, roles.Count);
        Assert.Equal(
            new[] { "head_coach", "chinese", "math", "english", "physics", "chem", "bio" },
            roles.Select(r => r.Id).ToArray());
        Assert.Single(roles, r => r.CanSchedule);
        Assert.True(roles.Single(r => r.Id == "head_coach").CanSchedule);
        Assert.All(roles.Where(r => r.Id != "head_coach"), r => Assert.False(r.CanSchedule));
    }

    [Fact]
    public async Task A_math_session_never_sees_another_subjects_transcript_or_prompt()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("先把题目条件画出来，再列式。");
        await ConfigureProviderAsync(client, provider);

        var physics = await CreateSessionAsync(client, "physics");
        await SendAsync(client, physics.Id, "PHYSICS-ONLY-QUESTION-4711 电场中的粒子运动");

        var math = await CreateSessionAsync(client, "math");
        await SendAsync(client, math.Id, "这道三角函数的题怎么做？");

        var body = LastRequestBodyText(provider);
        Assert.Contains("数学老师", body);
        // The subject code is an internal identifier: the prompt uses the Chinese name only.
        Assert.DoesNotContain("math", body);
        Assert.DoesNotContain("PHYSICS-ONLY-QUESTION-4711", body);
        Assert.DoesNotContain("电场中的粒子运动", body);
        // The API key is sent as an Authorization header, never inside the JSON body.
        Assert.DoesNotContain("sk-test-mock-key", provider.Requests[^1]);
    }

    [Fact]
    public async Task Sessions_are_persisted_and_can_be_reloaded_with_their_messages()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("第一步先复习公式，第二步做两道同类题。");
        await ConfigureProviderAsync(client, provider);

        var session = await CreateSessionAsync(client, "math");
        await SendAsync(client, session.Id, "第一问");
        await SendAsync(client, session.Id, "第二问");

        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}"))!;
        Assert.Equal(4, detail.Messages.Count);
        Assert.Equal(["user", "assistant", "user", "assistant"], detail.Messages.Select(m => m.Author).ToArray());
        Assert.Equal("第一问", detail.Messages[0].Content);
        Assert.Equal(4, detail.Session.MessageCount);
        Assert.NotNull(detail.Messages[1].Context);
        Assert.True(detail.Messages[1].Context!.EstimatedInputTokens > 0);
    }

    [Fact]
    public async Task Another_user_cannot_read_or_continue_a_session()
    {
        using var factory = new CustomWebApplicationFactory();
        var owner = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("好的。");
        await ConfigureProviderAsync(owner, provider);
        var session = await CreateSessionAsync(owner, "math");
        await SendAsync(owner, session.Id, "我的私有问题");

        var intruder = await RegisterAsync(factory, "V53 intruder");
        Assert.Equal(2, await factory.WithDbAsync(async db => await db.AuthUsers.CountAsync()));
        var who = (await intruder.GetFromJsonAsync<WhoamiResponseDto>("/api/auth/whoami"))!;
        Assert.True(who.UserId != 1, $"intruder resolved to user {who.UserId}");
        var intruderSessions = (await intruder.GetFromJsonAsync<List<AiCoachSessionDto>>("/api/ai/sessions"))!;
        Assert.Empty(intruderSessions);
        Assert.Equal(HttpStatusCode.NotFound,
            (await intruder.GetAsync($"/api/ai/sessions/{session.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await intruder.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/messages",
                new AiCoachTurnRequestDto { Content = "偷看" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await intruder.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/feedback",
                new AiTeachingFeedbackRequestDto { Feedback = AiTeachingFeedback.Mastered })).StatusCode);
        Assert.Single(provider.Requests);
    }

    // ── task context and budget ──────────────────────────────────────────

    [Fact]
    public async Task A_session_opened_from_a_task_contains_that_tasks_instructions_and_resources()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var userId = await UserIdAsync(factory, DisplayName);
        await SeedTaskAsync(factory, userId, "math", "数学", "v4-launch-v53-task-01",
            "三角函数诊断", "TASK-STEP-8842 先做 6 道诊断题，再订正错题。");
        using var provider = new FakeOpenAiProvider("先独立完成诊断题。");
        await ConfigureProviderAsync(client, provider);

        var session = await CreateSessionAsync(client, "math", "v4-launch-v53-task-01");
        Assert.Equal("v4-launch-v53-task-01", session.TaskKey);
        Assert.Equal("三角函数诊断", session.Topic);
        await SendAsync(client, session.Id, "从哪里开始？");

        var body = LastRequestBodyText(provider);
        Assert.Contains("TASK-STEP-8842", body);
        Assert.Contains("V5.3 测试资源", body);
        Assert.DoesNotContain("m-v53-asset", body);
        Assert.Contains("三角函数诊断", body);
    }

    [Fact]
    public async Task The_students_three_level_feedback_reaches_the_subject_teacher_and_the_task()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var userId = await UserIdAsync(factory, DisplayName);
        var sessionId = await SeedTaskAsync(factory, userId, "chem", "化学", "v4-launch-v53-feedback-01",
            "化学平衡诊断", "TASK-STEP-9911 先做平衡常数计算。");

        var saved = await client.PutAsJsonAsync($"/api/studyplan/tasks/{sessionId}/record",
            new StudyTaskRecordRequestDto
            {
                ActualMinutes = 25,
                SelfFeedback = AiTeachingFeedback.Shaky,
                SelfNote = "SELF-NOTE-7788 平衡常数计算还不稳",
                Completed = true,
            });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var dayTask = (await saved.Content.ReadFromJsonAsync<StudyDayDto>())!.Tasks.Single(t => t.SessionId == sessionId);
        Assert.Equal(AiTeachingFeedback.Shaky, dayTask.SelfFeedback);

        using var provider = new FakeOpenAiProvider("先重做平衡常数计算。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "chem", "v4-launch-v53-feedback-01");
        await SendAsync(client, session.Id, "我还是不太会算平衡常数。");

        var body = LastRequestBodyText(provider);
        Assert.Contains("SELF-NOTE-7788", body);
        Assert.Contains("还不熟练", body);
        Assert.DoesNotContain("shaky", body);
        Assert.Contains("TASK-STEP-9911", body);
    }

    [Fact]
    public async Task A_long_conversation_is_trimmed_to_the_budget_while_the_raw_transcript_is_kept()
    {
        using var factory = new SmallBudgetFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("继续做下一组同类题。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");

        AiCoachTurnResponseDto? last = null;
        for (var i = 0; i < 8; i++)
        {
            last = await SendAsync(client, session.Id, $"第{i}轮：{new string('题', 500)}");
        }

        Assert.NotNull(last);
        Assert.True(last!.Context.EstimatedInputTokens <= 2600,
            $"estimated input {last.Context.EstimatedInputTokens} exceeded the budget");
        Assert.True(last.Context.HistoryMessagesOmitted > 0 || last.Context.Truncated);
        Assert.True(provider.Requests[^1].Length < 40_000, "request body was not bounded");

        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}"))!;
        Assert.Equal(16, detail.Messages.Count);
    }

    // ── one call per message, retries and summaries ──────────────────────

    [Fact]
    public async Task A_short_conversation_makes_exactly_one_model_call_per_message()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("先看定义，再做例题。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "english");

        await SendAsync(client, session.Id, "怎么背单词？");
        Assert.Single(provider.Requests);
        await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}");
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task A_retried_client_message_returns_the_stored_turn_without_a_second_call()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("同一个回答。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");

        var first = await SendAsync(client, session.Id, "同一道题", clientMessageId: "c-1");
        var second = await SendAsync(client, session.Id, "同一道题", clientMessageId: "c-1");

        Assert.Single(provider.Requests);
        Assert.Equal(first.AssistantMessage.Content, second.AssistantMessage.Content);
        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}"))!;
        Assert.Equal(2, detail.Messages.Count);
    }

    [Fact]
    public async Task Finishing_writes_one_idempotent_summary_and_never_a_mastery_record()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("先复习诱导公式，再做 3 道题。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");
        await SendAsync(client, session.Id, "三角函数总是符号搞错。");

        provider.ReplyContent = """
            {"topic":"三角函数的符号判断","weakPoints":["诱导公式符号易错","图像变换不熟"],"recommendations":["每天 10 道诱导公式口算","用单位圆复述符号规则"]}
            """;
        var finish = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/finish",
            new FinishAiCoachSessionRequestDto
            {
                Feedback = AiTeachingFeedback.Shaky,
                Note = "符号还是不稳",
                IncludeAiInference = true,
            });
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var summary = (await finish.Content.ReadFromJsonAsync<AiTeachingSummaryDto>())!;
        Assert.Equal(AiTeachingFeedback.Shaky, summary.StudentFeedback);
        Assert.Equal("ai", summary.Source);
        Assert.Contains("三角函数总是符号搞错。", summary.StudentQuestions);
        Assert.Contains("诱导公式符号易错", summary.AiWeakPoints);
        Assert.Contains(summary.Evidence, e => e.StartsWith("message:", StringComparison.Ordinal));
        var requestsAfterFinish = provider.Requests.Count;

        var again = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/finish",
            new FinishAiCoachSessionRequestDto
            {
                Feedback = AiTeachingFeedback.Shaky,
                Note = "符号还是不稳",
                IncludeAiInference = true,
            });
        var second = (await again.Content.ReadFromJsonAsync<AiTeachingSummaryDto>())!;
        Assert.Equal(summary.Id, second.Id);
        Assert.Equal(requestsAfterFinish, provider.Requests.Count);

        var mastery = await factory.WithDbAsync(async db => await db.MasteryRecords.CountAsync());
        var summaries = await factory.WithDbAsync(async db => await db.AiTeachingSummaries.CountAsync());
        Assert.Equal(0, mastery);
        Assert.Equal(1, summaries);
    }

    [Fact]
    public async Task Simplified_feedback_is_saved_without_any_extra_model_call()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("先读课文，再背 10 个词。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "english");
        await SendAsync(client, session.Id, "今天先学什么？");
        var callsAfterTurn = provider.Requests.Count;

        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/feedback",
            new AiTeachingFeedbackRequestDto
            {
                Feedback = AiTeachingFeedback.Mastered,
                Note = "单词会了",
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var summary = (await response.Content.ReadFromJsonAsync<AiTeachingSummaryDto>())!;
        Assert.Equal(AiTeachingFeedback.Mastered, summary.StudentFeedback);
        Assert.Equal("fallback", summary.Source);
        Assert.Empty(summary.AiWeakPoints);
        Assert.Equal(callsAfterTurn, provider.Requests.Count);
    }

    [Fact]
    public async Task The_head_coach_reads_summaries_and_not_the_full_subject_transcript()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("好，我们一步一步来。");
        await ConfigureProviderAsync(client, provider);

        var math = await CreateSessionAsync(client, "math");
        await SendAsync(client, math.Id, "TRANSCRIPT-PRIVATE-9012 我不会这个。");
        provider.ReplyContent = """
            {"topic":"函数单调性","weakPoints":["WEAKPOINT-CHAIN-4567 定义域先求"],"recommendations":["先练 5 道定义域题"]}
            """;
        var finish = await client.PostAsJsonAsync($"/api/ai/sessions/{math.Id}/finish",
            new FinishAiCoachSessionRequestDto
            {
                Feedback = AiTeachingFeedback.NotUnderstood,
                IncludeAiInference = true,
            });
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);

        var head = await CreateSessionAsync(client, "head_coach");
        await SendAsync(client, head.Id, "我现在最该补什么？");
        var body = LastRequestBodyText(provider);
        Assert.Contains("WEAKPOINT-CHAIN-4567", body);
        Assert.DoesNotContain("TRANSCRIPT-PRIVATE-9012", body);
    }

    [Fact]
    public async Task Only_the_head_coach_may_request_a_schedule_and_it_stays_a_draft()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("今天先做数学。");
        await ConfigureProviderAsync(client, provider);
        var math = await CreateSessionAsync(client, "math");

        var rejected = await client.PostAsJsonAsync($"/api/ai/sessions/{math.Id}/messages",
            new AiCoachTurnRequestDto { Content = "帮我排课", RequestSchedule = true });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task Without_a_configured_provider_the_question_is_kept_for_later()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var session = await CreateSessionAsync(client, "math");

        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/messages",
            new AiCoachTurnRequestDto { Content = "先记下我的问题：集合怎么学？" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}"))!;
        Assert.Single(detail.Messages);
        Assert.Equal("user", detail.Messages[0].Author);
        Assert.Contains("集合怎么学", detail.Messages[0].Content);
    }

    [Fact]
    public async Task A_provider_failure_keeps_the_question_and_stores_no_assistant_message()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var settings = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "http://127.0.0.1:1/v1",
            Model = "mock",
            ApiKey = "sk-test-mock-key",
            TimeoutSeconds = 5,
            Enabled = true,
            ConsentGiven = true,
        });
        Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        var session = await CreateSessionAsync(client, "math");

        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/messages",
            new AiCoachTurnRequestDto { Content = "服务商挂了也要保留这个问题" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}"))!;
        Assert.Single(detail.Messages);
        Assert.Equal("user", detail.Messages[0].Author);
        Assert.Contains("服务商挂了", detail.Messages[0].Content);
    }

    [Fact]
    public async Task An_invalid_summary_reply_falls_back_and_never_writes_mastery()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("先复习公式。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");
        await SendAsync(client, session.Id, "我不太会这个。");

        provider.ReplyContent = "这不是 JSON，模型跑偏了";
        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/finish",
            new FinishAiCoachSessionRequestDto
            {
                Feedback = AiTeachingFeedback.Shaky,
                IncludeAiInference = true,
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var summary = (await response.Content.ReadFromJsonAsync<AiTeachingSummaryDto>())!;
        Assert.Equal("fallback", summary.Source);
        Assert.Empty(summary.AiWeakPoints);
        Assert.Empty(summary.AiRecommendations);
        Assert.Equal(0, await factory.WithDbAsync(async db => await db.MasteryRecords.CountAsync()));
    }

    [Fact]
    public async Task A_head_coach_schedule_turn_creates_the_same_draft_change_set_as_the_existing_flow()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);

        var day = FreeStudyDate();
        using var provider = new FakeOpenAiProvider(JsonSerializer.Serialize(new
        {
            reply = "先补一节数学独立练习。",
            summary = "补一节数学",
            sessions = new[]
            {
                new
                {
                    action = "add",
                    course = "数学",
                    subject = "math",
                    topic = "三角函数图像补漏",
                    date = day.ToString("yyyy-MM-dd"),
                    start = "15:00",
                    minutes = 60,
                    taskType = "independent_practice",
                    instructions = "先看 10 分钟笔记，再做 6 道同类题。",
                    acceptance = "独立完成 6 题并对 5 题。",
                    mappingKeys = Array.Empty<string>(),
                    resources = Array.Empty<object>(),
                },
            },
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        }));
        await ConfigureProviderAsync(client, provider);

        var head = await CreateSessionAsync(client, "head_coach");
        var turn = await SendAsync(client, head.Id, "帮我加一节数学练习。", schedule: true);
        Assert.NotNull(turn.Proposal);
        Assert.True(turn.Proposal!.ChangeSetId > 0);
        var status = await factory.WithDbAsync(async db =>
            await db.AiChangeSets.Where(c => c.AuthUserId == 1 && c.Id == turn.Proposal.ChangeSetId)
                .Select(c => c.Status).SingleAsync());
        Assert.Equal("draft", status);
        var sessionsCreated = await factory.WithDbAsync(async db =>
            await db.Sessions.CountAsync(s => s.Topic == "三角函数图像补漏"));
        Assert.Equal(0, sessionsCreated);
    }
}
