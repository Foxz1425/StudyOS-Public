// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using StudyLife.Server.Configuration;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

// ── Delivery paths of SessionService.SendNewRecordPushAsync ──────────────────────────────
// The NewRecord*Tests classes cover WHEN a record push is triggered (dedup key in
// SentReminders); these classes cover HOW it is delivered: real WebPush send (success and
// 410-Gone cleanup) and the APNs branch with an enabled sender. Same rule as over there:
// record detection compares globally across ALL sessions, so every scenario needs its own
// factory/DB (own class).

/// <summary>Shared per-class helpers - each test class passes in its own factory.</summary>
internal static class NewRecordPushDelivery
{
    public static async Task EnableNewRecordAsync(HttpClient client)
    {
        var response = await client.PutAsJsonAsync("/api/settings",
            new UserSettingsDto { NewRecordNotificationsEnabled = true });
        response.EnsureSuccessStatusCode();
    }

    public static async Task<StudySessionDto> CreateCompletedAsync(HttpClient client, DateTime start, TimeSpan duration)
    {
        var response = await client.PostAsJsonAsync("/api/sessions", new StudySessionDto
        {
            CourseId = 1,
            CourseName = "Record Delivery Test Course",
            CourseColor = "#6C5CE7",
            StartTime = start,
            EndTime = start + duration,
            IsCompleted = true,
            TimerModeId = 1,
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StudySessionDto>())!;
    }

    /// <summary>Baseline (1h) + record (5h): triggers exactly one record push attempt.</summary>
    public static async Task<StudySessionDto> TriggerRecordAsync(HttpClient client)
    {
        await CreateCompletedAsync(client, DateTime.Now.AddDays(-3), TimeSpan.FromHours(1));
        return await CreateCompletedAsync(client, DateTime.Now.AddDays(-1), TimeSpan.FromHours(5));
    }

    public static Task<List<PushSubscriptionEntity>> GetSubscriptionsAsync(CustomWebApplicationFactory factory, string endpoint)
        => factory.WithDbAsync(async db =>
            await db.PushSubscriptions.AsNoTracking().Where(s => s.Endpoint == endpoint).ToListAsync());

    public static Task<int> CountRecordRemindersAsync(CustomWebApplicationFactory factory, int sessionId)
        => factory.WithDbAsync(db =>
            db.SentReminders.AsNoTracking().CountAsync(r => r.Key == $"newrecord:{sessionId}"));
}

// The 201-answering success endpoint lives as the shared CreatedEndpoint helper in
// BackgroundTaskServiceDispatchTests.cs (same namespace) - the delivery tests below use
// it directly, including its RequestCount to assert the push genuinely reached it.

public class SessionsControllerNewRecordWebPushSuccessTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public SessionsControllerNewRecordWebPushSuccessTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task RecordPush_AcceptedByPushService_KeepsSubscription()
    {
        await NewRecordPushDelivery.EnableNewRecordAsync(_client);
        using var pushService = new CreatedEndpoint();
        var (p256dh, auth) = FakePushKeys.Generate();
        await PushTestSubscriptions.InsertAsync(_factory, pushService.Url, p256dh, auth);

        var record = await NewRecordPushDelivery.TriggerRecordAsync(_client);

        // The push actually went over the wire and was accepted ...
        Assert.Equal(1, await NewRecordPushDelivery.CountRecordRemindersAsync(_factory, record.Id));
        Assert.True(pushService.RequestCount >= 1, "no push request reached the local push service");
        // ... and a successfully delivered subscription must of course survive.
        Assert.Single(await NewRecordPushDelivery.GetSubscriptionsAsync(_factory, pushService.Url));
    }
}

public class SessionsControllerNewRecordWebPushGoneTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public SessionsControllerNewRecordWebPushGoneTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task RecordPush_To410Endpoint_RemovesExpiredSubscription_ButStillRecordsTheRecord()
    {
        await NewRecordPushDelivery.EnableNewRecordAsync(_client);
        using var gone = new GoneEndpoint();
        var (p256dh, auth) = FakePushKeys.Generate();
        await PushTestSubscriptions.InsertAsync(_factory, gone.Url, p256dh, auth);

        var record = await NewRecordPushDelivery.TriggerRecordAsync(_client);

        // Same 410 semantics as BackgroundTaskService.SendPushAsync: the browser revoked the
        // subscription, so the instant-feedback path prunes it from the DB too ...
        Assert.Empty(await NewRecordPushDelivery.GetSubscriptionsAsync(_factory, gone.Url));
        // ... while the record itself still counts as sent (dedup entry exists).
        Assert.Equal(1, await NewRecordPushDelivery.CountRecordRemindersAsync(_factory, record.Id));
    }
}

/// <summary>
/// A stray row of the retired direct Apple way, met by the record push: it can never be served, so
/// it is pruned exactly like a web push 410, and the record still counts as announced.
/// </summary>
public class SessionsControllerNewRecordLegacyApnsRowTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public SessionsControllerNewRecordLegacyApnsRowTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task RecordPush_LegacyApnsRow_IsPruned_AndTheRecordIsRecorded()
    {
        await NewRecordPushDelivery.EnableNewRecordAsync(_client);
        await LegacyApnsRowSeeder.SeedAsync(_factory, "record-legacy-token");
        Assert.Single(await NewRecordPushDelivery.GetSubscriptionsAsync(_factory, "apns:record-legacy-token"));

        var record = await NewRecordPushDelivery.TriggerRecordAsync(_client);

        Assert.Empty(await NewRecordPushDelivery.GetSubscriptionsAsync(_factory, "apns:record-legacy-token"));
        Assert.Equal(1, await NewRecordPushDelivery.CountRecordRemindersAsync(_factory, record.Id));
    }
}
