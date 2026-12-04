// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// V5.3 coach picker: head coach plus one entry per Gaokao subject. Every coach owns its own
/// conversations; the provider settings/consent live on /coach/settings so the picker stays a
/// study surface instead of a configuration page. The conversation counts/previews come from the
/// same session list the per-coach page uses (one request, no extra per-role calls).
/// </summary>
public partial class Coach : LocalizedComponentBase<I18nText.CoachText>
{
    [Microsoft.AspNetCore.Components.Inject]
    private HttpClient Http { get; set; } = default!;

    private List<AiCoachRoleDto> _coaches = [];
    private Dictionary<string, (int Count, string Title)> _recent = new(StringComparer.Ordinal);
    private bool _loaded;
    private bool _error;
    private bool? _configured;

    protected override async Task OnTextLoadedAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        _loaded = false;
        _error = false;
        try
        {
            _coaches = await Http.GetFromJsonAsync<List<AiCoachRoleDto>>(
                "api/ai/coaches", StudyLifeJson.Options) ?? [];
            var sessions = await Http.GetFromJsonAsync<List<AiCoachSessionDto>>(
                "api/ai/sessions?limit=100", StudyLifeJson.Options) ?? [];
            _recent = sessions
                .Where(s => !s.Archived)
                .GroupBy(s => s.RoleId, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => (g.Count(), string.IsNullOrWhiteSpace(g.First().Title) ? "" : g.First().Title),
                    StringComparer.Ordinal);
        }
        catch (HttpRequestException)
        {
            _error = true;
        }

        try
        {
            var settings = await Http.GetFromJsonAsync<AiSettingsDto>("api/ai/settings", StudyLifeJson.Options);
            _configured = settings is { HasApiKey: true, Enabled: true } && settings.ConsentGivenAt is not null;
        }
        catch (HttpRequestException)
        {
            _configured = null;
        }

        _loaded = true;
    }

    private static string ThreadsUrl(string key) => $"/coach/{key}";

    private string? RecentTitle(string key) =>
        _recent.TryGetValue(key, out var recent) && !string.IsNullOrWhiteSpace(recent.Title)
            ? recent.Title
            : null;

    private int RecentCount(string key) => _recent.TryGetValue(key, out var recent) ? recent.Count : 0;

    private static string Glyph(string key) => key switch
    {
        "head_coach" => "✦",
        "chinese" => "文",
        "math" => "数",
        "english" => "英",
        "physics" => "物",
        "chem" => "化",
        "bio" => "生",
        _ => "✦",
    };
}
