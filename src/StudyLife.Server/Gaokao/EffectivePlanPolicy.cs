// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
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

/// <summary>
/// The single source of truth for the *currently effective* study plan, derived from the embedded
/// plan document (studyos-demo-plan-v5.json).
///
/// Why this class exists (V5.1 audit findings): before it, the AI coach and the deterministic
/// schedule validator both read V1 leftovers - <c>Settings.StudyWindowStartHour/EndHour</c>
/// (08:00–21:00, the old morning timetable) for the study window, a hard-coded 480-minute daily
/// cap, and <c>PlanSubjects.TeacherMain</c> for the teacher. Reading the window, the day budgets,
/// the teachers and the topic table from one place keeps the coach, the validator and the day view
/// from disagreeing again.
///
/// The document itself stays the *source* only: real state (what was actually studied) is always
/// read from the database. The shipped document is fictional demo data; its time anchors are read
/// from the document, so replacing the document needs no code change.
/// </summary>
public sealed class EffectivePlanPolicy
{
    /// <summary>A hard ceiling the model may never cross when the document names none.</summary>
    public static readonly TimeOnly DefaultLatestEnd = new(22, 30);

    /// <summary>The fallback start anchor when the document names none.</summary>
    public static readonly TimeOnly DefaultStartAnchor = new(14, 30);

    public const int DefaultNormalDayMinutes = 240;
    public const int DefaultWeeklyMinutes = 1440;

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
        StartAnchor = ParseTime(policy.StartAnchorTime) ?? ParseTime(policy.StartAnchor) ?? DefaultStartAnchor;
        NormalDayMinutes = policy.NormalDayMinutes > 0 ? policy.NormalDayMinutes : DefaultNormalDayMinutes;
        RestDayIsoWeekday = NoFixedRestDay;
        WeeklyMinutes = document.Template.WeeklyMinutes > 0
            ? document.Template.WeeklyMinutes
            : (document.Modes.FirstOrDefault(m => m.Id == document.DefaultMode)?.WeeklyMinutes ?? DefaultWeeklyMinutes);
        DefaultModeId = string.IsNullOrWhiteSpace(document.DefaultMode)
            ? (document.Modes.FirstOrDefault()?.Id ?? "launch24")
            : document.DefaultMode;

        _dayModeMinutes = new Dictionary<string, int>(StringComparer.Ordinal);
        _dayModeRules = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mode in policy.DayModes)
        {
            if (string.IsNullOrWhiteSpace(mode.Id)) continue;
            _dayModeMinutes[mode.Id] = Math.Max(0, mode.Minutes);
            _dayModeRules[mode.Id] = mode.Rule ?? "";
        }
        // The day view knows exactly these five modes; the document defines four budgets. "shift"
        // keeps the normal budget (it only moves the tasks later).
        if (!_dayModeMinutes.ContainsKey("normal")) _dayModeMinutes["normal"] = NormalDayMinutes;
        if (!_dayModeMinutes.ContainsKey("reduced")) _dayModeMinutes["reduced"] = 120;
        if (!_dayModeMinutes.ContainsKey("minimum")) _dayModeMinutes["minimum"] = 60;
        if (!_dayModeMinutes.ContainsKey("rest")) _dayModeMinutes["rest"] = 0;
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
    public TimeOnly LatestEnd { get; } = DefaultLatestEnd;
    public int NormalDayMinutes { get; }
    /// <summary>0 = no fixed rest day (the effective policy since 2026-12-04). Never 1..7: a rest
    /// day is a per-day mode the student chooses, not a weekday rule.</summary>
    public int RestDayIsoWeekday { get; }

    /// <summary>True when the week has no hard-coded rest day (always, in the effective policy).</summary>
    public bool HasFixedRestDay => RestDayIsoWeekday is >= 1 and <= 7;
    public int WeeklyMinutes { get; }
    /// <summary>How many V5 topic→resource mappings the plan carries (118 in V5.0).</summary>
    public int CatalogMappings { get; }

    /// <summary>The effective plan, loaded once from the embedded document.</summary>
    public static EffectivePlanPolicy Current => Cache.Value;

    /// <summary>What the plan *is*, for reports and for the coach prompt.</summary>
    public string Source =>
        $"内置示例计划（studyos-demo-plan-v5.json, version {Version}）；" +
        "时间窗、每日预算、教师与专题表都以该文档为准，文档缺失时回退到 V1 的旧设置。";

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

    /// <summary>The per-subject minute split of a mode (launch24: math 420, physics 280, ...).</summary>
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
        var policy = Document.ExecutionPolicy;
        var rules = new List<string>
        {
            $"当前生效的是内置示例计划（版本 {Version}），不是 V1：默认 {StartAnchor:HH:mm} 开始，{StartAnchor:HH:mm} 之前不主动安排，{LatestEnd:HH:mm} 之后不安排任何强制学习。",
            $"正常日有效学习预算 {NormalDayMinutes} 分钟；降档 120 分钟；保底 60 分钟；休息 0 分钟。不得把多天预算堆到同一天。",
            $"当前模式是每周 {WeeklyMinutes} 分钟，按七天实际容量分配；不设固定休息日，周六、周日都可以正常安排；" +
            "更高档位必须在预览中由学生确认后才能使用。",
            "历史参考分只是历史水平，不是当前成绩；目标分是冲刺目标，不是预测；当前水平未知，需要独立检测判断。",
            "原始分与赋分口径未确认时分别记录，不互相推算、不混用。",
            "计划中的章节不等于已完成；视频看完不等于掌握，掌握度只来自独立检测（L0–L4）。",
            "找不到资料时最多花 3 分钟，改用事先绑定的同科替代资料或同科复测，不延长翻找，不编造链接。",
            "排课优先移动或替换已有未完成任务，而不是不断新增；同一天同一科的同一内容不得重复安排。",
        };
        void Add(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) rules.Add(text.Trim());
        }
        Add(policy.Sleep);
        Add(policy.LateStart);
        Add(RemoveFixedRestDayRule(policy.MissedTasks));
        Add("未完成不等于失败：可顺延到之后的时间，或用同科更低优先级内容替换；不累积无限债务，也不强制在同一天补齐。");
        Add(policy.SchoolDays);
        Add(policy.Mastery);
        Add(policy.Resources);
        Add(policy.ProgressRules);
        return rules;
    }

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
