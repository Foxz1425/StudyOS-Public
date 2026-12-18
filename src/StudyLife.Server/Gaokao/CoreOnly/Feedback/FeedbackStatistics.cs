// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>Beijing study-day semantics: dates are derived from the original lesson's absolute
/// start, weeks run Monday through Sunday, and all instants are displayed/grouped in
/// Asia/Shanghai. China has had no DST since 1991; the fallback fixed +08:00 zone covers hosts
/// where Windows/ICU has no "Asia/Shanghai" mapping.</summary>
public static class StudyTime
{
    private static readonly TimeZoneInfo BeijingZone = ResolveBeijingZone();

    public static TimeZoneInfo Beijing => BeijingZone;

    public static DateOnly StudyDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, BeijingZone).DateTime);

    public static DateOnly MondayOf(DateOnly date) =>
        date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    public static DateTimeOffset StartOfDayUtc(DateOnly date)
    {
        var wall = date.ToDateTime(TimeOnly.MinValue);
        var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), BeijingZone);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    /// <summary>Legacy StudyOS rows store floating local wall-clock times (no offset). The
    /// student's study day is Beijing time, so the adapter interprets those wall-clock values
    /// as Asia/Shanghai local time.</summary>
    public static DateTimeOffset FromBeijingWallClock(DateTime value)
    {
        var wall = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, BeijingZone.GetUtcOffset(wall));
    }

    private static TimeZoneInfo ResolveBeijingZone()
    {
        foreach (var id in new[] { "Asia/Shanghai", "China Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("Asia/Shanghai", TimeSpan.FromHours(8), "Asia/Shanghai", "CST");
    }
}

/// <summary>Pure statistics over already-saved confirmed minutes. No timers, planned minutes or
/// knowledge progress are read here; a record's stored minutes are summed as-is, once per
/// original lesson occurrence.</summary>
public static class FeedbackStatistics
{
    public static FeedbackStats Build(IEnumerable<FeedbackRecord> records, DateOnly from, DateOnly to)
    {
        if (to < from)
            throw new ArgumentOutOfRangeException(nameof(to), "to must be on or after from");

        // One record per original lesson occurrence: if a store ever returns more than one row
        // for the same account+lesson, the newest revision wins, so minutes cannot be counted
        // twice by a repeated query or a retry.
        var latestByLesson = new Dictionary<(int AccountId, string LessonId), FeedbackRecord>();
        foreach (var record in records)
        {
            if (string.IsNullOrWhiteSpace(record.LessonId)) continue;
            var key = (record.AccountId, record.LessonId);
            if (!latestByLesson.TryGetValue(key, out var current)
                || record.Revision > current.Revision
                || (record.Revision == current.Revision && record.UpdatedAt > current.UpdatedAt))
            {
                latestByLesson[key] = record;
            }
        }

        var inRange = latestByLesson.Values
            .Where(r => r.ActualMinutes is not null)
            .Where(r =>
            {
                var date = StudyTime.StudyDate(r.LessonStartsAt);
                return date >= from && date <= to;
            })
            .ToList();

        var days = new List<FeedbackDayStats>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var rows = inRange.Where(r => StudyTime.StudyDate(r.LessonStartsAt) == date).ToList();
            days.Add(new FeedbackDayStats(
                date,
                rows.Sum(r => r.ActualMinutes ?? 0),
                rows.Count,
                rows.Count(r => (r.ActualMinutes ?? 0) > 0),
                BuildSubjects(rows)));
        }

        var weeks = new List<FeedbackWeekStats>();
        for (var weekStart = StudyTime.MondayOf(from); weekStart <= to; weekStart = weekStart.AddDays(7))
        {
            var weekEnd = weekStart.AddDays(6);
            var rows = inRange.Where(r =>
            {
                var date = StudyTime.StudyDate(r.LessonStartsAt);
                return date >= weekStart && date <= weekEnd && date >= from && date <= to;
            }).ToList();
            weeks.Add(new FeedbackWeekStats(
                weekStart,
                weekEnd,
                rows.Sum(r => r.ActualMinutes ?? 0),
                rows.Count,
                rows.Count(r => (r.ActualMinutes ?? 0) > 0),
                BuildSubjects(rows)));
        }

        return new FeedbackStats(
            from,
            to,
            inRange.Sum(r => r.ActualMinutes ?? 0),
            inRange.Count,
            inRange.Count(r => (r.ActualMinutes ?? 0) > 0),
            days,
            weeks);
    }

    private static IReadOnlyList<FeedbackSubjectStats> BuildSubjects(IReadOnlyList<FeedbackRecord> rows) =>
        rows
            .GroupBy(r => string.IsNullOrWhiteSpace(r.SubjectId) ? "unknown" : r.SubjectId, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new FeedbackSubjectStats(
                g.Key,
                g.Sum(r => r.ActualMinutes ?? 0),
                g.Count()))
            .ToList();
}
