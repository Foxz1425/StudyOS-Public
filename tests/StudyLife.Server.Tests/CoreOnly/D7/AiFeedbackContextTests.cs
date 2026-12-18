// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;

namespace StudyLife.Server.Tests.CoreOnly.D7;

/// <summary>
/// The AI teaching context (head coach and subject teacher) and the scheduling picture consume
/// D5's explicit feedback: the unified record appears once per original lesson, replaces the
/// legacy self report when present, and preserves legacy-confirmed duration as a fallback.
/// </summary>
public class AiFeedbackContextTests
{
    private const int Account = 1;

    [Fact]
    public async Task Head_and_subject_teacher_context_read_d5_feedback_and_legacy_duration_fallback()
    {
        using var factory = new CustomWebApplicationFactory();
        var today = DateTime.Today;
        var start = today.AddHours(-23);
        int sessionId = 0;
        string taskKey = "";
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
            taskKey = "d7-ai-legacy";
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = taskKey, SessionId = sessionId, SubjectId = "math",
                CourseId = 880201, TaskType = "practice", Instructions = "旧步骤",
                UpdatedAt = start.AddHours(2), ActualMinutes = 30, SelfNote = "旧备注",
            });
            await db.SaveChangesAsync();
        });

        using var scope = factory.Services.CreateScope();
        using var ambient = CurrentUserAccessor.BeginBackgroundScope(Account);
        var feedback = scope.ServiceProvider.GetRequiredService<FeedbackService>();
        var saved = await feedback.SaveAsync(Account, new FeedbackSubmission
        {
            AccountId = Account,
            LessonId = "s:" + sessionId,
            SubmissionId = "d7-ai-1",
            Kind = FeedbackRegistrationKind.Partial,
            ActualMinutes = 25,
            SelfFeedback = "not_understood",
            SelfNote = "D5新备注",
            Blocker = "D5卡点",
            ExpectedRevision = 0,
        });
        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);

        var builder = scope.ServiceProvider.GetRequiredService<AiTeachingContextBuilder>();
        var headRole = AiCoachRoleCatalog.Find(AiCoachRoleCatalog.HeadCoach)!;
        var mathRole = AiCoachRoleCatalog.All.First(r => r.Kind == "subject" && r.SubjectId == "math");
        var history = Array.Empty<AiCoachMessageEntity>();

        // Head coach, no task attached: the recent-records slice must show the unified D5 record.
        var headSession = new AiCoachSessionEntity
        {
            AuthUserId = Account, RoleId = headRole.Id, Title = "D7 context",
            CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now,
        };
        var headWithoutTask = await builder.BuildAsync(
            Account, headRole, headSession, history, "我最近学得怎么样？", "system", CancellationToken.None);
        Assert.Contains("D5新备注", headWithoutTask.Json);
        Assert.Contains("D5卡点", headWithoutTask.Json);
        Assert.Contains("新登记（含旧记录补充）", headWithoutTask.Json);
        Assert.Contains("\"时长登记\":\"部分\"", headWithoutTask.Json);
        Assert.Contains("\"实际分钟\":25", headWithoutTask.Json);
        // The legacy self note is superseded for the same lesson; it must not appear as a second
        // record next to the D5 record.
        Assert.DoesNotContain("旧备注", headWithoutTask.Json);

        // Subject teacher slice.
        var subjectSession = new AiCoachSessionEntity
        {
            AuthUserId = Account, RoleId = mathRole.Id, Title = "D7 math", Topic = "函数",
            CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now,
        };
        var subject = await builder.BuildAsync(
            Account, mathRole, subjectSession, history, "函数还不熟，怎么补？", "system", CancellationToken.None);
        Assert.Contains("D5新备注", subject.Json);
        Assert.Contains("新登记（含旧记录补充）", subject.Json);
        Assert.Contains("\"实际分钟\":25", subject.Json);
        Assert.DoesNotContain("旧备注", subject.Json);

        // Task-attached slice uses the same unified record (duration kind + source + new note).
        headSession.TaskKey = taskKey;
        headSession.CalendarSessionId = sessionId;
        var headWithTask = await builder.BuildAsync(
            Account, headRole, headSession, history, "这节课接下来做什么？", "system", CancellationToken.None);
        Assert.Contains("\"时长登记\":\"部分\"", headWithTask.Json);
        Assert.Contains("D5新备注", headWithTask.Json);
        Assert.Contains("新登记（含旧记录补充）", headWithTask.Json);
        Assert.DoesNotContain("旧备注", headWithTask.Json);
    }
}
