// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

public sealed record AutoScheduleRunResult(
    bool Changed,
    bool Skipped,
    string Status,
    string Message,
    int ChangeSetId,
    int AddedTasks,
    int AddedMinutes);

public interface IPlanAutoScheduleService
{
    Task<AutoScheduleStatusDto> GetStatusAsync(int userId, CancellationToken ct = default);
    Task<ServiceResult<AutoScheduleStatusDto>> EnableAsync(int userId, CancellationToken ct = default);
    Task<ServiceResult<AutoScheduleStatusDto>> PauseAsync(int userId, CancellationToken ct = default);
    Task<ServiceResult<AutoScheduleStatusDto>> RunNowAsync(int userId, CancellationToken ct = default);
    Task<ServiceResult<AutoScheduleUndoResultDto>> UndoAsync(int userId, int changeSetId, CancellationToken ct = default);
    /// <summary>One bounded plan-and-apply pass for one user. The optional now is for deterministic
    /// acceptance tests across week/month/phase boundaries; production passes null.</summary>
    Task<AutoScheduleRunResult> RunAsync(int userId, DateTime? nowOverride = null, CancellationToken ct = default);
}

/// <summary>
/// V5.3.4 automatic rolling schedule.
///
/// Design choices:
///  * The user enables the mode once. Every later pass is bounded to today + 14 days and stops
///    before the exam date; it never materialises the whole plan to June in one write.
///  * Routine scheduling is deterministic. It uses the embedded V5 subject ratios, the rolling
///    topics, the imported week goals, the real calendar and real study evidence. AI endpoints
///    are never called here: when the provider is down/missing, the same rules still fill the
///    timetable. Existing six-subject AI teachers contribute through their persisted summaries.
///  * New tasks are ordinary Sessions + PlanLaunchTasks written through the existing
///    validator/ApplyAsync path as one validated "schedule" change set. Completed, started,
///    timed, manual and otherwise recorded tasks are never targets of this pass; all writes are
///    creation in free time only. The existing rollback removes only untouched auto tasks.
/// </summary>
public sealed class PlanAutoScheduleService(
    StudyLifeDb db,
    IAiCoachService coach,
    AiScheduleValidator validator,
    SettingsCacheVersion settingsCacheVersion,
    ILogger<PlanAutoScheduleService> logger) : IPlanAutoScheduleService
{
    public const string AutoModel = "auto-rule";
    public const int HorizonDays = 14;
    public const int MaxCarryMinutesPerDay = 100;
    public const int DailyCheckHour = 5;
    private const int OverdueLookbackDays = 2;

    private static readonly JsonSerializerOptions PlanJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] SubjectOrder = ["math", "physics", "chem", "english", "bio", "chinese"];
    private static readonly string[] CoreFocusSubjects = ["math", "physics", "chem"];
    private static readonly IReadOnlyDictionary<string, double> BaseSubjectWeights =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["math"] = 25, ["physics"] = 16, ["chem"] = 16,
            ["english"] = 13, ["bio"] = 7, ["chinese"] = 7,
        };

    // ── public state changes ───────────────────────────────────────────────

    public async Task<AutoScheduleStatusDto> GetStatusAsync(int userId, CancellationToken ct = default) =>
        await BuildStatusAsync(userId, DateTime.Now, ct);

    public async Task<ServiceResult<AutoScheduleStatusDto>> EnableAsync(int userId, CancellationToken ct = default)
    {
        var now = DateTime.Now;
        var profile = await ActiveProfileAsync(userId, ct);
        if (profile is null)
            return ServiceResult<AutoScheduleStatusDto>.Invalid("尚未导入学习方案，无法开启自动排课。");
        if (profile.ExamFirstDay is null)
            return ServiceResult<AutoScheduleStatusDto>.Invalid("学习方案缺少高考日期，无法确定排课终点。");
        if (now.Date > profile.ExamFirstDay.Value.Date.AddDays(-1))
            return ServiceResult<AutoScheduleStatusDto>.Invalid("已到高考日期，不再生成新的学习任务。");

        // Fixed seven-period policy: normalise the legacy capacity columns during the first run.
        // The generic settings PUT never writes them and old client values cannot override it.
        await EnsureAutoSettingsAsync(userId, ct);

        var state = await db.PlanAutoScheduleStates.FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        if (state is null)
        {
            state = new PlanAutoScheduleStateEntity
            {
                AuthUserId = userId,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.PlanAutoScheduleStates.Add(state);
        }
        var needsTakeover = state.DraftTakeoverAt is null;
        if (!state.Enabled)
        {
            state.Enabled = true;
            state.EnabledAt = now;
            state.PausedAt = null;
        }
        state.FirstEnabledAt ??= now;
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        if (needsTakeover)
        {
            // The previous head-coach flow left validated but unconfirmed day drafts in the
            // history. Enabling the one-time automatic mode is the explicit consent to let the
            // system take over the future timetable: adopt only completely valid, future, add-only
            // drafts; mark the remaining conflicting future drafts as superseded (not deleted).
            await AdoptFutureDraftsAsync(userId, now, profile, ct);
            state = await db.PlanAutoScheduleStates.FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
            if (state is not null)
            {
                state.DraftTakeoverAt = now;
                state.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
            }
        }

        var run = await RunAsync(userId, null, ct);
        if (needsTakeover && run.Status is "filled" or "up_to_date")
            await SupersedeFutureDraftsAsync(userId, now, ct);

        return ServiceResult<AutoScheduleStatusDto>.Success(await BuildStatusAsync(userId, now, ct));
    }

    public async Task<ServiceResult<AutoScheduleStatusDto>> PauseAsync(int userId, CancellationToken ct = default)
    {
        var now = DateTime.Now;
        var state = await db.PlanAutoScheduleStates.FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        if (state is null)
            return ServiceResult<AutoScheduleStatusDto>.Success(await BuildStatusAsync(userId, now, ct));
        if (state.Enabled)
        {
            state.Enabled = false;
            state.PausedAt = now;
            state.LastStatus = "paused";
            state.LastMessage = "自动排课已暂停；暂停期间不会补充新任务，已有课表和真实记录保持不变。";
            state.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }
        return ServiceResult<AutoScheduleStatusDto>.Success(await BuildStatusAsync(userId, now, ct));
    }

    public async Task<ServiceResult<AutoScheduleStatusDto>> RunNowAsync(int userId, CancellationToken ct = default)
    {
        var now = DateTime.Now;
        var state = await db.PlanAutoScheduleStates.AsNoTracking().FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        if (state is null || !state.Enabled)
            return ServiceResult<AutoScheduleStatusDto>.Invalid("自动排课尚未开启或已暂停。");
        await RunAsync(userId, null, ct);
        return ServiceResult<AutoScheduleStatusDto>.Success(await BuildStatusAsync(userId, now, ct));
    }

    public async Task<ServiceResult<AutoScheduleUndoResultDto>> UndoAsync(int userId, int changeSetId, CancellationToken ct = default)
    {
        var now = DateTime.Now;
        var changeSet = await db.AiChangeSets.AsNoTracking()
            .FirstOrDefaultAsync(c => c.AuthUserId == userId && c.Id == changeSetId && c.Kind == "schedule", ct);
        if (changeSet is null) return ServiceResult<AutoScheduleUndoResultDto>.NotFound();
        if (!string.Equals(changeSet.Model, AutoModel, StringComparison.Ordinal))
            return ServiceResult<AutoScheduleUndoResultDto>.Invalid("只能通过自动排课面板撤销自动生成的批次。");
        if (changeSet.Status != "applied")
            return ServiceResult<AutoScheduleUndoResultDto>.Invalid("这条自动排课批次当前不可撤销。");

        // An undo is only durable if automatic refilling stops too; otherwise tomorrow's check
        // would create exactly the removed tasks again. Pausing is explicit in the UI label.
        var state = await db.PlanAutoScheduleStates.FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        if (state is not null && state.Enabled)
        {
            state.Enabled = false;
            state.PausedAt = now;
            state.LastStatus = "paused";
            state.LastMessage = "已撤销自动排课批次并暂停自动排课；再次开启后才会继续补充。";
            state.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }

        var rollback = await coach.RollbackAsync(userId, changeSetId);
        if (rollback.Outcome != ServiceOutcome.Success || rollback.Value is null)
            return ServiceResult<AutoScheduleUndoResultDto>.Invalid(rollback.Error ?? "撤销自动排课批次失败。");
        return ServiceResult<AutoScheduleUndoResultDto>.Success(new AutoScheduleUndoResultDto
        {
            Rollback = rollback.Value,
            Status = await BuildStatusAsync(userId, now, ct),
        });
    }

    // ── the bounded run ────────────────────────────────────────────────────

    public async Task<AutoScheduleRunResult> RunAsync(int userId, DateTime? nowOverride = null, CancellationToken ct = default)
    {
        var now = nowOverride ?? DateTime.Now;
        var state = await db.PlanAutoScheduleStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        if (state is null || !state.Enabled)
            return new AutoScheduleRunResult(false, true, "paused", "自动排课已暂停；未检查或写入任何任务。", 0, 0, 0);

        var leaseOwner = Guid.NewGuid().ToString("N");
        var leaseUntil = now.AddMinutes(10);
        var claimed = await db.PlanAutoScheduleStates
            .Where(s => s.AuthUserId == userId && s.Enabled
                        && (s.RunLeaseUntil == null || s.RunLeaseUntil < now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.RunLeaseUntil, leaseUntil)
                .SetProperty(x => x.RunLeaseOwner, leaseOwner)
                .SetProperty(x => x.UpdatedAt, now), ct);
        if (claimed == 0)
            return new AutoScheduleRunResult(false, true, "busy", "自动排课检查正在进行或已暂停，稍后会自动重试。", 0, 0, 0);

        try
        {
            var profile = await ActiveProfileAsync(userId, ct);
            if (profile is null)
                return await FailAsync(userId, "error", "尚未导入学习方案，自动排课未写入。", now, null, null, ct);
            var examDate = profile.ExamFirstDay?.Date;
            if (examDate is null)
                return await FailAsync(userId, "error", "学习方案缺少高考日期，自动排课未写入。", now, null, null, ct);
            var lastPlanDate = examDate.Value.AddDays(-1);
            if (now.Date > lastPlanDate)
            {
                await SaveOutcomeAsync(userId, "exam_reached", "已到高考日期，不再生成新的学习任务。", now, null, null, ct);
                return new AutoScheduleRunResult(false, true, "exam_reached", "已到高考日期，不再生成新的学习任务。", 0, 0, 0);
            }

            await EnsureAutoSettingsAsync(userId, ct);
            var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId, ct);
            var seed = LaunchSeedStore.LoadSeed();
            var subjects = await LoadSubjectsAsync(userId, profile, policy, seed, ct);
            if (subjects.Count < 6)
                return await FailAsync(userId, "error", "六科课程不完整，自动排课未写入；请先重新导入备考方案。", now, null, null, ct);

            var horizonEnd = now.Date.AddDays(HorizonDays);
            if (horizonEnd > lastPlanDate) horizonEnd = lastPlanDate;
            var fromWeekStart = StartOfIsoWeek(now.Date);
            var planningFrom = now.Date;
            var planningToExclusive = horizonEnd.AddDays(1);
            // The validator's weekly cap sees the complete natural week, including days after
            // the 14-day horizon. Read the same span so a manual task later in that boundary
            // week cannot make the last filled days fail validation.
            var latestWeekEndExclusive = StartOfIsoWeek(horizonEnd).AddDays(7);
            var sessionQueryTo = latestWeekEndExclusive > planningToExclusive ? latestWeekEndExclusive : planningToExclusive;

            var existingSessions = await db.Sessions.AsNoTracking()
                .Where(s => s.AuthUserId == userId && s.StartTime >= fromWeekStart && s.StartTime < sessionQueryTo)
                .OrderBy(s => s.StartTime).ToListAsync(ct);
            var evidenceSessions = await db.Sessions.AsNoTracking()
                .Where(s => s.AuthUserId == userId && s.StartTime < now && s.StartTime >= now.Date.AddDays(-180))
                .OrderByDescending(s => s.StartTime).Take(600).ToListAsync(ct);
            var allIds = existingSessions.Select(s => s.Id).Concat(evidenceSessions.Select(s => s.Id)).Distinct().ToList();
            var allTasks = allIds.Count == 0
                ? []
                : await db.PlanLaunchTasks.AsNoTracking()
                    .Where(t => t.AuthUserId == userId && t.SessionId != null && allIds.Contains(t.SessionId.Value))
                    .ToListAsync(ct);
            var taskBySession = allTasks.Where(t => t.SessionId is not null)
                .GroupBy(t => t.SessionId!.Value).ToDictionary(g => g.Key, g => g.First());

            // D7: D5's explicit feedback rows are first-class learning evidence for planning,
            // overdue detection and protection. They are matched by the real original lesson id
            // (s:<Sessions.Id>) and merged per session, never summed with the legacy row.
            var allLessonIds = allIds.Select(id => "s:" + id.ToString(CultureInfo.InvariantCulture)).ToList();
            var feedbackRows = allLessonIds.Count == 0
                ? []
                : await db.CoreOnlyFeedbackRecords.AsNoTracking()
                    .Where(r => r.AuthUserId == userId && allLessonIds.Contains(r.LessonId))
                    .ToListAsync(ct);
            var feedbackBySession = new Dictionary<int, CoreOnlyFeedbackRecordEntity>();
            foreach (var row in feedbackRows)
            {
                if (row.LessonId.StartsWith("s:", StringComparison.Ordinal)
                    && int.TryParse(row.LessonId.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var sid)
                    && allIds.Contains(sid))
                {
                    feedbackBySession[sid] = row;
                }
            }

            var subjectByCourseId = subjects.ToDictionary(s => s.CourseId, s => s.Id);
            var subjectById = subjects.ToDictionary(s => s.Id, s => s, StringComparer.Ordinal);

            var dayModes = (await db.PlanDayStates.AsNoTracking()
                    .Where(d => d.AuthUserId == userId && d.Date >= planningFrom && d.Date < planningToExclusive)
                    .ToListAsync(ct))
                .GroupBy(d => d.Date.Date).ToDictionary(g => g.Key, g => g.First().Mode);

            var mastery = new List<MasteryRow>();
            foreach (var record in await db.MasteryRecords.AsNoTracking()
                         .Where(m => m.AuthUserId == userId).ToListAsync(ct))
            {
                var sid = subjectByCourseId.GetValueOrDefault(record.CourseId)
                          ?? policy.SubjectIdForCourseName(record.CourseName);
                if (!string.IsNullOrWhiteSpace(sid))
                    mastery.Add(new MasteryRow(sid, record.Topic, NormalizeLevel(record.Level), record.AssessedAt));
            }

            var summaries = new List<SummaryRow>();
            foreach (var summary in await db.AiTeachingSummaries.AsNoTracking()
                         .Where(s => s.AuthUserId == userId).OrderByDescending(s => s.UpdatedAt).Take(200).ToListAsync(ct))
            {
                var sid = string.IsNullOrWhiteSpace(summary.SubjectId)
                    ? (subjectById.ContainsKey(summary.RoleId) ? summary.RoleId : "")
                    : summary.SubjectId;
                if (sid == "chemistry") sid = "chem";
                if (sid == "biology") sid = "bio";
                if (sid.Length > 0 && !subjectById.ContainsKey(sid)) continue;
                var weakText = string.Join("；", SafeStringArray(summary.AiWeakPointsJson));
                var recommendationText = string.Join("；", SafeStringArray(summary.AiRecommendationsJson));
                summaries.Add(new SummaryRow(sid, summary.Topic, summary.StudentFeedback, weakText, recommendationText, summary.UpdatedAt));
            }

            var goals = new List<GoalWindow>();
            var weeks = await db.PlanWeeks.AsNoTracking()
                .Where(w => w.AuthUserId == userId && w.PlanProfileId == profile.Id).ToListAsync(ct);
            var weekIds = weeks.Select(w => w.Id).ToList();
            var goalRows = weekIds.Count == 0
                ? []
                : await db.PlanGoals.AsNoTracking().Where(g => g.AuthUserId == userId && weekIds.Contains(g.PlanWeekId)).ToListAsync(ct);
            foreach (var goal in goalRows)
            {
                var week = weeks.FirstOrDefault(w => w.Id == goal.PlanWeekId);
                if (week is null) continue;
                var sid = subjectByCourseId.GetValueOrDefault(goal.CourseId)
                          ?? policy.SubjectIdForCourseName(goal.CourseName);
                if (!string.IsNullOrWhiteSpace(sid))
                    goals.Add(new GoalWindow(sid, DateOnly.FromDateTime(week.StartDate), DateOnly.FromDateTime(week.EndDate), goal.TopicScope));
            }

            var context = BuildPlanningContext(userId, now, policy, seed, subjects, existingSessions, evidenceSessions,
                taskBySession, mastery, summaries, goals, feedbackBySession);
            var plannedItems = new List<ScheduleProposalItemDto>();
            var plannedSlots = new List<ScheduledTopic>();
            var existingFutureSlots = existingSessions
                .Where(s => s.StartTime >= now.Date && !string.IsNullOrWhiteSpace(s.Topic))
                .Select(s =>
                {
                    var task = taskBySession.GetValueOrDefault(s.Id);
                    var sid = task?.SubjectId;
                    if (string.IsNullOrWhiteSpace(sid)) sid = policy.SubjectIdForCourseName(s.CourseName) ?? "";
                    return new ScheduledTopic(sid, s.StartTime.Date, s.Topic ?? "");
                })
                .Where(x => x.SubjectId.Length > 0 && x.Topic.Length > 0)
                .ToList();

            var existingByDate = existingSessions.GroupBy(s => s.StartTime.Date)
                .ToDictionary(g => g.Key, g => g.ToList());
            var existingWeekMinutes = existingSessions
                .GroupBy(s => StartOfIsoWeek(s.StartTime))
                .ToDictionary(g => g.Key, g => g.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
            var allocatedByWeek = new Dictionary<DateTime, int>();

            // Adaptation of the already-written future horizon: the timetable is normally full,
            // so new evidence could never reach it if this pass only filled blank gaps. We may
            // replace only untouched tasks created by an earlier auto-rule change set, at the
            // SAME time/subject/duration, when the new evidence makes another topic clearly
            // better. Manual tasks and tasks from a coach-confirmed draft are never candidates.
            var autoGroupIds = (await db.AiChangeSets.AsNoTracking()
                    .Where(c => c.AuthUserId == userId && c.Kind == "schedule" && c.Model == AutoModel)
                    .Select(c => c.Id).ToListAsync(ct))
                .Select(id => $"ai-{id}").ToHashSet(StringComparer.Ordinal);
            var timerSessionIds = (await db.TimerState.AsNoTracking()
                    .Where(t => t.AuthUserId == userId && t.SessionId != null)
                    .Select(t => t.SessionId!.Value).ToListAsync(ct))
                .ToHashSet();
            var replacementItems = BuildReplacementItems(context, existingSessions, taskBySession, autoGroupIds,
                timerSessionIds, existingFutureSlots, plannedSlots, now, horizonEnd, feedbackBySession);
            var needScores = ComputeSubjectNeedScores(context);
            var emphasisByWeek = new Dictionary<DateTime, Dictionary<DateOnly, string>>();

            for (var date = planningFrom; date <= horizonEnd; date = date.AddDays(1))
            {
                var mode = dayModes.GetValueOrDefault(date) ?? "";
                // Rest is the only mode with no teaching periods. Reduced/minimum days keep their
                // smaller whole-period budgets (3 / 1 periods); nothing is ever added after school.
                if (string.Equals(mode, "rest", StringComparison.Ordinal)) continue;
                if (date == now.Date && now.TimeOfDay >= policy.LatestEnd.ToTimeSpan()) continue;

                var sessionsToday = existingByDate.GetValueOrDefault(date) ?? [];
                var existingTodayMinutes = sessionsToday.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes);
                var dayBudget = policy.BudgetForDate(date, mode);
                var remainingTodayMinutes = Math.Max(0, dayBudget - existingTodayMinutes);
                if (remainingTodayMinutes < EffectivePlanPolicy.PeriodMinutes) continue;

                var weekKey = StartOfIsoWeek(date);
                var usedThisWeek = existingWeekMinutes.GetValueOrDefault(weekKey) + allocatedByWeek.GetValueOrDefault(weekKey);
                var remainingWeekMinutes = Math.Max(0, policy.WeeklyMinutes - usedThisWeek);
                var maxNewByBudget = remainingTodayMinutes / EffectivePlanPolicy.PeriodMinutes;
                var maxNewByWeek = remainingWeekMinutes / EffectivePlanPolicy.PeriodMinutes;
                if (maxNewByBudget <= 0 || maxNewByWeek <= 0) continue;

                // Fixed seven-period day. A slot is available only as a complete 50-minute window:
                // past slots (today), breaks and any overlap with an existing/protected task are
                // never touched. There is no free-interval placement or 5-minute padding.
                var fullDaySlots = policy.Periods
                    .Take(Math.Min(policy.Periods.Count, dayBudget / EffectivePlanPolicy.PeriodMinutes))
                    .ToList();
                var availableSlots = fullDaySlots.Where(period =>
                {
                    var slotStart = date + period.StartsAt.ToTimeSpan();
                    var slotEnd = date + period.EndsAt.ToTimeSpan();
                    if (date == now.Date && slotStart <= now) return false;
                    return !sessionsToday.Any(s => s.StartTime < slotEnd && s.EndTime > slotStart);
                }).ToList();
                var slotsToFill = Math.Min(availableSlots.Count, Math.Min(maxNewByBudget, maxNewByWeek));
                if (slotsToFill <= 0) continue;
                var chosenSlots = availableSlots.Take(slotsToFill).ToList();
                var arranged = ArrangeDaySubjects(context, date, chosenSlots, sessionsToday, fullDaySlots.Count,
                    slotsToFill, needScores, emphasisByWeek, taskBySession, policy);
                if (arranged.Count == 0) continue;

                var phase = PhaseFor(context, date);
                var dayMins = 0;
                var carryMinutes = 0;
                var selectedBySubject = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var existingTodayTopics = sessionsToday
                    .GroupBy(s => SubjectIdOfSession(s, taskBySession, policy))
                    .ToDictionary(g => g.Key, g => g.Select(s => s.Topic ?? "").Where(t => t.Length > 0).ToList());
                var skippedSlots = new HashSet<int>();
                foreach (var slot in chosenSlots)
                {
                    if (skippedSlots.Contains(slot.Index)) continue;
                    if (!arranged.TryGetValue(slot.Index, out var subjectId)
                        || !subjectById.TryGetValue(subjectId, out var course)) continue;
                    var candidates = GetScoredCandidates(context, course, date,
                        existingFutureSlots, plannedSlots, phase);
                    var selectedTopics = selectedBySubject.GetValueOrDefault(course.Id) ?? [];
                    var existingTopics = existingTodayTopics.GetValueOrDefault(course.Id) ?? [];
                    AutoCandidate? picked = null;
                    foreach (var candidate in candidates)
                    {
                        if (selectedTopics.Any(t => SameTopic(t, candidate.Topic))) continue;
                        if (existingTopics.Any(t => SameTopic(t, candidate.Topic))) continue;
                        if (candidate.IsOverdue
                            && carryMinutes + EffectivePlanPolicy.PeriodMinutes > MaxCarryMinutesPerDay) continue;
                        picked = candidate;
                        break;
                    }
                    if (picked is null) continue;
                    picked.TaskType = DetermineTaskType(picked, phase);
                    var start = date + slot.StartsAt.ToTimeSpan();
                    var end = date + slot.EndsAt.ToTimeSpan();

                    // Content known to exceed one 50-minute period is split only into two adjacent
                    // periods of the same subject. The 10/20-minute real break between them stays
                    // untouched. The pair shares topic, resources, mapping and acceptance, and the
                    // second half resumes from the first half's feedback/resume position.
                    var nextSlot = chosenSlots.FirstOrDefault(p => p.Index == slot.Index + 1);
                    var canSplit = nextSlot is not null
                                   && !skippedSlots.Contains(nextSlot.Index)
                                   && arranged.GetValueOrDefault(nextSlot.Index) == course.Id
                                   && picked.DurationMinutes is > EffectivePlanPolicy.PeriodMinutes;
                    if (canSplit)
                    {
                        var continuityGroup = $"auto-cont-{date:yyyyMMdd}-{slot.Index:00}-{course.Id}";
                        var firstStart = start;
                        var firstEnd = end;
                        var secondStart = date + nextSlot!.StartsAt.ToTimeSpan();
                        var secondEnd = date + nextSlot.EndsAt.ToTimeSpan();
                        for (var part = 1; part <= 2; part++)
                        {
                            var partStart = part == 1 ? firstStart : secondStart;
                            var partEnd = part == 1 ? firstEnd : secondEnd;
                            var texts = BuildContinuityTaskText(picked, course, phase,
                                EffectivePlanPolicy.PeriodMinutes, context, part, 2);
                            plannedItems.Add(new ScheduleProposalItemDto
                            {
                                TempId = $"auto-{date:yyyyMMdd}-{plannedItems.Count + 1:000}",
                                CourseId = course.CourseId,
                                CourseName = course.Name,
                                CourseColor = course.Color,
                                SubjectId = course.Id,
                                Topic = Truncate(picked.Topic, 120),
                                Start = partStart,
                                End = partEnd,
                                Minutes = EffectivePlanPolicy.PeriodMinutes,
                                TaskType = picked.TaskType,
                                Instructions = texts.Instructions,
                                Acceptance = texts.Acceptance,
                                MappingKeys = picked.MappingKeys.ToList(),
                                Resources = picked.ResourceKeys.Select(k => new ScheduleProposalResourceDto { Key = k, Role = "primary" }).ToList(),
                                Action = "add",
                                Reason = Truncate($"固定第{FixedPeriodNumber(policy, part == 1 ? slot : nextSlot!)}节（50分钟，连续课程 {part}/2）；{picked.Reason}", 400),
                                StrictSlotPolicy = true,
                                ContinuityGroup = continuityGroup,
                                PartIndex = part,
                                PartCount = 2,
                            });
                            plannedSlots.Add(new ScheduledTopic(course.Id, date, picked.Topic));
                        }
                        skippedSlots.Add(nextSlot.Index);
                        selectedTopics.Add(picked.Topic);
                        carryMinutes += picked.IsOverdue ? MaxCarryMinutesPerDay : 0;
                        dayMins += 2 * EffectivePlanPolicy.PeriodMinutes;
                    }
                    else
                    {
                        var texts = BuildTaskText(picked, course, phase, EffectivePlanPolicy.PeriodMinutes, context);
                        plannedItems.Add(new ScheduleProposalItemDto
                        {
                            TempId = $"auto-{date:yyyyMMdd}-{plannedItems.Count + 1:000}",
                            CourseId = course.CourseId,
                            CourseName = course.Name,
                            CourseColor = course.Color,
                            SubjectId = course.Id,
                            Topic = Truncate(picked.Topic, 120),
                            Start = start,
                            End = end,
                            Minutes = EffectivePlanPolicy.PeriodMinutes,
                            TaskType = picked.TaskType,
                            Instructions = texts.Instructions,
                            Acceptance = texts.Acceptance,
                            MappingKeys = picked.MappingKeys.ToList(),
                            Resources = picked.ResourceKeys.Select(k => new ScheduleProposalResourceDto { Key = k, Role = "primary" }).ToList(),
                            Action = "add",
                            Reason = Truncate($"固定第{FixedPeriodNumber(policy, slot)}节（50分钟）；{picked.Reason}", 400),
                            StrictSlotPolicy = true,
                        });
                        plannedSlots.Add(new ScheduledTopic(course.Id, date, picked.Topic));
                        selectedTopics.Add(picked.Topic);
                        carryMinutes += picked.IsOverdue ? EffectivePlanPolicy.PeriodMinutes : 0;
                        dayMins += EffectivePlanPolicy.PeriodMinutes;
                    }
                    selectedBySubject[course.Id] = selectedTopics;
                }

                if (dayMins > 0)
                    allocatedByWeek[weekKey] = allocatedByWeek.GetValueOrDefault(weekKey) + dayMins;
            }

            var allDraftItems = plannedItems.Concat(replacementItems).OrderBy(i => i.Start).ToList();
            if (allDraftItems.Count == 0)
            {
                var message = "未来 14 天已具备可执行课表，无需补充；未改动任何任务。";
                await SaveOutcomeAsync(userId, "up_to_date", message, now, horizonEnd, null, ct);
                return new AutoScheduleRunResult(false, false, "up_to_date", message, 0, 0, 0);
            }

            // Re-run the existing deterministic validator before creating the change set. Drop
            // only items the validator definitively rejects (for example a late manual addition
            // in the meantime), then validate once more so the stored load view matches the items.
            var items = allDraftItems;
            var validation = await validator.ValidateAsync(userId, profile.Id, items);
            if (items.Any(i => !i.Valid))
            {
                var rejected = items.Where(i => !i.Valid).ToList();
                logger.LogWarning("Auto schedule {UserId}: dropped {Count} invalid items: {Errors}",
                    userId, rejected.Count, string.Join(" | ", rejected.Take(3).Select(i => string.Join("; ", i.Errors))));
                items = items.Where(i => i.Valid).ToList();
                if (items.Count > 0)
                    validation = await validator.ValidateAsync(userId, profile.Id, items);
            }
            if (items.Count == 0 || items.Any(i => !i.Valid))
            {
                var detail = items.FirstOrDefault(i => !i.Valid)?.Errors.FirstOrDefault() ?? "没有可写入的任务";
                return await FailAsync(userId, "error", "自动排课未写入：生成内容未通过当前课表校验（" + detail + "）。", now, horizonEnd, null, ct);
            }

            var addedItems = items.Where(i => i.Action == "add").ToList();
            var replacedItems = items.Where(i => i.Action == "replace").ToList();
            var addedMinutes = addedItems.Sum(i => i.Minutes);
            var replacedMinutes = replacedItems.Sum(i => i.Minutes);
            var dates = items.Select(i => i.Start.Date).Distinct().Count();
            var title = $"自动排课 · {items[0].Start:MM-dd}～{items[^1].Start:MM-dd}（{dates}天）";
            var adaptation = $"依据：历史学习记录 {context.Attempts.Count} 条、独立练习 {context.Attempts.Count(a => a.CorrectCount is not null && a.TotalCount > 0)} 条、" +
                             $"自评 {context.Attempts.Count(a => !string.IsNullOrWhiteSpace(a.Feedback))} 条、掌握记录 {context.Mastery.Count} 条、" +
                             $"AI 教师摘要 {context.Summaries.Count} 条。";
            var summaryText = $"自动排课（{dates} 天）：新增 {addedItems.Count} 项 / {addedMinutes} 分钟"
                              + (replacedItems.Count > 0
                                  ? $"，按最新学情调整 {replacedItems.Count} 项 / {replacedMinutes} 分钟"
                                  : "")
                              + $"。{adaptation}";
            var proposal = new ScheduleProposalDto
            {
                Title = title,
                Summary = summaryText,
                CanApply = true,
                Items = items,
                Conflicts = validation.Conflicts,
                Warnings = validation.Warnings,
                WeeklyBudgets = validation.WeeklyBudgets,
                DayLoads = validation.DayLoads,
                RequestText = "自动排课模式已开启：系统自动补充未来空白课表并按最新学情调整未触碰的自动任务，无需逐次确认；不改已完成/已计时/有记录/手工任务。",
                RequiresBudgetConfirmation = validation.WeeklyBudgets.Any(b => b.RequiresConfirmation),
            };
            var entity = new AiChangeSetEntity
            {
                AuthUserId = userId,
                Kind = "schedule",
                Status = "draft",
                Title = title,
                RequestText = proposal.RequestText,
                Model = AutoModel,
                PayloadJson = JsonSerializer.Serialize(proposal, PlanJson),
                CreatedAt = now,
            };
            db.AiChangeSets.Add(entity);
            await db.SaveChangesAsync(ct);

            var applied = await coach.ApplyAsync(userId, entity.Id, confirmShortWeek: true);
            if (applied.Outcome != ServiceOutcome.Success || applied.Value is null)
            {
                var failed = await db.AiChangeSets.FirstOrDefaultAsync(c => c.AuthUserId == userId && c.Id == entity.Id, ct);
                if (failed is not null && failed.Status == "draft")
                {
                    failed.Status = "rejected";
                    failed.ValidationJson = JsonSerializer.Serialize(new { error = applied.Error ?? "apply failed" }, PlanJson);
                    await db.SaveChangesAsync(ct);
                }
                var message = "自动排课写入失败，未改动任何任务：" + (applied.Error ?? "校验未通过");
                await SaveOutcomeAsync(userId, "error", message, now, horizonEnd, null, ct);
                return new AutoScheduleRunResult(false, false, "error", message, 0, 0, 0);
            }

            var appliedMessage = $"已写入自动排课批次（{dates} 天）：新增 {addedItems.Count} 项 / {addedMinutes} 分钟"
                                 + (replacedItems.Count > 0 ? $"，调整 {replacedItems.Count} 项 / {replacedMinutes} 分钟" : "")
                                 + $"；未来 {HorizonDays} 天滚动维护，未一次性写入高考前全部计划。";
            await SaveOutcomeAsync(userId, "filled", appliedMessage, now, horizonEnd, entity.Id, ct);
            return new AutoScheduleRunResult(true, false, "filled", appliedMessage, entity.Id, addedItems.Count, addedMinutes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Auto schedule run failed for user {UserId}", userId);
            try
            {
                await SaveOutcomeAsync(userId, "error", "自动排课检查异常，未写入或只完成了已提交批次；下次检查会自动重试。", now, null, null, CancellationToken.None);
            }
            catch (Exception saveException)
            {
                logger.LogError(saveException, "Could not persist auto schedule failure for user {UserId}", userId);
            }
            return new AutoScheduleRunResult(false, false, "error", "自动排课检查异常，下次会自动重试；已有任务和记录未变。", 0, 0, 0);
        }
        finally
        {
            try
            {
                await db.PlanAutoScheduleStates
                    .Where(s => s.AuthUserId == userId && s.RunLeaseOwner == leaseOwner)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.RunLeaseUntil, (DateTime?)null)
                        .SetProperty(x => x.RunLeaseOwner, (string?)null), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not clear auto schedule lease for user {UserId}", userId);
            }
        }
    }

    private async Task<AutoScheduleRunResult> FailAsync(
        int userId, string status, string message, DateTime now, DateTime? horizonEnd, int? changeSetId, CancellationToken ct)
    {
        await SaveOutcomeAsync(userId, status, message, now, horizonEnd, changeSetId, ct);
        return new AutoScheduleRunResult(false, false, status, message, changeSetId ?? 0, 0, 0);
    }

    private async Task SaveOutcomeAsync(
        int userId, string status, string message, DateTime now, DateTime? horizonEnd, int? changeSetId, CancellationToken ct)
    {
        var state = await db.PlanAutoScheduleStates.FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        if (state is null) return;
        state.LastRunAt = now;
        state.LastStatus = status;
        state.LastMessage = Truncate(message, 1200);
        if (horizonEnd.HasValue) state.LastHorizonEnd = horizonEnd.Value;
        if (status is "filled" or "up_to_date")
        {
            // D7 school-day evidence: remember the last complete planning pass even if a later
            // run fails or the user pauses automatic scheduling.
            state.LastSuccessRunAt = now;
            state.LastSuccessHorizonEnd = horizonEnd ?? state.LastSuccessHorizonEnd ?? state.LastHorizonEnd;
        }
        if (changeSetId.HasValue) state.LastChangeSetId = changeSetId.Value;
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    // ── settings / state / takeover ───────────────────────────────────────

    private async Task EnsureAutoSettingsAsync(int userId, CancellationToken ct)
    {
        var settings = await db.Settings.FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        if (settings is null)
        {
            settings = new UserSettingsEntity { AuthUserId = userId };
            db.Settings.Add(settings);
        }
        var changed = false;
        // One fixed policy. Legacy 390/2730 or 08:00/540/3780 rows are normalised here so the
        // persisted configuration and the code agree; EffectivePlanPolicy already ignores them.
        if (!string.Equals(settings.PlanStartTime, "10:00", StringComparison.Ordinal))
        { settings.PlanStartTime = "10:00"; changed = true; }
        if (!string.Equals(settings.PlanEndTime, "18:00", StringComparison.Ordinal))
        { settings.PlanEndTime = "18:00"; changed = true; }
        if (settings.PlanNormalDayMinutes != EffectivePlanPolicy.DefaultNormalDayMinutes)
        { settings.PlanNormalDayMinutes = EffectivePlanPolicy.DefaultNormalDayMinutes; changed = true; }
        if (settings.PlanWeeklyMinutes != EffectivePlanPolicy.DefaultWeeklyMinutes)
        { settings.PlanWeeklyMinutes = EffectivePlanPolicy.DefaultWeeklyMinutes; changed = true; }
        if (!string.Equals(settings.StudyDays, "0,1,2,3,4,5,6", StringComparison.Ordinal))
        {
            settings.StudyDays = "0,1,2,3,4,5,6"; changed = true;
        }
        if (!changed) return;
        await db.SaveChangesAsync(ct);
        await settingsCacheVersion.BumpAsync(userId);
    }

    private async Task<PlanProfileEntity?> ActiveProfileAsync(int userId, CancellationToken ct) =>
        await db.PlanProfiles.AsNoTracking()
            .Where(p => p.AuthUserId == userId && p.Status == "active")
            .OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);

    private async Task<int> AdoptFutureDraftsAsync(
        int userId, DateTime now, PlanProfileEntity profile, CancellationToken ct)
    {
        var horizonEnd = now.Date.AddDays(HorizonDays);
        var lastDate = profile.ExamFirstDay?.Date.AddDays(-1) ?? horizonEnd;
        if (horizonEnd > lastDate) horizonEnd = lastDate;
        var drafts = await db.AiChangeSets.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule" && c.Status == "draft" && c.Model != AutoModel)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToListAsync(ct);
        var adopted = 0;
        foreach (var draft in drafts)
        {
            var proposal = DeserializeProposal(draft.PayloadJson);
            if (proposal is null || !proposal.CanApply || proposal.Items.Count == 0) continue;
            if (!proposal.Items.All(i => i.Valid
                                         && (string.IsNullOrWhiteSpace(i.Action) || i.Action == "add")
                                         && i.Start > now && i.End.Date == i.Start.Date
                                         && i.Start.Date >= now.Date && i.Start.Date <= horizonEnd))
                continue;
            try
            {
                var result = await coach.ApplyAsync(userId, draft.Id, confirmShortWeek: true);
                if (result.Outcome == ServiceOutcome.Success) adopted++;
                else logger.LogWarning("Could not adopt old schedule draft {DraftId} for user {UserId}: {Error}",
                    draft.Id, userId, result.Error);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not adopt old schedule draft {DraftId} for user {UserId}", draft.Id, userId);
            }
        }
        return adopted;
    }

    private async Task SupersedeFutureDraftsAsync(int userId, DateTime now, CancellationToken ct)
    {
        var drafts = await db.AiChangeSets
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule" && c.Status == "draft" && c.Model != AutoModel)
            .ToListAsync(ct);
        var changed = false;
        foreach (var draft in drafts)
        {
            var proposal = DeserializeProposal(draft.PayloadJson);
            if (proposal is null || !proposal.Items.Any(i => i.Start.Date >= now.Date)) continue;
            draft.Status = "superseded";
            changed = true;
        }
        if (changed) await db.SaveChangesAsync(ct);
    }

    // ── planning data/context ─────────────────────────────────────────────

    private async Task<List<SubjectInfo>> LoadSubjectsAsync(
        int userId, PlanProfileEntity profile, EffectivePlanPolicy policy, LaunchPlanDocument seed, CancellationToken ct)
    {
        var planSubjects = await db.PlanSubjects.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.PlanProfileId == profile.Id).ToListAsync(ct);
        var custom = await db.CustomCourses.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.StudyProgramId == profile.StudyProgramId).ToListAsync(ct);
        var result = new List<SubjectInfo>();
        foreach (var subjectSeed in seed.Subjects)
        {
            var plan = planSubjects.FirstOrDefault(s =>
                string.Equals(s.Name, subjectSeed.Name, StringComparison.Ordinal)
                || string.Equals(policy.SubjectIdForCourseName(s.Name), subjectSeed.Id, StringComparison.Ordinal));
            if (plan is null) continue;
            var course = custom.FirstOrDefault(c => StudyProgramCatalog.CustomCourseIdOffset + c.Id == plan.CourseId)
                         ?? custom.FirstOrDefault(c => string.Equals(c.Name, subjectSeed.Name, StringComparison.Ordinal));
            if (course is null) continue;
            result.Add(new SubjectInfo(
                subjectSeed.Id,
                string.IsNullOrWhiteSpace(course.Name) ? subjectSeed.Name : course.Name,
                plan.CourseId,
                string.IsNullOrWhiteSpace(course.Color) ? "#6C5CE7" : course.Color,
                subjectSeed));
        }
        // Keep the declared subject order so equal-priority ties are deterministic.
        result.Sort((a, b) => SubjectIndex(a.Id).CompareTo(SubjectIndex(b.Id)));
        return result;
    }

    private PlanningContext BuildPlanningContext(
        int userId, DateTime now, EffectivePlanPolicy policy, LaunchPlanDocument seed,
        List<SubjectInfo> subjects, List<StudySessionEntity> scheduledSessions, List<StudySessionEntity> evidenceSessions,
        Dictionary<int, PlanLaunchTaskEntity> taskBySession, List<MasteryRow> mastery, List<SummaryRow> summaries,
        List<GoalWindow> goals, IReadOnlyDictionary<int, CoreOnlyFeedbackRecordEntity> feedbackBySession)
    {
        var subjectIds = subjects.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var attempts = new List<AttemptRow>();
        var overdue = new List<OverdueRow>();
        foreach (var session in evidenceSessions)
        {
            taskBySession.TryGetValue(session.Id, out var task);
            feedbackBySession.TryGetValue(session.Id, out var feedback);
            var sid = task?.SubjectId;
            if (string.IsNullOrWhiteSpace(sid)) sid = policy.SubjectIdForCourseName(session.CourseName) ?? "";
            if (!subjectIds.Contains(sid)) continue;
            // Prefer D5's explicit feedback for the fields it carries, keeping a legacy confirmed
            // duration/completion when D5 has not made a duration decision (compatibility rule).
            var hasRecord = feedback is not null || LegacyFeedbackEvidence.HasLegacyRecord(task, session);
            var started = task is not null && (task.RunStartedAt is not null || task.AccumulatedSeconds > 0);
            var completed = session.IsCompleted || feedback?.Completed == true || task?.CompletedAt is not null;
            if (completed || hasRecord)
            {
                attempts.Add(new AttemptRow(
                    sid, session.Topic ?? "", session.StartTime.Date, completed, hasRecord,
                    feedback?.CorrectCount ?? task?.CorrectCount, feedback?.TotalCount ?? task?.TotalCount,
                    !string.IsNullOrWhiteSpace(feedback?.SelfFeedback) ? feedback!.SelfFeedback : task?.SelfFeedback ?? "",
                    feedback?.Blocker ?? task?.Blocker ?? "",
                    feedback?.SelfNote ?? task?.SelfNote ?? "",
                    feedback?.VideoResumeSeconds ?? task?.VideoResumeSeconds,
                    feedback?.ActualMinutes ?? task?.ActualMinutes,
                    task?.TaskKey ?? ""));
            }

            if (!completed && !hasRecord && !started
                && AiPlanWeekPlanner.IsAppGeneratedTaskKey(task?.TaskKey)
                && session.EndTime < now
                && session.StartTime.Date >= now.Date.AddDays(-OverdueLookbackDays))
            {
                overdue.Add(new OverdueRow(sid, session.Topic ?? "", session.StartTime.Date,
                    (int)Math.Max(0, (session.EndTime - session.StartTime).TotalMinutes)));
            }
        }
        return new PlanningContext(userId, now, policy, seed, subjects, attempts, mastery, summaries, overdue, goals);
    }

    private sealed class PlanningContext(
        int userId, DateTime now, EffectivePlanPolicy policy, LaunchPlanDocument seed, List<SubjectInfo> subjects,
        List<AttemptRow> attempts, List<MasteryRow> mastery, List<SummaryRow> summaries, List<OverdueRow> overdue,
        List<GoalWindow> goals)
    {
        public int UserId { get; } = userId;
        public DateTime Now { get; } = now;
        public DateTime Today { get; } = now.Date;
        public EffectivePlanPolicy Policy { get; } = policy;
        public LaunchPlanDocument Seed { get; } = seed;
        public List<SubjectInfo> Subjects { get; } = subjects;
        public List<AttemptRow> Attempts { get; } = attempts;
        public List<MasteryRow> Mastery { get; } = mastery;
        public List<SummaryRow> Summaries { get; } = summaries;
        public List<OverdueRow> Overdue { get; } = overdue;
        public List<GoalWindow> Goals { get; } = goals;
    }

    private sealed record SubjectInfo(string Id, string Name, int CourseId, string Color, LaunchSubjectSeed Seed);
    private sealed record AttemptRow(
        string SubjectId, string Topic, DateTime Date, bool Completed, bool HasRecord,
        int? CorrectCount, int? TotalCount, string Feedback, string Blocker, string SelfNote,
        int? ResumeSeconds, int? ActualMinutes, string TaskKey);
    private sealed record MasteryRow(string SubjectId, string Topic, string Level, DateTime Date);
    private sealed record SummaryRow(
        string SubjectId, string Topic, string Feedback, string WeakText, string RecommendText, DateTime Date);
    private sealed record OverdueRow(string SubjectId, string Topic, DateTime Date, int Minutes);
    private sealed record GoalWindow(string SubjectId, DateOnly Start, DateOnly End, string Scope);
    private sealed record ScheduledTopic(string SubjectId, DateTime Date, string Topic);
    private sealed record PhaseInfo(int Index, string Name, string Goal);
    private sealed record TaskTexts(string Instructions, string Acceptance);

    private sealed class AutoCandidate
    {
        public string SubjectId { get; set; } = "";
        public string Topic { get; set; } = "";
        public string CandidateId { get; set; } = "";
        public string Source { get; set; } = "catalog";
        public List<string> MappingKeys { get; set; } = [];
        public List<string> ResourceKeys { get; set; } = [];
        public int? ResumeSeconds { get; set; }
        public int? DurationMinutes { get; set; }
        public bool IsOverdue { get; set; }
        public bool Weak { get; set; }
        public bool Strong { get; set; }
        public bool NewContent { get; set; }
        public string TaskType { get; set; } = "diagnose_then_learn";
        public string Reason { get; set; } = "";
        public double Score { get; set; }
    }

    // ── candidates / scoring ──────────────────────────────────────────────

    private List<AutoCandidate> GetScoredCandidates(
        PlanningContext context, SubjectInfo subject, DateTime date,
        IReadOnlyList<ScheduledTopic> existingFuture, IReadOnlyList<ScheduledTopic> plannedSlots, PhaseInfo phase)
    {
        var pool = new Dictionary<string, AutoCandidate>(StringComparer.Ordinal);
        void AddOrMerge(AutoCandidate candidate)
        {
            var key = NormalizeKey(candidate.Topic);
            if (key.Length == 0) return;
            if (pool.TryGetValue(key, out var existing))
            {
                if (string.IsNullOrEmpty(existing.CandidateId)) existing.CandidateId = candidate.CandidateId;
                foreach (var mk in candidate.MappingKeys) if (!existing.MappingKeys.Contains(mk, StringComparer.Ordinal)) existing.MappingKeys.Add(mk);
                foreach (var rk in candidate.ResourceKeys) if (!existing.ResourceKeys.Contains(rk, StringComparer.Ordinal)) existing.ResourceKeys.Add(rk);
                existing.DurationMinutes ??= candidate.DurationMinutes;
                return;
            }
            pool[key] = candidate;
        }

        // 1) The plan's own date-specific focus: V5 rolling table in December, the imported
        // week goals for January/February. After that the stage goal + catalogue + evidence take
        // over; no fixed whole-year topic list is invented.
        foreach (var topic in FocusTopics(context, subject.Id, date))
        {
            var mapping = FindBestMapping(subject.Seed, topic);
            var mappingKeys = mapping is null ? [] : new List<string> { mapping.Id };
            var resourceKeys = mapping is null ? [] : ResourceKeysFor(mapping, subject.Seed, context.Seed);
            AddOrMerge(new AutoCandidate
            {
                SubjectId = subject.Id, Topic = topic, CandidateId = mapping?.Id ?? $"focus:{NormalizeKey(topic)}",
                Source = "focus", MappingKeys = mappingKeys, ResourceKeys = resourceKeys,
                DurationMinutes = mapping?.DurationMinutes,
            });
        }

        // 2) The 118 embedded catalogue mappings: the normal subject progression, reused by the
        // stage planner for the later months.
        foreach (var mapping in subject.Seed.Catalog)
        {
            var topic = CatalogTopic(mapping);
            AddOrMerge(new AutoCandidate
            {
                SubjectId = subject.Id, Topic = topic, CandidateId = mapping.Id, Source = "catalog",
                MappingKeys = [mapping.Id], ResourceKeys = ResourceKeysFor(mapping, subject.Seed, context.Seed),
                DurationMinutes = mapping.DurationMinutes,
            });
        }

        // 3) Real evidence topics that are not in the catalogue yet (for example a retest of a
        // recent wrong-question topic). They give the adaptation logic concrete retest targets.
        var evidenceTopics = context.Attempts.Where(a => a.SubjectId == subject.Id && !string.IsNullOrWhiteSpace(a.Topic))
            .OrderByDescending(a => a.Date).Select(a => a.Topic).Take(80)
            .Concat(context.Overdue.Where(o => o.SubjectId == subject.Id).Select(o => o.Topic))
            .Concat(context.Mastery.Where(m => m.SubjectId == subject.Id).Select(m => m.Topic))
            .Concat(context.Summaries.Where(n => n.SubjectId.Length == 0 || n.SubjectId == subject.Id).Select(n => n.Topic))
            .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).ToList();
        foreach (var topic in evidenceTopics)
        {
            if (pool.Values.Any(p => TopicSimilarity(p.Topic, topic) >= 0.78)) continue;
            var mapping = FindBestMapping(subject.Seed, topic);
            AddOrMerge(new AutoCandidate
            {
                SubjectId = subject.Id, Topic = topic.Trim(), CandidateId = $"evidence:{NormalizeKey(topic)}",
                Source = "evidence",
                MappingKeys = mapping is null ? [] : new List<string> { mapping.Id },
                ResourceKeys = mapping is null ? [] : ResourceKeysFor(mapping, subject.Seed, context.Seed),
                DurationMinutes = mapping?.DurationMinutes,
            });
        }

        var candidates = pool.Values.ToList();
        foreach (var candidate in candidates)
            ScoreCandidate(context, subject, date, candidate, existingFuture, plannedSlots, phase);

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Source == "focus")
            .ThenBy(c => c.CandidateId, StringComparer.Ordinal)
            .ToList();
    }

    private static string CatalogTopic(LaunchCatalogMappingSeed mapping)
    {
        if (mapping.Topic.Contains("真题综合训练", StringComparison.Ordinal)
            || mapping.Topic.Contains("综合训练候选", StringComparison.Ordinal))
            return $"{mapping.Locator}·真题训练";
        return mapping.Topic;
    }

    private static LaunchCatalogMappingSeed? FindBestMapping(LaunchSubjectSeed subject, string topic)
    {
        LaunchCatalogMappingSeed? best = null;
        var bestScore = 0.0;
        foreach (var mapping in subject.Catalog)
        {
            var score = Math.Max(
                TopicSimilarity(topic, mapping.Topic),
                TopicSimilarity(topic, mapping.Topic + " " + mapping.Locator));
            if (score > bestScore) { bestScore = score; best = mapping; }
        }
        return bestScore >= 0.32 ? best : null;
    }

    private static List<string> ResourceKeysFor(LaunchCatalogMappingSeed mapping, LaunchSubjectSeed subject, LaunchPlanDocument seed)
    {
        var assets = seed.ResourceAccess.LaunchAssetLocators
            .Where(a => a.RootId == mapping.LocatorRootId
                        && (string.IsNullOrWhiteSpace(a.SubjectId) || a.SubjectId == subject.Id))
            .ToList();
        if (assets.Count == 0) return [];
        var label = mapping.Topic + " " + mapping.Locator + " " + mapping.LookupHint.Topic + " " + mapping.LookupHint.SectionOrFilenameLabel;
        var matched = assets.Where(a => a.MatchAllKeywords.Any(k =>
                k.Length >= 2 && label.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToList();
        if (matched.Count == 0 && assets.Count == 1) matched = assets;
        return matched.Select(a => a.Id).ToList();
    }

    private static List<string> FocusTopics(PlanningContext context, string subjectId, DateTime date)
    {
        var day = DateOnly.FromDateTime(date.Date);
        var raw = "";
        // V5's rolling table is authoritative for its own (December) horizon.
        if (context.Policy.TopicAuthorityFor(date) == "v5_rolling")
            raw = context.Policy.RollingTopicFor(date, subjectId) ?? "";
        if (raw.Length == 0)
        {
            var goal = context.Goals.FirstOrDefault(g => g.SubjectId == subjectId && day >= g.Start && day <= g.End);
            raw = goal?.Scope ?? "";
        }
        if (raw.Length == 0) return [];
        return SplitTopics(raw);
    }

    private static List<string> SplitTopics(string raw)
    {
        var withoutBrackets = Regex.Replace(raw, @"[（(][^）)]*[）)]", "");
        var parts = Regex.Split(withoutBrackets, @"[、；;，,]|或");
        var result = new List<string>();
        foreach (var part in parts)
        {
            var text = part.Trim().Trim('。', '；', ';', ' ');
            text = Regex.Replace(text, @"^(达标进入|保留|优先|继续|安排|选择|完成)", "");
            text = text.Replace("余下小节", "", StringComparison.Ordinal)
                .Replace("选学", "", StringComparison.Ordinal)
                .Replace("按目录核实", "", StringComparison.Ordinal).Trim();
            if (text.Length < 2 || text is "补漏" or "轮换" or "订正") continue;
            if (!result.Contains(text, StringComparer.Ordinal)) result.Add(text);
        }
        return result;
    }

    private static PhaseInfo PhaseFor(PlanningContext context, DateTime date)
    {
        var day = DateOnly.FromDateTime(date.Date);
        var phases = context.Policy.Document.Phases;
        for (var i = 0; i < phases.Count; i++)
        {
            if (!DateOnly.TryParse(phases[i].Start, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) continue;
            if (!DateOnly.TryParse(phases[i].End, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)) continue;
            if (day >= start && day <= end) return new PhaseInfo(i, phases[i].Name, phases[i].Goal);
        }
        return new PhaseInfo(Math.Max(0, phases.Count - 1), "阶段复习", "");
    }

    private static void ScoreCandidate(
        PlanningContext context, SubjectInfo subject, DateTime date, AutoCandidate candidate,
        IReadOnlyList<ScheduledTopic> existingFuture, IReadOnlyList<ScheduledTopic> plannedSlots, PhaseInfo phase)
    {
        var attemptRows = context.Attempts.Where(a => a.SubjectId == subject.Id
            && TopicMatches(a.Topic, candidate.Topic)).OrderByDescending(a => a.Date).ToList();
        var masteryRows = context.Mastery.Where(m => m.SubjectId == subject.Id
            && TopicMatches(m.Topic, candidate.Topic)).OrderByDescending(m => m.Date).ToList();
        var summaryRows = context.Summaries.Where(n => (n.SubjectId.Length == 0 || n.SubjectId == subject.Id)
            && TopicMatches(n.Topic, candidate.Topic)).OrderByDescending(n => n.Date).ToList();
        var overdueRows = context.Overdue.Where(o => o.SubjectId == subject.Id
            && TopicMatches(o.Topic, candidate.Topic)).OrderByDescending(o => o.Date).ToList();

        var score = candidate.Source == "focus" ? 30 : candidate.Source == "catalog" ? 0 : 5;
        var weak = false;
        var strong = false;
        var reasons = new List<string>();

        if (masteryRows.Count > 0)
        {
            var level = masteryRows[0].Level;
            switch (level)
            {
                case "L0": score += 170; weak = true; reasons.Add("掌握记录为 L0，先回补基础再复测。"); break;
                case "L1": score += 150; weak = true; reasons.Add("掌握记录为 L1，安排针对性回补和复测。"); break;
                case "L2": score += 95; weak = true; reasons.Add("掌握记录为 L2，安排练习与复测。"); break;
                case "L3": score -= 30; strong = true; break;
                case "L4": score -= 60; strong = true; break;
            }
        }

        if (attemptRows.Count > 0)
        {
            var latest = attemptRows[0];
            var accuracy = latest.CorrectCount is int correct && latest.TotalCount is int total && total > 0
                ? correct / (double)total : (double?)null;
            if (latest.ResumeSeconds is > 0 && !latest.Completed)
            {
                score += 120;
                candidate.ResumeSeconds = latest.ResumeSeconds;
                reasons.Add($"上次视频续播到 {FormatSeconds(latest.ResumeSeconds.Value)}，先接着学。");
            }
            var feedback = (latest.Feedback ?? "").Trim().ToLowerInvariant();
            if (feedback == "not_understood")
            {
                score += 140; weak = true; reasons.Add("最近自评为未懂，优先安排针对性补习与复测。");
            }
            else if (feedback == "shaky")
            {
                score += 95; weak = true; reasons.Add("最近自评为不熟，安排同类练习后复测。");
            }
            else if (feedback == "mastered")
            {
                score -= 45; reasons.Add("最近自评已掌握；本次降低重复，只保留间隔检测。");
            }

            if (accuracy is double value)
            {
                if (value < 0.5) { score += 150; weak = true; reasons.Add($"最近独立练习 {latest.CorrectCount}/{latest.TotalCount}（{value:P0}），优先回补。"); }
                else if (value < 0.65) { score += 110; weak = true; reasons.Add($"最近独立练习 {latest.CorrectCount}/{latest.TotalCount}（{value:P0}），优先练习与复测。"); }
                else if (value < 0.8) { score += 65; weak = true; reasons.Add($"最近独立练习 {latest.CorrectCount}/{latest.TotalCount}（{value:P0}），继续巩固并复测。"); }
                else if (value >= 0.85) { score -= 50; strong = true; reasons.Add($"最近独立练习 {latest.CorrectCount}/{latest.TotalCount}（{value:P0}），降低重复频率。"); }
                else { score += 5; }
            }
            if (!string.IsNullOrWhiteSpace(latest.Blocker))
            {
                score += 50; weak = true;
                reasons.Add("上次卡点：" + Truncate(latest.Blocker, 60));
            }
            if (latest.SelfNote is { Length: > 0 } note
                && (note.Contains("不会", StringComparison.Ordinal) || note.Contains("不懂", StringComparison.Ordinal)
                    || note.Contains("没懂", StringComparison.Ordinal) || note.Contains("错", StringComparison.Ordinal)
                    || note.Contains("卡", StringComparison.Ordinal)))
            {
                score += 20; weak = true;
            }
            var daysAgo = (date.Date - latest.Date.Date).Days;
            if (latest.Completed || latest.HasRecord)
            {
                if (!weak)
                {
                    if (daysAgo <= 1) score -= 45;
                    else if (daysAgo <= 3) score -= 15;
                }
                if (strong)
                {
                    if (daysAgo < 7) score -= 70;
                    if (daysAgo < 3) score -= 80;
                }
                if (daysAgo >= 14) score += 15;
                if (!weak && string.IsNullOrWhiteSpace(latest.Feedback) && accuracy is null)
                {
                    score -= 15;
                    reasons.Add("上次已完成但没有检测反馈；本次少量检测后再判断是否已掌握。");
                }
            }
        }
        else if (masteryRows.Count == 0)
        {
            candidate.NewContent = true;
            score += 20;
            reasons.Add("尚未学习，按当前阶段正常推进。");
        }

        if (summaryRows.Count > 0)
        {
            var latestNote = summaryRows[0];
            var aiMatches = (!string.IsNullOrWhiteSpace(latestNote.WeakText) && TopicMatches(latestNote.WeakText, candidate.Topic))
                            || (!string.IsNullOrWhiteSpace(latestNote.RecommendText) && TopicMatches(latestNote.RecommendText, candidate.Topic));
            if (aiMatches)
            {
                score += 60; weak = true;
                reasons.Add("AI 老师摘要提到相关薄弱点，优先复测。");
            }
            var noteFeedback = latestNote.Feedback.Trim().ToLowerInvariant();
            if (noteFeedback is "not_understood" or "shaky") { score += 35; weak = true; }
            else if (noteFeedback == "mastered") score -= 15;
        }

        // Carry-over is deliberately only a next-day operation. The future horizon is usually
        // full, so a rare replacement slot on tomorrow can take the highest-priority missed task;
        // older misses are never dragged forward repeatedly into an unbounded backlog.
        if (overdueRows.Count > 0 && date.Date <= context.Today.AddDays(1))
        {
            var futureSame = existingFuture.Concat(plannedSlots)
                .Any(f => f.Date.Date != date.Date && f.SubjectId == subject.Id && SameTopic(f.Topic, candidate.Topic));
            if (!futureSame)
            {
                score += 110;
                candidate.IsOverdue = true;
                reasons.Add("最近有未完成任务，按优先级重排；同一天最多重排 90 分钟，不累积旧账。");
            }
        }

        // Count scheduled appearances on any OTHER day (previous planned days and later existing
        // days alike). This keeps the first fill and a later revision on the same scoring rule,
        // so an up-to-date timetable is not churned by a recomputation, and it also makes new
        // content progress instead of repeating yesterday's top catalogue topic.
        var futureCount = existingFuture.Concat(plannedSlots)
            .Count(f => f.Date.Date != date.Date && f.SubjectId == subject.Id && SameTopic(f.Topic, candidate.Topic));
        if (futureCount > 0)
            score -= weak ? 50 : 140;

        if (candidate.ResumeSeconds is not > 0) candidate.ResumeSeconds = null;
        candidate.Weak = weak;
        candidate.Strong = strong;
        candidate.Score = score;
        if (reasons.Count == 0) reasons.Add("按当前阶段正常推进。");
        candidate.Reason = string.Join(" ", reasons.Distinct(StringComparer.Ordinal));
    }

    private static bool TopicMatches(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return SameTopic(a, b) || TopicSimilarity(a, b) >= 0.45;
    }

    // Same rule as AiScheduleValidator.SameTopic, kept identical so the planner cannot propose
    // two tasks the validator will reject as "same day, same subject, same content".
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

    private static string NormalizeKey(string? text) =>
        string.Concat((text ?? "").ToList().Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static double TopicSimilarity(string? a, string? b)
    {
        var x = NormalizeKey(a);
        var y = NormalizeKey(b);
        if (x.Length == 0 || y.Length == 0) return 0;
        if (string.Equals(x, y, StringComparison.Ordinal)) return 1;
        if (x.Length >= 2 && y.Length >= 2
            && (x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal)))
            return 0.9;
        var ax = Bigrams(x);
        var ay = Bigrams(y);
        if (ax.Count == 0 || ay.Count == 0) return 0;
        var common = ax.Count(ay.Contains);
        return common / (double)Math.Min(ax.Count, ay.Count);
    }

    private static HashSet<string> Bigrams(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < text.Length; i++) set.Add(text.Substring(i, 2));
        return set;
    }

    private static string DetermineTaskType(AutoCandidate candidate, PhaseInfo phase)
    {
        if (candidate.ResumeSeconds is > 0) return "video";
        if (phase.Index == 3) return candidate.Weak ? "practice" : "paper";
        if (phase.Index == 4) return candidate.Weak ? "practice" : "review";
        if (candidate.Weak)
            return candidate.Reason.Contains("未懂", StringComparison.Ordinal)
                   || candidate.Reason.Contains("L0", StringComparison.Ordinal)
                   || candidate.Reason.Contains("L1", StringComparison.Ordinal)
                ? "diagnose_then_learn" : "practice";
        if (candidate.Strong) return "review";
        return candidate.NewContent ? "diagnose_then_learn" : "practice";
    }

    private static TaskTexts BuildTaskText(
        AutoCandidate candidate, SubjectInfo subject, PhaseInfo phase, int minutes, PlanningContext context)
    {
        var topic = candidate.Topic;
        var phaseName = string.IsNullOrWhiteSpace(phase.Name) ? "当前阶段" : phase.Name;
        var resourceLine = candidate.ResourceKeys.Count == 0
            ? "任务卡未附配套文件时，用同科已有讲义/错题或基础替代；不把找资料算作学习时间，也不假定文件存在。"
            : "先打开任务卡列出的已绑定资源；只显示待绑定时，按同样步骤使用已确认的同科替代资料。";
        string instructions;
        if (candidate.ResumeSeconds is > 0)
        {
            var resumeAt = FormatSeconds(candidate.ResumeSeconds.Value);
            instructions = $"【续学】{phaseName}·「{topic}」：从上次视频 {resumeAt} 处继续，不从头重看。边看边记关键模型；视频段落后闭卷完成 3–5 道对应基础题并订正。目标时段 {minutes} 分钟，按实际完成如实反馈，不把看完当掌握。{resourceLine}";
        }
        else if (phase.Index == 3 && candidate.TaskType == "paper")
        {
            instructions = $"【真题与模拟实战】「{topic}」：按考试节奏限时完成对应真题/模拟卷（从已绑定的{subject.Name}真题、模拟卷或分类卷中选取，不先看答案）；批改后按知识、审题、计算、节奏四类记录失分原因。目标时段 {minutes} 分钟。{resourceLine}";
        }
        else if (phase.Index == 4)
        {
            instructions = $"【考前冲刺】「{topic}」：只做基础保分与错题复测。先用 5 分钟回忆公式/结论，再闭卷限时完成基础题；错题当天订正并标记原因。目标时段 {minutes} 分钟。{resourceLine}";
        }
        else if (candidate.Weak)
        {
            instructions = $"【回补/复测】{phaseName}·「{topic}」：先用 3–5 分钟回忆关键结论并写下卡点；针对上次卡点做定向讲解或例题；随后闭卷完成 4–6 道基础/同类题并订正。不整段重复已会内容，不用看视频代替独立作答。目标时段 {minutes} 分钟。{resourceLine}";
        }
        else if (candidate.Strong)
        {
            instructions = $"【间隔保持】「{topic}」：不重听整段课。先用 5 分钟默写关键结论/公式，再限时完成 2–3 道混合题检查保持；全对则跳过重复学习，有错再回到回补。目标时段 {minutes} 分钟。{resourceLine}";
        }
        else
        {
            instructions = $"【正常推进】{phaseName}·「{topic}」：先做 3–5 道诊断题定位起点，再选听或精读对应讲义片段（不重复已会部分），整理关键模型，完成配套基础题并订正。目标时段 {minutes} 分钟。{resourceLine}";
        }

        var acceptance = candidate.TaskType switch
        {
            "video" => "记录续播后的完成位置、实际学习分钟、独立题正确数/总数、卡点与自评；未完成如实留空。",
            "paper" => "记录实际用时、得分或正确数/总数、错因分类与自评；未完成的试卷不记完成。",
            "review" => "记录 2–3 题独立正确数/总数、自评与是否保持；有错写清错因并进入复测。",
            "diagnose_then_learn" => "记录诊断题与配套题的独立正确数/总数（未做则留空）、卡点与自评；没有独立检测不标记掌握。",
            _ => "记录独立正确数/总数、卡点与自评；错题订正后写清错因，不编造成绩。",
        };
        return new TaskTexts(Truncate(instructions, 500), acceptance);
    }

    /// <summary>
    /// Replaces a small number of untouched automatic future tasks at the same time, subject and
    /// duration when the latest evidence makes another topic clearly better. This is what makes
    /// adaptation visible inside an already full 14-day horizon (weak points move earlier,
    /// mastered repetition yields to a remediation/retest topic) without touching manual tasks,
    /// real records, running timers or coach-confirmed drafts. The existing replace action is the
    /// only write mechanism used; all-or-nothing validation and rollback apply unchanged.
    /// </summary>
    private List<ScheduleProposalItemDto> BuildReplacementItems(
        PlanningContext context,
        List<StudySessionEntity> existingSessions,
        Dictionary<int, PlanLaunchTaskEntity> taskBySession,
        HashSet<string> autoGroupIds,
        HashSet<int> timerSessionIds,
        List<ScheduledTopic> existingFutureSlots,
        List<ScheduledTopic> plannedSlots,
        DateTime now,
        DateTime horizonEnd,
        IReadOnlyDictionary<int, CoreOnlyFeedbackRecordEntity> feedbackBySession)
    {
        const int maxRevisionsPerRun = 28;
        const double replacementMargin = 35;
        var result = new List<ScheduleProposalItemDto>();
        var subjectById = context.Subjects.ToDictionary(s => s.Id, s => s, StringComparer.Ordinal);
        var selectedByDay = new Dictionary<(DateTime Date, string SubjectId), List<string>>();
        var overdueUsedByDate = new Dictionary<DateTime, int>();

        var targets = existingSessions
            .Where(s => s.RecurrenceGroupId is { Length: > 0 } group && autoGroupIds.Contains(group)
                        && s.StartTime > now && s.StartTime.Date > now.Date
                        && s.StartTime.Date <= horizonEnd && !string.IsNullOrWhiteSpace(s.Topic)
                        && IsFixedPolicySlot(context.Policy, s.StartTime, s.EndTime))
            .OrderBy(s => s.StartTime).ThenBy(s => s.Id).ToList();

        foreach (var target in targets)
        {
            if (result.Count >= maxRevisionsPerRun) break;
            var targetTask = taskBySession.GetValueOrDefault(target.Id);
            if (targetTask is null
                || !IsUntouchedAutoTask(target, targetTask, timerSessionIds, now, feedbackBySession.ContainsKey(target.Id)))
                continue;
            if (!subjectById.TryGetValue(targetTask.SubjectId, out var subject)) continue;
            var date = target.StartTime.Date;
            var phase = PhaseFor(context, date);
            var candidates = GetScoredCandidates(context, subject, date, existingFutureSlots, plannedSlots, phase);
            var current = candidates.FirstOrDefault(c => SameTopic(c.Topic, target.Topic));
            // If the current topic cannot even be scored (e.g. an unknown legacy focus), do not
            // risk churning it; adaptive replacement is intentionally conservative.
            if (current is null) continue;
            var otherTopics = existingSessions
                .Where(s => s.Id != target.Id && s.StartTime.Date == date
                            && SubjectIdOfSession(s, taskBySession, context.Policy) == subject.Id)
                .Select(s => s.Topic ?? "")
                .Where(t => t.Length > 0).ToList();
            var key = (date, subject.Id);
            if (!selectedByDay.TryGetValue(key, out var chosenTopics))
            {
                chosenTopics = [];
                selectedByDay[key] = chosenTopics;
            }
            AutoCandidate? best = null;
            var minutes = (int)(target.EndTime - target.StartTime).TotalMinutes;
            foreach (var candidate in candidates)
            {
                if (ReferenceEquals(candidate, current) || TopicSimilarity(candidate.Topic, target.Topic ?? "") >= 0.8)
                    continue;
                if (otherTopics.Any(t => SameTopic(t, candidate.Topic))
                    || chosenTopics.Any(t => SameTopic(t, candidate.Topic)))
                    continue;
                if (candidate.IsOverdue
                    && overdueUsedByDate.GetValueOrDefault(date) + minutes > MaxCarryMinutesPerDay)
                    continue;
                if (candidate.Score < current.Score + replacementMargin) continue;
                best = candidate;
                break;
            }
            if (best is null) continue;

            best.TaskType = DetermineTaskType(best, phase);
            var texts = BuildTaskText(best, subject, phase, minutes, context);
            result.Add(new ScheduleProposalItemDto
            {
                TempId = $"auto-rev-{target.Id}-{result.Count + 1}",
                CourseId = target.CourseId,
                CourseName = target.CourseName,
                CourseColor = target.CourseColor,
                SubjectId = subject.Id,
                Topic = Truncate(best.Topic, 120),
                Start = target.StartTime,
                End = target.EndTime,
                Minutes = minutes,
                TaskType = best.TaskType,
                Instructions = texts.Instructions,
                Acceptance = texts.Acceptance,
                MappingKeys = best.MappingKeys.ToList(),
                Resources = best.ResourceKeys.Select(k => new ScheduleProposalResourceDto { Key = k, Role = "primary" }).ToList(),
                Action = "replace",
                TargetSessionId = target.Id,
                TargetTaskKey = targetTask.TaskKey,
                TargetTitle = target.Topic,
                TargetStart = target.StartTime,
                TargetEnd = target.EndTime,
                Reason = Truncate("根据最新学情自动调整（同一时段/学科替换）：" + best.Reason, 400),
                StrictSlotPolicy = true,
            });
            chosenTopics.Add(best.Topic);
            if (best.IsOverdue)
                overdueUsedByDate[date] = overdueUsedByDate.GetValueOrDefault(date) + minutes;
            var oldIndex = existingFutureSlots.FindIndex(x => x.Date.Date == date
                                                             && x.SubjectId == subject.Id
                                                             && SameTopic(x.Topic, target.Topic ?? ""));
            if (oldIndex >= 0) existingFutureSlots.RemoveAt(oldIndex);
            existingFutureSlots.Add(new ScheduledTopic(subject.Id, date, best.Topic));
        }
        return result;
    }

    private static bool IsUntouchedAutoTask(
        StudySessionEntity session, PlanLaunchTaskEntity task, HashSet<int> timerSessionIds, DateTime now,
        bool hasFeedbackRecord)
    {
        if (hasFeedbackRecord || session.IsCompleted || session.StartTime <= now || task.CompletedAt is not null)
            return false;
        if (!AiPlanWeekPlanner.IsAppGeneratedTaskKey(task.TaskKey)) return false;
        if (LegacyFeedbackEvidence.HasTaskRecord(task)) return false;
        if (task.RunStartedAt is not null || task.AccumulatedSeconds > 0 || timerSessionIds.Contains(session.Id))
            return false;
        return true;
    }

    // ── daily layout: fixed seven-period school day ────────────────────────

    private static Dictionary<string, double> ComputeSubjectNeedScores(PlanningContext context)
    {
        var scores = SubjectOrder.ToDictionary(id => id, _ => 0.0, StringComparer.Ordinal);
        foreach (var attempt in context.Attempts)
        {
            if (!scores.ContainsKey(attempt.SubjectId)) continue;
            var feedback = (attempt.Feedback ?? "").Trim().ToLowerInvariant();
            if (feedback == "not_understood") scores[attempt.SubjectId] += 6;
            else if (feedback == "shaky") scores[attempt.SubjectId] += 4;
            if (attempt.CorrectCount is int correct && attempt.TotalCount is int total && total > 0)
            {
                var accuracy = correct / (double)total;
                if (accuracy < 0.5) scores[attempt.SubjectId] += 6;
                else if (accuracy < 0.65) scores[attempt.SubjectId] += 4;
                else if (accuracy < 0.8) scores[attempt.SubjectId] += 2;
            }
            if (!string.IsNullOrWhiteSpace(attempt.Blocker)) scores[attempt.SubjectId] += 3;
            var note = attempt.SelfNote ?? "";
            if (note.Contains("不会", StringComparison.Ordinal) || note.Contains("不懂", StringComparison.Ordinal)
                || note.Contains("没懂", StringComparison.Ordinal) || note.Contains("卡", StringComparison.Ordinal))
                scores[attempt.SubjectId] += 2;
        }
        foreach (var group in context.Mastery.GroupBy(m => (m.SubjectId, Topic: NormalizeTopic(m.Topic))))
        {
            if (!scores.ContainsKey(group.Key.SubjectId)) continue;
            var level = group.OrderByDescending(m => m.Date).First().Level;
            if (level == "L0") scores[group.Key.SubjectId] += 8;
            else if (level == "L1") scores[group.Key.SubjectId] += 6;
            else if (level == "L2") scores[group.Key.SubjectId] += 3;
        }
        foreach (var summary in context.Summaries)
        {
            var sid = summary.SubjectId.Length == 0 ? "" : summary.SubjectId;
            if (!scores.ContainsKey(sid)) continue;
            var feedback = (summary.Feedback ?? "").Trim().ToLowerInvariant();
            if (feedback is "not_understood" or "shaky") scores[sid] += 4;
            if (!string.IsNullOrWhiteSpace(summary.WeakText)) scores[sid] += 3;
            if (!string.IsNullOrWhiteSpace(summary.RecommendText)) scores[sid] += 1;
        }
        foreach (var overdue in context.Overdue)
            if (scores.ContainsKey(overdue.SubjectId)) scores[overdue.SubjectId] += 2;
        foreach (var id in scores.Keys.ToList()) scores[id] = Math.Clamp(scores[id], 0, 20);
        return scores;
    }

    private static Dictionary<string, double> ComputeSubjectPriorities(
        DateTime date, IReadOnlyDictionary<string, double> needScores)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var id in SubjectOrder)
        {
            // FNV-1a over date+subject gives a stable daily rotation. It changes which subject
            // opens the day without ever hard-coding a weekday/subject order.
            var hash = 2166136261u;
            foreach (var ch in $"{date:yyyyMMdd}:{id}")
            {
                hash ^= ch;
                hash *= 16777619u;
            }
            var rotation = (hash % 1000) / 1000.0;
            var need = needScores.GetValueOrDefault(id) / 20.0;
            var baseWeight = BaseSubjectWeights.GetValueOrDefault(id) / 25.0;
            result[id] = 0.50 * need + 0.35 * baseWeight + 0.15 * rotation;
        }
        return result;
    }

    private static string EmphasisForDate(
        PlanningContext context, DateTime date, IReadOnlyDictionary<string, double> needScores,
        Dictionary<DateTime, Dictionary<DateOnly, string>> cache)
    {
        var weekStart = StartOfIsoWeek(date);
        if (!cache.TryGetValue(weekStart, out var picks))
        {
            picks = BuildWeeklyEmphasisPicks(weekStart, needScores);
            cache[weekStart] = picks;
        }
        return picks.GetValueOrDefault(DateOnly.FromDateTime(date.Date), "math");
    }

    private static Dictionary<DateOnly, string> BuildWeeklyEmphasisPicks(
        DateTime weekStart, IReadOnlyDictionary<string, double> needScores)
    {
        var weights = CoreFocusSubjects.ToDictionary(
            id => id,
            id => Math.Max(1.0, BaseSubjectWeights[id] + needScores.GetValueOrDefault(id) * 0.6),
            StringComparer.Ordinal);
        var totalWeight = weights.Values.Sum();
        var counts = weights.ToDictionary(pair => pair.Key, pair => (int)Math.Floor(7 * pair.Value / totalWeight),
            StringComparer.Ordinal);
        var remaining = 7 - counts.Values.Sum();
        foreach (var id in CoreFocusSubjects
                     .OrderByDescending(id => 7 * weights[id] / totalWeight - Math.Floor(7 * weights[id] / totalWeight))
                     .ThenBy(SubjectIndex)
                     .Take(remaining))
            counts[id]++;
        var used = CoreFocusSubjects.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var picks = new Dictionary<DateOnly, string>();
        for (var dayIndex = 0; dayIndex < 7; dayIndex++)
        {
            var best = CoreFocusSubjects
                .Where(id => used[id] < counts[id])
                .OrderByDescending(id => counts[id] * (dayIndex + 1) / 7.0 - used[id])
                .ThenByDescending(id => weights[id])
                .ThenBy(SubjectIndex)
                .First();
            picks[DateOnly.FromDateTime(weekStart.Date.AddDays(dayIndex))] = best;
            used[best]++;
        }
        return picks;
    }

    private static Dictionary<int, string> ArrangeDaySubjects(
        PlanningContext context, DateTime date, IReadOnlyList<PlanPeriodPolicy> chosenSlots,
        IReadOnlyList<StudySessionEntity> sessionsToday, int planSlotLimit, int slotsToFill,
        IReadOnlyDictionary<string, double> needScores,
        Dictionary<DateTime, Dictionary<DateOnly, string>> emphasisByWeek,
        IReadOnlyDictionary<int, PlanLaunchTaskEntity> taskBySession, EffectivePlanPolicy policy)
    {
        var priority = ComputeSubjectPriorities(date, needScores);
        var picks = new List<string>();
        if (planSlotLimit >= SubjectOrder.Length)
        {
            picks.AddRange(SubjectOrder);
            var emphasis = EmphasisForDate(context, date, needScores, emphasisByWeek);
            for (var i = 0; i < planSlotLimit - SubjectOrder.Length; i++) picks.Add(emphasis);
        }
        else
        {
            picks.AddRange(SubjectOrder.OrderByDescending(id => priority[id]).ThenBy(SubjectIndex).Take(planSlotLimit));
        }

        // Existing protected task(s) already contribute their own period/subject to the day.
        // Subtract them from the desired composition so the new periods complete the day rather
        // than duplicating a subject or adding an eighth period.
        var remainingPicks = picks.ToList();
        foreach (var session in sessionsToday)
        {
            var existingSubject = SubjectIdOfSession(session, taskBySession, policy);
            if (existingSubject.Length > 0) remainingPicks.Remove(existingSubject);
        }
        var selected = remainingPicks
            .OrderByDescending(id => priority.GetValueOrDefault(id))
            .ThenBy(SubjectIndex)
            .Take(slotsToFill)
            .ToList();
        if (selected.Count < slotsToFill)
        {
            var topUp = SubjectOrder.OrderByDescending(id => priority[id]).ThenBy(SubjectIndex).ToList();
            var cursor = 0;
            while (selected.Count < slotsToFill) selected.Add(topUp[cursor++ % topUp.Count]);
        }

        var fixedSubjects = new Dictionary<int, string>();
        foreach (var period in policy.Periods)
        {
            var slotStart = date + period.StartsAt.ToTimeSpan();
            var slotEnd = date + period.EndsAt.ToTimeSpan();
            var exact = sessionsToday.FirstOrDefault(s => s.StartTime == slotStart && s.EndTime == slotEnd);
            if (exact is null) continue;
            var subject = SubjectIdOfSession(exact, taskBySession, policy);
            if (subject.Length > 0) fixedSubjects[period.Index] = subject;
        }
        var orderedSlots = chosenSlots.OrderBy(p => p.Index).ToList();
        var duplicate = selected.GroupBy(s => s).FirstOrDefault(g => g.Count() == 2)?.Key;
        var placed = duplicate is not null
            ? TryArrangeSubjects(orderedSlots, selected, fixedSubjects, priority, duplicate)
            : null;
        placed ??= TryArrangeSubjects(orderedSlots, selected, fixedSubjects, priority, null);
        return placed ?? new Dictionary<int, string>();
    }

    private static Dictionary<int, string>? TryArrangeSubjects(
        IReadOnlyList<PlanPeriodPolicy> orderedSlots, IReadOnlyList<string> picks,
        IReadOnlyDictionary<int, string> fixedSubjects, IReadOnlyDictionary<string, double> priority,
        string? forceAdjacentSubject)
    {
        var counts = picks.GroupBy(s => s, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var subjects = counts.Keys
            .OrderByDescending(id => priority.GetValueOrDefault(id))
            .ThenBy(SubjectIndex)
            .ToList();
        var assignment = new Dictionary<int, string>(fixedSubjects);

        bool CanPlace(int slotIndex, string subject)
        {
            if (assignment.TryGetValue(slotIndex - 1, out var previous1) && previous1 == subject
                && assignment.TryGetValue(slotIndex - 2, out var previous2) && previous2 == subject)
                return false;
            if (subject == forceAdjacentSubject && counts[subject] == 1)
            {
                // The second occurrence must sit in the immediately following period of the
                // same subject. The fixed bell schedule supplies the real break between them.
                if (!assignment.TryGetValue(slotIndex - 1, out var prior) || prior != subject
                    || !orderedSlots.Any(p => p.Index == slotIndex - 1))
                    return false;
            }
            return true;
        }

        bool Search(int position)
        {
            if (position == orderedSlots.Count) return true;
            var slotIndex = orderedSlots[position].Index;
            foreach (var subject in subjects)
            {
                if (counts[subject] <= 0) continue;
                if (!CanPlace(slotIndex, subject)) continue;
                assignment[slotIndex] = subject;
                counts[subject]--;
                if (Search(position + 1)) return true;
                counts[subject]++;
                assignment.Remove(slotIndex);
            }
            return false;
        }

        if (!Search(0)) return null;
        return orderedSlots.ToDictionary(p => p.Index, p => assignment[p.Index]);
    }

    private static int FixedPeriodNumber(EffectivePlanPolicy policy, PlanPeriodPolicy period) =>
        policy.Periods.First(p => p.StartsAt == period.StartsAt && p.EndsAt == period.EndsAt).Index;

    private static bool IsFixedPolicySlot(EffectivePlanPolicy policy, DateTime start, DateTime end) =>
        policy.Periods.Any(p => start.Date + p.StartsAt.ToTimeSpan() == start
                                && start.Date + p.EndsAt.ToTimeSpan() == end);

    private static TaskTexts BuildContinuityTaskText(
        AutoCandidate candidate, SubjectInfo subject, PhaseInfo phase, int minutes, PlanningContext context,
        int part, int partCount)
    {
        var baseTexts = BuildTaskText(candidate, subject, phase, minutes, context);
        var topic = candidate.Topic;
        var instructions = part == 1
            ? $"【连续课程 1/{partCount}】「{topic}」超过一节 50 分钟，本节先完成第一段：{baseTexts.Instructions}" +
              " 下一节同一学科继续本专题，中间必须正常下课休息；请记下视频续播位置、已完成步骤和卡点，未完成不挤占课间。"
            : $"【连续课程 2/{partCount}】「{topic}」：先查看上一节记录的视频续播位置、未完成步骤与卡点，从断点继续，不从头重复；课间不计入学习时间。" +
              $" 完成本节 50 分钟目标：{baseTexts.Instructions}" +
              " 若仍未完成，如实记录续播位置，由系统按反馈顺延，不挤占下一节、课间或午休。";
        return new TaskTexts(Truncate(instructions, 500), baseTexts.Acceptance);
    }

    // ── status view ────────────────────────────────────────────────────────

    private async Task<AutoScheduleStatusDto> BuildStatusAsync(int userId, DateTime now, CancellationToken ct)
    {
        var state = await db.PlanAutoScheduleStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.AuthUserId == userId, ct);
        var profile = await ActiveProfileAsync(userId, ct);
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId, ct);
        var dto = new AutoScheduleStatusDto
        {
            Enabled = state?.Enabled ?? false,
            EnabledAt = state?.EnabledAt,
            PausedAt = state?.PausedAt,
            LastRunAt = state?.LastRunAt,
            LastStatus = state?.LastStatus ?? "never",
            LastMessage = state?.LastMessage ?? "自动排课尚未开启。",
            LastHorizonEnd = state?.LastHorizonEnd,
            LastChangeSetId = state?.LastChangeSetId,
            FutureDaysRequired = 0,
            ExpectedDailyMinutes = policy.NormalDayMinutes,
            ExpectedWeeklyMinutes = policy.WeeklyMinutes,
            StartTime = policy.StartAnchor.ToString("HH:mm", CultureInfo.InvariantCulture),
            NextCheckAt = state?.Enabled == true ? NextDailyCheck(now) : null,
            ExamFirstDay = profile?.ExamFirstDay,
        };
        dto.CanEnable = profile is not null && profile.ExamFirstDay is { } exam && exam.Date > now.Date;
        if (profile is null) dto.BlockedReason = "尚未导入学习方案";
        else if (profile.ExamFirstDay is null) dto.BlockedReason = "学习方案缺少高考日期";
        else if (profile.ExamFirstDay.Value.Date <= now.Date) dto.BlockedReason = "已到高考日期，无需继续排课";

        if (profile?.ExamFirstDay is { } examDate)
        {
            var lastDate = examDate.Date.AddDays(-1);
            var targetEnd = now.Date.AddDays(HorizonDays);
            if (targetEnd > lastDate) targetEnd = lastDate;
            dto.HorizonEnd = targetEnd >= now.Date ? targetEnd : null;
            var sessionFrom = now.Date;
            var sessions = await db.Sessions.AsNoTracking()
                .Where(s => s.AuthUserId == userId && s.StartTime >= sessionFrom && s.StartTime < targetEnd.AddDays(1))
                .ToListAsync(ct);
            var modes = (await db.PlanDayStates.AsNoTracking()
                    .Where(d => d.AuthUserId == userId && d.Date >= now.Date && d.Date <= targetEnd)
                    .ToListAsync(ct))
                .GroupBy(d => d.Date.Date).ToDictionary(g => g.Key, g => g.First().Mode);
            dto.TodayBudgetMinutes = policy.BudgetForDate(now.Date, modes.GetValueOrDefault(now.Date));
            dto.TodayPlannedMinutes = sessions.Where(s => s.StartTime.Date == now.Date)
                .Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes);
            dto.PlannedMinutes = sessions.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes);

            var required = 0;
            var covered = 0;
            for (var d = now.Date.AddDays(1); d <= targetEnd; d = d.AddDays(1))
            {
                required++;
                var mode = modes.GetValueOrDefault(d) ?? "";
                var budget = policy.BudgetForDate(d, mode);
                var planned = sessions.Where(s => s.StartTime.Date == d)
                    .Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes);
                if (planned >= budget) covered++;
            }
            dto.FutureDaysRequired = required;
            dto.FutureDaysCovered = covered;
        }

        var changes = await db.AiChangeSets.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule" && c.Model == AutoModel)
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).Take(12).ToListAsync(ct);
        foreach (var change in changes)
        {
            var proposal = DeserializeProposal(change.PayloadJson);
            dto.Changes.Add(new AutoScheduleChangeDto
            {
                Id = change.Id,
                Status = change.Status,
                Title = change.Title,
                Summary = proposal?.Summary ?? "",
                ItemCount = proposal?.Items.Count ?? 0,
                TotalMinutes = proposal?.Items.Sum(i => i.Minutes) ?? 0,
                CreatedAt = change.CreatedAt,
                AppliedAt = change.AppliedAt,
                RolledBackAt = change.RolledBackAt,
            });
        }
        return dto;
    }

    internal static DateTime NextDailyCheck(DateTime now)
    {
        var today = now.Date.AddHours(DailyCheckHour);
        return now < today ? today : today.AddDays(1);
    }

    // ── small helpers ──────────────────────────────────────────────────────

    private static int SubjectIndex(string subjectId) => Array.IndexOf(SubjectOrder, subjectId) is var i && i >= 0 ? i : 99;

    private static DateTime StartOfIsoWeek(DateTime date)
    {
        var diff = ((int)date.DayOfWeek + 6) % 7;
        return date.Date.AddDays(-diff);
    }

    private static string SubjectIdOfSession(
        StudySessionEntity session, IReadOnlyDictionary<int, PlanLaunchTaskEntity> taskBySession, EffectivePlanPolicy policy)
    {
        var task = taskBySession.GetValueOrDefault(session.Id);
        return !string.IsNullOrWhiteSpace(task?.SubjectId)
            ? task!.SubjectId
            : policy.SubjectIdForCourseName(session.CourseName) ?? "";
    }

    private static string NormalizeLevel(string? level)
    {
        var text = (level ?? "").Trim().ToUpperInvariant();
        return text is "L0" or "L1" or "L2" or "L3" or "L4" ? text : "UNASSESSED";
    }

    private static List<string> SafeStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static ScheduleProposalDto? DeserializeProposal(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ScheduleProposalDto>(json, PlanJson); }
        catch (JsonException) { return null; }
    }

    private static string FormatSeconds(int seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes}:{span.Seconds:00}";
    }

    private static string Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? "" : value.Length <= max ? value : value[..max];
}
