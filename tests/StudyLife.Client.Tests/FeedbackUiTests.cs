// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using StudyLife.Client.Components.Records;
using StudyLife.Client.Models;
using StudyLife.Client.Pages;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>
/// U3 UI regression suite: the records page and the one feedback sheet against an in-memory
/// implementation of the D5/D7 wire contract.
/// </summary>
public class FeedbackUiTests : IAsyncLifetime
{
    private static readonly TimeSpan T = TimeSpan.FromSeconds(10);
    // 2026-12-18 10:00 Asia/Shanghai = 02:00 UTC.
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);
    private const string MathId = "s:101";
    private const string EnglishId = "s:102";
    private const string PhysicsId = "s:103";
    private const string ChineseId = "s:104";
    private const string LegacyId = "s:105";
    private const string LastWeekId = "s:106";
    private const string LastMonthId = "s:107";
    private const string WithdrawnId = "s:108";
    private const string OctId = "s:109";

    private readonly BunitContext _ctx = new();
    private readonly FakeFeedbackServer _server = new();
    private readonly MemoryJsRuntime _js = new();
    private readonly SessionTokenStore _tokens;

    public FeedbackUiTests()
    {
        _tokens = new SessionTokenStore(_js);
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddSingleton<IJSRuntime>(_js);
        _ctx.Services.AddSingleton<TimeProvider>(new FixedFeedbackClock(Now));
        _ctx.Services.AddSingleton(_tokens);
        _ctx.Services.AddSingleton(new HttpClient(_server) { BaseAddress = new Uri("http://localhost/") });
        _ctx.Services.AddSingleton(sp => new FeedbackClient(sp.GetRequiredService<HttpClient>(), _js, _tokens));
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _ctx.DisposeAsync();

    private static DateTimeOffset Bj(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));

    private static FakeLesson Add(int account, string id, string subject, string topic, DateTimeOffset start, int minutes, bool withdrawn = false)
    {
        var lesson = new FakeLesson
        {
            LessonId = id, SubjectId = subject, Topic = topic, StartsAt = start, EndsAt = start.AddMinutes(minutes), Withdrawn = withdrawn,
        };
        return lesson;
    }

    private FakeLesson Seed(int account, string id, string subject, string topic, DateTimeOffset start, int minutes, bool withdrawn = false)
    {
        var lesson = Add(account, id, subject, topic, start, minutes, withdrawn);
        _server.AddLesson(account, lesson);
        return lesson;
    }

    private static void SetRecord(FakeLesson lesson, int? kind, int? minutes, int revision = 1,
        string? note = null, string? blocker = null, string? selfFeedback = null, bool completed = false, bool legacy = false)
    {
        lesson.Record = new FeedbackRecordDto
        {
            AccountId = 1, LessonId = lesson.LessonId, PlanVersion = legacy ? "legacy" : "d7-test",
            LessonStartsAt = lesson.StartsAt, LessonEndsAt = lesson.EndsAt,
            SubjectId = lesson.SubjectId, Topic = lesson.Topic ?? "",
            RegistrationKind = kind, ActualMinutes = minutes, Completed = completed,
            SelfNote = note, Blocker = blocker, SelfFeedback = selfFeedback ?? "",
            Revision = legacy ? 0 : revision, UpdatedAt = Now,
        };
        if (legacy) lesson.HadLegacy = true;
    }

    private void SeedStandard()
    {
        _server.AccountId = 1;
        var math = Seed(1, MathId, "math", "立体几何", Bj(2026, 12, 18, 10), 50);
        SetRecord(math, FeedbackKinds.Partial, 20, revision: 1, note: "今天数学");
        var english = Seed(1, EnglishId, "english", "词汇复习", Bj(2026, 12, 18, 11), 50);
        _ = english; // unregistered: no record, no timer
        var physics = Seed(1, PhysicsId, "physics", "电场", Bj(2026, 12, 18, 14), 50);
        SetRecord(physics, FeedbackKinds.NotStudied, 0, revision: 1);
        var chinese = Seed(1, ChineseId, "chinese", "文言文", Bj(2026, 12, 18, 15), 45);
        SetRecord(chinese, FeedbackKinds.WholeSession, 45, revision: 1);
        var legacy = Seed(1, LegacyId, "math", "旧函数课", Bj(2026, 12, 14, 10), 50); // Monday of this week
        SetRecord(legacy, null, 30, legacy: true, note: "旧记录备注");
        var lastWeek = Seed(1, LastWeekId, "physics", "上周力学", Bj(2026, 12, 9, 10), 50);
        SetRecord(lastWeek, FeedbackKinds.Partial, 35, revision: 1);
        var lastMonth = Seed(1, LastMonthId, "english", "十一月阅读", Bj(2026, 11, 10, 10), 50);
        SetRecord(lastMonth, FeedbackKinds.WholeSession, 50, revision: 1);
        var withdrawn = Seed(1, WithdrawnId, "biology", "撤课细胞", Bj(2026, 11, 11, 10), 50, withdrawn: true);
        SetRecord(withdrawn, FeedbackKinds.Partial, 15, revision: 1, note: "撤课后保留");
        var oct = Seed(1, OctId, "chemistry", "十月方程式", Bj(2026, 10, 5, 10), 50);
        SetRecord(oct, FeedbackKinds.Partial, 25, revision: 1);
        _server.AddUnplaced("biology", 40, Bj(2026, 11, 1, 12));

        _server.Plan = new StudyPlanOverviewDto
        {
            TargetScore = 620,
            ReferenceTotalScore = 378,
            HistoricalRecoveryLow = 430,
            HistoricalRecoveryHigh = 460,
            ExamFirstDay = new DateTime(2027, 6, 7),
            StandardWeeklyMinutes = 1440,
            Phases = [new PlanPhaseDto { Name = "恢复期", Goal = "先恢复 430–460 分能力", IsCurrent = true }],
            ExamResults =
            [
                new ExamResultDto { CourseName = "数学", Name = "12 月月考", ExamDate = new DateTime(2026, 12, 10), RawScore = 105 },
            ],
            Mastery =
            [
                new MasteryRecordDto { CourseName = "数学", Topic = "函数", Level = "L2" },
                new MasteryRecordDto { CourseName = "英语", Topic = "词汇", Level = "L4" },
                new MasteryRecordDto { CourseName = "物理", Topic = "电场", Level = "unassessed" },
            ],
        };
    }

    private IRenderedComponent<Records> RenderRecords()
    {
        var cut = _ctx.Render<Records>();
        cut.WaitForElement(".u3-hero-total", T);
        return cut;
    }

    private IRenderedComponent<FeedbackSheet> RenderSheet(string lessonId, int? suggestedMinutes = null)
    {
        var cut = _ctx.Render<FeedbackSheet>(p => p
            .Add(c => c.LessonId, lessonId)
            .Add(c => c.SuggestedMinutes, suggestedMinutes));
        cut.WaitForElement(".u3-sheet-status", T);
        return cut;
    }

    private static string Value(IRenderedComponent<FeedbackSheet> cut, string selector)
    {
        var element = cut.Find(selector);
        var attribute = element.GetAttribute("value");
        if (attribute is not null) return attribute;
        return element switch
        {
            IHtmlInputElement input => input.Value,
            IHtmlTextAreaElement area => area.Value,
            _ => element.TextContent,
        };
    }

    private bool DraftPersisted(string fragment) =>
        _js.Store.Values.Any(v =>
        {
            try
            {
                var draft = JsonSerializer.Deserialize<FeedbackDraft>(v, StudyLifeJson.Options);
                if (draft is null) return false;
                return new[]
                {
                    draft.Minutes, draft.Correct, draft.Total, draft.Score, draft.SelfNote, draft.Blocker,
                    draft.Resume, draft.Pending?.SubmissionId ?? "", draft.Pending?.SelfNote ?? "",
                }.Any(x => x?.Contains(fragment, StringComparison.Ordinal) == true);
            }
            catch (JsonException)
            {
                return false;
            }
        });

    // ── Records page ────────────────────────────────────────────────────────

    [Fact]
    public void Records_defaults_to_this_week_shows_all_states_and_browses_weeks_and_months()
    {
        SeedStandard();
        var cut = RenderRecords();

        // Current week: 20 (partial) + 0 (not studied) + 45 (whole) + 30 (legacy fallback) = 95.
        Assert.Equal("1 小时 35 分", cut.Find(".u3-hero-total").TextContent.Trim());
        var heroSub = cut.Find(".u3-hero-sub").TextContent;
        Assert.Contains("登记 4 条", heroSub);
        Assert.Contains("有学习 3 条", heroSub);
        Assert.Contains("数学", cut.Find(".u3-subjects").TextContent);
        Assert.Contains("不会按课表经过的时间自动增加", cut.Find(".u3-hero-foot").TextContent);

        // Today: every lesson is visible with its honest state; unknown is never 0.
        var todayLessons = cut.FindAll(".u3-lesson");
        Assert.Equal(4, todayLessons.Count);
        var todayText = cut.Find(".u3-lesson-list").TextContent;
        Assert.Contains("部分学习 · 20 分钟", todayText);
        Assert.Contains("没学 · 0 分钟", todayText);
        Assert.Contains("整节 · 45 分钟", todayText);
        Assert.Contains("今天数学", todayText);
        var englishRow = cut.FindAll(".u3-lesson").Single(b => b.TextContent.Contains("词汇复习"));
        Assert.Contains("未登记", englishRow.TextContent);
        Assert.DoesNotContain("0 分钟", englishRow.TextContent);
        Assert.Contains("补记", englishRow.TextContent);
        Assert.DoesNotContain("%", cut.Find(".u3-day-section").TextContent); // no fabricated mastery percentage

        // Legacy record of Monday is visible via the week strip.
        cut.FindAll(".u3-day").Single(b => b.GetAttribute("aria-label")!.StartsWith("12 月 14 日")).Click();
        cut.WaitForAssertion(() => Assert.Contains("旧函数课", cut.Find(".u3-lesson-list").TextContent), T);
        var legacyText = cut.Find(".u3-lesson-list").TextContent;
        Assert.Contains("旧记录 · 30 分钟", legacyText);
        Assert.Contains("旧记录备注", legacyText);

        // Cross-week: previous week has its own real record and its own total.
        cut.Find("button[aria-label='上一周']").Click();
        cut.WaitForAssertion(() => Assert.Equal("35 分钟", cut.Find(".u3-hero-total").TextContent.Trim()), T);
        cut.FindAll(".u3-day").Single(b => b.GetAttribute("aria-label")!.StartsWith("12 月 9 日")).Click();
        cut.WaitForAssertion(() => Assert.Contains("上周力学", cut.Find(".u3-lesson-list").TextContent), T);
        Assert.Contains("部分学习 · 35 分钟", cut.Find(".u3-lesson-list").TextContent);

        // Back to this week.
        cut.Find(".u3-todaybtn").Click();
        cut.WaitForAssertion(() => Assert.Equal("1 小时 35 分", cut.Find(".u3-hero-total").TextContent.Trim()), T);

        // Cross-month: November is reachable from the month navigator and the all-history month index.
        cut.Find("button[aria-label='上一个月']").Click();
        cut.WaitForAssertion(() => Assert.Contains("2026 年 11 月", cut.Find(".u3-calhead").TextContent), T);
        var monthChips = cut.FindAll(".u3-monthchip").Select(c => c.TextContent).ToList();
        Assert.Contains(monthChips, c => c.Contains("2026.12"));
        Assert.Contains(monthChips, c => c.Contains("2026.11"));
        Assert.Contains(monthChips, c => c.Contains("2026.10"));

        cut.FindAll("button.u3-mcell").Single(b => b.GetAttribute("aria-label")!.StartsWith("11 月 10 日")).Click();
        cut.WaitForAssertion(() => Assert.Contains("十一月阅读", cut.Find(".u3-lesson-list").TextContent), T);
        Assert.Contains("整节 · 50 分钟", cut.Find(".u3-lesson-list").TextContent);
        Assert.Contains("11 月 10 日", cut.Find(".u3-day-section h2").TextContent);

        // Withdrawn lesson keeps its archived record on its original day.
        cut.FindAll("button.u3-mcell").Single(b => b.GetAttribute("aria-label")!.StartsWith("11 月 11 日")).Click();
        cut.WaitForAssertion(() => Assert.Contains("撤课细胞", cut.Find(".u3-lesson-list").TextContent), T);
        Assert.Contains("已撤课 · 部分学习 · 15 分钟", cut.Find(".u3-lesson-list").TextContent);
        cut.FindAll(".u3-lesson").Single(b => b.TextContent.Contains("撤课细胞")).Click();
        cut.WaitForElement(".u3-readonly", T);
        var sheetText = cut.Find(".u3-sheet").TextContent;
        Assert.Contains("这节课已撤课", sheetText);
        Assert.Contains("不再接受新的登记", sheetText);
        Assert.Contains("撤课后保留", sheetText);
        Assert.DoesNotContain(cut.FindAll(".u3-sheet button"), b => b.TextContent.Contains("保存"));
        cut.Find(".u3-close").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".u3-sheet")), T);

        // Legacy rows that cannot be placed on a day stay visible, separately, without being counted.
        var unplaced = cut.Find(".u3-unplaced").TextContent;
        Assert.Contains("40 分钟", unplaced);
        Assert.Contains("这不是原学习日", unplaced);
        Assert.Contains("不计入任何一天或本周统计", cut.Find(".u3-unplaced").TextContent);

        // Real goal, exam and mastery facts (no invented percentage).
        var goal = cut.Find(".u3-goal").TextContent;
        Assert.Contains("620", goal);
        Assert.Contains("430–460", goal);
        Assert.Contains("12-10", goal);
        Assert.Contains("105 分", goal);
        Assert.Contains("已掌握", goal);
        Assert.Contains("待巩固", goal);
        Assert.Contains("不换算成百分比", goal);
    }

    [Fact]
    public void Records_updates_week_statistics_immediately_after_a_save()
    {
        SeedStandard();
        var cut = RenderRecords();
        Assert.Equal("1 小时 35 分", cut.Find(".u3-hero-total").TextContent.Trim());

        cut.FindAll(".u3-lesson").Single(b => b.TextContent.Contains("立体几何")).Click();
        cut.WaitForElement("#u3-minutes", T);
        cut.Find("#u3-minutes").Input("35");
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-receipt", T);
        Assert.Contains("已更正 · 第 2 版", cut.Find(".u3-receipt").TextContent);

        // Behind the open sheet the parent reloads unified stats: 95 + 15 = 110 minutes.
        cut.WaitForAssertion(() => Assert.Equal("1 小时 50 分", cut.Find(".u3-hero-total").TextContent.Trim()), T);
        cut.Find(".u3-close").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".u3-sheet")), T);
        var mathRow = cut.FindAll(".u3-lesson").Single(b => b.TextContent.Contains("立体几何"));
        Assert.Contains("部分学习 · 35 分钟", mathRow.TextContent);
        Assert.Equal(35, _server.Lesson(1, MathId).Record!.ActualMinutes);
        Assert.Equal(2, _server.Lesson(1, MathId).Record!.Revision);

        // The month summary agrees with its day cells (whole December: 35 + 0 + 45 + 30 + 35 = 145).
        cut.WaitForAssertion(() => Assert.Contains("本月已登记 2 小时 25 分 · 5 条", cut.Find(".u3-month-summary").TextContent), T);
    }

    // ── Feedback sheet: drafts, original lesson id, correction, duplicate ──

    [Fact]
    public async Task Drafts_and_saves_stay_bound_to_the_original_lesson_across_a_lesson_switch()
    {
        SeedStandard();
        var math = RenderSheet(MathId);
        math.FindAll(".u3-kind").Single(b => b.TextContent.Contains("部分学习")).Click();
        math.WaitForElement("#u3-minutes", T);
        math.Find("#u3-minutes").Input("25");
        math.Find("#u3-note").Input("补记备注");
        await WaitUntilAsync(() => DraftPersisted("补记备注"));

        // Closing without saving keeps the draft (bound to math s:101).
        math.Find(".u3-close").Click();
        await WaitUntilAsync(() => _js.Store.Keys.Any(k => k.EndsWith(":" + MathId)));
        math.Dispose();

        // The English lesson starts; its sheet is a different lesson with its own empty draft.
        var english = RenderSheet(EnglishId);
        Assert.Contains("未登记", english.Find(".u3-sheet-status").TextContent);
        Assert.Equal("", Value(english, "#u3-note"));
        Assert.DoesNotContain("补记备注", english.Markup);
        english.Dispose();

        // Back to maths: the original lesson's draft (kind, minutes, note) is restored.
        var restored = RenderSheet(MathId);
        Assert.Contains("已恢复这节课未保存的草稿", restored.Find(".u3-sheet").TextContent);
        Assert.Contains("s:101", restored.Find(".u3-sheet-id").TextContent);
        Assert.Contains("is-on", restored.FindAll(".u3-kind").Single(b => b.TextContent.Contains("部分学习")).ClassName);
        Assert.Equal("25", Value(restored, "#u3-minutes"));
        Assert.Equal("补记备注", Value(restored, "#u3-note"));
        Assert.Equal("部分学习 · 20 分钟", restored.Find(".u3-chip").TextContent); // saved state is still 20

        restored.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        restored.WaitForElement(".u3-receipt", T);
        Assert.Contains("已更正 · 第 2 版", restored.Find(".u3-receipt").TextContent);

        // The write went to the original maths lesson only, with expectedRevision 1, never to English.
        var submission = Assert.Single(_server.Received);
        Assert.Equal(MathId, submission.LessonId);
        Assert.Equal(1, submission.ExpectedRevision);
        Assert.Equal(FeedbackKinds.Partial, submission.Kind);
        Assert.Equal(25, submission.ActualMinutes);
        Assert.Equal("补记备注", submission.SelfNote);
        Assert.Equal(2, _server.Lesson(1, MathId).Record!.Revision);
        Assert.Equal(25, _server.Lesson(1, MathId).Record!.ActualMinutes);
        Assert.Null(_server.Lesson(1, EnglishId).Record);
        Assert.Contains("部分学习 · 25 分钟", restored.Find(".u3-chip").TextContent);
    }

    [Fact]
    public void Duplicate_save_is_idempotent_and_correction_uses_the_current_revision()
    {
        SeedStandard();
        var cut = RenderSheet(EnglishId);
        cut.FindAll(".u3-kind").Single(b => b.TextContent.Contains("部分学习")).Click();
        cut.WaitForElement("#u3-minutes", T);
        cut.Find("#u3-minutes").Input("30");
        cut.Find("#u3-note").Input("第一次");
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-receipt", T);
        Assert.Contains("已保存 · 第 1 版", cut.Find(".u3-receipt").TextContent);
        Assert.Equal(1, _server.Lesson(1, EnglishId).Record!.Revision);
        Assert.Equal(30, _server.Lesson(1, EnglishId).Record!.ActualMinutes);

        // Saving the identical form again is a duplicate: no revision bump, no double count.
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("没有变化，未重复计数", cut.Find(".u3-receipt").TextContent), T);
        Assert.Equal(1, _server.Lesson(1, EnglishId).Record!.Revision);
        Assert.Equal(30, _server.Lesson(1, EnglishId).Record!.ActualMinutes);
        Assert.Equal(2, _server.Received.Count);

        // Correction: change the note, expects revision 1, lands revision 2.
        cut.Find("#u3-note").Input("更正后的备注");
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("已更正 · 第 2 版", cut.Find(".u3-receipt").TextContent), T);
        Assert.Equal(2, _server.Lesson(1, EnglishId).Record!.Revision);
        Assert.Equal("更正后的备注", _server.Lesson(1, EnglishId).Record!.SelfNote);
        Assert.Equal(30, _server.Lesson(1, EnglishId).Record!.ActualMinutes);
        Assert.Equal(3, _server.Received.Count);
        Assert.Equal(0, _server.Received[0].ExpectedRevision);
        Assert.Equal(1, _server.Received[2].ExpectedRevision);
        Assert.NotEqual(_server.Received[1].SubmissionId, _server.Received[2].SubmissionId);
        Assert.Equal(30, _server.Lesson(1, EnglishId).Record!.ActualMinutes); // minutes never summed twice
    }

    [Fact]
    public async Task Network_failure_keeps_the_pending_submission_and_retry_or_refresh_reuses_its_id()
    {
        SeedStandard();
        var cut = RenderSheet(EnglishId);
        cut.FindAll(".u3-kind").Single(b => b.TextContent.Contains("部分学习")).Click();
        cut.WaitForElement("#u3-minutes", T);
        cut.Find("#u3-minutes").Input("30");
        cut.Find("#u3-note").Input("离线保存");
        _server.FailNextPostWithNetwork = true;
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-notice.is-error", T);
        Assert.Contains("保存结果尚未确认", cut.Find(".u3-notice.is-error").TextContent);
        var firstId = Assert.Single(_server.Received).SubmissionId;
        await WaitUntilAsync(() => DraftPersisted(firstId));
        Assert.Contains("用同一提交编号重试", cut.Find(".u3-sheet-actions .u3-btn.is-primary").TextContent);
        Assert.Null(_server.Lesson(1, EnglishId).Record);

        // Refresh: a brand new sheet instance for the same original lesson restores the draft + pending id.
        cut.Dispose();
        var refreshed = RenderSheet(EnglishId);
        Assert.Contains("已恢复这节课未保存的草稿", refreshed.Find(".u3-sheet").TextContent);
        Assert.Contains("用同一提交编号重试", refreshed.Find(".u3-sheet-actions .u3-btn.is-primary").TextContent);
        Assert.Equal("30", Value(refreshed, "#u3-minutes"));
        Assert.Equal("离线保存", Value(refreshed, "#u3-note"));
        refreshed.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        refreshed.WaitForElement(".u3-receipt", T);
        Assert.Contains("已保存 · 第 1 版", refreshed.Find(".u3-receipt").TextContent);

        Assert.Equal(2, _server.Received.Count);
        Assert.Equal(_server.Received[0].SubmissionId, _server.Received[1].SubmissionId);
        Assert.Equal(JsonSerializer.Serialize(_server.Received[0], StudyLifeJson.Options),
            JsonSerializer.Serialize(_server.Received[1], StudyLifeJson.Options));
        var record = _server.Lesson(1, EnglishId).Record!;
        Assert.Equal(1, record.Revision);
        Assert.Equal(30, record.ActualMinutes);
        Assert.False(DraftPersisted("u3-"));
        Assert.Contains("新登记", refreshed.Find(".u3-sheet-status").TextContent);
        Assert.Contains("部分学习 · 30 分钟", refreshed.Find(".u3-chip").TextContent);

        // Retryable (503) also keeps the pending id and replays it.
        refreshed.Dispose();
        var retryable = RenderSheet(PhysicsId); // existing zero record: only change the note
        retryable.Find("#u3-note").Input("503 重试");
        _server.RetryablePostsRemaining = 1;
        retryable.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        retryable.WaitForElement(".u3-notice.is-error", T);
        Assert.Contains("用同一提交编号重试", retryable.Find(".u3-sheet-actions .u3-btn.is-primary").TextContent);
        var retryableId = _server.Received[^1].SubmissionId;
        retryable.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        retryable.WaitForElement(".u3-receipt", T);
        Assert.Equal(retryableId, _server.Received[^1].SubmissionId);
        Assert.Equal("503 重试", _server.Lesson(1, PhysicsId).Record!.SelfNote);
    }

    [Fact]
    public void Conflict_requires_an_explicit_choice_and_overwrite_uses_the_latest_revision()
    {
        SeedStandard();
        var cut = RenderSheet(MathId);
        Assert.Equal("20", Value(cut, "#u3-minutes"));

        // Another device changes the same record while the sheet is open.
        var math = _server.Lesson(1, MathId);
        math.Record!.ActualMinutes = 30;
        math.Record.SelfNote = "别处更新";
        math.Record.Revision = 2;

        cut.Find("#u3-note").Input("我的更正");
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-conflict", T);
        Assert.Contains("已在别处更新到第 2 版", cut.Find(".u3-conflict").TextContent);
        Assert.Equal("我的更正", Value(cut, "#u3-note")); // user's input is not overwritten
        Assert.Equal(2, math.Record.Revision); // nothing was written yet

        // Adopt the latest record: form is reset to the server's revision 2.
        cut.FindAll(".u3-conflict .u3-btn").Single(b => b.TextContent.Contains("采用最新记录")).Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".u3-conflict")), T);
        Assert.Equal("别处更新", Value(cut, "#u3-note"));
        Assert.Equal("30", Value(cut, "#u3-minutes"));
        Assert.Contains("部分学习 · 30 分钟", cut.Find(".u3-chip").TextContent);
        Assert.Equal(2, math.Record.Revision);

        // A second external change; the user explicitly overwrites with their own content.
        math.Record.ActualMinutes = 40;
        math.Record.SelfNote = "第二次别处更新";
        math.Record.Revision = 3;
        cut.Find("#u3-note").Input("我的最终内容");
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-conflict", T);
        Assert.Contains("第 3 版", cut.Find(".u3-conflict").TextContent);
        cut.FindAll(".u3-conflict .u3-btn").Single(b => b.TextContent.Contains("仍按我的内容更正")).Click();
        cut.WaitForElement(".u3-receipt", T);
        Assert.Contains("已更正 · 第 4 版", cut.Find(".u3-receipt").TextContent);
        Assert.Equal(4, math.Record.Revision);
        Assert.Equal("我的最终内容", math.Record.SelfNote);
        Assert.Equal(30, math.Record.ActualMinutes); // the user's form had 30 (adopted), not the other device's 40
        Assert.Equal(3, _server.Received[^1].ExpectedRevision);
        Assert.NotEqual(_server.Received[0].SubmissionId, _server.Received[^1].SubmissionId);
    }

    [Fact]
    public async Task Unregistered_is_unknown_explicit_zero_is_zero_and_withdrawn_is_read_only()
    {
        SeedStandard();
        var cut = RenderSheet(EnglishId);
        Assert.Equal("未登记", cut.Find(".u3-chip").TextContent.Trim());
        Assert.DoesNotContain("0 分钟", cut.Find(".u3-sheet-status").TextContent);

        // A blank save is refused client-side; nothing is posted and the lesson stays unknown.
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-notice.is-error", T);
        Assert.Contains("还没有填写任何反馈", cut.Find(".u3-notice.is-error").TextContent);
        Assert.Empty(_server.Received);
        Assert.Null(_server.Lesson(1, EnglishId).Record);

        // Explicitly choosing "没学" submits kind=NotStudied, 0 minutes, and counts as a 0-minute record.
        cut.FindAll(".u3-kind").Single(b => b.TextContent.Contains("没学")).Click();
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-receipt", T);
        Assert.Contains("没学 · 0 分钟", cut.Find(".u3-chip").TextContent);
        var submission = Assert.Single(_server.Received);
        Assert.Equal(FeedbackKinds.NotStudied, submission.Kind);
        Assert.Equal(0, submission.ActualMinutes);
        var record = _server.Lesson(1, EnglishId).Record!;
        Assert.Equal(0, record.ActualMinutes);
        Assert.Equal(FeedbackKinds.NotStudied, record.RegistrationKind);

        var client = _ctx.Services.GetRequiredService<FeedbackClient>();
        var stats = await client.GetStatsAsync(new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 18));
        Assert.NotNull(stats);
        Assert.Equal(20 + 0 + 45 + 0, stats!.ConfirmedMinutes); // 65: the explicit zero adds nothing
        Assert.Equal(4, stats.RecordCount); // math, physics zero, Chinese whole, English zero
        Assert.Equal(2, stats.StudiedRecordCount); // math + Chinese only
        cut.Dispose();

        // Withdrawn lesson: read-only record details, no save path.
        var withdrawn = RenderSheet(WithdrawnId);
        withdrawn.WaitForElement(".u3-readonly", T);
        var text = withdrawn.Find(".u3-sheet").TextContent;
        Assert.Contains("不再接受新的登记", text);
        Assert.Contains("已撤课 · 部分学习 · 15 分钟", text);
        Assert.Contains("撤课后保留", text);
        Assert.DoesNotContain(withdrawn.FindAll(".u3-sheet button"), b => b.TextContent.Contains("保存") || b.TextContent.Contains("更正"));
        withdrawn.Find(".u3-close").Click();
        Assert.Single(_server.Received); // only the earlier zero submission
    }

    [Fact]
    public async Task Drafts_and_reads_are_scoped_per_account_across_a_session_switch()
    {
        SeedStandard();
        _server.AddLesson(2, Add(2, MathId, "math", "第二账号数学", Bj(2026, 12, 18, 10), 50));

        var client = _ctx.Services.GetRequiredService<FeedbackClient>();
        Assert.Equal(1, await client.EnsureAccountAsync());
        await client.SaveDraftAsync(MathId, new FeedbackDraft
        {
            KindCode = FeedbackKinds.Partial, Minutes = "22", SelfNote = "A 的草稿", SavedAt = Now,
        });
        Assert.NotNull(await client.LoadDraftAsync(MathId));

        // Switch account without reloading the SPA: the session invalidation resets the account
        // scope and the next account-info answers account 2.
        _server.AccountId = 2;
        _tokens.NotifySessionInvalidated();
        Assert.Null(client.AccountId);
        Assert.Equal(2, await client.EnsureAccountAsync());
        Assert.Null(await client.LoadDraftAsync(MathId)); // A's draft is not visible to B
        var view = await client.GetLessonAsync(MathId);
        Assert.NotNull(view);
        Assert.Equal("第二账号数学", view!.Lesson.Topic);
        Assert.False(view.HasRecord);
        var history = await client.GetHistoryAsync(new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 18));
        Assert.Equal("第二账号数学", Assert.Single(history!.Items).View.Lesson.Topic);
        var stats = await client.GetStatsAsync(new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 18));
        Assert.Equal(0, stats!.RecordCount);
        Assert.Equal(0, stats.ConfirmedMinutes);

        // Back to account 1: the draft was namespaced by account and is restored.
        _server.AccountId = 1;
        _tokens.NotifySessionInvalidated();
        Assert.Equal(1, await client.EnsureAccountAsync());
        var restored = await client.LoadDraftAsync(MathId);
        Assert.NotNull(restored);
        Assert.Equal("A 的草稿", restored!.SelfNote);
        Assert.Equal("22", restored.Minutes);
    }

    [Fact]
    public async Task Saved_draft_is_cleared_and_reopening_shows_the_saved_record_not_stale_input()
    {
        SeedStandard();
        var cut = RenderSheet(MathId);
        cut.Find("#u3-note").Input("保存后的备注");
        await WaitUntilAsync(() => DraftPersisted("保存后的备注"));
        cut.Find(".u3-sheet-actions .u3-btn.is-primary").Click();
        cut.WaitForElement(".u3-receipt", T);
        Assert.False(DraftPersisted("保存后的备注"));
        cut.Dispose();

        var reopened = RenderSheet(MathId);
        Assert.DoesNotContain("已恢复这节课未保存的草稿", reopened.Find(".u3-sheet").TextContent);
        Assert.Equal("保存后的备注", Value(reopened, "#u3-note"));
        Assert.Contains("部分学习 · 20 分钟", reopened.Find(".u3-chip").TextContent);
        Assert.Contains("第 2 版", reopened.Find(".u3-sheet-status").TextContent);
        reopened.Find("#u3-note").Input("只改备注");
        await WaitUntilAsync(() => DraftPersisted("只改备注"));
        Assert.Equal("只改备注", Value(reopened, "#u3-note"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("condition was not reached within 10 seconds");
            await Task.Delay(15);
        }
    }

    [Fact]
    public async Task Client_has_no_legacy_feedback_write_left_and_today_uses_the_unified_sheet()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "StudyLife.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var clientRoot = Path.Combine(dir!.FullName, "src", "StudyLife.Client");
        var sources = Directory.GetFiles(clientRoot, "*.razor", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(clientRoot, "*.cs", SearchOption.AllDirectories))
            .Concat(Directory.GetFiles(clientRoot, "*.js", SearchOption.AllDirectories))
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();
        foreach (var file in sources)
        {
            var text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain("StudyTaskRecordRequestDto", text);
            Assert.DoesNotContain("/record\"", text);
        }
        var today = await File.ReadAllTextAsync(Path.Combine(clientRoot, "Pages", "Today.razor"));
        Assert.Contains("FeedbackSheet", today);
        Assert.DoesNotContain("tasks/{task.SessionId}/record", today);
        var todayCode = await File.ReadAllTextAsync(Path.Combine(clientRoot, "Pages", "Today.razor.cs"));
        Assert.Contains("\"s:\" + task.SessionId", todayCode);
        Assert.DoesNotContain("tasks/{task.SessionId}/record", todayCode);
        Assert.DoesNotContain("StudyTaskRecordRequestDto", todayCode);
    }
}
