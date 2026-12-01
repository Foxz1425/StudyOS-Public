// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Services.Push;
using StudyLife.Server.Texts;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

public partial class BackgroundTaskService
{
    /// <summary>
    /// Step D (Live Activity push): runs on EVERY tick unconditionally, not gated like
    /// RunPushNotificationsAsync/RunCaptureEnrichmentAsync (see their own 30s gates) - phase
    /// transitions need to arrive promptly, otherwise the lock-screen card shows "stale" longer
    /// than necessary
    /// (staleDate grace period in LiveActivityBridge.swift, see there). The "power switch" gate
    /// is UserLiveActivityPush.CanSend - without Apns config (free tier or config missing) and
    /// without the push relay integration this is a silent no-op, TimerState/LiveActivityTokens
    /// remain untouched. Which way a push takes (relay or Apple directly) is the push layer's
    /// decision (LiveActivityDispatcher); this method only sees the outcome per device.
    ///
    /// Independently recomputes the phase-transition state machine from TimerService.Tick()
    /// (client): the device is locked/suspended in the meantime, so the client itself can no
    /// longer tick. Both sides call TimerModeCatalog.AdvancePhase (StudyLife.Shared) for the
    /// actual transition math (audit finding D5) - any deviation would make the client and
    /// server displays drift apart.
    ///
    /// Per device: every device runs its own timer (TimerStateEntity, one row per sign-in
    /// session), and each timer's phase changes go only to the Live Activity of the same device
    /// (DeviceTimers.IsSameDevice) - the iPad's timer never reaches the iPhone's lock screen.
    /// </summary>
    internal async Task RunLiveActivityPushAsync(StudyLifeDb db)
    {
        if (!LiveActivities.CanSend) return;

        // One token per device that currently has the activity (LiveActivityTokenEntity); each
        // device is pushed to and cleaned up on its own, see PushToDevicesAsync.
        var tokens = await db.LiveActivityTokens.AsNoTracking().OrderBy(t => t.Id).ToListAsync();
        if (tokens.Count == 0) return;

        // Local server time as everywhere else in the timer context (TimerStateService.GetAsync/
        // PushStateAsync in the client) - PhaseEndsAt was written in the same time base.
        var now = LocalNow;
        // Short head start for the app: while it is open it advances the phase itself and PUTs
        // the new PhaseEndsAt right at the transition (TimerService), together with its own
        // in-app chime. Acting on the very first tick after phaseEndsAt raced that PUT and could
        // add a second, alerting push on top. A few seconds stay well inside the card's 12s
        // stale grace (LiveActivityTiming.StaleGrace).
        var dueBefore = now - LiveActivityAppHeadStart;
        var dueTimers = await db.TimerState
            .Where(t => t.IsRunning && t.PhaseEndsAt != null && t.PhaseEndsAt <= dueBefore)
            .OrderBy(t => t.Id)
            .ToListAsync();
        UserSettingsEntity? settings = null;
        foreach (var timer in dueTimers)
        {
            var deviceTokens = tokens.Where(t => DeviceTimers.IsSameDevice(timer, t)).ToList();
            if (deviceTokens.Count == 0) continue; // this device has no Live Activity to keep current
            settings ??= await db.Settings.FirstOrDefaultAsync();
            await AdvanceDeviceTimerAsync(db, timer, deviceTokens, settings, now);
        }
    }

    /// <summary>
    /// One device's timer: computes the phase change(s) that happened while its app could not
    /// tick, pushes them to that device's Live Activity token(s) and adopts the new state on the
    /// device's row - run once per due device timer, so a transient failure or a concurrency
    /// conflict on one device never holds back another.
    /// </summary>
    private async Task AdvanceDeviceTimerAsync(StudyLifeDb db, TimerStateEntity state,
        IReadOnlyList<LiveActivityTokenEntity> tokens, UserSettingsEntity? settings, DateTime now)
    {
        var phaseEndsAt = state.PhaseEndsAt!.Value;
        var mode = ServerTimerModes.Resolve(state.TimerModeId, settings?.CustomTimerModes);
        if (mode == null) return; // Mode deleted/unknown - no crash, just skip the push

        var isBreak = state.IsBreak;
        var round = state.CurrentRound;
        var endsAt = phaseEndsAt;
        var complete = false;
        var modeData = new TimerModeCatalog.ModeData(mode.Id, mode.Name, mode.FocusMinutes, mode.BreakMinutes, mode.Rounds);

        // Same stepper as TimerService.Tick() (StudyLife.Shared.TimerModeCatalog.AdvancePhase):
        // also catches up on multiple entirely missed phases (e.g. if the worker tick itself was
        // delayed).
        // Bounded: a stored row from before the input clamp (TimerStateLimits) could sit years
        // in the past and would otherwise spin this loop for millions of phases (audit L12).
        // Hitting the cap means the timer is long over, so it ends like a completed one.
        var catchUpSteps = 0;
        while (now >= endsAt)
        {
            if (++catchUpSteps > TimerStateLimits.MaxCatchUpPhases) { complete = true; break; }
            var step = TimerModeCatalog.AdvancePhase(modeData, isBreak, round, endsAt);
            isBreak = step.IsBreak;
            round = step.Round;
            endsAt = step.PhaseEndsAt;
            if (step.Complete) { complete = true; break; }
        }

        if (complete)
        {
            var endState = new LiveActivityState(new DateTimeOffset(endsAt), isBreak, SecondsLeft: 0,
                PhaseTotalSeconds: 0, Round: mode.Rounds, TotalRounds: mode.Rounds);
            var adopt = await PushToDevicesAsync(db, tokens, device => LiveActivities.EndAsync(device, endState));
            // On a transient failure (Apple's sandbox environment is occasionally slow/
            // unreliable) save NOTHING - IsRunning/PhaseEndsAt stay at the old (already
            // expired) state, so the next tick (5s later) retries the same transition instead
            // of silently swallowing it.
            if (!adopt) return;
            state.IsRunning = false;
            await TrySaveTimerStateAsync(db, state);
            return;
        }

        var secondsLeft = Math.Max(0, (int)(endsAt - now).TotalSeconds);
        var phaseTotalSeconds = (isBreak ? mode.BreakMinutes : mode.FocusMinutes) * 60;
        // Every push from here is a phase change the user did not see happen in the app (it is
        // closed or suspended, see the head start above), so make it audible.
        // The same numbers twice: as text for the direct way, as key and arguments for the relay
        // way (for a break, round is the one just finished - a break keeps its round).
        var phaseMinutes = isBreak ? mode.BreakMinutes : mode.FocusMinutes;
        var alert = BuildPhaseChangeAlert(mode.Name, isBreak, round, mode.Rounds, phaseMinutes, settings?.Language);
        var announcement = BuildPhaseAnnouncement(isBreak, round, mode.Rounds, phaseMinutes);
        var endsAtOffset = new DateTimeOffset(endsAt);
        var updateState = new LiveActivityState(endsAtOffset, isBreak, secondsLeft, phaseTotalSeconds, round, mode.Rounds);
        var update = new LiveActivityUpdate(updateState, LiveActivityTiming.StaleAt(endsAtOffset), announcement, alert);
        var adoptUpdate = await PushToDevicesAsync(db, tokens, device => LiveActivities.UpdateAsync(device, update));

        // Same principle as above: only adopt the new phase state on a definitive outcome
        // (delivered OR token permanently invalid). A plain "Failed" leaves PhaseEndsAt in the
        // past - the next tick sends the same transition again instead of skipping it (observed
        // live: the card stayed frozen at 0:00 until the FOLLOWING phase expired, because the
        // failure caused the actual transition to be skipped).
        if (!adoptUpdate) return;

        state.IsBreak = isBreak;
        state.CurrentRound = round;
        state.PhaseEndsAt = endsAt;
        await TrySaveTimerStateAsync(db, state);
    }

    /// <summary>
    /// Sends one phase change of a device's timer to that device's Live Activity token(s) - one
    /// in practice, as the token is stored per device, but a legacy session-less token can sit
    /// next to the session-less timer - and deletes each token APNs reports as permanently
    /// invalid (410/BadDeviceToken directly, token_invalid through the relay - both name the
    /// activity token), so one dead token never takes the others with it. Returns
    /// whether the caller may adopt the transition on this device's timer: yes unless a send
    /// failed transiently and no token got it. The decision is per device: another device's
    /// transient failure has no say over this one, and if a transient failure hits only some
    /// tokens of the device, the others have the update, so the transition is adopted (retrying
    /// would push the same alert again). The deletes go straight to the table, not through the
    /// timer row's save, so a concurrency conflict on that row cannot swallow them. Any outcome
    /// but Delivered and TargetGone - a transient failure, an unknown fate, a push the relay
    /// provably did not deliver and no direct way took over - counts as failed: the push is
    /// idempotent and the next tick sends it again (the only retry there is).
    /// </summary>
    private static async Task<bool> PushToDevicesAsync(
        StudyLifeDb db, IReadOnlyList<LiveActivityTokenEntity> tokens, Func<LiveActivityTokenEntity, Task<DeliveryOutcome>> send)
    {
        var delivered = false;
        var failed = false;
        foreach (var device in tokens)
        {
            switch (await send(device))
            {
                case DeliveryOutcome.Delivered:
                    delivered = true;
                    break;
                case DeliveryOutcome.TargetGone:
                    var id = device.Id;
                    await db.LiveActivityTokens.Where(t => t.Id == id).ExecuteDeleteAsync();
                    break;
                default:
                    failed = true;
                    break;
            }
        }
        return delivered || !failed;
    }

    /// <summary>How long after a phase end the worker leaves the transition to a running app
    /// before pushing it itself - see RunLiveActivityPushAsync.</summary>
    internal static readonly TimeSpan LiveActivityAppHeadStart = TimeSpan.FromSeconds(3);

    /// <summary>Lock-screen alert for the phase that just began, in the user's language.</summary>
    internal static PushAlert BuildPhaseChangeAlert(string modeName, bool isBreak, int round, int totalRounds, int phaseMinutes, string? language = null)
    {
        var t = ServerText.For(language);
        return isBreak
            ? new PushAlert(t.T("liveActivity.break.title"),
                t.T("liveActivity.break.body", modeName, round, totalRounds, phaseMinutes))
            : new PushAlert(t.T("liveActivity.focus.title"),
                t.T("liveActivity.focus.body", modeName, round, totalRounds, phaseMinutes));
    }

    /// <summary>The phase change as key and numbers, for the relay way (owner decision
    /// 2026-11-30): exactly the numbers <see cref="BuildPhaseChangeAlert"/> puts into its text,
    /// without the timer mode's name.</summary>
    internal static PhaseAnnouncement BuildPhaseAnnouncement(bool isBreak, int round, int totalRounds, int phaseMinutes)
        => new(isBreak ? TimerPhase.Break : TimerPhase.Focus, round, totalRounds, phaseMinutes);

    /// <summary>
    /// Persists this tick's phase transition, treating an optimistic-concurrency conflict as
    /// "the client already moved on". The read at the top of RunLiveActivityPushAsync is
    /// separated from this write by an outbound APNs call (seconds, on an unreliable network),
    /// and web and worker are separate processes - so a user pressing pause/stop can land in
    /// between. Re-applying our computed phase on top of that would resurrect a timer the user
    /// just stopped (see TimerStateEntity.RowVersion). Dropping this tick's write costs
    /// nothing: the next tick is 5s away and recomputes the state machine from the row as it
    /// then actually stands. Deliberately no retry loop here, unlike TimerStateController -
    /// retrying would re-assert exactly the stale decision the conflict just rejected.
    /// </summary>
    private async Task TrySaveTimerStateAsync(StudyLifeDb db, TimerStateEntity state)
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Detach, don't just swallow: ExecuteAsync shares ONE DbContext across all sub-tasks
            // of a tick, so a rejected UPDATE left pending here would be replayed (and throw
            // again) inside whichever unrelated sub-task saves next.
            db.Entry(state).State = EntityState.Detached;
            _logger.LogDebug(
                "Live Activity: timer state for user {AuthUserId} changed while the APNs push was in flight - skipping this tick's update",
                _currentAuthUserId);
        }
    }
}
