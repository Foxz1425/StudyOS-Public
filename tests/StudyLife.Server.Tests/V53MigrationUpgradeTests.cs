// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// V5.3 migration chain on an isolated SQLite file: start from the last V5.2 migration, seed a real
/// launch task, upgrade through the two AI teaching migrations and the self-feedback migration,
/// assert the old row survives with the new defaults and the new tables/columns exist, then roll the
/// database all the way back and assert the same row is still there.
///
/// This is the upgrade/rollback compatibility check without touching the dev or production file:
/// the production app only ever runs <c>Database.Migrate()</c> upwards, and the V5.2 binary simply
/// ignores the three new tables; the Down path is exercised here as the emergency lever.
/// </summary>
public class V53MigrationUpgradeTests : IDisposable
{
    private const string LastV52Migration = "20261203193432_StudyOsMobileStudyRun";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"studyos-v53-upgrade-{Guid.NewGuid():N}.db");

    private StudyLifeDb NewDb() => new(
        new DbContextOptionsBuilder<StudyLifeDb>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options,
        new TestCurrentUserAccessor { AuthUserId = 1 });

    public void Dispose()
    {
        // The SQLite connection pool can keep a file handle after the context is gone.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch (IOException)
            {
                // a test runner still holding the temp file must not fail the assertion run
            }
        }
    }

    [Fact]
    public async Task A_real_v52_row_survives_the_v53_upgrade_and_the_full_rollback()
    {
        await using (var db = NewDb())
        {
            await db.Database.MigrateAsync(LastV52Migration);
            // Seeded with the OLD schema on purpose: the current model already knows SelfFeedback,
            // so an entity insert here would try to write a column V5.2 does not have yet.
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO PlanLaunchTasks
                    (AuthUserId, TaskKey, SessionId, SubjectId, CourseId, TaskType, Instructions,
                     CompletionEvidence, StarterMinutes, EntryState, AttemptState, UpdatedAt)
                VALUES
                    (1, 'v4-launch-upgrade-01', NULL, 'chem', 1, 'independent_practice',
                     'UPGRADE-ROW-7731 做 6 道题', '独立完成并订正', 5, 'ready', 'not_started', '2026-12-04 08:00:00')
                """);
        }

        // ── upgrade to the full V5.3 chain ─────────────────────────────────
        await using (var db = NewDb())
        {
            await db.Database.MigrateAsync();
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.Contains("20261204064805_StudyOsV53AiTeachingCore", applied);
            Assert.Contains("20261204071251_StudyOsV53AiReliability", applied);
            Assert.Contains("20261204074151_StudyOsV53TaskSelfFeedback", applied);

            var task = await db.PlanLaunchTasks
                .SingleAsync(t => t.AuthUserId == 1 && t.TaskKey == "v4-launch-upgrade-01");
            Assert.Equal("UPGRADE-ROW-7731 做 6 道题", task.Instructions);
            Assert.Equal("", task.SelfFeedback);
            Assert.Null(task.SelfNote);
            Assert.Equal(0, await db.AiCoachSessions.CountAsync());
            Assert.Equal(0, await db.AiCoachMessages.CountAsync());
            Assert.Equal(0, await db.AiTeachingSummaries.CountAsync());

            // The new self-feedback column is writable on the upgraded database.
            task.SelfFeedback = AiTeachingFeedback.NotUnderstood;
            task.SelfNote = "UPGRADE-NOTE-4412";
            await db.SaveChangesAsync();
        }

        // ── emergency rollback: every V5.3 migration has a real Down ────────
        await using (var db = NewDb())
        {
            await db.Database.MigrateAsync(LastV52Migration);

            Assert.False(await TableExistsAsync(db, "AiCoachSessions"));
            Assert.False(await TableExistsAsync(db, "AiCoachMessages"));
            Assert.False(await TableExistsAsync(db, "AiTeachingSummaries"));
            Assert.Equal(1, await ScalarAsync(db, "SELECT COUNT(*) FROM PlanLaunchTasks WHERE TaskKey = 'v4-launch-upgrade-01'"));
            Assert.Equal(0, await ScalarAsync(db,
                "SELECT COUNT(*) FROM pragma_table_info('PlanLaunchTasks') WHERE name IN ('SelfFeedback', 'SelfNote')"));
            Assert.Equal(0, await ScalarAsync(db,
                "SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId LIKE '%StudyOsV53%'"));
        }

        // ── and the same chain can be applied again after the rollback ─────
        await using (var db = NewDb())
        {
            await db.Database.MigrateAsync();
            Assert.Equal(1, await ScalarAsync(db, "SELECT COUNT(*) FROM PlanLaunchTasks WHERE TaskKey = 'v4-launch-upgrade-01'"));
            Assert.Equal(1, await ScalarAsync(db, "SELECT COUNT(*) FROM pragma_table_info('PlanLaunchTasks') WHERE name = 'SelfFeedback'"));
            // A full Down/Up cycle drops the two new columns (and only their values). The production
            // rollback is the V5.2 binary on top of the upgraded file, which leaves them untouched;
            // this assertion only proves the migration's Down is honest and re-appliable.
            Assert.Equal("", await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == 1 && t.TaskKey == "v4-launch-upgrade-01")
                .Select(t => t.SelfFeedback).SingleAsync());
        }
    }

    private static async Task<bool> TableExistsAsync(StudyLifeDb db, string table)
    {
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$name";
        parameter.Value = table;
        command.Parameters.Add(parameter);
        return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }

    private static async Task<long> ScalarAsync(StudyLifeDb db, string sql)
    {
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
