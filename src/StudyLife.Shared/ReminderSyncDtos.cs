// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared;

// D4 (core-only) reminder plan contract.
//
// This is the *only* data that crosses from the authenticated StudyOS page to the device-side
// reminder store. It is deliberately smaller than StudySessionDto: no notes, no completion
// flags, no timer state, no course colours, no account/session credentials. The page fetches
// it from GET /api/reminder-sync/snapshot with the existing X-Session-Token session and hands
// the JSON to the native WebView bridge; the native side never reads the token.
//
// Semantics (shared by the D4 server adapter, the JS sync module and the Android store):
//  * time is an absolute instant in UTC (DateTimeOffset serialised as "....Z"); display decides
//    its own zone (Asia/Shanghai for StudyOS);
//  * intervals are [start, end);
//  * OccurrenceId is stable for the lifetime of the scheduled class, even when the class is
//    moved (same row => same id);
//  * Events are D2's future reminder list. D4 does not invent event policy; until D2 is wired
//    the server adapter returns an empty list. The stable event identity is derived by the
//    device from account scope + occurrence id + event type + trigger instant.
//  * CoverageEnd is the instant up to which the snapshot enumerates *all* classes; it is not
//    "the last class in the list". Missing classes beyond CoverageEnd are unknown, not absent.
//  * PlanVersion versions the complete content of `occurrences` + `events` (and the optional
//    `lunchWindows` when non-empty) for the account. Identical content => identical version, even
//    after a server restart. A new version with a different flavour (content digest) must never
//    reuse an old version string. Snapshots without lunch windows keep the legacy version/digest.
public static class ReminderSyncContract
{
    public const int Schema = 1;

    /// <summary>Rolling horizon of the server-side auto schedule: "today" plus 14 days.</summary>
    public const int HorizonDays = 14;

    /// <summary>Hard cap on occurrences in one snapshot. The server shrinks CoverageEnd instead
    /// of sending an incomplete list.</summary>
    public const int MaxOccurrences = 500;

    /// <summary>Serialised-size budget for occurrences in one snapshot (bytes, conservative).</summary>
    public const int MaxOccurrenceBytes = 192 * 1024;
}

public sealed class ReminderScheduleSnapshotDto
{
    public int Schema { get; set; } = ReminderSyncContract.Schema;

    /// <summary>Opaque account scope ("account:{authUserId}"). Never a token.</summary>
    public string AccountScope { get; set; } = "";

    /// <summary>Opaque version of the snapshot content (occurrences + events).</summary>
    public string PlanVersion { get; set; } = "";

    /// <summary>Server instant at which the snapshot was produced (UTC).</summary>
    public DateTimeOffset GeneratedAt { get; set; }

    /// <summary>First instant for which the occurrence list is complete (UTC, inclusive).</summary>
    public DateTimeOffset CoverageStart { get; set; }

    /// <summary>First instant for which the occurrence list is NOT complete (UTC, exclusive).</summary>
    public DateTimeOffset CoverageEnd { get; set; }

    public List<ReminderOccurrenceDto> Occurrences { get; set; } = [];

    public List<ReminderEventDto> Events { get; set; } = [];

    /// <summary>
    /// Optional actual protected lunch windows from the effective timetable policy (UTC,
    /// half-open [StartAt, EndAt), fully inside the snapshot coverage). Empty for snapshots with
    /// no known lunch windows; old snapshots without the field parse as empty.
    /// </summary>
    public List<ReminderLunchWindowDto> LunchWindows { get; set; } = [];
}

public sealed class ReminderLunchWindowDto
{
    public DateTimeOffset StartAt { get; set; }

    public DateTimeOffset EndAt { get; set; }
}

public sealed class ReminderOccurrenceDto
{
    /// <summary>Stable class-occurrence identity, e.g. "session:123".</summary>
    public string OccurrenceId { get; set; } = "";

    public DateTimeOffset StartAt { get; set; }

    public DateTimeOffset EndAt { get; set; }

    public string Subject { get; set; } = "";

    /// <summary>Unknown => null; never guessed.</summary>
    public string? Teacher { get; set; }

    public string? Topic { get; set; }

    /// <summary>Verbatim first-step/task text from the existing task; null when unknown.</summary>
    public string? ActionText { get; set; }
}

public sealed class ReminderEventDto
{
    public string OccurrenceId { get; set; } = "";

    /// <summary>D2 event type token, e.g. "start" / "ending_soon" (safe id charset).</summary>
    public string EventType { get; set; } = "";

    public DateTimeOffset TriggerAt { get; set; }

    /// <summary>Plan version the event was generated for; empty => snapshot PlanVersion.</summary>
    public string Version { get; set; } = "";

    public string? Title { get; set; }

    public string? Body { get; set; }

    /// <summary>Occurrence the notification is about; empty => OccurrenceId.</summary>
    public string? TargetOccurrenceId { get; set; }
}
