// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>The V5.1 resource catalogue: 118 unique topic mappings that future tasks may reference,
/// 44 concrete resources, no invented URL and no duplicated mapping id. The catalogue lives in the
/// embedded V5 document only; the query joins the live binding rows instead of copying it into a
/// second table.</summary>
public class LaunchCatalogSeedTests
{
    [Fact]
    public void The_embedded_catalogue_has_118_unique_mappings_across_six_subjects()
    {
        var seed = LaunchSeedStore.LoadSeed();
        var mappings = seed.Subjects.SelectMany(s => s.Catalog).ToList();

        Assert.Equal(LaunchSeedStore.ExpectedCatalogMappingCount, mappings.Count);
        Assert.Equal(LaunchSeedStore.ExpectedSubjectCount, seed.Subjects.Count);
        Assert.Equal(mappings.Count, mappings.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(seed.Subjects, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Teacher));
            Assert.NotEmpty(s.Catalog);
        });
    }

    [Fact]
    public void The_catalogue_validation_rejects_a_duplicate_and_an_unknown_root()
    {
        var seed = LaunchSeedStore.LoadSeed();
        var first = seed.Subjects[0];
        first.Catalog.Add(new LaunchCatalogMappingSeed
        {
            Id = first.Catalog[0].Id,
            ResourceId = first.Catalog[0].ResourceId,
            Topic = "重复",
            Locator = "重复",
            LocatorRootId = first.Catalog[0].LocatorRootId,
        });

        var issues = LaunchSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "catalog.duplicate");

        var seed2 = LaunchSeedStore.LoadSeed();
        seed2.Subjects[1].Catalog[0].LocatorRootId = "does-not-exist";
        var issues2 = LaunchSeedValidator.Validate(seed2);
        Assert.Contains(issues2, i => i.Severity == "error" && i.Code == "catalog.root");
    }

    [Fact]
    public void The_summary_reports_the_catalogue_count_and_no_verified_address()
    {
        var summary = LaunchSeedValidator.BuildSummary(LaunchSeedStore.LoadSeed());

        Assert.Equal(118, summary.CatalogMappings);
        Assert.Equal(0, summary.BoundAssets);
    }
}

/// <summary>End-to-end V5.1 contract: URL-free catalogue queries, root-folder inheritance, the
/// answer gate and the two-day merged preparation view.</summary>
public class StudyResourceEndpointTests
{
    private static async Task<HttpClient> AuthedClientAsync(CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, "Resource user", new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);
        return client;
    }

    private static async Task ImportLaunchAsync(HttpClient client)
    {
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash, AllowReplace = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { })).StatusCode);
    }

    private static async Task<StudyResourceCatalogDto> CatalogAsync(HttpClient client, string query = "") =>
        (await client.GetFromJsonAsync<StudyResourceCatalogDto>($"/api/studyplan/resources/catalog{query}"))!;

    private static async Task<StudyResourcePrepDto> PrepAsync(HttpClient client, string date = "2026-12-04") =>
        (await client.GetFromJsonAsync<StudyResourcePrepDto>(
            $"/api/studyplan/resources/prep?from={date}&days=2"))!;

    [Fact]
    public async Task The_catalogue_returns_118_unique_mappings_and_44_assets_without_any_url()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        var response = await client.GetAsync("/api/studyplan/resources/catalog");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("http", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pan.baidu", wire, StringComparison.OrdinalIgnoreCase);

        var catalog = (await response.Content.ReadFromJsonAsync<StudyResourceCatalogDto>())!;
        Assert.Equal(118, catalog.TotalMappings);
        Assert.Equal(118, catalog.Mappings.Count);
        Assert.Equal(44, catalog.TotalAssets);
        Assert.Equal(44, catalog.Assets.Count);
        Assert.Equal(118, catalog.Mappings.Select(m => m.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(catalog.Mappings, m =>
        {
            Assert.StartsWith(m.SubjectId + "-map-", m.Key, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(m.Topic));
            Assert.False(string.IsNullOrWhiteSpace(m.Locator));
            Assert.False(string.IsNullOrWhiteSpace(m.Teacher));
            Assert.Equal("unbound", m.BindingState);
            Assert.False(m.HasFolderEntry);
            Assert.Equal("none", m.FolderEntrySource);
        });
        Assert.All(catalog.Assets, a =>
        {
            Assert.Equal("unbound", a.BindingState);
            Assert.False(a.HasFileEntry);
            Assert.False(a.HasFolderEntry);
        });
        Assert.Equal(8, catalog.Mappings.Count(m => m.SubjectId == "math"));
        Assert.Equal(33, catalog.Mappings.Count(m => m.SubjectId == "bio"));
    }

    [Fact]
    public async Task The_catalogue_filters_by_subject_teacher_topic_lesson_type_and_state()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        var math = await CatalogAsync(client, "?subject=math");
        Assert.Equal(8, math.Mappings.Count);
        Assert.All(math.Mappings, m => Assert.Equal("math", m.SubjectId));

        var teacher = await CatalogAsync(client, "?teacher=示例主讲&subject=physics");
        Assert.Equal(20, teacher.Mappings.Count);
        Assert.All(teacher.Mappings, m => Assert.Equal("示例主讲", m.Teacher));

        var topic = await CatalogAsync(client, "?topic=立体几何");
        Assert.Contains(topic.Mappings, m => m.Key == "math-map-03");
        Assert.Contains(topic.Assets, a => a.Key == "m-geo1");

        var lesson = await CatalogAsync(client, "?lesson=第7-8节");
        Assert.Contains(lesson.Assets, a => a.Key == "c-rate78");
        Assert.Contains(lesson.Assets, a => a.Key == "c-rate78-video");
        Assert.Contains(lesson.Mappings, m => m.Key == "chem-map-03");

        var video = await CatalogAsync(client, "?mediaKind=video");
        Assert.Empty(video.Mappings);
        Assert.All(video.Assets, a => Assert.Equal("video", a.MediaKind));
        Assert.Contains(video.Assets, a => a.Key == "p-j04-video");

        var evidence = await CatalogAsync(client, "?evidenceState=visible_label");
        Assert.NotEmpty(evidence.Assets);
        Assert.All(evidence.Assets, a => Assert.Equal("visible_label", a.EvidenceState));

        var none = await CatalogAsync(client, "?bindingState=verified");
        Assert.Empty(none.Mappings);
        Assert.Empty(none.Assets);
    }

    [Fact]
    public async Task A_root_folder_is_inherited_by_assets_without_verifying_them()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        var bound = await client.PostAsJsonAsync("/api/studyplan/asset-roots/math-check-root/bind",
            new BindLaunchRootRequestDto { FolderUrl = "https://pan.baidu.com/s/1mathcheck" });
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);
        var root = (await bound.Content.ReadFromJsonAsync<StudyResourceRootDto>())!;
        Assert.Equal("verified", root.BindingState);
        Assert.Equal(5, root.AssetCount);
        Assert.Equal(0, root.BoundCount);
        Assert.Equal(5, root.InheritedCount);
        Assert.False(root.ContainsAnswers);
        Assert.Equal("数学", root.SubjectName);

        var assets = (await client.GetFromJsonAsync<List<StudyAssetDto>>("/api/studyplan/assets"))!;
        var asset = assets.Single(a => a.Key == "m-geo1");
        Assert.Equal("unbound", asset.BindingState);
        Assert.Equal("root_folder", asset.LinkKind);
        Assert.Equal("https://pan.baidu.com/s/1mathcheck", asset.FolderUrl);
        Assert.Null(asset.Url);
        Assert.Contains("立体几何选填（一）", asset.FileNameToFind);

        // The day view exposes the inherited folder entry but still says the file is unverified.
        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var task = day.Tasks.Single(t => t.TaskKey.EndsWith("-03", StringComparison.Ordinal));
        var primary = task.Primary.Single(a => a.Key == "m-geo1");
        Assert.True(primary.InheritsRootFolder);
        Assert.Equal("https://pan.baidu.com/s/1mathcheck", primary.OpenUrl);
        Assert.Equal("unbound", primary.BindingState);
        Assert.False(primary.Locked);

        // An explicit file link overrides the inherited folder; unbinding falls back to it.
        var file = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/bind",
            new BindLaunchAssetRequestDto { Url = "https://pan.baidu.com/s/1geofile", LinkKind = "file" });
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var fileAsset = (await file.Content.ReadFromJsonAsync<StudyAssetDto>())!;
        Assert.Equal("file", fileAsset.LinkKind);
        Assert.Equal("verified", fileAsset.BindingState);
        Assert.Equal("https://pan.baidu.com/s/1geofile", fileAsset.Url);

        var unboundAsset = (await (await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/unbind", new { }))
            .Content.ReadFromJsonAsync<StudyAssetDto>())!;
        Assert.Equal("root_folder", unboundAsset.LinkKind);
        Assert.Equal("unbound", unboundAsset.BindingState);

        await factory.WithDbAsync(async db =>
            Assert.All(await db.PlanResourceAssets.ToListAsync(), a => Assert.Equal("unbound", a.BindingState)));

        await client.PostAsJsonAsync("/api/studyplan/asset-roots/math-check-root/bind",
            new BindLaunchRootRequestDto { FolderUrl = "" });
        var afterUnbind = (await client.GetFromJsonAsync<List<StudyAssetDto>>("/api/studyplan/assets"))!
            .Single(a => a.Key == "m-geo1");
        Assert.Equal("none", afterUnbind.LinkKind);
        Assert.Null(afterUnbind.FolderUrl);
    }

    [Fact]
    public async Task The_catalogue_reports_folder_inheritance_and_the_answer_material()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        await client.PostAsJsonAsync("/api/studyplan/asset-roots/bio-paper-root/bind",
            new BindLaunchRootRequestDto { FolderUrl = "https://pan.baidu.com/s/1biopapers" });

        var roots = (await client.GetFromJsonAsync<List<StudyResourceRootDto>>("/api/studyplan/asset-roots"))!;
        var bio = roots.Single(r => r.Key == "bio-paper-root");
        Assert.True(bio.ContainsAnswers);
        Assert.Equal(3, bio.InheritedCount);

        var catalog = await CatalogAsync(client, "?subject=bio&bindingState=folder");
        Assert.Contains(catalog.Mappings, m => m.RootKey == "bio-paper-root" && m.HasFolderEntry);
        var paper = catalog.Assets.Single(a => a.Key == "b-paper1");
        Assert.True(paper.HasFolderEntry);
        Assert.Equal("root", paper.FolderEntrySource);
        Assert.Equal("unbound", paper.BindingState);
        Assert.Equal("root_folder", paper.LinkKind);
    }

    [Fact]
    public async Task An_answer_resource_stays_locked_even_when_its_root_folder_is_bound()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        await client.PostAsJsonAsync("/api/studyplan/asset-roots/math-main-root/bind",
            new BindLaunchRootRequestDto { FolderUrl = "https://pan.baidu.com/s/1mathmain" });

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var task = day.Tasks.Single(t => t.TaskKey.EndsWith("-02", StringComparison.Ordinal));
        var locked = task.AfterAttempt.Single(a => a.Key == "m-geo-video");
        Assert.True(locked.Locked);
        Assert.Null(locked.OpenUrl);
        Assert.Null(locked.FolderUrl);
        Assert.Equal("root_folder", locked.LinkKind);

        var prep = await PrepAsync(client);
        var prepLocked = prep.Entries.Single(e => e.Key == "m-geo-video");
        Assert.True(prepLocked.Locked);
        Assert.Null(prepLocked.OpenUrl);
        Assert.Null(prepLocked.FolderUrl);
        Assert.Contains("after_attempt", prepLocked.Roles);

        var attempt = await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/attempt",
            new StudyTaskAttemptRequestDto { Attempted = true });
        Assert.Equal(HttpStatusCode.OK, attempt.StatusCode);

        var unlockedDay = (await attempt.Content.ReadFromJsonAsync<StudyDayDto>())!;
        var unlocked = unlockedDay.Tasks.Single(t => t.SessionId == task.SessionId)
            .AfterAttempt.Single(a => a.Key == "m-geo-video");
        Assert.False(unlocked.Locked);
        Assert.Equal("https://pan.baidu.com/s/1mathmain", unlocked.OpenUrl);

        var unlockedPrep = await PrepAsync(client);
        var unlockedEntry = unlockedPrep.Entries.Single(e => e.Key == "m-geo-video");
        Assert.False(unlockedEntry.Locked);
        Assert.Equal("https://pan.baidu.com/s/1mathmain", unlockedEntry.OpenUrl);
    }

    [Fact]
    public async Task The_preparation_view_merges_the_two_days_by_resource()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        var prep = await PrepAsync(client);

        Assert.Equal(2, prep.Days.Count);
        Assert.Equal(new DateTime(2026, 12, 4), prep.Days[0].Date);
        Assert.Equal(new DateTime(2026, 12, 5), prep.Days[1].Date);
        Assert.Equal(5, prep.Days[0].TaskCount);
        Assert.Equal(6, prep.Days[1].TaskCount);
        Assert.Equal(240, prep.Days[0].PlannedMinutes);
        Assert.Equal(240, prep.Days[1].PlannedMinutes);

        // Every distinct resource the first two demo days point at is present.
        var required = new[]
        {
            "vocab", "m-geo1", "m-practice", "b-paper1", "b-answer1",
            "b-review", "c-rate78-video", "chi-read",
        };
        foreach (var key in required) Assert.Contains(prep.Entries, e => e.Key == key);

        Assert.Equal(21, prep.Entries.Count);
        Assert.Equal(21, prep.Entries.Select(e => e.Key).Distinct(StringComparer.Ordinal).Count());
        var unseen = prep.Entries.Single(e => e.Key == "m-unseen");
        Assert.Equal(3, unseen.UsedBy.Count);
        Assert.Contains("fallback", unseen.Roles);

        // Answer/explanation entries stay locked until the attempt; the answer paper itself is a
        // primary resource of the marking task and is already marked with the honest warning.
        Assert.Equal(3, prep.LockedEntries);
        Assert.All(prep.Entries.Where(e => e.Locked), e => Assert.Null(e.OpenUrl));
        Assert.Contains(prep.Entries, e => e.Key == "c-rate78-video" && e.Locked);
        Assert.Contains(prep.Entries, e => e.Key == "b-review" && e.Locked);
        Assert.False(prep.Entries.Single(e => e.Key == "b-answer1").Locked);
        Assert.True(prep.Entries.Single(e => e.Key == "b-answer1").RootContainsAnswers);
        Assert.Equal(0, prep.ReadyEntries);
        Assert.Equal(18, prep.UnboundEntries);

        var bioRoot = prep.Roots.Single(r => r.Key == "bio-paper-root");
        Assert.True(bioRoot.ContainsAnswers);
        Assert.NotEmpty(bioRoot.Breadcrumb);
    }

    [Fact]
    public async Task The_preparation_view_starts_at_the_requested_day_and_moves_to_the_next_day_with_tasks()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        var prep = await PrepAsync(client, "2026-12-06");
        Assert.Equal(2, prep.Days.Count);
        Assert.Equal(new DateTime(2026, 12, 6), prep.Days[0].Date);
        // No fixed Sunday rest since 2026-12-04: an empty Sunday is an empty day, not a rest day.
        // Only an explicit per-day "rest" mode marks a day as rest.
        Assert.False(prep.Days[0].IsRestDay);
        Assert.Equal(0, prep.Days[0].TaskCount);
        Assert.Equal(new DateTime(2026, 12, 7), prep.Days[1].Date);
        Assert.Equal(5, prep.Days[1].TaskCount);
        Assert.All(prep.Entries, e => Assert.All(e.UsedBy, u => Assert.Equal(new DateTime(2026, 12, 7), u.Date)));
    }

    [Fact]
    public async Task Marking_a_candidate_missing_or_uncertain_never_marks_it_verified()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportLaunchAsync(client);

        var invalid = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/state",
            new MarkStudyAssetStateRequestDto { State = "verified" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // Even with the parent folder bound, a resource the user marked missing must not become
        // openable through inheritance.
        await client.PostAsJsonAsync("/api/studyplan/asset-roots/math-check-root/bind",
            new BindLaunchRootRequestDto { FolderUrl = "https://pan.baidu.com/s/1mathcheck" });

        var missing = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/state",
            new MarkStudyAssetStateRequestDto { State = "missing" });
        Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
        var missingAsset = (await missing.Content.ReadFromJsonAsync<StudyAssetDto>())!;
        Assert.Equal("missing", missingAsset.BindingState);
        Assert.Null(missingAsset.Url);
        Assert.Null(missingAsset.FolderUrl);
        Assert.Equal("none", missingAsset.LinkKind);

        var afterMissing = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var missingRow = afterMissing.Tasks.Single(t => t.TaskKey.EndsWith("-03", StringComparison.Ordinal))
            .Primary.Single(a => a.Key == "m-geo1");
        Assert.Null(missingRow.OpenUrl);
        Assert.False(missingRow.InheritsRootFolder);
        var prepMissing = await PrepAsync(client);
        var prepMissingEntry = prepMissing.Entries.Single(e => e.Key == "m-geo1");
        Assert.Null(prepMissingEntry.OpenUrl);
        Assert.Equal("missing", prepMissingEntry.BindingState);

        var ambiguous = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/state",
            new MarkStudyAssetStateRequestDto { State = "ambiguous" });
        var ambiguousAsset = (await ambiguous.Content.ReadFromJsonAsync<StudyAssetDto>())!;
        Assert.Equal("ambiguous", ambiguousAsset.BindingState);

        var cleared = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/state",
            new MarkStudyAssetStateRequestDto { State = "unbound" });
        Assert.Equal("unbound", (await cleared.Content.ReadFromJsonAsync<StudyAssetDto>())!.BindingState);

        var rebound = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/bind",
            new BindLaunchAssetRequestDto { Url = "https://pan.baidu.com/s/1geoagain", LinkKind = "file" });
        var reboundAsset = (await rebound.Content.ReadFromJsonAsync<StudyAssetDto>())!;
        Assert.Equal("verified", reboundAsset.BindingState);
        Assert.StartsWith("https://pan.baidu.com/", reboundAsset.Url);
    }

    [Fact]
    public async Task The_resource_contract_requires_a_session()
    {
        using var factory = new CustomWebApplicationFactory();
        using var anonymous = factory.CreateClient();
        // The test factory auto-signs in its seeded user; drop the credential to prove the
        // resource contract is session-gated.
        anonymous.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/studyplan/resources/catalog")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/studyplan/resources/prep")).StatusCode);
    }
}
