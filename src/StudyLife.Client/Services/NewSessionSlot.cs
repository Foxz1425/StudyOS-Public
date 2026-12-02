// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Models;

namespace StudyLife.Client.Services;

/// <summary>
/// The start the "New session" button proposes. Clicking the grid picks a start by position;
/// the button has no position, so the slot is chosen from what the person is looking at: the next
/// full hour today when today is on screen, otherwise 09:00 on the first visible day that is not in
/// the past - and never a time that overlaps an existing session (the dialog refuses an overlap, so
/// proposing one would only produce an error on the first Save).
/// </summary>
public static class NewSessionSlot
{
    /// <summary>The length of a new session, as in the grid-click flow.</summary>
    public static readonly TimeSpan Length = TimeSpan.FromHours(1);

    /// <summary>The hour proposed on a future day.</summary>
    public const int FutureDayHour = 9;

    public static DateTime Default(DateTime now, IReadOnlyList<DateTime> visibleDays, IEnumerable<StudySession> sessions)
    {
        var today = now.Date;
        var day = visibleDays.Select(d => d.Date).Where(d => d >= today).DefaultIfEmpty(today).Min();
        var start = day == today
            ? new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(1)
            : day.AddHours(FutureDayHour);

        var taken = sessions.OrderBy(s => s.StartTime).ToList();
        // At most one jump per existing session: each jump lands on the end of the one it overlapped.
        for (var i = 0; i <= taken.Count; i++)
        {
            var end = start + Length;
            var overlapping = taken.FirstOrDefault(s => s.StartTime < end && s.EndTime > start);
            if (overlapping is null) break;
            start = overlapping.EndTime;
        }
        return start;
    }
}
