// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Toolbelt.Blazor.Extensions.DependencyInjection;
using StudyLife.Client.Components.Setup;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>
/// Accessibility contract of the modal markup, checked against two representative components:
/// SetupCompletionModal (always-open modal) and SetupCalendarSubscriptionCard (modal behind a
/// confirmation step). They stand in for the Setup dialogs that all build on ModalDialog (native
/// &lt;dialog&gt;, named by its title). The texts render as their i18n keys here, see
/// AiConsentFixtures.Register.
/// </summary>
public class DialogSemanticsTests : ConsentBunitTest
{
    public DialogSemanticsTests()
    {
        Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddI18nText();
    }

    private IRenderedComponent<SetupCompletionModal> RenderCompletionModal() =>
        Render<SetupCompletionModal>(p => p
            .Add(c => c.CourseName, "Algorithms")
            .Add(c => c.TitleFormat, "{0} completed"));

    private IRenderedComponent<SetupCalendarSubscriptionCard> RenderCalendarSubscriptionModal()
    {
        var server = new ScriptedServer();
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<IServerLinks>(new HttpServerLinks(new HttpClient { BaseAddress = new Uri("https://studylife.test/") }));
        server.OnJson("GET api/system/calendar-token", new CalendarTokenResponseDto { Exists = true });
        var cut = Render<SetupCalendarSubscriptionCard>();
        cut.WaitForElement("button.btn-danger").Click(); // opens the confirmation dialog
        cut.WaitForElement("dialog");
        return cut;
    }

    public static TheoryData<string> Components => new() { "completion", "calendar-subscription" };

    /// <summary>The rendered component with its dialog open and the close button's label loaded
    /// (ModalCloseButton fetches its text after its first render).</summary>
    private IRenderedComponent<IComponent> Open(string which)
    {
        IRenderedComponent<IComponent> cut = which == "completion" ? RenderCompletionModal() : RenderCalendarSubscriptionModal();
        cut.WaitForAssertion(() =>
            Assert.False(string.IsNullOrWhiteSpace(cut.Find("dialog button.modal-close").GetAttribute("aria-label"))));
        return cut;
    }

    private IElement Dialog(string which) => Open(which).Find("dialog");

    [Theory]
    [MemberData(nameof(Components))]
    public void ModalContainer_IsANativeModalDialog(string which)
    {
        var dialog = Dialog(which);

        // The native element is the dialog and showModal() makes it modal: no hand-made role or
        // aria-modal, and the .modal panel sits inside it.
        Assert.Equal("DIALOG", dialog.TagName);
        Assert.False(dialog.HasAttribute("role"));
        Assert.NotNull(dialog.QuerySelector(".modal"));
    }

    [Theory]
    [MemberData(nameof(Components))]
    public void AriaLabelledBy_ResolvesToANonEmptyTitleElement(string which)
    {
        var dialog = Dialog(which);

        var labelledBy = dialog.GetAttribute("aria-labelledby");
        Assert.False(string.IsNullOrWhiteSpace(labelledBy));

        var title = RootOf(dialog).QuerySelector($"[id=\"{labelledBy}\"]");
        Assert.NotNull(title);
        Assert.False(string.IsNullOrWhiteSpace(title!.TextContent));
    }

    [Theory]
    [MemberData(nameof(Components))]
    public void EveryIconOnlyButton_HasAnAriaLabel(string which)
    {
        var dialog = Dialog(which);

        var iconOnly = dialog.QuerySelectorAll("button")
            .Where(b => IsIconOnly(b.TextContent))
            .ToList();

        Assert.NotEmpty(iconOnly);
        foreach (var button in iconOnly)
            Assert.False(string.IsNullOrWhiteSpace(button.GetAttribute("aria-label")),
                $"icon-only button '{button.TextContent.Trim()}' has no aria-label");
    }

    /// <summary>Walks up to the top of the rendered fragment, so the id lookup covers the whole
    /// markup the component produced - not just the dialog's own subtree.</summary>
    private static IElement RootOf(IElement element)
    {
        var current = element;
        while (current.ParentElement is { } parent) current = parent;
        return current;
    }

    /// <summary>A button is icon-only when its visible content carries no letters or digits at
    /// all - i.e. nothing a screen reader could announce as a name.</summary>
    private static bool IsIconOnly(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > 0 && !Regex.IsMatch(trimmed, "[A-Za-z0-9]");
    }
}
