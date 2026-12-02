// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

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
/// The one place that decides how an alert reaches a user's devices. Browser rows
/// (<c>PushSubscriptions</c>) go through <see cref="WebPushDelivery"/>; a native device is a row of
/// <c>RelayRegistrations</c> and is reached through the push relay (<see cref="IRelayDevicePush"/>),
/// the only way a server reaches a native device.
/// The payload is the Web Push payload JSON the worker builds ({"title":...,"body":...}); both ways
/// share its construction.
/// </summary>
public sealed class PushDispatcher(IRelayDevicePush relay)
{
    /// <summary>True while the push relay integration is on. With it off no relay registration is
    /// ever looked at and only browsers are notified.</summary>
    public bool SendsThroughRelay => relay.IsAvailable;

    /// <summary>Sends the payload to one browser row. A row of the retired direct Apple way
    /// (<see cref="PushSubscriptionEntity.ChannelApns"/>) can never be served again and is reported
    /// as gone, so any that is still around is deleted by the caller. Web Push honours
    /// <paramref name="cancellationToken"/>.</summary>
    public async Task<PushDispatchResult> SendAsync(
        PushSubscriptionEntity sub, string payload, WebPushDelivery webPush, CancellationToken cancellationToken)
    {
        if (sub.Channel == PushSubscriptionEntity.ChannelApns)
            return new PushDispatchResult(DeliveryOutcome.TargetGone);

        var (webOutcome, error) = await webPush.SendAsync(sub, payload, cancellationToken);
        var mapped = webOutcome switch
        {
            WebPushOutcome.Delivered => DeliveryOutcome.Delivered,
            WebPushOutcome.Expired => DeliveryOutcome.TargetGone,
            _ => DeliveryOutcome.Failed,
        };
        return new PushDispatchResult(mapped, ViaWebPush: true, WebPushError: error);
    }

    /// <summary>Sends the payload to every given row at once and returns the rows to delete. A
    /// failed delivery never affects the others. The fan-out of a user without relay
    /// registrations.</summary>
    public async Task<IReadOnlyList<PushSubscriptionEntity>> SendToAllAsync(
        IEnumerable<PushSubscriptionEntity> subscriptions, string payload, WebPushDelivery webPush,
        CancellationToken cancellationToken)
    {
        var dispatch = await SendToUserAsync([.. subscriptions], [], payload, webPush, cancellationToken);
        return [.. dispatch.Subscriptions.Where(d => d.Result.RemoveSubscription).Select(d => d.Subscription)];
    }

    /// <summary>
    /// Sends one alert to everything one user can be reached on, all devices at once, and reports
    /// per stored row what became of it. A failed delivery never affects the others. Every
    /// registration in <paramref name="relayRegistrations"/> (the caller passes the ones usable
    /// right now) gets the alert through the relay, exactly once; an alert is never sent another
    /// way when the relay did not deliver it.
    /// </summary>
    public async Task<UserAlertDispatch> SendToUserAsync(
        IReadOnlyCollection<PushSubscriptionEntity> subscriptions,
        IReadOnlyCollection<RelayRegistrationEntity> relayRegistrations,
        string payload, WebPushDelivery webPush, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<RelayRegistrationEntity> viaRelay = SendsThroughRelay ? relayRegistrations : [];

        var webSends = subscriptions
            .Select(async sub => new SubscriptionDelivery(sub, await SendAsync(sub, payload, webPush, cancellationToken)))
            .ToList();

        // Read once for all devices; no EF entity crosses the port.
        var alert = viaRelay.Count > 0 ? PushAlert.FromPayloadJson(payload) : null;
        var deviceSends = viaRelay.Select(async registration => new RelayDelivery(registration,
            await relay.SendAlertAsync(
                new RelayDeviceTarget(registration.Ticket, registration.ContentKey, registration.ContentKeyId),
                alert!, cancellationToken))).ToList();

        // Reported in the order the caller passed the rows in.
        return new UserAlertDispatch(
            [.. await Task.WhenAll(webSends)],
            [.. await Task.WhenAll(deviceSends)]);
    }
}
