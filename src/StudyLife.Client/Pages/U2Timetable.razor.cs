// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using StudyLife.Client.Components.Classroom;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Shared;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Client.Pages;

/// <summary>
/// U2 primary timetable. Reads the effective Sessions rows through AppStateService (the same
/// rows D2's loader maps), the authoritative /api/class-clock/status clock through the shell's
/// single ClassroomClockStore, the day's real task facts from /api/studyplan/day and the D7 unified
/// feedback read model for the detail sheet. No hard-coded course, date or time exists here.
/// </summary>
public partial class U2Timetable : IDisposable
{
    // U6: the shell countdown and this timetable share the one scoped classroom clock. The
    // former standalone U2 clock is no longer started here (or anywhere in the app shell).
    [Inject] private ClassroomClockStore Classroom { get; set; } = default!;
    [Inject] private HttpClient Http { get; set; } = default!;
    [Inject] private AppStateService State { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "date")] public string? DateQuery { get; set; }
    [SupplyParameterFromQuery(Name = "view")] public string? ViewQuery { get; set; }
    [SupplyParameterFromQuery(Name = "lesson")] public string? LessonQuery { get; set; }

    private DateOnly _today;
    private DateOnly _selectedDate;
    private DateOnly _loadedDate;
    private bool _weekMode;
    private bool _loading = true;
    private string? _loadError;
    private List<StudySession> _sessions = [];
    private StudyPlanOverviewDto? _overview;
    private StudyDayDto? _day;
    private bool _dayError;
    private List<U2TimetableRow> _rows = [];
    private IReadOnlyList<U2WeekDay> _weekDays = [];
    private string _rowKey = "";
    private bool _sessionsRequested;
    private Task<StudyPlanOverviewDto?>? _overviewTask;
    private int _loadGeneration;
    private bool _initialParamsSeen;
    private bool _reloading;
    private bool _disposed;
    private bool _detailOpen;
    private int? _detailSessionId;
    private U2CourseDetailModel? _detail;
    private readonly Dictionary<int, U2FeedbackLessonView?> _feedbackCache = [];
    private readonly HashSet<int> _feedbackErrors = [];
    private readonly HashSet<int> _feedbackRequests = [];
    private string? _toast;
    private long _toastVersion;
    private JsonElement? _savedScroll;
    private bool _restoreScrollPending;
    private bool _scrollToTopPending;

    private bool _clockInvalid => Classroom.Status is { Validity: not SnapshotValidity.Valid } || Classroom.Status is null;

    private DateTimeOffset EffectiveNow => Classroom.Status is { Validity: SnapshotValidity.Valid }
        ? Classroom.Now
        : DateTimeOffset.Now;

    protected override void OnInitialized()
    {
        _today = DateOnly.FromDateTime(Clock.GetLocalNow().DateTime);
        _selectedDate = _today;
        RefreshWeek();
        Classroom.Changed += OnClockChanged;
        Classroom.EnsureStarted();
        State.OnSessionsChanged += OnSessionsChanged;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_disposed) return;
        var requested = ParseDate(DateQuery) ?? _today;
        var week = string.Equals(ViewQuery, "week", StringComparison.OrdinalIgnoreCase);
        _weekMode = week;
        _selectedDate = requested;
        var first = !_initialParamsSeen;
        _initialParamsSeen = true;

        if (first || _sessions.Count == 0 || _loadedDate != requested)
        {
            await LoadForDateAsync(requested, loadSessions: !_sessionsRequested || first);
        }

        await SyncDetailWithQueryAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_scrollToTopPending)
        {
            _scrollToTopPending = false;
            try { await JS.InvokeVoidAsync("u2SetScroll", new { main = 0, win = 0 }); } catch { }
        }
        if (_restoreScrollPending)
        {
            _restoreScrollPending = false;
            if (_savedScroll is { } scroll)
            {
                try { await JS.InvokeVoidAsync("u2SetScroll", scroll); } catch { }
            }
        }
    }

    // ── loading ─────────────────────────────────────────────────────────────

    private async Task LoadForDateAsync(DateOnly date, bool loadSessions)
    {
        var wasEmpty = _loadedDate == default;
        var primaryLoading = wasEmpty || loadSessions;
        _loading = primaryLoading;
        _loadError = null;
        var generation = ++_loadGeneration;
        if (_loading) StateHasChanged();
        try
        {
            if (loadSessions)
            {
                _sessionsRequested = true;
                _sessions = await State.GetSessionsAsync();
            }
            if (_disposed || generation != _loadGeneration) return;
            _loadedDate = date;
            _loading = false;
            BuildRows();
            RefreshWeek();
            StateHasChanged();
            // First content only depends on the already-cached/fetched Sessions rows. The task
            // details + teacher overview are independent follow-ups: start them now and update
            // the visible timetable once each lands, never holding the first frame on their JSON.
            _ = LoadSecondaryAsync(date, generation);
        }
        catch (Exception ex)
        {
            if (generation == _loadGeneration)
            {
                _loadError = "课表读取失败，尚未显示任何课程。" + (ex.Message.Length > 80 ? "" : " " + ex.Message);
                _loading = false;
                StateHasChanged();
            }
        }
    }

    private async Task LoadSecondaryAsync(DateOnly date, int generation)
    {
        var overviewTask = _overviewTask;
        if (overviewTask is null)
        {
            overviewTask = LoadOverviewSafeAsync();
            _overviewTask = overviewTask;
        }
        var dayTask = FetchDayAsync(date);
        StudyPlanOverviewDto? overview = null;
        try { overview = await overviewTask; } catch { }
        if (overview is null && ReferenceEquals(_overviewTask, overviewTask)) _overviewTask = null;
        if (overview is not null) _overview = overview;
        if (_disposed) return;
        if (generation == _loadGeneration && _selectedDate == date && _loadedDate == date)
        {
            BuildRows();
            RefreshWeek();
            StateHasChanged();
        }
        var day = await dayTask;
        if (_disposed || generation != _loadGeneration) return;
        _day = day.Day;
        _dayError = day.Error;
        if (_selectedDate == date && _loadedDate == date)
        {
            BuildRows();
            RefreshWeek();
            RefreshOpenDetailFromLocal();
            StateHasChanged();
        }
    }

    private async Task<StudyPlanOverviewDto?> LoadOverviewSafeAsync()
    {
        try { return await Http.GetFromJsonAsync<StudyPlanOverviewDto>("api/studyplan"); }
        catch { return null; }
    }

    private async Task<(StudyDayDto? Day, bool Error)> FetchDayAsync(DateOnly date)
    {
        try
        {
            return (await Http.GetFromJsonAsync<StudyDayDto>(
                $"api/studyplan/day?date={date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"), false);
        }
        catch
        {
            return (null, true);
        }
    }

    private async Task LoadDayAsync(DateOnly date)
    {
        _dayError = false;
        var result = await FetchDayAsync(date);
        _day = result.Day;
        _dayError = result.Error;
    }

    private async Task ReloadAsync()
    {
        _loadedDate = default;
        _dayError = false;
        _overview = null;
        _overviewTask = null;
        await LoadForDateAsync(_selectedDate, loadSessions: true);
        await SyncDetailWithQueryAsync();
    }

    private void BuildRows()
    {
        var clock = Classroom.Status;
        var now = EffectiveNow;
        var fallback = new[] { clock?.CurrentClass, clock?.NextClass, clock?.PreviousClass }
            .Where(c => c is not null)
            .GroupBy(c => U2TimetableLogic.SessionIdOf(c))
            .Where(g => g.Key is not null)
            .ToDictionary(g => g.Key!.Value, g => g.First());
        var teachers = new Dictionary<int, string?>();
        foreach (var session in _sessions)
            teachers[session.Id] = U2TimetableLogic.TeacherDisplay(_overview, session, fallback.GetValueOrDefault(session.Id));

        _rows = U2TimetableLogic.BuildDay(_sessions, _selectedDate.ToDateTime(TimeOnly.MinValue), now, clock, teachers)
            .ToList();
        var status = Classroom.Status;
        _rowKey = RowKey(status, now);
    }

    private static string RowKey(ClassClockStatus? status, DateTimeOffset now) =>
        $"{status?.Validity}|{status?.Phase}|{status?.CurrentClass?.ClassId}|{status?.NextBoundary:O}|{now:yyyyMMddHHmm}";

    private void RefreshWeek()
    {
        var date = _selectedDate.ToDateTime(TimeOnly.MinValue);
        var today = _today.ToDateTime(TimeOnly.MinValue);
        _weekDays = U2TimetableLogic.BuildWeek(_sessions, date, today);
    }

    // ── events: one clock, session changes ─────────────────────────────────

    private void OnClockChanged()
    {
        var status = Classroom.Status;
        var now = EffectiveNow;
        if (RowKey(status, now) == _rowKey) return;
        _ = InvokeAsync(() =>
        {
            BuildRows();
            StateHasChanged();
        });
    }

    private void OnSessionsChanged()
    {
        _ = InvokeAsync(ReloadAfterSessionsChangedAsync);
    }

    private async Task ReloadAfterSessionsChangedAsync()
    {
        if (_reloading || _disposed) return;
        _reloading = true;
        try
        {
            _sessions = await State.GetSessionsAsync();
            await Classroom.RefreshFromHostAsync();
            await LoadDayAsync(_selectedDate);
            BuildRows();
            RefreshWeek();
            StateHasChanged();

            if (_detailOpen && _detailSessionId is int openId && _sessions.All(s => s.Id != openId))
            {
                await CloseDetailBecauseWithdrawnAsync();
            }
            else if (_detailOpen && _detailSessionId is int stillId
                     && _sessions.FirstOrDefault(s => s.Id == stillId) is { } still)
            {
                RefreshOpenDetailFromLocal();
                StartFeedbackLoad(still);
                StateHasChanged();
            }
        }
        catch
        {
            // Keep the previously loaded timetable visible; the user can retry.
        }
        finally
        {
            _reloading = false;
        }
    }

    // ── query/detail synchronisation ───────────────────────────────────────

    private async Task SyncDetailWithQueryAsync()
    {
        var queryId = ParseLessonId(LessonQuery);
        if (queryId is int id)
        {
            var session = _sessions.FirstOrDefault(s => s.Id == id);
            if (session is null)
            {
                if (_detailOpen)
                {
                    try { await JS.InvokeVoidAsync("u2AnimateDetailOut"); } catch { }
                    _detailOpen = false;
                    _detailSessionId = null;
                    _detail = null;
                }
                _restoreScrollPending = _savedScroll is not null;
                ShowToast("该课次已被移走，已安全回到课表。");
                if (LessonQuery is not null)
                {
                    var clean = BuildUrl(_selectedDate, _weekMode, null);
                    Nav.NavigateTo(clean, replace: true);
                }
                return;
            }

            var sessionDate = DateOnly.FromDateTime(session.StartTime);
            if (sessionDate != _selectedDate)
            {
                _selectedDate = sessionDate;
                await LoadDayAsync(sessionDate);
                _loadedDate = sessionDate;
                BuildRows();
                RefreshWeek();
            }

            if (!_detailOpen || _detailSessionId != id)
            {
                if (_detailOpen)
                {
                    try { await JS.InvokeVoidAsync("u2AnimateDetailOut"); } catch { }
                    await JS.InvokeVoidAsync("u2DeactivateDetail", _detailSessionId);
                }
                _detailOpen = true;
                _detailSessionId = id;
                ShowDetailFromLocal(session);
                _restoreScrollPending = _savedScroll is not null;
            }
            else
            {
                RefreshOpenDetailFromLocal();
                StartFeedbackLoad(session);
            }
        }
        else if (_detailOpen)
        {
            var closingId = _detailSessionId;
            try { await JS.InvokeVoidAsync("u2AnimateDetailOut"); } catch { }
            _detailOpen = false;
            _detailSessionId = null;
            _detail = null;
            StateHasChanged();
            try { await JS.InvokeVoidAsync("u2DeactivateDetail", closingId); } catch { }
            _restoreScrollPending = _savedScroll is not null;
        }
    }

    /// <summary>
    /// Builds the complete first usable detail from local facts immediately. The feedback read
    /// model is allowed to arrive afterwards; it must never hold the sheet closed behind a
    /// network round trip. Feedback is still shown from the real endpoint and cached per lesson.
    /// </summary>
    private U2CourseDetailModel BuildDetailModel(StudySession session, U2FeedbackLessonView? feedback,
        bool feedbackFailed, bool feedbackLoading)
    {
        var task = _day?.Tasks.FirstOrDefault(t => t.SessionId == session.Id);
        var clock = Classroom.Status;
        var fallback = new[] { clock?.CurrentClass, clock?.NextClass, clock?.PreviousClass }
            .FirstOrDefault(c => U2TimetableLogic.SessionIdOf(c) == session.Id);
        var teacher = U2TimetableLogic.TeacherDisplay(_overview, session, fallback);
        var row = _rows.FirstOrDefault(r => r.Kind == U2TimetableRowKind.Session && r.SessionId == session.Id);
        var now = EffectiveNow;

        return new U2CourseDetailModel
        {
            SessionId = session.Id,
            LessonId = "s:" + session.Id.ToString(CultureInfo.InvariantCulture),
            Subject = string.IsNullOrWhiteSpace(session.CourseName) ? "未命名学科" : session.CourseName,
            Title = string.IsNullOrWhiteSpace(session.Topic) ? "未命名课次" : session.Topic!,
            Teacher = teacher,
            DateLabel = $"{session.StartTime.Month}月{session.StartTime.Day}日 {U2TimetableLogic.WeekdayShort(session.StartTime)}",
            TimeRange = $"{session.StartTime:HH:mm} – {session.EndTime:HH:mm}",
            StateText = row?.StateText,
            Steps = U2TimetableLogic.BuildSteps(task),
            CompletionEvidence = task?.CompletionEvidence,
            Resources = U2TimetableLogic.BuildResources(task),
            TimerNote = TimerNote(task, now),
            FeedbackState = feedbackFailed
                ? "反馈状态暂不可用"
                : feedbackLoading ? "读取中…" : U2TimetableLogic.FeedbackStateText(feedback),
            FeedbackNote = !string.IsNullOrWhiteSpace(feedback?.Record?.SelfNote)
                ? "上次备注：" + feedback!.Record!.SelfNote
                : null,
            Blocker = feedback?.Record?.Blocker ?? task?.Blocker ?? "",
            RecordUrl = RecordUrlFor(session.Id),
            TimerUrl = "/focus",
            IsFuture = session.StartTime > now.LocalDateTime,
        };
    }

    private void ShowDetailFromLocal(StudySession session)
    {
        var loaded = _feedbackCache.TryGetValue(session.Id, out var cached);
        _detail = BuildDetailModel(session, cached, !loaded && _feedbackErrors.Contains(session.Id),
            !loaded && !_feedbackErrors.Contains(session.Id));
        if (!loaded) StartFeedbackLoad(session);
    }

    private void RefreshOpenDetailFromLocal()
    {
        if (!_detailOpen || _detailSessionId is not int id
            || _sessions.FirstOrDefault(s => s.Id == id) is not { } session) return;
        var loaded = _feedbackCache.TryGetValue(id, out var cached);
        _detail = BuildDetailModel(session, cached, !loaded && _feedbackErrors.Contains(id),
            !loaded && !_feedbackErrors.Contains(id));
    }

    private void StartFeedbackLoad(StudySession session)
    {
        if (_disposed || _feedbackCache.ContainsKey(session.Id) || _feedbackRequests.Contains(session.Id))
            return;
        _feedbackErrors.Remove(session.Id);
        _feedbackRequests.Add(session.Id);
        // Detail data is already on screen; the GET only enriches the feedback card when it lands.
        _ = LoadFeedbackAsync(session.Id);
    }

    private async Task LoadFeedbackAsync(int sessionId)
    {
        try
        {
            var escaped = Uri.EscapeDataString("s:" + sessionId.ToString(CultureInfo.InvariantCulture));
            var view = await Http.GetFromJsonAsync<U2FeedbackLessonView>(
                $"api/core-only/feedback/lessons/{escaped}");
            if (_disposed) return;
            _feedbackRequests.Remove(sessionId);
            _feedbackCache[sessionId] = view;
            _feedbackErrors.Remove(sessionId);
            if (_detailOpen && _detailSessionId == sessionId
                && _sessions.FirstOrDefault(s => s.Id == sessionId) is { } session)
            {
                _detail = BuildDetailModel(session, view, false, false);
                StateHasChanged();
            }
        }
        catch
        {
            _feedbackRequests.Remove(sessionId);
            if (_disposed) return;
            _feedbackErrors.Add(sessionId);
            if (_detailOpen && _detailSessionId == sessionId
                && _sessions.FirstOrDefault(s => s.Id == sessionId) is { } session)
            {
                _detail = BuildDetailModel(session, null, true, false);
                StateHasChanged();
            }
        }
    }

    private static string TimerNote(StudyDayTaskDto? task, DateTimeOffset now)
    {
        if (task is null) return "此课次没有关联的计时数据。";
        if (task.RunStartedAt is not null) return "计时进行中（计时不自动计入确认学习时长）。";
        if (task.AccumulatedSeconds > 0)
            return $"已计时约 {Math.Max(0, task.AccumulatedSeconds) / 60} 分钟（仅供计时参考，不计入确认时长）。";
        return "尚未开始计时。";
    }

    // ── navigation / actions ───────────────────────────────────────────────

    private async Task SelectDayAsync(DateOnly date)
    {
        _weekMode = false;
        _scrollToTopPending = true;
        Nav.NavigateTo(BuildUrl(date, false, null));
        await Task.CompletedTask;
    }

    private async Task ShiftWeekAsync(int delta)
    {
        _scrollToTopPending = true;
        Nav.NavigateTo(BuildUrl(_selectedDate.AddDays(delta * 7), _weekMode, null));
        await Task.CompletedTask;
    }

    private async Task SetWeekModeAsync(bool week)
    {
        _weekMode = week;
        Nav.NavigateTo(BuildUrl(_selectedDate, week, null));
        await Task.CompletedTask;
    }

    private async Task GoTodayAsync()
    {
        _scrollToTopPending = true;
        Nav.NavigateTo(BuildUrl(_today, false, null));
        await Task.CompletedTask;
    }

    private async Task OpenDetailAsync(int sessionId)
    {
        try
        {
            _savedScroll = await JS.InvokeAsync<JsonElement>("u2GetScroll");
            await JS.InvokeVoidAsync("u2CaptureDetailOrigin", sessionId);
        }
        catch
        {
            _savedScroll = null;
        }
        Nav.NavigateTo(BuildUrl(_selectedDate, _weekMode, sessionId));
    }

    private async Task CloseDetailAsync()
    {
        if (!_detailOpen) return;
        var id = _detailSessionId;
        try { await JS.InvokeVoidAsync("u2AnimateDetailOut"); } catch { }
            _detailOpen = false;
            _detailSessionId = null;
            _detail = null;
            StateHasChanged();
        try { await JS.InvokeVoidAsync("u2DeactivateDetail", id); } catch { }
        Nav.NavigateTo(BuildUrl(_selectedDate, _weekMode, null), replace: true);
        // Set this after NavigateTo so the render triggered by the query change (not an
        // intermediate StateHasChanged render) consumes it after FocusOnNavigate has run.
        _restoreScrollPending = _savedScroll is not null;
    }

    private async Task CloseDetailBecauseWithdrawnAsync()
    {
        var id = _detailSessionId;
        try { await JS.InvokeVoidAsync("u2AnimateDetailOut"); } catch { }
        _detailOpen = false;
        _detailSessionId = null;
        _detail = null;
        StateHasChanged();
        try { await JS.InvokeVoidAsync("u2DeactivateDetail", null); } catch { }
        ShowToast("该课次已被移走，已安全回到课表。");
        Nav.NavigateTo(BuildUrl(_selectedDate, _weekMode, null), replace: true);
        _restoreScrollPending = _savedScroll is not null;
        await Task.CompletedTask;
    }

    private void ShowToast(string message)
    {
        _toast = message;
        var version = ++_toastVersion;
        _ = ClearToastAfterDelayAsync(version);
    }

    private async Task ClearToastAfterDelayAsync(long version)
    {
        await Task.Delay(2400);
        await InvokeAsync(() =>
        {
            if (_toastVersion == version)
            {
                _toast = null;
                StateHasChanged();
            }
        });
    }

    // ── small helpers for markup ───────────────────────────────────────────

    private StudySession? SessionOf(int id) => _sessions.FirstOrDefault(s => s.Id == id);
    private bool CanRecord(U2TimetableRow row) => row.Kind == U2TimetableRowKind.Session && (row.IsPast || row.IsActive);
    private string RecordUrlFor(int sessionId)
    {
        var session = SessionOf(sessionId);
        var date = session is null ? _selectedDate : DateOnly.FromDateTime(session.StartTime);
        var lessonId = Uri.EscapeDataString("s:" + sessionId.ToString(CultureInfo.InvariantCulture));
        return $"/records?date={date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            + $"&lesson={lessonId}&record=1";
    }
    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    private static int? ParseLessonId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var id = value!;
        if (id.StartsWith("s:", StringComparison.Ordinal)) id = id[2..];
        return int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;
    }

    private static string BuildUrl(DateOnly date, bool week, int? lessonId)
    {
        var parts = new List<string> { "date=" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        if (week) parts.Add("view=week");
        if (lessonId is int id)
            parts.Add("lesson=" + Uri.EscapeDataString("s:" + id.ToString(CultureInfo.InvariantCulture)));
        return "/timetable?" + string.Join("&", parts);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Classroom.Changed -= OnClockChanged;
        State.OnSessionsChanged -= OnSessionsChanged;
        try { _ = JS.InvokeVoidAsync("u2DeactivateDetail", null); } catch { }
    }
}
