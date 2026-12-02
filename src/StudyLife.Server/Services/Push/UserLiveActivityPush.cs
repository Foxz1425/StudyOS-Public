// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;

namespace StudyLife.Server.Services.Push;

/// <summary>
/// One user's Live Activity pushes, as the worker sees them: "this update (or end) for this
/// device's activity token" in, what to do with the token and its timer out. Everything about the
/// push relay stays behind it - the worker loads and deletes <c>LiveActivityTokens</c> rows and
/// adopts phase changes and never learns how the push travels.
/// <para>
/// This class adds the storage side to <see cref="LiveActivityDispatcher"/>: it reads the user's
/// usable relay registrations (once per scope, i.e. one worker tick of one user, and only when a
/// push is due), finds the one of the token's sign-in session, and applies the relay's verdict
/// about that registration to its own table through <see cref="IRelayRegistrationService"/>, by the
/// rules the alerts follow: <c>ticket_invalid</c> removes it, <c>ticket_expired</c> marks it expired.
/// The activity token itself is the caller's: a gone token (<c>token_invalid</c>) is reported as
/// <see cref="DeliveryOutcome.TargetGone"/> and deleted there, never the registration.
/// </para>
/// <para>
/// A token without a sign-in session (registered before the per-device storage, or by an API key)
/// cannot be joined to a device's relay registration and so can never be served: it is reported as
/// <see cref="DeliveryOutcome.TargetGone"/> and deleted; the app registers a new token, with its
/// session, when its next activity starts. A token whose session has no usable registration right
/// now (the device has not registered yet, or its ticket has run out) is kept and pushed again on
/// the next tick.
/// </para>
/// <para>
/// With the push relay integration switched off (or without a registration service: a worker
/// subtask called outside a user scope) nothing is read or written here and nothing is sent.
/// </para>
/// </summary>
public sealed class UserLiveActivityPush(LiveActivityDispatcher dispatcher, IRelayRegistrationService? relayRegistrations = null)
{
    private List<RelayRegistrationEntity>? _usable;

    /// <summary>False while the relay is switched off: nothing can be sent, the caller skips the work.</summary>
    public bool CanSend => dispatcher.CanSend;

    /// <summary>Updates the activity behind <paramref name="device"/>; returns what to do with the
    /// token and the timer (see <see cref="LiveActivityDelivery.Activity"/>).</summary>
    public async Task<DeliveryOutcome> UpdateAsync(LiveActivityTokenEntity device, LiveActivityUpdate update)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.AuthSessionId is null) return DeliveryOutcome.TargetGone;
        var registration = await RegistrationOfAsync(device);
        return await ApplyAsync(await dispatcher.UpdateAsync(new LiveActivityTarget(device.Token), registration, update));
    }

    /// <summary>Ends the activity behind <paramref name="device"/>; as <see cref="UpdateAsync"/>.</summary>
    public async Task<DeliveryOutcome> EndAsync(LiveActivityTokenEntity device, LiveActivityState state)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.AuthSessionId is null) return DeliveryOutcome.TargetGone;
        var registration = await RegistrationOfAsync(device);
        return await ApplyAsync(await dispatcher.EndAsync(new LiveActivityTarget(device.Token), registration, state));
    }

    /// <summary>The usable relay registration of the token's device: the same sign-in session.</summary>
    private async Task<RelayRegistrationEntity?> RegistrationOfAsync(LiveActivityTokenEntity device)
    {
        var session = device.AuthSessionId!.Value;
        return (await UsableRegistrationsAsync()).FirstOrDefault(r => r.AuthSessionId == session);
    }

    private async Task<DeliveryOutcome> ApplyAsync(LiveActivityDelivery delivery)
    {
        if (delivery.Relay is { Registration: var registration })
        {
            if (delivery.RemovesRelayRegistration)
            {
                await relayRegistrations!.RemoveUnusableAsync(registration);
                _usable!.Remove(registration);
            }
            else if (delivery.ExpiresRelayTicket)
            {
                await relayRegistrations!.MarkTicketExpiredAsync(registration);
                _usable!.Remove(registration);
            }
        }
        return delivery.Activity;
    }

    private async Task<List<RelayRegistrationEntity>> UsableRegistrationsAsync()
    {
        if (_usable is not null) return _usable;
        if (relayRegistrations is null || !dispatcher.SendsThroughRelay) return _usable = [];
        return _usable = [.. await relayRegistrations.GetUsableAsync()];
    }
}
