// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using System.Text.Json;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// AI provider settings (V5.3: moved out of the coach page into its own route) plus the history
/// of schedule proposals. The key is write-only; the settings DTO carries only a masked hint.
/// </summary>
public partial class CoachSettings : LocalizedComponentBase<I18nText.CoachText>
{
    [Microsoft.AspNetCore.Components.Inject]
    private HttpClient Http { get; set; } = default!;

    private AiSettingsDto? _settings;
    private List<ScheduleChangeSetDto> _changes = [];
    private bool _loaded;
    private bool _saving;
    private bool _testing;
    private string? _status;
    private bool _statusIsError;
    private string? _testMessage;
    private bool _testOk;

    private string _baseUrl = "";
    private string _model = "";
    private string _apiKey = "";
    private int _timeout = 90;
    private bool _enabled;
    private bool _consent;
    private bool _saved;

    protected override async Task OnTextLoadedAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        _loaded = false;
        try
        {
            _settings = await Http.GetFromJsonAsync<AiSettingsDto>("api/ai/settings");
            if (_settings is not null)
            {
                _baseUrl = _settings.BaseUrl;
                _model = _settings.Model;
                _timeout = _settings.TimeoutSeconds;
                _enabled = _settings.Enabled;
                _consent = _settings.ConsentGivenAt is not null;
            }

            await LoadChangesAsync();
        }
        catch (HttpRequestException)
        {
            SetStatus(T.LoadError, true);
        }

        _loaded = true;
    }

    private async Task LoadChangesAsync()
    {
        try
        {
            _changes = await Http.GetFromJsonAsync<List<ScheduleChangeSetDto>>("api/ai/schedule/changes") ?? [];
        }
        catch (HttpRequestException)
        {
            _changes = [];
        }
    }

    private async Task SaveAsync()
    {
        _saving = true;
        _saved = false;
        SetStatus(null, false);
        try
        {
            var dto = new AiSettingsUpdateDto
            {
                BaseUrl = _baseUrl,
                Model = _model,
                ApiKey = string.IsNullOrWhiteSpace(_apiKey) ? null : _apiKey,
                TimeoutSeconds = _timeout,
                Enabled = _enabled,
                ConsentGiven = _consent,
            };
            var response = await Http.PutAsJsonAsync("api/ai/settings", dto);
            if (response.IsSuccessStatusCode)
            {
                _settings = await response.Content.ReadFromJsonAsync<AiSettingsDto>();
                _apiKey = "";
                _saved = true;
            }
            else
            {
                SetStatus(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetStatus(T.SaveError, true);
        }
        finally
        {
            _saving = false;
        }
    }

    private async Task TestAsync()
    {
        _testing = true;
        _testMessage = null;
        try
        {
            var result = await Http.PostAsJsonAsync("api/ai/test", new { });
            var dto = await result.Content.ReadFromJsonAsync<AiTestResultDto>();
            if (dto is not null)
            {
                _testOk = dto.Ok;
                _testMessage = dto.Message;
            }
        }
        catch (HttpRequestException)
        {
            _testOk = false;
            _testMessage = T.TestFail;
        }
        finally
        {
            _testing = false;
        }
    }

    private void SetStatus(string? text, bool isError)
    {
        _status = text;
        _statusIsError = isError;
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body)) return $"HTTP {(int)response.StatusCode}";
            try
            {
                var text = JsonSerializer.Deserialize<string>(body);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (JsonException)
            {
                // not a bare string body - fall through
            }

            return body.Length > 400 ? body[..400] : body;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return $"HTTP {(int)response.StatusCode}";
        }
    }

    private string StatusClass(string status) => status switch
    {
        "applied" => "applied",
        "rolled_back" => "rolled_back",
        _ => "",
    };

    private string ChangeStatusLabel(string status) => status switch
    {
        "applied" => T.HistoryStatusApplied,
        "rolled_back" => T.HistoryStatusRolledBack,
        "draft" => T.HistoryStatusDraft,
        _ => status,
    };
}
