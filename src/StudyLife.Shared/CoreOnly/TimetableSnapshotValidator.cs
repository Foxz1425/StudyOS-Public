// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared.CoreOnly;

/// <summary>
/// Normalizes and validates a snapshot without touching any store.
/// Fatal problems (missing ids/subjects, invalid intervals, overlaps, conflicting duplicate ids,
/// conflicting day metadata) invalidate the whole snapshot so the clock never makes up facts from
/// broken input. Exact duplicates are collapsed; an unusable optional lunch marker is ignored.
/// </summary>
public static class TimetableSnapshotValidator
{
    public static SnapshotValidation Validate(TimetableSnapshot? snapshot)
    {
        var issues = new List<TimetableIssue>();
        if (snapshot is null)
        {
            issues.Add(new TimetableIssue(
                TimetableIssueCode.SnapshotMissing, true, null, "No effective timetable snapshot."));
            return new SnapshotValidation(null, false, issues);
        }

        var fatal = false;
        void Add(TimetableIssueCode code, bool isFatal, string? classId = null, string? detail = null)
        {
            issues.Add(new TimetableIssue(code, isFatal, classId, detail));
            fatal |= isFatal;
        }

        if (snapshot.AccountId <= 0) Add(TimetableIssueCode.InvalidAccountId, true);
        if (snapshot.Version < 0) Add(TimetableIssueCode.InvalidVersion, true);

        var coverageStart = snapshot.CoverageStart.ToUniversalTime();
        var coverageEnd = snapshot.CoverageEnd.ToUniversalTime();
        if (coverageStart >= coverageEnd) Add(TimetableIssueCode.InvalidCoverage, true);

        var byId = new Dictionary<string, ClassOccurrence>(StringComparer.Ordinal);
        var classes = new List<ClassOccurrence>();
        foreach (var raw in snapshot.Classes ?? [])
        {
            if (raw is null)
            {
                Add(TimetableIssueCode.InvalidClassRecord, true);
                continue;
            }

            var id = (raw.ClassId ?? string.Empty).Trim();
            var item = new ClassOccurrence(
                id,
                raw.StartsAt.ToUniversalTime(),
                raw.EndsAt.ToUniversalTime(),
                (raw.Subject ?? string.Empty).Trim(),
                NullIfBlank(raw.Teacher),
                NullIfBlank(raw.Topic),
                NullIfBlank(raw.ActionText),
                NullIfBlank(raw.TeacherCandidate),
                NullIfBlank(raw.TeacherStatus));

            var invalid = false;
            if (id.Length == 0)
            {
                Add(TimetableIssueCode.MissingClassId, true);
                invalid = true;
            }
            if (item.Subject.Length == 0)
            {
                Add(TimetableIssueCode.MissingSubject, true, id);
                invalid = true;
            }
            if (item.StartsAt >= item.EndsAt)
            {
                Add(TimetableIssueCode.InvalidClassInterval, true, id);
                invalid = true;
            }
            if (item.StartsAt < coverageStart || item.EndsAt > coverageEnd)
            {
                Add(TimetableIssueCode.ClassOutsideCoverage, true, id);
                invalid = true;
            }

            if (id.Length > 0)
            {
                if (byId.TryGetValue(id, out var first))
                {
                    if (first == item)
                    {
                        Add(TimetableIssueCode.DuplicateClassCollapsed, false, id);
                        continue;
                    }
                    Add(TimetableIssueCode.ConflictingClassId, true, id);
                    invalid = true;
                }
                else
                {
                    byId[id] = item;
                }
            }

            if (!invalid) classes.Add(item);
        }

        classes = classes
            .OrderBy(c => c.StartsAt)
            .ThenBy(c => c.EndsAt)
            .ThenBy(c => c.ClassId, StringComparer.Ordinal)
            .ToList();
        for (var i = 1; i < classes.Count; i++)
        {
            var previous = classes[i - 1];
            var current = classes[i];
            if (current.StartsAt < previous.EndsAt)
            {
                Add(
                    TimetableIssueCode.OverlappingClasses,
                    true,
                    current.ClassId,
                    $"Overlaps {previous.ClassId}.");
            }
        }

        var daysByDate = new Dictionary<DateOnly, TimetableDay>();
        foreach (var raw in snapshot.Days ?? [])
        {
            if (raw is null)
            {
                Add(TimetableIssueCode.InvalidDayRecord, true);
                continue;
            }

            var lunch = raw.Lunch is null
                ? null
                : new LunchWindow(raw.Lunch.StartsAt.ToUniversalTime(), raw.Lunch.EndsAt.ToUniversalTime());
            var dismissal = raw.DismissalAt?.ToUniversalTime();
            var item = new TimetableDay(raw.Date, raw.IsComplete, lunch, dismissal);
            if (daysByDate.TryGetValue(item.Date, out var first))
            {
                if (first == item)
                {
                    Add(TimetableIssueCode.DuplicateDayCollapsed, false);
                    continue;
                }
                Add(TimetableIssueCode.ConflictingDay, true);
                continue;
            }

            daysByDate[item.Date] = item;
        }

        var days = new List<TimetableDay>(daysByDate.Count);
        foreach (var day in daysByDate.Values.OrderBy(d => d.Date))
        {
            var normalizedLunch = day.Lunch;
            if (normalizedLunch is not null)
            {
                var validLunch = normalizedLunch.StartsAt < normalizedLunch.EndsAt
                    && ClassroomTime.ShanghaiDate(normalizedLunch.StartsAt) == day.Date
                    && ClassroomTime.ShanghaiDate(normalizedLunch.EndsAt) == day.Date
                    && !classes.Any(c => c.StartsAt < normalizedLunch.EndsAt && c.EndsAt > normalizedLunch.StartsAt);
                if (!validLunch)
                {
                    Add(
                        TimetableIssueCode.InvalidDayLunchMarker,
                        false,
                        null,
                        $"Ignored unusable lunch marker for {day.Date:yyyy-MM-dd}.");
                    normalizedLunch = null;
                }
            }

            var normalizedDismissal = day.DismissalAt;
            if (normalizedDismissal is not null)
            {
                var validDismissal = ClassroomTime.ShanghaiDate(normalizedDismissal.Value) == day.Date
                    && !classes.Any(c => c.StartsAt < normalizedDismissal.Value
                                         && c.EndsAt > normalizedDismissal.Value);
                if (!validDismissal)
                {
                    Add(
                        TimetableIssueCode.InvalidDayDismissal,
                        false,
                        null,
                        $"Ignored unusable dismissal time for {day.Date:yyyy-MM-dd}.");
                    normalizedDismissal = null;
                }
            }

            var complete = day.IsComplete;
            if (complete)
            {
                var dayStart = ClassroomTime.ShanghaiDayStart(day.Date);
                var nextDayStart = ClassroomTime.ShanghaiDayStart(day.Date.AddDays(1));
                if (dayStart < coverageStart || nextDayStart > coverageEnd)
                {
                    Add(
                        TimetableIssueCode.DayCompletenessNotCovered,
                        false,
                        null,
                        $"Completeness for {day.Date:yyyy-MM-dd} is not covered by the whole local day.");
                    complete = false;
                }
            }

            days.Add(new TimetableDay(day.Date, complete, normalizedLunch, normalizedDismissal));
        }

        var normalized = new TimetableSnapshot(
            snapshot.AccountId,
            snapshot.Version,
            snapshot.SyncedAt.ToUniversalTime(),
            coverageStart,
            coverageEnd,
            classes,
            days);
        return new SnapshotValidation(normalized, !fatal, issues);
    }

    private static string? NullIfBlank(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim();
    }
}
