// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Data;

/// <summary>
/// Versioned, user-owned long-term study plan (StudyOS fork). One row per imported plan document;
/// everything below hangs off it. Replaces nothing of the original StudyAtrium model: the plan
/// references a <see cref="StudyProgramEntity"/> and its <see cref="CustomCourseEntity"/> rows
/// (the visible course ids are shifted by StudyProgramCatalog.CustomCourseIdOffset), so the
/// existing calendar, goals, notes and stats keep working unchanged.
///
/// The plan is deliberately NOT derived at render time from the seed file: an imported version is
/// frozen data (master says the database is the single source of truth), so later changes to the
/// seed only take effect through another import, which is recorded in
/// <see cref="PlanImportEntity"/>.
/// </summary>
public class PlanProfileEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int StudyProgramId { get; set; }
    public string Name { get; set; } = "";
    public string Timezone { get; set; } = "Asia/Shanghai";
    public DateTime PlannedStart { get; set; }
    /// <summary>Provisional until the official 2027 schedule is published - see ExamDateStatus.</summary>
    public DateTime? ExamFirstDay { get; set; }
    public string ExamDateStatus { get; set; } = "";
    public int TargetScore { get; set; }
    /// <summary>"stretch_not_prediction" for the 600-point goal.</summary>
    public string TargetKind { get; set; } = "";
    /// <summary>The demo's 2026-09 reference total, explicitly NOT the latest score.</summary>
    public int ReferenceTotalScore { get; set; }
    public int HistoricalRecoveryLow { get; set; }
    public int HistoricalRecoveryHigh { get; set; }
    public int StandardWeeklyMinutes { get; set; }
    public int LowLoadWeeklyMinutes { get; set; }
    public bool SundayRest { get; set; } = true;
    /// <summary>False until the user confirms real daily availability (boarding, devices, sleep,
    /// school permission). While false the timetable is a plan template and the planner must not
    /// occupy the calendar automatically.</summary>
    public bool AvailabilityConfirmed { get; set; }
    public string? AvailabilityNote { get; set; }
    /// <summary>JSON object: date (yyyy-MM-dd) -> ideal total checkpoint.</summary>
    public string MonthlyCheckpointsJson { get; set; } = "{}";
    /// <summary>JSON object: the source document's explicit rules (planned is not completed, ...).</summary>
    public string RulesJson { get; set; } = "{}";
    /// <summary>JSON array: the mastery scale definitions (unassessed, L0-L4).</summary>
    public string MasteryScaleJson { get; set; } = "[]";
    /// <summary>JSON array: items that stay unverified (availability, scores, catalogues, ...).</summary>
    public string PendingVerificationJson { get; set; } = "[]";
    public string SourceVersion { get; set; } = "";
    public string SeedHash { get; set; } = "";
    public int SeedSchemaVersion { get; set; } = 1;
    /// <summary>"active" or "archived" (a newer import archives the previous profile).</summary>
    public string Status { get; set; } = "active";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>One of the five fixed phases (I 基础重建 ... V 考前冲刺).</summary>
public class PlanPhaseEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int PlanProfileId { get; set; }
    public int Order { get; set; }
    public string Name { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string Goal { get; set; } = "";
    public string Status { get; set; } = "planned";
}

/// <summary>Teaching week W01-W12 plus the BUFFER week (13 rows).</summary>
public class PlanWeekEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int PlanProfileId { get; set; }
    public string Code { get; set; } = "";
    public string SourceLabel { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public int Order { get; set; }
    public bool IsBuffer { get; set; }
}

/// <summary>
/// Chapter goal of one subject in one teaching week (78 rows). Mastery is the plan's intended
/// state; it is only ever changed by a real assessment (MasteryRecordEntity), never by watching
/// a video. Startup-week tasks use the same row (Task/Acceptance filled in).
/// </summary>
public class PlanGoalEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int PlanWeekId { get; set; }
    /// <summary>Effective course id (StudyProgramCatalog.CustomCourseIdOffset + CustomCourseEntity.Id).</summary>
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string TopicScope { get; set; } = "";
    /// <summary>"planned" (never "completed" without user confirmation).</summary>
    public string Status { get; set; } = "planned";
    /// <summary>unassessed / L0 / L1 / L2 / L3 / L4.</summary>
    public string Mastery { get; set; } = "unassessed";
    /// <summary>Comma-separated ids of lessons verified against a real resource (not "watched").</summary>
    public string VerifiedLessonIds { get; set; } = "";
    public string? Task { get; set; }
    public string? Acceptance { get; set; }
}

/// <summary>Per-subject configuration: tentative teacher, weekly minutes, score targets, training focus.</summary>
public class PlanSubjectEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int PlanProfileId { get; set; }
    public int CourseId { get; set; }
    public string Name { get; set; } = "";
    public string TeacherMain { get; set; } = "";
    public string TeacherSupplementary { get; set; } = "";
    public string Strategy { get; set; } = "";
    /// <summary>e.g. "tentative_pending_trial_and_assessment" - never claim a teacher was verified.</summary>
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
}

/// <summary>
/// One course-catalogue item (19 math folders, other subjects later). ExternalId is the stable
/// mapping key ("MATH-01"), never the display folder name.
/// </summary>
public class PlanCurriculumItemEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int PlanProfileId { get; set; }
    public int CourseId { get; set; }
    public string ExternalId { get; set; } = "";
    public string FolderNumber { get; set; } = "";
    public string Name { get; set; } = "";
    public string Usage { get; set; } = "";
    public string TargetWeek { get; set; } = "";
    /// <summary>planned / in_progress / done - only user-confirmed progress sets done.</summary>
    public string Status { get; set; } = "planned";
    /// <summary>Deliberately null until a real file list confirms the duration; never invented.</summary>
    public int? VerifiedTotalDurationMinutes { get; set; }
}

/// <summary>
/// One of the two fixed timetable groups (Mon/Wed/Fri or Tue/Thu/Sat). Slots are rows below so
/// capacity checks and later generation read real times instead of parsing labels.
/// </summary>
public class PlanTimetableEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int PlanProfileId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>ISO weekday numbers, comma separated (1=Monday ... 7=Sunday).</summary>
    public string IsoWeekdays { get; set; } = "";
    public int StandardMinutes { get; set; }
    public string? Note { get; set; }
}

public class PlanTimetableSlotEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int PlanTimetableId { get; set; }
    public int Order { get; set; }
    public string Period { get; set; } = "";
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }
    public int Minutes { get; set; }
    public string Label { get; set; } = "";
    /// <summary>Effective course id, or null for a break / optional catch-up.</summary>
    public int? CourseId { get; set; }
    public string TaskType { get; set; } = "";
    public bool Optional { get; set; }
    public bool CountsTowardStandardLoad { get; set; }
}

/// <summary>
/// Audit record of one import attempt. (AuthUserId, SeedHash) is unique, which is what makes
/// re-importing the same seed version a no-op instead of duplicating tasks.
/// </summary>
public class PlanImportEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int? PlanProfileId { get; set; }
    public string SeedSchema { get; set; } = "";
    public int SeedSchemaVersion { get; set; }
    public string SeedHash { get; set; } = "";
    public string SourceVersion { get; set; } = "";
    /// <summary>previewed / applied / superseded / rejected.</summary>
    public string Status { get; set; } = "previewed";
    /// <summary>JSON summary of what was written (counts, course ids, program id).</summary>
    public string SummaryJson { get; set; } = "{}";
    public string? ErrorJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
}

/// <summary>
/// Knowledge-mastery evidence for one course/topic (L0-L4). Independent from lesson playback and
/// task completion: only an independent assessment may create/advance a record.
/// </summary>
public class MasteryRecordEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string Topic { get; set; } = "";
    /// <summary>unassessed / L0 / L1 / L2 / L3 / L4.</summary>
    public string Level { get; set; } = "unassessed";
    public string Evidence { get; set; } = "";
    /// <summary>correct / total of the representative independent check, when known.</summary>
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public DateTime AssessedAt { get; set; }
    /// <summary>manual / ai / import - who recorded it.</summary>
    public string Source { get; set; } = "manual";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// One exam result. Raw and scaled scores are separate columns and never derived from each other
/// (the 2026-09 chemistry/biology type is unknown, so both stay optional).
/// </summary>
public class ExamResultEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>Null for a total-score row.</summary>
    public int? CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime ExamDate { get; set; }
    public decimal? RawScore { get; set; }
    public decimal? ScaledScore { get; set; }
    public int? Rank { get; set; }
    public string? PaperDifficulty { get; set; }
    public string? Note { get; set; }
    /// <summary>manual / reference_2026_09 / import.</summary>
    public string Source { get; set; } = "manual";
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Playback progress of one video lesson, deliberately separate from mastery: a finished video
/// proves nothing about being able to solve problems. Supports resuming a long lesson across days.
/// </summary>
public class LessonProgressEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int CourseId { get; set; }
    public int? CurriculumItemId { get; set; }
    public string ResourceTitle { get; set; } = "";
    public int PositionSeconds { get; set; }
    public int? TotalSeconds { get; set; }
    public bool IsCompleted { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// Per-user OpenAI-compatible endpoint configuration. The API key is stored AES-GCM encrypted
/// (SecretBox, instance key in SystemSecrets) and never leaves the server; the DTO only carries a
/// masked hint.
/// </summary>
public class AiEndpointEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string Model { get; set; } = "deepseek-chat";
    public string ProtectedApiKey { get; set; } = "";
    /// <summary>Last four characters, for "key set ...abcd" - never enough to use the key.</summary>
    public string ApiKeyHint { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 90;
    public bool Enabled { get; set; }
    /// <summary>Explicit data-sharing consent; AI calls are refused while null.</summary>
    public DateTime? ConsentGivenAt { get; set; }
    public DateTime? LastTestAt { get; set; }
    public string? LastTestStatus { get; set; }
    public string? LastTestMessage { get; set; }
    public long TotalPromptTokens { get; set; }
    public long TotalCompletionTokens { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// A validated schedule-proposal change set: previewed, then applied (sessions created with
/// RecurrenceGroupId "ai-{id}") or discarded. Rollback deletes only those still-untouched
/// sessions and never real study records.
/// </summary>
public class AiChangeSetEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string Kind { get; set; } = "schedule";
    /// <summary>draft / applied / rolled_back / rejected / superseded.</summary>
    public string Status { get; set; } = "draft";
    public string Title { get; set; } = "";
    public string RequestText { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>JSON: the validated proposal items plus the deterministic validation result.</summary>
    public string PayloadJson { get; set; } = "{}";
    public string? ValidationJson { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
    public DateTime? RolledBackAt { get; set; }
}
