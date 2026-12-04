// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Conservative, deterministic guards for the two prompt builders. Estimates are characters divided
/// by a configured ratio - never a claim about the supplier's tokenizer. A context that cannot be
/// trimmed below its budget is rejected instead of being sent anyway.
/// </summary>
public static class AiRequestBudget
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool TryTrimSchedulingContext(
        string contextJson, int budgetTokens, double charsPerToken, out string trimmed, out int estimatedTokens)
    {
        var maxChars = Math.Max(1000, (int)Math.Floor(budgetTokens * Math.Max(1.0, charsPerToken)));
        estimatedTokens = AiContextOptions.EstimateTokens(contextJson, charsPerToken);
        if (contextJson.Length <= maxChars)
        {
            trimmed = contextJson;
            return true;
        }

        JsonObject? root;
        try { root = JsonNode.Parse(contextJson)?.AsObject(); }
        catch (JsonException) { trimmed = contextJson; return false; }
        if (root is null) { trimmed = contextJson; return false; }

        bool Fits(string json) => json.Length <= maxChars;
        string Rendered() => root.ToJsonString(Json);

        // Whole optional blocks first; the scheduling essentials (plan, learner, calendar, editable
        // tasks, today, real records, teaching summaries) stay as long as possible.
        foreach (var key in new[]
                 {
                     "legacySubjects", "currentWeek", "nextWeek", "topicAuthority", "availability",
                     "last14Days", "recentSummary", "upcomingDayModes", "exams", "rollingTargets",
                 })
        {
            if (root.Remove(key) && Fits(Rendered()))
            {
                trimmed = Rendered();
                estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken);
                return true;
            }
        }

        TrimArray(root["resourceCatalog"]?["assets"], 4);
        TrimArray(root["resourceCatalog"]?["mappings"], 10);
        TrimArray(root["recentRecords"], 12);
        TrimArray(root["overdueOpenSessions"], 4);
        TrimArray(root["editableUpcomingTasks"], 8);
        TrimArray(root["sessionsNext3Days"], 5);
        TrimArray(root["mastery"], 8);
        if (Fits(Rendered()))
        {
            trimmed = Rendered();
            estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken);
            return true;
        }

        foreach (var key in new[] { "resourceCatalog", "recentRecords", "mastery", "calendar" })
        {
            if (root.Remove(key) && Fits(Rendered()))
            {
                trimmed = Rendered();
                estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken);
                return true;
            }
        }

        // Last resort: keep only the blocks a schedule cannot be built without.
        foreach (var key in root.Select(p => p.Key).ToList())
        {
            if (key is "plan" or "program" or "todayPlan" or "teachingSummaries" or "editableUpcomingTasks"
                or "overdueOpenSessions" or "sessionsNext3Days" or "learner" or "calendar") continue;
            root.Remove(key);
            if (Fits(Rendered())) break;
        }
        trimmed = Rendered();
        estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken);
        return Fits(trimmed);
    }

    private static void TrimArray(JsonNode? node, int max)
    {
        if (node is not JsonArray array || array.Count <= max) return;
        while (array.Count > max) array.RemoveAt(array.Count - 1);
    }
}
