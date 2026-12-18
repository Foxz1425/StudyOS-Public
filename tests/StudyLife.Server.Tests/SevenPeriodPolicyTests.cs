// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>2026-12-18 fixed school-day policy: 7 × 50 minutes, 350/day, 2450/week, real breaks.</summary>
public class SevenPeriodPolicyTests
{
    private static async Task<(HttpClient Client, int UserId)> SetupPlanAsync(CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var preview = await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>();
        Assert.NotNull(preview);
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview!.SeedHash });
        Assert.True(applied.StatusCode == HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        var userId = await factory.WithDbAsync(async db => await db.AuthUsers.AsNoTracking()
            .OrderBy(u => u.Id).Select(u => u.Id).FirstAsync());
        return (client, userId);
    }

    private static async Task EnableDirectAsync(CustomWebApplicationFactory factory, int userId)
    {
        var now = DateTime.Now;
        await factory.WithDbAsync(async db =>
        {
            if (await db.PlanAutoScheduleStates.AnyAsync(s => s.AuthUserId == userId)) return;
            db.PlanAutoScheduleStates.Add(new PlanAutoScheduleStateEntity
            {
                AuthUserId = userId, Enabled = true, FirstEnabledAt = now, EnabledAt = now,
                DraftTakeoverAt = now, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        });
    }

    private static async Task<AutoScheduleRunResult> RunAsync(
        CustomWebApplicationFactory factory, int userId, DateTime now)
    {
        using var scope = factory.Services.CreateScope();
        using var ambient = CurrentUserAccessor.BeginBackgroundScope(userId);
        var scheduler = scope.ServiceProvider.GetRequiredService<IPlanAutoScheduleService>();
        return await scheduler.RunAsync(userId, now);
    }

    private static Task<List<StudySessionEntity>> SessionsAsync(
        CustomWebApplicationFactory factory, int userId, DateTime from, DateTime toExclusive) =>
        factory.WithDbAsync(async db => await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.StartTime >= from && s.StartTime < toExclusive)
            .OrderBy(s => s.StartTime).ThenBy(s => s.Id).ToListAsync());

    [Fact]
    public void Policy_has_exactly_seven_fifty_minute_periods_and_real_breaks()
    {
        var policy = EffectivePlanPolicy.Current;
        Assert.Equal(7, policy.Periods.Count);
        Assert.All(policy.Periods, p => Assert.Equal(50, (p.EndsAt - p.StartsAt).TotalMinutes));
        Assert.Equal(350, policy.NormalDayMinutes);
        Assert.Equal(2450, policy.WeeklyMinutes);
        Assert.Equal(new TimeOnly(10, 0), policy.StartAnchor);
        Assert.Equal(new TimeOnly(18, 0), policy.LatestEnd);
        Assert.Equal(130, policy.Breaks.Sum(b => b.Minutes));
        Assert.Equal(3, policy.Breaks.Count(b => b.Kind == "short" && b.Minutes == 10));
        Assert.Equal(2, policy.Breaks.Count(b => b.Kind == "long" && b.Minutes == 20));
        var lunch = Assert.Single(policy.Breaks, b => b.Kind == "lunch");
        Assert.Equal(60, lunch.Minutes);
        Assert.Equal(new TimeOnly(13, 0), lunch.StartsAt);
        Assert.Equal(new TimeOnly(14, 0), lunch.EndsAt);
        Assert.Equal(150, policy.ModeMinutes("reduced"));
        Assert.Equal(50, policy.ModeMinutes("minimum"));
        Assert.Equal(0, policy.ModeMinutes("rest"));
        var rules = string.Join("\n", policy.PolicyRules());
        Assert.Contains("每节 50 分钟", rules);
        Assert.Contains("18:00", rules);
        Assert.DoesNotContain("390", rules);
        Assert.DoesNotContain("2730", rules);
        Assert.DoesNotContain("22:30", rules);
    }

    [Fact]
    public async Task Rolling_14_days_fill_exactly_seven_periods_each_fixed_slot_and_are_idempotent()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId) = await SetupPlanAsync(factory);
        await EnableDirectAsync(factory, userId);
        var monday = new DateTime(2026, 12, 21, 6, 0, 0);
        var run = await RunAsync(factory, userId, monday);
        Assert.True(run.Status == "filled", run.Message);
        var from = new DateTime(2026, 12, 21);
        var to = from.AddDays(14);
        var sessions = await SessionsAsync(factory, userId, from, to);
        Assert.Equal(14 * 7, sessions.Count);
        var policy = EffectivePlanPolicy.Current;
        for (var date = from; date < to; date = date.AddDays(1))
        {
            var day = sessions.Where(s => s.StartTime.Date == date).OrderBy(s => s.StartTime).ToList();
            Assert.Equal(7, day.Count);
            Assert.Equal(350, day.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
            Assert.All(day, s => Assert.Equal(50, (int)(s.EndTime - s.StartTime).TotalMinutes));
            Assert.Equal(6, day.Select(s => s.CourseName).Distinct().Count());
            for (var i = 0; i < policy.Periods.Count; i++)
            {
                Assert.Equal(date + policy.Periods[i].StartsAt.ToTimeSpan(), day[i].StartTime);
                Assert.Equal(date + policy.Periods[i].EndsAt.ToTimeSpan(), day[i].EndTime);
            }
            for (var i = 2; i < day.Count; i++)
                Assert.False(day[i - 2].CourseName == day[i - 1].CourseName && day[i - 1].CourseName == day[i].CourseName,
                    $"{date:yyyy-MM-dd} has three consecutive {day[i].CourseName}");
            var firstGap = day[1].StartTime - day[0].EndTime;
            var secondGap = day[2].StartTime - day[1].EndTime;
            var lunchGap = day[3].StartTime - day[2].EndTime;
            Assert.Equal(TimeSpan.FromMinutes(10), firstGap);
            Assert.Equal(TimeSpan.FromMinutes(20), secondGap);
            Assert.Equal(TimeSpan.FromMinutes(60), lunchGap);
            Assert.Equal(date.AddHours(18), day[^1].EndTime);
        }
        // Both natural weeks fully inside the 14-day horizon are exactly 2450 minutes.
        foreach (var weekStart in new[] { from, from.AddDays(7) })
        {
            var week = sessions.Where(s => s.StartTime >= weekStart && s.StartTime < weekStart.AddDays(7)).ToList();
            Assert.Equal(2450, week.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
            foreach (var group in week.GroupBy(s => s.CourseName))
                Assert.InRange(group.Count(), 7, 12);
            var extra = week.GroupBy(s => s.CourseName).ToDictionary(g => g.Key, g => g.Count() - 7);
            Assert.Equal(0, extra.GetValueOrDefault("英语") + extra.GetValueOrDefault("生物") + extra.GetValueOrDefault("语文"));
            Assert.Equal(7, extra.Values.Sum());
        }
        // Subject order is not the same fixed list every day.
        var orders = sessions.GroupBy(s => s.StartTime.Date)
            .Select(g => string.Join(",", g.OrderBy(s => s.StartTime).Select(s => s.CourseName))).Distinct().Count();
        Assert.True(orders >= 3, $"expected dynamic orders, got {orders}");

        var second = await RunAsync(factory, userId, monday.AddHours(1));
        Assert.Equal("up_to_date", second.Status);
        Assert.False(second.Changed);
        var again = await SessionsAsync(factory, userId, from, to);
        Assert.Equal(sessions.Count, again.Count);
        Assert.Equal(2450, again.Where(s => s.StartTime >= from && s.StartTime < from.AddDays(7))
            .Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes));
    }

    [Fact]
    public async Task Legacy_390_capacity_cannot_be_written_or_exposed_and_protected_task_blocks_its_slot_only()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId) = await SetupPlanAsync(factory);
        var put = await client.PutAsJsonAsync("/api/settings/plan-capacity", new
        {
            startTime = "10:00", endTime = "18:00", normalDayMinutes = 390, weeklyMinutes = 2730,
        });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        using (var json = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/settings")))
        {
            Assert.Equal("10:00", json.RootElement.GetProperty("planStartTime").GetString());
            Assert.Equal("18:00", json.RootElement.GetProperty("planEndTime").GetString());
            Assert.Equal(350, json.RootElement.GetProperty("planNormalDayMinutes").GetInt32());
            Assert.Equal(2450, json.RootElement.GetProperty("planWeeklyMinutes").GetInt32());
        }

        await EnableDirectAsync(factory, userId);
        var date = new DateTime(2026, 12, 22);
        await factory.WithDbAsync(async db =>
        {
            db.Sessions.Add(new StudySessionEntity
            {
                AuthUserId = userId, CourseId = 1, CourseName = "数学", CourseColor = "#333",
                StartTime = date.AddHours(15).AddMinutes(5), EndTime = date.AddHours(15).AddMinutes(15),
                Topic = "受保护的手工任务", IsCompleted = false,
            });
            await db.SaveChangesAsync();
        });
        var run = await RunAsync(factory, userId, new DateTime(2026, 12, 21, 6, 0, 0));
        Assert.True(run.Status == "filled", run.Message);
        var day = await SessionsAsync(factory, userId, date, date.AddDays(1));
        var manual = day.Single(s => s.Topic == "受保护的手工任务");
        Assert.Equal(date.AddHours(15).AddMinutes(5), manual.StartTime);
        Assert.Equal(date.AddHours(15).AddMinutes(15), manual.EndTime);
        // Slot 5 (15:00–15:50) overlaps the protected task and must stay completely empty;
        // other six slots still fit without touching the protected task, break or lunch.
        Assert.DoesNotContain(day, s => s.StartTime == date.AddHours(15) && s.EndTime == date.AddHours(15).AddMinutes(50));
        Assert.Equal(6, day.Count(s => s.Id != manual.Id));
        foreach (var s in day.Where(s => s.Id != manual.Id))
            Assert.False(s.StartTime < manual.EndTime && s.EndTime > manual.StartTime);
    }
}
