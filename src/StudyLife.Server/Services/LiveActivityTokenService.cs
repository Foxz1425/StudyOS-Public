// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Services;

/// <summary>
/// Per-device storage of the Live Activity push tokens (see <see cref="LiveActivityTokenEntity"/>):
/// one row per sign-in session of the calling user, i.e. per device. This is the one place that
/// knows the keying; <see cref="TimerStateService"/> (the endpoints), the worker's push step and
/// the session-ending operations (via <see cref="PushService.DeleteBoundToSessionsAsync"/>) all go
/// through it, so no second copy of the rule can drift.
/// </summary>
public interface ILiveActivityTokenService
{
    /// <summary>Stores <paramref name="token"/> as the Live Activity token of the device behind
    /// <paramref name="sessionId"/>, replacing that device's previous one (token rotation).
    /// <c>null</c>/empty clears the device's token. The token must already have passed
    /// <see cref="PushService.IsValidApnsToken"/>.</summary>
    Task SetAsync(string? token, int? sessionId);

    /// <summary>Removes the token of the device behind <paramref name="sessionId"/> and nothing
    /// else - the other devices of the user keep theirs. Idempotent.</summary>
    Task DeleteAsync(int? sessionId);
}

public class LiveActivityTokenService(StudyLifeDb db, ICurrentUserAccessor currentUser) : ILiveActivityTokenService
{
    /// <summary>Tokens one account may hold (one per signed-in device with a running activity, so
    /// this is generous). A new registration beyond the cap replaces the oldest, like
    /// <see cref="PushService.MaxSubscriptionsPerUser"/> - every phase change fans out to all of
    /// them, so an unbounded list would let one account stall the shared worker.</summary>
    public const int MaxTokensPerUser = 10;

    public async Task SetAsync(string? token, int? sessionId)
    {
        if (string.IsNullOrEmpty(token))
        {
            await DeleteAsync(sessionId);
            return;
        }

        // Two requests of one device can race on the very first insert (token rotation right
        // after the start): the unique (user, session) index is the lock, the loser re-reads and
        // updates the winner's row.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await UpsertAsync(token, sessionId);
                return;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task UpsertAsync(string token, int? sessionId)
    {
        var now = DateTime.UtcNow;

        // A token names one activity on one device. If it is already stored under another key
        // (a row migrated from the per-user column has no session; a device that signed in again
        // has a new one), that row is this device's older registration - drop it so the activity
        // is not pushed to twice.
        var sameToken = await db.LiveActivityTokens
            .Where(t => t.Token == token && t.AuthSessionId != sessionId)
            .ToListAsync();
        db.LiveActivityTokens.RemoveRange(sameToken);

        var row = await db.LiveActivityTokens.FirstOrDefaultAsync(t => t.AuthSessionId == sessionId);
        if (row is null)
        {
            await MakeRoomForOneMoreAsync(sameToken.Count);
            db.LiveActivityTokens.Add(new LiveActivityTokenEntity
            {
                AuthUserId = currentUser.AuthUserId,
                AuthSessionId = sessionId,
                Token = token,
                UpdatedAt = now,
            });
        }
        else
        {
            row.Token = token;
            row.UpdatedAt = now;
        }
        await db.SaveChangesAsync();
    }

    private async Task MakeRoomForOneMoreAsync(int alreadyRemoved)
    {
        var count = await db.LiveActivityTokens.CountAsync() - alreadyRemoved;
        if (count < MaxTokensPerUser) return;
        var oldest = await db.LiveActivityTokens
            .OrderBy(t => t.UpdatedAt).ThenBy(t => t.Id)
            .Take(count - MaxTokensPerUser + 1)
            .ToListAsync();
        db.LiveActivityTokens.RemoveRange(oldest);
    }

    public async Task DeleteAsync(int? sessionId)
    {
        // The per-user query filter scopes this to the caller; no row = already deleted.
        await db.LiveActivityTokens.Where(t => t.AuthSessionId == sessionId).ExecuteDeleteAsync();
    }

    /// <summary>Deletes the tokens of the given (just ended) sessions - the Live Activity half of
    /// "signing out stops the pushes". Static and taking the caller's context for the same
    /// reasons as <see cref="PushService.DeleteBoundToSessionsAsync"/>, which calls it; ignores the
    /// per-user filter because a recovery login or the retention worker has no current user.</summary>
    public static async Task<int> DeleteBoundToSessionsAsync(
        StudyLifeDb db, IReadOnlyCollection<int> sessionIds, CancellationToken ct = default)
    {
        if (sessionIds.Count == 0) return 0;
        var ids = sessionIds.Select(id => (int?)id).ToList();
        return await db.LiveActivityTokens.IgnoreQueryFilters()
            .Where(t => ids.Contains(t.AuthSessionId))
            .ExecuteDeleteAsync(ct);
    }
}
