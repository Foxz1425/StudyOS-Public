// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Data;

/// <summary>
/// V5.3.4: one row per user for the auto-scheduling mode. It deliberately stores only the mode
/// (enabled by an explicit one-time action), the last check's outcome and a short-lived run lease.
/// Scheduled sessions remain ordinary Sessions/PlanLaunchTasks, owned by an auto-rule AI change
/// set, so the existing calendar, execution loop, protection rules and rollback keep working.
/// </summary>
public class PlanAutoScheduleStateEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public bool Enabled { get; set; }
    /// <summary>The first explicit activation. Null means the mode has never been enabled.</summary>
    public DateTime? FirstEnabledAt { get; set; }
    /// <summary>The most recent activation (after a pause it is set again).</summary>
    public DateTime? EnabledAt { get; set; }
    public DateTime? PausedAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    public string LastStatus { get; set; } = "never";
    public string LastMessage { get; set; } = "";
    public DateTime? LastHorizonEnd { get; set; }
    /// <summary>D7: the last run that actually completed a full rolling-horizon pass
    /// ("filled" or "up_to_date"). Unlike LastRunAt/LastStatus (which are overwritten by a later
    /// failure or pause), this is the evidence the classroom clock uses to declare a local day
    /// "complete" (before-class / after-school / no-class). Null until such a run succeeds.</summary>
    public DateTime? LastSuccessRunAt { get; set; }
    /// <summary>Inclusive last date the last successful run considered (same value the run
    /// reported as its horizon end, capped at the day before the exam).</summary>
    public DateTime? LastSuccessHorizonEnd { get; set; }
    public int? LastChangeSetId { get; set; }
    /// <summary>When the first activation took care of old unconfirmed schedule drafts.</summary>
    public DateTime? DraftTakeoverAt { get; set; }
    /// <summary>Short DB lease so an API run and the daily background check cannot both fill the
    /// same blank slots at once. Cleared on exit; an expired lease is reclaimed after a crash.</summary>
    public DateTime? RunLeaseUntil { get; set; }
    public string? RunLeaseOwner { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
