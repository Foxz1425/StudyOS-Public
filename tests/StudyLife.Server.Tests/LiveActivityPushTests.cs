// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// Step D (Live Activity push): the dedicated token endpoint (deliberately NOT part of TimerStateDto/
/// Save(), see the TimerStateController comment). The worker's phase-change detection and its pushes
/// through the relay are in LiveActivityRelayTests.
/// </summary>
public class LiveActivityPushEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public LiveActivityPushEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    // Every test of this class registers through the factory's one seeded session, so the stored
    // token of that device is the single row the previous test left behind (replaced on the next
    // PUT) - the tests therefore look for their own unique token instead of "the" token.
    private async Task<List<string>> ReadStoredTokensAsync()
        => await _factory.WithDbAsync(db =>
            db.LiveActivityTokens.AsNoTracking().Select(t => t.Token).ToListAsync());

    [Fact]
    public async Task SetLiveActivityPushToken_PersistsToken()
    {
        var response = await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = "activity-token-abc" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("activity-token-abc", await ReadStoredTokensAsync());
    }

    [Fact]
    public async Task SetLiveActivityPushToken_RegularTimerStatePut_DoesNotClobberToken()
    {
        await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = "activity-token-keep-me" });

        // The regular state push (start/pause/stop, TimerService, doesn't know the app-only
        // field) must NOT reset the token to null - exactly the reason for the
        // standalone endpoint instead of a field in TimerStateDto.
        var putResponse = await _client.PutAsJsonAsync("/api/timerstate", new TimerStateDto
        {
            IsRunning = true,
            TimerModeId = 1,
            PhaseEndsAt = DateTime.Now.AddMinutes(25),
        });
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        Assert.Contains("activity-token-keep-me", await ReadStoredTokensAsync());
    }

    [Fact]
    public async Task SetLiveActivityPushToken_NullToken_ClearsStoredToken()
    {
        await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = "activity-token-to-clear" });

        var response = await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = null });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("activity-token-to-clear", await ReadStoredTokensAsync());
    }

    [Theory]
    [InlineData("../../v3/device/other")]
    [InlineData("has/slash/in/it")]
    [InlineData("query?x=1")]
    [InlineData("short")]
    public async Task SetLiveActivityPushToken_UnsafeToken_Answers400AndStoresNothing(string token)
    {
        var response = await _client.PutAsJsonAsync("/api/timerstate/liveactivity-token",
            new LiveActivityPushTokenDto { Token = token });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(token, await ReadStoredTokensAsync());
    }
}
