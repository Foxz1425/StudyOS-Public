// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Tests.CoreOnly.U5;

/// <summary>
/// U5 data-integrity regressions for the D7 unified legacy reader. The production 2026-12-17/18
/// snapshot has two completed legacy lessons (23 + 77 minutes on 12-05), 29 other old lessons
/// without any confirmed record, and no D5 rows. These tests use the same shape (in an isolated
/// in-memory database) to pin the original lesson facts and the completion-vs-unknown distinction.
/// </summary>
public class LegacyHistoryCompatibilityTests
{
    private const int Account = 1;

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

        var english = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 100009, CourseName = "英语",
            StartTime = Wall(5, 14, 30), EndTime = Wall(5, 14, 50),
            Topic = "英语词汇与复习", IsCompleted = true,
        };
        var chem = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 100011, CourseName = "化学",
            StartTime = Wall(5, 15, 0), EndTime = Wall(5, 16, 30),
            Topic = "示例化学：反应速率与气体平衡第7–8节", IsCompleted = true,
        };
        var physics = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 100010, CourseName = "物理",
            StartTime = Wall(7, 15, 0), EndTime = Wall(7, 16, 30),
            Topic = "静电场：第2–3讲", IsCompleted = true,
        };
        var mathA = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 100008, CourseName = "数学",
            StartTime = Wall(8, 17, 20), EndTime = Wall(8, 18, 50),
            Topic = "立体几何大题：空间向量与证明",
        };
        var mathB = new StudySessionEntity
        {
            AuthUserId = Account, CourseId = 100008, CourseName = "数学",
            StartTime = Wall(8, 16, 45), EndTime = Wall(8, 17, 15),
            Topic = "立体几何大题检测",
        };
        db.Sessions.AddRange(english, chem, physics, mathA, mathB);
        await db.SaveChangesAsync();

        db.PlanLaunchTasks.AddRange(
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "demo-launch-2026-12-05-06", SessionId = english.Id,
                SubjectId = "english", CourseId = 100009, UpdatedAt = Wall(5, 19, 18),
                ActualMinutes = 23, SelfFeedback = "mastered", CompletedAt = Wall(5, 19, 18),
            },
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "v4-launch-2026-12-05-02", SessionId = chem.Id,
                SubjectId = "chem", CourseId = 100011, UpdatedAt = Wall(5, 21, 35),
                ActualMinutes = 77, SelfFeedback = "shaky", CompletedAt = Wall(5, 21, 35),
            },
            new PlanLaunchTaskEntity
            {
                // Sessions.IsCompleted is the only completion evidence here; no task feedback
                // field was ever written. This must remain a record, but with unknown minutes.
                AuthUserId = Account, TaskKey = "v4-launch-2026-12-07-02", SessionId = physics.Id,
                SubjectId = "physics", CourseId = 100010, UpdatedAt = Wall(7, 17, 0),
            },
            new PlanLaunchTaskEntity
            {
                // A re-planned legacy lesson kept a different TaskKey from its original import;
                // the unified identity is the real session id, so its history must still match.
                AuthUserId = Account, TaskKey = "ai-7-02", SessionId = mathA.Id,
                SubjectId = "math", CourseId = 100008, UpdatedAt = Wall(8, 20, 0),
            },
            new PlanLaunchTaskEntity
            {
                AuthUserId = Account, TaskKey = "v4-launch-2026-12-08-03", SessionId = mathB.Id,
                SubjectId = "math", CourseId = 100008, UpdatedAt = Wall(8, 20, 1),
            });
        await db.SaveChangesAsync();

        var store = new CoreOnlyFeedbackStore(db);
        var feedback = new FeedbackService(store);
        var unified = new UnifiedFeedbackService(db, feedback, store);
        var seeded = new Seeded(english.Id, chem.Id, physics.Id, mathA.Id, mathB.Id);
        return (db, connection, store, feedback, unified, seeded);
    }

    private sealed record Seeded(int English, int Chemistry, int Physics, int MathA, int MathB);

    [Fact]
    public async Task Live_legacy_lesson_view_uses_original_session_date_topic_and_completion()
    {
        var (db, connection, _, _, unified, seeded) = await NewWorldAsync();
        await using (connection)
        await using (db)
        {
            var view = await unified.GetLessonAsync(Account, $"s:{seeded.English}");

            Assert.NotNull(view);
            Assert.Equal(FeedbackState.LegacyRecorded, view!.State);
            Assert.Equal(23, view.ConfirmedMinutes);
            Assert.True(view.HasRecord);
            Assert.True(view.CountsAsConfirmedRecord);
            Assert.Equal("legacy", view.RecordSource);

            // These facts live on the Sessions row, not on task.UpdatedAt (19:18).
            Assert.Equal(StudyTime.FromBeijingWallClock(Wall(5, 14, 30)), view.Record!.LessonStartsAt);
            Assert.Equal(StudyTime.FromBeijingWallClock(Wall(5, 14, 50)), view.Record.LessonEndsAt);
            Assert.Equal("英语词汇与复习", view.Record.Topic);
            Assert.True(view.Record.Completed);
            Assert.Equal("mastered", view.Record.SelfFeedback);

            var chem = await unified.GetLessonAsync(Account, $"s:{seeded.Chemistry}");
            Assert.NotNull(chem);
            Assert.Equal(77, chem!.ConfirmedMinutes);
        Assert.Equal("示例化学：反应速率与气体平衡第7–8节", chem.Record!.Topic);
            Assert.Equal(StudyTime.FromBeijingWallClock(Wall(5, 15, 0)), chem.Record.LessonStartsAt);
            Assert.Equal("shaky", chem.Record.SelfFeedback);
        }
    }

    [Fact]
    public async Task Session_completion_without_task_fields_is_a_record_with_unknown_minutes_not_zero()
    {
        var (db, connection, _, _, unified, seeded) = await NewWorldAsync();
        await using (connection)
        await using (db)
        {
            var view = await unified.GetLessonAsync(Account, $"s:{seeded.Physics}");
            Assert.NotNull(view);
            Assert.True(view!.HasRecord);
            Assert.True(view.Record!.Completed);
            Assert.Equal("legacy", view.RecordSource);
            Assert.Null(view.ConfirmedMinutes);
            Assert.Null(view.Record.ActualMinutes);
            Assert.False(view.CountsAsConfirmedRecord);
            Assert.Equal(FeedbackState.Unregistered, view.State);
        }
    }

    [Fact]
    public async Task Production_shaped_history_is_100_minutes_in_the_full_range_but_zero_in_the_current_week()
    {
        var (db, connection, _, _, unified, seeded) = await NewWorldAsync();
        await using (connection)
        await using (db)
        {
            var full = await unified.GetStatsAsync(Account, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));
            Assert.Equal(100, full.ConfirmedMinutes);
            Assert.Equal(2, full.RecordCount);
            Assert.Equal(2, full.StudiedRecordCount);
            Assert.Equal(2, full.Sources.LegacyConfirmedRecordCount);
            Assert.Equal(0, full.Sources.NewConfirmedRecordCount);
            Assert.Equal(0, full.Sources.UnplacedLegacyRecordCount);
            Assert.Equal(100, full.Days.Single(d => d.Date == new DateOnly(2026, 12, 5)).ConfirmedMinutes);
            Assert.All(full.Days.Where(d => d.Date != new DateOnly(2026, 12, 5)),
                d => Assert.Equal(0, d.ConfirmedMinutes));
            Assert.Equal(100, full.Weeks.Single(w => w.WeekStart == new DateOnly(2026, 11, 30)).ConfirmedMinutes);

            // The 2026-12-17/18 mobile "last 7 days" window is 12-12..12-18 (or 12-11..12-17):
            // the completed lessons are older than the window, so its legitimately-zero display is
            // not evidence that they were deleted.
            var currentWeek = await unified.GetStatsAsync(Account, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
            Assert.Equal(0, currentWeek.ConfirmedMinutes);
            Assert.Equal(0, currentWeek.RecordCount);

            // 12-08 has planned sessions but no formal study record at all. Unknown stays null.
            var diagnosticDay = await unified.GetStatsAsync(Account, new DateOnly(2026, 12, 8), new DateOnly(2026, 12, 8));
            Assert.Equal(0, diagnosticDay.ConfirmedMinutes);
            Assert.Equal(0, diagnosticDay.RecordCount);

            var math = await unified.GetLessonAsync(Account, $"s:{seeded.MathA}");
            Assert.NotNull(math);
            Assert.False(math!.HasRecord);
            Assert.Null(math.ConfirmedMinutes);
            Assert.Null(math.Record);
            Assert.Equal("none", math.RecordSource);
            Assert.NotEqual(FeedbackState.NotStudied, math.State);

            // The AI-replaced TaskKey does not sever the lesson link: identity is s:<sessionId>.
            var mathWithChangedKey = await unified.GetLessonAsync(Account, $"s:{seeded.MathB}");
            Assert.NotNull(mathWithChangedKey);
            Assert.False(mathWithChangedKey!.HasRecord);
            Assert.Null(mathWithChangedKey.Record);
        }
    }

    [Fact]
    public async Task D5_completion_only_submission_preserves_legacy_Session_IsCompleted_completion()
    {
        var (db, connection, _, feedback, unified, seeded) = await NewWorldAsync();
        await using (connection)
        await using (db)
        {
            // Physics is completed only through Sessions.IsCompleted and has no minutes.
            var saved = await feedback.SaveAsync(Account, new FeedbackSubmission
            {
                AccountId = Account,
                LessonId = $"s:{seeded.Physics}",
                SubmissionId = "u5-physics-1",
                Completed = false,
                SelfFeedback = "shaky",
                ExpectedRevision = 0,
            });
            Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);

            var view = await unified.GetLessonAsync(Account, $"s:{seeded.Physics}");
            Assert.NotNull(view);
            Assert.Equal("merged", view!.RecordSource);
            Assert.True(view.Record!.Completed); // legacy true OR D5 false
            Assert.Equal("shaky", view.Record.SelfFeedback);
            Assert.Null(view.ConfirmedMinutes);
            Assert.False(view.CountsAsConfirmedRecord);
            Assert.Equal(100, (await unified.GetStatsAsync(
                Account, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31))).ConfirmedMinutes);
        }
    }

    [Fact]
    public void Legacy_feedback_evidence_covers_every_feedback_field_and_session_completion()
    {
        var empty = new PlanLaunchTaskEntity();
        Assert.False(LegacyFeedbackEvidence.HasTaskRecord(empty));
        Assert.False(LegacyFeedbackEvidence.HasLegacyRecord(empty, null));
        Assert.False(LegacyFeedbackEvidence.HasLegacyRecord(empty, new StudySessionEntity()));

        var sessionCompleted = new StudySessionEntity { IsCompleted = true };
        Assert.False(LegacyFeedbackEvidence.HasTaskRecord(empty));
        Assert.True(LegacyFeedbackEvidence.HasLegacyRecord(empty, sessionCompleted));

        var fields = new (string Name, Action<PlanLaunchTaskEntity> Set)[]
        {
            ("ActualMinutes", t => t.ActualMinutes = 0), // explicit 0 = confirmed "not studied"
            ("CompletedAt", t => t.CompletedAt = Wall(5, 19, 0)),
            ("CorrectCount", t => t.CorrectCount = 0),
            ("TotalCount", t => t.TotalCount = 16),
            ("RawScore", t => t.RawScore = 0m),
            ("SelfFeedback", t => t.SelfFeedback = "shaky"),
            ("SelfNote", t => t.SelfNote = "note"),
            ("Blocker", t => t.Blocker = "lg 漏洞"),
            ("VideoResumeSeconds", t => t.VideoResumeSeconds = 0),
        };
        foreach (var (name, set) in fields)
        {
            var task = new PlanLaunchTaskEntity();
            set(task);
            Assert.True(LegacyFeedbackEvidence.HasTaskRecord(task), name);
            Assert.True(LegacyFeedbackEvidence.HasLegacyRecord(task, null), name);
        }
    }
}
