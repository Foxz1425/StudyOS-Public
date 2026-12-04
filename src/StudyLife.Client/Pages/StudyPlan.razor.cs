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

    private StudyPlanOverviewDto? _overview;
    private PlanImportPreviewDto? _preview;
    private bool _loaded;
    private bool _previewing;
    private bool _applying;
    private bool _confirmReplace;
    private string? _message;
    private bool _messageIsError;

    protected override async Task OnTextLoadedAsync() => await LoadAsync();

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
