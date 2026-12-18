// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Data;

/// <summary>
/// D6 durable projection of one D5 feedback record. It is keyed by account + the original stable
/// lesson id (s:&lt;session id&gt;) and archives the lesson facts; later timetable changes never rewrite
/// that archive. DateTime columns hold UTC in this table (the global converter only normalises
/// Kind, so the store always writes UTC and reconstructs it on read).
/// </summary>
public class CoreOnlyFeedbackRecordEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string LessonId { get; set; } = "";
    public string PlanVersion { get; set; } = "";
    public DateTime LessonStartsAtUtc { get; set; }
    public DateTime LessonEndsAtUtc { get; set; }
    public string SubjectId { get; set; } = "";
    public string? Teacher { get; set; }
    public string Topic { get; set; } = "";
    public int? RegistrationKind { get; set; }
    public int? ActualMinutes { get; set; }
    public bool Completed { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string SelfFeedback { get; set; } = "";
    public string? SelfNote { get; set; }
    public string? Blocker { get; set; }
    public int? VideoResumeSeconds { get; set; }
    public long Revision { get; set; }
    public DateTime? ConfirmedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public string? LastSubmissionId { get; set; }
    public string? LastSubmissionFingerprint { get; set; }
}

/// <summary>D6 idempotency receipt for one client submission id (unique per account).</summary>
public class CoreOnlyFeedbackSubmissionEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string SubmissionId { get; set; } = "";
    public string LessonId { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public long RecordRevision { get; set; }
    public DateTime RecordedAtUtc { get; set; }
}
