// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel.DataAnnotations;

namespace StudyLife.Shared;

// Wire types of the StudyOS long-term study plan (Gaokao 2027). Deliberately separate from the
// original StudyAtrium DTOs: the plan is an additive model that references the same course ids,
// so existing calendar/stats/goal endpoints stay untouched.

/// <summary>The complete, frozen state of the active plan as the client renders it.</summary>
public class StudyPlanOverviewDto
{
    public int ProgramId { get; set; }
    public int PlanProfileId { get; set; }
    public string Name { get; set; } = "";
    public string Timezone { get; set; } = "Asia/Shanghai";
    public DateTime PlannedStart { get; set; }
    public DateTime? ExamFirstDay { get; set; }
    public string ExamDateStatus { get; set; } = "";
    public int TargetScore { get; set; }
    public string TargetKind { get; set; } = "";
    public int ReferenceTotalScore { get; set; }
    public int HistoricalRecoveryLow { get; set; }
    public int HistoricalRecoveryHigh { get; set; }
    public int StandardWeeklyMinutes { get; set; }
    public int LowLoadWeeklyMinutes { get; set; }
    public bool SundayRest { get; set; }
    /// <summary>V4 (historical) standard weekly minutes - the V5 launch budget is the one in force.</summary>
    public int StandardWeeklyMinutesLegacy { get; set; }
    /// <summary>Version of the effective (V5) plan document, e.g. 5.0.0.</summary>
    public string EffectivePlanVersion { get; set; } = "";
    /// <summary>Human readable provenance of the numbers shown as current.</summary>
    public string EffectivePlanSource { get; set; } = "";
    /// <summary>Last day covered by the V5 rolling topic table (2026-12-31).</summary>
    public DateTime? RollingHorizonEnd { get; set; }
    public List<PlanRollingTargetDto> RollingTargets { get; set; } = [];
    public string SourceVersion { get; set; } = "";
    public string SeedHash { get; set; } = "";
    public DateTime ImportedAt { get; set; }
    /// <summary>True while the daily availability has never been confirmed - the timetable is a template only.</summary>
    public bool ScheduleIsTemplateOnly { get; set; }
    public string? AvailabilityNote { get; set; }
    public List<PlanMonthlyCheckpointDto> MonthlyCheckpoints { get; set; } = [];
    public List<PlanSubjectDto> Subjects { get; set; } = [];
    public List<PlanPhaseDto> Phases { get; set; } = [];
    public List<PlanWeekDto> Weeks { get; set; } = [];
    public List<PlanTimetableDto> Timetables { get; set; } = [];
    /// <summary>V4 school-style timetables (08:00 …): kept for history, not the current plan.</summary>
    public List<PlanTimetableDto> HistoricalTimetables { get; set; } = [];
    public List<PlanCurriculumItemDto> Curriculum { get; set; } = [];
    public List<PlanMasteryScaleDto> MasteryScale { get; set; } = [];
    public List<string> PendingVerification { get; set; } = [];
    /// <summary>Rules in force (V5 execution policy).</summary>
    public List<string> Rules { get; set; } = [];
    /// <summary>V4 principles kept as history - not the current plan.</summary>
    public List<string> LegacyRules { get; set; } = [];
    public List<PlanDailyFallbackDto> LowDayFallback { get; set; } = [];
    public List<ExamResultDto> ExamResults { get; set; } = [];
    public List<MasteryRecordDto> Mastery { get; set; } = [];
    public PlanImportInfoDto? Import { get; set; }
}

public class PlanMonthlyCheckpointDto
{
    public DateTime Date { get; set; }
    public int TargetScore { get; set; }
}

public class PlanSubjectDto
{
    public int CourseId { get; set; }
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string Color { get; set; } = "#6C5CE7";
    public string Icon { get; set; } = "📚";
    public List<string> Topics { get; set; } = [];
    public string TeacherMain { get; set; } = "";
    public string TeacherSupplementary { get; set; } = "";
    public string Strategy { get; set; } = "";
    public string TeacherStatus { get; set; } = "";
    public string CatalogStatus { get; set; } = "";
    public int WeeklyStandardMinutes { get; set; }
    public int WeeklyLowLoadMinutes { get; set; }
    public int ReferenceScore { get; set; }
    public int TargetJanuary { get; set; }
    public int TargetFebruary { get; set; }
    public int TargetApril { get; set; }
    public int TargetGaokao { get; set; }
    public string FirstRound { get; set; } = "";
    public string SecondRound { get; set; } = "";
    public string Assessment { get; set; } = "";
    /// <summary>V4 (historical) main teacher - history only, never "the current plan".</summary>
    public string TeacherMainLegacy { get; set; } = "";
    /// <summary>V4 (historical) standard weekly minutes.</summary>
    public int WeeklyStandardMinutesLegacy { get; set; }
    /// <summary>V5 launch-week minutes for this subject (the budget in force).</summary>
    public int LaunchWeeklyMinutes { get; set; }
    /// <summary>Where the current teacher/minute values come from (V5 document vs V4 seed).</summary>
    public string EffectiveSource { get; set; } = "";
}

/// <summary>One V5 rolling topic window (the four weeks of December). The V5 document only covers
/// December; beyond 2026-12-31 there is no rolling table, and the app must say so instead of quietly
/// falling back to the V4 W01–W12 chapter order.</summary>
public class PlanRollingTargetDto
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public Dictionary<string, string> Topics { get; set; } = [];
    public string Status { get; set; } = "";
    /// <summary>True for the window that contains today.</summary>
    public bool IsCurrent { get; set; }
}

public class PlanPhaseDto
{
    public int Order { get; set; }
    public string Name { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string Goal { get; set; } = "";
    public string Status { get; set; } = "planned";
    public bool IsCurrent { get; set; }
}

public class PlanWeekDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Label { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public int Order { get; set; }
    public bool IsBuffer { get; set; }
    public bool IsCurrent { get; set; }
    public List<PlanGoalDto> Goals { get; set; } = [];
}

public class PlanGoalDto
{
    public int Id { get; set; }
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string TopicScope { get; set; } = "";
    public string Status { get; set; } = "planned";
    public string Mastery { get; set; } = "unassessed";
    public string? Task { get; set; }
    public string? Acceptance { get; set; }
}

public class PlanTimetableDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string IsoWeekdays { get; set; } = "";
    public int StandardMinutes { get; set; }
    public string? Note { get; set; }
    public List<PlanTimetableSlotDto> Slots { get; set; } = [];
}

public class PlanTimetableSlotDto
{
    public string Period { get; set; } = "";
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }
    public int Minutes { get; set; }
    public string Label { get; set; } = "";
    public int? CourseId { get; set; }
    public string TaskType { get; set; } = "";
    public bool Optional { get; set; }
    public bool CountsTowardStandardLoad { get; set; }
}

public class PlanCurriculumItemDto
{
    public string ExternalId { get; set; } = "";
    public string FolderNumber { get; set; } = "";
    public string Name { get; set; } = "";
    public string Usage { get; set; } = "";
    public string TargetWeek { get; set; } = "";
    public string Status { get; set; } = "planned";
    public int? VerifiedTotalDurationMinutes { get; set; }
}

public class PlanMasteryScaleDto
{
    public string Level { get; set; } = "";
    public string Label { get; set; } = "";
    public string Definition { get; set; } = "";
}

public class PlanDailyFallbackDto
{
    public List<int> CourseIds { get; set; } = [];
    public int Minutes { get; set; }
}

public class PlanImportInfoDto
{
    public int Id { get; set; }
    public string Status { get; set; } = "";
    public string SeedHash { get; set; } = "";
    public int SeedSchemaVersion { get; set; }
    public string SourceVersion { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
}

public class ExamResultDto
{
    public int Id { get; set; }
    public int? CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime ExamDate { get; set; }
    public decimal? RawScore { get; set; }
    public decimal? ScaledScore { get; set; }
    public int? Rank { get; set; }
    public string? PaperDifficulty { get; set; }
    public string? Note { get; set; }
    public string Source { get; set; } = "manual";
}

public class MasteryRecordDto
{
    public int Id { get; set; }
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Level { get; set; } = "unassessed";
    public string Evidence { get; set; } = "";
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public DateTime AssessedAt { get; set; }
    public string Source { get; set; } = "manual";
}

// ── Import ──────────────────────────────────────────────────────────────────

public class PlanImportIssueDto
{
    /// <summary>"error" blocks the import, "warning" is shown and can be accepted.</summary>
    public string Severity { get; set; } = "error";
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Path { get; set; }
}

public class PlanImportSummaryDto
{
    public int Subjects { get; set; }
    public int Phases { get; set; }
    public int Weeks { get; set; }
    public int Goals { get; set; }
    public int CurriculumItems { get; set; }
    public int TimetableTemplates { get; set; }
    public int TimetableSlots { get; set; }
    public int SessionTemplates { get; set; }
    public int StandardWeeklyMinutes { get; set; }
    public int LowLoadWeeklyMinutes { get; set; }
    public int TargetScore { get; set; }
    public int ReferenceTotalScore { get; set; }
    public int ExamResults { get; set; }
    public List<string> CourseNames { get; set; } = [];
}

public class PlanImportPreviewDto
{
    public string SeedHash { get; set; } = "";
    public int SeedSchemaVersion { get; set; }
    public string SourceVersion { get; set; } = "";
    public bool AlreadyApplied { get; set; }
    public bool CanApply { get; set; }
    public bool IsUpdate { get; set; }
    public DateTime? AlreadyAppliedAt { get; set; }
    public PlanImportSummaryDto Summary { get; set; } = new();
    public List<PlanImportIssueDto> Issues { get; set; } = [];
    /// <summary>Human-readable "what will change" lines (counts, replaced version, preserved data).</summary>
    public List<string> Diff { get; set; } = [];
}

public class PlanImportApplyRequestDto
{
    [MaxLength(128)]
    public string SeedHash { get; set; } = "";
    /// <summary>Must be true to replace an already imported (different) version.</summary>
    public bool AllowReplace { get; set; }
}

public class PlanImportResultDto
{
    public int PlanProfileId { get; set; }
    public int StudyProgramId { get; set; }
    public string SeedHash { get; set; } = "";
    public string Status { get; set; } = "";
    public bool NoOp { get; set; }
    public PlanImportSummaryDto Summary { get; set; } = new();
    /// <summary>Validation errors when the apply was refused (nothing was written).</summary>
    public List<PlanImportIssueDto> Issues { get; set; } = [];
}

// ── Progress ────────────────────────────────────────────────────────────────

public class UpdateMasteryRequestDto
{
    public int CourseId { get; set; }
    [MaxLength(300)]
    public string Topic { get; set; } = "";
    [MaxLength(20)]
    public string Level { get; set; } = "unassessed";
    [MaxLength(1000)]
    public string? Evidence { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
}

public class CreateExamResultRequestDto
{
    public int? CourseId { get; set; }
    [MaxLength(200)]
    public string Name { get; set; } = "";
    public DateTime ExamDate { get; set; }
    public decimal? RawScore { get; set; }
    public decimal? ScaledScore { get; set; }
    public int? Rank { get; set; }
    [MaxLength(200)]
    public string? PaperDifficulty { get; set; }
    [MaxLength(1000)]
    public string? Note { get; set; }
}

public class UpdateLessonProgressRequestDto
{
    public int CourseId { get; set; }
    public int? CurriculumItemId { get; set; }
    [MaxLength(300)]
    public string ResourceTitle { get; set; } = "";
    public int PositionSeconds { get; set; }
    public int? TotalSeconds { get; set; }
    public bool IsCompleted { get; set; }
}

// ── AI coach ────────────────────────────────────────────────────────────────

public class AiSettingsDto
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public bool HasApiKey { get; set; }
    public string ApiKeyHint { get; set; } = "";
    public int TimeoutSeconds { get; set; }
    public DateTime? ConsentGivenAt { get; set; }
    public DateTime? LastTestAt { get; set; }
    public string? LastTestStatus { get; set; }
    public string? LastTestMessage { get; set; }
    public long TotalPromptTokens { get; set; }
    public long TotalCompletionTokens { get; set; }
    public bool HasPlan { get; set; }
    /// <summary>What the coach is allowed to read, shown before consent (no secrets).</summary>
    public List<string> DataScopes { get; set; } = [];
}

public class AiSettingsUpdateDto
{
    [MaxLength(500)]
    public string BaseUrl { get; set; } = "";
    [MaxLength(200)]
    public string Model { get; set; } = "";
    /// <summary>Null/omitted = keep the stored key; empty string = remove it.</summary>
    [MaxLength(500)]
    public string? ApiKey { get; set; }
    public int TimeoutSeconds { get; set; } = 90;
    public bool Enabled { get; set; }
    public bool ConsentGiven { get; set; }
}

public class AiTestResultDto
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public long LatencyMs { get; set; }
    public string Model { get; set; } = "";
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
}

public class AiCoachRequestDto
{
    [MaxLength(4000)]
    public string Message { get; set; } = "";
    /// <summary>When true the request also asks for a concrete, validated schedule proposal.</summary>
    public bool RequestSchedule { get; set; }
    /// <summary>New-policy clients opt in to whole-period validation (50-minute fixed slots).
    /// Older clients keep the historical generic schedule validation contract.</summary>
    public bool EnforceFixedSlotPolicy { get; set; }
}

public class AiCoachResponseDto
{
    public string Reply { get; set; } = "";
    public string Model { get; set; } = "";
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public ScheduleProposalDto? Proposal { get; set; }
    /// <summary>AI-suggested mastery changes. Never written automatically - each one needs an
    /// explicit user confirmation through PUT api/studyplan/mastery.</summary>
    public List<AiMasterySuggestionDto> MasterySuggestions { get; set; } = [];
    /// <summary>False when the model answered prose without the required JSON - no writes then.</summary>
    public bool Parsed { get; set; } = true;
}

public class AiMasterySuggestionDto
{
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Level { get; set; } = "unassessed";
    public string Evidence { get; set; } = "";
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
}

public class ScheduleProposalDto
{
    public int ChangeSetId { get; set; }
    /// <summary>draft | applied | rolling_back | rolled_back - read from AiChangeSets when returned from history.</summary>
    public string Status { get; set; } = "draft";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public bool CanApply { get; set; }
    public string Model { get; set; } = "";
    public List<ScheduleProposalItemDto> Items { get; set; } = [];
    public List<string> Conflicts { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    /// <summary>Per-ISO-week load after this proposal: the target is the V5 launch budget (1440
    /// minutes); a large gap needs an explicit user confirmation before applying.</summary>
    public List<ScheduleWeekBudgetDto> WeeklyBudgets { get; set; } = [];
    /// <summary>Per-day load after this proposal: what was already planned, what this proposal adds,
    /// the resulting total and the remaining capacity. This is what "学习总量" in the preview shows.</summary>
    public List<ScheduleDayLoadDto> DayLoads { get; set; } = [];
    /// <summary>The student's own request text (sanitized), shown above the proposal so the reason
    /// for the change is visible.</summary>
    public string RequestText { get; set; } = "";
    /// <summary>True when at least one covered week is clearly short of the V5 target and the
    /// proposal spans several study days - applying it silently would misrepresent a full week.</summary>
    public bool RequiresBudgetConfirmation { get; set; }
    /// <summary>Filled only when the change set is applied: what a rollback would restore.</summary>
    public List<ScheduleSessionSnapshotDto> AppliedSnapshot { get; set; } = [];
}

/// <summary>One week's planned load vs the V5 launch budget (1440 minutes by default).</summary>
public class ScheduleWeekBudgetDto
{
    /// <summary>Monday of the ISO week.</summary>
    public DateTime WeekStart { get; set; }
    /// <summary>The V5 budget of the active mode (1440 in launch24).</summary>
    public int TargetMinutes { get; set; }
    /// <summary>Existing sessions of that week (after adjustments) plus this proposal.</summary>
    public int PlannedMinutes { get; set; }
    public int GapMinutes { get; set; }
    public int OverageMinutes { get; set; }
    /// <summary>How many distinct study days this proposal covers in that week.</summary>
    public int CoveredStudyDays { get; set; }
    /// <summary>True when this week is clearly short and the user has to confirm the shortfall.</summary>
    public bool RequiresConfirmation { get; set; }
}

/// <summary>One day's load after applying the proposal. Used by the preview to show the real
/// learning total of the day instead of only a weekly aggregate.</summary>
public class ScheduleDayLoadDto
{
    public DateTime Date { get; set; }
    public string Weekday { get; set; } = "";
    public int BudgetMinutes { get; set; }
    /// <summary>Minutes already on the calendar that day (excluding adjusted-away targets).</summary>
    public int ExistingMinutes { get; set; }
    /// <summary>Minutes this proposal adds / keeps on that day.</summary>
    public int PlannedMinutes { get; set; }
    public int TotalMinutes { get; set; }
    public int RemainingMinutes { get; set; }
    public bool OverBudget { get; set; }
}

public class ScheduleProposalItemDto
{
    public string TempId { get; set; } = "";
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string CourseColor { get; set; } = "#6C5CE7";
    /// <summary>V5 subject id (chinese/math/english/physics/chem/bio) resolved by the validator.</summary>
    public string SubjectId { get; set; } = "";
    public string? Topic { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public int Minutes { get; set; }
    public string TaskType { get; set; } = "";
    /// <summary>Concrete learning steps (V5.1: a task is never just "复习数学").</summary>
    public string? Instructions { get; set; }
    public string? Acceptance { get; set; }
    public string? WeekCode { get; set; }
    /// <summary>Stable resource ids of the plan (V5 asset keys) with their role and binding state.</summary>
    public List<ScheduleProposalResourceDto> Resources { get; set; } = [];
    /// <summary>Stable 118-mapping ids the task is aligned with (e.g. math-map-03), never a URL.</summary>
    public List<string> MappingKeys { get; set; } = [];
    /// <summary>add (default) | replace | defer - the incremental change this item performs.</summary>
    public string Action { get; set; } = "add";
    /// <summary>Existing session this item replaces or moves (resolved by the validator).</summary>
    public int? TargetSessionId { get; set; }
    /// <summary>Stable task key the model used to address an existing task (v4-launch-… or ai-…).</summary>
    public string? TargetTaskKey { get; set; }
    public string? TargetTitle { get; set; }
    public DateTime? TargetStart { get; set; }
    public DateTime? TargetEnd { get; set; }
    /// <summary>Human readable before/after diff shown in the preview.</summary>
    public List<string> Changes { get; set; } = [];
    /// <summary>Why this task is proposed / why the existing task is moved (model-authored, cleaned
    /// to natural Chinese by the server).</summary>
    public string Reason { get; set; } = "";
    /// <summary>True for every real StudyOS proposal path (automatic scheduler and AI coach). It
    /// requires the item to occupy one whole 50-minute period of the fixed seven-period day.
    /// Kept optional so older generic plan-seed tooling/tests remain wire-compatible.</summary>
    public bool StrictSlotPolicy { get; set; }
    /// <summary>Stable id shared by the two halves of one content block split beyond 50 minutes.</summary>
    public string? ContinuityGroup { get; set; }
    public int? PartIndex { get; set; }
    public int? PartCount { get; set; }
    public bool Valid { get; set; } = true;
    public List<string> Errors { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

/// <summary>A snapshot of the arrangement a change set replaced or moved, so a rollback can restore
/// it without touching anything the user really studied after confirming.</summary>
public class ScheduleSessionSnapshotDto
{
    /// <summary>add | replace | defer</summary>
    public string Action { get; set; } = "add";
    /// <summary>The created session (add/replace) or the moved session (defer).</summary>
    public int SessionId { get; set; }
    public string TaskKey { get; set; } = "";
    /// <summary>Original arrangement of the replaced / moved task (null for add).</summary>
    public int? OriginalSessionId { get; set; }
    public string? OriginalTaskKey { get; set; }
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string CourseColor { get; set; } = "#6C5CE7";
    public string SubjectId { get; set; } = "";
    public string? Topic { get; set; }
    public string? Notes { get; set; }
    public DateTime OriginalStart { get; set; }
    public DateTime OriginalEnd { get; set; }
    public string OriginalTaskType { get; set; } = "";
    public string OriginalInstructions { get; set; } = "";
    public string OriginalAcceptance { get; set; } = "";
    public string OriginalEntryState { get; set; } = "";
    public string? OriginalRecurrenceGroupId { get; set; }
    public List<ScheduleProposalResourceDto> OriginalResources { get; set; } = [];
    public List<string> Changes { get; set; } = [];
}

/// <summary>One resource a proposed task would open: the stable plan key, never a private URL.</summary>
public class ScheduleProposalResourceDto
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MediaKind { get; set; } = "";
    /// <summary>primary | after_attempt | fallback</summary>
    public string Role { get; set; } = "primary";
    /// <summary>unbound | bound - mirrors PlanResourceAssets so the user sees what is ready.</summary>
    public string BindingState { get; set; } = "unbound";
    /// <summary>visible_label / topic_only / video_not_seen … (never upgraded to "verified").</summary>
    public string EvidenceState { get; set; } = "";
    /// <summary>True when a parent folder entry exists - an entry is not a verified file.</summary>
    public bool HasFolderEntry { get; set; }
    /// <summary>The file name the user has to look for inside that folder entrance.</summary>
    public string FileNameToFind { get; set; } = "";
    /// <summary>Stable 118-mapping ids that carry this resource (topic index references).</summary>
    public List<string> MappingKeys { get; set; } = [];
}

public class ApplyScheduleRequestDto
{
    public int ChangeSetId { get; set; }
    /// <summary>Explicit confirmation of a clearly short week (weekly planned minutes below the
    /// V5 target). Without it a multi-day proposal that does not add up to the target is refused.</summary>
    public bool ConfirmShortWeek { get; set; }
}

public class ScheduleApplyResultDto
{
    public int AppliedCount { get; set; }
    public int ReplacedCount { get; set; }
    public int DeferredCount { get; set; }
    public List<int> SessionIds { get; set; } = [];
    /// <summary>V5 launch task keys created alongside the sessions (so /today can show them).</summary>
    public List<string> TaskIds { get; set; } = [];
}

public class ScheduleRollbackResultDto
{
    public int RemovedCount { get; set; }
    /// <summary>Tasks restored to their previous arrangement (replaced or moved tasks).</summary>
    public int RestoredCount { get; set; }
    public List<string> KeptReasons { get; set; } = [];
}

public class ScheduleChangeSetDto
{
    public int Id { get; set; }
    public string Status { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public int ItemCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
    public DateTime? RolledBackAt { get; set; }
}

/// <summary>
/// V5.3.4: the state of the one-time enabled automatic rolling schedule. The deterministic
/// scheduler keeps at least <see cref="FutureDaysRequired"/> days of executable timetable
/// available without asking for a per-run confirmation. It never reports planned minutes as
/// completed study.
/// </summary>
public class AutoScheduleStatusDto
{
    public bool Enabled { get; set; }
    public DateTime? EnabledAt { get; set; }
    public DateTime? PausedAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    /// <summary>never | filled | up_to_date | paused | error | exam_reached | busy</summary>
    public string LastStatus { get; set; } = "never";
    public string LastMessage { get; set; } = "";
    public DateTime? LastHorizonEnd { get; set; }
    public int? LastChangeSetId { get; set; }
    public int FutureDaysRequired { get; set; } = 14;
    public int FutureDaysCovered { get; set; }
    public DateTime? HorizonEnd { get; set; }
    public int PlannedMinutes { get; set; }
    public int ExpectedDailyMinutes { get; set; } = 350;
    public int ExpectedWeeklyMinutes { get; set; } = 2450;
    public string StartTime { get; set; } = "10:00";
    public int TodayPlannedMinutes { get; set; }
    public int TodayBudgetMinutes { get; set; } = 350;
    public DateTime? NextCheckAt { get; set; }
    public DateTime? ExamFirstDay { get; set; }
    public bool CanEnable { get; set; }
    public string? BlockedReason { get; set; }
    public List<AutoScheduleChangeDto> Changes { get; set; } = [];
}

public class AutoScheduleChangeDto
{
    public int Id { get; set; }
    public string Status { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public int ItemCount { get; set; }
    public int TotalMinutes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
    public DateTime? RolledBackAt { get; set; }
}

public class AutoScheduleUndoResultDto
{
    public ScheduleRollbackResultDto Rollback { get; set; } = new();
    public AutoScheduleStatusDto Status { get; set; } = new();
}
