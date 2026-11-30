// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// The Live Activity push token is stored per device (sign-in session), not per user: every device
/// of a user with a running activity keeps its own token, and signing out on one device removes
/// only that device's. Real HTTP stack, one session per "device".
/// </summary>
public class LiveActivityTokenPerDeviceTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private const string Path = "/api/timerstate/liveactivity-token";
    private readonly CustomWebApplicationFactory _factory;

    public LiveActivityTokenPerDeviceTests(CustomWebApplicationFactory factory) => _factory = factory;

    // The factory (and its database) is shared by the tests of this class and the per-user cap
    // counts every device of the user - each test starts from "no device has an activity".
    public Task InitializeAsync() =>
        _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync());

    public Task DisposeAsync() => Task.CompletedTask;

    private static string NewToken() => "la" + Guid.NewGuid().ToString("N");

    /// <summary>A fresh sign-in session of the default user = one more device.</summary>
    private async Task<(HttpClient Device, int SessionId)> NewDeviceAsync()
    {
        var token = await SessionTestHelpers.IssueSessionAsync(_factory);
        var sessionId = await _factory.WithDbAsync(db =>
        {
            var hash = AuthSessionService.HashToken(token);
            return db.AuthSessions.Where(s => s.TokenHash == hash).Select(s => s.Id).SingleAsync();
        });
        return (SessionTestHelpers.ClientWithSession(_factory, token), sessionId);
    }

    private static async Task RegisterAsync(HttpClient device, string token) =>
        Assert.Equal(HttpStatusCode.OK, (await device.PutAsJsonAsync(Path,
            new LiveActivityPushTokenDto { Token = token })).StatusCode);

    private Task<List<LiveActivityTokenEntity>> RowsAsync(params string[] tokens) =>
        _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking()
            .Where(t => tokens.Contains(t.Token)).ToListAsync());

    private Task<List<LiveActivityTokenEntity>> RowsOfSessionAsync(int sessionId) =>
        _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.AuthSessionId == sessionId).ToListAsync());

    [Fact]
    public async Task TwoDevices_EachKeepTheirOwnToken_TheSecondDoesNotOverwriteTheFirst()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        var phoneToken = NewToken();
        var tabletToken = NewToken();

        await RegisterAsync(phone, phoneToken);
        await RegisterAsync(tablet, tabletToken);

        Assert.Equal(phoneToken, Assert.Single(await RowsOfSessionAsync(phoneSession)).Token);
        Assert.Equal(tabletToken, Assert.Single(await RowsOfSessionAsync(tabletSession)).Token);
    }

    [Fact]
    public async Task SignOutOnOneDevice_RemovesOnlyThatDevicesToken()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await RegisterAsync(phone, NewToken());
        await RegisterAsync(tablet, NewToken());

        Assert.Equal(HttpStatusCode.NoContent, (await tablet.PostAsync("/api/auth/logout", null)).StatusCode);

        Assert.Empty(await RowsOfSessionAsync(tabletSession));
        Assert.Single(await RowsOfSessionAsync(phoneSession));
    }

    [Fact]
    public async Task ExplicitDeleteOnOneDevice_KeepsTheOtherDevicesToken()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await RegisterAsync(phone, NewToken());
        await RegisterAsync(tablet, NewToken());

        Assert.Equal(HttpStatusCode.NoContent, (await tablet.DeleteAsync(Path)).StatusCode);

        Assert.Empty(await RowsOfSessionAsync(tabletSession));
        Assert.Single(await RowsOfSessionAsync(phoneSession));
    }

    [Fact]
    public async Task ClearingOnOneDevice_WithANullToken_KeepsTheOtherDevicesToken()
    {
        // The app of an older version ends the activity with PUT {token: null}.
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await RegisterAsync(phone, NewToken());
        await RegisterAsync(tablet, NewToken());

        Assert.Equal(HttpStatusCode.OK, (await tablet.PutAsJsonAsync(Path, new LiveActivityPushTokenDto { Token = null })).StatusCode);

        Assert.Empty(await RowsOfSessionAsync(tabletSession));
        Assert.Single(await RowsOfSessionAsync(phoneSession));
    }

    [Fact]
    public async Task RevokeOthers_RemovesTheRevokedDevicesTokens_ButNotTheCallers()
    {
        var current = _factory.CreateClient(); // the factory's own seeded session
        var (other, otherSession) = await NewDeviceAsync();
        var mine = NewToken();
        await RegisterAsync(current, mine);
        await RegisterAsync(other, NewToken());

        Assert.Equal(HttpStatusCode.NoContent, (await current.PostAsync("/api/auth/sessions/revoke-others", null)).StatusCode);

        Assert.Empty(await RowsOfSessionAsync(otherSession));
        Assert.Single(await RowsAsync(mine));
    }

    [Fact]
    public async Task TokenRotation_ReplacesTheDevicesRow_InsteadOfAddingOne()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var first = NewToken();
        var rotated = NewToken();

        await RegisterAsync(phone, first);
        await RegisterAsync(phone, rotated);

        Assert.Equal(rotated, Assert.Single(await RowsOfSessionAsync(phoneSession)).Token);
        Assert.Empty(await RowsAsync(first));
    }

    [Fact]
    public async Task SameTokenFromANewSessionOfTheDevice_MovesTheRow_NoDuplicate()
    {
        // The device signed out and in again: new session, same running activity, same token.
        var (before, beforeSession) = await NewDeviceAsync();
        var (after, afterSession) = await NewDeviceAsync();
        var token = NewToken();

        await RegisterAsync(before, token);
        await RegisterAsync(after, token);

        var row = Assert.Single(await RowsAsync(token));
        Assert.Equal(afterSession, row.AuthSessionId);
        Assert.Empty(await RowsOfSessionAsync(beforeSession));
    }

    [Fact]
    public async Task OneUsersToken_IsInvisibleToAnotherUsersDeviceOperations()
    {
        var http = new AccountHttp(_factory);
        var (aliceToken, _, aliceId) = await http.NewUserAsync("LaPerDeviceAlice");
        var (bobToken, _, bobId) = await http.NewUserAsync("LaPerDeviceBob");
        foreach (var (session, token) in new[] { (aliceToken, NewToken()), (bobToken, NewToken()) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, Path) { Content = JsonContent.Create(new LiveActivityPushTokenDto { Token = token }) };
            request.Headers.Add(AuthSessionService.TokenHeaderName, session);
            Assert.Equal(HttpStatusCode.OK, (await http.Client.SendAsync(request)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(HttpMethod.Delete, Path, aliceToken)).StatusCode);

        var rows = await _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.AuthUserId == aliceId || t.AuthUserId == bobId).ToListAsync());
        Assert.Equal(bobId, Assert.Single(rows).AuthUserId);
    }

    [Fact]
    public async Task TokensPerUser_AreCapped_OldestReplaced()
    {
        var tokens = Enumerable.Range(0, LiveActivityTokenService.MaxTokensPerUser + 3).Select(_ => NewToken()).ToList();
        const int userId = 1; // the user the factory's query filter resolves to
        // Start from an empty slate: the cap counts every device of the user, including the ones
        // the other tests of this class registered.
        await _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync());

        await _factory.WithDbAsync(async db =>
        {
            var service = new LiveActivityTokenService(db, new TestCurrentUserAccessor { AuthUserId = userId });
            for (var i = 0; i < tokens.Count; i++)
            {
                await service.SetAsync(tokens[i], 5000 + i);
                // Distinct, increasing UpdatedAt so "oldest" is well defined.
                await db.LiveActivityTokens.IgnoreQueryFilters()
                    .Where(t => t.Token == tokens[i])
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.UpdatedAt, DateTime.UtcNow.AddMinutes(i)));
            }
        });

        var stored = await _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.AuthUserId == userId).Select(t => t.Token).ToListAsync());
        Assert.Equal(LiveActivityTokenService.MaxTokensPerUser, stored.Count);
        Assert.DoesNotContain(tokens[0], stored);
        Assert.Contains(tokens[^1], stored);
    }
}

/// <summary>
/// Compatibility with what already exists: a credential that is not a session (API key) and the
/// token rows migrated from the former per-user column have no session. They keep working, and
/// are replaced - never duplicated - once a session registers the same token.
/// </summary>
public class LiveActivityTokenLegacyCompatibilityTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public LiveActivityTokenLegacyCompatibilityTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static string NewToken() => "la" + Guid.NewGuid().ToString("N");

    private Task<T> WithServiceAsync<T>(Func<LiveActivityTokenService, Task<T>> action) =>
        _factory.WithDbAsync(db => action(new LiveActivityTokenService(db, new TestCurrentUserAccessor())));

    private Task<List<LiveActivityTokenEntity>> RowsAsync(string token) =>
        _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Token == token).ToListAsync());

    [Fact]
    public async Task ASessionlessRegistration_IsStoredAsTheUsersSingleSessionlessRow()
    {
        var first = NewToken();
        var second = NewToken();

        await WithServiceAsync(async s => { await s.SetAsync(first, null); return 0; });
        await WithServiceAsync(async s => { await s.SetAsync(second, null); return 0; });

        Assert.Empty(await RowsAsync(first));
        var row = Assert.Single(await RowsAsync(second));
        Assert.Null(row.AuthSessionId);
    }

    [Fact]
    public async Task ASessionRegisteringTheSameTokenAsAMigratedRow_TakesItOver_WithoutADuplicate()
    {
        var token = NewToken();
        await _factory.WithDbAsync(async db =>
        {
            // What the migration leaves behind for an existing per-user token.
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity
            {
                AuthUserId = 1,
                AuthSessionId = null,
                Token = token,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });

        // The updated app of that device registers the same token again.
        await WithServiceAsync(async s => { await s.SetAsync(token, 7001); return 0; });

        var row = Assert.Single(await RowsAsync(token));
        Assert.Equal(7001, row.AuthSessionId);
    }

    [Fact]
    public async Task ADifferentDevicesRegistration_LeavesTheMigratedRowAlone()
    {
        var migrated = NewToken();
        var other = NewToken();
        await _factory.WithDbAsync(async db =>
        {
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity
            {
                AuthUserId = 1,
                AuthSessionId = null,
                Token = migrated,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });

        await WithServiceAsync(async s => { await s.SetAsync(other, 7002); return 0; });

        Assert.Single(await RowsAsync(migrated)); // still pushed to; ends with a 410 or the retention
        Assert.Single(await RowsAsync(other));
    }

    [Fact]
    public async Task Retention_RemovesRowsOfVanishedSessionsAndStaleOnes_ButKeepsLiveOnes()
    {
        var now = DateTime.UtcNow;
        var orphan = NewToken();
        var stale = NewToken();
        var live = NewToken();
        var liveSessionless = NewToken();
        await _factory.WithDbAsync(async db =>
        {
            var session = new AuthSessionEntity
            {
                AuthUserId = 1,
                TokenHash = $"la-live-{Guid.NewGuid():N}",
                IssuedAt = now.AddDays(-1),
                ExpiresAt = now.AddDays(80),
                HardExpiresAt = now.AddDays(170),
                LastUsedAt = now,
            };
            db.AuthSessions.Add(session);
            await db.SaveChangesAsync();
            db.LiveActivityTokens.AddRange(
                new LiveActivityTokenEntity { AuthUserId = 1, AuthSessionId = 987654, Token = orphan, UpdatedAt = now },
                new LiveActivityTokenEntity { AuthUserId = 1, AuthSessionId = session.Id, Token = live, UpdatedAt = now },
                new LiveActivityTokenEntity { AuthUserId = 1, AuthSessionId = null, Token = liveSessionless, UpdatedAt = now },
                new LiveActivityTokenEntity { AuthUserId = 1, AuthSessionId = null, Token = stale, UpdatedAt = now.AddDays(-3) });
            await db.SaveChangesAsync();
        });

        await _factory.WithDbAsync(db => new DataRetentionCleaner(new StudyLife.Server.Configuration.RetentionOptions()).RunAsync(db, now));

        Assert.Empty(await RowsAsync(orphan));
        Assert.Empty(await RowsAsync(stale));
        Assert.Single(await RowsAsync(live));
        Assert.Single(await RowsAsync(liveSessionless));
    }
}

/// <summary>
/// The data migration of PerDeviceLiveActivityTokens against a database at the previous schema:
/// an existing per-user token becomes one session-less row, the legacy column is emptied, rows
/// without a token create nothing.
/// </summary>
public class LiveActivityTokenMigrationTests : IDisposable
{
    private const string PreviousMigration = "20261119162900_AddPushSubscriptionSession";

    private readonly string _dbPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"studylife-latokenmig-{Guid.NewGuid():N}.db");

    private StudyLifeDb NewContext()
    {
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite($"Data Source={_dbPath}").Options;
        return new StudyLifeDb(options, new TestCurrentUserAccessor());
    }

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
    public async Task ExistingPerUserTokens_BecomeSessionlessRows_AndTheLegacyColumnIsEmptied()
    {
        using (var db = NewContext())
        {
            var migrator = db.GetInfrastructure().GetRequiredService<IMigrator>();
            await migrator.MigrateAsync(PreviousMigration);

            foreach (var (user, token) in new (int, string?)[] { (11, "legacytoken1111aaaa"), (12, null), (13, "") })
            {
                var tokenSql = token is null ? "NULL" : $"'{token}'"; // test constants, no user input
                var insert = string.Concat(
                    "INSERT INTO TimerState (AuthUserId, IsRunning, IsBreak, CurrentRound, TimerModeId, UpdatedAt, RowVersion, LiveActivityPushToken) VALUES (",
                    user.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ", 1, 0, 1, 1, '2026-11-01 10:00:00', 0, ", tokenSql, ");");
#pragma warning disable EF1002 // test-only constants
                await db.Database.ExecuteSqlRawAsync(insert);
#pragma warning restore EF1002
            }

            // Only up to this migration: the next one (PerDeviceTimerState) drops the legacy
            // column, whose emptying is what this test checks.
            await migrator.MigrateAsync(ThisMigration);
        }

        using (var db = NewContext())
        {
            var row = Assert.Single(await db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking().ToListAsync());
            Assert.Equal(11, row.AuthUserId);
            Assert.Null(row.AuthSessionId);
            Assert.Equal("legacytoken1111aaaa", row.Token);
            Assert.True(row.UpdatedAt > DateTime.UtcNow.AddMinutes(-5)); // "now", not the old timer row's date

            var remaining = await db.Database
                .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM TimerState WHERE LiveActivityPushToken IS NOT NULL")
                .SingleAsync();
            Assert.Equal(0, remaining);
        }
    }

    private const string ThisMigration = "20261129135256_PerDeviceLiveActivityTokens";
}
