// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Services;

namespace StudyLife.Client.Models;

/// <summary>
/// Presentation labels for the finalized StudyOS record surface (simplified Chinese, the
/// product language of the finalized design). All times are shown in Asia/Shanghai regardless of
/// the browser's own time zone, matching the server's study-day grouping.
/// </summary>
public static class FeedbackLabels
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private static readonly string[] Weekdays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    public static DateTimeOffset Beijing(DateTimeOffset instant) => instant.ToOffset(BeijingOffset);
    public static DateTimeOffset Beijing(DateTime localWall) => new(DateTime.SpecifyKind(localWall, DateTimeKind.Unspecified), BeijingOffset);

    public static string Time(DateTimeOffset instant) => LocalDate.Time(Beijing(instant).DateTime);
    public static string Time(DateTime localWall) => LocalDate.Time(localWall);

    public static string DateLong(DateOnly date) =>
        $"{date.Month} 月 {date.Day} 日 {Weekday(date)}";

    public static string DateShort(DateOnly date) =>
        $"{date.Month}.{date.Day}";

    public static string Weekday(DateOnly date) => Weekdays[(int)date.DayOfWeek];

    public static string WeekdayShort(DateOnly date) => Weekdays[(int)date.DayOfWeek].Substring(1);

    public static string MonthLabel(DateOnly month) =>
        $"{month.Year} 年 {month.Month} 月";

    public static string SubjectName(string? subjectId)
    {
        if (string.IsNullOrWhiteSpace(subjectId)) return "未知学科";
        var id = subjectId.Trim();
        return id.ToLowerInvariant() switch
        {
            "chinese" or "语文" or "yuwen" => "语文",
            "math" or "maths" or "mathematics" or "数学" or "shuxue" => "数学",
            "english" or "英语" or "yingyu" => "英语",
            "physics" or "phys" or "物理" or "wuli" => "物理",
            "chemistry" or "chem" or "化学" or "huaxue" => "化学",
            "biology" or "bio" or "生物" or "shengwu" => "生物",
            _ => id,
        };
    }

    /// <summary>Subject colour used only as a quiet dot/tint on the record page.</summary>
    public static string SubjectColor(string? subjectId) => subjectId?.Trim().ToLowerInvariant() switch
    {
        "chinese" or "语文" or "yuwen" => "#8a5a44",
        "math" or "maths" or "mathematics" or "数学" or "shuxue" => "#b5432c",
        "english" or "英语" or "yingyu" => "#4c6b8a",
        "physics" or "phys" or "物理" or "wuli" => "#4f6b5b",
        "chemistry" or "chem" or "化学" or "huaxue" => "#8a6a3b",
        "biology" or "bio" or "生物" or "shengwu" => "#5b7a52",
        _ => "#8a8172",
    };

    /// <summary>State chip of one unified lesson view. Unknown minutes never become 0.</summary>
    public static string StateLabel(int state, int? confirmedMinutes, bool withdrawn = false)
    {
        var text = state switch
        {
            FeedbackStates.Unregistered => "未登记",
            FeedbackStates.Timed => "仅计时 · 未登记",
            FeedbackStates.NotStudied => "没学 · 0 分钟",
            FeedbackStates.WholeSession => $"整节 · {confirmedMinutes ?? 0} 分钟",
            FeedbackStates.Partial => $"部分学习 · {confirmedMinutes ?? 0} 分钟",
            FeedbackStates.LegacyRecorded => $"旧记录 · {confirmedMinutes ?? 0} 分钟",
            _ => "未登记",
        };
        return withdrawn ? "已撤课 · " + text : text;
    }

    public static string StateLabel(FeedbackLessonViewDto view) =>
        StateLabel(view.State, view.ConfirmedMinutes, view.Lesson.IsWithdrawn);

    public static string StateKind(int state) => state switch
    {
        FeedbackStates.Timed => "timed",
        FeedbackStates.NotStudied => "zero",
        FeedbackStates.WholeSession => "whole",
        FeedbackStates.Partial => "partial",
        FeedbackStates.LegacyRecorded => "legacy",
        _ => "unknown",
    };

    public static string SourceLabel(string? source) => source switch
    {
        "merged" => "新登记（含旧记录补充）",
        "legacy" => "旧记录",
        "new" => "新登记",
        _ => "没有记录",
    };

    public static string SelfFeedbackLabel(string? value) => value switch
    {
        "mastered" => "掌握",
        "shaky" => "有点不稳",
        "not_understood" => "没听懂",
        _ => "",
    };

    /// <summary>Compact minutes: "35 分钟", "1 小时", "2 小时 15 分".</summary>
    public static string Minutes(int minutes)
    {
        if (minutes < 0) minutes = 0;
        if (minutes < 60) return $"{minutes} 分钟";
        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0 ? $"{hours} 小时" : $"{hours} 小时 {rest} 分";
    }

    /// <summary>Big hero total: "未登记" when nothing has been confirmed in the range (not "0").</summary>
    public static string HeroTotal(int recordCount, int confirmedMinutes) =>
        recordCount == 0 ? "未登记" : Minutes(confirmedMinutes);

    public static string Resume(int? seconds) =>
        seconds is { } s && s > 0 ? FeedbackFormModel.FormatDuration(s) : "";

    public static string ReceiptLabel(int outcome) => outcome switch
    {
        FeedbackOutcomes.Saved => "已保存",
        FeedbackOutcomes.Corrected => "已更正",
        FeedbackOutcomes.Duplicate => "内容未变化，未重复计数",
        FeedbackOutcomes.ReplayedAfterFailure => "已回查确认保存",
        _ => "已保存",
    };

    /// <summary>Client-side error text for the protocol error codes that the user can act on.</summary>
    public static string ErrorText(string code) => code switch
    {
        "revision_conflict" => "记录已在别处更新，请先载入最新内容再决定是否更正。",
        "already_registered" => "该课次已有记录，请带上当前版本号明确更正。",
        "lesson_withdrawn" => "这节课已撤课；已有记录保留，但不再接受新的登记。",
        "lesson_not_found" => "找不到这个原课次，未写入任何记录。",
        "account_mismatch" => "当前登录账号与提交账号不一致，未写入任何记录。",
        "submission_reused" => "本次提交编号已被用于其他内容，请重新保存。",
        "correct_exceeds_total" => "正确数不能超过总数。",
        "minutes_invalid" => "实际分钟必须在 1 到 1440 之间。",
        "minutes_required" => "部分学习需要填写实际分钟。",
        "raw_score_invalid" => "原始分需要在 0 到 750 之间。",
        "self_feedback_invalid" => "自评选项不合法。",
        "self_note_too_long" => "备注最多 500 个字符。",
        "blocker_too_long" => "卡点最多 500 个字符。",
        "resume_invalid" => "续播位置需要在 0 到 24 小时之间。",
        "save_result_unknown" => "保存结果尚未确认。请用同一提交编号重试，系统会回查而不会重复计数。",
        _ => "保存没有成功，请检查填写内容后重试。",
    };
}
