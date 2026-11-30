// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StudyLife.Server.Configuration;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// Optimistic concurrency on TimerStateEntity (see its RowVersion doc comment): the one row the
/// API and the worker both write, with the worker holding its read across an outbound APNs call.
/// Its own factory/DB, because these tests deliberately race two DbContexts against the same
/// row - sharing a factory with the other timer suites would make their reads depend on when
/// this one happens to commit.
/// </summary>
public class TimerStateConcurrencyTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public TimerStateConcurrencyTests(CustomWebApplicationFactory factory) => _factory = factory;

    private async Task<TimerStateEntity> SeedAsync(Action<TimerStateEntity> configure)
    {
        await _factory.WithDbAsync(async db =>
        {
            var entity = await db.TimerState.FirstOrDefaultAsync() ?? new TimerStateEntity();
            configure(entity);
            if (entity.Id == 0) db.TimerState.Add(entity);
            await db.SaveChangesAsync();
        });
        return await ReadAsync();
    }

    private async Task<TimerStateEntity> ReadAsync() => await _factory.WithDbAsync(async db =>
        (await db.TimerState.AsNoTracking().FirstAsync()));

    [Fact]
    public async Task SaveChanges_BumpsRowVersion_OnEveryUpdateButNotOnInsert()
    {
        var inserted = await SeedAsync(e => e.TimerModeId = 1);
        var versionAfterInsert = inserted.RowVersion;

        await _factory.WithDbAsync(async db =>
        {
            var row = await db.TimerState.FirstAsync();
            row.CurrentRound = 2;
            await db.SaveChangesAsync();
        });

        var afterUpdate = await ReadAsync();
        Assert.Equal(versionAfterInsert + 1, afterUpdate.RowVersion);
    }

    [Fact]
    public async Task SecondWriterOnAStaleRow_ThrowsDbUpdateConcurrencyException()
    {
        await SeedAsync(e => { e.TimerModeId = 1; e.CurrentRound = 1; });

        using var staleScope = _factory.Services.CreateScope();
        var staleDb = staleScope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        var staleRow = await staleDb.TimerState.FirstAsync(); // read BEFORE the other writer

        await _factory.WithDbAsync(async db =>
        {
            var row = await db.TimerState.FirstAsync();
            row.CurrentRound = 42;
            await db.SaveChangesAsync();
        });

        staleRow.CurrentRound = 7;
        // Without the token this would silently overwrite CurrentRound 42 - the whole point.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleDb.SaveChangesAsync());
        Assert.Equal(42, (await ReadAsync()).CurrentRound);
    }

    [Fact]
    public async Task Save_OnConflict_ReloadsAndReappliesTheClientsPut()
    {
        await SeedAsync(e =>
        {
            e.TimerModeId = 1;
            e.IsRunning = false;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.LastClientSequence = null;
        });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        // Prime this request's DbContext with the row as it stood before the other writer -
        // exactly the state a request that read a moment too early is left holding.
        _ = await db.TimerState.FirstAsync();

        await _factory.WithDbAsync(async other =>
        {
            var row = await other.TimerState.FirstAsync();
            row.IsBreak = true;
            row.CurrentRound = 3;
            await other.SaveChangesAsync();
        });

        var controller = new TimerStateController(new TimerStateService(
            db,
            scope.ServiceProvider.GetRequiredService<WebhooksProxyClient>(),
            scope.ServiceProvider.GetRequiredService<ICurrentUserAccessor>(),
            scope.ServiceProvider.GetRequiredService<ILiveActivityTokenService>()));

        var result = await controller.Save(new TimerStateDto
        {
            IsRunning = false,
            IsBreak = false,
            CurrentRound = 9,
            TimerModeId = 1,
        });

        // The PUT wins (it is the user's own intent), and it landed on the reloaded row rather
        // than being rejected or silently dropped.
        Assert.False(result.IsBreak);
        Assert.Equal(9, result.CurrentRound);
        var stored = await ReadAsync();
        Assert.False(stored.IsBreak);
        Assert.Equal(9, stored.CurrentRound);
    }

    [Fact]
    public async Task SetLiveActivityPushToken_DoesNotTouchTheTimerRow_SoItCannotConflictWithTheWorker()
    {
        // The token used to live on this row and a registration racing the worker's write had to
        // be reloaded and re-applied. It is stored per device in its own table now: registering
        // while the timer row is changed underneath cannot conflict, and leaves the row alone.
        await SeedAsync(e => { e.TimerModeId = 1; e.CurrentRound = 1; });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        var timerRowBefore = await db.TimerState.AsNoTracking().FirstAsync();

        await _factory.WithDbAsync(async other =>
        {
            var row = await other.TimerState.FirstAsync();
            row.CurrentRound = 5;
            await other.SaveChangesAsync();
        });

        var controller = new TimerStateController(new TimerStateService(
            db,
            scope.ServiceProvider.GetRequiredService<WebhooksProxyClient>(),
            scope.ServiceProvider.GetRequiredService<ICurrentUserAccessor>(),
            new LiveActivityTokenService(db, scope.ServiceProvider.GetRequiredService<ICurrentUserAccessor>())));

        var response = await controller.SetLiveActivityPushToken(new LiveActivityPushTokenDto { Token = "tok-fresh-registered" });

        Assert.IsType<Microsoft.AspNetCore.Mvc.OkResult>(response);
        Assert.Contains("tok-fresh-registered", await _factory.WithDbAsync(d =>
            d.LiveActivityTokens.AsNoTracking().Select(t => t.Token).ToListAsync()));
        var timerRowAfter = await ReadAsync();
        Assert.Equal(5, timerRowAfter.CurrentRound); // the other writer's change stands
        Assert.NotEqual(timerRowBefore.RowVersion, timerRowAfter.RowVersion);
    }
}

/// <summary>
/// The worker half of the same story: RunLiveActivityPushAsync reads the row, talks to APNs,
/// and only then writes back. A client write landing inside that window must not be overwritten
/// by the phase the worker computed from the older row.
/// </summary>
public class LiveActivityPushConcurrencyTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly string _keyPath;

    public LiveActivityPushConcurrencyTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _keyPath = Path.Combine(Path.GetTempPath(), $"studylife-liveactivity-conflict-{Guid.NewGuid():N}.p8");
        File.WriteAllText(_keyPath, key.ExportPkcs8PrivateKeyPem());
    }

    private BackgroundTaskService CreateService(Action onSend)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Apns:KeyPath"] = _keyPath,
            ["Apns:KeyId"] = "TESTKEY123",
            ["Apns:TeamId"] = "TEAM123456",
            ["Apns:BundleId"] = "app.studylife.mobile",
            ["Apns:Endpoint"] = "https://apns.test",
        }).Build();
        var sender = new ApnsSender(TestOptions.For<ApnsOptions>(configuration), NullLogger<ApnsSender>.Instance,
            new HttpClient(new InFlightWriteHandler(onSend)));
        return BackgroundTaskServiceTestFactory.Create(_factory, sender);
    }

    private async Task SeedAsync(Action<TimerStateEntity> configure) =>
        await _factory.WithDbAsync(async db =>
        {
            var entity = await db.TimerState.FirstOrDefaultAsync() ?? new TimerStateEntity();
            configure(entity);
            if (entity.Id == 0) db.TimerState.Add(entity);
            await db.SaveChangesAsync();
        });

    [Fact]
    public async Task RunLiveActivityPushAsync_RowChangedWhilePushInFlight_KeepsTheClientsState()
    {
        var phaseEndsAt = DateTime.Now.AddSeconds(-10);
        await SeedAsync(e =>
        {
            e.AuthSessionId = 2001; // the device whose Live Activity token is seeded below
            e.IsRunning = true;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = phaseEndsAt;
        });
        await _factory.WithDbAsync(async db =>
        {
            await db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync();
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity
            {
                AuthUserId = 1,
                AuthSessionId = 2001,
                Token = "tok-in-flight",
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });

        // Runs while the worker is waiting on APNs: the user stops the timer and the app
        // registers a fresh live-activity token (another device's row, in its own table).
        var service = CreateService(() =>
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
            var row = db.TimerState.First();
            row.IsRunning = false;
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity
            {
                AuthUserId = 1,
                AuthSessionId = 2002,
                Token = "tok-registered-while-in-flight",
                UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        });

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var stored = await _factory.WithDbAsync(async db => await db.TimerState.AsNoTracking().FirstAsync());
        Assert.False(stored.IsRunning); // the user's stop stands
        Assert.Contains("tok-registered-while-in-flight", await _factory.WithDbAsync(db =>
            db.LiveActivityTokens.AsNoTracking().Select(t => t.Token).ToListAsync()));
        Assert.False(stored.IsBreak); // the worker's computed transition was NOT applied
        Assert.Equal(1, stored.CurrentRound);
        Assert.Equal(phaseEndsAt, stored.PhaseEndsAt); // next tick recomputes from the fresh row
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_ConflictDoesNotPoisonTheSharedTickDbContext()
    {
        await SeedAsync(e =>
        {
            e.AuthSessionId = 2003;
            e.IsRunning = true;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-10);
        });
        await _factory.WithDbAsync(async db =>
        {
            await db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync();
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity
            {
                AuthUserId = 1,
                AuthSessionId = 2003,
                Token = "tok-shared-context",
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });

        var service = CreateService(() =>
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
            var row = db.TimerState.First();
            row.CurrentRound = 4;
            db.SaveChanges();
        });

        // ExecuteAsync reuses ONE DbContext for every sub-task of a tick - an unrelated write on
        // that same context afterwards must not replay (and re-throw) the rejected UPDATE.
        await _factory.WithDbAsync(async db =>
        {
            await service.RunLiveActivityPushAsync(db);
            db.Notes.Add(new NoteEntity
            {
                Title = "after the conflict",
                Content = "",
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
        });

        var stored = await _factory.WithDbAsync(async db => await db.TimerState.AsNoTracking().FirstAsync());
        Assert.Equal(4, stored.CurrentRound);
        Assert.False(stored.IsBreak);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_StopOnOneDeviceInFlight_IsKept_TheOtherDeviceStillAdvances()
    {
        // The token guards each device's row on its own: the iPhone user stops their timer while
        // the worker is pushing, which must neither be overwritten (no resurrection) nor hold back
        // the iPad's own transition.
        const int phone = 2101, tablet = 2102;
        var phaseEndsAt = DateTime.Now.AddSeconds(-10);
        await _factory.WithDbAsync(async db =>
        {
            await db.TimerState.IgnoreQueryFilters().ExecuteDeleteAsync();
            await db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync();
            foreach (var device in new[] { phone, tablet })
            {
                db.TimerState.Add(new TimerStateEntity
                {
                    AuthUserId = 1,
                    AuthSessionId = device,
                    IsRunning = true,
                    CurrentRound = 1,
                    TimerModeId = 1,
                    PhaseEndsAt = phaseEndsAt,
                });
                db.LiveActivityTokens.Add(new LiveActivityTokenEntity
                {
                    AuthUserId = 1,
                    AuthSessionId = device,
                    Token = $"tok-device-{device}",
                    UpdatedAt = DateTime.UtcNow,
                });
            }
            await db.SaveChangesAsync();
        });

        var service = CreateService(() =>
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
            var row = db.TimerState.First(t => t.AuthSessionId == phone);
            row.IsRunning = false;
            db.SaveChanges(); // a no-op from the second send on (already stopped)
        });

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var rows = await _factory.WithDbAsync(db => db.TimerState.AsNoTracking().ToListAsync());
        var phoneRow = rows.Single(t => t.AuthSessionId == phone);
        var tabletRow = rows.Single(t => t.AuthSessionId == tablet);
        Assert.False(phoneRow.IsRunning); // the user's stop stands
        Assert.False(phoneRow.IsBreak);
        Assert.Equal(phaseEndsAt, phoneRow.PhaseEndsAt);
        Assert.True(tabletRow.IsRunning);
        Assert.True(tabletRow.IsBreak); // the iPad's own transition was adopted
    }

    /// <summary>Stub APNs transport that runs <paramref name="onSend"/> - the "concurrent client
    /// write" - at exactly the moment the worker is blocked on the push, which is the window the
    /// concurrency token exists for. Synchronous on purpose: the callback writes via the
    /// blocking EF API, so no waiting on an async result from inside a handler.</summary>
    private sealed class InFlightWriteHandler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
