// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Data;

// V5.0 launch layer: the first-week tasks written into the real calendar plus the cloud resource
// index they point at.
//
// Design decisions (owner, 2026-12-04):
//  * The user's study material lives in Baidu Netdisk and is watched/previewed online. StudyOS
//    stores only what to open and what to do - never a copy, never a download, never a cookie.
//  * Every address is user-bound. The import writes NOTHING verified: all rows start "unbound",
//    and the client shows the folder + exact filename to look for until the user pastes a link.
//  * A resource may be bound as a *folder* link instead of a file link (some Netdisk shares have
//    no per-file deep link); the task then opens the folder and names the file to watch.
//  * Local files stay optional metadata (a path note); there is no disk scan and no local file
//    server, because the user deliberately does not download the material.

/// <summary>One locator root: the subject/teacher/course folder chain taken from the screenshots,
/// plus the optional Netdisk folder link the user binds to it.</summary>
public class PlanResourceRootEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>Stable seed id, e.g. "math-check-root".</summary>
    public string Key { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>JSON array of breadcrumb segments (original catalog path).</summary>
    public string CloudBreadcrumbJson { get; set; } = "[]";
    public string BreadcrumbStatus { get; set; } = "";
    /// <summary>User-bound Netdisk folder link; null until bound.</summary>
    public string? FolderUrl { get; set; }
    /// <summary>unbound | verified</summary>
    public string BindingState { get; set; } = "unbound";
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

/// <summary>One concrete resource of the first week (exercise PDF, paper, video, answer key, ...).</summary>
public class PlanResourceAssetEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>Stable seed id, e.g. "m-geo1".</summary>
    public string Key { get; set; } = "";
    public string RootKey { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>pdf | video | paper | answer | practice | study_material | folder</summary>
    public string MediaKind { get; set; } = "";
    /// <summary>How strong the evidence for the name was in the source screenshots.</summary>
    public string EvidenceState { get; set; } = "";
    /// <summary>unbound | verified | missing | ambiguous | not_applicable</summary>
    public string BindingState { get; set; } = "unbound";
    /// <summary>Direct file link (Baidu Netdisk share link or any http(s) URL the user owns).</summary>
    public string? FileUrl { get; set; }
    /// <summary>Folder link: used when no per-file link exists - open the folder, name the file.</summary>
    public string? FolderUrl { get; set; }
    /// <summary>Optional note only ("downloaded to ..."), never scanned or served.</summary>
    public string? LocalPath { get; set; }
    /// <summary>Exact filename to look for inside the folder when only a folder link is bound.</summary>
    public string? FileName { get; set; }
    public string? ContentType { get; set; }
    public long? SizeBytes { get; set; }
    public DateTime? VerifiedAt { get; set; }
    /// <summary>JSON array of search keywords from the catalog (used to name the file to find).</summary>
    public string MatchKeywordsJson { get; set; } = "[]";
    /// <summary>JSON array of the folder hints from the catalog.</summary>
    public string FolderHintJson { get; set; } = "[]";
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Execution state of one imported first-week task. Killed/kept apart from
/// <see cref="StudySessionEntity"/> so the upstream calendar model stays untouched, and so the
/// honest "attempt done → answers unlock" gate survives unrelated session edits.</summary>
public class PlanLaunchTaskEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>Stable seed id (idempotency key of the launch import).</summary>
    public string TaskKey { get; set; } = "";
    /// <summary>The real calendar task created for it.</summary>
    public int? SessionId { get; set; }
    public string SubjectId { get; set; } = "";
    /// <summary>Effective course id (custom-course offset applied).</summary>
    public int CourseId { get; set; }
    /// <summary>diagnose_then_learn | practice | paper | review | recall | ... (V5 task types).</summary>
    public string TaskType { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string CompletionEvidence { get; set; } = "";
    public int StarterMinutes { get; set; }
    public string EntryState { get; set; } = "";
    /// <summary>not_started | attempted (after-attempt resources unlocked)</summary>
    public string AttemptState { get; set; } = "not_started";
    public DateTime? AnswerUnlockedAt { get; set; }
    public int? ActualMinutes { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string? Blocker { get; set; }
    /// <summary>Where to resume the video, in seconds (recorded by the user, never guessed).</summary>
    public int? VideoResumeSeconds { get; set; }
    /// <summary>The student's own three-level self report after studying:
    /// mastered | shaky | not_understood; empty = not reported. It is evidence about the task,
    /// never a mastery level (mastery still needs an independent check).</summary>
    public string SelfFeedback { get; set; } = "";
    /// <summary>Optional student note that belongs to <see cref="SelfFeedback"/> (max 500 chars).</summary>
    public string? SelfNote { get; set; }
    /// <summary>Server-side anchor of the running study segment (local wall clock). Null = paused or
    /// stopped. The elapsed time is "accumulated + (now - anchor)", so a browser tab that goes to
    /// the background, a reload or a killed app loses no time and no client timer has to keep running.</summary>
    public DateTime? RunStartedAt { get; set; }
    /// <summary>Study seconds already banked by earlier segments of this task (pauses excluded).</summary>
    public int AccumulatedSeconds { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Which resource plays which role for which task.</summary>
public class PlanTaskAssetEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string TaskKey { get; set; } = "";
    public int? SessionId { get; set; }
    public string AssetKey { get; set; } = "";
    /// <summary>primary (open first) | after_attempt (locked until attempted) | fallback</summary>
    public string Role { get; set; } = "primary";
    public int SortOrder { get; set; }
    /// <summary>Seed unlock rule copied verbatim (e.g. "作答时不显示答案或精讲").</summary>
    public string UnlockRule { get; set; } = "";
}

/// <summary>Per-day execution mode: late start (shift), reduced load, 60-minute minimum, rest.</summary>
public class PlanDayStateEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>Local calendar date (date component only).</summary>
    public DateTime Date { get; set; }
    /// <summary>normal | shift | reduced | minimum | rest</summary>
    public string Mode { get; set; } = "normal";
    /// <summary>Minutes the remaining tasks were moved by (mode "shift").</summary>
    public int ShiftMinutes { get; set; }
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}
