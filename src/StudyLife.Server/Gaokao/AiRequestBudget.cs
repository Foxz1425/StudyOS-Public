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

        JsonObject? root;
        try { root = JsonNode.Parse(contextJson)?.AsObject(); }
        catch (JsonException) { trimmed = contextJson; return false; }
        if (root is null) { trimmed = contextJson; return false; }

        bool Fits(string json) => json.Length <= maxChars;

        string Render() => root.ToJsonString(Json);

        // The large resource catalogue and summaries are useful references, not scheduling
        // authority. Shrink them first instead of dropping rollingTargets/topicAuthority/calendar:
        // the V5.3.1 ordering hid the authoritative topics from the model at exactly this data size.
        TrimArray(root["resourceCatalog"]?["assets"], 12);
        TrimArray(root["resourceCatalog"]?["mappings"], 24);
        TrimArray(root["teachingSummaries"], 4);
        if (Fits(Render())) { trimmed = Render(); estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken); return true; }

        // Whole optional blocks next. These never decide whether a date is legal or what the
        // student has really studied; the essential scheduling blocks stay intact.
        foreach (var key in new[]
                 {
                     "legacySubjects", "pendingVerification", "exams", "last14Days", "recentSummary",
                     "availability", "upcomingDayModes", "currentWeek", "nextWeek", "todayPlan",
                     "sessionsNext3Days",
                 })
        {
            if (root.Remove(key) && Fits(Render())) { trimmed = Render(); estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken); return true; }
        }

        // Keep more real capacity/feedback than reference rows when a second reduction is needed.
        TrimArray(root["resourceCatalog"]?["assets"], 6);
        TrimArray(root["resourceCatalog"]?["mappings"], 12);
        TrimArray(root["teachingSummaries"], 2);
        TrimArray(root["recentRecords"], 16);
        TrimArray(root["overdueOpenSessions"], 20);
        TrimArray(root["editableUpcomingTasks"], 16);
        TrimArray(root["mastery"], 8);
        if (Fits(Render())) { trimmed = Render(); estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken); return true; }

        // Never drop calendar / rollingTargets / topicAuthority / real records / editable or overdue
        // tasks. If these fit after removing purely informational blocks, the scheduling context is
        // still complete enough to be safe.
        foreach (var key in new[] { "resourceCatalog", "teachingSummaries", "mastery" })
        {
            if (root.Remove(key) && Fits(Render())) { trimmed = Render(); estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken); return true; }
        }

        foreach (var key in root.Select(p => p.Key).ToList())
        {
            if (key is "plan" or "learner" or "program" or "calendar" or "rollingTargets" or "topicAuthority"
                or "recentRecords" or "overdueOpenSessions" or "editableUpcomingTasks" or "today" or "todayPlan") continue;
            root.Remove(key);
            if (Fits(Render())) { trimmed = Render(); estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken); return true; }
        }

        trimmed = Render();
        estimatedTokens = AiContextOptions.EstimateTokens(trimmed, charsPerToken);
        return Fits(trimmed);
    }

    private static void TrimArray(JsonNode? node, int max)
    {
        if (node is not JsonArray array || array.Count <= max) return;
        while (array.Count > max) array.RemoveAt(array.Count - 1);
    }
}
