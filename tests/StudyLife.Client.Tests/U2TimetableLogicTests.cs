// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Models;
using StudyLife.Client.Components.UiFinal;
using StudyLife.Client.Services;
using StudyLife.Shared;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Client.Tests;

public class U2TimetableLogicTests
{
    private static readonly DateTime Day = new(2026, 12, 18);

    private static DateTimeOffset At(int hour, int minute) =>
        new(DateTime.SpecifyKind(new DateTime(2026, 12, 18, hour, minute, 0), DateTimeKind.Local));

    private static StudySession Session(int id, string subject, string start, string end, string? topic = null) => new()
    {
        Id = id,
        CourseId = id,
        CourseName = subject,
        StartTime = Day.Add(TimeSpan.Parse(start)),
        EndTime = Day.Add(TimeSpan.Parse(end)),
        Topic = topic,
    };

    private static ClassOccurrence Occ(int id, string subject, string start, string end, string action = "先重做错题")
    {
        var s = new DateTimeOffset(Day.Add(TimeSpan.Parse(start)));
        var e = new DateTimeOffset(Day.Add(TimeSpan.Parse(end)));
        return new ClassOccurrence($"s:{id}", s, e, subject, null, "立体几何", action);
    }

    private static ClassClockStatus Clock(ClassPhase phase, ClassOccurrence? current = null,
        ClassOccurrence? next = null, ClassOccurrence? previous = null, string? asOf = null,
        bool complete = false, bool lunch = false, string? lunchStart = null, string? lunchEnd = null,
        SnapshotValidity validity = SnapshotValidity.Valid) => new(
        asOf is null ? At(10, 20) : new DateTimeOffset(Day.Add(TimeSpan.Parse(asOf))),
        validity, phase, DateOnly.FromDateTime(Day), previous, current, next,
        At(11, 30), complete, lunch, [],
        lunchStart is null ? null : new DateTimeOffset(Day.Add(TimeSpan.Parse(lunchStart))),
        lunchEnd is null ? null : new DateTimeOffset(Day.Add(TimeSpan.Parse(lunchEnd))));

    [Fact]
    public void In_class_day_builds_time_line_with_real_break_and_current_highlight()
    {
        var sessions = new[]
        {
            Session(1, "数学", "10:00", "10:50", "立体几何"),
            Session(2, "英语", "10:55", "11:30", "词汇与应用文"),
        };
        var current = Occ(1, "数学", "10:00", "10:50");
        var next = Occ(2, "英语", "10:55", "11:30");
        var clock = Clock(ClassPhase.InClass, current, next, asOf: "10:20");

        var rows = U2TimetableLogic.BuildDay(sessions, Day, At(10, 20), clock);

        Assert.Equal(new[] { U2TimetableRowKind.Session, U2TimetableRowKind.Gap, U2TimetableRowKind.Session },
            rows.Select(r => r.Kind).ToArray());
        Assert.True(rows[0].IsActive);
        Assert.Equal("上课中", rows[0].StateText);
        Assert.Equal("数学", rows[0].Subject);
        Assert.Equal("10:00", rows[0].TimeText);
        Assert.Equal(5, rows[1].GapMinutes);
        Assert.False(rows[1].IsLunch);
        Assert.False(rows[1].IsActive);
        Assert.False(rows[2].IsActive);
        Assert.Equal("未开始", rows[2].StateText);
        Assert.Equal("10:55", rows[2].TimeText);
    }

    [Fact]
    public void Break_marks_the_gap_row_active_after_the_first_class_ended()
    {
        var sessions = new[]
        {
            Session(1, "数学", "10:00", "10:50"),
            Session(2, "英语", "10:55", "11:30"),
        };
        var next = Occ(2, "英语", "10:55", "11:30");
        var previous = Occ(1, "数学", "10:00", "10:50");
        var clock = Clock(ClassPhase.Break, next: next, previous: previous, asOf: "10:51");

        var rows = U2TimetableLogic.BuildDay(sessions, Day, At(10, 51), clock);

        Assert.True(rows[1].IsActive);
        Assert.Equal("当前", rows[1].StateText);
        Assert.Equal("已下课", rows[0].StateText);
        Assert.False(rows[2].IsActive);
    }

    [Fact]
    public void Lunch_uses_only_the_authoritative_lunch_window_and_keeps_the_real_gap_minutes()
    {
        var sessions = new[]
        {
            Session(1, "数学", "10:00", "12:00"),
            Session(2, "英语", "14:00", "15:00"),
        };
        var clock = Clock(ClassPhase.LunchBreak, asOf: "13:10", complete: true, lunch: true,
            lunchStart: "13:00", lunchEnd: "13:45");

        var rows = U2TimetableLogic.BuildDay(sessions, Day, At(13, 10), clock);

        var gap = rows.Single(r => r.Kind == U2TimetableRowKind.Gap);
        Assert.True(gap.IsLunch);
        Assert.Equal("午休时间", gap.Note);
        Assert.Equal(45, gap.GapMinutes);
        Assert.True(gap.IsActive);
    }

    [Fact]
    public void Adjacent_lessons_never_invent_a_break_row()
    {
        var sessions = new[]
        {
            Session(1, "数学", "10:00", "10:50"),
            Session(2, "英语", "10:50", "11:30"),
        };
        var current = Occ(2, "英语", "10:50", "11:30");
        var clock = Clock(ClassPhase.InClass, current, asOf: "10:55");

        var rows = U2TimetableLogic.BuildDay(sessions, Day, At(10, 55), clock);

        Assert.Equal(2, rows.Count);
        Assert.DoesNotContain(rows, r => r.Kind == U2TimetableRowKind.Gap);
    }

    [Fact]
    public void After_the_last_class_the_end_row_is_honest_about_day_completeness()
    {
        var sessions = new[] { Session(1, "数学", "10:00", "10:50") };
        var completeClock = Clock(ClassPhase.AfterSchool, asOf: "11:00", complete: true);
        var incompleteClock = Clock(ClassPhase.AfterSchool, asOf: "11:00", complete: false);

        var complete = U2TimetableLogic.BuildDay(sessions, Day, At(11, 0), completeClock);
        var incomplete = U2TimetableLogic.BuildDay(sessions, Day, At(11, 0), incompleteClock);

        Assert.Equal("本段课表结束", complete[^1].Note);
        Assert.Equal("今日已下课，之后安排未知", incomplete[^1].Note);
    }

    [Fact]
    public void Invalid_or_expired_clock_never_creates_a_current_class()
    {
        var sessions = new[] { Session(1, "数学", "10:00", "10:50") };
        var invalid = Clock(ClassPhase.Unknown, asOf: "10:20", validity: SnapshotValidity.Invalid);
        var rows = U2TimetableLogic.BuildDay(sessions, Day, At(11, 0), invalid);

        Assert.DoesNotContain(rows, r => r.IsActive);
        Assert.False(rows[0].IsActive);
        // The real session has ended, but without a valid clock the end row keeps "之后安排未知"
        // instead of claiming the complete school day is over.
        Assert.Equal("今日已下课，之后安排未知", rows[^1].Note);
    }

    [Fact]
    public void Week_starts_on_monday_and_reflects_selected_and_today_flags()
    {
        var sessions = new[]
        {
            Session(1, "数学", "10:00", "10:50"),
            Session(2, "英语", "10:55", "11:30"),
        };
        var week = U2TimetableLogic.BuildWeek(sessions, Day, Day);

        Assert.Equal(7, week.Count);
        Assert.Equal(new DateOnly(2026, 12, 14), week[0].Date);
        Assert.Equal("周一", week[0].Weekday);
        Assert.Equal(new DateOnly(2026, 12, 20), week[6].Date);
        var selected = week.Single(d => d.IsSelected);
        Assert.True(selected.IsToday);
        Assert.Equal("数学 · 英语", selected.Summary);
        Assert.Equal(2, selected.SessionCount);
        Assert.Equal("暂无课次", week[0].Summary);
    }

    [Fact]
    public void Task_steps_prefer_real_first_action_and_strip_markers_without_fabricating()
    {
        var task = new StudyDayTaskDto
        {
            FirstAction = "先独立重做错题",
            Instructions = "先独立重做错题\n2、标出第一处卡点\n3. 对照讲解",
        };

        var steps = U2TimetableLogic.BuildSteps(task);

        Assert.Equal(new[] { "先独立重做错题", "标出第一处卡点", "对照讲解" }, steps);
        Assert.Empty(U2TimetableLogic.BuildSteps(null));
        Assert.Empty(U2TimetableLogic.BuildSteps(new StudyDayTaskDto()));
    }

    [Fact]
    public void Resources_keep_locked_and_unbound_truth_instead_of_fake_links()
    {
        var task = new StudyDayTaskDto
        {
            Primary =
            [
                new StudyTaskAssetDto { Key = "a", DisplayName = "资料A", OpenUrl = "https://example.com/a" },
                new StudyTaskAssetDto { Key = "b", DisplayName = "答案B", Locked = true },
            ],
            Fallback =
            [
                new StudyTaskAssetDto { Key = "c", DisplayName = "备用C", FileNameToFind = "c.pdf" },
            ],
        };

        var resources = U2TimetableLogic.BuildResources(task);

        Assert.Equal(3, resources.Count);
        Assert.Equal("https://example.com/a", resources[0].Url);
        Assert.Null(resources[1].Url);
        Assert.True(resources[1].Locked);
        Assert.Null(resources[2].Url);
        Assert.Equal("c.pdf", resources[2].Hint);
    }

    [Fact]
    public void Teacher_is_never_presented_as_verified_when_only_a_candidate_exists()
    {
        var overview = new StudyPlanOverviewDto
        {
            Subjects =
            [
                new PlanSubjectDto { CourseId = 1, TeacherMain = "示例主讲", TeacherStatus = "selected_in_discussion" },
                new PlanSubjectDto { CourseId = 2, TeacherMain = "张老师", TeacherStatus = "verified" },
            ],
        };
        var a = Session(1, "数学", "10:00", "10:50");
        var b = Session(2, "英语", "10:55", "11:30");

        Assert.Equal("示例主讲（候选 · 待核实）", U2TimetableLogic.TeacherDisplay(overview, a));
        Assert.Equal("张老师", U2TimetableLogic.TeacherDisplay(overview, b));
        Assert.Equal("未确认教师", U2TimetableLogic.TeacherDisplay(null, a));
    }

    [Fact]
    public void Feedback_state_text_keeps_zero_and_unknown_distinct()
    {
        Assert.Equal("未登记", U2TimetableLogic.FeedbackStateText(null));
        Assert.Equal("已登记：没学（0 分钟）", U2TimetableLogic.FeedbackStateText(new U2FeedbackLessonView { State = 2, ConfirmedMinutes = 0, HasRecord = true }));
        Assert.Equal("已登记：整节 50 分钟", U2TimetableLogic.FeedbackStateText(new U2FeedbackLessonView { State = 3, ConfirmedMinutes = 50, HasRecord = true }));
        Assert.Equal("仅计时 · 未登记时长", U2TimetableLogic.FeedbackStateText(new U2FeedbackLessonView { State = 1, TimerRunning = true, TimerSeconds = 120 }));
        Assert.Equal("仅计时 · 未登记时长", U2TimetableLogic.FeedbackStateText(new U2FeedbackLessonView { State = 0, TimerSeconds = 30 }));
    }

    [Fact]
    public void Class_clock_session_id_parser_only_accepts_the_s_prefix()
    {
        Assert.Equal(42, U2TimetableLogic.SessionIdOf(Occ(42, "数学", "10:00", "10:50")));
        Assert.Null(U2TimetableLogic.SessionIdOf(null));
        Assert.Null(U2TimetableLogic.SessionIdOf(new ClassOccurrence("x:12", At(10, 0), At(11, 0), "数学", null, null, null)));
    }
}

public class U2ChromeNavigationTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("today", 0)]
    [InlineData("timetable", 1)]
    [InlineData("timetable?date=2026-12-18&lesson=s%3A12", 1)]
    [InlineData("auswertung", 2)]
    [InlineData("records", 2)]
    [InlineData("setup", -1)]
    [InlineData("calendar", -1)]
    [InlineData("coach/head_coach/10", -1)]
    public void Primary_tabs_only_map_the_three_designed_entries(string relative, int expected)
    {
        Assert.Equal(expected, U2Chrome.TabFor(relative));
    }

    [Fact]
    public void Date_uses_the_short_design_form_not_a_hard_coded_sample()
    {
        Assert.Equal("12.18 周五", U2Chrome.FormatDate(new DateTime(2026, 12, 18)));
        Assert.Equal("12.20 周日", U2Chrome.FormatDate(new DateTime(2026, 12, 20)));
    }
}
