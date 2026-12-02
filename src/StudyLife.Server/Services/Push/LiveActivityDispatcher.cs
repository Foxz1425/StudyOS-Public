// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;

namespace StudyLife.Server.Services.Push;

/// <summary>
/// What became of one Live Activity push to one device.
/// </summary>
/// <param name="Activity">What the caller does with the activity token and its timer:
/// <see cref="DeliveryOutcome.Delivered"/> (the device has it), <see cref="DeliveryOutcome.TargetGone"/>
/// (the activity token is gone: delete it), <see cref="DeliveryOutcome.ContentRefused"/> (the state
/// can never be sent: send a valid end instead), anything else (not delivered or unknown: keep the
/// token, send the same push again on the next tick).</param>
/// <param name="Relay">The relay's verdict about the device's relay registration; null when
/// nothing went to the relay.</param>
public readonly record struct LiveActivityDelivery(DeliveryOutcome Activity, RelayDelivery? Relay = null)
{
    /// <summary>The relay registration will never work again (<c>ticket_invalid</c>, a damaged
    /// stored row): delete it. Never because of the activity: an ended or invalid activity token
    /// says nothing about the registration.</summary>
    public bool RemovesRelayRegistration => Relay is { Outcome: DeliveryOutcome.RegistrationInvalid };

    /// <summary>The registration's ticket has run out (<c>ticket_expired</c>): mark it expired.</summary>
    public bool ExpiresRelayTicket => Relay is { Outcome: DeliveryOutcome.TargetExpired };
}

/// <summary>
/// The one place that decides how a Live Activity push reaches a device: through the push relay
/// (<see cref="IRelayDevicePush"/>), addressed by the device's usable relay registration and the
/// activity token. Holds no database: the caller hands in the device's registration (or none) and
/// applies the verdicts (<see cref="UserLiveActivityPush"/>).
/// <para>
/// There is no other way. A push the relay did not deliver (<see cref="DeliveryOutcome.NotDelivered"/>,
/// <see cref="DeliveryOutcome.Failed"/>, an expired ticket) is reported as it is and the caller
/// repeats it on the next tick; a state the relay's profile does not accept
/// (<see cref="DeliveryOutcome.ContentRefused"/>) goes back to the caller, which replaces the push
/// (the worker ends the activity with a valid state and stops the timer).
/// </para>
/// </summary>
public sealed class LiveActivityDispatcher(IRelayDevicePush relay)
{
    /// <summary>True while the push relay integration is on. With it off nothing can be sent and
    /// the caller skips the whole work.</summary>
    public bool SendsThroughRelay => relay.IsAvailable;

    /// <summary>Same as <see cref="SendsThroughRelay"/>: the relay is the only way.</summary>
    public bool CanSend => SendsThroughRelay;

    /// <summary>Updates the Live Activity behind <paramref name="device"/>. Never throws for a
    /// delivery problem.</summary>
    /// <param name="registration">The usable relay registration of the same sign-in session, or null.</param>
    public Task<LiveActivityDelivery> UpdateAsync(LiveActivityTarget device, RelayRegistrationEntity? registration,
        LiveActivityUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return SendAsync(device, registration,
            target => relay.UpdateLiveActivityAsync(target, update.State, update.StaleAt, update.Announcement, cancellationToken));
    }

    /// <summary>Ends the Live Activity behind <paramref name="device"/>; otherwise as <see cref="UpdateAsync"/>.</summary>
    public Task<LiveActivityDelivery> EndAsync(LiveActivityTarget device, RelayRegistrationEntity? registration,
        LiveActivityState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        return SendAsync(device, registration, target => relay.EndLiveActivityAsync(target, state, cancellationToken));
    }

    private async Task<LiveActivityDelivery> SendAsync(LiveActivityTarget device, RelayRegistrationEntity? registration,
        Func<RelayActivityTarget, Task<DeliveryOutcome>> viaRelay)
    {
        // No usable registration (the device has not registered yet, or its ticket has run out):
        // nothing is sent and the caller tries again on the next tick.
        if (registration is null || !SendsThroughRelay)
            return new LiveActivityDelivery(DeliveryOutcome.NotDelivered);

        var outcome = await viaRelay(new RelayActivityTarget(registration.Ticket, device.Token));
        return new LiveActivityDelivery(outcome, new RelayDelivery(registration, outcome));
    }
}
