// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

public interface IStudyResourceService
{
    /// <summary>Writes the 17 locator roots and 44 launch assets of the embedded V5 document into
    /// the user's rows if they are missing. Idempotent; never touches an address the user bound.</summary>
    Task EnsureSeedAsync(int userId);

    Task<List<StudyAssetDto>> GetAssetsAsync(int userId);

    Task<List<StudyResourceRootDto>> GetRootsAsync(int userId);

    Task<ServiceResult<StudyAssetDto>> BindAssetAsync(int userId, string key, BindLaunchAssetRequestDto request);

    Task<ServiceResult<StudyAssetDto>> UnbindAssetAsync(int userId, string key);

    /// <summary>Marks a candidate "missing" or "version uncertain" (or clears the mark). It can
    /// never set "verified" - only binding a real link does that.</summary>
    Task<ServiceResult<StudyAssetDto>> MarkAssetStateAsync(int userId, string key, MarkStudyAssetStateRequestDto request);

    Task<ServiceResult<StudyResourceRootDto>> BindRootAsync(int userId, string key, BindLaunchRootRequestDto request);

    /// <summary>The stable, URL-free index of the 118 topic mappings and 44 concrete resources.
    /// This is the contract the AI planner queries; it never receives a Netdisk link.</summary>
    Task<StudyResourceCatalogDto> QueryCatalogAsync(int userId, StudyResourceQueryDto query);
}

/// <summary>
/// The cloud-resource index: which Netdisk file/folder belongs to which launch asset, and the
/// user-bound links.
///
/// Deliberately does NOT: download anything, read Netdisk cookies, scan the disk, or proxy the
/// resource through the server. "Opening" a resource is the browser opening the user's own link
/// (the client does that); the server only stores and validates the address string. This keeps
/// the resource reachable from the user's own Netdisk session and keeps StudyOS free of a file
/// server (see LaunchEntities.cs).
///
/// V5.1 adds two things without a schema change:
///  * the 118 topic mappings are read from the embedded V5 document at query time and joined with
///    the live root/asset binding rows - no duplicate table, stable ids stay the ones in the file;
///  * a locator-root folder binding is inheritance, not verification: child assets keep their own
///    binding state ("unbound") and only gain a folder entry plus the exact file name to find.
/// </summary>
public sealed class StudyResourceService(StudyLifeDb db) : IStudyResourceService
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>File extensions that make a bound URL a file link rather than a folder link.</summary>
    private static readonly string[] FileExtensions =
        [".pdf", ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".avi", ".mp3", ".m4a", ".docx", ".doc", ".pptx", ".xlsx", ".txt", ".png", ".jpg", ".jpeg"];

    private static readonly string[] AnswerWords = ["答案", "解析", "精讲", "讲解"];

    public async Task EnsureSeedAsync(int userId)
    {
        var seed = LaunchSeedStore.LoadSeed();
        var now = DateTime.Now;
        var roots = await db.PlanResourceRoots.Where(r => r.AuthUserId == userId).ToListAsync();
        var rootsByKey = roots.ToDictionary(r => r.Key, StringComparer.Ordinal);

        foreach (var root in seed.ResourceAccess.Roots)
        {
            if (rootsByKey.ContainsKey(root.Id)) continue;
            var entity = new PlanResourceRootEntity
            {
                AuthUserId = userId,
                Key = root.Id,
                SubjectId = root.SubjectId ?? "",
                DisplayName = RootDisplayName(root),
                CloudBreadcrumbJson = JsonSerializer.Serialize(root.CloudBreadcrumbSegments, Json),
                BreadcrumbStatus = root.BreadcrumbStatus,
                BindingState = "unbound",
                Note = root.Note,
                UpdatedAt = now,
            };
            db.PlanResourceRoots.Add(entity);
            rootsByKey[root.Id] = entity;
        }

        var assets = await db.PlanResourceAssets.Where(a => a.AuthUserId == userId).ToListAsync();
        var assetKeys = assets.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var asset in seed.ResourceAccess.LaunchAssetLocators)
        {
            if (!assetKeys.Add(asset.Id)) continue;
            var (fileName, _) = SplitDisplayName(asset);
            db.PlanResourceAssets.Add(new PlanResourceAssetEntity
            {
                AuthUserId = userId,
                Key = asset.Id,
                RootKey = asset.RootId,
                SubjectId = asset.SubjectId ?? rootsByKey.GetValueOrDefault(asset.RootId)?.SubjectId ?? "",
                DisplayName = asset.DisplayName,
                MediaKind = asset.MediaKind,
                EvidenceState = asset.EvidenceState,
                BindingState = "unbound",
                FileName = fileName,
                MatchKeywordsJson = JsonSerializer.Serialize(asset.MatchAllKeywords, Json),
                FolderHintJson = JsonSerializer.Serialize(HintList(asset), Json),
                Note = asset.Note,
                UpdatedAt = now,
            });
        }

        await db.SaveChangesAsync();
    }

    public async Task<List<StudyAssetDto>> GetAssetsAsync(int userId)
    {
        await EnsureSeedAsync(userId);
        var assets = await db.PlanResourceAssets.AsNoTracking()
            .Where(a => a.AuthUserId == userId).OrderBy(a => a.Id).ToListAsync();
        var roots = await db.PlanResourceRoots.AsNoTracking()
            .Where(r => r.AuthUserId == userId).ToListAsync();
        var rootsByKey = roots.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var usedBy = await db.PlanTaskAssets.AsNoTracking()
            .Where(l => l.AuthUserId == userId)
            .Select(l => new { l.AssetKey, l.TaskKey })
            .ToListAsync();
        var usedLookup = usedBy.GroupBy(u => u.AssetKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TaskKey).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);

        return assets.Select(a => ToAssetDto(a, rootsByKey.GetValueOrDefault(a.RootKey),
            usedLookup.TryGetValue(a.Key, out var used) ? used : [])).ToList();
    }

    public async Task<List<StudyResourceRootDto>> GetRootsAsync(int userId)
    {
        await EnsureSeedAsync(userId);
        var seed = LaunchSeedStore.LoadSeed();
        var subjectNames = seed.Subjects.ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);
        var roots = await db.PlanResourceRoots.AsNoTracking()
            .Where(r => r.AuthUserId == userId).OrderBy(r => r.Id).ToListAsync();
        var assets = await db.PlanResourceAssets.AsNoTracking()
            .Where(a => a.AuthUserId == userId).ToListAsync();
        return roots.Select(root => ToRootDto(root, assets.Where(a => a.RootKey == root.Key).ToList(),
            subjectNames.GetValueOrDefault(root.SubjectId) ?? "")).ToList();
    }

    public async Task<ServiceResult<StudyAssetDto>> BindAssetAsync(int userId, string key, BindLaunchAssetRequestDto request)
    {
        await EnsureSeedAsync(userId);
        var asset = await db.PlanResourceAssets.FirstOrDefaultAsync(a => a.AuthUserId == userId && a.Key == key);
        if (asset is null) return ServiceResult<StudyAssetDto>.NotFound();
        var root = await db.PlanResourceRoots.FirstOrDefaultAsync(r => r.AuthUserId == userId && r.Key == asset.RootKey);

        var url = (request.Url ?? "").Trim();
        var linkKind = (request.LinkKind ?? "").Trim().ToLowerInvariant();
        if (url.Length > 0)
        {
            var error = ValidateUrl(url);
            if (error is not null) return ServiceResult<StudyAssetDto>.Invalid(error);
            if (linkKind is not ("file" or "folder"))
                linkKind = LooksLikeFile(url) ? "file" : "folder";
            asset.FileName = string.IsNullOrWhiteSpace(request.FileName) ? asset.FileName : request.FileName.Trim();
            if (linkKind == "file")
            {
                asset.FileUrl = url;
                asset.FolderUrl = null;
            }
            else
            {
                asset.FolderUrl = url;
                asset.FileUrl = null;
            }
            asset.BindingState = "verified";
            asset.VerifiedAt = DateTime.Now;
        }

        if (asset.FileUrl is null && asset.FolderUrl is null)
            return ServiceResult<StudyAssetDto>.Invalid("Provide a Baidu Netdisk (or other http/https) file or folder link.");

        var localPath = (request.LocalPath ?? "").Trim();
        if (localPath.Length > 0)
        {
            if (localPath.Length > 1024) return ServiceResult<StudyAssetDto>.Invalid("LocalPath must be at most 1024 characters long.");
            asset.LocalPath = localPath;
        }

        asset.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync();
        return ServiceResult<StudyAssetDto>.Success(ToAssetDto(asset, root, []));
    }

    public async Task<ServiceResult<StudyAssetDto>> UnbindAssetAsync(int userId, string key)
    {
        var asset = await db.PlanResourceAssets.FirstOrDefaultAsync(a => a.AuthUserId == userId && a.Key == key);
        if (asset is null) return ServiceResult<StudyAssetDto>.NotFound();
        ClearAssetAddress(asset);
        asset.BindingState = "unbound";
        asset.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync();
        var root = await db.PlanResourceRoots.AsNoTracking()
            .FirstOrDefaultAsync(r => r.AuthUserId == userId && r.Key == asset.RootKey);
        return ServiceResult<StudyAssetDto>.Success(ToAssetDto(asset, root, []));
    }

    public async Task<ServiceResult<StudyAssetDto>> MarkAssetStateAsync(int userId, string key, MarkStudyAssetStateRequestDto request)
    {
        await EnsureSeedAsync(userId);
        var asset = await db.PlanResourceAssets.FirstOrDefaultAsync(a => a.AuthUserId == userId && a.Key == key);
        if (asset is null) return ServiceResult<StudyAssetDto>.NotFound();
        var state = (request.State ?? "").Trim().ToLowerInvariant();
        if (state is not ("missing" or "ambiguous" or "unbound"))
            return ServiceResult<StudyAssetDto>.Invalid("State must be 'missing', 'ambiguous' or 'unbound' - 'verified' only comes from binding a real link.");

        if (state is "missing" or "unbound")
            ClearAssetAddress(asset);
        // "ambiguous" keeps the candidate link (the user still wants to check the version) but
        // no longer claims it was verified.
        asset.BindingState = state;
        asset.VerifiedAt = null;
        asset.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync();
        var root = await db.PlanResourceRoots.AsNoTracking()
            .FirstOrDefaultAsync(r => r.AuthUserId == userId && r.Key == asset.RootKey);
        return ServiceResult<StudyAssetDto>.Success(ToAssetDto(asset, root, []));
    }

    public async Task<ServiceResult<StudyResourceRootDto>> BindRootAsync(int userId, string key, BindLaunchRootRequestDto request)
    {
        await EnsureSeedAsync(userId);
        var root = await db.PlanResourceRoots.FirstOrDefaultAsync(r => r.AuthUserId == userId && r.Key == key);
        if (root is null) return ServiceResult<StudyResourceRootDto>.NotFound();

        var url = (request.FolderUrl ?? "").Trim();
        if (url.Length == 0)
        {
            root.FolderUrl = null;
            root.BindingState = "unbound";
        }
        else
        {
            var error = ValidateUrl(url);
            if (error is not null) return ServiceResult<StudyResourceRootDto>.Invalid(error);
            root.FolderUrl = url;
            root.BindingState = "verified";
        }
        root.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync();

        // Folder-level binding is inheritance, not verification: child assets keep their own
        // state. Only this root row becomes verified; page-level "file not verified" wording
        // comes from the asset's unchanged BindingState plus the root_folder link kind.
        var siblings = await db.PlanResourceAssets.AsNoTracking()
            .Where(a => a.AuthUserId == userId && a.RootKey == root.Key).ToListAsync();
        var seed = LaunchSeedStore.LoadSeed();
        var subjectName = seed.Subjects.FirstOrDefault(s => s.Id == root.SubjectId)?.Name ?? "";
        return ServiceResult<StudyResourceRootDto>.Success(ToRootDto(root, siblings, subjectName));
    }

    // ── Stable catalog contract ─────────────────────────────────────────────

    public async Task<StudyResourceCatalogDto> QueryCatalogAsync(int userId, StudyResourceQueryDto query)
    {
        await EnsureSeedAsync(userId);
        var seed = LaunchSeedStore.LoadSeed();
        var roots = await db.PlanResourceRoots.AsNoTracking()
            .Where(r => r.AuthUserId == userId).ToListAsync();
        var assets = await db.PlanResourceAssets.AsNoTracking()
            .Where(a => a.AuthUserId == userId).OrderBy(a => a.Id).ToListAsync();
        var taskLinks = await db.PlanTaskAssets.AsNoTracking()
            .Where(l => l.AuthUserId == userId)
            .Select(l => new { l.AssetKey, l.TaskKey })
            .ToListAsync();
        var taskKeysByAsset = taskLinks.GroupBy(l => l.AssetKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TaskKey).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);

        var rootsByKey = roots.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var assetsByKey = assets.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var seedAssetsByRoot = seed.ResourceAccess.LaunchAssetLocators
            .GroupBy(a => a.RootId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var assetsByRoot = assets.GroupBy(a => a.RootKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var q = query ?? new StudyResourceQueryDto();
        var limit = Math.Clamp(q.Limit <= 0 ? 200 : q.Limit, 1, 500);
        var wantMappings = !string.Equals(q.Kind, "asset", StringComparison.OrdinalIgnoreCase);
        var wantAssets = !string.Equals(q.Kind, "mapping", StringComparison.OrdinalIgnoreCase);
        var mediaKindFilter = Normalize(q.MediaKind);
        if (mediaKindFilter.Length > 0) wantMappings = false;

        var mappings = new List<StudyResourceMappingDto>();
        if (wantMappings)
        {
            foreach (var subject in seed.Subjects)
            {
                foreach (var mapping in subject.Catalog)
                {
                    if (!MappingMatches(mapping, subject, q, rootsByKey)) continue;
                    var root = rootsByKey.GetValueOrDefault(mapping.LocatorRootId);
                    var hasFolderEntry = root is { BindingState: "verified", FolderUrl: not null };
                    var assetKeys = (seedAssetsByRoot.GetValueOrDefault(mapping.LocatorRootId) ?? [])
                        .Select(a => a.Id).ToList();
                    var relatedAssets = (assetsByRoot.GetValueOrDefault(mapping.LocatorRootId) ?? []);
                    mappings.Add(new StudyResourceMappingDto
                    {
                        Key = mapping.Id,
                        SubjectId = subject.Id,
                        SubjectName = subject.Name,
                        Teacher = subject.Teacher,
                        TeacherStatus = subject.TeacherStatus,
                        Topic = mapping.Topic,
                        Locator = mapping.Locator,
                        LessonLabel = string.IsNullOrWhiteSpace(mapping.LookupHint.SectionOrFilenameLabel)
                            ? mapping.Locator
                            : mapping.LookupHint.SectionOrFilenameLabel,
                        ResourceId = mapping.ResourceId,
                        ResourceName = subject.Resources.FirstOrDefault(r => r.Id == mapping.ResourceId)?.Name ?? "",
                        ResourceRole = subject.Resources.FirstOrDefault(r => r.Id == mapping.ResourceId)?.Role ?? "",
                        RootKey = mapping.LocatorRootId,
                        RootDisplayName = root?.DisplayName ?? "",
                        EvidenceState = mapping.EvidenceState,
                        BindingState = hasFolderEntry ? "folder" : "unbound",
                        HasFolderEntry = hasFolderEntry,
                        FolderEntrySource = hasFolderEntry ? "root" : "none",
                        BoundAssetCount = relatedAssets.Count(a => a.BindingState == "verified"),
                        AssetKeys = assetKeys,
                        TaskKeys = assetKeys.SelectMany(k => taskKeysByAsset.GetValueOrDefault(k) ?? [])
                            .Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList(),
                        Note = seed.ResourceAccess.Roots.FirstOrDefault(r => r.Id == mapping.LocatorRootId)?.Note ?? "",
                    });
                }
            }
            mappings = mappings.Take(limit).ToList();
        }

        var assetDtos = new List<StudyResourceAssetDto>();
        if (wantAssets)
        {
            foreach (var asset in assets)
            {
                var subject = seed.Subjects.FirstOrDefault(s => s.Id == asset.SubjectId);
                var root = rootsByKey.GetValueOrDefault(asset.RootKey);
                var missing = asset.BindingState == "missing";
                var folderSource = asset.FolderUrl is not null ? "asset"
                    : !missing && root is { BindingState: "verified", FolderUrl: not null } ? "root"
                    : "none";
                if (!AssetMatches(asset, subject, folderSource, q)) continue;
                assetDtos.Add(new StudyResourceAssetDto
                {
                    Key = asset.Key,
                    SubjectId = asset.SubjectId,
                    SubjectName = subject?.Name ?? asset.SubjectId,
                    Teacher = subject?.Teacher ?? "",
                    RootKey = asset.RootKey,
                    RootDisplayName = root?.DisplayName ?? "",
                    DisplayName = asset.DisplayName,
                    MediaKind = asset.MediaKind,
                    EvidenceState = asset.EvidenceState,
                    BindingState = asset.BindingState,
                    LinkKind = EffectiveLinkKind(asset, root),
                    HasFileEntry = asset.FileUrl is not null,
                    HasFolderEntry = folderSource != "none",
                    FolderEntrySource = folderSource,
                    FileNameToFind = asset.FileName ?? LastSegment(asset.DisplayName),
                    MatchKeywords = ParseList(asset.MatchKeywordsJson),
                    TaskKeys = taskKeysByAsset.GetValueOrDefault(asset.Key) ?? [],
                    Note = asset.Note,
                });
            }
            assetDtos = assetDtos.Take(limit).ToList();
        }

        return new StudyResourceCatalogDto
        {
            SeedVersion = seed.Version,
            SeedHash = LaunchSeedStore.SeedHash(),
            TotalMappings = seed.Subjects.Sum(s => s.Catalog.Count),
            TotalAssets = assets.Count,
            ReturnedMappings = mappings.Count,
            ReturnedAssets = assetDtos.Count,
            Mappings = mappings,
            Assets = assetDtos,
        };
    }

    private static bool MappingMatches(LaunchCatalogMappingSeed mapping, LaunchSubjectSeed subject,
        StudyResourceQueryDto q, Dictionary<string, PlanResourceRootEntity> rootsByKey)
    {
        if (!SubjectMatches(subject, q.Subject)) return false;
        if (!TeacherMatches(subject.Teacher, q.Teacher)) return false;
        if (!TextMatches(q.Topic, mapping.Topic, mapping.Locator, mapping.LookupHint.SectionOrFilenameLabel)) return false;
        if (!LessonMatches(q.Lesson, mapping.LookupHint.SectionOrFilenameLabel, mapping.Locator)) return false;
        if (!EvidenceMatches(q.EvidenceState, mapping.EvidenceState)) return false;
        var root = rootsByKey.GetValueOrDefault(mapping.LocatorRootId);
        var hasFolderEntry = root is { BindingState: "verified", FolderUrl: not null };
        if (!BindingMatches(q.BindingState, hasFolderEntry ? "folder" : "unbound", hasFolderEntry)) return false;
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            var haystack = string.Join(" ",
                mapping.Id, mapping.Topic, mapping.Locator, mapping.LookupHint.SectionOrFilenameLabel,
                mapping.ResourceId, subject.Id, subject.Name, subject.Teacher, root?.DisplayName ?? "");
            if (!Normalize(haystack).Contains(Normalize(q.Q), StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool AssetMatches(PlanResourceAssetEntity asset, LaunchSubjectSeed? subject, string folderSource,
        StudyResourceQueryDto q)
    {
        if (!SubjectMatches(subject, q.Subject)) return false;
        if (!TeacherMatches(subject?.Teacher, q.Teacher)) return false;
        var keywords = ParseList(asset.MatchKeywordsJson);
        if (!TextMatches(q.Topic, asset.DisplayName, asset.Note, string.Join(" ", keywords))) return false;
        if (!LessonMatches(q.Lesson, asset.FileName ?? LastSegment(asset.DisplayName), asset.DisplayName,
                string.Join(" ", keywords))) return false;
        if (!string.IsNullOrWhiteSpace(q.MediaKind) &&
            !string.Equals(asset.MediaKind, q.MediaKind.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (!EvidenceMatches(q.EvidenceState, asset.EvidenceState)) return false;
        var hasFolderEntry = folderSource != "none";
        if (!BindingMatches(q.BindingState, asset.BindingState, hasFolderEntry)) return false;
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            var haystack = string.Join(" ",
                asset.Key, asset.DisplayName, asset.MediaKind, asset.FileName, asset.Note,
                subject?.Id ?? asset.SubjectId, subject?.Name ?? "", subject?.Teacher ?? "",
                string.Join(" ", keywords));
            if (!Normalize(haystack).Contains(Normalize(q.Q), StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool SubjectMatches(LaunchSubjectSeed? subject, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        if (subject is null) return false;
        var needle = Normalize(filter);
        return Normalize(subject.Id) == needle || Normalize(subject.Name) == needle
            || Normalize(subject.Name).Contains(needle, StringComparison.Ordinal);
    }

    private static bool TeacherMatches(string? teacher, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        if (string.IsNullOrWhiteSpace(teacher)) return false;
        return Normalize(teacher).Contains(Normalize(filter), StringComparison.Ordinal);
    }

    private static bool TextMatches(string? filter, params string?[] values)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var needle = Normalize(filter);
        return values.Any(v => !string.IsNullOrWhiteSpace(v) &&
            Normalize(v).Contains(needle, StringComparison.Ordinal));
    }

    /// <summary>Lesson labels are matched as text - nothing is inferred. "第7-8节" also matches the
    /// stored "7-8节" by stripping the classifier characters around a range.</summary>
    private static bool LessonMatches(string? filter, params string?[] values)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var needle = NormalizeLesson(filter);
        if (needle.Length == 0) return true;
        return values.Any(v => !string.IsNullOrWhiteSpace(v) &&
            NormalizeLesson(v).Contains(needle, StringComparison.Ordinal));
    }

    private static bool EvidenceMatches(string? filter, string? evidence)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        return string.Equals((evidence ?? "").Trim(), filter.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool BindingMatches(string? filter, string ownState, bool hasFolderEntry)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        return filter.Trim().ToLowerInvariant() switch
        {
            "folder" => hasFolderEntry,
            "verified" => ownState == "verified",
            "unbound" => ownState == "unbound",
            "missing" => ownState == "missing",
            "ambiguous" => ownState == "ambiguous",
            _ => true,
        };
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    internal static string? ValidateUrl(string url)
    {
        if (url.Length > 2048) return "The link must be at most 2048 characters long.";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "The link must be an absolute http(s) address.";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return "Only http(s) links are accepted - the browser opens the resource in your own Netdisk session.";
        return null;
    }

    internal static bool LooksLikeFile(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var path = uri.AbsolutePath.ToLowerInvariant();
        return FileExtensions.Any(ext => path.EndsWith(ext, StringComparison.Ordinal));
    }

    /// <summary>The link kind as the client renders it: the asset's own file/folder link, else the
    /// inherited locator-root folder, else a local note, else none. A resource the user marked
    /// "missing" has no entry at all - a bound parent folder must not resurrect it as openable.</summary>
    internal static string EffectiveLinkKind(PlanResourceAssetEntity asset, PlanResourceRootEntity? root) =>
        asset.BindingState == "missing" ? "none"
            : asset.FileUrl is not null ? "file"
            : asset.FolderUrl is not null ? "folder"
            : root is { FolderUrl: not null } ? "root_folder"
            : asset.LocalPath is not null ? "local"
            : "none";

    internal static StudyAssetDto ToAssetDto(PlanResourceAssetEntity asset, PlanResourceRootEntity? root, List<string> usedByTasks)
    {
        var linkKind = EffectiveLinkKind(asset, root);
        var folderUrl = linkKind == "none" ? null : asset.FolderUrl ?? root?.FolderUrl;
        return new StudyAssetDto
        {
            Key = asset.Key,
            RootKey = asset.RootKey,
            RootDisplayName = root?.DisplayName ?? "",
            SubjectId = asset.SubjectId,
            DisplayName = asset.DisplayName,
            MediaKind = asset.MediaKind,
            EvidenceState = asset.EvidenceState,
            BindingState = asset.BindingState,
            LinkKind = linkKind,
            Url = asset.FileUrl,
            FolderUrl = folderUrl,
            LocalPath = asset.LocalPath,
            FileNameToFind = asset.FileName ?? LastSegment(asset.DisplayName),
            Breadcrumb = root is null ? [] : ParseList(root.CloudBreadcrumbJson),
            MatchKeywords = ParseList(asset.MatchKeywordsJson),
            Note = asset.Note,
            VerifiedAt = asset.VerifiedAt,
            UsedByTasks = usedByTasks,
        };
    }

    internal static StudyResourceRootDto ToRootDto(PlanResourceRootEntity root, List<PlanResourceAssetEntity> assets,
        string subjectName) => new()
        {
            Key = root.Key,
            SubjectId = root.SubjectId,
            SubjectName = subjectName,
            DisplayName = root.DisplayName,
            Breadcrumb = ParseList(root.CloudBreadcrumbJson),
            BreadcrumbStatus = root.BreadcrumbStatus,
            FolderUrl = root.FolderUrl,
            BindingState = root.BindingState,
            Note = root.Note,
            AssetCount = assets.Count,
            BoundCount = assets.Count(a => a.BindingState == "verified"),
            InheritedCount = assets.Count(a => a.FileUrl is null && a.FolderUrl is null),
            ContainsAnswers = RootContainsAnswers(assets),
            UpdatedAt = root.UpdatedAt,
        };

    /// <summary>Only known V5 evidence counts: an asset explicitly typed "answer" or whose label
    /// says answer/explanation. A folder is never assumed to contain answers just because the
    /// subject has them.</summary>
    internal static bool RootContainsAnswers(IEnumerable<PlanResourceAssetEntity> assets) =>
        assets.Any(a => a.MediaKind == "answer"
            || AnswerWords.Any(w => (a.DisplayName + " " + a.FileName).Contains(w, StringComparison.Ordinal)));

    private static void ClearAssetAddress(PlanResourceAssetEntity asset)
    {
        asset.FileUrl = null;
        asset.FolderUrl = null;
        asset.LocalPath = null;
        asset.VerifiedAt = null;
    }

    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant()
            .Replace('–', '-').Replace('—', '-').Replace('－', '-').Replace('～', '-');
        return string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
    }

    /// <summary>Lesson matching only: strip the Chinese classifier around a number range so both
    /// "第7-8节" and "7-8节" find the same label. No number is extracted or invented.</summary>
    private static string NormalizeLesson(string? value)
    {
        var text = Normalize(value);
        text = text.Replace("第", "").Replace("节", "").Replace("讲", "").Replace("次", "");
        return text;
    }

    private static string RootDisplayName(LaunchRootSeed root)
    {
        var segments = root.CloudBreadcrumbSegments.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (segments.Count == 0) return root.Id;
        return segments.Count >= 2 ? $"{segments[1]}·{segments[^1]}" : segments[^1];
    }

    private static List<string> HintList(LaunchAssetSeed asset)
    {
        if (asset.RelativeFolderHint.Count > 0) return asset.RelativeFolderHint;
        var (_, folderHint) = SplitDisplayName(asset);
        return string.IsNullOrWhiteSpace(folderHint) ? [] : [folderHint];
    }

    /// <summary>"第1讲 … / 配套习题/课后作业" → ("配套习题/课后作业", "第1讲 …").</summary>
    internal static (string FileName, string FolderHint) SplitDisplayName(LaunchAssetSeed asset)
    {
        var segments = asset.DisplayName.Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0) return (asset.DisplayName, "");
        if (segments.Length == 1) return (segments[0], "");
        return (segments[^1], segments[^2]);
    }

    internal static string LastSegment(string displayName)
    {
        var segments = displayName.Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return segments.Length == 0 ? displayName : segments[^1];
    }

    internal static List<string> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
