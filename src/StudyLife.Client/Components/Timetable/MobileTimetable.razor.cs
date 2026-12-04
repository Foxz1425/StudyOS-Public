// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Components;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;

namespace StudyLife.Client.Components.Timetable;

/// <summary>Phone timetable shell: the day agenda and the week agenda over the same week model.
/// All dates, tasks and states come from the page; this component only arranges and labels
/// them, so the desktop grid and the phone list can never drift apart in data.</summary>
public partial class MobileTimetable : LocalizedComponentBase<I18nText.CalendarText>
{
    [Parameter] public DateTime WeekStart { get; set; }
    [Parameter] public DateTime SelectedDay { get; set; }
    [Parameter] public DateTime Today { get; set; }
    [Parameter] public bool IsWeekView { get; set; }
    [Parameter] public IReadOnlyList<TimetableDayView> WeekDays { get; set; } = [];
    [Parameter] public bool IsFiltered { get; set; }

    /// <summary>True until the page has loaded settings/courses/sessions; shows skeleton rows
    /// instead of a misleading "no tasks" empty state during the first network round trip.</summary>
    [Parameter] public bool IsLoading { get; set; }
    /// <summary>Search/subject filter panel, owned by the page and shown above the agenda after
    /// the management sheet toggles it.</summary>
    [Parameter] public RenderFragment? FilterPanel { get; set; }

    [Parameter] public EventCallback<DateTime> OnSelectDay { get; set; }
    [Parameter] public EventCallback OnPrevWeek { get; set; }
    [Parameter] public EventCallback OnNextWeek { get; set; }
    [Parameter] public EventCallback OnToday { get; set; }
    /// <summary>false = day agenda, true = week agenda.</summary>
    [Parameter] public EventCallback<bool> OnWeekViewChanged { get; set; }
    [Parameter] public EventCallback OnOpenManage { get; set; }
    [Parameter] public EventCallback<TimetableTaskView> OnOpenTask { get; set; }

    private IReadOnlyList<DateTime> Days =>
        Enumerable.Range(0, 7).Select(i => WeekStart.Date.AddDays(i)).ToList();

    private TimetableDayView? SelectedDayView =>
        WeekDays.FirstOrDefault(d => d.Date.Date == SelectedDay.Date);

    private IReadOnlyList<TimetableTaskView> SelectedTasks => SelectedDayView?.Tasks ?? [];

    private HashSet<DateTime> TaskDays =>
        WeekDays.Where(d => !d.IsEmpty).Select(d => d.Date.Date).ToHashSet();


    private bool ShowBackToToday => IsWeekView
        ? WeekStart.Date != MondayOf(Today)
        : SelectedDay.Date != Today.Date;

    private string DateLabel => IsWeekView
        ? $"{LocalDate.DayMonth(WeekStart)} – {LocalDate.DayMonth(WeekStart.AddDays(6))}"
        : $"{LocalDate.DayMonth(SelectedDay)} · {LocalDate.Weekday(SelectedDay, false)}";

    private string DayAria(TimetableDayView day)
    {
        var date = $"{LocalDate.DayMonth(day.Date)} · {LocalDate.Weekday(day.Date, false)}";
        if (!day.IsEmpty)
            return $"{date} · {Plural.Format(T.WeekDayMetaFormat, day.Tasks.Count, TimetableText.Duration(T, day.PlannedMinutes))}";
        return $"{date} · {T.WeekEmptyDay}";
    }

    private static DateTime MondayOf(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));
}
