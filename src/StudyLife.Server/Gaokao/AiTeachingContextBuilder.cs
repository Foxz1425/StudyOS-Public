// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Builds the layered V5.3 teaching context: a compact learner/plan snapshot, the task the session
/// was opened from, the role-specific slice, structured teaching summaries, and only the recent
/// transcript. Every layer has a size cap; a deterministic token estimate (characters / 2) and the
/// configured input budget decide what is dropped. Raw transcript rows are never deleted - only the
/// prompt view is compressed.
///
/// V5.3.1 (personalised teaching):
/// * the learner layer now carries all six historical scores AND per-subject targets/gaps from the
///   same <see cref="AiLearnerSnapshot"/> the scheduling path uses - before, the chat path filtered
///   the total row out and then truncated the six-subject batch with <c>Take(4)</c>, so the head
///   coach could quote the total but not the six scores;
/// * the head coach gets the real week (per-day budget / planned / remaining / tasks) instead of a
///   bare seven-day budget table, so "how is my week" is answerable;
/// * the learner/plan/task/subject payload uses Chinese labels only: the student must not receive
///   internal field names or English enums back from the model.
///
/// Deliberately NOT a dump of the whole database: the previous single-shot coach sent one large
/// JSON built from every plan table.
/// </summary>
public sealed class AiTeachingContextBuilder(
    StudyLifeDb db,
    IStudyResourceService resources,
    UnifiedFeedbackService unifiedFeedback,
    IOptions<AiContextOptions> options)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed record SectionSpec(string Name, int Priority, object Payload, string Detail);

    public async Task<BuiltAiContext> BuildAsync(
        int userId,
        AiCoachRole role,
        AiCoachSessionEntity session,
        IReadOnlyList<AiCoachMessageEntity> history,
        string currentMessage,
        string systemPrompt,
        CancellationToken ct)
    {
        var opts = options.Value;
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId, ct);
        var snapshot = await AiLearnerSnapshot.LoadAsync(db, userId, ct);
        var today = snapshot.Today;
        var now = DateTime.Now;
        var profile = snapshot.Profile;

        var subjectName = role.SubjectId.Length == 0
            ? ""
            : policy.Subject(role.SubjectId)?.Name ?? EffectivePlanPolicy.CourseNameFor(role.SubjectId);

        // ── the task this conversation is attached to ──────────────────────
        PlanLaunchTaskEntity? task = null;
        StudySessionEntity? calendarSession = null;
        if (session.TaskKey is { Length: > 0 })
        {
            task = await db.PlanLaunchTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.AuthUserId == userId && t.TaskKey == session.TaskKey, ct);
        }
        if (task?.SessionId is int taskSessionId)
        {
            calendarSession = await db.Sessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == taskSessionId, ct);
        }
        else if (session.CalendarSessionId is int calendarId)
        {
            calendarSession = await db.Sessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == calendarId, ct);
            task = await db.PlanLaunchTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == calendarId, ct);
        }
        // D7: the task slice reads the unified view for the original lesson (D5 record with
        // legacy fallback when D5 has not made a duration decision). The legacy row stays the
        // source only when no D5 record exists.
        FeedbackLessonView? taskFeedbackView = calendarSession is null
            ? null
            : await unifiedFeedback.GetLessonAsync(
                userId, "s:" + calendarSession.Id.ToString(CultureInfo.InvariantCulture), ct);
        var taskFeedback = taskFeedbackView?.Record;
        var taskSubjectId = task?.SubjectId ?? (calendarSession is null ? "" : policy.SubjectIdForCourseName(calendarSession.CourseName) ?? "");
        var subjectScopeId = role.Kind == "subject" ? role.SubjectId : taskSubjectId;
        var taskCourseName = calendarSession?.CourseName ?? (task is null ? "" : EffectivePlanPolicy.CourseNameFor(task.SubjectId));

        List<PlanTaskAssetEntity> taskAssets = task is null
            ? []
            : await db.PlanTaskAssets.AsNoTracking()
                .Where(a => a.AuthUserId == userId && a.TaskKey == task.TaskKey)
                .OrderBy(a => a.SortOrder).Take(6).ToListAsync(ct);
        var taskAssetKeys = taskAssets.Select(a => a.AssetKey).ToList();
        List<PlanResourceAssetEntity> taskAssetRows = taskAssetKeys.Count == 0
            ? []
            : await db.PlanResourceAssets.AsNoTracking()
                .Where(a => a.AuthUserId == userId && taskAssetKeys.Contains(a.Key)).ToListAsync(ct);
        var taskAssetByKey = taskAssetRows.ToDictionary(a => a.Key, StringComparer.Ordinal);

        // ── role-specific data ─────────────────────────────────────────────
        List<RecentFeedback> subjectRecords = subjectScopeId.Length > 0
            ? await LoadRecentFeedbackAsync(userId, policy, subjectScopeId, 8, ct)
            : [];

        // Resource catalogue: display names only in the chat context (the student never needs a
        // stable key here, and the model must not echo one back).
        var catalog = await resources.QueryCatalogAsync(userId, new StudyResourceQueryDto
        {
            Subject = role.SubjectId.Length > 0 ? role.SubjectId : taskSubjectId,
            Limit = 200,
        });
        var relevantMappings = catalog.Mappings
            .Where(m => m.TaskKeys.Count > 0 || (task is not null && TopicRelevant(m.Topic, m.LessonLabel, m.Locator, calendarSession?.Topic)))
            .Take(6)
            .Select(m => new
            {
                专题 = m.Topic,
                课节 = m.LessonLabel.Length > 0 ? m.LessonLabel : m.Locator,
                资料 = m.ResourceName,
                用途 = AiLabels.Role(m.ResourceRole),
                核对程度 = AiLabels.Evidence(m.EvidenceState),
                绑定状态 = AiLabels.Binding(m.BindingState),
                仅文件夹入口 = m.HasFolderEntry,
            })
            .ToList();
        var relevantAssets = catalog.Assets
            .Where(a => a.TaskKeys.Count > 0 || (taskSubjectId.Length > 0 && a.SubjectId == taskSubjectId))
            .Take(6)
            .Select(a => new
            {
                名称 = a.DisplayName,
                类型 = a.MediaKind,
                核对程度 = AiLabels.Evidence(a.EvidenceState),
                绑定状态 = AiLabels.Binding(a.BindingState),
                仅文件夹入口 = a.HasFolderEntry || a.HasFileEntry,
                要找的文件 = a.FileNameToFind,
            })
            .ToList();

        var subjectMastery = snapshot.Mastery
            .Where(m => subjectName.Length > 0 && string.Equals(m.CourseName, subjectName, StringComparison.Ordinal))
            .Take(6).ToList();
        List<AiTeachingSummaryEntity> subjectSummaries = subjectName.Length == 0
            ? []
            : await db.AiTeachingSummaries.AsNoTracking()
                .Where(s => s.AuthUserId == userId && s.SubjectId == role.SubjectId)
                .OrderByDescending(s => s.CreatedAt).Take(3).ToListAsync(ct);

        // ── head-coach slice: the real week + teaching summaries + overdue ──
        List<object> headSummaries = [];
        List<object> weekDays = [];
        List<object> overdue = [];
        List<RecentFeedback> headRecords = [];
        object? weekTotals = null;
        if (role.Kind == "head")
        {
            var summaries = await db.AiTeachingSummaries.AsNoTracking()
                .Where(s => s.AuthUserId == userId)
                .OrderByDescending(s => s.UpdatedAt).Take(60).ToListAsync(ct);
            summaries = AiTeachingSummarySelector.Balanced(summaries, Math.Clamp(opts.MaxSummaries, 1, 20));
            headSummaries = summaries.Select(s => (object)new
            {
                科目 = AiLabels.SubjectName(s.SubjectId.Length > 0 ? s.SubjectId : s.RoleId),
                主题 = s.Topic,
                我的自述 = AiLabels.Feedback(s.StudentFeedback),
                我的备注 = Truncate(s.StudentNote, 120),
                薄弱点 = ReadList(s.AiWeakPointsJson).Take(3),
                下一步建议 = ReadList(s.AiRecommendationsJson).Take(2),
                日期 = s.CreatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            }).ToList();

            // Ten days of real detail (today .. +9) and the whole current ISO week as totals, so
            // both "今天/明天" and "这周" are answered from the same picture the scheduling context uses.
            var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            var week = await AiPlanWeekPlanner.LoadAsync(db, userId, monday, 14, ct);
            var detailFrom = today;
            var detailTo = today.AddDays(10);
            foreach (var day in week.Where(d => d.Date >= detailFrom && d.Date < detailTo))
            {
                weekDays.Add(new
                {
                    日期 = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    星期 = day.WeekdayName,
                    模式 = AiLabels.DayMode(string.IsNullOrWhiteSpace(day.Mode) ? "normal" : day.Mode),
                    预算分钟 = day.BudgetMinutes,
                    已排分钟 = day.PlannedMinutes,
                    已完成分钟 = day.CompletedMinutes,
                    剩余分钟 = day.RemainingMinutes,
                    任务 = day.Slots.Take(7).Select(s => (object)new
                    {
                        时间 = $"{s.Start.ToString("HH:mm", CultureInfo.InvariantCulture)}–{s.End.ToString("HH:mm", CultureInfo.InvariantCulture)}",
                        科目 = s.SubjectName,
                        内容 = Truncate(s.Topic, 60),
                        分钟 = s.Minutes,
                        状态 = SlotStatus(s),
                        可调整 = s.Editable,
                        不可调整原因 = s.BlockedReason,
                    }).ToList(),
                });
            }
            var currentWeek = week.Where(d => d.Date >= monday && d.Date < monday.AddDays(7)).ToList();
            var nextWeek = week.Where(d => d.Date >= monday.AddDays(7) && d.Date < monday.AddDays(14)).ToList();
            weekTotals = new
            {
                本周 = WeekTotals("本周", monday, currentWeek, policy),
                下周 = WeekTotals("下周", monday.AddDays(7), nextWeek, policy),
            };

            var overdueRows = await db.Sessions.AsNoTracking()
                .Where(s => s.AuthUserId == userId && !s.IsCompleted && s.EndTime < today && s.EndTime >= today.AddDays(-14))
                .OrderBy(s => s.StartTime).Take(8).ToListAsync(ct);
            var overdueIds = overdueRows.Select(s => s.Id).ToList();
            var overdueTasks = overdueIds.Count == 0
                ? []
                : await db.PlanLaunchTasks.AsNoTracking()
                    .Where(t => t.AuthUserId == userId && t.SessionId != null && overdueIds.Contains(t.SessionId.Value))
                    .ToListAsync(ct);
            var overdueTimerIds = (await db.TimerState.AsNoTracking()
                    .Where(t => t.AuthUserId == userId && t.SessionId != null)
                    .Select(t => t.SessionId!.Value).ToListAsync(ct))
                .ToHashSet();
            var overdueTaskBySession = overdueTasks.Where(t => t.SessionId is not null)
                .GroupBy(t => t.SessionId!.Value).ToDictionary(g => g.Key, g => g.First());
            var overdueLessonIds = overdueIds
                .Select(id => "s:" + id.ToString(CultureInfo.InvariantCulture)).ToList();
            var overdueFeedbackIds = overdueLessonIds.Count == 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : (await db.CoreOnlyFeedbackRecords.AsNoTracking()
                    .Where(r => r.AuthUserId == userId && overdueLessonIds.Contains(r.LessonId))
                    .Select(r => r.LessonId).ToListAsync(ct))
                    .ToHashSet(StringComparer.Ordinal);
            foreach (var row in overdueRows)
            {
                overdueTaskBySession.TryGetValue(row.Id, out var linked);
                var subjectId = linked?.SubjectId
                                ?? policy.SubjectIdForCourseName(row.CourseName)
                                ?? AiLabels.SubjectIdForName(row.CourseName)
                                ?? "";
                var appGenerated = linked is not null && AiPlanWeekPlanner.IsAppGeneratedTaskKey(linked.TaskKey);
                var hasRecord = overdueFeedbackIds.Contains("s:" + row.Id.ToString(CultureInfo.InvariantCulture))
                                || LegacyFeedbackEvidence.HasLegacyRecord(linked, row);
                var started = overdueTimerIds.Contains(row.Id) || linked is { RunStartedAt: not null }
                              || (linked?.AccumulatedSeconds ?? 0) > 0;
                var deferable = appGenerated && !hasRecord && !started;
                overdue.Add(new
                {
                    日期 = row.StartTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    科目 = AiLabels.SubjectName(subjectId),
                    内容 = Truncate(row.Topic, 80),
                    原计划分钟 = (int)(row.EndTime - row.StartTime).TotalMinutes,
                    可顺延 = deferable,
                    不能顺延原因 = deferable
                        ? ""
                        : !appGenerated ? "手工安排或不是应用生成的任务"
                        : hasRecord ? "已有真实学习记录"
                        : "已经开始计时",
                });
            }

            headRecords = await LoadRecentFeedbackAsync(userId, policy, null, 8, ct);
        }

        // ── sections ───────────────────────────────────────────────────────
        var learnerScope = role.Kind == "subject" ? new[] { role.SubjectId } : null;
        var learner = new
        {
            今天 = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            现在 = now.ToString("HH:mm", CultureInfo.InvariantCulture),
            学业 = profile is null ? null : new
            {
                计划名称 = profile.Name,
                高考日期 = profile.ExamFirstDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                距高考天数 = snapshot.DaysToExam,
                目标分 = profile.TargetScore,
                目标性质 = profile.TargetKind == "stretch_not_prediction" ? "冲刺目标，不是预测" : "目标分",
                当前阶段 = snapshot.Phase?.Name,
                教学周 = snapshot.Week?.Code,
                阶段目标 = snapshot.NextCheckpoint is { } next
                    ? $"{next.Date:yyyy-MM-dd} 前达到 {next.Target} 分"
                    : null,
            },
            分数口径 = snapshot.BuildScoreSemantics(),
            六科成绩与目标 = snapshot.BuildSubjectScores(includeStrategy: true, onlySubjectIds: learnerScope),
            最近考试 = role.Kind == "subject"
                ? snapshot.BuildSubjectExams(role.SubjectId)
                : snapshot.BuildExams(),
            掌握度 = snapshot.Mastery
                .Where(m => role.Kind != "subject" || string.Equals(m.CourseName, subjectName, StringComparison.Ordinal))
                .Take(8).Select(m => new
                {
                    科目 = m.CourseName,
                    专题 = m.Topic,
                    等级 = AiLabels.Status(m.Level),
                    检测日期 = m.AssessedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    依据 = m.Evidence,
                    对题 = m.CorrectCount,
                    总题 = m.TotalCount,
                }).ToList(),
            还没有独立检测 = snapshot.CurrentLevelUnknown,
            待核实 = ReadStrings(profile?.PendingVerificationJson).Take(5),
            可用时间说明 = profile?.AvailabilityNote,
        };

        var plan = new
        {
            来源 = policy.Source,
            版本 = policy.Version,
            当前模式 = policy.ModeName(policy.DefaultModeId),
            周预算分钟 = policy.WeeklyMinutes,
            正常日分钟 = policy.NormalDayMinutes,
            学习窗口 = $"{policy.StartAnchor:HH:mm}-{policy.LatestEnd:HH:mm}",
            放学时间 = policy.LatestEnd.ToString("HH:mm", CultureInfo.InvariantCulture),
            每节分钟 = EffectivePlanPolicy.PeriodMinutes,
            每日节数 = policy.NormalPeriodCount,
            固定课节 = string.Join("；", policy.Periods.Select(p =>
                $"{p.Label}{p.StartsAt:HH:mm}-{p.EndsAt:HH:mm}")),
            休息时段 = string.Join("；", policy.Breaks.Select(b =>
                $"{b.Label}{b.StartsAt:HH:mm}-{b.EndsAt:HH:mm}")),
            休息日 = policy.HasFixedRestDay ? "每周固定休息一天" : "无固定休息日：七天都可以安排，休息只在当天状态设为休息时",
            每日模式 = new[] { "normal", "reduced", "minimum", "rest", "shift" }
                .Select(m => new
                {
                    模式 = AiLabels.DayMode(m),
                    分钟 = policy.ModeMinutes(m),
                    说明 = Truncate(policy.ModeRule(m), 120),
                }).ToList(),
            六科 = policy.Subjects.Select(s => new
            {
                科目 = s.Name,
                老师 = s.Teacher,
                辅助老师 = s.Auxiliary,
                固定基准 = "六科每天各 1 节，每节 50 分钟；每天余下 1 节只给数学/物理/化学中按真实学情更需要的一科。",
                本科规则 = s.Rules.Take(4),
            }).ToList(),
            规则 = policy.PolicyRules().Take(6).Select(r => Truncate(r, 160)),
        };

        var sections = new List<SectionSpec>
        {
            new("learner", 0, learner, "六科成绩/目标 + 分数口径 + 最近考试 + 掌握度"),
            new("plan", 0, plan, "V5 policy + 6 subjects"),
        };

        if (task is not null || calendarSession is not null)
        {
            sections.Add(new("task", 0, new
            {
                科目 = AiLabels.SubjectName(taskSubjectId),
                课程 = taskCourseName,
                内容 = calendarSession?.Topic,
                日期 = calendarSession?.StartTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                时间 = calendarSession is null
                    ? null
                    : $"{calendarSession.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture)}–{calendarSession.EndTime.ToString("HH:mm", CultureInfo.InvariantCulture)}",
                计划分钟 = calendarSession is null ? (int?)null : (int)(calendarSession.EndTime - calendarSession.StartTime).TotalMinutes,
                任务类型 = AiLabels.TaskType(task?.TaskType),
                步骤 = Truncate(task?.Instructions, 400),
                验收 = Truncate(task?.CompletionEvidence, 200),
                已完成 = taskFeedback?.Completed == true || task?.CompletedAt is not null
                         || calendarSession?.IsCompleted == true,
                实际分钟 = taskFeedback?.ActualMinutes ?? task?.ActualMinutes,
                对题 = taskFeedback?.CorrectCount ?? task?.CorrectCount,
                总题 = taskFeedback?.TotalCount ?? task?.TotalCount,
                卷面得分 = taskFeedback?.RawScore ?? task?.RawScore,
                卡点 = Truncate(taskFeedback?.Blocker ?? task?.Blocker, 120),
                我的自述 = AiLabels.Feedback(taskFeedback?.SelfFeedback ?? task?.SelfFeedback ?? ""),
                我的备注 = Truncate(taskFeedback?.SelfNote ?? task?.SelfNote, 160),
                视频续播秒 = taskFeedback?.VideoResumeSeconds ?? task?.VideoResumeSeconds,
                时长登记 = taskFeedback?.RegistrationKind switch
                {
                    FeedbackRegistrationKind.NotStudied => "确认没学习",
                    FeedbackRegistrationKind.WholeSession => "整节",
                    FeedbackRegistrationKind.Partial => "部分",
                    _ => taskFeedback?.ActualMinutes is not null ? "旧记录确认时长" : null,
                },
                记录来源 = FeedbackSourceLabel(taskFeedbackView?.RecordSource),
                资料 = taskAssets.Select(a => new
                {
                    名称 = taskAssetByKey.GetValueOrDefault(a.AssetKey)?.DisplayName,
                    用途 = AiLabels.Role(a.Role),
                    绑定状态 = AiLabels.Binding(taskAssetByKey.GetValueOrDefault(a.AssetKey)?.BindingState),
                }),
                相关掌握度 = subjectMastery.Take(3).Select(m => new { m.Topic, 等级 = AiLabels.Status(m.Level), m.Evidence }),
                相关专题 = relevantMappings,
                相关资料 = relevantAssets,
            }, "the study task + its resources"));
        }

        if (role.Kind == "subject")
        {
            sections.Add(new("subject", 2, new
            {
                科目 = subjectName,
                老师 = policy.Subject(role.SubjectId)?.Teacher,
                本科成绩与目标 = snapshot.BuildSubjectScores(includeStrategy: false, onlySubjectIds: [role.SubjectId]),
                掌握度 = subjectMastery.Select(m => new
                {
                    专题 = m.Topic,
                    等级 = AiLabels.Status(m.Level),
                    检测日期 = m.AssessedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    依据 = m.Evidence,
                }),
                最近真实记录 = subjectRecords,
                资料 = new { 专题 = relevantMappings, 文件 = relevantAssets },
            }, $"{subjectRecords.Count} records + {subjectMastery.Count} mastery + resources"));
        }

        if (role.Kind == "head")
        {
            sections.Add(new("headCoach", 2, new
            {
                本周安排 = weekTotals,
                每天安排 = weekDays,
                逾期未完成 = overdue,
                最近真实记录 = headRecords,
                我的自述 = headRecords.Count == 0 ? "还没有任何学习反馈" : "见最近真实记录里的「我的自述」",
            }, $"{weekDays.Count} days + {overdue.Count} overdue + {headRecords.Count} records"));
            sections.Add(new("teachingSummaries", 3, new { 教学摘要 = headSummaries }, $"{headSummaries.Count} summaries"));
        }
        else if (subjectSummaries.Count > 0)
        {
            sections.Add(new("subjectSummaries", 3, new
            {
                历史摘要 = subjectSummaries.Select(s => new
                {
                    主题 = s.Topic,
                    我的自述 = AiLabels.Feedback(s.StudentFeedback),
                    薄弱点 = ReadList(s.AiWeakPointsJson).Take(3),
                    下一步建议 = ReadList(s.AiRecommendationsJson).Take(2),
                }),
            }, $"{subjectSummaries.Count} prior summaries"));
        }

        // ── budget ─────────────────────────────────────────────────────────
        var sysTokens = AiContextOptions.EstimateTokens(systemPrompt, opts.CharsPerToken);
        var questionTokens = AiContextOptions.EstimateTokens(currentMessage, opts.CharsPerToken);
        var budget = Math.Clamp(opts.InputTokenBudget, 1200, 200_000);
        var sectionTokens = sections.ToDictionary(
            s => s.Name,
            s => AiContextOptions.EstimateTokens(JsonSerializer.Serialize(s.Payload, Json), opts.CharsPerToken),
            StringComparer.Ordinal);
        var report = new AiContextReportDto
        {
            InputBudgetTokens = budget,
            OutputMaxTokens = Math.Clamp(opts.OutputMaxTokens, 128, 32_000),
        };

        var required = sections.Where(s => s.Priority == 0).ToList();
        var requiredTokens = required.Sum(s => sectionTokens[s.Name]);
        var baseTokens = sysTokens + questionTokens + requiredTokens + 24;
        var historyBudget = Math.Min(Math.Clamp(opts.HistoryTokenBudget, 0, budget), Math.Max(0, budget - baseTokens - 160));

        var kept = new List<SectionSpec>(required);
        var omittedHistory = 0;
        var selectedHistory = new List<AiCoachMessageEntity>();
        if (history.Count > 0 && historyBudget > 0)
        {
            var maxMessages = Math.Clamp(opts.MaxHistoryMessages, 1, 40);
            var candidates = history.Count > maxMessages
                ? history.Skip(history.Count - maxMessages).ToList()
                : history.ToList();
            var used = 0;
            var picked = new List<AiCoachMessageEntity>();
            for (var i = candidates.Count - 1; i >= 0; i--)
            {
                var cost = AiContextOptions.EstimateTokens(candidates[i].Content, opts.CharsPerToken) + 4;
                if (used + cost > historyBudget) break;
                used += cost;
                picked.Add(candidates[i]);
            }
            picked.Reverse();
            selectedHistory = picked;
            omittedHistory = history.Count - picked.Count;
        }
        else
        {
            omittedHistory = history.Count;
        }

        var usedTokens = baseTokens + selectedHistory.Sum(
            m => AiContextOptions.EstimateTokens(m.Content, opts.CharsPerToken) + 4);
        foreach (var section in sections.Where(s => s.Priority > 0).OrderBy(s => s.Priority))
        {
            var cost = sectionTokens[section.Name];
            if (usedTokens + cost > budget)
            {
                report.Truncated = true;
                continue;
            }
            kept.Add(section);
            usedTokens += cost;
        }

        object? digest = null;
        if (omittedHistory > 0)
        {
            var omitted = history.Take(history.Count - selectedHistory.Count)
                .Where(m => m.Author == "user")
                .Select(m => Truncate(m.Content, 100))
                .Take(4).ToList();
            var remaining = budget - usedTokens;
            var digestPayload = new { 省略消息数 = omittedHistory, 之前的问题 = omitted };
            var digestCost = AiContextOptions.EstimateTokens(JsonSerializer.Serialize(digestPayload, Json), opts.CharsPerToken);
            if (digestCost <= remaining || remaining <= 0)
            {
                digest = digestPayload;
                usedTokens += digestCost;
            }
            else
            {
                report.Truncated = true;
            }
        }

        var parts = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var section in kept)
        {
            report.Sections.Add(new AiContextSectionDto
            {
                Name = section.Name,
                EstimatedTokens = sectionTokens[section.Name],
                Kept = true,
                Detail = section.Detail,
            });
            parts[section.Name] = section.Payload;
        }
        foreach (var section in sections.Where(s => !kept.Contains(s)))
        {
            report.Sections.Add(new AiContextSectionDto
            {
                Name = section.Name,
                EstimatedTokens = sectionTokens[section.Name],
                Kept = false,
                Detail = section.Detail + " (dropped for budget)",
            });
        }
        if (digest is not null) parts["historyDigest"] = digest;

        var contextJson = JsonSerializer.Serialize(parts, Json);
        report.EstimatedInputTokens = usedTokens;
        report.HistoryMessagesIncluded = selectedHistory.Count;
        report.HistoryMessagesOmitted = omittedHistory;
        report.Truncated = report.Truncated || usedTokens > budget;
        if (usedTokens > budget)
        {
            // Hard limit: drop the transcript entirely rather than send an unbounded request.
            selectedHistory = [];
            omittedHistory = history.Count;
            report.HistoryMessagesIncluded = 0;
            report.HistoryMessagesOmitted = omittedHistory;
            usedTokens = baseTokens;
            report.EstimatedInputTokens = usedTokens;
        }

        return new BuiltAiContext(contextJson, report, selectedHistory);
    }

    /// <summary>
    /// D7 unified "recent real records" slice. D5 records are canonical; the legacy task row is
    /// only read for lessons that have no D5 record. Both are keyed by the original lesson id so
    /// one lesson can never appear twice. Each item states its source so the model can treat a
    /// legacy confirmed duration differently from an explicit new registration.
    /// </summary>
    private async Task<List<RecentFeedback>> LoadRecentFeedbackAsync(
        int userId, EffectivePlanPolicy policy, string? subjectId, int take, CancellationToken ct)
    {
        const int scan = 24;
        var result = new List<RecentFeedback>();
        var coveredLessons = new HashSet<string>(StringComparer.Ordinal);

        var newRows = await db.CoreOnlyFeedbackRecords.AsNoTracking()
            .Where(r => r.AuthUserId == userId && (subjectId == null || r.SubjectId == subjectId))
            .OrderByDescending(r => r.UpdatedAtUtc).Take(scan).ToListAsync(ct);
        foreach (var row in newRows)
        {
            var view = await unifiedFeedback.GetLessonAsync(userId, row.LessonId, ct);
            var record = view?.Record;
            if (record is null) continue;
            coveredLessons.Add(row.LessonId);
            result.Add(new RecentFeedback
            {
                SortAt = record.UpdatedAt,
                日期 = StudyTime.StudyDate(record.LessonStartsAt).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                科目 = AiLabels.SubjectName(record.SubjectId),
                内容 = Truncate(record.Topic, 80),
                计划分钟 = (int)Math.Floor((record.LessonEndsAt - record.LessonStartsAt).TotalMinutes),
                实际分钟 = record.ActualMinutes,
                对题 = record.CorrectCount,
                总题 = record.TotalCount,
                卷面得分 = record.RawScore,
                卡点 = Truncate(record.Blocker, 120),
                我的自述 = AiLabels.Feedback(record.SelfFeedback),
                我的备注 = Truncate(record.SelfNote, 160),
                已完成 = record.Completed,
                记录来源 = FeedbackSourceLabel(view!.RecordSource),
                时长登记 = record.RegistrationKind switch
                {
                    FeedbackRegistrationKind.NotStudied => "确认没学习",
                    FeedbackRegistrationKind.WholeSession => "整节",
                    FeedbackRegistrationKind.Partial => "部分",
                    _ => record.ActualMinutes is not null ? "旧记录确认时长" : null,
                },
            });
        }

        var query = db.PlanLaunchTasks.AsNoTracking().Where(t => t.AuthUserId == userId);
        // Same evidence set as LegacyFeedbackEvidence.HasLegacyRecord: every feedback field
        // (also correct/total, note and resume point) counts, and a session completed only via
        // Sessions.IsCompleted is still a legacy record. A narrower predicate here made the
        // coach's "recent records" lose self ratings that the unified view preserves.
        query = query.Where(t => t.ActualMinutes != null || t.CompletedAt != null
                                 || t.CorrectCount != null || t.TotalCount != null || t.RawScore != null
                                 || t.SelfFeedback != "" || t.SelfNote != null
                                 || t.Blocker != null || t.VideoResumeSeconds != null
                                 || db.Sessions.Any(s => s.AuthUserId == userId
                                                         && s.Id == t.SessionId && s.IsCompleted));
        if (subjectId != null)
            query = query.Where(t => t.SubjectId == subjectId);
        var tasks = await query.OrderByDescending(t => t.UpdatedAt).Take(scan).ToListAsync(ct);
        var sessionIds = tasks.Where(t => t.SessionId != null).Select(t => t.SessionId!.Value).Distinct().ToList();
        var sessions = sessionIds.Count == 0
            ? new Dictionary<int, StudySessionEntity>()
            : await db.Sessions.AsNoTracking()
                .Where(s => s.AuthUserId == userId && sessionIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);
        foreach (var task in tasks)
        {
            if (task.SessionId is not int sid || !sessions.TryGetValue(sid, out var session)) continue;
            var lessonId = "s:" + sid.ToString(CultureInfo.InvariantCulture);
            if (!coveredLessons.Add(lessonId)) continue;
            var subject = !string.IsNullOrWhiteSpace(task.SubjectId)
                ? task.SubjectId
                : policy.SubjectIdForCourseName(session.CourseName)
                    ?? AiLabels.SubjectIdForName(session.CourseName)
                    ?? "unknown";
            result.Add(new RecentFeedback
            {
                SortAt = StudyTime.FromBeijingWallClock(task.UpdatedAt),
                日期 = session.StartTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                科目 = AiLabels.SubjectName(subject),
                内容 = Truncate(session.Topic, 80),
                计划分钟 = (int)(session.EndTime - session.StartTime).TotalMinutes,
                实际分钟 = task.ActualMinutes,
                对题 = task.CorrectCount,
                总题 = task.TotalCount,
                卷面得分 = task.RawScore,
                卡点 = Truncate(task.Blocker, 120),
                我的自述 = AiLabels.Feedback(task.SelfFeedback),
                我的备注 = Truncate(task.SelfNote, 160),
                已完成 = session.IsCompleted || task.CompletedAt is not null,
                记录来源 = task.ActualMinutes is not null ? "旧记录" : "旧记录（未确认时长）",
                时长登记 = null,
            });
        }

        return result.OrderByDescending(r => r.SortAt).Take(take).ToList();
    }

    private static string? FeedbackSourceLabel(string? source) => source switch
    {
        "new" => "新登记",
        "legacy" => "旧记录",
        "merged" => "新登记（含旧记录补充）",
        _ => null,
    };

    private static object WeekTotals(string label, DateTime start, IReadOnlyList<AiPlanDay> days, EffectivePlanPolicy policy) => new
    {
        名称 = label,
        起始 = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        周口径 = "自然周（周一至周日）；周预算按自然周统计，与 V5 教学周（计划章节周）的起止日不同。",
        周预算分钟 = policy.WeeklyMinutes,
        已排分钟 = days.Sum(d => d.PlannedMinutes),
        已完成分钟 = days.Sum(d => d.CompletedMinutes),
        缺口分钟 = Math.Max(0, policy.WeeklyMinutes - days.Sum(d => d.PlannedMinutes)),
        有安排天数 = days.Count(d => d.Slots.Count > 0),
        说明 = "已排分钟是当前课表上的总量（含已完成）；缺口=周预算-已排，不代表必须排满。",
    };

    private static string SlotStatus(AiPlanSlot slot)
    {
        if (slot.Completed) return "已完成";
        if (slot.HasRecord) return "已有学习记录";
        if (slot.StartedTimer) return "已开始计时";
        return slot.Expired ? "已过计划时间但未执行" : "未开始";
    }

    private static bool TopicRelevant(string topic, string lessonLabel, string locator, string? taskTopic)
    {
        if (string.IsNullOrWhiteSpace(taskTopic)) return false;
        if (topic.Length >= 2 && (taskTopic.Contains(topic, StringComparison.Ordinal) || topic.Contains(taskTopic, StringComparison.Ordinal))) return true;
        var label = lessonLabel.Length > 0 ? lessonLabel : locator;
        return label.Length >= 2 && taskTopic.Contains(label, StringComparison.Ordinal);
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    private static List<string> ReadList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static List<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed class RecentFeedback
    {
        [JsonIgnore] public DateTimeOffset SortAt { get; init; }
        public string 日期 { get; init; } = "";
        public string 科目 { get; init; } = "";
        public string 内容 { get; init; } = "";
        public int 计划分钟 { get; init; }
        public int? 实际分钟 { get; init; }
        public int? 对题 { get; init; }
        public int? 总题 { get; init; }
        public decimal? 卷面得分 { get; init; }
        public string 卡点 { get; init; } = "";
        public string 我的自述 { get; init; } = "";
        public string 我的备注 { get; init; } = "";
        public bool 已完成 { get; init; }
        public string? 记录来源 { get; init; }
        public string? 时长登记 { get; init; }
    }
}

/// <summary>Result of one context build: the JSON to send, its budget report, and the transcript
/// messages that still fit (oldest first).</summary>
public sealed record BuiltAiContext(
    string Json,
    AiContextReportDto Report,
    IReadOnlyList<AiCoachMessageEntity> History);
