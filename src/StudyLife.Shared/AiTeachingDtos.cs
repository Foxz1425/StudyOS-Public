// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel.DataAnnotations;

namespace StudyLife.Shared;

// V5.3 AI teaching core: seven fixed coach roles, persistent sessions and messages, a layered
// context report (what was actually sent after budgeting), and structured teaching summaries.
// The DTOs deliberately carry no provider secrets, no prompt text and no other user's data.

/// <summary>One of the seven fixed coach roles. The role id and its instructions are server-side;
/// the client only ever receives this display shape.</summary>
public class AiCoachRoleDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>chinese | math | english | physics | chem | bio; empty for the head coach.</summary>
    public string SubjectId { get; set; } = "";
    /// <summary>head | subject - only the head coach may propose schedule changes.</summary>
    public string Kind { get; set; } = "subject";
    public string Description { get; set; } = "";
    public bool CanSchedule { get; set; }
}

public class AiCoachSessionDto
{
    public int Id { get; set; }
    public string RoleId { get; set; } = "";
    public string RoleName { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>V5 launch task this session was opened from, if any.</summary>
    public string? TaskKey { get; set; }
    public int? CalendarSessionId { get; set; }
    public string Topic { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public int MessageCount { get; set; }
    public bool Archived { get; set; }
    public bool HasSummary { get; set; }
}

public class AiCoachMessageDto
{
    public int Id { get; set; }
    /// <summary>user | assistant. System prompts are never stored or exposed.</summary>
    public string Author { get; set; } = "";
    public string Content { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    /// <summary>user messages: processing | completed | failed; assistant: completed.</summary>
    public string Status { get; set; } = "completed";
    /// <summary>User messages only: the client retry id. A failed message can be retried with it
    /// (empty content allowed) after a reload, without creating a second student row.</summary>
    public string? ClientMessageId { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    /// <summary>Only on assistant messages: how the input context was assembled.</summary>
    public AiContextReportDto? Context { get; set; }
    /// <summary>Persisted schedule card of a head-coach turn, including its current change-set
    /// status - so reloading a thread never hides a pending confirmation or a rollback action.</summary>
    public ScheduleProposalDto? Proposal { get; set; }
}

/// <summary>Result of the one-click "generate next week" action: the new head-coach thread that
/// owns the persisted user/assistant messages and the still-unconfirmed draft proposal.</summary>
public class WeeklyScheduleStartDto
{
    public int SessionId { get; set; }
    public DateTime WeekStart { get; set; }
    public DateTime WeekEnd { get; set; }
    public AiCoachTurnResponseDto? Turn { get; set; }
}

/// <summary>One message plus the persisted session history it belongs to (last 50 messages).</summary>
public class AiCoachSessionDetailDto
{
    public AiCoachSessionDto Session { get; set; } = new();
    public List<AiCoachMessageDto> Messages { get; set; } = [];
    /// <summary>True when older messages exist before <c>NextBeforeSequence</c>.</summary>
    public bool HasMore { get; set; }
    /// <summary>Pass as <c>beforeSequence</c> to load the next older page (null when HasMore=false).</summary>
    public int? NextBeforeSequence { get; set; }
}

public class CreateAiCoachSessionRequestDto
{
    [Required, MaxLength(40)]
    public string RoleId { get; set; } = "";
    /// <summary>V5 launch task key ("v4-launch-…" / "ai-…"); resolves the calendar session too.</summary>
    [MaxLength(120)]
    public string? TaskKey { get; set; }
    /// <summary>Alternative to TaskKey: an existing calendar session id.</summary>
    public int? CalendarSessionId { get; set; }
    [MaxLength(80)]
    public string? Title { get; set; }
}

public class AiCoachTurnRequestDto
{
    /// <summary>A retry may leave this empty when clientMessageId identifies the stored question.</summary>
    [MaxLength(4000)]
    public string Content { get; set; } = "";
    /// <summary>Head coach only: besides answering, ask for a validated schedule proposal.</summary>
    public bool RequestSchedule { get; set; }
    /// <summary>Require every proposed lesson to occupy one whole fixed 50-minute period.</summary>
    public bool EnforceFixedSlotPolicy { get; set; }
    /// <summary>Client retry id: the same id in one session is stored once and answered once.</summary>
    [MaxLength(64)]
    public string? ClientMessageId { get; set; }
}

public class AiCoachTurnResponseDto
{
    public AiCoachMessageDto UserMessage { get; set; } = new();
    public AiCoachMessageDto AssistantMessage { get; set; } = new();
    public string Model { get; set; } = "";
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    /// <summary>Context actually sent, after the token budget trimmed it.</summary>
    public AiContextReportDto Context { get; set; } = new();
    /// <summary>Only for head coach schedule requests - still a draft until /api/ai/schedule/apply.</summary>
    public ScheduleProposalDto? Proposal { get; set; }
    public List<AiMasterySuggestionDto> MasterySuggestions { get; set; } = [];
    /// <summary>False when the model answered prose/non-JSON where the contract requires JSON.</summary>
    public bool Parsed { get; set; } = true;
}

/// <summary>What the context builder sent and what it dropped for budget reasons. Token counts are
/// deterministic estimates (characters / 2.0), never supplier-reported usage.</summary>
public class AiContextReportDto
{
    public int InputBudgetTokens { get; set; }
    public int OutputMaxTokens { get; set; }
    public int EstimatedInputTokens { get; set; }
    public bool Truncated { get; set; }
    public int HistoryMessagesIncluded { get; set; }
    public int HistoryMessagesOmitted { get; set; }
    public List<AiContextSectionDto> Sections { get; set; } = [];
}

public class AiContextSectionDto
{
    public string Name { get; set; } = "";
    public int EstimatedTokens { get; set; }
    public bool Kept { get; set; }
    public string Detail { get; set; } = "";
}

public static class AiTeachingFeedback
{
    public const string Mastered = "mastered";
    public const string Shaky = "shaky";
    public const string NotUnderstood = "not_understood";

    public static bool IsValid(string? value) => value is Mastered or Shaky or NotUnderstood;
}

public class AiTeachingFeedbackRequestDto
{
    [Required, MaxLength(30)]
    public string Feedback { get; set; } = "";
    [MaxLength(1000)]
    public string? Note { get; set; }
    [MaxLength(120)]
    public string? TaskKey { get; set; }
}

public class FinishAiCoachSessionRequestDto : AiTeachingFeedbackRequestDto
{
    /// <summary>One explicit summary call on session end (never per message). Default true.</summary>
    public bool IncludeAiInference { get; set; } = true;
}

/// <summary>
/// Structured teaching summary. Student statements, objective records and AI inference are kept in
/// separate fields on purpose: only the first two may ever influence study data, and even those
/// never write mastery records by themselves.
/// </summary>
public class AiTeachingSummaryDto
{
    public int Id { get; set; }
    public int SessionId { get; set; }
    public string RoleId { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string? TaskKey { get; set; }
    public string Topic { get; set; } = "";
    /// <summary>The student's actual questions, quoted from the transcript.</summary>
    public List<string> StudentQuestions { get; set; } = [];
    /// <summary>mastered | shaky | not_understood</summary>
    public string StudentFeedback { get; set; } = "";
    public string StudentNote { get; set; } = "";
    /// <summary>AI-inferred weak points. Never a mastery record - the user must confirm separately.</summary>
    public List<string> AiWeakPoints { get; set; } = [];
    public List<string> AiRecommendations { get; set; } = [];
    /// <summary>Message ids / record references the summary was derived from.</summary>
    public List<string> Evidence { get; set; } = [];
    /// <summary>ai | fallback - fallback means the provider was unavailable and only the
    /// deterministic part (questions + feedback + records) was saved.</summary>
    public string Source { get; set; } = "fallback";
    public string Model { get; set; } = "";
    /// <summary>Highest message id included in this summary (informational).</summary>
    public int? LastSummarizedMessageId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
