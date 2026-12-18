// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Server.Gaokao.CoreOnly;

/// <summary>Authoritative day metadata derived from real sources for D2's TimetableSnapshot.</summary>
public sealed record SchoolDayEvidence(
    IReadOnlyList<DateOnly> CompleteDays,
    IReadOnlyDictionary<DateOnly, LunchWindow> Lunches,
    IReadOnlyDictionary<DateOnly, DateTimeOffset> Dismissals);

/// <summary>
/// D7 evidence builder for "complete school day", lunch and dismissal. It does not invent a second
/// timetable. A local day is complete only when the most recent successful automatic-scheduling
/// pass explicitly considered it (LastSuccessRunAt..LastSuccessHorizonEnd) AND the reminder
/// snapshot covers the whole Beijing natural day. Lunch (13:00–14:00) and dismissal (18:00)
/// come from the same fixed seven-period policy the scheduler enforces, and are attached only to
/// a complete day that actually has at least one class. No heuristic "long gap => lunch" is used.
/// </summary>
public static class CoreOnlySchoolDayEvidenceBuilder
{
    public static SchoolDayEvidence Build(
        EffectivePlanPolicy policy,
        PlanAutoScheduleStateEntity? autoState,
        IEnumerable<StudySessionEntity> sessions,
        DateTimeOffset coverageStart,
        DateTimeOffset coverageEnd)
    {
        if (autoState?.LastSuccessRunAt is not { } successRun
            || autoState.LastSuccessHorizonEnd is not { } horizonEnd)
        {
            return new SchoolDayEvidence([], new Dictionary<DateOnly, LunchWindow>(),
                new Dictionary<DateOnly, DateTimeOffset>());
        }

        var runDate = DateOnly.FromDateTime(successRun.Date);
        var horizonDate = DateOnly.FromDateTime(horizonEnd.Date);
        var firstDate = ClassroomTime.ShanghaiDate(coverageStart);
        if (firstDate < runDate) firstDate = runDate;
        var lastDate = horizonDate;
        var coveredEnd = coverageEnd.ToUniversalTime();
        var coveredStart = coverageStart.ToUniversalTime();

        var lunch = policy.LunchBreak;
        var dismissal = policy.LatestEnd;
        var datesWithClasses = sessions
            .GroupBy(s => DateOnly.FromDateTime(s.StartTime.Date))
            .Where(g => g.Any())
            .Select(g => g.Key)
            .ToHashSet();

        var complete = new List<DateOnly>();
        var lunches = new Dictionary<DateOnly, LunchWindow>();
        var dismissals = new Dictionary<DateOnly, DateTimeOffset>();
        for (var date = firstDate; date <= lastDate; date = date.AddDays(1))
        {
            var dayStart = ClassroomTime.ShanghaiDayStart(date);
            var nextDayStart = ClassroomTime.ShanghaiDayStart(date.AddDays(1));
            if (dayStart < coveredStart || nextDayStart > coveredEnd) continue;
            complete.Add(date);
            if (datesWithClasses.Contains(date))
            {
                lunches[date] = new LunchWindow(
                    ClassroomTime.FromShanghaiWallClock(date.ToDateTime(lunch.StartsAt)),
                    ClassroomTime.FromShanghaiWallClock(date.ToDateTime(lunch.EndsAt)));
                dismissals[date] = ClassroomTime.FromShanghaiWallClock(date.ToDateTime(dismissal));
            }
        }

        return new SchoolDayEvidence(complete, lunches, dismissals);
    }
}
