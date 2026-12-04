// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// Deterministic gaps of the AI-driven schedule: all seven days plannable (no fixed weekend
/// rest since 2026-12-04), study window, past dates, real calendar conflicts, daily capacity,
/// carry-over context, confirmed transactional apply, rollback that preserves real study records,
/// and concurrent confirmations.
/// </summary>
public class AiScheduleTests
{
    private const string DisplayName = "AI schedule user";

    private static async Task<(HttpClient Client, int UserId, int ProfileId, int MathId, int EnglishId, int ChemistryId)>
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
            overview.Subjects.Single(s => s.Name == "数学").CourseId,
            overview.Subjects.Single(s => s.Name == "英语").CourseId,
            overview.Subjects.Single(s => s.Name == "化学").CourseId);
    }

    private static async Task ConfigureProviderAsync(HttpClient client, FakeOpenAiProvider provider)
    {
        var response = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = provider.BaseUrl,
            Model = "mock",
            ApiKey = "sk-test-mock-key",
            TimeoutSeconds = 15,
            Enabled = true,
            ConsentGiven = true,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Tomorrow. Sunday is a normal, plannable day since 2026-12-04.</summary>
    private static DateTime NextStudyDate()
    {
        var day = DateTime.Today.AddDays(1);
        while (day.DayOfWeek == DayOfWeek.Sunday) day = day.AddDays(1);
        return day.Date;
    }

    private static string ScheduleReply(params (string Course, string Topic, int Hour, int Minutes)[] items)
    {
        var date = NextStudyDate().ToString("yyyy-MM-dd");
        var sessions = items.Select(i => new
        {
            course = i.Course,
            topic = i.Topic,
            date,
            start = $"{i.Hour:00}:00",
            minutes = i.Minutes,
            taskType = "independent_practice",
            acceptance = "独立完成并订正",
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            reply = "明天这样安排。",
            summary = "明日安排",
            sessions,
            mastery = Array.Empty<object>(),
            warnings = Array.Empty<string>(),
        });
    }

    [Fact]
    public async Task Sunday_is_a_normal_plannable_day()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, mathId, _, _) = await SetupPlanAsync(factory);

        var daysToSunday = ((int)DayOfWeek.Sunday - (int)DateTime.Today.DayOfWeek + 7) % 7;
        if (daysToSunday == 0) daysToSunday = 7;
        var sunday = DateTime.Today.AddDays(daysToSunday).Date;
        var items = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, Topic = "集合", Start = sunday.AddHours(15), Minutes = 45 },
        };

        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        await validator.ValidateAsync(userId, profileId, items);

        Assert.True(items[0].Valid, string.Join("; ", items[0].Errors));
        Assert.DoesNotContain(items[0].Errors, e => e.Contains("周日"));

        // Only an explicit per-day "rest" mode blocks a day, never a weekday.
        await factory.WithDbAsync(async db =>
        {
            db.PlanDayStates.Add(new PlanDayStateEntity
            {
                AuthUserId = userId,
                Date = sunday,
                Mode = "rest",
                UpdatedAt = DateTime.Now,
            });
            await db.SaveChangesAsync();
        });
        var restItems = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, Topic = "集合", Start = sunday.AddHours(15), Minutes = 45 },
        };
        await validator.ValidateAsync(userId, profileId, restItems);
        Assert.False(restItems[0].Valid);
        Assert.Contains(restItems[0].Errors, e => e.Contains("已设为休息"));
    }

    [Fact]
    public async Task Time_outside_the_study_window_is_refused()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, mathId, _, _) = await SetupPlanAsync(factory);

        var items = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, Topic = "集合", Start = NextStudyDate().AddHours(22), Minutes = 45 },
        };
        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        await validator.ValidateAsync(userId, profileId, items);

        Assert.False(items[0].Valid);
        Assert.Contains(items[0].Errors, e => e.Contains("学习窗口"));
    }

    [Fact]
    public async Task Past_dates_are_refused()
    {
        using var factory = new CustomWebApplicationFactory();
        var (_, userId, profileId, mathId, _, _) = await SetupPlanAsync(factory);

        var items = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, Topic = "集合", Start = DateTime.Today.AddDays(-1).AddHours(10), Minutes = 45 },
        };
        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        await validator.ValidateAsync(userId, profileId, items);

        Assert.False(items[0].Valid);
        Assert.Contains(items[0].Errors, e => e.Contains("过去"));
    }

    [Fact]
    public async Task A_real_calendar_conflict_is_refused()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, profileId, mathId, englishId, _) = await SetupPlanAsync(factory);

        var start = NextStudyDate().AddHours(10);
        var existing = await client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = englishId,
            CourseName = "英语",
            StartTime = start,
            EndTime = start.AddHours(1),
            Topic = "已有任务",
        });
        Assert.Equal(HttpStatusCode.OK, existing.StatusCode);

        var items = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, Topic = "集合", Start = start.AddMinutes(30), Minutes = 45 },
        };
        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        await validator.ValidateAsync(userId, profileId, items);

        Assert.False(items[0].Valid);
        Assert.Contains(items[0].Errors, e => e.Contains("时间冲突"));
    }

    [Fact]
    public async Task Daily_capacity_is_refused()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, profileId, mathId, englishId, _) = await SetupPlanAsync(factory);

        var day = NextStudyDate();
        var existing = await client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = englishId,
            CourseName = "英语",
            StartTime = day.AddHours(8),
            EndTime = day.AddHours(15).AddMinutes(30),
            Topic = "长时段",
        });
        Assert.Equal(HttpStatusCode.OK, existing.StatusCode);

        var items = new List<ScheduleProposalItemDto>
        {
            new() { CourseId = mathId, Topic = "集合", Start = day.AddHours(16), Minutes = 60 },
        };
        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<AiScheduleValidator>();
        await validator.ValidateAsync(userId, profileId, items);

        Assert.False(items[0].Valid);
        Assert.Contains(items[0].Errors, e => e.Contains("上限"));
    }

    [Fact]
    public async Task Apply_writes_transactionally_and_rollback_keeps_completed_and_timed_records()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider(ScheduleReply(
            ("数学", "集合", 10, 45),
            ("英语", "词汇", 11, 20),
            ("化学", "物质的量", 14, 45)));
        await ConfigureProviderAsync(client, provider);

        var coachResponse = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto
        {
            Message = "明天怎么安排",
            RequestSchedule = true,
        });
        Assert.Equal(HttpStatusCode.OK, coachResponse.StatusCode);
        var coach = (await coachResponse.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        Assert.NotNull(coach.Proposal);
        Assert.Equal(3, coach.Proposal!.Items.Count);
        Assert.All(coach.Proposal.Items, i => Assert.True(i.Valid, string.Join("; ", i.Errors)));
        var changeSetId = coach.Proposal.ChangeSetId;

        var applyResponse = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = changeSetId });
        Assert.Equal(HttpStatusCode.OK, applyResponse.StatusCode);
        var applied = (await applyResponse.Content.ReadFromJsonAsync<ScheduleApplyResultDto>())!;
        Assert.Equal(3, applied.AppliedCount);

        var ids = applied.SessionIds.OrderBy(id => id).ToList();
        await factory.WithDbAsync(async db =>
        {
            // One task was really studied, one has a timer record: rollback must keep both.
            await db.Sessions.Where(s => s.Id == ids[0])
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsCompleted, true));
            db.TimerState.Add(new TimerStateEntity { AuthUserId = userId, SessionId = ids[1] });
            await db.SaveChangesAsync();
        });

        var rollback = await client.PostAsync($"/api/ai/schedule/{changeSetId}/rollback", null);
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        var rolledBack = (await rollback.Content.ReadFromJsonAsync<ScheduleRollbackResultDto>())!;
        Assert.Equal(1, rolledBack.RemovedCount);
        Assert.Equal(2, rolledBack.KeptReasons.Count);

        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(2, await db.Sessions.CountAsync());
            var changeSet = await db.AiChangeSets.AsNoTracking().SingleAsync(c => c.Id == changeSetId);
            Assert.Equal("rolled_back", changeSet.Status);
        });

        // Applying a handled change set again is refused and writes nothing.
        var again = await client.PostAsJsonAsync("/api/ai/schedule/apply",
            new ApplyScheduleRequestDto { ChangeSetId = changeSetId });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        await factory.WithDbAsync(async db => Assert.Equal(2, await db.Sessions.CountAsync()));
    }

    [Fact]
    public async Task Concurrent_confirmations_write_the_proposal_once()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, _, _, _, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider(ScheduleReply(("数学", "集合", 10, 45)));
        await ConfigureProviderAsync(client, provider);

        var coachResponse = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto
        {
            Message = "排一节课",
            RequestSchedule = true,
        });
        var coach = (await coachResponse.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        Assert.NotNull(coach.Proposal);
        var changeSetId = coach.Proposal!.ChangeSetId;

        var first = client.PostAsJsonAsync("/api/ai/schedule/apply", new ApplyScheduleRequestDto { ChangeSetId = changeSetId });
        var second = client.PostAsJsonAsync("/api/ai/schedule/apply", new ApplyScheduleRequestDto { ChangeSetId = changeSetId });
        var responses = await Task.WhenAll(first, second);

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.BadRequest);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.Sessions.CountAsync());
            var changeSet = await db.AiChangeSets.AsNoTracking().SingleAsync(c => c.Id == changeSetId);
            Assert.Equal("applied", changeSet.Status);
        });
    }

    [Fact]
    public async Task A_failing_session_write_rolls_back_the_whole_apply()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, _, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider(ScheduleReply(
            ("数学", "集合", 10, 45),
            ("英语", "词汇", 11, 20)));
        await ConfigureProviderAsync(client, provider);

        var coachResponse = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto
        {
            Message = "排两节课",
            RequestSchedule = true,
        });
        var coach = (await coachResponse.Content.ReadFromJsonAsync<AiCoachResponseDto>())!;
        Assert.NotNull(coach.Proposal);
        var changeSetId = coach.Proposal!.ChangeSetId;

        // Second session write fails: the first one must disappear with the transaction, and the
        // proposal must still be a draft (not half-applied, not lost).
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        var coachWithFailingWrites = new AiCoachService(
            db,
            scope.ServiceProvider.GetRequiredService<SecretBox>(),
            scope.ServiceProvider.GetRequiredService<AiProviderClient>(),
            scope.ServiceProvider.GetRequiredService<AiScheduleValidator>(),
            new FailingSessionService(scope.ServiceProvider.GetRequiredService<ISessionService>(), failOnCall: 2),
            scope.ServiceProvider.GetRequiredService<IStudyResourceService>(),
            scope.ServiceProvider.GetRequiredService<ILogger<AiCoachService>>());

        var result = await coachWithFailingWrites.ApplyAsync(userId, changeSetId);

        Assert.Equal(ServiceOutcome.Invalid, result.Outcome);
        await factory.WithDbAsync(async db2 =>
        {
            Assert.Equal(0, await db2.Sessions.CountAsync());
            var changeSet = await db2.AiChangeSets.AsNoTracking().SingleAsync(c => c.Id == changeSetId);
            Assert.Equal("draft", changeSet.Status);
        });
    }

    [Fact]
    public async Task The_coach_context_carries_overdue_unfinished_tasks()
    {
        using var factory = new CustomWebApplicationFactory();
        var (client, userId, _, mathId, _, _) = await SetupPlanAsync(factory);
        using var provider = new FakeOpenAiProvider("今天先把昨天没做完的数学补上。");
        await ConfigureProviderAsync(client, provider);

        var yesterday = DateTime.Today.AddDays(-1).AddHours(9);
        await factory.WithDbAsync(async db =>
        {
            db.Sessions.Add(new StudySessionEntity
            {
                AuthUserId = userId,
                CourseId = mathId,
                CourseName = "数学",
                CourseColor = "#6C5CE7",
                StartTime = yesterday,
                EndTime = yesterday.AddHours(1),
                Topic = "函数补练",
                IsCompleted = false,
                TimerModeId = 1,
            });
            await db.SaveChangesAsync();
        });

        var response = await client.PostAsJsonAsync("/api/ai/coach", new AiCoachRequestDto
        {
            Message = "今天学什么",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = Assert.Single(provider.Requests);
        using var requestJson = JsonDocument.Parse(body);
        var prompt = requestJson.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("overdueOpenSessions", prompt, StringComparison.Ordinal);
        Assert.Contains("函数补练", prompt, StringComparison.Ordinal);
        // The decrypted key is used for the Authorization header only - never in the prompt.
        Assert.DoesNotContain("sk-test-mock-key", body, StringComparison.Ordinal);
    }
}

/// <summary>Delegating ISessionService whose CreateAsync fails on a chosen call.</summary>
internal sealed class FailingSessionService(ISessionService inner, int failOnCall) : ISessionService
{
    private int _calls;

    public Task<string> AllCacheKeyAsync() => inner.AllCacheKeyAsync();
    public Task<List<StudySessionDto>> LoadAllAsync() => inner.LoadAllAsync();
    public Task<string> HistoryCacheKeyAsync(int days, bool onlyCompleted) => inner.HistoryCacheKeyAsync(days, onlyCompleted);
    public Task<List<StudySessionDto>> LoadHistoryAsync(int days, bool onlyCompleted) => inner.LoadHistoryAsync(days, onlyCompleted);
    public Task<string> BuildIcsAsync() => inner.BuildIcsAsync();

    public async Task<ServiceResult<StudySessionDto>> CreateAsync(StudySessionDto dto)
    {
        var call = Interlocked.Increment(ref _calls);
        if (call == failOnCall)
            return ServiceResult<StudySessionDto>.Invalid("simulated session write failure");
        return await inner.CreateAsync(dto);
    }

    public Task<ServiceResult<StudySessionDto>> UpdateAsync(int id, StudySessionDto dto) => inner.UpdateAsync(id, dto);
    public Task<ServiceResult> DeleteAsync(int id) => inner.DeleteAsync(id);
    public Task DeleteSeriesAsync(string groupId, DateTime? fromDate) => inner.DeleteSeriesAsync(groupId, fromDate);
}
