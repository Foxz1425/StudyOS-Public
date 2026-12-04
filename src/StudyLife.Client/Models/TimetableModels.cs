// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Models;

/// <summary>The real state of one timetable entry. Never invented: Done/Running/Partial come
/// from the study task record (session completion, server-side run anchor, recorded minutes),
/// Past only says the scheduled slot is over without a record.</summary>
public enum TimetableTaskState
{
    Pending,
    Running,
    Partial,
    Done,
    Past,
}

/// <summary>One row of the mobile timetable: the scheduled session plus, when the day's study
/// plan has loaded, the task record behind it.</summary>
public sealed record TimetableTaskView(
    StudySession Session,
    StudyDayTaskDto? Detail,
    TimetableTaskState State,
    int PlannedMinutes)
{
    public string Subject => Session.CourseName;

    /// <summary>The full task name as the schedule stores it. Never shortened for display.</summary>
    public string Title => string.IsNullOrWhiteSpace(Session.Topic) ? Subject : Session.Topic!;

    public int? ActualMinutes => Detail?.ActualMinutes;
}

/// <summary>One day of the mobile timetable (seven of these make the week view).</summary>
public sealed record TimetableDayView(DateTime Date, IReadOnlyList<TimetableTaskView> Tasks)
{
    public int PlannedMinutes => Tasks.Sum(t => t.PlannedMinutes);

    public bool IsEmpty => Tasks.Count == 0;
}

/// <summary>Join of the real schedule (sessions) and the real study record (study-plan day).
/// Kept pure so the phone rules can be tested without a browser.</summary>
public static class TimetableBuilder
{
    public static TimetableDayView BuildDay(
        DateTime date, IEnumerable<StudySession> sessions, StudyDayDto? studyDay, DateTime now)
    {
        var details = studyDay?.Tasks
            .Where(t => t.SessionId > 0)
            .GroupBy(t => t.SessionId)
            .ToDictionary(g => g.Key, g => g.First())
            ?? new Dictionary<int, StudyDayTaskDto>();

        var tasks = sessions
            .Where(s => s.StartTime.Date == date.Date)
            .OrderBy(s => s.StartTime)
            .Select(session =>
            {
                details.TryGetValue(session.Id, out var detail);
                var planned = detail?.PlannedMinutes ?? (int)(session.EndTime - session.StartTime).TotalMinutes;
                return new TimetableTaskView(session, detail, ResolveState(session, detail, now), planned);
            })
            .ToList();

        return new TimetableDayView(date.Date, tasks);
    }

    public static TimetableTaskState ResolveState(StudySession session, StudyDayTaskDto? detail, DateTime now)
    {
        if (detail?.RunStartedAt is not null) return TimetableTaskState.Running;
        if (session.IsCompleted || detail?.IsCompleted == true) return TimetableTaskState.Done;
        if (detail?.ActualMinutes is > 0) return TimetableTaskState.Partial;
        if (session.EndTime <= now) return TimetableTaskState.Past;
        return TimetableTaskState.Pending;
    }
}

/// <summary>Presentation strings shared by the agenda row, the week summary and the detail
/// sheet, so the same state never reads two different ways on one screen.</summary>
public static class TimetableText
{
    public static string Duration(I18nText.CalendarText text, int minutes)
    {
        if (minutes < 0) minutes = 0;
        if (minutes >= 60 && minutes % 60 == 0)
            return string.Format(CultureInfo.InvariantCulture, text.HoursDuration, minutes / 60);
        if (minutes > 60)
            return string.Format(CultureInfo.InvariantCulture, text.HoursMinutesDuration, minutes / 60, minutes % 60);
        return string.Format(CultureInfo.InvariantCulture, text.TemplateMinutesFormat, minutes);
    }

    public static string State(I18nText.CalendarText text, TimetableTaskView task) => task.State switch
    {
        TimetableTaskState.Done => text.AriaSessionDone,
        TimetableTaskState.Running => text.StatusRunning,
        TimetableTaskState.Partial => Plural.Format(text.StatusRecorded, task.ActualMinutes ?? 0),
        TimetableTaskState.Past => text.AriaSessionNotCompleted,
        _ => text.StatusNotStarted,
    };

    public static string StateClass(TimetableTaskState state) => state switch
    {
        TimetableTaskState.Done => "is-done",
        TimetableTaskState.Running => "is-running",
        TimetableTaskState.Partial => "is-partial",
        TimetableTaskState.Past => "is-past",
        _ => "is-pending",
    };

    public static string AriaLabel(I18nText.CalendarText text, TimetableTaskView task)
    {
        var start = LocalDate.Time(task.Session.StartTime);
        var end = LocalDate.Time(task.Session.EndTime);
        return $"{task.Subject} · {task.Title} · {start}–{end} · {Duration(text, task.PlannedMinutes)} · {State(text, task)}";
    }

    public static string Feedback(I18nText.CalendarText text, string? feedback) => feedback switch
    {
        "mastered" => text.FeedbackMastered,
        "shaky" => text.FeedbackShaky,
        "not_understood" => text.FeedbackNotUnderstood,
        _ => "",
    };
}
