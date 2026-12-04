// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.RegularExpressions;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// The last deterministic step before a model answer reaches the student: internal identifiers and
/// English enums are replaced with natural Chinese, JSON dumps are removed, and the result is
/// whitespace-normalised. The model still receives machine ids in the context (it needs them to
/// address tasks and resources), but those ids are an implementation detail of the prompt - the
/// student must never be shown "taskKey v4-launch-2026-12-05-02", "selfFeedback: shaky" or a raw
/// JSON blob.
///
/// This is intentionally a table-driven rewrite, not a language model: same input, same output,
/// testable, and it cannot invent a new claim.
/// </summary>
public static class AiUserFacingText
{
    private const string PlaceholderTask = "原有任务";
    private const string PlaceholderMapping = "相关专题";

    /// <summary>
    /// A code is rewritten only where it is unmistakably machine output: quoted, assigned with
    /// ":"/"=", or after the Chinese copula "是". English teaching content ("Write a summary",
    /// "Let's practice", "The subject is math") therefore stays untouched - an English teacher must
    /// be able to teach the word "practice" without the app turning it into 练习.
    /// </summary>
    private static Regex CodePattern(string code)
    {
        var escaped = Regex.Escape(code);
        return new Regex(
            $@"(?:(?<=[""']\s{{0,2}})|(?<=[:=：＝]\s{{0,2}})|(?<=是\s{{0,2}})){escaped}(?![A-Za-z0-9_\-])" +
            $@"|(?<![A-Za-z0-9_\-]){escaped}(?=[""'])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    private static readonly (Regex Pattern, string Chinese)[] CodeRewrites =
        AiLabels.LeakableCodes()
            .OrderByDescending(c => c.Code.Length)
            .Select(c => (Pattern: CodePattern(c.Code), c.Chinese))
            .ToArray();

    /// <summary>Field names are rewritten when they appear as a key ("taskKey":) or in the common
    /// echo forms "selfFeedback=shaky" / "selfFeedback 是 …".</summary>
    private static Regex FieldPattern(string name) => new(
        $@"(?<![A-Za-z0-9_\-]){Regex.Escape(name)}(?=\s*(?:[""']?\s*[:=：]|是))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static (Regex Pattern, string Replacement)[] FieldNamesOf(params (string Name, string Chinese)[] fields) =>
        fields.Select(f => (Pattern: FieldPattern(f.Name), Replacement: f.Chinese)).ToArray();

    private static readonly (Regex Pattern, string Replacement)[] FieldNames = FieldNamesOf(
        ("taskKey", "任务编号"),
        ("clientMessageId", "消息编号"),
        ("sessionId", "课表编号"),
        ("selfFeedback", "我的自述"),
        ("selfNote", "我的备注"),
        ("videoResumeSeconds", "视频续播位置"),
        ("blockedReason", "不可调整原因"),
        ("masterySuggestions", "掌握度建议"),
        ("requestSchedule", "排课请求"),
        ("binding", "绑定状态"),
        ("evidence", "核对依据"),
        ("subject", "科目"),
        ("session", "任务"),
        ("summary", "摘要"),
        ("warning", "提醒"),
        ("reply", "回答"));

    private static readonly (Regex Pattern, string Replacement)[] ValueFixes =
    [
        (new(@"masteryUnknown\s*[=:]\s*true", RegexOptions.IgnoreCase | RegexOptions.Compiled), "还没有独立检测"),
        (new(@"masteryUnknown\s*[=:]\s*false", RegexOptions.IgnoreCase | RegexOptions.Compiled), "已有独立检测记录"),
        (new(@"\b(?:[a-z0-9]+-launch-\d{4}-\d{2}-\d{2}-\d{2}|ai-\d+-\d+)\b", RegexOptions.Compiled), PlaceholderTask),
        (new(@"\b[a-z][a-z0-9]*-map-\d{1,3}\b", RegexOptions.Compiled), PlaceholderMapping),
    ];

    private static readonly Regex FencedBlock = new(@"```[^\r\n]*\r?\n([\s\S]*?)```", RegexOptions.Compiled);
    private static readonly Regex JsonLookingKeyLine = new(@"^\s*""[^""]{1,60}""\s*:", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex JsonPropertyLine = new(@"^\s*""[^""]{1,80}""\s*:.*,?\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex JsonBraceLine = new(@"^\s*[\[\]{}],?\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex SpacesBeforePunctuation = new(@"[ \t]+([，。；：、！？）】」])", RegexOptions.Compiled);
    private static readonly Regex ManyNewlines = new(@"(\r?\n){3,}", RegexOptions.Compiled);

    /// <summary>Only a fenced block that is really a structured dump (JSON object/array, or two or
    /// more JSON-looking key lines) is removed. A fenced block of legitimate teaching content - an
    /// English example, a formula, a table, a proof - is kept verbatim.</summary>
    private static string StripStructuredFence(Match match)
    {
        var body = match.Groups[1].Value.Trim();
        if (body.Length == 0) return "";
        if (body[0] is '{' or '[') return "";
        return JsonLookingKeyLine.Matches(body).Count >= 2 ? "" : match.Value;
    }

    /// <summary>Cleans a model-authored, user-visible text. <paramref name="knownKeys"/> maps
    /// additional context ids (e.g. resource keys that really appeared in this turn) to the wording
    /// the student should see instead.</summary>
    public static string Clean(string? text, IReadOnlyDictionary<string, string>? knownKeys = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var value = text.Trim();
        value = TryUnwrapJsonReply(value) ?? value;
        value = FencedBlock.Replace(value, StripStructuredFence);
        value = JsonPropertyLine.Replace(value, "");
        value = JsonBraceLine.Replace(value, "");

        if (knownKeys is { Count: > 0 })
        {
            foreach (var (key, label) in knownKeys
                         .Where(kv => kv.Key.Length >= 3 && !string.IsNullOrWhiteSpace(kv.Value))
                         .OrderByDescending(kv => kv.Key.Length))
                value = value.Replace(key, label, StringComparison.Ordinal);
        }

        foreach (var (pattern, replacement) in ValueFixes)
            value = pattern.Replace(value, replacement);
        foreach (var (pattern, chinese) in CodeRewrites)
            value = pattern.Replace(value, chinese);
        foreach (var (pattern, replacement) in FieldNames)
            value = pattern.Replace(value, replacement);

        value = SpacesBeforePunctuation.Replace(value, "$1");
        value = ManyNewlines.Replace(value, "\n\n");
        value = string.Join('\n', value.Split('\n').Select(line => line.TrimEnd()));
        return value.Trim();
    }

    /// <summary>A JSON answer (schedule turn) may be stored verbatim; only its human "reply" field
    /// belongs in the transcript. Returns null when the text is not such an object.</summary>
    private static string? TryUnwrapJsonReply(string value)
    {
        var start = value.IndexOf('{');
        var end = value.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(value[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "reply", "answer", "message" })
            {
                if (doc.RootElement.TryGetProperty(name, out var element)
                    && element.ValueKind == JsonValueKind.String
                    && element.GetString() is { Length: > 0 } reply)
                    return reply.Trim();
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
