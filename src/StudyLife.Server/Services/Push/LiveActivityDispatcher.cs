// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging.Abstractions;
using StudyLife.Server.Data;

namespace StudyLife.Server.Services.Push;

/// <summary>
/// What became of one Live Activity push to one device.
/// </summary>
/// <param name="Activity">What the caller does with the activity token and its timer:
/// <see cref="DeliveryOutcome.Delivered"/> (the device has it), <see cref="DeliveryOutcome.TargetGone"/>
/// (the activity token is gone: delete it), <see cref="DeliveryOutcome.ContentRefused"/> (the state
/// can never be sent: send a valid end instead), anything else (not delivered or unknown: keep the
/// token, send the same push again later).</param>
/// <param name="Relay">The relay's verdict about the device's relay registration when the push went
/// that way; null when it went directly only.</param>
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
/// (<see cref="IRelayDevicePush"/>) when the device's sign-in session has a usable relay
/// registration and the integration is on, otherwise to Apple directly
/// (<see cref="IAppleDevicePush"/>) as before the relay existed. Both ways address the same
/// activity token. Holds no database: the caller hands in the device's registration (or none)
/// and applies the verdicts (<see cref="UserLiveActivityPush"/>).
/// <para>
/// <b>The fallback</b> (owner decision 2026-12-01, for the transition only; it goes away with
/// the direct way at cut-over). When the relay's answer proves that the push did NOT reach the
/// device (<see cref="DeliveryOutcomeExtensions.AllowsAnotherWay"/>) and the direct way is set up,
/// the push is sent once directly with the same activity token, and the direct answer decides.
/// When nobody knows whether it is on its way (<see cref="DeliveryOutcome.Failed"/>) or the
/// activity token is gone (<see cref="DeliveryOutcome.TargetGone"/>: the same token on both ways),
/// nothing more is sent. So one push reaches a device on one way only. A state the relay's profile
/// does not accept (<see cref="DeliveryOutcome.ContentRefused"/>) is not handed to the direct way
/// either: it goes back to the caller, which replaces the push (owner decision 2026-12-01: the
/// worker ends the activity with a valid state and stops the timer).
/// </para>
/// </summary>
public sealed class LiveActivityDispatcher(IAppleDevicePush apple, IRelayDevicePush? relay = null, ILogger<LiveActivityDispatcher>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<LiveActivityDispatcher>.Instance;

    /// <summary>True while the push relay integration is on. With it off no relay registration is
    /// ever looked at and every Live Activity push goes to Apple directly, exactly as before.</summary>
    public bool SendsThroughRelay => relay is { IsAvailable: true };

    /// <summary>False when neither way is set up: the caller then skips the whole work.</summary>
    public bool CanSend => apple.IsAvailable || SendsThroughRelay;

    /// <summary>Updates the Live Activity behind <paramref name="device"/>. Never throws for a
    /// delivery problem.</summary>
    /// <param name="registration">The usable relay registration of the same sign-in session, or null.</param>
    public Task<LiveActivityDelivery> UpdateAsync(LiveActivityTarget device, RelayRegistrationEntity? registration,
        LiveActivityUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return SendAsync(device, registration,
            target => relay!.UpdateLiveActivityAsync(target, update.State, update.StaleAt, update.Announcement, cancellationToken),
            () => apple.UpdateLiveActivityAsync(device, update.State, update.StaleAt, update.Text),
            cancellationToken);
    }

    /// <summary>Ends the Live Activity behind <paramref name="device"/>; otherwise as <see cref="UpdateAsync"/>.</summary>
    public Task<LiveActivityDelivery> EndAsync(LiveActivityTarget device, RelayRegistrationEntity? registration,
        LiveActivityState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        return SendAsync(device, registration,
            target => relay!.EndLiveActivityAsync(target, state, cancellationToken),
            () => apple.EndLiveActivityAsync(device, state),
            cancellationToken);
    }

    private async Task<LiveActivityDelivery> SendAsync(LiveActivityTarget device, RelayRegistrationEntity? registration,
        Func<RelayActivityTarget, Task<DeliveryOutcome>> viaRelay, Func<Task<DeliveryOutcome>> directly,
        CancellationToken cancellationToken)
    {
        if (registration is null || !SendsThroughRelay)
            return new LiveActivityDelivery(apple.IsAvailable ? await directly() : DeliveryOutcome.Failed);

        var relayOutcome = await viaRelay(new RelayActivityTarget(registration.Ticket, device.Token));
        var verdict = new RelayDelivery(registration, relayOutcome);
        if (!relayOutcome.AllowsAnotherWay())
            return new LiveActivityDelivery(relayOutcome, verdict);
        if (!apple.IsAvailable || cancellationToken.IsCancellationRequested)
            return new LiveActivityDelivery(DeliveryOutcome.NotDelivered, verdict);

        // The relay adapter has already reported why (at Warning or Error); this line says what
        // was done about it.
        _logger.LogInformation(
            "The push relay did not deliver a Live Activity push ({RelayOutcome}); it is sent once directly instead.",
            relayOutcome);
        return new LiveActivityDelivery(await directly(), verdict);
    }
}
