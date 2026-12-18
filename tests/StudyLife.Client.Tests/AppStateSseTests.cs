// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>
/// V5.3.2: an AI schedule apply/rollback writes sessions through /api/ai, which the generic
/// ChangeBroadcastFilter excludes. SessionService still bumps the sessions history version; the
/// client must refresh on that counter even when the generic sequence did not move, otherwise the
/// new timetable stays hidden until a hard reload.
/// </summary>
public class AppStateSseTests
{
    private sealed class SessionsHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<StudySessionDto> _sessions = [];

        public int Gets { get; private set; }

        public void Add(StudySessionDto session)
        {
            lock (_gate) _sessions.Add(session);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/sessions", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
            {
                Gets++;
                List<StudySessionDto> snapshot;
                lock (_gate) snapshot = _sessions.ToList();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(snapshot, options: StudyLifeJson.Options),
                    RequestMessage = request,
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }

    private static StudySessionDto NewSession(int id, string topic) => new()
    {
        Id = id,
        CourseId = 1,
        CourseName = "数学",
        CourseColor = "#4E79DE",
        StartTime = DateTime.Today.AddDays(1).AddHours(15),
        EndTime = DateTime.Today.AddDays(1).AddHours(16),
        Topic = topic,
        TimerModeId = 1,
    };

    [Fact]
    public async Task A_sessions_history_version_change_without_a_seq_change_refreshes_the_cache()
    {
        var handler = new SessionsHandler();
        handler.Add(NewSession(1, "原有任务"));
        var js = new StubJSRuntime();
        var store = new SessionTokenStore(js);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://studylife.test/") };
        await using var state = new AppStateService(http, js, NullLogger<AppStateService>.Instance, store);

        var before = await state.GetSessionsAsync();
        Assert.Single(before);
        var getsAfterPrime = handler.Gets;

        // First frame establishes the baseline (the normal connect/heartbeat flow).
        await state.OnServerStateAsync("{\"kind\":null,\"seq\":10,\"historyVersion\":1,\"settingsVersion\":1}");
        handler.Add(NewSession(2, "AI 新增任务"));
        // Same generic sequence, bumped sessions history version: this is what SessionService's
        // BumpAsync emits for an AI apply that the global filter excluded.
        await state.OnServerStateAsync("{\"kind\":\"sessions\",\"seq\":10,\"historyVersion\":2,\"settingsVersion\":1}");

        var after = await state.GetSessionsAsync();
        Assert.Equal(2, after.Count);
        Assert.Contains(after, s => s.Topic == "AI 新增任务");
        Assert.True(handler.Gets > getsAfterPrime, "history version change did not refetch sessions");
    }

    [Fact]
    public async Task RefreshSessionsFromServerAsync_picks_up_a_write_done_outside_the_client_cache()
    {
        var handler = new SessionsHandler();
        handler.Add(NewSession(1, "原有任务"));
        var js = new StubJSRuntime();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://studylife.test/") };
        await using var state = new AppStateService(http, js, NullLogger<AppStateService>.Instance, new SessionTokenStore(js));

        Assert.Single(await state.GetSessionsAsync());
        handler.Add(NewSession(2, "AI 新增任务"));
        await state.RefreshSessionsFromServerAsync();

        var after = await state.GetSessionsAsync();
        Assert.Equal(2, after.Count);
    }
}
