// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// Delivers pushes to a native device through the push relay (contract <c>relay.v1</c>) instead
/// of talking to Apple directly. The second way next to <see cref="IAppleDevicePush"/>; which of
/// the two serves a device is decided in the push layer (<see cref="PushDispatcher"/> for alerts,
/// <see cref="LiveActivityDispatcher"/> for Live Activities) and nowhere else. The types it sends
/// are listed in <see cref="RelayPushTypes.SentThroughRelay"/>.
/// </summary>
public interface IRelayDevicePush
{
    /// <summary>False while the push relay integration is off (no <c>PushRelay</c> configuration):
    /// nothing is then sent through the relay and every device keeps its direct way.</summary>
    bool IsAvailable { get; }

    /// <summary>Shows a visible alert on the device. The text is encrypted for the device before
    /// it leaves the process; the relay and the push provider never see it. The alert is sent at
    /// most once: an attempt whose fate is unknown is never repeated, because it could show twice.
    /// Never throws for a delivery problem, and a cancelled <paramref name="cancellationToken"/>
    /// (the caller's time budget) ends as <see cref="DeliveryOutcome.Failed"/>.</summary>
    Task<DeliveryOutcome> SendAlertAsync(RelayDeviceTarget target, PushAlert alert, CancellationToken cancellationToken);

    /// <summary>
    /// Updates a running Live Activity on the device. <paramref name="staleAt"/> is the instant
    /// after which the update is worthless (the card goes stale, the provider drops a late
    /// delivery). With an <paramref name="announcement"/> the update is audible and visible and goes
    /// out with the urgency that makes the provider deliver it at once; the text is the app's, the
    /// push carries only a key and numbers.
    /// <para>
    /// Not encrypted: a Live Activity state is read by the operating system, not by the app, so
    /// the relay and the provider see <paramref name="state"/> (numbers and booleans, no free text)
    /// and the announcement's key and numbers. This is why the target needs no content key.
    /// </para>
    /// <para>
    /// Sent once; the method never retries. A Live Activity push is idempotent, so the caller may
    /// send the same update again later (the worker does, on its next tick, after any outcome but
    /// <see cref="DeliveryOutcome.Delivered"/> and <see cref="DeliveryOutcome.TargetGone"/>).
    /// <see cref="DeliveryOutcome.TargetGone"/> means the ACTIVITY token is gone, not the device's
    /// relay registration. <see cref="DeliveryOutcome.ContentRefused"/> means
    /// <paramref name="state"/> lies outside the app profile's bounds and nothing was sent: the
    /// same push will never work. Never throws for a delivery problem.
    /// </para>
    /// </summary>
    Task<DeliveryOutcome> UpdateLiveActivityAsync(RelayActivityTarget target, LiveActivityState state,
        DateTimeOffset staleAt, PhaseAnnouncement? announcement, CancellationToken cancellationToken);

    /// <summary>Ends a running Live Activity, leaving <paramref name="state"/> on the card and
    /// dismissing it at once. Otherwise as <see cref="UpdateLiveActivityAsync"/>.</summary>
    Task<DeliveryOutcome> EndLiveActivityAsync(RelayActivityTarget target, LiveActivityState state,
        CancellationToken cancellationToken);
}

/// <summary>
/// What addresses one device through the relay, built by the dispatcher from the stored
/// registration: the relay's ticket and the device's content key with its key id. All three are
/// credentials of that device, so this is deliberately a class and not a record: no generated
/// <c>ToString()</c> that would print them.
/// </summary>
public sealed class RelayDeviceTarget(string ticket, ReadOnlyMemory<byte> contentKey, string contentKeyId)
{
    public string Ticket { get; } = ticket;
    public ReadOnlyMemory<byte> ContentKey { get; } = contentKey;
    public string ContentKeyId { get; } = contentKeyId;

    /// <summary>Redacted by construction.</summary>
    public override string ToString() => "RelayDeviceTarget (redacted)";
}

/// <summary>
/// What addresses one running Live Activity through the relay: the ticket of the device's relay
/// registration (it authorises the push, relay.v1 section 6.3) and the activity's own push token
/// (the target). No content key: Live Activity state is not encrypted. Both values are
/// credentials, so this is a class with a redacted <c>ToString()</c>, not a record.
/// </summary>
public sealed class RelayActivityTarget(string ticket, string activityToken)
{
    public string Ticket { get; } = ticket;
    public string ActivityToken { get; } = activityToken;

    /// <summary>Redacted by construction.</summary>
    public override string ToString() => "RelayActivityTarget (redacted)";
}

/// <summary>
/// The push types of the relay contract (their wire names) and which of them this server sends
/// through the relay. The capabilities document reports the list, so the app knows for which
/// types it can rely on its relay registration and for which it must keep its direct one. A new
/// sender extends <see cref="SentThroughRelay"/> in the same change that adds it.
/// </summary>
public static class RelayPushTypes
{
    public const string Alert = "alert";
    public const string LiveActivity = "liveactivity";

    /// <summary>Alerts and Live Activity updates and ends. Background pushes are not sent at all.</summary>
    public static IReadOnlyList<string> SentThroughRelay { get; } = [Alert, LiveActivity];
}
