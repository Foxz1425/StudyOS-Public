// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using System.Text.Json;
using StudyLife.Client.Components.Reminders;

namespace StudyLife.Client.Components.Classroom;

public partial class ClassroomExperience : IAsyncDisposable
{
    [Parameter] public ClassroomView View { get; set; } = ClassroomView.Today;
    [Parameter] public EventCallback<ClassroomView> ViewRequested { get; set; }
    [Parameter] public EventCallback<ClassroomLessonRequest> OnLessonRequested { get; set; }
    [Parameter] public EventCallback<ClassroomLessonRequest> OnRecordRequested { get; set; }
    /// <summary>Sunset entry: opens the records of the authoritative classroom date (yyyy-MM-dd).
    /// It is plain navigation; it never pre-fills, signs or writes a record.</summary>
    [Parameter] public EventCallback<string> OnTodayRecordsRequested { get; set; }

    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ClassroomClockStore Store { get; set; } = default!;
    [Inject] private TimeProvider Time { get; set; } = default!;

    private ElementReference _root;
    private DotNetObjectReference<ClassroomExperience>? _selfRef;
    private IJSObjectReference? _module;
    private long _visualId;
    private bool _initialized;
    private bool _disposed;
    private bool _hasRendered;
    private bool _expanded;
    private bool _autoExpanded;
    private bool _fluidCloudMerged;
    private bool _chromeDirty;
    private string _currentMode = "home";
    private ClassroomView _knownView;
    private string? _lastBellKey;
    private readonly SemaphoreSlim _interopGate = new(1, 1);
    private bool _modeSheetOpen;
    private bool _modeSheetLoading;
    private bool _modeSheetDirty;
    private bool _modeUnavailable;
    private bool _modeApplyRunning;
    private string? _modeRejectedMode;
    private long _modeRejectGuardUntil;
    private ReminderModeUi? _modeState;
    private ReminderModeUi? _modeConfirmed;
    private string? _modeMessage;
    private bool _modeMessageError;

    private string ViewKey => View switch
    {
        ClassroomView.Today => "today",
        ClassroomView.Timetable => "timetable",
        _ => "hidden",
    };

    private string ModeTriggerLabel => $"提醒模式：{ReminderModeUi.Label(_currentMode)}，打开切换";

    protected override void OnInitialized()
    {
        _knownView = View;
        Store.Changed += HandleStoreChanged;
        Store.EnsureStarted();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_knownView == View) return;
        _knownView = View;
        if (View != ClassroomView.Today && _modeSheetOpen)
        {
            _modeSheetOpen = false;
            _modeMessage = null;
            _modeSheetDirty = true;
        }
        if (_fluidCloudMerged || View != ClassroomView.Timetable)
        {
            _expanded = false;
            _autoExpanded = false;
        }
        else if (!_expanded && IsBellLive(Store.Presentation))
        {
            _expanded = true;
            _autoExpanded = true;
        }
        if (_fluidCloudMerged && View == ClassroomView.Today)
        {
            await RefreshCurrentModeAsync(requestRender: false);
        }
        if (_initialized) await ApplyUiSafeAsync();
    }

    protected override bool ShouldRender() => !_hasRendered || _modeSheetDirty || _chromeDirty;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        _modeSheetDirty = false;
        _chromeDirty = false;
        if (!firstRender) return;
        _hasRendered = true;
        if (_initialized || _disposed) return;
        try
        {
            _selfRef = DotNetObjectReference.Create(this);
            _module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/classroom/classroom-visual.js");
            if (_module is null) return;
            _fluidCloudMerged = await ReadFluidCloudMergedAsync(_module);
            if (_fluidCloudMerged)
            {
                // Unload the old island and draw the mode trigger before the visual controller
                // starts. CSS already hides .sf-island on the very first frame, so there is
                // never a double-island flash even before this render lands.
                // A cold start straight onto Timetable may have auto-expanded an in-memory bell
                // presentation before the async capability probe ran; merged mode never owns
                // that expansion, so clear it before sending UI state to the controller.
                _expanded = false;
                _autoExpanded = false;
                _chromeDirty = true;
                await InvokeAsync(StateHasChanged);
            }
            _visualId = await _module.InvokeAsync<long>("createClassroomVisual", _root, _selfRef);
            _initialized = true;
            await ApplyUiSafeAsync();
            var initial = Store.Presentation
                ?? ClassroomPresentationBuilder.Loading(0, Time.GetUtcNow());
            await _interopGate.WaitAsync();
            try
            {
                if (!_disposed)
                    await _module.InvokeVoidAsync("classroomSetData", _visualId, initial);
            }
            finally
            {
                _interopGate.Release();
            }
            if (_fluidCloudMerged && !_disposed)
            {
                await RefreshCurrentModeAsync(requestRender: true);
            }
        }
        catch (JSDisconnectedException) { }
        catch (TaskCanceledException) { }
        catch (JSException) { /* stale cached client without the module: the rest of the app stays usable */ }
    }

    private void HandleStoreChanged()
    {
        _ = InvokeAsync(async () =>
        {
            if (_disposed || !_initialized) return;
            var presentation = Store.Presentation;
            if (presentation is not null) await ApplyPresentationAsync(presentation);
        });
    }

    /// <summary>
    /// Trusted native capability only: the injected document-start global, never a UA guess or
    /// the CSS class. If a stale cached module lacks the probe, stay on the legacy layout.
    /// </summary>
    private static async Task<bool> ReadFluidCloudMergedAsync(IJSObjectReference module)
    {
        try
        {
            return await module.InvokeAsync<bool>("isNativeFluidCloudMerged");
        }
        catch (JSException) { return false; }
        catch (JSDisconnectedException) { return false; }
        catch (TaskCanceledException) { return false; }
    }

    private void SetCurrentMode(string? mode, bool requestRender)
    {
        var next = mode is "library" or "silent" ? mode : "home";
        if (_currentMode == next) return;
        _currentMode = next;
        _chromeDirty = true;
        if (requestRender && !_disposed) StateHasChanged();
    }

    /// <summary>
    /// Reads the effective native reminder mode for the header label. Any absent, invalid or
    /// failed read falls back to 居家; the native bridge stays the single source of truth.
    /// </summary>
    private async Task RefreshCurrentModeAsync(bool requestRender)
    {
        if (!_fluidCloudMerged || _disposed) return;
        string? mode = null;
        try
        {
            var state = await JS.InvokeAsync<JsonElement?>("StudyOSReminderSync.getNativeReminderMode");
            if (state is JsonElement element)
                mode = ReminderModeUi.FromElement(element)?.Mode;
        }
        catch (JSException) { mode = null; }
        catch (JSDisconnectedException) { mode = null; }
        catch (TaskCanceledException) { return; }
        catch (OperationCanceledException) { return; }
        if (_disposed) return;
        SetCurrentMode(mode, requestRender);
    }

    private async Task ApplyPresentationAsync(ClassroomPresentation presentation)
    {
        if (_module is null || _disposed) return;
        await _interopGate.WaitAsync();
        try
        {
            if (_disposed || _module is null) return;
            var bell = presentation.Bell;
            var key = bell is null
                ? null
                : $"{bell.Kind}:{bell.BoundaryMs}:{bell.StartedAtMs}";
            var newBell = bell is not null && key != _lastBellKey;
            _lastBellKey = key;
            if (newBell && !_fluidCloudMerged && View == ClassroomView.Timetable && !_expanded)
            {
                _expanded = true;
                _autoExpanded = true;
                await _module.InvokeVoidAsync("classroomSetUi", _visualId, ViewKey, true);
            }
            await _module.InvokeVoidAsync("classroomSetData", _visualId, presentation);
        }
        catch (JSDisconnectedException) { }
        catch (TaskCanceledException) { }
        catch (JSException) { }
        finally
        {
            _interopGate.Release();
        }
    }

    private async Task ApplyUiSafeAsync()
    {
        if (_module is null || !_initialized || _disposed) return;
        await _interopGate.WaitAsync();
        try
        {
            if (_disposed || _module is null) return;
            await _module.InvokeVoidAsync("classroomSetUi", _visualId, ViewKey, _expanded);
        }
        catch (JSDisconnectedException) { }
        catch (TaskCanceledException) { }
        catch (JSException) { }
        finally
        {
            _interopGate.Release();
        }
    }

    private bool IsBellLive(ClassroomPresentation? presentation)
    {
        if (presentation?.Bell is not { } bell) return false;
        var start = DateTimeOffset.FromUnixTimeMilliseconds(bell.StartedAtMs);
        var now = Time.GetUtcNow();
        return now >= start && now < start.AddMilliseconds(bell.DurationMs);
    }

    private async Task HandleIslandClickAsync()
    {
        if (_fluidCloudMerged) return;
        if (View == ClassroomView.Today)
        {
            await ViewRequested.InvokeAsync(ClassroomView.Timetable);
            return;
        }
        if (View != ClassroomView.Timetable) return;
        _expanded = !_expanded;
        _autoExpanded = false;
        await ApplyUiSafeAsync();
    }

    private async Task HandleStepsClickAsync()
    {
        if (Store.Presentation?.Targets.StepsLesson is { } lesson)
            await OnLessonRequested.InvokeAsync(new ClassroomLessonRequest(lesson, "steps"));
    }

    private async Task HandleTaskClickAsync()
    {
        if (Store.Presentation is not { Targets.TaskLesson: { } lesson } presentation) return;
        // After school the card says "补记上节 ..." (pen icon), so it is a make-up entry rather
        // than a lesson-detail entry. Keep the label and the callback in agreement.
        if (presentation.Scene.Kind == ClassroomSceneKinds.AfterSchool)
            await OnRecordRequested.InvokeAsync(new ClassroomLessonRequest(lesson, "record"));
        else
            await OnLessonRequested.InvokeAsync(new ClassroomLessonRequest(lesson, "task"));
    }

    private async Task HandleFootClickAsync()
    {
        if (Store.Presentation?.Targets is not { FootEnabled: true, FootLesson: { } lesson } targets) return;
        if (targets.FootAction == "record")
            await OnRecordRequested.InvokeAsync(new ClassroomLessonRequest(lesson, "record"));
        else if (targets.FootAction == "next")
            await OnLessonRequested.InvokeAsync(new ClassroomLessonRequest(lesson, "next"));
    }

    /// <summary>
    /// "查看今日记录" on the Sunset page. The date is the date of the authoritative classroom
    /// status that produced the after-school scene (Asia/Shanghai), not the illustration or the
    /// device's locale clock. Navigation only - no record, draft or timer is touched.
    /// </summary>
    private async Task HandleSunsetRecordsAsync()
    {
        var date = Store.Status?.Date ?? ClassroomDisplayTime.ShanghaiDate(Time.GetUtcNow());
        await OnTodayRecordsRequested.InvokeAsync(date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Long press on the Today island is detected by the existing classroom JS without changing
    /// click/expand. This only opens a sibling sheet and asks the native bridge for the effective
    /// mode; no plan, alarm or ledger call is made here.
    /// </summary>
    [JSInvokable]
    public async Task OnIslandLongPressAsync()
    {
        if (_disposed || _fluidCloudMerged || View != ClassroomView.Today) return;
        await OpenModeSheetCoreAsync();
    }

    private async Task OpenModeSheetAsync()
    {
        if (_disposed || View != ClassroomView.Today) return;
        await OpenModeSheetCoreAsync();
    }

    private async Task OpenModeSheetCoreAsync()
    {
        _modeSheetOpen = true;
        _modeSheetLoading = true;
        _modeUnavailable = false;
        _modeMessage = null;
        _modeMessageError = false;
        // Open immediately from the last known mode; the native read enriches/validates it
        // asynchronously. Falling back to the header's current mode avoids an empty 3-option
        // placeholder before the bridge answers.
        _modeState ??= new ReminderModeUi(_currentMode, "always", 0, false);
        RequestModeSheetRender();

        JsonElement? state = null;
        try
        {
            state = await JS.InvokeAsync<JsonElement?>("StudyOSReminderSync.getNativeReminderMode");
        }
        catch (JSException) { }
        catch (TaskCanceledException) { return; }
        if (_disposed || !_modeSheetOpen) return;
        var ui = state is JsonElement element ? ReminderModeUi.FromElement(element) : null;
        _modeSheetLoading = false;
        if (ui is null)
        {
            _modeUnavailable = true;
            _modeMessage = null;
            _modeMessageError = false;
        }
        else
        {
            _modeState = ui;
            _modeConfirmed = ui;
            SetCurrentMode(ui.Mode, requestRender: false);
            _modeMessage = null;
            _modeMessageError = false;
        }
        RequestModeSheetRender();
    }

    private void CloseModeSheet()
    {
        if (!_modeSheetOpen) return;
        _modeSheetOpen = false;
        _modeSheetLoading = false;
        _modeMessage = null;
        _modeMessageError = false;
        _modeSheetDirty = true;
        RequestModeSheetRender();
    }

    private async Task HandleModeSelectedAsync(string mode)
    {
        if (_disposed || _modeState is null) return;
        if (mode is not ("home" or "library" or "silent")) return;
        // A single pointer tap can be delivered by both the captured JS gesture path and the
        // Blazor handler. The normal path dedupes because the optimistic state already equals
        // the mode. After a fast native rejection it has rolled back, so a late duplicate of
        // the same rejected gesture must not immediately retry and overwrite the visible error.
        if (mode == _modeRejectedMode && Environment.TickCount64 < _modeRejectGuardUntil) return;
        // A normal pointer tap can reach both Blazor's captured @onclick and the JS gesture
        // path (drag/keyboard). Once the optimistic selection equals the requested mode there
        // is nothing new to save; ignoring the repeat also prevents a double native write.
        if (_modeState.Mode == mode) return;
        var previous = _modeState;
        // Optimistic selection keeps the header/lens in step while the native ack is in flight.
        // The current scope is preserved: the compact selector only chooses among three modes.
        _modeState = new ReminderModeUi(mode, previous.Scope, previous.ExpiresAtEpochMs, false);
        _modeMessage = null;
        _modeMessageError = false;
        SetCurrentMode(mode, requestRender: false);
        _modeSheetDirty = true;
        _chromeDirty = true;
        StateHasChanged();
        await RunModeApplyLoopAsync();
    }

    /// <summary>
    /// Serializes native writes for rapid consecutive taps while always converging on the latest
    /// selected mode. Intermediate choices never trigger a stale readback/ack; a failure restores
    /// the last native-confirmed mode and re-opens the compact selector with the inline message.
    /// </summary>
    private async Task RunModeApplyLoopAsync()
    {
        if (_modeApplyRunning) return;
        _modeApplyRunning = true;
        try
        {
            while (!_disposed)
            {
                var wanted = _modeState;
                if (wanted is null) return;
                if (_modeConfirmed is not null
                    && _modeConfirmed.Mode == wanted.Mode
                    && _modeConfirmed.Scope == wanted.Scope) return;
                var targetMode = wanted.Mode;
                var targetScope = wanted.Scope;
                string? result = null;
                try
                {
                    result = await JS.InvokeAsync<string?>(
                        "StudyOSReminderSync.setNativeReminderMode", targetMode, targetScope);
                }
                catch (JSException) { }
                catch (TaskCanceledException) { return; }
                if (_disposed) return;
                if (result != "saved")
                {
                    var fallback = _modeConfirmed
                        ?? new ReminderModeUi("home", "always", 0, false);
                    _modeState = fallback;
                    _currentMode = fallback.Mode;
                    _modeMessage = ModeSaveFailureMessage(result);
                    _modeMessageError = true;
                    _modeRejectedMode = targetMode;
                    _modeRejectGuardUntil = Environment.TickCount64 + 200;
                    _chromeDirty = true;
                    _modeSheetDirty = true;
                    // Selection auto-closes after 410 ms; if the native rejection arrives after
                    // that, bring the compact selector back with the rolled-back mode visible.
                    _modeSheetOpen = true;
                    _modeSheetLoading = false;
                    StateHasChanged();
                    return;
                }
                if (_modeState is null) return;
                if (_modeState.Mode != targetMode || _modeState.Scope != targetScope)
                {
                    continue;
                }
                JsonElement? fresh = null;
                try
                {
                    fresh = await JS.InvokeAsync<JsonElement?>(
                        "StudyOSReminderSync.getNativeReminderMode");
                }
                catch (JSException) { }
                catch (TaskCanceledException) { return; }
                if (_disposed) return;
                var freshState = fresh is JsonElement element ? ReminderModeUi.FromElement(element) : null;
                if (freshState is null)
                {
                    // The native write was acknowledged but the optional readback was unavailable.
                    // Treat the acknowledged choice as effective and stop instead of retrying.
                    _modeConfirmed = wanted;
                    _modeState = wanted;
                    SetCurrentMode(wanted.Mode, requestRender: false);
                    break;
                }
                _modeConfirmed = freshState;
                if (_modeState.Mode == targetMode && _modeState.Scope == targetScope)
                {
                    _modeState = freshState;
                    SetCurrentMode(freshState.Mode, requestRender: false);
                    _chromeDirty = true;
                    _modeMessage = null;
                    _modeMessageError = false;
                }
                var current = _modeState;
                if (_modeConfirmed.Mode == current.Mode && _modeConfirmed.Scope == current.Scope)
                    break;
            }
        }
        finally
        {
            _modeApplyRunning = false;
            if (!_disposed)
            {
                _chromeDirty = true;
                _modeSheetDirty = true;
                StateHasChanged();
            }
        }
    }

    private string ModeSaveFailureMessage(string? result) => result switch
    {
        "invalid_mode" or "invalid_scope" => "模式或生效时间无效，本次没有更改。",
        "unavailable" => "当前环境没有可用的原生提醒组件，无法切换模式。",
        "timeout" => _fluidCloudMerged
            ? "未收到原生提醒组件的响应，请关闭后重试核对。"
            : "未收到原生提醒组件的响应，请关闭后重新长按核对。",
        _ => "未能保存模式选择，请稍后再试。",
    };

    private void RequestModeSheetRender()
    {
        if (_disposed) return;
        _modeSheetDirty = true;
        StateHasChanged();
    }

    [JSInvokable]
    public async Task OnClassroomBoundaryReachedAsync(long boundaryMs)
    {
        if (_disposed) return;
        await Store.NotifyBoundaryReachedAsync(boundaryMs);
        if (_fluidCloudMerged) await RefreshCurrentModeAsync(requestRender: true);
    }

    [JSInvokable]
    public async Task OnClassroomVisibilityChangedAsync(bool visible)
    {
        if (_disposed) return;
        await Store.NotifyPageVisibleAsync(visible);
        if (visible && _fluidCloudMerged) await RefreshCurrentModeAsync(requestRender: true);
    }

    [JSInvokable]
    public async Task OnClassroomBellFinishedAsync(long boundaryMs)
    {
        if (_disposed) return;
        if (!_fluidCloudMerged && View == ClassroomView.Timetable && _autoExpanded)
        {
            _autoExpanded = false;
            _expanded = false;
            await ApplyUiSafeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Store.Changed -= HandleStoreChanged;
        try
        {
            if (_module is not null && _visualId != 0)
                await _module.InvokeVoidAsync("classroomDispose", _visualId);
        }
        catch (JSDisconnectedException) { }
        catch (TaskCanceledException) { }
        catch (JSException) { }
        try
        {
            if (_module is not null) await _module.DisposeAsync();
        }
        catch (JSDisconnectedException) { }
        catch (TaskCanceledException) { }
        _selfRef?.Dispose();
        _interopGate.Dispose();
    }
}
