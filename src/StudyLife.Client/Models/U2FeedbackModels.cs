// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Models;

/// <summary>
/// Read-only subset of the D7 unified feedback lesson view used by the course detail sheet.
/// The feedback write UI belongs to the records/feedback work stream; this type only lets the
/// detail show the current confirmed state instead of a second, stale timer estimate.
/// </summary>
public sealed class U2FeedbackLessonView
{
    public int? ConfirmedMinutes { get; set; }
    /// <summary>Serialized FeedbackState enum: 0 Unregistered, 1 Timed, 2 NotStudied,
    /// 3 WholeSession, 4 Partial, 5 LegacyRecorded.</summary>
    public int State { get; set; }
    public bool HasRecord { get; set; }
    public string RecordSource { get; set; } = "none";
    public bool TimerRunning { get; set; }
    public int TimerSeconds { get; set; }
    public U2FeedbackRecordView? Record { get; set; }
}

public sealed class U2FeedbackRecordView
{
    public int? ActualMinutes { get; set; }
    public bool Completed { get; set; }
    public long Revision { get; set; }
    public string? SelfNote { get; set; }
    public string? Blocker { get; set; }
    public string? SelfFeedback { get; set; }
}
