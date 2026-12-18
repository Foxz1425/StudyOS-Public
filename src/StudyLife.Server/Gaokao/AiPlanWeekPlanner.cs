// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Gaokao;

/// <summary>One planned calendar task as the coach sees it, with the protection verdict the
/// validator would apply. "Editable" means the AI may move/replace it; a task that was completed,
/// really studied, timed or started by hand is never adjustable.</summary>
public sealed record AiPlanSlot(
    int SessionId,
    string TaskKey,
    string SubjectId,
    string SubjectName,
    string CourseName,
    string Topic,
    DateTime Start,
    DateTime End,
    int Minutes,
    bool Completed,
    bool HasRecord,
    bool StartedTimer,
    int? ActualMinutes,
    int? CorrectCount,
    int? TotalCount,
    decimal? RawScore,
    string Blocker,
    string SelfFeedback,
    string SelfNote,
    string TaskType,
    string Instructions,
    string Acceptance,
    bool AnswerUnlocked,
    int? VideoResumeSeconds,
    bool Editable,
    string BlockedReason)
{
    public bool Expired => End <= DateTime.Now;

    public bool CanDefer => Editable;

    public bool CanReplace => Editable && Start > DateTime.Now;
}

/// <summary>One day of the real week: the mode budget, the tasks that already sit there, and the
/// minutes still free. Empty days are returned too - a week view that hides them makes the model
/// think the day does not exist (the V5.3 "cannot understand the whole week" defect).</summary>
public sealed record AiPlanDay(
    DateTime Date,
    string Mode,
    int BudgetMinutes,
    IReadOnlyList<AiPlanSlot> Slots)
{
    public int PlannedMinutes => Slots.Sum(s => s.Minutes);

    public int CompletedMinutes => Slots.Where(s => s.Completed).Sum(s => s.Minutes);

    /// <summary>Minutes still free for new work: the day budget minus everything already on the
    /// timetable. A completed task consumed real study time and counts too - the validator's
    /// capacity pass counts every session on the day, so excluding completed tasks here would
    /// promise the model capacity that the deterministic check then rejects.</summary>
    public int RemainingMinutes => Math.Max(0, BudgetMinutes - Slots.Sum(s => s.Minutes));

    public string WeekdayName => Weekday(Date);

    public static string Weekday(DateTime date) => date.DayOfWeek switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日",
    };
}

/// <summary>
/// Loads the real calendar into day buckets for the coach. Shared by the chat context and the
/// scheduling context so "what does my week look like" cannot be answered from two different
/// pictures, and so the model sees the day's remaining capacity before it proposes anything.
/// </summary>
public static class AiPlanWeekPlanner
{
    public static async Task<IReadOnlyList<AiPlanDay>> LoadAsync(
        StudyLifeDb db, int userId, DateTime fromDate, int days, CancellationToken ct = default)
    {
        var from = fromDate.Date;
        var to = from.AddDays(Math.Clamp(days, 1, 14));
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId, ct);

        var sessionRows = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.StartTime >= from && s.StartTime < to)
            .OrderBy(s => s.StartTime).ToListAsync(ct);
        var sessionIds = sessionRows.Select(s => s.Id).ToList();
        var tasks = sessionIds.Count == 0
            ? []
            : await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.SessionId != null && sessionIds.Contains(t.SessionId.Value))
                .ToListAsync(ct);
        var taskBySession = tasks.Where(t => t.SessionId is not null)
            .GroupBy(t => t.SessionId!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        var timerSessionIds = (await db.TimerState.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.SessionId != null)
                .Select(t => t.SessionId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        // D7: D5 feedback rows are part of the same real-week picture (explicit minutes,
        // completion and self reports), keyed by the original lesson id and overlaid on the
        // legacy task view for the same session without double counting.
        var lessonIds = sessionIds.Select(id => "s:" + id.ToString(CultureInfo.InvariantCulture)).ToList();
        var feedbackRows = lessonIds.Count == 0
            ? []
            : await db.CoreOnlyFeedbackRecords.AsNoTracking()
                .Where(r => r.AuthUserId == userId && lessonIds.Contains(r.LessonId))
                .ToListAsync(ct);
        var feedbackBySession = new Dictionary<int, CoreOnlyFeedbackRecordEntity>();
        foreach (var row in feedbackRows)
        {
            if (row.LessonId.StartsWith("s:", StringComparison.Ordinal)
                && int.TryParse(row.LessonId.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var sid))
                feedbackBySession[sid] = row;
        }
        var modes = (await db.PlanDayStates.AsNoTracking()
                .Where(d => d.AuthUserId == userId && d.Date >= from && d.Date < to)
                .ToListAsync(ct))
            .ToDictionary(d => d.Date.Date, d => d.Mode);

        var result = new List<AiPlanDay>();
        for (var offset = 0; offset < (to - from).Days; offset++)
        {
            var day = from.AddDays(offset);
            var mode = modes.GetValueOrDefault(day) ?? "";
            var slots = sessionRows
                .Where(s => s.StartTime.Date == day)
                .Select(s => ToSlot(s, taskBySession.GetValueOrDefault(s.Id), timerSessionIds.Contains(s.Id), policy,
                    feedbackBySession.GetValueOrDefault(s.Id)))
                .ToList();
            result.Add(new AiPlanDay(day, mode, policy.BudgetForDate(day, mode), slots));
        }
        return result;
    }

    private static AiPlanSlot ToSlot(
        StudySessionEntity session, PlanLaunchTaskEntity? task, bool hasTimer, EffectivePlanPolicy policy,
        CoreOnlyFeedbackRecordEntity? feedback)
    {
        var subjectId = task?.SubjectId
                        ?? policy.SubjectIdForCourseName(session.CourseName)
                        ?? AiLabels.SubjectIdForName(session.CourseName)
                        ?? "";
        var appGenerated = task is not null && IsAppGeneratedTaskKey(task.TaskKey);
        var hasRecord = feedback is not null || LegacyFeedbackEvidence.HasLegacyRecord(task, session);
        var startedTimer = hasTimer || task is { } started
                           && (started.RunStartedAt is not null || started.AccumulatedSeconds > 0);
        var completed = session.IsCompleted || feedback?.Completed == true;
        string reason;
        if (task is null) reason = "手工安排的课表任务，不由 AI 自动调整";
        else if (!appGenerated) reason = "不是应用生成的任务，不由 AI 自动调整";
        else if (completed) reason = "已完成";
        else if (hasRecord) reason = "已有真实学习记录";
        else if (startedTimer) reason = "已经开始计时";
        else reason = "";
        return new AiPlanSlot(
            session.Id,
            task?.TaskKey ?? "",
            subjectId,
            AiLabels.SubjectName(subjectId),
            session.CourseName,
            session.Topic ?? "",
            session.StartTime,
            session.EndTime,
            (int)(session.EndTime - session.StartTime).TotalMinutes,
            completed,
            hasRecord,
            startedTimer,
            feedback?.ActualMinutes ?? task?.ActualMinutes,
            feedback?.CorrectCount ?? task?.CorrectCount,
            feedback?.TotalCount ?? task?.TotalCount,
            feedback?.RawScore ?? task?.RawScore,
            feedback?.Blocker ?? task?.Blocker ?? "",
            !string.IsNullOrWhiteSpace(feedback?.SelfFeedback) ? feedback!.SelfFeedback : task?.SelfFeedback ?? "",
            feedback?.SelfNote ?? task?.SelfNote ?? "",
            task?.TaskType ?? "",
            task?.Instructions ?? "",
            task?.CompletionEvidence ?? "",
            task?.AnswerUnlockedAt is not null,
            feedback?.VideoResumeSeconds ?? task?.VideoResumeSeconds,
            task is not null && appGenerated && reason.Length == 0,
            reason);
    }

    /// <summary>Launch task keys the app created (V5 import or a confirmed AI change set).</summary>
    public static bool IsAppGeneratedTaskKey(string? taskKey) =>
        taskKey is { Length: > 0 } && (taskKey.StartsWith("v4-launch-", StringComparison.Ordinal)
                                       || taskKey.StartsWith("ai-", StringComparison.Ordinal));
}
