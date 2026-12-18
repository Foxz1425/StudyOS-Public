// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Gaokao;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>V5.3.4's 10:00–18:00 / 390 / 2730 window was superseded on 2026-12-18 by the fixed
/// seven-period day (10:00–18:00 / 350 / 2450). These tests pin the boundary replacement and the
/// strict whole-period validation used by automatic and AI scheduling.</summary>
public class PersonalPolicyWindowV534Tests
{
    private const string DisplayName = "V534 fixed window user";

    private static async Task<(HttpClient Client, int UserId, int ProfileId, Dictionary<string, int> CourseIds)>
        SetupPlanAsync(CustomWebApplicationFactory factory)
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
        var userId = await factory.WithDbAsync(async db =>
            (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.DisplayName == DisplayName)).Id);
        return (client, userId, overview.PlanProfileId,
            overview.Subjects.ToDictionary(s => s.Name, s => s.CourseId, StringComparer.Ordinal));
    }

    private static DateTime NextMonday()
    {
        var today = DateTime.Today;
        var diff = ((int)today.DayOfWeek + 6) % 7;
        return today.Date.AddDays(-diff + 7);
    }

    private static List<ScheduleProposalItemDto> FixedDay(
        Dictionary<string, int> courseIds, DateTime date, bool strict = true)
    {
        var policy = EffectivePlanPolicy.Current;
        var subjects = new[]
        {
            ("数学", "math", "数学回补"), ("英语", "english", "英语阅读"), ("数学", "math", "数学错题复测"),
            ("物理", "physics", "物理电场"), ("化学", "chem", "化学反应速率"), ("生物", "bio", "生物必修"),
            ("语文", "chinese", "语文默写"),
        };
        return policy.Periods.Select((p, i) => new ScheduleProposalItemDto
        {
            TempId = $"ai-{i + 1}", CourseId = courseIds[subjects[i].Item1], CourseName = subjects[i].Item1,
            SubjectId = subjects[i].Item2, Topic = subjects[i].Item3,
            Start = date + p.StartsAt.ToTimeSpan(), End = date + p.EndsAt.ToTimeSpan(),
            Minutes = 50, TaskType = "independent_practice", Instructions = "独立完成并订正。",
            Acceptance = "记录正确数与卡点。", StrictSlotPolicy = strict,
        }).ToList();
    }

    [Fact]
    public async Task Fixed_overview_and_day_budgets_are_350_per_day_and_2450_per_week()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, _) = await SetupPlanAsync(factory);
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        Assert.Equal(2450, overview.StandardWeeklyMinutes);
        Assert.Equal(7, overview.Timetables.Count);
        Assert.All(overview.Timetables, t =>
        {
            Assert.Equal(350, t.StandardMinutes);
            Assert.Equal(7, t.Slots.Count(s => s.CountsTowardStandardLoad));
            Assert.Equal(3, t.Slots.Count(s => s.Label == "课间休息" && s.Minutes == 10));
            Assert.Equal(2, t.Slots.Count(s => s.Label == "大课间" && s.Minutes == 20));
            Assert.Single(t.Slots, s => s.Label == "午休时间" && s.Minutes == 60);
        });
        Assert.Contains(overview.Rules, r => r.Contains("10:00") && r.Contains("18:00"));
        Assert.Contains(overview.Rules, r => r.Contains("350") && r.Contains("2450"));
        Assert.DoesNotContain(overview.Rules, r => r.Contains("390") || r.Contains("2730") || r.Contains("22:30"));
        using var day = JsonDocument.Parse(await client.GetStringAsync($"/api/studyplan/day?date={NextMonday():yyyy-MM-dd}"));
        Assert.Equal(350, day.RootElement.GetProperty("normalDayMinutes").GetInt32());
        Assert.Equal(150, day.RootElement.GetProperty("reducedDayMinutes").GetInt32());
        Assert.Equal(50, day.RootElement.GetProperty("minimumDayMinutes").GetInt32());
    }

    [Fact]
    public async Task Seven_fixed_periods_pass_while_390_fragments_lunch_intrusion_and_evening_are_rejected()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, profileId, courseIds) = await SetupPlanAsync(factory);
        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        var monday = NextMonday();

        var day = FixedDay(courseIds, monday);
        Assert.Equal(350, day.Sum(i => i.Minutes));
        var result = await validator.ValidateAsync(userId, profileId, day);
        Assert.All(day, i => Assert.True(i.Valid, string.Join("; ", i.Errors)));
        var load = Assert.Single(result.DayLoads);
        Assert.Equal(350, load.BudgetMinutes);
        Assert.Equal(350, load.TotalMinutes);
        Assert.False(load.OverBudget);

        var oldFragment = FixedDay(courseIds, monday);
        oldFragment[1].Start = monday.AddHours(10).AddMinutes(55);
        oldFragment[1].End = oldFragment[1].Start.AddMinutes(40);
        oldFragment[1].Minutes = 40;
        await validator.ValidateAsync(userId, profileId, new[] { oldFragment[1] });
        Assert.False(oldFragment[1].Valid);
        Assert.Contains(oldFragment[1].Errors, e => e.Contains("固定七节作息"));

        var lunchIntrusion = FixedDay(courseIds, monday)[0];
        lunchIntrusion.TempId = "lunch";
        lunchIntrusion.Start = monday.AddHours(13);
        lunchIntrusion.End = monday.AddHours(13).AddMinutes(50);
        await validator.ValidateAsync(userId, profileId, new[] { lunchIntrusion });
        Assert.False(lunchIntrusion.Valid);

        var evening = FixedDay(courseIds, monday)[0];
        evening.TempId = "evening";
        evening.Start = monday.AddHours(18);
        evening.End = monday.AddHours(18).AddMinutes(50);
        await validator.ValidateAsync(userId, profileId, new[] { evening });
        Assert.False(evening.Valid);
        Assert.Contains(evening.Errors, e => e.Contains("学习窗口 10:00–18:00"));

        var week = Enumerable.Range(0, 7).SelectMany(offset => FixedDay(courseIds, monday.AddDays(offset))).ToList();
        Assert.Equal(2450, week.Sum(i => i.Minutes));
        var weekResult = await validator.ValidateAsync(userId, profileId, week);
        Assert.All(week, i => Assert.True(i.Valid, string.Join("; ", i.Errors)));
        var weekBudget = Assert.Single(weekResult.WeeklyBudgets);
        Assert.Equal(2450, weekBudget.TargetMinutes);
        Assert.Equal(2450, weekBudget.PlannedMinutes);
        Assert.Equal(0, weekBudget.GapMinutes);
        Assert.Equal(0, weekBudget.OverageMinutes);
    }
}
