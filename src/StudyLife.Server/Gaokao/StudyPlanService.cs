// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

public interface IStudyPlanService
{
    /// <summary>The active plan as the client renders it, or null before the first import.</summary>
    Task<StudyPlanOverviewDto?> GetOverviewAsync(int userId);

    /// <summary>Non-mutating preview: validation issues, counts and a "what changes" diff.</summary>
    Task<PlanImportPreviewDto> PreviewImportAsync(int userId);

    /// <summary>
    /// Applies the embedded seed inside one transaction. Returns Status "applied", "noop"
    /// (same seed version already imported), "conflict" (a different version exists and
    /// AllowReplace is false) or "rejected" (validation failed; nothing written).
    /// </summary>
    Task<PlanImportResultDto> ApplyImportAsync(int userId, PlanImportApplyRequestDto request);

    Task<ServiceResult<MasteryRecordDto>> UpdateMasteryAsync(int userId, UpdateMasteryRequestDto request);

    Task<ServiceResult<ExamResultDto>> AddExamResultAsync(int userId, CreateExamResultRequestDto request);

    Task<ServiceResult> SaveLessonProgressAsync(int userId, UpdateLessonProgressRequestDto request);
}

/// <summary>
/// Import and read side of the Gaokao 2027 plan. Everything a write touches is either a Plan*
/// row owned by this user or an existing StudyAtrium row whose *history* is preserved: course
/// goals keep CompletedAt/Grade/CompletedTopics, settings keep CompletedCourseIds, and the
/// mastery/exam/lesson tables are never reset by a re-import.
/// </summary>
public sealed class StudyPlanService(StudyLifeDb db) : IStudyPlanService
{
    public const string ProgramName = "2027 高考自主备考";
    public const string ArchiveNoteTitle = "2027 高考自主备考｜交接总纲 V1.0";
    public const string GeneratedTemplatePrefix = "备考·";
    private const string ReferenceExamSource = "reference_2026_09";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Dictionary<string, string> SubjectColors = new()
    {
        ["chinese"] = "#C0392B", ["math"] = "#4E79DE", ["english"] = "#D97706",
        ["physics"] = "#7C5CBF", ["chemistry"] = "#2FA37C", ["biology"] = "#3F9E4D",
    };

    private static readonly Dictionary<string, string> SubjectIcons = new()
    {
        ["chinese"] = "文", ["math"] = "∑", ["english"] = "A",
        ["physics"] = "⚛", ["chemistry"] = "⚗", ["biology"] = "🧬",
    };

    // ── Read ────────────────────────────────────────────────────────────────

    public async Task<StudyPlanOverviewDto?> GetOverviewAsync(int userId)
    {
        var profile = await db.PlanProfiles.AsNoTracking()
            .Where(p => p.AuthUserId == userId && p.Status == "active")
            .OrderByDescending(p => p.Id)
            .FirstOrDefaultAsync();
        if (profile is null) return null;

        var program = await db.StudyPrograms.AsNoTracking().FirstOrDefaultAsync(p => p.Id == profile.StudyProgramId);
        var courses = program is null
            ? []
            : await db.CustomCourses.AsNoTracking().Where(c => c.StudyProgramId == program.Id).ToListAsync();
        var courseById = courses.ToDictionary(c => StudyProgramCatalog.CustomCourseIdOffset + c.Id);

        var phases = await db.PlanPhases.AsNoTracking()
            .Where(p => p.PlanProfileId == profile.Id).OrderBy(p => p.Order).ToListAsync();
        var weeks = await db.PlanWeeks.AsNoTracking()
            .Where(w => w.PlanProfileId == profile.Id).OrderBy(w => w.Order).ToListAsync();
        var weekIds = weeks.Select(w => w.Id).ToList();
        var goals = await db.PlanGoals.AsNoTracking()
            .Where(g => weekIds.Contains(g.PlanWeekId)).ToListAsync();
        var subjects = await db.PlanSubjects.AsNoTracking()
            .Where(s => s.PlanProfileId == profile.Id).OrderBy(s => s.Id).ToListAsync();
        var curriculum = await db.PlanCurriculumItems.AsNoTracking()
            .Where(c => c.PlanProfileId == profile.Id).OrderBy(c => c.Id).ToListAsync();
        var timetables = await db.PlanTimetables.AsNoTracking()
            .Where(t => t.PlanProfileId == profile.Id).OrderBy(t => t.Id).ToListAsync();
        var timetableIds = timetables.Select(t => t.Id).ToList();
        var slots = await db.PlanTimetableSlots.AsNoTracking()
            .Where(s => timetableIds.Contains(s.PlanTimetableId)).OrderBy(s => s.Order).ToListAsync();

        var mastery = await db.MasteryRecords.AsNoTracking()
            .Where(m => m.AuthUserId == userId).OrderByDescending(m => m.AssessedAt).ToListAsync();
        var exams = await db.ExamResults.AsNoTracking()
            .Where(e => e.AuthUserId == userId).OrderByDescending(e => e.ExamDate).ThenBy(e => e.Id).ToListAsync();
        var import = await db.PlanImports.AsNoTracking()
            .Where(i => i.AuthUserId == userId && i.PlanProfileId == profile.Id && i.Status == "applied")
            .OrderByDescending(i => i.Id).FirstOrDefaultAsync();

        var today = DateTime.Today;
        var rules = ParseRules(profile.RulesJson);
        // The effective plan (V5) owns the numbers that are in force: 1440 min/week, the V5 teacher
        // per subject and the December rolling table. The V4 values stay as *Legacy fields so
        // nothing is lost - they are history, not the current plan.
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId);
        var subjectPolicyByCourse = subjects
            .Select(s => (s.CourseId, Subject: policy.Subject(policy.SubjectIdForCourseName(s.Name) ?? "")))
            .Where(x => x.Subject is not null)
            .ToDictionary(x => x.CourseId, x => x.Subject!);
        var historicalTimetables = timetables.Select(t => new PlanTimetableDto
        {
            Id = t.Id,
            Name = t.Name,
            IsoWeekdays = t.IsoWeekdays,
            StandardMinutes = t.StandardMinutes,
            Note = t.Note,
            Slots = slots.Where(s => s.PlanTimetableId == t.Id).OrderBy(s => s.Order).Select(s => new PlanTimetableSlotDto
            {
                Period = s.Period,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                Minutes = s.Minutes,
                Label = s.Label,
                CourseId = s.CourseId,
                TaskType = s.TaskType,
                Optional = s.Optional,
                CountsTowardStandardLoad = s.CountsTowardStandardLoad,
            }).ToList(),
        }).ToList();
        var dto = new StudyPlanOverviewDto
        {
            ProgramId = profile.StudyProgramId,
            PlanProfileId = profile.Id,
            Name = profile.Name,
            Timezone = profile.Timezone,
            PlannedStart = profile.PlannedStart,
            ExamFirstDay = profile.ExamFirstDay,
            ExamDateStatus = profile.ExamDateStatus,
            TargetScore = profile.TargetScore,
            TargetKind = profile.TargetKind,
            ReferenceTotalScore = profile.ReferenceTotalScore,
            HistoricalRecoveryLow = profile.HistoricalRecoveryLow,
            HistoricalRecoveryHigh = profile.HistoricalRecoveryHigh,
            StandardWeeklyMinutes = policy.WeeklyMinutes,
            StandardWeeklyMinutesLegacy = profile.StandardWeeklyMinutes,
            LowLoadWeeklyMinutes = policy.ModeMinutes("reduced") * 7,
            SundayRest = false,
            EffectivePlanVersion = policy.Version,
            EffectivePlanSource = policy.Source,
            RollingHorizonEnd = policy.RollingHorizonEnd is { } horizon
                ? horizon.ToDateTime(TimeOnly.MinValue)
                : null,
            RollingTargets = policy.RollingTargets.Select(w => new PlanRollingTargetDto
            {
                Start = w.Start.ToDateTime(TimeOnly.MinValue),
                End = w.End.ToDateTime(TimeOnly.MinValue),
                Topics = new Dictionary<string, string>(w.Topics, StringComparer.Ordinal),
                Status = "provisional_rolling_targets",
                IsCurrent = today >= w.Start.ToDateTime(TimeOnly.MinValue) && today <= w.End.ToDateTime(TimeOnly.MinValue),
            }).ToList(),
            SourceVersion = profile.SourceVersion,
            SeedHash = profile.SeedHash,
            ImportedAt = import?.AppliedAt ?? profile.CreatedAt,
            ScheduleIsTemplateOnly = !profile.AvailabilityConfirmed,
            AvailabilityNote = profile.AvailabilityNote,
            MonthlyCheckpoints = DeserializeDictionary(profile.MonthlyCheckpointsJson)
                .Select(kv => new PlanMonthlyCheckpointDto { Date = DateTime.Parse(kv.Key, CultureInfo.InvariantCulture), TargetScore = kv.Value })
                .OrderBy(c => c.Date).ToList(),
            Rules = policy.PolicyRules().ToList(),
            LegacyRules = rules.Rules,
            LowDayFallback = rules.LowDayFallback,
            MasteryScale = JsonSerializer.Deserialize<List<PlanMasteryScaleDto>>(profile.MasteryScaleJson, Json) ?? [],
            PendingVerification = JsonSerializer.Deserialize<List<string>>(profile.PendingVerificationJson, Json) ?? [],
            Phases = phases.Select(p => new PlanPhaseDto
            {
                Order = p.Order,
                Name = p.Name,
                StartDate = p.StartDate,
                EndDate = p.EndDate,
                Goal = p.Goal,
                Status = p.Status,
                IsCurrent = today >= p.StartDate.Date && today <= p.EndDate.Date,
            }).ToList(),
            Weeks = weeks.Select(w => new PlanWeekDto
            {
                Id = w.Id,
                Code = w.Code,
                Label = string.IsNullOrWhiteSpace(w.SourceLabel) ? w.Code : w.SourceLabel,
                StartDate = w.StartDate,
                EndDate = w.EndDate,
                Order = w.Order,
                IsBuffer = w.IsBuffer,
                IsCurrent = today >= w.StartDate.Date && today <= w.EndDate.Date,
                Goals = goals.Where(g => g.PlanWeekId == w.Id).OrderBy(g => g.CourseId).Select(g => new PlanGoalDto
                {
                    Id = g.Id,
                    CourseId = g.CourseId,
                    CourseName = g.CourseName,
                    TopicScope = g.TopicScope,
                    Status = g.Status,
                    Mastery = g.Mastery,
                    Task = g.Task,
                    Acceptance = g.Acceptance,
                }).ToList(),
            }).ToList(),
            Subjects = subjects.Select(s => new PlanSubjectDto
            {
                CourseId = s.CourseId,
                Name = s.Name,
                Code = courseById.GetValueOrDefault(s.CourseId)?.Code ?? "",
                Color = courseById.GetValueOrDefault(s.CourseId)?.Color ?? "#6C5CE7",
                Icon = courseById.GetValueOrDefault(s.CourseId)?.Icon ?? "📚",
                Topics = SplitCsv(courseById.GetValueOrDefault(s.CourseId)?.Topics),
                TeacherMain = subjectPolicyByCourse.GetValueOrDefault(s.CourseId)?.Teacher is { Length: > 0 } v5Teacher
                    ? v5Teacher
                    : s.TeacherMain,
                TeacherSupplementary = string.Join("、", subjectPolicyByCourse.GetValueOrDefault(s.CourseId)?.Auxiliary ?? [])
                                       is { Length: > 0 } auxiliary
                    ? auxiliary
                    : s.TeacherSupplementary,
                Strategy = s.Strategy,
                TeacherStatus = subjectPolicyByCourse.GetValueOrDefault(s.CourseId) is { } v5Subject
                    ? policy.TeacherStatusFor(v5Subject.Id)
                    : s.TeacherStatus,
                CatalogStatus = s.CatalogStatus,
                WeeklyStandardMinutes = subjectPolicyByCourse.GetValueOrDefault(s.CourseId)?.WeeklyMinutes is > 0 and var v5Minutes
                    ? v5Minutes
                    : s.WeeklyStandardMinutes,
                WeeklyLowLoadMinutes = subjectPolicyByCourse.GetValueOrDefault(s.CourseId)?.WeeklyMinutes is > 0 and var lowMinutes
                    ? lowMinutes
                    : s.WeeklyLowLoadMinutes,
                ReferenceScore = s.ReferenceScore,
                TargetJanuary = s.TargetJanuary,
                TargetFebruary = s.TargetFebruary,
                TargetApril = s.TargetApril,
                TargetGaokao = s.TargetGaokao,
                FirstRound = s.FirstRound,
                SecondRound = s.SecondRound,
                Assessment = s.Assessment,
                TeacherMainLegacy = s.TeacherMain,
                WeeklyStandardMinutesLegacy = s.WeeklyStandardMinutes,
                LaunchWeeklyMinutes = subjectPolicyByCourse.GetValueOrDefault(s.CourseId)?.WeeklyMinutes ?? 0,
                EffectiveSource = subjectPolicyByCourse.ContainsKey(s.CourseId)
                    ? $"V5 计划 {policy.Version}（教师仍为暂定配置）"
                    : $"V4 导入（V5 文档没有该学科）",
            }).ToList(),
            Curriculum = curriculum.Select(c => new PlanCurriculumItemDto
            {
                ExternalId = c.ExternalId,
                FolderNumber = c.FolderNumber,
                Name = c.Name,
                Usage = c.Usage,
                TargetWeek = c.TargetWeek,
                Status = c.Status,
                VerifiedTotalDurationMinutes = c.VerifiedTotalDurationMinutes,
            }).ToList(),
            // The V5 template is the timetable in force; the V4 school-style tables are history.
            Timetables = BuildEffectiveTimetables(policy),
            HistoricalTimetables = historicalTimetables,
            Mastery = mastery.Select(m => new MasteryRecordDto
            {
                Id = m.Id,
                CourseId = m.CourseId,
                CourseName = m.CourseName,
                Topic = m.Topic,
                Level = m.Level,
                Evidence = m.Evidence,
                CorrectCount = m.CorrectCount,
                TotalCount = m.TotalCount,
                AssessedAt = m.AssessedAt,
                Source = m.Source,
            }).ToList(),
            ExamResults = exams.Select(ToDto).ToList(),
        };

        if (import is not null)
            dto.Import = new PlanImportInfoDto
            {
                Id = import.Id,
                Status = import.Status,
                SeedHash = import.SeedHash,
                SeedSchemaVersion = import.SeedSchemaVersion,
                SourceVersion = import.SourceVersion,
                CreatedAt = import.CreatedAt,
                AppliedAt = import.AppliedAt,
            };

        return dto;
    }

    // ── Preview ─────────────────────────────────────────────────────────────

    public async Task<PlanImportPreviewDto> PreviewImportAsync(int userId)
    {
        var seed = GaokaoSeedStore.LoadSeed();
        var hash = GaokaoSeedStore.SeedHash();
        var issues = GaokaoSeedValidator.Validate(seed);
        var applied = await db.PlanImports.AsNoTracking()
            .FirstOrDefaultAsync(i => i.AuthUserId == userId && i.SeedHash == hash && i.Status == "applied");
        var active = await db.PlanProfiles.AsNoTracking()
            .FirstOrDefaultAsync(p => p.AuthUserId == userId && p.Status == "active");

        var preview = new PlanImportPreviewDto
        {
            SeedHash = hash,
            SeedSchemaVersion = seed.SchemaVersion,
            SourceVersion = seed.Source.Version,
            Summary = GaokaoSeedValidator.BuildSummary(seed),
            Issues = issues,
            AlreadyApplied = applied is not null,
            AlreadyAppliedAt = applied?.AppliedAt,
            CanApply = !GaokaoSeedValidator.HasErrors(issues) && applied is null,
            IsUpdate = applied is null && active is not null,
        };

        if (applied is not null)
            preview.Diff.Add($"此版本已于 {applied.AppliedAt?.ToString("yyyy-MM-dd HH:mm") ?? applied.CreatedAt.ToString("yyyy-MM-dd HH:mm")} 导入；再次导入不会重复生成任务。");
        else if (active is not null)
            preview.Diff.Add($"将替换当前计划版本（{active.SourceVersion} → {seed.Source.Version}），旧的计划版本保留为历史。");
        else
            preview.Diff.Add("将首次创建六科、五个阶段、13 个教学周、78 条章节目标、数学目录与两组固定课表模板。");

        preview.Diff.Add("实际进度、掌握度、考试成绩、已确认完成的学习任务与笔记不会被导入覆盖。");
        preview.Diff.Add("不会自动创建任何日历任务；导入后固定课表仅作为计划模板，需你确认实际可用时间后再排课。");
        if (seed.Program.ConfirmedActualAvailability is null)
            preview.Diff.Add("实际在校时间、设备使用与睡眠尚未核实（种子中为空），因此不会假设每天都能学习。");
        if (GaokaoSeedValidator.HasErrors(issues))
            preview.Diff.Add($"存在 {issues.Count(i => i.Severity == "error")} 个校验错误，导入已被阻止。");

        return preview;
    }

    // ── Apply ───────────────────────────────────────────────────────────────

    public async Task<PlanImportResultDto> ApplyImportAsync(int userId, PlanImportApplyRequestDto request)
    {
        var seed = GaokaoSeedStore.LoadSeed();
        var hash = GaokaoSeedStore.SeedHash();
        var issues = GaokaoSeedValidator.Validate(seed);
        var summary = GaokaoSeedValidator.BuildSummary(seed);
        var result = new PlanImportResultDto
        {
            SeedHash = hash,
            Summary = summary,
            Issues = issues,
        };

        if (!string.Equals(request.SeedHash, hash, StringComparison.Ordinal))
        {
            result.Status = "stale";
            result.Issues.Add(new PlanImportIssueDto
            {
                Severity = "error",
                Code = "seed_hash",
                Message = "种子版本已变化，请重新预览后再导入。",
            });
            return result;
        }

        if (GaokaoSeedValidator.HasErrors(issues))
        {
            result.Status = "rejected";
            return result;
        }

        var applied = await db.PlanImports.AsNoTracking()
            .FirstOrDefaultAsync(i => i.AuthUserId == userId && i.SeedHash == hash && i.Status == "applied");
        if (applied is not null)
        {
            result.Status = "noop";
            result.NoOp = true;
            result.PlanProfileId = applied.PlanProfileId ?? 0;
            result.StudyProgramId = applied.PlanProfileId is int profileId
                ? await db.PlanProfiles.AsNoTracking().Where(p => p.Id == profileId).Select(p => p.StudyProgramId).FirstOrDefaultAsync()
                : 0;
            return result;
        }

        var active = await db.PlanProfiles
            .Where(p => p.AuthUserId == userId && p.Status == "active")
            .OrderByDescending(p => p.Id)
            .FirstOrDefaultAsync();
        if (active is not null && !request.AllowReplace && active.SeedHash != hash)
        {
            result.Status = "conflict";
            result.PlanProfileId = active.Id;
            result.StudyProgramId = active.StudyProgramId;
            result.Issues.Add(new PlanImportIssueDto
            {
                Severity = "warning",
                Code = "replace_confirmation_required",
                Message = $"已有计划版本 {active.SourceVersion}，替换需要确认。",
            });
            return result;
        }

        var now = DateTime.Now;
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var settings = await db.Settings.FirstOrDefaultAsync();
            if (settings is null)
            {
                // A freshly registered account has no settings row yet (the app creates it lazily
                // on the first settings save); the import must not fail just because it runs first.
                settings = new UserSettingsEntity { AuthUserId = userId };
                db.Settings.Add(settings);
            }

            var program = await db.StudyPrograms
                .FirstOrDefaultAsync(p => p.AuthUserId == userId && p.Name == ProgramName);
            if (program is null)
            {
                program = new StudyProgramEntity { AuthUserId = userId, Name = ProgramName, CreatedAt = now };
                db.StudyPrograms.Add(program);
                await db.SaveChangesAsync();
            }

            var existingCourses = await db.CustomCourses
                .Where(c => c.StudyProgramId == program.Id).ToListAsync();
            var coursesBySubject = new Dictionary<string, CustomCourseEntity>();
            var topicsBySubject = CollectTopics(seed);
            foreach (var subject in seed.Subjects)
            {
                var code = "GAOKAO-" + subject.Id.ToUpperInvariant();
                var course = existingCourses.FirstOrDefault(c => c.Code == code)
                             ?? existingCourses.FirstOrDefault(c => c.Name == subject.Name);
                if (course is null)
                {
                    course = new CustomCourseEntity { AuthUserId = userId, StudyProgramId = program.Id, Code = code };
                    db.CustomCourses.Add(course);
                }
                course.Semester = 1;
                course.Name = subject.Name;
                course.Code = code;
                course.Color = SubjectColors.GetValueOrDefault(subject.Id, "#6C5CE7");
                course.Icon = SubjectIcons.GetValueOrDefault(subject.Id, "📚");
                // 0 ECTS on purpose: this is a high-school plan, not a degree; the original
                // StudyAtrium UI must not present it as university credits.
                course.Ects = 0;
                course.Topics = string.Join(",", topicsBySubject[subject.Id]);
                coursesBySubject[subject.Id] = course;
            }
            await db.SaveChangesAsync();

            int EffectiveId(string subjectId) => StudyProgramCatalog.CustomCourseIdOffset + coursesBySubject[subjectId].Id;

            // New active profile; the previous one stays as history.
            if (active is not null)
            {
                active.Status = "archived";
                active.UpdatedAt = now;
            }

            var profile = new PlanProfileEntity
            {
                AuthUserId = userId,
                StudyProgramId = program.Id,
                Name = ProgramName,
                Timezone = seed.Program.Timezone,
                PlannedStart = ParseDate(seed.Program.PlannedStart),
                ExamFirstDay = ParseDateOrNull(seed.Program.ProvisionalExamFirstDay),
                ExamDateStatus = seed.Program.ExamDateStatus,
                TargetScore = seed.Program.TargetScore,
                TargetKind = seed.Program.TargetKind,
                ReferenceTotalScore = seed.Program.ReferenceTotalScore2026_09,
                HistoricalRecoveryLow = seed.Program.HistoricalRecoveryTargetRange.ElementAtOrDefault(0),
                HistoricalRecoveryHigh = seed.Program.HistoricalRecoveryTargetRange.ElementAtOrDefault(1),
                StandardWeeklyMinutes = seed.Schedule.StandardWeeklyMinutes,
                LowLoadWeeklyMinutes = seed.Schedule.LowLoadWeeklyMinutes,
                SundayRest = seed.Schedule.SundayRest,
                AvailabilityConfirmed = seed.Program.ConfirmedActualAvailability is not null,
                AvailabilityNote = "实际在校时间、设备许可、住校与睡眠尚未核实；固定课表仅作为计划模板，不自动占用日历。",
                MonthlyCheckpointsJson = JsonSerializer.Serialize(
                    seed.Program.MonthlyIdealTotalCheckpoints.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value), Json),
                RulesJson = BuildRulesJson(seed, coursesBySubject),
                MasteryScaleJson = JsonSerializer.Serialize(seed.MasteryScale.Select(m => new PlanMasteryScaleDto
                {
                    Level = m.Level,
                    Label = m.Label,
                    Definition = m.Definition,
                }).ToList(), Json),
                PendingVerificationJson = JsonSerializer.Serialize(seed.PendingVerification, Json),
                SourceVersion = seed.Source.Version,
                SeedHash = hash,
                SeedSchemaVersion = seed.SchemaVersion,
                Status = "active",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.PlanProfiles.Add(profile);
            await db.SaveChangesAsync();

            var courseBySubject = new Dictionary<string, int>();
            foreach (var (subjectId, course) in coursesBySubject)
                courseBySubject[subjectId] = EffectiveId(subjectId);

            // Phases.
            var phaseOrder = 0;
            foreach (var phase in seed.Phases)
            {
                db.PlanPhases.Add(new PlanPhaseEntity
                {
                    AuthUserId = userId,
                    PlanProfileId = profile.Id,
                    Order = ++phaseOrder,
                    Name = phase.Name,
                    StartDate = ParseDate(phase.Start),
                    EndDate = ParseDate(phase.End),
                    Goal = phase.Goal,
                    Status = "planned",
                });
            }

            // Weeks and their six subject goals (the startup tasks fill W01's Task/Acceptance).
            var weekEntities = new List<(GaokaoSeedWeek Seed, PlanWeekEntity Entity)>();
            var weekOrder = 0;
            foreach (var week in seed.FirstRoundWeeks)
            {
                var entity = new PlanWeekEntity
                {
                    AuthUserId = userId,
                    PlanProfileId = profile.Id,
                    Code = week.Id,
                    SourceLabel = week.SourceLabel,
                    StartDate = ParseDate(week.Start),
                    EndDate = ParseDate(week.End),
                    Order = ++weekOrder,
                    IsBuffer = string.Equals(week.Id, "BUFFER", StringComparison.OrdinalIgnoreCase),
                };
                db.PlanWeeks.Add(entity);
                weekEntities.Add((week, entity));
            }
            await db.SaveChangesAsync();

            var startupTasks = seed.StartupWeek.SubjectTasks.ToDictionary(t => t.SubjectId);
            foreach (var (weekSeed, weekEntity) in weekEntities)
            {
                foreach (var goal in weekSeed.Goals)
                {
                    var courseId = courseBySubject.GetValueOrDefault(goal.SubjectId);
                    if (courseId == 0) continue;
                    startupTasks.TryGetValue(goal.SubjectId, out var startup);
                    db.PlanGoals.Add(new PlanGoalEntity
                    {
                        AuthUserId = userId,
                        PlanWeekId = weekEntity.Id,
                        CourseId = courseId,
                        CourseName = seed.Subjects.First(s => s.Id == goal.SubjectId).Name,
                        TopicScope = goal.TopicScope,
                        Status = "planned",
                        Mastery = "unassessed",
                        VerifiedLessonIds = "",
                        Task = string.Equals(weekSeed.Id, seed.StartupWeek.WeekId, StringComparison.Ordinal) ? startup?.Task : null,
                        Acceptance = string.Equals(weekSeed.Id, seed.StartupWeek.WeekId, StringComparison.Ordinal) ? startup?.Assessment : null,
                    });
                }
            }

            // Subject configuration.
            foreach (var subject in seed.Subjects)
            {
                db.PlanSubjects.Add(new PlanSubjectEntity
                {
                    AuthUserId = userId,
                    PlanProfileId = profile.Id,
                    CourseId = courseBySubject[subject.Id],
                    Name = subject.Name,
                    TeacherMain = subject.TeacherSelection.Main,
                    TeacherSupplementary = subject.TeacherSelection.SupplementaryOrSpecialized,
                    Strategy = subject.TeacherSelection.Strategy,
                    TeacherStatus = subject.TeacherSelection.Status,
                    CatalogStatus = subject.TeacherSelection.CatalogStatus,
                    WeeklyStandardMinutes = subject.WeeklyMinutes.Standard,
                    WeeklyLowLoadMinutes = subject.WeeklyMinutes.LowLoad,
                    ReferenceScore = subject.HistoricalReferenceScore2026_09,
                    TargetJanuary = subject.ScoreTargets.GetValueOrDefault("2027-01-31"),
                    TargetFebruary = subject.ScoreTargets.GetValueOrDefault("2027-02-28"),
                    TargetApril = subject.ScoreTargets.GetValueOrDefault("2027-04-30"),
                    TargetGaokao = subject.ScoreTargets.GetValueOrDefault("gaokao_stretch"),
                    FirstRound = subject.Training.FirstRound,
                    SecondRound = subject.Training.SecondRound,
                    Assessment = subject.Training.Assessment,
                });
            }

            // Math catalogue (the only subject whose real folder list exists so far).
            foreach (var folder in seed.MathResources.CourseFolders)
            {
                db.PlanCurriculumItems.Add(new PlanCurriculumItemEntity
                {
                    AuthUserId = userId,
                    PlanProfileId = profile.Id,
                    CourseId = courseBySubject["math"],
                    ExternalId = $"MATH-{folder.FolderNumber}",
                    FolderNumber = folder.FolderNumber,
                    Name = folder.FolderName,
                    Usage = folder.Usage,
                    TargetWeek = folder.TargetWeek,
                    Status = "planned",
                    VerifiedTotalDurationMinutes = folder.VerifiedTotalDurationMinutes,
                });
            }

            // The two fixed timetable groups.
            // A previous import's calendar templates are regenerated; user-made ones stay.
            await db.SessionTemplates
                .Where(t => t.AuthUserId == userId && t.Name.StartsWith(GeneratedTemplatePrefix))
                .ExecuteDeleteAsync();
            var templates = 0;
            foreach (var timetable in seed.Schedule.Templates)
            {
                var name = timetable.IsoWeekdays.Length == 0
                    ? "固定课表"
                    : string.Join("、", timetable.IsoWeekdays.Select(WeekdayName)) + "课表";
                var entity = new PlanTimetableEntity
                {
                    AuthUserId = userId,
                    PlanProfileId = profile.Id,
                    Name = name,
                    IsoWeekdays = string.Join(",", timetable.IsoWeekdays),
                    StandardMinutes = timetable.Slots.Where(s => s.CountsTowardStandardLoad).Sum(s => s.Minutes),
                    Note = seed.Schedule.FridaySaturdayReview,
                };
                db.PlanTimetables.Add(entity);
                await db.SaveChangesAsync();

                var slotOrder = 0;
                foreach (var slot in timetable.Slots)
                {
                    db.PlanTimetableSlots.Add(new PlanTimetableSlotEntity
                    {
                        AuthUserId = userId,
                        PlanTimetableId = entity.Id,
                        Order = ++slotOrder,
                        Period = slot.Period,
                        StartTime = ParseTime(slot.Start),
                        EndTime = ParseTime(slot.End),
                        Minutes = slot.Minutes,
                        Label = slot.Label,
                        CourseId = slot.SubjectId is null ? null : courseBySubject[slot.SubjectId],
                        TaskType = slot.TaskType,
                        Optional = slot.Optional,
                        CountsTowardStandardLoad = slot.CountsTowardStandardLoad,
                    });
                }

                // Reusable calendar templates, one per study slot and weekday of the group.
                foreach (var isoDay in timetable.IsoWeekdays)
                {
                    foreach (var slot in timetable.Slots.Where(s => s.SubjectId is not null && s.CountsTowardStandardLoad))
                    {
                        templates++;
                        db.SessionTemplates.Add(new SessionTemplateEntity
                        {
                            AuthUserId = userId,
                            Name = $"{GeneratedTemplatePrefix}{WeekdayName(isoDay)} {slot.Start} {slot.Label}",
                            CourseId = courseBySubject[slot.SubjectId!],
                            CourseName = seed.Subjects.First(s => s.Id == slot.SubjectId).Name,
                            CourseColor = SubjectColors.GetValueOrDefault(slot.SubjectId!, "#6C5CE7"),
                            DurationMinutes = slot.Minutes,
                            Topic = slot.Label,
                            DefaultWeekday = isoDay == 7 ? 0 : isoDay,
                            DefaultStartTime = ParseTime(slot.Start),
                            CreatedAt = now,
                        });
                    }
                }
            }

            // Course goals: one per subject, keeping every actual completion field untouched.
            var existingGoals = await db.CourseGoals.ToListAsync();
            foreach (var subject in seed.Subjects)
            {
                var courseId = courseBySubject[subject.Id];
                var goal = existingGoals.FirstOrDefault(g => g.CourseId == courseId);
                if (goal is null)
                {
                    db.CourseGoals.Add(new CourseGoalEntity
                    {
                        AuthUserId = userId,
                        CourseId = courseId,
                        CourseName = subject.Name,
                        TargetDate = ParseDateOrNull(seed.Program.ProvisionalExamFirstDay),
                        Tag = "2027高考",
                        CompletedTopics = "",
                    });
                }
                else if (goal.TargetDate is null)
                {
                    goal.TargetDate = ParseDateOrNull(seed.Program.ProvisionalExamFirstDay);
                    if (string.IsNullOrWhiteSpace(goal.Tag)) goal.Tag = "2027高考";
                }
            }

            // The single known reference score: 2026-09, raw score only (scaled type unknown).
            var referenceDate = new DateTime(2026, 9, 1);
            var existingReference = await db.ExamResults
                .Where(e => e.Source == ReferenceExamSource).Select(e => e.CourseId).ToListAsync();
            foreach (var subject in seed.Subjects)
            {
                var courseId = courseBySubject[subject.Id];
                if (existingReference.Contains(courseId)) continue;
                db.ExamResults.Add(new ExamResultEntity
                {
                    AuthUserId = userId,
                    CourseId = courseId,
                    CourseName = subject.Name,
                    Name = "2026年9月参考成绩",
                    ExamDate = referenceDate,
                    RawScore = subject.HistoricalReferenceScore2026_09,
                    Note = "2026 年 9 月的参考成绩，不是最新成绩；原始分/赋分类型未确认。",
                    Source = ReferenceExamSource,
                    CreatedAt = now,
                });
            }
            if (!existingReference.Contains(null))
            {
                db.ExamResults.Add(new ExamResultEntity
                {
                    AuthUserId = userId,
                    CourseId = null,
                    CourseName = "总分",
                    Name = "2026年9月参考总分",
                    ExamDate = referenceDate,
                    RawScore = seed.Program.ReferenceTotalScore2026_09,
                    Note = "仅为 2026 年 9 月参考总分，不是当前成绩。",
                    Source = ReferenceExamSource,
                    CreatedAt = now,
                });
            }

            // Long-term archive: the original handoff markdown as a normal, searchable note.
            var markdown = GaokaoSeedStore.LoadHandoffMarkdown();
            var archive = await db.Notes.FirstOrDefaultAsync(n => n.Title == ArchiveNoteTitle && n.IsMarkdown);
            if (archive is null)
            {
                db.Notes.Add(new NoteEntity
                {
                    AuthUserId = userId,
                    Title = ArchiveNoteTitle,
                    Content = markdown,
                    IsMarkdown = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            else
            {
                archive.Content = markdown;
                archive.UpdatedAt = now;
            }

            // Settings: make the imported programme the active one. Actual completion stays.
            settings.ActiveStudyProgramId = program.Id;
            settings.SelectedCourseIds = string.Join(",", seed.Subjects.Select(s => courseBySubject[s.Id]));
            settings.WeeklyGoalMinHours = seed.Schedule.LowLoadWeeklyMinutes / 60;
            settings.WeeklyGoalMaxHours = seed.Schedule.StandardWeeklyMinutes / 60;

            db.PlanImports.Add(new PlanImportEntity
            {
                AuthUserId = userId,
                PlanProfileId = profile.Id,
                SeedSchema = seed.Schema,
                SeedSchemaVersion = seed.SchemaVersion,
                SeedHash = hash,
                SourceVersion = seed.Source.Version,
                Status = "applied",
                SummaryJson = JsonSerializer.Serialize(summary, Json),
                CreatedAt = now,
                AppliedAt = now,
            });

            await db.SaveChangesAsync();
            await transaction.CommitAsync();

            result.Status = "applied";
            result.PlanProfileId = profile.Id;
            result.StudyProgramId = program.Id;
            summary.SessionTemplates = templates;
            result.Summary = summary;
            return result;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    // ── Progress records ───────────────────────────────────────────────────

    public async Task<ServiceResult<MasteryRecordDto>> UpdateMasteryAsync(int userId, UpdateMasteryRequestDto request)
    {
        var topic = (request.Topic ?? "").Trim();
        if (topic.Length == 0) return ServiceResult<MasteryRecordDto>.Invalid("知识点不能为空。");
        var level = NormalizeLevel(request.Level);
        if (level is null) return ServiceResult<MasteryRecordDto>.Invalid("掌握度必须是 unassessed、L0、L1、L2、L3 或 L4。");
        if (request.CourseId <= 0) return ServiceResult<MasteryRecordDto>.Invalid("学科无效。");
        if (request.CorrectCount is < 0 || request.TotalCount is < 0)
            return ServiceResult<MasteryRecordDto>.Invalid("正确数/总数不能为负数。");
        if (request.CorrectCount is int correct && request.TotalCount is int total && correct > total)
            return ServiceResult<MasteryRecordDto>.Invalid("正确数不能大于总数。");
        if ((level is "L2" or "L3" or "L4") && request.TotalCount is null)
            return ServiceResult<MasteryRecordDto>.Invalid("记录 L2 及以上掌握度需要提供独立检测的题数。");

        var name = await ResolveCourseNameAsync(userId, request.CourseId);
        var now = DateTime.Now;
        var record = await db.MasteryRecords
            .FirstOrDefaultAsync(m => m.AuthUserId == userId && m.CourseId == request.CourseId && m.Topic == topic);
        if (record is null)
        {
            record = new MasteryRecordEntity
            {
                AuthUserId = userId,
                CourseId = request.CourseId,
                CourseName = name,
                Topic = topic,
                CreatedAt = now,
            };
            db.MasteryRecords.Add(record);
        }
        record.Level = level;
        record.Evidence = (request.Evidence ?? "").Trim();
        record.CorrectCount = request.CorrectCount;
        record.TotalCount = request.TotalCount;
        record.AssessedAt = now;
        record.UpdatedAt = now;
        record.Source = "manual";
        await db.SaveChangesAsync();

        return ServiceResult<MasteryRecordDto>.Success(new MasteryRecordDto
        {
            Id = record.Id,
            CourseId = record.CourseId,
            CourseName = record.CourseName,
            Topic = record.Topic,
            Level = record.Level,
            Evidence = record.Evidence,
            CorrectCount = record.CorrectCount,
            TotalCount = record.TotalCount,
            AssessedAt = record.AssessedAt,
            Source = record.Source,
        });
    }

    public async Task<ServiceResult<ExamResultDto>> AddExamResultAsync(int userId, CreateExamResultRequestDto request)
    {
        var name = (request.Name ?? "").Trim();
        if (name.Length is 0 or > 200) return ServiceResult<ExamResultDto>.Invalid("考试名称不能为空且不超过 200 字。");
        if (request.ExamDate == default) return ServiceResult<ExamResultDto>.Invalid("考试日期无效。");
        if (request.RawScore is < 0 or > 750) return ServiceResult<ExamResultDto>.Invalid("原始分应在 0–750 之间。");
        if (request.ScaledScore is < 0 or > 750) return ServiceResult<ExamResultDto>.Invalid("赋分应在 0–750 之间。");
        if (request.Rank is < 0) return ServiceResult<ExamResultDto>.Invalid("排名不能为负数。");
        if (request.CourseId is int courseId && courseId <= 0) return ServiceResult<ExamResultDto>.Invalid("学科无效。");

        var courseName = request.CourseId is int id ? await ResolveCourseNameAsync(userId, id) : "总分";
        var entity = new ExamResultEntity
        {
            AuthUserId = userId,
            CourseId = request.CourseId,
            CourseName = courseName,
            Name = name,
            ExamDate = request.ExamDate.Date,
            RawScore = request.RawScore,
            ScaledScore = request.ScaledScore,
            Rank = request.Rank,
            PaperDifficulty = string.IsNullOrWhiteSpace(request.PaperDifficulty) ? null : request.PaperDifficulty.Trim(),
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            Source = "manual",
            CreatedAt = DateTime.Now,
        };
        db.ExamResults.Add(entity);
        await db.SaveChangesAsync();
        return ServiceResult<ExamResultDto>.Success(ToDto(entity));
    }

    public async Task<ServiceResult> SaveLessonProgressAsync(int userId, UpdateLessonProgressRequestDto request)
    {
        if (request.CourseId <= 0) return ServiceResult.Invalid("学科无效。");
        if (request.PositionSeconds < 0) return ServiceResult.Invalid("播放位置不能为负数。");
        if (request.TotalSeconds is < 0) return ServiceResult.Invalid("视频总时长不能为负数。");
        if (request.TotalSeconds is int total && request.PositionSeconds > total)
            return ServiceResult.Invalid("播放位置不能超过视频总时长。");
        var title = (request.ResourceTitle ?? "").Trim();
        if (title.Length == 0) return ServiceResult.Invalid("资源标题不能为空。");

        var now = DateTime.Now;
        var progress = await db.LessonProgress.FirstOrDefaultAsync(p =>
            p.AuthUserId == userId && p.CourseId == request.CourseId
            && p.CurriculumItemId == request.CurriculumItemId && p.ResourceTitle == title);
        if (progress is null)
        {
            progress = new LessonProgressEntity
            {
                AuthUserId = userId,
                CourseId = request.CourseId,
                CurriculumItemId = request.CurriculumItemId,
                ResourceTitle = title,
                CreatedAt = now,
            };
            db.LessonProgress.Add(progress);
        }
        progress.PositionSeconds = request.PositionSeconds;
        progress.TotalSeconds = request.TotalSeconds;
        progress.IsCompleted = request.IsCompleted;
        progress.UpdatedAt = now;
        await db.SaveChangesAsync();
        return ServiceResult.Success();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task<string> ResolveCourseNameAsync(int userId, int courseId)
    {
        if (courseId >= StudyProgramCatalog.CustomCourseIdOffset)
        {
            var customId = courseId - StudyProgramCatalog.CustomCourseIdOffset;
            var custom = await db.CustomCourses.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customId);
            if (custom is not null) return custom.Name;
        }
        return CourseCatalog.AppliedAICourses.FirstOrDefault(c => c.Id == courseId)?.Name ?? "";
    }

    private sealed record RulesPayload(List<string> Rules, List<PlanDailyFallbackDto> LowDayFallback);

    private static readonly string[] RuleTexts =
    [
        "计划安排不等于已完成：只有你明确确认后才记录实际完成。",
        "视频看完不等于掌握：掌握度只来自独立检测（L0–L4）。",
        "不编造缺失的课程、章节、时长或成绩；未核实的事项单独列出。",
        "保留已确认的历史与真实成绩，导入与重新规划都不覆盖它们。",
        "进度落后时优先删减重复与拔高内容，不无限累计欠账。",
        "每次重新规划先给预览与差异，经你确认后才写入，并可撤销。",
    ];

    /// <summary>The timetable actually in force: the same fixed seven-period school day for all
    /// seven ISO weekdays, including the real breaks. The old V4/V5 templates remain historical.</summary>
    private static List<PlanTimetableDto> BuildEffectiveTimetables(EffectivePlanPolicy policy)
    {
        var result = new List<PlanTimetableDto>();
        for (var isoDay = 1; isoDay <= 7; isoDay++)
        {
            var dayName = isoDay switch
            {
                1 => "周一", 2 => "周二", 3 => "周三", 4 => "周四", 5 => "周五", 6 => "周六", _ => "周日",
            };
            var slots = new List<PlanTimetableSlotDto>();
            foreach (var period in policy.Periods)
            {
                slots.Add(new PlanTimetableSlotDto
                {
                    Period = $"period-{period.Index}",
                    StartTime = period.StartsAt.ToTimeSpan(),
                    EndTime = period.EndsAt.ToTimeSpan(),
                    Minutes = EffectivePlanPolicy.PeriodMinutes,
                    Label = period.Label,
                    CourseId = 0,
                    TaskType = "period",
                    Optional = false,
                    CountsTowardStandardLoad = true,
                });
                foreach (var rest in policy.Breaks.Where(b => b.StartsAt == period.EndsAt))
                {
                    slots.Add(new PlanTimetableSlotDto
                    {
                        Period = $"break-{rest.Kind}",
                        StartTime = rest.StartsAt.ToTimeSpan(),
                        EndTime = rest.EndsAt.ToTimeSpan(),
                        Minutes = rest.Minutes,
                        Label = rest.Label,
                        CourseId = null,
                        TaskType = "break",
                        Optional = false,
                        CountsTowardStandardLoad = false,
                    });
                }
            }
            result.Add(new PlanTimetableDto
            {
                Id = isoDay,
                Name = $"固定七节作息 · {dayName}",
                IsoWeekdays = isoDay.ToString(CultureInfo.InvariantCulture),
                StandardMinutes = policy.NormalDayMinutes,
                Note = $"固定七节作息：每日 7 节 × 50 分钟 = {policy.NormalDayMinutes} 分钟，每周 {policy.WeeklyMinutes} 分钟；{policy.StartAnchor:HH:mm}–{policy.LatestEnd:HH:mm}，课间与午休不排学习；实际科目和内容以生效课表为准。",
                Slots = slots,
            });
        }
        return result;
    }

    private static string BuildRulesJson(GaokaoSeedDocument seed, Dictionary<string, CustomCourseEntity> courses)
    {
        var fallback = seed.Schedule.LowDayFallback.Select(f => new PlanDailyFallbackDto
        {
            CourseIds = f.SubjectOptions?.Select(id => StudyProgramCatalog.CustomCourseIdOffset + courses[id].Id).ToList()
                        ?? (f.SubjectId is not null ? [StudyProgramCatalog.CustomCourseIdOffset + courses[f.SubjectId].Id] : []),
            Minutes = f.Minutes,
        }).ToList();
        return JsonSerializer.Serialize(new
        {
            flags = new
            {
                completionRequiresUserConfirmation = seed.Rules.CompletionRequiresUserConfirmation,
                plannedIsNotCompleted = seed.Rules.PlannedIsNotCompleted,
                masteryRequiresIndependentAssessment = seed.Rules.MasteryRequiresIndependentAssessment,
                neverInventMissingCoursesOrScores = seed.Rules.NeverInventMissingCoursesOrScores,
                preserveConfirmedHistory = seed.Rules.PreserveConfirmedHistory,
                avoidUnboundedCarryover = seed.Rules.AvoidUnboundedCarryover,
                replanningRequiresPreviewAndConfirmation = seed.Rules.ReplanningRequiresPreviewAndConfirmation,
            },
            rules = RuleTexts,
            sourceSections = seed.Rules.SourceSections,
            lowDayFallback = fallback,
            fridaySaturdayReview = seed.Schedule.FridaySaturdayReview,
            generateSessionsPolicy = seed.Schedule.GenerateSessionsPolicy,
        }, Json);
    }

    private static RulesPayload ParseRules(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var rules = root.TryGetProperty("rules", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : [];
            var fallback = root.TryGetProperty("lowDayFallback", out var f) && f.ValueKind == JsonValueKind.Array
                ? JsonSerializer.Deserialize<List<PlanDailyFallbackDto>>(f.GetRawText(), Json) ?? []
                : [];
            return new RulesPayload(rules, fallback);
        }
        catch (JsonException)
        {
            return new RulesPayload([], []);
        }
    }

    private static Dictionary<string, List<string>> CollectTopics(GaokaoSeedDocument seed)
    {
        var result = new Dictionary<string, List<string>>();
        foreach (var subject in seed.Subjects)
            result[subject.Id] = [];
        foreach (var week in seed.FirstRoundWeeks)
            foreach (var goal in week.Goals)
            {
                var topics = result[goal.SubjectId];
                if (!topics.Contains(goal.TopicScope)) topics.Add(goal.TopicScope);
            }
        foreach (var folder in seed.MathResources.CourseFolders)
            if (!result["math"].Contains(folder.FolderName)) result["math"].Add(folder.FolderName);
        return result;
    }

    private static Dictionary<string, int> DeserializeDictionary(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, int>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> SplitCsv(string? csv) =>
        string.IsNullOrWhiteSpace(csv) ? [] : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static DateTime ParseDate(string value) =>
        DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTime? ParseDateOrNull(string? value) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static TimeSpan ParseTime(string value) =>
        TimeSpan.ParseExact(value, @"hh\:mm", CultureInfo.InvariantCulture);

    private static string WeekdayName(int isoDay) => isoDay switch
    {
        1 => "周一", 2 => "周二", 3 => "周三", 4 => "周四", 5 => "周五", 6 => "周六", 7 => "周日", _ => $"第{isoDay}天",
    };

    private static string? NormalizeLevel(string? level) => (level ?? "").Trim() switch
    {
        "" => "unassessed",
        "unassessed" => "unassessed",
        "L0" => "L0", "L1" => "L1", "L2" => "L2", "L3" => "L3", "L4" => "L4",
        _ => null,
    };

    private static ExamResultDto ToDto(ExamResultEntity e) => new()
    {
        Id = e.Id,
        CourseId = e.CourseId,
        CourseName = e.CourseName,
        Name = e.Name,
        ExamDate = e.ExamDate,
        RawScore = e.RawScore,
        ScaledScore = e.ScaledScore,
        Rank = e.Rank,
        PaperDifficulty = e.PaperDifficulty,
        Note = e.Note,
        Source = e.Source,
    };
}
