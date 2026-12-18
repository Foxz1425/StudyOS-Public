// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using StudyLife.Client.Models;
using StudyLife.Shared;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Client.Services;

public enum U2TimetableRowKind
{
    Session,
    Gap,
    End,
}

/// <summary>One rendered timetable line. All values come from real sessions / the D2 class
/// clock; this type only arranges them and never invents a class or a completion.</summary>
public sealed record U2TimetableRow(
    U2TimetableRowKind Kind,
    int? SessionId,
    string TimeText,
    string? Subject,
    string? Title,
    string? Teacher,
    string? StateText,
    bool IsActive,
    bool IsPast,
    bool IsFuture,
    int? GapMinutes = null,
    bool IsLunch = false,
    string? Note = null);

public sealed record U2WeekDay(DateOnly Date, string Weekday, bool IsToday, bool IsSelected,
    int SessionCount, string Summary, bool HasSessions);

public sealed record U2DetailResource(
    string Key,
    string Name,
    string? Url,
    string Role,
    bool Locked,
    string? Hint);

/// <summary>Pure arrangement logic for the new timetable, kept outside the Razor markup so the
/// real-data / past-current-future / gap / lunch rules are unit-tested without a browser.</summary>
public static class U2TimetableLogic
{
    private static readonly WeekdayNames Weekdays = BuildWeekdays();

    private sealed class WeekdayNames
    {
        public string[] Short { get; init; } = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
        public string[] Single { get; init; } = ["日", "一", "二", "三", "四", "五", "六"];
    }

    private static WeekdayNames BuildWeekdays() => new();

    public static string WeekdayShort(DateTime date) => Weekdays.Short[(int)date.DayOfWeek];
    public static string WeekdaySingle(DateTime date) => Weekdays.Single[(int)date.DayOfWeek];

    public static DateTime WeekStart(DateTime date)
    {
        var offset = ((int)date.DayOfWeek + 6) % 7; // Monday = 0
        return date.Date.AddDays(-offset);
    }

    public static IReadOnlyList<StudySession> SessionsOn(IEnumerable<StudySession> sessions, DateTime date) =>
        sessions.Where(s => s.StartTime.Date == date.Date)
            .OrderBy(s => s.StartTime).ThenBy(s => s.Id).ToList();

    /// <summary>Status of one class row. Only a valid D2 clock can mark a lesson current.</summary>
    public static string? SessionState(StudySession session, DateTime day, DateTime nowLocal,
        ClassClockStatus? clock)
    {
        if (session.EndTime <= nowLocal) return "已下课";
        if (day.Date == nowLocal.Date && clock is { Validity: SnapshotValidity.Valid })
        {
            var currentId = SessionIdOf(clock.CurrentClass);
            if (currentId == session.Id) return "上课中";
        }
        if (session.StartTime > nowLocal) return "未开始";
        return null;
    }

    public static bool IsSessionActive(StudySession session, DateTime day, DateTime nowLocal,
        ClassClockStatus? clock) =>
        day.Date == nowLocal.Date && clock is { Validity: SnapshotValidity.Valid }
        && SessionIdOf(clock.CurrentClass) == session.Id;

    public static IReadOnlyList<U2TimetableRow> BuildDay(
        IEnumerable<StudySession> allSessions,
        DateTime day,
        DateTimeOffset now,
        ClassClockStatus? clock,
        IReadOnlyDictionary<int, string?>? teacherBySession = null)
    {
        var date = day.Date;
        var sessions = SessionsOn(allSessions, date);
        var nowLocal = now.LocalDateTime;
        var rows = new List<U2TimetableRow>();
        var clockValid = clock is { Validity: SnapshotValidity.Valid };
        var lunchStart = clock?.LunchStartsAt?.LocalDateTime;
        var lunchEnd = clock?.LunchEndsAt?.LocalDateTime;
        var lunchWindowAvailable = date == nowLocal.Date && clock is { DayHasLunchWindow: true }
            && lunchStart is not null && lunchEnd is not null;
        var isToday = date == nowLocal.Date;

        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (i > 0)
            {
                var previous = sessions[i - 1];
                if (previous.EndTime < session.StartTime)
                {
                    var gapMinutes = (int)Math.Round((session.StartTime - previous.EndTime).TotalMinutes);
                    var isLunch = (lunchWindowAvailable
                                   && previous.EndTime <= lunchStart!.Value.AddMinutes(1)
                                   && session.StartTime >= lunchEnd!.Value.AddMinutes(-1))
                                  || (!lunchWindowAvailable && gapMinutes == 60);
                    var active = isToday && clockValid
                        && nowLocal >= previous.EndTime && nowLocal < session.StartTime
                        && clock!.Phase is ClassPhase.Break or ClassPhase.LunchBreak or ClassPhase.Preparation;
                    var displayMinutes = isLunch && lunchWindowAvailable
                        ? (int)Math.Round((lunchEnd!.Value - lunchStart!.Value).TotalMinutes)
                        : gapMinutes;
                    var restLabel = isLunch ? "午休时间" : gapMinutes >= 20 ? "大课间" : "课间休息";
                    rows.Add(new U2TimetableRow(
                        U2TimetableRowKind.Gap,
                        SessionId: null,
                        TimeText: LocalDate.Time(previous.EndTime),
                        Subject: null,
                        Title: null,
                        Teacher: null,
                        StateText: active ? "当前" : null,
                        IsActive: active,
                        IsPast: isToday && previous.EndTime <= nowLocal && !active,
                        IsFuture: !isToday && date > nowLocal.Date,
                        GapMinutes: displayMinutes,
                        IsLunch: isLunch,
                        Note: restLabel));
                }
                else if (previous.EndTime == session.StartTime)
                {
                    // Adjacent classes: no fabricated break row.
                }
            }

            rows.Add(new U2TimetableRow(
                U2TimetableRowKind.Session,
                session.Id,
                LocalDate.Time(session.StartTime),
                session.CourseName,
                session.Topic,
                teacherBySession?.GetValueOrDefault(session.Id),
                SessionState(session, date, nowLocal, clock),
                IsSessionActive(session, date, nowLocal, clock),
                IsPast: session.EndTime <= nowLocal || date < nowLocal.Date,
                IsFuture: session.StartTime > nowLocal || date > nowLocal.Date));
        }

        if (isToday && sessions.Count > 0)
        {
            var last = sessions[^1];
            if (nowLocal >= last.EndTime)
            {
                var complete = clockValid && clock!.DayIsComplete;
                rows.Add(new U2TimetableRow(
                    U2TimetableRowKind.End,
                    null, LocalDate.Time(last.EndTime),
                    null, null, null, null, false, IsPast: true, IsFuture: false,
                    Note: complete ? "本段课表结束" : "今日已下课，之后安排未知"));
            }
        }
        else if (isToday && sessions.Count == 0 && clockValid
                 && clock!.Phase == ClassPhase.NoClass)
        {
            rows.Add(new U2TimetableRow(
                U2TimetableRowKind.End, null, "--:--", null, null, null, null,
                false, false, false, Note: "今日无课"));
        }

        return rows;
    }

    public static IReadOnlyList<U2WeekDay> BuildWeek(
        IEnumerable<StudySession> sessions, DateTime selectedDate, DateTime today)
    {
        var list = sessions.ToList();
        var start = WeekStart(selectedDate);
        var days = new List<U2WeekDay>(7);
        for (var i = 0; i < 7; i++)
        {
            var date = start.AddDays(i);
            var items = SessionsOn(list, date);
            var summary = items.Count == 0
                ? "暂无课次"
                : string.Join(" · ", items.Select(s => string.IsNullOrWhiteSpace(s.CourseName) ? "未命名" : s.CourseName));
            days.Add(new U2WeekDay(DateOnly.FromDateTime(date), WeekdayShort(date),
                date.Date == today.Date, date.Date == selectedDate.Date, items.Count, summary, items.Count > 0));
        }
        return days;
    }

    /// <summary>Split the real task instructions into display steps. Never fabricates a step
    /// when the task has none.</summary>
    public static IReadOnlyList<string> BuildSteps(StudyDayTaskDto? task)
    {
        if (task is null) return [];
        var result = new List<string>();
        Add(task.FirstAction);

        foreach (var raw in (task.Instructions ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            // Strip common list markers: "1." / "1、" / "(1)" / "-" / "•".
            line = System.Text.RegularExpressions.Regex.Replace(
                line, @"^\s*(?:\(\d+\)|\d+[.、)）]|[-•·*])\s*", "");
            Add(line);
        }
        if (result.Count == 0)
        {
            var instruction = (task.Instructions ?? "").Trim();
            if (instruction.Length > 0) result.Add(instruction);
        }
        return result.Take(8).ToList();

        void Add(string? value)
        {
            var text = (value ?? "").Trim();
            if (text.Length == 0) return;
            if (result.Any(x => string.Equals(x, text, StringComparison.Ordinal))) return;
            if (result.Any(x => x.Contains(text, StringComparison.Ordinal) || text.Contains(x, StringComparison.Ordinal))
                && result.Count > 0 && text.Length < 200)
            {
                // FirstAction is often a shortened copy of the first instruction line. Keep the
                // longer real wording only once.
                var index = result.FindIndex(x => x.Contains(text, StringComparison.Ordinal) || text.Contains(x, StringComparison.Ordinal));
                if (index >= 0 && text.Length > result[index].Length) result[index] = text;
                return;
            }
            result.Add(text);
        }
    }

    public static IReadOnlyList<U2DetailResource> BuildResources(StudyDayTaskDto? task)
    {
        if (task is null) return [];
        var all = task.Primary.Concat(task.Fallback).Concat(task.AfterAttempt);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<U2DetailResource>();
        foreach (var asset in all)
        {
            var key = string.IsNullOrEmpty(asset.Key) ? $"{asset.DisplayName}|{asset.OpenUrl}" : asset.Key;
            if (!seen.Add(key)) continue;
            var name = FirstNonEmpty(asset.DisplayName, asset.FileNameToFind, asset.RootDisplayName);
            if (string.IsNullOrWhiteSpace(name)) continue;
            var locked = asset.Locked || (asset.OpenUrl is null && asset.FileNameToFind.Length > 0);
            result.Add(new U2DetailResource(
                key, name, asset.Locked ? null : asset.OpenUrl, asset.Role, asset.Locked,
                asset.Locked ? "尝试后解锁" : asset.OpenUrl is null ? FirstNonEmpty(asset.FileNameToFind, "未绑定链接") : null));
            if (result.Count >= 6) break;
        }
        return result;
    }

    public static string TeacherDisplay(StudyPlanOverviewDto? overview, StudySession session,
        ClassOccurrence? fallback = null)
    {
        var subject = overview?.Subjects.FirstOrDefault(s => s.CourseId == session.CourseId);
        if (subject is not null && !string.IsNullOrWhiteSpace(subject.TeacherMain))
        {
            return string.Equals(subject.TeacherStatus, "verified", StringComparison.OrdinalIgnoreCase)
                ? subject.TeacherMain
                : $"{subject.TeacherMain}（候选 · 待核实）";
        }
        if (fallback is not null)
        {
            if (!string.IsNullOrWhiteSpace(fallback.Teacher)) return fallback.Teacher!;
            if (!string.IsNullOrWhiteSpace(fallback.TeacherCandidate))
                return $"{fallback.TeacherCandidate}（候选 · 待核实）";
        }
        return "未确认教师";
    }

    public static string FeedbackStateText(U2FeedbackLessonView? view)
    {
        if (view is null) return "未登记";
        var minutes = view.ConfirmedMinutes;
        return view.State switch
        {
            1 => "仅计时 · 未登记时长",
            2 => "已登记：没学（0 分钟）",
            3 => $"已登记：整节 {minutes?.ToString(CultureInfo.InvariantCulture) ?? "—"} 分钟",
            4 => $"已登记：{minutes?.ToString(CultureInfo.InvariantCulture) ?? "—"} 分钟",
            5 => $"历史记录：{minutes?.ToString(CultureInfo.InvariantCulture) ?? "—"} 分钟",
            _ => view.TimerRunning || view.TimerSeconds > 0 ? "仅计时 · 未登记时长" : "未登记",
        };
    }

    public static string FormatRemaining(TimeSpan remaining)
    {
        var seconds = Math.Max(0, (long)Math.Ceiling(remaining.TotalSeconds));
        return $"{seconds / 60:00}:{seconds % 60:00}";
    }

    /// <summary>Extracts the original Sessions.Id from D7's s:&lt;id&gt; class id. U6 moved this
    /// stateless helper here when the unused standalone U2 clock singleton was retired in favour
    /// of the shell's one ClassroomClockStore.</summary>
    public static int? SessionIdOf(ClassOccurrence? occurrence)
    {
        if (occurrence is null) return null;
        var id = occurrence.ClassId;
        return id.StartsWith("s:", StringComparison.Ordinal)
               && int.TryParse(id.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
}
