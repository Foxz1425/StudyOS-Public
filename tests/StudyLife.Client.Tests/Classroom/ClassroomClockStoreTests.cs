// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using StudyLife.Client.Components.Classroom;
using StudyLife.Shared.CoreOnly;
using static StudyLife.Client.Tests.Classroom.ClassroomTestFixtures;

namespace StudyLife.Client.Tests.Classroom;

public class ClassroomClockStoreTests
{
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri?.AbsolutePath ?? ""));
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Json(ClassClockStatus status) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(status),
    };

    private static HttpResponseMessage Failure() => new(HttpStatusCode.ServiceUnavailable);

    private static (ClassroomClockStore Store, FixedTimeProvider Time, RecordingHandler Handler, HttpClient Http)
        Build(DateTimeOffset now, Func<ClassClockStatus> status)
    {
        var time = new FixedTimeProvider(now);
        var handler = new RecordingHandler(_ => Json(status()));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        return (new ClassroomClockStore(http, time), time, handler, http);
    }

    private static void AssertReadOnly(RecordingHandler handler)
    {
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/class-clock/status", request.Path);
        });
    }

    [Fact]
    public async Task FirstRead_UsesRealD7ShapeAndNeverRings()
    {
        var (store, _, handler, _) = Build(At(10, 20), () => StatusAt(At(10, 20)));
        await using var _store = store;

        await store.RefreshAsync();

        Assert.NotNull(store.Presentation);
        Assert.Equal(ClassroomSceneKinds.InClass, store.Presentation!.Scene.Kind);
        Assert.Equal("数学", store.Presentation.Scene.Lesson?.Subject);
        Assert.Null(store.Presentation.Bell);
        Assert.True(store.Presentation.Snap);
        AssertReadOnly(handler);
    }

    [Fact]
    public async Task BoundaryVisible_RingsOnceAndDoesNotReRingOnAPoll()
    {
        DateTimeOffset now = At(10, 49, 59);
        ClassClockStatus Current() => StatusAt(now);
        var (store, time, handler, _) = Build(now, Current);
        await using var _store = store;
        await store.RefreshAsync();
        var boundary = store.Presentation!.NextBoundaryMs;
        Assert.NotNull(boundary);

        now = At(10, 50, 0, 200);
        time.Now = now;
        await store.NotifyBoundaryReachedAsync(boundary!.Value);
        var first = store.Presentation!;
        Assert.Equal(ClassroomBellKinds.End, first.Bell?.Kind);
        Assert.Equal("下课", first.Copy.Call);
        Assert.Equal("休息 5 分钟", first.Copy.Note);
        var readsAfterBoundary = handler.Requests.Count;

        await store.NotifyBoundaryReachedAsync(boundary.Value);
        Assert.Equal(readsAfterBoundary, handler.Requests.Count);

        now = At(10, 50, 0, 900);
        time.Now = now;
        await store.RefreshAsync("poll");
        Assert.Equal(ClassroomBellKinds.End, store.Presentation!.Bell?.Kind);
        Assert.Equal(boundary.Value, store.Presentation.Bell?.BoundaryMs);

        now = At(10, 50, 5);
        time.Now = now;
        await store.RefreshAsync("poll");
        Assert.Null(store.Presentation!.Bell);
        Assert.Equal(ClassroomSceneKinds.Break, store.Presentation.Scene.Kind);
        AssertReadOnly(handler);
    }

    [Fact]
    public async Task ResumeFromBackground_SkipsTheExpiredBellAndRequestsFreshState()
    {
        DateTimeOffset now = At(10, 49, 59);
        ClassClockStatus Current() => StatusAt(now);
        var (store, time, handler, _) = Build(now, Current);
        await using var _store = store;
        await store.RefreshAsync();

        await store.NotifyPageVisibleAsync(false);
        now = At(10, 50, 10);
        time.Now = now;
        await store.NotifyPageVisibleAsync(true);

        Assert.NotNull(store.Presentation);
        Assert.Null(store.Presentation!.Bell);
        Assert.True(store.Presentation.Snap);
        Assert.Equal(ClassroomSceneKinds.Break, store.Presentation.Scene.Kind);
        AssertReadOnly(handler);
    }

    [Fact]
    public async Task FailureAtTheBoundary_StopsClaimingTheOldClass()
    {
        DateTimeOffset now = At(10, 49, 59);
        var time = new FixedTimeProvider(now);
        ClassClockStatus status = StatusAt(now);
        var fail = false;
        var handler = new RecordingHandler(_ => fail ? Failure() : Json(status));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var store = new ClassroomClockStore(http, time);
        await using var _store = store;
        await store.RefreshAsync();

        now = At(10, 50, 2);
        time.Now = now;
        fail = true;
        await store.RefreshAsync("timer");

        Assert.NotNull(store.Presentation);
        Assert.Equal(ClassroomSceneKinds.Unknown, store.Presentation!.Scene.Kind);
        Assert.False(string.IsNullOrWhiteSpace(store.Presentation.Error));
        Assert.Null(store.Presentation.NextBoundaryMs);
        Assert.False(store.Presentation.Targets.TaskEnabled);
        Assert.False(store.Presentation.Targets.StepsEnabled);
        Assert.False(store.Presentation.Targets.FootEnabled);
        AssertReadOnly(handler);
    }

    [Fact]
    public async Task FailureBeforeTheKnownBoundary_DoesNotDiscardStillValidData()
    {
        DateTimeOffset now = At(10, 49, 59);
        var time = new FixedTimeProvider(now);
        ClassClockStatus status = StatusAt(now);
        var fail = false;
        var handler = new RecordingHandler(_ => fail ? Failure() : Json(status));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var store = new ClassroomClockStore(http, time);
        await using var _store = store;
        await store.RefreshAsync();
        var first = store.Presentation;

        now = At(10, 49, 59, 800);
        time.Now = now;
        fail = true;
        await store.RefreshAsync("poll");

        Assert.Same(first, store.Presentation);
        AssertReadOnly(handler);
    }

    [Fact]
    public async Task PollDuringABell_KeepsTheSameRingAliveWithoutAnotherOne()
    {
        DateTimeOffset now = At(10, 49, 59);
        ClassClockStatus Current() => StatusAt(now);
        var (store, time, handler, _) = Build(now, Current);
        await using var _store = store;
        await store.RefreshAsync();
        var boundary = store.Presentation!.NextBoundaryMs!.Value;
        now = At(10, 50, 0, 200);
        time.Now = now;
        await store.NotifyBoundaryReachedAsync(boundary);
        var bell = store.Presentation!.Bell;

        now = At(10, 50, 1, 0);
        time.Now = now;
        await store.RefreshAsync("poll");
        Assert.Equal(bell?.StartedAtMs, store.Presentation!.Bell?.StartedAtMs);
        Assert.Equal(bell?.BoundaryMs, store.Presentation.Bell?.BoundaryMs);
        Assert.True(handler.Requests.Count >= 2);
        AssertReadOnly(handler);
    }

    [Fact]
    public async Task DeviceClockBehindServer_StillRingsAtTheRealBoundary()
    {
        var localNow = At(10, 49, 59).AddHours(-1);
        var time = new FixedTimeProvider(localNow);
        var serverNow = At(10, 49, 59);
        var handler = new RecordingHandler(_ => Json(StatusAt(serverNow)));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var store = new ClassroomClockStore(http, time);
        await using var _store = store;
        await store.RefreshAsync();
        var boundary = store.Presentation!.NextBoundaryMs!.Value;

        serverNow = At(10, 50, 0, 200);
        time.Now = serverNow.AddHours(-1);
        await store.NotifyBoundaryReachedAsync(boundary);

        Assert.Equal(ClassroomBellKinds.End, store.Presentation!.Bell?.Kind);
        Assert.Equal("下课", store.Presentation.Copy.Call);
        AssertReadOnly(handler);
    }

    [Fact]
    public async Task FailedResumeFetch_DoesNotReplayTheMissedBellOnRetry()
    {
        DateTimeOffset now = At(10, 49, 59);
        DateTimeOffset serverNow = now;
        var fail = false;
        var handler = new RecordingHandler(_ => fail ? Failure() : Json(StatusAt(serverNow)));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var time = new FixedTimeProvider(now);
        var store = new ClassroomClockStore(http, time);
        await using var _store = store;
        await store.RefreshAsync();

        await store.NotifyPageVisibleAsync(false);
        now = At(10, 50, 1);
        serverNow = now;
        time.Now = now;
        fail = true;
        await store.NotifyPageVisibleAsync(true);
        Assert.Equal(ClassroomSceneKinds.Unknown, store.Presentation!.Scene.Kind);

        fail = false;
        now = At(10, 50, 1, 400);
        serverNow = now;
        time.Now = now;
        await store.RefreshAsync("manual");
        Assert.Equal(ClassroomSceneKinds.Break, store.Presentation!.Scene.Kind);
        Assert.Null(store.Presentation.Bell);

        // The resume guard is cleared after that successful read: the next real boundary rings.
        now = At(10, 54, 59);
        serverNow = now;
        time.Now = now;
        await store.RefreshAsync("poll");
        var nextBoundary = store.Presentation!.NextBoundaryMs!.Value;
        now = At(10, 55, 0, 200);
        serverNow = now;
        time.Now = now;
        await store.NotifyBoundaryReachedAsync(nextBoundary);
        Assert.Equal(ClassroomBellKinds.Start, store.Presentation!.Bell?.Kind);
    }

    [Fact]
    public async Task PersistentFailureInTheTimerLoop_DoesNotSpin()
    {
        // U6 integration regression: a manual failure may wake the loop from a long sleep, but a
        // failing timer refresh must respect the retry delay instead of immediately reawakening
        // itself forever (which used to starve MainLayout's bUnit tests and would spin in a real
        // offline tab). The timer loop should issue only its initial request within this window.
        var time = new FixedTimeProvider(At(10, 20));
        var handler = new RecordingHandler(_ => Failure());
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var store = new ClassroomClockStore(http, time);

        store.EnsureStarted();
        await Task.Delay(150);

        Assert.InRange(handler.Requests.Count, 1, 3);
        Assert.NotNull(store.Error);
        AssertReadOnly(handler);
    }
}
