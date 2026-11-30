// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StudyLife.Server.Configuration;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// Step D (Live Activity push): dedicated endpoint (deliberately NOT part of TimerStateDto/
/// Save(), see the TimerStateController comment) + worker phase-change detection
/// (BackgroundTaskService.RunLiveActivityPushAsync). Same stub HTTP pattern as
/// ApnsPushTests, but private there - standalone here because these tests need to feed an
/// actually "enabled" sender into the worker (see
/// BackgroundTaskServiceTestFactory.Create override).
/// </summary>
public class LiveActivityPushEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public LiveActivityPushEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    // Every test of this class registers through the factory's one seeded session, so the stored
    // token of that device is the single row the previous test left behind (replaced on the next
    // PUT) - the tests therefore look for their own unique token instead of "the" token.
    private async Task<List<string>> ReadStoredTokensAsync()
        => await _factory.WithDbAsync(db =>
            db.LiveActivityTokens.AsNoTracking().Select(t => t.Token).ToListAsync());

    [Fact]
    public async Task SetLiveActivityPushToken_PersistsToken()
    {
        var response = await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = "activity-token-abc" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("activity-token-abc", await ReadStoredTokensAsync());
    }

    [Fact]
    public async Task SetLiveActivityPushToken_RegularTimerStatePut_DoesNotClobberToken()
    {
        await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = "activity-token-keep-me" });

        // The regular state push (start/pause/stop, TimerService, doesn't know the app-only
        // field) must NOT reset the token to null - exactly the reason for the
        // standalone endpoint instead of a field in TimerStateDto.
        var putResponse = await _client.PutAsJsonAsync("/api/timerstate", new TimerStateDto
        {
            IsRunning = true,
            TimerModeId = 1,
            PhaseEndsAt = DateTime.Now.AddMinutes(25),
        });
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        Assert.Contains("activity-token-keep-me", await ReadStoredTokensAsync());
    }

    [Fact]
    public async Task SetLiveActivityPushToken_NullToken_ClearsStoredToken()
    {
        await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = "activity-token-to-clear" });

        var response = await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = null });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("activity-token-to-clear", await ReadStoredTokensAsync());
    }

    [Theory]
    [InlineData("../../v3/device/other")]
    [InlineData("has/slash/in/it")]
    [InlineData("query?x=1")]
    [InlineData("short")]
    public async Task SetLiveActivityPushToken_UnsafeToken_Answers400AndStoresNothing(string token)
    {
        var response = await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = token });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(token, await ReadStoredTokensAsync());
    }
}

public class LiveActivityPushWorkerTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly string _keyPath;

    public LiveActivityPushWorkerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _keyPath = WriteTempP8Key();
    }

    private static string WriteTempP8Key()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportPkcs8PrivateKeyPem();
        var path = Path.Combine(Path.GetTempPath(), $"studylife-liveactivity-test-{Guid.NewGuid():N}.p8");
        File.WriteAllText(path, pem);
        return path;
    }

    private (BackgroundTaskService Service, StubHttpHandler Handler) CreateService(
        Func<HttpRequestMessage, HttpResponseMessage>? responder = null)
    {
        var config = new Dictionary<string, string?>
        {
            ["Apns:KeyPath"] = _keyPath,
            ["Apns:KeyId"] = "TESTKEY123",
            ["Apns:TeamId"] = "TEAM123456",
            ["Apns:BundleId"] = "app.studylife.mobile",
            ["Apns:Endpoint"] = "https://apns.test",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        var handler = new StubHttpHandler(responder ?? (_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var sender = new ApnsSender(TestOptions.For<ApnsOptions>(configuration), NullLogger<ApnsSender>.Instance, new HttpClient(handler));
        return (BackgroundTaskServiceTestFactory.Create(_factory, sender), handler);
    }

    /// <summary>The made-up sign-in sessions of the two "devices" (SeedTokensAsync numbers its
    /// tokens from Phone on).</summary>
    private const int Phone = 1001;
    private const int Tablet = 1002;

    private static void DueFocusPhase(TimerStateEntity e)
    {
        e.IsRunning = true;
        e.IsBreak = false;
        e.CurrentRound = 1;
        e.TimerModeId = 1;
        e.PhaseEndsAt = DateTime.Now.AddSeconds(-10);
    }

    /// <summary>Both devices run their own timer, and both are due for the focus-to-break change.</summary>
    private Task SeedDueFocusPhaseAsync() => SeedTimerStateAsync(DueFocusPhase, Phone, Tablet);

    [Fact]
    public async Task RunLiveActivityPushAsync_TwoDevices_EachDeviceGetsItsOwnUpdate()
    {
        await SeedDueFocusPhaseAsync();
        await SeedTokensAsync("tok-phone-aaaa", "tok-tablet-bbbb");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains(handler.Requests, r => r.Uri.EndsWith("/3/device/tok-phone-aaaa"));
        Assert.Contains(handler.Requests, r => r.Uri.EndsWith("/3/device/tok-tablet-bbbb"));
        Assert.All(handler.Requests, r => Assert.Contains("\"event\":\"update\"", r.Body));
        Assert.Equal(["tok-phone-aaaa", "tok-tablet-bbbb"], await StoredTokensAsync());
        Assert.True((await TimerOfAsync(Phone)).IsBreak); // each device's own timer is advanced
        Assert.True((await TimerOfAsync(Tablet)).IsBreak);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_EachDeviceGetsOnlyItsOwnTimer_NeverTheOtherDevicesState()
    {
        // The device test that found the bug: iPhone and iPad run different timers. Only the
        // iPhone's is due; the iPad's Live Activity must not get the iPhone's phase change.
        await SeedTimerStateAsync(DueFocusPhase, Phone);
        await AddTimerAsync(Tablet, e =>
        {
            e.IsRunning = true;
            e.IsBreak = true;
            e.CurrentRound = 3;
            e.TimerModeId = 2;
            e.PhaseEndsAt = DateTime.Now.AddMinutes(4);
        });
        await SeedTokensAsync("tok-phone-own1", "tok-tablet-own1");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/3/device/tok-phone-own1", request.Uri);
        Assert.Contains("\"round\":1", request.Body);
        var tablet = await TimerOfAsync(Tablet);
        Assert.True(tablet.IsBreak); // untouched
        Assert.Equal(3, tablet.CurrentRound);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_TimerOfADeviceWithoutActivity_IsNotPushedToAnotherDevicesActivity()
    {
        // The iPad runs a due timer but has no Live Activity; only the iPhone registered one.
        await SeedTimerStateAsync(DueFocusPhase, Tablet);
        await SeedTokensAsync("tok-phone-only"); // session Phone
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Empty(handler.Requests);
        Assert.False((await TimerOfAsync(Tablet)).IsBreak); // nothing to push, nothing adopted
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_SessionlessTimer_GoesToTheSessionlessTokenOnly()
    {
        // What the migrations leave behind: the former per-user timer and per-user token, both
        // without a session. They stay paired (same key), and a device's token is not pushed to.
        await SeedTimerStateAsync(DueFocusPhase, (int?)null);
        await SeedTokensAsync("tok-phone-legacy");
        await _factory.WithDbAsync(async db =>
        {
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity { AuthUserId = 1, AuthSessionId = null, Token = "tok-sessionless-legacy", UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        });
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/3/device/tok-sessionless-legacy", request.Uri);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_OneDeviceTokenInvalid_RemovesOnlyThatDevicesToken()
    {
        await SeedDueFocusPhaseAsync();
        await SeedTokensAsync("tok-phone-good1", "tok-tablet-dead1");
        var (service, handler) = CreateService(request =>
            new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("tok-tablet-dead1")
                ? HttpStatusCode.Gone
                : HttpStatusCode.OK));

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(["tok-phone-good1"], await StoredTokensAsync());
        Assert.True((await TimerOfAsync(Phone)).IsBreak); // the working device got the transition, so it is adopted
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_BadDeviceTokenAnswer_AlsoRemovesThatDevicesToken()
    {
        await SeedDueFocusPhaseAsync();
        await SeedTokensAsync("tok-phone-good2", "tok-tablet-bad22");
        var (service, _) = CreateService(request =>
            request.RequestUri!.AbsolutePath.EndsWith("tok-tablet-bad22")
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"reason\":\"BadDeviceToken\"}"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK));

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Equal(["tok-phone-good2"], await StoredTokensAsync());
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_OneDeviceFailsTransiently_OtherDelivered_EachDeviceDecidesForItself()
    {
        // The "adopt on a partial transient failure" rule is per device now: the device that got
        // the update adopts its transition, the one whose send failed keeps its due phase and is
        // retried on the next tick - it cannot be skipped because another device was reached.
        await SeedDueFocusPhaseAsync();
        await SeedTokensAsync("tok-phone-good3", "tok-tablet-slow3");
        var (service, _) = CreateService(request =>
            new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("tok-tablet-slow3")
                ? HttpStatusCode.InternalServerError
                : HttpStatusCode.OK));

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Equal(["tok-phone-good3", "tok-tablet-slow3"], await StoredTokensAsync());
        Assert.True((await TimerOfAsync(Phone)).IsBreak);
        Assert.False((await TimerOfAsync(Tablet)).IsBreak); // retried on the next tick
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_TransientFailureOnOneDevice_DeadTokenOnTheOther()
    {
        await SeedDueFocusPhaseAsync();
        await SeedTokensAsync("tok-phone-slow4", "tok-tablet-dead4");
        var (service, _) = CreateService(request =>
            new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("tok-tablet-dead4")
                ? HttpStatusCode.Gone
                : HttpStatusCode.InternalServerError));

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Equal(["tok-phone-slow4"], await StoredTokensAsync());
        Assert.False((await TimerOfAsync(Phone)).IsBreak); // retried on the next tick
        Assert.True((await TimerOfAsync(Tablet)).IsBreak); // definitive outcome (token gone) - adopted
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_SessionEnd_StopsPushesToThatDeviceOnly_AndRemovesItsTimer()
    {
        await SeedDueFocusPhaseAsync();
        await SeedTokensAsync("tok-phone-keep5", "tok-tablet-out5"); // sessions Phone and Tablet
        await _factory.WithDbAsync(db => SessionBoundDeviceData.DeleteAsync(db, [Tablet]));
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/3/device/tok-phone-keep5", request.Uri);
        Assert.Null(await _factory.WithDbAsync(db => db.TimerState.AsNoTracking().FirstOrDefaultAsync(t => t.AuthSessionId == Tablet)));
        Assert.True((await TimerOfAsync(Phone)).IsBreak);
    }

    /// <summary>Replaces the user's timers with one row per given device (sign-in session; null =
    /// the session-less row), each configured the same way. Default: just the Phone.</summary>
    private async Task SeedTimerStateAsync(Action<TimerStateEntity> configure, params int?[] sessions)
    {
        if (sessions.Length == 0) sessions = [Phone];
        await _factory.WithDbAsync(async db =>
        {
            await db.TimerState.IgnoreQueryFilters().ExecuteDeleteAsync();
            foreach (var session in sessions)
            {
                var entity = new TimerStateEntity { AuthUserId = 1, AuthSessionId = session };
                configure(entity);
                db.TimerState.Add(entity);
            }
            await db.SaveChangesAsync();
        });
    }

    private Task AddTimerAsync(int? session, Action<TimerStateEntity> configure) =>
        _factory.WithDbAsync(async db =>
        {
            var entity = new TimerStateEntity { AuthUserId = 1, AuthSessionId = session };
            configure(entity);
            db.TimerState.Add(entity);
            await db.SaveChangesAsync();
        });

    private Task<TimerStateEntity> TimerOfAsync(int? session) =>
        _factory.WithDbAsync(db => db.TimerState.AsNoTracking().SingleAsync(t => t.AuthSessionId == session));

    /// <summary>Replaces the user's Live Activity tokens with one row per given token, each on its
    /// own (made-up) session = its own device. Pass nothing for "no device has the activity".</summary>
    private async Task SeedTokensAsync(params string[] tokens) =>
        await _factory.WithDbAsync(async db =>
        {
            await db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync();
            var session = 1000;
            foreach (var token in tokens)
                db.LiveActivityTokens.Add(new LiveActivityTokenEntity
                {
                    AuthUserId = 1,
                    AuthSessionId = ++session,
                    Token = token,
                    UpdatedAt = DateTime.UtcNow,
                });
            await db.SaveChangesAsync();
        });

    private async Task<List<string>> StoredTokensAsync() =>
        await _factory.WithDbAsync(db => db.LiveActivityTokens.AsNoTracking().OrderBy(t => t.Id).Select(t => t.Token).ToListAsync());

    [Fact]
    public async Task RunLiveActivityPushAsync_NoToken_SendsNothing()
    {
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-5);
        });
        await SeedTokensAsync();
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_PhaseNotYetDue_SendsNothing()
    {
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddMinutes(10); // still in the future
        });
        await SeedTokensAsync("tok-not-due");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_PhaseJustEnded_LeavesTheTransitionToTheOpenApp()
    {
        // Within the head start the open app PUTs the next phase itself (with its own chime) -
        // pushing now as well would announce the same phase change twice.
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-1);
        });
        await SeedTokensAsync("tok-head-start");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void BuildPhaseChangeAlert_NamesThePhaseThatBegins()
    {
        var breakAlert = BackgroundTaskService.BuildPhaseChangeAlert("Classic 25/5", isBreak: true, round: 2, totalRounds: 4, phaseMinutes: 5);
        Assert.Equal("Zeit für eine Pause", breakAlert.Title);
        Assert.Equal("Classic 25/5: Runde 2 von 4 geschafft - 5 Minuten Pause.", breakAlert.Body);

        var focusAlert = BackgroundTaskService.BuildPhaseChangeAlert("Classic 25/5", isBreak: false, round: 3, totalRounds: 4, phaseMinutes: 25);
        Assert.Equal("Weiter geht's", focusAlert.Title);
        Assert.Equal("Classic 25/5: Runde 3 von 4 - 25 Minuten Fokus.", focusAlert.Body);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_NotRunning_SendsNothing()
    {
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = false; // paused/stopped
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-5);
        });
        await SeedTokensAsync("tok-paused");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_FocusPhaseEnds_SendsUpdateAndAdvancesToBreak()
    {
        // Classic 25/5 (Id 1): 25 focus / 5 break minutes, 4 rounds.
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-10);
        });
        await SeedTokensAsync("tok-focus-to-break");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("app.studylife.mobile.push-type.liveactivity", request.Headers["apns-topic"]);
        Assert.Equal("10", request.Headers["apns-priority"]);
        Assert.Contains("\"event\":\"update\"", request.Body);
        Assert.Contains("\"isBreak\":true", request.Body);
        Assert.Contains("\"round\":1", request.Body);
        // The phase change is announced on the lock screen, not just silently applied.
        Assert.Contains("\"alert\":{\"title\":\"Zeit für eine Pause\"", request.Body);
        Assert.Contains("5 Minuten Pause", request.Body);
        Assert.Contains("\"stale-date\"", request.Body);

        var stored = await _factory.WithDbAsync(async db => await db.TimerState.AsNoTracking().FirstOrDefaultAsync());
        Assert.NotNull(stored);
        Assert.True(stored!.IsBreak);
        Assert.Equal(1, stored.CurrentRound); // the break doesn't increment the round yet
        Assert.True(stored.IsRunning);
        Assert.Equal(["tok-focus-to-break"], await StoredTokensAsync());
        Assert.True(stored.PhaseEndsAt > DateTime.Now); // advanced to the new (break) phase
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_TransientSendFailure_DoesNotAdvancePhase_RetriesNextTick()
    {
        // An earlier version ALWAYS persisted the new phase state, even on a
        // failed send (Apple's sandbox environment is occasionally slow/
        // unreliable) - the transition was then silently lost, observed live as a
        // frozen card until the FOLLOWING phase expired. PhaseEndsAt must stay in the
        // past so the next tick retries the same transition.
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-10);
        });
        await SeedTokensAsync("tok-transient-fail");
        var config = new Dictionary<string, string?>
        {
            ["Apns:KeyPath"] = _keyPath,
            ["Apns:KeyId"] = "TESTKEY123",
            ["Apns:TeamId"] = "TEAM123456",
            ["Apns:BundleId"] = "app.studylife.mobile",
            ["Apns:Endpoint"] = "https://apns.test",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var sender = new ApnsSender(TestOptions.For<ApnsOptions>(configuration), NullLogger<ApnsSender>.Instance, new HttpClient(handler));
        var service = BackgroundTaskServiceTestFactory.Create(_factory, sender);
        var originalPhaseEndsAt = await _factory.WithDbAsync(async db =>
            (await db.TimerState.AsNoTracking().FirstOrDefaultAsync())!.PhaseEndsAt);

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var stored = await _factory.WithDbAsync(async db => await db.TimerState.AsNoTracking().FirstOrDefaultAsync());
        Assert.Equal(originalPhaseEndsAt, stored!.PhaseEndsAt); // unchanged, not advanced to the break
        Assert.False(stored.IsBreak); // transition was NOT applied
        Assert.Equal(["tok-transient-fail"], await StoredTokensAsync()); // token stays (not an expired token)
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_MidSessionBreakEnds_AdvancesToNextFocusRound()
    {
        // Break of round 1 (of 4) ends -> next FOCUS phase begins, round counter advances to 2.
        // Complements FocusPhaseEnds (focus -> break) and LastRoundCompletes (final break ->
        // end): the middle state-machine arm "non-final break -> focus" was previously untested.
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.IsBreak = true;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-10);
        });
        await SeedTokensAsync("tok-break-to-focus");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var request = Assert.Single(handler.Requests);
        Assert.Contains("\"event\":\"update\"", request.Body);
        Assert.Contains("\"isBreak\":false", request.Body);
        Assert.Contains("\"round\":2", request.Body);

        var stored = await _factory.WithDbAsync(async db => await db.TimerState.AsNoTracking().FirstOrDefaultAsync());
        Assert.NotNull(stored);
        Assert.False(stored!.IsBreak);
        Assert.Equal(2, stored.CurrentRound);
        Assert.True(stored.IsRunning);
        Assert.True(stored.PhaseEndsAt > DateTime.Now); // advanced into the new focus phase
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_LastRoundCompletes_SendsEndAndStopsRunning()
    {
        // Last break (round 4 of 4) ends -> session complete, no 5th focus block.
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.IsBreak = true;
            e.CurrentRound = 4;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-10);
        });
        await SeedTokensAsync("tok-session-complete");
        var (service, handler) = CreateService();

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        var request = Assert.Single(handler.Requests);
        Assert.Contains("\"event\":\"end\"", request.Body);

        var stored = await _factory.WithDbAsync(async db => await db.TimerState.AsNoTracking().FirstOrDefaultAsync());
        Assert.False(stored!.IsRunning);
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_ExpiredToken_ClearsStoredToken()
    {
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = DateTime.Now.AddSeconds(-10);
        });
        await SeedTokensAsync("tok-now-invalid");
        var config = new Dictionary<string, string?>
        {
            ["Apns:KeyPath"] = _keyPath,
            ["Apns:KeyId"] = "TESTKEY123",
            ["Apns:TeamId"] = "TEAM123456",
            ["Apns:BundleId"] = "app.studylife.mobile",
            ["Apns:Endpoint"] = "https://apns.test",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Gone));
        var sender = new ApnsSender(TestOptions.For<ApnsOptions>(configuration), NullLogger<ApnsSender>.Instance, new HttpClient(handler));
        var service = BackgroundTaskServiceTestFactory.Create(_factory, sender);

        await _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));

        Assert.Empty(await StoredTokensAsync());
    }

    /// <summary>Same stub pattern as ApnsPushTests.StubHttpHandler (private there) - a separate,
    /// deliberately lean copy instead of a cross-file share for a single helper.</summary>
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public sealed record RecordedRequest(string Uri, Dictionary<string, string> Headers, string Body);

        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<RecordedRequest> Requests { get; } = [];

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add(new RecordedRequest(request.RequestUri!.ToString(), headers, body));
            return _responder(request);
        }
    }

    [Fact]
    public async Task RunLiveActivityPushAsync_AncientPhaseEnd_IsBoundedAndEndsTheActivity()
    {
        // A row written before the input clamp: a phase end near year 1 would otherwise need
        // hundreds of millions of catch-up steps (audit L12).
        await SeedTimerStateAsync(e =>
        {
            e.IsRunning = true;
            e.IsBreak = false;
            e.CurrentRound = 1;
            e.TimerModeId = 1;
            e.PhaseEndsAt = new DateTime(2, 1, 1);
        });
        await SeedTokensAsync("tok-ancient-phase");
        var (service, handler) = CreateService();

        var run = _factory.WithDbAsync(db => service.RunLiveActivityPushAsync(db));
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
        await run;

        var request = Assert.Single(handler.Requests);
        Assert.Contains("\"event\":\"end\"", request.Body);
    }
}
