// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components.Classroom;
using StudyLife.Shared.CoreOnly;
using static StudyLife.Client.Tests.Classroom.ClassroomTestFixtures;

namespace StudyLife.Client.Tests.Classroom;

public class ClassroomComponentTests : IAsyncLifetime
{
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class JsonHandler(Func<ClassClockStatus> status, Func<bool>? fail = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (fail?.Invoke() == true)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(status()),
            });
        }
    }

    private readonly BunitContext _ctx = new();
    private ClassroomClockStore? _store;

    private MutableClock Setup(
        DateTimeOffset now, Func<ClassClockStatus> status, out BunitJSModuleInterop module,
        bool merged = false)
    {
        var time = new MutableClock(now);
        var http = new HttpClient(new JsonHandler(status)) { BaseAddress = new Uri("http://localhost/") };
        _store = new ClassroomClockStore(http, time);
        _ctx.Services.AddSingleton<TimeProvider>(time);
        _ctx.Services.AddSingleton(_store);
        module = _ctx.JSInterop.SetupModule("./js/classroom/classroom-visual.js");
        module.Setup<bool>("isNativeFluidCloudMerged").SetResult(merged);
        module.Setup<long>("createClassroomVisual", _ => true).SetResult(7L);
        module.SetupVoid("classroomSetUi", _ => true).SetVoidResult();
        module.SetupVoid("classroomSetData", _ => true).SetVoidResult();
        module.SetupVoid("classroomDispose", _ => true).SetVoidResult();
        var modeBar = _ctx.JSInterop.SetupModule("./js/reminder-mode-bar.js");
        modeBar.Setup<int>("createReminderModeBar", _ => true).SetResult(19);
        modeBar.SetupVoid("updateReminderModeBar", _ => true).SetVoidResult();
        modeBar.SetupVoid("disposeReminderModeBar", _ => true).SetVoidResult();
        return time;
    }

    private IRenderedComponent<ClassroomExperience> Render(
        ClassroomView view = ClassroomView.Today,
        EventCallback<ClassroomLessonRequest> onLesson = default,
        EventCallback<ClassroomLessonRequest> onRecord = default,
        EventCallback<ClassroomView> onView = default,
        EventCallback<string> onTodayRecords = default)
    {
        return _ctx.Render<ClassroomExperience>(p =>
        {
            p.Add(x => x.View, view);
            if (onLesson.HasDelegate) p.Add(x => x.OnLessonRequested, onLesson);
            if (onRecord.HasDelegate) p.Add(x => x.OnRecordRequested, onRecord);
            if (onView.HasDelegate) p.Add(x => x.ViewRequested, onView);
            if (onTodayRecords.HasDelegate) p.Add(x => x.OnTodayRecordsRequested, onTodayRecords);
        });
    }

    private static JsonElement Arg(object? value)
    {
        if (value is JsonElement element) return element;
        if (value is string text && text.TrimStart().StartsWith('{'))
            return JsonDocument.Parse(text).RootElement.Clone();
        var json = JsonSerializer.Serialize(value);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static JsonElement Prop(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var exact)) return exact;
        var pascal = char.ToUpperInvariant(name[0]) + name[1..];
        return element.TryGetProperty(pascal, out var upper) ? upper : exact;
    }

    private static JsonElement LastSetData(BunitJSModuleInterop module)
    {
        var invocation = module.Invocations.Last(i => i.Identifier == "classroomSetData");
        return Arg(invocation.Arguments[1]);
    }

    private static void WaitForScene(IRenderedComponent<ClassroomExperience> cut,
        BunitJSModuleInterop module, string kind)
    {
        cut.WaitForAssertion(() =>
        {
            var calls = module.Invocations.Where(i => i.Identifier == "classroomSetData").ToArray();
            Assert.NotEmpty(calls);
            var data = Arg(calls[^1].Arguments[1]);
            Assert.Equal(kind, Prop(Prop(data, "scene"), "kind").GetString());
        }, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Markup_ContainsOnePersistentIslandAndOneCountdown()
    {
        Setup(At(10, 20), () => StatusAt(At(10, 20)), out _);
        var cut = Render();

        Assert.Single(cut.FindAll("[data-sf='island']"));
        Assert.Single(cut.FindAll("[data-sf='time']"));
        Assert.Equal(8, cut.FindAll("[data-sf='time'] i").Count);
        Assert.Single(cut.FindAll("canvas[data-sf='strings']"));
        Assert.Single(cut.FindAll("[data-sf='task']"));
        Assert.Single(cut.FindAll("[data-sf='foot']"));
        Assert.Single(cut.FindAll("[data-sf='inside']"));
        Assert.Single(cut.FindAll("svg[data-sf='stamp']"));
        Assert.Equal("group", cut.Find("[data-sf='island']").GetAttribute("role"));
        Assert.Equal("timer", cut.Find("[data-sf='time']").GetAttribute("role"));
        Assert.Contains("css/studyos-final.css", cut.Markup);
        Assert.NotNull(cut.Find("[data-sf='live']").GetAttribute("role"));
        Assert.Equal("polite", cut.Find("[data-sf='live']").GetAttribute("aria-live"));
    }

    [Fact]
    public void InitializesVisualModuleWithTheSinglePayloadAndView()
    {
        Setup(At(10, 20), () => StatusAt(At(10, 20)), out var module);
        var cut = Render();
        WaitForScene(cut, module, ClassroomSceneKinds.InClass);

        var create = Assert.Single(module.Invocations, i => i.Identifier == "createClassroomVisual");
        Assert.Equal(2, create.Arguments.Count);
        Assert.IsType<ElementReference>(create.Arguments[0]);
        Assert.NotNull(create.Arguments[1]);
        Assert.Contains(module.Invocations, i => i.Identifier == "classroomSetUi"
            && i.Arguments[0]?.ToString() == "7" && i.Arguments[1]?.ToString() == "today");
        var data = LastSetData(module);
        Assert.Equal("数学", Prop(Prop(Prop(data, "scene"), "lesson"), "subject").GetString());
        Assert.Equal("立体几何", Prop(Prop(data, "copy"), "topic").GetString());
    }

    [Fact]
    public void TaskFootAndIslandClicks_EmitLessonRecordAndViewRequests()
    {
        Setup(At(10, 51), () => StatusAt(At(10, 51)), out var module);
        ClassroomLessonRequest? lessonRequest = null;
        ClassroomLessonRequest? recordRequest = null;
        ClassroomView? requestedView = null;
        var onLesson = EventCallback.Factory.Create<ClassroomLessonRequest>(this,
            request => lessonRequest = request);
        var onRecord = EventCallback.Factory.Create<ClassroomLessonRequest>(this,
            request => recordRequest = request);
        var onView = EventCallback.Factory.Create<ClassroomView>(this,
            view => requestedView = view);
        var cut = Render(ClassroomView.Today, onLesson, onRecord, onView);
        WaitForScene(cut, module, ClassroomSceneKinds.Break);

        cut.Find("[data-sf='task']").Click();
        cut.WaitForAssertion(() => Assert.Equal("task", lessonRequest?.Context));
        Assert.Equal("s:2", lessonRequest?.Lesson.ClassId);
        Assert.Equal("英语", lessonRequest?.Lesson.Subject);

        cut.Find("[data-sf='foot']").Click();
        cut.WaitForAssertion(() => Assert.Equal("record", recordRequest?.Context));
        Assert.Equal("s:1", recordRequest?.Lesson.ClassId);
        Assert.Equal("数学", recordRequest?.Lesson.Subject);

        cut.Find("[data-sf='toggle']").Click();
        cut.WaitForAssertion(() => Assert.Equal(ClassroomView.Timetable, requestedView));
    }

    [Fact]
    public void ViewSwitch_SendsOneSharedUiStateToTheSameVisualController()
    {
        Setup(At(10, 20), () => StatusAt(At(10, 20)), out var module);
        var cut = Render();
        WaitForScene(cut, module, ClassroomSceneKinds.InClass);
        var createCount = module.Invocations.Count(i => i.Identifier == "createClassroomVisual");

        cut.Render(p => p.Add(x => x.View, ClassroomView.Timetable));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(module.Invocations, i => i.Identifier == "classroomSetUi"
                && i.Arguments[1]?.ToString() == "timetable"
                && i.Arguments[2]?.ToString() == "False");
        });
        Assert.Equal(createCount, module.Invocations.Count(i => i.Identifier == "createClassroomVisual"));
        Assert.Equal(1, createCount);
        Assert.Single(module.Invocations, i => i.Identifier == "classroomSetUi"
            && i.Arguments[1]?.ToString() == "timetable");
    }

    [Fact]
    public async Task BoundaryCallback_FetchesFreshD7StatusAndSendsBellCopy()
    {
        DateTimeOffset now = At(10, 49, 59);
        var time = Setup(now, () => StatusAt(now), out var module);
        var cut = Render();
        WaitForScene(cut, module, ClassroomSceneKinds.WrapUp);
        var boundary = _store!.Presentation!.NextBoundaryMs!.Value;

        now = At(10, 50, 0, 200);
        time.Now = now;
        await cut.InvokeAsync(() => cut.Instance.OnClassroomBoundaryReachedAsync(boundary));

        WaitForScene(cut, module, ClassroomSceneKinds.Break);
        var data = LastSetData(module);
        Assert.Equal("end", Prop(Prop(data, "bell"), "kind").GetString());
        Assert.Equal("下课", Prop(Prop(data, "copy"), "call").GetString());
        Assert.Equal("休息 5 分钟", Prop(Prop(data, "copy"), "note").GetString());
    }

    [Fact]
    public async Task TimetableAutoExpandsOnBellAndCollapsesWhenTheBellFinishes()
    {
        DateTimeOffset now = At(10, 54, 59);
        var time = Setup(now, () => StatusAt(now), out var module);
        var cut = Render(ClassroomView.Timetable);
        WaitForScene(cut, module, ClassroomSceneKinds.Break);
        var boundary = _store!.Presentation!.NextBoundaryMs!.Value;

        now = At(10, 55, 0, 200);
        time.Now = now;
        await cut.InvokeAsync(() => cut.Instance.OnClassroomBoundaryReachedAsync(boundary));
        WaitForScene(cut, module, ClassroomSceneKinds.InClass);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains(module.Invocations, i => i.Identifier == "classroomSetUi"
                && i.Arguments[1]?.ToString() == "timetable"
                && i.Arguments[2]?.ToString() == "True");
        });

        await cut.InvokeAsync(() => cut.Instance.OnClassroomBellFinishedAsync(boundary));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("False", module.Invocations.Last(i => i.Identifier == "classroomSetUi").Arguments[2]?.ToString());
        });
    }

    [Fact]
    public async Task VisibilityCallback_RefreshesSharedClockWithoutANewRing()
    {
        DateTimeOffset now = At(10, 49, 59);
        var time = Setup(now, () => StatusAt(now), out var module);
        var cut = Render();
        WaitForScene(cut, module, ClassroomSceneKinds.WrapUp);

        await cut.InvokeAsync(() => cut.Instance.OnClassroomVisibilityChangedAsync(false));
        now = At(10, 50, 10);
        time.Now = now;
        await cut.InvokeAsync(() => cut.Instance.OnClassroomVisibilityChangedAsync(true));

        WaitForScene(cut, module, ClassroomSceneKinds.Break);
        cut.WaitForAssertion(() =>
        {
            var data = LastSetData(module);
            Assert.True(Prop(data, "snap").GetBoolean());
            Assert.Equal(JsonValueKind.Null, Prop(data, "bell").ValueKind);
        });
    }

    [Fact]
    public async Task AfterSchoolTaskCard_IsTheMakeUpEntryNotTheLessonDetail()
    {
        Setup(At(11, 31), () => StatusAt(At(11, 31)), out var module);
        ClassroomLessonRequest? lessonRequest = null;
        ClassroomLessonRequest? recordRequest = null;
        var onLesson = EventCallback.Factory.Create<ClassroomLessonRequest>(this,
            request => lessonRequest = request);
        var onRecord = EventCallback.Factory.Create<ClassroomLessonRequest>(this,
            request => recordRequest = request);
        var cut = Render(ClassroomView.Today, onLesson, onRecord);
        WaitForScene(cut, module, ClassroomSceneKinds.AfterSchool);

        cut.Find("[data-sf='task']").Click();
        cut.WaitForAssertion(() => Assert.Equal("record", recordRequest?.Context));
        Assert.Equal("s:2", recordRequest?.Lesson.ClassId);
        Assert.Equal("英语", recordRequest?.Lesson.Subject);
        Assert.Null(lessonRequest);

        recordRequest = null;
        cut.Find("[data-sf='foot']").Click();
        cut.WaitForAssertion(() => Assert.Equal("record", recordRequest?.Context));
        Assert.Equal("s:2", recordRequest?.Lesson.ClassId);
        Assert.Null(lessonRequest);
    }

    [Fact]
    public void Sunset_MarkupUsesRealDomTextAndTheEntryReportsTheAuthoritativeDate()
    {
        Setup(At(11, 31), () => StatusAt(At(11, 31)), out var module);
        string? requested = null;
        var onTodayRecords = EventCallback.Factory.Create<string>(this, date => requested = date);
        var cut = Render(ClassroomView.Today, onTodayRecords: onTodayRecords);
        WaitForScene(cut, module, ClassroomSceneKinds.AfterSchool);

        // The Sunset page is real DOM copy (not an image) inside the persistent home layer.
        var home = cut.Find("[data-sf='home']");
        var title = home.QuerySelector(".sf-sunset__title");
        Assert.NotNull(title);
        Assert.Equal("放学", title!.TextContent.Trim());
        Assert.Equal("今天就到这里。", home.QuerySelector(".sf-sunset__sub")!.TextContent.Trim());
        var entry = home.QuerySelector("button[data-sf='sunsetRecords']");
        Assert.NotNull(entry);
        Assert.Equal("查看今日记录", entry!.TextContent.Trim());
        // The sunset canvas is the only canvas that is not the classroom one and sits in home.
        Assert.NotNull(home.QuerySelector("canvas[data-sf='sunsetCanvas']"));
        // Existing chrome/entries stay mounted for the shared shell (hidden by CSS only in
        // after-school): brand/date, reminder mode trigger hook, bottom-dock is outside this layer.
        Assert.NotNull(home.QuerySelector(".sf-brand [data-sf='date']"));

        entry!.Click();
        cut.WaitForAssertion(() => Assert.Equal("2026-12-18", requested));

        // The entry only asks the shell to navigate; it never opens a record sheet or a timer.
        Assert.Empty(cut.FindAll(".u3-sheet-wrap"));
        Assert.Equal("afterSchool", Prop(Prop(LastSetData(module), "scene"), "kind").GetString());
    }

    private static JsonElement ModeJson(string mode, string scope = "always", bool expired = false) =>
        JsonSerializer.SerializeToElement(new
        {
            mode,
            scope,
            expiresAtEpochMs = scope == "today" ? 1797604800000L : 0L,
            expiredOverride = expired,
        });

    [Fact]
    public void MergedNative_UnloadsTheOldIslandAndRendersTodayHeaderTriggerAndKicker()
    {
        Setup(At(10, 20), () => StatusAt(At(10, 20)), out var module, merged: true);
        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.getNativeReminderMode")
            .SetResult(ModeJson("library"));
        var cut = Render(ClassroomView.Today);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-sf='island']")));
        WaitForScene(cut, module, ClassroomSceneKinds.InClass);
        cut.WaitForAssertion(() =>
            Assert.Contains("图书馆", cut.Find(".sf-brand [data-sf='modeTrigger']").TextContent));

        // Exactly one shared clock/canvas/countdown and all Today entries stay present.
        Assert.Empty(cut.FindAll("[data-sf='toggle']"));
        Assert.Empty(cut.FindAll("[data-sf='inside']"));
        Assert.Single(cut.FindAll("[data-sf='time']"));
        Assert.Equal(8, cut.FindAll("[data-sf='time'] i").Count);
        Assert.Single(cut.FindAll("canvas[data-sf='strings']"));
        Assert.Single(cut.FindAll("[data-sf='task']"));
        Assert.Single(cut.FindAll("[data-sf='foot']"));
        Assert.Single(cut.FindAll(".sf-brand [data-sf='modeTrigger']"));
        Assert.Single(cut.FindAll(".sf-brand [data-sf='date']"));
        Assert.Single(module.Invocations, i => i.Identifier == "createClassroomVisual");
        var data = LastSetData(module);
        Assert.Equal("数学 · 上课中", Prop(Prop(data, "copy"), "kicker").GetString());

        var triggerButton = cut.Find("[data-sf='modeTrigger']");
        Assert.Equal("button", triggerButton.TagName.ToLowerInvariant());
        Assert.Equal("dialog", triggerButton.GetAttribute("aria-haspopup"));
        Assert.Equal("false", triggerButton.GetAttribute("aria-expanded"));
        Assert.Contains("提醒模式：图书馆", triggerButton.GetAttribute("aria-label"));
        Assert.Single(module.Invocations, i => i.Identifier == "isNativeFluidCloudMerged");
    }

    [Fact]
    public void MergedNative_ModeTriggerOpensCompactSelectorReadsNativeModeAndUpdatesLabelAfterSelection()
    {
        Setup(At(10, 20), () => StatusAt(At(10, 20)), out var module, merged: true);
        var modeHandler = _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.getNativeReminderMode")
            .SetResult(ModeJson("library", "today"));
        _ctx.JSInterop.Setup<string>("StudyOSReminderSync.setNativeReminderMode", "silent", "today")
            .SetResult("saved");
        var cut = Render(ClassroomView.Today);

        cut.WaitForAssertion(() =>
            Assert.Contains("图书馆", cut.Find("[data-sf='modeTrigger']").TextContent));

        cut.Find("[data-sf='modeTrigger']").Click();
        cut.WaitForAssertion(() =>
        {
            var sheet = cut.Find("[data-reminder-mode-sheet]");
            Assert.NotNull(sheet.QuerySelector("[data-mode-pill]"));
            Assert.Equal(3, sheet.QuerySelectorAll("[data-reminder-mode]").Length);
            Assert.Equal("true", cut.Find("[data-sf='modeTrigger']").GetAttribute("aria-expanded"));
        });
        Assert.Equal(3, cut.FindAll("[data-reminder-mode]").Count);
        Assert.Empty(cut.FindAll("[data-reminder-scope]"));
        Assert.Empty(cut.FindAll("[data-reminder-mode-sheet] a[href='/reminders']"));
        Assert.DoesNotContain("完整提醒设置", cut.Find("[data-reminder-mode-sheet]").TextContent);

        // Optimistic selection updates the header; the readback after saving is authoritative.
        modeHandler.SetResult(ModeJson("silent", "today"));
        cut.Find("[data-reminder-mode='silent']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("静默", cut.Find("[data-sf='modeTrigger']").TextContent);
            Assert.Equal("true", cut.Find("[data-reminder-mode='silent']").GetAttribute("aria-checked"));
        });
        Assert.Contains(_ctx.JSInterop.Invocations, i =>
            i.Identifier == "StudyOSReminderSync.setNativeReminderMode"
            && i.Arguments.Count == 2
            && (string?)i.Arguments[0] == "silent"
            && (string?)i.Arguments[1] == "today");
        Assert.True(_ctx.JSInterop.Invocations.Count(i =>
            i.Identifier == "StudyOSReminderSync.getNativeReminderMode") >= 3);

        cut.Find("[data-reminder-mode-sheet]").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-reminder-mode-sheet]")));
        Assert.Equal("false", cut.Find("[data-sf='modeTrigger']").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task MergedNative_ReloadsModeOnPageVisibleAndBoundaryAndFallsBackToHome()
    {
        DateTimeOffset now = At(10, 49, 59);
        var time = Setup(now, () => StatusAt(now), out var module, merged: true);
        var modeHandler = _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.getNativeReminderMode")
            .SetResult((JsonElement?)null);
        var cut = Render(ClassroomView.Today);
        WaitForScene(cut, module, ClassroomSceneKinds.WrapUp);
        cut.WaitForAssertion(() =>
        {
            var trigger = cut.Find("[data-sf='modeTrigger']");
            Assert.Contains("居家", trigger.TextContent);
            Assert.Contains("居家", trigger.GetAttribute("aria-label"));
        });

        modeHandler.SetResult(ModeJson("silent", "today"));
        await cut.InvokeAsync(() => cut.Instance.OnClassroomVisibilityChangedAsync(true));
        cut.WaitForAssertion(() =>
            Assert.Contains("静默", cut.Find("[data-sf='modeTrigger']").TextContent));

        var boundary = _store!.Presentation!.NextBoundaryMs!.Value;
        now = At(10, 50, 0, 200);
        time.Now = now;
        modeHandler.SetResult(ModeJson("home", "today", expired: true));
        await cut.InvokeAsync(() => cut.Instance.OnClassroomBoundaryReachedAsync(boundary));
        WaitForScene(cut, module, ClassroomSceneKinds.Break);
        cut.WaitForAssertion(() =>
            Assert.Contains("居家", cut.Find("[data-sf='modeTrigger']").TextContent));
        Assert.True(_ctx.JSInterop.Invocations.Count(i =>
            i.Identifier == "StudyOSReminderSync.getNativeReminderMode") >= 3);
    }

    [Fact]
    public async Task MergedNative_TimetableNeverAutoExpandsOrTogglesIslandOpenPadding()
    {
        DateTimeOffset now = At(10, 54, 59);
        var time = Setup(now, () => StatusAt(now), out var module, merged: true);
        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.getNativeReminderMode")
            .SetResult(ModeJson("home"));
        var cut = Render(ClassroomView.Timetable);
        WaitForScene(cut, module, ClassroomSceneKinds.Break);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-sf='island']")));
        var before = module.Invocations.Count(i => i.Identifier == "classroomSetUi");

        var boundary = _store!.Presentation!.NextBoundaryMs!.Value;
        now = At(10, 55, 0, 200);
        time.Now = now;
        await cut.InvokeAsync(() => cut.Instance.OnClassroomBoundaryReachedAsync(boundary));
        WaitForScene(cut, module, ClassroomSceneKinds.InClass);

        var uiCalls = module.Invocations.Where(i => i.Identifier == "classroomSetUi").ToArray();
        Assert.True(uiCalls.Length >= before);
        Assert.DoesNotContain(uiCalls, i => i.Arguments[2]?.ToString() == "True");
        Assert.Equal("False", uiCalls[^1].Arguments[2]?.ToString());

        await cut.InvokeAsync(() => cut.Instance.OnClassroomBellFinishedAsync(boundary));
        Assert.DoesNotContain(module.Invocations.Where(i => i.Identifier == "classroomSetUi"),
            i => i.Arguments[2]?.ToString() == "True");
    }

    [Fact]
    public void LegacyBrowser_StillRendersTheIslandAndNoMergedTrigger()
    {
        Setup(At(10, 20), () => StatusAt(At(10, 20)), out _);
        var cut = Render(ClassroomView.Today);

        Assert.Single(cut.FindAll("[data-sf='island']"));
        Assert.Single(cut.FindAll("[data-sf='toggle']"));
        Assert.Empty(cut.FindAll(".sf-mode-trigger"));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _ctx.DisposeAsync();
        if (_store is not null) await _store.DisposeAsync();
    }
}
