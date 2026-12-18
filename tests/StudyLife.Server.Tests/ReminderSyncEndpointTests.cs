// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// D4 server adapter acceptance: the reminder snapshot is session-scoped, minimal, complete up
/// to its declared coverage end, and content-versioned.
/// </summary>
public class ReminderSyncEndpointTests
{
    private static DateTime Wall(DateTimeOffset utc) =>
        TimeZoneInfo.ConvertTime(utc, ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime;

    private static DateTime WallMinuteNow()
    {
        var w = Wall(DateTimeOffset.UtcNow);
        return new DateTime(w.Year, w.Month, w.Day, w.Hour, w.Minute, 0, DateTimeKind.Unspecified);
    }

    private static StudySessionEntity Session(int id, int user, DateTime start, DateTime end, string topic, string? notes = null) => new()
    {
        Id = id, AuthUserId = user, CourseId = 100001, CourseName = "Math", StartTime = start, EndTime = end,
        Topic = topic, Notes = notes, IsCompleted = id % 2 == 0, TimerModeId = 0,
    };

    private static PlanLaunchTaskEntity Task(int sessionId, int user, string key, string instructions) => new()
    {
        AuthUserId = user, TaskKey = key, SessionId = sessionId, SubjectId = "math", CourseId = 100001,
        TaskType = "practice", Instructions = instructions, StarterMinutes = 5, EntryState = "ai_confirmed",
        AttemptState = "not_started", UpdatedAt = DateTime.UtcNow,
    };

    [Fact]
    public async Task Snapshot_requires_a_session()
    {
        using var factory = new CustomWebApplicationFactory();
        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);

        var response = await anonymous.GetAsync(ReminderSyncController.SnapshotPath);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Snapshot_is_limited_to_the_account_horizon_and_reminder_fields()
    {
        using var factory = new CustomWebApplicationFactory();
        var wall = WallMinuteNow();
        var inProgressStart = wall.AddMinutes(-10);
        var inProgressEnd = wall.AddMinutes(20);
        var futureStart = wall.AddMinutes(60);
        var futureEnd = wall.AddMinutes(110);

        await factory.WithDbAsync(async db =>
        {
            db.Sessions.AddRange(
                Session(1, 1, wall.AddDays(-2), wall.AddDays(-2).AddMinutes(50), "PAST-TOPIC"),
                Session(2, 1, inProgressStart, inProgressEnd, "ONGOING-TOPIC", "SECRET-NOTES-zzz"),
                Session(3, 1, futureStart, futureEnd, "FUTURE-TOPIC"),
                Session(4, 1, wall.AddDays(20), wall.AddDays(20).AddMinutes(50), "BEYOND-HORIZON"),
                Session(5, 2, futureStart, futureEnd, "OTHER-ACCOUNT"));
            db.PlanLaunchTasks.Add(Task(2, 1, "d4-task-2", "FIRST-STEP-abc"));
            await db.SaveChangesAsync();
        });

        var client = factory.CreateClient();
        var before = DateTimeOffset.UtcNow;
        var response = await client.GetAsync(ReminderSyncController.SnapshotPath);
        var after = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "");
        var raw = await response.Content.ReadAsStringAsync();
        var snapshot = JsonSerializer.Deserialize<ReminderScheduleSnapshotDto>(raw,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Equal(ReminderSyncContract.Schema, snapshot.Schema);
        Assert.Equal("account:1", snapshot.AccountScope);
        Assert.StartsWith("v1-", snapshot.PlanVersion);
        Assert.InRange(snapshot.GeneratedAt, before.AddSeconds(-1), after.AddSeconds(1));
        // D6 keeps today's already-ended occurrences as click locators, so coverage starts at the
        // Beijing day start while the forward guarantee still ends at generatedAt + 14 days.
        var dayStart = new DateTimeOffset(wall.Date, TimeSpan.FromHours(8)).ToUniversalTime();
        Assert.Equal(dayStart, snapshot.CoverageStart);
        Assert.Equal(TimeSpan.FromDays(ReminderSyncContract.HorizonDays), snapshot.CoverageEnd - snapshot.GeneratedAt);

        Assert.Equal(["session:2", "session:3"], snapshot.Occurrences.Select(o => o.OccurrenceId).ToArray());
        Assert.NotEmpty(snapshot.Events); // D2's future reminders are now wired by D6
        Assert.All(snapshot.Events, e => Assert.True(e.TriggerAt > snapshot.CoverageStart));
        Assert.Contains(snapshot.Events, e => e.OccurrenceId == "session:2" && e.EventType == "class_end");
        Assert.DoesNotContain(snapshot.Events, e => e.EventType == "wrap_up");
        Assert.DoesNotContain(snapshot.Events, e => e.OccurrenceId.StartsWith("session:4", StringComparison.Ordinal)
                                                    || e.OccurrenceId.StartsWith("session:5", StringComparison.Ordinal));

        var ongoing = snapshot.Occurrences[0];
        Assert.Equal(new DateTimeOffset(inProgressStart, TimeSpan.FromHours(8)).ToUniversalTime(), ongoing.StartAt);
        Assert.Equal(new DateTimeOffset(inProgressEnd, TimeSpan.FromHours(8)).ToUniversalTime(), ongoing.EndAt);
        Assert.Equal("Math", ongoing.Subject);
        Assert.Null(ongoing.Teacher);
        Assert.Equal("ONGOING-TOPIC", ongoing.Topic);
        Assert.Equal("FIRST-STEP-abc", ongoing.ActionText);
        Assert.Null(snapshot.Occurrences[1].ActionText);

        // Minimal wire data: nothing from Notes, IsCompleted, TimerModeId or account credentials.
        Assert.DoesNotContain("SECRET-NOTES-zzz", raw);
        Assert.DoesNotContain("PAST-TOPIC", raw);
        Assert.DoesNotContain("OTHER-ACCOUNT", raw);
        Assert.DoesNotContain("BEYOND-HORIZON", raw);
        using var doc = JsonDocument.Parse(raw);
        var names = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("notes", names);
        Assert.DoesNotContain("isCompleted", names);
        Assert.DoesNotContain("timerModeId", names);
        var occurrenceNames = doc.RootElement.GetProperty("occurrences")[0].EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Equal(
            new[] { "occurrenceId", "startAt", "endAt", "subject", "teacher", "topic", "actionText" }.OrderBy(x => x, StringComparer.Ordinal),
            occurrenceNames.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Plan_version_is_stable_for_unchanged_content_and_changes_on_move_and_cancel()
    {
        using var factory = new CustomWebApplicationFactory();
        var wall = WallMinuteNow();
        await factory.WithDbAsync(async db =>
        {
            db.Sessions.Add(Session(11, 1, wall.AddHours(2), wall.AddHours(3), "MOVABLE"));
            db.Sessions.Add(Session(12, 1, wall.AddHours(5), wall.AddHours(6), "DELETABLE"));
            await db.SaveChangesAsync();
        });
        var client = factory.CreateClient();

        var first = (await client.GetFromJsonAsync<ReminderScheduleSnapshotDto>(ReminderSyncController.SnapshotPath))!;
        var second = (await client.GetFromJsonAsync<ReminderScheduleSnapshotDto>(ReminderSyncController.SnapshotPath))!;
        Assert.Equal(first.PlanVersion, second.PlanVersion);
        Assert.True(second.GeneratedAt >= first.GeneratedAt);

        await factory.WithDbAsync(async db =>
        {
            var moved = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == 11);
            moved.StartTime = moved.StartTime.AddMinutes(25);
            moved.EndTime = moved.EndTime.AddMinutes(25);
            await db.SaveChangesAsync();
        });
        var third = (await client.GetFromJsonAsync<ReminderScheduleSnapshotDto>(ReminderSyncController.SnapshotPath))!;
        Assert.NotEqual(first.PlanVersion, third.PlanVersion);
        Assert.Equal("session:11", Assert.Single(third.Occurrences, o => o.OccurrenceId == "session:11").OccurrenceId);
        Assert.Equal(new DateTimeOffset(wall.AddHours(2).AddMinutes(25), TimeSpan.FromHours(8)).ToUniversalTime(),
            third.Occurrences.Single(o => o.OccurrenceId == "session:11").StartAt);

        await factory.WithDbAsync(async db =>
        {
            var gone = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == 12);
            db.Sessions.Remove(gone);
            await db.SaveChangesAsync();
        });
        var fourth = (await client.GetFromJsonAsync<ReminderScheduleSnapshotDto>(ReminderSyncController.SnapshotPath))!;
        Assert.NotEqual(third.PlanVersion, fourth.PlanVersion);
        Assert.DoesNotContain(fourth.Occurrences, o => o.OccurrenceId == "session:12");
    }

    [Fact]
    public void Builder_shrinks_coverage_instead_of_returning_an_incomplete_list()
    {
        var now = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);
        var wall = Wall(now);
        var longText = new string('x', 1600);
        var sessions = new List<StudySessionEntity>();
        var tasks = new Dictionary<int, PlanLaunchTaskEntity>();
        for (var i = 0; i < 120; i++)
        {
            var start = wall.AddHours(1).AddMinutes(i * 10);
            sessions.Add(Session(i + 1, 1, start, start.AddMinutes(9), longText));
            tasks[i + 1] = new PlanLaunchTaskEntity { Instructions = longText };
        }

        var snapshot = ReminderSnapshotBuilder.Build(1, sessions, tasks, now);

        Assert.True(snapshot.Occurrences.Count > 0);
        Assert.True(snapshot.Occurrences.Count < sessions.Count, "expected the byte budget to truncate");
        Assert.True(snapshot.CoverageEnd < now.AddDays(ReminderSyncContract.HorizonDays));
        Assert.All(snapshot.Occurrences, o => Assert.True(o.StartAt < snapshot.CoverageEnd));

        var firstOmitted = sessions.OrderBy(s => s.StartTime)
            .First(s => snapshot.Occurrences.All(o => o.OccurrenceId != "session:" + s.Id));
        Assert.Equal(ReminderSnapshotBuilder.ToInstant(firstOmitted.StartTime), snapshot.CoverageEnd);
        Assert.True(ReminderSyncContract.MaxOccurrences >= snapshot.Occurrences.Count);
        Assert.StartsWith("v1-", snapshot.PlanVersion);
    }

    [Fact]
    public void Builder_reports_the_covering_class_for_a_window_that_starts_mid_class()
    {
        var now = new DateTimeOffset(2026, 12, 18, 2, 20, 0, TimeSpan.Zero); // 10:20 Asia/Shanghai
        var wall = Wall(now);
        var sessions = new[]
        {
            Session(21, 1, wall.AddMinutes(-20), wall.AddMinutes(30), "MATH"),
            Session(22, 1, wall.AddMinutes(35), wall.AddMinutes(70), "ENGLISH"),
            Session(23, 1, wall.AddHours(-2), wall.AddMinutes(-30), "PAST"),
        };

        var snapshot = ReminderSnapshotBuilder.Build(1, sessions, null, now);

        Assert.Equal(["session:21", "session:22"], snapshot.Occurrences.Select(o => o.OccurrenceId).ToArray());
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime(),
            snapshot.Occurrences[0].StartAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 11, 30, 0, TimeSpan.FromHours(8)).ToUniversalTime(),
            snapshot.Occurrences[1].EndAt);
        Assert.Equal(now, snapshot.CoverageStart);
        Assert.Equal(now.AddDays(14), snapshot.CoverageEnd);
    }
}
