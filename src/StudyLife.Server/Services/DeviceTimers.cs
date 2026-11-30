// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Services;

/// <summary>
/// The one place that knows which focus timer row belongs to whom (<see cref="TimerStateEntity"/>,
/// one row per device): a signed-in device (its sign-in session) has its own row, and a caller
/// that is not a session - an add-on's API key - gets the user's <b>representative</b> timer.
/// <see cref="TimerStateService"/> (the endpoints), the worker's Live Activity step and the
/// session-ending operations (<see cref="SessionBoundDeviceData"/>) all go through it, so no second
/// copy of either rule can drift.
///
/// The device key is the same as for the Live Activity tokens (<see cref="LiveActivityTokenEntity"/>):
/// the sign-in session id, null for "no session". All queries run under the per-user query filter.
/// </summary>
public static class DeviceTimers
{
    /// <summary>
    /// The representative-timer rule, as an ordering (first row wins): the most recently active
    /// RUNNING timer; if none runs, the most recently changed one. "Active" is the last write by
    /// a caller (<see cref="TimerStateEntity.UpdatedAt"/>) - the worker's phase advances do not
    /// count, they are not something the user did. Id breaks a tie deterministically.
    /// </summary>
    public static IOrderedQueryable<TimerStateEntity> InRepresentativeOrder(this IQueryable<TimerStateEntity> rows) =>
        rows.OrderByDescending(t => t.IsRunning)
            .ThenByDescending(t => t.UpdatedAt)
            .ThenByDescending(t => t.Id);

    /// <summary>The timer row of the device behind <paramref name="sessionId"/> (null = the
    /// session-less "unknown device" row).</summary>
    public static IQueryable<TimerStateEntity> OfDevice(this IQueryable<TimerStateEntity> rows, int? sessionId) =>
        rows.Where(t => t.AuthSessionId == sessionId);

    /// <summary>Whether <paramref name="token"/> is the Live Activity of the device that runs
    /// <paramref name="timer"/> - the worker pushes a timer's phase changes to these tokens only.</summary>
    public static bool IsSameDevice(TimerStateEntity timer, LiveActivityTokenEntity token) =>
        timer.AuthSessionId == token.AuthSessionId;

    /// <summary>
    /// The row a caller reads: a session's own device row, or - for a credential that is not a
    /// session - the representative row. Null when there is none (the caller answers with an
    /// idle default).
    /// </summary>
    public static Task<TimerStateEntity?> FindForCallerAsync(StudyLifeDb db, int? sessionId) =>
        sessionId is { } device
            ? db.TimerState.OfDevice(device).FirstOrDefaultAsync()
            : db.TimerState.InRepresentativeOrder().FirstOrDefaultAsync();

    /// <summary>
    /// The row a caller writes, created if needed (tracked; the caller saves its change).
    /// <list type="bullet">
    /// <item>A session writes its own device row. On the device's very first write it takes over
    /// the session-less row if one exists - the per-user row from before the per-device timers, or
    /// an add-on's timer from a time without any device timer - so the first device after the
    /// upgrade continues exactly where the single row stood, and that row cannot linger as a
    /// second, orphaned "running" timer. The taken-over row's client sequence is forgotten: it was
    /// another writer's, and this device's own sequence numbers start fresh.</item>
    /// <item>Any other caller writes the representative row - the same one it reads - so an add-on
    /// that shows "the" timer also pauses or stops that one, as it did with the single row. Only
    /// when the user has no timer at all is a session-less row created.</item>
    /// </list>
    /// A new row is inserted right away (empty, like EntityUpsertHelper): the unique indexes are the
    /// lock against two first writes racing, and the loser re-reads the winner's row.
    /// </summary>
    public static async Task<TimerStateEntity> GetOrCreateForCallerAsync(StudyLifeDb db, int? sessionId)
    {
        if (await FindForCallerAsync(db, sessionId) is { } existing) return existing;

        if (sessionId is not null && await db.TimerState.OfDevice(null).FirstOrDefaultAsync() is { } sessionless)
        {
            sessionless.AuthSessionId = sessionId;
            sessionless.LastClientSequence = null;
            return sessionless;
        }

        var created = new TimerStateEntity { AuthSessionId = sessionId };
        db.TimerState.Add(created);
        try
        {
            await db.SaveChangesAsync();
            return created;
        }
        catch (DbUpdateException)
        {
            db.Entry(created).State = EntityState.Detached;
            return await FindForCallerAsync(db, sessionId)
                ?? throw new InvalidOperationException("Could not read or create the device's timer row.");
        }
    }

    /// <summary>Deletes the timer rows of the given (just ended) sessions - the timer half of
    /// "signing out removes the device's data". Static and taking the caller's context like
    /// <see cref="PushService.DeleteBoundToSessionsAsync"/>; ignores the per-user filter because a
    /// recovery login or the retention worker has no current user.</summary>
    public static async Task<int> DeleteBoundToSessionsAsync(
        StudyLifeDb db, IReadOnlyCollection<int> sessionIds, CancellationToken ct = default)
    {
        if (sessionIds.Count == 0) return 0;
        var ids = sessionIds.Select(id => (int?)id).ToList();
        return await db.TimerState.IgnoreQueryFilters()
            .Where(t => ids.Contains(t.AuthSessionId))
            .ExecuteDeleteAsync(ct);
    }
}
