// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// One original lesson occurrence in a history range as seen through the D7 unified read: either
/// a scheduled lesson of the account (also when it has no record at all → State Unregistered or
/// Timed) or an archived D5 record whose lesson was withdrawn/moved. StartsAt/EndsAt are the
/// original archived occurrence when a record exists, otherwise the current lesson times.
/// </summary>
public sealed record UnifiedFeedbackHistoryItem(
    string LessonId,
    DateOnly StudyDate,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    FeedbackLessonView View);

/// <summary>
/// Read-only history of one date range for the records page. Items are grouped by the original
/// study day (Asia/Shanghai) under the same rules as UnifiedFeedbackStats: D5 archive date when a
/// D5 record exists, session date for legacy/unregistered lessons. Legacy minutes without a
/// surviving lesson cannot be placed on a day; they are reported in UnplacedLegacy and never in
/// Items, and never in the range's confirmed minutes.
/// </summary>
public sealed record UnifiedFeedbackHistory(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<UnifiedFeedbackHistoryItem> Items,
    UnifiedFeedbackSources Sources,
    IReadOnlyList<UnplacedLegacyFeedback> UnplacedLegacy);

/// <summary>
/// Loads the unified history for the records page without writing anything. The list of lesson
/// ids is the union of (a) the account's scheduled sessions whose start falls into the range and
/// (b) D5 records whose archived start falls into the range, so withdrawn/moved lessons with a
/// stored record remain visible on their original day, and lessons without any record remain
/// visible as "unregistered" (never as 0 minutes). Every item comes from
/// <see cref="UnifiedFeedbackService.GetLessonAsync"/> so it carries the same merge result and
/// RecordSource as the single-lesson endpoint.
/// </summary>
public sealed class UnifiedFeedbackHistoryService(StudyLifeDb db, UnifiedFeedbackService unified)
{
    /// <summary>Upper bound per request; all history is reached by stepping months, never a single unbounded query.</summary>
    public const int MaxRangeDays = 370;

    public async Task<UnifiedFeedbackHistory> GetAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (accountId <= 0) throw new ArgumentOutOfRangeException(nameof(accountId));
        if (to < from) throw new ArgumentOutOfRangeException(nameof(to), "to must be on or after from");
        if (to.DayNumber - from.DayNumber + 1 > MaxRangeDays)
            throw new ArgumentOutOfRangeException(nameof(to), $"range must not exceed {MaxRangeDays} days");

        var fromWall = from.ToDateTime(TimeOnly.MinValue);
        var toWall = to.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var fromUtc = StudyTime.StartOfDayUtc(from).UtcDateTime;
        var toUtc = StudyTime.StartOfDayUtc(to.AddDays(1)).UtcDateTime;

        var lessonIds = new HashSet<string>(StringComparer.Ordinal);
        var sessionIds = await db.Sessions.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.AuthUserId == accountId && s.StartTime >= fromWall && s.StartTime < toWall)
            .Select(s => s.Id)
            .ToListAsync(ct);
        foreach (var id in sessionIds) lessonIds.Add("s:" + id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var archivedLessonIds = await db.CoreOnlyFeedbackRecords.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.AuthUserId == accountId && r.LessonStartsAtUtc >= fromUtc && r.LessonStartsAtUtc < toUtc)
            .Select(r => r.LessonId)
            .ToListAsync(ct);
        foreach (var id in archivedLessonIds)
        {
            if (!string.IsNullOrWhiteSpace(id)) lessonIds.Add(id);
        }

        var items = new List<UnifiedFeedbackHistoryItem>();
        foreach (var lessonId in lessonIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            var view = await unified.GetLessonAsync(accountId, lessonId, ct);
            if (view is null) continue;
            // The effective day comes from the stored archive when present (D5 never moves a
            // record when the timetable changes); unregistered/legacy-only lessons follow the
            // current session. This mirrors StudyTime.StudyDate(record.LessonStartsAt) in stats.
            var starts = view.Record?.LessonStartsAt ?? view.Lesson.StartsAt;
            var ends = view.Record?.LessonEndsAt ?? view.Lesson.EndsAt;
            var date = StudyTime.StudyDate(starts);
            if (date < from || date > to) continue;
            items.Add(new UnifiedFeedbackHistoryItem(lessonId, date, starts, ends, view));
        }

        items = items
            .OrderBy(i => i.StudyDate)
            .ThenBy(i => i.StartsAt)
            .ThenBy(i => i.LessonId, StringComparer.Ordinal)
            .ToList();

        var stats = await unified.GetStatsAsync(accountId, from, to, ct);
        return new UnifiedFeedbackHistory(from, to, items, stats.Sources, stats.UnplacedLegacy);
    }
}
