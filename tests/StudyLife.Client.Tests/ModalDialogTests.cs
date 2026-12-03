// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using StudyLife.Client.Shared;
using Toolbelt.Blazor.Extensions.DependencyInjection;

namespace StudyLife.Client.Tests;

/// <summary>
/// The contract of Shared/ModalDialog.razor, the one place modal behaviour lives (audit W-S4): a
/// native &lt;dialog&gt; named by its title, shown and closed through the studylifeModal interop
/// (showModal, focus in, focus back to the opener, scroll lock), Escape and the backdrop routed to
/// OnClose, and a labelled close button. What the browser does with showModal() itself (top layer,
/// inert background) is covered by the device test of PR 4. The close button renders its i18n key
/// ("Close") here, see AiConsentFixtures.Register.
/// </summary>
public class ModalDialogTests : ConsentBunitTest
{
    private const string OpenCall = "studylifeModal.open";
    private const string CloseCall = "studylifeModal.close";

    private int _closed;

    public ModalDialogTests()
    {
        Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddI18nText();
    }

    private IRenderedComponent<ModalDialog> RenderDialog(
        Action<ComponentParameterCollectionBuilder<ModalDialog>>? extra = null, bool open = true)
    {
        var cut = Render<ModalDialog>(p =>
        {
            p.Add(c => c.Open, open)
             .Add(c => c.Title, "Remove device?")
             .Add(c => c.OnClose, () => _closed++)
             .AddChildContent("<div class=\"modal-body\"><p id=\"remove-why\">It stops getting reminders.</p><button type=\"button\" class=\"btn-danger\">Remove</button></div>");
            extra?.Invoke(p);
        });
        return cut;
    }

    private static string DialogId(IRenderedComponent<ModalDialog> cut) => cut.Find("dialog").Id!;

    [Fact]
    public void Open_RendersANativeDialog_NamedByItsTitle()
    {
        var cut = RenderDialog(p => p.Add(c => c.DescribedBy, "remove-why"));

        var dialog = cut.Find("dialog");
        var title = cut.Find($"[id=\"{dialog.GetAttribute("aria-labelledby")}\"]");
        Assert.Equal("Remove device?", title.TextContent);
        Assert.Equal("remove-why", dialog.GetAttribute("aria-describedby"));
        // The native element is the dialog: no hand-made role, the browser exposes it as modal.
        Assert.False(dialog.HasAttribute("role"));
        Assert.NotNull(dialog.QuerySelector(".modal > .modal-header"));
    }

    [Fact]
    public void WithoutADescription_ThereIsNoDescribedBy()
    {
        var cut = RenderDialog();

        Assert.False(cut.Find("dialog").HasAttribute("aria-describedby"));
    }

    [Fact]
    public void Closed_RendersNothing_AndCallsNoInterop()
    {
        var cut = RenderDialog(open: false);

        Assert.Empty(cut.FindAll("dialog"));
        Assert.DoesNotContain(Ctx.JSInterop.Invocations, i => i.Identifier is OpenCall or CloseCall);
    }

    [Fact]
    public void Opening_ShowsItThroughTheInterop_Once()
    {
        var cut = RenderDialog();
        var id = DialogId(cut);

        cut.Render(); // a re-render of an open dialog does not show it again
        var open = Assert.Single(Ctx.JSInterop.Invocations, i => i.Identifier == OpenCall);
        Assert.Equal(id, open.Arguments[0]);
        Assert.Null(open.Arguments[1]); // no InitialFocus: the interop picks the first focusable element
    }

    [Fact]
    public void Closing_CallsTheInteropThatRestoresFocusToTheOpener()
    {
        var cut = RenderDialog();
        var id = DialogId(cut);

        cut.Render(p => p.Add(c => c.Open, false));

        Assert.Empty(cut.FindAll("dialog"));
        var close = Assert.Single(Ctx.JSInterop.Invocations, i => i.Identifier == CloseCall);
        Assert.Equal(id, close.Arguments[0]);
    }

    [Fact]
    public async Task RemovedWhileOpen_StillRestoresFocus()
    {
        var cut = RenderDialog();
        var id = DialogId(cut);

        // The caller's own @if dropped the dialog (how AiConsentModal and the confirmations close).
        await Ctx.DisposeComponentsAsync();

        var close = Assert.Single(Ctx.JSInterop.Invocations, i => i.Identifier == CloseCall);
        Assert.Equal(id, close.Arguments[0]);
    }

    [Fact]
    public void InitialFocus_IsHandedToTheInterop()
    {
        ElementReference field = default;
        var cut = Render<ModalDialog>(p => p
            .Add(c => c.Open, true)
            .Add(c => c.Title, "Search")
            .Add(c => c.InitialFocus, () => field)
            .Add(c => c.ChildContent, builder =>
            {
                builder.OpenElement(0, "input");
                builder.AddElementReferenceCapture(1, r => field = r);
                builder.CloseElement();
            }));

        var open = Assert.Single(Ctx.JSInterop.Invocations, i => i.Identifier == OpenCall);
        var passed = Assert.IsType<ElementReference>(open.Arguments[1]);
        Assert.Equal(field.Id, passed.Id);
        Assert.NotNull(cut.Find("dialog"));
    }

    [Fact]
    public void ReturnFocusFallback_IsHandedToTheInterop_AndAbsentByDefault()
    {
        RenderDialog();
        var plain = Assert.Single(Ctx.JSInterop.Invocations, i => i.Identifier == OpenCall);
        Assert.Null(plain.Arguments[2]);

        RenderDialog(p => p.Add(c => c.ReturnFocusFallback, "cal-outer"));

        var withFallback = Ctx.JSInterop.Invocations.Last(i => i.Identifier == OpenCall);
        Assert.Equal("cal-outer", withFallback.Arguments[2]);
    }

    [Fact]
    public async Task Escape_RaisesOnClose()
    {
        var cut = RenderDialog();

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);

        Assert.Equal(1, _closed);
    }

    [Fact]
    public async Task Escape_DoesNothing_WhenPrevented()
    {
        var cut = RenderDialog(p => p.Add(c => c.PreventEscape, true));

        await cut.Find("dialog").TriggerEventAsync("oncancel", EventArgs.Empty);

        Assert.Equal(0, _closed);
        Assert.NotEmpty(cut.FindAll("dialog"));
    }

    [Fact]
    public async Task ClosedByTheBrowserOnItsOwn_ClosesLikeEscape()
    {
        var cut = RenderDialog();

        await cut.Find("dialog").TriggerEventAsync("onclose", EventArgs.Empty);

        Assert.Equal(1, _closed);
    }

    [Fact]
    public async Task ClosedByTheBrowserOnItsOwn_IsShownAgain_WhenEscapeIsPrevented()
    {
        var cut = RenderDialog(p => p.Add(c => c.PreventEscape, true));

        await cut.Find("dialog").TriggerEventAsync("onclose", EventArgs.Empty);

        Assert.Equal(0, _closed);
        Assert.Equal(2, Ctx.JSInterop.Invocations.Count(i => i.Identifier == OpenCall));
    }

    [Fact]
    public void BackdropClick_ClosesOnlyWhenAsked()
    {
        var stays = RenderDialog();
        stays.Find("dialog").Click();
        Assert.Equal(0, _closed);

        var closes = RenderDialog(p => p.Add(c => c.CloseOnBackdrop, true));
        closes.Find("dialog").Click();
        Assert.Equal(1, _closed);
    }

    [Fact]
    public void ClickInsideThePanel_IsNotABackdropClick()
    {
        var cut = RenderDialog(p => p.Add(c => c.CloseOnBackdrop, true));

        // The panel stops the click on its way up: the dialog's backdrop handler never sees it, so
        // (this button having no handler of its own) there is no handler to reach at all.
        Assert.Throws<MissingEventHandlerException>(() => cut.Find(".modal .btn-danger").Click());

        Assert.Equal(0, _closed);
    }

    [Fact]
    public void CloseButton_IsLabelled_AndClosesTheDialog()
    {
        var cut = RenderDialog();

        IElement button = null!;
        cut.WaitForAssertion(() =>
        {
            button = cut.Find(".modal-header button.modal-close");
            Assert.Equal("Close", button.GetAttribute("aria-label"));
        });
        Assert.Equal("button", button.GetAttribute("type"));
        // The glyph is decoration: the name comes from aria-label only.
        Assert.Equal("true", button.QuerySelector("span")!.GetAttribute("aria-hidden"));

        button.Click();
        Assert.Equal(1, _closed);
    }

    [Fact]
    public void ConsentStyleDialog_HasNoCloseButton()
    {
        var cut = RenderDialog(p => p.Add(c => c.ShowCloseButton, false));

        Assert.Empty(cut.FindAll(".modal-close"));
        Assert.NotNull(cut.Find(".modal-header h3"));
    }

    [Fact]
    public void HiddenTitle_StillNamesTheDialog()
    {
        var cut = RenderDialog(p => p.Add(c => c.HideTitle, true).Add(c => c.Class, "gs-box"));

        var dialog = cut.Find("dialog");
        var title = cut.Find($"[id=\"{dialog.GetAttribute("aria-labelledby")}\"]");
        Assert.Equal("Remove device?", title.TextContent);
        Assert.Contains("visually-hidden", title.ClassList);
        Assert.Empty(cut.FindAll(".modal-header"));
        Assert.Contains("gs-box", cut.Find(".modal").ClassList);
    }

    [Fact]
    public void TwoDialogs_HaveTheirOwnIds_SoTheyStack()
    {
        var first = RenderDialog();
        var second = RenderDialog();

        Assert.NotEqual(DialogId(first), DialogId(second));
        Assert.Equal(2, Ctx.JSInterop.Invocations.Count(i => i.Identifier == OpenCall));
    }

    [Fact]
    public void ChangingTheFocusKey_MovesFocusIntoTheOpenDialogAgain()
    {
        var cut = RenderDialog(p => p.Add(c => c.FocusKey, "step 1"));
        var id = DialogId(cut);

        cut.Render(p => p.Add(c => c.FocusKey, "step 2"));

        // The interop's open() is idempotent for a dialog that is already shown: it only places focus.
        var opens = Ctx.JSInterop.Invocations.Where(i => i.Identifier == OpenCall).ToList();
        Assert.Equal(2, opens.Count);
        Assert.All(opens, o => Assert.Equal(id, o.Arguments[0]));
        Assert.DoesNotContain(Ctx.JSInterop.Invocations, i => i.Identifier == CloseCall);
    }

    [Fact]
    public void AnUnchangedFocusKey_DoesNotMoveFocus()
    {
        var cut = RenderDialog(p => p.Add(c => c.FocusKey, "step 1"));

        cut.Render(p => p.Add(c => c.FocusKey, "step 1"));
        cut.Render();

        Assert.Single(Ctx.JSInterop.Invocations, i => i.Identifier == OpenCall);
    }
}
