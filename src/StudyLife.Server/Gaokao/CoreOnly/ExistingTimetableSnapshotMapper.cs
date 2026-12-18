// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using StudyLife.Server.Data;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Server.Gaokao.CoreOnly;

/// <summary>
/// Minimal D2 adapter over the real StudyOS tables. It does not add a second timetable: the active
/// Sessions are the occurrences, and the linked PlanLaunchTask supplies the verbatim action text.
///
/// Field mapping (see docs/core-only/D2.md for the verified baseline):
///  * ClassId = "s:{StudySessionEntity.Id}" (a stable occurrence id, never the recurrence group).
///  * StartsAt/EndsAt = StartTime/EndTime interpreted as Asia/Shanghai wall-clock, because the
///    existing API/DB stores naive local timestamps.
///  * Subject = CourseName, falling back to PlanSubject.Name, then the task's SubjectId.
///  * Teacher = only when the effective policy/legacy status is exactly "verified".
///  * TeacherCandidate/TeacherStatus prefer the effective V5 policy (the same authority as
///    StudyPlanService's overview), falling back to PlanSubject.TeacherMain/Status for a course
///    absent from the policy. Declared (usually provisional) teachers stay separate: a UI can say
///    "待核实", but no reminder or absence decision claims that teacher as confirmed.
///  * Topic = StudySessionEntity.Topic; ActionText = linked PlanLaunchTask.Instructions.
///  * Deleted sessions are simply absent: cancellation is expressed by the newer snapshot, and
///    D2 reconciliation invalidates the old events. There is no manual/cancelled flag to invent;
///    manually created or AI/auto-created sessions all participate.
///  * Version, SyncedAt, CoverageStart/End and the optional complete-day/lunch metadata come from
///    D4/D6 (the old tables have no school-day completeness marker).
/// </summary>
public static class ExistingTimetableSnapshotMapper
{
    public static TimetableSnapshot Map(
        int accountId,
        long version,
        DateTimeOffset syncedAt,
        DateTimeOffset coverageStart,
        DateTimeOffset coverageEnd,
        IEnumerable<StudySessionEntity> sessions,
        IEnumerable<PlanLaunchTaskEntity>? launchTasks = null,
        IEnumerable<PlanSubjectEntity>? subjects = null,
        IReadOnlyCollection<DateOnly>? completeDays = null,
        IReadOnlyDictionary<DateOnly, LunchWindow>? lunches = null,
        EffectivePlanPolicy? policy = null,
        IReadOnlyDictionary<DateOnly, DateTimeOffset>? dismissals = null)
    {
        var taskRows = (launchTasks ?? [])
            .Where(t => t.AuthUserId == accountId)
            .ToList();
        var taskBySession = taskRows
            .Where(t => t.SessionId is not null)
            .GroupBy(t => t.SessionId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(t => t.TaskKey, StringComparer.Ordinal).First());
        var subjectByCourse = (subjects ?? [])
            .Where(s => s.AuthUserId == accountId)
            .GroupBy(s => s.CourseId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(s => s.Id).First());

        var classes = new List<ClassOccurrence>();
        foreach (var session in sessions)
        {
            if (session.AuthUserId != accountId) continue;
            subjectByCourse.TryGetValue(session.CourseId, out var subject);
            taskBySession.TryGetValue(session.Id, out var task);
            PlanSubjectPolicy? policySubject = null;
            if (policy is not null)
            {
                var policySubjectId = policy.SubjectIdForCourseName(
                    !string.IsNullOrWhiteSpace(session.CourseName) ? session.CourseName : subject?.Name);
                if (!string.IsNullOrWhiteSpace(policySubjectId)) policySubject = policy.Subject(policySubjectId);
            }
            var subjectName = !string.IsNullOrWhiteSpace(session.CourseName)
                ? session.CourseName.Trim()
                : !string.IsNullOrWhiteSpace(subject?.Name)
                    ? subject!.Name.Trim()
                    : (task?.SubjectId ?? string.Empty).Trim();
            // The effective V5 policy is the same authority StudyPlanService uses for the
            // timetable/detail overview. Prefer its selected teacher and declared status so Today
            // and the timetable cannot show two different teachers for one course. Legacy
            // PlanSubjects values remain the fallback for courses absent from the V5 document.
            var policyTeacher = NullIfBlank(policySubject?.Teacher);
            var policyTeacherStatus = policySubject is null
                ? null
                : NullIfBlank(policy!.TeacherStatusFor(policySubject.Id));
            var teacherCandidate = policyTeacher ?? NullIfBlank(subject?.TeacherMain);
            var teacherStatus = policyTeacherStatus ?? NullIfBlank(subject?.TeacherStatus);
            var verifiedTeacher = string.Equals(teacherStatus, "verified", StringComparison.Ordinal)
                ? teacherCandidate
                : null;
            classes.Add(new ClassOccurrence(
                "s:" + session.Id.ToString(CultureInfo.InvariantCulture),
                ClassroomTime.FromShanghaiWallClock(session.StartTime),
                ClassroomTime.FromShanghaiWallClock(session.EndTime),
                subjectName,
                verifiedTeacher,
                string.IsNullOrWhiteSpace(session.Topic) ? null : session.Topic.Trim(),
                string.IsNullOrWhiteSpace(task?.Instructions) ? null : task!.Instructions.Trim(),
                teacherCandidate,
                teacherStatus));
        }

        LunchWindow? LunchFor(DateOnly date) =>
            lunches is not null && lunches.TryGetValue(date, out var lunch) ? lunch : null;
        DateTimeOffset? DismissalFor(DateOnly date) =>
            dismissals is not null && dismissals.TryGetValue(date, out var dismissal) ? dismissal : null;

        var days = new SortedDictionary<DateOnly, TimetableDay>();
        if (completeDays is not null)
        {
            foreach (var date in completeDays)
                days[date] = new TimetableDay(date, true, LunchFor(date), DismissalFor(date));
        }
        if (lunches is not null)
        {
            foreach (var pair in lunches)
            {
                if (!days.ContainsKey(pair.Key))
                    days[pair.Key] = new TimetableDay(pair.Key, false, pair.Value, DismissalFor(pair.Key));
            }
        }
        if (dismissals is not null)
        {
            foreach (var pair in dismissals)
            {
                if (!days.ContainsKey(pair.Key))
                    days[pair.Key] = new TimetableDay(pair.Key, false, LunchFor(pair.Key), pair.Value);
            }
        }

        return new TimetableSnapshot(
            accountId,
            version,
            syncedAt,
            coverageStart,
            coverageEnd,
            classes,
            days.Values.ToList());
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
