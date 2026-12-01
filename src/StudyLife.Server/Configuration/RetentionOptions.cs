// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel.DataAnnotations;

namespace StudyLife.Server.Configuration;

/// <summary>
/// How long rows that have outlived their purpose stay in the database before the daily
/// <see cref="Services.DataRetentionCleaner"/> removes them (GDPR storage limitation, Art. 5(1)(e)).
/// Env-var form: <c>Retention__InviteDays=30</c>. Every value is in days and must be at least 1.
/// Expired login sessions have no setting: they are useless the moment they expire.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    /// <summary>Invites are deleted this long after they were used or after they expired.</summary>
    [Range(1, 3650)]
    public int InviteDays { get; set; } = 30;

    /// <summary>A recovery code is deleted this long after it was spent.</summary>
    [Range(1, 3650)]
    public int UsedRecoveryCodeDays { get; set; } = 30;

    /// <summary>An additional passkey that nobody approved on a signed-in device is deleted
    /// after this long.</summary>
    [Range(1, 3650)]
    public int UnapprovedPasskeyDays { get; set; } = 7;

    /// <summary>A push subscription older than this is deleted when its owner has not used any
    /// session for as long (the subscription itself has no "last used" column; a signed-in or
    /// recently active account keeps its devices).</summary>
    [Range(1, 3650)]
    public int InactivePushSubscriptionDays { get; set; } = 180;

    /// <summary>A push-relay registration is deleted this long after its ticket expired. The
    /// default is the relay's renewal window (relay.v1: a ticket can be renewed for 60 days after
    /// its expiry and never after that), so the row goes exactly when it has become useless. A
    /// lower value drops a device that has not opened the app for that long; it registers again
    /// at its next start.</summary>
    [Range(1, 3650)]
    public int ExpiredRelayTicketDays { get; set; } = 60;

    /// <summary>"Already sent" markers of session, inactivity and motivation reminders are deleted
    /// after this long (a session reminder window is at most 61 minutes, inactivity and motivation
    /// markers deduplicate per calendar day). Achievement and course-goal markers are not aged by
    /// time: they deduplicate until the achievement category or the goal is gone. Per-week and
    /// per-month markers (weekly nudge, almost-done push, weekly/monthly report) are kept for 8 and
    /// 32 days regardless of this value.</summary>
    [Range(1, 3650)]
    public int ReminderMarkerDays { get; set; } = 2;

    /// <summary>The safety copy taken before a restore holds every account's data of the moment: it
    /// is deleted after this long, next to the weekly dumps' four weeks.</summary>
    [Range(1, 3650)]
    public int PreRestoreBackupDays { get; set; } = 28;

    /// <summary>How long the erasure journal (deleted accounts and consent withdrawals: user id and
    /// time, nothing else) keeps an entry. It has to cover the oldest database backup that could
    /// still be restored: the weekly dumps span four weeks and the safety copies before a restore
    /// 28 days, so the default adds a margin. Operators who keep older backups elsewhere raise it;
    /// restoring a backup older than this brings back what the journal no longer remembers.</summary>
    [Range(1, 3650)]
    public int ErasureJournalDays { get; set; } = 90;
}
