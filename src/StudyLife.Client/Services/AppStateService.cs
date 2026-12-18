// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using Microsoft.JSInterop;
using StudyLife.Client.Models;
using StudyLife.Shared;

namespace StudyLife.Client.Services;

/// <summary>Result of <see cref="AppStateService.SaveSessionAsync"/> - lets a caller distinguish
/// "saved" from "the server rejected it" (e.g. an overlapping session) without every call site
/// having to know the transport details.</summary>
public readonly record struct SaveSessionOutcome(bool Success, string? Error)
{
    public static readonly SaveSessionOutcome Ok = new(true, null);
    public static SaveSessionOutcome Failed(string error) => new(false, error);
}

public class AppStateService : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly IJSRuntime _jsRuntime;
    private readonly ILogger<AppStateService> _logger;
    private readonly SessionTokenStore _sessionTokenStore;
    private UserSettings? _settingsCache;
    private string _settingsHash = "";
    private List<StudySession>? _sessionsCache;
    // Bumped on every invalidation of _sessionsCache. A fetch that was already on the wire when a
    // save/delete invalidated the cache compares it after its awaits: its answer predates the
    // change, so it must neither be cached nor handed out as current.
    private int _sessionsGeneration;
    private string _sessionsHash = "";
    private List<CourseDto>? _coursesCache;
    /// <summary>Program id that _coursesCache is valid for (null = built-in program).</summary>
    private int? _coursesCacheProgramId;
    private Dictionary<string, int>? _groupQuotasCache;
    private int? _groupQuotasCacheProgramId;
    private Timer? _refreshTimer;

    // ── Offline write queue ──────────────────────────────────────────────────
    // If a write fails with an exception (typically: offline), it gets
    // enqueued here, persisted to localStorage, and replayed in original order
    // on the next poll. Non-success responses (e.g. 400 due to
    // EndTime <= StartTime) are deliberately NOT enqueued on the initial attempt -
    // those would keep failing forever on replay. Replay itself applies the same
    // distinction to responses it gets back (see TryReplayEntryAsync): a definitive
    // rejection is discarded, but a 401/403/408/429/5xx is treated like a network
    // error - the entry is kept and replay stops, so an expired session or a
    // transient server hiccup can never drain the queue.
    //
    // Cross-tab: every tab is its own WASM runtime with its own in-memory copy of
    // this queue, all persisting to the SAME localStorage key. Every read-modify-
    // write (enqueue, replay) goes through MutateQueueAsync/ReplayQueueAsync, which
    // both (a) serialize with _queueGate so two operations in THIS tab can never
    // race even without lock support, and (b) acquire the Web Locks API lock
    // (index.html: studylifeLockAcquire/TryAcquire/Release) named QueueLockName so
    // OTHER tabs can't interleave either. Under that lock, the queue is always
    // re-read fresh from localStorage (never the possibly-stale in-memory copy)
    // before a mutation is applied and persisted - so tab B's write is applied on
    // top of whatever tab A already persisted, instead of clobbering it, and only
    // one tab ever replays (and POSTs) the queue per cycle. If navigator.locks
    // doesn't exist (exotic WebView), the JS helper returns handle 0 and this
    // degrades to today's single-tab-only behavior automatically.
    // "studylife-write-queue" is now a BASE name only (audit S7): the actual localStorage key is
    // namespaced per account (GetQueueStorageKeyAsync, below the offline-read-cache section) so
    // two different users on the same shared browser never share (or clobber) each other's
    // offline write queue. QueueLockName deliberately stays UN-namespaced/global - see
    // GetQueueStorageKeyAsync's own comment for why that's still correct.
    private const string QueueStorageKeyBase = "studylife-write-queue";
    private const string QueueLockName = "studylife-write-queue-lock";
    private const string TypeSaveSession = "saveSession";
    private const string TypeDeleteSession = "deleteSession";
    private const string TypeDeleteSeries = "deleteSeries";
    private const string TypeSaveSettings = "saveSettings";
    private const string TypeSaveNote = "saveNote";
    private const string TypeDeleteNote = "deleteNote";
    private const string TypeSaveCourseGoal = "saveCourseGoal";
    private List<QueuedWrite> _writeQueue = new();
    private bool _queueLoaded;
    private bool _replaying;
    // Serializes queue read-modify-write within THIS tab (MutateQueueAsync,
    // ReplayQueueAsync) - in addition to, not instead of, the cross-tab Web Locks
    // API lock, since that lock degrades to a no-op when navigator.locks is
    // unavailable.
    private readonly SemaphoreSlim _queueGate = new(1, 1);

    private sealed record QueuedWrite
    {
        public string Type { get; init; } = "";
        /// <summary>Serialized DTO (saveSession/saveSettings), Id as string (deleteSession), or DeleteSeriesPayload JSON (deleteSeries).</summary>
        public string Payload { get; init; } = "";
        public DateTime QueuedAt { get; init; }
    }

    private sealed record DeleteSeriesPayload(string GroupId, DateTime? FromDate);

    // ── Offline read cache ───────────────────────────────────────────────────
    // Last successful server state of settings/sessions/courses in localStorage,
    // so a cold start with no signal doesn't end up with empty lists. IMPORTANT: it's read
    // EXCLUSIVELY in the catch of a genuine server attempt (actually offline) -
    // when online, the server always has the last word, there is no cache-first path.
    // "-v2" suffix (2026-07-21): bug found live - this cache has no invalidation on logout
    // (SessionTokenStore.ClearAsync only clears the auth token) and no staleness check, so a
    // fetch that silently keeps failing (never surfaced anywhere - the catch below logs nothing)
    // pins the UI to a frozen snapshot indefinitely, surviving app restarts and re-logins.
    // Confirmed live: the stats heatmap stayed frozen on a specific day's data on the native app
    // even after a full re-login, while a direct authenticated curl against the same endpoint
    // returned correct, current data - the server was never the problem. The version bump
    // orphans every existing cache entry so all installs get exactly one forced fresh fetch;
    // the underlying "why did it keep failing" is deliberately not chased further here, since it
    // no longer matters once the cache can't wedge itself into permanent staleness.
    //
    // Per-account namespacing (audit S7, 2026-08-26): the "-v2" fix above stopped the cache from
    // going permanently stale, but never addressed WHOSE data it holds - on a shared browser,
    // SessionTokenStore.ClearAsync (still only clearing the token even after -v2) let user B log
    // in and, if B's very first app load happened to be offline, cold-start straight into user
    // A's still-present cached settings/sessions/courses/notes/etc. Fix: EVERY cache key AND the
    // write queue key (QueueStorageKeyBase) is now suffixed with ":{namespace}", where
    // {namespace} is the CURRENT account's AuthUserId - see EnsureNamespaceAsync/
    // ResolveNamespaceAsync below for how that's resolved (crucially, from a LOCALLY persisted
    // marker FIRST, so this still works before any server round trip completes - offline cold
    // start must keep working). SessionTokenStore.OnLoggedOutAsync (wired in the constructor)
    // now also purges every cache/queue key AND the marker on logout, so the common case (a clean
    // logout, then a different user logs in) never leaves anything behind to namespace around in
    // the first place - the namespacing is defense-in-depth for the cases where that purge either
    // didn't run (process crash, browser closed without an explicit logout) or raced a reload
    // (see SessionTokenStore.NotifySessionInvalidated). Trade-off, deliberately accepted: logout
    // purges ALL cached data (every account's, not just the outgoing one) rather than tracking
    // per-account retention - simplest correct behavior, and the cost is just re-fetching once on
    // the NEXT login (already the existing "-v2 forces one fresh fetch" cost, just retriggered by
    // an event instead of a version bump). A same-user relogin therefore also starts cold - also
    // accepted, for the same reason.
    private const string ReadCacheKeySettings = "studylife-cache-settings-v2";
    private const string ReadCacheKeySessions = "studylife-cache-sessions-v2";
    private const string ReadCacheKeyCourses = "studylife-cache-courses-v2";
    /// <summary>Marker of the account whose namespace the caches above currently belong to -
    /// itself NOT namespaced (there's only ever one "current" value). Not sensitive (a bare
    /// integer AuthUserId), safe to keep in localStorage in the clear. See ResolveNamespaceAsync
    /// for how a mismatch against the server's actual current user is detected and reconciled.</summary>
    private const string UserIdMarkerKey = "studylife-current-user-id";
    /// <summary>Common prefix shared by every namespaced read-cache key (the three constants
    /// above AND GetJsonCachedAsync's per-URL keys AND callers like Notes.razor's own
    /// NotesReadCacheKey) - lets PurgeCachesAndQueueAsync sweep all of them in one localStorage
    /// pass without needing to know the full set of keys that happen to exist.</summary>
    private const string CacheKeyPrefix = "studylife-cache-";

    private sealed record CachedCourses(int? ProgramId, List<CourseDto> Courses);

    // ── Per-account cache namespace resolution (audit S7) ────────────────────────────────────
    // Memoized exactly like _settingsFetchInFlight further below: the FIRST cache-touching call
    // this AppStateService instance ever makes triggers ResolveNamespaceAsync once; every later
    // call (from any page, any concurrently-racing caller) just awaits the same already-resolved
    // (or already in-flight) value - so this never costs more than one extra request per app
    // cold start, no matter how many pages/components touch the cache concurrently at startup.
    private string? _cacheNamespace;
    private Task<string>? _namespaceResolveTask;
    private IJSObjectReference? _cachePurgeModule;

    private Task<string> EnsureNamespaceAsync()
    {
        if (_cacheNamespace != null) return Task.FromResult(_cacheNamespace);
        return _namespaceResolveTask ??= ResolveNamespaceAsync();
    }

    /// <summary>
    /// Resolves (and memoizes) which account's cache namespace this AppStateService instance
    /// should read/write. Two layers, in order:
    ///   1. The LOCAL marker (UserIdMarkerKey) - a plain localStorage read, no network. This
    ///      alone is enough to pick a namespace before any server round trip completes, which is
    ///      the hard constraint here: the offline-cold-start read cache must keep working with no
    ///      connectivity at all.
    ///   2. account-info (via FetchAccountInfoAsync, also used by GetIsOwnerAsync - see that
    ///      method) - the AUTHORITATIVE current user id, when reachable. If it disagrees with the
    ///      local marker, a DIFFERENT account was active on this browser before: purge every
    ///      existing cache/queue key (PurgeCachesAndQueueAsync) before adopting the new
    ///      namespace, so a later offline cold start can never resurrect the previous account's
    ///      data under the new one's key by accident. A marker that's simply ABSENT (fresh
    ///      install, or right after a logout purge) is treated as "nothing to purge", not a
    ///      mismatch - purging an already-empty cache on every fresh install would just be wasted
    ///      work.
    /// Offline (account-info unreachable): falls back to the local marker as-is, or the fixed
    /// "anon" bucket if there isn't one yet (see the class comment above for the narrow residual
    /// risk that last fallback carries, and why it's accepted).
    /// </summary>
    private async Task<string> ResolveNamespaceAsync()
    {
        string? marker = null;
        try { marker = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", UserIdMarkerKey); }
        catch { /* localStorage not available */ }

        var info = await FetchAccountInfoAsync();
        if (info != null)
        {
            var userId = info.UserId.ToString();
            if (marker != null && marker != userId)
                await PurgeCachesAndQueueAsync(); // a different account's leftovers - wipe before adopting the new namespace
            if (marker != userId)
            {
                try { await _jsRuntime.InvokeVoidAsync("localStorage.setItem", UserIdMarkerKey, userId); }
                catch { /* best effort */ }
            }
            marker = userId;
        }

        _cacheNamespace = marker ?? "anon";
        return _cacheNamespace;
    }

    /// <summary>Namespaced write-queue storage key (S7) - queue entries are account-scoped for
    /// the same reason the read caches are (see the class comment on ReadCacheKeySettings).
    /// QueueLockName (Web Locks cross-tab coordination) deliberately stays UN-namespaced/global:
    /// two tabs on DIFFERENT accounts sharing one lock name just means slightly less parallelism
    /// (tab B waits for tab A's turn even though they touch different storage keys) - never a
    /// correctness problem, since MutateQueueAsync/ReplayQueueAsync always re-read the queue
    /// fresh under the lock anyway.</summary>
    private async Task<string> GetQueueStorageKeyAsync() => $"{QueueStorageKeyBase}:{await EnsureNamespaceAsync()}";

    /// <summary>Wipes every namespaced read-cache key (ALL accounts' - see the class comment on
    /// ReadCacheKeySettings for why "all" instead of "just one") and the write queue, via a
    /// single enumerate-and-remove pass in JS (cachepurge.js - there is no way to enumerate
    /// localStorage keys through the plain getItem/setItem/removeItem calls used everywhere else
    /// in this file). Deliberately does NOT touch UserIdMarkerKey - callers that need the marker
    /// gone too (logout, see PurgeOnLogoutAsync) remove it themselves right after. Best-effort: a
    /// failure here just means the previous account's stale cache lives on - no worse than before
    /// this fix, never a hard error for the caller.</summary>
    private async Task PurgeCachesAndQueueAsync()
    {
        try
        {
            _cachePurgeModule ??= await _jsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/cachepurge.js");
            await _cachePurgeModule.InvokeVoidAsync("removeKeysWithPrefixes", new[] { CacheKeyPrefix, QueueStorageKeyBase });
        }
        catch { /* best effort - see above */ }
    }

    /// <summary>SessionTokenStore.OnLoggedOutAsync hook (wired in the constructor): purges every
    /// cache/queue key AND the account marker itself, so the very NEXT ResolveNamespaceAsync (for
    /// whoever logs in next) starts from "nothing to purge" instead of immediately detecting a
    /// mismatch and purging again - same end state, this just makes it happen at logout time
    /// instead of at the next login's first cache touch.</summary>
    private async Task PurgeOnLogoutAsync()
    {
        InvalidateHistoryMemo();
        StopChangeStream();
        await RaiseSignedOutAsync();
        await PurgeCachesAndQueueAsync();
        // D4/D6: clear the native reminder plan even when logout happens while offline. The
        // helper is absent in a plain browser page; failure is non-blocking for the existing logout.
        try { await _jsRuntime.InvokeVoidAsync("StudyOSReminderSync.notifySessionEnded"); }
        catch { /* best effort */ }
        try { await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", UserIdMarkerKey); }
        catch { /* best effort */ }
    }

    /// <summary>Raised (and awaited, before the logout reload can discard this WASM instance) when the
    /// session ends - TelemetryService removes its device-side state on it. Subscribers must not throw.</summary>
    public event Func<Task>? SignedOut;

    private async Task RaiseSignedOutAsync()
    {
        if (SignedOut is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Func<Task>>())
        {
            try { await handler(); }
            catch { /* best effort - a failing subscriber must not block the logout purge */ }
        }
    }

    /// <summary>Public so pages with their own data management (e.g. Notes.razor) can
    /// also use the same offline read cache mechanism - same rule applies there:
    /// read ONLY in the error path of a genuine server attempt. `key` is namespaced per-account
    /// (S7) before it ever touches localStorage - existing callers pass the same bare key they
    /// always have, no call-site changes needed.</summary>
    public async Task StoreReadCacheAsync(string key, object payload)
    {
        try
        {
            var namespacedKey = $"{key}:{await EnsureNamespaceAsync()}";
            await _jsRuntime.InvokeVoidAsync("localStorage.setItem", namespacedKey, JsonSerializer.Serialize(payload));
        }
        catch { /* localStorage not available - cache is purely a nice-to-have */ }
    }

    public async Task<T?> LoadReadCacheAsync<T>(string key) where T : class
    {
        try
        {
            var namespacedKey = $"{key}:{await EnsureNamespaceAsync()}";
            var json = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", namespacedKey);
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json);
        }
        catch { return null; }
    }

    /// <summary>
    /// GET with an offline read cache for pages' own loading fetches (dashboard history,
    /// course goals, notes on the stats page, etc.): network first, success gets cached
    /// under the URL, the cache is read ONLY in the error path. This means a page offline
    /// no longer throws an exception into the error boundary ("failed to load"), but instead
    /// shows the last server state - null only if there's no cache either.
    /// "-v2" suffix: see the ReadCacheKeySettings/Sessions/Courses comment above - same
    /// silent-staleness bug applied here too, since every GetJsonCachedAsync caller shares this
    /// exact mechanism. The exception is now logged (it previously wasn't, anywhere) so a
    /// persistently failing fetch is diagnosable going forward instead of just silently serving
    /// old data forever. StoreReadCacheAsync/LoadReadCacheAsync additionally namespace this key
    /// per-account (S7) before it touches localStorage.
    /// </summary>
    /// <summary>
    /// Session history windows (GET api/sessions/history), memoized per (days, onlyCompleted).
    /// Index, Stats, Planner, Report and Wrapped each fetched their own windows through
    /// GetJsonCachedAsync on every navigation - the dashboard alone asked for ten years of
    /// history twice per visit (2026-09 audit L5). History depends on nothing but the sessions,
    /// so the memo is dropped exactly when the sessions change (poll, server-sent change event,
    /// any local write) - never a stale read after a write - plus a safety TTL. Faulted fetches
    /// are not memoized, so a transient error is retried on the next call.
    /// </summary>
    public Task<List<StudySessionDto>?> GetHistoryAsync(int days, bool onlyCompleted = true)
    {
        var url = $"api/sessions/history?days={days}" + (onlyCompleted ? "" : "&onlyCompleted=false");
        if (_historyMemo.TryGetValue(url, out var entry)
            && DateTime.UtcNow - entry.FetchedAt < HistoryMemoTtl
            && !entry.Task.IsFaulted && !entry.Task.IsCanceled)
        {
            return entry.Task;
        }
        var task = GetJsonCachedAsync<List<StudySessionDto>>(url);
        _historyMemo[url] = (task, DateTime.UtcNow);
        return task;
    }

    private static readonly TimeSpan HistoryMemoTtl = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, (Task<List<StudySessionDto>?> Task, DateTime FetchedAt)> _historyMemo = new();

    private void InvalidateHistoryMemo() => _historyMemo.Clear();

    private void InvalidateSessionsCache()
    {
        _sessionsCache = null;
        _sessionsGeneration++;
    }

    public async Task<T?> GetJsonCachedAsync<T>(string url) where T : class
    {
        var cacheKey = "studylife-cache-v2:" + url;
        try
        {
            var result = await _http.GetFromJsonAsync<T>(url, StudyLifeJson.Options);
            if (result != null) await StoreReadCacheAsync(cacheKey, result);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetJsonCachedAsync failed for {Url}, falling back to the local cache", url);
            return await LoadReadCacheAsync<T>(cacheKey);
        }
    }

    public event Action? OnChange;
    public event Action? OnSessionsChanged;
    public event Action? OnSettingsChanged;
    /// <summary>Fires on every change to the offline write queue (for a future "not synced" badge).</summary>
    public event Action? OnPendingWritesChanged;

    public int PendingWriteCount => _writeQueue.Count;

    /// <summary>Like PendingWriteCount, but loads the queue from localStorage first if needed -
    /// for the sync badge at app start (before the first poll the counter would otherwise be 0,
    /// even though entries from the last offline session are still waiting).</summary>
    public async Task<int> GetPendingWriteCountAsync()
    {
        await EnsureQueueLoadedAsync();
        return _writeQueue.Count;
    }

    /// <summary>The "may the AI features send data?" question and its dialog state. Composition,
    /// not a DI registration: see <see cref="AiConsentState"/> for why the native apps need it this way.</summary>
    public AiConsentState AiConsent { get; }

    /// <summary>The API calls and local clean-up behind "Delete account" (Setup). Composition for the
    /// same reason as <see cref="AiConsent"/>.</summary>
    public AccountDeletionState AccountDeletion { get; }

    /// <summary>The API calls behind the password card (Setup).
    /// Composition for the same reason as <see cref="AiConsent"/>.</summary>
    public PasswordSignInState PasswordSignIn { get; }

    /// <summary>The "confirm it's you" step in front of the guarded account and backup actions
    /// (StepUpDialog). Composition for the same reason as <see cref="AiConsent"/>.</summary>
    public StepUpState StepUp { get; }

    private readonly TimeProvider _clock;

    /// <param name="clock">The UI's clock (ClockExtensions) for "active"/"upcoming" session decisions. Optional, so a host or test that
    /// registers no TimeProvider gets the system clock.</param>
    public AppStateService(HttpClient http, IJSRuntime jsRuntime, ILogger<AppStateService> logger, SessionTokenStore sessionTokenStore,
        TimeProvider? clock = null)
    {
        _http = http;
        _clock = clock ?? TimeProvider.System;
        AiConsent = new AiConsentState(http);
        AccountDeletion = new AccountDeletionState(http, sessionTokenStore);
        PasswordSignIn = new PasswordSignInState(http);
        StepUp = new StepUpState(http);
        _jsRuntime = jsRuntime;
        _logger = logger;
        _sessionTokenStore = sessionTokenStore;
        // Composition, not DI (S7): SessionTokenStore already can't depend back on
        // AppStateService, so this is how both logout paths (ClearAsync, NotifySessionInvalidated)
        // reach the cache purge - see the OnLoggedOutAsync doc comment on SessionTokenStore.
        _sessionTokenStore.OnLoggedOutAsync = PurgeOnLogoutAsync;
        _refreshTimer = new Timer(async _ => await PollAsync(), null,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        // Push half of the cross-client sync (see EventsController): the server tells this
        // client WHEN to refetch, the 30s poll above stays as the fallback (and costs almost
        // nothing now that unchanged responses are 304s). Started as soon as a token exists -
        // now (web: Program.cs initialised the store before anything else) or later (native app:
        // AppRoot initialises the store after this service was constructed, logins on either
        // host). A constructor-only check silently left the app without a stream.
        _sessionTokenStore.OnTokenAvailable += StartChangeStream;
        StartChangeStream();
    }

    private CancellationTokenSource? _changeStreamCts;

    /// <summary>
    /// Server-sent change events (GET api/events), read in C# through the same HttpClient as
    /// every other call. This used to be a JS fetch in interop.js; it moved here because (1) the
    /// native app never started it - the token was not loaded yet when this service was
    /// constructed - and (2) a JS fetch from the app's WebView origin (app://...) to the server
    /// would be cross-origin and the server has no CORS, whereas the .NET HttpClient in the
    /// app is a native handler and SessionHandler attaches the token on both hosts. On WASM the
    /// request opts into response streaming so events arrive as they are written.
    /// Semantics kept from the JS version: 401/403 end the stream for good (no session), six
    /// consecutive failures without a connection fall back to the 30 s poll, otherwise reconnect
    /// with exponential backoff (2 s .. 60 s), lifecycle events feed the client telemetry.
    /// </summary>
    private void StartChangeStream()
    {
        if (_disposed || string.IsNullOrEmpty(_sessionTokenStore.Token) || _changeStreamCts != null) return;
        var cts = new CancellationTokenSource();
        _changeStreamCts = cts;
        _ = RunChangeStreamAsync(cts.Token);
    }

    private void StopChangeStream()
    {
        var cts = _changeStreamCts;
        _changeStreamCts = null;
        try { cts?.Cancel(); } catch { /* already disposed */ }
        cts?.Dispose();
    }

    private async Task RunChangeStreamAsync(CancellationToken cancellationToken)
    {
        var backoffMs = 2000;
        var failuresWithoutConnection = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var attempt = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "api/events?v=2");
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
                request.SetBrowserResponseStreamingEnabled(true);
                request.SetBrowserRequestCache(BrowserRequestCache.NoStore);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return;
                response.EnsureSuccessStatusCode();
                failuresWithoutConnection = 0;
                backoffMs = 2000;
                _streamConnected = true;
                OnSseLifecycle("connected", attempt.Elapsed.TotalMilliseconds);
                // Back online: push our queued offline writes before reconciling with the
                // server's counters in the connect frame, so our own changes are not "missed".
                _ = ReplayQueueAsync();

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream);
                string? data = null;
                // Heartbeat watchdog: the server writes a frame at least every 25 s. A half-open
                // connection (network switch, sleeping phone) never errors on read, it just goes
                // silent - so a read that sees nothing for 75 s is treated as a dead stream and
                // the loop reconnects instead of waiting forever.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                while (true)
                {
                    idle.CancelAfter(HeartbeatTimeout);
                    var line = await reader.ReadLineAsync(idle.Token);
                    if (line is null) break;
                    if (line.Length == 0)
                    {
                        // Blank line terminates a frame. v=2 frames ("state" on connect and every
                        // heartbeat, "change" after a write) all carry the version counters, so
                        // one handler covers them; comment lines (": ...") have no data.
                        if (data != null) { var payload = data; data = null; _ = OnServerStateAsync(payload); }
                        continue;
                    }
                    if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _streamConnected = false;
                return;
            }
            catch
            {
                // Six failures without a single connection: report once that the timer poll is
                // carrying the sync (telemetry), but keep trying at the 60 s cap - a host that is
                // offline for an hour must come back to push updates on its own.
                if (++failuresWithoutConnection == 6)
                    OnSseLifecycle("fallback_poll", attempt.Elapsed.TotalMilliseconds);
            }
            _streamConnected = false;
            if (cancellationToken.IsCancellationRequested) return;
            OnSseLifecycle("reconnect", backoffMs);
            try { await Task.Delay(backoffMs, cancellationToken); } catch (OperationCanceledException) { return; }
            backoffMs = Math.Min(backoffMs * 2, 60000);
        }
    }

    /// <summary>Called by RunChangeStreamAsync for every server-sent change event. Runs the same
    /// PollAsync the timer uses, so the refetch, hash comparison and change events are one code
    /// path; concurrent events collapse into at most one follow-up poll.</summary>
    public Task OnServerChange(string kind) => RefreshCoalescedAsync(sessions: true, settings: true);

    /// <summary>Shape of a v=2 frame from GET api/events (see EventsController.StateJsonAsync).
    /// Seq is the per-user "anything changed" counter (ChangeBroadcastFilter), the two versions
    /// are the sessions/settings cache counters.</summary>
    private sealed record ChangeStateFrame(string? Kind, int Seq, int HistoryVersion, int SettingsVersion);

    /// <summary>
    /// Raised for every change the server reports that is not sessions or settings (those have
    /// their own events): the argument is the route kind ("notes", "coursegoals",
    /// "sessiontemplates", ...) or null when the change sequence moved while we were not
    /// listening and the kind is unknown - pages then refetch what they show. Also raised for
    /// kinds this client has never heard of, so a new server feature is live-updated without
    /// a client change.
    /// </summary>
    public event Action<string?>? OnServerChanged;
    private int? _knownSeq;

    // The last version counters this client reconciled against. Null until the first frame:
    // the pages load fresh data on their own at startup, so the first frame only records where
    // we stand; from then on every frame (heartbeat, change, or the connect frame after a
    // reconnect) is compared and only what actually changed is refetched.
    private int? _knownHistoryVersion;
    private int? _knownSettingsVersion;
    private volatile bool _streamConnected;
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(75); // 3x the server's 25 s heartbeat

    /// <summary>True while the change stream has an open connection. TelemetryService reads it once
    /// when it subscribes: on a fast network the stream connects before that service exists, so
    /// the "connected" lifecycle event would otherwise be lost (observed on iOS, 2026-09).</summary>
    public bool ChangeStreamConnected => _streamConnected;

    /// <summary>Handles one v=2 frame: refetch sessions and/or settings only when the server's
    /// counter moved past what we last saw. Falls back to the plain refetch for a frame that is
    /// not JSON (a v=1 server, e.g. during a rolling deployment).</summary>
    internal async Task OnServerStateAsync(string payload)
    {
        ChangeStateFrame? frame = null;
        try { frame = JsonSerializer.Deserialize<ChangeStateFrame>(payload, StudyLifeJson.Options); }
        catch { /* not a v=2 frame */ }
        if (frame is null) { await OnServerChange(payload); return; }

        var first = _knownSeq is null;
        var sessionsMoved = _knownHistoryVersion != frame.HistoryVersion;
        var settingsMoved = _knownSettingsVersion != frame.SettingsVersion;
        var seqMoved = _knownSeq != frame.Seq;
        _knownHistoryVersion = frame.HistoryVersion;
        _knownSettingsVersion = frame.SettingsVersion;
        _knownSeq = frame.Seq;
        // The generic sequence is not the only signal: AI writes create sessions through
        // /api/ai, whose route is excluded from ChangeBroadcastFilter, but SessionService still
        // bumps the history version. A sessions/settings version change must refresh even when
        // seq did not move; otherwise the new timetable stays invisible until a hard reload.
        if (first || (!sessionsMoved && !settingsMoved && !seqMoved)) return;

        // A change frame names what changed; a connect/heartbeat frame whose sequence moved
        // without a kind means we missed events (reconnect, lost frame): refresh the two caches
        // whose counters moved and tell the pages "something else changed" so they refetch.
        var kind = frame.Kind;
        if (sessionsMoved || settingsMoved)
            await RefreshCoalescedAsync(sessionsMoved, settingsMoved);

        // A "sessions"/"settings" frame whose counter moved is fully handled by the refresh above
        // (OnSessionsChanged/OnSettingsChanged fire from there). The same kinds WITHOUT a moved
        // counter mean a write under that route that the cache counters do not cover - an API
        // key generated under api/settings, for instance - so the pages showing such data (the
        // setup cards) still need to hear about it.
        var coveredByCounter = (kind == "sessions" && sessionsMoved) || (kind == "settings" && settingsMoved);
        if (kind is not null && !coveredByCounter)
        {
            if (IsOwnRecentWrite(kind)) return; // our own write, the page already applied it
            OnServerChanged?.Invoke(kind);
            NotifyStateChanged();
        }
        else if (kind is null && !sessionsMoved && !settingsMoved)
        {
            OnServerChanged?.Invoke(null);
            NotifyStateChanged();
        }
    }

    // Coalescing instead of dropping: a frame that arrives while a refresh is running marks the
    // refresh dirty and it runs once more, so two writes a few hundred milliseconds apart never
    // lose the second one (the previous Interlocked guard simply discarded it).
    private bool _refreshDirtySessions, _refreshDirtySettings;

    private async Task RefreshCoalescedAsync(bool sessions, bool settings)
    {
        _refreshDirtySessions |= sessions;
        _refreshDirtySettings |= settings;
        if (Interlocked.Exchange(ref _pushPollPending, 1) == 1) return;
        try
        {
            while (_refreshDirtySessions || _refreshDirtySettings)
            {
                var s = _refreshDirtySessions; var t = _refreshDirtySettings;
                _refreshDirtySessions = _refreshDirtySettings = false;
                await RefreshAsync(refreshSessions: s, refreshSettings: t);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pushPollPending, 0);
        }
    }

    /// <summary>Force the shared sessions cache to re-read the server after a write performed
    /// outside this client's SaveSessionAsync (an AI schedule apply or rollback). Bypassing this
    /// method left the calendar showing the pre-apply list until the page was hard-reloaded.</summary>
    public async Task RefreshSessionsFromServerAsync()
    {
        InvalidateSessionsCache();
        // Await the actual fetch so callers (the AI apply/rollback card) know the cache is fresh
        // before they finish the operation. A concurrent SSE refresh is harmless: both compare
        // content hashes and the later one wins.
        await RefreshAsync(refreshSessions: true, refreshSettings: false);
    }

    // Own writes come back as change frames too (the server cannot tell which client wrote).
    // For sessions/settings the refresh is cheap and idempotent (304 or the same content), but
    // for the other kinds a page would refetch a list it just updated itself and could clobber an
    // editor mid-typing - so pages report their own writes and frames of that kind within the
    // next few seconds are treated as already applied.
    private readonly Dictionary<string, DateTime> _ownWritesUtc = new(StringComparer.Ordinal);
    private static readonly TimeSpan OwnWriteWindow = TimeSpan.FromSeconds(5);

    /// <summary>Call right after this client wrote data of the given route kind ("notes", ...).</summary>
    public void NoteOwnWrite(string kind) => _ownWritesUtc[kind] = DateTime.UtcNow;

    private bool IsOwnRecentWrite(string kind) =>
        _ownWritesUtc.TryGetValue(kind, out var at) && DateTime.UtcNow - at < OwnWriteWindow;

    /// <summary>Telemetry phase 2 (docs/ARCHITECTURE.md "Telemetry"): raised from the same
    /// change-stream reader in RunChangeStreamAsync (formerly a JS fetch in interop.js) -
    /// TelemetryService subscribes to this instead of AppStateService taking a dependency on it
    /// (which would risk a DI cycle, since TelemetryService itself reads settings/consent from
    /// AppStateService). Args: event kind (connected/reconnect/fallback_poll), duration ms.</summary>
    public event Action<string, double>? OnSseLifecycleEventRaised;

    public void OnSseLifecycle(string kind, double durationMs) => OnSseLifecycleEventRaised?.Invoke(kind, durationMs);

    private int _pushPollPending;

    // The 30 s timer no longer polls while the change stream is connected: the server reports
    // every write within a second and every 25 s heartbeat carries the change sequence, which is
    // the consistency check a poll used to provide (5200 conditional GETs a day, measured
    // 2026-09-04). The tick still replays the offline write queue, and without a stream (host
    // that cannot stream, or while reconnecting) it is the only sync mechanism and refreshes.
    private async Task PollAsync()
    {
        try
        {
            if (await _jsRuntime.InvokeAsync<bool>("isPageHidden")) return;
        }
        catch { /* JS interop unavailable, assume visible and proceed */ }

        await ReplayQueueAsync();

        if (_streamConnected) return;
        await RefreshCoalescedAsync(sessions: true, settings: true);
    }

    /// <summary>Refetches sessions and/or settings, updates the caches when the content hash
    /// changed and raises the change events - the body of the former PollAsync, now shared by
    /// the timer, the change stream and the version reconciliation.</summary>
    private async Task RefreshAsync(bool refreshSessions, bool refreshSettings)
    {
        var sessionsChanged = false;
        var settingsChanged = false;
        if (refreshSessions)
            try
            {
                var dtos = await _http.GetFromJsonAsync<List<StudySessionDto>>("api/sessions");
                var sessions = dtos?.Select(FromDto).ToList() ?? new List<StudySession>();
                var hash = ComputeHash(dtos ?? new List<StudySessionDto>());
                if (hash != _sessionsHash)
                {
                    _sessionsHash = hash;
                    _sessionsCache = sessions;
                    sessionsChanged = true;
                    if (dtos != null) await StoreReadCacheAsync(ReadCacheKeySessions, dtos);
                }
            }
            catch { /* ignore poll errors */ }

        if (refreshSettings)
            try
            {
                var dto = await _http.GetFromJsonAsync<UserSettingsDto>("api/settings", StudyLifeJson.Options);
                if (dto != null)
                {
                    var incomingHash = ComputeSettingsHash(dto);
                    if (incomingHash != _settingsHash)
                    {
                        var incoming = FromDto(dto);
                        _settingsHash = incomingHash;
                        _settingsCache = incoming;
                        settingsChanged = true;
                        await ApplyAccentColorAsync(incoming.AccentColor);
                        await StoreReadCacheAsync(ReadCacheKeySettings, dto);
                    }
                }
            }
            catch { /* ignore poll errors */ }

        if (sessionsChanged) { InvalidateHistoryMemo(); OnSessionsChanged?.Invoke(); }
        if (settingsChanged) OnSettingsChanged?.Invoke();
        if (sessionsChanged || settingsChanged) NotifyStateChanged();
    }

    // Structural comparison over the wire DTO (audit S4/S5), same pattern as
    // ComputeHash(List&lt;StudySessionDto&gt;) below: the previous version of this method was a
    // hand-maintained string of ~35 fields that silently stopped detecting a change whenever a
    // new settings field was added here without also being added there - proven in practice by
    // UserSettings.DefaultProgramme, which to this day isn't threaded through FromDto/ToDto at
    // all (see the comment on that field). Serializing the whole DTO instead makes that entire
    // class of bug structurally impossible: every field participates by construction.
    //
    // Version is deliberately the ONE exception, removed from the JSON before comparing: it
    // increments on EVERY successful PUT, including this same device's own save (see
    // SaveSettingsAsync) - if it were part of the compared payload, this device's OWN next poll
    // (up to 30s later) would see a "changed" hash purely because Version moved, firing
    // OnSettingsChanged/re-applying the accent color for no user-visible reason. Every other
    // field still fully participates in the comparison.
    private static string ComputeSettingsHash(UserSettingsDto dto)
    {
        var node = JsonSerializer.SerializeToNode(dto)!.AsObject();
        node.Remove(nameof(UserSettingsDto.Version));
        return node.ToJsonString();
    }

    // Serializes the full DTOs (ordered by Id) so EVERY field change is detected - a
    // hand-picked field subset here silently breaks cross-device sync for the omitted fields.
    private static string ComputeHash(List<StudySessionDto> sessions)
        => JsonSerializer.Serialize(sessions.OrderBy(s => s.Id).ToList());

    private bool _disposed;

    /// <summary>
    /// Releases everything this service owns for the lifetime of the app: the 30 s refresh timer,
    /// the server change stream (its CancellationTokenSource plus the reader loop running on it),
    /// both lazily imported JS modules, and - the part that used to be missing - the two callbacks
    /// the constructor registered on SessionTokenStore. That store outlives an individual
    /// AppStateService (the native host builds a fresh scoped provider on a relogin while keeping
    /// the singleton store), so a left-behind OnTokenAvailable handler kept every disposed
    /// instance alive and let it open a SECOND change stream on the next login - one extra SSE
    /// connection and one extra poll loop per session, none of them ever released.
    /// Idempotent (a second call does nothing) and never throws: on a tab close the JS runtime is
    /// already gone, so both module disposals stay best-effort, exactly as the accent module
    /// always was.
    /// The queue gate (a SemaphoreSlim) is deliberately NOT disposed: it holds no unmanaged handle
    /// (nothing ever touches AvailableWaitHandle), while a fire-and-forget queue replay started by
    /// the change stream may still be inside it and would get an ObjectDisposedException instead
    /// of finishing its localStorage write.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        // Unhook first, so nothing can restart the stream while it is being torn down.
        _sessionTokenStore.OnTokenAvailable -= StartChangeStream;
        // Composition hook from the constructor - only clear it while it is still ours: during a
        // relogin a newer AppStateService may already have taken it over.
        Func<Task> ownPurgeHook = PurgeOnLogoutAsync;
        if (_sessionTokenStore.OnLoggedOutAsync == ownPurgeHook)
            _sessionTokenStore.OnLoggedOutAsync = null;

        StopChangeStream();

        if (_refreshTimer != null)
        {
            await _refreshTimer.DisposeAsync();
            _refreshTimer = null;
        }
        if (_accentModule != null)
        {
            try { await _accentModule.DisposeAsync(); } catch { /* connection may already be gone (tab close) */ }
            _accentModule = null;
        }
        if (_cachePurgeModule != null)
        {
            try { await _cachePurgeModule.DisposeAsync(); } catch { /* connection may already be gone (tab close) */ }
            _cachePurgeModule = null;
        }
    }

    // ── Offline write queue: load/save/enqueue/replay ───────────────────────

    /// <summary>Lazily loads the queue from localStorage exactly once (the constructor is synchronous). Corrupt JSON → empty queue.</summary>
    private async Task EnsureQueueLoadedAsync()
    {
        if (_queueLoaded) return;
        await _queueGate.WaitAsync();
        try
        {
            if (_queueLoaded) return;
            _writeQueue = await ReadQueueFromStorageAsync();
            _queueLoaded = true;
        }
        finally { _queueGate.Release(); }
    }

    /// <summary>Reads the queue straight from localStorage, bypassing the in-memory
    /// copy - used under the cross-tab lock, where the point is to see whatever
    /// another tab may have written since this tab last loaded/persisted. Corrupt
    /// JSON → empty queue, same as EnsureQueueLoadedAsync.</summary>
    private async Task<List<QueuedWrite>> ReadQueueFromStorageAsync()
    {
        try
        {
            var key = await GetQueueStorageKeyAsync();
            var json = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", key);
            return string.IsNullOrWhiteSpace(json)
                ? new List<QueuedWrite>()
                : JsonSerializer.Deserialize<List<QueuedWrite>>(json) ?? new List<QueuedWrite>();
        }
        catch { return new List<QueuedWrite>(); /* corrupt or interop not available */ }
    }

    private async Task PersistQueueAsync()
    {
        try
        {
            var key = await GetQueueStorageKeyAsync();
            var json = JsonSerializer.Serialize(_writeQueue);
            await _jsRuntime.InvokeVoidAsync("localStorage.setItem", key, json);
        }
        catch { /* localStorage not available - queue lives in memory only, silent degradation */ }
    }

    /// <summary>Blocking cross-tab lock acquire (see index.html: studylifeLockAcquire).
    /// Returns a handle (&gt;= 1) to pass to ReleaseQueueLockAsync, or 0 if there's
    /// nothing to release - either navigator.locks doesn't exist (exotic WebView)
    /// or the wait timed out; both fall back to proceeding unguarded rather than
    /// losing or indefinitely blocking the write.</summary>
    private async Task<int> AcquireQueueLockAsync(int timeoutMs = 5000)
    {
        try { return await _jsRuntime.InvokeAsync<int>("studylifeLockAcquire", QueueLockName, timeoutMs); }
        catch { return 0; } // JS interop unavailable (e.g. prerendering) - proceed unguarded
    }

    /// <summary>Non-blocking cross-tab lock try-acquire (see index.html:
    /// studylifeLockTryAcquire), so only one tab replays per cycle. Returns a
    /// handle if acquired, 0 if navigator.locks doesn't exist (proceed unguarded),
    /// or null if another tab already holds the lock right now (caller should skip
    /// this cycle).</summary>
    private async Task<int?> TryAcquireQueueLockAsync()
    {
        try { return await _jsRuntime.InvokeAsync<int?>("studylifeLockTryAcquire", QueueLockName); }
        catch { return 0; } // JS interop unavailable - proceed unguarded, same as above
    }

    private async Task ReleaseQueueLockAsync(int handle)
    {
        if (handle == 0) return; // nothing was actually acquired
        try { await _jsRuntime.InvokeVoidAsync("studylifeLockRelease", handle); }
        catch { /* connection already gone (e.g. tab closing) - nothing left to release on our side either */ }
    }

    /// <summary>
    /// Cross-tab-safe queue mutation: serializes with same-tab callers via
    /// _queueGate, acquires the cross-tab lock, re-reads the queue FRESH from
    /// localStorage under it (not the possibly-stale in-memory copy), lets
    /// `mutate` apply its usual replacement rule to that fresh list, persists the
    /// result, and syncs the in-memory queue to match. Because `mutate` is the same
    /// self-contained rule as before (id-0 replace, per-note-id replace, settings/
    /// course-goal replace-all-for-key, ...), running it against the freshest list
    /// instead of a stale one is what stops tab B's write from clobbering tab A's:
    /// whatever A already persisted is exactly what B's mutation is applied on top
    /// of. Always fires OnPendingWritesChanged afterwards, matching every call
    /// site's previous unconditional-fire behavior.
    /// </summary>
    private async Task MutateQueueAsync(Action<List<QueuedWrite>> mutate)
    {
        await _queueGate.WaitAsync();
        try
        {
            var handle = await AcquireQueueLockAsync();
            try
            {
                var fresh = await ReadQueueFromStorageAsync();
                mutate(fresh);
                _writeQueue = fresh;
                _queueLoaded = true;
                await PersistQueueAsync();
            }
            finally { await ReleaseQueueLockAsync(handle); }
        }
        finally { _queueGate.Release(); }
        OnPendingWritesChanged?.Invoke();
    }

    private async Task EnqueueSaveSessionAsync(StudySessionDto dto)
    {
        // Known limitation: a session created offline has no server id, so a later
        // offline edit/delete of the same session can't be correlated (the queue replays
        // the create; another offline save of the same logical session would produce a
        // second POST → duplicate).
        // Cheap mitigation: for id 0, a new save replaces an already-queued id-0 entry
        // with the same StartTime+CourseId (same logical session, edited offline twice) -
        // last write wins.
        // The delete case needs no mitigation: DeleteSessionAsync only ever gets an
        // id > 0 (Calendar.razor only deletes when `_editSession?.Id > 0`), and sessions
        // created offline never even show up with id 0 in the UI, for lack of a
        // successful refetch.
        await MutateQueueAsync(queue =>
        {
            if (dto.Id == 0)
            {
                queue.RemoveAll(e =>
                {
                    if (e.Type != TypeSaveSession) return false;
                    try
                    {
                        var existing = JsonSerializer.Deserialize<StudySessionDto>(e.Payload);
                        return existing != null && existing.Id == 0
                            && existing.StartTime == dto.StartTime && existing.CourseId == dto.CourseId;
                    }
                    catch { return false; }
                });
            }
            queue.Add(new QueuedWrite
            {
                Type = TypeSaveSession,
                Payload = JsonSerializer.Serialize(dto),
                QueuedAt = DateTime.UtcNow,
            });
        });
    }

    private async Task EnqueueDeleteSessionAsync(int id)
    {
        await MutateQueueAsync(queue => queue.Add(new QueuedWrite
        {
            Type = TypeDeleteSession,
            Payload = id.ToString(),
            QueuedAt = DateTime.UtcNow,
        }));
    }

    private async Task EnqueueDeleteSeriesAsync(string groupId, DateTime? fromDate)
    {
        await MutateQueueAsync(queue => queue.Add(new QueuedWrite
        {
            Type = TypeDeleteSeries,
            Payload = JsonSerializer.Serialize(new DeleteSeriesPayload(groupId, fromDate)),
            QueuedAt = DateTime.UtcNow,
        }));
    }

    /// <summary>
    /// Offline case of note saving (Notes.razor/Focus.razor call this from their
    /// catch). Id &lt; 0 = temporary offline id of a newly created note (replay turns
    /// it into a POST); per note id, the last queued state wins.
    /// </summary>
    public async Task EnqueueNoteSaveAsync(NoteDto dto)
    {
        await MutateQueueAsync(queue =>
        {
            if (dto.Id != 0)
                queue.RemoveAll(e => e.Type == TypeSaveNote && QueuedNoteId(e) == dto.Id);
            queue.Add(new QueuedWrite
            {
                Type = TypeSaveNote,
                Payload = JsonSerializer.Serialize(dto),
                QueuedAt = DateTime.UtcNow,
            });
        });
    }

    /// <summary>
    /// Offline case of note deletion. For a note created offline (negative
    /// temp id), only the queued save is discarded - the server doesn't know it.
    /// </summary>
    public async Task EnqueueNoteDeleteAsync(int id)
    {
        await MutateQueueAsync(queue =>
        {
            queue.RemoveAll(e => e.Type == TypeSaveNote && QueuedNoteId(e) == id);
            if (id > 0)
            {
                queue.Add(new QueuedWrite
                {
                    Type = TypeDeleteNote,
                    Payload = id.ToString(),
                    QueuedAt = DateTime.UtcNow,
                });
            }
        });
    }

    /// <summary>Offline case of course goal saving (Setup.razor): only the last state counts
    /// per course - the endpoint is an idempotent full upsert anyway.</summary>
    public async Task EnqueueCourseGoalSaveAsync(CourseGoalDto dto)
    {
        await MutateQueueAsync(queue =>
        {
            queue.RemoveAll(e =>
            {
                if (e.Type != TypeSaveCourseGoal) return false;
                try { return JsonSerializer.Deserialize<CourseGoalDto>(e.Payload)?.CourseId == dto.CourseId; }
                catch { return false; }
            });
            queue.Add(new QueuedWrite
            {
                Type = TypeSaveCourseGoal,
                Payload = JsonSerializer.Serialize(dto),
                QueuedAt = DateTime.UtcNow,
            });
        });
    }

    private static int? QueuedNoteId(QueuedWrite entry)
    {
        try { return JsonSerializer.Deserialize<NoteDto>(entry.Payload)?.Id; }
        catch { return null; }
    }

    private async Task EnqueueSaveSettingsAsync(UserSettingsDto dto)
    {
        // Settings: only the last state counts - replace any existing entry.
        await MutateQueueAsync(queue =>
        {
            queue.RemoveAll(e => e.Type == TypeSaveSettings);
            queue.Add(new QueuedWrite
            {
                Type = TypeSaveSettings,
                Payload = JsonSerializer.Serialize(dto),
                QueuedAt = DateTime.UtcNow,
            });
        });
    }

    /// <summary>
    /// Replays the queue in original order. On the FIRST entry that isn't a definitive
    /// success or a definitive rejection (network error, or a 401/403/408/429/5xx response -
    /// see TryReplayEntryAsync), replay is aborted - the rest, including that entry, stays
    /// queued and is retried on the next poll.
    ///
    /// Cross-tab: the whole cycle runs under the same _queueGate + Web Locks pair as
    /// MutateQueueAsync (single replay owner, and no interleaving with a same-tab
    /// enqueue) via TryAcquireQueueLockAsync (ifAvailable) - if another TAB is
    /// already mid-replay, this tab's cycle is skipped silently instead of
    /// replaying (and duplicate-POSTing) the same entries; that other tab's own
    /// persist makes the drained queue visible to this tab on its next poll.
    /// </summary>
    private async Task ReplayQueueAsync()
    {
        if (_replaying) return;
        _replaying = true;
        try
        {
            await EnsureQueueLoadedAsync();
            if (_writeQueue.Count == 0) return;
            // No session token yet (fresh login pending, or logged out) - every request would
            // just come back 401 and immediately abort the loop anyway. Skip the round trips
            // entirely and wait for a token to show up on a later poll.
            if (string.IsNullOrEmpty(_sessionTokenStore.Token)) return;

            await _queueGate.WaitAsync();
            try
            {
                var handle = await TryAcquireQueueLockAsync();
                if (handle == null) return; // another tab is replaying right now - skip this cycle
                try
                {
                    // Re-read fresh: another tab may have enqueued or replayed since
                    // this tab last loaded/persisted the queue.
                    _writeQueue = await ReadQueueFromStorageAsync();
                    _queueLoaded = true;
                    if (_writeQueue.Count == 0) return;

                    var flushed = 0;
                    while (_writeQueue.Count > 0)
                    {
                        if (!await TryReplayEntryAsync(_writeQueue[0])) break;
                        _writeQueue.RemoveAt(0);
                        flushed++;
                    }

                    if (flushed > 0)
                    {
                        await PersistQueueAsync();
                        OnPendingWritesChanged?.Invoke();
                        // Re-fetch the server's ground truth: invalidate the cache and reset the hash,
                        // so the poll fetch immediately following is guaranteed to be recognized as a
                        // change and the granular events fire.
                        InvalidateSessionsCache();
                        _sessionsHash = "";
                        _settingsHash = "";
                    }
                }
                finally { await ReleaseQueueLockAsync(handle.Value); }
            }
            finally { _queueGate.Release(); }
        }
        finally { _replaying = false; }
    }

    /// <summary>
    /// true = entry is done: either it succeeded, or the server definitively rejected it
    /// (corrupt payload, or a 4xx like 400/404/409/422 that would keep failing forever on
    /// replay) - both cases get removed from the queue.
    /// false = entry must be retried later: a network error (still offline), or a response
    /// that means "try again", not "this write is invalid" - 401/403 (session expired/forbidden,
    /// see SessionHandler - may recover after a fresh login), 408/429 (timeout/rate limited),
    /// or any 5xx (server-side transient failure). The entry is kept and replay stops for
    /// this cycle, exactly like the network-error case, so a queue full of real offline work
    /// is never wiped out by an expired session or a flaky server.
    /// </summary>
    private async Task<bool> TryReplayEntryAsync(QueuedWrite entry)
    {
        try
        {
            switch (entry.Type)
            {
                case TypeSaveSession:
                    var sessionDto = JsonSerializer.Deserialize<StudySessionDto>(entry.Payload);
                    if (sessionDto == null) return true;
                    var sessionResponse = sessionDto.Id == 0
                        ? await _http.PostAsJsonAsync("api/sessions", sessionDto, StudyLifeJson.Options)
                        : await _http.PutAsJsonAsync($"api/sessions/{sessionDto.Id}", sessionDto, StudyLifeJson.Options);
                    return IsEntryDone(sessionResponse);
                case TypeDeleteSession:
                    var deleteSessionResponse = await _http.DeleteAsync($"api/sessions/{entry.Payload}");
                    return IsEntryDone(deleteSessionResponse);
                case TypeDeleteSeries:
                    var series = JsonSerializer.Deserialize<DeleteSeriesPayload>(entry.Payload);
                    if (series == null || string.IsNullOrEmpty(series.GroupId)) return true;
                    var query = series.FromDate.HasValue ? $"?fromDate={series.FromDate:yyyy-MM-dd}" : "";
                    var deleteSeriesResponse = await _http.DeleteAsync($"api/sessions/series/{series.GroupId}{query}");
                    return IsEntryDone(deleteSeriesResponse);
                case TypeSaveSettings:
                    var settingsDto = JsonSerializer.Deserialize<UserSettingsDto>(entry.Payload);
                    if (settingsDto == null) return true;
                    // Version precondition intentionally dropped for offline replay (audit
                    // S4/S5): this write already survived being queued while offline, so
                    // whatever Version it captured back then is very likely stale by replay
                    // time - and unlike the live SaveSettingsAsync path, there is no interactive
                    // caller left here to refetch-and-retry against. Sending no Version keeps
                    // the write queue's existing, unchanged resolution strategy: last write
                    // (now) wins, exactly like every other queued write type already behaves
                    // (see the class comment above / EnqueueSaveSettingsAsync). This also means
                    // a replayed settings write can never itself 409.
                    settingsDto.Version = null;
                    var settingsResponse = await _http.PutAsJsonAsync("api/settings", settingsDto, StudyLifeJson.Options);
                    return IsEntryDone(settingsResponse);
                case TypeSaveNote:
                    var noteDto = JsonSerializer.Deserialize<NoteDto>(entry.Payload);
                    if (noteDto == null) return true;
                    HttpResponseMessage noteResponse;
                    if (noteDto.Id <= 0)
                    {
                        noteDto.Id = 0; // strip the temporary offline id → normal create
                        noteResponse = await _http.PostAsJsonAsync("api/notes", noteDto, StudyLifeJson.Options);
                    }
                    else
                    {
                        noteResponse = await _http.PutAsJsonAsync($"api/notes/{noteDto.Id}", noteDto, StudyLifeJson.Options);
                    }
                    return IsEntryDone(noteResponse);
                case TypeDeleteNote:
                    var deleteNoteResponse = await _http.DeleteAsync($"api/notes/{entry.Payload}");
                    return IsEntryDone(deleteNoteResponse);
                case TypeSaveCourseGoal:
                    var goalDto = JsonSerializer.Deserialize<CourseGoalDto>(entry.Payload);
                    if (goalDto == null) return true;
                    var goalResponse = await _http.PutAsJsonAsync($"api/coursegoals/{goalDto.CourseId}", goalDto, StudyLifeJson.Options);
                    return IsEntryDone(goalResponse);
                default:
                    return true; // unknown type → discard
            }
        }
        catch (JsonException) { return true; } // corrupt payload → discard
        catch { return false; } // network error → still offline, stop the replay
    }

    /// <summary>
    /// Classifies a replay response: true = definitive (success or a rejection that would
    /// never succeed on retry), false = transient (session/auth or server-side) - see
    /// TryReplayEntryAsync for how each outcome is handled.
    /// </summary>
    private static bool IsEntryDone(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return true;
        var status = response.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests) return false;
        if ((int)status >= 500) return false;
        return true; // other 4xx (400/404/409/422/...) - definitive server rejection
    }

    // ── Account info (IsOwner) ───────────────────────────────────────────────
    // Deliberately separate from Settings/ComputeSettingsHash: IsOwner isn't a user setting,
    // but a fixed fact about the account (only the first-registered user is allowed to use the
    // raw backup/restore endpoints, see BackupController.IsOwnerAsync) - Setup.razor
    // and Index.razor hide the corresponding UI for all other users.

    private bool? _isOwnerCache;
    private AccountInfoDto? _accountInfoCache;
    private Task<AccountInfoDto?>? _accountInfoFetchInFlight;

    /// <summary>
    /// Fetches (and memoizes, with in-flight dedup like _settingsFetchInFlight below) GET
    /// api/auth/account-info. Shared by GetIsOwnerAsync AND ResolveNamespaceAsync (S7) - both
    /// need the SAME response (IsOwner, UserId), so they share the one request instead of each
    /// firing their own at app startup. Returns null on any failure (offline, non-2xx, ...);
    /// unlike GetSettingsAsync's dedup, a null result is NOT permanently cached here - a LATER
    /// call (e.g. ResolveNamespaceAsync retrying after GetIsOwnerAsync already failed once) gets
    /// its own fresh attempt, since by then connectivity may have come back. GetIsOwnerAsync
    /// itself still only ever resolves once per app lifetime either way (see below).
    /// </summary>
    private Task<AccountInfoDto?> FetchAccountInfoAsync()
    {
        if (_accountInfoCache != null) return Task.FromResult<AccountInfoDto?>(_accountInfoCache);
        return _accountInfoFetchInFlight ??= FetchAccountInfoDedupedAsync();
    }

    private async Task<AccountInfoDto?> FetchAccountInfoDedupedAsync()
    {
        try
        {
            var dto = await _http.GetFromJsonAsync<AccountInfoDto>("api/auth/account-info", StudyLifeJson.Options);
            _accountInfoCache = dto;
            return dto;
        }
        catch { return null; }
        finally { _accountInfoFetchInFlight = null; }
    }

    public async Task<bool> GetIsOwnerAsync()
    {
        if (_isOwnerCache is bool cached) return cached;
        // Conservative when in doubt: better to hide the backup/restore UI than offer an action
        // that then fails with 403 (same fallback as before this was refactored to share
        // FetchAccountInfoAsync with ResolveNamespaceAsync).
        _isOwnerCache = (await FetchAccountInfoAsync())?.IsOwner ?? false;
        return _isOwnerCache.Value;
    }

    // ── Demo mode ────────────────────────────────────────────────────────────
    // Public demo instances (server started with DEMO_MODE=true, see the demo endpoints
    // in AuthController): the client shows a DEMO chip, hides passkey/push management,
    // and suppresses the backup staleness banner. Cached like _isOwnerCache - the flag
    // can't change without a server restart, one fetch per app load is enough.

    private bool? _isDemoCache;

    public async Task<bool> GetIsDemoAsync()
    {
        if (_isDemoCache is bool cached) return cached;
        try
        {
            var dto = await _http.GetFromJsonAsync<DemoInfoDto>("api/auth/demo", StudyLifeJson.Options);
            _isDemoCache = dto?.Demo ?? false;
        }
        catch
        {
            // Older server or transient error - behave like every normal deployment.
            _isDemoCache = false;
        }
        return _isDemoCache.Value;
    }

    // ── Settings ─────────────────────────────────────────────────────────────

    // In-flight dedup: GetCoursesAsync/GetActiveGroupQuotasAsync/GetSettingsAsync itself are all
    // now started concurrently from several pages' initial load (instead of one after another) -
    // without this, a cold cache would fire off one GET api/settings per concurrent caller
    // instead of sharing the single request already on the wire. Cleared once the fetch settles
    // (success or failure) so a later cache invalidation (SaveSettingsAsync sets _settingsCache
    // directly, doesn't go through here) always starts a fresh fetch rather than replaying a
    // stale in-flight task.
    private Task<UserSettings>? _settingsFetchInFlight;

    public Task<UserSettings> GetSettingsAsync()
    {
        if (_settingsCache != null) return Task.FromResult(_settingsCache);
        return _settingsFetchInFlight ??= FetchSettingsDedupedAsync();
    }

    private async Task<UserSettings> FetchSettingsDedupedAsync()
    {
        try { return await FetchSettingsFromServerAsync(); }
        finally { _settingsFetchInFlight = null; }
    }

    public async Task<UserSettings> FetchSettingsFromServerAsync()
    {
        try
        {
            var dto = await _http.GetFromJsonAsync<UserSettingsDto>("api/settings", StudyLifeJson.Options);
            _settingsCache = FromDto(dto!);
            _settingsHash = ComputeSettingsHash(dto!);
            SettingsAreDefaultFallback = false;
            await StoreReadCacheAsync(ReadCacheKeySettings, dto!);
        }
        catch
        {
            // Offline cold start: last successful server state instead of the defaults.
            if (_settingsCache == null
                && await LoadReadCacheAsync<UserSettingsDto>(ReadCacheKeySettings) is { } cachedDto)
            {
                _settingsCache = FromDto(cachedDto);
                _settingsHash = ComputeSettingsHash(cachedDto);
            }
            if (_settingsCache == null)
            {
                _settingsCache = new UserSettings { SelectedCourseIds = new List<int> { 1, 2, 3, 4 } };
                SettingsAreDefaultFallback = true;
            }
        }
        await ApplyAccentColorAsync(_settingsCache.AccentColor);
        return _settingsCache;
    }

    /// <summary>
    /// True while the settings in use are the built-in defaults because neither the server nor the
    /// read cache could be reached. Their "undecided" answers (telemetry consent, ...) say nothing
    /// about the account, so callers must not ask questions based on them.
    /// </summary>
    public bool SettingsAreDefaultFallback { get; private set; }

    /// <summary>
    /// Every call site mutates the FULL UserSettings object it last read (e.g. Setup.razor's
    /// _settings field) and resends it whole - there is no per-field patch anywhere in this
    /// path. On success, the response is applied back into the cache so Version reflects the
    /// server's post-increment value (otherwise the NEXT SaveSettingsAsync call would keep
    /// sending an already-stale Version and spuriously 409 against its own previous write). On
    /// 409 (audit S4/S5: another device/tab saved in between), see HandleSaveConflictAsync.
    /// </summary>
    /// <summary>
    /// GET one of the server-side page summaries (api/stats|wrapped|report/summary) for the given
    /// client instant. The server runs the same Shared builder the page would run itself, so the
    /// result equals the page's own computation; `now` travels along because sessions are stored
    /// as local wall-clock times and every "today"/week-start decision must be made in the user's
    /// clock. Returns null on any failure (offline, older server, transient error) so the caller
    /// falls back to the raw fetches and the local builder - deliberately no read cache here, the
    /// fallback computes from the cached raw data with a fresh "now", which is the better offline
    /// answer than a summary frozen at an earlier instant.
    /// </summary>
    public async Task<T?> TryGetSummaryAsync<T>(string route, DateTime now) where T : class
    {
        try
        {
            return await _http.GetFromJsonAsync<T>($"{route}?now={now:yyyy-MM-ddTHH:mm:ss}", StudyLifeJson.Options);
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveSettingsAsync(UserSettings settings)
    {
        _settingsCache = settings;
        _settingsHash = ComputeSettingsHash(ToDto(settings));
        try
        {
            var response = await _http.PutAsJsonAsync("api/settings", ToDto(settings), StudyLifeJson.Options);
            if (response.StatusCode == HttpStatusCode.Conflict)
                await HandleSaveConflictAsync(settings, response);
            else
                await ApplySaveResponseAsync(response);
        }
        catch { await EnqueueSaveSettingsAsync(ToDto(settings)); /* offline: replay later */ }
        await ApplyAccentColorAsync(settings.AccentColor);
        OnSettingsChanged?.Invoke();
        NotifyStateChanged();
    }

    /// <summary>
    /// Tells the server which language this client shows, so the texts the server sends on its own
    /// (push notifications, Live Activity) come in that language. Called on start after sign-in and
    /// whenever the user picks a language; does nothing when the server already has this language,
    /// so a normal start costs no request beyond the settings the app reads anyway. Its own
    /// endpoint instead of a field of the full-row settings PUT (see SettingsService.SetLanguageAsync).
    /// Best effort and silent: offline, an older server (404/405), the demo instance's write block
    /// (403) or a signed-out state just mean "not reported" - the next start tries again.
    /// </summary>
    public async Task ReportLanguageAsync(string language)
    {
        if (!SupportedLanguages.IsSupported(language)) return;
        try
        {
            var settings = await GetSettingsAsync();
            if (string.Equals(settings.Language, language, StringComparison.Ordinal)) return;
            var response = await _http.PutAsJsonAsync("api/settings/language", new SetLanguageRequest { Language = language }, StudyLifeJson.Options);
            if (!response.IsSuccessStatusCode) return;
            // Mirror the server state locally (and in the poll's comparison hash, which includes
            // the field) so the next poll does not report a settings change nobody made.
            settings.Language = language;
            _settingsHash = ComputeSettingsHash(ToDto(settings));
        }
        catch { /* best effort, see above */ }
    }

    /// <summary>
    /// Sends the user's answer to the telemetry question to its own endpoint (the generic settings
    /// PUT ignores the field: API keys can reach that PUT, and a consent must be given on a real
    /// session). Returns whether the server stored it; nothing changes locally on a failure, so the
    /// caller can say so and ask again - a consent that was not recorded must not look given.
    /// On success the local copy follows (and listeners such as TelemetryService hear about it,
    /// like after any settings change).
    /// </summary>
    public async Task<bool> SetTelemetryConsentAsync(bool consent)
        => await TrySetTelemetryConsentAsync(consent) == TelemetryConsentSaveResult.Saved;

    /// <summary>
    /// Same as <see cref="SetTelemetryConsentAsync"/> but tells a transient failure (offline, server
    /// error: the question may be asked again) from a server that does not have the endpoint at all
    /// (404/405, a server older than 3.38.0: the feature is unavailable and asking is pointless).
    /// </summary>
    public async Task<TelemetryConsentSaveResult> TrySetTelemetryConsentAsync(bool consent)
    {
        try
        {
            var response = await _http.PutAsJsonAsync("api/settings/telemetry-consent",
                new SetTelemetryConsentRequest { Consent = consent }, StudyLifeJson.Options);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                return TelemetryConsentSaveResult.Unavailable;
            if (!response.IsSuccessStatusCode) return TelemetryConsentSaveResult.Failed;
        }
        catch { return TelemetryConsentSaveResult.Failed; }

        var settings = await GetSettingsAsync();
        settings.TelemetryConsent = consent;
        _settingsHash = ComputeSettingsHash(ToDto(settings));
        OnSettingsChanged?.Invoke();
        NotifyStateChanged();
        return TelemetryConsentSaveResult.Saved;
    }

    /// <summary>
    /// 409 handling for SaveSettingsAsync (audit S4/S5 concurrency semantics): our Version was
    /// stale, meaning another device/tab saved settings after this client last fetched. Chosen
    /// semantics: refetch the server's current state (this also updates the local cache/hash and
    /// - via the caller's own OnSettingsChanged/NotifyStateChanged right after - surfaces
    /// whatever the OTHER device changed, exactly as a normal 30s poll eventually would have),
    /// then re-send the SAME mutated object the caller originally built, now stamped with the
    /// fresh Version, exactly ONCE more ("reapply the user's change on top of the fresh state" -
    /// since this API is a full-row replace rather than a per-field patch, "reapplying" the
    /// caller's change IS resending their full object against the now-current Version). If that
    /// retry ALSO conflicts (a second write landed in the same instant), give up silently for
    /// this call: looping further here risks fighting a genuinely fast-moving concurrent writer
    /// forever, and the next 30s poll will reconcile the final state either way.
    /// </summary>
    private async Task HandleSaveConflictAsync(UserSettings settings, HttpResponseMessage conflict)
    {
        // The 409 body IS the server's current settings (SettingsController returns
        // Conflict(ToDto(entity))) - take the Version from there instead of a fresh GET. A GET can
        // be answered from the browser's HTTP cache via ETag/304, and a stale cached body carries a
        // stale Version, which made the retry 409 again and the save vanish silently (2026-09-04:
        // every settings toggle reverted on the next poll after a Redis rebuild reset the ETag
        // counter). The GET stays as the fallback when the 409 has no readable body.
        UserSettingsDto? current = null;
        try { current = await conflict.Content.ReadFromJsonAsync<UserSettingsDto>(StudyLifeJson.Options); }
        catch { /* older server or empty body - fall back to a fetch */ }
        if (current?.Version is { } serverVersion)
            settings.Version = serverVersion;
        else
            settings.Version = (await FetchSettingsFromServerAsync()).Version; // refreshes _settingsCache/_settingsHash as a side effect
        try
        {
            var retryResponse = await _http.PutAsJsonAsync("api/settings", ToDto(settings), StudyLifeJson.Options);
            if (retryResponse.IsSuccessStatusCode)
                await ApplySaveResponseAsync(retryResponse);
            else
                await EnqueueSaveSettingsAsync(ToDto(settings)); // replay strips Version -> last writer wins instead of a silent loss
        }
        catch { await EnqueueSaveSettingsAsync(ToDto(settings)); /* went offline mid-retry */ }
    }

    private async Task ApplySaveResponseAsync(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) return;
        var dto = await response.Content.ReadFromJsonAsync<UserSettingsDto>(StudyLifeJson.Options);
        if (dto == null) return;
        _settingsCache = FromDto(dto);
        _settingsHash = ComputeSettingsHash(dto);
    }

    private IJSObjectReference? _accentModule;

    /// <summary>
    /// Sets the curated accent color as a data attribute on &lt;html&gt; (wwwroot/js/accent.js,
    /// mirrors the existing theme mechanism exactly). Its own JS module via dynamic
    /// import() instead of a global index.html script, because index.html is intentionally left
    /// untouched - analogous to the already-existing Focus.razor.js/Calendar.razor.js
    /// pattern. Wired centrally here instead of in MainLayout/Setup so it automatically applies
    /// on EVERY load/save AND on the 30s cross-client poll (the theme, by contrast, is only
    /// applied on the initial MainLayout mount resp. explicitly in the Setup theme switch).
    /// </summary>
    private async Task ApplyAccentColorAsync(string accentColor)
    {
        try
        {
            _accentModule ??= await _jsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/accent.js");
            await _accentModule.InvokeVoidAsync("applyAccent", accentColor);
        }
        catch { /* JS interop/module not available (e.g. prerendering) - CSS default applies then */ }
    }

    // ── Courses ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Course list of the ACTIVE study program. Cached program-aware: if
    /// UserSettings.ActiveStudyProgramId changes (locally or via a poll from another device),
    /// it's automatically reloaded on the next call. For custom study
    /// programs the program id is sent as a query parameter - purely a
    /// URL cache buster against /api/courses's hourly browser max-age.
    /// </summary>
    // In-flight dedup (audit S8), keyed by programId in addition to the usual task-memo pattern:
    // several pages start GetCoursesAsync concurrently on load (Setup.razor/Notes.razor/...) -
    // without this, a cold cache fires one GET per concurrent caller instead of sharing the
    // single request already on the wire, same bug as GetSessionsAsync below. Keyed by programId
    // because, unlike settings/sessions, courses aren't a single global resource: a program
    // switch mid-fetch must start its OWN fetch rather than piggyback on (and wrongly return)
    // whatever the PREVIOUS program's still-in-flight request resolves to.
    private Task<List<CourseDto>>? _coursesFetchInFlight;
    private int? _coursesFetchInFlightProgramId;

    public async Task<List<CourseDto>> GetCoursesAsync()
    {
        var settings = await GetSettingsAsync();
        var programId = settings.ActiveStudyProgramId;
        if (_coursesCache != null && _coursesCacheProgramId == programId) return _coursesCache;

        if (_coursesFetchInFlight != null && _coursesFetchInFlightProgramId == programId)
            return await _coursesFetchInFlight;

        var task = FetchCoursesDedupedAsync(programId);
        _coursesFetchInFlight = task;
        _coursesFetchInFlightProgramId = programId;
        return await task;
    }

    private async Task<List<CourseDto>> FetchCoursesDedupedAsync(int? programId)
    {
        try { return await FetchCoursesFromServerAsync(programId); }
        finally
        {
            // Only clear if we're still the CURRENT in-flight entry for this programId - a
            // program switch that started its own fetch while this one was still running
            // already overwrote both fields, and clearing them here would wrongly make that
            // NEWER fetch look like nothing is in flight to a caller arriving right after.
            if (_coursesFetchInFlightProgramId == programId) _coursesFetchInFlight = null;
        }
    }

    private async Task<List<CourseDto>> FetchCoursesFromServerAsync(int? programId)
    {
        try
        {
            var url = programId.HasValue ? $"api/courses?program={programId.Value}" : "api/courses";
            var courses = await _http.GetFromJsonAsync<List<CourseDto>>(url);
            _coursesCache = courses ?? new List<CourseDto>();
            if (courses != null)
                await StoreReadCacheAsync(ReadCacheKeyCourses, new CachedCourses(programId, courses));
        }
        catch
        {
            // Offline cold start: only use it if the cache belongs to the active study program.
            var cached = await LoadReadCacheAsync<CachedCourses>(ReadCacheKeyCourses);
            _coursesCache = cached is not null && cached.ProgramId == programId
                ? cached.Courses
                : new List<CourseDto>();
        }
        _coursesCacheProgramId = programId;
        return _coursesCache;
    }

    /// <summary>
    /// ECTS quotas per elective group of the ACTIVE study program, for the
    /// program-aware CourseCatalog.CalcTotalEcts/CalcEctsEarned overloads.
    /// Built-in study program: the static CourseCatalog.GroupEctsQuotas without any
    /// network access; custom program: fetched once from GET /api/studyprograms/{id}
    /// and cached per program. Fetch failure ⇒ empty dictionary (uncached),
    /// which makes groups count as defensively full instead of not at all.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int>> GetActiveGroupQuotasAsync()
    {
        var settings = await GetSettingsAsync();
        if (settings.ActiveStudyProgramId is not int programId)
            return CourseCatalog.GroupEctsQuotas;
        if (_groupQuotasCache != null && _groupQuotasCacheProgramId == programId) return _groupQuotasCache;
        try
        {
            var detail = await _http.GetFromJsonAsync<StudyProgramDetailDto>($"api/studyprograms/{programId}", StudyLifeJson.Options);
            if (detail == null) return new Dictionary<string, int>();
            _groupQuotasCache = detail.GroupEctsQuotas;
            _groupQuotasCacheProgramId = programId;
            return _groupQuotasCache;
        }
        catch
        {
            return new Dictionary<string, int>();
        }
    }

    // ── Sessions ──────────────────────────────────────────────────────────────

    // In-flight dedup (audit S8): SaveSessionAsync/DeleteSessionAsync/DeleteSeriesAsync all null
    // _sessionsCache and fire OnSessionsChanged/NotifyStateChanged, and 2-4 subscribers
    // (MainLayout's badge, the active/upcoming-session banners, whichever page is open, ...) each
    // react by calling GetSessionsAsync again - without this, that fired one GET api/sessions PER
    // subscriber instead of sharing the single request already on the wire. Same pattern as
    // _settingsFetchInFlight above.
    private Task<List<StudySession>>? _sessionsFetchInFlight;

    public Task<List<StudySession>> GetSessionsAsync()
    {
        if (_sessionsCache != null) return Task.FromResult(_sessionsCache);
        return _sessionsFetchInFlight ??= FetchSessionsDedupedAsync();
    }

    private const int MaxSessionFetchAttempts = 3;

    private async Task<List<StudySession>> FetchSessionsDedupedAsync()
    {
        try
        {
            // The result is returned from a local, never re-read from _sessionsCache: that field is
            // nulled by every save/delete, and one can land while this fetch is awaiting the
            // response or the read-cache write (the planner's accept loop saves 21 sessions in a
            // row while each save's change event triggers a fetch). Re-reading it returned null,
            // which callers then handed to LINQ (ArgumentNullException).
            List<StudySession> sessions = new();
            for (var attempt = 0; attempt < MaxSessionFetchAttempts; attempt++)
            {
                var generation = _sessionsGeneration;
                var (fetched, hash) = await FetchSessionsFromServerAsync();
                sessions = fetched;
                if (generation != _sessionsGeneration) continue; // changed while in flight: stale, ask again
                _sessionsCache = fetched;
                _sessionsHash = hash;
                break;
            }
            return sessions;
        }
        finally { _sessionsFetchInFlight = null; }
    }

    private async Task<(List<StudySession> Sessions, string Hash)> FetchSessionsFromServerAsync()
    {
        try
        {
            var dtos = await _http.GetFromJsonAsync<List<StudySessionDto>>("api/sessions");
            var sessions = dtos?.Select(FromDto).ToList() ?? new List<StudySession>();
            var hash = ComputeHash(dtos ?? new List<StudySessionDto>());
            if (dtos != null) await StoreReadCacheAsync(ReadCacheKeySessions, dtos);
            return (sessions, hash);
        }
        catch
        {
            // Offline cold start: last successful server state instead of an empty list.
            var cached = await LoadReadCacheAsync<List<StudySessionDto>>(ReadCacheKeySessions);
            return (cached?.Select(FromDto).ToList() ?? new List<StudySession>(),
                ComputeHash(cached ?? new List<StudySessionDto>()));
        }
    }

    /// <summary>
    /// Previously a bare Task: a non-success response (e.g. the server rejecting an overlapping
    /// session) was neither an exception nor surfaced anywhere - the offline catch below only
    /// fires for actual network/transport failures, so a definitive 400 fell through both paths
    /// silently. Callers that only need "fire and forget" (an already-validated recurring
    /// occurrence, an ICS import row) can still just await this without inspecting the result;
    /// callers that let the user act on a single, possibly-rejected save (the session dialog, the
    /// planner's batch accept) now can.
    /// </summary>
    public async Task<SaveSessionOutcome> SaveSessionAsync(StudySession session)
    {
        HttpResponseMessage response;
        try
        {
            response = session.Id == 0
                ? await _http.PostAsJsonAsync("api/sessions", ToDto(session), StudyLifeJson.Options)
                : await _http.PutAsJsonAsync($"api/sessions/{session.Id}", ToDto(session), StudyLifeJson.Options);
        }
        catch
        {
            await EnqueueSaveSessionAsync(ToDto(session)); /* offline: replay later */
            InvalidateSessionsCache();
            InvalidateHistoryMemo();
            OnSessionsChanged?.Invoke();
            NotifyStateChanged();
            return SaveSessionOutcome.Ok;
        }

        if (!response.IsSuccessStatusCode)
        {
            // BadRequest(string) on the server serializes as a plain JSON string body.
            var error = await response.Content.ReadFromJsonAsync<string>() ?? await response.Content.ReadAsStringAsync();
            return SaveSessionOutcome.Failed(error);
        }

        if (session.Id == 0)
        {
            var dto = await response.Content.ReadFromJsonAsync<StudySessionDto>(StudyLifeJson.Options);
            if (dto != null) session.Id = dto.Id;
        }
        InvalidateSessionsCache();
        InvalidateHistoryMemo();
        OnSessionsChanged?.Invoke();
        NotifyStateChanged();
        return SaveSessionOutcome.Ok;
    }

    public async Task DeleteSessionAsync(int id)
    {
        try { await _http.DeleteAsync($"api/sessions/{id}"); }
        catch { await EnqueueDeleteSessionAsync(id); /* offline: replay later */ }
        InvalidateSessionsCache();
        InvalidateHistoryMemo();
        OnSessionsChanged?.Invoke();
        NotifyStateChanged();
    }

    public async Task DeleteSeriesAsync(string groupId, DateTime? fromDate)
    {
        try
        {
            var query = fromDate.HasValue ? $"?fromDate={fromDate:yyyy-MM-dd}" : "";
            await _http.DeleteAsync($"api/sessions/series/{groupId}{query}");
        }
        catch { await EnqueueDeleteSeriesAsync(groupId, fromDate); /* offline: replay later */ }
        InvalidateSessionsCache();
        InvalidateHistoryMemo();
        OnSessionsChanged?.Invoke();
        NotifyStateChanged();
    }

    public async Task<StudySession?> GetActiveSessionAsync()
    {
        var sessions = await GetSessionsAsync();
        var now = _clock.LocalNow();
        return sessions.FirstOrDefault(s => !s.IsCompleted && s.StartTime <= now && s.EndTime >= now);
    }

    public async Task<StudySession?> GetUpcomingSessionAsync()
    {
        var sessions = await GetSessionsAsync();
        var now = _clock.LocalNow();
        return sessions
            .Where(s => !s.IsCompleted && s.StartTime > now)
            .OrderBy(s => s.StartTime)
            .FirstOrDefault();
    }

    // ── Mapping ───────────────────────────────────────────────────────────────

    private static StudySession FromDto(StudySessionDto d) => new()
    {
        Id = d.Id,
        CourseId = d.CourseId,
        CourseName = d.CourseName,
        CourseColor = d.CourseColor,
        StartTime = d.StartTime,
        EndTime = d.EndTime,
        Topic = d.Topic,
        Notes = d.Notes,
        IsCompleted = d.IsCompleted,
        TimerModeId = d.TimerModeId,
        RecurrenceGroupId = d.RecurrenceGroupId,
    };

    /// <summary>Public so the dashboard can hand its cached client-model sessions to the
    /// shared DashboardSummaryBuilder, which only ever sees Shared types (so the server can call
    /// the exact same code).</summary>
    public static StudySessionDto ToDto(StudySession s) => new()
    {
        Id = s.Id,
        CourseId = s.CourseId,
        CourseName = s.CourseName,
        CourseColor = s.CourseColor,
        StartTime = s.StartTime,
        EndTime = s.EndTime,
        Topic = s.Topic,
        Notes = s.Notes,
        IsCompleted = s.IsCompleted,
        TimerModeId = s.TimerModeId,
        RecurrenceGroupId = s.RecurrenceGroupId,
    };

    private static UserSettings FromDto(UserSettingsDto d) => new()
    {
        Version = d.Version ?? 0, // GET/a successful PUT response always populate this; 0 is a defensive fallback only
        SelectedCourseIds = d.SelectedCourseIds,
        CompletedCourseIds = d.CompletedCourseIds,
        Theme = d.Theme,
        AccentColor = d.AccentColor,
        AutoSwitchFocus = d.AutoSwitchFocus,
        AutoSwitchMinutesBefore = d.AutoSwitchMinutesBefore,
        MotivationalStyle = MotivationalStyles.Canonical(d.MotivationalStyle),
        SessionReminderMinutes = d.SessionReminderMinutes,
        CourseGoalReminderDays = d.CourseGoalReminderDays,
        InactivityThresholdDays = d.InactivityThresholdDays,
        StudyWindowStartHour = d.StudyWindowStartHour,
        StudyWindowEndHour = d.StudyWindowEndHour,
        StudyDays = d.StudyDays,
        TargetGraduationDate = d.TargetGraduationDate,
        CustomTimerModes = d.CustomTimerModes,
        WeeklyGoalMinHours = d.WeeklyGoalMinHours,
        WeeklyGoalMaxHours = d.WeeklyGoalMaxHours,
        MonthlyGoalMinHours = d.MonthlyGoalMinHours,
        MonthlyGoalMaxHours = d.MonthlyGoalMaxHours,
        SessionRemindersEnabled = d.SessionRemindersEnabled,
        CourseGoalRemindersEnabled = d.CourseGoalRemindersEnabled,
        InactivityRemindersEnabled = d.InactivityRemindersEnabled,
        AchievementNotificationsEnabled = d.AchievementNotificationsEnabled,
        WeeklyReportEnabled = d.WeeklyReportEnabled,
        DailyMotivationEnabled = d.DailyMotivationEnabled,
        PerCourseInactivityRemindersEnabled = d.PerCourseInactivityRemindersEnabled,
        StreakRiskRemindersEnabled = d.StreakRiskRemindersEnabled,
        WeeklyGoalNudgeEnabled = d.WeeklyGoalNudgeEnabled,
        CourseAlmostDoneRemindersEnabled = d.CourseAlmostDoneRemindersEnabled,
        BestStudyTimeRemindersEnabled = d.BestStudyTimeRemindersEnabled,
        ComebackNudgeEnabled = d.ComebackNudgeEnabled,
        NewRecordNotificationsEnabled = d.NewRecordNotificationsEnabled,
        MonthlyReportEnabled = d.MonthlyReportEnabled,
        TelemetryConsent = d.TelemetryConsent,
        LastBackupDownloadAt = d.LastBackupDownloadAt,
        ActiveStudyProgramId = d.ActiveStudyProgramId,
        Language = d.Language,
        ProgressShareEnabled = d.ProgressShareEnabled,
        ProgressShareToken = d.ProgressShareToken,
    };

    /// <summary>Public for the same reason as the session overload above.</summary>
    public static UserSettingsDto ToDto(UserSettings s) => new()
    {
        Version = s.Version, // always sent - see UserSettingsDto.Version and SaveSettingsAsync
        SelectedCourseIds = s.SelectedCourseIds,
        CompletedCourseIds = s.CompletedCourseIds,
        Theme = s.Theme,
        AccentColor = s.AccentColor,
        AutoSwitchFocus = s.AutoSwitchFocus,
        AutoSwitchMinutesBefore = s.AutoSwitchMinutesBefore,
        MotivationalStyle = s.MotivationalStyle,
        SessionReminderMinutes = s.SessionReminderMinutes,
        CourseGoalReminderDays = s.CourseGoalReminderDays,
        InactivityThresholdDays = s.InactivityThresholdDays,
        StudyWindowStartHour = s.StudyWindowStartHour,
        StudyWindowEndHour = s.StudyWindowEndHour,
        StudyDays = s.StudyDays,
        TargetGraduationDate = s.TargetGraduationDate,
        CustomTimerModes = s.CustomTimerModes,
        WeeklyGoalMinHours = s.WeeklyGoalMinHours,
        WeeklyGoalMaxHours = s.WeeklyGoalMaxHours,
        MonthlyGoalMinHours = s.MonthlyGoalMinHours,
        MonthlyGoalMaxHours = s.MonthlyGoalMaxHours,
        SessionRemindersEnabled = s.SessionRemindersEnabled,
        CourseGoalRemindersEnabled = s.CourseGoalRemindersEnabled,
        InactivityRemindersEnabled = s.InactivityRemindersEnabled,
        AchievementNotificationsEnabled = s.AchievementNotificationsEnabled,
        WeeklyReportEnabled = s.WeeklyReportEnabled,
        DailyMotivationEnabled = s.DailyMotivationEnabled,
        PerCourseInactivityRemindersEnabled = s.PerCourseInactivityRemindersEnabled,
        StreakRiskRemindersEnabled = s.StreakRiskRemindersEnabled,
        WeeklyGoalNudgeEnabled = s.WeeklyGoalNudgeEnabled,
        CourseAlmostDoneRemindersEnabled = s.CourseAlmostDoneRemindersEnabled,
        BestStudyTimeRemindersEnabled = s.BestStudyTimeRemindersEnabled,
        ComebackNudgeEnabled = s.ComebackNudgeEnabled,
        NewRecordNotificationsEnabled = s.NewRecordNotificationsEnabled,
        MonthlyReportEnabled = s.MonthlyReportEnabled,
        TelemetryConsent = s.TelemetryConsent,
        LastBackupDownloadAt = s.LastBackupDownloadAt,
        ActiveStudyProgramId = s.ActiveStudyProgramId,
        Language = s.Language,
        ProgressShareEnabled = s.ProgressShareEnabled,
        ProgressShareToken = s.ProgressShareToken,
    };

    private void NotifyStateChanged() => OnChange?.Invoke();
}
