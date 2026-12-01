// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging.Abstractions;
using StudyLife.Server.Data;

namespace StudyLife.Server.Services.Push;

/// <summary>Result of sending one alert to one stored subscription row.</summary>
/// <param name="Outcome">What to do with the row: <see cref="DeliveryOutcome.TargetGone"/> means delete it.</param>
/// <param name="ViaWebPush">True when the row was served by Web Push (callers log only those failures).</param>
/// <param name="WebPushError">The exception of a failed Web Push delivery, if any.</param>
public readonly record struct PushDispatchResult(DeliveryOutcome Outcome, bool ViaWebPush = false, Exception? WebPushError = null)
{
    public bool RemoveSubscription => Outcome == DeliveryOutcome.TargetGone;
}

/// <summary>What became of one subscription row in a user's fan-out.</summary>
public readonly record struct SubscriptionDelivery(PushSubscriptionEntity Subscription, PushDispatchResult Result);

/// <summary>What became of one push relay registration in a user's fan-out:
/// <see cref="DeliveryOutcomeExtensions.RemovesRegistration"/> means delete it,
/// <see cref="DeliveryOutcome.TargetExpired"/> means send nothing more to it until the device has
/// renewed it.</summary>
public readonly record struct RelayDelivery(RelayRegistrationEntity Registration, DeliveryOutcome Outcome);

/// <summary>One alert, fanned out over everything one user can be reached on.</summary>
public sealed record UserAlertDispatch(
    IReadOnlyList<SubscriptionDelivery> Subscriptions, IReadOnlyList<RelayDelivery> RelayRegistrations);

/// <summary>
/// The one place that decides how an alert reaches a user's devices. Browser rows go through
/// <see cref="WebPushDelivery"/>. A native device has two possible ways: the push relay
/// (<see cref="IRelayDevicePush"/>, a row of <c>RelayRegistrations</c>) and Apple directly
/// (<see cref="IAppleDevicePush"/>, an <c>apns</c> row of <c>PushSubscriptions</c>). Both tables
/// name the device by its sign-in session, and <see cref="SendToUserAsync"/> holds the rule that
/// keeps one device from being notified twice.
/// The payload is the Web Push payload JSON the worker builds ({"title":...,"body":...}); all
/// ways share its construction.
/// </summary>
public sealed class PushDispatcher(IAppleDevicePush apple, IRelayDevicePush? relay = null, ILogger<PushDispatcher>? logger = null)
{
    /// <summary>How long the caller waits for the direct send that replaces an alert the relay
    /// provably did not deliver. Together with <see cref="RelayDevicePush.SendTimeout"/> this is
    /// <see cref="WebPushDelivery.RequestTimeout"/>: one device's two attempts never take longer
    /// than one Web Push delivery may take anyway, so a web request waits no longer than before.</summary>
    public static readonly TimeSpan DirectFallbackTimeout = WebPushDelivery.RequestTimeout - RelayDevicePush.SendTimeout;

    private readonly ILogger _logger = logger ?? NullLogger<PushDispatcher>.Instance;

    /// <summary>For tests: a shorter <see cref="DirectFallbackTimeout"/>.</summary>
    internal TimeSpan FallbackTimeout { get; init; } = DirectFallbackTimeout;

    /// <summary>True while the push relay integration is on. With it off no relay registration is
    /// ever looked at and every alert goes exactly the way it went before the relay existed.</summary>
    public bool SendsThroughRelay => relay is { IsAvailable: true };

    /// <summary>Sends the payload to one row, on that row's own channel. Native-app rows are a
    /// silent no-op (row kept) without a configured channel or a token; Web Push honours
    /// <paramref name="cancellationToken"/>.</summary>
    public async Task<PushDispatchResult> SendAsync(
        PushSubscriptionEntity sub, string payload, WebPushDelivery webPush, CancellationToken cancellationToken)
    {
        if (sub.Channel == PushSubscriptionEntity.ChannelApns)
        {
            if (!apple.IsAvailable || sub.ApnsToken is not { Length: > 0 } token)
                return new PushDispatchResult(DeliveryOutcome.Failed);
            var outcome = await apple.SendAlertAsync(new AppleDeviceTarget(token), PushAlert.FromPayloadJson(payload));
            return new PushDispatchResult(outcome);
        }

        var (webOutcome, error) = await webPush.SendAsync(sub, payload, cancellationToken);
        var mapped = webOutcome switch
        {
            WebPushOutcome.Delivered => DeliveryOutcome.Delivered,
            WebPushOutcome.Expired => DeliveryOutcome.TargetGone,
            _ => DeliveryOutcome.Failed,
        };
        return new PushDispatchResult(mapped, ViaWebPush: true, WebPushError: error);
    }

    /// <summary>Sends the payload to every given row at once, each on its own channel, and returns
    /// the rows to delete. A failed delivery never affects the others. The fan-out of a user
    /// without relay registrations.</summary>
    public async Task<IReadOnlyList<PushSubscriptionEntity>> SendToAllAsync(
        IEnumerable<PushSubscriptionEntity> subscriptions, string payload, WebPushDelivery webPush,
        CancellationToken cancellationToken)
    {
        var dispatch = await SendToUserAsync([.. subscriptions], [], payload, webPush, cancellationToken);
        return [.. dispatch.Subscriptions.Where(d => d.Result.RemoveSubscription).Select(d => d.Subscription)];
    }

    /// <summary>
    /// Sends one alert to everything one user can be reached on, all devices at once, and reports
    /// per stored row what became of it. A failed delivery never affects the others.
    /// <para>
    /// <b>The coexistence rule.</b> Every registration in <paramref name="relayRegistrations"/>
    /// (the caller passes the ones usable right now) gets the alert through the relay, exactly
    /// once. An <c>apns</c> row whose sign-in session has such a registration is the same device
    /// and is NOT pushed directly at the same time. Every other row is served as before: an
    /// <c>apns</c> row of another session, or of no session at all, directly; a browser row by
    /// Web Push.
    /// </para>
    /// <para>
    /// <b>The fallback</b> (owner decision 2026-12-01, for the transition only; it goes away with
    /// the direct way at cut-over). When the relay's answer proves that the alert did NOT reach
    /// the device (<see cref="DeliveryOutcomeExtensions.AllowsAnotherWay"/>) and that device
    /// still has its direct row, the alert is sent once through that row and the row is handled
    /// by the direct adapter's own answer. When nobody knows whether the alert is on its way
    /// (<see cref="DeliveryOutcome.Failed"/>), when the device is gone
    /// (<see cref="DeliveryOutcome.TargetGone"/>) or when the caller's time is used up, nothing
    /// more is sent: the row is kept and reported as <see cref="DeliveryOutcome.Failed"/>. So an
    /// alert can reach a device on one way only.
    /// </para>
    /// </summary>
    public async Task<UserAlertDispatch> SendToUserAsync(
        IReadOnlyCollection<PushSubscriptionEntity> subscriptions,
        IReadOnlyCollection<RelayRegistrationEntity> relayRegistrations,
        string payload, WebPushDelivery webPush, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<RelayRegistrationEntity> viaRelay = SendsThroughRelay ? relayRegistrations : [];
        var relaySessions = viaRelay.Select(r => r.AuthSessionId).ToHashSet();
        bool SameDeviceAsARelayRegistration(PushSubscriptionEntity sub) =>
            sub.Channel == PushSubscriptionEntity.ChannelApns
            && sub.AuthSessionId is { } session && relaySessions.Contains(session);

        // The direct rows of the devices the relay serves wait for the relay's answer; all
        // other rows go out now.
        var directRowsBySession = subscriptions.Where(SameDeviceAsARelayRegistration).ToLookup(sub => sub.AuthSessionId!.Value);
        var independentSends = subscriptions.Where(sub => !SameDeviceAsARelayRegistration(sub))
            .Select(async sub => new SubscriptionDelivery(sub, await SendAsync(sub, payload, webPush, cancellationToken)))
            .ToList();

        // Read once for all devices; no EF entity crosses the port.
        var alert = viaRelay.Count > 0 ? PushAlert.FromPayloadJson(payload) : null;
        var deviceSends = viaRelay.Select(async registration =>
        {
            var outcome = await relay!.SendAlertAsync(
                new RelayDeviceTarget(registration.Ticket, registration.ContentKey, registration.ContentKeyId),
                alert!, cancellationToken);
            var directRows = await SendDirectlyInsteadAsync(
                outcome, [.. directRowsBySession[registration.AuthSessionId]], payload, webPush, cancellationToken);
            return (Relay: new RelayDelivery(registration, outcome), DirectRows: directRows);
        }).ToList();

        var devices = await Task.WhenAll(deviceSends);
        // Reported in the order the caller passed the rows in.
        var bySubscription = new Dictionary<PushSubscriptionEntity, PushDispatchResult>(ReferenceEqualityComparer.Instance);
        foreach (var delivery in (await Task.WhenAll(independentSends)).Concat(devices.SelectMany(d => d.DirectRows)))
            bySubscription[delivery.Subscription] = delivery.Result;
        return new UserAlertDispatch(
            [.. subscriptions.Select(sub => new SubscriptionDelivery(sub, bySubscription[sub]))],
            [.. devices.Select(d => d.Relay)]);
    }

    /// <summary>The direct rows of one device after the relay answered for it: pushed once when
    /// the answer allows it and there is time left, kept untouched otherwise.</summary>
    private async Task<SubscriptionDelivery[]> SendDirectlyInsteadAsync(
        DeliveryOutcome relayOutcome, PushSubscriptionEntity[] directRows, string payload, WebPushDelivery webPush,
        CancellationToken cancellationToken)
    {
        var notSent = new PushDispatchResult(DeliveryOutcome.Failed);
        if (directRows.Length == 0) return [];
        if (!relayOutcome.AllowsAnotherWay() || cancellationToken.IsCancellationRequested)
            return [.. directRows.Select(row => new SubscriptionDelivery(row, notSent))];

        // The relay adapter has already reported why (at Warning or Error); this line says what
        // was done about it.
        _logger.LogInformation(
            "The push relay did not deliver an alert ({RelayOutcome}); it is sent once through the device's direct registration instead.",
            relayOutcome);
        return await Task.WhenAll(directRows.Select(async row =>
        {
            try
            {
                // The direct adapter takes no token; the wait is bounded here. A send that is
                // still running when the wait ends may yet arrive, on this one way only.
                return new SubscriptionDelivery(row,
                    await SendAsync(row, payload, webPush, cancellationToken).WaitAsync(FallbackTimeout, cancellationToken));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                return new SubscriptionDelivery(row, notSent);
            }
        }));
    }
}
