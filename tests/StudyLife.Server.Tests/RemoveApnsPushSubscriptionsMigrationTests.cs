// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;

namespace StudyLife.Server.Tests;

/// <summary>
/// The data migration that retires the direct Apple way (RemoveApnsPushSubscriptions), on a real
/// SQLite file at the schema before it: rows with channel "apns" can never be served again and are
/// deleted; browsers' rows, Live Activity tokens (the relay way pushes through them) and relay
/// registrations stay.
/// </summary>
public class RemoveApnsPushSubscriptionsMigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"studylife-rmapns-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        using (var poolProbe = new SqliteConnection($"Data Source={_dbPath}"))
            SqliteConnection.ClearPool(poolProbe);
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ApnsRowsAreDeleted_EverythingElseStays()
    {
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite($"Data Source={_dbPath}").Options;
        using var db = new StudyLifeDb(options, new TestCurrentUserAccessor());
        var migrator = db.GetInfrastructure().GetRequiredService<IMigrator>();
        await migrator.MigrateAsync("AddPushRelayIdentity"); // the schema before this change
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "PushSubscriptions" ("AuthUserId", "Endpoint", "P256dh", "Auth", "Channel", "ApnsToken", "UserAgent", "CreatedAt")
            VALUES (1, 'apns:aabbccddeeff0011', '', '', 'apns', 'aabbccddeeff0011', 'Alex'' iPhone', '2026-11-01 10:00:00'),
                   (1, 'apns:0011223344556677', '', '', 'apns', '0011223344556677', NULL, NULL),
                   (1, 'https://push.example.com/web', 'p', 'a', 'webpush', NULL, 'Firefox', '2026-11-02 10:00:00')
            """);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "LiveActivityTokens" ("AuthUserId", "AuthSessionId", "Token", "UpdatedAt")
            VALUES (1, 7, '0123456789abcdef0123456789abcdef', '2026-12-01 10:00:00')
            """);

        await db.Database.MigrateAsync();

        var rows = await db.PushSubscriptions.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        var remaining = Assert.Single(rows);
        Assert.Equal("webpush", remaining.Channel);
        Assert.Equal("https://push.example.com/web", remaining.Endpoint);
        Assert.Equal("0123456789abcdef0123456789abcdef",
            Assert.Single(await db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking().ToListAsync()).Token);
    }

    [Fact]
    public async Task OnAnInstallationWithoutApnsRows_ItChangesNothing()
    {
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite($"Data Source={_dbPath}").Options;
        using var db = new StudyLifeDb(options, new TestCurrentUserAccessor());
        await db.Database.MigrateAsync();

        Assert.Empty(await db.PushSubscriptions.IgnoreQueryFilters().AsNoTracking().ToListAsync());
    }
}
