// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components;
using StudyLife.Client.Components.Setup;
using StudyLife.Client.Services;
using StudyLife.Shared;
using Toolbelt.Blazor.Extensions.DependencyInjection;

namespace StudyLife.Client.Tests;

/// <summary>
/// How the Setup dialogs can be dismissed. They all build on ModalDialog; what each one asks of it is
/// the part worth pinning: a confirmation closes on Escape, on the close button and on a click on the
/// backdrop and does none of the guarded work on the way out, and a dialog that is busy with its
/// confirmed action cannot be dismissed at all.
/// </summary>
public class SetupDialogDismissTests : ConsentBunitTest
{
    private sealed class HangingNativeAuth : INativeAppAuth
    {
        public TaskCompletionSource Release { get; } = new();
        public int ChangeCalls { get; private set; }
        public bool IsAvailable => true;
        public string? ServerHost => "studylife.example.com";
        public Task<string?> AuthenticateAsync(string startPage) => Task.FromResult<string?>(null);

        public Task ChangeServerAsync()
        {
            ChangeCalls++;
            return Release.Task;
        }
    }

    public SetupDialogDismissTests()
    {
        Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddI18nText();
    }

    private void SettleCloseLabel<T>(IRenderedComponent<T> cut) where T : IComponent =>
        cut.WaitForAssertion(
            () => Assert.False(string.IsNullOrEmpty(cut.Find("dialog .modal-close").GetAttribute("aria-label"))),
            ChainTimeout);

    // ── the confirmation of a destructive action (SetupCalendarSubscriptionCard stands in for the
    //    cards that share it: Developer, Webhooks, Home Assistant, Progress share, Restore, AI) ────

    private (IRenderedComponent<SetupCalendarSubscriptionCard> Cut, ScriptedServer Server) OpenCalendarConfirmation()
    {
        var server = new ScriptedServer();
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<IServerLinks>(new HttpServerLinks(new HttpClient { BaseAddress = new Uri("https://studylife.test/") }));
        server.OnJson("GET api/system/calendar-token", new CalendarTokenResponseDto { Exists = true });
        var cut = Render<SetupCalendarSubscriptionCard>();
        cut.WaitForElement("button.btn-danger").Click();
        cut.WaitForElement("dialog");
        SettleCloseLabel(cut);
        return (cut, server);
    }

    [Fact]
    public async Task AConfirmation_ClosesOnEscape_WithoutDoingTheWork()
    {
        var (cut, server) = OpenCalendarConfirmation();

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);

        Assert.Empty(cut.FindAll("dialog"));
        Assert.Equal(0, server.Count("POST api/system/regenerate-calendar-token"));
    }

    [Fact]
    public void AConfirmation_ClosesOnTheCloseButton_WithoutDoingTheWork()
    {
        var (cut, server) = OpenCalendarConfirmation();

        cut.Find("dialog .modal-close").Click();

        Assert.Empty(cut.FindAll("dialog"));
        Assert.Equal(0, server.Count("POST api/system/regenerate-calendar-token"));
    }

    [Fact]
    public void AConfirmation_ClosesOnABackdropClick_ButNotOnAClickInsideThePanel()
    {
        var (cut, server) = OpenCalendarConfirmation();

        // Inside the panel the click stops before the backdrop handler (the panel has no handler of its own).
        Assert.Throws<MissingEventHandlerException>(() => cut.Find("dialog .modal-body").Click());
        Assert.Single(cut.FindAll("dialog"));

        cut.Find("dialog").Click(); // the backdrop is the <dialog> element itself
        Assert.Empty(cut.FindAll("dialog"));
        Assert.Equal(0, server.Count("POST api/system/regenerate-calendar-token"));
    }

    // ── a dialog that is busy cannot be dismissed (NativeServerSwitch while it hands over) ──────

    private (IRenderedComponent<NativeServerSwitch> Cut, HangingNativeAuth Auth) OpenServerSwitch()
    {
        var auth = new HangingNativeAuth();
        Services.AddSingleton<INativeAppAuth>(auth);
        var cut = Render<NativeServerSwitch>();
        cut.WaitForElement("button").Click();
        cut.WaitForElement("dialog");
        SettleCloseLabel(cut);
        return (cut, auth);
    }

    [Fact]
    public async Task TheServerSwitch_ClosesOnEscapeAndBackdrop_WhileItIsIdle()
    {
        var (cut, auth) = OpenServerSwitch();

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);
        Assert.Empty(cut.FindAll("dialog"));

        cut.Find("button").Click();
        cut.WaitForElement("dialog").Click(); // the backdrop
        Assert.Empty(cut.FindAll("dialog"));
        Assert.Equal(0, auth.ChangeCalls);
    }

    [Fact]
    public async Task TheServerSwitch_CannotBeDismissedWhileTheHandOverRuns()
    {
        var (cut, auth) = OpenServerSwitch();
        cut.Find("dialog .btn-danger").Click(); // confirm: the hand-over starts and hangs
        cut.WaitForAssertion(() => Assert.Equal(1, auth.ChangeCalls));

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);
        cut.Find("dialog .modal-close").Click();
        cut.Find("dialog").Click();

        Assert.Single(cut.FindAll("dialog"));
        Assert.Equal(1, auth.ChangeCalls);
        auth.Release.SetResult();
    }

    // ── the completion dialog: every way out is "skip" ─────────────────────────────────────────

    private (IRenderedComponent<SetupCompletionModal> Cut, Func<int> Skips) OpenCompletion()
    {
        var skips = 0;
        var cut = Render<SetupCompletionModal>(p => p
            .Add(c => c.CourseName, "Algorithms")
            .Add(c => c.TitleFormat, "{0} completed")
            .Add(c => c.OnSkip, () => skips++));
        SettleCloseLabel(cut);
        return (cut, () => skips);
    }

    [Fact]
    public async Task TheCompletionDialog_EscapeCloseButtonAndBackdrop_AllSkip()
    {
        var (cut, skips) = OpenCompletion();

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);
        cut.Find("dialog .modal-close").Click();
        cut.Find("dialog").Click();

        Assert.Equal(3, skips());
    }

    [Fact]
    public void TheCompletionDialog_AClickInsideThePanelDoesNotSkip()
    {
        var (cut, skips) = OpenCompletion();

        Assert.Throws<MissingEventHandlerException>(() => cut.Find("dialog .modal-body").Click());

        Assert.Equal(0, skips());
    }
}
