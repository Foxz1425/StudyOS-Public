// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Natural Chinese wording for the internal codes the AI works with (subject ids, feedback enums,
/// task types, resource states, change actions, day modes). Two consumers: the context builders
/// (so the model sees Chinese instead of internal codes where possible) and
/// <see cref="AiUserFacingText"/> (so a model that echoes a code still produces a Chinese reply).
/// One table, so the coach prompt, the proposal preview and the stored reply cannot disagree.
/// </summary>
public static class AiLabels
{
    /// <summary>The six subjects in the plan's own teaching order.</summary>
    public static readonly IReadOnlyList<string> SubjectOrder =
        ["chinese", "math", "english", "physics", "chem", "bio"];

    private static readonly Dictionary<string, string> SubjectNames = new(StringComparer.Ordinal)
    {
        ["chinese"] = "语文",
        ["math"] = "数学",
        ["english"] = "英语",
        ["physics"] = "物理",
        ["chem"] = "化学",
        ["chemistry"] = "化学",
        ["bio"] = "生物",
        ["biology"] = "生物",
    };

    private static readonly Dictionary<string, string> FeedbackNames = new(StringComparer.Ordinal)
    {
        ["mastered"] = "掌握了",
        ["shaky"] = "还不熟练",
        ["not_understood"] = "没学懂",
    };

    private static readonly Dictionary<string, string> TaskTypeNames = new(StringComparer.Ordinal)
    {
        ["video"] = "看课",
        ["independent_practice"] = "独立练习",
        ["review"] = "复习",
        ["test"] = "检测",
        ["vocabulary"] = "词汇",
        ["reading"] = "阅读",
        ["diagnose"] = "诊断",
        ["diagnose_then_learn"] = "先诊断再学",
        ["practice"] = "练习",
        ["practice_then_learn"] = "先练再学",
        ["recall"] = "回顾默写",
        ["paper"] = "整卷",
    };

    private static readonly Dictionary<string, string> DayModeNames = new(StringComparer.Ordinal)
    {
        ["normal"] = "正常日",
        ["reduced"] = "降档日",
        ["minimum"] = "保底日",
        ["rest"] = "休息日",
        ["shift"] = "整体后移",
    };

    private static readonly Dictionary<string, string> RoleNames = new(StringComparer.Ordinal)
    {
        ["primary"] = "先打开",
        ["after_attempt"] = "作答后解锁",
        ["fallback"] = "备用",
    };

    private static readonly Dictionary<string, string> BindingNames = new(StringComparer.Ordinal)
    {
        ["verified"] = "已绑定",
        ["bound"] = "已绑定",
        ["folder"] = "仅文件夹入口",
        ["missing"] = "文件不存在",
        ["unbound"] = "待绑定",
    };

    private static readonly Dictionary<string, string> EvidenceNames = new(StringComparer.Ordinal)
    {
        ["visible_label"] = "文件名来自截图",
        ["topic_only"] = "仅核对到专题名",
        ["folder_visible_children_user_confirmed"] = "目录下文件已由你确认",
        ["folder_visible_children_unconfirmed"] = "目录下文件尚未确认",
        ["video_not_seen"] = "视频未核对",
        ["not_seen"] = "未见实物",
    };

    private static readonly Dictionary<string, string> ActionNames = new(StringComparer.Ordinal)
    {
        ["add"] = "新增",
        ["replace"] = "替换",
        ["defer"] = "顺延",
    };

    private static readonly Dictionary<string, string> StatusNames = new(StringComparer.Ordinal)
    {
        ["unassessed"] = "尚未检测",
        ["L0"] = "L0（未入门）",
        ["L1"] = "L1（能看懂）",
        ["L2"] = "L2（能模仿）",
        ["L3"] = "L3（能独立完成）",
        ["L4"] = "L4（稳定迁移）",
        ["processing"] = "处理中",
        ["completed"] = "已完成",
        ["failed"] = "失败",
        ["draft"] = "草稿",
        ["applied"] = "已应用",
        ["rolled_back"] = "已撤销",
        ["ai"] = "AI 摘要",
        ["fallback"] = "仅确定性摘要",
    };

    public static string SubjectName(string? subjectId) =>
        SubjectNames.GetValueOrDefault((subjectId ?? "").Trim(), subjectId ?? "");

    public static string? SubjectIdForName(string? courseName)
    {
        var name = (courseName ?? "").Trim();
        if (name.Length == 0) return null;
        foreach (var (id, display) in SubjectNames)
            if (string.Equals(display, name, StringComparison.Ordinal)) return id;
        return null;
    }

    public static string Feedback(string? value) =>
        FeedbackNames.GetValueOrDefault((value ?? "").Trim(), "");

    public static string TaskType(string? value) =>
        TaskTypeNames.GetValueOrDefault((value ?? "").Trim(), value ?? "");

    public static string DayMode(string? value) =>
        DayModeNames.GetValueOrDefault((value ?? "").Trim(), value ?? "");

    public static string Role(string? value) =>
        RoleNames.GetValueOrDefault((value ?? "").Trim(), value ?? "");

    public static string Binding(string? value) =>
        BindingNames.GetValueOrDefault((value ?? "").Trim(), value ?? "待核实");

    public static string Evidence(string? value) =>
        EvidenceNames.GetValueOrDefault((value ?? "").Trim(), value ?? "");

    public static string Action(string? value) =>
        ActionNames.GetValueOrDefault((value ?? "").Trim(), value ?? "");

    public static string Status(string? value) =>
        StatusNames.GetValueOrDefault((value ?? "").Trim(), value ?? "");

    /// <summary>Every machine code that may leak into prose, paired with its Chinese wording.</summary>
    public static IReadOnlyList<(string Code, string Chinese)> LeakableCodes()
    {
        var result = new List<(string, string)>();
        foreach (var (id, name) in SubjectNames)
            if (id is "chinese" or "math" or "english" or "physics" or "chem" or "bio")
                result.Add((id, name));
        foreach (var (code, name) in FeedbackNames) result.Add((code, name));
        foreach (var (code, name) in TaskTypeNames) result.Add((code, name));
        foreach (var (code, name) in BindingNames) result.Add((code, name));
        foreach (var (code, name) in EvidenceNames) result.Add((code, name));
        foreach (var (code, name) in RoleNames) result.Add((code, name));
        foreach (var (code, name) in ActionNames) result.Add((code, name));
        return result;
    }
}
