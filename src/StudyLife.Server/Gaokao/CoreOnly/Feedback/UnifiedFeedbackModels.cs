// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>Where the counted records of a unified statistics response came from.</summary>
public sealed record UnifiedFeedbackSources(
    /// <summary>Records counted where the D5 record carries an explicit duration decision.</summary>
    int NewConfirmedRecordCount,
    /// <summary>Records counted from the legacy PlanLaunchTasks.ActualMinutes (no D5 duration).</summary>
    int LegacyConfirmedRecordCount,
    /// <summary>Legacy rows in the range whose minutes were superseded by a D5 duration record.</summary>
    int LegacySupersededRecordCount,
    /// <summary>Legacy minutes whose session no longer exists, so they cannot be placed on a day.</summary>
    int UnplacedLegacyRecordCount,
    int UnplacedLegacyConfirmedMinutes);

/// <summary>
/// A legacy PlanLaunchTasks row that has confirmed minutes but whose session was deleted (or was
/// never linked). The old schema stored no original study date snapshot, so it is kept visible
/// here instead of being silently dropped or guessed into a day bucket. RecordedAtApprox is the
/// task's own UpdatedAt, not a claim about when the lesson originally happened.
/// </summary>
public sealed record UnplacedLegacyFeedback(
    string TaskKey,
    string SubjectId,
    int ConfirmedMinutes,
    DateTimeOffset RecordedAtApprox);

/// <summary>
/// D7 unified statistics. The top-level fields are exactly D5's FeedbackStats vocabulary; Sources
/// explains how many records came from the new store vs the legacy table (never both for the
/// same original lesson), and UnplacedLegacy keeps history that cannot be reliably day-bucketed.
/// </summary>
public sealed record UnifiedFeedbackStats(
    DateOnly From,
    DateOnly To,
    int ConfirmedMinutes,
    int RecordCount,
    int StudiedRecordCount,
    IReadOnlyList<FeedbackDayStats> Days,
    IReadOnlyList<FeedbackWeekStats> Weeks,
    UnifiedFeedbackSources Sources,
    IReadOnlyList<UnplacedLegacyFeedback> UnplacedLegacy);

/// <summary>
/// One month of the all-history month index (U3 records page): only months that contain at
/// least one record with a stored confirmed duration. Minutes are the confirmed minutes from
/// the unified per-lesson record (D5 explicit duration wins, legacy fallback applies); zero-minute
/// records count in RecordCount but not in StudiedRecordCount. Legacy minutes without a surviving
/// original lesson are never placed into a month, they are reported separately in
/// <see cref="UnifiedFeedbackMonths"/>.
/// </summary>
public sealed record FeedbackMonthSummary(
    DateOnly Month,
    int ConfirmedMinutes,
    int RecordCount,
    int StudiedRecordCount);

/// <summary>
/// All-history month index plus the legacy rows that cannot be placed on a day. Read-only:
/// computing it never migrates, rewrites or deletes a legacy PlanLaunchTasks row.
/// </summary>
public sealed record UnifiedFeedbackMonths(
    IReadOnlyList<FeedbackMonthSummary> Months,
    int UnplacedLegacyRecordCount,
    int UnplacedLegacyConfirmedMinutes);
