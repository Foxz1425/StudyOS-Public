// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

public sealed record ScheduleValidationResult(
    List<ScheduleProposalItemDto> Items,
    List<string> Conflicts,
    List<string> Warnings,
    List<ScheduleWeekBudgetDto> WeeklyBudgets,
    List<ScheduleDayLoadDto> DayLoads);

/// <summary>
/// Deterministic validation of an AI-proposed schedule, independent of the model's own reasoning.
/// The model may only propose; every constraint here is checked against the real database.
///
/// V5.2: the proposal may now also *adjust* existing tasks - replace one with a different task or
/// defer it to a later slot - instead of only adding new ones. Every target is protected: a task
/// that was completed, started, timed, really studied, hand-made by the user or part of a fixed
/// series is never modified, and the check runs again inside the apply transaction.
///
/// Constraints come from <see cref="EffectivePlanPolicy"/>: fixed seven-period day 10:00–18:00,
/// 50-minute periods, 350/150/50/0 minute day modes and no fixed weekday rest. New product paths
/// opt in to strict whole-period slots; topics are aligned against the plan's rolling topic table;
/// past that horizon the plan has no topic authority, so the validator says so instead of quietly
/// reusing the V4 W01–W12 chapter order.
///
/// V5.3.1: the student cancelled the fixed Sunday rest, so all seven days are schedulable; an
/// overdue task that was never started can be deferred instead of being stuck, and a task that
/// already sits on the same day can no longer be added a second time (the "duplicate English task"
/// -> budget conflict loop).
///
/// Resources come from the resource group's contract (<see cref="IStudyResourceService.QueryCatalogAsync"/>):
/// only stable keys, never a URL, and a folder entrance is never reported as a verified file.
/// </summary>
public sealed class AiScheduleValidator(StudyLifeDb db, IStudyResourceService resources)
{
    public const int MinSessionMinutes = 15;
    public const int MaxSessionMinutes = 180;

    /// <summary>The plan's own task types (V5 launch week) plus the ones the coach prompt offers.</summary>
    private static readonly HashSet<string> KnownTaskTypes = new(StringComparer.Ordinal)
    {
        "video", "independent_practice", "review", "test", "vocabulary", "reading",
        "diagnose", "diagnose_then_learn", "practice", "practice_then_learn", "recall", "paper",
    };

    private static readonly HashSet<string> KnownResourceRoles = new(StringComparer.Ordinal)
    {
        "primary", "after_attempt", "fallback",
    };

    private static readonly HashSet<string> KnownActions = new(StringComparer.Ordinal)
    {
        "add", "replace", "defer",
    };

    /// <summary>Launch task keys the app itself created (V5 import or a confirmed AI change set).
    /// Anything else is a hand-made session and is never adjusted automatically.</summary>
    private static bool IsAppGeneratedTaskKey(string? taskKey) =>
        taskKey is { Length: > 0 } && (taskKey.StartsWith("v4-launch-", StringComparison.Ordinal)
                                       || taskKey.StartsWith("ai-", StringComparison.Ordinal));

    public async Task<ScheduleValidationResult> ValidateAsync(
        int userId, int planProfileId, IReadOnlyList<ScheduleProposalItemDto> items)
    {
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId);
        var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync()
                       ?? new UserSettingsEntity();
        var profile = await db.PlanProfiles.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == planProfileId && p.AuthUserId == userId);
        var subjects = await db.PlanSubjects.AsNoTracking()
            .Where(s => s.PlanProfileId == planProfileId).ToListAsync();
        var weeks = await db.PlanWeeks.AsNoTracking()
            .Where(w => w.PlanProfileId == planProfileId).OrderBy(w => w.Order).ToListAsync();
        var weekIds = weeks.Select(w => w.Id).ToList();
        var goals = await db.PlanGoals.AsNoTracking().Where(g => weekIds.Contains(g.PlanWeekId)).ToListAsync();
        var courses = new List<CourseRef>();
        if (profile is not null)
        {
            var custom = await db.CustomCourses.AsNoTracking()
                .Where(c => c.StudyProgramId == profile.StudyProgramId).ToListAsync();
            foreach (var c in custom)
                courses.Add(new CourseRef(StudyProgramCatalog.CustomCourseIdOffset + c.Id, c.Name, c.Color));
        }
        foreach (var s in subjects)
            if (courses.All(x => x.CourseId != s.CourseId))
                courses.Add(new CourseRef(s.CourseId, s.Name, "#6C5CE7"));

        var today = DateTime.Today;
        var now = DateTime.Now;
        // Load the complete current natural week. Starting at today-1 lost Monday/Tuesday when the
        // student scheduled on Wednesday or later, which made the weekly 1440-minute check wrong.
        var from = StartOfIsoWeek(today);
        var to = today.AddDays(60);
        var existing = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.StartTime >= from && s.StartTime < to)
            .ToListAsync();

        // The V5 day factor for each proposed day (normal / shift / reduced / minimum / rest), so a
        // reduced day keeps its 120-minute budget instead of silently planning a full 240.
        var dayStates = await db.PlanDayStates.AsNoTracking()
            .Where(d => d.AuthUserId == userId && d.Date >= from && d.Date < to)
            .ToListAsync();
        var modeByDate = dayStates.ToDictionary(d => d.Date.Date, d => d.Mode);

        // Resources: the resource group's contract is the single source (stable ids only, no URLs).
        var catalog = await resources.QueryCatalogAsync(userId, new StudyResourceQueryDto { Limit = 500 });
        var assetsByKey = catalog.Assets.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var mappingsByKey = catalog.Mappings.ToDictionary(m => m.Key, StringComparer.Ordinal);

        var studyDays = StudyPlanner.ParseStudyDays(settings.StudyDays);
        var dayStart = policy.StartAnchor;
        var dayEnd = policy.LatestEnd;
        var startLabel = dayStart.ToString("HH:mm", CultureInfo.InvariantCulture);
        var endLabel = dayEnd.ToString("HH:mm", CultureInfo.InvariantCulture);

        var conflicts = new List<string>();
        var warnings = new List<string>();
        var valid = new List<ScheduleProposalItemDto>();
        // A timer row means the task was really started, even if the launch task row was edited.
        var timerSessionIds = (await db.TimerState.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.SessionId != null)
                .Select(t => t.SessionId!.Value)
                .ToListAsync())
            .ToHashSet();

        // ── pass 1: resolve and protect the tasks a proposal wants to adjust ──
        var targets = new Dictionary<int, TargetInfo>();
        var claimedTargets = new HashSet<int>();
        foreach (var item in items)
        {
            item.Action = string.IsNullOrWhiteSpace(item.Action) ? "add" : item.Action.Trim().ToLowerInvariant();
            if (!KnownActions.Contains(item.Action))
            {
                item.Errors.Add($"未知操作「{item.Action}」：只能是新增、替换或顺延。");
                item.Valid = false;
                continue;
            }
            if (item.Action == "add") continue;

            var target = await ResolveTargetAsync(userId, item);
            if (target is null)
            {
                item.Errors.Add("要调整的旧任务不存在（可能已被删除或不是你的任务）。");
                item.Valid = false;
                continue;
            }
            if (!claimedTargets.Add(target.SessionId))
            {
                item.Errors.Add("同一条旧任务被重复调整了。");
                item.Valid = false;
                continue;
            }
            if (DescribeProtection(target, now, item.Action, timerSessionIds.Contains(target.SessionId)) is { Length: > 0 } reason)
            {
                item.Errors.Add(reason);
                item.Valid = false;
                continue;
            }

            targets[target.SessionId] = target;
            item.TargetSessionId = target.SessionId;
            item.TargetTaskKey = target.TaskKey;
            item.TargetTitle = target.Title;
            item.TargetStart = target.Start;
            item.TargetEnd = target.End;
            if (item.Action == "replace")
            {
                item.Changes.Add($"删除：{target.Start:MM-dd HH:mm} {target.CourseName}「{target.Title}」");
            }
            else
            {
                // A defer keeps the task, its course and its duration; only the slot moves.
                item.CourseId = target.CourseId;
                item.CourseName = target.CourseName;
                item.CourseColor = target.CourseColor;
                item.SubjectId = target.SubjectId;
                item.Topic = string.IsNullOrWhiteSpace(item.Topic) ? target.Title : item.Topic;
                item.TaskType = target.TaskType;
                item.Instructions ??= target.Instructions;
                item.Acceptance ??= target.Acceptance;
                item.Minutes = target.Minutes;
                if (item.Start != default) item.End = item.Start.AddMinutes(target.Minutes);
                var overdueNote = target.Start <= now ? "（原计划时间已过、未执行）" : "";
                item.Changes.Add($"顺延{overdueNote}：{target.Start:MM-dd HH:mm} → {item.Start:MM-dd HH:mm}（{target.CourseName}「{target.Title}」）");
            }
        }

        // ── pass 2: validate every item against the real calendar ──
        foreach (var item in items)
        {
            if (!item.Valid && item.Errors.Count > 0) continue;
            if (item.Start == default)
            {
                item.Errors.Add("缺少开始时间。");
                item.Valid = false;
                continue;
            }

            if (item.Action == "add" || item.Action == "replace")
            {
                // course: id first, then an exact/contains name match among the plan's subjects
                var course = courses.FirstOrDefault(c => c.CourseId == item.CourseId);
                if (course is null && !string.IsNullOrWhiteSpace(item.CourseName))
                    course = courses.FirstOrDefault(c => string.Equals(c.Name, item.CourseName.Trim(), StringComparison.Ordinal))
                             ?? courses.FirstOrDefault(c => c.Name.Contains(item.CourseName.Trim(), StringComparison.Ordinal));
                if (course is null)
                {
                    item.Errors.Add($"未知学科「{item.CourseName}」：只能使用计划中的六科。");
                    item.Valid = false;
                    continue;
                }
                item.CourseId = course.CourseId;
                item.CourseName = course.Name;
                item.CourseColor = course.Color;
                var planSubjectId = policy.SubjectIdForCourseName(course.Name);
                if (!string.IsNullOrWhiteSpace(planSubjectId)) item.SubjectId = planSubjectId;

                if (!KnownTaskTypes.Contains(item.TaskType))
                {
                    if (!string.IsNullOrWhiteSpace(item.TaskType))
                        item.Warnings.Add($"任务类型「{item.TaskType}」不在计划的任务类型里，按练习任务处理。");
                    item.TaskType = "independent_practice";
                }
            }

            var minutes = item.Action == "defer"
                ? item.Minutes
                : item.Minutes > 0 ? item.Minutes : (int)(item.End - item.Start).TotalMinutes;
            if (minutes is < MinSessionMinutes or > MaxSessionMinutes)
            {
                item.Errors.Add($"单次任务时长必须在 {MinSessionMinutes}–{MaxSessionMinutes} 分钟之间（当前 {minutes}）。");
                item.Valid = false;
                continue;
            }
            item.Minutes = minutes;
            item.End = item.Start.AddMinutes(minutes);

            if (item.Start.Date < today)
            {
                item.Errors.Add("不能为已经过去的日期排课。");
                item.Valid = false;
                continue;
            }

            var dayMode = modeByDate.GetValueOrDefault(item.Start.Date);
            // No fixed weekend rest since 2026-12-04: Sunday is a normal, plannable day. Only an
            // explicit per-day "rest" mode (illness, no available time) blocks a day.
            if (string.Equals(dayMode, "rest", StringComparison.Ordinal))
            {
                item.Errors.Add("这一天已设为休息，不排课。");
                item.Valid = false;
                continue;
            }
            if (!studyDays.Contains(item.Start.DayOfWeek))
            {
                item.Errors.Add("这一天不在你的学习日内。");
                item.Valid = false;
                continue;
            }
            if (item.End.Date != item.Start.Date || item.End.TimeOfDay > dayEnd.ToTimeSpan())
            {
                item.Errors.Add($"时间必须在学习窗口 {startLabel}–{endLabel} 内（{endLabel} 后不排学习）。");
                item.Valid = false;
                continue;
            }
            if (item.StrictSlotPolicy)
            {
                var strictSlot = policy.Periods.Any(p =>
                    item.Start.Date + p.StartsAt.ToTimeSpan() == item.Start
                    && item.Start + TimeSpan.FromMinutes(EffectivePlanPolicy.PeriodMinutes) == item.End);
                if (!strictSlot || minutes != EffectivePlanPolicy.PeriodMinutes)
                {
                    item.Errors.Add(
                        $"固定七节作息要求每节课恰好 {EffectivePlanPolicy.PeriodMinutes} 分钟，并完整落在 " +
                        "10:00–10:50、11:00–11:50、12:10–13:00、14:00–14:50、15:00–15:50、16:10–17:00、17:10–18:00 之一；" +
                        "不得占用课间、大课间或午休，也不得生成碎片课程。");
                    item.Valid = false;
                    continue;
                }
            }
            if (item.Start.TimeOfDay < dayStart.ToTimeSpan())
                item.Warnings.Add($"早于固定作息的上课时间 {startLabel}；固定七节作息正常课节不从 {startLabel} 前开始。");
            if (item.Start.Date == today && item.Start <= now)
            {
                item.Errors.Add("今天的任务开始时间必须晚于现在。");
                item.Valid = false;
                continue;
            }
            if (item.Action != "defer" && string.IsNullOrWhiteSpace(item.Topic))
            {
                item.Warnings.Add("没有写明具体章节或练习内容，执行时容易变成泛泛而学。");
                conflicts.Add($"{item.CourseName} {item.Start:MM-dd HH:mm}：缺少具体内容。");
            }

            ValidateResources(item, assetsByKey, mappingsByKey);

            // Topic authority: V5 rolling table inside its horizon; beyond it the plan has none and
            // the V4 weekly chapter order must NOT be used as a silent substitute.
            var authority = policy.TopicAuthorityFor(item.Start);
            if (authority == "v5_rolling")
            {
                var rolling = policy.RollingTopicFor(item.Start, item.SubjectId ?? "");
                if (rolling is not null && !string.IsNullOrWhiteSpace(item.Topic) && !TopicMatches(rolling, item.Topic))
                    item.Warnings.Add($"「{item.Topic}」不在本周滚动专题（{rolling}）内；如果是补漏或复测可以保留。");
            }
            else if (authority == "v5_phase")
            {
                item.Warnings.Add($"这天（{item.Start:yyyy-MM-dd}）已经超出 V5 十二月滚动专题表（截至 {policy.RollingHorizonEnd:yyyy-MM-dd}）；" +
                                  "专题由阶段目标与你的检测结果决定，需要你确认后再执行，不会自动沿用 V1 的固定教学周。");
            }
            else
            {
                var week = weeks.FirstOrDefault(w => item.Start.Date >= w.StartDate.Date && item.Start.Date <= w.EndDate.Date);
                item.WeekCode = week?.Code;
                if (week is not null)
                {
                    var goal = goals.FirstOrDefault(g => g.PlanWeekId == week.Id && g.CourseId == item.CourseId);
                    if (goal is not null && !string.IsNullOrWhiteSpace(item.Topic)
                        && !TopicMatches(goal.TopicScope, item.Topic))
                    {
                        item.Warnings.Add($"「{item.Topic}」不在 {week.Code} 的章节目标（{goal.TopicScope}）内；如果是补漏或复习可以保留。");
                    }
                }
            }

            // The same task already sitting on that day must not be added a second time: that is
            // what produced "two English tasks" and then a budget conflict. Moving or replacing the
            // existing task is the correct action, so the message says so.
            // For a replace/defer, ignore only its own old slot while checking its new slot. Other
            // targets stay on the calendar until their own adjustment is actually accepted; an
            // invalid adjustment must not silently free a slot for another item.
            var ownTargetId = item.Action is "replace" or "defer" && item.TargetSessionId is int ownId
                ? ownId
                : (int?)null;
            var calendarSlots = ownTargetId is int excludedId
                ? existing.Where(e => e.Id != excludedId).ToList()
                : existing;

            var duplicate = calendarSlots.FirstOrDefault(e =>
                e.StartTime.Date == item.Start.Date
                && (e.CourseId == item.CourseId || string.Equals(e.CourseName, item.CourseName, StringComparison.Ordinal))
                && SameTopic(e.Topic, item.Topic));
            if (duplicate is not null)
            {
                item.Errors.Add($"当天已经有同一科的这条任务：「{duplicate.CourseName} {duplicate.StartTime:MM-dd HH:mm} {duplicate.Topic}」。" +
                                "同一科同一内容不要重复添加；如果只是想换时间或换内容，请调整原任务（替换/顺延），不要新增。");
                item.Valid = false;
                continue;
            }

            if (calendarSlots.Any(e => Overlaps(e.StartTime, e.EndTime, item.Start, item.End)))
            {
                var clash = calendarSlots.First(e => Overlaps(e.StartTime, e.EndTime, item.Start, item.End));
                item.Errors.Add($"与已有任务「{clash.CourseName} {clash.StartTime:MM-dd HH:mm}」时间冲突。");
                item.Valid = false;
                continue;
            }
            if (valid.Any(v => Overlaps(v.Start, v.End, item.Start, item.End)))
            {
                item.Errors.Add("与本次建议中的另一条任务冲突。");
                item.Valid = false;
                continue;
            }
            if (valid.Any(v => v.CourseId == item.CourseId && v.Start.Date == item.Start.Date
                               && SameTopic(v.Topic, item.Topic)
                               && !IsContinuityPair(v, item)))
            {
                item.Errors.Add("同一天重复安排了同一学科的同一内容。");
                item.Valid = false;
                continue;
            }

            item.Valid = true;
            if (item.Action == "replace" || item.Action == "defer")
                item.Changes.Add($"新增/调整：{item.Start:MM-dd HH:mm}–{item.End:HH:mm} {item.CourseName}「{item.Topic}」（{item.Minutes} 分钟）");
            valid.Add(item);
        }

        // ── pass 3: capacity after only the accepted adjustments ──
        // Important: an item rejected above must keep its old target on the calendar. The V5.3.1
        // code removed all resolved targets up front, so an invalid replace/defer could make a
        // later item look legal even though Apply would skip the invalid one and leave the old task.
        HashSet<int> AcceptedAdjustedIds() => valid
            .Where(v => v.Action is "replace" or "defer" && v.TargetSessionId is int)
            .Select(v => v.TargetSessionId!.Value)
            .ToHashSet();
        var remainingExisting = existing.Where(e => !AcceptedAdjustedIds().Contains(e.Id)).ToList();

        // The fixed day has seven ordered periods. For strict proposals, reject a third
        // consecutive period of the same subject; adjacent periods still have a real break.
        foreach (var strictDay in valid.Where(v => v.StrictSlotPolicy).GroupBy(v => v.Start.Date).ToList())
        {
            var dayItems = strictDay.ToList();
            var slotSubjects = new string?[policy.Periods.Count];
            for (var p = 0; p < policy.Periods.Count; p++)
            {
                var start = strictDay.Key + policy.Periods[p].StartsAt.ToTimeSpan();
                var end = strictDay.Key + policy.Periods[p].EndsAt.ToTimeSpan();
                var proposed = dayItems.FirstOrDefault(i => i.Start == start);
                var existingMatch = remainingExisting.FirstOrDefault(x => x.StartTime == start && x.EndTime == end);
                slotSubjects[p] = proposed is not null
                    ? (string.IsNullOrWhiteSpace(proposed.SubjectId)
                        ? policy.SubjectIdForCourseName(proposed.CourseName) ?? ""
                        : proposed.SubjectId)
                    : existingMatch is not null
                        ? policy.SubjectIdForCourseName(existingMatch.CourseName) ?? ""
                        : "";
            }
            var run = 0;
            var previous = "";
            for (var p = 0; p < slotSubjects.Length; p++)
            {
                var subject = slotSubjects[p] ?? "";
                if (subject.Length > 0 && subject == previous) run++;
                else { previous = subject; run = subject.Length > 0 ? 1 : 0; }
                if (run <= 2) continue;
                var offending = dayItems.FirstOrDefault(i => i.Start == strictDay.Key + policy.Periods[p].StartsAt.ToTimeSpan());
                if (offending is not null)
                {
                    offending.Errors.Add("同一学科最多连续两节，不能连续安排三节或更多。");
                    offending.Valid = false;
                }
            }
            valid.RemoveAll(v => !v.Valid);
        }

        foreach (var group in valid.GroupBy(v => v.Start.Date).ToList())
        {
            var mode = modeByDate.GetValueOrDefault(group.Key);
            var budget = policy.BudgetForDate(group.Key, mode);
            var existingMinutes = remainingExisting.Where(e => e.StartTime.Date == group.Key)
                .Sum(e => (e.EndTime - e.StartTime).TotalMinutes);
            var total = (int)existingMinutes + group.Sum(v => v.Minutes);
            if (total > budget)
            {
                var modeLabel = string.IsNullOrWhiteSpace(mode) ? "正常日" : mode;
                var budgetLabel = $"固定七节作息的{modeLabel}预算";
                foreach (var item in group)
                {
                    item.Errors.Add($"当天学习总量 {total} 分钟超过上限 {budget} 分钟（{budgetLabel}）。");
                    item.Valid = false;
                }
                conflicts.Add($"{group.Key:MM-dd}：当天学习总量 {total} 分钟超过 {budget} 分钟上限（{budgetLabel}）。");
                valid.RemoveAll(item => group.Contains(item));
            }
            else if (budget > 0 && total > budget * 0.85)
            {
                warnings.Add($"{group.Key:MM-dd}：当天学习总量 {total} 分钟，已接近 {budget} 分钟预算。");
            }
        }

        // Weekly load: the V5 launch week is 1440 minutes. Exceeding the active mode's weekly
        // budget is a hard error - an upgrade to the 30/36/42-hour tiers needs the user's explicit
        // confirmation and never happens silently. A clearly short multi-day plan is surfaced with
        // its gap and has to be confirmed before it can be applied; the app must never let a
        // 125-140-minute-day proposal read as "the complete 24-hour week".
        var weeklyBudget = policy.WeeklyMinutes;
        var weeklyBudgets = new List<ScheduleWeekBudgetDto>();
        remainingExisting = existing.Where(e => !AcceptedAdjustedIds().Contains(e.Id)).ToList();
        foreach (var week in valid.Where(v => v.Valid).GroupBy(v => StartOfIsoWeek(v.Start.Date)).ToList())
        {
            var weekEnd = week.Key.AddDays(7);
            // History before today is immutable and must not consume capacity of the remaining
            // current week. Future full weeks still contain all seven days and total 2450.
            var capacityFrom = week.Key < today.Date ? today.Date : week.Key;
            var existingMinutes = (int)remainingExisting
                .Where(e => e.StartTime.Date >= capacityFrom && e.StartTime.Date < weekEnd)
                .Sum(e => (e.EndTime - e.StartTime).TotalMinutes);
            var total = existingMinutes + week.Sum(v => v.Minutes);
            var coveredDays = week.Select(v => v.Start.Date).Distinct().Count();
            var gap = Math.Max(0, weeklyBudget - total);
            var over = Math.Max(0, total - weeklyBudget);
            // "Clearly short" = the plan spans most of the week (4+ study days) yet leaves at least
            // one full normal day (240 minutes) unplanned. Smaller single-task adjustments are not
            // blocked, but the numbers are still returned in WeeklyBudgets.
            var requires = coveredDays >= 4 && gap >= policy.NormalDayMinutes;
            weeklyBudgets.Add(new ScheduleWeekBudgetDto
            {
                WeekStart = week.Key,
                TargetMinutes = weeklyBudget,
                PlannedMinutes = total,
                GapMinutes = gap,
                OverageMinutes = over,
                CoveredStudyDays = coveredDays,
                RequiresConfirmation = requires,
            });

            if (over > 0)
            {
                var weeklyError = $"这一周合计 {total} 分钟，超过固定七节作息的每周容量 {weeklyBudget} 分钟（每日 {policy.NormalDayMinutes} 分钟 × 7 天）。";
                foreach (var item in week)
                {
                    item.Errors.Add(weeklyError);
                    item.Valid = false;
                }
                conflicts.Add($"{week.Key:MM-dd} 起这一周合计 {total} 分钟，超过 {weeklyBudget} 分钟预算。");
                valid.RemoveAll(item => week.Contains(item));
            }
            else if (coveredDays >= 3)
            {
                var confirmNote = requires ? "；明显不足，需你勾选确认后才能应用" : "";
                warnings.Add($"本次覆盖 {week.Key:MM-dd} 起这一周共 {total}/{weeklyBudget} 分钟，缺口 {gap} 分钟" +
                             $"（覆盖 {coveredDays} 个学习日{confirmNote}）。");
            }
        }

        // One explicit line about what each covered day really plans against the V5 budget, so a
        // proposal cannot claim "the whole week is done" without showing the numbers.
        remainingExisting = existing.Where(e => !AcceptedAdjustedIds().Contains(e.Id)).ToList();
        var dayLoads = valid
            .GroupBy(v => v.Start.Date)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var budget = policy.BudgetForDate(g.Key, modeByDate.GetValueOrDefault(g.Key));
                var existingMinutes = (int)remainingExisting.Where(e => e.StartTime.Date == g.Key)
                    .Sum(e => (e.EndTime - e.StartTime).TotalMinutes);
                var planned = g.Sum(v => v.Minutes);
                var total = existingMinutes + planned;
                return new ScheduleDayLoadDto
                {
                    Date = g.Key,
                    Weekday = WeekdayName(g.Key),
                    BudgetMinutes = budget,
                    ExistingMinutes = existingMinutes,
                    PlannedMinutes = planned,
                    TotalMinutes = total,
                    RemainingMinutes = Math.Max(0, budget - total),
                    OverBudget = total > budget,
                };
            })
            .ToList();
        var daySummary = dayLoads
            .Select(d => $"{d.Date:MM-dd}（{d.Weekday}）已排 {d.ExistingMinutes} 分钟 + 本次 {d.PlannedMinutes} 分钟 = {d.TotalMinutes}/{d.BudgetMinutes} 分钟")
            .ToList();
        if (daySummary.Count > 0)
            warnings.Add("本次覆盖（学习总量）：" + string.Join("；", daySummary) + "。");

        // A weekly over-budget pass can mark an item invalid after it was added to `valid`; keep
        // exactly one copy of every item in the result.
        var resultItems = valid.Concat(items.Where(i => !i.Valid)).Distinct().ToList();
        return new ScheduleValidationResult(resultItems, conflicts, warnings, weeklyBudgets, dayLoads);
    }

    private static string WeekdayName(DateTime date) => date.DayOfWeek switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日",
    };

    private static bool IsContinuityPair(ScheduleProposalItemDto left, ScheduleProposalItemDto right) =>
        !string.IsNullOrWhiteSpace(left.ContinuityGroup)
        && string.Equals(left.ContinuityGroup, right.ContinuityGroup, StringComparison.Ordinal)
        && left.PartIndex is int a && right.PartIndex is int b && a != b
        && left.PartCount is > 1 && left.PartCount == right.PartCount;

    private sealed record TargetInfo(
        int SessionId, string TaskKey, string CourseName, int CourseId, string CourseColor,
        string SubjectId, string Title, string TaskType, string Instructions, string Acceptance,
        DateTime Start, DateTime End, int Minutes, bool Completed, bool HasRecord, bool Started);

    private async Task<TargetInfo?> ResolveTargetAsync(int userId, ScheduleProposalItemDto item)
    {
        StudySessionEntity? session = null;
        PlanLaunchTaskEntity? task = null;
        if (item.TargetSessionId is int id)
        {
            session = await db.Sessions.FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == id);
            task = await db.PlanLaunchTasks.FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == id);
        }
        if (session is null && !string.IsNullOrWhiteSpace(item.TargetTaskKey))
        {
            task = await db.PlanLaunchTasks.FirstOrDefaultAsync(t => t.AuthUserId == userId && t.TaskKey == item.TargetTaskKey);
            if (task?.SessionId is int taskSessionId)
                session = await db.Sessions.FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == taskSessionId);
        }
        if (session is null) return null;
        var minutes = (int)(session.EndTime - session.StartTime).TotalMinutes;
        // D7: a saved D5 feedback record for the original lesson is real study evidence and
        // protects the task exactly like the legacy fields did.
        var hasNewFeedback = await db.CoreOnlyFeedbackRecords.AsNoTracking()
            .AnyAsync(r => r.AuthUserId == userId
                           && r.LessonId == "s:" + session.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var hasRecord = hasNewFeedback || LegacyFeedbackEvidence.HasLegacyRecord(task, session);
        var started = task is not null
                      && (task.RunStartedAt is not null || task.AccumulatedSeconds > 0);
        return new TargetInfo(
            session.Id, task?.TaskKey ?? "", session.CourseName, session.CourseId, session.CourseColor,
            task?.SubjectId ?? EffectivePlanPolicy.Current.SubjectIdForCourseName(session.CourseName) ?? "",
            session.Topic ?? "", task?.TaskType ?? "independent_practice",
            task?.Instructions ?? "", task?.CompletionEvidence ?? "",
            session.StartTime, session.EndTime, minutes, session.IsCompleted, hasRecord, started);
    }

    /// <summary>The guard that keeps real study history and hand-made plans out of the AI's reach.
    /// A task whose planned time already passed may still be deferred when it was never started -
    /// that is the overdue-but-unexecuted case, not a real record.</summary>
    private static string? DescribeProtection(TargetInfo target, DateTime now, string action, bool hasTimer)
    {
        if (!IsAppGeneratedTaskKey(target.TaskKey))
            return $"「{target.Title}」是手工安排或不是应用生成的任务，不会被自动调整。";
        if (target.Completed)
            return $"「{target.Title}」已标记完成，不能被调整。";
        if (target.HasRecord)
            return $"「{target.Title}」已有真实学习记录（分钟/对题/续播），不能被调整。";
        if (hasTimer || target.Started)
            return $"「{target.Title}」已经开始计时，不能被调整。";
        if (action == "replace" && target.Start <= now)
            return $"「{target.Title}」的计划时间已经过去，只能顺延（把原任务挪到之后），不能替换成新内容。";
        return null;
    }

    /// <summary>Keeps only resource keys the plan knows, and fills display/media/binding state.</summary>
    private static void ValidateResources(
        ScheduleProposalItemDto item,
        IReadOnlyDictionary<string, StudyResourceAssetDto> assetsByKey,
        IReadOnlyDictionary<string, StudyResourceMappingDto> mappingsByKey)
    {
        // Validate the 118-mapping references first: they are topic index anchors, not files.
        var keptMappings = new List<string>();
        foreach (var key in item.MappingKeys.Select(k => (k ?? "").Trim()).Where(k => k.Length > 0).Distinct())
        {
            if (!mappingsByKey.TryGetValue(key, out var mapping))
            {
                item.Warnings.Add($"专题索引「{key}」不在 V5 的 118 条映射里，已忽略。");
                continue;
            }
            keptMappings.Add(mapping.Key);
            if (string.IsNullOrWhiteSpace(item.Topic)) item.Topic = mapping.Topic;
        }
        item.MappingKeys = keptMappings;

        if (item.Resources.Count == 0) return;

        var kept = new List<ScheduleProposalResourceDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in item.Resources)
        {
            var key = (resource.Key ?? "").Trim();
            if (key.Length == 0) continue;
            if (!assetsByKey.TryGetValue(key, out var asset))
            {
                item.Warnings.Add($"资源「{key}」不在计划的资源索引里，已忽略。");
                continue;
            }
            var role = KnownResourceRoles.Contains(resource.Role) ? resource.Role : "primary";
            if (!seen.Add($"{key}:{role}")) continue;
            kept.Add(new ScheduleProposalResourceDto
            {
                Key = asset.Key,
                DisplayName = asset.DisplayName,
                MediaKind = asset.MediaKind,
                Role = role,
                BindingState = asset.BindingState,
                EvidenceState = asset.EvidenceState,
                HasFolderEntry = asset.HasFolderEntry,
                FileNameToFind = asset.FileNameToFind,
                MappingKeys = mappingsByKey.Values
                    .Where(m => m.AssetKeys.Contains(asset.Key, StringComparer.Ordinal))
                    .Select(m => m.Key).Distinct().ToList(),
            });
        }
        item.Resources = kept;
        DemoteMismatchedSectionResources(item, kept);
        if (kept.Count > 0)
        {
            // Shown in the proposal's warning area so the user sees WHICH stable resource id, in
            // which role, whether it is bound, and - when only a folder entrance exists - the file
            // name they have to look for. A folder entrance is never reported as a verified file.
            item.Warnings.Add("资源：" + string.Join("；", kept.Select(r =>
                $"{r.DisplayName}（{r.Key}，{RoleLabel(r.Role)}，{BindingLabel(r)}）")));
        }
    }

    private static string RoleLabel(string role) => role switch
    {
        "after_attempt" => "作答后解锁",
        "fallback" => "备用",
        _ => "先打开",
    };

    /// <summary>
    /// Deterministic section check: a resource whose own label names a lesson range must not stand in
    /// as the direct "primary" material for a task about another range. V5 case: 11-13 节 of the
    /// chemistry course has no bound asset yet, so a 9-10 节 PDF is at best a prerequisite/fallback,
    /// never the directly matching file. Mis-matching primaries are demoted instead of being passed
    /// off as companion material; explicit fallbacks are kept but labelled.
    /// </summary>
    private static void DemoteMismatchedSectionResources(
        ScheduleProposalItemDto item, List<ScheduleProposalResourceDto> resources)
    {
        var wanted = SectionRanges(item.Topic, item.Instructions, item.Acceptance);
        if (wanted.Count == 0) return;
        foreach (var resource in resources)
        {
            var assetSections = SectionRanges(resource.DisplayName, resource.FileNameToFind);
            if (assetSections.Count == 0 || SectionRangesOverlap(wanted, assetSections)) continue;
            var wantedLabel = FormatSectionRanges(wanted);
            var assetLabel = FormatSectionRanges(assetSections);
            if (resource.Role == "primary")
            {
                resource.Role = "fallback";
                item.Warnings.Add($"「{resource.DisplayName}」是 {assetLabel} 节资料，与本条 {wantedLabel} 节不直接配套；" +
                                  $"已从「先打开」改为备用/前置补漏，请绑定 {wantedLabel} 节资料或按目录确认。");
            }
            else if (resource.Role == "fallback")
            {
                item.Warnings.Add($"「{resource.DisplayName}」（{assetLabel} 节）只作为 {wantedLabel} 节的前置补漏/备用，不是直接配套资料。");
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex SectionRangePattern = new(
        @"(?:第\s*)?(\d{1,3})\s*(?:[–\-—~～至]\s*(\d{1,3}))?\s*节",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static List<(int Start, int End)> SectionRanges(params string?[] texts)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (var text in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (System.Text.RegularExpressions.Match match in SectionRangePattern.Matches(text))
            {
                if (!int.TryParse(match.Groups[1].Value, out var start)) continue;
                var end = start;
                if (match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out var parsedEnd))
                    end = parsedEnd;
                if (end < start) (start, end) = (end, start);
                if (!ranges.Contains((start, end))) ranges.Add((start, end));
            }
        }
        return ranges;
    }

    private static bool SectionRangesOverlap(List<(int Start, int End)> a, List<(int Start, int End)> b) =>
        a.Any(x => b.Any(y => x.Start <= y.End && y.Start <= x.End));

    private static string FormatSectionRanges(List<(int Start, int End)> ranges) =>
        string.Join("、", ranges.Select(r => r.Start == r.End ? $"{r.Start}" : $"{r.Start}–{r.End}"));

    private static string BindingLabel(ScheduleProposalResourceDto resource)
    {
        if (string.Equals(resource.BindingState, "bound", StringComparison.Ordinal)) return "已绑定";
        if (string.Equals(resource.BindingState, "missing", StringComparison.Ordinal)) return "资源不存在";
        if (resource.HasFolderEntry)
            return string.IsNullOrWhiteSpace(resource.FileNameToFind)
                ? "仅文件夹入口（文件未核实）"
                : $"仅文件夹入口，要找：{resource.FileNameToFind}";
        return "待绑定";
    }

    /// <summary>Two topics count as the same content when they are equal or one contains the other
    /// (ignoring spaces/case). Short generic labels ("复习") never count as a duplicate.</summary>
    private static bool SameTopic(string? a, string? b)
    {
        var x = NormalizeTopic(a);
        var y = NormalizeTopic(b);
        if (x.Length == 0 || y.Length == 0) return false;
        if (string.Equals(x, y, StringComparison.Ordinal)) return true;
        if (x.Length < 4 || y.Length < 4) return false;
        return x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal);
    }

    private static string NormalizeTopic(string? text) =>
        (text ?? "").Trim().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();

    private static bool Overlaps(DateTime aStart, DateTime aEnd, DateTime bStart, DateTime bEnd) =>
        aStart < bEnd && aEnd > bStart;

    private static bool TopicMatches(string scope, string topic)
    {
        var t = topic.Trim();
        if (t.Length == 0) return true;
        if (scope.Contains(t, StringComparison.Ordinal)) return true;
        // AI often returns one sub-topic within the scope; accept when a scope fragment appears
        // in the topic (e.g. scope "集合、逻辑、复数、不等式" vs topic "集合的运算").
        foreach (var part in scope.Split(['、', '，', ',', '；', ';', '/', '（', '）', '(', ')', '：', ':', '—', '–'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.Length >= 2 && t.Contains(part, StringComparison.Ordinal)) return true;
        return false;
    }

    private static DateTime StartOfIsoWeek(DateTime date)
    {
        var diff = ((int)date.DayOfWeek + 6) % 7;
        return date.Date.AddDays(-diff);
    }

    private sealed record CourseRef(int CourseId, string Name, string Color);
}
