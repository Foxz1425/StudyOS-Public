// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components.Forms;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;
using Toolbelt.Blazor.Extensions.DependencyInjection;

namespace StudyLife.Client.Tests;

/// <summary>
/// Accessibility PR 5 (audit W-S5, S6, S10, S11, S17): the labelled field, the result message, the live
/// announcer and the timer's announcement policy, the search combobox and the loading wrapper. Texts are
/// the i18n KEYS here (bUnit has no browser to load the tables from, see AiConsentFixtures.Register).
/// </summary>
public class FormFieldTests : ConsentBunitTest
{
    private static RenderFragment<FormFieldContext> Input => ctx => builder =>
    {
        builder.OpenElement(0, "input");
        builder.AddMultipleAttributes(1, ctx.Attributes);
        builder.CloseElement();
    };

    private IRenderedComponent<FormField> Field(Action<ComponentParameterCollectionBuilder<FormField>>? extra = null) =>
        Render<FormField>(p =>
        {
            p.Add(c => c.Label, "Course").Add(c => c.ChildContent, Input);
            extra?.Invoke(p);
        });

    [Fact]
    public void TheLabelIsBoundToTheControlByFor()
    {
        var cut = Field();

        var input = cut.Find("input");
        Assert.False(string.IsNullOrEmpty(input.Id));
        var label = cut.Find("label");
        Assert.Equal(input.Id, label.GetAttribute("for"));
        Assert.Equal("Course", label.TextContent);
    }

    [Fact]
    public void WithoutHintOrError_ThereIsNoDescribedByAndNoInvalid()
    {
        var input = Field().Find("input");

        Assert.False(input.HasAttribute("aria-describedby"));
        Assert.False(input.HasAttribute("aria-invalid"));
    }

    [Fact]
    public void TheHintIsLinkedWithDescribedBy()
    {
        var cut = Field(p => p.Add(c => c.Hint, "Pick one"));

        var input = cut.Find("input");
        var hint = cut.Find(".form-field-hint");
        Assert.Equal(hint.Id, input.GetAttribute("aria-describedby"));
        Assert.Equal("Pick one", hint.TextContent);
        Assert.False(input.HasAttribute("aria-invalid"));
    }

    [Fact]
    public void AnError_SetsInvalid_IsLinked_AndIsAnAlertWithTheErrorKind()
    {
        var cut = Field(p => p.Add(c => c.Hint, "Pick one").Add(c => c.Error, "Required"));

        var input = cut.Find("input");
        Assert.Equal("true", input.GetAttribute("aria-invalid"));
        var error = cut.Find("[role=alert]");
        Assert.Equal("Required", error.TextContent.Trim());
        // Hint first, then the error: both are read after the label.
        Assert.Equal($"{cut.Find(".form-field-hint").Id} {error.Id}", input.GetAttribute("aria-describedby"));
        // Not red alone: the kind class carries the icon (CSS ::before) next to the text.
        Assert.Contains("form-message-error", error.ClassList);
    }

    [Fact]
    public void InvalidWithoutAMessage_StillSetsAriaInvalid()
    {
        var cut = Field(p => p.Add(c => c.Invalid, true));

        Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        Assert.Empty(cut.FindAll("[role=alert]"));
    }

    [Fact]
    public void EachFieldGetsItsOwnId_AndAFixedIdIsKept()
    {
        var first = Field().Find("input").Id;
        var second = Field().Find("input").Id;
        var fixedId = Field(p => p.Add(c => c.Id, "register-name"));

        Assert.NotEqual(first, second);
        Assert.Equal("register-name", fixedId.Find("input").Id);
        Assert.Equal("register-name", fixedId.Find("label").GetAttribute("for"));
    }
}

public class FormMessageTests : ConsentBunitTest
{
    [Fact]
    public void AnErrorIsAnAlert_ASuccessAndAnInfoAreStatus()
    {
        var error = Render<FormMessage>(p => p.Add(c => c.Text, "Save failed"));
        var success = Render<FormMessage>(p => p.Add(c => c.Kind, FormMessageKind.Success).Add(c => c.Text, "Saved"));
        var info = Render<FormMessage>(p => p.Add(c => c.Kind, FormMessageKind.Info).Add(c => c.Text, "Working"));

        Assert.Equal("alert", error.Find("p").GetAttribute("role"));
        Assert.Contains("form-message-error", error.Find("p").ClassList);
        Assert.Equal("status", success.Find("p").GetAttribute("role"));
        Assert.Contains("form-message-success", success.Find("p").ClassList);
        Assert.Equal("status", info.Find("p").GetAttribute("role"));
        Assert.Contains("form-message-info", info.Find("p").ClassList);
        Assert.Equal("Save failed", error.Find("p").TextContent.Trim());
    }

    [Fact]
    public void AFailureStaysAcrossRenders_AndPassesAttributesThrough()
    {
        var cut = Render<FormMessage>(p => p
            .Add(c => c.Text, "Save failed")
            .AddUnmatched("data-testid", "save-failed"));

        // Nothing in the component hides a message by itself (no timer): it stays until its owner
        // stops rendering it. A further render must not lose it either.
        cut.Render();
        cut.Render();

        Assert.Equal("Save failed", cut.Find("[data-testid=save-failed]").TextContent.Trim());
        Assert.Equal("alert", cut.Find("[data-testid=save-failed]").GetAttribute("role"));
    }
}

public class LiveAnnouncerTests : ConsentBunitTest
{
    private (IRenderedComponent<LiveAnnouncerRegions> Cut, LiveAnnouncer Announcer) Arrange()
    {
        var cut = Render<LiveAnnouncerRegions>();
        return (cut, Ctx.Services.GetRequiredService<LiveAnnouncer>());
    }

    private static string Polite(IRenderedComponent<LiveAnnouncerRegions> cut) => cut.Find("[data-live-region=polite]").TextContent;

    private static string Assertive(IRenderedComponent<LiveAnnouncerRegions> cut) => cut.Find("[data-live-region=assertive]").TextContent;

    [Fact]
    public void TheRegionsExistBeforeTheFirstAnnouncement_WithTheRightPoliteness()
    {
        var (cut, _) = Arrange();

        var polite = cut.Find("[data-live-region=polite]");
        Assert.Equal("status", polite.GetAttribute("role"));
        Assert.Equal("polite", polite.GetAttribute("aria-live"));
        var assertive = cut.Find("[data-live-region=assertive]");
        Assert.Equal("alert", assertive.GetAttribute("role"));
        Assert.Equal("assertive", assertive.GetAttribute("aria-live"));
        Assert.Equal("", Polite(cut));
    }

    [Fact]
    public void APoliteAnnouncementGoesToThePoliteRegionAndAnAssertiveOneToTheOther()
    {
        var (cut, announcer) = Arrange();

        announcer.Polite("5 minutes left");
        cut.WaitForAssertion(() => Assert.Equal("5 minutes left", Polite(cut)));
        announcer.Assertive("Save failed");
        cut.WaitForAssertion(() => Assert.Equal("Save failed", Assertive(cut)));
        Assert.Equal("5 minutes left", Polite(cut));
    }

    [Fact]
    public void TheSameTextTwiceInARowIsStillANewDomValue()
    {
        var (cut, announcer) = Arrange();

        announcer.Polite("Results: 3");
        cut.WaitForAssertion(() => Assert.Equal("Results: 3", Polite(cut)));
        var first = Polite(cut);

        announcer.Polite("Results: 3");
        cut.WaitForAssertion(() => Assert.NotEqual(first, Polite(cut)));
        var second = Polite(cut);
        Assert.Equal("Results: 3", second.Trim(' '));

        // And a third time changes it again (back), so every repeat differs from the one before.
        announcer.Polite("Results: 3");
        cut.WaitForAssertion(() => Assert.NotEqual(second, Polite(cut)));
    }

    [Fact]
    public void BlankTextIsNotAnnounced()
    {
        var (cut, announcer) = Arrange();

        announcer.Polite("  ");
        announcer.Polite(null);

        Assert.Equal("", Polite(cut));
    }
}

public class TimerAnnouncementPolicyTests
{
    private const int Rounds = 4;

    private static TimerAnnouncementPolicy Seeded(int secondsLeft = 1500, bool isBreak = false, int round = 1)
    {
        var policy = new TimerAnnouncementPolicy();
        // The page opened (or the timer was reset): the first observation is silent.
        Assert.Empty(policy.Observe(secondsLeft, isBreak, round, Rounds, isRunning: false));
        return policy;
    }

    private static IReadOnlyList<TimerAnnouncementKind> Kinds(IReadOnlyList<TimerAnnouncement> a) => a.Select(x => x.Kind).ToList();

    [Fact]
    public void StartingTheTimer_SaysNothing()
    {
        var policy = Seeded();

        Assert.Empty(policy.Observe(1499, false, 1, Rounds, isRunning: true));
    }

    [Fact]
    public void TheFiveAndOneMinuteWarnings_AreSpokenOnce_AtTheirThreshold()
    {
        var policy = Seeded();
        var spoken = new List<TimerAnnouncementKind>();

        for (var s = 1499; s >= 0; s--) spoken.AddRange(Kinds(policy.Observe(s, false, 1, Rounds, isRunning: true)));

        Assert.Equal([TimerAnnouncementKind.FiveMinutesLeft, TimerAnnouncementKind.OneMinuteLeft], spoken);
    }

    [Fact]
    public void TheWarningsFireAtExactlyFiveAndOneMinute()
    {
        var policy = Seeded();

        Assert.Empty(policy.Observe(301, false, 1, Rounds, isRunning: true));
        Assert.Equal([TimerAnnouncementKind.FiveMinutesLeft], Kinds(policy.Observe(300, false, 1, Rounds, isRunning: true)));
        Assert.Empty(policy.Observe(299, false, 1, Rounds, isRunning: true));
        Assert.Empty(policy.Observe(61, false, 1, Rounds, isRunning: true));
        Assert.Equal([TimerAnnouncementKind.OneMinuteLeft], Kinds(policy.Observe(60, false, 1, Rounds, isRunning: true)));
        Assert.Empty(policy.Observe(59, false, 1, Rounds, isRunning: true));
    }

    [Fact]
    public void PausingAndResuming_DoesNotRepeatAWarning()
    {
        var policy = Seeded();
        policy.Observe(300, false, 1, Rounds, isRunning: true);

        Assert.Empty(policy.Observe(290, false, 1, Rounds, isRunning: false));
        Assert.Empty(policy.Observe(290, false, 1, Rounds, isRunning: true));
        Assert.Empty(policy.Observe(289, false, 1, Rounds, isRunning: true));
    }

    [Fact]
    public void AWarningIsNotSpokenWhileThePhaseIsPaused()
    {
        var policy = Seeded();

        Assert.Empty(policy.Observe(299, false, 1, Rounds, isRunning: false));
    }

    [Fact]
    public void ABreakStartingAndTheNextFocusRound_AreAnnouncedWithTheRound()
    {
        var policy = Seeded();
        policy.Observe(1499, false, 1, Rounds, isRunning: true);

        var breakStart = Assert.Single(policy.Observe(300, true, 1, Rounds, isRunning: true));
        Assert.Equal(TimerAnnouncementKind.BreakStarted, breakStart.Kind);

        var focusStart = Assert.Single(policy.Observe(1500, false, 2, Rounds, isRunning: true));
        Assert.Equal(TimerAnnouncementKind.FocusStarted, focusStart.Kind);
        Assert.Equal(2, focusStart.Round);
        Assert.Equal(Rounds, focusStart.TotalRounds);
    }

    [Fact]
    public void AShortBreak_HasNoFiveMinuteWarning_ButStillWarnsAtOneMinute()
    {
        var policy = Seeded();
        policy.Observe(1499, false, 1, Rounds, isRunning: true);
        policy.Observe(300, true, 1, Rounds, isRunning: true); // 5-minute break: the announcement says it

        Assert.Empty(policy.Observe(299, true, 1, Rounds, isRunning: true));
        Assert.Equal([TimerAnnouncementKind.OneMinuteLeft], Kinds(policy.Observe(60, true, 1, Rounds, isRunning: true)));
    }

    [Fact]
    public void TheWarningsRearmInEveryPhase()
    {
        var policy = Seeded();
        policy.Observe(1499, false, 1, Rounds, isRunning: true);
        policy.Observe(300, false, 1, Rounds, isRunning: true);
        policy.Observe(1500, true, 1, Rounds, isRunning: true);   // long break, announced
        policy.Observe(1499, true, 1, Rounds, isRunning: true);

        Assert.Equal([TimerAnnouncementKind.FiveMinutesLeft], Kinds(policy.Observe(300, true, 1, Rounds, isRunning: true)));
    }

    [Fact]
    public void ReattachingInTheLastMinute_DoesNotReadTheFiveMinuteWarning_Late()
    {
        var policy = Seeded(secondsLeft: 45);

        Assert.Empty(policy.Observe(44, false, 1, Rounds, isRunning: true));
    }
}

public class GlobalSearchComboboxTests : ConsentBunitTest
{
    private readonly List<string> _spoken = [];

    private IRenderedComponent<GlobalSearch> Arrange()
    {
        var server = new ScriptedServer()
            .OnJson("GET api/courses", Array.Empty<CourseDto>())
            .OnJson("GET api/sessions", Array.Empty<StudySession>())
            .OnJson("GET api/notes/search", new[]
            {
                new NoteDto { Id = 1, Title = "Alpha notes", Content = "a" },
                new NoteDto { Id = 2, Title = "Alpha summary", Content = "b" },
            });
        AiConsentFixtures.Register(Ctx, server);
        Ctx.Services.GetRequiredService<LiveAnnouncer>().Announced += a => _spoken.Add(a.Text);
        var cut = Render<GlobalSearch>(p => p.Add(c => c.Open, true));
        cut.WaitForElement("input[role=combobox]", ChainTimeout);
        return cut;
    }

    [Fact]
    public void TheEmptyPaletteIsACollapsedNamedCombobox()
    {
        var cut = Arrange();

        var input = cut.Find("input[role=combobox]");
        Assert.Equal("false", input.GetAttribute("aria-expanded"));
        Assert.Equal("list", input.GetAttribute("aria-autocomplete"));
        Assert.False(input.HasAttribute("aria-controls"));
        Assert.False(input.HasAttribute("aria-activedescendant"));
        // The name repeats the placeholder, so Voice Control can target the field by what it shows.
        Assert.Equal(input.GetAttribute("placeholder"), input.GetAttribute("aria-label"));
        Assert.Empty(cut.FindAll("[role=listbox]"));
    }

    [Fact]
    public void Results_AreAListboxOfOptions_AndArrowingMovesAriaActivedescendant()
    {
        var cut = Arrange();
        var input = cut.Find("input[role=combobox]");

        input.Input("alpha");
        cut.WaitForElement("[role=listbox]", ChainTimeout);

        input = cut.Find("input[role=combobox]");
        Assert.Equal("true", input.GetAttribute("aria-expanded"));
        var listbox = cut.Find("[role=listbox]");
        Assert.Equal(listbox.Id, input.GetAttribute("aria-controls"));
        var options = cut.FindAll("[role=option]");
        Assert.Equal(2, options.Count);
        Assert.Equal(options[0].Id, input.GetAttribute("aria-activedescendant"));
        Assert.Equal("true", options[0].GetAttribute("aria-selected"));
        Assert.Equal("false", options[1].GetAttribute("aria-selected"));
        Assert.NotNull(cut.Find("[role=group]").GetAttribute("aria-labelledby"));

        input.KeyDown(Key.Down);

        options = cut.FindAll("[role=option]");
        Assert.Equal(options[1].Id, cut.Find("input[role=combobox]").GetAttribute("aria-activedescendant"));
        Assert.Equal("false", options[0].GetAttribute("aria-selected"));
        Assert.Equal("true", options[1].GetAttribute("aria-selected"));

        // Wraps around at the end, like the visual highlight always did.
        cut.Find("input[role=combobox]").KeyDown(Key.Down);
        Assert.Equal(cut.FindAll("[role=option]")[0].Id, cut.Find("input[role=combobox]").GetAttribute("aria-activedescendant"));
    }

    [Fact]
    public void TheResultCountIsAnnouncedOnce_WhenTheSearchFinishes()
    {
        var cut = Arrange();

        cut.Find("input[role=combobox]").Input("alpha");
        cut.WaitForElement("[role=listbox]", ChainTimeout);

        Assert.Equal(["SearchResultCount"], _spoken);
    }
}

public class SkeletonRegionTests : ConsentBunitTest
{
    [Fact]
    public void ALoadingGroupIsBusy_WithOneHiddenLoadingStatus_AndHiddenBlocks()
    {
        Services.AddI18nText();

        var cut = Render<SkeletonRegion>(p => p.AddChildContent(
            "<div class=\"sl-skeleton\" aria-hidden=\"true\"></div><div class=\"sl-skeleton\" aria-hidden=\"true\"></div>"));

        var region = cut.Find(".sl-skeleton-region");
        Assert.Equal("true", region.GetAttribute("aria-busy"));
        var status = Assert.Single(cut.FindAll("[role=status]"));
        Assert.Equal("Loading", status.TextContent);
        Assert.Contains("visually-hidden", status.ClassList);
        Assert.All(cut.FindAll(".sl-skeleton"), block => Assert.Equal("true", block.GetAttribute("aria-hidden")));
    }

    [Fact]
    public void ARegionWithAnnounceOff_IsBusyButHasNoStatusText()
    {
        Services.AddI18nText();

        var cut = Render<SkeletonRegion>(p => p
            .Add(c => c.Announce, false)
            .AddChildContent("<div class=\"sl-skeleton\" aria-hidden=\"true\"></div>"));

        Assert.Equal("true", cut.Find(".sl-skeleton-region").GetAttribute("aria-busy"));
        Assert.Empty(cut.FindAll("[role=status]"));
    }
}
