// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

/// <summary>One subject as the effective plan defines it (teacher, launch-week budget, own rules).</summary>
public sealed record PlanSubjectPolicy(
    string Id,
    string Name,
    string Teacher,
    IReadOnlyList<string> Auxiliary,
    int WeeklyMinutes,
    IReadOnlyList<string> Rules);

/// <summary>One fixed teaching period. Every teaching block in the effective timetable is 50 minutes.</summary>
public sealed record PlanPeriodPolicy(int Index, TimeOnly StartsAt, TimeOnly EndsAt, string Label);

/// <summary>A protected non-learning window in the fixed school day.</summary>
public sealed record PlanBreakPolicy(string Kind, string Label, TimeOnly StartsAt, TimeOnly EndsAt)
{
    public int Minutes => (int)(EndsAt - StartsAt).TotalMinutes;
}

/// <summary>
/// The single source of truth for the *currently effective* study plan. Since the 2026-12-18
/// policy, the teaching day is a fixed seven-period school day in Beijing time. The embedded V5
/// document still supplies the six subjects, teachers, resources and teaching phases, but its
/// old 14:30 / 240-minute template and any legacy personal capacity columns no longer determine
/// new scheduling.
///
/// Why this class exists: the AI coach, validator, scheduler, classroom clock and day view must
/// read the same policy. The former V1/V5 times and personal capacity columns are now historical
/// inputs only; teachers, six subjects, resources and phases are still supplied by the embedded
/// demonstration document.
///
/// The document itself stays the *source* only: real state (what was actually studied) is always
/// read from the database.
/// </summary>
public sealed class EffectivePlanPolicy
{
    public const int PeriodMinutes = 50;
    public const int PeriodsPerNormalDay = 7;
    public const int DefaultNormalDayMinutes = 350;
    public const int DefaultWeeklyMinutes = 2450;
    public const int ReducedDayMinutes = 150;
    public const int MinimumDayMinutes = 50;

    /// <summary>Fixed Beijing-time bell schedule. Breaks are real windows, never filler time.</summary>
    public static readonly IReadOnlyList<PlanPeriodPolicy> FixedPeriods =
    [
        new(1, new TimeOnly(10, 0), new TimeOnly(10, 50), "第一节"),
        new(2, new TimeOnly(11, 0), new TimeOnly(11, 50), "第二节"),
        new(3, new TimeOnly(12, 10), new TimeOnly(13, 0), "第三节"),
        new(4, new TimeOnly(14, 0), new TimeOnly(14, 50), "第四节"),
        new(5, new TimeOnly(15, 0), new TimeOnly(15, 50), "第五节"),
        new(6, new TimeOnly(16, 10), new TimeOnly(17, 0), "第六节"),
        new(7, new TimeOnly(17, 10), new TimeOnly(18, 0), "第七节"),
    ];

    public static readonly IReadOnlyList<PlanBreakPolicy> FixedBreaks =
    [
        new("short", "课间休息", new TimeOnly(10, 50), new TimeOnly(11, 0)),
        new("long", "大课间", new TimeOnly(11, 50), new TimeOnly(12, 10)),
        new("lunch", "午休时间", new TimeOnly(13, 0), new TimeOnly(14, 0)),
        new("short", "课间休息", new TimeOnly(14, 50), new TimeOnly(15, 0)),
        new("long", "大课间", new TimeOnly(15, 50), new TimeOnly(16, 10)),
        new("short", "课间休息", new TimeOnly(17, 0), new TimeOnly(17, 10)),
    ];

    public static readonly TimeOnly DefaultStartAnchor = FixedPeriods[0].StartsAt;
    public static readonly TimeOnly DefaultLatestEnd = FixedPeriods[^1].EndsAt;
    public static readonly TimeOnly DefaultLunchStart = new(13, 0);
    public static readonly TimeOnly DefaultLunchEnd = new(14, 0);

    /// <summary>2026-12-04: the student cancelled the fixed weekend rest. The embedded V5.0 document
    /// still names Sunday (<c>rest_day_iso_weekday: 7</c>), but the effective policy has no fixed rest
    /// day any more: all seven days may be planned, and a rest day is only ever an explicit per-day
    /// mode (生病/确实没时间), never a hard-coded weekday.</summary>
    public const int NoFixedRestDay = 0;

    private static readonly LaunchSeedStoreCache Cache = new();

    private readonly Dictionary<string, PlanSubjectPolicy> _subjectsById;
    private readonly Dictionary<string, string> _subjectIdByCourseName;
    private readonly Dictionary<string, int> _dayModeMinutes;
    private readonly Dictionary<string, string> _dayModeRules;
    private readonly HashSet<string> _assetIds;
    private readonly List<(DateOnly Start, DateOnly End, IReadOnlyDictionary<string, string> Topics)> _rolling;

    private EffectivePlanPolicy(LaunchPlanDocument document)
    {
        Document = document;
        Version = string.IsNullOrWhiteSpace(document.Version) ? "5.0.0" : document.Version;

        var policy = document.ExecutionPolicy;
        StartAnchor = DefaultStartAnchor;
        LatestEnd = DefaultLatestEnd;
        NormalDayMinutes = DefaultNormalDayMinutes;
        RestDayIsoWeekday = NoFixedRestDay;
        WeeklyMinutes = DefaultWeeklyMinutes;
        HasPersonalCapacity = false;
        DefaultModeId = "normal";

        _dayModeMinutes = new Dictionary<string, int>(StringComparer.Ordinal);
        _dayModeRules = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mode in policy.DayModes)
        {
            if (string.IsNullOrWhiteSpace(mode.Id)) continue;
            _dayModeMinutes[mode.Id] = Math.Max(0, mode.Minutes);
            _dayModeRules[mode.Id] = mode.Rule ?? "";
        }
        // Reduced/minimum/rest remain the student's safety modes. Their minute values are whole
        // 50-minute periods: 3 periods, 1 period, 0 periods. A normal or shift day is 7 periods.
        _dayModeMinutes["normal"] = NormalDayMinutes;
        _dayModeMinutes["reduced"] = ReducedDayMinutes;
        _dayModeMinutes["minimum"] = MinimumDayMinutes;
        _dayModeMinutes["rest"] = 0;
        _dayModeMinutes["shift"] = _dayModeMinutes["normal"];

        _subjectsById = new Dictionary<string, PlanSubjectPolicy>(StringComparer.Ordinal);
        _subjectIdByCourseName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var subject in document.Subjects)
        {
            if (string.IsNullOrWhiteSpace(subject.Id)) continue;
            var courseName = CourseNameFor(subject.Id, subject.Name);
            var policySubject = new PlanSubjectPolicy(
                subject.Id,
                string.IsNullOrWhiteSpace(subject.Name) ? courseName : subject.Name,
                subject.Teacher ?? "",
                subject.Auxiliary ?? [],
                subject.LaunchWeeklyMinutes ?? 0,
                subject.Rules ?? []);
            _subjectsById[subject.Id] = policySubject;
            if (!string.IsNullOrWhiteSpace(policySubject.Name))
                _subjectIdByCourseName[policySubject.Name] = subject.Id;
        }
        // The V4 subject ids chemistry/biology are historical aliases of V5's chem/bio; the course
        // names are identical, so the name map above already covers both.
        foreach (var alias in LegacySubjectAliases)
            if (!_subjectsById.ContainsKey(alias.Key) && _subjectsById.TryGetValue(alias.Value, out var target))
                _subjectsById[alias.Key] = target;

        _assetIds = new HashSet<string>(
            document.ResourceAccess.LaunchAssetLocators.Select(a => a.Id), StringComparer.Ordinal);

        _rolling = [];
        foreach (var target in document.RollingDecemberTargets)
        {
            if (!TryParseDate(target.Start, out var start) || !TryParseDate(target.End, out var end)) continue;
            _rolling.Add((start, end, target.Topics));
        }
        _rolling.Sort((a, b) => a.Start.CompareTo(b.Start));

        CatalogMappings = document.ValidationSummary.CatalogMappings > 0
            ? document.ValidationSummary.CatalogMappings
            : document.Subjects.Sum(s => s.Catalog.Count);
    }

    /// <summary>The historical V4 subject ids that V5 renamed (not new subjects).</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacySubjectAliases =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["chemistry"] = "chem", ["biology"] = "bio" };

    public LaunchPlanDocument Document { get; }
    public string Version { get; }
    public string DefaultModeId { get; }
    public TimeOnly StartAnchor { get; }
    public TimeOnly LatestEnd { get; }
    public int NormalDayMinutes { get; }
    /// <summary>Retained for API compatibility. Fixed policy does not honor legacy overrides.</summary>
    public bool HasPersonalCapacity { get; }
    /// <summary>0 = no fixed rest day (the effective policy since 2026-12-04). Never 1..7: a rest
    /// day is a per-day mode the student chooses, not a weekday rule.</summary>
    public int RestDayIsoWeekday { get; }

    /// <summary>True when the week has no hard-coded rest day (always, in the effective policy).</summary>
    public bool HasFixedRestDay => RestDayIsoWeekday is >= 1 and <= 7;
    public int WeeklyMinutes { get; }
    public IReadOnlyList<PlanPeriodPolicy> Periods => FixedPeriods;
    public IReadOnlyList<PlanBreakPolicy> Breaks => FixedBreaks;
    public PlanBreakPolicy LunchBreak => FixedBreaks.First(b => b.Kind == "lunch");
    public int NormalPeriodCount => PeriodsPerNormalDay;
    /// <summary>How many V5 topic→resource mappings the plan carries (118 in V5.0).</summary>
    public int CatalogMappings { get; }

    /// <summary>The effective plan, loaded once from the embedded document.</summary>
    public static EffectivePlanPolicy Current => Cache.Value;

    /// <summary>The single effective policy for every account. The legacy Settings columns
    /// (10:00–18:00 / 390 / 2730 from V5.3.3–V5.3.8) are deliberately ignored: they are not an
    /// alternate policy and cannot re-enable the old 5-minute-break timetable.</summary>
    public static Task<EffectivePlanPolicy> LoadForUserAsync(
        StudyLifeDb db, int userId, CancellationToken ct = default) => Task.FromResult(Current);

    /// <summary>What the plan *is*, for reports and for the coach prompt.</summary>
    public string Source =>
        $"固定七节作息（2026-12-18 生效）：10:00–18:00，每节 50 分钟，正常日 7 节 / {NormalDayMinutes} 分钟，" +
        $"每周 7 天 / {WeeklyMinutes} 分钟；六科课程体系、教师、资源与教学阶段沿用 V5（version {Version}）。";

    public bool IsRestDate(DateTime date)
    {
        if (!HasFixedRestDay) return false;
        var isoWeekday = ((int)date.DayOfWeek + 6) % 7 + 1;
        return isoWeekday == RestDayIsoWeekday;
    }

    /// <summary>Minutes allowed on one day: the V5 budget of the day's mode (rest = 0).</summary>
    public int BudgetForDate(DateTime date, string? storedMode)
    {
        if (IsRestDate(date)) return 0;
        if (!string.IsNullOrWhiteSpace(storedMode) && _dayModeMinutes.TryGetValue(storedMode, out var minutes))
            return minutes;
        return NormalDayMinutes;
    }

    public int ModeMinutes(string mode) => _dayModeMinutes.GetValueOrDefault(mode, NormalDayMinutes);

    public string ModeRule(string mode) => _dayModeRules.GetValueOrDefault(mode, "");

    /// <summary>Legacy V5 launch-week subject split, retained only as historical context. It does
    /// not allocate the fixed seven-period timetable; live allocation is dynamic per week.</summary>
    public IReadOnlyDictionary<string, int> SubjectMinutesForMode(string? modeId)
    {
        var id = string.IsNullOrWhiteSpace(modeId) ? DefaultModeId : modeId.Trim();
        var mode = Document.Modes.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal))
                   ?? Document.Modes.FirstOrDefault();
        return mode?.SubjectMinutes ?? new Dictionary<string, int>(StringComparer.Ordinal);
    }

    /// <summary>A readable name for a mode id ("launch24" → "启动模式（24 小时/周）").</summary>
    public string ModeName(string? modeId)
    {
        var id = string.IsNullOrWhiteSpace(modeId) ? DefaultModeId : modeId.Trim();
        if (string.Equals(id, "normal", StringComparison.Ordinal) || string.Equals(id, "shift", StringComparison.Ordinal))
            return $"固定七节作息（正常日 {NormalDayMinutes} 分钟 / 7 节）";
        if (string.Equals(id, "reduced", StringComparison.Ordinal))
            return $"固定七节作息（降档 {ReducedDayMinutes} 分钟 / 3 节）";
        if (string.Equals(id, "minimum", StringComparison.Ordinal))
            return $"固定七节作息（保底 {MinimumDayMinutes} 分钟 / 1 节）";
        if (string.Equals(id, "rest", StringComparison.Ordinal))
            return "休息（0 节）";
        var mode = Document.Modes.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal));
        return mode is null ? id : $"{mode.Name}（{mode.WeeklyMinutes / 60} 小时/周）";
    }

    public PlanSubjectPolicy? Subject(string? subjectId)
    {
        if (string.IsNullOrWhiteSpace(subjectId)) return null;
        if (_subjectsById.TryGetValue(subjectId, out var direct)) return direct;
        return LegacySubjectAliases.TryGetValue(subjectId, out var canonical)
            ? _subjectsById.GetValueOrDefault(canonical)
            : null;
    }

    public string? SubjectIdForCourseName(string? courseName)
    {
        var name = (courseName ?? "").Trim();
        return name.Length == 0 ? null : _subjectIdByCourseName.GetValueOrDefault(name);
    }

    /// <summary>V5 subject id → the six course names the calendar uses.</summary>
    public static string CourseNameFor(string subjectId, string? fallbackName = null) =>
        subjectId switch
        {
            "chinese" => "语文",
            "math" => "数学",
            "english" => "英语",
            "physics" => "物理",
            "chem" or "chemistry" => "化学",
            "bio" or "biology" => "生物",
            _ => string.IsNullOrWhiteSpace(fallbackName) ? subjectId : fallbackName,
        };

    /// <summary>The rolling December topic for one subject on one date (null when uncovered).</summary>
    public string? RollingTopicFor(DateTime date, string subjectId)
    {
        var day = DateOnly.FromDateTime(date.Date);
        var canonical = LegacySubjectAliases.GetValueOrDefault(subjectId, subjectId);
        foreach (var (start, end, topics) in _rolling)
            if (day >= start && day <= end)
                return topics.GetValueOrDefault(canonical) ?? topics.GetValueOrDefault(subjectId);
        return null;
    }

    /// <summary>All rolling windows, oldest first (four weeks of December in V5.0).</summary>
    public IReadOnlyList<(DateOnly Start, DateOnly End, IReadOnlyDictionary<string, string> Topics)> RollingTargets => _rolling;

    /// <summary>The last day the V5 rolling topic table covers; after it the plan has no topic
    /// authority and the app must ask instead of reusing the V4 W01–W12 chapter order.</summary>
    public DateOnly? RollingHorizonEnd => _rolling.Count == 0 ? null : _rolling[^1].End;

    /// <summary>
    /// Which source is allowed to say what to study on a date:
    /// <c>v5_rolling</c> (inside the December table), <c>v5_phase</c> (after the horizon: the phase
    /// goal plus subject rules, but the concrete topic needs the user's confirmation),
    /// <c>v4_week</c> (only for dates before the V5 plan starts - history/reference).
    /// </summary>
    public string TopicAuthorityFor(DateTime date)
    {
        var day = DateOnly.FromDateTime(date.Date);
        if (_rolling.Count > 0)
        {
            if (day < _rolling[0].Start) return "v4_week";
            if (RollingHorizonEnd is { } horizon && day <= horizon) return "v5_rolling";
        }
        return "v5_phase";
    }

    /// <summary>True when the V5 table no longer covers the date - callers must not fall back
    /// silently to the V4 weekly chapter goals.</summary>
    public bool IsBeyondRollingHorizon(DateTime date) =>
        RollingHorizonEnd is { } horizon && DateOnly.FromDateTime(date.Date) > horizon;

    /// <summary>The teacher status the document declares (never silently "confirmed").</summary>
    public string TeacherStatusFor(string subjectId) =>
        string.IsNullOrWhiteSpace(Document.Subjects.FirstOrDefault(s =>
            string.Equals(s.Id, LegacySubjectAliases.GetValueOrDefault(subjectId, subjectId), StringComparison.Ordinal))?.TeacherStatus)
            ? "selected_in_discussion"
            : Document.Subjects.First(s =>
                string.Equals(s.Id, LegacySubjectAliases.GetValueOrDefault(subjectId, subjectId), StringComparison.Ordinal))!.TeacherStatus;

    /// <summary>The rolling topic window that covers the date, if any.</summary>
    public (DateOnly Start, DateOnly End, IReadOnlyDictionary<string, string> Topics)? RollingWindowFor(DateTime date)
    {
        var day = DateOnly.FromDateTime(date.Date);
        foreach (var window in _rolling)
            if (day >= window.Start && day <= window.End) return window;
        return null;
    }

    /// <summary>Whether a resource key is one the plan actually knows (17 roots' 44 assets).</summary>
    public bool IsKnownAsset(string? assetKey) =>
        !string.IsNullOrWhiteSpace(assetKey) && _assetIds.Contains(assetKey);

    public IReadOnlyCollection<PlanSubjectPolicy> Subjects => _subjectsById.Values.DistinctBy(s => s.Id).ToList();

    /// <summary>The V5 rules the model must follow, in the document's own words where possible.</summary>
    public IReadOnlyList<string> PolicyRules()
    {
        var slotText = string.Join("；", FixedPeriods.Select(p =>
            $"{p.Label} {p.StartsAt:HH:mm}–{p.EndsAt:HH:mm}"));
        return
        [
            $"当前执行固定七节作息，不是 V1/V5 旧容量：每天 7 节课，每节 50 分钟，每日净学习 {NormalDayMinutes} 分钟，完整自然周 {WeeklyMinutes} 分钟（40 小时 50 分钟）。",
            $"固定课节（北京时间）：{slotText}。",
            "休息时段：普通课间 10:50–11:00、14:50–15:00、17:00–17:10（各 10 分钟）；大课间 11:50–12:10、15:50–16:10（各 20 分钟）；午休 13:00–14:00（60 分钟）。每节课后必须正常下课休息，同科最多连续两节；课间、午休期间禁止安排学习任务，禁止催促补作业、背单词或订正。",
            "10:00 开始上课，18:00 正式放学。18:00 以后不安排任何强制学习任务；不允许为了完成预算自动加课或产生无限累积的学习债务。",
            $"正常日（normal/shift）{NormalDayMinutes} 分钟、7 节；特殊情况可用降档 reduced {ReducedDayMinutes} 分钟（3 节）、保底 minimum {MinimumDayMinutes} 分钟（1 节）、休息 rest 0 分钟；不得把多天预算堆到同一天。",
            $"每周 2450 分钟按七天实际容量分配，周六、周日正常排课；不设固定休息日，只有某天被明确设为休息才不排。",
            "六科都要保留；数学、物理、化学重点补弱。每天七节由系统根据真实进度、薄弱点、逾期情况与阶段目标动态确定科目顺序和加课学科，不写死固定科目顺序。每天至少覆盖六科各一节，余下一节只给数学/物理/化学之一，按学情动态分配。",
            "禁止为了填满时间生成零碎课程；每节恰好 50 分钟，只能落在固定课节时间槽。课程内容超过 50 分钟时，拆成连续的多个课节：保留同一主题、资源与课程目标，视频从上次续播位置继续，下一节先查看上一节的续播位置与卡点；两节之间仍正常下课休息。",
            "上一节未完成仍正常下课，不挤占下一节、课间或午休；未完成内容可依据反馈顺延到后续同科课节，不累积无限债务。",
            "历史参考分只是历史水平，不是当前成绩；目标分是冲刺目标，不是预测；当前水平未知，需要独立检测判断。",
            "化学、生物的历史原始分与赋分口径尚未核实；原始分和赋分分别记录，不互相推算、不混用。",
            "计划中的章节不等于已完成；视频看完不等于掌握，掌握度只来自独立检测（L0–L4）。找不到资料时最多花 3 分钟，改用事先绑定的同科替代资料或同科复测，不编造链接。",
            "排课优先移动或替换已有未完成任务，而不是不断新增；同一天同一科的同一内容不得重复安排，只有明确标记的连续拆分课节可以共享同一专题。",
            "保证充足睡眠，不以缩短睡眠或通宵追进度。每天 18:00 后不排强制学习；如迟起或进度落后，可按实际反馈降档或顺延，不挤占休息。",
            "每周复盘按实际有效学习、独立练习题表现与掌握证据调整；不把计划当完成，不把视频看完当掌握。",
        ];
    }

    private static string FormatHours(int minutes) =>
        (minutes / 60.0).ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>The V5 document still says "不安排周日补债"; the effective policy dropped the fixed
    /// Sunday rule, so that clause is rewritten to the weekday-neutral equivalent before the rule
    /// reaches any prompt.</summary>
    private static string RemoveFixedRestDayRule(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? ""
            : text.Replace("不安排周日补债", "不强制在同一天补齐欠账", StringComparison.Ordinal);

    private static TimeOnly? ParseTime(string? value) =>
        TimeOnly.TryParseExact(value?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : null;

    private static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>Thread-safe memoization of the parsed document (195 KB JSON, parsed once).</summary>
    private sealed class LaunchSeedStoreCache
    {
        private readonly Lazy<EffectivePlanPolicy> _lazy =
            new(() => new EffectivePlanPolicy(LaunchSeedStore.LoadSeed()), LazyThreadSafetyMode.ExecutionAndPublication);

        public EffectivePlanPolicy Value => _lazy.Value;
    }

    /// <summary>V5 subject id → launch-week minutes from the document (for context payloads).</summary>
    public IReadOnlyDictionary<string, int> LaunchWeeklyMinutesBySubject =>
        _subjectsById.Values.DistinctBy(s => s.Id)
            .ToDictionary(s => s.Id, s => s.WeeklyMinutes, StringComparer.Ordinal);

    /// <summary>Set of V5 asset keys the plan knows; used by request-shape tests.</summary>
    public IReadOnlyCollection<string> KnownAssetKeys => _assetIds;
}
