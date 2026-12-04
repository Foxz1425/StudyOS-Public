// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components.Timetable;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Shared;
using Toolbelt.Blazor.Extensions.DependencyInjection;

namespace StudyLife.Client.Tests;

/// <summary>The join of the real schedule and the real study record behind the phone agenda.</summary>
public class TimetableBuilderTests
{
    private static readonly DateTime Day = new(2026, 11, 19);
    private static readonly DateTime Noon = new(2026, 11, 19, 12, 0, 0);

    private static StudySession Session(int id, string subject, string? topic, int hour, int minute, int minutes) => new()
    {
        Id = id,
        CourseId = 100000 + id,
        CourseName = subject,
        CourseColor = "#2d473a",
        Topic = topic,
        StartTime = Day.AddHours(hour).AddMinutes(minute),
        EndTime = Day.AddHours(hour).AddMinutes(minute + minutes),
    };

    private static StudyDayTaskDto Record(int sessionId, int? actualMinutes = null, DateTime? runStartedAt = null,
        bool completed = false, int plannedMinutes = 60) => new()
        {
            SessionId = sessionId,
            PlannedMinutes = plannedMinutes,
            ActualMinutes = actualMinutes,
            RunStartedAt = runStartedAt,
            IsCompleted = completed,
        };

    [Fact]
    public void Sessions_are_ordered_by_start_and_keep_their_own_duration()
    {
        var sessions = new[]
        {
            Session(2, "数学", "立体几何独立训练", 16, 45, 30),
            Session(1, "英语", "词汇复习与新词", 14, 30, 20),
        };

        var day = TimetableBuilder.BuildDay(Day, sessions, null, Noon);

        Assert.Equal(["词汇复习与新词", "立体几何独立训练"], day.Tasks.Select(t => t.Title));
        Assert.Equal([20, 30], day.Tasks.Select(t => t.PlannedMinutes));
        Assert.Equal(50, day.PlannedMinutes);
    }

    [Fact]
    public void Completed_manual_sessions_are_done_without_a_study_plan_record()
    {
        var session = Session(1, "化学", "方程式练习", 15, 0, 60);
        session.IsCompleted = true;

        var day = TimetableBuilder.BuildDay(Day, [session], null, Noon);

        Assert.Equal(TimetableTaskState.Done, day.Tasks[0].State);
    }

    [Fact]
    public void A_running_server_anchor_wins_over_every_other_state()
    {
        var session = Session(1, "物理", "电场强度", 15, 0, 60);
        var record = Record(1, actualMinutes: 35, runStartedAt: Noon, completed: true);

        var day = TimetableBuilder.BuildDay(Day, [session], DayWith(session, record), Noon);

        Assert.Equal(TimetableTaskState.Running, day.Tasks[0].State);
    }

    [Fact]
    public void Recorded_minutes_without_completion_are_partial()
    {
        var session = Session(1, "生物", "细胞代谢专题卷", 9, 0, 75);
        var record = Record(1, actualMinutes: 25);

        var day = TimetableBuilder.BuildDay(Day, [session], DayWith(session, record), Noon);

        Assert.Equal(TimetableTaskState.Partial, day.Tasks[0].State);
        Assert.Equal(25, day.Tasks[0].ActualMinutes);
    }

    [Fact]
    public void Past_unrecorded_slots_are_past_and_later_ones_are_pending()
    {
        var past = Session(1, "英语", "词汇复习", 9, 0, 20);
        var later = Session(2, "数学", "立体几何", 19, 0, 90);

        var day = TimetableBuilder.BuildDay(Day, [past, later], null, Noon);

        Assert.Equal(TimetableTaskState.Past, day.Tasks[0].State);
        Assert.Equal(TimetableTaskState.Pending, day.Tasks[1].State);
    }

    [Fact]
    public void A_task_without_a_topic_keeps_its_subject_as_the_name()
    {
        var session = Session(1, "化学", null, 19, 0, 45);

        var day = TimetableBuilder.BuildDay(Day, [session], null, Noon);

        Assert.Equal("化学", day.Tasks[0].Title);
        Assert.Equal("化学", day.Tasks[0].Subject);
    }

    [Fact]
    public void Study_records_are_matched_by_session_id_not_by_position()
    {
        var first = Session(10, "英语", "词汇", 14, 30, 20);
        var second = Session(11, "数学", "立体几何", 15, 0, 90);
        var studyDay = new StudyDayDto
        {
            HasLaunchPlan = true,
            Tasks = [Record(11, actualMinutes: 90, completed: true)],
        };

        var day = TimetableBuilder.BuildDay(Day, [first, second], studyDay, Noon);

        Assert.Equal(TimetableTaskState.Pending, day.Tasks[0].State);
        Assert.Equal(TimetableTaskState.Done, day.Tasks[1].State);
    }

    [Theory]
    [InlineData(20, "20 分钟")]
    [InlineData(45, "45 分钟")]
    [InlineData(60, "1 小时")]
    [InlineData(240, "4 小时")]
    [InlineData(200, "3 小时 20 分")]
    public void Durations_read_like_a_student_says_them(int minutes, string expected)
    {
        var text = new I18nText.CalendarText
        {
            TemplateMinutesFormat = "{0} 分钟",
            HoursDuration = "{0} 小时",
            HoursMinutesDuration = "{0} 小时 {1} 分",
        };

        Assert.Equal(expected, TimetableText.Duration(text, minutes));
    }

    private static StudyDayDto DayWith(StudySession session, StudyDayTaskDto taskRecord) => new()
    {
        Date = Day,
        HasLaunchPlan = true,
        Tasks = [taskRecord],
    };
}


/// <summary>The phone page wiring: week paging, the demoted management sheet and the task detail
/// are reachable from the agenda itself, not from the old calendar chrome.</summary>
public class CalendarMobilePageTests : ConsentBunitTest
{
    private IRenderedComponent<StudyLife.Client.Pages.Calendar> Arrange(params StudySession[] sessions)
    {
        var server = new ScriptedServer()
            .OnJson("GET api/settings", new UserSettings())
            .OnJson("GET api/courses", Array.Empty<CourseDto>())
            .OnJson("GET api/sessions", sessions);
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<INativeIcsIntake>(new NoNativeIcsIntake());
        Ctx.JSInterop.Setup<bool>("isNarrowViewport").SetResult(true);
        var cut = Render<StudyLife.Client.Pages.Calendar>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".cal-mobile")), ChainTimeout);
        return cut;
    }

    private static string DateLabel(IRenderedComponent<StudyLife.Client.Pages.Calendar> cut) =>
        cut.Find(".cal-m-date").TextContent;

    [Fact]
    public void Week_paging_moves_the_selected_week_and_today_returns()
    {
        var cut = Arrange();
        var today = DateLabel(cut);

        cut.FindAll(".cal-m-nav")[1].Click();
        cut.WaitForAssertion(() => Assert.NotEqual(today, DateLabel(cut)), ChainTimeout);

        cut.Find(".cal-m-today").Click();
        cut.WaitForAssertion(() => Assert.Equal(today, DateLabel(cut)), ChainTimeout);
    }

    [Fact]
    public void The_management_sheet_lists_the_five_demoted_actions()
    {
        var cut = Arrange();

        cut.Find(".cal-m-more").Click();
        cut.WaitForElement("dialog .cal-manage-modal", ChainTimeout);

        Assert.Equal(5, cut.FindAll(".cal-manage-row").Count);
        Assert.Contains("SearchAndFilter", cut.Markup);
    }

    [Fact]
    public void Tapping_a_task_opens_its_read_only_detail_sheet()
    {
        var start = DateTime.Today.AddHours(20);
        var cut = Arrange(new StudySession
        {
            Id = 7,
            CourseName = "英语",
            CourseColor = "#2d473a",
            Topic = "词汇复习",
            StartTime = start,
            EndTime = start.AddMinutes(20),
        });

        cut.Find(".cal-m-task").Click();
        cut.WaitForElement("dialog .cal-detail-modal", ChainTimeout);

        Assert.Equal("词汇复习", cut.Find(".cal-detail-title").TextContent);
        Assert.NotEmpty(cut.FindAll(".cal-detail-actions button"));
    }
}

/// <summary>The phone timetable surface: every title is complete, real states are readable, the
/// week is seven day groups and the management/detail entries stay reachable. Texts render as
/// their keys (see BunitTestSupport), so state assertions look for the key, not the translation.</summary>
public class MobileTimetableTests : ConsentBunitTest
{
    public MobileTimetableTests() => Ctx.Services.AddI18nText();

    private static readonly DateTime Monday = new(2026, 11, 16);
    private static readonly DateTime Thursday = new(2026, 11, 19);

    private static TimetableTaskView Entry(int id, string subject, string title, int hour, int minutes,
        TimetableTaskState state = TimetableTaskState.Pending, int? actualMinutes = null) =>
        new(
            new StudySession
            {
                Id = id,
                CourseName = subject,
                CourseColor = "#2d473a",
                Topic = title,
                StartTime = Thursday.AddHours(hour),
                EndTime = Thursday.AddHours(hour).AddMinutes(minutes),
            },
            actualMinutes is null ? null : new StudyDayTaskDto { SessionId = id, ActualMinutes = actualMinutes },
            state,
            minutes);

    private IRenderedComponent<MobileTimetable> Arrange(
        bool weekView, DateTime? selected = null, DateTime? today = null,
        List<TimetableTaskView>? tasks = null, List<TimetableTaskView>? opened = null, List<bool>? manage = null)
    {
        var entries = tasks ?? [];
        var days = Enumerable.Range(0, 7)
            .Select(i => new TimetableDayView(Monday.AddDays(i), i == 3 ? entries : []))
            .ToList();
        var cut = Render<MobileTimetable>(p => p
            .Add(c => c.WeekStart, Monday)
            .Add(c => c.SelectedDay, selected ?? Thursday)
            .Add(c => c.Today, today ?? Thursday)
            .Add(c => c.IsWeekView, weekView)
            .Add(c => c.WeekDays, days)
            .Add(c => c.OnOpenTask, (TimetableTaskView entry) => opened?.Add(entry))
            .Add(c => c.OnOpenManage, () => manage?.Add(true)));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".cal-mobile")), ChainTimeout);
        return cut;
    }

    private static List<TimetableTaskView> FiveTasks() =>
    [
        Entry(1, "英语", "词汇与句型复习", 14, 20),
        Entry(2, "数学", "立体几何选填：诊断与定向补课", 15, 90),
        Entry(3, "数学", "立体几何独立训练", 16, 30, TimetableTaskState.Partial, actualMinutes: 12),
        Entry(4, "生物", "细胞代谢专题卷", 19, 75),
        Entry(5, "生物", "专题卷批改与错题标记", 20, 25, TimetableTaskState.Done),
    ];

    [Fact]
    public void The_day_lists_every_task_with_its_complete_name()
    {
        var cut = Arrange(weekView: false, tasks: FiveTasks());

        var rows = cut.FindAll(".cal-m-task");
        Assert.Equal(5, rows.Count);
        var titles = cut.FindAll(".cal-m-task-title").Select(e => e.TextContent).ToList();
        Assert.Equal(FiveTasks().Select(t => t.Title), titles);
        // The long mathematics title is present in full - no CSS truncation is applied in markup.
        Assert.Contains("立体几何选填：诊断与定向补课", cut.Markup);
    }

    [Fact]
    public void Real_states_and_the_day_summary_are_visible()
    {
        var cut = Arrange(weekView: false, tasks: FiveTasks());

        Assert.Contains("StatusRecorded", cut.Markup);
        Assert.Contains("AriaSessionDone", cut.Markup);
        Assert.Contains("StatusNotStarted", cut.Markup);
        Assert.Contains("TaskCountFormat", cut.Markup);
        Assert.Contains("PlanDurationFormat", cut.Markup);
        Assert.Single(cut.FindAll(".cal-datestrip-dot:not(.is-empty)"));
    }

    [Fact]
    public void The_week_is_seven_day_groups_with_headers_and_no_strip()
    {
        var cut = Arrange(weekView: true, tasks: FiveTasks());

        Assert.Equal(7, cut.FindAll(".cal-m-daygroup").Count);
        Assert.Equal(7, cut.FindAll(".cal-m-dayhead").Count);
        Assert.Equal(5, cut.FindAll(".cal-m-daytasks .cal-m-task").Count);
        Assert.Empty(cut.FindAll(".cal-datestrip"));
        // Six empty days say so; the one with tasks carries its count/minutes line.
        Assert.Equal(6, cut.FindAll(".cal-m-dayhead-meta").Count(e => e.TextContent == "WeekEmptyDay"));
        Assert.Contains("WeekDayMetaFormat", cut.Markup);
    }

    [Fact]
    public void An_empty_day_says_so_without_inventing_a_reason()
    {
        var sunday = Monday.AddDays(6);
        var cut = Arrange(weekView: false, selected: sunday, today: Thursday, tasks: []);

        Assert.NotEmpty(cut.FindAll(".cal-m-empty"));
        Assert.Contains("EmptyDayTitle", cut.Markup);
        Assert.Contains("EmptyDayHint", cut.Markup);
        Assert.DoesNotContain("EmptyRest", cut.Markup);
    }

    [Fact]
    public void Tapping_a_task_opens_its_detail_and_the_management_button_opens_the_sheet()
    {
        var opened = new List<TimetableTaskView>();
        var manage = new List<bool>();
        var cut = Arrange(weekView: false, tasks: FiveTasks(), opened: opened, manage: manage);

        cut.FindAll(".cal-m-task")[1].Click();
        cut.WaitForAssertion(() => Assert.Single(opened), ChainTimeout);
        Assert.Equal("立体几何选填：诊断与定向补课", opened[0].Title);

        cut.Find(".cal-m-more").Click();
        cut.WaitForAssertion(() => Assert.Single(manage), ChainTimeout);
    }

    [Fact]
    public void Back_to_today_is_offered_only_when_another_day_is_shown()
    {
        var today = Arrange(weekView: false, selected: Thursday, today: Thursday);
        Assert.Empty(today.FindAll(".cal-m-today"));

        var other = Arrange(weekView: false, selected: Monday, today: Thursday);
        Assert.Single(other.FindAll(".cal-m-today"));
    }
}
