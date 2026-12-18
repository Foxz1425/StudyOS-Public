// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// Reference/test in-memory implementation of <see cref="IFeedbackStore"/>. It is intentionally
/// NOT registered in production startup; a durable D6 store with the same compare-and-set and
/// submission-key constraints is required before user-facing use.
/// </summary>
public sealed class InMemoryFeedbackStore : IFeedbackStore
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Dictionary<string, Entry>> _lessons = new();
    private readonly Dictionary<(int AccountId, string SubmissionId), FeedbackSubmissionReceipt> _receipts = new();

    private sealed class Entry
    {
        public FeedbackLesson Lesson { get; set; } = null!;
        public DateTimeOffset? RunStartedAt { get; set; }
        public int AccumulatedSeconds { get; set; }
        public FeedbackRecord? Record { get; set; }
    }

    public void AddLesson(FeedbackLesson lesson, DateTimeOffset? runStartedAt = null, int accumulatedSeconds = 0)
    {
        lock (_gate)
        {
            if (accumulatedSeconds is < 0 or > 86_400)
                throw new ArgumentOutOfRangeException(nameof(accumulatedSeconds));
            var lessons = LessonsFor(lesson.AccountId);
            if (lessons.ContainsKey(lesson.LessonId))
                throw new InvalidOperationException($"Lesson '{lesson.LessonId}' already exists for account {lesson.AccountId}.");
            lessons[lesson.LessonId] = new Entry
            {
                Lesson = lesson,
                RunStartedAt = runStartedAt,
                AccumulatedSeconds = accumulatedSeconds,
            };
        }
    }

    /// <summary>Replace the current occurrence fact (for example after a timetable sync) while
    /// keeping any timer state and the already saved record/archive snapshot untouched.</summary>
    public void UpdateLesson(FeedbackLesson lesson)
    {
        lock (_gate)
        {
            EntryFor(lesson.AccountId, lesson.LessonId).Lesson = lesson;
        }
    }

    public void SetTimer(int accountId, string lessonId, DateTimeOffset? runStartedAt, int accumulatedSeconds)
    {
        lock (_gate)
        {
            if (accumulatedSeconds is < 0 or > 86_400)
                throw new ArgumentOutOfRangeException(nameof(accumulatedSeconds));
            var entry = EntryFor(accountId, lessonId);
            entry.RunStartedAt = runStartedAt;
            entry.AccumulatedSeconds = accumulatedSeconds;
        }
    }

    public void WithdrawLesson(int accountId, string lessonId, DateTimeOffset withdrawnAt)
    {
        lock (_gate)
        {
            var entry = EntryFor(accountId, lessonId);
            entry.Lesson = entry.Lesson with { IsWithdrawn = true, WithdrawnAt = withdrawnAt };
        }
    }

    public Task<FeedbackLessonState?> GetLessonAsync(int accountId, string lessonId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_lessons.TryGetValue(accountId, out var lessons) || !lessons.TryGetValue(lessonId, out var entry))
                return Task.FromResult<FeedbackLessonState?>(null);
            return Task.FromResult<FeedbackLessonState?>(new FeedbackLessonState(
                entry.Lesson, entry.RunStartedAt, entry.AccumulatedSeconds, entry.Record));
        }
    }

    public Task<FeedbackSubmissionReceipt?> GetSubmissionAsync(int accountId, string submissionId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _receipts.TryGetValue((accountId, submissionId), out var receipt);
            return Task.FromResult(receipt);
        }
    }

    public Task SaveAsync(FeedbackCommit commit, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var entry = EntryFor(commit.AccountId, commit.LessonId);
            var currentRevision = entry.Record?.Revision ?? 0;
            if (currentRevision != commit.ExpectedRevision)
                throw new FeedbackRevisionConflictException();

            if (commit.Record is { } record)
            {
                if (record.AccountId != commit.AccountId || record.LessonId != commit.LessonId)
                    throw new InvalidOperationException("The record does not belong to the committed account/lesson.");
                if (record.Revision != commit.ExpectedRevision + 1)
                    throw new InvalidOperationException("The committed record revision must be exactly one after the expected revision.");
                entry.Record = record;
            }

            if (commit.Receipt is { } receipt)
            {
                if (receipt.AccountId != commit.AccountId || string.IsNullOrWhiteSpace(receipt.SubmissionId))
                    throw new InvalidOperationException("The submission receipt is not valid for this commit.");
                var key = (commit.AccountId, receipt.SubmissionId);
                if (_receipts.TryGetValue(key, out var existing))
                {
                    if (existing.Fingerprint != receipt.Fingerprint)
                        throw new InvalidOperationException("A submission id cannot be reused with a different payload.");
                    return Task.CompletedTask;
                }
                _receipts[key] = receipt;
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FeedbackRecord>> ListRecordsAsync(
        int accountId, DateTimeOffset fromInclusiveUtc, DateTimeOffset toExclusiveUtc, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_lessons.TryGetValue(accountId, out var lessons))
                return Task.FromResult<IReadOnlyList<FeedbackRecord>>([]);
            var result = lessons.Values
                .Where(e => e.Record is not null)
                .Select(e => e.Record!)
                .Where(r => r.LessonStartsAt >= fromInclusiveUtc && r.LessonStartsAt < toExclusiveUtc)
                .OrderBy(r => r.LessonStartsAt)
                .ThenBy(r => r.LessonId, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult<IReadOnlyList<FeedbackRecord>>(result);
        }
    }

    private Dictionary<string, Entry> LessonsFor(int accountId)
    {
        if (!_lessons.TryGetValue(accountId, out var lessons))
        {
            lessons = new Dictionary<string, Entry>(StringComparer.Ordinal);
            _lessons[accountId] = lessons;
        }
        return lessons;
    }

    private Entry EntryFor(int accountId, string lessonId)
    {
        if (!_lessons.TryGetValue(accountId, out var lessons) || !lessons.TryGetValue(lessonId, out var entry))
            throw new InvalidOperationException($"Lesson '{lessonId}' does not exist for account {accountId}.");
        return entry;
    }
}
