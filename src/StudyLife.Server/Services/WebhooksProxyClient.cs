// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using StudyLife.Server.Configuration;

namespace StudyLife.Server.Services;

/// <summary>
/// Talks to the studylife-webhooks microservice on the logged-in user's behalf - both event
/// publishing (PublishEventAsync, called from wherever in this codebase something worth
/// notifying about happens - see WebhookEventTypes) and registration management (ListWebhooksAsync/
/// CreateWebhookAsync/DeleteWebhookAsync, proxied from WebhooksProxyController).
///
/// Unlike AiProxyClient's per-request signed proxy token, this uses one flat shared secret
/// (X-StudyLife-Shared-Secret) for every call, same as AiProxyClient's own /internal/* calls
/// (RegisterKeyAsync/RevokeKeyAsync) - there is no per-request user-impersonation concern here the
/// way there is for AiProxyController's /chat|/agent proxy (which forwards an interactive session
/// to an LLM agent); every call here already carries its own explicit user_id in the body/query,
/// and studylife-webhooks trusts the shared secret to mean "this really is StudyAtrium asking".
///
/// "Enabled" gate mirrors AiProxyClient - an optional integration that silently stays
/// off (users simply can't register webhooks, and PublishEventAsync becomes a no-op) rather than
/// failing the app when StudyLifeWebhooks:* isn't configured.
/// </summary>
public sealed class WebhooksProxyClient
{
    private readonly ILogger<WebhooksProxyClient> _logger;
    private readonly HttpClient _http;
    private readonly string? _baseUrl;
    private readonly string? _sharedSecret;

    /// <summary>Upper bound on concurrently running PublishEventAsync calls per process. Callers
    /// fire-and-forget these (`_ = _webhooks.PublishEventAsync(...)` after every session/note/
    /// timer write), so without a bound a slow or hanging studylife-webhooks would accumulate
    /// unobserved tasks and sockets without limit (2026-09 audit L4). Beyond the bound a publish
    /// waits briefly for a slot and is then dropped with a warning - the events are best-effort
    /// notifications, never the source of truth.</summary>
    private const int MaxInFlight = 8;
    private static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _inFlight = new(MaxInFlight, MaxInFlight);

    // Data minimisation (GDPR audit F-17): an event carries user content (note titles, course
    // names, ...), so it is only sent to studylife-webhooks for users that have at least one
    // webhook registered. The answer is cached per user and per process: a positive answer for
    // PositiveTtl, a negative one only for NegativeTtl so that a webhook created through another
    // replica starts receiving events within seconds. Creating/deleting through this process
    // updates the entry immediately. When the lookup itself fails the event is NOT sent (fail
    // closed, audit 2026-11-19 S9) and the failure is not cached: a lost notification is cheaper than
    // user content leaving for a user who may have no webhook at all.
    internal static readonly TimeSpan PositiveTtl = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _time;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (bool HasWebhooks, DateTimeOffset ExpiresAt)> _hasWebhooks = new();

    public WebhooksProxyClient(IOptions<StudyLifeWebhooksOptions> options, ILogger<WebhooksProxyClient> logger, HttpClient? httpClient = null, TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _http = httpClient ?? new HttpClient { Timeout = RequestTimeout };
        var webhooks = options.Value;
        _baseUrl = NullIfEmpty(webhooks.BaseUrl)?.TrimEnd('/');
        _sharedSecret = NullIfEmpty(webhooks.SharedSecret);

        if (Enabled)
            _logger.LogInformation("studylife-webhooks integration active (BaseUrl {BaseUrl})", _baseUrl);
        else if (!string.IsNullOrEmpty(_baseUrl) || _sharedSecret is not null)
            _logger.LogWarning("studylife-webhooks configuration incomplete (BaseUrl and SharedSecret must both be set) - integration stays off");
    }

    public bool Enabled => !string.IsNullOrEmpty(_baseUrl) && _sharedSecret is not null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>Never throws and silently no-ops when not Enabled - an install without
    /// StudyLifeWebhooks:* configured must behave exactly like one where the user has zero
    /// webhooks registered. Callers fire this without awaiting completion on a hot request path
    /// where that matters (see call sites) - a slow/unreachable studylife-webhooks must never add
    /// latency to the actual user-facing request that triggered the event.</summary>
    public async Task PublishEventAsync(int userId, string eventType, object payload, CancellationToken ct)
    {
        if (!Enabled) return;
        if (!await UserHasWebhooksAsync(userId, ct))
        {
            StudyLifeMetrics.WebhookPublishes.Add(1, StudyLifeMetrics.Outcome("skipped"));
            return;
        }
        if (!await _inFlight.WaitAsync(SlotWait, ct))
        {
            StudyLifeMetrics.WebhookPublishes.Add(1, StudyLifeMetrics.Outcome("dropped"));
            _logger.LogWarning("studylife-webhooks event {EventType} dropped - {Max} publishes already in flight for {Wait}s", eventType, MaxInFlight, SlotWait.TotalSeconds);
            return;
        }
        var started = Stopwatch.GetTimestamp();
        var outcome = "failed";
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/internal/events")
            {
                Content = JsonContent.Create(new
                {
                    user_id = userId,
                    event_type = eventType,
                    occurred_at = DateTime.UtcNow,
                    payload,
                }),
            };
            request.Headers.Add("X-StudyLife-Shared-Secret", _sharedSecret);
            var response = await _http.SendAsync(request, ct);
            outcome = response.IsSuccessStatusCode ? "ok" : "http_error";
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("studylife-webhooks /internal/events returned {Status} for event {EventType}", response.StatusCode, eventType);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "studylife-webhooks /internal/events call failed for event {EventType}", eventType);
        }
        finally
        {
            _inFlight.Release();
            StudyLifeMetrics.WebhookPublishes.Add(1, StudyLifeMetrics.Outcome(outcome));
            StudyLifeMetrics.WebhookPublishDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    /// <summary>Caller (WebhooksProxyController) must check Enabled first and short-circuit with
    /// 503 - unlike PublishEventAsync, these three intentionally propagate failures/throw on a
    /// null BaseUrl, since they back an interactive user action (the Setup page) that should see
    /// a real error rather than a silently "successful" no-op.</summary>
    public Task<HttpResponseMessage> ListWebhooksAsync(int userId, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"/internal/webhooks?user_id={userId}", null, ct);

    public async Task<HttpResponseMessage> CreateWebhookAsync(int userId, string targetUrl, IReadOnlyList<string> events, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Post, "/internal/webhooks", new { user_id = userId, target_url = targetUrl, events }, ct);
        if (response.IsSuccessStatusCode) Remember(userId, true);
        return response;
    }

    public async Task<HttpResponseMessage> DeleteWebhookAsync(int userId, string webhookId, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Delete, $"/internal/webhooks/{Uri.EscapeDataString(webhookId)}?user_id={userId}", null, ct);
        _hasWebhooks.TryRemove(userId, out _);
        return response;
    }

    private void Remember(int userId, bool has) =>
        _hasWebhooks[userId] = (has, _time.GetUtcNow() + (has ? PositiveTtl : NegativeTtl));

    private async Task<bool> UserHasWebhooksAsync(int userId, CancellationToken ct)
    {
        if (_hasWebhooks.TryGetValue(userId, out var cached) && cached.ExpiresAt > _time.GetUtcNow())
            return cached.HasWebhooks;
        try
        {
            using var response = await ListWebhooksAsync(userId, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("studylife-webhooks lookup of registered webhooks returned {Status} - event not sent", response.StatusCode);
                return false;
            }
            var list = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement[]>(await response.Content.ReadAsStringAsync(ct));
            if (list is null)
            {
                _logger.LogWarning("studylife-webhooks lookup of registered webhooks returned no list - event not sent");
                return false;
            }
            Remember(userId, list.Length > 0);
            return list.Length > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed (audit 2026-11-19 S9): an event carries user content, so without a positive
            // answer it stays here. The failure is not cached, the next event asks again.
            _logger.LogWarning(ex, "studylife-webhooks lookup of registered webhooks failed - event not sent");
            return false;
        }
    }

    /// <summary>Asks studylife-webhooks to delete everything it holds for this user (account
    /// deletion). True = confirmed (also when nothing was registered, and also when the integration
    /// is not configured: nothing to purge). False on any failure - including the 404 an older
    /// studylife-webhooks answers because it does not have the route yet - so the caller keeps the
    /// purge queued and retries it (AiKeyOutboxEntity.ActionPurgeWebhooks) instead of blocking the
    /// deletion. Never throws.</summary>
    public async Task<bool> PurgeUserAsync(int userId, CancellationToken ct)
    {
        if (!Enabled) return true;
        try
        {
            var response = await SendAsync(HttpMethod.Delete, $"/internal/users/{userId}", null, ct);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("studylife-webhooks purge of user {UserId} returned {Status} - kept for retry", userId, response.StatusCode);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "studylife-webhooks purge of user {UserId} failed - kept for retry", userId);
            return false;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, $"{_baseUrl}{path}");
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("X-StudyLife-Shared-Secret", _sharedSecret);
        return await _http.SendAsync(request, ct);
    }
}
