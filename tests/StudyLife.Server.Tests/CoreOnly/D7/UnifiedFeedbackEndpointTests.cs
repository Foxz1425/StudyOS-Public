// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Shared;

namespace StudyLife.Server.Tests.CoreOnly.D7;

public class UnifiedFeedbackEndpointTests
{
    private static DateTime LocalToday()
    {
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime;
        return local.Date;
    }

    [Fact]
    public async Task Legacy_view_saves_into_d5_and_unified_stats_follow_correction_and_withdrawal()
    {
        using var factory = new CustomWebApplicationFactory();
        var day = LocalToday();
        var start = day.AddHours(10);
        int sessionId = 0;
        await factory.WithDbAsync(async db =>
        {
            var session = new StudySessionEntity
            {
                AuthUserId = 1, CourseId = 880101, CourseName = "数学",
                StartTime = start, EndTime = start.AddMinutes(50), Topic = "函数",
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            sessionId = session.Id;
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = 1, TaskKey = "d7-legacy-http", SessionId = sessionId, SubjectId = "math",
                CourseId = 880101, TaskType = "practice", UpdatedAt = start.AddHours(2),
                ActualMinutes = 30, SelfNote = "旧记录",
            });
            await db.SaveChangesAsync();
        });

        var client = factory.CreateClient();
        var lessonId = "s:" + sessionId;
        var legacyView = await client.GetFromJsonAsync<FeedbackLessonView>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}");
        Assert.NotNull(legacyView);
        Assert.Equal(FeedbackState.LegacyRecorded, legacyView!.State);
        Assert.Equal(30, legacyView.ConfirmedMinutes);
        Assert.Equal("legacy", legacyView.RecordSource);
        Assert.Equal(0, legacyView.Record!.Revision);

        var submit = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions",
            new FeedbackSubmission
            {
                AccountId = 999,
                LessonId = "s:999999",
                SubmissionId = "d7-http-1",
                Kind = FeedbackRegistrationKind.Partial,
                ActualMinutes = 25,
                ExpectedRevision = 0,
                SelfNote = "新登记",
            });
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        var saved = (await submit.Content.ReadFromJsonAsync<FeedbackSaveResult>())!;
        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);
        Assert.Equal(25, saved.Current!.ConfirmedMinutes);
        Assert.Equal("merged", saved.Current.RecordSource);
        Assert.Equal("新登记", saved.Current.Record!.SelfNote);
        Assert.Equal(1, saved.Current.Record.Revision);

        var dayText = day.ToString("yyyy-MM-dd");
        var stats = await client.GetFromJsonAsync<UnifiedFeedbackStats>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/stats?from={dayText}&to={dayText}");
        Assert.NotNull(stats);
        Assert.Equal(25, stats!.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(1, stats.Sources.NewConfirmedRecordCount);
        Assert.Equal(0, stats.Sources.LegacyConfirmedRecordCount);
        Assert.Equal(1, stats.Sources.LegacySupersededRecordCount);
        var minutes = await client.GetFromJsonAsync<List<FeedbackDayStats>>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/minutes?from={dayText}&to={dayText}");
        Assert.Equal(25, Assert.Single(minutes!).ConfirmedMinutes);

        // Withdrawing the session keeps the new record (archived date) counted; the old row is
        // preserved in the separate unplaced history bucket rather than dropped or guessed.
        await factory.WithDbAsync(async db =>
        {
            var session = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == sessionId);
            db.Sessions.Remove(session);
            await db.SaveChangesAsync();
        });
        var afterWithdraw = await client.GetFromJsonAsync<FeedbackLessonView>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}");
        Assert.True(afterWithdraw!.Lesson.IsWithdrawn);
        Assert.Equal(25, afterWithdraw.ConfirmedMinutes);
        Assert.Equal(FeedbackState.Partial, afterWithdraw.State);
        var afterStats = await client.GetFromJsonAsync<UnifiedFeedbackStats>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/stats?from={dayText}&to={dayText}");
        Assert.Equal(25, afterStats!.ConfirmedMinutes);
        Assert.Equal(1, afterStats.Sources.UnplacedLegacyRecordCount);
        Assert.Equal(30, afterStats.Sources.UnplacedLegacyConfirmedMinutes);
    }
}
