// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Client.Components.Classroom;

/// <summary>
/// The single scoped clock facade for the finalized classroom UI. It reads D7's read-only
/// <c>/api/class-clock/status</c>, schedules a refresh at D7's nextBoundary (never computes a
/// schedule itself), and refreshes again when the browser returns to the foreground. It only
/// issues GET requests and has no feedback/write code path.
/// </summary>
public sealed class ClassroomClockStore : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _loopSignal = new(0, 1);
    private readonly HashSet<long> _notifiedBoundaries = [];
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private ClassClockStatus? _status;
    private ClassroomBellData? _bell;
    private ClassroomPresentation? _presentation;
    private bool _pageVisible = true;
    private bool _suppressNextBell;
    private bool _hasLoaded;
    private bool _lastFetchFailed;
    private bool _disposed;
    private long _revision;
    private long _lastManualBoundaryTicks;
    private DateTimeOffset _lastManualBoundaryAt;
    private DateTimeOffset _lastFetchAt;
    private TimeSpan _serverClockOffset;

    public ClassroomClockStore(HttpClient http, TimeProvider time)
    {
        _http = http;
        _time = time;
    }

    public event Action? Changed;

    public ClassroomPresentation? Presentation => _presentation;
    /// <summary>The last authoritative status received from /api/class-clock/status. The shell,
    /// timetable and detail all read this one instance instead of polling their own clock.</summary>
    public ClassClockStatus? Status => _status;
    /// <summary>Server-anchored display time. It advances from the received asOf instant by the
    /// local monotonic elapsed time and never accumulates schedule minutes or writes records.</summary>
    public DateTimeOffset Now
    {
        get
        {
            if (_status is null || _lastFetchAt == default) return _time.GetUtcNow();
            var elapsed = _time.GetUtcNow() - _lastFetchAt;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return _status.AsOf + elapsed;
        }
    }
    public bool IsLoading { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Starts the single refresh loop; safe to call more than once.</summary>
    public void EnsureStarted()
    {
        if (_disposed || _loopTask is not null) return;
        _loopCts = new CancellationTokenSource();
        _loopTask = LoopAsync(_loopCts.Token);
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        var delay = TimeSpan.Zero;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (delay > TimeSpan.Zero)
                    await _loopSignal.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested) break;
                await RefreshAsync("timer", cancellationToken).ConfigureAwait(false);
                delay = ComputeDelay();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the scoped service is disposed (logout/reload).
        }
    }

    private TimeSpan ComputeDelay()
    {
        var now = ServerNow(_time.GetUtcNow());
        if (_lastFetchFailed)
        {
            // If a known boundary is close, retry around it before the generic backoff; a
            // transient failure must not delay the automatic class switch by a full 15 s.
            if (_status is { Validity: SnapshotValidity.Valid, NextBoundary: { } failedBoundary })
            {
                var toBoundary = failedBoundary - now;
                if (toBoundary > TimeSpan.Zero)
                {
                    var retry = Math.Clamp(toBoundary.TotalMilliseconds + 350, 1_000, 15_000);
                    return TimeSpan.FromMilliseconds(retry);
                }
                return TimeSpan.FromSeconds(5);
            }
            return TimeSpan.FromSeconds(15);
        }
        if (_status is { Validity: SnapshotValidity.Valid, NextBoundary: { } boundary })
        {
            var delta = boundary - now;
            if (delta > TimeSpan.Zero)
            {
                // Wake just after the absolute boundary, never before it. A periodic safety read
                // also notices server-side timetable replacements without waiting for the boundary.
                var ms = Math.Min(60_000, Math.Max(1_000, delta.TotalMilliseconds + 350));
                return TimeSpan.FromMilliseconds(ms);
            }
            return TimeSpan.FromSeconds(1);
        }
        return TimeSpan.FromSeconds(60);
    }

    public Task RefreshAsync(string reason = "manual") => RefreshAsync(reason, CancellationToken.None);

    /// <summary>Refresh after a timetable/host mutation. A schedule edit is not a clock boundary,
    /// so the next response must never be turned into a reappearing in-app bell.</summary>
    public Task RefreshFromHostAsync()
    {
        _suppressNextBell = true;
        return RefreshAsync("host");
    }

    private async Task RefreshAsync(string reason, CancellationToken cancellationToken, bool fromBoundarySignal = false)
    {
        if (_disposed) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RefreshCoreAsync(reason, fromBoundarySignal, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshCoreAsync(string reason, bool fromBoundarySignal, CancellationToken cancellationToken)
    {
        var firstLoad = !_hasLoaded;
        var wasResumed = _suppressNextBell;
        IsLoading = firstLoad;
        try
        {
            var requestStarted = _time.GetUtcNow();
            var fetched = await _http.GetFromJsonAsync<ClassClockStatus>(
                "api/class-clock/status", cancellationToken).ConfigureAwait(false);
            if (fetched is null) throw new InvalidOperationException("Empty classroom status response.");
            var received = _time.GetUtcNow();
            // Align boundary decisions and retry scheduling to D7's absolute clock, not the
            // device wall clock. The midpoint subtraction removes half of the request RTT.
            var midpoint = requestStarted + TimeSpan.FromTicks((received - requestStarted).Ticks / 2);
            _serverClockOffset = fetched.AsOf.ToUniversalTime() - midpoint.ToUniversalTime();
            var serverNow = ServerNow(received);
            var previous = _status;

            ClassroomBellData? bell = null;
            if (previous is not null && !_suppressNextBell && _pageVisible)
            {
                var decisionAt = serverNow;
                if (fromBoundarySignal && previous.NextBoundary is { } knownBoundary
                    && decisionAt < knownBoundary)
                {
                    // JS reached the boundary on its server-anchored clock. The status response
                    // already reflects the new phase; an RTT-scale rounding deficit must not
                    // permanently miss the bell.
                    decisionAt = knownBoundary;
                }
                var decision = ClassroomReminderPolicy.Decide(
                    previous, fetched, decisionAt, _pageVisible, _suppressNextBell,
                    _notifiedBoundaries.ToArray());
                if (decision is not null)
                {
                    bell = new ClassroomBellData(
                        Kind: decision.Kind,
                        StartedAtMs: fetched.AsOf.ToUnixTimeMilliseconds(),
                        DurationMs: ClassroomPresentationBuilder.BellDurationMs,
                        PreviousSubject: decision.PreviousSubject,
                        FromRest: decision.FromRest,
                        BoundaryMs: decision.Boundary.ToUnixTimeMilliseconds());
                    RememberBoundary(decision.Boundary.UtcTicks);
                }
            }
            // A poll during the short ring window keeps the same ring alive; it never re-rings.
            if (bell is null && _bell is not null && !_suppressNextBell)
            {
                var elapsed = (fetched.AsOf.ToUnixTimeMilliseconds() - _bell.StartedAtMs);
                if (elapsed >= 0 && elapsed < _bell.DurationMs) bell = _bell;
            }
            _bell = bell;
            _status = fetched;
            _lastFetchAt = received;
            IsLoading = false;
            _hasLoaded = true;
            _lastFetchFailed = false;
            Error = null;
            var snap = firstLoad || wasResumed;
            _suppressNextBell = false;
            _presentation = ClassroomPresentationBuilder.Build(
                fetched, bell, ++_revision, snap, error: null, nowLocal: received);
            Changed?.Invoke();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            IsLoading = false;
            throw;
        }
        catch
        {
            IsLoading = false;
            _lastFetchFailed = true;
            Error = "暂时无法确认课堂状态";
            var failedAt = ServerNow(_time.GetUtcNow());
            var beforeKnownBoundary = _status is { Validity: SnapshotValidity.Valid, NextBoundary: { } failedBoundary }
                && failedAt < failedBoundary;
            // A transient blip before the next known boundary leaves the still-valid known status
            // in place. At/after the boundary we must not keep claiming the old class is current.
            if (beforeKnownBoundary)
            {
                // The failed refresh happened before any boundary was crossed; do not suppress a
                // genuinely upcoming bell. At/after a boundary, keep suppressing until a successful
                // read, so a retry within MaxVisibleLag cannot replay a bell missed in background.
                _suppressNextBell = false;
            }
            if (_status is { Validity: SnapshotValidity.Valid } && !wasResumed && beforeKnownBoundary)
            {
                if (!string.Equals(reason, "timer", StringComparison.Ordinal)) WakeLoop();
                return;
            }
            _presentation = ClassroomPresentationBuilder.Unavailable(
                _status, "网络不可用，正在重试", ++_revision, snap: wasResumed || firstLoad, nowLocal: failedAt);
            // A failure discovered by a manual/JS/resume refresh may wake the loop from a long
            // sleep; a failure inside the loop itself must only set the normal retry delay, or
            // a persistently unavailable status endpoint would spin this loop at full speed.
            if (!string.Equals(reason, "timer", StringComparison.Ordinal)) WakeLoop();
            Changed?.Invoke();
        }
    }

    /// <summary>Called by classroom-visual.js when the absolute nextBoundary has been reached.</summary>
    public async Task NotifyBoundaryReachedAsync(long boundaryMs)
    {
        if (_disposed || !_pageVisible) return;
        var boundary = DateTimeOffset.FromUnixTimeMilliseconds(boundaryMs).ToUniversalTime();
        if (_status?.NextBoundary is not { } known
            || Math.Abs((known.ToUniversalTime() - boundary).TotalMilliseconds) > 1500)
        {
            return;
        }
        var now = ServerNow(_time.GetUtcNow());
        if (_lastManualBoundaryTicks == boundary.UtcTicks
            && now - _lastManualBoundaryAt < TimeSpan.FromSeconds(2))
        {
            return;
        }
        _lastManualBoundaryTicks = boundary.UtcTicks;
        _lastManualBoundaryAt = now;
        await RefreshAsync("boundary", CancellationToken.None, fromBoundarySignal: true).ConfigureAwait(false);
    }

    /// <summary>Called by the visibility listener in classroom-visual.js.</summary>
    public async Task NotifyPageVisibleAsync(bool visible)
    {
        if (_disposed) return;
        if (visible == _pageVisible) return;
        _pageVisible = visible;
        if (!visible) return;
        // Returning from the background must never replay an already-expired bell. Refresh first,
        // and skip the reminder animation for that one response.
        _suppressNextBell = true;
        await RefreshAsync("resume").ConfigureAwait(false);
    }

    private void RememberBoundary(long ticks)
    {
        _notifiedBoundaries.Add(ticks);
        if (_notifiedBoundaries.Count > 16)
        {
            var remove = _notifiedBoundaries.OrderBy(value => value).Take(_notifiedBoundaries.Count - 16).ToArray();
            foreach (var value in remove) _notifiedBoundaries.Remove(value);
        }
    }

    private DateTimeOffset ServerNow(DateTimeOffset localNow) =>
        (localNow + _serverClockOffset).ToUniversalTime();

    /// <summary>
    /// Wakes the one background loop after a failure observed by a manual/JS/resume refresh so
    /// recovery is governed by the short retry delay instead of an old 60-second sleep.
    /// </summary>
    private void WakeLoop()
    {
        if (_disposed) return;
        try
        {
            if (_loopSignal.CurrentCount == 0) _loopSignal.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _loopCts?.Cancel();
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch { /* best effort */ }
        }
        _loopCts?.Dispose();
        _gate.Dispose();
        _loopSignal.Dispose();
    }
}
