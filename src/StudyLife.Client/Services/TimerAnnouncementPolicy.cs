// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Services;

public enum TimerAnnouncementKind
{
    /// <summary>A focus phase began (after a break): "Focus, round 2 of 4".</summary>
    FocusStarted,

    /// <summary>A break began.</summary>
    BreakStarted,

    FiveMinutesLeft,

    OneMinuteLeft,
}

public readonly record struct TimerAnnouncement(TimerAnnouncementKind Kind, int Round, int TotalRounds);

/// <summary>
/// Decides WHAT the focus timer says to a screen reader, from the stream of ticks it already gets
/// every second (WCAG 4.1.3). Pure and clock-free so it is testable on its own: it never speaks per
/// second, only when the phase or round changes and when 5 minutes and 1 minute are left, each
/// exactly once per phase. Observing a phase for the first time (the page opened mid-phase, the
/// timer was reset or a mode was loaded) is silent: the user caused it or already knows.
/// </summary>
public sealed class TimerAnnouncementPolicy
{
    private const int FiveMinutes = 5 * 60;
    private const int OneMinute = 60;

    private (bool IsBreak, int Round)? _phase;
    private bool _warnedFiveMinutes;
    private bool _warnedOneMinute;

    /// <summary>Feeds one tick; returns what to announce (usually nothing).</summary>
    public IReadOnlyList<TimerAnnouncement> Observe(int secondsLeft, bool isBreak, int round, int totalRounds, bool isRunning)
    {
        var phase = (isBreak, round);
        if (_phase != phase)
        {
            var announceChange = isRunning && _phase is not null;
            _phase = phase;
            // A phase that starts at or under a threshold has no "left" warning for it: the phase
            // announcement itself says it.
            _warnedFiveMinutes = secondsLeft <= FiveMinutes;
            _warnedOneMinute = secondsLeft <= OneMinute;
            return announceChange
                ? [new TimerAnnouncement(isBreak ? TimerAnnouncementKind.BreakStarted : TimerAnnouncementKind.FocusStarted, round, totalRounds)]
                : [];
        }

        if (!isRunning) return [];

        var result = new List<TimerAnnouncement>(2);
        if (!_warnedFiveMinutes && secondsLeft <= FiveMinutes)
        {
            _warnedFiveMinutes = true;
            // Skipping straight to the minute mark (a reattach) must not read both warnings.
            if (secondsLeft > OneMinute)
                result.Add(new TimerAnnouncement(TimerAnnouncementKind.FiveMinutesLeft, round, totalRounds));
        }
        if (!_warnedOneMinute && secondsLeft <= OneMinute)
        {
            _warnedOneMinute = true;
            result.Add(new TimerAnnouncement(TimerAnnouncementKind.OneMinuteLeft, round, totalRounds));
        }
        return result;
    }
}
