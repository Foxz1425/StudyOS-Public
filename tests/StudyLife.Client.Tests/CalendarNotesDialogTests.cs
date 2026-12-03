// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Models;
using StudyLife.Client.Pages;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>
/// The four dialogs of the Calendar (session, ICS import, templates) and Notes (PDF export) pages are
/// built on ModalDialog. What is worth pinning per dialog: Escape, the close button and a click on
/// the backdrop close it (as the hand-built overlays did, including the session dialog with unsaved
/// input: nothing is saved on the way out), a click inside the panel does not, and each one names
/// the stable element focus returns to when the element that opened it is gone. Every test waits
/// for the rendered dialog and its asynchronously loaded close label before it sends an event.
/// </summary>
public class CalendarDialogDismissTests : ConsentBunitTest
{
    private const string OpenCall = "studylifeModal.open";

    private ScriptedServer _server = null!;

    private IRenderedComponent<Calendar> Arrange()
    {
        _server = new ScriptedServer()
            .OnJson("GET api/settings", new UserSettings())
            .OnJson("GET api/courses", new[] { new CourseDto { Id = 1, Name = "Math", Icon = "M" } })
            .OnJson("GET api/sessions", Array.Empty<StudySession>());
        AiConsentFixtures.Register(Ctx, _server);
        Services.AddSingleton<INativeIcsIntake>(new NoNativeIcsIntake());
        Ctx.JSInterop.Setup<bool>("isNarrowViewport").SetResult(false);
        var cut = Render<Calendar>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".day-body")), ChainTimeout);
        return cut;
    }

    // The three ways to open a dialog, in the order of the buttons they stand for.
    public static TheoryData<string> Dialogs => new() { "session", "import", "templates" };

    private static IElement OpenButton(IRenderedComponent<Calendar> cut, string which) => which switch
    {
        "session" => cut.Find("button.cal-new-session"),
        "import" => cut.FindAll(".cal-import-row button")[0],
        _ => cut.FindAll(".cal-import-row button")[1],
    };

    private static IRenderedComponent<Calendar> Open(IRenderedComponent<Calendar> cut, string which)
    {
        OpenButton(cut, which).Click();
        cut.WaitForElement("dialog", ChainTimeout);
        cut.WaitForAssertion(
            () => Assert.False(string.IsNullOrEmpty(cut.Find("dialog .modal-close").GetAttribute("aria-label"))),
            ChainTimeout);
        return cut;
    }

    [Theory]
    [MemberData(nameof(Dialogs))]
    public async Task Escape_ClosesTheDialog(string which)
    {
        var cut = Open(Arrange(), which);

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);

        Assert.Empty(cut.FindAll("dialog"));
    }

    [Theory]
    [MemberData(nameof(Dialogs))]
    public void TheCloseButton_ClosesTheDialog(string which)
    {
        var cut = Open(Arrange(), which);

        cut.Find("dialog .modal-close").Click();

        Assert.Empty(cut.FindAll("dialog"));
    }

    [Theory]
    [MemberData(nameof(Dialogs))]
    public void ABackdropClick_ClosesTheDialog_ButAClickInsideThePanelDoesNot(string which)
    {
        var cut = Open(Arrange(), which);

        // Inside the panel the click stops before the backdrop handler (the panel has no handler of its own).
        Assert.Throws<MissingEventHandlerException>(() => cut.Find("dialog .modal-header h3").Click());
        Assert.Single(cut.FindAll("dialog"));

        cut.Find("dialog").Click(); // the backdrop is the <dialog> element itself
        Assert.Empty(cut.FindAll("dialog"));
    }

    [Theory]
    [MemberData(nameof(Dialogs))]
    public void TheDialog_NamesItself_AndNamesTheGridAsWhereFocusReturnsWithoutItsOpener(string which)
    {
        var cut = Open(Arrange(), which);

        var dialog = cut.Find("dialog");
        var title = cut.Find($"[id=\"{dialog.GetAttribute("aria-labelledby")}\"]");
        Assert.False(string.IsNullOrWhiteSpace(title.TextContent));
        Assert.False(dialog.HasAttribute("role")); // native <dialog>, no hand-made role

        // A save re-renders the grid and removes the block or slot that opened the session dialog; the
        // stable scroll container of the grid takes focus then (the interop knows nothing of the calendar).
        var open = Ctx.JSInterop.Invocations.Last(i => i.Identifier == OpenCall);
        Assert.Equal(dialog.Id, open.Arguments[0]);
        Assert.Equal("cal-outer", open.Arguments[2]);
        Assert.NotEmpty(cut.FindAll("#cal-outer"));
    }

    [Fact]
    public async Task TheSessionDialog_ClosesOnEveryDismissWay_WithoutSavingTheInput()
    {
        var cut = Open(Arrange(), "session");
        cut.Find("dialog input[type=text]").Change("Backprop");

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);
        Assert.Empty(cut.FindAll("dialog"));

        Open(cut, "session").Find("dialog").Click();
        Assert.Empty(cut.FindAll("dialog"));

        Assert.Equal(0, _server.Count("POST api/sessions"));
    }

    [Fact]
    public void TheSessionFooter_CancelButton_ClosesTheDialog()
    {
        var cut = Open(Arrange(), "session");

        cut.Find("dialog .modal-footer .btn-secondary").Click();

        Assert.Empty(cut.FindAll("dialog"));
    }

    [Fact]
    public void TheImportDialog_KeepsItsStepsWhileOpen_AndItsFooterCancelCloses()
    {
        var cut = Open(Arrange(), "import");
        Assert.Contains("modal-wide", cut.Find("dialog .modal").ClassList);

        cut.Find("dialog .modal-footer .btn-secondary").Click();

        Assert.Empty(cut.FindAll("dialog"));
    }

    [Fact]
    public void TheTemplatesDialog_ClosesOnItsFooterButton()
    {
        var cut = Open(Arrange(), "templates");

        cut.Find("dialog .modal-footer .btn-primary").Click();

        Assert.Empty(cut.FindAll("dialog"));
    }
}

/// <summary>The PDF export dialog of the Notes page: same dismiss rules, and a click on the
/// "preview" button closes it into the print view (its opener leaves the page with it).</summary>
public class NotesExportDialogTests : ConsentBunitTest
{
    private IRenderedComponent<Notes> Arrange()
    {
        var server = new ScriptedServer()
            .OnJson("GET api/settings", new UserSettings())
            .OnJson("GET api/courses", Array.Empty<CourseDto>())
            .OnJson("GET api/notes", Array.Empty<NoteDto>());
        AiConsentFixtures.Register(Ctx, server);
        var cut = Render<Notes>();
        var export = cut.WaitForElement(".setup-header .btn-secondary", ChainTimeout);
        export.Click();
        cut.WaitForElement("dialog", ChainTimeout);
        cut.WaitForAssertion(
            () => Assert.False(string.IsNullOrEmpty(cut.Find("dialog .modal-close").GetAttribute("aria-label"))),
            ChainTimeout);
        return cut;
    }

    [Fact]
    public async Task Escape_ClosesTheDialog()
    {
        var cut = Arrange();

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);

        Assert.Empty(cut.FindAll("dialog"));
    }

    [Fact]
    public void TheCloseButton_ClosesTheDialog()
    {
        var cut = Arrange();

        cut.Find("dialog .modal-close").Click();

        Assert.Empty(cut.FindAll("dialog"));
    }

    [Fact]
    public void ABackdropClick_ClosesTheDialog_ButAClickInsideThePanelDoesNot()
    {
        var cut = Arrange();

        Assert.Throws<MissingEventHandlerException>(() => cut.Find("dialog .modal-header h3").Click());
        Assert.Single(cut.FindAll("dialog"));

        cut.Find("dialog").Click();
        Assert.Empty(cut.FindAll("dialog"));
    }

    [Fact]
    public void TheCancelButton_ClosesTheDialog_AndThePreviewButtonLeavesForThePrintView()
    {
        var cut = Arrange();
        cut.Find("dialog .modal-footer .btn-secondary").Click();
        Assert.Empty(cut.FindAll("dialog"));

        cut.Find(".setup-header .btn-secondary").Click();
        cut.WaitForElement("dialog", ChainTimeout);
        cut.Find("dialog .modal-footer .btn-primary").Click();

        Assert.Empty(cut.FindAll("dialog"));
        Assert.NotEmpty(cut.FindAll(".notes-print-toolbar"));
    }
}
