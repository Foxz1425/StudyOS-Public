// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// Delivers pushes to a native device through the push relay (contract <c>relay.v1</c>) instead
/// of talking to Apple directly. The second way next to <see cref="IAppleDevicePush"/>; which of
/// the two serves a device is decided by <see cref="PushDispatcher"/> and nowhere else. Today the
/// relay way carries alerts only (<see cref="RelayPushTypes.SentThroughRelay"/>).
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
/// The push types of the relay contract (their wire names) and which of them this server sends
/// through the relay. The capabilities document reports the list, so the app knows for which
/// types it can rely on its relay registration and for which it must keep its direct one. A new
/// sender extends <see cref="SentThroughRelay"/> in the same change that adds it.
/// </summary>
public static class RelayPushTypes
{
    public const string Alert = "alert";

    /// <summary>Alerts only: Live Activity pushes still go to Apple directly.</summary>
    public static IReadOnlyList<string> SentThroughRelay { get; } = [Alert];
}
