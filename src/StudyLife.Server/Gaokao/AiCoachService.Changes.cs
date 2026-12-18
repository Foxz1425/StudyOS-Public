// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// The write half of the coach: preview retrieval, transactional apply and rollback. Applying
/// re-validates the stored proposal against the CURRENT calendar (it may have changed since the
/// preview) and writes through ISessionService; rollback only removes AI-created sessions that
/// are still untouched - completed sessions and sessions referenced by a running timer are kept
/// and reported, so real study history is never erased.
///
/// V5.1: every confirmed task is written twice on purpose, inside the same transaction - as a
/// calendar session (dashboard, calendar, stats read Sessions) and as a V5 launch task plus its
/// resource links (the home card, /today and the resource view read PlanLaunchTasks /
/// PlanTaskAssets).
///
/// V5.2: a proposal can also *adjust* what is already planned - replace a task, or defer it to a
/// later slot. Both keep a snapshot of the old arrangement in the change set, so a rollback can put
/// it back; anything the user really studied in the meantime is never deleted or overwritten.
/// </summary>
public sealed partial class AiCoachService
{
    public async Task<ServiceResult<ScheduleProposalDto>> GetProposalAsync(int userId, int changeSetId)
    {
        var changeSet = await db.AiChangeSets.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == changeSetId && c.AuthUserId == userId);
        if (changeSet is null) return ServiceResult<ScheduleProposalDto>.NotFound();
        var proposal = Deserialize(changeSet.PayloadJson);
        if (proposal is null) return ServiceResult<ScheduleProposalDto>.NotFound();
        proposal.ChangeSetId = changeSet.Id;
        proposal.Status = changeSet.Status;
        if (!string.Equals(changeSet.Status, "draft", StringComparison.Ordinal)) proposal.CanApply = false;
        return ServiceResult<ScheduleProposalDto>.Success(proposal);
    }

    public async Task<ServiceResult<ScheduleApplyResultDto>> ApplyAsync(int userId, int changeSetId, bool confirmShortWeek = false)
    {
        var changeSet = await db.AiChangeSets.FirstOrDefaultAsync(c => c.Id == changeSetId && c.AuthUserId == userId);
        if (changeSet is null) return ServiceResult<ScheduleApplyResultDto>.NotFound();
        if (changeSet.Status != "draft")
            return ServiceResult<ScheduleApplyResultDto>.Invalid("这条建议已经处理过，不能重复应用。");

        var proposal = Deserialize(changeSet.PayloadJson);
        if (proposal is null || proposal.Items.Count == 0)
            return ServiceResult<ScheduleApplyResultDto>.Invalid("建议内容为空，未写入任何任务。");

        var profile = await db.PlanProfiles.AsNoTracking()
            .Where(p => p.AuthUserId == userId && p.Status == "active").OrderByDescending(p => p.Id).FirstOrDefaultAsync();
        if (profile is null)
            return ServiceResult<ScheduleApplyResultDto>.Invalid("尚未导入学习计划。");

        // Serializable (BEGIN IMMEDIATE on SQLite): two *different* change sets confirmed at the
        // same moment must not both read the old calendar and then write colliding tasks. The
        // second waits for the first commit, sees the target gone/changed and is refused. The
        // version check and re-validation below therefore happen under the write lock.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

        // Version check: an adjusted task that changed since the preview must not be overwritten.
        var stale = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in proposal.Items.Where(i => i.Action is "replace" or "defer"))
        {
            if (item.TargetSessionId is not int targetId) continue;
            var current = await db.Sessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == targetId);
            if (current is null
                || (item.TargetStart is DateTime previewStart
                    && (current.StartTime != previewStart || current.EndTime != (item.TargetEnd ?? current.EndTime))))
            {
                stale.Add(item.TempId);
            }
            else if (!string.IsNullOrWhiteSpace(item.TargetTitle)
                     && !string.Equals(current.Topic ?? "", item.TargetTitle, StringComparison.Ordinal))
            {
                // Same slot but different content: another device edited the task after the preview.
                stale.Add(item.TempId);
            }
        }

        // Reset validation state and check again against the current calendar.
        foreach (var item in proposal.Items)
        {
            item.Valid = true;
            item.Errors.Clear();
            item.Warnings.Clear();
        }
        var validation = await validator.ValidateAsync(userId, profile.Id, proposal.Items);
        foreach (var item in validation.Items.Where(i => stale.Contains(i.TempId)))
        {
            item.Valid = false;
            item.Errors.Add("这条任务在你确认之前已经被修改，请重新生成建议。");
        }
        // The confirmation is all-or-nothing. Applying only the valid subset while marking the
        // whole change set applied would make the preview and the resulting timetable disagree,
        // especially when an invalid replace left its old task on the calendar.
        var invalidItems = validation.Items.Where(i => !i.Valid).ToList();
        if (invalidItems.Count > 0)
        {
            var detail = string.Join("；", invalidItems.Select(i =>
            {
                var errors = i.Errors.Count > 0 ? string.Join("，", i.Errors) : "与当前课表冲突或不再合法";
                return $"{(string.IsNullOrWhiteSpace(i.CourseName) ? "未命名任务" : i.CourseName)} " +
                       $"{(i.Start == default ? "时间未定" : i.Start.ToString("MM-dd HH:mm"))}：{errors}";
            }));
            return ServiceResult<ScheduleApplyResultDto>.Invalid(
                $"有 {invalidItems.Count} 条建议未通过当前课表的校验，本次未写入任何任务：{detail}");
        }

        var applicable = validation.Items.OrderBy(i => i.Start).ToList();
        if (applicable.Count == 0)
            return ServiceResult<ScheduleApplyResultDto>.Invalid("建议内容为空，未写入任何任务。");

        // A multi-day plan that is clearly short of the V5 weekly target must not be applied as if
        // it were the complete 24-hour week. The user has to confirm the gap explicitly; refusing
        // here leaves the change set in "draft", so nothing is written and it can still be applied
        // after the confirmation is ticked (or regenerated with more tasks).
        if (!confirmShortWeek)
        {
            var shortWeeks = validation.WeeklyBudgets.Where(b => b.RequiresConfirmation).ToList();
            if (shortWeeks.Count > 0)
            {
                var detail = string.Join("；", shortWeeks.Select(b =>
                    $"{b.WeekStart:MM-dd} 起一周 {b.PlannedMinutes}/{b.TargetMinutes} 分钟（缺口 {b.GapMinutes} 分钟）"));
                return ServiceResult<ScheduleApplyResultDto>.Invalid(
                    $"这一周的计划明显少于固定七节作息目标：{detail}。如果确认按当前缺口执行，请勾选“按缺口执行”；" +
                    "也可以让教练补齐后再确认。本次未写入任何任务。");
            }
        }

        var policy = EffectivePlanPolicy.Current;
        var result = new ScheduleApplyResultDto();
        var snapshots = new List<ScheduleSessionSnapshotDto>();
        try
        {
            // Atomic claim: two concurrent confirmations of the same proposal must never write
            // two sets of sessions. The status flip is the lock - the losing request waits for
            // the winner's commit, then updates 0 rows and is told the proposal was handled.
            var claimed = await db.AiChangeSets
                .Where(c => c.Id == changeSetId && c.AuthUserId == userId && c.Status == "draft")
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "applying"));
            if (claimed == 0)
            {
                await transaction.RollbackAsync();
                return ServiceResult<ScheduleApplyResultDto>.Invalid("这条建议已经处理过，不能重复应用。");
            }

            var index = 0;
            foreach (var item in applicable)
            {
                index++;
                var taskKey = $"ai-{changeSet.Id}-{index:00}";
                switch (item.Action)
                {
                    case "defer":
                        {
                            var target = await db.Sessions.FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == item.TargetSessionId);
                            if (target is null)
                            {
                                await transaction.RollbackAsync();
                                return ServiceResult<ScheduleApplyResultDto>.Invalid("要顺延的任务已经不存在，已回滚。");
                            }
                            var existingTask = await db.PlanLaunchTasks.AsNoTracking()
                                .FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == target.Id);
                            snapshots.Add(new ScheduleSessionSnapshotDto
                            {
                                Action = "defer",
                                SessionId = target.Id,
                                TaskKey = existingTask?.TaskKey ?? "",
                                OriginalSessionId = target.Id,
                                CourseId = target.CourseId,
                                CourseName = target.CourseName,
                                CourseColor = target.CourseColor,
                                SubjectId = item.SubjectId,
                                Topic = target.Topic,
                                Notes = target.Notes,
                                OriginalStart = target.StartTime,
                                OriginalEnd = target.EndTime,
                                Changes = item.Changes,
                            });
                            var moved = await sessions.UpdateAsync(target.Id, new StudySessionDto
                            {
                                Id = target.Id,
                                CourseId = target.CourseId,
                                CourseName = target.CourseName,
                                CourseColor = target.CourseColor,
                                StartTime = item.Start,
                                EndTime = item.End,
                                Topic = target.Topic,
                                Notes = target.Notes,
                                IsCompleted = target.IsCompleted,
                                TimerModeId = target.TimerModeId,
                                RecurrenceGroupId = target.RecurrenceGroupId,
                            });
                            if (moved.Outcome != ServiceOutcome.Success)
                            {
                                await transaction.RollbackAsync();
                                return ServiceResult<ScheduleApplyResultDto>.Invalid(moved.Error ?? "顺延任务失败，已回滚。");
                            }
                            result.DeferredCount++;
                            result.AppliedCount++;
                            result.SessionIds.Add(target.Id);
                            break;
                        }
                    case "replace":
                        {
                            var target = await db.Sessions.FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == item.TargetSessionId);
                            if (target is null)
                            {
                                await transaction.RollbackAsync();
                                return ServiceResult<ScheduleApplyResultDto>.Invalid("要替换的任务已经不存在，已回滚。");
                            }
                            var oldTask = await db.PlanLaunchTasks
                                .FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == target.Id);
                            var oldLinks = oldTask is null
                                ? []
                                : await db.PlanTaskAssets.AsNoTracking()
                                    .Where(l => l.AuthUserId == userId && l.TaskKey == oldTask.TaskKey)
                                    .OrderBy(l => l.SortOrder).ToListAsync();
                            snapshots.Add(new ScheduleSessionSnapshotDto
                            {
                                Action = "replace",
                                OriginalSessionId = target.Id,
                                OriginalTaskKey = oldTask?.TaskKey,
                                CourseId = target.CourseId,
                                CourseName = target.CourseName,
                                CourseColor = target.CourseColor,
                                SubjectId = oldTask?.SubjectId ?? item.SubjectId,
                                Topic = target.Topic,
                                Notes = target.Notes,
                                OriginalStart = target.StartTime,
                                OriginalEnd = target.EndTime,
                                OriginalTaskType = oldTask?.TaskType ?? "independent_practice",
                                OriginalInstructions = oldTask?.Instructions ?? "",
                                OriginalAcceptance = oldTask?.CompletionEvidence ?? "",
                                OriginalEntryState = oldTask?.EntryState ?? "",
                                OriginalRecurrenceGroupId = target.RecurrenceGroupId,
                                OriginalResources = oldLinks.Select(l => new ScheduleProposalResourceDto
                                {
                                    Key = l.AssetKey,
                                    Role = l.Role,
                                }).ToList(),
                                Changes = item.Changes,
                            });
                            if (oldTask is not null)
                            {
                                await db.PlanTaskAssets
                                    .Where(l => l.AuthUserId == userId && l.TaskKey == oldTask.TaskKey)
                                    .ExecuteDeleteAsync();
                                db.PlanLaunchTasks.Remove(oldTask);
                            }
                            var deleted = await sessions.DeleteAsync(target.Id);
                            if (deleted.Outcome != ServiceOutcome.Success)
                            {
                                await transaction.RollbackAsync();
                                return ServiceResult<ScheduleApplyResultDto>.Invalid(deleted.Error ?? "替换旧任务失败，已回滚。");
                            }
                            var replacement = await CreateTaskAsync(userId, item, taskKey, changeSet.Id, policy);
                            if (replacement.Outcome != ServiceOutcome.Success)
                            {
                                await transaction.RollbackAsync();
                                return ServiceResult<ScheduleApplyResultDto>.Invalid(
                                    replacement.Error ?? "写入学习任务失败，已回滚。");
                            }
                            snapshots[^1].SessionId = replacement.Value!.SessionId;
                            snapshots[^1].TaskKey = taskKey;
                            result.ReplacedCount++;
                            result.AppliedCount++;
                            result.SessionIds.Add(replacement.Value!.SessionId);
                            result.TaskIds.Add(taskKey);
                            break;
                        }
                    default:
                        {
                            var created = await CreateTaskAsync(userId, item, taskKey, changeSet.Id, policy);
                            if (created.Outcome != ServiceOutcome.Success)
                            {
                                await transaction.RollbackAsync();
                                return ServiceResult<ScheduleApplyResultDto>.Invalid(
                                    created.Error ?? "写入学习任务失败，已回滚。");
                            }
                            result.AppliedCount++;
                            result.SessionIds.Add(created.Value!.SessionId);
                            result.TaskIds.Add(taskKey);
                            break;
                        }
                }
            }

            proposal.AppliedSnapshot = snapshots;
            changeSet.PayloadJson = JsonSerializer.Serialize(proposal, Json);
            changeSet.Status = "applied";
            changeSet.AppliedAt = DateTime.Now;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            logger.LogInformation(
                "Applied AI change set {ChangeSetId}: {Added} added, {Replaced} replaced, {Deferred} deferred",
                changeSet.Id, result.AppliedCount - result.ReplacedCount - result.DeferredCount,
                result.ReplacedCount, result.DeferredCount);
            return ServiceResult<ScheduleApplyResultDto>.Success(result);
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    /// <summary>Creates the calendar session plus its V5 task row and resource links (one unit).</summary>
    private async Task<ServiceResult<CreatedTask>> CreateTaskAsync(
        int userId, ScheduleProposalItemDto item, string taskKey, int changeSetId, EffectivePlanPolicy policy)
    {
        var notes = string.IsNullOrWhiteSpace(item.Acceptance)
            ? "AI 学习教练建议（已确认）"
            : "AI 学习教练建议（已确认）\n验收：" + item.Acceptance;
        if (!string.IsNullOrWhiteSpace(item.Instructions))
            notes = "AI 学习教练建议（已确认）\n" + item.Instructions + "\n验收：" +
                    (string.IsNullOrWhiteSpace(item.Acceptance) ? "按任务说明自查" : item.Acceptance);
        if (!string.IsNullOrWhiteSpace(item.ContinuityGroup) && item.PartIndex is int partIndex)
        {
            notes += $"\n连续课程：{partIndex}/{item.PartCount ?? 2}（分组 {item.ContinuityGroup}）；两节之间正常下课休息，保持同一专题、资源与续播位置。";
        }

        var created = await sessions.CreateAsync(new StudySessionDto
        {
            CourseId = item.CourseId,
            CourseName = item.CourseName,
            CourseColor = item.CourseColor,
            StartTime = item.Start,
            EndTime = item.End,
            Topic = item.Topic,
            Notes = notes,
            IsCompleted = false,
            TimerModeId = 1,
            RecurrenceGroupId = $"ai-{changeSetId}",
        });
        if (created.Outcome != ServiceOutcome.Success) return ServiceResult<CreatedTask>.Invalid(created.Error ?? "");

        var session = created.Value!;
        var subjectId = string.IsNullOrWhiteSpace(item.SubjectId)
            ? policy.SubjectIdForCourseName(item.CourseName) ?? ""
            : item.SubjectId;
        db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
        {
            AuthUserId = userId,
            TaskKey = taskKey,
            SessionId = session.Id,
            SubjectId = subjectId,
            CourseId = session.CourseId,
            TaskType = string.IsNullOrWhiteSpace(item.TaskType) ? "independent_practice" : item.TaskType,
            Instructions = item.Instructions ?? item.Topic ?? "",
            CompletionEvidence = item.Acceptance ?? "",
            StarterMinutes = 5,
            EntryState = "ai_confirmed",
            AttemptState = "not_started",
            UpdatedAt = DateTime.Now,
        });
        var order = 0;
        foreach (var resource in item.Resources)
        {
            db.PlanTaskAssets.Add(new PlanTaskAssetEntity
            {
                AuthUserId = userId,
                TaskKey = taskKey,
                SessionId = session.Id,
                AssetKey = resource.Key,
                Role = resource.Role,
                SortOrder = order++,
                UnlockRule = resource.Role == "after_attempt" ? "作答后解锁" : "",
            });
        }
        return ServiceResult<CreatedTask>.Success(new CreatedTask(session.Id, taskKey));
    }

    private sealed record CreatedTask(int SessionId, string TaskKey);

    public async Task<ServiceResult<ScheduleRollbackResultDto>> RollbackAsync(int userId, int changeSetId)
    {
        // Rollback is one unit too: a half-deleted replacement or a half-restored old task must
        // never be committed while the change set says "rolled_back". The status claim also makes
        // two concurrent rollback clicks safe.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var changeSet = await db.AiChangeSets.FirstOrDefaultAsync(c => c.Id == changeSetId && c.AuthUserId == userId);
        if (changeSet is null) return ServiceResult<ScheduleRollbackResultDto>.NotFound();
        if (changeSet.Status != "applied")
            return ServiceResult<ScheduleRollbackResultDto>.Invalid("只有已应用的建议可以撤销。");

        var claimed = await db.AiChangeSets
            .Where(c => c.Id == changeSetId && c.AuthUserId == userId && c.Status == "applied")
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "rolling_back"));
        if (claimed == 0)
            return ServiceResult<ScheduleRollbackResultDto>.Invalid("这条建议已经处理过，不能重复撤销。");
        changeSet.Status = "rolling_back";

        var proposal = Deserialize(changeSet.PayloadJson);
        var snapshots = proposal?.AppliedSnapshot ?? [];
        var groupId = $"ai-{changeSet.Id}";
        var created = await db.Sessions.Where(s => s.AuthUserId == userId && s.RecurrenceGroupId == groupId).ToListAsync();
        var sessionIds = created.Select(s => s.Id).ToList();
        var tasks = sessionIds.Count == 0
            ? []
            : await db.PlanLaunchTasks
                .Where(t => t.AuthUserId == userId && t.SessionId != null && sessionIds.Contains(t.SessionId.Value))
                .ToListAsync();
        var tasksBySession = tasks.Where(t => t.SessionId is not null)
            .ToDictionary(t => t.SessionId!.Value);
        var result = new ScheduleRollbackResultDto();
        var now = DateTime.Now;

        try
        {
        // 1) Undo the tasks this change set created (add + the new half of a replace).
        foreach (var session in created)
        {
            tasksBySession.TryGetValue(session.Id, out var task);
            // A real record wins over the rollback in every form: completed, timed, or a V5
            // execution row with actual minutes / answers / a resume point.
            var hasStudyRecord = LegacyFeedbackEvidence.HasLegacyRecord(task, session)
                                 || task is not null
                                 && (task.RunStartedAt is not null || task.AccumulatedSeconds > 0);
            var hasNewFeedback = await db.CoreOnlyFeedbackRecords.AsNoTracking()
                .AnyAsync(r => r.AuthUserId == userId
                               && r.LessonId == "s:" + session.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (session.IsCompleted || hasStudyRecord || hasNewFeedback)
            {
                result.KeptReasons.Add($"「{session.CourseName} {session.StartTime:MM-dd HH:mm}」已标记完成或有学习记录，保留。");
                continue;
            }
            // Wall-clock protection: a lesson already under way (or a past unstarted lesson from
            // today's history) is never erased by a policy-card rollback. Only future, not-yet-
            // started cards can be retired and regenerated.
            if (session.StartTime <= now)
            {
                result.KeptReasons.Add($"「{session.CourseName} {session.StartTime:MM-dd HH:mm}」已经开始或已到计划时间，保留课次历史。");
                continue;
            }
            var hasTimer = await db.TimerState.AsNoTracking().AnyAsync(t => t.SessionId == session.Id);
            if (hasTimer)
            {
                result.KeptReasons.Add($"「{session.CourseName} {session.StartTime:MM-dd HH:mm}」已有计时记录，保留。");
                continue;
            }

            if (task is not null)
            {
                await db.PlanTaskAssets
                    .Where(l => l.AuthUserId == userId && l.TaskKey == task.TaskKey)
                    .ExecuteDeleteAsync();
                db.PlanLaunchTasks.Remove(task);
            }
            var reminderPrefix = $"{session.Id}:reminder";
            await db.SentReminders.Where(r => r.Key.StartsWith(reminderPrefix)).ExecuteDeleteAsync();
            // Delete through ISessionService, never with a bare EF Remove: the calendar list is
            // served from a version-keyed cache that only the service bumps.
            var deleted = await sessions.DeleteAsync(session.Id);
            if (deleted.Outcome != ServiceOutcome.Success)
            {
                result.KeptReasons.Add($"「{session.CourseName} {session.StartTime:MM-dd HH:mm}」删除失败，保留。");
                continue;
            }
            result.RemovedCount++;
        }

        // 2) Put deferred tasks back to their original slot (unless they were studied meanwhile).
        foreach (var snapshot in snapshots.Where(s => s.Action == "defer"))
        {
            var target = await db.Sessions.FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == snapshot.SessionId);
            if (target is null)
            {
                result.KeptReasons.Add("被顺延的任务已被删除，无法恢复原时间。");
                continue;
            }
            var linkedTask = await db.PlanLaunchTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == target.Id);
            var hasStudyRecord = LegacyFeedbackEvidence.HasLegacyRecord(linkedTask, target);
            var timerStarted = linkedTask is not null
                               && (linkedTask.RunStartedAt is not null || linkedTask.AccumulatedSeconds > 0);
            var timerRow = await db.TimerState.AsNoTracking().AnyAsync(t => t.SessionId == target.Id);
            var hasNewFeedback = await db.CoreOnlyFeedbackRecords.AsNoTracking()
                .AnyAsync(r => r.AuthUserId == userId
                               && r.LessonId == "s:" + target.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (target.IsCompleted || hasStudyRecord || timerStarted || timerRow || hasNewFeedback)
            {
                result.KeptReasons.Add($"「{target.CourseName}」已有真实学习记录或已开始计时，保留顺延后的时间。");
                continue;
            }
            var moved = await sessions.UpdateAsync(target.Id, new StudySessionDto
            {
                Id = target.Id,
                CourseId = target.CourseId,
                CourseName = target.CourseName,
                CourseColor = target.CourseColor,
                StartTime = snapshot.OriginalStart,
                EndTime = snapshot.OriginalEnd,
                Topic = target.Topic,
                Notes = target.Notes,
                IsCompleted = target.IsCompleted,
                TimerModeId = target.TimerModeId,
                RecurrenceGroupId = target.RecurrenceGroupId,
            });
            if (moved.Outcome != ServiceOutcome.Success)
            {
                result.KeptReasons.Add($"「{target.CourseName}」原时间已被占用，未能恢复。");
                continue;
            }
            result.RestoredCount++;
        }

        // 3) Re-create the tasks a replace removed, as long as its replacement was not studied.
        foreach (var snapshot in snapshots.Where(s => s.Action == "replace"))
        {
            // The replacement is allowed to stay only while its session still exists. If the user
            // manually deleted the untouched replacement, there is nothing studied to protect and
            // the original task must be restored; only an existing (kept/studied) replacement wins.
            var replacementStillExists = snapshot.SessionId != 0
                && await db.Sessions.AsNoTracking()
                    .AnyAsync(s => s.AuthUserId == userId && s.Id == snapshot.SessionId);
            if (replacementStillExists)
            {
                result.KeptReasons.Add($"「{snapshot.CourseName} {snapshot.OriginalStart:MM-dd HH:mm}」的替换任务已有学习记录或仍在使用，保留新任务，原任务不恢复。");
                continue;
            }
            var restored = await sessions.CreateAsync(new StudySessionDto
            {
                CourseId = snapshot.CourseId,
                CourseName = snapshot.CourseName,
                CourseColor = snapshot.CourseColor,
                StartTime = snapshot.OriginalStart,
                EndTime = snapshot.OriginalEnd,
                Topic = snapshot.Topic,
                Notes = snapshot.Notes,
                IsCompleted = false,
                TimerModeId = 1,
                RecurrenceGroupId = snapshot.OriginalRecurrenceGroupId,
            });
            if (restored.Outcome != ServiceOutcome.Success)
            {
                result.KeptReasons.Add($"「{snapshot.CourseName} {snapshot.OriginalStart:MM-dd HH:mm}」原时间段已被占用，未能恢复。");
                continue;
            }
            var session = restored.Value!;
            if (!string.IsNullOrWhiteSpace(snapshot.OriginalTaskKey))
            {
                db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
                {
                    AuthUserId = userId,
                    TaskKey = snapshot.OriginalTaskKey,
                    SessionId = session.Id,
                    SubjectId = snapshot.SubjectId,
                    CourseId = session.CourseId,
                    TaskType = snapshot.OriginalTaskType,
                    Instructions = snapshot.OriginalInstructions,
                    CompletionEvidence = snapshot.OriginalAcceptance,
                    StarterMinutes = 5,
                    EntryState = snapshot.OriginalEntryState,
                    AttemptState = "not_started",
                    UpdatedAt = DateTime.Now,
                });
                var order = 0;
                foreach (var resource in snapshot.OriginalResources)
                {
                    db.PlanTaskAssets.Add(new PlanTaskAssetEntity
                    {
                        AuthUserId = userId,
                        TaskKey = snapshot.OriginalTaskKey,
                        SessionId = session.Id,
                        AssetKey = resource.Key,
                        Role = resource.Role,
                        SortOrder = order++,
                        UnlockRule = resource.Role == "after_attempt" ? "作答后解锁" : "",
                    });
                }
            }
            result.RestoredCount++;
        }

        changeSet.Status = "rolled_back";
        changeSet.RolledBackAt = now;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ServiceResult<ScheduleRollbackResultDto>.Success(result);
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<ServiceResult> DiscardDraftAsync(int userId, int changeSetId)
    {
        var changeSet = await db.AiChangeSets.FirstOrDefaultAsync(c => c.Id == changeSetId && c.AuthUserId == userId);
        if (changeSet is null) return ServiceResult.NotFound();
        if (changeSet.Status != "draft")
            return ServiceResult.Invalid("只有待确认的草稿可以作废。");
        changeSet.Status = "discarded";
        await db.SaveChangesAsync();
        return ServiceResult.Success();
    }

    public async Task<List<ScheduleChangeSetDto>> ListChangesAsync(int userId)
    {
        var changeSets = await db.AiChangeSets.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule")
            .OrderByDescending(c => c.CreatedAt)
            .Take(20)
            .ToListAsync();
        var result = new List<ScheduleChangeSetDto>();
        foreach (var changeSet in changeSets)
        {
            var proposal = Deserialize(changeSet.PayloadJson);
            result.Add(new ScheduleChangeSetDto
            {
                Id = changeSet.Id,
                Status = changeSet.Status,
                Title = changeSet.Title,
                Summary = proposal?.Summary ?? "",
                ItemCount = proposal?.Items.Count ?? 0,
                CreatedAt = changeSet.CreatedAt,
                AppliedAt = changeSet.AppliedAt,
                RolledBackAt = changeSet.RolledBackAt,
            });
        }
        return result;
    }

    private static ScheduleProposalDto? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ScheduleProposalDto>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
