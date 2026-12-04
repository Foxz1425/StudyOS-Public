// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>Own factory so "nothing was written" can be asserted against a pristine database.</summary>
public class StudyPlanImportIsolationTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public StudyPlanImportIsolationTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task A_stale_seed_hash_is_rejected_without_writing_anything()
    {
        var client = _factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(_factory, client, "Plan user", new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);

        var response = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = "not-the-current-hash" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<PlanImportResultDto>())!;
        Assert.Equal("stale", result.Status);
        await _factory.WithDbAsync(async db =>
        {
            Assert.Equal(0, await db.PlanProfiles.CountAsync());
            Assert.Equal(0, await db.CustomCourses.CountAsync());
            Assert.Equal(0, await db.PlanImports.CountAsync());
        });
    }
}

/// <summary>AI provider settings and the guard rails around them: no key/consent/disabled means
/// no call, and a failing provider leaves no change set behind. Each test gets its own factory
/// (and therefore its own fresh database/user) - these tests assert "nothing was saved", which
/// shared state would make meaningless.</summary>
public class AiCoachEndpointTests
{
    private static async Task<HttpClient> NewUserClientAsync(CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, "AI user", new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);
        return client;
    }

    [Fact]
    public async Task Defaults_are_disabled_and_have_no_key()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);

        var settings = (await client.GetFromJsonAsync<AiSettingsDto>("/api/ai/settings"))!;

        Assert.False(settings.Enabled);
        Assert.False(settings.HasApiKey);
        Assert.Equal(90, settings.TimeoutSeconds);
        Assert.Null(settings.ConsentGivenAt);
        Assert.NotEmpty(settings.DataScopes);
    }

    [Fact]
    public async Task Enabling_without_a_key_or_consent_is_refused()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);

        var noKey = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "https://api.example.com/v1",
            Model = "m",
            TimeoutSeconds = 30,
            Enabled = true,
            ConsentGiven = true,
        });
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);

        var noConsent = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "https://api.example.com/v1",
            Model = "m",
            ApiKey = "sk-test-1234",
            TimeoutSeconds = 30,
            Enabled = true,
            ConsentGiven = false,
        });
        Assert.Equal(HttpStatusCode.BadRequest, noConsent.StatusCode);
    }

    [Fact]
    public async Task A_saved_key_is_only_exposed_as_a_hint()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);

        var response = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "https://api.example.com/v1",
            Model = "m",
            ApiKey = "sk-test-abcd",
            TimeoutSeconds = 30,
            Enabled = false,
            ConsentGiven = true,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var settings = (await response.Content.ReadFromJsonAsync<AiSettingsDto>())!;
        Assert.True(settings.HasApiKey);
        Assert.Equal("…abcd", settings.ApiKeyHint);
        Assert.NotNull(settings.ConsentGivenAt);
        Assert.False(settings.Enabled);
        Assert.DoesNotContain("sk-test-abcd", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_coach_is_refused_without_key_consent_or_enablement()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);

        var missingKey = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto { Message = "明天学什么" });
        Assert.Equal(HttpStatusCode.Forbidden, missingKey.StatusCode);
        Assert.Equal("ai-key-missing", await ProblemTypeAsync(missingKey));

        await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "https://api.example.com/v1",
            Model = "m",
            ApiKey = "sk-test-1234",
            TimeoutSeconds = 30,
            Enabled = false,
            ConsentGiven = false,
        });
        var missingConsent = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto { Message = "明天学什么" });
        Assert.Equal("ai-consent-required", await ProblemTypeAsync(missingConsent));

        await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "https://api.example.com/v1",
            Model = "m",
            TimeoutSeconds = 30,
            Enabled = false,
            ConsentGiven = true,
        });
        var disabled = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto { Message = "明天学什么" });
        Assert.Equal("ai-disabled", await ProblemTypeAsync(disabled));
    }

    [Fact]
    public async Task A_failing_provider_writes_no_change_set_and_no_sessions()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);
        await EnsurePlanImportedAsync(client);
        var save = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "http://127.0.0.1:1/v1",
            Model = "m",
            ApiKey = "sk-test-1234",
            TimeoutSeconds = 5,
            Enabled = true,
            ConsentGiven = true,
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);

        var response = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto
        {
            Message = "今天数学做题不好，帮我排明天。",
            RequestSchedule = true,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(0, await db.AiChangeSets.CountAsync());
            Assert.Equal(0, await db.Sessions.CountAsync());
        });
    }

    private static async Task<string?> ProblemTypeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("type", out var type) ? type.GetString() : null;
    }

    private static async Task EnsurePlanImportedAsync(HttpClient client)
    {
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
    }
}
