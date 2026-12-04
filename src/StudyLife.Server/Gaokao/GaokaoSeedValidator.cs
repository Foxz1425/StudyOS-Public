// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Reads and validates the embedded demo planning seed. Pure: no database, no clock, no network -
/// which is what lets the importer show a real preview (counts, totals, conflicts) before a single
/// row is written, and lets tests run the whole contract without a web host.
///
/// The hard rules are structural: exactly six subjects, contiguous phases, 13 teaching weeks,
/// six goals per week, 19 math catalogue folders, a 30-hour standard / 20-hour low-load week,
/// no fabricated actual records. Score values themselves are not hard-coded: the subject targets
/// must add up to the program's own target and monthly checkpoints, so the dataset can be
/// replaced without editing the validator. Anything else is an error; "unverified" facts are
/// warnings by design (they are listed in pending_verification, not invented away).
/// </summary>
public static class GaokaoSeedStore
{
    public const string SchemaName = "studyos.gaokao_planning_seed";
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static readonly string[] RequiredSubjectIds =
        ["chinese", "math", "english", "physics", "chemistry", "biology"];

    /// <summary>The seed exactly as it shipped with this build (never a client-supplied body).</summary>
    public static GaokaoSeedDocument LoadSeed()
    {
        var text = ReadEmbedded("StudyLife.Server.Gaokao.studyos-demo-seed.json");
        return JsonSerializer.Deserialize<GaokaoSeedDocument>(text, Options)
               ?? throw new InvalidOperationException("the embedded demo planning seed deserialized to null");
    }

    /// <summary>The raw seed bytes, for the content hash that makes re-imports idempotent.</summary>
    public static byte[] LoadSeedBytes() => Encoding.UTF8.GetBytes(ReadEmbedded("StudyLife.Server.Gaokao.studyos-demo-seed.json"));

    public static string SeedHash()
    {
        var bytes = LoadSeedBytes();
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>The demo plan document, archived as a searchable note on import.</summary>
    public static string LoadHandoffMarkdown() => ReadEmbedded("StudyLife.Server.Gaokao.studyos-demo-plan.md");

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string ReadEmbedded(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"embedded resource {name} is missing");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

public static class GaokaoSeedValidator
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date) ? date : null;

    public static TimeOnly? ParseTime(string? value) =>
        TimeOnly.TryParseExact(value, "HH:mm", Invariant, DateTimeStyles.None, out var time) ? time : null;

    /// <summary>Validation issues; an empty list means the import contract is satisfied.</summary>
    public static List<PlanImportIssueDto> Validate(GaokaoSeedDocument seed)
    {
        var issues = new List<PlanImportIssueDto>();
        void Error(string code, string message, string? path = null) =>
            issues.Add(new PlanImportIssueDto { Severity = "error", Code = code, Message = message, Path = path });
        void Warn(string code, string message, string? path = null) =>
            issues.Add(new PlanImportIssueDto { Severity = "warning", Code = code, Message = message, Path = path });

        if (!string.Equals(seed.Schema, GaokaoSeedStore.SchemaName, StringComparison.Ordinal))
            Error("schema", $"不支持的种子格式：{seed.Schema}（应为 {GaokaoSeedStore.SchemaName}）", "schema");
        if (seed.SchemaVersion != GaokaoSeedStore.SchemaVersion)
            Error("schema_version", $"不支持的种子版本 {seed.SchemaVersion}（应为 {GaokaoSeedStore.SchemaVersion}）", "schema_version");

        var plannedStart = ParseDate(seed.Program.PlannedStart);
        var examDay = ParseDate(seed.Program.ProvisionalExamFirstDay);
        if (plannedStart is null) Error("program.planned_start", "计划开始日期缺失或格式错误", "program.planned_start");
        if (examDay is null) Error("program.exam", "高考首日缺失或格式错误", "program.provisional_exam_first_day");
        if (examDay is not null && plannedStart is not null && examDay <= plannedStart)
            Error("program.exam", "高考首日必须晚于计划开始日期", "program.provisional_exam_first_day");
        if (seed.Program.TargetScore <= 0)
            Error("program.target", "冲刺目标分数必须为正数", "program.target_score");
        if (seed.Program.ReferenceTotalScore2026_09 < 0)
            Error("program.reference", "参考总分不能为负数", "program.reference_total_score_2026_09");
        if (seed.Program.HistoricalRecoveryTargetRange.Length != 2)
            Error("program.recovery", "历史恢复区间应为两个数字", "program.historical_recovery_target_range");
        if (seed.Program.MonthlyIdealTotalCheckpoints.Count == 0)
            Error("program.checkpoints", "缺少月度目标检查点", "program.monthly_ideal_total_checkpoints");

        // ── subjects ────────────────────────────────────────────────────────
        if (seed.Subjects.Count != 6)
            Error("subjects.count", $"学科数应为 6，实际 {seed.Subjects.Count}", "subjects");
        var subjectIds = seed.Subjects.Select(s => s.Id).ToList();
        if (subjectIds.Count != subjectIds.Distinct().Count())
            Error("subjects.duplicate", "学科 id 重复", "subjects");
        foreach (var required in GaokaoSeedStore.RequiredSubjectIds)
            if (!subjectIds.Contains(required))
                Error("subjects.missing", $"缺少学科 {required}", "subjects");

        var standardSum = seed.Subjects.Sum(s => s.WeeklyMinutes.Standard);
        var lowLoadSum = seed.Subjects.Sum(s => s.WeeklyMinutes.LowLoad);
        if (standardSum != seed.Schedule.StandardWeeklyMinutes)
            Error("subjects.minutes", $"六科标准周时长合计 {standardSum} 分钟，与课表 {seed.Schedule.StandardWeeklyMinutes} 分钟不一致", "subjects");
        if (lowLoadSum != seed.Schedule.LowLoadWeeklyMinutes)
            Error("subjects.low_load", $"六科低负荷周时长合计 {lowLoadSum} 分钟，与低负荷 {seed.Schedule.LowLoadWeeklyMinutes} 分钟不一致", "subjects");
        if (seed.Schedule.StandardWeeklyMinutes != 1800)
            Error("schedule.standard", "标准周时长应为 1800 分钟（30 小时）", "schedule.standard_weekly_minutes");
        if (seed.Schedule.LowLoadWeeklyMinutes != 1200)
            Error("schedule.low_load", "低负荷周时长应为 1200 分钟（20 小时）", "schedule.low_load_weekly_minutes");

        foreach (var subject in seed.Subjects)
        {
            var path = $"subjects.{subject.Id}";
            if (string.IsNullOrWhiteSpace(subject.Name)) Error("subject.name", $"{subject.Id}: 缺少学科名称", path);
            if (subject.WeeklyMinutes.Standard <= 0) Error("subject.minutes", $"{subject.Id}: 标准周时长为 0", path);
            foreach (var key in seed.Program.MonthlyIdealTotalCheckpoints.Keys.Append("gaokao_stretch"))
                if (!subject.ScoreTargets.ContainsKey(key))
                    Error("subject.target", $"{subject.Id}: 缺少分数目标 {key}", path);
            if (subject.ActualProgress.CompletedTopicIds.Count > 0)
                Error("subject.progress", $"{subject.Id}: 种子不得包含已确认完成的章节", path);
            if (subject.ActualProgress.MasteryAssessments.Count > 0)
                Error("subject.progress", $"{subject.Id}: 种子不得包含掌握度检测记录", path);
        }
        var gaokaoTargets = seed.Subjects.Sum(s => s.ScoreTargets.GetValueOrDefault("gaokao_stretch"));
        if (gaokaoTargets != seed.Program.TargetScore)
            Error("subjects.target_total", $"六科冲刺目标合计 {gaokaoTargets}，应与总分目标 {seed.Program.TargetScore} 一致", "subjects");
        foreach (var (date, checkpoint) in seed.Program.MonthlyIdealTotalCheckpoints.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var monthly = seed.Subjects.Sum(s => s.ScoreTargets.GetValueOrDefault(date));
            if (monthly != checkpoint)
                Error("subjects.target_checkpoint", $"{date} 六科目标合计 {monthly}，应与月度检查点 {checkpoint} 一致", "subjects");
        }
        var referenceSum = seed.Subjects.Sum(s => s.HistoricalReferenceScore2026_09);
        if (referenceSum != seed.Program.ReferenceTotalScore2026_09)
            Error("subjects.reference", $"参考成绩合计 {referenceSum}，应与参考总分 {seed.Program.ReferenceTotalScore2026_09} 一致", "subjects");

        // ── phases ──────────────────────────────────────────────────────────
        if (seed.Phases.Count != 5)
            Error("phases.count", $"阶段数应为 5，实际 {seed.Phases.Count}", "phases");
        var phaseDates = new List<(DateOnly Start, DateOnly End)>();
        for (var i = 0; i < seed.Phases.Count; i++)
        {
            var phase = seed.Phases[i];
            var start = ParseDate(phase.Start);
            var end = ParseDate(phase.End);
            if (start is null || end is null)
            {
                Error("phase.date", $"阶段「{phase.Name}」日期格式错误", $"phases[{i}]");
                continue;
            }
            if (end < start) Error("phase.range", $"阶段「{phase.Name}」结束早于开始", $"phases[{i}]");
            if (string.IsNullOrWhiteSpace(phase.Name) || string.IsNullOrWhiteSpace(phase.Goal))
                Error("phase.content", $"阶段 {i + 1} 缺少名称或目标", $"phases[{i}]");
            phaseDates.Add((start.Value, end.Value));
        }
        if (phaseDates.Count > 0 && plannedStart is not null && phaseDates[0].Start != plannedStart)
            Error("phase.start", "第一阶段必须从计划开始日期起", "phases[0]");
        for (var i = 1; i < phaseDates.Count; i++)
            if (phaseDates[i - 1].End.AddDays(1) != phaseDates[i].Start)
                Error("phase.contiguous", $"阶段 {i} 与 {i + 1} 之间不连续", $"phases[{i}]");
        if (phaseDates.Count > 0 && examDay is not null && phaseDates[^1].End >= examDay)
            Error("phase.exam", "最后一个阶段必须在高考首日之前结束", "phases");

        // ── weeks and goals ─────────────────────────────────────────────────
        var expectedWeekCodes = Enumerable.Range(1, 12).Select(n => $"W{n:00}").Append("BUFFER").ToList();
        if (seed.FirstRoundWeeks.Count != 13)
            Error("weeks.count", $"教学周数应为 13（12 周 + 缓冲），实际 {seed.FirstRoundWeeks.Count}", "first_round_weeks");
        var weekCodes = seed.FirstRoundWeeks.Select(w => w.Id).ToList();
        if (weekCodes.Count != weekCodes.Distinct().Count())
            Error("weeks.duplicate", "教学周编号重复", "first_round_weeks");
        foreach (var code in expectedWeekCodes)
            if (!weekCodes.Contains(code))
                Error("weeks.missing", $"缺少教学周 {code}", "first_round_weeks");

        var weekDates = new List<(string Code, DateOnly Start, DateOnly End)>();
        var goalCount = 0;
        foreach (var week in seed.FirstRoundWeeks)
        {
            var path = $"first_round_weeks.{week.Id}";
            var start = ParseDate(week.Start);
            var end = ParseDate(week.End);
            if (start is null || end is null)
            {
                Error("week.date", $"{week.Id}: 日期格式错误", path);
                continue;
            }
            if (end < start) Error("week.range", $"{week.Id}: 结束早于开始", path);
            weekDates.Add((week.Id, start.Value, end.Value));

            if (week.Goals.Count != 6)
                Error("week.goals", $"{week.Id}: 应有 6 个学科目标，实际 {week.Goals.Count}", path);
            var goalSubjects = week.Goals.Select(g => g.SubjectId).ToList();
            if (goalSubjects.Count != goalSubjects.Distinct().Count())
                Error("week.goals_duplicate", $"{week.Id}: 同一学科有多个目标", path);
            foreach (var goal in week.Goals)
            {
                goalCount++;
                if (!GaokaoSeedStore.RequiredSubjectIds.Contains(goal.SubjectId))
                    Error("goal.subject", $"{week.Id}: 未知学科 {goal.SubjectId}", path);
                if (string.IsNullOrWhiteSpace(goal.TopicScope))
                    Error("goal.scope", $"{week.Id}/{goal.SubjectId}: 章节范围为空", path);
                if (goal.Mastery != "unassessed")
                    Error("goal.mastery", $"{week.Id}/{goal.SubjectId}: 计划阶段的掌握度必须是未评估", path);
            }
        }
        if (goalCount != 78) Error("goals.count", $"学科目标应为 78 条，实际 {goalCount}", "first_round_weeks");
        for (var i = 1; i < weekDates.Count; i++)
            if (weekDates[i - 1].End.AddDays(1) != weekDates[i].Start)
                Error("week.contiguous", $"{weekDates[i].Code} 与上一周不连续", "first_round_weeks");
        if (weekDates.Count > 0 && plannedStart is not null && weekDates[0].Start != plannedStart)
            Error("week.start", "W01 必须从计划开始日期起", "first_round_weeks");
        if (weekDates.Count > 0 && phaseDates.Count > 1 && weekDates[^1].End != phaseDates[1].End)
            Error("week.phase", "缓冲周必须结束于一轮阶段的最后一天", "first_round_weeks");

        // ── math catalogue ──────────────────────────────────────────────────
        if (seed.MathResources.FolderCount != 19)
            Error("math.folder_count", "数学目录应为 19 个章节", "math_resources.folder_count");
        if (seed.MathResources.CourseFolders.Count != 19)
            Error("math.folders", $"数学目录条目应为 19，实际 {seed.MathResources.CourseFolders.Count}", "math_resources.course_folders");
        var folderNumbers = seed.MathResources.CourseFolders.Select(f => f.FolderNumber).ToList();
        if (folderNumbers.Count != folderNumbers.Distinct().Count())
            Error("math.duplicate", "数学目录编号重复", "math_resources.course_folders");
        foreach (var folder in seed.MathResources.CourseFolders)
        {
            if (!weekCodes.Contains(folder.TargetWeek))
                Error("math.week", $"数学目录 {folder.FolderNumber} 指向未知周次 {folder.TargetWeek}", "math_resources.course_folders");
            if (string.IsNullOrWhiteSpace(folder.FolderName))
                Error("math.name", $"数学目录 {folder.FolderNumber} 缺少名称", "math_resources.course_folders");
        }
        if (seed.MathResources.FileTypesVerified)
            Warn("math.verified", "数学目录标为已验证：请确认文件类型与时长确已核实", "math_resources");

        // ── timetable ───────────────────────────────────────────────────────
        if (seed.Schedule.Templates.Count != 2)
            Error("schedule.templates", $"固定课表应为两组，实际 {seed.Schedule.Templates.Count}", "schedule.templates");
        var expectedDayGroups = new[] { new[] { 1, 3, 5 }, new[] { 2, 4, 6 } };
        for (var i = 0; i < seed.Schedule.Templates.Count; i++)
        {
            var template = seed.Schedule.Templates[i];
            var path = $"schedule.templates[{i}]";
            if (i < expectedDayGroups.Length && !template.IsoWeekdays.SequenceEqual(expectedDayGroups[i]))
                Error("schedule.weekdays", $"第 {i + 1} 组课表星期应为 {string.Join('/', expectedDayGroups[i])}", path);
            if (template.Slots.Count == 0)
            {
                Error("schedule.empty", $"第 {i + 1} 组课表没有节次", path);
                continue;
            }
            var load = 0;
            TimeOnly? previousEnd = null;
            foreach (var slot in template.Slots)
            {
                var start = ParseTime(slot.Start);
                var end = ParseTime(slot.End);
                if (start is null || end is null)
                {
                    Error("schedule.time", $"节次「{slot.Period}」时间格式错误", path);
                    continue;
                }
                if (end <= start) Error("schedule.time_order", $"节次「{slot.Period}」结束不晚于开始", path);
                var minutes = (int)(end.Value - start.Value).TotalMinutes;
                if (minutes != slot.Minutes)
                    Error("schedule.minutes", $"节次「{slot.Period}」标注 {slot.Minutes} 分钟，实际 {minutes} 分钟", path);
                if (previousEnd is not null && start.Value < previousEnd)
                    Error("schedule.overlap", $"节次「{slot.Period}」与上一节重叠", path);
                previousEnd = end;
                if (slot.CountsTowardStandardLoad) load += slot.Minutes;
                if (slot.SubjectId is not null && !subjectIds.Contains(slot.SubjectId))
                    Error("schedule.subject", $"节次「{slot.Period}」指向未知学科 {slot.SubjectId}", path);
            }
            var expected = i == 0 ? 310 : 290;
            if (load != expected)
                Error("schedule.daily_load", $"第 {i + 1} 组课表标准课时 {load} 分钟，应为 {expected} 分钟", path);
        }
        var weeklyFromTemplates = seed.Schedule.Templates.Sum(t => t.Slots.Where(s => s.CountsTowardStandardLoad).Sum(s => s.Minutes) * t.IsoWeekdays.Length);
        if (weeklyFromTemplates != 1800)
            Error("schedule.weekly_load", $"按两组课表推算周课时为 {weeklyFromTemplates} 分钟，应为 1800", "schedule.templates");
        var fallbackMinutes = seed.Schedule.LowDayFallback.Sum(f => f.Minutes);
        if (fallbackMinutes != 60)
            Error("schedule.fallback", $"极差状态日保底应为 60 分钟，实际 {fallbackMinutes}", "schedule.low_day_fallback");

        // ── startup week ────────────────────────────────────────────────────
        if (!string.Equals(seed.StartupWeek.WeekId, "W01", StringComparison.Ordinal))
            Error("startup.week", "启动周必须是 W01", "startup_week");
        if (seed.StartupWeek.SubjectTasks.Count != 6)
            Error("startup.count", $"启动周任务应为 6 条，实际 {seed.StartupWeek.SubjectTasks.Count}", "startup_week");
        var taskSubjects = seed.StartupWeek.SubjectTasks.Select(t => t.SubjectId).ToList();
        foreach (var id in GaokaoSeedStore.RequiredSubjectIds)
            if (!taskSubjects.Contains(id))
                Error("startup.missing", $"启动周缺少 {id} 的任务", "startup_week");
        if (seed.StartupWeek.SubjectTasks.Any(t => t.Status != "planned"))
            Error("startup.status", "启动周任务在种子中只能是计划状态", "startup_week");

        // ── mastery scale, rules, history ───────────────────────────────────
        var levels = seed.MasteryScale.Select(m => m.Level).ToList();
        foreach (var expected in new[] { "unassessed", "L0", "L1", "L2", "L3", "L4" })
            if (!levels.Contains(expected))
                Error("mastery.scale", $"掌握度缺少 {expected} 定义", "mastery_scale");
        if (seed.Rules.SourceSections.Count == 0)
            Warn("rules.sections", "种子没有保留总纲原文段落", "rules.source_sections");
        if (!seed.Rules.PlannedIsNotCompleted || !seed.Rules.CompletionRequiresUserConfirmation
            || !seed.Rules.MasteryRequiresIndependentAssessment)
            Error("rules.core", "种子缺少核心规则（计划不等于完成/需用户确认/掌握度需独立检测）", "rules");
        if (seed.ActualRecords.ConfirmedSessions.Count > 0 || seed.ActualRecords.ConfirmedCompletedTopics.Count > 0
            || seed.ActualRecords.MasteryTests.Count > 0 || seed.ActualRecords.ActualStudyLogs.Count > 0
            || seed.ActualRecords.LatestExamResults.Count > 0)
            Error("actual_records", "种子包含实际记录：初始数据不得伪造任何已完成内容", "actual_records");
        if (seed.PendingVerification.Count == 0)
            Warn("pending", "待核实事项为空，请确认是否已全部核实", "pending_verification");

        // Informational: the archive hash in the seed refers to the markdown version it was built from.
        try
        {
            var actual = GaokaoSeedStore.Sha256(GaokaoSeedStore.LoadHandoffMarkdown());
            if (!string.IsNullOrEmpty(seed.Source.Sha256) && !string.Equals(actual, seed.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                Warn("source.hash", "种子记录的总纲 SHA-256 与随附 Markdown 不一致（可能是更新过的副本）", "source.sha256");
        }
        catch (InvalidOperationException)
        {
            Warn("source.missing", "未找到随附的总纲 Markdown，无法归档原文", "source");
        }

        return issues;
    }

    /// <summary>Counts shown in the preview and stored with the import record.</summary>
    public static PlanImportSummaryDto BuildSummary(GaokaoSeedDocument seed) => new()
    {
        Subjects = seed.Subjects.Count,
        Phases = seed.Phases.Count,
        Weeks = seed.FirstRoundWeeks.Count,
        Goals = seed.FirstRoundWeeks.Sum(w => w.Goals.Count),
        CurriculumItems = seed.MathResources.CourseFolders.Count,
        TimetableTemplates = seed.Schedule.Templates.Count,
        TimetableSlots = seed.Schedule.Templates.Sum(t => t.Slots.Count),
        SessionTemplates = seed.Schedule.Templates
            .Sum(t => t.Slots.Count(s => s.SubjectId is not null && s.CountsTowardStandardLoad) * t.IsoWeekdays.Length),
        StandardWeeklyMinutes = seed.Schedule.StandardWeeklyMinutes,
        LowLoadWeeklyMinutes = seed.Schedule.LowLoadWeeklyMinutes,
        TargetScore = seed.Program.TargetScore,
        ReferenceTotalScore = seed.Program.ReferenceTotalScore2026_09,
        // One row per subject for the single known 2026-09 reference score.
        ExamResults = seed.Subjects.Count,
        CourseNames = seed.Subjects.Select(s => s.Name).ToList(),
    };

    public static bool HasErrors(IEnumerable<PlanImportIssueDto> issues) => issues.Any(i => i.Severity == "error");
}
