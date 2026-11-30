// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>
/// The /api/timerstate domain operations: reading the caller's timer and the list of all device
/// timers, the fire-and-forget state push with its out-of-order rejection and
/// optimistic-concurrency retry, and the app-only live-activity token registration (stored per
/// device by <see cref="LiveActivityTokenService"/>). Every device (sign-in session) has its own
/// timer; which row a caller gets is decided by <see cref="DeviceTimers"/>.
/// <see cref="TimerStateController"/> keeps only route binding.
/// </summary>
public interface ITimerStateService
{
    /// <param name="sessionId">The sign-in session (= device) making the call: it reads its own
    /// timer. Null for a credential that is not a session: it reads the representative timer.</param>
    Task<TimerStateDto> GetAsync(int? sessionId);

    /// <summary>Every timer of the user, one per device, in representative order.</summary>
    Task<List<DeviceTimerStateDto>> ListAsync(int? sessionId);

    /// <param name="sessionId">As for <see cref="GetAsync"/>: a device writes its own timer, any
    /// other credential the representative one.</param>
    Task<TimerStateDto> SaveAsync(TimerStateDto dto, int? sessionId);

    /// <param name="sessionId">The sign-in session (= device) making the call; the token is
    /// stored for that device only (see <see cref="LiveActivityTokenEntity"/>). Null for a
    /// credential that is not a session.</param>
    Task<ServiceResult> SetLiveActivityPushTokenAsync(LiveActivityPushTokenDto dto, int? sessionId);

    /// <summary>Deletes the Live Activity push token of the calling device - and only that one
    /// (idempotent) - the explicit deletion path for "activity ended" and for sign-out.</summary>
    Task<ServiceResult> DeleteLiveActivityPushTokenAsync(int? sessionId);
}

public class TimerStateService(StudyLifeDb db, WebhooksProxyClient webhooks, ICurrentUserAccessor currentUser,
    ILiveActivityTokenService liveActivityTokens) : ITimerStateService
{
    /// <summary>
    /// How many times a write here is re-applied on top of a concurrently changed row before
    /// giving up - see SaveWithReloadAsync. Three is plenty for the only real contenders
    /// (BackgroundTaskService.RunLiveActivityPushAsync, which writes a device's row at most once
    /// per 5s tick and backs off on its own conflict, and a second device taking over the
    /// session-less row at the same moment); a higher number would only ever matter against a
    /// writer that is hammering the row faster than we can re-read it, which is not a shape any
    /// caller of this endpoint has.
    /// </summary>
    private const int MaxConcurrencyRetries = 3;

    public async Task<TimerStateDto> GetAsync(int? sessionId)
    {
        var entity = await DeviceTimers.FindForCallerAsync(db, sessionId)
            ?? new TimerStateEntity();
        var dto = ToDto(entity);
        // Server clock as the shared reference for the remaining-time display on other
        // devices (see TimerStateDto.ServerNow) - DateTime.Now like everywhere else (TZ=Europe/Berlin).
        dto.ServerNow = DateTime.Now;
        return dto;
    }

    public async Task<List<DeviceTimerStateDto>> ListAsync(int? sessionId)
    {
        var rows = await db.TimerState.AsNoTracking().InRepresentativeOrder().ToListAsync();
        var now = DateTime.Now;
        return rows.Select(e =>
        {
            var dto = new DeviceTimerStateDto
            {
                Id = e.Id,
                IsCurrentDevice = sessionId is not null && e.AuthSessionId == sessionId,
                IsSignedInDevice = e.AuthSessionId is not null,
                ServerNow = now,
            };
            CopyState(e, dto);
            return dto;
        }).ToList();
    }

    /// <summary>
    /// Best effort, last-write-wins by default: no server-side plausibility check between the
    /// fields, and a stale push (see TrySaveAsync) is silently dropped rather than rejected.
    ///
    /// "Last-write-wins" is what the optimistic-concurrency retry below preserves rather than
    /// replaces (see TimerStateEntity.RowVersion): a conflicting write from the worker means
    /// this request read the row before the worker's update landed, so the row is re-read and
    /// THIS push is applied on top of it - the client's own start/pause/stop is exactly the
    /// intent that should win over a phase the worker computed from the older state. A 409
    /// would be useless here for the same reason spelled out for the sequence check below:
    /// TimerService fires this PUT unawaited, there is no interactive caller to retry.
    /// </summary>
    public async Task<TimerStateDto> SaveAsync(TimerStateDto dto, int? sessionId)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (await TrySaveAsync(dto, sessionId, attempt) is { } result) return result;
        }
    }

    /// <summary>One attempt of <see cref="SaveAsync"/>; null means "the row changed underneath us,
    /// call again". Split out so the whole read-modify-write (including which row is the caller's,
    /// the sequence check and the wasRunning edge detection, all of which must be judged against
    /// the rows as they ACTUALLY stand) is what gets retried, not just the SaveChangesAsync call.</summary>
    private async Task<TimerStateDto?> TrySaveAsync(TimerStateDto dto, int? sessionId, int attempt)
    {
        var entity = await DeviceTimers.GetOrCreateForCallerAsync(db, sessionId);
        var wasRunning = entity.IsRunning;

        // Sequence-based out-of-order rejection (audit S6): TimerService fires this PUT
        // unawaited on every transition, so two rapid transitions can arrive reversed on the
        // wire. A PRESENT ClientSequence smaller than the last one we accepted means this PUT
        // is the OLDER of the two - drop it and hand back the row as it currently stands. This
        // deliberately returns 200 with the current state instead of 409: unlike the settings
        // conflict path (audit S4/S5), there is no interactive caller here to retry against -
        // TimerService's push is fire-and-forget - so a 409 would just be an error nobody looks
        // at. Returning the current row instead is actually MORE useful to a caller like the
        // remote-timer banner (Focus.razor), which polls this same GET/PUT shape and can treat
        // any response uniformly. A MISSING ClientSequence is unconditionally accepted (plain
        // last-write-wins, exactly the behavior before this field existed) - needed for Home
        // Assistant and any other pusher that doesn't know about sequence numbers.
        if (dto.ClientSequence is { } incomingSeq
            && entity.LastClientSequence is { } storedSeq
            && incomingSeq < storedSeq)
        {
            return ToDto(entity);
        }

        // Dangling SessionId (e.g. the session was just deleted while the timer kept running) is
        // silently nulled rather than rejected with 400 - this is the high-frequency, fire-and-
        // forget timer sync path (see the SaveAsync doc comment above), and a hard failure here
        // would just break the timer push for no one to retry.
        entity.SessionId = dto.SessionId is { } studySessionId && await db.Sessions.AnyAsync(s => s.Id == studySessionId)
            ? dto.SessionId
            : null;
        entity.IsRunning = dto.IsRunning;
        entity.IsBreak = dto.IsBreak;
        entity.CurrentRound = TimerStateLimits.ClampRound(dto.CurrentRound);
        entity.TimerModeId = dto.TimerModeId;
        // Rebase the deadline onto the server clock when the writer told us its own clock:
        // the other devices compute "remaining" against ServerNow (see GetAsync), so a writer
        // whose clock runs a few seconds ahead used to make their banner start above the full
        // length.
        var now = DateTime.Now;
        entity.PhaseEndsAt = TimerStateLimits.ClampPhaseEnd(
            dto.PhaseEndsAt is { } endsAt && dto.ClientNow is { } clientNow
                ? now + (endsAt - clientNow)
                : dto.PhaseEndsAt,
            now);
        entity.UpdatedAt = now;
        if (dto.ClientSequence is { } newSeq) entity.LastClientSequence = newSeq;
        // The out-of-order check above must have left the stored sequence monotonic.
        Debug.Assert(dto.ClientSequence is null || entity.LastClientSequence == dto.ClientSequence,
            "an accepted push must become the latest client sequence");
        Debug.Assert(entity.SessionId is null || entity.SessionId == dto.SessionId, "only the pushed session id can be stored");
        if (!await SaveWithReloadAsync(attempt)) return null;

        // Fire-and-forget with CancellationToken.None, deliberately NOT the request's own `ct`:
        // this call must outlive the request (a slow/unreachable studylife-webhooks must never
        // add latency to the timer's own high-frequency, latency-sensitive push path), and
        // HttpContext.RequestAborted is not safe for detached work - it can fire the moment the
        // response completes, which would abort an in-flight webhook delivery for no reason.
        // PublishEventAsync itself never throws (see WebhooksProxyClient), so there is no
        // unobserved-exception risk in not awaiting this.
        if (!wasRunning && entity.IsRunning)
        {
            _ = webhooks.PublishEventAsync(currentUser.AuthUserId, WebhookEventTypes.TimerStarted,
                new { sessionId = entity.SessionId }, CancellationToken.None);
        }
        else if (wasRunning && !entity.IsRunning)
        {
            _ = webhooks.PublishEventAsync(currentUser.AuthUserId, WebhookEventTypes.TimerEnded,
                new { sessionId = entity.SessionId }, CancellationToken.None);
        }

        return ToDto(entity);
    }

    /// <summary>Deliberately a SEPARATE operation instead of a field on TimerStateDto/SaveAsync():
    /// the normal state push from TimerService (start/pause/stop, runs on every platform incl.
    /// web) doesn't know about this app-only field and would otherwise overwrite it with null on
    /// every call. Only invoked by the app with the push entitlement (paid profile).</summary>
    public async Task<ServiceResult> SetLiveActivityPushTokenAsync(LiveActivityPushTokenDto dto, int? sessionId)
    {
        // The token ends up in the APNs request path (ApnsSender), so it gets the same shape
        // check as a device token (audit L6). Null/empty stays the "activity ended" clear.
        var token = string.IsNullOrEmpty(dto.Token) ? null : dto.Token;
        if (token is not null && !PushService.IsValidApnsToken(token))
            return ServiceResult.Invalid("Invalid Live Activity push token.");

        // Stored per device in its own table, no longer on the timer row: the worker's write to
        // that row (phase advance) cannot race a registration any more, so the retry-and-reload
        // dance this method used to need is gone with the shared column.
        await liveActivityTokens.SetAsync(token, sessionId);
        return ServiceResult.Success();
    }

    public async Task<ServiceResult> DeleteLiveActivityPushTokenAsync(int? sessionId)
    {
        await liveActivityTokens.DeleteAsync(sessionId);
        return ServiceResult.Success();
    }

    /// <summary>
    /// Saves the pending change and reports whether the caller may keep its result: false means
    /// another writer got the row first, the conflicting entries were reloaded, and the caller
    /// should re-apply its change on top of the fresh row. The final attempt deliberately lets
    /// DbUpdateConcurrencyException escape to the ProblemDetails handler (500) instead of
    /// pretending the write succeeded - silently dropping a start/stop would leave the client
    /// and the server disagreeing about whether the timer is running, which is exactly the bug
    /// class this token exists to catch.
    /// </summary>
    private async Task<bool> SaveWithReloadAsync(int attempt)
    {
        // The final attempt rethrows instead of returning false, so the retry loops are bounded.
        Debug.Assert(attempt is >= 0 and <= MaxConcurrencyRetries, "concurrency retries must stay bounded");
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (attempt < MaxConcurrencyRetries)
        {
            // Re-reading via the DbSet would NOT refresh anything: EF's identity resolution
            // keeps the already-tracked instance's values, so the stale row would be re-applied
            // unchanged and conflict again. ReloadAsync is what actually replaces current AND
            // original values with the database's (or detaches the entry if the row is gone -
            // GetOrCreateAsync then simply inserts a new one on the next attempt).
            foreach (var entry in ex.Entries) await entry.ReloadAsync();
            return false;
        }
    }

    private static TimerStateDto ToDto(TimerStateEntity e)
    {
        var dto = new TimerStateDto();
        CopyState(e, dto);
        return dto;
    }

    private static void CopyState(TimerStateEntity e, TimerStateDto dto)
    {
        dto.SessionId = e.SessionId;
        dto.IsRunning = e.IsRunning;
        dto.IsBreak = e.IsBreak;
        dto.CurrentRound = e.CurrentRound;
        dto.TimerModeId = e.TimerModeId;
        dto.PhaseEndsAt = e.PhaseEndsAt;
        dto.UpdatedAt = e.UpdatedAt;
        dto.ClientSequence = e.LastClientSequence;
    }
}
