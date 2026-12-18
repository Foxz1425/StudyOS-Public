// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests.CoreOnly.D7;

/// <summary>
/// End-to-end proof for the U3 feedback write path: the exact HTTP submission the new sheet sends
/// (POST /api/core-only/feedback/lessons/s:&lt;id&gt;/submissions) is persisted by D5 and then
/// consumed by the existing AI teaching context and the deterministic automatic scheduler.
/// No paid AI model is called anywhere in these tests.
/// </summary>
public class U3FeedbackFlowTests
{
    private const int Account = 1;

    [Fact]
    public async Task Http_feedback_submission_is_consumed_by_ai_teaching_context()
    {
        using var factory = new CustomWebApplicationFactory();
        var start = DateTime.Today.AddHours(-23);
        var sessionId = 0;
        await factory.WithDbAsync(async db =>
        {
            var session = new StudySessionEntity
            {
                AuthUserId = Account, CourseId = 880201, CourseName = "数学",
                StartTime = start, EndTime = start.AddMinutes(50), Topic = "函数",
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            sessionId = session.Id;
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "u3-ai-legacy", SessionId = sessionId, SubjectId = "math",
                CourseId = 880201, TaskType = "practice", Instructions = "旧步骤",
                UpdatedAt = start.AddHours(2), ActualMinutes = 30, SelfNote = "旧备注",
            });
            await db.SaveChangesAsync();
        });

        var client = factory.CreateClient();
        var lessonId = "s:" + sessionId;
        var response = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions",
            new FeedbackSubmission
            {
                AccountId = Account,
                LessonId = lessonId,
                SubmissionId = "u3-ai-http-1",
                Kind = FeedbackRegistrationKind.Partial,
                ActualMinutes = 25,
                ExpectedRevision = 0,
                Completed = true,
                CorrectCount = 8,
                TotalCount = 10,
                SelfFeedback = "not_understood",
                SelfNote = "新界面保存的备注",
                Blocker = "新界面保存的卡点",
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = (await response.Content.ReadFromJsonAsync<FeedbackSaveResult>())!;
        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);
        Assert.Equal("merged", saved.Current!.RecordSource);
        Assert.Equal(25, saved.Current.ConfirmedMinutes);

        // The legacy row was read as fallback and never rewritten by the new path.
        var legacyAfter = await factory.WithDbAsync(async db => await db.PlanLaunchTasks.AsNoTracking()
            .SingleAsync(t => t.TaskKey == "u3-ai-legacy"));
        Assert.Equal(30, legacyAfter.ActualMinutes);
        Assert.Equal("旧备注", legacyAfter.SelfNote);

        using var scope = factory.Services.CreateScope();
        using var ambient = CurrentUserAccessor.BeginBackgroundScope(Account);
        var builder = scope.ServiceProvider.GetRequiredService<AiTeachingContextBuilder>();
        var headRole = AiCoachRoleCatalog.Find(AiCoachRoleCatalog.HeadCoach)!;
        var headSession = new AiCoachSessionEntity
        {
            AuthUserId = Account, RoleId = headRole.Id, Title = "U3 context",
            CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now,
        };
        var context = await builder.BuildAsync(
            Account, headRole, headSession, [], "我最近学得怎么样？", "system", CancellationToken.None);
        Assert.Contains("新界面保存的备注", context.Json);
        Assert.Contains("新界面保存的卡点", context.Json);
        Assert.Contains("新登记（含旧记录补充）", context.Json);
        Assert.Contains("\"时长登记\":\"部分\"", context.Json);
        Assert.Contains("\"实际分钟\":25", context.Json);
        Assert.DoesNotContain("旧备注", context.Json);
    }

    [Fact]
    public async Task Http_feedback_submission_is_read_by_the_automatic_scheduler_without_writing_legacy_minutes()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = factory.CreateClient();
        var preview = await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>();
        Assert.NotNull(preview);
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview!.SeedHash });
        Assert.True(applied.StatusCode == HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        var userId = await factory.WithDbAsync(async db => await db.AuthUsers.AsNoTracking()
            .OrderBy(u => u.Id).Select(u => u.Id).FirstAsync());
        var enable = await client.PostAsync("/api/studyplan/auto-schedule/enable", null);
        Assert.True(enable.StatusCode == HttpStatusCode.OK, await enable.Content.ReadAsStringAsync());

        var today = DateTime.Today;
        var tomorrow = today.AddDays(1);
        var removed = await factory.WithDbAsync(async db => await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.StartTime >= tomorrow && s.StartTime < today.AddDays(15))
            .OrderBy(s => s.StartTime).ThenBy(s => s.Id).FirstAsync());
        var removedTopic = removed.Topic ?? "";
        Assert.False(string.IsNullOrWhiteSpace(removedTopic));
        string subjectId = "math";
        var pastId = 0;
        await factory.WithDbAsync(async db =>
        {
            var session = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == removed.Id);
            var task = await db.PlanLaunchTasks.IgnoreQueryFilters()
                .FirstOrDefaultAsync(t => t.SessionId == removed.Id);
            subjectId = task?.SubjectId ?? "math";
            db.Sessions.Remove(session);
            if (task is not null) db.PlanLaunchTasks.Remove(task);

            var pastStart = today.AddDays(-1).AddHours(10);
            var past = new StudySessionEntity
            {
                AuthUserId = userId, CourseId = removed.CourseId, CourseName = removed.CourseName,
                CourseColor = removed.CourseColor, StartTime = pastStart, EndTime = pastStart.AddMinutes(50),
                Topic = removedTopic, TimerModeId = 0,
            };
            db.Sessions.Add(past);
            await db.SaveChangesAsync();
            pastId = past.Id;
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = userId, TaskKey = "u3-auto-past", SessionId = past.Id, SubjectId = subjectId,
                CourseId = removed.CourseId, TaskType = "practice", Instructions = "过去真实课次",
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
        });

        var lessonId = "s:" + pastId;
        var submit = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions",
            new FeedbackSubmission
            {
                AccountId = userId,
                LessonId = lessonId,
                SubmissionId = "u3-auto-http-1",
                Kind = FeedbackRegistrationKind.Partial,
                ActualMinutes = 20,
                ExpectedRevision = 0,
                CorrectCount = 1,
                TotalCount = 10,
                SelfFeedback = "not_understood",
                Blocker = "U3新卡点",
            });
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        var savedResult = (await submit.Content.ReadFromJsonAsync<FeedbackSaveResult>())!;
        Assert.Equal(FeedbackSaveOutcome.Saved, savedResult.Outcome);

        using (var scope = factory.Services.CreateScope())
        using (CurrentUserAccessor.BeginBackgroundScope(userId))
        {
            var scheduler = scope.ServiceProvider.GetRequiredService<IPlanAutoScheduleService>();
            var run = await scheduler.RunAsync(userId, DateTime.Now);
            Assert.True(run.Status == "filled", run.Status + ": " + run.Message);
        }

        var payload = await factory.WithDbAsync(async db => await db.AiChangeSets.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule"
                        && c.Model == PlanAutoScheduleService.AutoModel)
            .OrderByDescending(c => c.Id).Select(c => c.PayloadJson).FirstAsync());
        Assert.Contains("最近独立练习 1/10", payload);
        Assert.Contains("U3新卡点", payload);
        Assert.Contains(subjectId, payload);

        // The new UI path wrote the D5 record only; the legacy row's feedback columns stay null.
        var legacy = await factory.WithDbAsync(async db => await db.PlanLaunchTasks.AsNoTracking()
            .SingleAsync(t => t.TaskKey == "u3-auto-past"));
        Assert.Null(legacy.ActualMinutes);
        Assert.Null(legacy.SelfNote);
        var d5 = await factory.WithDbAsync(async db => await db.CoreOnlyFeedbackRecords.AsNoTracking()
            .SingleAsync(r => r.AuthUserId == userId && r.LessonId == lessonId));
        Assert.Equal(20, d5.ActualMinutes);
        Assert.Equal((int)FeedbackRegistrationKind.Partial, d5.RegistrationKind);
        Assert.Equal(1, d5.CorrectCount);
        Assert.Equal(10, d5.TotalCount);
    }
}
