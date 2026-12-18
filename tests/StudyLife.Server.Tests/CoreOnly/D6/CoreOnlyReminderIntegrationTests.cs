// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly;
using StudyLife.Server.Services;
using StudyLife.Shared;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Server.Tests.CoreOnly.D6;

public class CoreOnlyReminderIntegrationTests
{
    private const int Account = 1;

    private static DateTimeOffset Beijing(int day, int hour, int minute, int second = 0) =>
        new(2026, 12, day, hour, minute, second, TimeSpan.FromHours(8));

    private static DateTime Local(int day, int hour, int minute) =>
        new(2026, 12, day, hour, minute, 0, DateTimeKind.Unspecified);

    private static async Task<(StudyLifeDb Db, SqliteConnection Connection)> NewDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite(connection).Options;
        var db = new StudyLifeDb(options, new TestCurrentUserAccessor { AuthUserId = Account });
        await db.Database.EnsureCreatedAsync();
        return (db, connection);
    }

    private static async Task SeedSharedCaseAsync(StudyLifeDb db)
    {
        db.Sessions.AddRange(
            new StudySessionEntity
            {
                AuthUserId = Account, CourseId = 11, CourseName = "数学",
                StartTime = Local(18, 10, 0), EndTime = Local(18, 10, 50),
                Topic = "函数", IsCompleted = false,
            },
            new StudySessionEntity
            {
                AuthUserId = Account, CourseId = 12, CourseName = "英语",
                StartTime = Local(18, 11, 0), EndTime = Local(18, 11, 50),
                Topic = "Unit 3 单词", IsCompleted = false,
            });
        await db.SaveChangesAsync();
        var sessions = await db.Sessions.OrderBy(s => s.StartTime).ToListAsync();
        db.PlanLaunchTasks.AddRange(
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "d6-math", SessionId = sessions[0].Id,
                SubjectId = "math", CourseId = 11, TaskType = "practice",
                Instructions = "先读题干，标出已知条件。再做第 1–3 题。",
                StarterMinutes = 5, EntryState = "ai_confirmed", AttemptState = "not_started",
                UpdatedAt = Local(18, 9, 0), AccumulatedSeconds = 120,
                RunStartedAt = Local(18, 10, 5), ActualMinutes = null,
            },
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "d6-english", SessionId = sessions[1].Id,
                SubjectId = "english", CourseId = 12, TaskType = "practice",
                Instructions = "先朗读单词表 10 分钟。",
                StarterMinutes = 5, EntryState = "ai_confirmed", AttemptState = "not_started",
                UpdatedAt = Local(18, 9, 0),
            });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Shared_case_emits_bells_without_wrap_up_and_switches_without_any_action()
    {
        var (db, connection) = await NewDbAsync();
        await using (connection)
        await using (db)
        {
            await SeedSharedCaseAsync(db);
            var service = new CoreOnlyReminderSnapshotService(db);

            var at0920 = await service.GetClockStatusAsync(Account, Beijing(18, 9, 20));
            Assert.Equal(SnapshotValidity.Valid, at0920.Validity);
            // No authoritative complete-day metadata exists in the legacy tables, so a time
            // before the first class is Unknown rather than an invented BeforeClass.
            Assert.Equal(ClassPhase.Unknown, at0920.Phase);
            Assert.Equal(Beijing(18, 10, 0), at0920.NextClass?.StartsAt);

            var morning = await service.BuildAsync(Account, Beijing(18, 9, 20));
            Assert.Collection(morning.Events,
                e => Assert.Equal(("preparation", Beijing(18, 9, 55)), (e.EventType, e.TriggerAt)),
                e => Assert.Equal(("class_start", Beijing(18, 10, 0)), (e.EventType, e.TriggerAt)),
                e => Assert.Equal(("class_end", Beijing(18, 10, 50)), (e.EventType, e.TriggerAt)),
                e => Assert.Equal(("preparation", Beijing(18, 10, 55)), (e.EventType, e.TriggerAt)),
                e => Assert.Equal(("class_start", Beijing(18, 11, 0)), (e.EventType, e.TriggerAt)),
                e => Assert.Equal(("class_end", Beijing(18, 11, 50)), (e.EventType, e.TriggerAt)));
            // No 5-minute wrap-up sound/vibration exists. The Math end bell owns 10:50; English
            // preparation at 10:55 is a real pre-class reminder inside the 10-minute break.
            Assert.DoesNotContain(morning.Events, e => e.EventType == "wrap_up");
            Assert.DoesNotContain(morning.Events, e => e.EventType == "preparation" && e.TriggerAt == Beijing(18, 10, 50));
            Assert.Equal(1, morning.Events.Count(e => e.TriggerAt == Beijing(18, 10, 50)));
            Assert.Contains(morning.Events, e => e.EventType == "preparation" && e.TriggerAt == Beijing(18, 10, 55));

            var at1020 = await service.GetClockStatusAsync(Account, Beijing(18, 10, 20));
            Assert.Equal(ClassPhase.InClass, at1020.Phase);
            Assert.Equal("s:1", at1020.CurrentClass?.ClassId);
            Assert.Equal("s:2", at1020.NextClass?.ClassId);
            var mid = await service.BuildAsync(Account, Beijing(18, 10, 20));
            Assert.Equal(
                ["class_end", "preparation", "class_start", "class_end"],
                mid.Events.Select(e => e.EventType).ToArray());
            var mathEnd = mid.Events.Single(e => e.EventType == "class_end" && e.TriggerAt == Beijing(18, 10, 50));
            Assert.Equal("session:1", mathEnd.OccurrenceId);
            Assert.Equal("session:1", mathEnd.TargetOccurrenceId);
            Assert.Equal("数学 · 先读题干，标出已知条件", mathEnd.Title);
            Assert.Contains("10:00–10:50", mathEnd.Body);

            var at1050 = await service.GetClockStatusAsync(Account, Beijing(18, 10, 50));
            Assert.Equal(ClassPhase.Break, at1050.Phase);
            Assert.Equal(Beijing(18, 10, 0), at1050.PreviousClass?.StartsAt);
            Assert.Equal("s:2", at1050.NextClass?.ClassId);

            var at1100 = await service.GetClockStatusAsync(Account, Beijing(18, 11, 0));
            Assert.Equal(ClassPhase.InClass, at1100.Phase);
            Assert.Equal("s:2", at1100.CurrentClass?.ClassId);
            Assert.Equal("先朗读单词表 10 分钟。", at1100.CurrentClass?.ActionText);

            var at1151 = await service.GetClockStatusAsync(Account, Beijing(18, 11, 51));
            Assert.NotEqual(SnapshotValidity.Unknown, at1151.Validity);
            Assert.Null(at1151.CurrentClass);
            Assert.Null(at1151.NextClass);
            var late = await service.BuildAsync(Account, Beijing(18, 11, 20));
            Assert.Equal(["class_end"], late.Events.Select(e => e.EventType).ToArray());
            Assert.All(late.Events, e => Assert.Equal("session:2", e.OccurrenceId));
            // Math stays in the occurrence list only as a click locator for its 10:50 notification;
            // it is no longer a future reminder and is never turned into a learning record.
            Assert.Contains(late.Occurrences, o => o.OccurrenceId == "session:1");
            Assert.Contains(late.Occurrences, o => o.OccurrenceId == "session:2");

            db.ChangeTracker.Clear();
            var task = await db.PlanLaunchTasks.IgnoreQueryFilters().SingleAsync(t => t.TaskKey == "d6-math");
            Assert.Equal(120, task.AccumulatedSeconds);
            Assert.Equal(Local(18, 10, 5), task.RunStartedAt);
            Assert.Null(task.ActualMinutes);
            Assert.Equal(0, await db.Sessions.IgnoreQueryFilters().CountAsync(s => s.IsCompleted));
        }
    }

    [Fact]
    public async Task D2_builder_notification_text_is_preserved_on_the_wire()
    {
        var (db, connection) = await NewDbAsync();
        await using (connection)
        await using (db)
        {
            await SeedSharedCaseAsync(db);
            var snapshot = await new CoreOnlyReminderSnapshotService(db)
                .BuildAsync(Account, Beijing(18, 10, 20));
            Assert.All(snapshot.Events, e =>
            {
                Assert.False(string.IsNullOrWhiteSpace(e.Title));
                Assert.False(string.IsNullOrWhiteSpace(e.Body));
                Assert.Contains("下课", e.Body);
            });
            Assert.All(snapshot.Occurrences, o =>
            {
                Assert.False(string.IsNullOrWhiteSpace(o.Subject));
                Assert.StartsWith("session:", o.OccurrenceId, StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public async Task Snapshot_endpoint_returns_generated_events_and_clock_endpoint_returns_status()
    {
        using var factory = new CustomWebApplicationFactory();
        var shanghai = ReminderSnapshotBuilder.ShanghaiTimeZone;
        var wall = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, shanghai).DateTime;
        var minute = new DateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, 0, DateTimeKind.Unspecified);

        await factory.WithDbAsync(async db =>
        {
            var session = new StudySessionEntity
            {
                AuthUserId = 1, CourseId = 990001, CourseName = "数学",
                StartTime = minute.AddMinutes(-10), EndTime = minute.AddMinutes(20),
                Topic = "D6 隔离窗口",
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = 1, TaskKey = "d6-endpoint-task", SessionId = session.Id,
                SubjectId = "math", CourseId = 990001, TaskType = "practice",
                Instructions = "D6 隔离验证动作。", StarterMinutes = 5,
                EntryState = "ai_confirmed", AttemptState = "not_started", UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });

        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(ClassroomClockController.StatusPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);

        var client = factory.CreateClient();
        var clockResponse = await client.GetAsync(ClassroomClockController.StatusPath);
        Assert.Equal(HttpStatusCode.OK, clockResponse.StatusCode);
        Assert.Contains("no-store", clockResponse.Headers.CacheControl?.ToString() ?? "");
        var status = await clockResponse.Content.ReadFromJsonAsync<ClassClockStatus>();
        Assert.NotNull(status);
        Assert.Equal(SnapshotValidity.Valid, status!.Validity);
        Assert.NotNull(status.CurrentClass);
        Assert.Equal(ClassPhase.InClass, status.Phase);

        var snapshot = await client.GetFromJsonAsync<ReminderScheduleSnapshotDto>(ReminderSyncController.SnapshotPath);
        Assert.NotNull(snapshot);
        Assert.NotEmpty(snapshot!.Occurrences);
        Assert.NotEmpty(snapshot.Events);
        Assert.All(snapshot.Events, e => Assert.True(e.TriggerAt > snapshot.GeneratedAt));
        var mathOccurrence = snapshot.Occurrences.Single(o => o.Subject == "数学");
        Assert.All(snapshot.Events, e => Assert.Equal(mathOccurrence.OccurrenceId, e.OccurrenceId));
    }
}
