// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// Conversation list of one coach (head coach or one Gaokao subject). Sessions are persisted on
/// the server per user, so they survive a reload, an app restart and a device switch. The list
/// comes from the V5.3 teaching core (<c>api/ai/sessions</c>); a session opened from today's task
/// stores the task anchor at creation time, so every later turn still carries that context.
/// </summary>
public partial class CoachThreads : LocalizedComponentBase<I18nText.CoachText>
{
    [Microsoft.AspNetCore.Components.Parameter]
    public string CoachKey { get; set; } = "";

    [Microsoft.AspNetCore.Components.Inject]
    private HttpClient Http { get; set; } = default!;

    [Microsoft.AspNetCore.Components.Inject]
    private Microsoft.AspNetCore.Components.NavigationManager Nav { get; set; } = default!;

    private AiCoachRoleDto? _coach;
    private List<AiCoachSessionDto> _sessions = [];
    private bool _loaded;
    private bool _error;
    private bool _creating;
    private bool _ask;
    private string? _taskKey;
    private string? _notice;

    protected override async Task OnTextLoadedAsync()
    {
        var query = new Uri(Nav.Uri).Query;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]);
            var value = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
            if (key == "ask") _ask = value == "1";
            if (key == "taskKey") _taskKey = value;
        }

        await LoadAsync();

        // "Ask this subject's teacher" from the today page: reuse the existing conversation for
        // this exact task (so the history stays in one place), otherwise open a new one anchored
        // to it. Every turn of an anchored session carries the task context.
        if (_ask && !_error)
        {
            var existing = !string.IsNullOrWhiteSpace(_taskKey)
                ? _sessions.FirstOrDefault(s => !s.Archived
                    && string.Equals(s.TaskKey, _taskKey, StringComparison.Ordinal))
                : null;
            if (existing is not null)
            {
                Nav.NavigateTo(ChatUrl(existing.Id));
            }
            else
            {
                await NewThreadAsync();
            }
        }
    }

    private async Task LoadAsync()
    {
        _loaded = false;
        _error = false;
        try
        {
            var coaches = await Http.GetFromJsonAsync<List<AiCoachRoleDto>>(
                "api/ai/coaches", StudyLifeJson.Options) ?? [];
            _coach = coaches.FirstOrDefault(c => string.Equals(c.Id, CoachKey, StringComparison.Ordinal));
            if (_coach is null)
            {
                _error = true;
            }
            else
            {
                _sessions = await Http.GetFromJsonAsync<List<AiCoachSessionDto>>(
                    $"api/ai/sessions?roleId={Uri.EscapeDataString(CoachKey)}&limit=100",
                    StudyLifeJson.Options) ?? [];
            }
        }
        catch (HttpRequestException)
        {
            _error = true;
        }

        _loaded = true;
    }

    private async Task NewThreadAsync()
    {
        _creating = true;
        _notice = null;
        try
        {
            var created = await CreateAsync(_taskKey);
            if (created is null && !string.IsNullOrWhiteSpace(_taskKey))
            {
                // The task may no longer exist (old link, reassigned plan). The conversation can
                // still be opened, just without the task anchor - never a silent failure.
                created = await CreateAsync(null);
                _notice = created is null ? null : T.TaskContextDropped;
            }

            if (created is not null)
            {
                Nav.NavigateTo(ChatUrl(created.Id));
                return;
            }
        }
        catch (HttpRequestException)
        {
            // fall through to the inline error below
        }

        _creating = false;
        _error = true;
    }

    private async Task<AiCoachSessionDto?> CreateAsync(string? taskKey)
    {
        var response = await Http.PostAsJsonAsync("api/ai/sessions", new CreateAiCoachSessionRequestDto
        {
            RoleId = CoachKey,
            TaskKey = taskKey,
        }, StudyLifeJson.Options);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<AiCoachSessionDto>(StudyLifeJson.Options);
    }

    private string ChatUrl(int sessionId) => $"/coach/{CoachKey}/{sessionId}";

    private string SessionTitle(AiCoachSessionDto session) =>
        string.IsNullOrWhiteSpace(session.Title) ? T.NewConversation : session.Title;

    private static DateTime SessionStamp(AiCoachSessionDto session) => session.LastMessageAt ?? session.UpdatedAt;
}
