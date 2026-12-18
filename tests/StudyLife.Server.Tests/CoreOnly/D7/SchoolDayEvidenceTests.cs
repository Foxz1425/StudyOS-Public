// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Server.Tests.CoreOnly.D7;

/// <summary>
/// D7 school-time evidence: complete school days come from the last successful auto-scheduling
/// horizon + full local-day coverage; lunch comes from the protected policy window on such a day
/// with classes (never from a long gap); teacher candidates are exposed separately from the
/// verified teacher.
/// </summary>
public class SchoolDayEvidenceTests
{
    private const int Account = 1;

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

    private static async Task SeedPolicyAsync(StudyLifeDb db, string start = "10:00", string end = "18:00")
    {
        db.Settings.Add(new UserSettingsEntity
        {
            AuthUserId = Account,
            PlanStartTime = start,
            PlanEndTime = end,
            PlanNormalDayMinutes = 350,
            PlanWeeklyMinutes = 2450,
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
                AuthUserId = Account, CourseId = 502, CourseName = "通用技术",
                StartTime = Wall(12, 18, 14, 0), EndTime = Wall(12, 18, 15, 0),
                Topic = "Unit 3", IsCompleted = false,
            });
        db.PlanSubjects.AddRange(
            new PlanSubjectEntity
            {
                AuthUserId = Account, PlanProfileId = 1, CourseId = 501, Name = "数学",
                // Stale legacy value: the effective V5 policy's 数学 teacher/status must win, just
                // as StudyPlanService already does for the timetable overview.
                TeacherMain = "旧数学教师", TeacherStatus = "tentative_pending_trial_and_assessment",
            },
            new PlanSubjectEntity
            {
                AuthUserId = Account, PlanProfileId = 1, CourseId = 502, Name = "通用技术",
                TeacherMain = "示例教师甲", TeacherStatus = "verified",
            });
    }

    [Fact]
    public async Task Successful_horizon_plus_policy_gives_before_lunch_break_preparation_and_after_school()
    {
        var (db, connection) = await NewDbAsync();
        await using (connection)
        await using (db)
        {
            await SeedPolicyAsync(db);
            SeedSuccessHorizon(db);
            SeedClasses(db);
            await db.SaveChangesAsync();
            var service = new CoreOnlyReminderSnapshotService(db);

            var before = await service.GetClockStatusAsync(Account, Beijing(12, 18, 9, 0));
            Assert.Equal(SnapshotValidity.Valid, before.Validity);
            Assert.Equal(ClassPhase.BeforeClass, before.Phase);
            Assert.True(before.DayIsComplete);
            Assert.True(before.DayHasLunchWindow);
            Assert.Equal(Beijing(12, 18, 13, 0), before.LunchStartsAt);
            Assert.Equal(Beijing(12, 18, 14, 0), before.LunchEndsAt);

            var inClass = await service.GetClockStatusAsync(Account, Beijing(12, 18, 10, 30));
            Assert.Equal(ClassPhase.InClass, inClass.Phase);
            Assert.Equal("s:1", inClass.CurrentClass?.ClassId);
            // The effective policy teacher is visible, NOT promoted to the verified field.
            Assert.Null(inClass.CurrentClass?.Teacher);
            Assert.Equal("示例主讲", inClass.CurrentClass?.TeacherCandidate);
            Assert.Equal("proposed_config", inClass.CurrentClass?.TeacherStatus);
            // A course absent from the policy still falls back to the legacy DB teacher, and a
            // verified legacy teacher remains available to the UI as confirmed.
            Assert.Equal("示例教师甲", inClass.NextClass?.Teacher);
            Assert.Equal("verified", inClass.NextClass?.TeacherStatus);

            Assert.Equal(ClassPhase.Break,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 11, 30))).Phase);
            Assert.Equal(ClassPhase.LunchBreak,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 13, 10))).Phase);
            Assert.Equal(ClassPhase.LunchBreak,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 13, 44))).Phase);
            // StudyOS Sunset: the last valid lesson ends at 15:00 and no later class exists on
            // this complete day, so 15:01 is already 放学 even though the policy dismissal
            // metadata still says 18:00. The dismissal clock is not a phase boundary.
            Assert.Equal(ClassPhase.AfterSchool,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 15, 1))).Phase);
            // The lunch phase owns the protected 60-minute window through 14:00; the 13:55
            // preparation notification is emitted without cutting lunch short.
            Assert.Equal(ClassPhase.LunchBreak,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 13, 55))).Phase);
            Assert.Equal(ClassPhase.InClass,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 14, 30))).Phase);
            Assert.Equal(ClassPhase.InClass,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 14, 56))).Phase);
            Assert.Equal(ClassPhase.AfterSchool,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 18, 0))).Phase);
            // A complete day inside the successful horizon with no classes is an explicit "无课".
            Assert.Equal(ClassPhase.NoClass,
                (await service.GetClockStatusAsync(Account, Beijing(12, 19, 9, 0))).Phase);

            var morning = await service.BuildAsync(Account, Beijing(12, 18, 9, 0));
            // The preparation tick inside lunch is represented by the lunch-end reminder, never
            // by cutting the 60-minute lunch short.
            Assert.Contains(morning.Events, e => e.EventType == "lunch_end" && e.TriggerAt == Beijing(12, 18, 13, 55));
            Assert.Contains(morning.Events, e => e.EventType == "class_start" && e.TriggerAt == Beijing(12, 18, 14, 0));
            Assert.DoesNotContain(morning.Events, e => e.EventType == "wrap_up");
            Assert.Contains(morning.Occurrences, o => o.OccurrenceId == "session:2" && o.Teacher == "示例教师甲");
        }
    }

    [Fact]
    public async Task Without_successful_auto_schedule_evidence_no_complete_day_or_lunch_is_invented()
    {
        var (db, connection) = await NewDbAsync();
        await using (connection)
        await using (db)
        {
            await SeedPolicyAsync(db);
            SeedClasses(db);
            await db.SaveChangesAsync();
            var service = new CoreOnlyReminderSnapshotService(db);

            var afterClass = await service.GetClockStatusAsync(Account, Beijing(12, 18, 15, 30));
            Assert.Equal(ClassPhase.Unknown, afterClass.Phase);
            Assert.False(afterClass.DayIsComplete);
            Assert.False(afterClass.DayHasLunchWindow);
            Assert.Null(afterClass.LunchStartsAt);

            var lunchTime = await service.GetClockStatusAsync(Account, Beijing(12, 18, 13, 10));
            Assert.Equal(ClassPhase.Break, lunchTime.Phase); // inside the known first/last class span
            Assert.False(lunchTime.DayHasLunchWindow);
        }
    }

    [Fact]
    public async Task Legacy_policy_columns_cannot_remove_the_fixed_lunch_window()
    {
        var (db, connection) = await NewDbAsync();
        await using (connection)
        await using (db)
        {
            // Legacy columns asking for 10:00–12:00 / 390 / 2730 are ignored. The 30-minute gap
            // is not lunch; the fixed 13:00–14:00 window still supplies the real lunch phase.
            await SeedPolicyAsync(db, "10:00", "12:00");
            SeedSuccessHorizon(db);
            db.Sessions.AddRange(
                new StudySessionEntity
                {
                    AuthUserId = Account, CourseId = 501, CourseName = "数学",
                    StartTime = Wall(12, 18, 10, 0), EndTime = Wall(12, 18, 10, 30),
                },
                new StudySessionEntity
                {
                    AuthUserId = Account, CourseId = 502, CourseName = "英语",
                    StartTime = Wall(12, 18, 11, 0), EndTime = Wall(12, 18, 11, 30),
                });
            await db.SaveChangesAsync();
            var service = new CoreOnlyReminderSnapshotService(db);
            var status = await service.GetClockStatusAsync(Account, Beijing(12, 18, 10, 45));
            Assert.True(status.DayIsComplete);
            Assert.True(status.DayHasLunchWindow);
            Assert.Equal(ClassPhase.Break, status.Phase);
            Assert.Equal(ClassPhase.LunchBreak,
                (await service.GetClockStatusAsync(Account, Beijing(12, 18, 13, 10))).Phase);
        }
    }
}
