// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Outbound;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>The relay way as a fake port: records every alert and Live Activity push and answers
/// what the test says.</summary>
internal sealed class RecordingRelayPush(DeliveryOutcome outcome = DeliveryOutcome.Delivered, bool available = true) : IRelayDevicePush
{
    public List<(RelayDeviceTarget Target, PushAlert Alert)> Alerts { get; } = [];
    public bool IsAvailable => available;

    /// <summary>Every Live Activity push: ticket, activity token, "update" or "end", state and announcement.</summary>
    public List<(string Ticket, string Token, string Event, LiveActivityState State, PhaseAnnouncement? Announcement)> LiveActivities { get; } = [];

    /// <summary>The answer per activity token; the constructor's outcome when not set.</summary>
    public Func<string, DeliveryOutcome>? LiveActivityOutcome { get; set; }

    /// <summary>Runs synchronously while a Live Activity push is "at the relay" - the moment a
    /// concurrent client write can land (TimerStateConcurrencyTests).</summary>
    public Action? OnLiveActivity { get; set; }

    public Task<DeliveryOutcome> UpdateLiveActivityAsync(RelayActivityTarget target, LiveActivityState state,
        DateTimeOffset staleAt, PhaseAnnouncement? announcement, CancellationToken cancellationToken)
        => RecordLiveActivity(target, "update", state, announcement);

    public Task<DeliveryOutcome> EndLiveActivityAsync(RelayActivityTarget target, LiveActivityState state,
        CancellationToken cancellationToken) => RecordLiveActivity(target, "end", state, null);

    private Task<DeliveryOutcome> RecordLiveActivity(RelayActivityTarget target, string kind, LiveActivityState state, PhaseAnnouncement? announcement)
    {
        lock (LiveActivities) LiveActivities.Add((target.Ticket, target.ActivityToken, kind, state, announcement));
        OnLiveActivity?.Invoke();
        return Task.FromResult(LiveActivityOutcome?.Invoke(target.ActivityToken) ?? outcome);
    }

    /// <summary>Runs while the alert is "at the relay", before the answer comes back.</summary>
    public Func<RelayDeviceTarget, CancellationToken, Task>? WhileSending { get; set; }

    public async Task<DeliveryOutcome> SendAlertAsync(RelayDeviceTarget target, PushAlert alert, CancellationToken cancellationToken)
    {
        lock (Alerts) Alerts.Add((target, alert));
        if (WhileSending is { } hook)
        {
            try
            {
                await hook(target, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return DeliveryOutcome.Failed; // what the real adapter reports for a used-up budget
            }
        }
        return outcome;
    }
}

internal static class FanOutRows
{
    public const string Payload = "{\"title\":\"Hello\",\"body\":\"World\"}";

    /// <summary>A row of the retired direct Apple way: only a stray one can still exist, the
    /// migration RemoveApnsPushSubscriptions deleted the rest.</summary>
    public static PushSubscriptionEntity LegacyApns(string token, int? sessionId, int id = 0) => new()
    {
        Id = id,
        AuthUserId = 1,
        Channel = PushSubscriptionEntity.ChannelApns,
        ApnsToken = token,
        Endpoint = "apns:" + token,
        AuthSessionId = sessionId,
        CreatedAt = DateTime.UtcNow,
    };

    public static PushSubscriptionEntity Web(int? sessionId = null, int id = 0) => new()
    {
        Id = id,
        AuthUserId = 1,
        Endpoint = "https://push.example.test/abc",
        P256dh = "p",
        Auth = "a",
        AuthSessionId = sessionId,
    };

    public static RelayRegistrationEntity Relay(int sessionId, int id = 0)
    {
        var row = RelayTestValues.NewRow(1, sessionId, DateTime.UtcNow.AddDays(20));
        row.Id = id;
        return row;
    }

    public static WebPushDelivery KeylessWebPush() => new(new VapidKeysHolder(), new UserSuppliedUrlHttpClient());
}

/// <summary>
/// What the dispatcher, the one place that decides how an alert reaches a user, does with the
/// relay as the only way to a native device. Fake ports, no database.
/// </summary>
public class PushDispatcherRelayTests
{
    private static async Task<UserAlertDispatch> SendAsync(RecordingRelayPush relay,
        PushSubscriptionEntity[] subscriptions, RelayRegistrationEntity[] registrations)
    {
        using var web = FanOutRows.KeylessWebPush();
        return await new PushDispatcher(relay)
            .SendToUserAsync(subscriptions, registrations, FanOutRows.Payload, web, CancellationToken.None);
    }

    [Fact]
    public async Task OneSendThroughTheRelay_WithTheRowsValuesAndTheAlert()
    {
        var relay = new RecordingRelayPush();
        var registration = FanOutRows.Relay(sessionId: 7);

        var dispatch = await SendAsync(relay, [], [registration]);

        var sent = Assert.Single(relay.Alerts);
        Assert.Equal(registration.Ticket, sent.Target.Ticket);
        Assert.Equal(registration.ContentKey, sent.Target.ContentKey.ToArray());
        Assert.Equal(registration.ContentKeyId, sent.Target.ContentKeyId);
        Assert.Equal(new PushAlert("Hello", "World"), sent.Alert);
        Assert.Empty(dispatch.Subscriptions);
        Assert.Equal(DeliveryOutcome.Delivered, Assert.Single(dispatch.RelayRegistrations).Outcome);
    }

    [Fact]
    public async Task TwoDevicesOfOneUser_EachGetsTheAlertOnce()
    {
        var relay = new RecordingRelayPush();
        var phone = FanOutRows.Relay(sessionId: 7);
        var pad = FanOutRows.Relay(sessionId: 8);

        var dispatch = await SendAsync(relay, [], [phone, pad]);

        Assert.Equal(2, relay.Alerts.Count);
        Assert.Equal(new[] { phone.Ticket, pad.Ticket }.Order(), relay.Alerts.Select(a => a.Target.Ticket).Order());
        Assert.Equal(2, dispatch.RelayRegistrations.Count);
    }

    [Fact]
    public async Task WebPushRows_AreServedByWebPush_NextToARelayDevice()
    {
        var relay = new RecordingRelayPush();

        var dispatch = await SendAsync(relay, [FanOutRows.Web(sessionId: 7)], [FanOutRows.Relay(sessionId: 7)]);

        Assert.True(Assert.Single(dispatch.Subscriptions).Result.ViaWebPush);
        Assert.Single(relay.Alerts);
    }

    [Fact]
    public async Task WithTheIntegrationOff_RegistrationsAreIgnored_AndOnlyBrowsersAreServed()
    {
        var relay = new RecordingRelayPush(available: false);

        var dispatch = await SendAsync(relay, [FanOutRows.Web(sessionId: 7)], [FanOutRows.Relay(sessionId: 7)]);

        Assert.Empty(relay.Alerts);
        Assert.Empty(dispatch.RelayRegistrations);
        Assert.True(Assert.Single(dispatch.Subscriptions).Result.ViaWebPush);
    }

    /// <summary>A row of the retired direct way can never be served: it is reported as gone (so
    /// the caller deletes it) and nothing is sent for it anywhere - not through the relay either,
    /// not even for the same sign-in session.</summary>
    [Fact]
    public async Task AStrayRowOfTheRetiredDirectWay_IsReportedGone_AndNothingIsSentForIt()
    {
        var relay = new RecordingRelayPush();
        var stray = FanOutRows.LegacyApns("token-a", sessionId: 7);

        var dispatch = await SendAsync(relay, [stray], [FanOutRows.Relay(sessionId: 7)]);

        var row = Assert.Single(dispatch.Subscriptions);
        Assert.Same(stray, row.Subscription);
        Assert.True(row.Result.RemoveSubscription);
        Assert.False(row.Result.ViaWebPush);
        Assert.Single(relay.Alerts); // the device's one alert, through its relay registration
    }

    /// <summary>Nothing is ever sent another way: whatever the relay answers, the relay saw the
    /// alert once and nothing else carries it.</summary>
    [Theory]
    [InlineData(DeliveryOutcome.NotDelivered)]
    [InlineData(DeliveryOutcome.TargetExpired)]
    [InlineData(DeliveryOutcome.RegistrationInvalid)]
    [InlineData(DeliveryOutcome.TargetGone)]
    [InlineData(DeliveryOutcome.Failed)]
    public async Task AnAlertTheRelayDidNotDeliver_IsNotSentAgainOrElsewhere(DeliveryOutcome relayOutcome)
    {
        var relay = new RecordingRelayPush(relayOutcome);

        var dispatch = await SendAsync(relay, [], [FanOutRows.Relay(sessionId: 7)]);

        Assert.Single(relay.Alerts);
        Assert.Equal(relayOutcome, Assert.Single(dispatch.RelayRegistrations).Outcome);
    }

    [Theory]
    [InlineData(DeliveryOutcome.Delivered, false)]
    [InlineData(DeliveryOutcome.TargetGone, true)]
    [InlineData(DeliveryOutcome.Failed, false)]
    [InlineData(DeliveryOutcome.TargetExpired, false)]
    [InlineData(DeliveryOutcome.RegistrationInvalid, true)]
    [InlineData(DeliveryOutcome.NotDelivered, false)]
    [InlineData(DeliveryOutcome.ContentRefused, false)]
    public void TheOutcomeVocabulary_SaysWhetherTheRowIsDeleted(DeliveryOutcome outcome, bool removesRegistration)
    {
        Assert.Equal(removesRegistration, outcome.RemovesRegistration());
        Assert.Equal(7, Enum.GetValues<DeliveryOutcome>().Length); // a new member needs a line here
    }
}

/// <summary>
/// The fan-out as the callers use it, against the real tables: what the relay's answers do to
/// the stored registration.
/// </summary>
public class UserAlertFanOutTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public UserAlertFanOutTests(CustomWebApplicationFactory factory) => _factory = factory;

    public Task InitializeAsync() => _factory.WithDbAsync(async db =>
    {
        await db.RelayRegistrations.IgnoreQueryFilters().ExecuteDeleteAsync();
        await db.PushSubscriptions.IgnoreQueryFilters().ExecuteDeleteAsync();
        await db.SentReminders.IgnoreQueryFilters().ExecuteDeleteAsync();
    });

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>A signed-in device: a session and its relay registration.</summary>
    private async Task<(int SessionId, RelayRegistrationEntity Registration)> NewDeviceAsync(DateTime? ticketExpiresAt = null)
    {
        var token = await SessionTestHelpers.IssueSessionAsync(_factory);
        return await _factory.WithDbAsync(async db =>
        {
            var hash = AuthSessionService.HashToken(token);
            var sessionId = await db.AuthSessions.Where(s => s.TokenHash == hash).Select(s => s.Id).SingleAsync();
            var registration = RelayTestValues.NewRow(1, sessionId, ticketExpiresAt ?? DateTime.UtcNow.AddDays(20));
            db.RelayRegistrations.Add(registration);
            await db.SaveChangesAsync();
            return (sessionId, registration);
        });
    }

    /// <summary>One alert for user 1 in a scope of its own (a worker tick or a web request).</summary>
    private async Task<IReadOnlyList<SubscriptionDelivery>> SendAlertAsync(IRelayDevicePush relay, int alerts = 1)
    {
        using var user = CurrentUserAccessor.BeginBackgroundScope(1);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        var fanOut = new UserAlertFanOut(new PushDispatcher(relay), scope.ServiceProvider.GetRequiredService<IRelayRegistrationService>());
        using var web = FanOutRows.KeylessWebPush();
        IReadOnlyList<SubscriptionDelivery> last = [];
        for (var i = 0; i < alerts; i++)
            last = await fanOut.SendAsync(await db.PushSubscriptions.ToListAsync(), FanOutRows.Payload, web, CancellationToken.None);
        return last;
    }

    private Task<List<RelayRegistrationEntity>> RegistrationsAsync() =>
        _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().AsNoTracking().ToListAsync());

    [Fact]
    public async Task ADevice_IsARecipient_AndGetsTheAlertThroughTheRelay()
    {
        var (_, registration) = await NewDeviceAsync();
        var relay = new RecordingRelayPush();

        using (CurrentUserAccessor.BeginBackgroundScope(1))
        using (var scope = _factory.Services.CreateScope())
        {
            var fanOut = new UserAlertFanOut(new PushDispatcher(relay), scope.ServiceProvider.GetRequiredService<IRelayRegistrationService>());
            Assert.True(await fanOut.HasRelayDevicesAsync());
        }
        await SendAlertAsync(relay);

        Assert.Equal(registration.Ticket, Assert.Single(relay.Alerts).Target.Ticket);
        Assert.Single(await RegistrationsAsync());
    }

    [Fact]
    public async Task ARegistrationTheRelayCallsGone_IsDeleted_AndLaterAlertsFindNoDevice()
    {
        await NewDeviceAsync();
        var relay = new RecordingRelayPush(DeliveryOutcome.TargetGone);

        await SendAlertAsync(relay, alerts: 2);

        Assert.Empty(await RegistrationsAsync());
        Assert.Single(relay.Alerts); // the first alert, once; the second finds nothing to send to
    }

    /// <summary>ticket_invalid (or a damaged row): the registration is deleted, the alert is lost
    /// (it is not sent another way), the device registers again.</summary>
    [Fact]
    public async Task AnInvalidRegistration_IsDeleted_AndTheAlertIsNotSentAnywhereElse()
    {
        await NewDeviceAsync();
        var relay = new RecordingRelayPush(DeliveryOutcome.RegistrationInvalid);

        await SendAlertAsync(relay, alerts: 2);

        Assert.Empty(await RegistrationsAsync());
        Assert.Single(relay.Alerts);
    }

    [Fact]
    public async Task ANotDeliveredAlert_KeepsTheRegistration()
    {
        await NewDeviceAsync();
        var relay = new RecordingRelayPush(DeliveryOutcome.NotDelivered);

        await SendAlertAsync(relay);

        Assert.Single(relay.Alerts);
        Assert.Single(await RegistrationsAsync());
    }

    /// <summary>ticket_expired although the stored expiry said "valid": the row stays (the app
    /// renews it), but nothing more is sent to it - in this fan-out and in every later one -
    /// until a renewal replaces ticket and expiry.</summary>
    [Fact]
    public async Task ATicketTheRelayCallsExpired_KeepsTheRow_AndStopsTheRelaySends()
    {
        var (_, registration) = await NewDeviceAsync();
        var relay = new RecordingRelayPush(DeliveryOutcome.TargetExpired);

        await SendAlertAsync(relay, alerts: 2); // same scope: the memoized list must forget it
        await SendAlertAsync(relay);            // a later tick or request: the stored expiry says so

        var row = Assert.Single(await RegistrationsAsync());
        Assert.Equal(registration.Ticket, row.Ticket);
        Assert.True(row.TicketExpiresAt <= DateTime.UtcNow);
        Assert.Equal(registration.UpdatedAt, row.UpdatedAt);
        Assert.Single(relay.Alerts);
    }

    [Fact]
    public async Task ARegistrationWhoseStoredTicketHasExpired_IsNotSentToAtAll_ButKeptForTheRenewal()
    {
        await NewDeviceAsync(ticketExpiresAt: DateTime.UtcNow.AddMinutes(-1));
        var relay = new RecordingRelayPush();

        await SendAlertAsync(relay);

        Assert.Empty(relay.Alerts);
        Assert.Single(await RegistrationsAsync());
    }

    [Theory]
    [InlineData(DeliveryOutcome.Delivered)]
    [InlineData(DeliveryOutcome.Failed)]
    public async Task EveryOtherAnswer_KeepsTheRegistrationAsItIs(DeliveryOutcome outcome)
    {
        var (_, registration) = await NewDeviceAsync();
        var relay = new RecordingRelayPush(outcome);

        await SendAlertAsync(relay, alerts: 2);

        var row = Assert.Single(await RegistrationsAsync());
        Assert.Equal(registration.TicketExpiresAt, row.TicketExpiresAt);
        Assert.Equal(2, relay.Alerts.Count); // one per alert: a failed alert is not repeated, the next one is sent
    }

    /// <summary>The device handed over a new registration while the old ticket's alert was at the
    /// relay: the verdict is about the old ticket and must not cost the device its new one.</summary>
    [Theory]
    [InlineData(DeliveryOutcome.TargetGone)]
    [InlineData(DeliveryOutcome.RegistrationInvalid)]
    [InlineData(DeliveryOutcome.TargetExpired)]
    public async Task AVerdictAboutAReplacedTicket_LeavesTheNewRegistrationAlone(DeliveryOutcome outcome)
    {
        var (sessionId, _) = await NewDeviceAsync();
        var renewedTicket = RelayTestValues.NewTicket();
        var renewedExpiry = DateTime.UtcNow.AddDays(29);
        var relay = new RecordingRelayPush(outcome)
        {
            WhileSending = (_, _) => _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters()
                .Where(r => r.AuthSessionId == sessionId)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.Ticket, renewedTicket).SetProperty(r => r.TicketExpiresAt, renewedExpiry))),
        };

        await SendAlertAsync(relay);

        var row = Assert.Single(await RegistrationsAsync());
        Assert.Equal(renewedTicket, row.Ticket);
        Assert.Equal(renewedExpiry, row.TicketExpiresAt);
    }

    [Fact]
    public async Task WithTheIntegrationOff_NoRegistrationIsRead_AndNothingIsSent()
    {
        await NewDeviceAsync();
        var relay = new RecordingRelayPush(available: false);

        using (CurrentUserAccessor.BeginBackgroundScope(1))
        using (var scope = _factory.Services.CreateScope())
        {
            var fanOut = new UserAlertFanOut(new PushDispatcher(relay), scope.ServiceProvider.GetRequiredService<IRelayRegistrationService>());
            Assert.False(await fanOut.HasRelayDevicesAsync());
        }
        await SendAlertAsync(relay);

        Assert.Empty(relay.Alerts);
        Assert.Single(await RegistrationsAsync());
    }

    // ── The worker ────────────────────────────────────────────────────────────────────────

    private BackgroundTaskService Worker(IRelayDevicePush relay, TimeSpan? budget = null) => new(
        _factory.Services,
        _factory.Services.GetRequiredService<VapidKeysHolder>(),
        _factory.Services.GetRequiredService<ILogger<BackgroundTaskService>>(),
        relay,
        webPush: _factory.Services.GetRequiredService<WebPushDelivery>(),
        pushDispatcher: new PushDispatcher(relay))
    {
        PerUserPushBudget = budget ?? BackgroundTaskService.DefaultPerUserPushBudget,
    };

    private static async Task RunTickAsync(BackgroundTaskService service, params WorkerSubtask[] table)
    {
        var now = DateTime.UtcNow;
        foreach (var subtask in table) subtask.OpenTick(now);
        await service.RunPerUserSubtasksAsync(table, authUserId: 1, now);
    }

    /// <summary>A real reminder subtask for a user whose only device is registered with the
    /// relay: no PushSubscriptions row at all. The reminder goes out once, and the SentReminders
    /// key keeps the next run from sending it again - the dedup does not know about the relay.</summary>
    [Fact]
    public async Task TheWorker_SendsAReminderToARelayOnlyUser_Once()
    {
        await NewDeviceAsync();
        var relay = new RecordingRelayPush();
        var service = Worker(relay);
        WorkerSubtask Inactivity() => new()
        {
            Name = "InactivityReminder",
            Scope = WorkerSubtaskScope.PerUser,
            ErrorMessage = "inactivity failed",
            RunForUser = service.RunInactivityReminderCheckAsync,
        };

        await RunTickAsync(service, Inactivity());
        await RunTickAsync(service, Inactivity());

        var sent = Assert.Single(relay.Alerts);
        Assert.False(string.IsNullOrEmpty(sent.Alert.Title));
        Assert.Equal(1, await _factory.WithDbAsync(db =>
            db.SentReminders.IgnoreQueryFilters().CountAsync(r => r.Key.StartsWith("inactivity:"))));
    }

    [Fact]
    public async Task TheWorker_WithoutAnyRecipient_StillSendsNothingAndClaimsNothing()
    {
        var relay = new RecordingRelayPush();
        var service = Worker(relay);

        await RunTickAsync(service, new WorkerSubtask
        {
            Name = "InactivityReminder",
            Scope = WorkerSubtaskScope.PerUser,
            ErrorMessage = "inactivity failed",
            RunForUser = service.RunInactivityReminderCheckAsync,
        });

        Assert.Empty(relay.Alerts);
        Assert.Equal(0, await _factory.WithDbAsync(db => db.SentReminders.IgnoreQueryFilters().CountAsync()));
    }

    /// <summary>A relay that never answers costs one user at most the per-user budget; the
    /// registration is kept, nothing is repeated, and the rest of the tick goes on.</summary>
    [Fact]
    public async Task TheWorkersPerUserBudget_CutsOffARelayThatNeverAnswers()
    {
        await NewDeviceAsync();
        var relay = new RecordingRelayPush { WhileSending = (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token) };
        var service = Worker(relay, budget: TimeSpan.FromMilliseconds(400));
        var results = new List<BackgroundTaskService.PushSendResult>();
        var laterSubtaskRan = false;

        var watch = Stopwatch.StartNew();
        await RunTickAsync(service,
            new WorkerSubtask
            {
                Name = "slow relay",
                Scope = WorkerSubtaskScope.PerUser,
                ErrorMessage = "slow relay failed",
                RunForUser = async (_, getSubscriptions) =>
                {
                    for (var i = 0; i < 3; i++)
                        results.AddRange(await service.SendAlertAsync(service.GetPushClient(), await getSubscriptions(), FanOutRows.Payload, "push failed for subscription {SubscriptionId}"));
                },
            },
            new WorkerSubtask
            {
                Name = "later",
                Scope = WorkerSubtaskScope.PerUser,
                ErrorMessage = "later failed",
                RunForUser = (_, _) => { laterSubtaskRan = true; return Task.CompletedTask; },
            });

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.Single(relay.Alerts);                        // the alert that hung; the other two were skipped
        Assert.Empty(results);                              // no subscription rows at all
        Assert.Single(await RegistrationsAsync());
        Assert.True(laterSubtaskRan);
    }
}

/// <summary>
/// The new-record push runs inside the request that saved the session. With the real adapter and
/// a relay that never answers, the request still succeeds, within the adapter's send timeout, and
/// the record counts as announced (no second attempt later).
/// </summary>
public class NewRecordPushThroughTheRelayTests : IClassFixture<NewRecordPushThroughTheRelayTests.HangingRelayFactory>
{
    private static readonly TimeSpan ShortSendTimeout = TimeSpan.FromMilliseconds(400);
    private readonly HangingRelayFactory _factory;

    public NewRecordPushThroughTheRelayTests(HangingRelayFactory factory) => _factory = factory;

    public sealed class HangingRelayFactory : CustomWebApplicationFactory
    {
        internal RelayPushHarness Harness { get; } = new(ShortSendTimeout);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IRelayDevicePush>();
                services.AddSingleton<IRelayDevicePush>(Harness.Push);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) Harness.Dispose();
        }
    }

    [Fact]
    public async Task ARelayThatNeverAnswers_DoesNotFailOrStallTheRequest_AndTheAlertIsNotRepeated()
    {
        var token = await SessionTestHelpers.IssueSessionAsync(_factory);
        var client = SessionTestHelpers.ClientWithSession(_factory, token);
        await NewRecordPushDelivery.EnableNewRecordAsync(client);
        await _factory.WithDbAsync(async db =>
        {
            var hash = AuthSessionService.HashToken(token);
            var sessionId = await db.AuthSessions.Where(s => s.TokenHash == hash).Select(s => s.Id).SingleAsync();
            // The device's only registration: no PushSubscriptions row at all.
            db.RelayRegistrations.Add(new RelayRegistrationEntity
            {
                AuthUserId = 1,
                AuthSessionId = sessionId,
                Ticket = _factory.Harness.Ticket,
                TicketExpiresAt = DateTime.UtcNow.AddDays(20),
                ContentKey = _factory.Harness.Key,
                ContentKeyId = RelayPushHarness.KeyId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        await NewRecordPushDelivery.CreateCompletedAsync(client, DateTime.Now.AddDays(-3), TimeSpan.FromHours(1));
        _factory.Harness.Transport.Hang();

        var watch = Stopwatch.StartNew();
        var record = await NewRecordPushDelivery.CreateCompletedAsync(client, DateTime.Now.AddDays(-1), TimeSpan.FromHours(5));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        // The alert left the server once, encrypted for this device, and is not sent again.
        var envelope = Assert.Single(_factory.Harness.Transport.Sent);
        Assert.Equal("alert", RelayPushHarness.Body(envelope).GetProperty("type").GetString());
        Assert.Equal(1, await NewRecordPushDelivery.CountRecordRemindersAsync(_factory, record.Id));
        Assert.Single(await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().AsNoTracking().ToListAsync()));
        // The next request is served as usual.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/sessions")).StatusCode);
    }
}
