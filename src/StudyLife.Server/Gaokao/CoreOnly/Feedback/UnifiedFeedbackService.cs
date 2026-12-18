// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// D7 compatibility read over D5's durable store and the legacy PlanLaunchTasks feedback columns.
///
/// <p>One original lesson is counted at most once. The D5 record is the canonical record when
/// present; a legacy row is attached only as a fallback for facts the D5 record does not carry
/// yet (above all: a confirmed duration when a D5 record was saved with only a note/completion,
/// which D5 defines as "do not touch the duration registration"). D5's explicit duration
/// decisions (including 0 = not studied) always win, so corrections immediately change the
/// unified statistics. Legacy rows without a surviving session are reported separately under
/// UnplacedLegacy and are never guessed into a day bucket.</p>
/// </summary>
public sealed class UnifiedFeedbackService(
    StudyLifeDb db,
    FeedbackService feedback,
    IFeedbackStore store,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<FeedbackLessonView?> GetLessonAsync(
        int accountId, string lessonId, CancellationToken ct = default)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(lessonId)) return null;
        lessonId = lessonId.Trim();
        if (!TryParseLessonId(lessonId, out var sessionId))
        {
            var legacyView = await new PlanLaunchFeedbackAdapter(db, _clock)
                .ReadLessonAsync(accountId, lessonId, ct);
            return legacyView is null
                ? null
                : legacyView with { RecordSource = legacyView.HasRecord ? "legacy" : "none" };
        }

        var newView = await feedback.GetLessonAsync(accountId, lessonId, ct);
        var tasks = await db.PlanLaunchTasks.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.AuthUserId == accountId && t.SessionId == sessionId)
            .OrderByDescending(t => t.UpdatedAt).ThenByDescending(t => t.Id)
            .ToListAsync(ct);
        // Load the original session even when D5 already has a lesson view: the legacy-only
        // path needs its original date/topic, and Sessions.IsCompleted is itself legacy
        // completion evidence. Without this the MapLegacyRecord fallback used task.UpdatedAt
        // and an empty topic for live legacy lessons.
        var session = await db.Sessions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => s.AuthUserId == accountId && s.Id == sessionId, ct);
        var legacyTask = tasks.FirstOrDefault(t => LegacyFeedbackEvidence.HasLegacyRecord(t, session));
        if (newView is null && legacyTask is null) return null;

        if (legacyTask is null)
        {
            return newView is null
                ? null
                : newView with { RecordSource = newView.HasRecord ? "new" : "none" };
        }

        var legacyRecord = MapLegacyRecord(accountId, legacyTask, session, lessonId, newView?.Lesson.SubjectId);
        var now = _clock.GetUtcNow();
        if (newView is null)
        {
            // Session withdrawn, no D5 record: keep the legacy record readable (flagged withdrawn).
            var lesson = new FeedbackLesson(
                accountId,
                lessonId,
                "legacy",
                legacyRecord.LessonStartsAt,
                legacyRecord.LessonEndsAt,
                legacyRecord.SubjectId,
                null,
                legacyRecord.Topic,
                IsWithdrawn: true,
                WithdrawnAt: legacyTask.UpdatedAt == default
                    ? null
                    : StudyTime.FromBeijingWallClock(legacyTask.UpdatedAt));
            var legacyState = new FeedbackLessonState(
                lesson,
                legacyTask.RunStartedAt is { } anchor ? StudyTime.FromBeijingWallClock(anchor) : null,
                Math.Clamp(legacyTask.AccumulatedSeconds, 0, 86_400),
                legacyRecord);
            return FeedbackService.BuildView(legacyState, now) with
            {
                RecordSource = "legacy",
            };
        }

        if (newView.Record is null)
        {
            var state = legacyRecord.ActualMinutes is not null
                ? FeedbackState.LegacyRecorded
                : newView.State;
            return newView with
            {
                State = state,
                ConfirmedMinutes = legacyRecord.ActualMinutes,
                CountsAsConfirmedRecord = legacyRecord.ActualMinutes is not null,
                HasRecord = true,
                Record = legacyRecord,
                RecordSource = "legacy",
            };
        }

        var merged = Merge(newView.Record, legacyRecord);
        var finalState = newView.Record.HasConfirmedDuration
            ? newView.State
            : merged.ActualMinutes is not null
                ? FeedbackState.LegacyRecorded
                : newView.State;
        return newView with
        {
            State = finalState,
            ConfirmedMinutes = merged.ActualMinutes,
            CountsAsConfirmedRecord = merged.ActualMinutes is not null,
            HasRecord = true,
            Record = merged,
            RecordSource = "merged",
        };
    }

    public async Task<UnifiedFeedbackStats> GetStatsAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (accountId <= 0) throw new ArgumentOutOfRangeException(nameof(accountId));
        if (to < from) throw new ArgumentOutOfRangeException(nameof(to), "to must be on or after from");

        var fromUtc = StudyTime.StartOfDayUtc(from);
        var toUtc = StudyTime.StartOfDayUtc(to.AddDays(1));
        var ledger = await LoadLedgerAsync(accountId, fromUtc, toUtc, ct);
        var newRecords = ledger.NewRecords;
        var mergedByLesson = ledger.MergedByLesson;
        var unplaced = ledger.Unplaced;

        var all = mergedByLesson.Values.ToList();
        var stats = FeedbackStatistics.Build(all, from, to);
        var counted = all.Where(r => r.ActualMinutes is not null
                                     && StudyTime.StudyDate(r.LessonStartsAt) >= from
                                     && StudyTime.StudyDate(r.LessonStartsAt) <= to).ToList();
        var newConfirmed = 0;
        var legacyConfirmed = 0;
        var superseded = 0;
        foreach (var record in counted)
        {
            var hasNewDuration = newRecords.TryGetValue(record.LessonId, out var stored)
                                 && stored.HasConfirmedDuration;
            if (hasNewDuration) newConfirmed++;
            else legacyConfirmed++;
        }
        foreach (var pair in ledger.LegacyByLesson)
        {
            var date = StudyTime.StudyDate(pair.Value.LessonStartsAt);
            if (date < from || date > to) continue;
            if (newRecords.TryGetValue(pair.Key, out var stored) && stored.HasConfirmedDuration) superseded++;
        }

        var sources = new UnifiedFeedbackSources(
            newConfirmed,
            legacyConfirmed,
            superseded,
            unplaced.Count,
            unplaced.Sum(u => u.ConfirmedMinutes));
        return new UnifiedFeedbackStats(
            stats.From, stats.To, stats.ConfirmedMinutes, stats.RecordCount, stats.StudiedRecordCount,
            stats.Days, stats.Weeks, sources,
            unplaced.OrderByDescending(u => u.RecordedAtApprox).ThenBy(u => u.TaskKey, StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// All-history month index used by the records page to browse every recorded month (not only
    /// the current week). It is computed over the same unified per-lesson records as
    /// <see cref="GetStatsAsync"/>: one row per original lesson, D5 explicit duration wins, legacy
    /// minutes only fill a missing duration, legacy rows without a surviving lesson stay unplaced
    /// and are reported separately. Read-only; legacy rows are never migrated or rewritten.
    /// </summary>
    public async Task<UnifiedFeedbackMonths> GetRecordedMonthsAsync(
        int accountId, CancellationToken ct = default)
    {
        if (accountId <= 0) throw new ArgumentOutOfRangeException(nameof(accountId));

        // Every stored record can be placed by its archive start (D5) or its session start
        // (legacy). 2000..2100 comfortably covers all possible app data without touching "now".
        var fromUtc = StudyTime.StartOfDayUtc(new DateOnly(2000, 1, 1));
        var toUtc = StudyTime.StartOfDayUtc(new DateOnly(2100, 1, 1));
        var ledger = await LoadLedgerAsync(accountId, fromUtc, toUtc, ct);
        var months = ledger.MergedByLesson.Values
            .Where(r => r.ActualMinutes is not null)
            .GroupBy(r =>
            {
                var date = StudyTime.StudyDate(r.LessonStartsAt);
                return new DateOnly(date.Year, date.Month, 1);
            })
            .Select(g => new FeedbackMonthSummary(
                g.Key,
                g.Sum(r => r.ActualMinutes ?? 0),
                g.Count(),
                g.Count(r => (r.ActualMinutes ?? 0) > 0)))
            .OrderByDescending(m => m.Month)
            .ToList();
        return new UnifiedFeedbackMonths(
            months,
            ledger.Unplaced.Count,
            ledger.Unplaced.Sum(u => u.ConfirmedMinutes));
    }

    private sealed record UnifiedFeedbackLedger(
        Dictionary<string, FeedbackRecord> NewRecords,
        Dictionary<string, FeedbackRecord> LegacyByLesson,
        Dictionary<string, FeedbackRecord> MergedByLesson,
        List<UnplacedLegacyFeedback> Unplaced);

    /// <summary>
    /// Loads the unified ledger for the given archive/session range. Shared by the range stats
    /// and the all-history month index so both use exactly the same de-duplication and fallback
    /// rules.
    /// </summary>
    private async Task<UnifiedFeedbackLedger> LoadLedgerAsync(
        int accountId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        var newRecords = (await store.ListRecordsAsync(accountId, fromUtc, toUtc, ct))
            .Where(r => r.AccountId == accountId)
            .GroupBy(r => r.LessonId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Revision).First(), StringComparer.Ordinal);

        var legacyTasks = await db.PlanLaunchTasks.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.AuthUserId == accountId && t.ActualMinutes != null)
            .ToListAsync(ct);
        var legacySessionIds = legacyTasks.Where(t => t.SessionId != null)
            .Select(t => t.SessionId!.Value).Distinct().ToList();
        var sessions = legacySessionIds.Count == 0
            ? new Dictionary<int, StudySessionEntity>()
            : (await db.Sessions.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.AuthUserId == accountId && legacySessionIds.Contains(s.Id))
                .ToListAsync(ct)).ToDictionary(s => s.Id);

        var legacyByLesson = new Dictionary<string, FeedbackRecord>(StringComparer.Ordinal);
        var unplaced = new List<UnplacedLegacyFeedback>();
        foreach (var group in legacyTasks
                     .GroupBy(t => t.SessionId is { } id ? $"s:{id}" : "unplaced:" + t.Id))
        {
            var task = group.OrderByDescending(t => t.UpdatedAt).ThenByDescending(t => t.Id).First();
            if (task.SessionId is { } sid && sessions.TryGetValue(sid, out var session))
            {
                legacyByLesson[$"s:{sid}"] = MapLegacyRecord(accountId, task, session, $"s:{sid}", null);
            }
            else
            {
                unplaced.Add(new UnplacedLegacyFeedback(
                    task.TaskKey,
                    string.IsNullOrWhiteSpace(task.SubjectId) ? "unknown" : task.SubjectId,
                    task.ActualMinutes ?? 0,
                    StudyTime.FromBeijingWallClock(task.UpdatedAt)));
            }
        }

        var mergedByLesson = new Dictionary<string, FeedbackRecord>(StringComparer.Ordinal);
        foreach (var pair in newRecords)
        {
            var merged = legacyByLesson.TryGetValue(pair.Key, out var legacy)
                ? Merge(pair.Value, legacy)
                : pair.Value;
            mergedByLesson[pair.Key] = merged;
        }
        foreach (var pair in legacyByLesson)
        {
            if (!mergedByLesson.ContainsKey(pair.Key)) mergedByLesson[pair.Key] = pair.Value;
        }

        return new UnifiedFeedbackLedger(newRecords, legacyByLesson, mergedByLesson, unplaced);
    }

    public async Task<IReadOnlyList<FeedbackDayStats>> GetConfirmedMinutesByDayAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        (await GetStatsAsync(accountId, from, to, ct)).Days;

    private static FeedbackRecord Merge(FeedbackRecord newer, FeedbackRecord legacy)
    {
        var durationFromNew = newer.HasConfirmedDuration;
        var completed = newer.Completed || legacy.Completed;
        return newer with
        {
            RegistrationKind = durationFromNew ? newer.RegistrationKind : null,
            ActualMinutes = durationFromNew ? newer.ActualMinutes : legacy.ActualMinutes,
            Completed = completed,
            CompletedAt = newer.CompletedAt ?? (completed ? legacy.CompletedAt : null),
            CorrectCount = newer.CorrectCount ?? legacy.CorrectCount,
            TotalCount = newer.TotalCount ?? legacy.TotalCount,
            RawScore = newer.RawScore ?? legacy.RawScore,
            SelfFeedback = !string.IsNullOrWhiteSpace(newer.SelfFeedback)
                ? newer.SelfFeedback
                : legacy.SelfFeedback,
            SelfNote = newer.SelfNote ?? legacy.SelfNote,
            Blocker = newer.Blocker ?? legacy.Blocker,
            VideoResumeSeconds = newer.VideoResumeSeconds ?? legacy.VideoResumeSeconds,
            ConfirmedAt = durationFromNew ? newer.ConfirmedAt : legacy.ConfirmedAt,
        };
    }

    private static FeedbackRecord MapLegacyRecord(
        int accountId, PlanLaunchTaskEntity task, StudySessionEntity? session, string lessonId,
        string? fallbackSubjectId)
    {
        var starts = session is null
            ? StudyTime.FromBeijingWallClock(task.UpdatedAt)
            : StudyTime.FromBeijingWallClock(session.StartTime);
        var ends = session is null
            ? starts
            : StudyTime.FromBeijingWallClock(session.EndTime);
        var subject = !string.IsNullOrWhiteSpace(task.SubjectId)
            ? task.SubjectId
            : !string.IsNullOrWhiteSpace(session?.CourseName)
                ? session!.CourseName
                : fallbackSubjectId ?? "unknown";
        return new FeedbackRecord
        {
            AccountId = accountId,
            LessonId = lessonId,
            PlanVersion = "legacy",
            LessonStartsAt = starts,
            LessonEndsAt = ends,
            SubjectId = subject,
            Teacher = null,
            Topic = session?.Topic ?? "",
            RegistrationKind = null,
            ActualMinutes = task.ActualMinutes,
            Completed = session?.IsCompleted == true || task.CompletedAt is not null,
            CompletedAt = task.CompletedAt is { } completedAt
                ? StudyTime.FromBeijingWallClock(completedAt)
                : null,
            CorrectCount = task.CorrectCount,
            TotalCount = task.TotalCount,
            RawScore = task.RawScore,
            SelfFeedback = task.SelfFeedback ?? "",
            SelfNote = task.SelfNote,
            Blocker = task.Blocker,
            VideoResumeSeconds = task.VideoResumeSeconds,
            // Zero while no D5 record exists for this lesson: D5's first submission uses
            // ExpectedRevision 0, so the UI can correct a legacy lesson without a conflict.
            Revision = 0,
            ConfirmedAt = task.ActualMinutes is null ? null : StudyTime.FromBeijingWallClock(task.UpdatedAt),
            UpdatedAt = StudyTime.FromBeijingWallClock(task.UpdatedAt),
            LastSubmissionId = null,
            LastSubmissionFingerprint = null,
        };
    }

    private static bool TryParseLessonId(string lessonId, out int sessionId)
    {
        sessionId = 0;
        if (!lessonId.StartsWith("s:", StringComparison.Ordinal)) return false;
        return int.TryParse(lessonId.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out sessionId)
               && sessionId > 0;
    }
}
