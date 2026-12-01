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
/// Which way a Live Activity push takes, on the one place that decides it: a device whose sign-in
/// session has a usable relay registration gets it through the relay, every other device directly;
/// the direct way takes over once when the relay provably did not deliver. Fake ports, no database.
/// </summary>
public class LiveActivityDispatcherTests
{
    private static readonly LiveActivityTarget Device = new("activity-token-a");

    private static readonly LiveActivityState State =
        new(DateTimeOffset.UtcNow.AddMinutes(5), IsBreak: true, SecondsLeft: 300, PhaseTotalSeconds: 300, Round: 1, TotalRounds: 4);

    private static readonly LiveActivityUpdate Update = new(State, LiveActivityTiming.StaleAt(State.EndsAt),
        new PhaseAnnouncement(TimerPhase.Break, 1, 4, 5), new PushAlert("Break", "Round 1 of 4 done"));

    [Fact]
    public async Task WithoutARegistration_ThePushGoesDirectly_WithTheText()
    {
        var apple = new RecordingApplePush();
        var relay = new RecordingRelayPush();

        var delivery = await new LiveActivityDispatcher(apple, relay).UpdateAsync(Device, registration: null, Update);

        Assert.Equal(DeliveryOutcome.Delivered, delivery.Activity);
        Assert.Null(delivery.Relay);
        Assert.Empty(relay.LiveActivities);
        var sent = Assert.Single(apple.LiveActivities);
        Assert.Equal(("activity-token-a", "update", State), (sent.Token, sent.Event, sent.State));
        Assert.Equal(Update.Text, sent.Alert);
    }

    [Fact]
    public async Task WithARegistration_ThePushGoesThroughTheRelayOnly_WithTheAnnouncement()
    {
        var apple = new RecordingApplePush();
        var relay = new RecordingRelayPush();
        var registration = FanOutRows.Relay(sessionId: 7);

        var delivery = await new LiveActivityDispatcher(apple, relay).UpdateAsync(Device, registration, Update);

        Assert.Equal(DeliveryOutcome.Delivered, delivery.Activity);
        Assert.Empty(apple.LiveActivities);
        var sent = Assert.Single(relay.LiveActivities);
        Assert.Equal((registration.Ticket, "activity-token-a", "update"), (sent.Ticket, sent.Token, sent.Event));
        Assert.Equal(Update.Announcement, sent.Announcement);
    }

    [Fact]
    public async Task WithTheIntegrationOff_ARegistrationIsIgnored()
    {
        var apple = new RecordingApplePush();
        var relay = new RecordingRelayPush(available: false);

        await new LiveActivityDispatcher(apple, relay).EndAsync(Device, FanOutRows.Relay(sessionId: 7), State);

        Assert.Empty(relay.LiveActivities);
        Assert.Equal("end", Assert.Single(apple.LiveActivities).Event);
    }

    [Theory]
    // relay outcome, direct send?, outcome for the activity token, registration removed?, ticket expired?
    [InlineData(DeliveryOutcome.Delivered, false, DeliveryOutcome.Delivered, false, false)]
    [InlineData(DeliveryOutcome.TargetGone, false, DeliveryOutcome.TargetGone, false, false)]
    [InlineData(DeliveryOutcome.Failed, false, DeliveryOutcome.Failed, false, false)]
    [InlineData(DeliveryOutcome.NotDelivered, true, DeliveryOutcome.Delivered, false, false)]
    [InlineData(DeliveryOutcome.TargetExpired, true, DeliveryOutcome.Delivered, false, true)]
    [InlineData(DeliveryOutcome.RegistrationInvalid, true, DeliveryOutcome.Delivered, true, false)]
    // A state the profile refuses goes back to the caller, never to the direct way.
    [InlineData(DeliveryOutcome.ContentRefused, false, DeliveryOutcome.ContentRefused, false, false)]
    public async Task EveryRelayOutcome_DecidesTheFallback_AndWhatHappensToTheRegistration(
        DeliveryOutcome relayOutcome, bool directSend, DeliveryOutcome activity, bool removesRegistration, bool expiresTicket)
    {
        var apple = new RecordingApplePush();
        var relay = new RecordingRelayPush(relayOutcome);

        var delivery = await new LiveActivityDispatcher(apple, relay).UpdateAsync(Device, FanOutRows.Relay(sessionId: 7), Update);

        Assert.Single(relay.LiveActivities);
        Assert.Equal(directSend ? 1 : 0, apple.LiveActivities.Count);
        Assert.Equal(activity, delivery.Activity);
        Assert.Equal(relayOutcome, delivery.Relay!.Value.Outcome);
        Assert.Equal(removesRegistration, delivery.RemovesRelayRegistration);
        Assert.Equal(expiresTicket, delivery.ExpiresRelayTicket);
    }

    [Fact]
    public async Task AGoneActivityToken_NeverCostsTheRegistration()
    {
        var delivery = await new LiveActivityDispatcher(new RecordingApplePush(), new RecordingRelayPush(DeliveryOutcome.TargetGone))
            .EndAsync(Device, FanOutRows.Relay(sessionId: 7), State);

        Assert.Equal(DeliveryOutcome.TargetGone, delivery.Activity);
        Assert.False(delivery.RemovesRelayRegistration);
        Assert.False(delivery.ExpiresRelayTicket);
    }

    [Fact]
    public async Task TheDirectAnswerToTheFallback_DecidesAboutTheActivityToken()
    {
        var apple = new RecordingApplePush(DeliveryOutcome.TargetGone);

        var delivery = await new LiveActivityDispatcher(apple, new RecordingRelayPush(DeliveryOutcome.NotDelivered))
            .UpdateAsync(Device, FanOutRows.Relay(sessionId: 7), Update);

        Assert.Equal(DeliveryOutcome.TargetGone, delivery.Activity);
        Assert.Equal(Update.Text, Assert.Single(apple.LiveActivities).Alert);
    }

    [Fact]
    public async Task WithoutADirectWay_NothingTakesOver_AndThePushIsNotDelivered()
    {
        var apple = new RecordingApplePush(available: false);

        var delivery = await new LiveActivityDispatcher(apple, new RecordingRelayPush(DeliveryOutcome.TargetExpired))
            .UpdateAsync(Device, FanOutRows.Relay(sessionId: 7), Update);

        Assert.Equal(DeliveryOutcome.NotDelivered, delivery.Activity);
        Assert.True(delivery.ExpiresRelayTicket);
        Assert.Empty(apple.LiveActivities);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void CanSend_WhenEitherWayIsSetUp(bool apple, bool relay, bool canSend)
        => Assert.Equal(canSend, new LiveActivityDispatcher(new RecordingApplePush(available: apple), new RecordingRelayPush(available: relay)).CanSend);

    [Fact]
    public async Task TheFallback_IsLoggedWithTheOutcomeAndNothingAboutTheDevice()
    {
        var log = new CapturingLogger<LiveActivityDispatcher>();
        var registration = FanOutRows.Relay(sessionId: 7);

        await new LiveActivityDispatcher(new RecordingApplePush(), new RecordingRelayPush(DeliveryOutcome.NotDelivered), log)
            .UpdateAsync(Device, registration, Update);
        await new LiveActivityDispatcher(new RecordingApplePush(), new RecordingRelayPush(DeliveryOutcome.Failed), log)
            .UpdateAsync(Device, registration, Update);

        var entry = Assert.Single(log.Entries);
        Assert.Contains("NotDelivered", entry.Message);
        string[] forbidden = ["activity-token-a", registration.Ticket, "Round 1 of 4"];
        Assert.All(forbidden, needle => Assert.DoesNotContain(needle, entry.Everything, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// The worker's Live Activity step with the push relay on, against the real tables and the real
/// relay adapter over a scripted relay: which way each device's push takes, what every answer does
/// to the timer (adopted or retried on the next tick), to the activity token row and to the relay
/// registration, and that no device gets one phase change twice.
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

    private BackgroundTaskService Worker(IAppleDevicePush apple, IRelayDevicePush? relay = null, ILogger<BackgroundTaskService>? log = null)
    {
        relay ??= _relay.Push;
        return new BackgroundTaskService(
            _factory.Services,
            _factory.Services.GetRequiredService<VapidKeysHolder>(),
            log ?? _factory.Services.GetRequiredService<ILogger<BackgroundTaskService>>(),
            apple,
            webPush: _factory.Services.GetRequiredService<WebPushDelivery>(),
            pushDispatcher: new PushDispatcher(apple, relay),
            liveActivityDispatcher: new LiveActivityDispatcher(apple, relay));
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
    public async Task ADeviceWithARelayRegistration_GetsThePhaseChangeThroughTheRelayOnly_AndAdoptsIt()
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true);
        var apple = new RecordingApplePush();

        await TickAsync(Worker(apple));

        Assert.Empty(apple.LiveActivities);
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
    public async Task TwoDevicesOnDifferentWays_EachGetsItsOwnPhaseChangeOnce()
    {
        var phoneToken = RelayLiveActivityTestValues.NewActivityToken();
        var phone = await NewDeviceAsync(phoneToken, relay: true);
        var tablet = await NewDeviceAsync("tok-tablet-direct", relay: false);
        var apple = new RecordingApplePush();

        await TickAsync(Worker(apple));

        Assert.Equal(phoneToken, RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body").GetProperty("token").GetString());
        var direct = Assert.Single(apple.LiveActivities);
        Assert.Equal("tok-tablet-direct", direct.Token);
        Assert.Contains("Runde 1 von 4 geschafft", direct.Alert!.Body); // the direct way keeps its text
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
    // relay answer, HTTP status, direct fallback sends, timer adopted, activity token kept, registration
    [InlineData("{\"result\":\"accepted\"}", 200, 0, true, true, Registration.Kept)]
    [InlineData("{\"result\":\"token_invalid\"}", 200, 0, true, false, Registration.Kept)]
    [InlineData("{\"result\":\"ticket_invalid\"}", 200, 1, true, true, Registration.Deleted)]
    [InlineData("{\"result\":\"ticket_expired\"}", 200, 1, true, true, Registration.MarkedExpired)]
    [InlineData("{\"result\":\"rejected\",\"reason\":\"bad_state\"}", 200, 1, true, true, Registration.Kept)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 429, 1, true, true, Registration.Kept)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 503, 1, true, true, Registration.Kept)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 200, 0, false, true, Registration.Kept)]
    [InlineData("", 502, 0, false, true, Registration.Kept)]
    [InlineData("", 429, 0, false, true, Registration.Kept)]
    public async Task EveryRelayAnswer_DecidesTheFallback_TheTimer_TheTokenAndTheRegistration(
        string answer, int status, int directSends, bool adopted, bool tokenKept, Registration registration)
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true);
        _relay.Transport.Answer(answer, status);
        var apple = new RecordingApplePush();

        await TickAsync(Worker(apple));

        Assert.Single(_relay.Transport.Sent);
        Assert.Equal(directSends, apple.LiveActivities.Count); // never more than one way per device
        if (directSends == 1) Assert.Equal(token, apple.LiveActivities[0].Token);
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
        var apple = new RecordingApplePush();
        var service = Worker(apple);

        await TickAsync(service);
        Assert.Single(_relay.Transport.Sent);
        Assert.False((await TimerOfAsync(session)).IsBreak);

        await TickAsync(service);
        Assert.Equal(2, _relay.Transport.Sent.Count);
        Assert.True((await TimerOfAsync(session)).IsBreak);
        Assert.Empty(apple.LiveActivities);
    }

    [Fact]
    public async Task WithoutADirectWay_ARelayRefusalIsRetriedOnTheNextTick()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        _relay.Transport.Answer("{\"result\":\"unavailable\",\"handed_off\":false}").Answer("{\"result\":\"accepted\"}");
        var apple = new RecordingApplePush(available: false);
        var service = Worker(apple);

        await TickAsync(service);
        Assert.False((await TimerOfAsync(session)).IsBreak);

        await TickAsync(service);
        Assert.True((await TimerOfAsync(session)).IsBreak);
        Assert.Equal(2, _relay.Transport.Sent.Count);
        Assert.Empty(apple.LiveActivities);
    }

    /// <summary>rate_limited with retry_after (owner decision 2026-12-01): without a direct way the
    /// phase change waits; the ticks during the pause send nothing to the relay, the first tick
    /// after it sends the same phase change again and adopts it.</summary>
    [Fact]
    public async Task WithoutADirectWay_ARateLimitedPhaseChangeWaitsOutThePause()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        _relay.Transport.Answer("{\"result\":\"rate_limited\",\"retry_after\":20}").Answer("{\"result\":\"accepted\"}");
        var apple = new RecordingApplePush(available: false);
        var service = Worker(apple);

        await TickAsync(service);
        _relay.Time.Advance(TimeSpan.FromSeconds(10));
        await TickAsync(service);
        Assert.Single(_relay.Transport.Sent);
        Assert.False((await TimerOfAsync(session)).IsBreak);

        _relay.Time.Advance(TimeSpan.FromSeconds(10));
        await TickAsync(service);
        Assert.Equal(2, _relay.Transport.Sent.Count);
        Assert.True((await TimerOfAsync(session)).IsBreak);
        Assert.Empty(apple.LiveActivities);
    }

    /// <summary>During the pause the direct way takes the phase change, as after any answer that
    /// proves the relay did not deliver.</summary>
    [Fact]
    public async Task DuringThePause_TheDirectWayTakesThePhaseChange()
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true);
        _relay.Pause.Start(60);
        var apple = new RecordingApplePush();

        await TickAsync(Worker(apple));

        Assert.Empty(_relay.Transport.Sent);
        Assert.Equal(token, Assert.Single(apple.LiveActivities).Token);
        Assert.True((await TimerOfAsync(session)).IsBreak);
    }

    /// <summary>A timer row from before the input clamp (phase end in year 2): every state it
    /// produces lies outside the profile (endsAt before 1970). Owner decision 2026-12-01: instead
    /// of retrying every 5 s forever, the worker ends the activity with a valid state through the
    /// relay and stops the timer, with one Warning that names the row id.</summary>
    [Fact]
    public async Task AnAncientTimerOnTheRelayWay_IsEndedWithAValidState_AndTheLoopStops()
    {
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var session = await NewDeviceAsync(token, relay: true, timer: t => t.PhaseEndsAt = new DateTime(2, 1, 1));
        var timerId = (await TimerOfAsync(session)).Id;
        var apple = new RecordingApplePush();
        var log = new CapturingLogger<BackgroundTaskService>();
        var service = Worker(apple, log: log);

        await TickAsync(service);

        var body = RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body");
        Assert.Equal("end", body.GetProperty("event").GetString());
        var state = body.GetProperty("state");
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(state);
        Assert.InRange(state.GetProperty("endsAt").GetInt64(),
            DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
        Assert.Equal(0, state.GetProperty("secondsLeft").GetInt32());
        Assert.Equal(state.GetProperty("totalRounds").GetInt32(), state.GetProperty("round").GetInt32());
        Assert.Empty(apple.LiveActivities); // refused content is not handed to the direct way
        Assert.False((await TimerOfAsync(session)).IsRunning);
        Assert.Equal([token], await TokensAsync());
        var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains($"timer {timerId} ", warning.Message);
        Assert.Equal([new KeyValuePair<string, object?>("TimerStateId", timerId)],
            warning.Properties.Where(p => p.Key != "{OriginalFormat}"));

        await TickAsync(service);
        Assert.Single(_relay.Transport.Sent);
        Assert.Empty(apple.LiveActivities);
    }

    /// <summary>The same row on the direct way: the direct way has no profile bounds and ends the
    /// activity as it always did (the catch-up cap ends the timer); the loop stops there too.</summary>
    [Fact]
    public async Task AnAncientTimerOnTheDirectWay_IsEndedOnce_AndTheLoopStops()
    {
        var session = await NewDeviceAsync("tok-ancient-direct", relay: false, timer: t => t.PhaseEndsAt = new DateTime(2, 1, 1));
        var apple = new RecordingApplePush();
        var service = Worker(apple);

        await TickAsync(service);
        await TickAsync(service);

        Assert.Empty(_relay.Transport.Sent);
        var end = Assert.Single(apple.LiveActivities);
        Assert.Equal(("tok-ancient-direct", "end"), (end.Token, end.Event));
        Assert.False((await TimerOfAsync(session)).IsRunning);
    }

    /// <summary>Should even the valid end be refused (not possible with today's clamps), the
    /// activity token row is deleted and the timer stopped: nothing is pushed for it again.</summary>
    [Fact]
    public async Task WhenEvenTheValidEndIsRefused_TheTokenIsDeleted_AndTheLoopStops()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        var relay = new RecordingRelayPush(DeliveryOutcome.ContentRefused);
        var apple = new RecordingApplePush();
        var service = Worker(apple, relay);

        await TickAsync(service);

        Assert.Equal(["update", "end"], relay.LiveActivities.Select(p => p.Event));
        var end = relay.LiveActivities[1].State;
        Assert.Equal((0, 0, false), (end.SecondsLeft, end.PhaseTotalSeconds, end.IsBreak));
        Assert.Equal(end.TotalRounds, end.Round);
        Assert.Empty(await TokensAsync());
        Assert.False((await TimerOfAsync(session)).IsRunning);
        Assert.Empty(apple.LiveActivities);

        await TickAsync(service);
        Assert.Equal(2, relay.LiveActivities.Count);
    }

    [Fact]
    public async Task TheDirectFallbackSayingTheTokenIsGone_DeletesTheTokenAndAdopts()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        _relay.Transport.Answer("{\"result\":\"ticket_expired\"}");
        var apple = new RecordingApplePush { LiveActivityOutcome = _ => DeliveryOutcome.TargetGone };

        await TickAsync(Worker(apple));

        Assert.Empty(await TokensAsync());
        Assert.True((await TimerOfAsync(session)).IsBreak);
    }

    [Fact]
    public async Task TheLastPhase_EndsTheActivityThroughTheRelay_AndStopsTheTimer()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t =>
        {
            t.IsBreak = true;
            t.CurrentRound = 4;
        });
        var apple = new RecordingApplePush();

        await TickAsync(Worker(apple));

        var body = RelayPushHarness.Body(Assert.Single(_relay.Transport.Sent)).GetProperty("body");
        Assert.Equal("end", body.GetProperty("event").GetString());
        Assert.True(body.TryGetProperty("dismiss_at", out _));
        Assert.False(body.TryGetProperty("alert", out _));
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(body.GetProperty("state"));
        Assert.False((await TimerOfAsync(session)).IsRunning);
        Assert.Empty(apple.LiveActivities);
    }

    [Fact]
    public async Task ATokenWithoutASession_KeepsTheDirectWay_EvenWhenTheUserHasARelayDevice()
    {
        await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true, timer: t => t.IsRunning = false);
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
        var apple = new RecordingApplePush();

        await TickAsync(Worker(apple));

        Assert.Empty(_relay.Transport.Sent);
        Assert.Equal("tok-sessionless-legacy", Assert.Single(apple.LiveActivities).Token);
    }

    [Fact]
    public async Task WithTheIntegrationOff_NoRegistrationCounts_AndEveryDeviceIsPushedDirectly()
    {
        using var off = new RelayPushHarness(integrationOn: false);
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);
        var apple = new RecordingApplePush();

        await TickAsync(Worker(apple, off.Push));

        Assert.Empty(off.Transport.Sent);
        Assert.Empty(_relay.Transport.Sent);
        Assert.Single(apple.LiveActivities);
        Assert.True((await TimerOfAsync(session)).IsBreak);
    }

    [Fact]
    public async Task WithTheRelayAsTheOnlyWay_TheStepRuns()
    {
        var session = await NewDeviceAsync(RelayLiveActivityTestValues.NewActivityToken(), relay: true);

        await TickAsync(Worker(new RecordingApplePush(available: false)));

        Assert.Single(_relay.Transport.Sent);
        Assert.True((await TimerOfAsync(session)).IsBreak);
    }

    [Fact]
    public void TheAnnouncement_CarriesTheNumbersOfTheDirectText()
    {
        var focus = BackgroundTaskService.BuildPhaseAnnouncement(isBreak: false, round: 3, totalRounds: 4, phaseMinutes: 25);
        var breakAfterRound2 = BackgroundTaskService.BuildPhaseAnnouncement(isBreak: true, round: 2, totalRounds: 4, phaseMinutes: 5);

        Assert.Equal(new PhaseAnnouncement(TimerPhase.Focus, 3, 4, 25), focus);
        Assert.Equal(new PhaseAnnouncement(TimerPhase.Break, 2, 4, 5), breakAfterRound2);
        // The same numbers the direct text names (BuildPhaseChangeAlert_NamesThePhaseThatBegins).
        Assert.Equal("Classic 25/5: Runde 2 von 4 geschafft - 5 Minuten Pause.",
            BackgroundTaskService.BuildPhaseChangeAlert("Classic 25/5", true, 2, 4, 5).Body);
        var (breakKey, breakArgs) = RelayLiveActivityContent.Alert(breakAfterRound2);
        Assert.Equal("phase.break", breakKey);
        Assert.Equal(new double[] { 2, 4, 5 }, breakArgs);
        var (focusKey, focusArgs) = RelayLiveActivityContent.Alert(focus);
        Assert.Equal("phase.focus", focusKey);
        Assert.Equal(new double[] { 3, 4, 25 }, focusArgs);
    }
}
