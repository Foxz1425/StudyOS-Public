// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

// D5 core-only feedback contract. Deliberately independent of the legacy PlanLaunchTask row:
// a record is identified by account + the stable id of the ORIGINAL lesson occurrence, never by
// "the lesson that is current now". The archive fields on FeedbackRecord are a snapshot of that
// occurrence (plan version, absolute start/end, subject) and never get rewritten by a later
// timetable change.

/// <summary>Explicit duration decision made by the student. Null in a submission means
/// "do not touch the duration registration" (completion/correctness/self-report only).</summary>
public enum FeedbackRegistrationKind
{
    NotStudied = 0,
    WholeSession = 1,
    Partial = 2,
}

/// <summary>Duration state of one original lesson occurrence.</summary>
public enum FeedbackState
{
    /// <summary>No confirmed duration and no timer evidence. Minutes stay unknown (null).</summary>
    Unregistered = 0,
    /// <summary>A timer exists, but no duration registration was confirmed. Timer minutes are
    /// informational and are not counted as confirmed minutes.</summary>
    Timed = 1,
    /// <summary>The student explicitly confirmed that this lesson was not studied: 0 minutes,
    /// counted as a confirmed 0-minute record.</summary>
    NotStudied = 2,
    /// <summary>The student explicitly confirmed the whole lesson: planned minutes are the
    /// record's minutes, snapshotted at confirmation time.</summary>
    WholeSession = 3,
    /// <summary>The student entered the actual minutes.</summary>
    Partial = 4,
    /// <summary>An existing pre-D5 record with minutes but no stored registration kind. It is
    /// counted with its stored minutes and is never guessed into whole/partial.</summary>
    LegacyRecorded = 5,
}

public enum FeedbackSaveOutcome
{
    Saved = 0,
    Corrected = 1,
    /// <summary>The same work was already saved; the current record is returned unchanged.</summary>
    Duplicate = 2,
    /// <summary>A transient save failure happened after the record was persisted; the follow-up
    /// read found it and returned it without writing again.</summary>
    ReplayedAfterFailure = 3,
    Invalid = 4,
    Forbidden = 5,
    LessonNotFound = 6,
    LessonWithdrawn = 7,
    Conflict = 8,
    /// <summary>The save result is not known yet. Retrying with the same SubmissionId is safe.</summary>
    Retryable = 9,
}

public static class FeedbackErrorCodes
{
    public const string AccountMismatch = "account_mismatch";
    public const string AccountRequired = "account_required";
    public const string LessonIdRequired = "lesson_id_required";
    public const string SubmissionIdRequired = "submission_id_required";
    public const string SubmissionReused = "submission_reused";
    public const string EmptySubmission = "empty_submission";
    public const string KindInvalid = "kind_invalid";
    public const string MinutesRequiresKind = "minutes_requires_kind";
    public const string MinutesRequired = "minutes_required";
    public const string MinutesInvalid = "minutes_invalid";
    public const string MinutesMismatch = "minutes_mismatch";
    public const string CorrectInvalid = "correct_invalid";
    public const string TotalInvalid = "total_invalid";
    public const string CorrectExceedsTotal = "correct_exceeds_total";
    public const string RawScoreInvalid = "raw_score_invalid";
    public const string SelfFeedbackInvalid = "self_feedback_invalid";
    public const string SelfNoteTooLong = "self_note_too_long";
    public const string BlockerTooLong = "blocker_too_long";
    public const string ResumeInvalid = "resume_invalid";
    public const string LessonNotFound = "lesson_not_found";
    public const string LessonInvalid = "lesson_invalid";
    public const string LessonWithdrawn = "lesson_withdrawn";
    public const string AlreadyRegistered = "already_registered";
    public const string RevisionConflict = "revision_conflict";
    public const string SaveResultUnknown = "save_result_unknown";
    public const string DateRangeInvalid = "date_range_invalid";
}

public sealed record FeedbackError(string Code, string Field, string Message);

/// <summary>Input fact for one original lesson occurrence (supplied by D2/D6; D5 never invents
/// it and never resolves "now" to a different lesson).</summary>
public sealed record FeedbackLesson(
    int AccountId,
    string LessonId,
    string PlanVersion,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string SubjectId,
    string? Teacher,
    string Topic,
    bool IsWithdrawn = false,
    DateTimeOffset? WithdrawnAt = null)
{
    public int PlannedMinutes => (int)Math.Floor((EndsAt - StartsAt).TotalMinutes);
}

/// <summary>Explicit feedback submission. AccountId is part of the shared input and is checked
/// against the authenticated account by the service.</summary>
public sealed record FeedbackSubmission
{
    public int AccountId { get; init; }
    public string LessonId { get; init; } = "";
    /// <summary>Client-generated idempotency key; the same key + same payload returns the
    /// existing result and never adds minutes twice.</summary>
    public string SubmissionId { get; init; } = "";
    /// <summary>Null = leave the duration registration untouched (completion/correctness/
    /// self-report can be saved without choosing a duration).</summary>
    public FeedbackRegistrationKind? Kind { get; init; }
    public int? ActualMinutes { get; init; }
    /// <summary>Optimistic concurrency guard for correcting an existing record.</summary>
    public long? ExpectedRevision { get; init; }
    public bool? Completed { get; init; }
    public int? CorrectCount { get; init; }
    public int? TotalCount { get; init; }
    public decimal? RawScore { get; init; }
    public string? SelfFeedback { get; init; }
    public string? SelfNote { get; init; }
    public string? Blocker { get; init; }
    public int? VideoResumeSeconds { get; init; }
}

/// <summary>Confirmed feedback for one original lesson occurrence. Only the archive snapshot
/// fields (PlanVersion/LessonStartsAt/LessonEndsAt/SubjectId/Teacher/Topic) are immutable after
/// the first save; corrections change feedback fields and increment Revision.</summary>
public sealed record FeedbackRecord
{
    public int AccountId { get; init; }
    public string LessonId { get; init; } = "";
    public string PlanVersion { get; init; } = "";
    public DateTimeOffset LessonStartsAt { get; init; }
    public DateTimeOffset LessonEndsAt { get; init; }
    public string SubjectId { get; init; } = "";
    public string? Teacher { get; init; }
    public string Topic { get; init; } = "";

    /// <summary>Null when no duration registration was confirmed yet (for example a record that
    /// only contains completion or correctness data), or for a legacy record whose kind was
    /// never stored.</summary>
    public FeedbackRegistrationKind? RegistrationKind { get; init; }
    /// <summary>Null = duration unknown; 0 = explicitly not studied; positive = confirmed
    /// minutes. Never derived from a running timer or from planned minutes at read time.</summary>
    public int? ActualMinutes { get; init; }
    public bool Completed { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public int? CorrectCount { get; init; }
    public int? TotalCount { get; init; }
    public decimal? RawScore { get; init; }
    public string SelfFeedback { get; init; } = "";
    public string? SelfNote { get; init; }
    public string? Blocker { get; init; }
    public int? VideoResumeSeconds { get; init; }

    public long Revision { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string? LastSubmissionId { get; init; }
    public string? LastSubmissionFingerprint { get; init; }

    public bool HasConfirmedDuration => RegistrationKind is not null || ActualMinutes is not null;
}

public sealed record FeedbackLessonState(
    FeedbackLesson Lesson,
    DateTimeOffset? RunStartedAt,
    int AccumulatedSeconds,
    FeedbackRecord? Record);

public sealed record FeedbackSubmissionReceipt(
    int AccountId,
    string SubmissionId,
    string LessonId,
    string Fingerprint,
    long RecordRevision,
    DateTimeOffset RecordedAt);

public sealed record FeedbackCommit(
    int AccountId,
    string LessonId,
    long ExpectedRevision,
    FeedbackRecord? Record,
    FeedbackSubmissionReceipt? Receipt);

/// <summary>Authoritative read view. <see cref="Lesson"/> is the current occurrence fact;
/// <see cref="Record"/> carries the saved archive snapshot and is what statistics use.</summary>
public sealed record FeedbackLessonView
{
    public FeedbackLesson Lesson { get; init; } = new(0, "", "", default, default, "", null, "");
    public FeedbackState State { get; init; }
    public int? ConfirmedMinutes { get; init; }
    public bool CountsAsConfirmedRecord { get; init; }
    public bool HasRecord { get; init; }
    public bool TimerRunning { get; init; }
    public DateTimeOffset? RunStartedAt { get; init; }
    public int AccumulatedSeconds { get; init; }
    /// <summary>Informational only: accumulated + current running segment, capped at 24 hours.
    /// It is never written into ActualMinutes or counted as confirmed minutes.</summary>
    public int TimerSeconds { get; init; }
    public FeedbackRecord? Record { get; init; }
    /// <summary>D7 unified read: "none", "new" (D5 store only), "legacy" (old PlanLaunchTasks row
    /// only) or "merged" (D5 record with legacy duration/completion fallback).</summary>
    public string RecordSource { get; init; } = "none";
}

public sealed record FeedbackSaveResult(
    FeedbackSaveOutcome Outcome,
    FeedbackLessonView? Current,
    IReadOnlyList<FeedbackError> Errors)
{
    public bool IsSuccess => Outcome is FeedbackSaveOutcome.Saved or FeedbackSaveOutcome.Corrected
        or FeedbackSaveOutcome.Duplicate or FeedbackSaveOutcome.ReplayedAfterFailure;
}

public sealed record FeedbackSubjectStats(string SubjectId, int ConfirmedMinutes, int RecordCount);

public sealed record FeedbackDayStats(
    DateOnly Date,
    int ConfirmedMinutes,
    int RecordCount,
    int StudiedRecordCount,
    IReadOnlyList<FeedbackSubjectStats> Subjects);

public sealed record FeedbackWeekStats(
    DateOnly WeekStart,
    DateOnly WeekEnd,
    int ConfirmedMinutes,
    int RecordCount,
    int StudiedRecordCount,
    IReadOnlyList<FeedbackSubjectStats> Subjects);

public sealed record FeedbackStats(
    DateOnly From,
    DateOnly To,
    int ConfirmedMinutes,
    int RecordCount,
    int StudiedRecordCount,
    IReadOnlyList<FeedbackDayStats> Days,
    IReadOnlyList<FeedbackWeekStats> Weeks);
