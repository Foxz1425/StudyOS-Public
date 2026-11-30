// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// One focus timer per device (sign-in session): each device reads and writes only its own timer,
/// ending a session removes that device's timer and nothing else, and a credential that is not a
/// session (an add-on's API key) gets the representative timer - the most recently active running
/// one, else the most recently changed one. Real HTTP stack, one session per "device".
/// </summary>
public class PerDeviceTimerTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private const string Path = "/api/timerstate";
    private readonly CustomWebApplicationFactory _factory;

    public PerDeviceTimerTests(CustomWebApplicationFactory factory) => _factory = factory;

    // Shared factory and database: every test starts with no timer and no Live Activity token.
    public Task InitializeAsync() => _factory.WithDbAsync(async db =>
    {
        await db.TimerState.IgnoreQueryFilters().ExecuteDeleteAsync();
        await db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync();
    });

    public Task DisposeAsync() => Task.CompletedTask;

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

    private static TimerStateDto Running(int round, int modeId = 1) => new()
    {
        IsRunning = true,
        CurrentRound = round,
        TimerModeId = modeId,
        PhaseEndsAt = DateTime.Now.AddMinutes(20),
    };

    private static async Task<TimerStateDto> PutAsync(HttpClient client, TimerStateDto dto)
    {
        var response = await client.PutAsJsonAsync(Path, dto);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TimerStateDto>())!;
    }

    private static async Task<TimerStateDto> GetAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<TimerStateDto>(Path))!;

    private Task<List<TimerStateEntity>> RowsAsync() =>
        _factory.WithDbAsync(db => db.TimerState.IgnoreQueryFilters().AsNoTracking().ToListAsync());

    private async Task<string> GenerateTrayKeyAsync()
    {
        var response = await _factory.CreateClient().PostAsync("/api/settings/tray-api-key/generate", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonDocument>())!.RootElement.GetProperty("apiKey").GetString()!;
    }

    [Fact]
    public async Task TwoDevices_RunIndependentTimers_EachReadsOnlyItsOwn()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();

        await PutAsync(phone, Running(round: 1, modeId: 1));
        await PutAsync(tablet, Running(round: 3, modeId: 2));

        var phoneState = await GetAsync(phone);
        var tabletState = await GetAsync(tablet);
        Assert.Equal(1, phoneState.CurrentRound);
        Assert.Equal(1, phoneState.TimerModeId);
        Assert.Equal(3, tabletState.CurrentRound);
        Assert.Equal(2, tabletState.TimerModeId);

        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.AuthSessionId == phoneSession && r.CurrentRound == 1);
        Assert.Contains(rows, r => r.AuthSessionId == tabletSession && r.CurrentRound == 3);
    }

    [Fact]
    public async Task StartPauseStop_OnOneDevice_LeavesTheOtherDevicesTimerRunning()
    {
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        await PutAsync(phone, Running(round: 2));
        await PutAsync(tablet, Running(round: 1));

        // Pause on the tablet (keeps the study session), then stop it.
        await PutAsync(tablet, new TimerStateDto { IsRunning = false, CurrentRound = 1, TimerModeId = 1 });
        Assert.False((await GetAsync(tablet)).IsRunning);
        Assert.True((await GetAsync(phone)).IsRunning);

        await PutAsync(tablet, new TimerStateDto { IsRunning = false, CurrentRound = 0, TimerModeId = 1 });
        var phoneState = await GetAsync(phone);
        Assert.True(phoneState.IsRunning);
        Assert.Equal(2, phoneState.CurrentRound);

        // And the other way round: the phone stops, the tablet starts again - still independent.
        await PutAsync(phone, new TimerStateDto { IsRunning = false, TimerModeId = 1 });
        await PutAsync(tablet, Running(round: 1));
        Assert.False((await GetAsync(phone)).IsRunning);
        Assert.True((await GetAsync(tablet)).IsRunning);
    }

    [Fact]
    public async Task ADeviceWithoutATimer_ReadsAnIdleTimer_NotAnotherDevicesRunningOne()
    {
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        await PutAsync(phone, Running(round: 2));

        var tabletState = await GetAsync(tablet);

        Assert.False(tabletState.IsRunning);
        Assert.NotNull(tabletState.ServerNow);
    }

    [Fact]
    public async Task ClientSequence_IsJudgedPerDevice()
    {
        // Device clocks differ: the tablet's sequence numbers (unix ms) can be lower than the
        // phone's. They must not reject each other's pushes - each row keeps its own sequence.
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        var phonePush = Running(round: 1);
        phonePush.ClientSequence = 5_000;
        var tabletPush = Running(round: 4);
        tabletPush.ClientSequence = 1_000;

        await PutAsync(phone, phonePush);
        var accepted = await PutAsync(tablet, tabletPush);

        Assert.Equal(4, accepted.CurrentRound);
        Assert.Equal(1_000, accepted.ClientSequence);
    }

    [Fact]
    public async Task SignOutOnOneDevice_RemovesOnlyThatDevicesTimerAndToken()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await PutAsync(phone, Running(round: 2));
        await PutAsync(tablet, Running(round: 1));
        foreach (var (device, token) in new[] { (phone, "la-phone-" + Guid.NewGuid().ToString("N")), (tablet, "la-tablet-" + Guid.NewGuid().ToString("N")) })
            Assert.Equal(HttpStatusCode.OK, (await device.PutAsJsonAsync($"{Path}/liveactivity-token", new LiveActivityPushTokenDto { Token = token })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await tablet.PostAsync("/api/auth/logout", null)).StatusCode);

        var rows = await RowsAsync();
        var phoneRow = Assert.Single(rows);
        Assert.Equal(phoneSession, phoneRow.AuthSessionId);
        Assert.True(phoneRow.IsRunning);
        var tokens = await _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(phoneSession, Assert.Single(tokens).AuthSessionId);
        Assert.DoesNotContain(rows, r => r.AuthSessionId == tabletSession);
    }

    [Fact]
    public async Task RevokeOthers_RemovesTheRevokedDevicesTimers_ButNotTheCallers()
    {
        var current = _factory.CreateClient(); // the factory's own seeded session
        var (other, otherSession) = await NewDeviceAsync();
        await PutAsync(current, Running(round: 1));
        await PutAsync(other, Running(round: 2));

        Assert.Equal(HttpStatusCode.NoContent, (await current.PostAsync("/api/auth/sessions/revoke-others", null)).StatusCode);

        var row = Assert.Single(await RowsAsync());
        Assert.NotEqual(otherSession, row.AuthSessionId);
        Assert.Equal(1, row.CurrentRound);
    }

    [Fact]
    public async Task ApiKey_GetsTheMostRecentlyActiveRunningTimer()
    {
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        var (laptop, _) = await NewDeviceAsync();
        await PutAsync(phone, Running(round: 1));
        await PutAsync(tablet, Running(round: 2));
        // The most recent write overall is a stopped timer - it does not win over a running one.
        await PutAsync(laptop, new TimerStateDto { IsRunning = false, CurrentRound = 9, TimerModeId = 1 });
        var key = await GenerateTrayKeyAsync();
        using var tray = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);

        var state = await GetAsync(tray);

        Assert.True(state.IsRunning);
        Assert.Equal(2, state.CurrentRound); // the tablet: running, and written after the phone
    }

    [Fact]
    public async Task ApiKey_NoTimerRunning_GetsTheMostRecentlyChangedOne()
    {
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        await PutAsync(phone, new TimerStateDto { IsRunning = false, CurrentRound = 1, TimerModeId = 1 });
        await PutAsync(tablet, new TimerStateDto { IsRunning = false, CurrentRound = 7, TimerModeId = 1 });
        var key = await GenerateTrayKeyAsync();
        using var tray = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);

        var state = await GetAsync(tray);

        Assert.False(state.IsRunning);
        Assert.Equal(7, state.CurrentRound);
    }

    [Fact]
    public async Task ApiKey_NoTimerAtAll_GetsAnIdleDefault()
    {
        var key = await GenerateTrayKeyAsync();
        using var tray = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);

        var state = await GetAsync(tray);

        Assert.False(state.IsRunning);
        Assert.Empty(await RowsAsync()); // reading creates nothing
    }

    [Fact]
    public async Task NonSessionWrite_ChangesTheRepresentativeTimer_TheOneItReads()
    {
        // An add-on that shows "the" timer pauses that one - not a hidden second timer.
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        await PutAsync(tablet, new TimerStateDto { IsRunning = false, CurrentRound = 1, TimerModeId = 1 });
        await PutAsync(phone, Running(round: 3));

        var result = await _factory.WithServiceAsync<ITimerStateService, TimerStateDto>((timer, _) =>
            timer.SaveAsync(new TimerStateDto { IsRunning = false, CurrentRound = 3, TimerModeId = 1 }, sessionId: null));

        Assert.False(result.IsRunning);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count); // no extra row
        Assert.False(rows.Single(r => r.AuthSessionId == phoneSession).IsRunning);
        Assert.False((await GetAsync(phone)).IsRunning);
    }

    [Fact]
    public async Task NonSessionWrite_WithoutAnyTimer_CreatesTheSessionlessRow_ThenReusesIt()
    {
        await _factory.WithServiceAsync<ITimerStateService>((timer, _) =>
            timer.SaveAsync(Running(round: 1), sessionId: null));
        await _factory.WithServiceAsync<ITimerStateService>((timer, _) =>
            timer.SaveAsync(new TimerStateDto { IsRunning = false, TimerModeId = 1 }, sessionId: null));

        var row = Assert.Single(await RowsAsync());
        Assert.Null(row.AuthSessionId);
        Assert.False(row.IsRunning);
    }

    [Fact]
    public async Task FirstDeviceWrite_TakesOverTheSessionlessRow_AndForgetsItsSequence()
    {
        // What the migration leaves: the former per-user row without a session, with a client
        // sequence from another device's (faster) clock.
        await _factory.WithDbAsync(async db =>
        {
            db.TimerState.Add(new TimerStateEntity
            {
                AuthUserId = 1,
                AuthSessionId = null,
                IsRunning = true,
                CurrentRound = 2,
                TimerModeId = 1,
                PhaseEndsAt = DateTime.Now.AddMinutes(5),
                UpdatedAt = DateTime.Now.AddMinutes(-1),
                LastClientSequence = 9_999_999,
            });
            await db.SaveChangesAsync();
        });
        var (phone, phoneSession) = await NewDeviceAsync();
        var push = new TimerStateDto { IsRunning = false, CurrentRound = 0, TimerModeId = 1, ClientSequence = 10 };

        var accepted = await PutAsync(phone, push);

        Assert.False(accepted.IsRunning); // not rejected as "older" than the other writer's sequence
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(phoneSession, row.AuthSessionId);
        Assert.Equal(10, row.LastClientSequence);
    }

    [Fact]
    public async Task SecondDevice_DoesNotTakeOverAnotherDevicesRow()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await PutAsync(phone, Running(round: 2));

        await PutAsync(tablet, Running(round: 1));

        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, rows.Single(r => r.AuthSessionId == phoneSession).CurrentRound);
        Assert.Equal(1, rows.Single(r => r.AuthSessionId == tabletSession).CurrentRound);
    }

    [Fact]
    public async Task DevicesList_IsInRepresentativeOrder_AndMarksTheCallersDevice()
    {
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        await PutAsync(tablet, new TimerStateDto { IsRunning = false, CurrentRound = 5, TimerModeId = 1 });
        await PutAsync(phone, Running(round: 2));

        var fromTablet = await tablet.GetFromJsonAsync<List<DeviceTimerStateDto>>($"{Path}/devices");

        Assert.NotNull(fromTablet);
        Assert.Equal(2, fromTablet!.Count);
        Assert.True(fromTablet[0].IsRunning); // the phone's running timer first
        Assert.False(fromTablet[0].IsCurrentDevice);
        Assert.True(fromTablet[0].IsSignedInDevice);
        Assert.Equal(5, fromTablet[1].CurrentRound);
        Assert.True(fromTablet[1].IsCurrentDevice);
        Assert.All(fromTablet, t => Assert.NotNull(t.ServerNow));
    }

    [Fact]
    public async Task DevicesList_FirstEntry_IsWhatAnApiKeyReads()
    {
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        await PutAsync(phone, Running(round: 1));
        await PutAsync(tablet, Running(round: 4));
        var key = await GenerateTrayKeyAsync();
        using var tray = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);

        var list = await phone.GetFromJsonAsync<List<DeviceTimerStateDto>>($"{Path}/devices");
        var representative = await GetAsync(tray);

        Assert.Equal(list![0].CurrentRound, representative.CurrentRound);
        Assert.Equal(4, representative.CurrentRound);
    }

    [Fact]
    public async Task DevicesList_IsNotInTheTrayKeysScope()
    {
        // Offered for later use; no add-on slot is granted it yet (a deliberate follow-up).
        var key = await GenerateTrayKeyAsync();
        using var tray = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);

        var response = await tray.GetAsync($"{Path}/devices");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Retention_RemovesTimersOfVanishedSessions_ButKeepsLiveAndSessionlessOnes()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        await PutAsync(phone, Running(round: 1));
        await _factory.WithDbAsync(async db =>
        {
            db.TimerState.AddRange(
                new TimerStateEntity { AuthUserId = 1, AuthSessionId = 987_650, TimerModeId = 1 },
                new TimerStateEntity { AuthUserId = 1, AuthSessionId = null, TimerModeId = 1 });
            await db.SaveChangesAsync();
        });

        var result = await _factory.WithDbAsync(db =>
            new DataRetentionCleaner(new StudyLife.Server.Configuration.RetentionOptions()).RunAsync(db, DateTime.UtcNow));

        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.AuthSessionId == phoneSession);
        Assert.Contains(rows, r => r.AuthSessionId == null);
        Assert.True(result.DeviceTimers >= 1);
    }
}

/// <summary>
/// The data migration PerDeviceTimerState against a database at the previous schema: the existing
/// per-user timer row keeps its state and becomes the session-less row, and the legacy
/// LiveActivityPushToken column is gone.
/// </summary>
public class PerDeviceTimerMigrationTests : IDisposable
{
    private const string PreviousMigration = "20261129135256_PerDeviceLiveActivityTokens";

    private readonly string _dbPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"studylife-timermig-{Guid.NewGuid():N}.db");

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
    public async Task ThePerUserRow_BecomesTheSessionlessRow_WithItsState_AndTheLegacyColumnIsDropped()
    {
        using (var db = NewContext())
        {
            var migrator = db.GetInfrastructure().GetRequiredService<IMigrator>();
            await migrator.MigrateAsync(PreviousMigration);
            // Test constants only, no user input.
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO TimerState (AuthUserId, SessionId, IsRunning, IsBreak, CurrentRound, TimerModeId, PhaseEndsAt, UpdatedAt, RowVersion, LastClientSequence, LiveActivityPushToken) " +
                "VALUES (21, NULL, 1, 1, 3, 2, '2026-11-29 10:25:00', '2026-11-29 10:00:00', 4, 1764410000000, NULL), " +
                "(22, NULL, 0, 0, 0, 1, NULL, '2026-11-28 09:00:00', 0, NULL, NULL);");
#pragma warning restore EF1002
            await migrator.MigrateAsync();
        }

        using (var db = NewContext())
        {
            var rows = await db.TimerState.IgnoreQueryFilters().AsNoTracking().OrderBy(t => t.AuthUserId).ToListAsync();
            Assert.Equal(2, rows.Count);
            var running = rows[0];
            Assert.Equal(21, running.AuthUserId);
            Assert.Null(running.AuthSessionId);
            Assert.True(running.IsRunning);
            Assert.True(running.IsBreak);
            Assert.Equal(3, running.CurrentRound);
            Assert.Equal(2, running.TimerModeId);
            Assert.Equal(4, running.RowVersion);
            Assert.Equal(1764410000000, running.LastClientSequence);
            Assert.Null(rows[1].AuthSessionId);

            var legacyColumns = await db.Database
                .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('TimerState') WHERE name = 'LiveActivityPushToken'")
                .SingleAsync();
            Assert.Equal(0, legacyColumns);
        }
    }

    [Fact]
    public async Task OneSessionlessRowPerUser_IsEnforcedByTheDatabase()
    {
        using var db = NewContext();
        await db.Database.MigrateAsync();
        db.TimerState.Add(new TimerStateEntity { AuthUserId = 31, AuthSessionId = null });
        await db.SaveChangesAsync();

        db.TimerState.Add(new TimerStateEntity { AuthUserId = 31, AuthSessionId = null });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
