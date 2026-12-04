// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared;

// Portable form of the StudyOS long-term plan (Gaokao 2027) for the JSON backup/export.
//
// Unlike the API DTOs in StudyPlanDtos.cs these carry the database ids (needed to rebuild the
// references between plan profile → weeks → goals, timetables → slots and lesson progress →
// curriculum items on import) plus the fields that are deliberately not on the wire UI (the raw
// JSON rule/scale documents, import audit rows and the AI change log).
//
// What is NOT here: the AI provider's encrypted API key (AiEndpointEntity.ProtectedApiKey). The
// provider configuration is exported read-only as AccountExportDto.AiProvider, without the key -
// an export file must never become a usable credential.
public class StudyPlanExportDto
{
    public List<PlanProfileExportDto> Profiles { get; set; } = [];
    public List<PlanPhaseExportDto> Phases { get; set; } = [];
    public List<PlanWeekExportDto> Weeks { get; set; } = [];
    public List<PlanGoalExportDto> Goals { get; set; } = [];
    public List<PlanSubjectExportDto> Subjects { get; set; } = [];
    public List<PlanCurriculumItemExportDto> CurriculumItems { get; set; } = [];
    public List<PlanTimetableExportDto> Timetables { get; set; } = [];
    public List<PlanTimetableSlotExportDto> TimetableSlots { get; set; } = [];
    public List<PlanImportExportDto> Imports { get; set; } = [];
    /// <summary>Independent-assessment records (L0-L4) - the real mastery evidence.</summary>
    public List<MasteryRecordExportDto> MasteryRecords { get; set; } = [];
    /// <summary>Exam results, raw and scaled scores kept apart.</summary>
    public List<ExamResultExportDto> ExamResults { get; set; } = [];
    /// <summary>Video lesson playback positions (never mastery, but real user data).</summary>
    public List<LessonProgressExportDto> LessonProgress { get; set; } = [];
    /// <summary>The AI change log: requests, proposals, validation results, apply/rollback times.</summary>
    public List<AiChangeSetExportDto> AiChangeSets { get; set; } = [];

    // V5.0 launch layer: the first-week tasks written into the calendar and the user's own
    // Netdisk resource index (links included - they are the user's data, not a secret token).
    public List<PlanResourceRootExportDto> ResourceRoots { get; set; } = [];
    public List<PlanResourceAssetExportDto> ResourceAssets { get; set; } = [];
    public List<PlanLaunchTaskExportDto> LaunchTasks { get; set; } = [];
    public List<PlanTaskAssetExportDto> TaskAssets { get; set; } = [];
    public List<PlanDayStateExportDto> DayStates { get; set; } = [];
}

public class PlanResourceRootExportDto
{
    public int Id { get; set; }
    public string Key { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string CloudBreadcrumbJson { get; set; } = "[]";
    public string BreadcrumbStatus { get; set; } = "";
    public string? FolderUrl { get; set; }
    public string BindingState { get; set; } = "unbound";
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public class PlanResourceAssetExportDto
{
    public int Id { get; set; }
    public string Key { get; set; } = "";
    public string RootKey { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MediaKind { get; set; } = "";
    public string EvidenceState { get; set; } = "";
    public string BindingState { get; set; } = "unbound";
    public string? FileUrl { get; set; }
    public string? FolderUrl { get; set; }
    public string? LocalPath { get; set; }
    public string? FileName { get; set; }
    public string? ContentType { get; set; }
    public long? SizeBytes { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public string MatchKeywordsJson { get; set; } = "[]";
    public string FolderHintJson { get; set; } = "[]";
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public class PlanLaunchTaskExportDto
{
    public int Id { get; set; }
    public string TaskKey { get; set; } = "";
    public int? SessionId { get; set; }
    public string SubjectId { get; set; } = "";
    public int CourseId { get; set; }
    public string TaskType { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string CompletionEvidence { get; set; } = "";
    public int StarterMinutes { get; set; }
    public string EntryState { get; set; } = "";
    public string AttemptState { get; set; } = "not_started";
    public DateTime? AnswerUnlockedAt { get; set; }
    public int? ActualMinutes { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string? Blocker { get; set; }
    public int? VideoResumeSeconds { get; set; }
    public DateTime? RunStartedAt { get; set; }
    public int AccumulatedSeconds { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class PlanTaskAssetExportDto
{
    public int Id { get; set; }
    public string TaskKey { get; set; } = "";
    public int? SessionId { get; set; }
    public string AssetKey { get; set; } = "";
    public string Role { get; set; } = "primary";
    public int SortOrder { get; set; }
    public string UnlockRule { get; set; } = "";
}

public class PlanDayStateExportDto
{
    public int Id { get; set; }
    public DateTime Date { get; set; }
    public string Mode { get; set; } = "normal";
    public int ShiftMinutes { get; set; }
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public class PlanProfileExportDto
{
    public int Id { get; set; }
    public int StudyProgramId { get; set; }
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
    public bool SundayRest { get; set; } = true;
    public bool AvailabilityConfirmed { get; set; }
    public string? AvailabilityNote { get; set; }
    public string MonthlyCheckpointsJson { get; set; } = "{}";
    public string RulesJson { get; set; } = "{}";
    public string MasteryScaleJson { get; set; } = "[]";
    public string PendingVerificationJson { get; set; } = "[]";
    public string SourceVersion { get; set; } = "";
    public string SeedHash { get; set; } = "";
    public int SeedSchemaVersion { get; set; } = 1;
    public string Status { get; set; } = "active";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class PlanPhaseExportDto
{
    public int Id { get; set; }
    public int PlanProfileId { get; set; }
    public int Order { get; set; }
    public string Name { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string Goal { get; set; } = "";
    public string Status { get; set; } = "planned";
}

public class PlanWeekExportDto
{
    public int Id { get; set; }
    public int PlanProfileId { get; set; }
    public string Code { get; set; } = "";
    public string SourceLabel { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public int Order { get; set; }
    public bool IsBuffer { get; set; }
}

public class PlanGoalExportDto
{
    public int Id { get; set; }
    public int PlanWeekId { get; set; }
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string TopicScope { get; set; } = "";
    public string Status { get; set; } = "planned";
    public string Mastery { get; set; } = "unassessed";
    public string VerifiedLessonIds { get; set; } = "";
    public string? Task { get; set; }
    public string? Acceptance { get; set; }
}

public class PlanSubjectExportDto
{
    public int Id { get; set; }
    public int PlanProfileId { get; set; }
    public int CourseId { get; set; }
    public string Name { get; set; } = "";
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
}

public class PlanCurriculumItemExportDto
{
    public int Id { get; set; }
    public int PlanProfileId { get; set; }
    public int CourseId { get; set; }
    public string ExternalId { get; set; } = "";
    public string FolderNumber { get; set; } = "";
    public string Name { get; set; } = "";
    public string Usage { get; set; } = "";
    public string TargetWeek { get; set; } = "";
    public string Status { get; set; } = "planned";
    public int? VerifiedTotalDurationMinutes { get; set; }
}

public class PlanTimetableExportDto
{
    public int Id { get; set; }
    public int PlanProfileId { get; set; }
    public string Name { get; set; } = "";
    public string IsoWeekdays { get; set; } = "";
    public int StandardMinutes { get; set; }
    public string? Note { get; set; }
}

public class PlanTimetableSlotExportDto
{
    public int Id { get; set; }
    public int PlanTimetableId { get; set; }
    public int Order { get; set; }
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

public class PlanImportExportDto
{
    public int Id { get; set; }
    public int? PlanProfileId { get; set; }
    public string SeedSchema { get; set; } = "";
    public int SeedSchemaVersion { get; set; }
    public string SeedHash { get; set; } = "";
    public string SourceVersion { get; set; } = "";
    public string Status { get; set; } = "previewed";
    public string SummaryJson { get; set; } = "{}";
    public string? ErrorJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
}

public class MasteryRecordExportDto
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
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class ExamResultExportDto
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
    public DateTime CreatedAt { get; set; }
}

public class LessonProgressExportDto
{
    public int Id { get; set; }
    public int CourseId { get; set; }
    public int? CurriculumItemId { get; set; }
    public string ResourceTitle { get; set; } = "";
    public int PositionSeconds { get; set; }
    public int? TotalSeconds { get; set; }
    public bool IsCompleted { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class AiChangeSetExportDto
{
    public int Id { get; set; }
    public string Kind { get; set; } = "schedule";
    public string Status { get; set; } = "draft";
    public string Title { get; set; } = "";
    public string RequestText { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>The validated proposal (no secrets; may contain the user's own request/answer).</summary>
    public string PayloadJson { get; set; } = "{}";
    public string? ValidationJson { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
    public DateTime? RolledBackAt { get; set; }
}
