// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Tests.CoreOnly.D7;

/// <summary>
/// D7 compatibility read: old PlanLaunchTasks rows and D5 records are joined by the real lesson
/// (s:&lt;Sessions.Id&gt;), never summed twice. The D5 duration decision wins once it exists,
/// corrections update unified statistics, legacy rows remain untouched, and history whose session
/// was deleted is kept (new records by archive date; old rows under UnplacedLegacy).
/// </summary>
public class UnifiedFeedbackTests
{
    private const int Account = 1;
    private static readonly DateOnly From = new(2026, 12, 8);
    private static readonly DateOnly To = new(2026, 12, 14);

    private static DateTime Wall(int day, int hour, int minute) =>
        new(2026, 12, day, hour, minute, 0, DateTimeKind.Unspecified);

    private static async Task<(StudyLifeDb Db, SqliteConnection Connection, CoreOnlyFeedbackStore Store,
        FeedbackService Feedback, UnifiedFeedbackService Unified, Seeded Seeded)> NewWorldAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite(connection).Options;
        var db = new StudyLifeDb(options, new TestCurrentUserAccessor { AuthUserId = Account });
        await db.Database.EnsureCreatedAsync();

        var s1 = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 1, CourseName = "数学",
            StartTime = Wall(10, 10, 0), EndTime = Wall(10, 10, 50), Topic = "函数",
        };
        var s2 = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 2, CourseName = "英语",
            StartTime = Wall(11, 10, 0), EndTime = Wall(11, 10, 45), Topic = "Unit 3",
        };
        var s3 = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 3, CourseName = "物理",
            StartTime = Wall(12, 10, 0), EndTime = Wall(12, 10, 40), Topic = "电场",
        };
        var s4 = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 4, CourseName = "化学",
            StartTime = Wall(12, 14, 0), EndTime = Wall(12, 14, 30), Topic = "平衡",
        };
        db.Sessions.AddRange(s1, s2, s3, s4);
        await db.SaveChangesAsync();
        db.PlanLaunchTasks.AddRange(
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "legacy-math", SessionId = s1.Id, SubjectId = "math",
                CourseId = 1, UpdatedAt = Wall(10, 11, 0), ActualMinutes = 30,
                CorrectCount = 10, TotalCount = 20, SelfNote = "旧备注",
            },
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "legacy-english", SessionId = s2.Id, SubjectId = "english",
                CourseId = 2, UpdatedAt = Wall(11, 11, 0), ActualMinutes = 40,
            },
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "legacy-chem", SessionId = s4.Id, SubjectId = "chem",
                CourseId = 4, UpdatedAt = Wall(12, 15, 0), ActualMinutes = 15,
            },
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "legacy-orphan", SessionId = null, SubjectId = "math",
                CourseId = 1, UpdatedAt = Wall(12, 9, 0), ActualMinutes = 22,
            });
        await db.SaveChangesAsync();

        var store = new CoreOnlyFeedbackStore(db);
        var feedback = new FeedbackService(store);
        var unified = new UnifiedFeedbackService(db, feedback, store);
        return (db, connection, store, feedback, unified, new Seeded(s1.Id, s2.Id, s3.Id, s4.Id));
    }

    private sealed record Seeded(int Math, int English, int Physics, int Chemistry);

    private static FeedbackSubmission Submission(
        string lessonId, string submissionId, FeedbackRegistrationKind? kind = null,
        int? minutes = null, long? expectedRevision = null) => new()
    {
        AccountId = Account,
        LessonId = lessonId,
        SubmissionId = submissionId,
        Kind = kind,
        ActualMinutes = minutes,
        ExpectedRevision = expectedRevision,
    };

    [Fact]
    public async Task Legacy_only_history_is_visible_and_counted_once_with_unplaced_rows_reported()
    {
        var (db, connection, _, _, unified, seeded) = await NewWorldAsync();
        await using (connection)
        await using (db)
        {
            var view = await unified.GetLessonAsync(Account, $"s:{seeded.Math}");
            Assert.NotNull(view);
            Assert.Equal(FeedbackState.LegacyRecorded, view!.State);
            Assert.Equal(30, view.ConfirmedMinutes);
            Assert.True(view.HasRecord);
            Assert.True(view.CountsAsConfirmedRecord);
            Assert.Equal("legacy", view.RecordSource);
            Assert.Equal(0, view.Record!.Revision); // D5 first submission uses ExpectedRevision 0
            Assert.Equal(10, view.Record.CorrectCount);
            Assert.Equal("旧备注", view.Record.SelfNote);
            Assert.Equal("s:" + seeded.Math, view.Record.LessonId);

            var stats = await unified.GetStatsAsync(Account, From, To);
            // math 30 + english 40 + chemistry 15 (all three are legacy rows in range).
            Assert.Equal(85, stats.ConfirmedMinutes);
            Assert.Equal(3, stats.RecordCount);
            Assert.Equal(3, stats.StudiedRecordCount);
            Assert.Equal(3, stats.Sources.LegacyConfirmedRecordCount);
            Assert.Equal(0, stats.Sources.NewConfirmedRecordCount);
            Assert.Equal(0, stats.Sources.LegacySupersededRecordCount);
            Assert.Equal(1, stats.Sources.UnplacedLegacyRecordCount);
            Assert.Equal(22, stats.Sources.UnplacedLegacyConfirmedMinutes);
            var unplaced = Assert.Single(stats.UnplacedLegacy);
            Assert.Equal("legacy-orphan", unplaced.TaskKey);
            Assert.Equal(22, unplaced.ConfirmedMinutes);
            Assert.Equal(30, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 10)).ConfirmedMinutes);
            Assert.Equal(40, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 11)).ConfirmedMinutes);
            Assert.Equal(15, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 12)).ConfirmedMinutes);
        }
    }

    [Fact]
    public async Task D5_record_merges_with_legacy_fallback_then_explicit_corrections_win()
    {
        var (db, connection, _, feedback, unified, seeded) = await NewWorldAsync();
        await using (connection)
        await using (db)
        {
            var saved = await feedback.SaveAsync(Account, Submission(
                $"s:{seeded.Math}", "d7-math-1", FeedbackRegistrationKind.Partial, 25, 0));
            Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);

            var afterMath = await unified.GetLessonAsync(Account, $"s:{seeded.Math}");
            Assert.Equal(FeedbackState.Partial, afterMath!.State);
            Assert.Equal(25, afterMath.ConfirmedMinutes);
            Assert.Equal("merged", afterMath.RecordSource); // legacy stats/self-note fallback still merged
            Assert.Equal(1, afterMath.Record!.Revision);
            Assert.Equal("旧备注", afterMath.Record.SelfNote); // untouched old note until D5 supplies one
            Assert.Equal(10, afterMath.Record.CorrectCount);

            var stats = await unified.GetStatsAsync(Account, From, To);
            Assert.Equal(80, stats.ConfirmedMinutes);
            Assert.Equal(3, stats.RecordCount);
            Assert.Equal(1, stats.Sources.NewConfirmedRecordCount);
            Assert.Equal(2, stats.Sources.LegacyConfirmedRecordCount);
            Assert.Equal(1, stats.Sources.LegacySupersededRecordCount);

            // A D5 record that only adds completion/self-report must not erase the legacy
            // confirmed duration: D5's null Kind means "do not touch duration".
            var onlyFeedback = new FeedbackSubmission
            {
                AccountId = Account,
                LessonId = $"s:{seeded.English}",
                SubmissionId = "d7-eng-1",
                Completed = true,
                SelfFeedback = "shaky",
                ExpectedRevision = 0,
            };
            var savedOnly = await feedback.SaveAsync(Account, onlyFeedback);
            Assert.Equal(FeedbackSaveOutcome.Saved, savedOnly.Outcome);
            var english = await unified.GetLessonAsync(Account, $"s:{seeded.English}");
            Assert.Equal(FeedbackState.LegacyRecorded, english!.State);
            Assert.Equal(40, english.ConfirmedMinutes);
            Assert.True(english.Record!.Completed);
            Assert.Equal("shaky", english.Record.SelfFeedback);
            Assert.Equal("merged", english.RecordSource);
            Assert.Equal(80, (await unified.GetStatsAsync(Account, From, To)).ConfirmedMinutes);

            var corrected = await feedback.SaveAsync(Account, Submission(
                $"s:{seeded.Math}", "d7-math-2", FeedbackRegistrationKind.Partial, 20, 1));
            Assert.Equal(FeedbackSaveOutcome.Corrected, corrected.Outcome);
            Assert.Equal(75, (await unified.GetStatsAsync(Account, From, To)).ConfirmedMinutes);

            var correctedEnglish = await feedback.SaveAsync(Account, Submission(
                $"s:{seeded.English}", "d7-eng-2", FeedbackRegistrationKind.NotStudied, null, 1));
            Assert.Equal(FeedbackSaveOutcome.Corrected, correctedEnglish.Outcome);
            var finalStats = await unified.GetStatsAsync(Account, From, To);
            Assert.Equal(35, finalStats.ConfirmedMinutes);
            Assert.Equal(3, finalStats.RecordCount);
            Assert.Equal(2, finalStats.StudiedRecordCount);
            Assert.Equal(2, finalStats.Sources.NewConfirmedRecordCount);
            Assert.Equal(1, finalStats.Sources.LegacyConfirmedRecordCount);
            Assert.Equal(2, finalStats.Sources.LegacySupersededRecordCount);
            var finalEnglish = await unified.GetLessonAsync(Account, $"s:{seeded.English}");
            Assert.Equal(FeedbackState.NotStudied, finalEnglish!.State);
            Assert.Equal(0, finalEnglish.ConfirmedMinutes);

            // The old rows are not migrated or rewritten by the unified read.
            db.ChangeTracker.Clear();
            var mathTask = await db.PlanLaunchTasks.IgnoreQueryFilters()
                .SingleAsync(t => t.TaskKey == "legacy-math");
            Assert.Equal(30, mathTask.ActualMinutes);
            Assert.Equal("旧备注", mathTask.SelfNote);
            var englishTask = await db.PlanLaunchTasks.IgnoreQueryFilters()
                .SingleAsync(t => t.TaskKey == "legacy-english");
            Assert.Equal(40, englishTask.ActualMinutes);
        }
    }

    [Fact]
    public async Task Multiple_old_tasks_for_one_session_are_counted_once_and_withdrawn_history_survives()
    {
        var (db, connection, _, _, unified, seeded) = await NewWorldAsync();
        await using (connection)
        await using (db)
        {
            // Two old task rows for the same original session: the newest row is the only one
            // counted (the legacy table has no per-lesson uniqueness).
            db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "legacy-math-older", SessionId = seeded.Math,
                SubjectId = "math", CourseId = 1, UpdatedAt = Wall(10, 10, 59), ActualMinutes = 90,
            });
            await db.SaveChangesAsync();
            var before = await unified.GetStatsAsync(Account, From, To);
            // Newest legacy task for s:math is still legacy-math (UpdatedAt 11:00, 30 minutes).
            Assert.Equal(85, before.ConfirmedMinutes);
            Assert.Equal(3, before.RecordCount);

            // Delete the math session (withdraw) without any D5 record: history stays readable
            // with the legacy values and leaves the day buckets (legacy schema has no date
            // snapshot), while the session-less orphan and withdrawn rows are reported.
            var math = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == seeded.Math);
            db.Sessions.Remove(math);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var withdrawn = await unified.GetLessonAsync(Account, $"s:{seeded.Math}");
            Assert.NotNull(withdrawn);
            Assert.True(withdrawn!.Lesson.IsWithdrawn);
            Assert.Equal(30, withdrawn.ConfirmedMinutes);
            Assert.Equal("legacy", withdrawn.RecordSource);
            var after = await unified.GetStatsAsync(Account, From, To);
            Assert.Equal(55, after.ConfirmedMinutes); // English 40 + Chemistry 15 in the day buckets
            Assert.Equal(2, after.RecordCount);
            Assert.Equal(2, after.Sources.UnplacedLegacyRecordCount);
            Assert.Equal(52, after.Sources.UnplacedLegacyConfirmedMinutes); // math 30 + orphan 22
            Assert.Contains(after.UnplacedLegacy, u => u.TaskKey == "legacy-math");
            Assert.Contains(after.UnplacedLegacy, u => u.TaskKey == "legacy-orphan");

            // A D5 record keeps its archived date and still counts after the session row is gone.
            db.ChangeTracker.Clear();
            var physics = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == seeded.Physics);
            db.Sessions.Remove(physics);
            await db.SaveChangesAsync();
            // Without a session row the store has no lesson facts, so a D5 save is impossible
            // (LessonNotFound) - create the record against the live session first in a separate
            // flow. Here we only verify an existing D5 row would be archived by direct seeding.
            var directRecord = new CoreOnlyFeedbackRecordEntity
            {
                AuthUserId = Account,
                LessonId = "s:" + seeded.Chemistry,
                PlanVersion = "d7-test",
                LessonStartsAtUtc = Wall(12, 14, 0).ToUniversalTime(),
                LessonEndsAtUtc = Wall(12, 14, 30).ToUniversalTime(),
                SubjectId = "chem",
                Topic = "平衡",
                RegistrationKind = (int)FeedbackRegistrationKind.Partial,
                ActualMinutes = 18,
                Revision = 1,
                ConfirmedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            db.CoreOnlyFeedbackRecords.Add(directRecord);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var chemistry = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == seeded.Chemistry);
            db.Sessions.Remove(chemistry);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var archived = await unified.GetLessonAsync(Account, $"s:{seeded.Chemistry}");
            Assert.NotNull(archived);
            Assert.True(archived!.Lesson.IsWithdrawn);
            Assert.Equal(FeedbackState.Partial, archived.State);
            Assert.Equal(18, archived.ConfirmedMinutes);
            var final = await unified.GetStatsAsync(Account, From, To);
            Assert.Equal(58, final.ConfirmedMinutes); // English 40 + archived chemistry 18
            Assert.Equal(2, final.RecordCount);
            Assert.Equal(1, final.Sources.NewConfirmedRecordCount);
            Assert.Equal(1, final.Sources.LegacyConfirmedRecordCount);
        }
    }
}
