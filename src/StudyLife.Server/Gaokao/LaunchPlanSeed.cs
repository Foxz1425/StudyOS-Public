// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

// Portable model of the V5 study-plan document (studyos-demo-plan-v5.json). The launch importer
// only needs the first-week part, but the AI coach (V5.1) also reads the *policy* half of the same
// document: the execution policy, the per-subject teacher assignment and the rolling December
// targets. Both are modelled here so there is exactly one embedded source of the effective plan -
// see EffectivePlanPolicy, which is the only place that interprets it.
//
// The document is the *source* of the plan, never a render-time source: once imported, the rows in
// the database are the truth (see PlanLaunchTaskEntity / LaunchPlanPolicy).

/// <summary>The V5 document's launch week (six study days, 31 tasks, 1440 minutes) plus the policy
/// half the coach and the validator read.</summary>
public sealed class LaunchPlanDocument
{
    public string Schema { get; set; } = "";
    public string Version { get; set; } = "";
    public string Project { get; set; } = "";
    public string Timezone { get; set; } = "";
    /// <summary>The six subjects, their teacher and the 118 topic/curriculum mappings. V5.1 reads
    /// the catalogue here so future tasks can reference its stable ids without a second table.</summary>
    public List<LaunchSubjectSeed> Subjects { get; set; } = [];
    public LaunchWeekSeed LaunchWeek { get; set; } = new();
    public List<LaunchModeSeed> Modes { get; set; } = [];
    public string DefaultMode { get; set; } = "";
    public LaunchResourceAccessSeed ResourceAccess { get; set; } = new();
    public List<LaunchPhaseSeed> Phases { get; set; } = [];
    public List<LaunchRollingTargetSeed> RollingDecemberTargets { get; set; } = [];
    public LaunchExecutionPolicySeed ExecutionPolicy { get; set; } = new();
    public LaunchTemplateSeed Template { get; set; } = new();
    public LaunchValidationSummarySeed ValidationSummary { get; set; } = new();
}

public sealed class LaunchPhaseSeed
{
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public string Name { get; set; } = "";
    public string Goal { get; set; } = "";
}

/// <summary>A rolling four-week topic table for December; supersedes the V4 W01–W12 chapter goals
/// for the dates it covers (V5 §5: "后续每周按独立检测结果更新，不机械进入下一周").</summary>
public sealed class LaunchRollingTargetSeed
{
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public Dictionary<string, string> Topics { get; set; } = new(StringComparer.Ordinal);
    public string Status { get; set; } = "";
}

public sealed class LaunchExecutionPolicySeed
{
    /// <summary>Machine-readable start anchor ("HH:mm"). Falls back to the legacy free-text
    /// <see cref="StartAnchor"/> and then to the policy default.</summary>
    public string StartAnchorTime { get; set; } = "";
    public string StartAnchor { get; set; } = "";
    public int NormalDayMinutes { get; set; }
    public int RestDayIsoWeekday { get; set; } = 7;
    public string LateStart { get; set; } = "";
    public List<LaunchDayModeSeed> DayModes { get; set; } = [];
    public string Promotion { get; set; } = "";
    public string ExpandedModes { get; set; } = "";
    public string MissedTasks { get; set; } = "";
    public string Checkin { get; set; } = "";
    public string Sleep { get; set; } = "";
    public string SchoolDays { get; set; } = "";
    public string Mastery { get; set; } = "";
    public string Resources { get; set; } = "";
    public string ProgressRules { get; set; } = "";
}

public sealed class LaunchDayModeSeed
{
    public string Id { get; set; } = "";
    public int Minutes { get; set; }
    public string Rule { get; set; } = "";
}

public sealed class LaunchTemplateSeed
{
    public string Id { get; set; } = "";
    public List<int> IsoRestDays { get; set; } = [];
    public int WeeklyMinutes { get; set; }
    public List<LaunchTemplateSlotSeed> Slots { get; set; } = [];
}

public sealed class LaunchTemplateSlotSeed
{
    public string Id { get; set; } = "";
    public int IsoWeekday { get; set; }
    public string StartLocal { get; set; } = "";
    public string EndLocal { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public int DurationMinutes { get; set; }
    public string Role { get; set; } = "";
}

public sealed class LaunchValidationSummarySeed
{
    public int LaunchTasks { get; set; }
    public int LaunchMinutes { get; set; }
    public int CatalogMappings { get; set; }
    public int LocatorRoots { get; set; }
    public int LaunchAssetLocators { get; set; }
    public int VerifiedActualAddresses { get; set; }
}

/// <summary>One subject of the plan document: display name, the (still provisional) teacher, its
/// launch-week budget and own rules, its resource families and the topic → locator mappings that
/// the AI planner may reference. The demo document uses the neutral "示例主讲" placeholder, so the
/// coach never presents a made-up teacher as a verified choice.</summary>
public sealed class LaunchSubjectSeed
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Teacher { get; set; } = "";
    /// <summary>selected_in_discussion | proposed_config - a teacher is never silently "confirmed".</summary>
    public string TeacherStatus { get; set; } = "";
    public string Mode { get; set; } = "";
    /// <summary>V5 auxiliary teachers ("按需" only) - never the main teacher.</summary>
    public List<string> Auxiliary { get; set; } = [];
    /// <summary>Launch-week (V5 启动模式) minutes for this subject.</summary>
    public int? LaunchWeeklyMinutes { get; set; }
    /// <summary>Subject-specific V5 rules, quoted into the AI context.</summary>
    public List<string> Rules { get; set; } = [];
    public List<LaunchSubjectResourceSeed> Resources { get; set; } = [];
    public List<LaunchCatalogMappingSeed> Catalog { get; set; } = [];
}

public sealed class LaunchSubjectResourceSeed
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string LocatorRootId { get; set; } = "";
    public string BindingState { get; set; } = "unbound";
}

/// <summary>One topic/curriculum mapping: a knowledge point and the folder/file label that carries
/// it. NOT a verified link and not a claim that a file with that name exists - see
/// <see cref="ResourceLocatorType"/> and <see cref="EvidenceState"/>.</summary>
public sealed class LaunchCatalogMappingSeed
{
    public string Id { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Locator { get; set; } = "";
    public string LocatorRootId { get; set; } = "";
    public int? DurationMinutes { get; set; }
    public string ResourceLocatorType { get; set; } = "";
    public string BindingState { get; set; } = "unbound";
    public LaunchCatalogLookupHint LookupHint { get; set; } = new();
    public string Role { get; set; } = "";

    /// <summary>Stable evidence wording of the mapping itself (a label from a screenshot, never a
    /// verified address). Exposed verbatim so a consumer cannot mistake it for "bound".</summary>
    public string EvidenceState =>
        string.IsNullOrWhiteSpace(ResourceLocatorType) ? "unverified_label_only" : ResourceLocatorType;
}

public sealed class LaunchCatalogLookupHint
{
    public string Topic { get; set; } = "";
    public string SectionOrFilenameLabel { get; set; } = "";
}

public sealed class LaunchWeekSeed
{
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public List<string> RestDates { get; set; } = [];
    public int TotalMinutes { get; set; }
    public List<LaunchTaskSeed> Tasks { get; set; } = [];
}

public sealed class LaunchTaskSeed
{
    /// <summary>Stable id, e.g. "v4-launch-2026-12-04-02" - the idempotency key of the import.</summary>
    public string Id { get; set; } = "";
    public string Date { get; set; } = "";
    public string StartLocal { get; set; } = "";
    public string EndLocal { get; set; } = "";
    public int DurationMinutes { get; set; }
    /// <summary>chinese | math | english | physics | chem | bio (the V5 document's own ids).</summary>
    public string SubjectId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
    public List<string> ResourceRefs { get; set; } = [];
    public string Instructions { get; set; } = "";
    public string CompletionEvidence { get; set; } = "";
    public string Status { get; set; } = "";
    public LaunchResourceActionsSeed ResourceActions { get; set; } = new();
    public string EntryState { get; set; } = "";
    public int StarterMinutes { get; set; }
}

public sealed class LaunchResourceActionsSeed
{
    /// <summary>Asset locator ids to open first (may be empty for "just start" tasks).</summary>
    public List<string> Primary { get; set; } = [];
    public string FirstAction { get; set; } = "";
    /// <summary>Asset locator ids locked until the user confirms the independent attempt.</summary>
    public List<string> AfterAttempt { get; set; } = [];
    public List<string> Fallback { get; set; } = [];
    public string UnlockRule { get; set; } = "";
}

public sealed class LaunchModeSeed
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int WeeklyMinutes { get; set; }
    public Dictionary<string, int> SubjectMinutes { get; set; } = new();
}

public sealed class LaunchResourceAccessSeed
{
    public List<LaunchRootSeed> Roots { get; set; } = [];
    public List<LaunchAssetSeed> LaunchAssetLocators { get; set; } = [];
    public string PreferredLocalRoot { get; set; } = "";
}

/// <summary>One locator root: subject → teacher → course folder chain from the screenshots.
/// Carries no address until the user binds a Baidu Netdisk folder link to it.</summary>
public sealed class LaunchRootSeed
{
    public string Id { get; set; } = "";
    public string? SubjectId { get; set; }
    public List<string> CloudBreadcrumbSegments { get; set; } = [];
    public string BreadcrumbStatus { get; set; } = "";
    public string Note { get; set; } = "";
    public string? VerifiedLocalDirectory { get; set; }
    public string? VerifiedPrivateUrl { get; set; }
    public string BindingState { get; set; } = "unbound";
}

/// <summary>One concrete resource the first-week tasks point at: the textbook/exercise/paper/
/// video the user is expected to open in Baidu Netdisk.</summary>
public sealed class LaunchAssetSeed
{
    public string Id { get; set; } = "";
    public string RootId { get; set; } = "";
    public string? SubjectId { get; set; }
    public string DisplayName { get; set; } = "";
    /// <summary>pdf | video | paper | answer | practice | study_material | folder.</summary>
    public string MediaKind { get; set; } = "";
    public List<string> MatchAllKeywords { get; set; } = [];
    public List<string> RelativeFolderHint { get; set; } = [];
    public string EvidenceState { get; set; } = "";
    public string Note { get; set; } = "";
    public string? VerifiedLocalPath { get; set; }
    public string? VerifiedPrivateUrl { get; set; }
    public string BindingState { get; set; } = "unbound";
}

/// <summary>Reads and validates the embedded V5 document. Pure (no database, no clock, no
/// network), so the importer can show a real preview and tests can run the contract directly.</summary>
public static class LaunchSeedStore
{
    public const string SchemaName = "studyos.study-plan-patch.v5";
    public const int ExpectedTaskCount = 31;
    public const int ExpectedTotalMinutes = 1440;
    public const int ExpectedDailyMinutes = 240;
    public const int ExpectedRootCount = 17;
    public const int ExpectedAssetCount = 44;
    public const int ExpectedSubjectCount = 6;
    public const int ExpectedCatalogMappingCount = 118;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>V5 subject ids as used inside the launch document.</summary>
    public static readonly string[] RequiredSubjectIds =
        ["chinese", "math", "english", "physics", "chem", "bio"];

    private static string ReadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("StudyLife.Server.Gaokao.studyos-demo-plan-v5.json")
            ?? throw new InvalidOperationException("embedded resource StudyLife.Server.Gaokao.studyos-demo-plan-v5.json is missing");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static LaunchPlanDocument LoadSeed() =>
        JsonSerializer.Deserialize<LaunchPlanDocument>(ReadEmbedded(), Options)
        ?? throw new InvalidOperationException("the embedded V5 launch document deserialized to null");

    public static string SeedHash() =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ReadEmbedded())));
}

public static class LaunchSeedValidator
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly DateOnly SundayProbe = new(2026, 12, 6);

    private static readonly HashSet<string> AllowedMediaKinds =
        ["pdf", "video", "paper", "answer", "practice", "study_material", "folder"];

    public static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date) ? date : null;

    public static TimeOnly? ParseTime(string? value) =>
        TimeOnly.TryParseExact(value, "HH:mm", Invariant, DateTimeStyles.None, out var time) ? time : null;

    public static List<PlanImportIssueDto> Validate(LaunchPlanDocument document)
    {
        var issues = new List<PlanImportIssueDto>();
        void Error(string code, string message, string? path = null) =>
            issues.Add(new PlanImportIssueDto { Severity = "error", Code = code, Message = message, Path = path });
        void Warn(string code, string message, string? path = null) =>
            issues.Add(new PlanImportIssueDto { Severity = "warning", Code = code, Message = message, Path = path });

        if (!string.Equals(document.Schema, LaunchSeedStore.SchemaName, StringComparison.Ordinal))
            Error("schema", $"Unexpected schema '{document.Schema}'.", "schema");

        var week = document.LaunchWeek;
        var tasks = week.Tasks;

        if (tasks.Count != LaunchSeedStore.ExpectedTaskCount)
            Error("launch.tasks.count", $"Expected {LaunchSeedStore.ExpectedTaskCount} launch tasks, found {tasks.Count}.", "launch_week.tasks");

        var assetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in document.ResourceAccess.LaunchAssetLocators)
        {
            if (!assetIds.Add(asset.Id))
                Error("asset.duplicate", $"Duplicate asset locator id '{asset.Id}'.", "resource_access.launch_asset_locators");
            if (!AllowedMediaKinds.Contains(asset.MediaKind))
                Error("asset.media_kind", $"Asset '{asset.Id}' has unsupported media kind '{asset.MediaKind}'.", $"resource_access.launch_asset_locators.{asset.Id}");
            if (asset.VerifiedLocalPath is not null || asset.VerifiedPrivateUrl is not null)
                Error("asset.claims_verification", $"Asset '{asset.Id}' claims a verified address; V5 ships none.", $"resource_access.launch_asset_locators.{asset.Id}");
            if (string.Equals(asset.BindingState, "verified", StringComparison.OrdinalIgnoreCase))
                Error("asset.claims_binding", $"Asset '{asset.Id}' claims a verified binding; V5 ships none.", $"resource_access.launch_asset_locators.{asset.Id}");
        }

        var rootIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in document.ResourceAccess.Roots)
        {
            if (!rootIds.Add(root.Id))
                Error("root.duplicate", $"Duplicate locator root id '{root.Id}'.", "resource_access.roots");
            if (root.VerifiedPrivateUrl is not null)
                Error("root.claims_verification", $"Root '{root.Id}' claims a verified address; V5 ships none.", $"resource_access.roots.{root.Id}");
            if (root.CloudBreadcrumbSegments.Count == 0 && root.BreadcrumbStatus is not ("unconfirmed" or "suffix_only"))
                Error("root.breadcrumb", $"Root '{root.Id}' has no catalog breadcrumb and no 'unconfirmed' marker.", $"resource_access.roots.{root.Id}");
        }

        foreach (var asset in document.ResourceAccess.LaunchAssetLocators)
        {
            if (!rootIds.Contains(asset.RootId))
                Error("asset.root", $"Asset '{asset.Id}' points at unknown root '{asset.RootId}'.", $"resource_access.launch_asset_locators.{asset.Id}");
        }

        // ── the 118 topic/curriculum mappings ───────────────────────────────
        var subjectIds = new HashSet<string>(StringComparer.Ordinal);
        var catalogIds = new HashSet<string>(StringComparer.Ordinal);
        var catalogCount = 0;
        foreach (var subject in document.Subjects)
        {
            if (!subjectIds.Add(subject.Id))
                Error("subject.duplicate", $"Duplicate subject id '{subject.Id}'.", "subjects");
            if (!LaunchSeedStore.RequiredSubjectIds.Contains(subject.Id))
                Error("subject.id", $"Unknown subject id '{subject.Id}'.", $"subjects.{subject.Id}");
            if (string.IsNullOrWhiteSpace(subject.Teacher))
                Error("subject.teacher", $"Subject '{subject.Id}' has no teacher; V5 keeps the teacher provisional.", $"subjects.{subject.Id}");
            if (string.Equals(subject.TeacherStatus, "verified", StringComparison.OrdinalIgnoreCase))
                Error("subject.teacher_status", $"Subject '{subject.Id}' claims a verified teacher; V5 ships none.", $"subjects.{subject.Id}.teacher_status");

            var resourceIds = new HashSet<string>(StringComparer.Ordinal);
            var resourcesById = new Dictionary<string, LaunchSubjectResourceSeed>(StringComparer.Ordinal);
            foreach (var resource in subject.Resources)
            {
                if (!resourceIds.Add(resource.Id))
                    Error("subject.resource.duplicate", $"Duplicate resource id '{resource.Id}' in subject '{subject.Id}'.", $"subjects.{subject.Id}.resources");
                resourcesById[resource.Id] = resource;
                if (string.IsNullOrWhiteSpace(resource.Name))
                    Error("subject.resource.name", $"Resource '{resource.Id}' of subject '{subject.Id}' has no name.", $"subjects.{subject.Id}.resources.{resource.Id}");
                if (!rootIds.Contains(resource.LocatorRootId))
                {
                    // A resource deliberately marked "not_applicable" (e.g. the textbook the
                    // owner does not have) carries no root; anything else must point at one.
                    if (!string.Equals(resource.BindingState, "not_applicable", StringComparison.OrdinalIgnoreCase))
                        Error("subject.resource.root", $"Resource '{resource.Id}' points at unknown root '{resource.LocatorRootId}'.", $"subjects.{subject.Id}.resources.{resource.Id}");
                }
                if (string.Equals(resource.BindingState, "verified", StringComparison.OrdinalIgnoreCase))
                    Error("subject.resource.claims_binding", $"Resource '{resource.Id}' claims a verified binding; V5 ships none.", $"subjects.{subject.Id}.resources.{resource.Id}");
            }

            foreach (var mapping in subject.Catalog)
            {
                catalogCount++;
                if (!catalogIds.Add(mapping.Id))
                    Error("catalog.duplicate", $"Duplicate catalog mapping id '{mapping.Id}'.", $"subjects.{subject.Id}.catalog");
                if (string.IsNullOrWhiteSpace(mapping.Topic))
                    Error("catalog.topic", $"Mapping '{mapping.Id}' has no topic.", $"subjects.{subject.Id}.catalog.{mapping.Id}");
                if (string.IsNullOrWhiteSpace(mapping.Locator))
                    Error("catalog.locator", $"Mapping '{mapping.Id}' has no locator label.", $"subjects.{subject.Id}.catalog.{mapping.Id}");
                if (!rootIds.Contains(mapping.LocatorRootId))
                    Error("catalog.root", $"Mapping '{mapping.Id}' points at unknown root '{mapping.LocatorRootId}'.", $"subjects.{subject.Id}.catalog.{mapping.Id}");
                if (!resourcesById.TryGetValue(mapping.ResourceId, out var mappingResource))
                    Error("catalog.resource", $"Mapping '{mapping.Id}' points at unknown resource '{mapping.ResourceId}'.", $"subjects.{subject.Id}.catalog.{mapping.Id}");
                else if (!string.Equals(mapping.LocatorRootId, mappingResource.LocatorRootId, StringComparison.Ordinal))
                    Error("catalog.resource.root", $"Mapping '{mapping.Id}' and its resource '{mapping.ResourceId}' disagree on the root.", $"subjects.{subject.Id}.catalog.{mapping.Id}");
                if (string.Equals(mapping.BindingState, "verified", StringComparison.OrdinalIgnoreCase))
                    Error("catalog.claims_binding", $"Mapping '{mapping.Id}' claims a verified binding; V5 ships none.", $"subjects.{subject.Id}.catalog.{mapping.Id}");
            }
        }

        if (document.Subjects.Count != LaunchSeedStore.ExpectedSubjectCount)
            Error("subjects.count", $"Expected {LaunchSeedStore.ExpectedSubjectCount} subjects, found {document.Subjects.Count}.", "subjects");
        if (catalogCount != LaunchSeedStore.ExpectedCatalogMappingCount)
            Error("catalog.count", $"Expected {LaunchSeedStore.ExpectedCatalogMappingCount} topic mappings, found {catalogCount}.", "subjects.catalog");

        var seenTaskIds = new HashSet<string>(StringComparer.Ordinal);
        var minutesByDate = new Dictionary<DateOnly, int>();
        var tasksByDate = new Dictionary<DateOnly, List<(TimeOnly Start, TimeOnly End, string Id)>>();

        foreach (var task in tasks)
        {
            if (!seenTaskIds.Add(task.Id))
                Error("launch.task.duplicate", $"Duplicate launch task id '{task.Id}'.", "launch_week.tasks");
            if (!LaunchSeedStore.RequiredSubjectIds.Contains(task.SubjectId))
                Error("launch.task.subject", $"Task '{task.Id}' has unknown subject '{task.SubjectId}'.", task.Id);

            var date = ParseDate(task.Date);
            var start = ParseTime(task.StartLocal);
            var end = ParseTime(task.EndLocal);
            if (date is null) { Error("launch.task.date", $"Task '{task.Id}' has an invalid date '{task.Date}'.", task.Id); continue; }
            if (start is null || end is null) { Error("launch.task.time", $"Task '{task.Id}' has invalid start/end times.", task.Id); continue; }
            if (date.Value.DayOfWeek == DayOfWeek.Sunday)
                Error("launch.task.sunday", $"Task '{task.Id}' is scheduled on a Sunday (rest day).", task.Id);
            if (end <= start)
                Error("launch.task.order", $"Task '{task.Id}' ends before it starts.", task.Id);
            else if ((int)(end.Value - start.Value).TotalMinutes != task.DurationMinutes)
                Error("launch.task.duration", $"Task '{task.Id}' duration {task.DurationMinutes} does not match {start}-{end}.", task.Id);
            if (string.IsNullOrWhiteSpace(task.Title))
                Error("launch.task.title", $"Task '{task.Id}' has no title.", task.Id);
            if (task.StarterMinutes < 0 || task.StarterMinutes > task.DurationMinutes)
                Error("launch.task.starter", $"Task '{task.Id}' has a starter time outside its duration.", task.Id);

            var actions = task.ResourceActions;
            if (actions.Primary.Count == 0 && actions.AfterAttempt.Count == 0 && actions.Fallback.Count == 0)
                Error("launch.task.resources", $"Task '{task.Id}' has no resource entry at all.", task.Id);
            foreach (var referenced in actions.Primary.Concat(actions.AfterAttempt).Concat(actions.Fallback))
            {
                if (!assetIds.Contains(referenced))
                    Error("launch.task.unknown_asset", $"Task '{task.Id}' references unknown asset '{referenced}'.", task.Id);
            }
            if (string.IsNullOrWhiteSpace(actions.UnlockRule))
                Warn("launch.task.unlock_rule", $"Task '{task.Id}' has no unlock rule; after-attempt resources stay locked until confirmed.", task.Id);

            minutesByDate[date.Value] = minutesByDate.GetValueOrDefault(date.Value) + task.DurationMinutes;
            if (!tasksByDate.TryGetValue(date.Value, out var dayTasks)) tasksByDate[date.Value] = dayTasks = [];
            dayTasks.Add((start.Value, end.Value, task.Id));
        }

        if (tasks.Count == LaunchSeedStore.ExpectedTaskCount && minutesByDate.Values.Sum() != LaunchSeedStore.ExpectedTotalMinutes)
            Error("launch.total", $"Launch week totals {minutesByDate.Values.Sum()} minutes instead of {LaunchSeedStore.ExpectedTotalMinutes}.", "launch_week.total_minutes");

        if (tasks.Count == LaunchSeedStore.ExpectedTaskCount)
        {
            if (minutesByDate.Count != 6)
                Error("launch.days", $"Expected 6 study days, found {minutesByDate.Count}.", "launch_week.tasks");
            foreach (var (date, minutes) in minutesByDate.OrderBy(kv => kv.Key))
            {
                if (minutes != LaunchSeedStore.ExpectedDailyMinutes)
                    Error("launch.day.minutes", $"Study day {date:yyyy-MM-dd} totals {minutes} minutes instead of {LaunchSeedStore.ExpectedDailyMinutes}.", "launch_week.tasks");
            }
        }

        foreach (var (date, dayTasks) in tasksByDate)
        {
            var ordered = dayTasks.OrderBy(t => t.Start).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].Start < ordered[i - 1].End)
                    Error("launch.day.overlap", $"Tasks '{ordered[i - 1].Id}' and '{ordered[i].Id}' overlap on {date:yyyy-MM-dd}.", "launch_week.tasks");
            }
        }

        if (week.RestDates.Count != 1 || ParseDate(week.RestDates[0]) != SundayProbe)
            Warn("launch.rest", "The launch week's rest date is no longer 2026-12-06; the Sunday-skip rule still applies.", "launch_week.rest_dates");

        if (document.ResourceAccess.LaunchAssetLocators.Count != LaunchSeedStore.ExpectedAssetCount)
            Warn("launch.assets.count",
                $"{document.ResourceAccess.LaunchAssetLocators.Count} launch asset locators (V5 ships {LaunchSeedStore.ExpectedAssetCount}).",
                "resource_access.launch_asset_locators");
        if (document.ResourceAccess.Roots.Count != LaunchSeedStore.ExpectedRootCount)
            Warn("launch.roots.count",
                $"{document.ResourceAccess.Roots.Count} locator roots (V5 ships {LaunchSeedStore.ExpectedRootCount}).",
                "resource_access.roots");

        return issues;
    }

    public static LaunchPlanSummaryDto BuildSummary(LaunchPlanDocument document)
    {
        var tasks = document.LaunchWeek.Tasks;
        var minutesByDate = tasks
            .GroupBy(t => t.Date)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(t => t.DurationMinutes));
        var bySubject = tasks
            .GroupBy(t => t.SubjectId)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(t => t.DurationMinutes));

        return new LaunchPlanSummaryDto
        {
            Version = document.Version,
            Tasks = tasks.Count,
            TotalMinutes = tasks.Sum(t => t.DurationMinutes),
            StudyDays = minutesByDate.Count,
            MinutesByDate = minutesByDate,
            MinutesBySubject = bySubject,
            Roots = document.ResourceAccess.Roots.Count,
            Assets = document.ResourceAccess.LaunchAssetLocators.Count,
            BoundAssets = document.ResourceAccess.LaunchAssetLocators.Count(a =>
                string.Equals(a.BindingState, "verified", StringComparison.OrdinalIgnoreCase)),
            CatalogMappings = document.Subjects.Sum(s => s.Catalog.Count),
        };
    }
}
