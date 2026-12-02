// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// The mid-week nudge decides "behind" with the dashboard's rule (TargetStatus.IsBehind from
/// StudyMetrics.CalcTargetStatus), never with a threshold of its own. These tests pin the decision
/// (pure, no clock or database) and pair it with TargetStatusTests: every case where the nudge is
/// due must also be a case where the dashboard warns, and vice versa from Thursday on.
/// </summary>
public class WeeklyGoalNudgeDecisionTests
{
    // Week Mon 2026-09-07 .. Sun 2026-09-13, goal 20-25 h.
    private static readonly DateTime Monday = new(2026, 9, 7, 12, 0, 0);
    private static readonly DateTime Tuesday = new(2026, 9, 8, 12, 0, 0);
    private static readonly DateTime Thursday = new(2026, 9, 10, 12, 0, 0);
    private static readonly DateTime Friday = new(2026, 9, 11, 12, 0, 0);
    private const int Min = 20, Max = 25;

    private static StudySessionDto Studied(DateTime day, double hours) => new()
    {
        StartTime = day.Date.AddHours(8),
        EndTime = day.Date.AddHours(8 + hours),
        IsCompleted = true,
    };

    private static TargetStatus? Decide(DateTime now, int min, int max, params StudySessionDto[] sessions) =>
        BackgroundTaskService.EvaluateWeeklyGoalNudge(sessions, now, min, max);

    [Fact]
    public void OnPace_NoNudge()
    {
        // Thursday: 3 completed days of 7 -> expected 20 x 3/7 = 8.57 h. 9 h studied is on pace
        // although far below the old "half the path" arithmetic would have said nothing either.
        Assert.Null(Decide(Thursday, Min, Max, Studied(Monday, 5), Studied(Tuesday, 4)));
    }

    [Fact]
    public void Behind_Nudges_AndCarriesTheDashboardStatus()
    {
        var status = Decide(Thursday, Min, Max, Studied(Monday, 4), Studied(Tuesday, 4));

        Assert.NotNull(status);
        Assert.Equal(8, status.Value.StudiedHours);
        Assert.Equal(20.0 * 3 / 7, status.Value.ExpectedToDateHours, 6);
        Assert.Equal(12, status.Value.RemainingToMinHours);
    }

    [Fact]
    public void BetweenHalfOfPathAndPace_NowNudges_WhereTheOldHeuristicDidNot()
    {
        // 6 h on Thursday: above 50 % of the path (4.29 h, old rule: silent) but below the pace
        // (8.57 h, dashboard warns) - the two used to contradict each other here.
        var sessions = new[] { Studied(Monday, 3), Studied(Tuesday, 3) };

        Assert.NotNull(Decide(Thursday, Min, Max, sessions));
        Assert.True(StudyMetrics.CalcTargetStatus(sessions, new DateTime(2026, 9, 7), new DateTime(2026, 9, 14), Thursday, Min, Max).IsBehind);
    }

    [Fact]
    public void Monday_NeverNudges()
    {
        Assert.Null(Decide(Monday, Min, Max));
    }

    [Fact]
    public void Tuesday_BehindOnTheDashboard_StaysQuietBecauseTheNudgeIsMidWeek()
    {
        var status = StudyMetrics.CalcTargetStatus(
            Array.Empty<StudySessionDto>(), new DateTime(2026, 9, 7), new DateTime(2026, 9, 14), Tuesday, Min, Max);
        Assert.True(status.IsBehind);

        Assert.Null(Decide(Tuesday, Min, Max));
    }

    [Fact]
    public void NoGoal_NeverNudges()
    {
        Assert.Null(Decide(Friday, 0, 0));
        Assert.Null(Decide(Friday, 20, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(20)]
    public void FromThursdayOn_NudgeAgreesWithTheDashboardWarning(double hoursStudied)
    {
        var sessions = new[] { Studied(Monday, hoursStudied) };
        var dashboard = StudyMetrics.CalcTargetStatus(sessions, new DateTime(2026, 9, 7), new DateTime(2026, 9, 14), Friday, Min, Max);

        Assert.Equal(dashboard.IsBehind, Decide(Friday, Min, Max, sessions) is not null);
    }
}

/// <summary>
/// The send path with a pinned clock (2027-08-01 21:00, a Sunday; the week is Mon 2027-07-26 ..
/// Sun 2027-08-01, 6 completed days): fires once per week when behind, stays silent on pace, when
/// already nudged this week and when the toggle is off.
/// </summary>
public class BackgroundTaskServiceWeeklyGoalNudgePinnedTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public BackgroundTaskServiceWeeklyGoalNudgePinnedTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<int> RunAsync(bool nudgeEnabled, double studiedHours, bool alreadyNudged = false)
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.WeeklyGoalNudgeEnabled = nudgeEnabled;
            s.WeeklyGoalMinHours = 20;
            s.WeeklyGoalMaxHours = 25;
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        db.Sessions.RemoveRange(await db.Sessions.ToListAsync());
        db.SentReminders.RemoveRange(await db.SentReminders.Where(r => r.Key.StartsWith("weeklygoalnudge:")).ToListAsync());
        await db.SaveChangesAsync();

        if (studiedHours > 0)
        {
            var start = new DateTime(2027, 7, 27, 9, 0, 0); // Tuesday of the pinned week
            await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
            {
                CourseId = 1,
                CourseName = "Pace",
                CourseColor = "#6C5CE7",
                StartTime = start,
                EndTime = start.AddHours(studiedHours),
                IsCompleted = true,
                TimerModeId = 1,
            });
        }
        if (alreadyNudged)
            db.SentReminders.Add(new SentReminderEntity { Key = "weeklygoalnudge:2027-W30", SentAt = PinnedClock.LocalDateTime.AddDays(-1) });
        await db.SaveChangesAsync();

        var service = PinnedClock.CreateService(_factory);
        await service.RunWeeklyGoalNudgeCheckAsync(db, () => db.PushSubscriptions.ToListAsync());
        // A second run in the same week must never add another row.
        await service.RunWeeklyGoalNudgeCheckAsync(db, () => db.PushSubscriptions.ToListAsync());

        return await db.SentReminders.AsNoTracking().CountAsync(r => r.Key.StartsWith("weeklygoalnudge:"));
    }

    [Fact]
    public async Task Behind_FiresOncePerWeek() => Assert.Equal(1, await RunAsync(true, 5)); // pace 17.1 h

    [Fact]
    public async Task OnPace_DoesNotFire() => Assert.Equal(0, await RunAsync(true, 18));

    [Fact]
    public async Task AlreadyNudgedThisWeek_AddsNothing() => Assert.Equal(1, await RunAsync(true, 5, alreadyNudged: true));

    [Fact]
    public async Task ToggleOff_DoesNotFire() => Assert.Equal(0, await RunAsync(false, 5));
}

/// <summary>
/// A user with two study programmes: the nudge counts only sessions of the ACTIVE programme,
/// resolved by the ProgrammeScopeResolver that MetricsController uses, so hours studied in the
/// other programme never hide (or fake) a "behind" week. Pinned clock as above (week pace 17.1 h
/// of a 20 h minimum).
/// </summary>
public class BackgroundTaskServiceWeeklyGoalNudgeProgrammeScopeTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public BackgroundTaskServiceWeeklyGoalNudgeProgrammeScopeTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<int> SeedProgrammeCourseAsync(StudyLifeDb db, string name)
    {
        var program = new StudyProgramEntity { Name = name, CreatedAt = DateTime.UtcNow };
        db.StudyPrograms.Add(program);
        await db.SaveChangesAsync();
        var course = new CustomCourseEntity
        {
            StudyProgramId = program.Id,
            Semester = 1,
            Name = name + "Course",
            Code = name,
            Color = "#6C5CE7",
            Icon = "x",
            Ects = 5,
            Topics = "T1",
        };
        db.CustomCourses.Add(course);
        await db.SaveChangesAsync();
        return StudyProgramCatalog.CustomCourseIdOffset + course.Id;
    }

    private static void AddSession(StudyLifeDb db, int courseId, double hours)
    {
        var start = new DateTime(2027, 7, 27, 9, 0, 0); // Tuesday of the pinned week
        db.Sessions.Add(new StudySessionEntity
        {
            CourseId = courseId,
            CourseName = "c",
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.AddHours(hours),
            IsCompleted = true,
            TimerModeId = 1,
        });
    }

    private async Task<int> RunAsync(double activeHours, double otherHours)
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.WeeklyGoalNudgeEnabled = true;
            s.WeeklyGoalMinHours = 20;
            s.WeeklyGoalMaxHours = 25;
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        db.Sessions.RemoveRange(await db.Sessions.ToListAsync());
        db.SentReminders.RemoveRange(await db.SentReminders.Where(r => r.Key.StartsWith("weeklygoalnudge:")).ToListAsync());
        await db.SaveChangesAsync();

        var suffix = Guid.NewGuid().ToString("N")[..6];
        var activeCourse = await SeedProgrammeCourseAsync(db, "Active" + suffix);
        var otherCourse = await SeedProgrammeCourseAsync(db, "Other" + suffix);
        var settings = await db.Settings.FirstAsync();
        settings.ActiveStudyProgramId = (await db.StudyPrograms.FirstAsync(p => p.Name == "Active" + suffix)).Id;
        if (activeHours > 0) AddSession(db, activeCourse, activeHours);
        if (otherHours > 0) AddSession(db, otherCourse, otherHours);
        await db.SaveChangesAsync();

        var service = PinnedClock.CreateService(_factory);
        await service.RunWeeklyGoalNudgeCheckAsync(db, () => db.PushSubscriptions.ToListAsync());
        return await db.SentReminders.AsNoTracking().CountAsync(r => r.Key.StartsWith("weeklygoalnudge:"));
    }

    [Fact]
    public async Task OtherProgrammeHours_DoNotHideABehindWeek() => Assert.Equal(1, await RunAsync(5, 30));

    [Fact]
    public async Task ActiveProgrammeOnPace_NoNudge_EvenWithNothingInTheOther() => Assert.Equal(0, await RunAsync(18, 0));

    [Fact]
    public async Task OtherProgrammeHours_DoNotMakeAnEmptyWeekLookOnPace() => Assert.Equal(1, await RunAsync(0, 25));
}
