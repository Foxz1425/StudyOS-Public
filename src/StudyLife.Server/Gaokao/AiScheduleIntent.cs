// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Decides whether a head-coach message really asks for a timetable change. The client already has
/// an explicit "同时给出排课建议" switch, but a switch that stays on turns every ordinary question
/// ("我最近好累""数学怎么提分") into a meaningless proposal - the V5.3 defect. This gate is a second,
/// deterministic signal: without an explicit scheduling verb (or a concrete date + planning
/// question), the message is answered as a normal consultation and no change set is created.
///
/// Deliberately conservative: a false negative only means the student is asked to say "帮我调整课表"
/// explicitly, while a false positive would create a proposal nobody asked for.
/// </summary>
public static class AiScheduleIntent
{
    private static readonly string[] SchedulingVerbs =
    [
        "排课", "课表", "日程", "时间表", "调课", "调整", "调到", "改到", "换到", "挪到", "挪一下",
        "移到", "排到", "排进", "提前", "推迟", "延后", "顺延", "补课", "补上", "补回", "取消", "删掉", "删除",
        "替换", "加成", "加上", "加一节", "加个", "增加", "重排", "重新排", "怎么排", "排一下",
        "安排一下", "帮我安排", "重新安排", "调整一下", "改一下", "换一下",
    ];

    private static readonly Regex DateOrTimeWords = new(
        @"(今天|明天|后天|大后天|今晚|明晚|今早|明早|上午|下午|晚上|中午|本周|这周|下周|下个?星期|周末" +
        @"|周[一二三四五六日天]|星期[一二三四五六日天]" +
        @"|\d{1,2}\s*月\s*\d{1,2}\s*[日号]|\d{1,2}:\d{2}|[一二三四五六七八九十\d]{1,2}\s*[点時时])",
        RegexOptions.Compiled);

    private static readonly Regex PlanningQuestion = new(
        @"(学什么|学哪|怎么学|做什么|做哪|怎么安排|如何安排|几点|多久|多少分钟|排什么|从哪开始)",
        RegexOptions.Compiled);

    /// <summary>"排一节课" / "再排两节" - a bare "排" plus a counter and 课/节 is a scheduling
    /// request even though it does not contain the word 排课.</summary>
    private static readonly Regex ScheduleSlotRequest = new(
        @"(排|加|补)\s*[一二两三四五六七八九十\d]{0,2}\s*[节课]",
        RegexOptions.Compiled);

    public static bool HasExplicitIntent(string? message)
    {
        var text = (message ?? "").Trim();
        if (text.Length == 0) return false;
        if (SchedulingVerbs.Any(verb => text.Contains(verb, StringComparison.Ordinal))) return true;
        if (ScheduleSlotRequest.IsMatch(text)) return true;
        return DateOrTimeWords.IsMatch(text) && PlanningQuestion.IsMatch(text);
    }
}
