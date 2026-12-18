// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// Persistence port for D5. The durable implementation is owned by D6 (the legacy
/// PlanLaunchTask table cannot store registration kind, submission ids, archive snapshots or
/// record revisions without a migration). <see cref="InMemoryFeedbackStore"/> is the reference
/// test double; implementations must make <see cref="SaveAsync"/> atomic and enforce the
/// expected-revision compare-and-set and unique submission ids.
/// </summary>
public interface IFeedbackStore
{
    Task<FeedbackLessonState?> GetLessonAsync(int accountId, string lessonId, CancellationToken ct = default);

    Task<FeedbackSubmissionReceipt?> GetSubmissionAsync(int accountId, string submissionId, CancellationToken ct = default);

    Task SaveAsync(FeedbackCommit commit, CancellationToken ct = default);

    Task<IReadOnlyList<FeedbackRecord>> ListRecordsAsync(
        int accountId, DateTimeOffset fromInclusiveUtc, DateTimeOffset toExclusiveUtc, CancellationToken ct = default);
}

public sealed class FeedbackRevisionConflictException : Exception
{
    public FeedbackRevisionConflictException()
        : base("The stored feedback record revision no longer matches the expected revision.")
    {
    }
}
