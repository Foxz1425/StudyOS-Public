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

/// <summary>
/// The one place that decides how an alert reaches a stored subscription row: native-app rows go
/// through <see cref="IAppleDevicePush"/>, browser rows through <see cref="WebPushDelivery"/>. The
/// payload is the Web Push payload JSON the worker builds ({"title":...,"body":...}); both
/// channels share its construction.
/// </summary>
public sealed class PushDispatcher(IAppleDevicePush apple)
{
    /// <summary>Sends the payload to one row. Native-app rows are a silent no-op (row kept) without
    /// a configured channel or a token; Web Push honours <paramref name="cancellationToken"/>.</summary>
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

    /// <summary>Sends the payload to every given row at once and returns the rows to delete.
    /// A failed delivery never affects the others.</summary>
    public async Task<IReadOnlyList<PushSubscriptionEntity>> SendToAllAsync(
        IEnumerable<PushSubscriptionEntity> subscriptions, string payload, WebPushDelivery webPush,
        CancellationToken cancellationToken)
    {
        var gone = new List<PushSubscriptionEntity>();
        await Task.WhenAll(subscriptions.Select(async sub =>
        {
            var result = await SendAsync(sub, payload, webPush, cancellationToken);
            if (result.RemoveSubscription)
                lock (gone) gone.Add(sub);
        }));
        return gone;
    }
}
