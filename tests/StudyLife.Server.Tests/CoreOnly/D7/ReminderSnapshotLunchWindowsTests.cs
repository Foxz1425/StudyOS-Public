// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly;
using StudyLife.Shared;

namespace StudyLife.Server.Tests.CoreOnly.D7;

/// <summary>
/// Optional lunch windows on the D4 wire snapshot: the CoreOnly adapter exposes the real policy
/// windows already resolved into the timetable days, changes to them change the plan version,
/// and snapshots without lunches keep the exact legacy plan version/hash.
/// </summary>
public class ReminderSnapshotLunchWindowsTests
{
    private const int Account = 1;
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 18, 1, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset Beijing(int month, int day, int hour, int minute) =>
        new(2026, month, day, hour, minute, 0, TimeSpan.FromHours(8));

    private static DateTime Wall(int month, int day, int hour, int minute) =>
        new(2026, month, day, hour, minute, 0, DateTimeKind.Unspecified);

    private static async Task<(StudyLifeDb Db, SqliteConnection Connection)> NewDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite(connection).Options;
        var db = new StudyLifeDb(options, new TestCurrentUserAccessor { AuthUserId = Account });
        await db.Database.EnsureCreatedAsync();
        return (db, connection);
    }

    private static async Task SeedPolicyAsync(StudyLifeDb db, string start, string end)
    {
        db.Settings.Add(new UserSettingsEntity
        {
            AuthUserId = Account,
            PlanStartTime = start,
            PlanEndTime = end,
            PlanNormalDayMinutes = 390,
            PlanWeeklyMinutes = 2730,
        });
        await db.SaveChangesAsync();
    }

    private static void SeedSuccessHorizon(StudyLifeDb db)
    {
        db.PlanAutoScheduleStates.Add(new PlanAutoScheduleStateEntity
        {
            AuthUserId = Account,
            Enabled = true,
            EnabledAt = Wall(12, 17, 20, 0),
            FirstEnabledAt = Wall(12, 17, 20, 0),
            LastRunAt = Wall(12, 18, 5, 0),
            LastStatus = "up_to_date",
            LastSuccessRunAt = Wall(12, 18, 5, 0),
            LastSuccessHorizonEnd = Wall(12, 31, 0, 0),
            CreatedAt = Wall(12, 17, 20, 0),
            UpdatedAt = Wall(12, 18, 5, 0),
        });
    }

    private static void SeedClasses(StudyLifeDb db)
    {
        db.Sessions.AddRange(
            new StudySessionEntity
            {
                AuthUserId = Account, CourseId = 501, CourseName = "数学",
                StartTime = Wall(12, 18, 10, 0), EndTime = Wall(12, 18, 11, 0),
                Topic = "函数", IsCompleted = false,
            },
            new StudySessionEntity
            {
                AuthUserId = Account, CourseId = 502, CourseName = "英语",
                StartTime = Wall(12, 18, 15, 0), EndTime = Wall(12, 18, 16, 0),
                Topic = "Unit 3", IsCompleted = false,
            });
    }

    [Fact]
    public async Task Core_only_snapshot_carries_the_fixed_seven_period_lunch_window()
    {
        var (db, connection) = await NewDbAsync();
        await using (connection)
        await using (db)
        {
            await SeedPolicyAsync(db, "10:30", "18:00");
            SeedSuccessHorizon(db);
            SeedClasses(db);
            await db.SaveChangesAsync();
            var service = new CoreOnlyReminderSnapshotService(db);

            var snapshot = await service.BuildAsync(Account, Beijing(12, 18, 9, 0));

            var lunch = Assert.Single(snapshot.LunchWindows);
            // The merged fixed seven-period policy owns 13:00–14:00 lunch (not a heuristic
            // derived from PlanStartTime).
            Assert.Equal(Beijing(12, 18, 13, 0), lunch.StartAt);
            Assert.Equal(Beijing(12, 18, 14, 0), lunch.EndAt);
            Assert.Equal(TimeSpan.Zero, lunch.StartAt.Offset);
            Assert.Equal(TimeSpan.Zero, lunch.EndAt.Offset);
            Assert.True(lunch.StartAt >= snapshot.CoverageStart);
            Assert.True(lunch.EndAt <= snapshot.CoverageEnd);
            // The D2 lunch-end event is still generated from the same real window.
            Assert.Contains(snapshot.Events, e => e.EventType == "lunch_end"
                && e.TriggerAt == Beijing(12, 18, 13, 55));

            // The fixed policy does not follow the legacy PlanStartTime setting; both the
            // exposed window and the snapshot content stay stable.
            var settings = await db.Settings.SingleAsync(s => s.AuthUserId == Account);
            settings.PlanStartTime = "11:00";
            await db.SaveChangesAsync();
            var shifted = await service.BuildAsync(Account, Beijing(12, 18, 9, 0));
            var shiftedLunch = Assert.Single(shifted.LunchWindows);
            Assert.Equal(Beijing(12, 18, 13, 0), shiftedLunch.StartAt);
            Assert.Equal(Beijing(12, 18, 14, 0), shiftedLunch.EndAt);
            Assert.Equal(snapshot.PlanVersion, shifted.PlanVersion);
        }
    }

    [Fact]
    public async Task Core_only_snapshot_without_policy_lunch_evidence_has_no_lunch_windows()
    {
        var (db, connection) = await NewDbAsync();
        await using (connection)
        await using (db)
        {
            // Without a successful auto-schedule horizon no day/lunch evidence exists, so no
            // lunch window may be invented from the gap between the two classes.
            await SeedPolicyAsync(db, "10:00", "18:00");
            SeedClasses(db);
            db.Sessions.Add(new StudySessionEntity
            {
                AuthUserId = Account, CourseId = 503, CourseName = "物理",
                StartTime = Wall(12, 18, 13, 0), EndTime = Wall(12, 18, 14, 0),
            });
            await db.SaveChangesAsync();

            var snapshot = await new CoreOnlyReminderSnapshotService(db)
                .BuildAsync(Account, Beijing(12, 18, 9, 0));
            Assert.NotNull(snapshot.LunchWindows);
            Assert.Empty(snapshot.LunchWindows);
            Assert.DoesNotContain(snapshot.Events, e => e.EventType == "lunch_end");
        }
    }

    [Fact]
    public void Plan_version_keeps_the_legacy_hash_without_lunches_and_changes_when_lunch_windows_change()
    {
        const string legacyHash = "v1-afa6f0a0a89306f4b1246cba675e875a59176561c0e875fda439d695b00e33ce";
        var legacy = LunchBaseSnapshot();

        Assert.NotNull(legacy.LunchWindows);
        Assert.Empty(legacy.LunchWindows);
        Assert.Equal(legacyHash, ReminderSnapshotBuilder.ComputePlanVersion(legacy));

        var explicitEmpty = LunchBaseSnapshot();
        explicitEmpty.LunchWindows = [];
        Assert.Equal(legacyHash, ReminderSnapshotBuilder.ComputePlanVersion(explicitEmpty));

        var nullList = LunchBaseSnapshot();
        nullList.LunchWindows = null!;
        Assert.Equal(legacyHash, ReminderSnapshotBuilder.ComputePlanVersion(nullList));

        var morning = LunchBaseSnapshot();
        morning.LunchWindows =
        [
            new ReminderLunchWindowDto
            {
                StartAt = Beijing(12, 18, 13, 0).ToUniversalTime(),
                EndAt = Beijing(12, 18, 13, 45).ToUniversalTime(),
            },
        ];
        var morningVersion = ReminderSnapshotBuilder.ComputePlanVersion(morning);
        Assert.NotEqual(legacyHash, morningVersion);

        // Only the lunch window changes; occurrences/events/account stay identical.
        var shifted = LunchBaseSnapshot();
        shifted.LunchWindows =
        [
            new ReminderLunchWindowDto
            {
                StartAt = Beijing(12, 18, 13, 30).ToUniversalTime(),
                EndAt = Beijing(12, 18, 14, 15).ToUniversalTime(),
            },
        ];
        Assert.NotEqual(morningVersion, ReminderSnapshotBuilder.ComputePlanVersion(shifted));

        var ordered = LunchBaseSnapshot();
        ordered.LunchWindows =
        [
            new ReminderLunchWindowDto
            {
                StartAt = Beijing(12, 19, 13, 0).ToUniversalTime(),
                EndAt = Beijing(12, 19, 13, 45).ToUniversalTime(),
            },
            new ReminderLunchWindowDto
            {
                StartAt = Beijing(12, 18, 13, 0).ToUniversalTime(),
                EndAt = Beijing(12, 18, 13, 45).ToUniversalTime(),
            },
        ];
        var reversed = LunchBaseSnapshot();
        reversed.LunchWindows = ordered.LunchWindows.AsEnumerable().Reverse().ToList();
        Assert.Equal(
            ReminderSnapshotBuilder.ComputePlanVersion(ordered),
            ReminderSnapshotBuilder.ComputePlanVersion(reversed));
    }

    [Fact]
    public void Lunch_windows_serialize_camel_case_and_default_to_an_empty_list()
    {
        var snapshot = LunchBaseSnapshot();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var raw = JsonSerializer.Serialize(snapshot, options);
        using (var doc = JsonDocument.Parse(raw))
        {
            Assert.True(doc.RootElement.TryGetProperty("lunchWindows", out var list));
            Assert.Equal(JsonValueKind.Array, list.ValueKind);
            Assert.Equal(0, list.GetArrayLength());
        }

        snapshot.LunchWindows.Add(new ReminderLunchWindowDto
        {
            StartAt = Beijing(12, 18, 13, 0).ToUniversalTime(),
            EndAt = Beijing(12, 18, 13, 45).ToUniversalTime(),
        });
        raw = JsonSerializer.Serialize(snapshot, options);
        using (var doc = JsonDocument.Parse(raw))
        {
            var window = Assert.Single(doc.RootElement.GetProperty("lunchWindows").EnumerateArray());
            Assert.True(window.TryGetProperty("startAt", out _));
            Assert.True(window.TryGetProperty("endAt", out _));
        }

        var roundTrip = JsonSerializer.Deserialize<ReminderScheduleSnapshotDto>(raw, options)!;
        var lunch = Assert.Single(roundTrip.LunchWindows);
        Assert.Equal(Beijing(12, 18, 13, 0), lunch.StartAt);
        Assert.Equal(Beijing(12, 18, 13, 45), lunch.EndAt);

        // An old snapshot without the field parses with an empty list.
        var oldNode = JsonNode.Parse(raw)!.AsObject();
        oldNode.Remove("lunchWindows");
        var old = JsonSerializer.Deserialize<ReminderScheduleSnapshotDto>(oldNode.ToJsonString(), options)!;
        Assert.NotNull(old.LunchWindows);
        Assert.Empty(old.LunchWindows);
    }

    private static ReminderScheduleSnapshotDto LunchBaseSnapshot() => new()
    {
        AccountScope = "account:7",
        GeneratedAt = FixedNow,
        CoverageStart = FixedNow,
        CoverageEnd = FixedNow.AddDays(14),
        Occurrences =
        [
            new ReminderOccurrenceDto
            {
                OccurrenceId = "session:1",
                StartAt = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero),
                EndAt = new DateTimeOffset(2026, 12, 18, 2, 50, 0, TimeSpan.Zero),
                Subject = "数学",
                Teacher = null,
                Topic = "函数",
                ActionText = "先看例题",
            },
        ],
        Events =
        [
            new ReminderEventDto
            {
                OccurrenceId = "session:1",
                EventType = "start",
                TriggerAt = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero),
                Version = "",
                Title = "数学 10:00",
                Body = "上课",
                TargetOccurrenceId = "session:1",
            },
        ],
    };
}
