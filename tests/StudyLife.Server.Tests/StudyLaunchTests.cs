// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>V5.0 launch document contract: 31 concrete tasks, six study days, 1,440 minutes, the
/// cloud locator index, and - the honesty rule - not a single "verified" address in the file.</summary>
public class LaunchSeedValidatorTests
{
    [Fact]
    public void The_embedded_v5_document_has_no_validation_errors()
    {
        var issues = LaunchSeedValidator.Validate(LaunchSeedStore.LoadSeed());

        Assert.DoesNotContain(issues, i => i.Severity == "error");
    }

    [Fact]
    public void The_summary_matches_the_agreed_counts()
    {
        var summary = LaunchSeedValidator.BuildSummary(LaunchSeedStore.LoadSeed());

        Assert.Equal(31, summary.Tasks);
        Assert.Equal(1440, summary.TotalMinutes);
        Assert.Equal(6, summary.StudyDays);
        Assert.Equal(17, summary.Roots);
        Assert.Equal(44, summary.Assets);
        Assert.Equal(0, summary.BoundAssets);
        Assert.All(summary.MinutesByDate.Values, minutes => Assert.Equal(240, minutes));
    }

    [Fact]
    public void Every_task_resource_reference_resolves_and_no_address_is_claimed()
    {
        var seed = LaunchSeedStore.LoadSeed();
        var assetIds = seed.ResourceAccess.LaunchAssetLocators.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var task in seed.LaunchWeek.Tasks)
        {
            foreach (var id in task.ResourceActions.Primary.Concat(task.ResourceActions.AfterAttempt)
                         .Concat(task.ResourceActions.Fallback))
                Assert.Contains(id, assetIds);
        }

        Assert.All(seed.ResourceAccess.LaunchAssetLocators,
            a => Assert.Equal("unbound", a.BindingState));
        Assert.All(seed.ResourceAccess.LaunchAssetLocators,
            a => Assert.Null(a.VerifiedPrivateUrl));
    }

    [Fact]
    public void A_missing_task_is_rejected()
    {
        var seed = LaunchSeedStore.LoadSeed();
        seed.LaunchWeek.Tasks.RemoveAt(0);

        var issues = LaunchSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "launch.tasks.count");
    }

    [Fact]
    public void A_sunday_task_is_rejected()
    {
        var seed = LaunchSeedStore.LoadSeed();
        seed.LaunchWeek.Tasks[0].Date = "2026-12-06";

        var issues = LaunchSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "launch.task.sunday");
    }

    [Fact]
    public void An_unknown_asset_reference_is_rejected()
    {
        var seed = LaunchSeedStore.LoadSeed();
        seed.LaunchWeek.Tasks[0].ResourceActions.Primary.Add("does-not-exist");

        var issues = LaunchSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "launch.task.unknown_asset");
    }

    [Fact]
    public void A_claimed_verified_address_is_rejected()
    {
        var seed = LaunchSeedStore.LoadSeed();
        seed.ResourceAccess.LaunchAssetLocators[0].VerifiedPrivateUrl = "https://pan.baidu.com/s/xyz";

        var issues = LaunchSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "asset.claims_verification");
    }
}

/// <summary>End-to-end launch flow against the real HTTP stack: plan prerequisite, idempotent
/// import of the 31 tasks, the day view, the attempt gate and the quick record.</summary>
public class StudyLaunchEndpointTests
{
    private static async Task<HttpClient> AuthedClientAsync(CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, "Launch user", new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);
        return client;
    }

    private static async Task ImportPlanAsync(HttpClient client)
    {
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var apply = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash, AllowReplace = false });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
    }

    private static async Task<LaunchImportPreviewDto> LaunchPreviewAsync(HttpClient client) =>
        (await (await client.PostAsJsonAsync("/api/studyplan/launch/preview", new { }))
            .Content.ReadFromJsonAsync<LaunchImportPreviewDto>())!;

    [Fact]
    public async Task Launch_import_requires_the_plan_and_is_idempotent()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);

        var rejected = await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var rejectedBody = (await rejected.Content.ReadFromJsonAsync<LaunchImportResultDto>())!;
        Assert.Equal("rejected", rejectedBody.Status);
        Assert.Contains("V4", rejectedBody.Message);

        await ImportPlanAsync(client);

        var preview = await LaunchPreviewAsync(client);
        Assert.Equal(31, preview.TaskCount);
        Assert.Equal(1440, preview.TotalMinutes);
        Assert.Equal(6, preview.Days.Count);
        Assert.True(preview.CanApply);

        var applied = await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });
        var appliedBody = await applied.Content.ReadAsStringAsync();
        Assert.True(applied.StatusCode == HttpStatusCode.OK, appliedBody);
        var result = (await applied.Content.ReadFromJsonAsync<LaunchImportResultDto>())!;
        Assert.Equal("applied", result.Status);
        Assert.Equal(31, result.CreatedSessions);

        var seed = LaunchSeedStore.LoadSeed();
        var expectedLinks = seed.LaunchWeek.Tasks.Sum(t =>
            t.ResourceActions.Primary.Count + t.ResourceActions.AfterAttempt.Count + t.ResourceActions.Fallback.Count);

        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(31, await db.Sessions.CountAsync());
            Assert.Equal(31, await db.PlanLaunchTasks.CountAsync());
            Assert.Equal(44, await db.PlanResourceAssets.CountAsync());
            Assert.Equal(17, await db.PlanResourceRoots.CountAsync());
            Assert.Equal(expectedLinks, await db.PlanTaskAssets.CountAsync());
            Assert.All(await db.PlanResourceAssets.ToListAsync(), a => Assert.Equal("unbound", a.BindingState));
        });

        var again = await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var noop = (await again.Content.ReadFromJsonAsync<LaunchImportResultDto>())!;
        Assert.Equal("noop", noop.Status);
        Assert.Equal(0, noop.CreatedSessions);

        await factory.WithDbAsync(async db => Assert.Equal(31, await db.Sessions.CountAsync()));
    }

    [Fact]
    public async Task The_day_view_reports_240_minutes_and_the_resource_roles()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;

        Assert.True(day.HasLaunchPlan);
        Assert.Equal(5, day.Tasks.Count);
        Assert.Equal(240, day.PlannedMinutes);
        Assert.All(day.Tasks, t => Assert.NotEmpty(t.Primary));
        var mathDiagnose = day.Tasks.Single(t => t.TaskKey.EndsWith("-02", StringComparison.Ordinal));
        Assert.Single(mathDiagnose.AfterAttempt);
        Assert.False(mathDiagnose.AnswerUnlocked);
        Assert.Null(mathDiagnose.AfterAttempt[0].OpenUrl);
        Assert.False(string.IsNullOrWhiteSpace(mathDiagnose.AfterAttempt[0].FileNameToFind));
    }

    [Fact]
    public async Task Binding_a_netdisk_link_unlocks_only_after_the_attempt()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var invalid = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo-video/bind",
            new BindLaunchAssetRequestDto { Url = "file:///D:/secret.pdf" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var bound = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo-video/bind",
            new BindLaunchAssetRequestDto { Url = "https://pan.baidu.com/s/1V5video", LinkKind = "file" });
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);
        var asset = (await bound.Content.ReadFromJsonAsync<StudyAssetDto>())!;
        Assert.Equal("verified", asset.BindingState);
        Assert.Equal("file", asset.LinkKind);

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var task = day.Tasks.Single(t => t.TaskKey.EndsWith("-02", StringComparison.Ordinal));
        Assert.Null(task.AfterAttempt[0].OpenUrl);

        var attempt = await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/attempt",
            new StudyTaskAttemptRequestDto { Attempted = true });
        Assert.Equal(HttpStatusCode.OK, attempt.StatusCode);
        var unlocked = (await attempt.Content.ReadFromJsonAsync<StudyDayDto>())!;
        var unlockedTask = unlocked.Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.True(unlockedTask.AnswerUnlocked);
        Assert.Equal("https://pan.baidu.com/s/1V5video", unlockedTask.AfterAttempt[0].OpenUrl);

        var relocked = await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/attempt",
            new StudyTaskAttemptRequestDto { Attempted = false });
        var relockedDay = (await relocked.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.Null(relockedDay.Tasks.Single(t => t.SessionId == task.SessionId).AfterAttempt[0].OpenUrl);
    }

    [Fact]
    public async Task A_folder_link_is_kept_and_the_filename_to_look_for_is_reported()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var bound = await client.PostAsJsonAsync("/api/studyplan/assets/m-geo1/bind",
            new BindLaunchAssetRequestDto { Url = "https://pan.baidu.com/s/1V5folder", LinkKind = "folder" });
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var mathTask = day.Tasks.Single(t => t.TaskKey.EndsWith("-03", StringComparison.Ordinal));
        var primary = mathTask.Primary.Single(a => a.Key == "m-geo1");
        Assert.Equal("folder", primary.LinkKind);
        Assert.Equal("https://pan.baidu.com/s/1V5folder", primary.OpenUrl);
        Assert.Contains("立体几何选填（一）", primary.FileNameToFind);
    }

    [Fact]
    public async Task The_quick_record_validates_and_can_complete_the_task()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var task = day.Tasks.First();

        var bad = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto { CorrectCount = 5, TotalCount = 3 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var saved = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto
            {
                ActualMinutes = 22,
                CorrectCount = 4,
                TotalCount = 6,
                Blocker = "平行判定依据说不清",
                VideoResumeSeconds = 750,
                Completed = true,
            });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var updated = (await saved.Content.ReadFromJsonAsync<StudyDayDto>())!.Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.True(updated.IsCompleted);
        Assert.Equal(22, updated.ActualMinutes);
        Assert.Equal(4, updated.CorrectCount);
        Assert.Equal(750, updated.VideoResumeSeconds);

        await factory.WithDbAsync(async db =>
        {
            Assert.True(await db.Sessions.Where(s => s.Id == task.SessionId).Select(s => s.IsCompleted).SingleAsync());
            Assert.Equal(1, await db.PlanLaunchTasks.CountAsync(t => t.TaskKey == task.TaskKey && t.CompletedAt != null));
        });
    }

    [Fact]
    public async Task The_three_level_self_feedback_is_stored_and_an_unknown_value_is_rejected()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var task = day.Tasks.First();

        var invalid = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto { SelfFeedback = "great" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var saved = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto
            {
                ActualMinutes = 18,
                SelfFeedback = AiTeachingFeedback.Shaky,
                SelfNote = "SELF-NOTE-9955 还差最后一步",
            });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var updated = (await saved.Content.ReadFromJsonAsync<StudyDayDto>())!.Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.Equal(AiTeachingFeedback.Shaky, updated.SelfFeedback);
        Assert.Equal("SELF-NOTE-9955 还差最后一步", updated.SelfNote);

        await factory.WithDbAsync(async db =>
        {
            var entity = await db.PlanLaunchTasks.SingleAsync(t => t.TaskKey == task.TaskKey);
            Assert.Equal(AiTeachingFeedback.Shaky, entity.SelfFeedback);
        });

        // An explicit empty value clears the report again; a missing value leaves it untouched.
        var cleared = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto { SelfFeedback = "", SelfNote = "" });
        var clearedTask = (await cleared.Content.ReadFromJsonAsync<StudyDayDto>())!
            .Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.Equal("", clearedTask.SelfFeedback);
        Assert.Null(clearedTask.SelfNote);
    }

    [Fact]
    public async Task Reduced_and_minimum_modes_pick_only_three_tasks()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var reduced = await client.PutAsJsonAsync("/api/studyplan/day/mode",
            new SetStudyDayModeRequestDto { Date = DateTime.Parse("2026-12-07"), Mode = "reduced" });
        Assert.Equal(HttpStatusCode.OK, reduced.StatusCode);
        var reducedDay = (await reduced.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.Equal("reduced", reducedDay.Mode);
        Assert.Equal(3, reducedDay.ModePlan.Count);
        Assert.Equal(120, reducedDay.ModePlan.Sum(p => p.Minutes));
        Assert.Equal(3, reducedDay.Tasks.Count(t => t.InScope));

        var minimum = await client.PutAsJsonAsync("/api/studyplan/day/mode",
            new SetStudyDayModeRequestDto { Date = DateTime.Parse("2026-12-07"), Mode = "minimum" });
        var minimumDay = (await minimum.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.Equal(60, minimumDay.ModePlan.Sum(p => p.Minutes));
        Assert.Equal(3, minimumDay.Tasks.Count(t => t.InScope));

        var rest = await client.PutAsJsonAsync("/api/studyplan/day/mode",
            new SetStudyDayModeRequestDto { Date = DateTime.Parse("2026-12-07"), Mode = "rest" });
        var restDay = (await rest.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.Equal("rest", restDay.Mode);
        Assert.All(restDay.Tasks, t => Assert.False(t.InScope));

        var unknown = await client.PutAsJsonAsync("/api/studyplan/day/mode",
            new SetStudyDayModeRequestDto { Date = DateTime.Parse("2026-12-07"), Mode = "whatever" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task Materials_list_covers_the_next_study_days_with_real_binding_state()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var materials = (await client.GetFromJsonAsync<List<StudyMaterialItemDto>>("/api/studyplan/materials?days=2"))!;

        // The list is windowed to the next study days. Before the launch week ends it must carry
        // rows; after 2026-12-10 the window legitimately has none (the plan has moved on).
        if (materials.Count == 0)
            Assert.True(DateTime.Today > new DateTime(2026, 12, 10));
        else
            Assert.All(materials, m => Assert.Contains(m.Asset.BindingState, new[] { "unbound", "verified" }));
    }

    [Fact]
    public async Task The_study_run_anchor_lives_on_the_server_and_a_pause_banks_the_seconds()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var task = day.Tasks.First();

        var started = await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/run",
            new StudyTaskRunRequestDto { Running = true });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var running = (await started.Content.ReadFromJsonAsync<StudyDayDto>())!
            .Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.NotNull(running.RunStartedAt);
        var anchor = running.RunStartedAt;

        // A second start (double tap, retry, second device) must keep the first anchor: no time
        // lost, none counted twice.
        var startedAgain = await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/run",
            new StudyTaskRunRequestDto { Running = true });
        var again = (await startedAgain.Content.ReadFromJsonAsync<StudyDayDto>())!
            .Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.Equal(anchor, again.RunStartedAt);

        // Backdate the anchor (as if the tab had been in the background for two minutes) - the
        // pause has to bank the REAL wall-clock time, not a client tick count.
        await factory.WithDbAsync(async db =>
        {
            var row = await db.PlanLaunchTasks.SingleAsync(t => t.TaskKey == task.TaskKey);
            row.RunStartedAt = DateTime.Now.AddSeconds(-125);
            await db.SaveChangesAsync();
        });

        var paused = await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/run",
            new StudyTaskRunRequestDto { Running = false });
        Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        var banked = (await paused.Content.ReadFromJsonAsync<StudyDayDto>())!
            .Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.Null(banked.RunStartedAt);
        Assert.InRange(banked.AccumulatedSeconds, 120, 130);

        // A repeated pause is a no-op - it must not bank anything twice.
        var pausedAgain = await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/run",
            new StudyTaskRunRequestDto { Running = false });
        var bankedAgain = (await pausedAgain.Content.ReadFromJsonAsync<StudyDayDto>())!
            .Tasks.Single(t => t.SessionId == task.SessionId);
        Assert.Equal(banked.AccumulatedSeconds, bankedAgain.AccumulatedSeconds);

        // Starting another task banks the previous one instead of running two anchors at once.
        var second = day.Tasks.First(t => t.SessionId != task.SessionId);
        await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/run",
            new StudyTaskRunRequestDto { Running = true });
        var switched = await client.PostAsJsonAsync($"/api/studyplan/tasks/{second.SessionId}/run",
            new StudyTaskRunRequestDto { Running = true });
        var switchedDay = (await switched.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.NotNull(switchedDay.Tasks.Single(t => t.SessionId == second.SessionId).RunStartedAt);
        Assert.Null(switchedDay.Tasks.Single(t => t.SessionId == task.SessionId).RunStartedAt);
    }

    [Fact]
    public async Task Recorded_minutes_count_a_partly_done_task_and_the_timer_is_only_the_default()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        var task = day.Tasks.First();
        Assert.Equal(0, day.RecordedMinutes);
        Assert.Equal(0, day.CompletedMinutes);

        // 20 real minutes without marking the task done: "today's effective study" must show them.
        var recorded = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto { ActualMinutes = 20 });
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        var afterRecord = (await recorded.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.Equal(20, afterRecord.RecordedMinutes);
        Assert.Equal(0, afterRecord.CompletedMinutes);
        Assert.False(afterRecord.Tasks.Single(t => t.SessionId == task.SessionId).IsCompleted);

        // A banked timer becomes the pre-filled default minutes, but a value the user typed wins.
        await factory.WithDbAsync(async db =>
        {
            var row = await db.PlanLaunchTasks.SingleAsync(t => t.TaskKey == task.TaskKey);
            row.AccumulatedSeconds = 7 * 60;
            row.ActualMinutes = null;
            await db.SaveChangesAsync();
        });
        var fromTimer = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto { Completed = false });
        var fromTimerDay = (await fromTimer.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.Equal(7, fromTimerDay.Tasks.Single(t => t.SessionId == task.SessionId).ActualMinutes);

        var typed = await client.PutAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/record",
            new StudyTaskRecordRequestDto { ActualMinutes = 15 });
        var typedDay = (await typed.Content.ReadFromJsonAsync<StudyDayDto>())!;
        Assert.Equal(15, typedDay.Tasks.Single(t => t.SessionId == task.SessionId).ActualMinutes);
        Assert.Equal(15, typedDay.RecordedMinutes);
    }

    [Fact]
    public async Task Two_devices_starting_different_tasks_at_the_same_time_leave_exactly_one_anchor()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await ImportPlanAsync(client);
        await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });

        var day = (await client.GetFromJsonAsync<StudyDayDto>("/api/studyplan/day?date=2026-12-04"))!;
        Assert.True(day.Tasks.Count >= 3);

        for (var round = 0; round < 8; round++)
        {
            foreach (var task in day.Tasks)
                await client.PostAsJsonAsync($"/api/studyplan/tasks/{task.SessionId}/run",
                    new StudyTaskRunRequestDto { Running = false });

            var first = day.Tasks[round % 3];
            var second = day.Tasks[(round + 1) % 3];
            var responses = await Task.WhenAll(
                client.PostAsJsonAsync($"/api/studyplan/tasks/{first.SessionId}/run",
                    new StudyTaskRunRequestDto { Running = true }),
                client.PostAsJsonAsync($"/api/studyplan/tasks/{second.SessionId}/run",
                    new StudyTaskRunRequestDto { Running = true }));
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

            // Two anchors would let the same wall-clock minutes be banked into two tasks.
            var anchors = await factory.WithDbAsync(async db =>
                await db.PlanLaunchTasks.CountAsync(t => t.RunStartedAt != null));
            Assert.Equal(1, anchors);
        }
    }
}
