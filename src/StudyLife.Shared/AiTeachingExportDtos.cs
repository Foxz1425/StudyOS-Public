// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared;

// Portable form of the V5.3 AI teaching data for the JSON backup/export. Database ids are kept so
// the import can remap the references: message.AiCoachSessionId and summary.AiCoachSessionId point
// at the rebuilt sessions, summary.LastSummarizedMessageId at the rebuilt message, and the
// calendar/task anchors are remapped against the imported sessions/task keys.
//
// NOT here: the AI provider's API key (it lives only in AiEndpointEntity and is never exported),
// system prompts, or another user's rows.
public class AiTeachingExportDto
{
    public List<AiCoachSessionExportDto> Sessions { get; set; } = [];
    public List<AiCoachMessageExportDto> Messages { get; set; } = [];
    public List<AiTeachingSummaryExportDto> Summaries { get; set; } = [];
}

public class AiCoachSessionExportDto
{
    public int Id { get; set; }
    public string RoleId { get; set; } = "";
    public string Title { get; set; } = "";
    public string? TaskKey { get; set; }
    public int? CalendarSessionId { get; set; }
    public string Topic { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public int MessageCount { get; set; }
    public DateTime? ArchivedAt { get; set; }
}

public class AiCoachMessageExportDto
{
    public int Id { get; set; }
    public int AiCoachSessionId { get; set; }
    public int Sequence { get; set; }
    public string Author { get; set; } = "";
    public string Content { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public string? ClientMessageId { get; set; }
    public string Status { get; set; } = "completed";
    public string? ContextJson { get; set; }
    public string? ProposalJson { get; set; }
    public string? MasteryJson { get; set; }
}

public class AiTeachingSummaryExportDto
{
    public int Id { get; set; }
    public int AiCoachSessionId { get; set; }
    public string RoleId { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string? TaskKey { get; set; }
    public string Topic { get; set; } = "";
    public string StudentQuestionsJson { get; set; } = "[]";
    public string StudentFeedback { get; set; } = "";
    public string StudentNote { get; set; } = "";
    public string AiWeakPointsJson { get; set; } = "[]";
    public string AiRecommendationsJson { get; set; } = "[]";
    public string EvidenceJson { get; set; } = "[]";
    public string Source { get; set; } = "fallback";
    public string Model { get; set; } = "";
    public int? LastSummarizedMessageId { get; set; }
    public DateTime? AiGenerationAttemptedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
