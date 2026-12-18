// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

public interface IStudyLaunchService
{
    /// <summary>Non-mutating preview of the 31-task launch import (dates, minutes, resources).</summary>
    Task<LaunchImportPreviewDto> PreviewAsync(int userId);

    /// <summary>Writes the launch week into the real calendar once (idempotent per task key).</summary>
    Task<LaunchImportResultDto> ApplyAsync(int userId);

    /// <summary>One day as the homepage/today page render it, including the cloud-resource state.</summary>
    Task<StudyDayDto> GetDayAsync(int userId, DateTime date);

    /// <summary>Late start (shift remaining tasks), reduced load, 60-minute minimum or rest.</summary>
    Task<ServiceResult<StudyDayDto>> SetDayModeAsync(int userId, SetStudyDayModeRequestDto request);

    /// <summary>"I answered the questions" - unlocks the answer/explanation resources.</summary>
    Task<ServiceResult<StudyDayDto>> MarkAttemptAsync(int userId, int sessionId, StudyTaskAttemptRequestDto request);

    /// <summary>Quick record: actual minutes, independent correct/total or raw score, blocker, resume point.</summary>
    Task<ServiceResult<StudyDayDto>> RecordAsync(int userId, int sessionId, StudyTaskRecordRequestDto request);

    /// <summary>Starts/pauses the study run of one task. The anchor lives on the server, so a
    /// background tab, a reload or a killed app process costs no study time.</summary>
    Task<ServiceResult<StudyDayDto>> SetRunAsync(int userId, int sessionId, StudyTaskRunRequestDto request);

    /// <summary>"近期学习资料清单": the resources of the next study days with their real state.</summary>
    Task<List<StudyMaterialItemDto>> GetMaterialsAsync(int userId, int days);

    /// <summary>"资料准备": today plus the next study day, merged by resource, with the real
    /// folder/asset state and the answer gate. Never returns a locked answer URL.</summary>
    Task<StudyResourcePrepDto> GetPrepAsync(int userId, DateTime fromDate, int days);
}

/// <summary>
/// V5.0 launch execution: turns the embedded 31 concrete first-week tasks into real calendar
/// sessions (once), then serves the daily view the homepage and the /today page render.
///
/// Hard rules from the owner's brief:
///  * content lives in Baidu Netdisk; this service only knows WHICH file/folder to open;
///  * a task is only "completed" when the user records it - planned is never completed;
///  * independent practice keeps answer/explanation resources locked until the user confirms
///    the attempt (server-side: the locked links are not even sent);
///  * importing twice never duplicates tasks and never overwrites a real record.
/// </summary>
public sealed class StudyLaunchService(StudyLifeDb db, ISessionService sessions, IStudyResourceService resources)
    : IStudyLaunchService
{
    private const string CourseCodePrefix = "GAOKAO-";

    /// <summary>V5 subject id → (display name, V4 plan subject id used in the course code).</summary>
    private static readonly Dictionary<string, (string Name, string PlanId)> Subjects = new(StringComparer.Ordinal)
    {
        ["chinese"] = ("语文", "chinese"),
        ["math"] = ("数学", "math"),
        ["english"] = ("英语", "english"),
        ["physics"] = ("物理", "physics"),
        ["chem"] = ("化学", "chemistry"),
        ["bio"] = ("生物", "biology"),
    };

    private static readonly string[] Modes = ["normal", "shift", "reduced", "minimum", "rest"];

    private static readonly Dictionary<string, string> Colors = new(StringComparer.Ordinal)
    {
        ["chinese"] = "#C0392B",
        ["math"] = "#4E79DE",
        ["english"] = "#D97706",
        ["physics"] = "#7C5CBF",
        ["chem"] = "#2FA37C",
        ["bio"] = "#3F9E4D",
    };

    // ── Import ──────────────────────────────────────────────────────────────

    public Task<LaunchImportPreviewDto> PreviewAsync(int userId) => BuildPreviewAsync(userId);

    private async Task<LaunchImportPreviewDto> BuildPreviewAsync(int userId)
    {
        var seed = LaunchSeedStore.LoadSeed();
        var issues = LaunchSeedValidator.Validate(seed);
        var assets = seed.ResourceAccess.LaunchAssetLocators.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var importedKeys = await db.PlanLaunchTasks.AsNoTracking()
            .Where(t => t.AuthUserId == userId).Select(t => t.TaskKey).ToListAsync();
        var imported = importedKeys.ToHashSet(StringComparer.Ordinal);
        var boundStates = (await db.PlanResourceAssets.AsNoTracking()
                .Where(a => a.AuthUserId == userId)
                .Select(a => new { a.Key, a.BindingState })
                .ToListAsync())
            .ToDictionary(a => a.Key, a => a.BindingState, StringComparer.Ordinal);

        LaunchPreviewAssetDto Map(string id) => new()
        {
            Key = id,
            DisplayName = assets.TryGetValue(id, out var asset) ? asset.DisplayName : id,
            MediaKind = assets.TryGetValue(id, out var asset2) ? asset2.MediaKind : "",
            BindingState = boundStates.GetValueOrDefault(id) ?? "unbound",
        };

        var preview = new LaunchImportPreviewDto
        {
            SeedHash = LaunchSeedStore.SeedHash(),
            Version = seed.Version,
            Issues = issues,
            TaskCount = seed.LaunchWeek.Tasks.Count,
            TotalMinutes = seed.LaunchWeek.Tasks.Sum(t => t.DurationMinutes),
            ExistingTasks = imported.Count,
            AlreadyImported = imported.Count >= seed.LaunchWeek.Tasks.Count,
        };

        var days = seed.LaunchWeek.Tasks
            .GroupBy(t => t.Date, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal);
        foreach (var group in days)
        {
            var day = new LaunchPreviewDayDto
            {
                Date = DateTime.Parse(group.Key),
                Minutes = group.Sum(t => t.DurationMinutes),
            };
            foreach (var task in group)
            {
                var primary = new List<LaunchPreviewAssetDto>();
                foreach (var id in task.ResourceActions.Primary) primary.Add(Map(id));
                var after = new List<LaunchPreviewAssetDto>();
                foreach (var id in task.ResourceActions.AfterAttempt) after.Add(Map(id));
                var fallback = new List<LaunchPreviewAssetDto>();
                foreach (var id in task.ResourceActions.Fallback) fallback.Add(Map(id));
                day.Tasks.Add(new LaunchPreviewTaskDto
                {
                    TaskKey = task.Id,
                    Title = task.Title,
                    SubjectId = task.SubjectId,
                    Start = task.StartLocal,
                    End = task.EndLocal,
                    Minutes = task.DurationMinutes,
                    AlreadyImported = imported.Contains(task.Id),
                    Primary = primary,
                    AfterAttempt = after,
                    Fallback = fallback,
                });
            }
            preview.Days.Add(day);
        }

        preview.FirstDate = preview.Days.Count > 0 ? preview.Days[0].Date : null;
        preview.LastDate = preview.Days.Count > 0 ? preview.Days[^1].Date : null;
        preview.CanApply = !issues.Any(i => i.Severity == "error") && !preview.AlreadyImported;
        if (preview.AlreadyImported)
            preview.Message = "首周 31 项任务已全部写入课表，再次导入不会重复生成。";
        else if (preview.ExistingTasks > 0)
            preview.Message = $"已存在 {preview.ExistingTasks} 项，导入只补写缺少的任务。";
        return preview;
    }

    public async Task<LaunchImportResultDto> ApplyAsync(int userId)
    {
        var seed = LaunchSeedStore.LoadSeed();
        var issues = LaunchSeedValidator.Validate(seed);
        var result = new LaunchImportResultDto { Issues = issues };
        if (issues.Any(i => i.Severity == "error"))
        {
            result.Status = "rejected";
            result.Message = "V5 首周数据未通过校验，未写入任何任务。";
            return result;
        }

        var profile = await db.PlanProfiles.AsNoTracking()
            .Where(p => p.AuthUserId == userId && p.Status == "active")
            .OrderByDescending(p => p.Id).FirstOrDefaultAsync();
        if (profile is null)
        {
            result.Status = "rejected";
            result.Message = "尚未导入 V4 备考方案：请先在“备考方案”页完成导入，任务需要关联六科课程。";
            return result;
        }

        var courses = await db.CustomCourses.AsNoTracking()
            .Where(c => c.StudyProgramId == profile.StudyProgramId).ToListAsync();
        var courseIdBySubject = new Dictionary<string, int>(StringComparer.Ordinal);
        var courseNameBySubject = new Dictionary<string, string>(StringComparer.Ordinal);
        var courseColorBySubject = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (subjectId, info) in Subjects)
        {
            var code = CourseCodePrefix + info.PlanId.ToUpperInvariant();
            var course = courses.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase))
                         ?? courses.FirstOrDefault(c => c.Name == info.Name);
            if (course is null)
            {
                result.Status = "rejected";
                result.Message = $"缺少“{info.Name}”课程，无法写入任务；请重新导入 V4 备考方案。";
                return result;
            }
            courseIdBySubject[subjectId] = StudyProgramCatalog.CustomCourseIdOffset + course.Id;
            courseNameBySubject[subjectId] = string.IsNullOrWhiteSpace(course.Name) ? info.Name : course.Name;
            courseColorBySubject[subjectId] = string.IsNullOrWhiteSpace(course.Color)
                ? Colors.GetValueOrDefault(subjectId, "#6C5CE7")
                : course.Color;
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await resources.EnsureSeedAsync(userId);
            result.CreatedRoots = await db.PlanResourceRoots.CountAsync(r => r.AuthUserId == userId);
            result.CreatedAssets = await db.PlanResourceAssets.CountAsync(a => a.AuthUserId == userId);

            var imported = (await db.PlanLaunchTasks.Where(t => t.AuthUserId == userId)
                    .Select(t => t.TaskKey).ToListAsync())
                .ToHashSet(StringComparer.Ordinal);

            foreach (var task in seed.LaunchWeek.Tasks)
            {
                if (imported.Contains(task.Id)) { result.SkippedTasks++; continue; }

                var subject = Subjects[task.SubjectId];
                var date = DateTime.Parse(task.Date);
                var start = date + TimeSpan.Parse(task.StartLocal);
                var end = date + TimeSpan.Parse(task.EndLocal);
                var sessionResult = await sessions.CreateAsync(new StudySessionDto
                {
                    CourseId = courseIdBySubject[task.SubjectId],
                    CourseName = courseNameBySubject[task.SubjectId],
                    CourseColor = courseColorBySubject[task.SubjectId],
                    StartTime = start,
                    EndTime = end,
                    Topic = task.Title,
                    Notes = BuildNotes(task),
                    IsCompleted = false,
                    TimerModeId = 0,
                });
                if (sessionResult.Outcome != ServiceOutcome.Success || sessionResult.Value is null)
                    throw new InvalidOperationException(sessionResult.Error ?? "session could not be created");

                var sessionId = sessionResult.Value.Id;
                db.PlanLaunchTasks.Add(new PlanLaunchTaskEntity
                {
                    AuthUserId = userId,
                    TaskKey = task.Id,
                    SessionId = sessionId,
                    SubjectId = task.SubjectId,
                    CourseId = courseIdBySubject[task.SubjectId],
                    TaskType = task.Type,
                    Instructions = task.Instructions,
                    CompletionEvidence = task.CompletionEvidence,
                    StarterMinutes = task.StarterMinutes,
                    EntryState = task.EntryState,
                    AttemptState = "not_started",
                    UpdatedAt = DateTime.Now,
                });

                var order = 0;
                foreach (var id in task.ResourceActions.Primary)
                    db.PlanTaskAssets.Add(Link(userId, task.Id, sessionId, id, "primary", order++, task.ResourceActions.UnlockRule));
                foreach (var id in task.ResourceActions.AfterAttempt)
                    db.PlanTaskAssets.Add(Link(userId, task.Id, sessionId, id, "after_attempt", order++, task.ResourceActions.UnlockRule));
                foreach (var id in task.ResourceActions.Fallback)
                    db.PlanTaskAssets.Add(Link(userId, task.Id, sessionId, id, "fallback", order++, task.ResourceActions.UnlockRule));

                result.CreatedSessions++;
            }

            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            result.Status = result.CreatedSessions == 0 ? "noop" : "applied";
            result.Message = result.CreatedSessions == 0
                ? "首周任务已存在，未重复生成。"
                : $"已写入 {result.CreatedSessions} 项任务（跳过已存在 {result.SkippedTasks} 项）。";
            return result;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
        {
            await transaction.RollbackAsync();
            result.Status = "rejected";
            result.Message = "写入任务失败，已整体回滚：" + ex.Message;
            result.CreatedSessions = 0;
            return result;
        }
    }

    private static PlanTaskAssetEntity Link(int userId, string taskKey, int sessionId, string assetKey, string role, int order, string unlockRule) =>
        new()
        {
            AuthUserId = userId,
            TaskKey = taskKey,
            SessionId = sessionId,
            AssetKey = assetKey,
            Role = role,
            SortOrder = order,
            UnlockRule = unlockRule,
        };

    private static string BuildNotes(LaunchTaskSeed task)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(task.Instructions)) parts.Add(task.Instructions);
        if (!string.IsNullOrWhiteSpace(task.CompletionEvidence)) parts.Add("验收：" + task.CompletionEvidence);
        if (!string.IsNullOrWhiteSpace(task.ResourceActions.UnlockRule)) parts.Add("规则：" + task.ResourceActions.UnlockRule);
        return string.Join("\n", parts);
    }

    // ── Day view ────────────────────────────────────────────────────────────

    public async Task<StudyDayDto> GetDayAsync(int userId, DateTime date)
    {
        var dayStart = date.Date;
        var dayEnd = dayStart.AddDays(1);
        var state = await db.PlanDayStates.AsNoTracking()
            .FirstOrDefaultAsync(d => d.AuthUserId == userId && d.Date == dayStart);

        var sessionRows = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.StartTime >= dayStart && s.StartTime < dayEnd)
            .OrderBy(s => s.StartTime).ToListAsync();
        var sessionIds = sessionRows.Select(s => s.Id).ToList();
        var tasks = await db.PlanLaunchTasks.AsNoTracking()
            .Where(t => t.AuthUserId == userId && t.SessionId != null && sessionIds.Contains(t.SessionId.Value))
            .ToListAsync();
        var taskKeys = tasks.Select(t => t.TaskKey).ToList();
        var links = await db.PlanTaskAssets.AsNoTracking()
            .Where(l => l.AuthUserId == userId && taskKeys.Contains(l.TaskKey))
            .OrderBy(l => l.SortOrder).ToListAsync();
        var assets = await db.PlanResourceAssets.AsNoTracking()
            .Where(a => a.AuthUserId == userId).ToListAsync();
        var roots = await db.PlanResourceRoots.AsNoTracking()
            .Where(r => r.AuthUserId == userId).ToListAsync();
        var assetsByKey = assets.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var rootsByKey = roots.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var answersByRoot = AnswerRoots(assets);
        var tasksBySession = tasks.Where(t => t.SessionId is not null)
            .ToDictionary(t => t.SessionId!.Value);
        var linksByTask = links.GroupBy(l => l.TaskKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var mode = state?.Mode is { Length: > 0 } stored && Modes.Contains(stored) ? stored : "normal";
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId);
        var planInitialized = await db.PlanLaunchTasks.AsNoTracking()
            .AnyAsync(t => t.AuthUserId == userId);
        var dto = new StudyDayDto
        {
            Date = dayStart,
            Mode = mode,
            ShiftMinutes = state?.ShiftMinutes ?? 0,
            NormalDayMinutes = policy.NormalDayMinutes,
            ReducedDayMinutes = policy.ModeMinutes("reduced"),
            MinimumDayMinutes = policy.ModeMinutes("minimum"),
            // 2026-12-04: no fixed weekend rest. A day is a rest day only when the student set the
            // explicit "rest" mode for it; Sunday is a normal, plannable day.
            IsRestDay = string.Equals(mode, "rest", StringComparison.Ordinal),
            PlanInitialized = planInitialized,
            HasLaunchPlan = tasks.Count > 0,
        };

        foreach (var session in sessionRows)
        {
            if (!tasksBySession.TryGetValue(session.Id, out var task)) continue;
            var taskLinks = linksByTask.GetValueOrDefault(task.TaskKey, []);
            var unlocked = task.AnswerUnlockedAt is not null;
            var item = new StudyDayTaskDto
            {
                SessionId = session.Id,
                TaskKey = task.TaskKey,
                SubjectId = task.SubjectId,
                SubjectName = Subjects.GetValueOrDefault(task.SubjectId).Name ?? task.SubjectId,
                Title = session.Topic ?? "",
                Start = session.StartTime,
                End = session.EndTime,
                PlannedMinutes = (int)(session.EndTime - session.StartTime).TotalMinutes,
                IsCompleted = session.IsCompleted,
                TaskType = task.TaskType,
                Instructions = task.Instructions,
                CompletionEvidence = task.CompletionEvidence,
                StarterMinutes = task.StarterMinutes,
                FirstAction = FirstActionFor(task.TaskKey, task.Instructions),
                AttemptState = unlocked ? "attempted" : "not_started",
                AnswerUnlocked = unlocked,
                ActualMinutes = task.ActualMinutes,
                CorrectCount = task.CorrectCount,
                TotalCount = task.TotalCount,
                RawScore = task.RawScore,
                Blocker = task.Blocker,
                VideoResumeSeconds = task.VideoResumeSeconds,
                SelfFeedback = task.SelfFeedback,
                SelfNote = task.SelfNote,
                RunStartedAt = task.RunStartedAt,
                AccumulatedSeconds = task.AccumulatedSeconds,
            };

            foreach (var link in taskLinks)
            {
                if (!assetsByKey.TryGetValue(link.AssetKey, out var asset)) continue;
                var rootsEntry = rootsByKey.GetValueOrDefault(asset.RootKey);
                var locked = link.Role == "after_attempt" && !unlocked;
                var assetDto = ToTaskAssetDto(asset, rootsEntry, link.Role, link.SortOrder,
                    answersByRoot.GetValueOrDefault(asset.RootKey), locked);
                switch (link.Role)
                {
                    case "after_attempt": item.AfterAttempt.Add(assetDto); break;
                    case "fallback": item.Fallback.Add(assetDto); break;
                    default: item.Primary.Add(assetDto); break;
                }
            }

            dto.Tasks.Add(item);
        }

        ApplyMode(dto, mode);
        dto.PlannedMinutes = dto.Tasks.Sum(t => t.PlannedMinutes);
        dto.CompletedMinutes = dto.Tasks.Where(t => t.IsCompleted)
            .Sum(t => t.ActualMinutes ?? t.PlannedMinutes);
        // "Today's effective study": every recorded minute counts, including a task that was only
        // partly done - a completion-only count would show 0 after a real 20-minute session.
        dto.RecordedMinutes = dto.Tasks.Where(t => t.ActualMinutes is not null)
            .Sum(t => t.ActualMinutes!.Value);
        dto.InScopeMinutes = dto.Tasks.Where(t => t.InScope).Sum(t => t.PlannedMinutes);
        dto.CurrentTaskSessionId = CurrentTask(dto);
        return dto;
    }

    private static string FirstActionFor(string taskKey, string instructions)
    {
        if (string.IsNullOrWhiteSpace(instructions)) return "";
        var firstSentence = instructions.Split(['。', '；', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return firstSentence.Length > 0 ? firstSentence[0] + "。" : instructions;
    }

    private static StudyTaskAssetDto ToTaskAssetDto(PlanResourceAssetEntity asset, PlanResourceRootEntity? root,
        string role, int sortOrder, bool rootContainsAnswers, bool locked)
    {
        var linkKind = StudyResourceService.EffectiveLinkKind(asset, root);
        var hasEntry = linkKind != "none";
        var folderUrl = hasEntry ? asset.FolderUrl ?? root?.FolderUrl : null;
        return new StudyTaskAssetDto
        {
            Key = asset.Key,
            DisplayName = asset.DisplayName,
            MediaKind = asset.MediaKind,
            EvidenceState = asset.EvidenceState,
            BindingState = asset.BindingState,
            LinkKind = linkKind,
            OpenUrl = locked || !hasEntry ? null : asset.FileUrl ?? folderUrl,
            FolderUrl = locked || !hasEntry ? null : folderUrl,
            LocalPath = locked || !hasEntry ? null : asset.LocalPath,
            Locked = locked,
            InheritsRootFolder = linkKind == "root_folder",
            RootContainsAnswers = rootContainsAnswers,
            Breadcrumb = root is null ? [] : StudyResourceService.ParseList(root.CloudBreadcrumbJson),
            RootKey = asset.RootKey,
            RootDisplayName = root?.DisplayName ?? "",
            FileNameToFind = asset.FileName ?? StudyResourceService.LastSegment(asset.DisplayName),
            Note = asset.Note,
            SortOrder = sortOrder,
            Role = role,
        };
    }

    /// <summary>Which locator roots are known to also hold answers/explanations (V5 evidence only).</summary>
    private static Dictionary<string, bool> AnswerRoots(IEnumerable<PlanResourceAssetEntity> assets) =>
        assets.GroupBy(a => a.RootKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => StudyResourceService.RootContainsAnswers(g), StringComparer.Ordinal);

    /// <summary>Reduced load / 60-minute minimum: pick the three tasks of the day that matter.</summary>
    private static void ApplyMode(StudyDayDto day, string mode)
    {
        if (mode is not ("reduced" or "minimum"))
        {
            foreach (var task in day.Tasks) task.InScope = mode != "rest";
            return;
        }

        var inScope = new HashSet<int>();
        var plan = new List<StudyDayPlanItemDto>();
        var candidates = day.Tasks.Where(t => !t.IsCompleted).ToList();
        if (candidates.Count == 0) candidates = day.Tasks.ToList();

        var vocab = candidates.FirstOrDefault(t => t.SubjectId == "english" && t.TaskType == "recall")
                    ?? candidates.FirstOrDefault(t => t.SubjectId == "english");
        var core = candidates.Where(t => !ReferenceEquals(t, vocab)).OrderByDescending(t => t.PlannedMinutes).FirstOrDefault();
        var practice = candidates.Where(t => !ReferenceEquals(t, vocab) && !ReferenceEquals(t, core))
            .Where(t => t.TaskType is "practice" or "review")
            .OrderBy(t => t.PlannedMinutes).FirstOrDefault()
            ?? candidates.Where(t => !ReferenceEquals(t, vocab) && !ReferenceEquals(t, core))
                .OrderBy(t => t.PlannedMinutes).FirstOrDefault();

        void Add(StudyDayTaskDto? task, string label, int minutes)
        {
            if (task is null) return;
            inScope.Add(task.SessionId);
            plan.Add(new StudyDayPlanItemDto
            {
                Label = label,
                SessionId = task.SessionId,
                Minutes = Math.Min(minutes, Math.Max(5, task.PlannedMinutes)),
            });
        }

        if (mode == "reduced")
        {
            Add(vocab, "英语词汇", 20);
            Add(core, "当天核心专题", 70);
            Add(practice, "独立练习", 30);
        }
        else
        {
            Add(vocab, "英语词汇", 15);
            Add(core, "当天核心专题", 30);
            Add(practice, "订正/独立题", 15);
        }

        foreach (var task in day.Tasks) task.InScope = inScope.Contains(task.SessionId);
        day.ModePlan = plan;
    }

    private static int? CurrentTask(StudyDayDto day)
    {
        if (day.Mode == "rest") return null;
        var now = DateTime.Now;
        var scoped = day.Tasks.Where(t => t.InScope).ToList();
        if (scoped.Count == 0) scoped = day.Tasks.ToList();
        var running = scoped.FirstOrDefault(t => !t.IsCompleted && t.Start <= now && t.End > now);
        if (running is not null) return running.SessionId;
        var next = scoped.FirstOrDefault(t => !t.IsCompleted && t.Start > now);
        if (next is not null) return next.SessionId;
        return scoped.FirstOrDefault(t => !t.IsCompleted)?.SessionId;
    }

    // ── Day mode ────────────────────────────────────────────────────────────

    public async Task<ServiceResult<StudyDayDto>> SetDayModeAsync(int userId, SetStudyDayModeRequestDto request)
    {
        var mode = (request.Mode ?? "").Trim().ToLowerInvariant();
        if (!Modes.Contains(mode)) return ServiceResult<StudyDayDto>.Invalid($"Unknown mode '{request.Mode}'.");
        var date = request.Date.Date;
        var now = DateTime.Now;
        var shift = mode == "shift" ? Math.Clamp(request.ShiftMinutes, 1, 240) : 0;
        if (mode == "shift" && shift == 0)
            return ServiceResult<StudyDayDto>.Invalid("Shift mode needs a number of minutes between 1 and 240.");
        // Reduced/minimum/rest are just today's selection and are harmless for any date; moving
        // real calendar entries is not - a shifted past task would be a false history entry.
        if (mode == "shift" && date < now.Date)
            return ServiceResult<StudyDayDto>.Invalid("Only a day that has not started yet can be shifted.");

        if (mode == "shift")
        {
            var dayEnd = date.AddDays(1);
            var sessionRows = await db.Sessions
                .Where(s => s.AuthUserId == userId && s.StartTime >= date && s.StartTime < dayEnd)
                .OrderBy(s => s.StartTime).ToListAsync();
            var ids = sessionRows.Select(s => s.Id).ToList();
            var taskSessions = await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.SessionId != null && ids.Contains(t.SessionId.Value))
                .Select(t => t.SessionId!.Value).ToListAsync();
            var planned = taskSessions.ToHashSet();

            foreach (var session in sessionRows.OrderByDescending(s => s.StartTime))
            {
                if (!planned.Contains(session.Id) || session.IsCompleted) continue;
                // Already running or finished tasks keep their real time - only what has not
                // started yet moves (a shifted record would be a false history entry).
                if (session.StartTime <= now) continue;
                var dto = new StudySessionDto
                {
                    Id = session.Id,
                    CourseId = session.CourseId,
                    CourseName = session.CourseName,
                    CourseColor = session.CourseColor,
                    StartTime = session.StartTime.AddMinutes(shift),
                    EndTime = session.EndTime.AddMinutes(shift),
                    Topic = session.Topic,
                    Notes = session.Notes,
                    IsCompleted = session.IsCompleted,
                    TimerModeId = session.TimerModeId,
                    RecurrenceGroupId = session.RecurrenceGroupId,
                };
                var update = await sessions.UpdateAsync(session.Id, dto);
                if (update.Outcome == ServiceOutcome.Invalid)
                    return ServiceResult<StudyDayDto>.Invalid(update.Error ?? "Could not shift the remaining tasks.");
            }
        }

        var state = await db.PlanDayStates.FirstOrDefaultAsync(d => d.AuthUserId == userId && d.Date == date);
        if (state is null)
        {
            state = new PlanDayStateEntity { AuthUserId = userId, Date = date };
            db.PlanDayStates.Add(state);
        }
        state.Mode = mode;
        state.ShiftMinutes = shift;
        state.UpdatedAt = now;
        await db.SaveChangesAsync();

        return ServiceResult<StudyDayDto>.Success(await GetDayAsync(userId, date));
    }

    // ── Recording ───────────────────────────────────────────────────────────

    public async Task<ServiceResult<StudyDayDto>> MarkAttemptAsync(int userId, int sessionId, StudyTaskAttemptRequestDto request)
    {
        var task = await db.PlanLaunchTasks.FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == sessionId);
        if (task is null) return ServiceResult<StudyDayDto>.NotFound();
        if (request.Attempted)
        {
            task.AnswerUnlockedAt ??= DateTime.Now;
            task.AttemptState = "attempted";
        }
        else
        {
            // Re-locking is allowed (a wrong click), but the unlock timestamp is dropped so the
            // answers are hidden again.
            task.AnswerUnlockedAt = null;
            task.AttemptState = "not_started";
        }
        task.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync();
        return ServiceResult<StudyDayDto>.Success(await GetDayAsync(userId, (await SessionDateAsync(userId, sessionId)) ?? DateTime.Today));
    }

    public async Task<ServiceResult<StudyDayDto>> RecordAsync(int userId, int sessionId, StudyTaskRecordRequestDto request)
    {
        var task = await db.PlanLaunchTasks.FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == sessionId);
        if (task is null) return ServiceResult<StudyDayDto>.NotFound();

        // Saving a record ends the running segment (its seconds are banked, never dropped).
        BankRunningSegment(task);

        if (request.ActualMinutes is { } minutes)
        {
            if (minutes < 0 || minutes > 1440) return ServiceResult<StudyDayDto>.Invalid("Actual minutes must be between 0 and 1440.");
            task.ActualMinutes = minutes;
        }
        else if (task.AccumulatedSeconds > 0)
        {
            // The timer is the default, never a silent fact: the form shows this number before
            // saving and the user can correct it.
            task.ActualMinutes = Math.Min(1440, (int)Math.Round(task.AccumulatedSeconds / 60.0, MidpointRounding.AwayFromZero));
        }
        if (request.CorrectCount is { } correct)
        {
            if (correct < 0) return ServiceResult<StudyDayDto>.Invalid("Correct count must not be negative.");
            task.CorrectCount = correct;
        }
        if (request.TotalCount is { } total)
        {
            if (total < 0) return ServiceResult<StudyDayDto>.Invalid("Total count must not be negative.");
            task.TotalCount = total;
        }
        if (task.CorrectCount is not null && task.TotalCount is not null && task.CorrectCount > task.TotalCount)
            return ServiceResult<StudyDayDto>.Invalid("Correct count cannot exceed the total count.");
        if (request.RawScore is { } raw)
        {
            if (raw < 0 || raw > 750) return ServiceResult<StudyDayDto>.Invalid("Raw score must be between 0 and 750.");
            task.RawScore = raw;
        }
        if (request.Blocker is not null)
        {
            var blocker = request.Blocker.Trim();
            if (blocker.Length > 500) return ServiceResult<StudyDayDto>.Invalid("Blocker must be at most 500 characters long.");
            task.Blocker = blocker.Length == 0 ? null : blocker;
        }
        if (request.VideoResumeSeconds is { } resume)
        {
            if (resume < 0 || resume > 24 * 3600) return ServiceResult<StudyDayDto>.Invalid("Resume point must be between 0 and 24 hours.");
            task.VideoResumeSeconds = resume;
        }
        // The student's own three-level report about this task. The enum string comes from the
        // shared teaching contract; it is stored as self-reported evidence and never copied into
        // MasteryRecord (that needs an independent check).
        if (request.SelfFeedback is not null)
        {
            var feedback = request.SelfFeedback.Trim();
            if (feedback.Length > 0 && !AiTeachingFeedback.IsValid(feedback))
                return ServiceResult<StudyDayDto>.Invalid("Self feedback must be mastered, shaky, not_understood or empty.");
            task.SelfFeedback = feedback;
        }
        if (request.SelfNote is not null)
        {
            var note = request.SelfNote.Trim();
            if (note.Length > 500) return ServiceResult<StudyDayDto>.Invalid("Self note must be at most 500 characters long.");
            task.SelfNote = note.Length == 0 ? null : note;
        }

        var date = await SessionDateAsync(userId, sessionId);
        task.UpdatedAt = DateTime.Now;

        if (request.Completed is { } completed)
        {
            var session = await db.Sessions.FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == sessionId);
            if (session is null) return ServiceResult<StudyDayDto>.NotFound();
            if (session.IsCompleted != completed)
            {
                var update = await sessions.UpdateAsync(sessionId, new StudySessionDto
                {
                    Id = session.Id,
                    CourseId = session.CourseId,
                    CourseName = session.CourseName,
                    CourseColor = session.CourseColor,
                    StartTime = session.StartTime,
                    EndTime = session.EndTime,
                    Topic = session.Topic,
                    Notes = session.Notes,
                    IsCompleted = completed,
                    TimerModeId = session.TimerModeId,
                    RecurrenceGroupId = session.RecurrenceGroupId,
                });
                if (update.Outcome != ServiceOutcome.Success)
                    return ServiceResult<StudyDayDto>.Invalid(update.Error ?? "Could not save the completion state.");
            }
            task.CompletedAt = completed ? (task.CompletedAt ?? DateTime.Now) : null;
        }

        await db.SaveChangesAsync();
        return ServiceResult<StudyDayDto>.Success(await GetDayAsync(userId, date ?? DateTime.Today));
    }

    // ── Study run (server-side timer anchor) ────────────────────────────────

    public async Task<ServiceResult<StudyDayDto>> SetRunAsync(int userId, int sessionId, StudyTaskRunRequestDto request)
    {
        // Two devices can start two different tasks in the same instant. Without a write lock
        // both requests read "nothing is running", both set their own anchor, and the same
        // wall-clock minutes are then counted twice (once per task). Serializable maps to
        // BEGIN IMMEDIATE on SQLite: the second request waits for the first commit and sees
        // its anchor, so it banks it instead of starting a second one.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

        var task = await db.PlanLaunchTasks.FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == sessionId);
        if (task is null)
        {
            await transaction.RollbackAsync();
            return ServiceResult<StudyDayDto>.NotFound();
        }

        var now = DateTime.Now;
        if (request.Running)
        {
            // Only one genuine study segment at a time: starting this task banks whatever else
            // was still running (another task, another device, a forgotten tab) - two anchors
            // would otherwise double-count the same wall-clock minutes.
            var others = await db.PlanLaunchTasks
                .Where(t => t.AuthUserId == userId && t.Id != task.Id && t.RunStartedAt != null)
                .ToListAsync();
            foreach (var other in others)
            {
                BankRunningSegment(other, now);
                other.UpdatedAt = now;
            }
            // Idempotent: a repeated start (double tap, second device, retry) keeps the original
            // anchor instead of restarting - no time is lost and none is counted twice.
            task.RunStartedAt ??= now;
        }
        else
        {
            BankRunningSegment(task, now);
        }
        task.UpdatedAt = now;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ServiceResult<StudyDayDto>.Success(
            await GetDayAsync(userId, (await SessionDateAsync(userId, sessionId)) ?? DateTime.Today));
    }

    /// <summary>Folds the running segment's wall-clock seconds into the counter and clears the
    /// anchor. A no-op when nothing runs, so pause/record/complete can all call it safely.</summary>
    private static void BankRunningSegment(PlanLaunchTaskEntity task, DateTime? now = null)
    {
        if (task.RunStartedAt is not { } anchor) return;
        var seconds = (int)Math.Max(0, ((now ?? DateTime.Now) - anchor).TotalSeconds);
        // A stale anchor from days ago (device off, forgot to stop) must not book a day of study.
        task.AccumulatedSeconds = Math.Clamp(task.AccumulatedSeconds + Math.Min(seconds, 24 * 3600), 0, 24 * 3600);
        task.RunStartedAt = null;
    }

    private async Task<DateTime?> SessionDateAsync(int userId, int sessionId) =>
        (await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == sessionId))?.StartTime.Date;

    // ── Materials ───────────────────────────────────────────────────────────

    public async Task<List<StudyMaterialItemDto>> GetMaterialsAsync(int userId, int days)
    {
        await resources.EnsureSeedAsync(userId);
        days = Math.Clamp(days, 1, 7);
        var from = DateTime.Today;
        var to = from.AddDays(days + 1);
        var sessionRows = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.StartTime >= from && s.StartTime < to)
            .OrderBy(s => s.StartTime).ToListAsync();
        var ids = sessionRows.Select(s => s.Id).ToList();
        var tasks = await db.PlanLaunchTasks.AsNoTracking()
            .Where(t => t.AuthUserId == userId && t.SessionId != null && ids.Contains(t.SessionId.Value)).ToListAsync();
        if (tasks.Count == 0) return [];

        var taskKeys = tasks.Select(t => t.TaskKey).ToList();
        var links = await db.PlanTaskAssets.AsNoTracking()
            .Where(l => l.AuthUserId == userId && taskKeys.Contains(l.TaskKey))
            .OrderBy(l => l.SortOrder).ToListAsync();
        var assets = await db.PlanResourceAssets.AsNoTracking()
            .Where(a => a.AuthUserId == userId).ToListAsync();
        var roots = await db.PlanResourceRoots.AsNoTracking()
            .Where(r => r.AuthUserId == userId).ToListAsync();
        var assetsByKey = assets.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var rootsByKey = roots.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var answersByRoot = AnswerRoots(assets);
        var sessionsById = sessionRows.ToDictionary(s => s.Id);
        var taskByKey = tasks.ToDictionary(t => t.TaskKey, StringComparer.Ordinal);

        var items = new List<StudyMaterialItemDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            if (!assetsByKey.TryGetValue(link.AssetKey, out var asset)) continue;
            if (!taskByKey.TryGetValue(link.TaskKey, out var task) || task.SessionId is null) continue;
            if (!sessionsById.TryGetValue(task.SessionId.Value, out var session)) continue;
            if (session.StartTime.Date >= from.AddDays(days)) continue;
            var dedupe = $"{session.StartTime:yyyy-MM-dd}|{link.TaskKey}|{asset.Key}|{link.Role}";
            if (!seen.Add(dedupe)) continue;
            var locked = link.Role == "after_attempt" && task.AnswerUnlockedAt is null;
            items.Add(new StudyMaterialItemDto
            {
                Date = session.StartTime.Date,
                TaskKey = link.TaskKey,
                TaskTitle = session.Topic ?? "",
                SubjectId = task.SubjectId,
                Role = link.Role,
                Asset = ToTaskAssetDto(asset, rootsByKey.GetValueOrDefault(asset.RootKey), link.Role, link.SortOrder,
                    answersByRoot.GetValueOrDefault(asset.RootKey), locked),
            });
        }

        return items.OrderBy(i => i.Date).ThenBy(i => i.TaskKey, StringComparer.Ordinal).ToList();
    }

    // ── Two-day material preparation ───────────────────────────────────────

    /// <inheritdoc />
    public async Task<StudyResourcePrepDto> GetPrepAsync(int userId, DateTime fromDate, int days)
    {
        await resources.EnsureSeedAsync(userId);
        var from = fromDate.Date;
        days = Math.Clamp(days, 1, 2);

        // Only dates that really have launch tasks count as study days; a Sunday (or any empty
        // date) in between is skipped instead of being presented as "the next study day".
        var lookAheadEnd = from.AddDays(22);
        var taskDates = (await db.Sessions.AsNoTracking()
                .Where(s => s.AuthUserId == userId && s.StartTime >= from && s.StartTime < lookAheadEnd)
                .Select(s => s.StartTime)
                .ToListAsync())
            .Select(d => d.Date)
            .Distinct()
            .OrderBy(d => d)
            .ToList();
        var dates = new List<DateTime> { from };
        if (days == 2)
        {
            var next = taskDates.FirstOrDefault(d => d > from);
            if (next != default) dates.Add(next);
        }

        var dayList = new List<StudyDayDto>();
        foreach (var date in dates) dayList.Add(await GetDayAsync(userId, date));

        var allAssets = await resources.GetAssetsAsync(userId);
        var assetsByKey = allAssets.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var roots = await resources.GetRootsAsync(userId);
        var seed = LaunchSeedStore.LoadSeed();
        var teachers = seed.Subjects.ToDictionary(s => s.Id, s => s.Teacher, StringComparer.Ordinal);
        string TeacherFor(string subjectId) => teachers.GetValueOrDefault(subjectId) ?? "";
        var usedRootKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in dayList)
            foreach (var task in day.Tasks)
                foreach (var asset in task.Primary.Concat(task.AfterAttempt).Concat(task.Fallback))
                    if (!string.IsNullOrEmpty(asset.RootKey)) usedRootKeys.Add(asset.RootKey);

        // An answer link stays locked for the whole preparation page if ANY task still gates it.
        var lockedByAsset = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var day in dayList)
            foreach (var task in day.Tasks)
            {
                foreach (var asset in task.AfterAttempt)
                    lockedByAsset[asset.Key] = lockedByAsset.GetValueOrDefault(asset.Key) || asset.Locked;
                foreach (var asset in task.Primary.Concat(task.Fallback))
                    lockedByAsset.TryAdd(asset.Key, false);
            }

        var fallbackKeysByTask = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var day in dayList)
            foreach (var task in day.Tasks)
                if (task.Fallback.Count > 0)
                    fallbackKeysByTask[task.TaskKey] = task.Fallback.Select(a => a.Key).ToList();

        var prep = new StudyResourcePrepDto
        {
            GeneratedAt = DateTime.Now,
            FromDate = from,
            Roots = roots.Where(r => usedRootKeys.Contains(r.Key)).ToList(),
        };

        var entries = new Dictionary<string, StudyPrepEntryDto>(StringComparer.Ordinal);
        foreach (var day in dayList)
        {
            var prepDay = new StudyPrepDayDto
            {
                Date = day.Date,
                IsRestDay = day.IsRestDay,
                Mode = day.Mode,
                PlannedMinutes = day.PlannedMinutes,
                TaskCount = day.Tasks.Count,
            };
            foreach (var task in day.Tasks)
            {
                prepDay.Tasks.Add(new StudyPrepTaskDto
                {
                    SessionId = task.SessionId,
                    TaskKey = task.TaskKey,
                    SubjectId = task.SubjectId,
                    SubjectName = task.SubjectName,
                    Teacher = TeacherFor(task.SubjectId),
                    Title = task.Title,
                    TaskType = task.TaskType,
                    Start = task.Start,
                    End = task.End,
                    PlannedMinutes = task.PlannedMinutes,
                    IsCompleted = task.IsCompleted,
                    AnswerUnlocked = task.AnswerUnlocked,
                    IsCurrent = task.SessionId == day.CurrentTaskSessionId,
                    Primary = task.Primary,
                    AfterAttempt = task.AfterAttempt,
                    Fallback = task.Fallback,
                });

                void Collect(List<StudyTaskAssetDto> assets, string role)
                {
                    foreach (var asset in assets)
                    {
                        if (!entries.TryGetValue(asset.Key, out var entry))
                        {
                            entry = new StudyPrepEntryDto
                            {
                                Key = asset.Key,
                                SubjectId = task.SubjectId,
                                SubjectName = task.SubjectName,
                                Teacher = TeacherFor(task.SubjectId),
                                RootKey = asset.RootKey,
                                RootDisplayName = asset.RootDisplayName,
                                DisplayName = asset.DisplayName,
                                MediaKind = asset.MediaKind,
                                EvidenceState = asset.EvidenceState,
                                BindingState = asset.BindingState,
                                LinkKind = asset.LinkKind,
                                OpenUrl = asset.OpenUrl,
                                FolderUrl = asset.FolderUrl,
                                LocalPath = asset.LocalPath,
                                Breadcrumb = asset.Breadcrumb,
                                FileNameToFind = asset.FileNameToFind,
                                InheritsRootFolder = asset.InheritsRootFolder,
                                RootContainsAnswers = asset.RootContainsAnswers,
                                Locked = asset.Locked,
                            };
                            entries[asset.Key] = entry;
                        }
                        entry.Locked |= asset.Locked;
                        entry.InheritsRootFolder |= asset.InheritsRootFolder;
                        entry.RootContainsAnswers |= asset.RootContainsAnswers;
                        if (!entry.Roles.Contains(role, StringComparer.Ordinal)) entry.Roles.Add(role);
                        entry.UsedBy.Add(new StudyPrepUsageDto
                        {
                            Date = day.Date,
                            SessionId = task.SessionId,
                            TaskKey = task.TaskKey,
                            TaskTitle = task.Title,
                            Role = role,
                            Locked = asset.Locked,
                        });
                    }
                }

                Collect(task.Primary, "primary");
                Collect(task.AfterAttempt, "after_attempt");
                Collect(task.Fallback, "fallback");
            }
            prep.Days.Add(prepDay);
        }

        foreach (var entry in entries.Values)
        {
            entry.Locked = entry.UsedBy.Any(u => u.Locked) || entry.Locked;
            if (entry.Locked)
            {
                entry.OpenUrl = null;
                entry.FolderUrl = null;
                entry.LocalPath = null;
            }
            entry.Ready = entry.OpenUrl is not null;
            entry.Alternatives = BuildAlternatives(entry, assetsByKey, fallbackKeysByTask, lockedByAsset);
        }

        prep.Entries = entries.Values
            .OrderBy(e => e.UsedBy.Min(u => u.Date))
            .ThenBy(e => e.SubjectId, StringComparer.Ordinal)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        prep.ReadyEntries = prep.Entries.Count(e => e.Ready);
        prep.UnboundEntries = prep.Entries.Count(e => !e.Ready && !e.Locked);
        prep.LockedEntries = prep.Entries.Count(e => e.Locked);
        return prep;
    }

    private static List<StudyPrepAlternativeDto> BuildAlternatives(StudyPrepEntryDto entry,
        Dictionary<string, StudyAssetDto> assetsByKey,
        Dictionary<string, List<string>> fallbackKeysByTask,
        Dictionary<string, bool> lockedByAsset)
    {
        var keys = new List<string>();
        foreach (var usage in entry.UsedBy)
            foreach (var fallbackKey in fallbackKeysByTask.GetValueOrDefault(usage.TaskKey) ?? [])
                if (fallbackKey != entry.Key && !keys.Contains(fallbackKey, StringComparer.Ordinal))
                    keys.Add(fallbackKey);
        foreach (var asset in assetsByKey.Values
                     .Where(a => a.SubjectId == entry.SubjectId && a.Key != entry.Key)
                     .Where(a => a.Url is not null || a.FolderUrl is not null))
        {
            if (!keys.Contains(asset.Key, StringComparer.Ordinal)) keys.Add(asset.Key);
        }

        return keys.Take(4).Select(key =>
        {
            var asset = assetsByKey.GetValueOrDefault(key);
            if (asset is null) return null;
            var locked = lockedByAsset.GetValueOrDefault(key);
            return new StudyPrepAlternativeDto
            {
                Key = asset.Key,
                DisplayName = asset.DisplayName,
                MediaKind = asset.MediaKind,
                BindingState = asset.BindingState,
                LinkKind = asset.LinkKind,
                OpenUrl = locked ? null : asset.Url ?? asset.FolderUrl,
                FileNameToFind = asset.FileNameToFind,
                RootDisplayName = asset.RootDisplayName,
                InheritsRootFolder = asset.LinkKind == "root_folder",
                Locked = locked,
            };
        }).Where(a => a is not null).Select(a => a!).ToList();
    }
}
