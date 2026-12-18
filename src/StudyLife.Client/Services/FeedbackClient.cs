// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.JSInterop;
using StudyLife.Client.Models;
using StudyLife.Shared;

namespace StudyLife.Client.Services;

/// <summary>
/// One client-side entry point for D5/D7 feedback: unified reads (lesson view, stats, history,
/// month index) and the single write path (POST submission). Nothing here writes the legacy
/// PlanLaunchTasks record endpoint. Drafts and unconfirmed submissions are stored per account and
/// per original lesson id (s:&lt;Sessions.Id&gt;) so switching lessons never loses input or the
/// lesson binding, and another account on the same browser never sees them.
/// </summary>
public sealed class FeedbackClient
{
    public const string ApiBase = "api/core-only/feedback";
    private const string DraftPrefix = "studyos-feedback-draft-v1";

    private readonly HttpClient _http;
    private readonly IJSRuntime _js;
    private readonly SessionTokenStore _tokens;
    private readonly Dictionary<string, FeedbackDraft> _draftCache = new(StringComparer.Ordinal);
    private int? _accountId;
    private string? _scopeToken;

    public FeedbackClient(HttpClient http, IJSRuntime js, SessionTokenStore tokens)
    {
        _http = http;
        _js = js;
        _tokens = tokens;
        // A new sign-in / invalidation means a possibly different account: never reuse the
        // in-memory drafts of the previous account. On-disk drafts stay namespaced by account id.
        tokens.OnTokenAvailable += ResetAccountScope;
        tokens.OnSessionInvalidated += ResetAccountScope;
    }

    public int? AccountId => _accountId;

    private void ResetAccountScope()
    {
        _accountId = null;
        _draftCache.Clear();
    }

    /// <summary>Explicit scope switch (also used by account-switch tests).</summary>
    public void SetAccountScope(int? accountId)
    {
        if (_accountId != accountId) _draftCache.Clear();
        _accountId = accountId;
    }

    public async Task<int?> EnsureAccountAsync(CancellationToken ct = default)
    {
        // Defense in depth for a silent sign-out / sign-in that bypasses the events: a changed
        // session token always starts a fresh account scope and drops the previous account's cache.
        if (!string.Equals(_scopeToken, _tokens.Token, StringComparison.Ordinal))
        {
            _accountId = null;
            _draftCache.Clear();
            _scopeToken = _tokens.Token;
        }
        if (_accountId is not null) return _accountId;
        try
        {
            var info = await _http.GetFromJsonAsync<AccountInfoDto>("api/auth/account-info", StudyLifeJson.Options, ct);
            if (info is not null && info.UserId > 0)
            {
                // The cache is always cleared when the account id changes; inner keys include the id anyway.
                _accountId = info.UserId;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            // Account scope unknown (offline): drafts stay in memory under the "anon" scope only.
        }
        return _accountId;
    }

    // ── Unified reads ───────────────────────────────────────────────────────

    public async Task<FeedbackLessonViewDto?> GetLessonAsync(string lessonId, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"{ApiBase}/lessons/{Uri.EscapeDataString(lessonId)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<FeedbackLessonViewDto>(StudyLifeJson.Options, ct);
    }

    public async Task<UnifiedFeedbackStatsDto?> GetStatsAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var url = $"{ApiBase}/stats?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}";
        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<UnifiedFeedbackStatsDto>(StudyLifeJson.Options, ct);
    }

    public async Task<UnifiedFeedbackHistoryDto?> GetHistoryAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var url = $"{ApiBase}/history?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}";
        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<UnifiedFeedbackHistoryDto>(StudyLifeJson.Options, ct);
    }

    public async Task<UnifiedFeedbackMonthsDto?> GetMonthsAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"{ApiBase}/history/months", ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<UnifiedFeedbackMonthsDto>(StudyLifeJson.Options, ct);
    }

    /// <summary>Goal / exam / real mastery overview; null when no gaokao plan was imported (204).</summary>
    public async Task<StudyPlanOverviewDto?> GetPlanAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("api/studyplan", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StudyPlanOverviewDto>(StudyLifeJson.Options, ct);
    }

    // ── The one write path (D5 submission protocol) ─────────────────────────

    public async Task<FeedbackSubmitResponse> SubmitAsync(FeedbackSubmissionDto submission, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(
                $"{ApiBase}/lessons/{Uri.EscapeDataString(submission.LessonId)}/submissions",
                submission, StudyLifeJson.Options, ct);
            FeedbackSaveResultDto? result = null;
            try
            {
                result = await response.Content.ReadFromJsonAsync<FeedbackSaveResultDto>(StudyLifeJson.Options, ct);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException)
            {
                // Non-protocol body (e.g. proxy error page): treat as transport-level failure.
            }
            return new FeedbackSubmitResponse((int)response.StatusCode, result, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            // Outcome unknown: the caller keeps the same submission id and retries with it.
            return new FeedbackSubmitResponse(0, null, ex.Message);
        }
    }

    // ── Drafts (per account + original lesson id) ───────────────────────────

    private string Scope => _accountId?.ToString(CultureInfo.InvariantCulture) ?? "anon";

    private string DraftKey(string lessonId) => $"{DraftPrefix}:{Scope}:{lessonId}";

    private bool Persistable => _accountId is not null;

    public async Task<FeedbackDraft?> LoadDraftAsync(string lessonId)
    {
        var key = DraftKey(lessonId);
        if (_draftCache.TryGetValue(key, out var cached)) return cached;
        if (!Persistable) return null;
        try
        {
            var json = await _js.InvokeAsync<string?>("localStorage.getItem", key);
            if (string.IsNullOrWhiteSpace(json)) return null;
            var draft = JsonSerializer.Deserialize<FeedbackDraft>(json, StudyLifeJson.Options);
            if (draft is not null && draft.Pending is not null && draft.Pending.LessonId != lessonId)
            {
                // A draft can never carry a pending submission for another lesson.
                draft.Pending = null;
            }
            if (draft is not null) _draftCache[key] = draft;
            return draft;
        }
        catch (Exception ex) when (ex is JSException or JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    public async Task SaveDraftAsync(string lessonId, FeedbackDraft draft)
    {
        var key = DraftKey(lessonId);
        _draftCache[key] = draft;
        if (!Persistable) return;
        try
        {
            await _js.InvokeVoidAsync("localStorage.setItem", key, JsonSerializer.Serialize(draft, StudyLifeJson.Options));
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or NotSupportedException)
        {
            // localStorage unavailable: the in-memory draft still survives lesson switches.
        }
    }

    public async Task ClearDraftAsync(string lessonId)
    {
        var key = DraftKey(lessonId);
        _draftCache.Remove(key);
        if (!Persistable) return;
        try
        {
            await _js.InvokeVoidAsync("localStorage.removeItem", key);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or NotSupportedException)
        {
            // best effort
        }
    }
}
