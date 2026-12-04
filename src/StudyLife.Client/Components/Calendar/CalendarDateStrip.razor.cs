// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Components;
using StudyLife.Client.Shared;

namespace StudyLife.Client.Components.Calendar;

/// <summary>
/// V5.3 phone week strip above the schedule: seven days, the selected one highlighted, today
/// marked separately, a dot for days that actually carry a study entry. Picking a day switches
/// to the single-day flow, which then opens at the first task of the picked day.
/// </summary>
public partial class CalendarDateStrip : LocalizedComponentBase<I18nText.CalendarText>
{
    [Parameter]
    public IReadOnlyList<DateTime> Days { get; set; } = [];

    [Parameter]
    public DateTime Selected { get; set; }

    [Parameter]
    public EventCallback<DateTime> OnSelect { get; set; }

    /// <summary>The UI's today (Clock.LocalToday), so a pinned test clock and the page agree.</summary>
    [Parameter]
    public DateTime Today { get; set; } = DateTime.Today;

    /// <summary>Days that actually have a study entry; a day without one shows a hollow dot.</summary>
    [Parameter]
    public IReadOnlySet<DateTime>? TaskDays { get; set; }
}
