// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using StudyLife.Server.Configuration;

namespace StudyLife.Server.Services;

/// <summary>Result of studylife-ai's POST /internal/enrich-capture (see AiProxyClient.
/// EnrichCaptureAsync) - null CourseId/Confidence means no course matched confidently enough,
/// an empty Tags/null Summary means the LLM step produced none. All fields independently
/// optional - see studylife-ai's rag/enrichment.py, each sub-step degrades on its own.</summary>
public sealed record CaptureEnrichmentResult(
    int? CourseId, double? CourseConfidence, List<string> Tags, string? Summary, List<int> RelatedNoteIds);

/// <summary>
/// Talks to the studylife-ai microservice on the logged-in user's behalf - both the live
/// /chat, /agent, /agent/confirm proxy (AiProxyController) and the key-registration
/// callbacks (SettingsController's ai-api-key group). "Enabled" gate is the usual optional-integration switch: as
/// long as StudyLifeAi:BaseUrl and a usable proxy-token-signing + internal-API secret aren't
/// all configured, the AI integration stays off rather than failing the whole app - it's an
/// optional integration, same as Home Assistant/APNs.
///
/// See studylife-ai's docs/decisions.md "M4.5 Multi-user support" for the design this
/// implements: a short-lived signed proxy token (AiProxyTokenService) proves identity for
/// /chat|/agent|/agent/confirm, since the user's real AiApiKey can't be forwarded (only a
/// hash of it is ever stored here - see the ai-api-key group in SettingsController). The
/// registration callbacks separately hand studylife-ai the plaintext AiApiKey at the one
/// moment it exists (generation), so it can build a real StudyLifeClient for /agent's tool
/// calls without this backend ever forwarding it per request.
///
/// Audit A5 split the single StudyLifeAi:SharedSecret (which used to both sign proxy tokens
/// AND authenticate /internal/*, letting anyone holding it mint a token for any user_id and
/// also administer registrations) into two secrets:
///   - StudyLifeAi:TokenSigningSecret - one or more comma-separated "kid:secret" entries (see
///     AiProxyTokenService); the FIRST entry signs new proxy tokens.
///   - StudyLifeAi:InternalApiSecret - the raw bearer sent as X-StudyLife-Shared-Secret to
///     /internal/*; may itself be a comma-separated list, but this side always SENDS the
///     first value (studylife-ai's own STUDYLIFE_INTERNAL_API_SECRET is what holds multiple
///     accepted values during a rotation - see studylife-ai's docs/decisions.md).
/// Both fall back to the legacy StudyLifeAi:SharedSecret when unset, with a one-time
/// deprecation warning, so this side and studylife-ai can deploy the split in either order.
///
/// Phase A of the /internal port cutover (2026-08-26): studylife-ai now also serves /internal/*
/// on a separate port (8001) alongside the public port (8000) it has always used for
/// /chat|/agent|/agent/confirm. StudyLifeAi:InternalBaseUrl, when set, is used for every
/// /internal/* call (RegisterKeyAsync/RevokeKeyAsync/EnrichCaptureAsync via PostInternalAsync);
/// ProxyAsync (the public /chat|/agent|/agent/confirm proxy) always keeps using BaseUrl.
/// InternalBaseUrl falls back to BaseUrl when unset - a single-port studylife-ai (self-hosters,
/// docker-compose, or any deployment that hasn't rolled out the dual-port release) keeps working
/// unchanged with just BaseUrl configured. Phase B (a separate studylife-ai release removing
/// /internal from the public port entirely) can only happen once every deployment has set
/// InternalBaseUrl to the dedicated port.
/// </summary>
public sealed class AiProxyClient
{
    private readonly ILogger<AiProxyClient> _logger;
    private readonly HttpClient _http;
    private readonly string? _baseUrl;
    private readonly string? _internalBaseUrl;
    private readonly IReadOnlyList<AiProxyTokenService.SigningKey>? _signingKeys;
    private readonly string? _legacySharedSecret;
    private readonly string? _internalApiSecret;
    private readonly TimeProvider _time;

    // Provider description cache (GetProviderInfoAsync). It describes the whole installation,
    // not one user, so a single process-wide entry is right. A successful fetch is kept for
    // ProviderInfoTtl; a failed one is retried after ProviderInfoRetryAfter, and the last good
    // description keeps being served meanwhile: studylife-ai being briefly unreachable must not
    // turn every stored consent into "does not cover the provider" and ask everyone again.
    private static readonly TimeSpan ProviderInfoTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProviderInfoRetryAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProviderInfoRequestTimeout = TimeSpan.FromSeconds(5);
    // How long the last good description may be served while studylife-ai cannot be reached at
    // all. Bounded on purpose: an unbounded stale description would let a consent keep covering a
    // provider that was changed during a long outage. When studylife-ai ANSWERS without a usable
    // description (404 from a rolled-back version, an error, an empty list) the cache is dropped
    // at once instead - an answering service that cannot describe itself is "unknown".
    private static readonly TimeSpan ProviderInfoMaxStale = TimeSpan.FromMinutes(30);
    private DateTimeOffset _providerInfoGoodAt = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _providerInfoLock = new(1, 1);
    private AiProviderInfo? _providerInfo;
    private DateTimeOffset _providerInfoNextFetch = DateTimeOffset.MinValue;

    public AiProxyClient(IOptions<StudyLifeAiOptions> options, ILogger<AiProxyClient> logger, HttpClient? httpClient = null, TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _http = httpClient ?? new HttpClient();
        var ai = options.Value;
        _baseUrl = ai.BaseUrl?.TrimEnd('/');
        // Falls back to BaseUrl when unset (see class doc, "Phase A of the /internal port
        // cutover") - NullIfEmpty so an explicitly blank env value doesn't win over the fallback.
        _internalBaseUrl = NullIfEmpty(ai.InternalBaseUrl)?.TrimEnd('/') ?? _baseUrl;

        var legacySharedSecret = NullIfEmpty(ai.SharedSecret);
        var tokenSigningSecretConfig = NullIfEmpty(ai.TokenSigningSecret);
        var internalApiSecretConfig = NullIfEmpty(ai.InternalApiSecret);
        _legacySharedSecret = legacySharedSecret;

        var usingLegacyFallback = false;
        if (tokenSigningSecretConfig is not null)
        {
            _signingKeys = AiProxyTokenService.ParseSigningKeys(tokenSigningSecretConfig);
        }
        else if (legacySharedSecret is not null)
        {
            usingLegacyFallback = true;
        }

        if (internalApiSecretConfig is not null)
        {
            _internalApiSecret = FirstCommaValue(internalApiSecretConfig);
        }
        else if (legacySharedSecret is not null)
        {
            _internalApiSecret = legacySharedSecret;
            usingLegacyFallback = true;
        }

        if (usingLegacyFallback)
        {
            _logger.LogWarning(
                "StudyLifeAi:TokenSigningSecret/InternalApiSecret not fully configured - falling back to " +
                "the legacy StudyLifeAi:SharedSecret (audit A5). Set both before removing SharedSecret.");
        }

        if (Enabled)
            _logger.LogInformation(
                "studylife-ai integration active (BaseUrl {BaseUrl}, InternalBaseUrl {InternalBaseUrl})",
                _baseUrl, _internalBaseUrl);
        else if (!string.IsNullOrEmpty(_baseUrl) || _signingKeys is not null || legacySharedSecret is not null || _internalApiSecret is not null)
            _logger.LogWarning("studylife-ai configuration incomplete (BaseUrl and a usable signing + internal-API secret must all be set) - integration stays off");
    }

    public bool Enabled =>
        !string.IsNullOrEmpty(_baseUrl) && (_signingKeys is not null || _legacySharedSecret is not null) && _internalApiSecret is not null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string FirstCommaValue(string value) => value.Split(',')[0].Trim();

    /// <summary>
    /// Pure reverse proxy: forwards the caller's raw request body to studylife-ai's `path`
    /// with a freshly-minted proxy token identifying `userId`, and returns the raw upstream
    /// response for the controller to relay back unchanged (status, content-type, body -
    /// including an SSE stream for /chat, via HttpCompletionOption.ResponseHeadersRead so the
    /// response starts relaying as soon as headers arrive, not after the whole body).
    /// Caller must dispose the returned response.
    /// </summary>
    public async Task<HttpResponseMessage> ProxyAsync(
        string path, int userId, Stream requestBody, string contentType, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}{path}")
        {
            Content = new StreamContent(requestBody),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        var token = _signingKeys is not null
            ? AiProxyTokenService.Mint(userId, _signingKeys, DateTime.UtcNow)
            : AiProxyTokenService.MintLegacy(userId, _legacySharedSecret!, DateTime.UtcNow);
        request.Headers.Add("X-StudyLife-Proxy-Token", token);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>Registers `userId`'s real AiApiKey with studylife-ai, called the moment the
    /// plaintext exists (ApiKeyService.GenerateAiKeyAsync) and retried from the AI key outbox
    /// (BackgroundTaskService.RunAiKeyOutboxAsync, audit A7) until it is confirmed delivered.
    /// Never throws - a studylife-ai outage must not fail key generation itself. Returns true on
    /// confirmed delivery (including the "integration not configured" no-op, same as before the
    /// outbox existed - nothing to retry there) or false on a genuine failure the outbox should
    /// keep retrying.</summary>
    public Task<bool> RegisterKeyAsync(int userId, string aiApiKey, CancellationToken ct) =>
        PostInternalAsync("/internal/register-key",
            new Dictionary<string, string> { ["user_id"] = userId.ToString(), ["ai_api_key"] = aiApiKey }, ct);

    /// <summary>Revokes `userId`'s key from studylife-ai's registry, called on
    /// ApiKeyService.RevokeAiKeyAsync and retried from the AI key outbox. Same never-throws/
    /// bool-success reasoning as RegisterKeyAsync.</summary>
    public Task<bool> RevokeKeyAsync(int userId, CancellationToken ct) =>
        PostInternalAsync("/internal/revoke-key",
            new Dictionary<string, string> { ["user_id"] = userId.ToString() }, ct);

    /// <summary>Requests course-match + tags/summary enrichment for one just-created capture
    /// note from studylife-ai (see BackgroundTaskService.CaptureEnrichment.cs, the only caller).
    /// Returns null on ANY failure (not Enabled, network error, non-success status, unparseable
    /// body) - same never-throws contract as RegisterKeyAsync/RevokeKeyAsync; the caller marks
    /// the note as attempted regardless (see EnrichedAt's doc comment - single attempt, no
    /// retry storm), so a null result here just means the note stays unenriched, not that
    /// anything crashes.</summary>
    public async Task<CaptureEnrichmentResult?> EnrichCaptureAsync(
        int userId, int noteId, string title, string content, string? sourceUrl,
        List<int> activeCourseIds, CancellationToken ct)
    {
        if (!Enabled) return null;
        try
        {
            var requestBody = new EnrichCaptureRequestJson
            {
                UserId = userId.ToString(),
                NoteId = noteId,
                Title = title,
                Content = content,
                SourceUrl = sourceUrl,
                ActiveCourseIds = activeCourseIds,
            };
            var request = new HttpRequestMessage(HttpMethod.Post, $"{_internalBaseUrl}/internal/enrich-capture")
            {
                Content = JsonContent.Create(requestBody),
            };
            request.Headers.Add("X-StudyLife-Shared-Secret", _internalApiSecret);
            var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("studylife-ai /internal/enrich-capture returned {Status} for note {NoteId}", response.StatusCode, noteId);
                return null;
            }
            var json = await response.Content.ReadFromJsonAsync<EnrichCaptureResponseJson>(cancellationToken: ct);
            if (json is null) return null;
            return new CaptureEnrichmentResult(
                json.CourseId, json.CourseConfidence, json.Tags ?? new List<string>(), json.Summary,
                json.RelatedNoteIds ?? new List<int>());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "studylife-ai /internal/enrich-capture call failed for note {NoteId}", noteId);
            return null;
        }
    }

    /// <summary>Which providers and models studylife-ai sends user data to (its
    /// GET /internal/provider-info), cached - see the field comment. Null = unknown: not Enabled,
    /// studylife-ai unreachable and never described, or an older studylife-ai without the
    /// endpoint (404). Callers must treat null as "unknown external provider", never as "no
    /// provider". Never throws.</summary>
    public async Task<AiProviderInfo?> GetProviderInfoAsync(CancellationToken ct)
    {
        if (!Enabled) return null;
        if (_time.GetUtcNow() < _providerInfoNextFetch) return CurrentProviderInfo();

        await _providerInfoLock.WaitAsync(ct);
        try
        {
            // Re-check: another caller may have refreshed while this one waited for the lock.
            if (_time.GetUtcNow() < _providerInfoNextFetch) return CurrentProviderInfo();

            var (fetched, answered) = await FetchProviderInfoAsync(ct);
            var now = _time.GetUtcNow();
            if (fetched is not null)
            {
                _providerInfo = fetched;
                _providerInfoGoodAt = now;
                _providerInfoNextFetch = now + ProviderInfoTtl;
            }
            else
            {
                // The service answered but could not describe itself: unknown, right now.
                if (answered) _providerInfo = null;
                _providerInfoNextFetch = now + ProviderInfoRetryAfter;
            }
            return CurrentProviderInfo();
        }
        finally
        {
            _providerInfoLock.Release();
        }
    }

    // The cached description, unless it is older than ProviderInfoMaxStale.
    private AiProviderInfo? CurrentProviderInfo() =>
        _providerInfo is not null && _time.GetUtcNow() - _providerInfoGoodAt <= ProviderInfoMaxStale
            ? _providerInfo
            : null;

    // Answered = studylife-ai replied (whatever the status); false = no reply at all.
    private async Task<(AiProviderInfo? Info, bool Answered)> FetchProviderInfoAsync(CancellationToken ct)
    {
        try
        {
            // Short deadline of its own: this runs inside user requests (capabilities, consent
            // status), so a hanging studylife-ai must degrade to "unknown", not stall the page.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProviderInfoRequestTimeout);
            var request = new HttpRequestMessage(HttpMethod.Get, $"{_internalBaseUrl}/internal/provider-info");
            request.Headers.Add("X-StudyLife-Shared-Secret", _internalApiSecret);
            using var response = await _http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                // 404 is the expected answer from a studylife-ai that predates the endpoint.
                _logger.LogWarning("studylife-ai /internal/provider-info returned {Status} - provider treated as unknown", response.StatusCode);
                return (null, true);
            }
            var json = await response.Content.ReadFromJsonAsync<ProviderInfoResponseJson>(cancellationToken: timeout.Token);
            if (json?.Roles is not { Count: > 0 } roles) return (null, true);
            return (new AiProviderInfo(
                roles.Select(r => new AiProviderRole(r.Role ?? "", r.Provider ?? "", r.Model ?? "", r.Local)).ToList(),
                json.AnyExternal), true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "studylife-ai /internal/provider-info call failed - provider treated as unknown");
            return (null, false);
        }
    }

    // snake_case, matching studylife-ai's schemas/internal.py ProviderInfoResponse.
    private sealed class ProviderInfoResponseJson
    {
        [JsonPropertyName("roles")] public List<ProviderRoleJson>? Roles { get; set; }
        [JsonPropertyName("any_external")] public bool AnyExternal { get; set; }
    }

    private sealed class ProviderRoleJson
    {
        [JsonPropertyName("role")] public string? Role { get; set; }
        [JsonPropertyName("provider")] public string? Provider { get; set; }
        [JsonPropertyName("model")] public string? Model { get; set; }
        [JsonPropertyName("local")] public bool Local { get; set; }
    }

    // Field names match studylife-ai's schemas/internal.py EnrichCaptureRequest/Response
    // exactly (snake_case) - same manual-matching convention as PostInternalAsync's
    // Dictionary<string,string> bodies above, not a naming-policy-driven serializer, since this
    // internal contract has never used camelCase (unlike StudyLifeNote's alias_generator on the
    // Python side, which exists specifically to match calls INTO StudyAtrium's own API).
    private sealed class EnrichCaptureRequestJson
    {
        [JsonPropertyName("user_id")] public string UserId { get; set; } = "";
        [JsonPropertyName("note_id")] public int NoteId { get; set; }
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("content")] public string Content { get; set; } = "";
        [JsonPropertyName("source_url")] public string? SourceUrl { get; set; }
        [JsonPropertyName("active_course_ids")] public List<int> ActiveCourseIds { get; set; } = new();
    }

    private sealed class EnrichCaptureResponseJson
    {
        [JsonPropertyName("course_id")] public int? CourseId { get; set; }
        [JsonPropertyName("course_confidence")] public double? CourseConfidence { get; set; }
        [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
        [JsonPropertyName("summary")] public string? Summary { get; set; }
        [JsonPropertyName("related_note_ids")] public List<int>? RelatedNoteIds { get; set; }
    }

    /// <summary>Returns true if the call is considered "delivered" - either a genuine 2xx
    /// response, or the integration simply isn't configured (!Enabled), which was already a
    /// silent no-op before the outbox existed and must stay one (an install without
    /// StudyLifeAi:* configured must not accumulate outbox rows forever). False only for an
    /// actual reachability/response failure - that's what the outbox retries.</summary>
    private async Task<bool> PostInternalAsync(string path, Dictionary<string, string> body, CancellationToken ct)
    {
        if (!Enabled) return true;
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{_internalBaseUrl}{path}")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-StudyLife-Shared-Secret", _internalApiSecret);
            var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("studylife-ai {Path} returned {Status}", path, response.StatusCode);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "studylife-ai {Path} call failed", path);
            return false;
        }
    }
}
