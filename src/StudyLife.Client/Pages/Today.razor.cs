// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// Quiet Focus execution page ("/today"): the current task, its subject/teacher, a thin-line focus
/// timer, the steps the task itself describes, its cloud resources (Baidu Netdisk links the user
/// bound himself), the attempt gate for answers/explanations and the record sheet. Content lives in
/// the user's Netdisk account - this page only opens links in the browser; it never downloads,
/// proxies or scans anything.
///
/// The timer is anchored on the SERVER (PlanLaunchTaskEntity.RunStartedAt/AccumulatedSeconds): a
/// background tab, a reload, a killed app process or a second device all compute the same elapsed
/// time. The 1 s ticker below only repaints the digits - it never keeps the time.
/// </summary>
public partial class Today : LocalizedComponentBase<I18nText.TodayText>
{
    [Inject] private HttpClient Http { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private FeedbackClient Feedback { get; set; } = default!;

    /// <summary>Deep link from the dashboard card: preselect the task and prefill the minutes.</summary>
    [SupplyParameterFromQuery(Name = "session")] public int? SessionQuery { get; set; }

    [SupplyParameterFromQuery(Name = "minutes")] public int? MinutesQuery { get; set; }

    /// <summary>"结束并记录" from the home card opens the record sheet right away.</summary>
    [SupplyParameterFromQuery(Name = "record")] public int? RecordQuery { get; set; }

    private const double TimerRadius = 57;
    private static readonly Regex FirstNumber = new(@"\d+", RegexOptions.Compiled);
    private static readonly double TimerCircumference = 2 * Math.PI * TimerRadius;

    private StudyDayDto? _day;
    private List<StudyMaterialItemDto> _materials = [];
    private bool _loaded;
    private bool _busy;
    private string? _message;
    private bool _messageIsError;
    private int? _selectedSessionId;

    private LaunchImportPreviewDto? _preview;
    private bool _previewing;
    private bool _applying;

    private string _modeDraft = "normal";
    private string _shiftDraft = "60";

    private string? _bindingKey;
    private string _bindUrl = "";
    private string _bindKind = "file";
    private string _bindFile = "";

    // U3: unified D7 views for today's tasks (same source as the records page and the sheet).
    private readonly Dictionary<int, FeedbackLessonViewDto> _unifiedViews = [];
    private string? _sheetLessonId;
    private string? _sheetSubjectHint;
    private string? _sheetTopicHint;
    private DateTimeOffset? _sheetStartsHint;
    private DateTimeOffset? _sheetEndsHint;
    private int? _sheetSuggestedMinutes;
    private string? _draftLessonId;
    private string? _draftLabel;
    private bool _prefillUsed;

    private PeriodicTimer? _ticker;
    private CancellationTokenSource? _tickerCts;

    private StudyDayTaskDto? Selected =>
        _day?.Tasks.FirstOrDefault(t => t.SessionId == _selectedSessionId);

    private StudyDayTaskDto? CurrentTask =>
        _day?.Tasks.FirstOrDefault(t => t.SessionId == _day.CurrentTaskSessionId);

    private FeedbackLessonViewDto? UnifiedSelected =>
        Selected is { } task && _unifiedViews.TryGetValue(task.SessionId, out var view) ? view : null;

    private bool IsRest => _day?.Mode == "rest" || (_day?.IsRestDay == true && _day?.HasLaunchPlan != true);

    private static string ModeLabel(string label, int minutes) =>
        FirstNumber.Replace(label, minutes.ToString(CultureInfo.InvariantCulture), 1);

    private int DoneCount => _day?.Tasks.Count(t =>
        _unifiedViews.TryGetValue(t.SessionId, out var view) ? view.Record?.Completed == true : t.IsCompleted) ?? 0;

    /// <summary>True while the server holds a running anchor for the selected task.</summary>
    private bool IsRunning => Selected?.RunStartedAt is not null;

    /// <summary>Elapsed study seconds of the selected task, computed from the server anchor.</summary>
    private int ElapsedSeconds
    {
        get
        {
            if (Selected is not { } task) return 0;
            var banked = task.AccumulatedSeconds;
            if (task.RunStartedAt is not { } anchor) return banked;
            return banked + (int)Math.Max(0, (DateTime.Now - anchor).TotalSeconds);
        }
    }

    private string ElapsedLabel => FormatDuration(ElapsedSeconds);

    private static double TimerProgressPercent(int plannedMinutes, int elapsedSeconds)
    {
        if (plannedMinutes <= 0) return 0;
        return Math.Clamp(elapsedSeconds / 60.0 / plannedMinutes * 100.0, 0, 100);
    }

    private double TimerOffset => TimerCircumference * (1 - TimerProgressPercent(Selected?.PlannedMinutes ?? 0, ElapsedSeconds) / 100.0);

    protected override async Task OnInitializingAsync()
    {
        _tickerCts = new CancellationTokenSource();
        _ticker = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _ = RunTickerAsync(_ticker, _tickerCts.Token);
    }

    protected override async Task OnTextLoadedAsync() => await LoadAsync();

    private async Task RunTickerAsync(PeriodicTimer timer, CancellationToken token)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!IsRunning || _sheetLessonId is not null) continue;
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed with the page.
        }
    }

    private async Task LoadAsync()
    {
        _loaded = false;
        try
        {
            var response = await Http.GetAsync($"api/studyplan/day?date={DateTime.Today:yyyy-MM-dd}");
            _day = response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<StudyDayDto>(StudyLifeJson.Options)
                : null;
            if (_day is not null)
            {
                _modeDraft = _day.Mode;
                if (_day.Mode == "shift" && _day.ShiftMinutes > 0) _shiftDraft = _day.ShiftMinutes.ToString();
                if (_selectedSessionId is null || _day.Tasks.All(t => t.SessionId != _selectedSessionId))
                    _selectedSessionId = _day.CurrentTaskSessionId ?? _day.Tasks.FirstOrDefault(t => !t.IsCompleted)?.SessionId
                                         ?? _day.Tasks.FirstOrDefault()?.SessionId;
                if (SessionQuery is { } requested && _day.Tasks.Any(t => t.SessionId == requested))
                    _selectedSessionId = requested;
                await LoadUnifiedViewsAsync();
                if (RecordQuery == 1 && Selected is not null && _sheetLessonId is null)
                    OpenRecordSheet();
                await CheckDraftsAsync();
            }
            await LoadMaterialsAsync();
        }
        catch (HttpRequestException)
        {
            _message = T.LoadError;
            _messageIsError = true;
        }
        _loaded = true;
    }

    private async Task LoadMaterialsAsync()
    {
        try
        {
            _materials = await Http.GetFromJsonAsync<List<StudyMaterialItemDto>>("api/studyplan/materials?days=2", StudyLifeJson.Options) ?? [];
        }
        catch (HttpRequestException)
        {
            _materials = [];
        }
    }

    // ── Launch import ───────────────────────────────────────────────────────

    private async Task PreviewLaunchAsync()
    {
        _previewing = true;
        _message = null;
        try
        {
            var response = await Http.PostAsJsonAsync("api/studyplan/launch/preview", new { });
            _preview = await response.Content.ReadFromJsonAsync<LaunchImportPreviewDto>(StudyLifeJson.Options);
        }
        catch (HttpRequestException)
        {
            SetMessage(T.LaunchError, true);
        }
        finally
        {
            _previewing = false;
        }
    }

    private async Task ApplyLaunchAsync()
    {
        _applying = true;
        _message = null;
        try
        {
            var response = await Http.PostAsJsonAsync("api/studyplan/launch/apply", new { });
            var result = await response.Content.ReadFromJsonAsync<LaunchImportResultDto>(StudyLifeJson.Options);
            if (response.IsSuccessStatusCode && result is not null)
            {
                SetMessage(result.Status == "noop" ? T.LaunchResultNoop : T.LaunchResultApplied, false);
                _preview = null;
                await LoadAsync();
            }
            else
            {
                SetMessage(result?.Message ?? T.LaunchError, true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.LaunchError, true);
        }
        finally
        {
            _applying = false;
        }
    }

    // ── Selection / mode ────────────────────────────────────────────────────

    private void Select(StudyDayTaskDto task)
    {
        if (task.SessionId == _selectedSessionId) return;
        _selectedSessionId = task.SessionId;
        _bindingKey = null;
    }

    /// <summary>Loads the unified D7 view for every task of the day so state chips and rows use
    /// the same source as the record sheet and the records page (D5 explicit duration + legacy fallback).</summary>
    private async Task LoadUnifiedViewsAsync()
    {
        if (_day is null) return;
        try { await Feedback.EnsureAccountAsync(); } catch { /* account scope is best effort */ }
        foreach (var task in _day.Tasks)
        {
            try
            {
                var view = await Feedback.GetLessonAsync("s:" + task.SessionId);
                if (view is not null) _unifiedViews[task.SessionId] = view;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                // one missing view must not take the whole Today page down; old state stays as fallback
            }
        }
    }

    private async Task CheckDraftsAsync()
    {
        _draftLessonId = null;
        _draftLabel = null;
        if (_day is null) return;
        FeedbackDraft? newest = null;
        StudyDayTaskDto? newestTask = null;
        foreach (var task in _day.Tasks)
        {
            try
            {
                var draft = await Feedback.LoadDraftAsync("s:" + task.SessionId);
                if (draft is null) continue;
                if (newest is null || draft.SavedAt > newest.SavedAt)
                {
                    newest = draft;
                    newestTask = task;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // ignore
            }
        }
        if (newest is not null && newestTask is not null)
        {
            _draftLessonId = "s:" + newestTask.SessionId;
            _draftLabel = newestTask.SubjectName + " · " + (string.IsNullOrWhiteSpace(newestTask.Title) ? "未命名课题" : newestTask.Title);
        }
    }

    /// <summary>One-tap load mode: reduced/minimum/rest apply immediately, "shift" opens the
    /// minutes field first (moving real calendar rows needs an explicit number).</summary>
    private async Task PickModeAsync(string mode)
    {
        _modeDraft = mode;
        if (mode == "shift")
        {
            StateHasChanged();
            return;
        }
        await ApplyModeAsync();
    }

    private async Task ApplyModeAsync()
    {
        _busy = true;
        try
        {
            var shift = int.TryParse(_shiftDraft, out var value) ? Math.Clamp(value, 1, 240) : 60;
            var response = await Http.PutAsJsonAsync("api/studyplan/day/mode", new SetStudyDayModeRequestDto
            {
                Date = DateTime.Today,
                Mode = _modeDraft,
                ShiftMinutes = shift,
            });
            if (response.IsSuccessStatusCode)
            {
                _day = await response.Content.ReadFromJsonAsync<StudyDayDto>(StudyLifeJson.Options);
                SetMessage(null, false);
            }
            else
            {
                SetMessage(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.LoadError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    // ── Server-anchored run ─────────────────────────────────────────────────

    /// <summary>Start (or continue): the server stores the anchor, then the first openable
    /// resource is opened in the user's own browser session.</summary>
    private async Task StartRunAsync()
    {
        var task = Selected;
        if (task is null || IsRunning) return;
        await SetRunAsync(true);
        var opened = await OpenPrimaryAsync(task);
        SetMessage(opened ? null : T.NoResourceHint, !opened);
        StateHasChanged();
    }

    private async Task PauseRunAsync()
    {
        if (Selected is null || !IsRunning) return;
        await SetRunAsync(false);
    }

    private async Task SetRunAsync(bool running)
    {
        var task = Selected;
        if (task is null) return;
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/tasks/{task.SessionId}/run",
                new StudyTaskRunRequestDto { Running = running });
            if (response.IsSuccessStatusCode)
            {
                _day = await response.Content.ReadFromJsonAsync<StudyDayDto>(StudyLifeJson.Options);
            }
            else
            {
                SetMessage(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.LoadError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    // ── Record sheet ────────────────────────────────────────────────────────

    private void OpenRecordSheet()
    {
        var task = Selected;
        if (task is null) return;
        var elapsed = ElapsedSeconds;
        var timerMinutes = (int)Math.Round(elapsed / 60.0, MidpointRounding.AwayFromZero);
        int? suggestion;
        if (MinutesQuery is { } minutes && minutes > 0 && !_prefillUsed)
        {
            // Deep link from the home card: only a prefill for "部分学习"; nothing is saved
            // until the student explicitly submits the sheet.
            suggestion = Math.Min(minutes, 1440);
            _prefillUsed = true;
        }
        else
        {
            suggestion = timerMinutes > 0 ? timerMinutes : null;
        }
        _message = null;
        OpenSheetFor(task, suggestion);
    }

    private void OpenSheetFor(StudyDayTaskDto task, int? suggestedMinutes)
    {
        // The original lesson id is captured here once. A bell or the next class never changes
        // this binding while the sheet is open.
        _sheetLessonId = "s:" + task.SessionId;
        _sheetSubjectHint = task.SubjectName;
        _sheetTopicHint = string.IsNullOrWhiteSpace(task.Title) ? task.SubjectName : task.Title;
        _sheetStartsHint = FeedbackLabels.Beijing(task.Start);
        _sheetEndsHint = FeedbackLabels.Beijing(task.End);
        _sheetSuggestedMinutes = suggestedMinutes;
    }

    private Task OpenRecordSheetAsync()
    {
        OpenRecordSheet();
        return Task.CompletedTask;
    }

    private void OpenDraftAsync()
    {
        if (_draftLessonId is null || _day is null) return;
        var task = _day.Tasks.FirstOrDefault(t => "s:" + t.SessionId == _draftLessonId);
        if (task is not null) OpenSheetFor(task, null);
    }

    private void CloseRecordSheet() => _sheetLessonId = null;

    private async Task OnFeedbackSavedAsync(FeedbackLessonViewDto view)
    {
        if (view.Lesson.LessonId.StartsWith("s:", StringComparison.Ordinal)
            && int.TryParse(view.Lesson.LessonId.AsSpan(2), out var sessionId))
        {
            _unifiedViews[sessionId] = view;
        }
        await LoadUnifiedViewsAsync();
        await CheckDraftsAsync();
        SetMessage(T.RecordSaved, false);
        StateHasChanged();
    }

    // ── Resources ───────────────────────────────────────────────────────────

    private async Task<bool> OpenPrimaryAsync(StudyDayTaskDto task)
    {
        var asset = task.Primary.FirstOrDefault(a => !string.IsNullOrEmpty(a.OpenUrl));
        if (asset?.OpenUrl is null) return false;
        await OpenUrlAsync(asset.OpenUrl);
        return true;
    }

    private async Task OpenUrlAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            await JS.InvokeVoidAsync("studylifeOpenUrl", url);
        }
        catch (JSException)
        {
            SetMessage(url, true);
        }
    }

    private async Task CopyAsync(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        await JS.InvokeVoidAsync("studylifeCopyText", text);
        SetMessage(T.Copied, false);
    }

    private void BeginBinding(StudyTaskAssetDto asset)
    {
        _bindingKey = asset.Key;
        // A locked answer/explanation resource has no URL in the payload; the form stays empty
        // so a rebind cannot reveal the gated link.
        _bindUrl = asset.Locked ? "" : asset.OpenUrl ?? "";
        _bindKind = asset.LinkKind == "file" ? "file"
            : asset.LinkKind is "folder" or "root_folder" ? "folder"
            : asset.MediaKind is "pdf" or "video" or "paper" or "answer" or "practice" ? "file"
            : "folder";
        _bindFile = asset.FileNameToFind;
    }

    private async Task SaveBindingAsync(string key)
    {
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/assets/{key}/bind", new BindLaunchAssetRequestDto
            {
                Url = _bindUrl,
                LinkKind = _bindKind,
                FileName = string.IsNullOrWhiteSpace(_bindFile) ? null : _bindFile,
            });
            if (response.IsSuccessStatusCode)
            {
                _bindingKey = null;
                await LoadAsync();
                SetMessage(T.BindingSaved, false);
            }
            else
            {
                SetMessage(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.BindingError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task UnbindAsync(string key)
    {
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/assets/{key}/unbind", new { });
            if (response.IsSuccessStatusCode)
            {
                await LoadAsync();
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.BindingError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    // ── Attempt gate ────────────────────────────────────────────────────────

    private async Task MarkAttemptAsync(bool attempted)
    {
        var task = Selected;
        if (task is null) return;
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/tasks/{task.SessionId}/attempt",
                new StudyTaskAttemptRequestDto { Attempted = attempted });
            if (response.IsSuccessStatusCode)
            {
                _day = await response.Content.ReadFromJsonAsync<StudyDayDto>(StudyLifeJson.Options);
            }
            else
            {
                SetMessage(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.LoadError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    // ── Presentation helpers ────────────────────────────────────────────────

    /// <summary>The task's own instruction sentences, shown as guidance steps. No state is
    /// invented: a step is never marked done here.</summary>
    private static List<(string Text, int Index)> Steps(StudyDayTaskDto task)
    {
        var source = string.IsNullOrWhiteSpace(task.Instructions) ? task.FirstAction : task.Instructions;
        if (string.IsNullOrWhiteSpace(source)) return [];
        var parts = source.Split(['；', '。', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(4)
            .ToList();
        var steps = new List<(string, int)>();
        for (var i = 0; i < parts.Count; i++) steps.Add((parts[i], i));
        return steps;
    }

    private static string MediaIcon(string mediaKind) => mediaKind switch
    {
        "pdf" or "paper" => "▤",
        "video" => "▶",
        "answer" => "✓",
        "practice" => "✎",
        "study_material" => "◫",
        "folder" => "▣",
        _ => "◻",
    };

    private string AssetMeta(StudyTaskAssetDto asset)
    {
        var source = asset.Breadcrumb.Count > 0 ? string.Join(" / ", asset.Breadcrumb) : asset.RootDisplayName;
        var state = BindingStateText(asset);
        return string.IsNullOrWhiteSpace(source) ? state : $"{source} · {state}";
    }

    /// <summary>Subject line of the focus page: the subject only - the task type in the data is
    /// an English slug (recall / diagnose_then_learn) and does not belong on a calm header.</summary>
    private string SubjectLine(StudyDayTaskDto task) => task.SubjectName;

    private int RemainingMinutes(StudyDayTaskDto task) =>
        Math.Max(0, task.PlannedMinutes - ElapsedSeconds / 60);

    /// <summary>Timer caption: running state plus the real remaining minutes of the planned block.</summary>
    private string TimerCaption(StudyDayTaskDto task) =>
        $"{(_day?.Mode == "rest" ? T.RestDay : IsRunning ? T.FocusInProgress : T.Elapsed)} · " +
        string.Format(T.FocusRemainingMinutes, RemainingMinutes(task));

    private static string FormatDuration(int seconds) =>
        seconds >= 3600
            ? $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";

    private string TimeRange(StudyDayTaskDto task) => $"{LocalDate.Time(task.Start)}–{LocalDate.Time(task.End)}";

    private string TaskStateText(StudyDayTaskDto task)
    {
        if (_unifiedViews.TryGetValue(task.SessionId, out var view)) return StateTextFor(view);
        if (task.IsCompleted) return T.TaskDone;
        if (task.RunStartedAt is not null) return T.TaskDoing;
        if (task.ActualMinutes is not null) return T.HomePartial;
        return task.InScope ? T.TaskPlanned : T.TaskSkipped;
    }

    private string TaskStateChipClass(StudyDayTaskDto task) =>
        _unifiedViews.TryGetValue(task.SessionId, out var view)
            ? ChipClassFor(view)
            : task.IsCompleted ? "is-ok" : task.InScope ? "is-brand" : "is-warn";

    private static string StateTextFor(FeedbackLessonViewDto view) =>
        view.Record?.Completed == true
            ? "已完成 · " + FeedbackLabels.StateLabel(view)
            : FeedbackLabels.StateLabel(view);

    private static string ChipClassFor(FeedbackLessonViewDto view) =>
        view.Record?.Completed == true || view.State == FeedbackStates.WholeSession ? "is-ok"
        : view.State is FeedbackStates.Partial or FeedbackStates.Timed ? "is-brand"
        : view.State is FeedbackStates.NotStudied or FeedbackStates.LegacyRecorded ? "is-warn"
        : "";

    private string RowClass(StudyDayTaskDto task)
    {
        if (_unifiedViews.TryGetValue(task.SessionId, out var view))
        {
            if (view.Record?.Completed == true) return "is-done";
            if (task.SessionId == _selectedSessionId) return "is-current";
            if (view.ConfirmedMinutes is not null || view.TimerSeconds > 0) return "is-partial";
            return view.HasRecord || task.InScope ? "" : "is-skipped";
        }
        if (task.IsCompleted) return "is-done";
        if (task.SessionId == _selectedSessionId) return "is-current";
        if (task.ActualMinutes is not null) return "is-partial";
        return task.InScope ? "" : "is-skipped";
    }

    private string ModeChip(string mode) => _day?.Mode == mode ? "is-active" : "";

    private string BindingStateText(StudyTaskAssetDto asset) => asset.BindingState switch
    {
        "missing" => T.Missing,
        "ambiguous" => T.Ambiguous,
        _ when asset.InheritsRootFolder => T.RootFolderOnly,
        "verified" when asset.LinkKind is "folder" or "root_folder" => T.FolderOnly,
        "verified" => T.Bound,
        _ => T.Unbound,
    };

    private void SetMessage(string? text, bool isError)
    {
        _message = text;
        _messageIsError = isError;
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<ClientProblemDetails>(StudyLifeJson.Options);
            return problem?.Detail ?? problem?.Title ?? response.ReasonPhrase ?? "";
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or NotSupportedException)
        {
            return response.ReasonPhrase ?? "";
        }
    }

    /// <summary>Minimal shape of the ASP.NET Core problem body the client actually reads.</summary>
    private sealed class ClientProblemDetails
    {
        public string? Title { get; set; }
        public string? Detail { get; set; }
    }

    public void Dispose()
    {
        _tickerCts?.Cancel();
        _tickerCts?.Dispose();
        _ticker?.Dispose();
    }
}
