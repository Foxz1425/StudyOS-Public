// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace StudyLife.Shared.CoreOnly;

[JsonConverter(typeof(JsonStringEnumConverter<SnapshotValidity>))]
public enum SnapshotValidity
{
    /// <summary>No snapshot, an invalid snapshot, or "now" is before the effective coverage.</summary>
    Unknown,
    Valid,
    /// <summary>Structurally valid, but "now" has reached/exceeded CoverageEnd.</summary>
    Expired,
    Invalid,
}

[JsonConverter(typeof(JsonStringEnumConverter<ClassPhase>))]
public enum ClassPhase
{
    Unknown,
    BeforeClass,
    Preparation,
    InClass,
    WrapUp,
    /// <summary>Generic break ("休息"), including a lunch gap without an explicit lunch marker.</summary>
    Break,
    LunchBreak,
    AfterSchool,
    NoClass,
    Expired,
}

[JsonConverter(typeof(JsonStringEnumConverter<ReminderEventType>))]
public enum ReminderEventType
{
    Preparation,
    ClassStart,
    WrapUp,
    ClassEnd,
    ClassEndAndStart,
    LunchEnd,
}

[JsonConverter(typeof(JsonStringEnumConverter<TimetableIssueCode>))]
public enum TimetableIssueCode
{
    SnapshotMissing,
    InvalidAccountId,
    InvalidVersion,
    InvalidCoverage,
    InvalidClassRecord,
    MissingClassId,
    MissingSubject,
    InvalidClassInterval,
    ClassOutsideCoverage,
    DuplicateClassCollapsed,
    ConflictingClassId,
    OverlappingClasses,
    InvalidDayRecord,
    ConflictingDay,
    DuplicateDayCollapsed,
    InvalidDayLunchMarker,
    LunchOverlapsClass,
    InvalidDayDismissal,
    DayCompletenessNotCovered,
    CoverageNotStarted,
}

public sealed record TimetableIssue(
    TimetableIssueCode Code,
    bool IsFatal,
    string? ClassId = null,
    string? Detail = null);

/// <summary>One active class occurrence in the effective timetable.</summary>
/// <remarks>
/// <see cref="Teacher"/> is only ever the confirmed teacher ("verified" source). The declared
/// timetable candidate and its verification state are exposed separately so a UI can show
/// "yet to be verified" without a reminder or clock decision ever pretending it is confirmed.
/// The two extra members are optional so existing snapshots/wire producers remain valid.
/// </remarks>
public sealed record ClassOccurrence(
    string ClassId,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string Subject,
    string? Teacher,
    string? Topic,
    string? ActionText,
    string? TeacherCandidate = null,
    string? TeacherStatus = null);

public sealed record LunchWindow(DateTimeOffset StartsAt, DateTimeOffset EndsAt);

/// <summary>
/// Optional per-day metadata. IsComplete may only be true when the source really knows the whole
/// school day for that local date; the engine additionally requires the local day to be fully
/// inside the snapshot coverage. Days without a record are treated as incomplete.
/// </summary>
public sealed record TimetableDay(
    DateOnly Date,
    bool IsComplete,
    LunchWindow? Lunch = null,
    DateTimeOffset? DismissalAt = null);

/// <summary>
/// The effective timetable snapshot handed to D2. Instants may carry any offset; the engine
/// normalizes them to UTC. Coverage is the half-open interval [CoverageStart, CoverageEnd).
/// </summary>
public sealed record TimetableSnapshot(
    int AccountId,
    long Version,
    DateTimeOffset SyncedAt,
    DateTimeOffset CoverageStart,
    DateTimeOffset CoverageEnd,
    IReadOnlyList<ClassOccurrence> Classes,
    IReadOnlyList<TimetableDay> Days);

public sealed record SnapshotValidation(
    TimetableSnapshot? NormalizedSnapshot,
    bool IsValid,
    IReadOnlyList<TimetableIssue> Issues)
{
    public IReadOnlyList<ClassOccurrence> Classes => NormalizedSnapshot?.Classes ?? [];
    public IReadOnlyList<TimetableDay> Days => NormalizedSnapshot?.Days ?? [];
}

/// <summary>Configurable auxiliary reminder leads. The shared engine defaults to five minutes;
/// the StudyOS product explicitly disables wrap-up reminders in its server composition so the
/// classroom clock shows remaining time naturally and only start/preparation bells remain.</summary>
public sealed record ReminderOptions(
    int PreparationLeadMinutes = 5,
    int WrapUpLeadMinutes = 5,
    int LunchEndLeadMinutes = 5,
    int MinimumAuxiliaryClassMinutes = 20)
{
    public static ReminderOptions Default { get; } = new();

    public void Validate()
    {
        if (PreparationLeadMinutes is < 0 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(PreparationLeadMinutes));
        if (WrapUpLeadMinutes is < 0 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(WrapUpLeadMinutes));
        if (LunchEndLeadMinutes is < 0 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(LunchEndLeadMinutes));
        if (MinimumAuxiliaryClassMinutes is < 0 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(MinimumAuxiliaryClassMinutes));
    }
}

public sealed record ClassClockStatus(
    DateTimeOffset AsOf,
    SnapshotValidity Validity,
    ClassPhase Phase,
    DateOnly Date,
    ClassOccurrence? PreviousClass,
    ClassOccurrence? CurrentClass,
    ClassOccurrence? NextClass,
    DateTimeOffset? NextBoundary,
    bool DayIsComplete,
    bool DayHasLunchWindow,
    IReadOnlyList<TimetableIssue> Issues,
    DateTimeOffset? LunchStartsAt = null,
    DateTimeOffset? LunchEndsAt = null);

/// <summary>
/// One D2 event. EventId is account + source class + type + absolute trigger instant (UTC ticks);
/// Version is deliberately NOT part of the identity. RelatedClassIds preserves both classes for a
/// merged end/start boundary. ClassStartsAt/ClassEndsAt, Subject and the text fields describe the
/// actionable target class (for ClassEndAndStart that is the starting class).
/// </summary>
public sealed record ReminderEvent(
    string EventId,
    int AccountId,
    long Version,
    string SourceClassId,
    string TargetClassId,
    IReadOnlyList<string> RelatedClassIds,
    ReminderEventType Type,
    DateTimeOffset TriggerAt,
    bool IsPrimary,
    bool IsDismissal,
    string Subject,
    string? FirstStep,
    string? OriginalActionText,
    string? Topic,
    DateTimeOffset ClassStartsAt,
    DateTimeOffset ClassEndsAt,
    string Title,
    string ShortText,
    string Body);

public sealed record ReminderPlan(
    int AccountId,
    long Version,
    DateTimeOffset SyncedAt,
    DateTimeOffset CoverageStart,
    DateTimeOffset CoverageEnd,
    DateTimeOffset GeneratedAt,
    SnapshotValidity Validity,
    IReadOnlyList<ReminderEvent> Events,
    IReadOnlyList<TimetableIssue> Issues);

public sealed record ClassClockResult(
    ClassClockStatus Status,
    ReminderPlan Plan);

public sealed record ReminderReconciliation(
    DateTimeOffset AsOf,
    ReminderPlan? Previous,
    ReminderPlan Current,
    IReadOnlyList<ReminderEvent> Added,
    IReadOnlyList<ReminderEvent> Updated,
    IReadOnlyList<ReminderEvent> Unchanged,
    IReadOnlyList<ReminderEvent> Removed,
    IReadOnlyList<ReminderEvent> IgnoredCurrentEvents,
    bool CoverageChanged,
    bool CoverageGap);

public static class ReminderEventIdentity
{
    /// <summary>
    /// Stable de-duplication key. Version is intentionally absent; a new plan version with the same
    /// account, source class, event type and trigger instant produces the same id.
    /// </summary>
    public static string Create(
        int accountId,
        string sourceClassId,
        ReminderEventType type,
        DateTimeOffset triggerAt)
    {
        var ticks = triggerAt.UtcDateTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var account = accountId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"evt:{account}:{Uri.EscapeDataString(sourceClassId)}:{type}:{ticks}";
    }
}
