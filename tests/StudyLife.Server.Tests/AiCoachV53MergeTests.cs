// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// V5.3 merge-gate fixes: scheduling requests carry balanced teaching summaries inside an
/// independent budget, failed messages can be retried with the same client id without duplicate
/// rows or calls, finish is single-call/single-row under concurrency, history is paged, summaries
/// regenerate only when new evidence exists, export/import round-trips the three AI tables, and
/// subject contexts no longer leak another subject's mastery or a mismatched task.
/// </summary>
public class AiCoachV53MergeTests
{
    private const string DisplayName = "V53 merge student";

    private sealed class SmallSummaryFactory : CustomWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("AiContext:MaxSummaries", "2");
            base.ConfigureWebHost(builder);
        }
    }

    private sealed class TinyRequestFactory : CustomWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("AiContext:MaxRequestChars", "1200");
            base.ConfigureWebHost(builder);
        }
    }

    private static async Task<HttpClient> RegisterAsync(CustomWebApplicationFactory factory, string name)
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

    private static async Task<int> UserIdAsync(CustomWebApplicationFactory factory, string name) =>
        await factory.WithDbAsync(async db =>
            (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.DisplayName == name)).Id);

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
        HttpClient client, int sessionId, string content, bool schedule = false, string? clientMessageId = null)
    {
        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{sessionId}/messages",
            new AiCoachTurnRequestDto { Content = content, RequestSchedule = schedule, ClientMessageId = clientMessageId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AiCoachTurnResponseDto>())!;
    }

    private static async Task<AiTeachingSummaryDto> FinishAsync(
        HttpClient client, int sessionId, string feedback = AiTeachingFeedback.Shaky, bool ai = true)
    {
        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{sessionId}/finish",
            new FinishAiCoachSessionRequestDto { Feedback = feedback, IncludeAiInference = ai });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AiTeachingSummaryDto>())!;
    }

    private static async Task<int> SeedTaskAsync(
        CustomWebApplicationFactory factory, int userId, string subjectId, string courseName,
        string taskKey, string topic, string instructions)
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
                CompletionEvidence = "独立完成",
                StarterMinutes = 5,
                EntryState = "ready",
                AttemptState = "not_started",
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

    private static string ScheduleReply(DateTime day, string topic = "三角函数图像补漏") =>
        JsonSerializer.Serialize(new
        {
            reply = "先补一节数学练习。",
            summary = "补一节数学",
            sessions = new[]
            {
                new
                {
                    action = "add",
                    course = "数学",
                    subject = "math",
                    topic,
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
        });

    private static string SummaryReply(string topic, string weakPoint) =>
        JsonSerializer.Serialize(new { topic, weakPoints = new[] { weakPoint }, recommendations = new[] { "明天复习 10 分钟" } });

    // ── scheduling: summaries + budget + full draft→apply→rollback ────────
    [Fact]
    public async Task Scheduling_request_carries_teaching_summaries_and_the_draft_applies_and_rolls_back()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync("/api/studyplan/import/apply",
                new PlanImportApplyRequestDto { SeedHash = preview.SeedHash })).StatusCode);

        using var provider = new FakeOpenAiProvider("先复习公式。");
        await ConfigureProviderAsync(client, provider);
        var math = await CreateSessionAsync(client, "math");
        await SendAsync(client, math.Id, "三角函数总出错。");
        provider.ReplyContent = SummaryReply("三角函数符号", "SCHED-SUMMARY-7788 诱导公式符号");
        var summary = await FinishAsync(client, math.Id, AiTeachingFeedback.Shaky);
        Assert.Equal("ai", summary.Source);

        var head = await CreateSessionAsync(client, "head_coach");
        provider.ReplyContent = ScheduleReply(FreeStudyDate());
        var turn = await SendAsync(client, head.Id, "帮我加一节数学练习。", schedule: true);
        var body = LastRequestBodyText(provider);
        Assert.Contains("SCHED-SUMMARY-7788", body);
        Assert.Contains("还不熟练", body);
        Assert.DoesNotContain("shaky", body);
        Assert.DoesNotContain("sk-test-mock-key", provider.Requests[^1]);
        Assert.NotNull(turn.Proposal);
        Assert.True(turn.Proposal!.ChangeSetId > 0);

        var applied = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = turn.Proposal.ChangeSetId, ConfirmShortWeek = true });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        var applyResult = (await applied.Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.True(applyResult.AppliedCount > 0);
        Assert.True(await factory.WithDbAsync(async db =>
            await db.Sessions.CountAsync(s => s.Topic == "三角函数图像补漏")) > 0);

        var rolledBack = await client.PostAsync($"/api/ai/schedule/{turn.Proposal.ChangeSetId}/rollback", null);
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        var rollback = (await rolledBack.Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.True(rollback.RemovedCount > 0);
        Assert.Equal(0, await factory.WithDbAsync(async db =>
            await db.Sessions.CountAsync(s => s.Topic == "三角函数图像补漏")));
    }

    [Fact]
    public async Task A_too_large_scheduling_request_is_rejected_without_calling_the_model()
    {
        using var factory = new TinyRequestFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        using var provider = new FakeOpenAiProvider(ScheduleReply(FreeStudyDate()));
        await ConfigureProviderAsync(client, provider);
        var head = await CreateSessionAsync(client, "head_coach");

        var response = await client.PostAsJsonAsync($"/api/ai/sessions/{head.Id}/messages",
            new AiCoachTurnRequestDto { Content = "排一周的课", RequestSchedule = true });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(provider.Requests);
    }

    // ── retry / concurrency ───────────────────────────────────────────────
    [Fact]
    public async Task A_failed_message_can_be_retried_with_the_same_client_id_without_duplicate_rows_or_calls()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var session = await CreateSessionAsync(client, "math");
        const string content = "配置好后直接重试这个问题";

        var failed = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/messages",
            new AiCoachTurnRequestDto { Content = content, ClientMessageId = "retry-1" });
        Assert.Equal(HttpStatusCode.Forbidden, failed.StatusCode);
        var detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}"))!;
        Assert.Single(detail.Messages);
        Assert.Equal("failed", detail.Messages[0].Status);
        // The id is exposed so a reloaded client can retry the stored question without re-typing it.
        Assert.Equal("retry-1", detail.Messages[0].ClientMessageId);

        using var provider = new FakeOpenAiProvider("现在可以回答了。");
        await ConfigureProviderAsync(client, provider);
        var retried = await client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/messages",
            new AiCoachTurnRequestDto { Content = "", ClientMessageId = "retry-1" });
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Single(provider.Requests);

        detail = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>($"/api/ai/sessions/{session.Id}"))!;
        Assert.Equal(2, detail.Messages.Count);
        Assert.Equal(content, detail.Messages[0].Content);
        Assert.Equal("completed", detail.Messages[0].Status);
        Assert.Equal("assistant", detail.Messages[1].Author);
    }

    [Fact]
    public async Task Concurrent_submissions_of_the_same_client_message_call_the_model_once()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("只回答一次。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");

        var dto = new AiCoachTurnRequestDto { Content = "并发问题", ClientMessageId = "same-1" };
        var responses = await Task.WhenAll(
            client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/messages", dto),
            client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/messages", dto));

        var responseText = string.Join(" || ", await Task.WhenAll(responses.Select(async r =>
            $"{r.StatusCode}:{await r.Content.ReadAsStringAsync()}")));
        var userCount = await factory.WithDbAsync(async db =>
            await db.AiCoachMessages.CountAsync(m => m.Author == "user"));
        var allCount = await factory.WithDbAsync(async db => await db.AiCoachMessages.CountAsync());
        Assert.True(provider.Requests.Count == 1,
            $"provider={provider.Requests.Count} users={userCount} all={allCount} responses={responseText}");
        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.OK);
    }

    [Fact]
    public async Task Two_concurrent_finishes_do_not_consume_the_summary_call_twice()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("先复习公式。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");
        await SendAsync(client, session.Id, "三角函数的题怎么做？");
        var callsBefore = provider.Requests.Count;
        provider.ReplyContent = SummaryReply("三角函数", "符号易错");

        var dto = new FinishAiCoachSessionRequestDto { Feedback = AiTeachingFeedback.Shaky, IncludeAiInference = true };
        var responses = await Task.WhenAll(
            client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/finish", dto),
            client.PostAsJsonAsync($"/api/ai/sessions/{session.Id}/finish", dto));

        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(callsBefore + 1, provider.Requests.Count);
        Assert.Equal(1, await factory.WithDbAsync(async db => await db.AiTeachingSummaries.CountAsync()));
    }

    // ── summaries: regeneration, feedback→finish, balance ─────────────────
    [Fact]
    public async Task A_summary_regenerates_only_after_new_evidence_and_feedback_finish_stays_one_call()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("第一步先复习。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");
        await SendAsync(client, session.Id, "第一问");

        provider.ReplyContent = SummaryReply("主题一", "薄弱点一");
        var first = await FinishAsync(client, session.Id);
        var callsAfterFirst = provider.Requests.Count;
        var second = await FinishAsync(client, session.Id);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(callsAfterFirst, provider.Requests.Count);

        await SendAsync(client, session.Id, "第二问，新证据");
        provider.ReplyContent = SummaryReply("主题一（更新）", "薄弱点二");
        var third = await FinishAsync(client, session.Id);
        Assert.Equal(first.Id, third.Id);
        Assert.Equal(callsAfterFirst + 2, provider.Requests.Count);
        Assert.True(third.LastSummarizedMessageId > first.LastSummarizedMessageId);
        Assert.Contains("薄弱点二", third.AiWeakPoints);

        // feedback → finish: the deterministic feedback row is upgraded exactly once.
        var english = await CreateSessionAsync(client, "english");
        await SendAsync(client, english.Id, "英语怎么补？");
        var feedback = await client.PostAsJsonAsync($"/api/ai/sessions/{english.Id}/feedback",
            new AiTeachingFeedbackRequestDto { Feedback = AiTeachingFeedback.Mastered });
        var feedbackSummary = (await feedback.Content.ReadFromJsonAsync<AiTeachingSummaryDto>())!;
        Assert.Equal("fallback", feedbackSummary.Source);
        var callsBeforeRepeat = provider.Requests.Count;
        var repeated = await client.PostAsJsonAsync($"/api/ai/sessions/{english.Id}/feedback",
            new AiTeachingFeedbackRequestDto { Feedback = AiTeachingFeedback.Mastered });
        var repeatedSummary = (await repeated.Content.ReadFromJsonAsync<AiTeachingSummaryDto>())!;
        Assert.Equal(feedbackSummary.Id, repeatedSummary.Id);
        Assert.Equal(callsBeforeRepeat, provider.Requests.Count);
        var callsBeforeUpgrade = provider.Requests.Count;
        provider.ReplyContent = SummaryReply("英语词汇", "词汇量不足");
        var upgraded = await FinishAsync(client, english.Id, AiTeachingFeedback.Mastered);
        Assert.Equal(feedbackSummary.Id, upgraded.Id);
        Assert.Equal("ai", upgraded.Source);
        Assert.Equal(callsBeforeUpgrade + 1, provider.Requests.Count);
        var again = await FinishAsync(client, english.Id, AiTeachingFeedback.Mastered);
        Assert.Equal(callsBeforeUpgrade + 1, provider.Requests.Count);
        Assert.Equal(upgraded.Id, again.Id);
    }

    [Fact]
    public async Task The_head_coach_summary_slice_stays_balanced_across_subjects()
    {
        using var factory = new SmallSummaryFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("好的。");
        await ConfigureProviderAsync(client, provider);

        for (var i = 0; i < 3; i++)
        {
            var math = await CreateSessionAsync(client, "math");
            await SendAsync(client, math.Id, $"数学第 {i} 问");
            provider.ReplyContent = SummaryReply($"数学主题{i}", $"MATH-WEAK-{i}");
            await FinishAsync(client, math.Id);
        }
        var physics = await CreateSessionAsync(client, "physics");
        await SendAsync(client, physics.Id, "物理第一问");
        provider.ReplyContent = SummaryReply("物理电场", "PHYS-WEAK-9999");
        await FinishAsync(client, physics.Id);

        var head = await CreateSessionAsync(client, "head_coach");
        await SendAsync(client, head.Id, "我现在最该补什么？");
        var body = LastRequestBodyText(provider);
        Assert.Contains("PHYS-WEAK-9999", body);
        Assert.Contains("MATH-WEAK-", body);
    }

    // ── pagination ────────────────────────────────────────────────────────
    [Fact]
    public async Task Sessions_and_messages_are_paged_without_losing_history()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        using var provider = new FakeOpenAiProvider("继续。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math");
        await SendAsync(client, session.Id, "一");
        await SendAsync(client, session.Id, "二");
        await SendAsync(client, session.Id, "三");

        var page1 = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>(
            $"/api/ai/sessions/{session.Id}?limit=2"))!;
        Assert.Equal(2, page1.Messages.Count);
        Assert.True(page1.HasMore);
        Assert.NotNull(page1.NextBeforeSequence);
        Assert.Equal(new[] { "user", "assistant" }, page1.Messages.Select(m => m.Author).ToArray());

        var page2 = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>(
            $"/api/ai/sessions/{session.Id}?limit=2&beforeSequence={page1.NextBeforeSequence}"))!;
        Assert.Equal(2, page2.Messages.Count);
        Assert.DoesNotContain(page2.Messages, m => page1.Messages.Any(p => p.Id == m.Id));
        var page3 = (await client.GetFromJsonAsync<AiCoachSessionDetailDto>(
            $"/api/ai/sessions/{session.Id}?limit=2&beforeSequence={page2.NextBeforeSequence}"))!;
        Assert.Equal(2, page3.Messages.Count);
        Assert.False(page3.HasMore);

        var second = await CreateSessionAsync(client, "english");
        var firstPage = (await client.GetFromJsonAsync<List<AiCoachSessionDto>>("/api/ai/sessions?limit=1"))!;
        Assert.Single(firstPage);
        Assert.Equal(second.Id, firstPage[0].Id);
        var secondPage = (await client.GetFromJsonAsync<List<AiCoachSessionDto>>("/api/ai/sessions?offset=1&limit=1"))!;
        Assert.Single(secondPage);
        Assert.Equal(session.Id, secondPage[0].Id);
    }

    // ── subject isolation / task validation ──────────────────────────────
    [Fact]
    public async Task A_subject_coach_does_not_receive_another_subjects_mastery_and_a_mismatched_task_is_rejected()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var userId = await UserIdAsync(factory, DisplayName);
        await factory.WithDbAsync(async db =>
        {
            db.MasteryRecords.Add(new MasteryRecordEntity
            {
                AuthUserId = userId,
                CourseId = 1,
                CourseName = "数学",
                Topic = "MATH-MASTERY-777",
                Level = "L2",
                Evidence = "独立检测",
                AssessedAt = DateTime.Now,
                Source = "manual",
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now,
            });
            db.MasteryRecords.Add(new MasteryRecordEntity
            {
                AuthUserId = userId,
                CourseId = 2,
                CourseName = "物理",
                Topic = "PHYS-MASTERY-888",
                Level = "L2",
                Evidence = "独立检测",
                AssessedAt = DateTime.Now,
                Source = "manual",
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
        });
        using var provider = new FakeOpenAiProvider("先看定义。");
        await ConfigureProviderAsync(client, provider);
        var math = await CreateSessionAsync(client, "math");
        await SendAsync(client, math.Id, "数学怎么补？");
        var body = LastRequestBodyText(provider);
        Assert.Contains("MATH-MASTERY-777", body);
        Assert.DoesNotContain("PHYS-MASTERY-888", body);

        await SeedTaskAsync(factory, userId, "physics", "物理", "v4-launch-v53-physics-01",
            "物理任务", "PHYS-TASK-1");
        var mismatch = await client.PostAsJsonAsync("/api/ai/sessions", new CreateAiCoachSessionRequestDto
        {
            RoleId = "math",
            TaskKey = "v4-launch-v53-physics-01",
        });
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);

        var intruder = await RegisterAsync(factory, "V53 merge intruder");
        var foreign = await intruder.PostAsJsonAsync("/api/ai/sessions", new CreateAiCoachSessionRequestDto
        {
            RoleId = "physics",
            TaskKey = "v4-launch-v53-physics-01",
        });
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    // ── export / import round-trip ───────────────────────────────────────
    [Fact]
    public async Task Export_and_import_round_trip_preserves_sessions_messages_summaries_and_remaps_ids()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var userId = await UserIdAsync(factory, DisplayName);
        var taskSessionId = await SeedTaskAsync(factory, userId, "math", "数学", "v4-launch-v53-export-01",
            "导出任务", "EXPORT-TASK-1");
        using var provider = new FakeOpenAiProvider("先复习公式。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math", "v4-launch-v53-export-01");
        await SendAsync(client, session.Id, "导出这个会话");
        provider.ReplyContent = SummaryReply("导出主题", "EXPORT-WEAK-1");
        await FinishAsync(client, session.Id);

        var exportJson = await client.GetStringAsync("/api/backup/export");
        Assert.DoesNotContain("sk-test-mock-key", exportJson, StringComparison.Ordinal);
        using var exportDoc = JsonDocument.Parse(exportJson);
        var ai = exportDoc.RootElement.GetProperty("aiTeaching");
        Assert.Equal(1, ai.GetProperty("sessions").GetArrayLength());
        Assert.Equal(2, ai.GetProperty("messages").GetArrayLength());
        Assert.Equal(1, ai.GetProperty("summaries").GetArrayLength());

        var import = await client.PostAsync("/api/backup/import-json",
            new StringContent(exportJson, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var state = await factory.WithDbAsync(async db =>
        {
            var aiSession = await db.AiCoachSessions.AsNoTracking().SingleAsync();
            var messages = await db.AiCoachMessages.AsNoTracking().OrderBy(m => m.Sequence).ToListAsync();
            var summary = await db.AiTeachingSummaries.AsNoTracking().SingleAsync();
            var calendar = await db.Sessions.AsNoTracking().SingleAsync(s => s.Topic == "导出任务");
            var task = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.TaskKey == "v4-launch-v53-export-01");
            return new { aiSession, messages, summary, calendar, task };
        });
        Assert.Equal("v4-launch-v53-export-01", state.aiSession.TaskKey);
        Assert.Equal(state.calendar.Id, state.aiSession.CalendarSessionId);
        Assert.Equal(state.aiSession.Id, state.messages.Single(m => m.Author == "user").AiCoachSessionId);
        Assert.Equal(state.aiSession.Id, state.summary.AiCoachSessionId);
        Assert.Equal($"{state.aiSession.Id}:v4-launch-v53-export-01", state.summary.IdempotencyKey);
        Assert.Equal(state.messages.Max(m => m.Id), state.summary.LastSummarizedMessageId);
        Assert.Equal(state.task.SessionId, state.calendar.Id);
        Assert.Equal(2, state.aiSession.MessageCount);
        Assert.NotEqual(taskSessionId, state.calendar.Id);
    }

    [Fact]
    public async Task An_old_backup_without_the_ai_block_keeps_conversations_and_clears_dangling_anchors()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await RegisterAsync(factory, DisplayName);
        var userId = await UserIdAsync(factory, DisplayName);
        await SeedTaskAsync(factory, userId, "math", "数学", "v4-launch-v53-legacy-01", "旧任务", "LEGACY-TASK-1");
        using var provider = new FakeOpenAiProvider("好的。");
        await ConfigureProviderAsync(client, provider);
        var session = await CreateSessionAsync(client, "math", "v4-launch-v53-legacy-01");
        await SendAsync(client, session.Id, "旧备份兼容");

        var root = JsonNode.Parse(await client.GetStringAsync("/api/backup/export"))!.AsObject();
        root.Remove("aiTeaching");
        var import = await client.PostAsync("/api/backup/import-json",
            new StringContent(root.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var ai = await factory.WithDbAsync(async db => await db.AiCoachSessions.AsNoTracking().SingleAsync());
        Assert.Equal(session.Id, ai.Id);
        Assert.Null(ai.CalendarSessionId);
        Assert.Equal("v4-launch-v53-legacy-01", ai.TaskKey);
        Assert.Equal(2, await factory.WithDbAsync(async db => await db.AiCoachMessages.CountAsync()));
    }

    // ── budget helper ────────────────────────────────────────────────────
    [Fact]
    public void The_scheduling_context_budget_drops_optional_blocks_then_refuses_what_cannot_fit()
    {
        var root = new JsonObject
        {
            ["plan"] = new JsonObject { ["weeklyMinutes"] = 1440 },
            ["todayPlan"] = new JsonObject { ["tasks"] = new JsonArray() },
            ["teachingSummaries"] = new JsonArray(),
            ["legacySubjects"] = new JsonArray(new JsonObject { ["name"] = new string('x', 5000) }),
            ["resourceCatalog"] = new JsonObject { ["assets"] = new JsonArray(new JsonObject { ["name"] = new string('y', 5000) }) },
        };
        var json = root.ToJsonString();

        var ok = AiRequestBudget.TryTrimSchedulingContext(json, budgetTokens: 2000, charsPerToken: 2, out var trimmed, out _);
        Assert.True(ok);
        Assert.True(trimmed.Length <= 4000);
        Assert.DoesNotContain("legacySubjects", trimmed);
        Assert.Contains("teachingSummaries", trimmed);

        var impossible = new JsonObject { ["plan"] = new JsonObject { ["data"] = new string('z', 20000) } }.ToJsonString();
        Assert.False(AiRequestBudget.TryTrimSchedulingContext(impossible, budgetTokens: 100, charsPerToken: 2, out _, out _));
    }
}
