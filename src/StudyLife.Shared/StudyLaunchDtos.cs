// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared;

// V5.0 "launch & materials" API surface: the 31 concrete first-week tasks, their cloud-resource
// locators (Baidu Netdisk links bound by the user) and the daily execution state.
//
// The intended use is "open the homepage, press start, land in today's task with its resource":
// content lives in the user's Netdisk account, StudyOS only knows WHICH subject/teacher/course/
// file to open and what to do with it. No link is ever invented - an unbound resource reports
// BindingState "unbound" and the raw filename to look for.

/// <summary>Static counts of the embedded V5 launch document (used by the validator/tests).</summary>
public class LaunchPlanSummaryDto
{
    public string Version { get; set; } = "";
    public int Tasks { get; set; }
    public int TotalMinutes { get; set; }
    public int StudyDays { get; set; }
    /// <summary>date (yyyy-MM-dd) → minutes.</summary>
    public Dictionary<string, int> MinutesByDate { get; set; } = [];
    /// <summary>V5 subject id → minutes.</summary>
    public Dictionary<string, int> MinutesBySubject { get; set; } = [];
    public int Roots { get; set; }
    public int Assets { get; set; }
    public int BoundAssets { get; set; }
    /// <summary>118 topic/curriculum mappings carried by the V5 document (not 118 videos).</summary>
    public int CatalogMappings { get; set; }
}

/// <summary>Non-mutating preview of what the launch import will write.</summary>
public class LaunchImportPreviewDto
{
    public string SeedHash { get; set; } = "";
    public string Version { get; set; } = "";
    public bool AlreadyImported { get; set; }
    public bool CanApply { get; set; }
    public string? Message { get; set; }
    public int TaskCount { get; set; }
    public int TotalMinutes { get; set; }
    public int ExistingTasks { get; set; }
    public DateTime? FirstDate { get; set; }
    public DateTime? LastDate { get; set; }
    public List<LaunchPreviewDayDto> Days { get; set; } = [];
    public List<PlanImportIssueDto> Issues { get; set; } = [];
}

public class LaunchPreviewDayDto
{
    public DateTime Date { get; set; }
    public int Minutes { get; set; }
    public List<LaunchPreviewTaskDto> Tasks { get; set; } = [];
}

public class LaunchPreviewTaskDto
{
    public string TaskKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public int Minutes { get; set; }
    public bool AlreadyImported { get; set; }
    public List<LaunchPreviewAssetDto> Primary { get; set; } = [];
    public List<LaunchPreviewAssetDto> AfterAttempt { get; set; } = [];
    public List<LaunchPreviewAssetDto> Fallback { get; set; } = [];
}

public class LaunchPreviewAssetDto
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MediaKind { get; set; } = "";
    public string BindingState { get; set; } = "unbound";
}

/// <summary>Result of an apply run. "applied", "noop" (everything already present) or "rejected".</summary>
public class LaunchImportResultDto
{
    public string Status { get; set; } = "";
    public int CreatedSessions { get; set; }
    public int SkippedTasks { get; set; }
    public int CreatedAssets { get; set; }
    public int CreatedRoots { get; set; }
    public string? Message { get; set; }
    public List<PlanImportIssueDto> Issues { get; set; } = [];
}

/// <summary>One study day as the homepage and the /today page render it.</summary>
public class StudyDayDto
{
    public DateTime Date { get; set; }
    /// <summary>normal | shift | reduced | minimum | rest.</summary>
    public string Mode { get; set; } = "normal";
    public int ShiftMinutes { get; set; }
    public bool IsRestDay { get; set; }
    /// <summary>True once the launch week has ever been imported for this user. A later day with
    /// no tasks is an unscheduled day, not a missing first-week import.</summary>
    public bool PlanInitialized { get; set; }
    /// <summary>True when this particular day has at least one launch task.</summary>
    public bool HasLaunchPlan { get; set; }
    public int PlannedMinutes { get; set; }
    /// <summary>Effective personal daily budgets for the mode chips, so the client never presents
    /// a hard-coded 240/120/60 after the user changed their policy.</summary>
    public int NormalDayMinutes { get; set; } = 240;
    public int ReducedDayMinutes { get; set; } = 120;
    public int MinimumDayMinutes { get; set; } = 60;
    public int CompletedMinutes { get; set; }
    /// <summary>Sum of every recorded effective minute of the day, completed or not - the honest
    /// "today's study" number the homepage shows instead of a completion-only count.</summary>
    public int RecordedMinutes { get; set; }
    public int InScopeMinutes { get; set; }
    public int? CurrentTaskSessionId { get; set; }
    public List<StudyDayTaskDto> Tasks { get; set; } = [];
    /// <summary>The reduced/minimum fallback list ("today only these"), empty in normal mode.</summary>
    public List<StudyDayPlanItemDto> ModePlan { get; set; } = [];
}

public class StudyDayPlanItemDto
{
    public string Label { get; set; } = "";
    public int? SessionId { get; set; }
    public int Minutes { get; set; }
}

public class StudyDayTaskDto
{
    public int SessionId { get; set; }
    public string TaskKey { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public int PlannedMinutes { get; set; }
    public bool IsCompleted { get; set; }
    public bool InScope { get; set; }
    public string TaskType { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string CompletionEvidence { get; set; } = "";
    public int StarterMinutes { get; set; }
    public string FirstAction { get; set; } = "";
    /// <summary>not_started | attempted (answers unlocked).</summary>
    public string AttemptState { get; set; } = "not_started";
    public bool AnswerUnlocked { get; set; }
    public int? ActualMinutes { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string? Blocker { get; set; }
    public int? VideoResumeSeconds { get; set; }
    /// <summary>mastered | shaky | not_understood; empty = not reported.</summary>
    public string SelfFeedback { get; set; } = "";
    public string? SelfNote { get; set; }
    /// <summary>Server-side anchor of the running study segment; null when paused/stopped.</summary>
    public DateTime? RunStartedAt { get; set; }
    /// <summary>Study seconds banked by earlier segments (the running segment is on top of this).</summary>
    public int AccumulatedSeconds { get; set; }
    public List<StudyTaskAssetDto> Primary { get; set; } = [];
    /// <summary>Hidden (rendered as locked) until <see cref="AnswerUnlocked"/> is true.</summary>
    public List<StudyTaskAssetDto> AfterAttempt { get; set; } = [];
    public List<StudyTaskAssetDto> Fallback { get; set; } = [];
}

/// <summary>A resource entry of one task. URL fields are the user's own Netdisk links; null
/// means "not bound yet" and the client shows <see cref="FileNameToFind"/> instead of a fake link.</summary>
public class StudyTaskAssetDto
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>pdf | video | paper | answer | practice | study_material | folder.</summary>
    public string MediaKind { get; set; } = "";
    /// <summary>How strong the evidence for the name was in the source screenshots.</summary>
    public string EvidenceState { get; set; } = "";
    /// <summary>unbound | verified | missing | ambiguous | not_applicable.</summary>
    public string BindingState { get; set; } = "unbound";
    /// <summary>file | folder | local | none.</summary>
    public string LinkKind { get; set; } = "none";
    /// <summary>The link to open (file link, else the folder link, else null).</summary>
    public string? OpenUrl { get; set; }
    public string? FolderUrl { get; set; }
    public string? LocalPath { get; set; }
    /// <summary>Subject → teacher → course → file-name chain from the original screenshots.</summary>
    public List<string> Breadcrumb { get; set; } = [];
    public string RootKey { get; set; } = "";
    public string RootDisplayName { get; set; } = "";
    /// <summary>The exact filename to look for inside the folder when no file link is bound.</summary>
    public string FileNameToFind { get; set; } = "";
    public string Note { get; set; } = "";
    public int SortOrder { get; set; }
    /// <summary>True while the answer/explanation gate hides the link (after_attempt before the
    /// user confirmed the independent attempt). The URLs are null in that state as well - the
    /// flag exists so a client never has to infer the gate from a null URL.</summary>
    public bool Locked { get; set; }
    /// <summary>The open URL is the locator root's folder, not this exact file. The client must
    /// show "folder entry, file not verified" instead of "bound".</summary>
    public bool InheritsRootFolder { get; set; }
    /// <summary>The locator root is known to also contain answer/explanation resources.</summary>
    public bool RootContainsAnswers { get; set; }
    /// <summary>role the asset is listed under for this task (primary/after_attempt/fallback).</summary>
    public string Role { get; set; } = "primary";
}

/// <summary>One row of the materials overview (binding status for a locator).</summary>
public class StudyAssetDto
{
    public string Key { get; set; } = "";
    public string RootKey { get; set; } = "";
    public string RootDisplayName { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MediaKind { get; set; } = "";
    public string EvidenceState { get; set; } = "";
    public string BindingState { get; set; } = "unbound";
    public string LinkKind { get; set; } = "none";
    public string? Url { get; set; }
    public string? FolderUrl { get; set; }
    public string? LocalPath { get; set; }
    public string FileNameToFind { get; set; } = "";
    public List<string> Breadcrumb { get; set; } = [];
    public List<string> MatchKeywords { get; set; } = [];
    public string Note { get; set; } = "";
    public DateTime? VerifiedAt { get; set; }
    /// <summary>Task keys (session-independent) that reference this asset in the launch week.</summary>
    public List<string> UsedByTasks { get; set; } = [];
}

public class StudyResourceRootDto
{
    public string Key { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public List<string> Breadcrumb { get; set; } = [];
    public string BreadcrumbStatus { get; set; } = "";
    public string? FolderUrl { get; set; }
    public string BindingState { get; set; } = "unbound";
    public string Note { get; set; } = "";
    public int AssetCount { get; set; }
    /// <summary>Assets with their own verified file/folder link (not inherited).</summary>
    public int BoundCount { get; set; }
    /// <summary>Assets that would inherit this root's folder entry once it is bound.</summary>
    public int InheritedCount { get; set; }
    /// <summary>Known to contain answer/explanation resources (from the V5 locator index).</summary>
    public bool ContainsAnswers { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>"近期学习资料清单": the resources of the next study days, with their real state.</summary>
public class StudyMaterialItemDto
{
    public DateTime Date { get; set; }
    public string TaskKey { get; set; } = "";
    public string TaskTitle { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string Role { get; set; } = "primary";
    public StudyTaskAssetDto Asset { get; set; } = new();
}

/// <summary>Bind a Netdisk link (file or folder) to one asset. LocalPath is optional and only a
/// note for the user - no disk scan, no file server.</summary>
public class BindLaunchAssetRequestDto
{
    public string? Url { get; set; }
    /// <summary>file | folder. Null = infer from MediaKind.</summary>
    public string? LinkKind { get; set; }
    public string? LocalPath { get; set; }
    public string? FileName { get; set; }
}

public class BindLaunchRootRequestDto
{
    public string? FolderUrl { get; set; }
}

public class SetStudyDayModeRequestDto
{
    public DateTime Date { get; set; }
    /// <summary>normal | shift | reduced | minimum | rest.</summary>
    public string Mode { get; set; } = "normal";
    /// <summary>Only for mode "shift": minutes to move the remaining tasks.</summary>
    public int ShiftMinutes { get; set; }
}

public class StudyTaskAttemptRequestDto
{
    public bool Attempted { get; set; } = true;
}

public class StudyTaskRecordRequestDto
{
    public int? ActualMinutes { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string? Blocker { get; set; }
    public int? VideoResumeSeconds { get; set; }
    /// <summary>mastered | shaky | not_understood. Null/empty = leave the stored report untouched;
    /// an explicit empty string clears it.</summary>
    public string? SelfFeedback { get; set; }
    public string? SelfNote { get; set; }
    /// <summary>Null = leave the session's completion flag untouched.</summary>
    public bool? Completed { get; set; }
}

/// <summary>Start or pause the study run of one task. The anchor lives on the server, so the
/// elapsed time survives a background tab, a reload and a killed app process.</summary>
public class StudyTaskRunRequestDto
{
    /// <summary>true = start (or keep running), false = pause and bank the elapsed seconds.</summary>
    public bool Running { get; set; }
}
