// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared;

// V5.1 resource centre: a stable, URL-free query contract over the 118 topic mappings and the 44
// concrete launch resources, plus the two-day material preparation view the owner actually uses.
//
// Deliberate boundary (owner brief §07): the query contract handed to the AI planner carries
// stable ids, subject/teacher/topic/locator, evidence state, binding state and folder availability
// - NEVER a Netdisk URL, share code, cookie or local path. The user-facing preparation view still
// returns the user's own links, because the browser opens them in the user's own Netdisk session.

/// <summary>Filters of the stable resource index. Every field is optional; empty = no filter.</summary>
public class StudyResourceQueryDto
{
    /// <summary>Subject id ("math") or display name ("数学").</summary>
    public string? Subject { get; set; }

    /// <summary>Knowledge point / topic text (mappings) or a keyword (assets).</summary>
    public string? Topic { get; set; }

    /// <summary>Teacher name as carried by the V5 document (provisional - never "confirmed").</summary>
    public string? Teacher { get; set; }

    /// <summary>Lesson/section label, e.g. "第7-8节". Text match only - no number is invented.</summary>
    public string? Lesson { get; set; }

    /// <summary>Media type (pdf/video/paper/answer/practice/study_material). Only concrete assets
    /// declare a type; a mapping is omitted while this filter is set.</summary>
    public string? MediaKind { get; set; }

    /// <summary>visible_label | video_not_seen | topic_only | unverified_label_only | ...</summary>
    public string? EvidenceState { get; set; }

    /// <summary>unbound | verified | missing | ambiguous | folder (a parent folder entry exists).</summary>
    public string? BindingState { get; set; }

    /// <summary>mapping | asset. Empty returns both.</summary>
    public string? Kind { get; set; }

    /// <summary>Free text across id/topic/locator/root/teacher/keywords.</summary>
    public string? Q { get; set; }

    /// <summary>Per-list cap (1-500, default 200).</summary>
    public int Limit { get; set; } = 200;
}

/// <summary>The URL-free resource index. 118 topic mappings + 44 concrete resources; each item
/// carries only stable ids and honest state.</summary>
public class StudyResourceCatalogDto
{
    public string SeedVersion { get; set; } = "";
    public string SeedHash { get; set; } = "";
    public int TotalMappings { get; set; }
    public int TotalAssets { get; set; }
    public int ReturnedMappings { get; set; }
    public int ReturnedAssets { get; set; }
    public List<StudyResourceMappingDto> Mappings { get; set; } = [];
    public List<StudyResourceAssetDto> Assets { get; set; } = [];
}

/// <summary>One of the 118 topic/curriculum mappings. <see cref="Key"/> (e.g. "math-map-03") is
/// the stable id future AI tasks may reference.</summary>
public class StudyResourceMappingDto
{
    public string Key { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string Teacher { get; set; } = "";
    public string TeacherStatus { get; set; } = "";
    public string Topic { get; set; } = "";
    /// <summary>The original label, e.g. "选填（一）、（二）；大题" - not a verified file name.</summary>
    public string Locator { get; set; } = "";
    /// <summary>The section/file label from lookup_hint (may equal <see cref="Locator"/>).</summary>
    public string LessonLabel { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public string ResourceName { get; set; } = "";
    public string ResourceRole { get; set; } = "";
    public string RootKey { get; set; } = "";
    public string RootDisplayName { get; set; } = "";
    /// <summary>Verbatim evidence state of the mapping (e.g. "unverified_label_only").</summary>
    public string EvidenceState { get; set; } = "";
    /// <summary>unbound, or folder when the parent folder is bound (the file itself stays
    /// unverified - this is the folder-entry inheritance rule).</summary>
    public string BindingState { get; set; } = "unbound";
    public bool HasFolderEntry { get; set; }
    /// <summary>root | none. Never "file": a mapping is a label, not a verified file.</summary>
    public string FolderEntrySource { get; set; } = "none";
    public int BoundAssetCount { get; set; }
    /// <summary>Concrete resources that share this mapping's locator root.</summary>
    public List<string> AssetKeys { get; set; } = [];
    /// <summary>Launch tasks that reference those concrete resources.</summary>
    public List<string> TaskKeys { get; set; } = [];
    public string Note { get; set; } = "";
}

/// <summary>One of the 44 concrete resources (exercise PDF, paper, answer, video, material).</summary>
public class StudyResourceAssetDto
{
    public string Key { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string Teacher { get; set; } = "";
    public string RootKey { get; set; } = "";
    public string RootDisplayName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MediaKind { get; set; } = "";
    public string EvidenceState { get; set; } = "";
    /// <summary>unbound | verified | missing | ambiguous.</summary>
    public string BindingState { get; set; } = "unbound";
    /// <summary>file | folder | root_folder | local | none.</summary>
    public string LinkKind { get; set; } = "none";
    public bool HasFileEntry { get; set; }
    /// <summary>True when the asset itself or its locator root has a folder link.</summary>
    public bool HasFolderEntry { get; set; }
    /// <summary>asset | root | none - which row carries the folder link.</summary>
    public string FolderEntrySource { get; set; } = "none";
    public string FileNameToFind { get; set; } = "";
    public List<string> MatchKeywords { get; set; } = [];
    public List<string> TaskKeys { get; set; } = [];
    public string Note { get; set; } = "";
}

/// <summary>Mark a candidate as missing or version-uncertain (or clear the mark). Verified comes
/// only from binding a real link, never from this endpoint.</summary>
public class MarkStudyAssetStateRequestDto
{
    /// <summary>missing | ambiguous | unbound.</summary>
    public string State { get; set; } = "";
}

// ── Two-day material preparation ────────────────────────────────────────────

/// <summary>"资料准备": only the current day and the next study day, merged by resource. The page
/// answers one question - can today start with a real entry? No further plan is rendered.</summary>
public class StudyResourcePrepDto
{
    public DateTime GeneratedAt { get; set; }
    public DateTime FromDate { get; set; }
    public List<StudyPrepDayDto> Days { get; set; } = [];
    /// <summary>Every distinct resource needed by those two days, merged (one row per asset).</summary>
    public List<StudyPrepEntryDto> Entries { get; set; } = [];
    /// <summary>Locator roots used by those days, with the real folder state.</summary>
    public List<StudyResourceRootDto> Roots { get; set; } = [];
    public int ReadyEntries { get; set; }
    public int UnboundEntries { get; set; }
    public int LockedEntries { get; set; }
}

public class StudyPrepDayDto
{
    public DateTime Date { get; set; }
    public bool IsRestDay { get; set; }
    public string Mode { get; set; } = "normal";
    public int PlannedMinutes { get; set; }
    public int TaskCount { get; set; }
    public List<StudyPrepTaskDto> Tasks { get; set; } = [];
}

public class StudyPrepTaskDto
{
    public int SessionId { get; set; }
    public string TaskKey { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string Teacher { get; set; } = "";
    public string Title { get; set; } = "";
    public string TaskType { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public int PlannedMinutes { get; set; }
    public bool IsCompleted { get; set; }
    public bool AnswerUnlocked { get; set; }
    public bool IsCurrent { get; set; }
    public List<StudyTaskAssetDto> Primary { get; set; } = [];
    /// <summary>Server-side locked (no URL) until the user confirms the independent attempt.</summary>
    public List<StudyTaskAssetDto> AfterAttempt { get; set; } = [];
    public List<StudyTaskAssetDto> Fallback { get; set; } = [];
}

/// <summary>A merged resource row: one stable asset key, every task/day that needs it, the real
/// link state and same-subject alternatives.</summary>
public class StudyPrepEntryDto
{
    public string Key { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string Teacher { get; set; } = "";
    public string RootKey { get; set; } = "";
    public string RootDisplayName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MediaKind { get; set; } = "";
    public string EvidenceState { get; set; } = "";
    public string BindingState { get; set; } = "unbound";
    /// <summary>file | folder | root_folder | local | none.</summary>
    public string LinkKind { get; set; } = "none";
    public string? OpenUrl { get; set; }
    public string? FolderUrl { get; set; }
    public string? LocalPath { get; set; }
    public List<string> Breadcrumb { get; set; } = [];
    public string FileNameToFind { get; set; } = "";
    /// <summary>True when the link above is the parent folder, not the exact file.</summary>
    public bool InheritsRootFolder { get; set; }
    /// <summary>The root is known to also contain answers/explanations - StudyOS cannot stop the
    /// user from opening them inside Netdisk; it only refuses to hand out locked entries early.</summary>
    public bool RootContainsAnswers { get; set; }
    public bool Locked { get; set; }
    public bool Ready { get; set; }
    public List<string> Roles { get; set; } = [];
    public List<StudyPrepUsageDto> UsedBy { get; set; } = [];
    public List<StudyPrepAlternativeDto> Alternatives { get; set; } = [];
}

public class StudyPrepUsageDto
{
    public DateTime Date { get; set; }
    public int SessionId { get; set; }
    public string TaskKey { get; set; } = "";
    public string TaskTitle { get; set; } = "";
    public string Role { get; set; } = "primary";
    public bool Locked { get; set; }
}

public class StudyPrepAlternativeDto
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MediaKind { get; set; } = "";
    public string BindingState { get; set; } = "unbound";
    public string LinkKind { get; set; } = "none";
    public string? OpenUrl { get; set; }
    public string FileNameToFind { get; set; } = "";
    public string RootDisplayName { get; set; } = "";
    public bool InheritsRootFolder { get; set; }
    public bool Locked { get; set; }
}
