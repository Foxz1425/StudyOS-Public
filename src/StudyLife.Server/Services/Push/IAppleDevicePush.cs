// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// Delivers pushes to a native Apple device (alerts and Live Activities). Callers decide WHAT to
/// send and what to do with the stored row from the <see cref="DeliveryOutcome"/>; how the push
/// reaches the device is the implementation's business, so other adapters can implement this port.
/// </summary>
public interface IAppleDevicePush
{
    /// <summary>False while the channel is not set up (free tier, configuration missing): every
    /// send is then a no-op reported as <see cref="DeliveryOutcome.Failed"/>, and callers skip
    /// the work.</summary>
    bool IsAvailable { get; }

    /// <summary>Shows a visible alert on the device.</summary>
    Task<DeliveryOutcome> SendAlertAsync(AppleDeviceTarget target, PushAlert alert);

    /// <summary>Updates a running Live Activity. <paramref name="staleAt"/> is the instant after
    /// which the update is worthless (the card goes stale, a late delivery is dropped); the
    /// optional <paramref name="alert"/> makes the update audible and visible.</summary>
    Task<DeliveryOutcome> UpdateLiveActivityAsync(LiveActivityTarget target, LiveActivityState state,
        DateTimeOffset staleAt, PushAlert? alert = null);

    /// <summary>Ends a running Live Activity, leaving its last known state on the card.</summary>
    Task<DeliveryOutcome> EndLiveActivityAsync(LiveActivityTarget target, LiveActivityState state);
}
