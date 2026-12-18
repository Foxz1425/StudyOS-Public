// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;

namespace StudyLife.Shared.CoreOnly;

public sealed record ReminderText(
    string Title,
    string ShortText,
    string Body,
    string? FirstStep);

/// <summary>
/// Deterministic notification text from D2 facts only: no AI, no invented steps, no mastery or
/// completion claims. Title begins with the subject and the first real step (falling back to the
/// topic, then leaving the step empty). The full action text is carried separately so a surface can
/// show it again after the short title was clipped.
/// </summary>
public static class ReminderTextBuilder
{
    public const int TitleStepMaxRunes = 18;

    public static ReminderText Build(
        ReminderEventType type,
        ClassOccurrence target,
        ClassOccurrence? endingClass = null,
        ClassOccurrence? nextClass = null,
        int leadMinutes = 0,
        bool isDismissal = false,
        DateTimeOffset? lunchEndsAt = null)
    {
        var step = ExtractFirstStep(target.ActionText, target.Topic);
        var title = string.IsNullOrEmpty(step)
            ? target.Subject
            : $"{target.Subject} · {ClipRunes(step, TitleStepMaxRunes)}";
        var range = FormatRange(target);
        var nextClause = nextClass is null
            ? null
            : $"下一课：{nextClass.Subject} {FormatNextClass(target, nextClass)}"
              + BreakClause(target, nextClass) + "。";

        string shortText;
        string body;
        switch (type)
        {
            case ReminderEventType.Preparation:
                shortText = $"预备：{target.Subject} {ClassroomTime.FormatClock(target.StartsAt)} 上课";
                body = $"{range} 上课，还有 {leadMinutes} 分钟。{nextClause ?? "下课后可登记实际学习情况。"}";
                break;
            case ReminderEventType.ClassStart:
                shortText = $"上课：{target.Subject} {range}";
                body = $"{range} 上课。{nextClause ?? "下课后可登记实际学习情况。"}";
                break;
            case ReminderEventType.WrapUp:
                shortText = $"收尾：{target.Subject} {ClassroomTime.FormatClock(target.EndsAt)} 下课";
                body = $"{range} 上课，还有 {leadMinutes} 分钟下课。{nextClause ?? "下课后可登记实际学习情况。"}";
                break;
            case ReminderEventType.ClassEnd:
                shortText = $"下课：{target.Subject} {ClassroomTime.FormatClock(target.EndsAt)}"
                    + (isDismissal ? " · 放学" : string.Empty);
                body = $"{range} 上课，已下课。"
                    + (isDismissal ? "放学。" : string.Empty)
                    + (nextClause ?? (isDismissal ? "今天课程结束。" : "可登记实际学习情况。"));
                break;
            case ReminderEventType.ClassEndAndStart when endingClass is not null:
                shortText = $"换课：{endingClass.Subject} 下课 → {target.Subject} "
                    + $"{ClassroomTime.FormatClock(target.StartsAt)} 上课";
                body = $"{FormatRange(endingClass)} {endingClass.Subject} 下课；"
                    + $"{range} {target.Subject} 上课。"
                    + (isDismissal ? "放学。" : string.Empty)
                    + (nextClause ?? "可登记实际学习情况。");
                break;
            case ReminderEventType.LunchEnd:
                var lunchClock = lunchEndsAt is null
                    ? "--:--"
                    : ClassroomTime.FormatClock(lunchEndsAt.Value);
                shortText = $"午休结束：下一课 {target.Subject} {ClassroomTime.FormatClock(target.StartsAt)}";
                body = $"午休 {lunchClock} 结束。下一课：{target.Subject} {range} 上课。";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(type));
        }

        return new ReminderText(title, shortText, body, step);
    }

    /// <summary>
    /// Uses the first real sentence/clause of the stored action text (same separators as the
    /// existing StudyLaunchService.FirstActionFor). Missing action text falls back to the topic;
    /// missing both returns null and never invents a step.
    /// </summary>
    public static string? ExtractFirstStep(string? actionText, string? topic)
    {
        if (!string.IsNullOrWhiteSpace(actionText))
        {
            var first = actionText
                .Split(['。', '；', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first)) return first;
        }
        return string.IsNullOrWhiteSpace(topic) ? null : topic.Trim();
    }

    public static string ClipRunes(string value, int maxRunes)
    {
        if (maxRunes <= 0) return string.Empty;
        var runes = value.EnumerateRunes().ToList();
        if (runes.Count <= maxRunes) return value;
        var builder = new StringBuilder();
        for (var i = 0; i < maxRunes; i++) builder.Append(runes[i].ToString());
        return builder.Append('…').ToString();
    }

    private static string FormatRange(ClassOccurrence item)
    {
        var start = ClassroomTime.ToShanghai(item.StartsAt);
        var end = ClassroomTime.ToShanghai(item.EndsAt);
        return start.Date == end.Date
            ? $"{start:HH:mm}–{end:HH:mm}"
            : $"{start:MM-dd HH:mm}–{end:MM-dd HH:mm}";
    }

    private static string FormatNextClass(ClassOccurrence target, ClassOccurrence next)
    {
        var referenceDate = ClassroomTime.ShanghaiDate(target.EndsAt);
        return ClassroomTime.ShanghaiDate(next.StartsAt) == referenceDate
            ? ClassroomTime.FormatClock(next.StartsAt)
            : ClassroomTime.FormatDateTime(next.StartsAt);
    }

    /// <summary>Break words come from the real gap between two lessons; no hard-coded remainder.</summary>
    private static string BreakClause(ClassOccurrence ending, ClassOccurrence next)
    {
        if (ClassroomTime.ShanghaiDate(ending.EndsAt) != ClassroomTime.ShanghaiDate(next.StartsAt))
            return "";
        var minutes = (int)Math.Round((next.StartsAt - ending.EndsAt).TotalMinutes,
            MidpointRounding.AwayFromZero);
        if (minutes <= 0) return "";
        if (minutes >= 45)
            return $"（午休 {minutes} 分钟）";
        if (minutes >= 20)
            return $"（大课间 {minutes} 分钟）";
        if (minutes == 10)
            return "（课间休息 10 分钟）";
        return "";
    }
}
