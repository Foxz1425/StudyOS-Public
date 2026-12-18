// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// Demo Gaokao plan overview: import preview/apply plus the frozen plan structure (phases, weeks,
/// subjects, timetable templates, maths catalogue, exam results, mastery). Read-only against the
/// plan API; the only writes are the import itself and nothing that touches actual progress.
/// </summary>
public partial class StudyPlan : LocalizedComponentBase<I18nText.StudyPlanText>
{
    [Microsoft.AspNetCore.Components.Inject]
    private HttpClient Http { get; set; } = default!;

    [Microsoft.AspNetCore.Components.Inject]
    private AppStateService State { get; set; } = default!;

    private StudyPlanOverviewDto? _overview;
    private PlanImportPreviewDto? _preview;
    private AutoScheduleStatusDto? _auto;
    private ScheduleProposalDto? _autoDetail;
    private int? _autoDetailId;
    private bool _loaded;
    private bool _previewing;
    private bool _applying;
    private bool _confirmReplace;
    private bool _autoBusy;
    private string? _message;
    private bool _messageIsError;
    private string? _autoMessage;
    private bool _autoMessageIsError;

    protected override async Task OnTextLoadedAsync()
    {
        await LoadAsync();
        await LoadAutoAsync();
    }

    private async Task LoadAsync()
    {
        _loaded = false;
        try
        {
            var response = await Http.GetAsync("api/studyplan");
            _overview = response.StatusCode == HttpStatusCode.NoContent
                ? null
                : await response.Content.ReadFromJsonAsync<StudyPlanOverviewDto>();
        }
        catch (HttpRequestException)
        {
            _overview = null;
        }
        _loaded = true;
    }

    private async Task LoadAutoAsync()
    {
        try
        {
            var response = await Http.GetAsync("api/studyplan/auto-schedule");
            _auto = response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<AutoScheduleStatusDto>()
                : null;
        }
        catch (HttpRequestException)
        {
            _auto = null;
        }
    }

    private async Task EnableAutoAsync()
    {
        if (_autoBusy) return;
        _autoBusy = true;
        _autoMessage = null;
        try
        {
            var response = await Http.PostAsJsonAsync("api/studyplan/auto-schedule/enable", new { });
            if (response.IsSuccessStatusCode)
            {
                _auto = await response.Content.ReadFromJsonAsync<AutoScheduleStatusDto>();
                _autoDetail = null;
                _autoDetailId = null;
                if (_auto?.LastStatus == "error")
                    SetAutoMessage(_auto.LastMessage.Length > 0 ? _auto.LastMessage : T.AutoError, true);
                else
                    SetAutoMessage(T.AutoEnabledMessage, false);
                await State.RefreshSessionsFromServerAsync();
            }
            else
            {
                SetAutoMessage(await ReadAutoErrorAsync(response), true);
                await LoadAutoAsync();
            }
        }
        catch (HttpRequestException)
        {
            SetAutoMessage(T.AutoError, true);
        }
        finally
        {
            _autoBusy = false;
        }
    }

    private async Task PauseAutoAsync()
    {
        if (_autoBusy) return;
        _autoBusy = true;
        _autoMessage = null;
        try
        {
            var response = await Http.PostAsJsonAsync("api/studyplan/auto-schedule/pause", new { });
            if (response.IsSuccessStatusCode)
            {
                _auto = await response.Content.ReadFromJsonAsync<AutoScheduleStatusDto>();
                SetAutoMessage(T.AutoPausedMessage, false);
            }
            else
            {
                SetAutoMessage(await ReadAutoErrorAsync(response), true);
                await LoadAutoAsync();
            }
        }
        catch (HttpRequestException)
        {
            SetAutoMessage(T.AutoError, true);
        }
        finally
        {
            _autoBusy = false;
        }
    }

    private async Task UndoAutoAsync(int changeSetId)
    {
        if (_autoBusy) return;
        _autoBusy = true;
        _autoMessage = null;
        try
        {
            var response = await Http.PostAsJsonAsync(
                $"api/studyplan/auto-schedule/changes/{changeSetId}/undo", new { });
            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<AutoScheduleUndoResultDto>();
                if (result is not null)
                {
                    _auto = result.Status;
                    var text = string.Format(T.AutoUndoMessage, result.Rollback.RemovedCount);
                    if (result.Rollback.KeptReasons.Count > 0)
                        text += " " + T.AutoKeptReasons + " " + string.Join("；", result.Rollback.KeptReasons);
                    SetAutoMessage(text, false);
                }
                _autoDetail = null;
                _autoDetailId = null;
                await State.RefreshSessionsFromServerAsync();
            }
            else
            {
                SetAutoMessage(await ReadAutoErrorAsync(response), true);
                await LoadAutoAsync();
            }
        }
        catch (HttpRequestException)
        {
            SetAutoMessage(T.AutoError, true);
        }
        finally
        {
            _autoBusy = false;
        }
    }

    private async Task ToggleAutoChangeAsync(int changeSetId)
    {
        if (_autoDetailId == changeSetId)
        {
            _autoDetailId = null;
            _autoDetail = null;
            return;
        }
        try
        {
            var response = await Http.GetAsync($"api/studyplan/auto-schedule/changes/{changeSetId}");
            if (response.IsSuccessStatusCode)
            {
                _autoDetail = await response.Content.ReadFromJsonAsync<ScheduleProposalDto>();
                _autoDetailId = _autoDetail is null ? null : changeSetId;
            }
        }
        catch (HttpRequestException)
        {
            _autoMessage = T.AutoError;
            _autoMessageIsError = true;
        }
    }

    private string AutoEnabledLabel =>
        _auto?.Enabled == true ? T.AutoStatusOn : _auto?.PausedAt is not null ? T.AutoStatusPaused : T.AutoStatusOff;

    private string AutoChangeStatusLabel(string status) => status switch
    {
        "applied" => T.AutoChangeApplied,
        "rolled_back" => T.AutoChangeRolledBack,
        "rejected" => T.AutoChangeRejected,
        "superseded" => T.AutoChangeSuperseded,
        _ => status,
    };

    private void SetAutoMessage(string text, bool isError)
    {
        _autoMessage = text;
        _autoMessageIsError = isError;
    }

    private static async Task<string> ReadAutoErrorAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(body)) return $"HTTP {(int)response.StatusCode}";
        try
        {
            var text = System.Text.Json.JsonSerializer.Deserialize<string>(body);
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        catch (System.Text.Json.JsonException)
        {
            // fall through to the raw body
        }
        return body.Length > 400 ? body[..400] : body;
    }

    private async Task PreviewAsync()
    {
        _previewing = true;
        _message = null;
        try
        {
            var response = await Http.PostAsJsonAsync("api/studyplan/import/preview", new { });
            _preview = await response.Content.ReadFromJsonAsync<PlanImportPreviewDto>();
            _confirmReplace = false;
        }
        catch (HttpRequestException)
        {
            SetMessage(T.LoadError, true);
        }
        finally
        {
            _previewing = false;
        }
    }

    private async Task ApplyAsync()
    {
        if (_preview is null) return;
        _applying = true;
        _message = null;
        try
        {
            var response = await Http.PostAsJsonAsync("api/studyplan/import/apply",
                new PlanImportApplyRequestDto
                {
                    SeedHash = _preview.SeedHash,
                    AllowReplace = _preview.IsUpdate ? _confirmReplace : false,
                });
            var result = await response.Content.ReadFromJsonAsync<PlanImportResultDto>();
            if (response.IsSuccessStatusCode && result is not null)
            {
                SetMessage(result.Status == "noop" ? T.ApplyNoOp : T.ApplySuccess, false);
                _preview = null;
                await LoadAsync();
            }
            else if (result is not null)
            {
                _preview.Issues = result.Issues;
                SetMessage(result.Status == "conflict" ? T.ApplyConflict : T.ApplyError, true);
            }
            else
            {
                SetMessage(T.ApplyError, true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.ApplyError, true);
        }
        finally
        {
            _applying = false;
        }
    }

    private void SetMessage(string text, bool isError)
    {
        _message = text;
        _messageIsError = isError;
    }

    private int DaysToExam =>
        _overview?.ExamFirstDay is DateTime exam ? Math.Max(0, (int)(exam.Date - DateTime.Today).TotalDays) : 0;

    private string MasteryLabel(string level) =>
        string.Equals(level, "unassessed", StringComparison.OrdinalIgnoreCase) ? T.MasteryUnassessed : level;

    private string TimetableWeekdays(string isoWeekdays) =>
        isoWeekdays.Replace(" ", "") == "1,3,5" ? T.WeekdaysMonWedFri : T.WeekdaysTueThuSat;

    private string DateText(DateTime? value) => value is DateTime date ? LocalDate.Short(date) : "—";
}
