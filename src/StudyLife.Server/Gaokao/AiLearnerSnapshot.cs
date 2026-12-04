// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao;

/// <summary>One score row of one exam batch. Raw and scaled scores stay separate because the
/// 2026-09 chemistry/biology semantics are unknown; nothing is ever derived from the other.</summary>
public sealed record AiExamRow(string CourseName, decimal? Raw, decimal? Scaled, int? Rank, string Note);

/// <summary>One exam batch (all rows sharing a date), newest first. The total row, when stored, is
/// kept apart from the six subject rows instead of being mixed in as a seventh "subject".</summary>
public sealed record AiExamBatch(DateTime Date, string Name, decimal? TotalRaw, IReadOnlyList<AiExamRow> Rows);

/// <summary>One of the six subjects with its historical reference score and the confirmed stage
/// targets, so the coach can explain where the points are rather than only repeating the total.</summary>
public sealed record AiSubjectSnapshot(
    string Id,
    string Name,
    string Teacher,
    string Auxiliary,
    int Reference,
    int TargetJanuary,
    int TargetFebruary,
    int TargetApril,
    int TargetGaokao,
    string FirstRound,
    string SecondRound,
    string Assessment,
    decimal? LastExamRaw,
    decimal? LastExamScaled,
    DateTime? LastExamDate,
    string LastExamName,
    int? LastExamRank)
{
    /// <summary>Points this subject has to add to reach the Gaokao target from the 2026-09
    /// reference (a plan gap, not a prediction).</summary>
    public int Gap => TargetGaokao > 0 && Reference > 0 ? Math.Max(0, TargetGaokao - Reference) : 0;
}

/// <summary>
/// The single learner snapshot both AI paths read: chat (AiTeachingContextBuilder) and scheduling
/// (AiCoachService). Before V5.3.1 the two built their own exam queries and disagreed - the chat
/// path truncated the six-subject batch with <c>Take(4)</c> after filtering the total row out, so
/// the head coach knew the total but not the six scores, while the scheduling path read eight rows
/// including the total. Keeping one loader here means a fix lands in both contexts at once.
/// </summary>
public sealed class AiLearnerSnapshot
{
    private AiLearnerSnapshot(
        DateTime today,
        PlanProfileEntity? profile,
        PlanPhaseEntity? phase,
        PlanWeekEntity? week,
        IReadOnlyList<AiExamBatch> examBatches,
        IReadOnlyList<AiSubjectSnapshot> subjects,
        IReadOnlyList<MasteryRecordEntity> mastery,
        IReadOnlyList<(DateTime Date, int Target)> checkpoints)
    {
        Today = today;
        Profile = profile;
        Phase = phase;
        Week = week;
        ExamBatches = examBatches;
        Subjects = subjects;
        Mastery = mastery;
        Checkpoints = checkpoints;
    }

    public DateTime Today { get; }
    public PlanProfileEntity? Profile { get; }
    public PlanPhaseEntity? Phase { get; }
    public PlanWeekEntity? Week { get; }
    public IReadOnlyList<AiExamBatch> ExamBatches { get; }
    public IReadOnlyList<AiSubjectSnapshot> Subjects { get; }
    public IReadOnlyList<MasteryRecordEntity> Mastery { get; }
    public IReadOnlyList<(DateTime Date, int Target)> Checkpoints { get; }

    public bool HasPlan => Profile is not null;
    public bool CurrentLevelUnknown => Mastery.Count == 0;

    public int DaysToExam => Profile?.ExamFirstDay is DateTime exam ? (int)(exam.Date - Today).TotalDays : 0;

    /// <summary>The stage checkpoint the plan is aiming at next (e.g. 12-31 → 390).</summary>
    public (DateTime Date, int Target)? NextCheckpoint =>
        Checkpoints.FirstOrDefault(c => c.Date.Date >= Today);

    public AiSubjectSnapshot? Subject(string? subjectId) =>
        Subjects.FirstOrDefault(s => string.Equals(s.Id, (subjectId ?? "").Trim(), StringComparison.Ordinal));

    public static async Task<AiLearnerSnapshot> LoadAsync(
        StudyLifeDb db, int userId, CancellationToken ct = default)
    {
        var today = DateTime.Today;
        var profile = await db.PlanProfiles.AsNoTracking()
            .Where(p => p.AuthUserId == userId && p.Status == "active")
            .OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);
        PlanPhaseEntity? phase = null;
        PlanWeekEntity? week = null;
        List<PlanSubjectEntity> planSubjects = [];
        if (profile is not null)
        {
            phase = await db.PlanPhases.AsNoTracking()
                .Where(p => p.AuthUserId == userId && p.PlanProfileId == profile.Id
                            && p.StartDate <= today && p.EndDate >= today)
                .FirstOrDefaultAsync(ct);
            week = await db.PlanWeeks.AsNoTracking()
                .Where(w => w.AuthUserId == userId && w.PlanProfileId == profile.Id
                            && w.StartDate <= today && w.EndDate >= today)
                .FirstOrDefaultAsync(ct);
            planSubjects = await db.PlanSubjects.AsNoTracking()
                .Where(s => s.AuthUserId == userId && s.PlanProfileId == profile.Id)
                .ToListAsync(ct);
        }

        var exams = await db.ExamResults.AsNoTracking()
            .Where(e => e.AuthUserId == userId)
            .OrderByDescending(e => e.ExamDate).ThenBy(e => e.Id)
            .Take(200)
            .ToListAsync(ct);
        var mastery = await db.MasteryRecords.AsNoTracking()
            .Where(m => m.AuthUserId == userId)
            .OrderByDescending(m => m.AssessedAt).Take(12)
            .ToListAsync(ct);

        var batches = BuildBatches(exams);
        var subjects = BuildSubjects(planSubjects, batches);
        var checkpoints = ParseCheckpoints(profile?.MonthlyCheckpointsJson);
        return new AiLearnerSnapshot(today, profile, phase, week, batches, subjects, mastery, checkpoints);
    }

    private static List<AiExamBatch> BuildBatches(IReadOnlyList<ExamResultEntity> exams)
    {
        var result = new List<AiExamBatch>();
        foreach (var group in exams.GroupBy(e => e.ExamDate.Date)
                     .OrderByDescending(g => g.Key)
                     .Take(4))
        {
            var total = group.FirstOrDefault(e => e.CourseId is null);
            var rows = group
                .Where(e => e.CourseId is not null)
                .OrderBy(e => SubjectRank(e.CourseName))
                .ThenBy(e => e.Id)
                .Select(e => new AiExamRow(e.CourseName, e.RawScore, e.ScaledScore, e.Rank, e.Note ?? ""))
                .ToList();
            result.Add(new AiExamBatch(
                group.Key,
                total?.Name is { Length: > 0 } name && name.Length > 0 ? name : group.First().Name,
                total?.RawScore,
                rows));
        }
        return result;
    }

    /// <summary>One subject's own exam rows, without the total or the other five subjects.</summary>
    public object BuildSubjectExams(string subjectId) =>
        ExamBatches.Select(b => new
        {
            b.Date,
            b.Name,
            Row = b.Rows.FirstOrDefault(r =>
                string.Equals(SubjectIdOf(r.CourseName), subjectId, StringComparison.Ordinal)),
        })
            .Where(x => x.Row is not null)
            .Select(x => new
            {
                日期 = x.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                名称 = x.Name,
                原始分 = x.Row!.Raw,
                赋分 = x.Row.Scaled,
                排名 = x.Row.Rank,
                备注 = x.Row.Note,
            })
            .ToList();

    private static int SubjectRank(string? courseName)
    {
        var id = SubjectIdOf(courseName);
        var index = id is null ? -1 : AiLabels.SubjectOrder.ToList().IndexOf(id);
        return index < 0 ? 99 : index;
    }

    private static string? SubjectIdOf(string? courseName) =>
        EffectivePlanPolicy.Current.SubjectIdForCourseName(courseName) ?? AiLabels.SubjectIdForName(courseName);

    private static List<AiSubjectSnapshot> BuildSubjects(
        IReadOnlyList<PlanSubjectEntity> planSubjects, IReadOnlyList<AiExamBatch> batches)
    {
        var result = new List<AiSubjectSnapshot>();
        foreach (var id in AiLabels.SubjectOrder)
        {
            var name = AiLabels.SubjectName(id);
            var plan = planSubjects.FirstOrDefault(s =>
                string.Equals(EffectivePlanPolicy.Current.SubjectIdForCourseName(s.Name) ?? AiLabels.SubjectIdForName(s.Name),
                    id, StringComparison.Ordinal));
            var policySubject = EffectivePlanPolicy.Current.Subject(id);
            decimal? lastRaw = null;
            decimal? lastScaled = null;
            DateTime? lastDate = null;
            string lastName = "";
            int? lastRank = null;
            foreach (var batch in batches)
            {
                var row = batch.Rows.FirstOrDefault(r =>
                    string.Equals(SubjectIdOf(r.CourseName), id, StringComparison.Ordinal));
                if (row is null) continue;
                lastRaw = row.Raw;
                lastScaled = row.Scaled;
                lastDate = batch.Date;
                lastName = batch.Name;
                lastRank = row.Rank;
                break;
            }
            var reference = plan?.ReferenceScore ?? (lastRaw is decimal raw ? (int)raw : 0);
            result.Add(new AiSubjectSnapshot(
                id,
                name,
                policySubject?.Teacher is { Length: > 0 } teacher ? teacher : plan?.TeacherMain ?? "",
                string.Join("、", policySubject?.Auxiliary ?? []),
                reference,
                plan?.TargetJanuary ?? 0,
                plan?.TargetFebruary ?? 0,
                plan?.TargetApril ?? 0,
                plan?.TargetGaokao ?? 0,
                plan?.FirstRound ?? "",
                plan?.SecondRound ?? "",
                plan?.Assessment ?? "",
                lastRaw,
                lastScaled,
                lastDate,
                lastName,
                lastRank));
        }
        return result;
    }

    private static List<(DateTime Date, int Target)> ParseCheckpoints(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return [];
            var list = new List<(DateTime, int)>();
            foreach (var property in doc.RootElement.EnumerateObject())
                if (DateTime.TryParseExact(property.Name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date)
                    && property.Value.TryGetInt32(out var target))
                    list.Add((date, target));
            return list.OrderBy(c => c.Item1).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Score framing shared by both contexts: what each number is and is not. The plan's
    /// own words are kept ("历史参考", "不是当前水平", "冲刺目标，不是预测").</summary>
    public object BuildScoreSemantics()
    {
        var profile = Profile;
        var next = NextCheckpoint;
        return new
        {
            历史参考总分 = profile?.ReferenceTotalScore ?? 0,
            历史参考状态 = profile is null
                ? "没有导入计划，也没有历史参考成绩；上面的 0 表示无记录，不是 0 分。"
                : ExamBatches.Count == 0
                    ? "没有考试成绩记录；上面的 0 表示无记录，不是 0 分。"
                    : "有历史参考成绩记录。",
            历史参考时间 = "2026年9月",
            历史参考含义 = "这是历史参考成绩，不是当前水平；当前水平未知，必须通过独立检测判断。",
            历史达到过 = profile is { HistoricalRecoveryHigh: > 0 }
                ? $"{profile.HistoricalRecoveryLow}–{profile.HistoricalRecoveryHigh} 分（历史水平，不是当前水平）"
                : "未记录",
            冲刺目标 = profile?.TargetScore ?? 0,
            目标性质 = profile?.TargetKind == "stretch_not_prediction" ? "冲刺目标，不是预测" : "目标分",
            当前水平 = CurrentLevelUnknown ? "未知：还没有掌握度检测记录（L0–L4）" : "按最近独立检测记录（L0–L4）",
            掌握度说明 = "掌握度只来自独立检测（L0–L4）；普通练习记录不计为掌握度，没有掌握度记录也不等于没有学习过。",
            赋分口径 = "化学、生物的历史原始分与赋分口径尚未核实；原始分与赋分分别记录，不互相推算、不混用。",
            阶段目标 = next is { } c ? $"{c.Date:yyyy-MM-dd} 前达到 {c.Target} 分" : "计划里没有更晚的阶段目标",
            阶段目标需提升分 = next is { } n && profile is not null ? Math.Max(0, n.Target - profile.ReferenceTotalScore) : 0,
            阶段目标说明 = "提升分按 2026-09 历史参考分计算，不是当前水平与目标的差距。",
            距高考天数 = DaysToExam,
            阶段目标全部 = Checkpoints.Select(c => $"{c.Date:yyyy-MM-dd}：{c.Target} 分").ToList(),
        };
    }

    /// <summary>Per-subject scores, targets and the deterministic point gap, for the head coach
    /// (all six) or a single subject teacher (its own row only). A subject with no reference score,
    /// no exam row and no target is left out entirely: six zero rows would read as "all six scored
    /// 0" and turn missing data into a fabricated result.</summary>
    public object BuildSubjectScores(bool includeStrategy = true, IReadOnlyCollection<string>? onlySubjectIds = null) =>
        Subjects
            .Where(s => s.Reference > 0 || s.LastExamRaw is not null || s.TargetGaokao > 0)
            .Where(s => onlySubjectIds is null || onlySubjectIds.Contains(s.Id))
            .Select(s => includeStrategy
            ? (object)new
            {
                科目 = s.Name,
                老师 = s.Teacher,
                历史参考 = s.Reference,
                单科目标 = new
                {
                    一月 = s.TargetJanuary,
                    二月 = s.TargetFebruary,
                    四月 = s.TargetApril,
                    高考 = s.TargetGaokao,
                },
                提分空间 = s.Gap,
                最近考试 = s.LastExamDate is null
                    ? "无记录"
                    : $"{s.LastExamDate:yyyy-MM-dd} {s.LastExamName}：原始分 {s.LastExamRaw}",
                赋分 = s.LastExamScaled,
                一轮策略 = s.FirstRound,
                二轮策略 = s.SecondRound,
                检测方式 = s.Assessment,
            }
            : new
            {
                科目 = s.Name,
                历史参考 = s.Reference,
                高考目标 = s.TargetGaokao,
                提分空间 = s.Gap,
                最近考试原始分 = s.LastExamRaw,
                赋分 = s.LastExamScaled,
            }).ToList();

    /// <summary>Exam history grouped by batch, with the stored total kept separate. When the total
    /// was not stored, a computed sum is labelled as such - it is never presented as an official
    /// score, and chemistry/biology raw-vs-scaled is explicitly unverified.</summary>
    public object BuildExams()
    {
        var batches = ExamBatches.Select(b =>
        {
            var sum = b.Rows.Where(r => r.Raw.HasValue).Sum(r => r.Raw!.Value);
            var complete = b.Rows.Count == AiLabels.SubjectOrder.Count && b.Rows.All(r => r.Raw.HasValue);
            return new
            {
                日期 = b.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                名称 = b.Name,
                总分 = b.TotalRaw,
                单科合计 = b.TotalRaw is null && sum > 0
                    ? $"{sum}（按已记录单科原始分相加，口径未核实）"
                    : null,
                六科齐全 = complete,
                单科 = b.Rows.Select(r => new
                {
                    科目 = r.CourseName,
                    原始分 = r.Raw,
                    赋分 = r.Scaled,
                    排名 = r.Rank,
                    备注 = r.Note,
                }).ToList(),
                说明 = "原始分=卷面分；赋分=等级赋分。化学/生物的原始分与赋分口径尚未核实，二者不能混用或互相推算。",
            };
        }).ToList();
        return new
        {
            批次 = batches,
            说明 = batches.Count == 0
                ? "还没有任何考试成绩记录；不得编造成绩。"
                : "只显示最近四个考试批次；同一天的多科成绩属于同一批次。",
        };
    }

    /// <summary>Machine-keyed subject rows for the scheduling prompt (it must output a subject id).</summary>
    public object BuildSubjectObjectives() =>
        Subjects.Select(s => new
        {
            subject = s.Id,
            course = s.Name,
            teacher = s.Teacher,
            reference = s.Reference,
            targets = new
            {
                january = s.TargetJanuary,
                february = s.TargetFebruary,
                april = s.TargetApril,
                gaokao = s.TargetGaokao,
            },
            gapToGaokao = s.Gap,
            lastExam = s.LastExamDate is null
                ? null
                : new
                {
                    date = s.LastExamDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    name = s.LastExamName,
                    raw = s.LastExamRaw,
                    scaled = s.LastExamScaled,
                    rank = s.LastExamRank,
                },
            firstRound = s.FirstRound,
            secondRound = s.SecondRound,
            assessment = s.Assessment,
        }).ToList();
}

