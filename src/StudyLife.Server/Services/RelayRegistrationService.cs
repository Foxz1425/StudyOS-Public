// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>
/// Storage of the push-relay registrations (see <see cref="RelayRegistrationEntity"/>): one row
/// per sign-in session of the calling user, i.e. per device. The one place that knows the keying
/// and the rules for what may be stored; the endpoints (<c>RelayRegistrationController</c>), the
/// session-ending operations (<see cref="SessionBoundDeviceData"/>) and the sender
/// (<c>Services/Push/UserAlertFanOut</c>) all go through it. It only stores: nothing here talks
/// to the relay.
/// <para>Ticket and content key are credentials. This class has no logger, puts no input into an
/// error message and returns the stored values to nobody but the sender-side read
/// (<see cref="IRelayRegistrationService.GetUsableAsync"/>).</para>
/// </summary>
public interface IRelayRegistrationService
{
    /// <summary>Stores <paramref name="dto"/> as the relay registration of the device behind
    /// <paramref name="sessionId"/>, replacing what that device stored before: a renewal brings a
    /// new ticket and expiry, a new content key replaces key and key id together. Every value is
    /// validated against the relay contract first (<see cref="RelayContractSyntax"/>); an invalid
    /// one leaves the stored registration untouched.</summary>
    Task<ServiceResult> SetAsync(RelayRegistrationDto dto, int? sessionId, CancellationToken ct = default);

    /// <summary>Removes the registration of the device behind <paramref name="sessionId"/> and
    /// nothing else - the other devices of the user keep theirs. Idempotent.</summary>
    Task<ServiceResult> DeleteAsync(int? sessionId, CancellationToken ct = default);

    /// <summary>For the device list: the calling user's registrations without any credential,
    /// oldest first. Untracked.</summary>
    Task<IReadOnlyList<RelayDeviceInfo>> ListDevicesAsync(CancellationToken ct = default);

    /// <summary>Removes one registration of the calling user by its row id (the device list's
    /// "remove"). Unknown or foreign id: <see cref="ServiceResult.NotFound"/>, as the query filter
    /// hides other users' rows.</summary>
    Task<ServiceResult> DeleteByIdAsync(int id, CancellationToken ct = default);

    /// <summary>For a sender: the calling user's registrations that can be pushed to right now -
    /// the ticket has not expired and the device's sign-in session is still valid. Untracked.</summary>
    Task<IReadOnlyList<RelayRegistrationEntity>> GetUsableAsync(CancellationToken ct = default);

    /// <summary>For a sender, after the relay answered that <paramref name="sent"/> will never
    /// work again (the device is gone, or the ticket is not this server's): removes that
    /// registration. Only if it still holds the ticket that was sent - a device that handed over
    /// a new registration in the meantime keeps it. Idempotent.</summary>
    Task RemoveUnusableAsync(RelayRegistrationEntity sent, CancellationToken ct = default);

    /// <summary>For a sender, after the relay answered that the ticket of <paramref name="sent"/>
    /// is past its lifetime although the stored expiry said otherwise: sets the stored expiry to
    /// now, so the registration is no longer usable until the device hands over a renewed ticket
    /// (which replaces ticket and expiry). The row itself stays. Only if it still holds the
    /// ticket that was sent. Idempotent.</summary>
    Task MarkTicketExpiredAsync(RelayRegistrationEntity sent, CancellationToken ct = default);
}

/// <summary>What the device list may know about one relay registration: no ticket, no content key.</summary>
public sealed record RelayDeviceInfo(int Id, int AuthSessionId, string? DeviceName, DateTime CreatedAt, DateTime UpdatedAt);

public class RelayRegistrationService(
    StudyLifeDb db, ICurrentUserAccessor currentUser, TimeProvider? timeProvider = null) : IRelayRegistrationService
{
    /// <summary>Registrations one account may hold: the same bound as
    /// <see cref="PushService.MaxSubscriptionsPerUser"/>, whose native-app rows these replace one
    /// day - every alert fans out to all of them. A new device beyond the cap replaces the one
    /// that was renewed longest ago.</summary>
    public const int MaxRegistrationsPerUser = 20;

    /// <summary>relay.v1, section 5: a ticket is valid for 30 days (<c>exp = iat + 2592000</c>).</summary>
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromDays(30);

    /// <summary>How far the expiry may lie beyond <see cref="TicketLifetime"/> from this
    /// server's clock: the relay only accepts a server whose clock is within two minutes of its
    /// own (section 6.2, step 12), so anything further out was not issued by the relay.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<ServiceResult> SetAsync(RelayRegistrationDto dto, int? sessionId, CancellationToken ct = default)
    {
        if (sessionId is not { } session) return ServiceResult.Unauthorized();

        var now = _time.GetUtcNow();
        if (Validate(dto, now, out var contentKey, out var deviceName) is { } error)
            return ServiceResult.Invalid(error);

        var values = new Values(
            dto.Ticket,
            DateTimeOffset.FromUnixTimeSeconds(dto.TicketExpiresAt).UtcDateTime,
            contentKey,
            dto.ContentKeyId,
            dto.DeviceRef,
            deviceName,
            now.UtcDateTime);

        // Two requests of one device can race on its very first registration: the unique
        // (user, session) index is the lock, the loser re-reads and updates the winner's row.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await UpsertAsync(session, values, ct);
                return ServiceResult.Success();
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    public async Task<ServiceResult> DeleteAsync(int? sessionId, CancellationToken ct = default)
    {
        if (sessionId is not { } session) return ServiceResult.Unauthorized();
        // The per-user query filter scopes this to the caller; no row = already deleted.
        await db.RelayRegistrations.Where(r => r.AuthSessionId == session).ExecuteDeleteAsync(ct);
        return ServiceResult.Success();
    }

    public async Task<IReadOnlyList<RelayDeviceInfo>> ListDevicesAsync(CancellationToken ct = default) =>
        await db.RelayRegistrations.AsNoTracking()
            .OrderBy(r => r.Id)
            .Select(r => new RelayDeviceInfo(r.Id, r.AuthSessionId, r.DeviceName, r.CreatedAt, r.UpdatedAt))
            .ToListAsync(ct);

    public async Task<ServiceResult> DeleteByIdAsync(int id, CancellationToken ct = default)
    {
        // The per-user query filter scopes this to the caller.
        var removed = await db.RelayRegistrations.Where(r => r.Id == id).ExecuteDeleteAsync(ct);
        return removed == 0 ? ServiceResult.NotFound() : ServiceResult.Success();
    }

    public async Task<IReadOnlyList<RelayRegistrationEntity>> GetUsableAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        // A session that has expired but is not cleaned up yet is a signed-out device: it gets
        // nothing, exactly as if its row were gone already.
        return await db.RelayRegistrations.AsNoTracking()
            .Where(r => r.TicketExpiresAt > now
                && db.AuthSessions.Any(s => s.Id == r.AuthSessionId && s.AuthUserId == r.AuthUserId
                    && s.ExpiresAt > now && s.HardExpiresAt > now))
            .OrderBy(r => r.Id)
            .ToListAsync(ct);
    }

    public async Task RemoveUnusableAsync(RelayRegistrationEntity sent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sent);
        // Compared by value, never looked up by it: the row is found by its key, the ticket only
        // proves it is still the registration the answer was about.
        await db.RelayRegistrations
            .Where(r => r.Id == sent.Id && r.Ticket == sent.Ticket)
            .ExecuteDeleteAsync(ct);
    }

    public async Task MarkTicketExpiredAsync(RelayRegistrationEntity sent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sent);
        var now = _time.GetUtcNow().UtcDateTime;
        // UpdatedAt stays: it says when the device last handed a registration over, and the cap
        // (MakeRoomForOneMoreAsync) orders by it.
        await db.RelayRegistrations
            .Where(r => r.Id == sent.Id && r.Ticket == sent.Ticket && r.TicketExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.TicketExpiresAt, now), ct);
    }

    /// <summary>Deletes the registrations of the given (just ended) sessions - the relay half of
    /// "signing out stops the pushes". Static and taking the caller's context for the same
    /// reasons as <see cref="PushService.DeleteBoundToSessionsAsync"/>; ignores the per-user
    /// filter because a recovery login or the retention worker has no current user. Returns the
    /// number of rows removed.</summary>
    public static async Task<int> DeleteBoundToSessionsAsync(
        StudyLifeDb db, IReadOnlyCollection<int> sessionIds, CancellationToken ct = default)
    {
        if (sessionIds.Count == 0) return 0;
        return await db.RelayRegistrations.IgnoreQueryFilters()
            .Where(r => sessionIds.Contains(r.AuthSessionId))
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>What one hand-over stores, after validation.</summary>
    private sealed class Values(
        string ticket, DateTime ticketExpiresAt, byte[] contentKey, string contentKeyId,
        string? deviceRef, string? deviceName, DateTime now)
    {
        public void ApplyTo(RelayRegistrationEntity row)
        {
            row.Ticket = ticket;
            row.TicketExpiresAt = ticketExpiresAt;
            row.ContentKey = contentKey;
            row.ContentKeyId = contentKeyId;
            // Refreshed with every ticket, also to "none": the relay may change the reference at
            // any renewal, and a stale hint is worse than no hint.
            row.DeviceRef = deviceRef;
            row.DeviceName = deviceName;
            row.UpdatedAt = now;
        }

        public DateTime Now => now;
    }

    private async Task UpsertAsync(int sessionId, Values values, CancellationToken ct)
    {
        var row = await db.RelayRegistrations.FirstOrDefaultAsync(r => r.AuthSessionId == sessionId, ct);
        if (row is null)
        {
            await MakeRoomForOneMoreAsync(ct);
            row = new RelayRegistrationEntity
            {
                AuthUserId = currentUser.AuthUserId,
                AuthSessionId = sessionId,
                CreatedAt = values.Now,
            };
            db.RelayRegistrations.Add(row);
        }
        values.ApplyTo(row);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Drops the calling account's longest-unrenewed registrations until one more fits
    /// under <see cref="MaxRegistrationsPerUser"/> (the query filter scopes this to the caller).</summary>
    private async Task MakeRoomForOneMoreAsync(CancellationToken ct)
    {
        var count = await db.RelayRegistrations.CountAsync(ct);
        if (count < MaxRegistrationsPerUser) return;
        var oldest = await db.RelayRegistrations
            .OrderBy(r => r.UpdatedAt).ThenBy(r => r.Id)
            .Take(count - MaxRegistrationsPerUser + 1)
            .ToListAsync(ct);
        db.RelayRegistrations.RemoveRange(oldest);
    }

    /// <summary>
    /// Checks every value of a hand-over and returns the 400 message of the first that fails, or
    /// null. The messages name the field and the rule and never contain any part of the input.
    /// </summary>
    private static string? Validate(RelayRegistrationDto dto, DateTimeOffset now, out byte[] contentKey, out string? deviceName)
    {
        contentKey = [];
        deviceName = null;

        if (!RelayContractSyntax.IsTicket(dto.Ticket))
            return "Ticket is not a relay ticket.";

        // The relay's expires_at (section 4.4). The server cannot read it out of the ticket, so
        // it takes the device's word within what the contract allows: not expired already (such
        // a ticket is renewed first), and not further out than a ticket lives.
        var nowSeconds = now.ToUnixTimeSeconds();
        var latest = nowSeconds + (long)(TicketLifetime + ClockTolerance).TotalSeconds;
        if (dto.TicketExpiresAt <= nowSeconds || dto.TicketExpiresAt > latest)
            return "TicketExpiresAt must be in the future and at most 30 days ahead (Unix seconds).";

        if (!RelayContractSyntax.TryDecodeContentKey(dto.ContentKey, out contentKey))
            return "ContentKey must be base64url without padding of exactly 32 bytes.";
        if (!RelayContractSyntax.IsContentKeyId(dto.ContentKeyId))
            return "ContentKeyId must be 1 to 32 characters of A-Z a-z 0-9 _ -.";
        if (dto.DeviceRef is not null && !RelayContractSyntax.IsDeviceRef(dto.DeviceRef))
            return "DeviceRef must be base64url without padding of exactly 32 bytes.";

        deviceName = string.IsNullOrWhiteSpace(dto.DeviceName) ? null : dto.DeviceName.Trim();
        if (deviceName is not null
            && (deviceName.Length > RelayRegistrationLimits.MaxDeviceNameLength || deviceName.Any(char.IsControl)))
            return "DeviceName must be at most 100 characters without control characters.";

        return null;
    }
}
