// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Gaokao.CoreOnly;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Server.Tests.CoreOnly;

public class ExistingTimetableSnapshotMapperTests
{
    private const int AccountId = 7;

    private static DateTime Local(int day, int hour, int minute) =>
        new(2026, 12, day, hour, minute, 0, DateTimeKind.Unspecified);

    private static DateTimeOffset Beijing(int day, int hour, int minute, int second = 0) =>
        new(2026, 12, day, hour, minute, second, TimeSpan.FromHours(8));

    [Fact]
    public void Maps_real_session_task_subject_and_time_fields()
    {
        var sessions = new[]
        {
            new StudySessionEntity
            {
                Id = 101, AuthUserId = AccountId, CourseId = 11, CourseName = "数学",
                StartTime = Local(18, 10, 0), EndTime = Local(18, 10, 50), Topic = "函数",
                RecurrenceGroupId = null, TimerModeId = 1, IsCompleted = false,
            },
            new StudySessionEntity
            {
                Id = 102, AuthUserId = AccountId, CourseId = 12, CourseName = "英语",
                StartTime = Local(18, 10, 55), EndTime = Local(18, 11, 30), Topic = "Unit 3 单词",
                RecurrenceGroupId = "ai-99", TimerModeId = 1, IsCompleted = false,
            },
        };
        var tasks = new[]
        {
            new PlanLaunchTaskEntity
            {
                Id = 1, AuthUserId = AccountId, SessionId = 101, TaskKey = "v5-2026-12-18-math-01",
                SubjectId = "math", Instructions = "先读题干，标出已知条件。再做第 1–3 题。",
            },
            new PlanLaunchTaskEntity
            {
                Id = 2, AuthUserId = AccountId, SessionId = 102, TaskKey = "v5-2026-12-18-english-01",
                SubjectId = "english", Instructions = "先朗读单词表 10 分钟。",
            },
        };
        var subjects = new[]
        {
            new PlanSubjectEntity
            {
                Id = 1, AuthUserId = AccountId, CourseId = 11, Name = "数学",
                TeacherMain = "张三", TeacherStatus = "tentative_pending_trial_and_assessment",
            },
            new PlanSubjectEntity
            {
                Id = 2, AuthUserId = AccountId, CourseId = 12, Name = "英语",
                TeacherMain = "李四", TeacherStatus = "verified",
            },
        };
        var syncedAt = Beijing(18, 8, 0);
        var snapshot = ExistingTimetableSnapshotMapper.Map(
            AccountId,
            42,
            syncedAt,
            Beijing(18, 0, 0),
            Beijing(19, 0, 0),
            sessions,
            tasks,
            subjects);

        Assert.Equal(AccountId, snapshot.AccountId);
        Assert.Equal(42, snapshot.Version);
        Assert.Equal(syncedAt.ToUniversalTime(), snapshot.SyncedAt);
        Assert.Equal(Beijing(18, 0, 0).ToUniversalTime(), snapshot.CoverageStart);
        Assert.Equal(Beijing(19, 0, 0).ToUniversalTime(), snapshot.CoverageEnd);
        Assert.True(TimetableSnapshotValidator.Validate(snapshot).IsValid);

        var math = snapshot.Classes.Single(c => c.ClassId == "s:101");
        Assert.Equal(Beijing(18, 10, 0), math.StartsAt);
        Assert.Equal(Beijing(18, 10, 50), math.EndsAt);
        Assert.Equal(TimeSpan.Zero, math.StartsAt.Offset);
        Assert.Equal("数学", math.Subject);
        Assert.Null(math.Teacher); // tentative teacher text is not reliable
        Assert.Equal("函数", math.Topic);
        Assert.Equal("先读题干，标出已知条件。再做第 1–3 题。", math.ActionText);

        var english = snapshot.Classes.Single(c => c.ClassId == "s:102");
        Assert.Equal("英语", english.Subject);
        Assert.Equal("李四", english.Teacher); // only an explicitly verified teacher is exposed
        Assert.Equal("先朗读单词表 10 分钟。", english.ActionText);
        Assert.Equal("ai-99", sessions[1].RecurrenceGroupId); // series id is not the occurrence identity

        var result = ClassroomClock.Evaluate(snapshot, Beijing(18, 10, 20));
        Assert.Equal(ClassPhase.InClass, result.Status.Phase);
        Assert.Equal("s:101", result.Status.CurrentClass?.ClassId);
        Assert.Equal("s:102", result.Status.NextClass?.ClassId);
        Assert.Contains(result.Plan.Events, e => e.Type == ReminderEventType.ClassEnd
            && e.SourceClassId == "s:101"
            && e.Title == "数学 · 先读题干，标出已知条件");
    }

    [Fact]
    public void Manual_session_without_task_is_kept_and_other_account_rows_are_ignored()
    {
        var manual = new StudySessionEntity
        {
            Id = 201, AuthUserId = AccountId, CourseId = 31, CourseName = "物理",
            StartTime = Local(18, 14, 0), EndTime = Local(18, 15, 0), Topic = "电场",
            RecurrenceGroupId = null,
        };
        var foreign = new StudySessionEntity
        {
            Id = 202, AuthUserId = 8, CourseId = 31, CourseName = "化学",
            StartTime = Local(18, 16, 0), EndTime = Local(18, 17, 0),
        };
        var otherAccountTask = new PlanLaunchTaskEntity
        {
            Id = 3, AuthUserId = 8, SessionId = 201, TaskKey = "foreign-task",
            SubjectId = "physics", Instructions = "不应读取的他人任务",
        };
        var otherAccountSubject = new PlanSubjectEntity
        {
            Id = 3, AuthUserId = 8, CourseId = 31, Name = "他人学科",
            TeacherMain = "他人教师", TeacherStatus = "verified",
        };

        var snapshot = ExistingTimetableSnapshotMapper.Map(
            AccountId,
            7,
            Beijing(18, 8, 0),
            Beijing(18, 0, 0),
            Beijing(19, 0, 0),
            [manual, foreign],
            [otherAccountTask],
            [otherAccountSubject]);

        var mapped = Assert.Single(snapshot.Classes);
        Assert.Equal("s:201", mapped.ClassId);
        Assert.Equal("物理", mapped.Subject);
        Assert.Null(mapped.Teacher);
        Assert.Null(mapped.ActionText);
        Assert.Equal("电场", mapped.Topic);
        Assert.True(TimetableSnapshotValidator.Validate(snapshot).IsValid);
    }

    [Fact]
    public void Cross_day_times_and_explicit_day_lunch_metadata_pass_through()
    {
        var night = new StudySessionEntity
        {
            Id = 301, AuthUserId = AccountId, CourseId = 11, CourseName = "数学",
            StartTime = Local(18, 23, 30), EndTime = Local(19, 0, 30), Topic = "夜自习",
        };
        var lunch = new LunchWindow(Beijing(18, 12, 0), Beijing(18, 13, 45));
        var snapshot = ExistingTimetableSnapshotMapper.Map(
            AccountId,
            9,
            Beijing(18, 8, 0),
            Beijing(18, 0, 0),
            Beijing(19, 3, 0),
            [night],
            completeDays: [new DateOnly(2026, 12, 18)],
            lunches: new Dictionary<DateOnly, LunchWindow> { [new DateOnly(2026, 12, 18)] = lunch });

        var mapped = Assert.Single(snapshot.Classes);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 15, 30, 0, TimeSpan.Zero), mapped.StartsAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 16, 30, 0, TimeSpan.Zero), mapped.EndsAt);
        var day = Assert.Single(snapshot.Days);
        Assert.Equal(new DateOnly(2026, 12, 18), day.Date);
        Assert.True(day.IsComplete);
        Assert.Equal(lunch, day.Lunch);

        var validation = TimetableSnapshotValidator.Validate(snapshot);
        Assert.True(validation.IsValid);
        var lunchStatus = ClassroomClock.GetStatus(snapshot, Beijing(18, 12, 30));
        Assert.Equal(ClassPhase.LunchBreak, lunchStatus.Phase);
        Assert.True(lunchStatus.DayHasLunchWindow);
        var lateNight = ClassroomClock.GetStatus(snapshot, Beijing(19, 0, 0));
        Assert.Equal(ClassPhase.InClass, lateNight.Phase);
        Assert.Equal("s:301", lateNight.CurrentClass?.ClassId);
    }

    [Fact]
    public void Subject_name_falls_back_to_plan_subject_then_task_subject_id()
    {
        var noCourseName = new StudySessionEntity
        {
            Id = 401, AuthUserId = AccountId, CourseId = 11, CourseName = " ",
            StartTime = Local(18, 10, 0), EndTime = Local(18, 10, 50),
        };
        var subject = new PlanSubjectEntity
        {
            Id = 11, AuthUserId = AccountId, CourseId = 11, Name = "化学",
        };
        var withSubject = ExistingTimetableSnapshotMapper.Map(
            AccountId, 1, Beijing(18, 8, 0), Beijing(18, 0, 0), Beijing(19, 0, 0),
            [noCourseName], subjects: [subject]);
        Assert.Equal("化学", Assert.Single(withSubject.Classes).Subject);

        var task = new PlanLaunchTaskEntity
        {
            Id = 4, AuthUserId = AccountId, SessionId = 401, TaskKey = "task-401",
            SubjectId = "math", Instructions = "",
        };
        var withTask = ExistingTimetableSnapshotMapper.Map(
            AccountId, 2, Beijing(18, 8, 0), Beijing(18, 0, 0), Beijing(19, 0, 0),
            [noCourseName], [task]);
        var mapped = Assert.Single(withTask.Classes);
        Assert.Equal("math", mapped.Subject);
        Assert.Null(mapped.ActionText);
    }

    [Fact]
    public void Effective_policy_teacher_wins_over_stale_plan_subject_teacher()
    {
        var session = new StudySessionEntity
        {
            Id = 451, AuthUserId = AccountId, CourseId = 100011, CourseName = "化学",
            StartTime = Local(18, 10, 0), EndTime = Local(18, 10, 50), Topic = "化学平衡",
        };
        var staleLegacySubject = new PlanSubjectEntity
        {
            Id = 451, AuthUserId = AccountId, CourseId = 100011, Name = "化学",
            // Even a stale legacy "verified" flag must not contradict the effective policy's
            // selected teacher/status used by the timetable overview.
            TeacherMain = "旧化学教师", TeacherStatus = "verified",
        };
        var policy = EffectivePlanPolicy.Current;
        var policySubject = policy.Subject("chem")!;

        var snapshot = ExistingTimetableSnapshotMapper.Map(
            AccountId, 43, Beijing(18, 8, 0), Beijing(18, 0, 0), Beijing(19, 0, 0),
            [session], subjects: [staleLegacySubject], policy: policy);

        var mapped = Assert.Single(snapshot.Classes);
        Assert.NotEqual("旧化学教师", policySubject.Teacher);
        Assert.Equal(policySubject.Teacher, mapped.TeacherCandidate);
        Assert.Equal(policy.TeacherStatusFor(policySubject.Id), mapped.TeacherStatus);
        Assert.Null(mapped.Teacher); // the default effective teacher is still provisional
    }
}
