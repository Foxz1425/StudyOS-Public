// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>2026-12-18: legacy personal capacity write paths are closed and every exposed
/// scheduling surface reports the fixed 7 × 50 / 350 / 2450 policy.</summary>
public class PersonalPlanCapacityV533Tests
{
    private const string DisplayName = "V533 fixed policy user";

    private static async Task<(HttpClient Client, StudyPlanOverviewDto Overview)> SetupPlanAsync(
        CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, DisplayName, new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        return (client, overview);
    }

    [Fact]
    public async Task Legacy_personal_capacity_cannot_override_the_fixed_policy()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, overview) = await SetupPlanAsync(factory);
        var rejected = await client.PutAsJsonAsync("/api/settings/plan-capacity", new
        {
            startTime = "08:00", normalDayMinutes = 540, weeklyMinutes = 3780,
        });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using (var settings = JsonDocument.Parse(await client.GetStringAsync("/api/settings")))
        {
            Assert.Equal("10:00", settings.RootElement.GetProperty("planStartTime").GetString());
            Assert.Equal("18:00", settings.RootElement.GetProperty("planEndTime").GetString());
            Assert.Equal(350, settings.RootElement.GetProperty("planNormalDayMinutes").GetInt32());
            Assert.Equal(2450, settings.RootElement.GetProperty("planWeeklyMinutes").GetInt32());
        }
        Assert.Equal(2450, overview.StandardWeeklyMinutes);
        Assert.Equal(350, overview.Timetables[0].StandardMinutes);
        Assert.Equal(7, overview.Timetables[0].Slots.Count(s => s.CountsTowardStandardLoad));
        Assert.Contains(overview.Timetables[0].Slots, s => s.Label == "大课间" && s.Minutes == 20);
        Assert.Contains(overview.Timetables[0].Slots, s => s.Label == "午休时间" && s.Minutes == 60);
        Assert.Contains(overview.Rules, r => r.Contains("350") && r.Contains("2450"));
        Assert.DoesNotContain(overview.Rules, r => r.Contains("540") || r.Contains("3780") || r.Contains("22:30"));
        using var day = JsonDocument.Parse(await client.GetStringAsync("/api/studyplan/day?date=2026-12-21"));
        Assert.Equal(350, day.RootElement.GetProperty("normalDayMinutes").GetInt32());
        Assert.Equal(150, day.RootElement.GetProperty("reducedDayMinutes").GetInt32());
        Assert.Equal(50, day.RootElement.GetProperty("minimumDayMinutes").GetInt32());
    }

    [Fact]
    public async Task Generic_settings_put_still_cannot_restore_a_legacy_capacity_override()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _) = await SetupPlanAsync(factory);
        var dto = (await client.GetFromJsonAsync<UserSettingsDto>("/api/settings"))!;
        dto.Theme = dto.Theme == "dark" ? "light" : "dark";
        dto.PlanNormalDayMinutes = 390;
        var put = await client.PutAsJsonAsync("/api/settings", dto);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var settingsJson = JsonDocument.Parse(await client.GetStringAsync("/api/settings"));
        Assert.Equal(350, settingsJson.RootElement.GetProperty("planNormalDayMinutes").GetInt32());
        Assert.Equal(2450, settingsJson.RootElement.GetProperty("planWeeklyMinutes").GetInt32());
    }

    [Theory]
    [InlineData("23:00", 540, 3780)]
    [InlineData("10:00", 390, 2730)]
    [InlineData("10:00", 350, 2450)]
    public async Task Any_capacity_write_is_rejected_without_changing_the_fixed_policy(
        string startTime, int normalDayMinutes, int weeklyMinutes)
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _) = await SetupPlanAsync(factory);
        var response = await client.PutAsJsonAsync("/api/settings/plan-capacity", new
        {
            startTime, normalDayMinutes, weeklyMinutes,
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var settings = JsonDocument.Parse(await client.GetStringAsync("/api/settings"));
        Assert.Equal(350, settings.RootElement.GetProperty("planNormalDayMinutes").GetInt32());
        Assert.Equal(2450, settings.RootElement.GetProperty("planWeeklyMinutes").GetInt32());
    }
}
