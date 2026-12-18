// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Services;

namespace StudyLife.Client.Models;

/// <summary>View model for the U2 course detail sheet. Everything shown is a real field from
/// the session, its launch task, the D7 feedback read model or the class clock; missing data is
/// represented by an explicit empty state, never a placeholder sample lesson.</summary>
public sealed class U2CourseDetailModel
{
    public int SessionId { get; init; }
    public string LessonId { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Title { get; init; } = "";
    public string Teacher { get; init; } = "";
    public string DateLabel { get; init; } = "";
    public string TimeRange { get; init; } = "";
    public string? StateText { get; init; }
    public IReadOnlyList<string> Steps { get; init; } = [];
    public string? CompletionEvidence { get; init; }
    public IReadOnlyList<U2DetailResource> Resources { get; init; } = [];
    public string TimerNote { get; init; } = "";
    public string FeedbackState { get; init; } = "未登记";
    public string? FeedbackNote { get; init; }
    public string Blocker { get; init; } = "";
    public string RecordUrl { get; init; } = "";
    public string TimerUrl { get; init; } = "/focus";
    public bool IsFuture { get; init; }
}
