// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>
/// How a Live Activity push is sent, on the one place that decides it: through the relay, addressed
/// by the device's usable relay registration and the activity token, and by nothing else - a push
/// the relay did not deliver is reported as it is, never sent another way. Fake port, no database.
/// </summary>
public class LiveActivityDispatcherTests
{
    private static readonly LiveActivityTarget Device = new("activity-token-a");

    private static readonly LiveActivityState State =
        new(DateTimeOffset.UtcNow.AddMinutes(5), IsBreak: true, SecondsLeft: 300, PhaseTotalSeconds: 300, Round: 1, TotalRounds: 4);

    private static readonly LiveActivityUpdate Update = new(State, LiveActivityTiming.StaleAt(State.EndsAt),
        new PhaseAnnouncement(TimerPhase.Break, 1, 4, 5));

    [Fact]
    public async Task WithARegistration_ThePushGoesThroughTheRelay_WithTheAnnouncement()
    {
        var relay = new RecordingRelayPush();
        var registration = FanOutRows.Relay(sessionId: 7);

        var delivery = await new LiveActivityDispatcher(relay).UpdateAsync(Device, registration, Update);

        Assert.Equal(DeliveryOutcome.Delivered, delivery.Activity);
        var sent = Assert.Single(relay.LiveActivities);
        Assert.Equal((registration.Ticket, "activity-token-a", "update"), (sent.Ticket, sent.Token, sent.Event));
        Assert.Equal(Update.Announcement, sent.Announcement);
    }

    [Fact]
    public async Task WithoutARegistration_NothingIsSent_AndThePushIsNotDelivered()
    {
        var relay = new RecordingRelayPush();

        var delivery = await new LiveActivityDispatcher(relay).UpdateAsync(Device, registration: null, Update);

        Assert.Equal(DeliveryOutcome.NotDelivered, delivery.Activity);
        Assert.Null(delivery.Relay);
        Assert.Empty(relay.LiveActivities);
    }

    [Fact]
    public async Task WithTheIntegrationOff_ARegistrationIsIgnored_AndNothingIsSent()
    {
        var relay = new RecordingRelayPush(available: false);

        var delivery = await new LiveActivityDispatcher(relay).EndAsync(Device, FanOutRows.Relay(sessionId: 7), State);

        Assert.Equal(DeliveryOutcome.NotDelivered, delivery.Activity);
        Assert.Empty(relay.LiveActivities);
    }

    [Theory]
    // relay outcome, outcome for the activity token, registration removed?, ticket expired?
    [InlineData(DeliveryOutcome.Delivered, DeliveryOutcome.Delivered, false, false)]
    [InlineData(DeliveryOutcome.TargetGone, DeliveryOutcome.TargetGone, false, false)]
    [InlineData(DeliveryOutcome.Failed, DeliveryOutcome.Failed, false, false)]
    [InlineData(DeliveryOutcome.NotDelivered, DeliveryOutcome.NotDelivered, false, false)]
    [InlineData(DeliveryOutcome.TargetExpired, DeliveryOutcome.TargetExpired, false, true)]
    [InlineData(DeliveryOutcome.RegistrationInvalid, DeliveryOutcome.RegistrationInvalid, true, false)]
    // A state the profile refuses goes back to the caller, which replaces the push.
    [InlineData(DeliveryOutcome.ContentRefused, DeliveryOutcome.ContentRefused, false, false)]
    public async Task EveryRelayOutcome_IsReported_AndDecidesWhatHappensToTheRegistration(
        DeliveryOutcome relayOutcome, DeliveryOutcome activity, bool removesRegistration, bool expiresTicket)
    {
        var relay = new RecordingRelayPush(relayOutcome);

        var delivery = await new LiveActivityDispatcher(relay).UpdateAsync(Device, FanOutRows.Relay(sessionId: 7), Update);

        Assert.Single(relay.LiveActivities); // one request, whatever the answer
        Assert.Equal(activity, delivery.Activity);
        Assert.Equal(relayOutcome, delivery.Relay!.Value.Outcome);
        Assert.Equal(removesRegistration, delivery.RemovesRelayRegistration);
        Assert.Equal(expiresTicket, delivery.ExpiresRelayTicket);
    }

    [Fact]
    public async Task AGoneActivityToken_NeverCostsTheRegistration()
    {
        var delivery = await new LiveActivityDispatcher(new RecordingRelayPush(DeliveryOutcome.TargetGone))
            .EndAsync(Device, FanOutRows.Relay(sessionId: 7), State);

        Assert.Equal(DeliveryOutcome.TargetGone, delivery.Activity);
        Assert.False(delivery.RemovesRelayRegistration);
        Assert.False(delivery.ExpiresRelayTicket);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CanSend_WhenTheRelayIsOn(bool relay)
        => Assert.Equal(relay, new LiveActivityDispatcher(new RecordingRelayPush(available: relay)).CanSend);
}

/// <summary>
/// The worker's Live Activity step with the push relay on, against the real tables and the real
/// relay adapter over a scripted relay: what every answer does to the timer (adopted or retried on
/// the next tick), to the activity token row and to the relay registration, and that no device gets
/// one phase change twice.
/// </summary>
public class LiveActivityRelayWorkerTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly RelayPushHarness _relay = new();

    public LiveActivityRelayWorkerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        // The worker computes phase ends from the real clock; the relay signs with the harness clock.
        _relay.Time.Advance(DateTimeOffset.UtcNow - _relay.Time.GetUtcNow());
    }

    public Task InitializeAsync() => _factory.WithDbAsync(async db =>
    {
        await db.TimerState.IgnoreQueryFilters().ExecuteDeleteAsync();
        await db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync();
        await db.RelayRegistrations.IgnoreQueryFilters().ExecuteDeleteAsync();
    });

    public Task DisposeAsync()
    {
        _relay.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>A signed-in device whose focus phase of round 1 (Classic 25/5) ended 10 s ago, with
    /// its Live Activity token and, optionally, a usable relay registration.</summary>
    private async Task<int> NewDeviceAsync(string activityToken, bool relay, Action<TimerStateEntity>? timer = null)
    {
        var sessionToken = await SessionTestHelpers.IssueSessionAsync(_factory);
        return await _factory.WithDbAsync(async db =>
        {
            var hash = AuthSessionService.HashToken(sessionToken);
            var sessionId = await db.AuthSessions.Where(s => s.TokenHash == hash).Select(s => s.Id).SingleAsync();
            var state = new TimerStateEntity
            {
                AuthUserId = 1,
                AuthSessionId = sessionId,
                IsRunning = true,
                IsBreak = false,
                CurrentRound = 1,
                TimerModeId = 1,
                PhaseEndsAt = DateTime.Now.AddSeconds(-10),
            };
            timer?.Invoke(state);
            db.TimerState.Add(state);
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity { AuthUserId = 1, AuthSessionId = sessionId, Token = activityToken, UpdatedAt = DateTime.UtcNow });
            if (relay)
            {
                var row = RelayTestValues.NewRow(1, sessionId, DateTime.UtcNow.AddDays(20));
                row.Ticket = _relay.Ticket;
                db.RelayRegistrations.Add(row);
            }
            await db.SaveChangesAsync();
            return sessionId;
        });
    }

    private BackgroundTaskService Worker(IRelayDevicePush? relay = null, ILogger<BackgroundTaskService>? log = null)
    {
        relay ??= _relay.Push;
        return new BackgroundTaskService(
            _factory.Services,
            _factory.Services.GetRequiredService<VapidKeysHolder>(),
            log ?? _factory.Services.GetRequiredService<ILogger<BackgroundTaskService>>(),
            relay,
            webPush: _factory.Services.GetRequiredService<WebPushDelivery>(),
            pushDispatcher: new PushDispatcher(relay),
            liveActivityDispatcher: new LiveActivityDispatcher(relay));
    }

    /// <summary>One worker tick of user 1 with the Live Activity step only, in its own scope.</summary>
    private static async Task TickAsync(BackgroundTaskService service)
    {
        var subtask = new WorkerSubtask
        {
            Name = "LiveActivityPush",
            Scope = WorkerSubtaskScope.PerUser,
            ErrorMessage = "live activity failed",
            RunForUser = (db, _) => service.RunLiveActivityPushAsync(db),
        };
        var now = DateTime.UtcNow;
        subtask.OpenTick(now);
        await service.RunPerUserSubtasksAsync([subtask], authUserId: 1, now);
    }

    private Task<TimerStateEntity> TimerOfAsync(int session) =>
        _factory.WithDbAsync(db => db.TimerState.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.AuthSessionId == session));

    private Task<List<string>> TokensAsync() =>
        _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().AsNoTracking().OrderBy(t => t.Id).Select(t => t.Token).ToListAsync());

    private Task<RelayRegistrationEntity?> RegistrationOfAsync(int session) =>
        _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(r => r.AuthSessionId == session));

    [Fact]
    public async Task ADeviceWithARelayRegistration_GetsThePhaseChangeThroughTheRelay_AndAdoptsIt()
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true);

        await TickAsync(Worker());

        var envelope = RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent));
        Assert.Equal("liveactivity", envelope.GetProperty("type").GetString());
        Assert.Equal("time_sensitive", envelope.GetProperty("delivery").GetProperty("urgency").GetString());
        var body = envelope.GetProperty("body");
        Assert.Equal(token, body.GetProperty("token").GetString());
        Assert.Equal("update", body.GetProperty("event").GetString());
        // Focus of round 1 ended: a 5-minute break of round 1 (of 4) begins.
        Assert.Equal("phase.break", body.GetProperty("alert").GetProperty("key").GetString());
        Assert.Equal("[1,4,5]", body.GetProperty("alert").GetProperty("args").GetRawText());
        var state = body.GetProperty("state");
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(state);
        Assert.True(state.GetProperty("isBreak").GetBoolean());
        Assert.Equal(300, state.GetProperty("phaseTotalSeconds").GetInt32());

        var timer = await TimerOfAsync(session);
        Assert.True(timer.IsBreak);
        Assert.Equal(state.GetProperty("endsAt").GetInt64(), new DateTimeOffset(timer.PhaseEndsAt!.Value).ToUnixTimeSeconds());
        Assert.Equal([token], await TokensAsync());
        Assert.NotNull(await RegistrationOfAsync(session));
    }

    [Fact]
    public async Task TwoDevices_EachGetsItsOwnPhaseChangeOnce()
    {
        var phoneToken = RelayLiveActivityTestValues.NewActivityToken();
        var tabletToken = RelayLiveActivityTestValues.NewActivityToken();
        var phone = await NewDeviceAsync(phoneToken, relay: true);
        var tablet = await NewDeviceAsync(tabletToken, relay: true);

        await TickAsync(Worker());

        Assert.Equal(2, _relay.Transport.Sent.Count);
        Assert.Equal(new[] { phoneToken, tabletToken }.Order(),
            _relay.Transport.Sent.Select(s => RelayPushHarness.Body(s).GetProperty("body").GetProperty("token").GetString()!).Order());
        Assert.True((await TimerOfAsync(phone)).IsBreak);
        Assert.True((await TimerOfAsync(tablet)).IsBreak);
    }

    public enum Registration
    {
        Kept,
        Deleted,
        MarkedExpired,
    }

    [Theory]
    // relay answer, HTTP status, timer adopted, activity token kept, registration
    [InlineData("{\"result\":\"accepted\"}", 200, true, true, Registration.Kept)]
    [InlineData("{\"result\":\"token_invalid\"}", 200, true, false, Registration.Kept)]
    [InlineData("{\"result\":\"ticket_invalid\"}", 200, false, true, Registration.Deleted)]
    [InlineData("{\"result\":\"ticket_expired\"}", 200, false, true, Registration.MarkedExpired)]
    [InlineData("{\"result\":\"rejected\",\"reason\":\"bad_state\"}", 200, false, true, Registration.Kept)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 429, false, true, Registration.Kept)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 503, false, true, Registration.Kept)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 200, false, true, Registration.Kept)]
    [InlineData("", 502, false, true, Registration.Kept)]
    [InlineData("", 429, false, true, Registration.Kept)]
    public async Task EveryRelayAnswer_DecidesTheTimer_TheTokenAndTheRegistration(
        string answer, int status, bool adopted, bool tokenKept, Registration registration)
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true);
        _relay.Transport.Answer(answer, status);

        await TickAsync(Worker());

        Assert.Single(_relay.Transport.Sent); // one request: a push is never sent twice or another way
        Assert.Equal(adopted, (await TimerOfAsync(session)).IsBreak);
        Assert.Equal(tokenKept ? new List<string> { token } : [], await TokensAsync());
        var row = await RegistrationOfAsync(session);
        switch (registration)
        {
            case Registration.Kept:
                Assert.True(row!.TicketExpiresAt > DateTime.UtcNow);
                break;
            case Registration.Deleted:
                Assert.Null(row);
                break;
            case Registration.MarkedExpired:
                Assert.True(row!.TicketExpiresAt <= DateTime.UtcNow);
                break;
        }
    }

    /// <summary>An unknown fate is retried by not adopting: the next tick sends the same phase change
    /// again, through the relay, and adopts it once it is accepted.</summary>
    [Fact]
    public async Task AnUnknownFate_IsRetriedOnTheNextTick_NotByASecondRequest()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        _relay.Transport.Fail().Answer("{\"result\":\"accepted\"}");
        var service = Worker();

        await TickAsync(service);
        Assert.Single(_relay.Transport.Sent);
        Assert.False((await TimerOfAsync(session)).IsBreak);

        await TickAsync(service);
        Assert.Equal(2, _relay.Transport.Sent.Count);
        Assert.True((await TimerOfAsync(session)).IsBreak);
    }

    [Fact]
    public async Task ARelayRefusal_IsRetriedOnTheNextTick()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        _relay.Transport.Answer("{\"result\":\"unavailable\",\"handed_off\":false}").Answer("{\"result\":\"accepted\"}");
        var service = Worker();

        await TickAsync(service);
        Assert.False((await TimerOfAsync(session)).IsBreak);

        await TickAsync(service);
        Assert.True((await TimerOfAsync(session)).IsBreak);
        Assert.Equal(2, _relay.Transport.Sent.Count);
    }

    /// <summary>rate_limited with retry_after: the phase change waits; the ticks during the pause
    /// send nothing to the relay, the first tick after it sends the same phase change again and
    /// adopts it.</summary>
    [Fact]
    public async Task ARateLimitedPhaseChange_WaitsOutThePause()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        _relay.Transport.Answer("{\"result\":\"rate_limited\",\"retry_after\":20}").Answer("{\"result\":\"accepted\"}");
        var service = Worker();

        await TickAsync(service);
        _relay.Time.Advance(TimeSpan.FromSeconds(10));
        await TickAsync(service);
        Assert.Single(_relay.Transport.Sent);
        Assert.False((await TimerOfAsync(session)).IsBreak);

        _relay.Time.Advance(TimeSpan.FromSeconds(10));
        await TickAsync(service);
        Assert.Equal(2, _relay.Transport.Sent.Count);
        Assert.True((await TimerOfAsync(session)).IsBreak);
    }

    [Fact]
    public async Task DuringThePause_NothingIsSent_AndThePhaseChangeWaits()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        _relay.Pause.Start(60);

        await TickAsync(Worker());

        Assert.Empty(_relay.Transport.Sent);
        Assert.False((await TimerOfAsync(session)).IsBreak);
    }

    /// <summary>A timer row from before the input clamp (phase end in year 2): every state it
    /// produces lies outside the profile (endsAt before 1970). Instead of retrying every 5 s
    /// forever, the worker ends the activity with a valid state through the relay and stops the
    /// timer, with one Warning that names the row id.</summary>
    [Fact]
    public async Task AnAncientTimer_IsEndedWithAValidState_AndTheLoopStops()
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true, timer: t => t.PhaseEndsAt = new DateTime(2, 1, 1));
        var timerId = (await TimerOfAsync(session)).Id;
        var log = new CapturingLogger<BackgroundTaskService>();
        var service = Worker(log: log);

        await TickAsync(service);

        var body = RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body");
        Assert.Equal("end", body.GetProperty("event").GetString());
        var state = body.GetProperty("state");
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(state);
        Assert.InRange(state.GetProperty("endsAt").GetInt64(),
            DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
        Assert.Equal(0, state.GetProperty("secondsLeft").GetInt32());
        Assert.Equal(state.GetProperty("totalRounds").GetInt32(), state.GetProperty("round").GetInt32());
        Assert.False((await TimerOfAsync(session)).IsRunning);
        Assert.Equal([token], await TokensAsync());
        var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains($"timer {timerId} ", warning.Message);
        Assert.Equal([new KeyValuePair<string, object?>("TimerStateId", timerId)],
            warning.Properties.Where(p => p.Key != "{OriginalFormat}"));

        await TickAsync(service);
        Assert.Single(_relay.Transport.Sent);
    }

    /// <summary>Should even the valid end be refused (not possible with today's clamps), the
    /// activity token row is deleted and the timer stopped: nothing is pushed for it again.</summary>
    [Fact]
    public async Task WhenEvenTheValidEndIsRefused_TheTokenIsDeleted_AndTheLoopStops()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        var relay = new RecordingRelayPush(DeliveryOutcome.ContentRefused);
        var service = Worker(relay);

        await TickAsync(service);

        Assert.Equal(["update", "end"], relay.LiveActivities.Select(p => p.Event));
        var end = relay.LiveActivities[1].State;
        Assert.Equal((0, 0, false), (end.SecondsLeft, end.PhaseTotalSeconds, end.IsBreak));
        Assert.Equal(end.TotalRounds, end.Round);
        Assert.Empty(await TokensAsync());
        Assert.False((await TimerOfAsync(session)).IsRunning);

        await TickAsync(service);
        Assert.Equal(2, relay.LiveActivities.Count);
    }

    [Fact]
    public async Task TheLastPhase_EndsTheActivityThroughTheRelay_AndStopsTheTimer()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t =>
        {
            t.IsBreak = true;
            t.CurrentRound = 4;
        });

        await TickAsync(Worker());

        var body = RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body");
        Assert.Equal("end", body.GetProperty("event").GetString());
        Assert.True(body.TryGetProperty("dismiss_at", out _));
        Assert.False(body.TryGetProperty("alert", out _));
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(body.GetProperty("state"));
        Assert.False((await TimerOfAsync(session)).IsRunning);
    }

    /// <summary>A token without a sign-in session (from before the per-device storage, or registered
    /// by an API key) can be joined to no device's relay registration, so it can never be served: the
    /// worker deletes it, the timer moves on, and nothing is sent - not even for the same user's
    /// relay device.</summary>
    [Fact]
    public async Task ATokenWithoutASession_IsDeleted_AndNothingIsSent()
    {
        var deviceToken = RelayLiveActivityTestValues.NewActivityToken();
        await NewDeviceAsync(deviceToken, relay: true, timer: t => t.IsRunning = false);
        await _factory.WithDbAsync(async db =>
        {
            db.TimerState.Add(new TimerStateEntity
            {
                AuthUserId = 1,
                AuthSessionId = null,
                IsRunning = true,
                TimerModeId = 1,
                CurrentRound = 1,
                PhaseEndsAt = DateTime.Now.AddSeconds(-10),
            });
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity { AuthUserId = 1, AuthSessionId = null, Token = "tok-sessionless-legacy", UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        });

        await TickAsync(Worker());

        Assert.Empty(_relay.Transport.Sent);
        Assert.Equal([deviceToken], await TokensAsync()); // only the legacy token went
    }

    /// <summary>A device that has not registered with the relay (yet, or its ticket ran out): the
    /// token is kept and the same phase change is tried again on the next tick.</summary>
    [Fact]
    public async Task ADeviceWithoutARegistration_KeepsItsToken_AndTheTimerWaits()
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: false);

        await TickAsync(Worker());

        Assert.Empty(_relay.Transport.Sent);
        Assert.Equal([token], await TokensAsync());
        Assert.False((await TimerOfAsync(session)).IsBreak);
    }

    [Fact]
    public async Task WithTheIntegrationOff_TheStepDoesNothing()
    {
        using var off = new RelayPushHarness(integrationOn: false);
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true);

        await TickAsync(Worker(off.Push));

        Assert.Empty(off.Transport.Sent);
        Assert.Empty(_relay.Transport.Sent);
        Assert.Equal([token], await TokensAsync());
        Assert.False((await TimerOfAsync(session)).IsBreak);
    }

    // ── The worker's per-device state machine ─────────────────────────────────────────────

    [Fact]
    public async Task EachDeviceGetsOnlyItsOwnTimer_NeverTheOtherDevicesState()
    {
        // iPhone and iPad run different timers. Only the iPhone's is due; the iPad's Live Activity
        // must not get the iPhone's phase change.
        var phoneToken = RelayLiveActivityTestValues.NewActivityToken();
        await NewDeviceAsync(phoneToken, relay: true);
        var tablet = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t =>
        {
            t.IsBreak = true;
            t.CurrentRound = 3;
            t.TimerModeId = 2;
            t.PhaseEndsAt = DateTime.Now.AddMinutes(4);
        });

        await TickAsync(Worker());

        Assert.Equal(phoneToken, RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body").GetProperty("token").GetString());
        var untouched = await TimerOfAsync(tablet);
        Assert.True(untouched.IsBreak);
        Assert.Equal(3, untouched.CurrentRound);
    }

    [Fact]
    public async Task ATimerOfADeviceWithoutActivity_IsNotPushedToAnotherDevicesActivity()
    {
        await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t => t.IsRunning = false);
        var tablet = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        await _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters()
            .Where(t => t.AuthSessionId == tablet).ExecuteDeleteAsync());

        await TickAsync(Worker());

        Assert.Empty(_relay.Transport.Sent);
        Assert.False((await TimerOfAsync(tablet)).IsBreak); // nothing to push, nothing adopted
    }

    [Fact]
    public async Task OneDeviceTokenInvalid_RemovesOnlyThatDevicesToken_AndTheOtherAdopts()
    {
        var goodToken = RelayLiveActivityTestValues.NewActivityToken();
        var deadToken = RelayLiveActivityTestValues.NewActivityToken();
        var phone = await NewDeviceAsync(goodToken, relay: true);
        await NewDeviceAsync(deadToken, relay: true);
        var relay = new RecordingRelayPush { LiveActivityOutcome = token => token == deadToken ? DeliveryOutcome.TargetGone : DeliveryOutcome.Delivered };

        await TickAsync(Worker(relay));

        Assert.Equal(2, relay.LiveActivities.Count);
        Assert.Equal([goodToken], await TokensAsync());
        Assert.True((await TimerOfAsync(phone)).IsBreak);
    }

    [Fact]
    public async Task OneDeviceFailsTransiently_OtherDelivered_EachDeviceDecidesForItself()
    {
        var goodToken = RelayLiveActivityTestValues.NewActivityToken();
        var slowToken = RelayLiveActivityTestValues.NewActivityToken();
        var phone = await NewDeviceAsync(goodToken, relay: true);
        var tablet = await NewDeviceAsync(slowToken, relay: true);
        var relay = new RecordingRelayPush { LiveActivityOutcome = token => token == slowToken ? DeliveryOutcome.Failed : DeliveryOutcome.Delivered };

        await TickAsync(Worker(relay));

        Assert.Equal([goodToken, slowToken], await TokensAsync());
        Assert.True((await TimerOfAsync(phone)).IsBreak);
        Assert.False((await TimerOfAsync(tablet)).IsBreak); // retried on the next tick
    }

    [Fact]
    public async Task TransientFailureOnOneDevice_DeadTokenOnTheOther()
    {
        var slowToken = RelayLiveActivityTestValues.NewActivityToken();
        var deadToken = RelayLiveActivityTestValues.NewActivityToken();
        var phone = await NewDeviceAsync(slowToken, relay: true);
        var tablet = await NewDeviceAsync(deadToken, relay: true);
        var relay = new RecordingRelayPush { LiveActivityOutcome = token => token == deadToken ? DeliveryOutcome.TargetGone : DeliveryOutcome.Failed };

        await TickAsync(Worker(relay));

        Assert.Equal([slowToken], await TokensAsync());
        Assert.False((await TimerOfAsync(phone)).IsBreak); // retried on the next tick
        Assert.True((await TimerOfAsync(tablet)).IsBreak); // definitive outcome (token gone) - adopted
    }

    [Fact]
    public async Task SessionEnd_StopsPushesToThatDeviceOnly_AndRemovesItsTimer()
    {
        var keepToken = RelayLiveActivityTestValues.NewActivityToken();
        var phone = await NewDeviceAsync(keepToken, relay: true);
        var tablet = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        await _factory.WithDbAsync(db => SessionBoundDeviceData.DeleteAsync(db, [tablet]));

        await TickAsync(Worker());

        Assert.Equal(keepToken, RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body").GetProperty("token").GetString());
        Assert.Null(await _factory.WithDbAsync(db => db.TimerState.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(t => t.AuthSessionId == tablet)));
        Assert.Null(await RegistrationOfAsync(tablet)); // the relay registration ends with the session too
        Assert.True((await TimerOfAsync(phone)).IsBreak);
    }

    [Fact]
    public async Task WithoutAToken_NothingIsSent()
    {
        await NewDeviceAsync("unused", relay: true);
        await _factory.WithDbAsync(db => db.LiveActivityTokens.IgnoreQueryFilters().ExecuteDeleteAsync());

        await TickAsync(Worker());

        Assert.Empty(_relay.Transport.Sent);
    }

    [Fact]
    public async Task APhaseNotYetDue_SendsNothing()
    {
        await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t => t.PhaseEndsAt = DateTime.Now.AddMinutes(10));

        await TickAsync(Worker());

        Assert.Empty(_relay.Transport.Sent);
    }

    /// <summary>Within the head start the open app PUTs the next phase itself (with its own chime) -
    /// pushing now as well would announce the same phase change twice.</summary>
    [Fact]
    public async Task APhaseThatJustEnded_LeavesTheTransitionToTheOpenApp()
    {
        await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t => t.PhaseEndsAt = DateTime.Now.AddSeconds(-1));

        await TickAsync(Worker());

        Assert.Empty(_relay.Transport.Sent);
    }

    [Fact]
    public async Task ARunningOutBreak_AdvancesToTheNextFocusRound()
    {
        // Break of round 1 (of 4) ends -> the next FOCUS phase begins, the round counter advances to 2.
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t => t.IsBreak = true);

        await TickAsync(Worker());

        var body = RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body");
        Assert.Equal("phase.focus", body.GetProperty("alert").GetProperty("key").GetString());
        var state = body.GetProperty("state");
        Assert.False(state.GetProperty("isBreak").GetBoolean());
        Assert.Equal(2, state.GetProperty("round").GetInt32());
        var stored = await TimerOfAsync(session);
        Assert.False(stored.IsBreak);
        Assert.Equal(2, stored.CurrentRound);
        Assert.True(stored.IsRunning);
        Assert.True(stored.PhaseEndsAt > DateTime.Now);
    }

    [Fact]
    public void TheAnnouncement_CarriesTheNumbersOfThePhaseThatBegins()
    {
        var focus = BackgroundTaskService.BuildPhaseAnnouncement(isBreak: false, round: 3, totalRounds: 4, phaseMinutes: 25);
        var breakAfterRound2 = BackgroundTaskService.BuildPhaseAnnouncement(isBreak: true, round: 2, totalRounds: 4, phaseMinutes: 5);

        Assert.Equal(new PhaseAnnouncement(TimerPhase.Focus, 3, 4, 25), focus);
        Assert.Equal(new PhaseAnnouncement(TimerPhase.Break, 2, 4, 5), breakAfterRound2);
        var (breakKey, breakArgs) = RelayLiveActivityContent.Alert(breakAfterRound2);
        Assert.Equal("phase.break", breakKey);
        Assert.Equal(new double[] { 2, 4, 5 }, breakArgs);
        var (focusKey, focusArgs) = RelayLiveActivityContent.Alert(focus);
        Assert.Equal("phase.focus", focusKey);
        Assert.Equal(new double[] { 3, 4, 25 }, focusArgs);
    }
}
