// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Chooses which teaching summaries enter a limited prompt slice. A plain "latest N overall" would
/// let one subject monopolise the head coach's view; this selector guarantees at most one slot per
/// subject first (preferring the most recent non-mastered summary, i.e. a current weakness), then
/// fills the remaining slots by recency. Used by both the head-coach chat context and the V5.2
/// scheduling context so the two cannot disagree.
/// </summary>
public static class AiTeachingSummarySelector
{
    public static List<AiTeachingSummaryEntity> Balanced(IEnumerable<AiTeachingSummaryEntity> summaries, int max)
    {
        if (max <= 0) return [];
        var all = summaries
            .GroupBy(s => s.Id)
            .Select(g => g.First())
            .OrderByDescending(s => s.UpdatedAt)
            .ToList();
        if (all.Count <= max) return all;

        var picked = new List<AiTeachingSummaryEntity>();
        var bySubject = all
            .GroupBy(s => string.IsNullOrEmpty(s.SubjectId) ? s.RoleId : s.SubjectId)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        foreach (var group in bySubject)
        {
            if (picked.Count >= max) break;
            var newestWeak = group.FirstOrDefault(s => s.StudentFeedback is "shaky" or "not_understood");
            picked.Add(newestWeak ?? group.First());
        }
        foreach (var summary in all)
        {
            if (picked.Count >= max) break;
            if (!picked.Contains(summary)) picked.Add(summary);
        }
        return picked.OrderByDescending(s => s.UpdatedAt).ToList();
    }
}
