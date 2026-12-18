// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// Read-only adapter from the existing PlanLaunchTasks/Sessions rows into the D5 view and
/// statistics. The legacy schema cannot express registration kind, submission ids, record
/// revisions or an immutable study-day snapshot; this adapter therefore never writes and
/// reports old timed rows as <see cref="FeedbackState.LegacyRecorded"/> when minutes exist,
/// without guessing whole vs partial. A legacy task whose linked session row was removed keeps
/// its record in <see cref="ReadLessonAsync"/> but cannot be placed on an original study day by
/// <see cref="ListConfirmedRecordsAsync"/> because the old schema stored no date snapshot.
/// </summary>
public sealed class PlanLaunchFeedbackAdapter
{
    private readonly StudyLifeDb _db;
    private readonly TimeProvider _clock;

    public PlanLaunchFeedbackAdapter(StudyLifeDb db, TimeProvider? clock = null)
    {
        _db = db;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<FeedbackLessonView?> ReadLessonAsync(
        int accountId, string lessonId, CancellationToken ct = default)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(lessonId)) return null;
        var task = await _db.PlanLaunchTasks.AsNoTracking().IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.AuthUserId == accountId && t.TaskKey == lessonId, ct);
        if (task is null) return null;

        var session = task.SessionId is { } sessionId
            ? await _db.Sessions.AsNoTracking().IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.AuthUserId == accountId && s.Id == sessionId, ct)
            : null;
        var now = _clock.GetUtcNow();
        var record = LegacyFeedbackEvidence.HasLegacyRecord(task, session) ? MapRecord(task, session) : null;
        var starts = record?.LessonStartsAt ?? (session is null
            ? StudyTime.FromBeijingWallClock(task.UpdatedAt)
            : StudyTime.FromBeijingWallClock(session.StartTime));
        var ends = record?.LessonEndsAt ?? (session is null
            ? starts
            : StudyTime.FromBeijingWallClock(session.EndTime));
        var lesson = new FeedbackLesson(
            accountId,
            task.TaskKey,
            "legacy",
            starts,
            ends,
            string.IsNullOrWhiteSpace(task.SubjectId) ? "unknown" : task.SubjectId,
            null,
            session?.Topic ?? "",
            IsWithdrawn: session is null || task.SessionId is null,
            WithdrawnAt: session is null || task.SessionId is null
                ? StudyTime.FromBeijingWallClock(task.UpdatedAt)
                : null);
        var state = new FeedbackLessonState(
            lesson,
            task.RunStartedAt is { } anchor ? StudyTime.FromBeijingWallClock(anchor) : null,
            task.AccumulatedSeconds,
            record);
        return FeedbackService.BuildView(state, now);
    }

    public async Task<IReadOnlyList<FeedbackRecord>> ListConfirmedRecordsAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (accountId <= 0) throw new ArgumentOutOfRangeException(nameof(accountId));
        if (to < from) throw new ArgumentOutOfRangeException(nameof(to), "to must be on or after from");

        var tasks = await _db.PlanLaunchTasks.AsNoTracking().IgnoreQueryFilters()
            .Where(t => t.AuthUserId == accountId && t.ActualMinutes != null)
            .ToListAsync(ct);
        var sessionIds = tasks.Where(t => t.SessionId is not null)
            .Select(t => t.SessionId!.Value).Distinct().ToList();
        if (sessionIds.Count == 0) return [];
        var sessions = await _db.Sessions.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.AuthUserId == accountId && sessionIds.Contains(s.Id))
            .ToListAsync(ct);
        var byId = sessions.ToDictionary(s => s.Id);
        return tasks
            .Where(t => t.SessionId is { } id && byId.ContainsKey(id))
            .Select(t => MapRecord(t, byId[t.SessionId!.Value]))
            .Where(r => StudyTime.StudyDate(r.LessonStartsAt) >= from
                        && StudyTime.StudyDate(r.LessonStartsAt) <= to)
            .OrderBy(r => r.LessonStartsAt)
            .ThenBy(r => r.LessonId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<FeedbackStats> GetStatsAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var records = await ListConfirmedRecordsAsync(accountId, from, to, ct);
        return FeedbackStatistics.Build(records, from, to);
    }

    private static FeedbackRecord MapRecord(PlanLaunchTaskEntity task, StudySessionEntity? session)
    {
        var starts = session is null
            ? StudyTime.FromBeijingWallClock(task.UpdatedAt)
            : StudyTime.FromBeijingWallClock(session.StartTime);
        var ends = session is null
            ? starts
            : StudyTime.FromBeijingWallClock(session.EndTime);
        var updated = StudyTime.FromBeijingWallClock(task.UpdatedAt);
        return new FeedbackRecord
        {
            AccountId = task.AuthUserId,
            LessonId = task.TaskKey,
            PlanVersion = "legacy",
            LessonStartsAt = starts,
            LessonEndsAt = ends,
            SubjectId = string.IsNullOrWhiteSpace(task.SubjectId) ? "unknown" : task.SubjectId,
            Teacher = null,
            Topic = session?.Topic ?? "",
            // The old schema has only one minutes column; whole/partial was never persisted.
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
            Revision = task.UpdatedAt.Ticks,
            ConfirmedAt = task.ActualMinutes is null ? null : updated,
            UpdatedAt = updated,
        };
    }
}
