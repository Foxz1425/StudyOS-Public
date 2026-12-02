// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Models;
using StudyLife.Client.Pages;
using StudyLife.Client.Services;
using StudyLife.Shared;
using Toolbelt.Blazor.Extensions.DependencyInjection;

namespace StudyLife.Client.Tests;

/// <summary>The pure decision: which key or gesture on the calendar means which step.</summary>
public class CalendarNavigationDecisionTests
{
    [Theory]
    [InlineData("ArrowLeft", CalendarNavStep.Previous)]
    [InlineData("ArrowRight", CalendarNavStep.Next)]
    [InlineData("t", CalendarNavStep.Today)]
    [InlineData("T", CalendarNavStep.Today)]
    [InlineData("ArrowUp", CalendarNavStep.None)]
    [InlineData("a", CalendarNavStep.None)]
    [InlineData(null, CalendarNavStep.None)]
    public void Plain_keys_map_to_steps(string? key, CalendarNavStep expected) =>
        Assert.Equal(expected, CalendarNavigation.FromKey(key, false, false, false, false, false, inGrid: true));

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void Modifier_combinations_stay_free(bool ctrl, bool meta, bool alt, bool shift) =>
        Assert.Equal(CalendarNavStep.None, CalendarNavigation.FromKey("ArrowLeft", ctrl, meta, alt, shift, false, inGrid: true));

    [Theory]
    [InlineData("ArrowLeft")]
    [InlineData("ArrowRight")]
    [InlineData("t")]
    public void Keys_in_a_text_field_or_dialog_are_ignored(string key) =>
        Assert.Equal(CalendarNavStep.None, CalendarNavigation.FromKey(key, false, false, false, false, blocked: true, inGrid: true));

    [Theory]
    [InlineData("t")]
    [InlineData("T")]
    public void The_letter_shortcut_only_fires_while_focus_is_inside_the_grid(string key)
    {
        Assert.Equal(CalendarNavStep.None, CalendarNavigation.FromKey(key, false, false, false, false, false, inGrid: false));
        Assert.Equal(CalendarNavStep.Today, CalendarNavigation.FromKey(key, false, false, false, false, false, inGrid: true));
    }

    [Theory]
    [InlineData("ArrowLeft", CalendarNavStep.Previous)]
    [InlineData("ArrowRight", CalendarNavStep.Next)]
    public void The_arrow_keys_do_not_depend_on_grid_focus(string key, CalendarNavStep expected) =>
        Assert.Equal(expected, CalendarNavigation.FromKey(key, false, false, false, false, false, inGrid: false));

    [Fact]
    public void Wheel_needs_the_threshold_and_a_dominant_horizontal_axis()
    {
        var t = CalendarNavigation.WheelThreshold;
        Assert.Equal(CalendarNavStep.Next, CalendarNavigation.FromHorizontalGesture(t, 0));
        Assert.Equal(CalendarNavStep.Previous, CalendarNavigation.FromHorizontalGesture(-t, 10));
        Assert.Equal(CalendarNavStep.None, CalendarNavigation.FromHorizontalGesture(t - 1, 0));
        // vertical scrolling with some horizontal drift never turns pages
        Assert.Equal(CalendarNavStep.None, CalendarNavigation.FromHorizontalGesture(t, t));
        Assert.Equal(CalendarNavStep.None, CalendarNavigation.FromHorizontalGesture(t, -t * 2));
    }
}

/// <summary>Calendar.razor applies the decision: the header title (aria-live) names the new
/// period. Texts render as their keys (see AiConsentFixtures.Register).</summary>
public class CalendarKeyboardNavigationTests : ConsentBunitTest
{
    private IRenderedComponent<Calendar> Arrange()
    {
        var server = new ScriptedServer()
            .OnJson("GET api/settings", new UserSettings())
            .OnJson("GET api/courses", Array.Empty<CourseDto>())
            .OnJson("GET api/sessions", Array.Empty<StudySession>());
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<INativeIcsIntake>(new NoNativeIcsIntake());
        var cut = Render<Calendar>();
        // The header renders before the page has finished loading; its title stays "" until
        // Calendar.UpdateLabel runs at the end of the asynchronous initialisation. Waiting for the
        // element alone let a test capture "" as "today" and compare it with the loaded title
        // (flaky in CI: Expected "" Actual "16.11. - 22.11.2026"). Wait for the loaded title.
        cut.WaitForAssertion(() => Assert.False(string.IsNullOrEmpty(Title(cut))), ChainTimeout);
        return cut;
    }

    private static string Title(IRenderedComponent<Calendar> cut) => cut.Find(".cal-header h2").TextContent;

    [Fact]
    public void The_header_title_is_a_polite_live_region()
    {
        var cut = Arrange();
        Assert.Equal("polite", cut.Find(".cal-header h2").GetAttribute("aria-live"));
    }

    [Fact]
    public async Task Arrow_keys_move_one_week_and_t_returns_to_today()
    {
        var cut = Arrange();
        var today = Title(cut);

        Assert.True(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowRight", false, false, false, false, false, inGrid: true)));
        var next = Title(cut);
        Assert.NotEqual(today, next);

        Assert.True(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowLeft", false, false, false, false, false, inGrid: true)));
        Assert.Equal(today, Title(cut));

        await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowLeft", false, false, false, false, false, inGrid: true));
        Assert.True(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("t", false, false, false, false, false, inGrid: true)));
        Assert.Equal(today, Title(cut));
    }

    [Fact]
    public async Task Ignored_cases_leave_the_period_alone_and_do_not_consume_the_key()
    {
        var cut = Arrange();
        var today = Title(cut);

        Assert.False(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowRight", false, false, false, false, blocked: true, inGrid: true)));
        Assert.False(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowRight", false, true, false, false, false, inGrid: true)));
        Assert.False(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowRight", true, false, false, false, false, inGrid: true)));
        Assert.False(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowRight", false, false, true, false, false, inGrid: true)));
        Assert.False(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("x", false, false, false, false, false, inGrid: true)));
        Assert.Equal(today, Title(cut));
    }

    [Fact]
    public async Task The_t_shortcut_outside_the_grid_is_not_consumed()
    {
        var cut = Arrange();
        await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowRight", false, false, false, false, false, inGrid: false));
        var moved = Title(cut);
        Assert.False(await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("t", false, false, false, false, false, inGrid: false)));
        Assert.Equal(moved, Title(cut));
    }

    [Fact]
    public async Task A_horizontal_wheel_gesture_pages_and_a_vertical_one_does_not()
    {
        var cut = Arrange();
        var today = Title(cut);

        await cut.InvokeAsync(() => cut.Instance.OnHorizontalGesture(10, 400));
        Assert.Equal(today, Title(cut));

        await cut.InvokeAsync(() => cut.Instance.OnHorizontalGesture(CalendarNavigation.WheelThreshold, 0));
        Assert.NotEqual(today, Title(cut));
    }

    [Fact]
    public async Task In_day_view_the_arrows_move_by_one_day()
    {
        var cut = Arrange();
        var week = Title(cut);
        cut.Find(".cal-view-opt:last-child").Click();
        // The title switches to the day format asynchronously after the click; reading it right away
        // could still return the week range (flaky in CI: Expected "16.11. - 22.11.2026",
        // Actual "Wed, 18.11.2026"). Wait for the day title first.
        cut.WaitForAssertion(() => Assert.NotEqual(week, Title(cut)), ChainTimeout);
        var day = Title(cut);

        await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowRight", false, false, false, false, false, inGrid: true));
        Assert.NotEqual(day, Title(cut));
        await cut.InvokeAsync(() => cut.Instance.OnShortcutKey("ArrowLeft", false, false, false, false, false, inGrid: true));
        Assert.Equal(day, Title(cut));
    }
}

/// <summary>
/// The calendar's contract with the native app (studylife-app, HardwareArrowKeys): on the iPad the
/// app only hands the hardware Left/Right arrow keys to the page while the page declares
/// data-page-arrow-keys="horizontal" on &lt;html&gt;. Renaming or dropping the attribute here would
/// silently break the arrow keys in the app, so the module's source is pinned.
/// </summary>
public class CalendarArrowKeyIntentContractTests
{
    private static string Module()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "StudyLife.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "StudyLife.Client", "Pages", "Calendar.razor.js"));
    }

    [Fact]
    public void The_calendar_declares_its_arrow_key_interest_as_the_attribute_the_app_reads()
    {
        var js = Module();
        // dataset.pageArrowKeys is the data-page-arrow-keys attribute.
        Assert.Contains("const ARROW_INTENT = 'pageArrowKeys';", js);
        Assert.Contains("document.documentElement.dataset[ARROW_INTENT] = 'horizontal';", js);
    }

    [Fact]
    public void The_interest_is_withdrawn_for_text_fields_dialogs_and_when_the_page_goes()
    {
        var js = Module();
        Assert.Contains("if (keyIsBlocked()) delete document.documentElement.dataset[ARROW_INTENT];", js);
        var cleanup = js[js.IndexOf("cleanup = () => {", StringComparison.Ordinal)..];
        Assert.Contains("withdrawArrowIntent();", cleanup);
    }
}
