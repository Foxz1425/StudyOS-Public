// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// RunPushNotificationsAsync (session reminder). All tests share one factory/DB, but EVERY
/// time explicitly set all relevant settings (toggle + threshold) via PUT, instead of relying
/// on a "still untouched" default state - xUnit does not guarantee execution order within a
/// class, another test in the same class could already have changed the singleton settings row.
/// </summary>
public class BackgroundTaskServicePushNotificationTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServicePushNotificationTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    // duration defaults to 10 minutes, not the old 1 hour: the five tests in this class all book
    // a session a few minutes from "now" (to land inside the "due soon" reminder window), and
    // with a 1-hour duration those all overlapped each other, which the server now rejects (a
    // user can only be in one session at a time). Each call site below also gives its session
    // a distinct start a few seconds apart from the others for the same reason.
    private async Task<int> CreateSessionAsync(int courseId, DateTime start, bool isCompleted = false, TimeSpan? duration = null)
    {
        var dto = new StudySessionDto
        {
            CourseId = courseId,
            CourseName = "Push Test Course",
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.Add(duration ?? TimeSpan.FromMinutes(10)),
            IsCompleted = isCompleted,
            TimerModeId = 1,
        };
        var response = await _client.PostAsJsonAsync("/api/sessions", dto);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<StudySessionDto>();
        return created!.Id;
    }

    private async Task SubscribeAsync(string endpoint, string p256dh, string auth)
    {
        var response = await _client.PostAsJsonAsync("/api/push/subscribe", new PushSubscribeRequest(endpoint, p256dh, auth));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task InvokeAsync() =>
        _factory.WithDbAsync(db => _service.RunPushNotificationsAsync(db, () => db.PushSubscriptions.ToListAsync()));

    private Task<List<SentReminderEntity>> GetSentRemindersAsync(string keyPrefix) =>
        _factory.WithDbAsync(db => db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith(keyPrefix)).ToListAsync());

    private Task<List<PushSubscriptionEntity>> GetSubscriptionsAsync(string endpoint) =>
        _factory.WithDbAsync(db => db.PushSubscriptions.AsNoTracking().Where(s => s.Endpoint == endpoint).ToListAsync());

    [Fact]
    public async Task DueSession_RecordsSentReminder_AndSecondCallDoesNotDuplicate()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.SessionRemindersEnabled = true;
            s.SessionReminderMinutes = "5";
        });
        var endpoint = $"https://push.example.com/{Guid.NewGuid():N}";
        await SubscribeAsync(endpoint, "p256dh-key-value", "auth-key-value");
        var sessionId = await CreateSessionAsync(1, DateTime.Now.AddSeconds(110), duration: TimeSpan.FromSeconds(10));

        // The endpoint is syntactically valid but unreachable - SendPushAsync catches the
        // error per subscription (WebPushClient fails at encryption with the placeholder keys,
        // no actual network access needed). The reminder must still be marked as sent - exactly
        // as the production code comment in BackgroundTaskService.Reminders.cs intends
        // ("even if the subscription was gone").
        await InvokeAsync();

        var key = $"{sessionId}:reminder5";
        var afterFirst = await GetSentRemindersAsync(key);
        Assert.Single(afterFirst);

        await InvokeAsync();
        var afterSecond = await GetSentRemindersAsync(key);
        Assert.Single(afterSecond);
    }

    [Fact]
    public async Task ToggleDisabled_SkipsEntirely()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.SessionRemindersEnabled = false;
            s.SessionReminderMinutes = "5";
        });
        var endpoint = $"https://push.example.com/{Guid.NewGuid():N}";
        await SubscribeAsync(endpoint, "p256dh-key-value", "auth-key-value");
        var sessionId = await CreateSessionAsync(2, DateTime.Now.AddSeconds(90), duration: TimeSpan.FromSeconds(10));

        await InvokeAsync();

        Assert.Empty(await GetSentRemindersAsync($"{sessionId}:reminder5"));
    }

    [Fact]
    public async Task ExpiredSubscription_Returns410_IsRemovedFromDb_ButReminderIsStillRecorded()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.SessionRemindersEnabled = true;
            s.SessionReminderMinutes = "5";
        });
        using var gone = new GoneEndpoint();
        var (p256dh, auth) = FakePushKeys.Generate();
        // Loopback fake endpoint: bypasses the public-https policy of the API (see PushTestSubscriptions).
        await PushTestSubscriptions.InsertAsync(_factory, gone.Url, p256dh, auth);
        var sessionId = await CreateSessionAsync(3, DateTime.Now.AddSeconds(70), duration: TimeSpan.FromSeconds(10));

        await InvokeAsync();

        Assert.Empty(await GetSubscriptionsAsync(gone.Url));
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder5"));
    }

    [Fact]
    public async Task MultipleThresholdsOverdueAtOnce_OnlyOnePushSent_ButAllThresholdsMarkedSent()
    {
        // Simulates poller downtime: the session is already so close that ALL configured
        // thresholds are exceeded simultaneously. Before the fix, this would have triggered up
        // to 5 pushes for the same session in a single tick.
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.SessionRemindersEnabled = true;
            s.SessionReminderMinutes = "60,30,10,5,2";
        });
        var endpoint = $"https://push.example.com/{Guid.NewGuid():N}";
        await SubscribeAsync(endpoint, "p256dh-key-value", "auth-key-value");
        var sessionId = await CreateSessionAsync(5, DateTime.Now.AddSeconds(30), duration: TimeSpan.FromSeconds(10));

        await InvokeAsync();

        // All 5 thresholds are now marked as sent (no re-firing later)...
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder60"));
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder30"));
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder10"));
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder5"));
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder2"));

        // ...but a second call must not change anything anymore, because everything is already
        // marked as sent - before the fix, the "mark only, don't send" path for the skipped
        // thresholds would have been easy to get wrong (e.g. accidentally re-marking or
        // forgetting a threshold).
        await InvokeAsync();
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder60"));
        Assert.Single(await GetSentRemindersAsync($"{sessionId}:reminder2"));
    }
}

/// <summary>RunCourseGoalReminderCheckAsync. Same convention as above: every test sets its settings explicitly.</summary>
public class BackgroundTaskServiceCourseGoalReminderTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServiceCourseGoalReminderTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    private async Task PutGoalAsync(int courseId, DateTime targetDate)
    {
        var dto = new CourseGoalDto
        {
            CourseId = courseId,
            CourseName = "Goal Test Course",
            TargetDate = targetDate,
            CompletedTopics = "",
        };
        var response = await _client.PutAsJsonAsync($"/api/coursegoals/{courseId}", dto);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task SubscribeAsync(string endpoint) =>
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/push/subscribe", new PushSubscribeRequest(endpoint, "p256dh-key-value", "auth-key-value"))).StatusCode);

    private Task InvokeAsync() =>
        _factory.WithDbAsync(db => _service.RunCourseGoalReminderCheckAsync(db, () => db.PushSubscriptions.ToListAsync()));

    private Task<List<SentReminderEntity>> GetSentRemindersAsync(string keyPrefix) =>
        _factory.WithDbAsync(db => db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith(keyPrefix)).ToListAsync());

    [Fact]
    public async Task DueGoal_RecordsSentReminder_AndSecondCallDoesNotDuplicate()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.CourseGoalRemindersEnabled = true;
            s.CourseGoalReminderDays = "0";
        });
        await SubscribeAsync($"https://push.example.com/{Guid.NewGuid():N}");
        await PutGoalAsync(6, DateTime.Today);

        await InvokeAsync();
        var key = "coursegoal:6:reminder0d";
        Assert.Single(await GetSentRemindersAsync(key));

        await InvokeAsync();
        Assert.Single(await GetSentRemindersAsync(key));
    }

    [Fact]
    public async Task GoalFarInTheFuture_DoesNotFire()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.CourseGoalRemindersEnabled = true;
            s.CourseGoalReminderDays = "14,7,3,1,0";
        });
        await SubscribeAsync($"https://push.example.com/{Guid.NewGuid():N}");
        await PutGoalAsync(7, DateTime.Today.AddDays(30));

        await InvokeAsync();

        Assert.Empty(await GetSentRemindersAsync("coursegoal:7:"));
    }

    [Fact]
    public async Task ToggleDisabled_SkipsEntirely()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.CourseGoalRemindersEnabled = false;
            s.CourseGoalReminderDays = "0";
        });
        await SubscribeAsync($"https://push.example.com/{Guid.NewGuid():N}");
        await PutGoalAsync(8, DateTime.Today);

        await InvokeAsync();

        Assert.Empty(await GetSentRemindersAsync("coursegoal:8:"));
    }
}

/// <summary>
/// RunInactivityReminderCheckAsync queries the ENTIRE sessions sample when firing (regardless
/// of CourseId) - unlike the course/session reminder tests, a unique Id is therefore not
/// sufficient for isolation here, every scenario needs its own, untouched DB.
/// </summary>
public class BackgroundTaskServiceInactivityNoPriorSessionsTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServiceInactivityNoPriorSessionsTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    private Task InvokeAsync() =>
        _factory.WithDbAsync(db => _service.RunInactivityReminderCheckAsync(db, () => db.PushSubscriptions.ToListAsync()));

    private Task<List<SentReminderEntity>> GetSentRemindersAsync(string keyPrefix) =>
        _factory.WithDbAsync(db => db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith(keyPrefix)).ToListAsync());

    [Fact]
    public async Task NeverStudied_FiresImmediately_AndSecondCallSameDayDoesNotDuplicate()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s => s.InactivityRemindersEnabled = true);
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        await InvokeAsync();
        var key = $"inactivity:{DateTime.Now.Date:yyyyMMdd}";
        Assert.Single(await GetSentRemindersAsync(key));

        await InvokeAsync();
        Assert.Single(await GetSentRemindersAsync(key));
    }
}

public class BackgroundTaskServiceInactivityRecentSessionTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServiceInactivityRecentSessionTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    [Fact]
    public async Task RecentSession_WithinThreshold_DoesNotFire()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.InactivityRemindersEnabled = true;
            s.InactivityThresholdDays = 5;
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));
        var start = DateTime.Now.AddDays(-1);
        await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = 9,
            CourseName = "Recent",
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.AddHours(1),
            IsCompleted = true,
            TimerModeId = 1,
        });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        await _service.RunInactivityReminderCheckAsync(db, () => db.PushSubscriptions.ToListAsync());

        Assert.Empty(await db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith("inactivity:")).ToListAsync());
    }
}

public class BackgroundTaskServiceInactivityToggleDisabledTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServiceInactivityToggleDisabledTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    [Fact]
    public async Task ToggleDisabled_SkipsEntirely()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s => s.InactivityRemindersEnabled = false);
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        await _service.RunInactivityReminderCheckAsync(db, () => db.PushSubscriptions.ToListAsync());

        Assert.Empty(await db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith("inactivity:")).ToListAsync());
    }
}

/// <summary>
/// RunPerCourseInactivityCheckAsync queries (like RunInactivityReminderCheckAsync) the ENTIRE
/// sessions sample to detect "active elsewhere anyway" - each scenario therefore needs its
/// own untouched DB rather than just unique IDs.
/// </summary>
public class BackgroundTaskServicePerCourseInactivityNeglectedTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServicePerCourseInactivityNeglectedTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    private Task InvokeAsync() =>
        _factory.WithDbAsync(db => _service.RunPerCourseInactivityCheckAsync(db, () => db.PushSubscriptions.ToListAsync()));

    private async Task PostSessionAsync(int courseId, string name, DateTime start) =>
        await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = courseId,
            CourseName = name,
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.AddHours(1),
            IsCompleted = true,
            TimerModeId = 1,
        });

    private Task<List<SentReminderEntity>> GetSentRemindersAsync(string keyPrefix) =>
        _factory.WithDbAsync(db => db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith(keyPrefix)).ToListAsync());

    [Fact]
    public async Task ActiveOverall_ButOneCourseStale_FiresOnlyForThatCourse_AndDedupsSameDay()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.PerCourseInactivityRemindersEnabled = true;
            s.InactivityThresholdDays = 5;
            s.SelectedCourseIds = new List<int> { 10, 11 };
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        // Course 10: still studied yesterday -> not neglected.
        await PostSessionAsync(10, "Aktiv", DateTime.Now.AddDays(-1));
        // Course 11: nothing for 12 days, threshold is 5 -> neglected.
        await PostSessionAsync(11, "Vernachlaessigt", DateTime.Now.AddDays(-12));

        await InvokeAsync();

        Assert.Empty(await GetSentRemindersAsync("courseinactivity:10:"));
        Assert.Single(await GetSentRemindersAsync("courseinactivity:11:"));

        // Second run on the same day must not fire a duplicate.
        await InvokeAsync();
        Assert.Single(await GetSentRemindersAsync("courseinactivity:11:"));
    }
}

/// <summary>
/// Covers exactly the boundary that distinguishes this check from
/// RunInactivityReminderCheckAsync: if the user is NOT more active elsewhere than the neglected
/// course (or the course never started), nothing must fire here - that is the sole
/// responsibility of the global inactivity reminder.
/// </summary>
public class BackgroundTaskServicePerCourseInactivityNotDistinctFromGlobalTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServicePerCourseInactivityNotDistinctFromGlobalTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    [Fact]
    public async Task OnlyOneStaleCourseAndNoOtherActivity_DoesNotFire()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.PerCourseInactivityRemindersEnabled = true;
            s.InactivityThresholdDays = 5;
            s.SelectedCourseIds = new List<int> { 12, 13 };
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        // Course 12 is the only (and therefore also most recent) session overall - no other
        // activity that would mark this course as "neglected despite other activity".
        var start = DateTime.Now.AddDays(-12);
        await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = 12,
            CourseName = "EinzigeSession",
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.AddHours(1),
            IsCompleted = true,
            TimerModeId = 1,
        });
        // Course 13 was never started -> also not a case of "neglected".

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        await _service.RunPerCourseInactivityCheckAsync(db, () => db.PushSubscriptions.ToListAsync());

        Assert.Empty(await db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith("courseinactivity:")).ToListAsync());
    }
}

public class BackgroundTaskServicePerCourseInactivityToggleDisabledTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServicePerCourseInactivityToggleDisabledTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    [Fact]
    public async Task ToggleDisabled_SkipsEntirely_EvenWithANeglectedCourse()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.PerCourseInactivityRemindersEnabled = false;
            s.InactivityThresholdDays = 5;
            s.SelectedCourseIds = new List<int> { 14, 15 };
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        var recent = DateTime.Now.AddDays(-1);
        await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = 14,
            CourseName = "Aktiv",
            CourseColor = "#6C5CE7",
            StartTime = recent,
            EndTime = recent.AddHours(1),
            IsCompleted = true,
            TimerModeId = 1,
        });
        var stale = DateTime.Now.AddDays(-12);
        await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = 15,
            CourseName = "Vernachlaessigt",
            CourseColor = "#6C5CE7",
            StartTime = stale,
            EndTime = stale.AddHours(1),
            IsCompleted = true,
            TimerModeId = 1,
        });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        await _service.RunPerCourseInactivityCheckAsync(db, () => db.PushSubscriptions.ToListAsync());

        Assert.Empty(await db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith("courseinactivity:")).ToListAsync());
    }
}

/// <summary>
/// The named title arms of the session reminder switch (60 -> "in 1 Stunde", 30 -> "in 30
/// Minuten", 1 -> "in 1 Minute") - all previous tests used other thresholds and therefore only
/// hit the default arm. Three sessions at staggered distances drive all three arms in a single
/// run: the nearest due threshold decides the title, the further ones are only marked as sent.
/// </summary>
public class BackgroundTaskServiceSessionReminderTitleArmsTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServiceSessionReminderTitleArmsTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    // 10 minutes, not the usual 1 hour: NearestDueThreshold_60_30_And1_EachProducesItsOwnReminderKey
    // below creates three of these 50/25/0.67 minutes apart to test each threshold arm
    // independently - with a 1-hour duration those three would overlap each other, which the
    // server now rejects (a user can only be in one session at a time).
    private async Task<int> CreateSessionAsync(int courseId, DateTime start)
    {
        var response = await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = courseId,
            CourseName = "Title Arm Course",
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.AddMinutes(10),
            IsCompleted = false,
            TimerModeId = 1,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<StudySessionDto>())!.Id;
    }

    [Fact]
    public async Task NearestDueThreshold_60_30_And1_EachProducesItsOwnReminderKey()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.SessionRemindersEnabled = true;
            s.SessionReminderMinutes = "60,30,1";
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        var s60 = await CreateSessionAsync(16, DateTime.Now.AddMinutes(50)); // only the 60 threshold is due
        var s30 = await CreateSessionAsync(17, DateTime.Now.AddMinutes(25)); // 30 is nearest, 60 marked silently
        var s1 = await CreateSessionAsync(18, DateTime.Now.AddSeconds(40)); // 1 is nearest, 30+60 marked silently

        await _factory.WithDbAsync(db => _service.RunPushNotificationsAsync(db, () => db.PushSubscriptions.ToListAsync()));

        var sent = await _factory.WithDbAsync(db => db.SentReminders.AsNoTracking()
            .Where(r => r.Key.Contains(":reminder")).Select(r => r.Key).ToListAsync());
        Assert.Contains($"{s60}:reminder60", sent);
        Assert.Contains($"{s30}:reminder30", sent);
        Assert.Contains($"{s30}:reminder60", sent);
        Assert.Contains($"{s1}:reminder1", sent);
        Assert.Contains($"{s1}:reminder30", sent);
        Assert.Contains($"{s1}:reminder60", sent);
        // The 60-min session must NOT have been marked for the closer thresholds yet.
        Assert.DoesNotContain($"{s60}:reminder30", sent);
        Assert.DoesNotContain($"{s60}:reminder1", sent);
    }
}

/// <summary>
/// Expired-subscription cleanup in RunCourseGoalReminderCheckAsync: an APNs token that Apple
/// reports as unregistered (410) must remove the subscription, while the goal reminder is still
/// recorded. Own factory: the goal reminder key has no date component, sibling classes would
/// interfere.
/// </summary>
public class BackgroundTaskServiceCourseGoalExpiredSubscriptionTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public BackgroundTaskServiceCourseGoalExpiredSubscriptionTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task DueGoal_LegacyApnsRow_RemovesSubscription_ButRecordsReminder()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.CourseGoalRemindersEnabled = true;
            s.CourseGoalReminderDays = "0";
        });
        var goalResponse = await _client.PutAsJsonAsync("/api/coursegoals/20", new CourseGoalDto
        {
            CourseId = 20,
            CourseName = "Expired Sub Goal",
            TargetDate = DateTime.Today,
            CompletedTopics = "",
        });
        Assert.Equal(HttpStatusCode.OK, goalResponse.StatusCode);
        await LegacyApnsRowSeeder.SeedAsync(_factory, "tok-goal-expired");
        var service = BackgroundTaskServiceTestFactory.Create(_factory);

        await _factory.WithDbAsync(db => service.RunCourseGoalReminderCheckAsync(db, () => db.PushSubscriptions.ToListAsync()));

        Assert.Single(await _factory.WithDbAsync(db =>
            db.SentReminders.AsNoTracking().Where(r => r.Key == "coursegoal:20:reminder0d").ToListAsync()));
        Assert.Empty(await _factory.WithDbAsync(db => db.PushSubscriptions.AsNoTracking().ToListAsync()));
    }
}

/// <summary>
/// Expired-subscription cleanup in RunInactivityReminderCheckAsync (own factory as with the
/// other inactivity classes - the check scans the whole sessions sample).
/// </summary>
public class BackgroundTaskServiceInactivityExpiredSubscriptionTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public BackgroundTaskServiceInactivityExpiredSubscriptionTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task NeverStudied_LegacyApnsRow_RemovesSubscription_ButRecordsReminder()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s => s.InactivityRemindersEnabled = true);
        await LegacyApnsRowSeeder.SeedAsync(_factory, "tok-inactivity-expired");
        var service = BackgroundTaskServiceTestFactory.Create(_factory);

        await _factory.WithDbAsync(db => service.RunInactivityReminderCheckAsync(db, () => db.PushSubscriptions.ToListAsync()));

        Assert.Single(await _factory.WithDbAsync(db =>
            db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith("inactivity:")).ToListAsync()));
        Assert.Empty(await _factory.WithDbAsync(db => db.PushSubscriptions.AsNoTracking().ToListAsync()));
    }
}

/// <summary>
/// Expired-subscription cleanup in RunPerCourseInactivityCheckAsync (own factory, same
/// whole-sample reasoning as the other per-course classes).
/// </summary>
public class BackgroundTaskServicePerCourseInactivityExpiredSubscriptionTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public BackgroundTaskServicePerCourseInactivityExpiredSubscriptionTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task PostSessionAsync(int courseId, string name, DateTime start) =>
        await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = courseId,
            CourseName = name,
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.AddHours(1),
            IsCompleted = true,
            TimerModeId = 1,
        });

    [Fact]
    public async Task NeglectedCourse_LegacyApnsRow_RemovesSubscription_ButRecordsReminder()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.PerCourseInactivityRemindersEnabled = true;
            s.InactivityThresholdDays = 5;
            s.SelectedCourseIds = new List<int> { 21, 22 };
        });
        await PostSessionAsync(21, "Aktiv", DateTime.Now.AddDays(-1));
        await PostSessionAsync(22, "Vernachlaessigt", DateTime.Now.AddDays(-12));
        await LegacyApnsRowSeeder.SeedAsync(_factory, "tok-percourse-expired");
        var service = BackgroundTaskServiceTestFactory.Create(_factory);

        await _factory.WithDbAsync(db => service.RunPerCourseInactivityCheckAsync(db, () => db.PushSubscriptions.ToListAsync()));

        Assert.Single(await _factory.WithDbAsync(db =>
            db.SentReminders.AsNoTracking().Where(r => r.Key.StartsWith("courseinactivity:22:")).ToListAsync()));
        Assert.Empty(await _factory.WithDbAsync(db => db.PushSubscriptions.AsNoTracking().ToListAsync()));
    }
}

/// <summary>BuildSessionReminderBody: pure text extension, see BackgroundTaskService.Reminders.cs.</summary>
public class BackgroundTaskServiceSessionReminderResourceLinkTests
{
    [Fact]
    public void NoResources_BodyUnchanged()
    {
        var body = BackgroundTaskService.BuildSessionReminderBody("Analysis 1", "Integrale", new DateTime(2026, 7, 15, 14, 30, 0), resourceCount: 0);

        Assert.Equal("Analysis 1: Integrale um 14:30 Uhr", body);
        Assert.DoesNotContain("Ressource", body);
    }

    [Fact]
    public void OneResource_AppendsCountSuffix()
    {
        var body = BackgroundTaskService.BuildSessionReminderBody("Analysis 1", null, new DateTime(2026, 7, 15, 14, 30, 0), resourceCount: 1);

        Assert.Equal("Analysis 1 um 14:30 Uhr — Ressourcen für diesen Kurs hinterlegt: 1", body);
    }

    [Fact]
    public void MultipleResources_AppendsCountSuffix()
    {
        var body = BackgroundTaskService.BuildSessionReminderBody("Analysis 1", "Integrale", new DateTime(2026, 7, 15, 14, 30, 0), resourceCount: 3);

        Assert.Equal("Analysis 1: Integrale um 14:30 Uhr — Ressourcen für diesen Kurs hinterlegt: 3", body);
    }
}

/// <summary>
/// RunPushNotificationsAsync with course resources on file: smoke test that the full
/// sessions/CourseResources path with the new resourceCountsByCourseId lookup doesn't break and
/// the reminder is still delivered. The actual payload text is NOT verifiable here (WebPushClient
/// encrypts before sending, see the FakePushKeys comment above) - the actual text correctness
/// (singular/plural, no suffix without resources) is covered directly by
/// BackgroundTaskServiceSessionReminderResourceLinkTests via the pure function
/// BuildSessionReminderBody.
/// </summary>
public class BackgroundTaskServicePushNotificationResourceLinkTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly BackgroundTaskService _service;

    public BackgroundTaskServicePushNotificationResourceLinkTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _service = BackgroundTaskServiceTestFactory.Create(factory);
    }

    [Fact]
    public async Task SessionWithCourseResources_StillFiresReminder_ResourceCountIsPickedUp()
    {
        await BackgroundTaskTestSettings.PutAsync(_client, s =>
        {
            s.SessionRemindersEnabled = true;
            s.SessionReminderMinutes = "5";
        });
        await _client.PostAsJsonAsync("/api/push/subscribe",
            new PushSubscribeRequest($"https://push.example.com/{Guid.NewGuid():N}", "p256dh-key-value", "auth-key-value"));

        const int courseId = 19;
        await _client.PostAsJsonAsync("/api/courseresources", new CourseResourceDto
        {
            CourseId = courseId,
            Title = "Vorlesungsfolien",
            Url = "https://example.com/slides",
        });
        await _client.PostAsJsonAsync("/api/courseresources", new CourseResourceDto
        {
            CourseId = courseId,
            Title = "Übungsblatt",
            Url = "https://example.com/exercise",
        });

        var start = DateTime.Now.AddMinutes(4);
        var response = await _client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = courseId,
            CourseName = "Resource Test Course",
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start.AddHours(1),
            IsCompleted = false,
            TimerModeId = 1,
        });
        var sessionId = (await response.Content.ReadFromJsonAsync<StudySessionDto>())!.Id;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
        await _service.RunPushNotificationsAsync(db, () => db.PushSubscriptions.ToListAsync());

        var key = $"{sessionId}:reminder5";
        Assert.Single(await db.SentReminders.AsNoTracking().Where(r => r.Key == key).ToListAsync());
    }
}
