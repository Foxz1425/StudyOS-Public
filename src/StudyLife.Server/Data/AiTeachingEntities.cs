// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Data;

// V5.3 AI teaching core. Three user-owned tables, separate from the single-shot /api/ai/coach
// change-set flow that stays as it is:
//  * AiCoachSessions - one conversation with one of the seven fixed roles. Several sessions per
//    role are allowed; TaskKey/CalendarSessionId anchor a session opened from a study task.
//  * AiCoachMessages - the raw transcript, append-only. Stored in full even when the context
//    builder later compresses old turns for the prompt.
//  * AiTeachingSummaries - the structured summary written when the student ends a session (or
//    sends simplified feedback). Idempotent per session+task; student statements and AI inference
//    are stored in separate columns and never write mastery records.

public class AiCoachSessionEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>head_coach | chinese | math | english | physics | chem | bio</summary>
    public string RoleId { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>V5 launch task key the session was opened from (nullable).</summary>
    public string? TaskKey { get; set; }
    /// <summary>Real calendar session id the task belongs to (nullable).</summary>
    public int? CalendarSessionId { get; set; }
    /// <summary>Human topic copied from the task at creation time.</summary>
    public string Topic { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public int MessageCount { get; set; }
    public DateTime? ArchivedAt { get; set; }
}

public class AiCoachMessageEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int AiCoachSessionId { get; set; }
    /// <summary>1-based per session, assigned inside the same transaction as the message.</summary>
    public int Sequence { get; set; }
    /// <summary>user | assistant</summary>
    public string Author { get; set; } = "";
    public string Content { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    /// <summary>Only the assistant message carries the supplier-reported usage.</summary>
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    /// <summary>Optional client retry id; unique per session when present.</summary>
    public string? ClientMessageId { get; set; }
    /// <summary>user messages: processing | completed | failed. Assistant messages are always
    /// completed. A failed question can be retried with the same ClientMessageId without a second
    /// student row; processing is a short lease that prevents duplicate model calls.</summary>
    public string Status { get; set; } = "completed";
    /// <summary>Claim time of the current processing lease (null when not processing).</summary>
    public DateTime? ProcessingStartedAt { get; set; }
    /// <summary>JSON AiContextReportDto of the request that produced an assistant message.</summary>
    public string? ContextJson { get; set; }
    /// <summary>ScheduleProposalDto (head coach schedule turns only), so a client retry can show it again.</summary>
    public string? ProposalJson { get; set; }
    /// <summary>AiMasterySuggestionDto list (suggestions only - never applied by the server).</summary>
    public string? MasteryJson { get; set; }
}

public class AiTeachingSummaryEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int AiCoachSessionId { get; set; }
    /// <summary>"sessionId:taskKey" - the idempotency anchor; a repeat finish returns this row.</summary>
    public string IdempotencyKey { get; set; } = "";
    public string RoleId { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string? TaskKey { get; set; }
    public string Topic { get; set; } = "";
    /// <summary>JSON string array: the student's own questions, quoted.</summary>
    public string StudentQuestionsJson { get; set; } = "[]";
    /// <summary>mastered | shaky | not_understood</summary>
    public string StudentFeedback { get; set; } = "";
    public string StudentNote { get; set; } = "";
    /// <summary>JSON string array - AI inference only, never a mastery record.</summary>
    public string AiWeakPointsJson { get; set; } = "[]";
    public string AiRecommendationsJson { get; set; } = "[]";
    /// <summary>JSON string array of "message:{id}" / "record:{taskKey}" references.</summary>
    public string EvidenceJson { get; set; } = "[]";
    /// <summary>ai | fallback | processing (the latter is a short claim while the summary call runs).</summary>
    public string Source { get; set; } = "fallback";
    public string Model { get; set; } = "";
    /// <summary>Highest message id included in this summary. Newer evidence makes the next finish
    /// regenerate instead of reusing the old text; no new evidence means no extra model call.</summary>
    public int? LastSummarizedMessageId { get; set; }
    /// <summary>Set when an AI summary call was attempted (success or failure), so a fallback without
    /// new evidence is not retried on every finish (token protection).</summary>
    public DateTime? AiGenerationAttemptedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
