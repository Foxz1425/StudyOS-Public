// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;

namespace StudyLife.Server.Services.Push;

/// <summary>
/// One user's alert fan-out, as the callers see it: "this alert for this user" in, the
/// subscription rows and what became of each out. Everything about the push relay stays behind
/// it - the callers (<c>BackgroundTaskService</c>, <c>SessionService</c>) load and delete
/// <c>PushSubscriptions</c> rows as they always did and never learn that a second table exists.
/// <para>
/// This class adds the storage side to <see cref="PushDispatcher"/>, which decides and sends but
/// holds no database: it reads the user's usable relay registrations (once per scope: a worker
/// tick of one user, or one web request), hands them to the dispatcher with the caller's rows,
/// and applies the relay's verdict to its own table through <see cref="IRelayRegistrationService"/>
/// - a registration that is gone is removed, one whose ticket has run out is marked expired.
/// </para>
/// <para>
/// With the push relay integration off (or without a registration service: a worker subtask
/// called outside a user scope) nothing is read or written here and the fan-out is the
/// dispatcher's alone.
/// </para>
/// </summary>
public sealed class UserAlertFanOut(PushDispatcher dispatcher, IRelayRegistrationService? relayRegistrations = null)
{
    private List<RelayRegistrationEntity>? _usable;

    /// <summary>True when the current user has a device that is reached through the relay, so an
    /// alert is worth sending even without a single <c>PushSubscriptions</c> row.</summary>
    public async Task<bool> HasRelayDevicesAsync() => (await UsableRegistrationsAsync()).Count > 0;

    /// <summary>Sends the payload to every subscription row and every relay device of the current
    /// user (see <see cref="PushDispatcher.SendToUserAsync"/> for which way a device is reached
    /// on) and returns what became of each subscription row. Relay registrations are handled
    /// here. A failed delivery never affects the others, and no delivery problem throws.</summary>
    public async Task<IReadOnlyList<SubscriptionDelivery>> SendAsync(
        IReadOnlyCollection<PushSubscriptionEntity> subscriptions, string payload, WebPushDelivery webPush,
        CancellationToken cancellationToken)
    {
        var usable = await UsableRegistrationsAsync();
        var dispatch = await dispatcher.SendToUserAsync(subscriptions, usable, payload, webPush, cancellationToken);

        foreach (var delivery in dispatch.RelayRegistrations)
        {
            if (delivery.Outcome.RemovesRegistration())
            {
                await relayRegistrations!.RemoveUnusableAsync(delivery.Registration);
                usable.Remove(delivery.Registration);
            }
            else if (delivery.Outcome == DeliveryOutcome.TargetExpired)
            {
                await relayRegistrations!.MarkTicketExpiredAsync(delivery.Registration);
                usable.Remove(delivery.Registration);
            }
        }
        return dispatch.Subscriptions;
    }

    private async Task<List<RelayRegistrationEntity>> UsableRegistrationsAsync()
    {
        if (_usable is not null) return _usable;
        if (relayRegistrations is null || !dispatcher.SendsThroughRelay) return _usable = [];
        // Not bound to the caller's budget token: a cancelled read would surface as an exception
        // in the caller, and the read is one indexed query.
        return _usable = [.. await relayRegistrations.GetUsableAsync()];
    }
}
