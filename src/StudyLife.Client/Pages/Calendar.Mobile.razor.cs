// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Components;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>The phone half of the calendar page: day agenda, week groups, the management sheet
/// and the read-only task detail. The desktop grid and its dialog code stay untouched; both
/// layouts are fed by the same _sessions / _courses / study-plan day data.</summary>
public partial class Calendar
{
    // Set from the real viewport once, like the old narrow/day-view default. False (desktop)
    // is the safe initial value for a JS-less or stale-service-worker load.
    private bool _isPhone;
    private IReadOnlyList<TimetableDayView> _mobileWeek = [];
    private readonly Dictionary<DateTime, StudyDayDto?> _dayDetails = new();
    private readonly SemaphoreSlim _dayDetailsGate = new(1, 1);
    private bool _mobileFiltersOpen;
    private bool _showManageSheet;
    private TimetableTaskView? _detailTask;
    private bool _disposed;

    // Consumed by the next phone render: "" scrolls the agenda to the top, a selector scrolls
    // that node under the header (week view: today's group). Null leaves the position alone.
    private string? _mobileScrollTarget;

    private const string TodayGroupSelector = ".cal-m-daygroup.is-today";

    private bool IsTodayInDisplayedWeek =>
        Clock.LocalToday().Date >= _weekStart.Date && Clock.LocalToday().Date < _weekStart.Date.AddDays(7);

    private bool IsWeekMode => _viewMode == "week";

    private bool HasActiveFilters => !string.IsNullOrWhiteSpace(_searchQuery) || _hiddenCourseIds.Count > 0;

    private bool CanOpenTodayDetail => _detailTask?.Detail is not null
        && _detailTask.Session.StartTime.Date == Clock.LocalToday().Date;

    /// <summary>Builds the seven agenda days from the same filtered session list the desktop grid
    /// uses, upgraded with the real study record where the day endpoint already answered.</summary>
    private void RebuildMobileWeek()
    {
        if (!_isPhone) return;
        var now = Clock.LocalNow();
        _mobileWeek = _days
            .Select(day => TimetableBuilder.BuildDay(
                day, SessionsForDay(day), _dayDetails.GetValueOrDefault(day.Date), now))
            .ToList();
    }

    /// <summary>Fetches /api/studyplan/day for the displayed week (once per day), so completion,
    /// recorded minutes and running anchors are the server's, not a client guess. force=true is
    /// used after a change event (e.g. a coach applied a schedule).</summary>
    private async Task LoadWeekDetailsAsync(bool force = false)
    {
        if (!_isPhone) return;
        await _dayDetailsGate.WaitAsync();
        try
        {
            if (force)
            {
                foreach (var day in _days) _dayDetails.Remove(day.Date);
            }

            // Every displayed day is fetched, not only days with a session, so an empty day is
            // rendered from the server's real (empty) day plan instead of a client-side guess.
            var wanted = _days.Where(day => !_dayDetails.ContainsKey(day.Date)).ToList();
            if (wanted.Count == 0) return;

            var loaded = await Task.WhenAll(wanted.Select(async day =>
            {
                var url = $"api/studyplan/day?date={day:yyyy-MM-dd}";
                var dto = await State.GetJsonCachedAsync<StudyDayDto>(url);
                return (Day: day.Date, Detail: dto);
            }));
            foreach (var (day, detail) in loaded) _dayDetails[day] = detail;
        }
        finally
        {
            _dayDetailsGate.Release();
        }

        if (_disposed) return;
        RebuildMobileWeek();
        await InvokeAsync(StateHasChanged);
    }

    private void OnSearchQueryChanged(string query)
    {
        _searchQuery = query;
        RebuildMobileWeek();
    }

    private void ClearMobileFilters()
    {
        _searchQuery = "";
        _hiddenCourseIds.Clear();
        RebuildMobileWeek();
    }

    private void OpenManageSheet() => _showManageSheet = true;

    private void CloseManageSheet() => _showManageSheet = false;

    private void ManageNewSession()
    {
        _showManageSheet = false;
        OnNewSessionClick();
    }

    private void ManageImport()
    {
        _showManageSheet = false;
        OpenImportModal();
    }

    private void ManageTemplates()
    {
        _showManageSheet = false;
        OpenTemplatesModal();
    }

    private void ManagePrintWeek()
    {
        _showManageSheet = false;
        Nav.NavigateTo("/weekplan");
    }

    private void ManageSearchFilter()
    {
        _showManageSheet = false;
        _mobileFiltersOpen = !_mobileFiltersOpen;
    }

    private void SetMobileWeekView(bool week)
    {
        SetViewMode(week ? "week" : "day");
        _mobileScrollTarget = week && IsTodayInDisplayedWeek ? TodayGroupSelector : "";
    }

    private Task MobilePrevWeek() => ShiftWeekAsync(-7);

    private Task MobileNextWeek() => ShiftWeekAsync(7);

    /// <summary>Week paging on a phone moves the strip and the selected weekday together, so the
    /// date the student was looking at stays selected one week earlier/later.</summary>
    private async Task ShiftWeekAsync(int days)
    {
        _userChoseMode = true;
        _weekStart = _weekStart.AddDays(days);
        _currentDay = _currentDay.AddDays(days);
        BuildWeek();
        _scrollPending = false;
        _mobileScrollTarget = IsWeekMode && IsTodayInDisplayedWeek ? TodayGroupSelector : "";
        await LoadWeekDetailsAsync();
    }

    private void OpenTaskDetail(TimetableTaskView entry) => _detailTask = entry;

    private void CloseTaskDetail() => _detailTask = null;

    private void EditFromDetail()
    {
        if (_detailTask is not { } entry) return;
        _detailTask = null;
        EditSession(entry.Session);
    }

    private void OpenTodayFromDetail()
    {
        if (_detailTask is not { } entry) return;
        _detailTask = null;
        Nav.NavigateTo($"/today?session={entry.Session.Id}");
    }
}
