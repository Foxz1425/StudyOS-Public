// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared.CoreOnly;

namespace StudyLife.Client.Components.Classroom;

/// <summary>
/// Turns a real D7 state change at a scheduled boundary into at most one in-app reminder.
/// It never invents a boundary, never fires on first load, and never fires after a background
/// resume or after the short visible-at-boundary window has passed.
/// </summary>
internal static class ClassroomReminderPolicy
{
    internal static readonly TimeSpan BoundaryTolerance = TimeSpan.FromSeconds(1.5);
    internal static readonly TimeSpan MaxVisibleLag = TimeSpan.FromMilliseconds(4500);

    internal static ClassroomBellDecision? Decide(
        ClassClockStatus? previous,
        ClassClockStatus next,
        DateTimeOffset now,
        bool pageVisible,
        bool suppressBell,
        IReadOnlyCollection<long> notifiedBoundaries,
        TimeSpan? maxLag = null)
    {
        if (previous is null || !pageVisible || suppressBell) return null;
        if (previous.Validity != SnapshotValidity.Valid || next.Validity != SnapshotValidity.Valid) return null;
        if (previous.NextBoundary is not { } boundary) return null;
        var at = now.ToUniversalTime();
        var boundaryUtc = boundary.ToUniversalTime();
        if (at < boundaryUtc) return null;
        if (at - boundaryUtc > (maxLag ?? MaxVisibleLag)) return null;
        if (notifiedBoundaries.Contains(boundaryUtc.UtcTicks)) return null;

        var nextStartsAtBoundary = next.CurrentClass is { } started
            && (previous.CurrentClass is null
                || !string.Equals(previous.CurrentClass.ClassId, started.ClassId, StringComparison.Ordinal))
            && Math.Abs((started.StartsAt.ToUniversalTime() - boundaryUtc).TotalMilliseconds)
                <= BoundaryTolerance.TotalMilliseconds;
        if (nextStartsAtBoundary)
        {
            var fromRest = previous.Phase is ClassPhase.Break or ClassPhase.LunchBreak
                or ClassPhase.AfterSchool or ClassPhase.NoClass or ClassPhase.Unknown or ClassPhase.Expired;
            return new ClassroomBellDecision(
                ClassroomBellKinds.Start,
                boundaryUtc,
                previous.CurrentClass?.Subject ?? previous.NextClass?.Subject,
                fromRest);
        }

        if (previous.CurrentClass is { } ended
            && Math.Abs((ended.EndsAt.ToUniversalTime() - boundaryUtc).TotalMilliseconds)
                <= BoundaryTolerance.TotalMilliseconds
            && (next.CurrentClass is null
                || !string.Equals(next.CurrentClass.ClassId, ended.ClassId, StringComparison.Ordinal)))
        {
            return new ClassroomBellDecision(
                ClassroomBellKinds.End,
                boundaryUtc,
                ended.Subject,
                false);
        }

        return null;
    }
}
