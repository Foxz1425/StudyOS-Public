// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests.CoreOnly.D6;

public class CoreOnlyFeedbackIntegrationTests
{
    [Fact]
    public async Task Feedback_endpoint_uses_authenticated_account_and_original_lesson_and_persists()
    {
        using var factory = new CustomWebApplicationFactory();
        var localToday = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime.Date;
        var start = localToday.AddHours(10);
        var end = start.AddMinutes(50);
        int sessionId = 0;
        await factory.WithDbAsync(async db =>
        {
            var session = new StudySessionEntity
            {
                AuthUserId = 1, CourseId = 880001, CourseName = "数学",
                StartTime = start, EndTime = end, Topic = "函数",
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            sessionId = session.Id;
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = 1, TaskKey = "d6-feedback-task", SessionId = sessionId,
                SubjectId = "math", CourseId = 880001, TaskType = "practice",
                Instructions = "原任务原文", StarterMinutes = 5, EntryState = "ai_confirmed",
                AttemptState = "not_started", UpdatedAt = start.AddHours(-1),
                RunStartedAt = start.AddMinutes(5), AccumulatedSeconds = 120,
            });
            await db.SaveChangesAsync();
        });

        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"{CoreOnlyFeedbackController.RoutePrefix}/lessons/s:{sessionId}")).StatusCode);

        var client = factory.CreateClient();
        var lessonId = "s:" + sessionId;
        var empty = await client.GetFromJsonAsync<FeedbackLessonView>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}");
        Assert.NotNull(empty);
        // The seeded legacy timer is evidence, not a confirmed duration: the view distinguishes
        // "timed but unregistered" and still leaves ConfirmedMinutes unknown.
        Assert.Equal(FeedbackState.Timed, empty!.State);
        Assert.Null(empty.ConfirmedMinutes);

        var firstBody = new FeedbackSubmission
        {
            AccountId = 999, // deliberately forged; the endpoint must use the session account
            LessonId = "s:999999", // likewise ignored in favour of the original lesson in the path
            SubmissionId = "d6-http-1",
            Kind = FeedbackRegistrationKind.Partial,
            ActualMinutes = 20,
            ExpectedRevision = 0,
        };
        var firstResponse = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions", firstBody);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<FeedbackSaveResult>();
        Assert.NotNull(first);
        Assert.Equal(FeedbackSaveOutcome.Saved, first!.Outcome);
        Assert.Equal(20, first.Current?.ConfirmedMinutes);

        var afterFirst = await client.GetFromJsonAsync<FeedbackLessonView>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}");
        Assert.Equal(FeedbackState.Partial, afterFirst!.State);
        Assert.Equal(20, afterFirst.ConfirmedMinutes);
        Assert.Equal(lessonId, afterFirst.Lesson.LessonId);
        Assert.Equal(1, afterFirst.Record!.Revision);

        var duplicateResponse = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions", firstBody);
        var duplicate = await duplicateResponse.Content.ReadFromJsonAsync<FeedbackSaveResult>();
        Assert.Equal(FeedbackSaveOutcome.Duplicate, duplicate!.Outcome);

        var reused = firstBody with { SubmissionId = "d6-http-1", ActualMinutes = 30 };
        var reusedResponse = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions", reused);
        Assert.Equal(HttpStatusCode.BadRequest, reusedResponse.StatusCode);

        var corrected = firstBody with
        {
            SubmissionId = "d6-http-2", ActualMinutes = 25, ExpectedRevision = 1,
        };
        var correctedResponse = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions", corrected);
        var correctedResult = await correctedResponse.Content.ReadFromJsonAsync<FeedbackSaveResult>();
        Assert.Equal(FeedbackSaveOutcome.Corrected, correctedResult!.Outcome);
        Assert.Equal(25, correctedResult.Current?.ConfirmedMinutes);
        Assert.Equal(2, correctedResult.Current?.Record?.Revision);

        var day = localToday.ToString("yyyy-MM-dd");
        var stats = await client.GetFromJsonAsync<FeedbackStats>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/stats?from={day}&to={day}");
        Assert.NotNull(stats);
        Assert.Equal(25, stats!.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(25, stats.Days.Single().ConfirmedMinutes);
        var minutes = await client.GetFromJsonAsync<List<FeedbackDayStats>>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/minutes?from={day}&to={day}");
        Assert.Equal(25, Assert.Single(minutes!).ConfirmedMinutes);

        await factory.WithDbAsync(async db =>
        {
            var task = await db.PlanLaunchTasks.IgnoreQueryFilters()
                .SingleAsync(t => t.TaskKey == "d6-feedback-task");
            Assert.Equal(120, task.AccumulatedSeconds);
            Assert.Equal(start.AddMinutes(5), task.RunStartedAt);
            Assert.Null(task.ActualMinutes);
            var session = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == sessionId);
            Assert.False(session.IsCompleted);
        });
    }
}
