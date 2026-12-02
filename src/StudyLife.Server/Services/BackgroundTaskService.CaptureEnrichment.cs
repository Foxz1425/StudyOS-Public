// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Services;

public partial class BackgroundTaskService
{
    // Small bound per tick (like a queue depth cap, not a real pagination concern) - a capture
    // rate high enough to matter here would be unusual for a personal single-user tool, and any
    // backlog just gets picked up on the next 5s tick regardless.
    private const int MaxCaptureEnrichmentsPerTick = 5;

    // Bounded retry, not single-shot or indefinite (found live 2026-08-21: the very first
    // attempt for a real capture failed on a transient "connection refused" - a NetworkPolicy
    // gap that made studylife-ai unreachable from this worker deployment specifically - and,
    // under the previous single-attempt design, was never retried once the underlying issue was
    // fixed minutes later). 3 attempts is enough to ride out a typical brief outage (a pod
    // restart, a short network blip) without retrying forever against a genuinely broken
    // integration.
    private const int MaxEnrichmentAttempts = 3;

    // Minimum time between attempts for the SAME note - at the normal 5s tick cadence, 3
    // attempts with no backoff would burn through in 15 seconds, far too fast to outlast a real
    // outage window (a deployment rollout typically takes at least a minute). 60s between
    // attempts gives a transient failure a realistic chance to resolve itself before the next
    // try, while 3 attempts total still bounds the worst case to a few minutes, not forever.
    private static readonly TimeSpan MinRetryBackoff = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gated to run at most every CaptureEnrichmentCheckInterval (30s), not every 5s tick like
    /// RunLiveActivityPushAsync and not behind an hourly gate either - a capture should get
    /// enriched promptly, not up to an hour late, but doesn't need Live Activity's sub-minute
    /// precision. The "power switch" gate is AiProxyClient.Enabled (mirrors RunLiveActivityPushAsync's
    /// own gate) - without StudyLifeAi:BaseUrl/SharedSecret configured, this is a silent no-op,
    /// notes stay unenriched (SourceUrl set, EnrichedAt null) until the integration is
    /// configured, at which point the next gated run picks them up retroactively.
    ///
    /// EnrichedAt is set once a note has either succeeded or exhausted MaxEnrichmentAttempts -
    /// a note that failed but still has attempts left is left EnrichedAt == null (still
    /// "pending" from the query's point of view) so a later tick retries it, gated by
    /// MinRetryBackoff via LastEnrichmentAttemptAt so retries don't hammer every 5s.
    /// </summary>
    internal async Task RunCaptureEnrichmentAsync(StudyLifeDb db)
    {
        if (_aiProxyClient is not { Enabled: true }) return;
        // Demo instances: this job is the one write path that never traverses the HTTP
        // write-block middleware (it runs inside the worker, not a request). Today it is
        // doubly inert on the demo host (no StudyLifeAi:BaseUrl configured, and DemoSeeder
        // creates no SourceUrl notes), but neither of those is a demo-mode guarantee - so
        // gate it explicitly rather than relying on incidental config/seed properties.
        if (_demoReadOnly) return;

        var backoffCutoff = LocalNow - MinRetryBackoff;
        var pending = await db.Notes
            .Where(n => n.SourceUrl != null && n.EnrichedAt == null
                     && (n.LastEnrichmentAttemptAt == null || n.LastEnrichmentAttemptAt <= backoffCutoff))
            .OrderBy(n => n.CreatedAt)
            .Take(MaxCaptureEnrichmentsPerTick)
            .ToListAsync();
        if (pending.Count == 0) return;

        // Consent gate (AiConsentService): enrichment sends a note's title, content, source URL
        // and course ids to studylife-ai. It used to be gated only by the installation-level
        // Enabled flag, so it also sent notes of users who never switched AI on. Now only a user
        // who has AI enabled AND a consent covering the current provider is processed; everyone
        // else's notes stay pending (not marked as attempted), so enabling AI later enriches
        // them retroactively. Every note in `pending` belongs to the same user (see below).
        var consent = new AiConsentService(db, _aiProxyClient, _demoReadOnly);
        if (!await consent.MayProcessInBackgroundAsync(pending[0].AuthUserId, CancellationToken.None)) return;

        // Every note in `pending` belongs to the SAME user (the outer per-user tick loop already
        // scopes `db`'s query filters, see CurrentUserAccessor) - one shared settings fetch per
        // tick, not one per note.
        var activeCourseIds = await GetActiveCourseIdsAsync(db);

        foreach (var note in pending)
        {
            var result = await _aiProxyClient.EnrichCaptureAsync(
                _currentAuthUserId, note.Id, note.Title, note.Content, note.SourceUrl,
                activeCourseIds, CancellationToken.None);

            note.EnrichmentAttempts++;
            note.LastEnrichmentAttemptAt = LocalNow;

            if (result != null)
            {
                note.EnrichedAt = LocalNow;
                // Only fills in a course if the note doesn't already have one - captures always
                // start with CourseId null (see studylife-capture's api.ts), but a user editing
                // the note in the few seconds before this tick runs must win, not get overwritten.
                if (result.CourseId.HasValue && note.CourseId is null)
                {
                    // Defense against a drifted/hallucinated CourseId (audit finding M2 follow-up):
                    // studylife-ai normally only ever sends ids from the user's own active course
                    // list, so this should be rare, but a background job must degrade gracefully
                    // rather than throw/400 like the interactive write paths - an unresolvable id
                    // is stored as null instead of aborting the whole enrichment.
                    var course = await new CourseResolver(db).ResolveAsync(result.CourseId.Value);
                    if (course != null)
                        note.CourseId = result.CourseId;
                    else
                        _logger.LogWarning(
                            "CaptureEnrichment: studylife-ai returned unknown CourseId {CourseId} for note {NoteId} - storing null instead",
                            result.CourseId, note.Id);
                }
                if (result.Tags.Count > 0)
                    note.Tags = string.Join(", ", result.Tags);
                note.Summary = result.Summary;
                if (result.RelatedNoteIds.Count > 0)
                    note.RelatedNoteIds = string.Join(",", result.RelatedNoteIds);
            }
            else if (note.EnrichmentAttempts >= MaxEnrichmentAttempts)
            {
                // Give up permanently - same reasoning as the old single-attempt design, just
                // deferred until the retry budget is actually exhausted instead of after one try.
                note.EnrichedAt = LocalNow;
            }
            // else: leave EnrichedAt null - still "pending", picked up again once
            // MinRetryBackoff has passed.
        }

        await db.SaveChangesAsync();
    }

    private static async Task<List<int>> GetActiveCourseIdsAsync(StudyLifeDb db)
    {
        var selectedCourseIds = await db.Settings
            .Select(s => s.SelectedCourseIds)
            .FirstOrDefaultAsync();
        return CommaSeparatedIds.Parse(selectedCourseIds);
    }
}
