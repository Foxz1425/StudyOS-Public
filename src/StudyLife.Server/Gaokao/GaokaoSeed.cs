// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace StudyLife.Server.Gaokao;

// POCOs mirroring studyos-demo-seed.json (schema studyos.gaokao_planning_seed, version 1).
// Deserialized with JsonNamingPolicy.SnakeCaseLower; the few keys whose names contain a numeric
// suffix are mapped explicitly. Nothing here is written to the database directly - the importer
// maps the document onto the Plan* entities, so a schema change only touches this file.

public sealed class GaokaoSeedDocument
{
    public string Schema { get; set; } = "";
    public int SchemaVersion { get; set; }
    public GaokaoSeedSource Source { get; set; } = new();
    public GaokaoSeedProgram Program { get; set; } = new();
    public List<GaokaoSeedSubject> Subjects { get; set; } = [];
    public List<GaokaoSeedPhase> Phases { get; set; } = [];
    public GaokaoSeedSchedule Schedule { get; set; } = new();
    public List<GaokaoSeedWeek> FirstRoundWeeks { get; set; } = [];
    public GaokaoSeedStartupWeek StartupWeek { get; set; } = new();
    public GaokaoSeedMathResources MathResources { get; set; } = new();
    public List<GaokaoSeedMasteryLevel> MasteryScale { get; set; } = [];
    public GaokaoSeedRules Rules { get; set; } = new();
    public GaokaoSeedActualRecords ActualRecords { get; set; } = new();
    public List<string> PendingVerification { get; set; } = [];
}

public sealed class GaokaoSeedSource
{
    public string Filename { get; set; } = "";
    public string Title { get; set; } = "";
    public string Version { get; set; } = "";
    public string UpdatedOn { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Note { get; set; } = "";
}

public sealed class GaokaoSeedProgram
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Timezone { get; set; } = "Asia/Shanghai";
    public string PlannedStart { get; set; } = "";
    public string ProvisionalExamFirstDay { get; set; } = "";
    public string ExamDateStatus { get; set; } = "";
    public int TargetScore { get; set; }
    public string TargetKind { get; set; } = "";
    [JsonPropertyName("reference_total_score_2026_09")]
    public int ReferenceTotalScore2026_09 { get; set; }
    public int[] HistoricalRecoveryTargetRange { get; set; } = [];
    public Dictionary<string, int> MonthlyIdealTotalCheckpoints { get; set; } = [];
    public string ScoreNote { get; set; } = "";
    public object? LatestExam { get; set; }
    public object? ConfirmedActualAvailability { get; set; }
    public object? CurrentBoardingStatus { get; set; }
    public object? SchoolDeviceAccess { get; set; }
    public object? SleepSchedule { get; set; }
}

public sealed class GaokaoSeedSubject
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public GaokaoSeedTeacherSelection TeacherSelection { get; set; } = new();
    public GaokaoSeedWeeklyMinutes WeeklyMinutes { get; set; } = new();
    [JsonPropertyName("historical_reference_score_2026_09")]
    public int HistoricalReferenceScore2026_09 { get; set; }
    public Dictionary<string, int> ScoreTargets { get; set; } = [];
    public GaokaoSeedTraining Training { get; set; } = new();
    public GaokaoSeedActualProgress ActualProgress { get; set; } = new();
}

public sealed class GaokaoSeedTeacherSelection
{
    public string Main { get; set; } = "";
    public string SupplementaryOrSpecialized { get; set; } = "";
    public string Strategy { get; set; } = "";
    public string Status { get; set; } = "";
    public string CatalogStatus { get; set; } = "";
}

public sealed class GaokaoSeedWeeklyMinutes
{
    public int Standard { get; set; }
    public int LowLoad { get; set; }
}

public sealed class GaokaoSeedTraining
{
    public string FirstRound { get; set; } = "";
    public string SecondRound { get; set; } = "";
    public string Assessment { get; set; } = "";
}

public sealed class GaokaoSeedActualProgress
{
    public List<string> CompletedTopicIds { get; set; } = [];
    public List<object> MasteryAssessments { get; set; } = [];
    public int? ActualStudyMinutes { get; set; }
    public int? LatestScore { get; set; }
}

public sealed class GaokaoSeedPhase
{
    public string Name { get; set; } = "";
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public string Goal { get; set; } = "";
    public string Status { get; set; } = "";
}

public sealed class GaokaoSeedSchedule
{
    public string Status { get; set; } = "";
    public string AppliesTo { get; set; } = "";
    public int StandardWeeklyMinutes { get; set; }
    public int LowLoadWeeklyMinutes { get; set; }
    public bool SundayRest { get; set; }
    public bool EveningFlexible { get; set; }
    public List<GaokaoSeedTimetable> Templates { get; set; } = [];
    public List<GaokaoSeedLowDayFallback> LowDayFallback { get; set; } = [];
    public string FridaySaturdayReview { get; set; } = "";
    public int OptionalExtraWeeklyMinutes { get; set; }
    public string GenerateSessionsPolicy { get; set; } = "";
}

public sealed class GaokaoSeedTimetable
{
    public int[] IsoWeekdays { get; set; } = [];
    public List<GaokaoSeedSlot> Slots { get; set; } = [];
}

public sealed class GaokaoSeedSlot
{
    public string Period { get; set; } = "";
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public int Minutes { get; set; }
    public string Label { get; set; } = "";
    public string? SubjectId { get; set; }
    public string TaskType { get; set; } = "";
    public bool Optional { get; set; }
    public bool CountsTowardStandardLoad { get; set; }
}

public sealed class GaokaoSeedLowDayFallback
{
    public string? SubjectId { get; set; }
    public List<string>? SubjectOptions { get; set; }
    public int Minutes { get; set; }
}

public sealed class GaokaoSeedWeek
{
    public string Id { get; set; } = "";
    public string SourceLabel { get; set; } = "";
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public List<GaokaoSeedGoal> Goals { get; set; } = [];
}

public sealed class GaokaoSeedGoal
{
    public string SubjectId { get; set; } = "";
    public string TopicScope { get; set; } = "";
    public string Status { get; set; } = "planned";
    public string Mastery { get; set; } = "unassessed";
    public List<string> VerifiedLessonIds { get; set; } = [];
}

public sealed class GaokaoSeedStartupWeek
{
    public string WeekId { get; set; } = "";
    public string Status { get; set; } = "planned";
    public List<GaokaoSeedStartupTask> SubjectTasks { get; set; } = [];
}

public sealed class GaokaoSeedStartupTask
{
    public string SubjectId { get; set; } = "";
    public string Task { get; set; } = "";
    public string Assessment { get; set; } = "";
    public string Status { get; set; } = "planned";
    public string Mastery { get; set; } = "unassessed";
}

public sealed class GaokaoSeedMathResources
{
    public string Status { get; set; } = "";
    public string Teacher { get; set; } = "";
    public string ResourcePath { get; set; } = "";
    public int FolderCount { get; set; }
    public int ReportedFileCount { get; set; }
    public bool FileTypesVerified { get; set; }
    public int TypicalVideoMinutesUserReported { get; set; }
    public List<GaokaoSeedCourseFolder> CourseFolders { get; set; } = [];
    public string SystemCourse { get; set; } = "";
    public List<string> Books { get; set; } = [];
    public string Note { get; set; } = "";
}

public sealed class GaokaoSeedCourseFolder
{
    public string FolderNumber { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string Usage { get; set; } = "";
    public string TargetWeek { get; set; } = "";
    public string Status { get; set; } = "planned";
    public List<object>? ActualLessonList { get; set; }
    public int? VerifiedTotalDurationMinutes { get; set; }
}

public sealed class GaokaoSeedMasteryLevel
{
    public string Level { get; set; } = "";
    public string Label { get; set; } = "";
    public string Definition { get; set; } = "";
}

public sealed class GaokaoSeedRules
{
    public List<GaokaoSeedSourceSection> SourceSections { get; set; } = [];
    public bool CompletionRequiresUserConfirmation { get; set; }
    public bool PlannedIsNotCompleted { get; set; }
    public bool MasteryRequiresIndependentAssessment { get; set; }
    public bool NeverInventMissingCoursesOrScores { get; set; }
    public bool PreserveConfirmedHistory { get; set; }
    public bool AvoidUnboundedCarryover { get; set; }
    public bool ReplanningRequiresPreviewAndConfirmation { get; set; }
}

public sealed class GaokaoSeedSourceSection
{
    public string Section { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class GaokaoSeedActualRecords
{
    public List<object> ConfirmedSessions { get; set; } = [];
    public List<object> ConfirmedCompletedTopics { get; set; } = [];
    public List<object> MasteryTests { get; set; } = [];
    public List<object> ActualStudyLogs { get; set; } = [];
    public List<object> LatestExamResults { get; set; } = [];
}
