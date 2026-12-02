// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components.Calendar;
using StudyLife.Client.Components.Dashboard;
using StudyLife.Client.Components.Notes;
using StudyLife.Client.Components.Setup;
using StudyLife.Client.Models;
using StudyLife.Client.Pages;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;
using Toolbelt.Blazor.Extensions.DependencyInjection;

namespace StudyLife.Client.Tests;

/// <summary>
/// The core tasks (open and create a session, open a note, choose a course, topic and style, follow
/// the course donut) can be done without a pointer: each is a real button, link or radio with a name
/// and a state. A native button turns Enter and Space into its click event, so what is asserted here
/// is the element type, the name, the state and that one activation runs the one handler.
/// Texts render as their keys (see AiConsentFixtures.Register).
/// </summary>
public class ToggleButtonTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    public void Dispose() => _ctx.Dispose();

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public void The_state_is_exposed_with_aria_pressed(bool pressed, string expected)
    {
        var cut = _ctx.Render<ToggleButton>(p => p.Add(c => c.Pressed, pressed).AddChildContent("Tag"));

        var button = cut.Find("button");
        Assert.Equal("button", button.GetAttribute("type"));
        Assert.Equal(expected, button.GetAttribute("aria-pressed"));
        Assert.Contains("btn-plain", button.ClassName);
        Assert.Equal("Tag", button.TextContent);
    }

    [Fact]
    public void Activating_it_reports_the_click_and_extra_attributes_reach_the_button()
    {
        var clicks = 0;
        var cut = _ctx.Render<ToggleButton>(p => p
            .Add(c => c.Class, "chip")
            .Add(c => c.OnClick, () => clicks++)
            .AddUnmatched("aria-label", "Filter: Maths"));

        cut.Find("button").Click();

        Assert.Equal(1, clicks);
        Assert.Contains("chip", cut.Find("button").ClassName);
        Assert.Equal("Filter: Maths", cut.Find("button").GetAttribute("aria-label"));
    }

    [Fact]
    public void A_disabled_toggle_stays_disabled()
    {
        var cut = _ctx.Render<ToggleButton>(p => p.Add(c => c.Disabled, true));

        Assert.True(cut.Find("button").HasAttribute("disabled"));
    }
}

public class CalendarHeaderNewSessionTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void New_session_is_a_visible_button_that_raises_the_create_flow()
    {
        var created = 0;
        var cut = _ctx.Render<CalendarHeader>(p => p
            .Add(c => c.NewSessionText, "New session")
            .Add(c => c.OnNewSession, () => created++));

        var button = cut.Find("button.cal-new-session");
        Assert.Equal("button", button.GetAttribute("type"));
        Assert.Equal("New session", button.TextContent.Trim('＋', ' '));
        // The plus is decoration: the name is the words only.
        Assert.Equal("true", button.QuerySelector("span")!.GetAttribute("aria-hidden"));

        button.Click();

        Assert.Equal(1, created);
    }
}

public class NewSessionSlotTests
{
    private static StudySession Session(DateTime start, int minutes) =>
        new() { StartTime = start, EndTime = start.AddMinutes(minutes) };

    private static readonly DateTime Now = new(2026, 12, 2, 14, 20, 0); // a Wednesday

    private static List<DateTime> Week() => Enumerable.Range(0, 7).Select(i => new DateTime(2026, 11, 30).AddDays(i)).ToList();

    [Fact]
    public void Today_on_screen_proposes_the_next_full_hour()
    {
        Assert.Equal(new DateTime(2026, 12, 2, 15, 0, 0), NewSessionSlot.Default(Now, Week(), []));
    }

    [Fact]
    public void A_future_week_proposes_nine_in_the_morning_of_its_first_day()
    {
        var nextWeek = Enumerable.Range(0, 7).Select(i => new DateTime(2026, 12, 7).AddDays(i)).ToList();

        Assert.Equal(new DateTime(2026, 12, 7, 9, 0, 0), NewSessionSlot.Default(Now, nextWeek, []));
    }

    [Fact]
    public void A_past_week_falls_back_to_today()
    {
        var lastWeek = Enumerable.Range(0, 7).Select(i => new DateTime(2026, 11, 23).AddDays(i)).ToList();

        Assert.Equal(new DateTime(2026, 12, 2, 15, 0, 0), NewSessionSlot.Default(Now, lastWeek, []));
    }

    [Fact]
    public void The_day_view_of_a_future_day_uses_that_day()
    {
        Assert.Equal(new DateTime(2026, 12, 4, 9, 0, 0), NewSessionSlot.Default(Now, [new DateTime(2026, 12, 4)], []));
    }

    [Fact]
    public void A_taken_slot_moves_to_the_end_of_the_session_in_the_way()
    {
        var sessions = new[] { Session(new DateTime(2026, 12, 2, 15, 0, 0), 90), Session(new DateTime(2026, 12, 2, 16, 30, 0), 60) };

        Assert.Equal(new DateTime(2026, 12, 2, 17, 30, 0), NewSessionSlot.Default(Now, Week(), sessions));
    }

    [Fact]
    public void A_session_that_ends_exactly_at_the_slot_does_not_block_it()
    {
        var sessions = new[] { Session(new DateTime(2026, 12, 2, 14, 0, 0), 60) };

        Assert.Equal(new DateTime(2026, 12, 2, 15, 0, 0), NewSessionSlot.Default(Now, Week(), sessions));
    }

    [Fact]
    public void Late_in_the_evening_rolls_over_to_the_next_day()
    {
        Assert.Equal(new DateTime(2026, 12, 3, 0, 0, 0), NewSessionSlot.Default(new DateTime(2026, 12, 2, 23, 40, 0), Week(), []));
    }
}

/// <summary>The calendar page: "New session" opens the same create dialog as a click on the grid.</summary>
public class CalendarNewSessionFlowTests : ConsentBunitTest
{
    private IRenderedComponent<Calendar> Arrange()
    {
        var server = new ScriptedServer()
            .OnJson("GET api/settings", new UserSettings())
            .OnJson("GET api/courses", Array.Empty<CourseDto>())
            .OnJson("GET api/sessions", Array.Empty<StudySession>());
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<INativeIcsIntake>(new NoNativeIcsIntake());
        Ctx.JSInterop.Setup<bool>("isNarrowViewport").SetResult(false);
        var cut = Render<Calendar>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".day-body")), ChainTimeout);
        return cut;
    }

    [Fact]
    public void The_new_session_button_opens_the_create_dialog()
    {
        var cut = Arrange();
        Assert.Empty(cut.FindAll("[role=dialog]"));

        cut.Find("button.cal-new-session").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=dialog]")));
        Assert.Equal("NewSession", cut.Find("#calendar-session-title").TextContent);
    }
}

public class NoteListItemTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    public void Dispose() => _ctx.Dispose();

    private IRenderedComponent<NoteListItem> Arrange(bool active, Action? onSelect = null, bool linked = false) =>
        _ctx.Render<NoteListItem>(p =>
        {
            p.Add(c => c.Title, new MarkupString("Backprop <mark>notes</mark>"))
             .Add(c => c.Preview, new MarkupString("First line"))
             .Add(c => c.CourseIcon, "📚")
             .Add(c => c.CourseCode, "ML1")
             .Add(c => c.CourseColor, "#3366cc")
             .Add(c => c.DateText, "2 Dec")
             .Add(c => c.Linked, linked)
             .Add(c => c.LinkedHint, "Linked to a session")
             .Add(c => c.Active, active);
            if (onSelect is not null) p.Add(c => c.OnSelect, onSelect);
        });

    [Fact]
    public void A_note_row_is_a_button_in_a_list_item_named_by_its_text()
    {
        var cut = Arrange(false);

        Assert.Equal("listitem", cut.Find("div").GetAttribute("role"));
        var button = cut.Find("button.note-row");
        Assert.Equal("button", button.GetAttribute("type"));
        Assert.Contains("Backprop notes", button.TextContent);
        Assert.Contains("ML1", button.TextContent);
        Assert.Contains("2 Dec", button.TextContent);
        Assert.Contains("First line", button.TextContent);
        Assert.Equal("notes", cut.Find("mark").TextContent);
    }

    [Fact]
    public void The_open_note_is_marked_with_aria_current()
    {
        Assert.Equal("true", Arrange(true).Find("button.note-row").GetAttribute("aria-current"));
        Assert.False(Arrange(false).Find("button.note-row").HasAttribute("aria-current"));
        Assert.Contains("note-row--active", Arrange(true).Find("button.note-row").ClassName);
    }

    [Fact]
    public void Activating_the_row_selects_the_note()
    {
        var selected = 0;
        var cut = Arrange(false, () => selected++);

        cut.Find("button.note-row").Click();

        Assert.Equal(1, selected);
    }

    [Fact]
    public void The_session_link_badge_has_a_text_for_screen_readers()
    {
        var badge = Arrange(false, linked: true).Find(".note-linked-badge");

        Assert.Equal("img", badge.GetAttribute("role"));
        Assert.Equal("Linked to a session", badge.GetAttribute("aria-label"));
        Assert.Empty(Arrange(false).FindAll(".note-linked-badge"));
    }
}

public class SetupCourseCardKeyboardTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    public void Dispose() => _ctx.Dispose();

    private static CourseDto Course() => new()
    {
        Id = 7,
        Name = "Algorithms",
        Code = "CS101",
        Ects = 6,
        Color = "#3366cc",
        Topics = ["Sorting", "Graphs"],
    };

    private IRenderedComponent<SetupCourseCard> Arrange(bool selected = false, bool completed = false,
        HashSet<string>? done = null, Action? onCard = null, Action<string>? onTopic = null) =>
        _ctx.Render<SetupCourseCard>(p =>
        {
            p.Add(c => c.Course, Course())
             .Add(c => c.Selected, selected)
             .Add(c => c.Completed, completed)
             .Add(c => c.CompletedTopics, done ?? [])
             .Add(c => c.TopicsProgressFormat, "{0}/{1}")
             .Add(c => c.TagPlaceholder, "Tag (optional)")
             .Add(c => c.TargetDateLabel, "Target date")
             .Add(c => c.ResourcesLabel, "Resources")
             .Add(c => c.StateNotSelectedText, "Not selected")
             .Add(c => c.StateActiveText, "Active")
             .Add(c => c.StateCompletedText, "Completed");
            if (onCard is not null) p.Add(c => c.OnCardClick, onCard);
            if (onTopic is not null) p.Add(c => c.OnTopicToggle, onTopic);
        });

    [Theory]
    [InlineData(false, false, "Not selected")]
    [InlineData(true, false, "Active")]
    [InlineData(false, true, "Completed")]
    public void The_card_button_names_the_course_and_its_state(bool selected, bool completed, string state)
    {
        var button = Arrange(selected, completed).Find("button.cc-select");

        Assert.Equal("button", button.GetAttribute("type"));
        Assert.Contains("Algorithms", button.TextContent);
        Assert.Contains("CS101", button.TextContent);
        Assert.Equal(state, button.QuerySelector(".visually-hidden")!.TextContent);
        // The emoji is decoration.
        Assert.Equal("true", button.QuerySelector(".cc-icon")!.GetAttribute("aria-hidden"));
    }

    [Fact]
    public void Activating_the_card_button_cycles_the_course_once()
    {
        var clicks = 0;
        var cut = Arrange(onCard: () => clicks++);

        cut.Find("button.cc-select").Click();

        Assert.Equal(1, clicks);
    }

    [Fact]
    public void The_card_itself_has_no_click_handler_of_its_own()
    {
        // The button is stretched over the card in CSS; a second handler on the div would run the
        // cycle twice for a click on the button.
        var cut = Arrange(selected: true);

        Assert.DoesNotContain(cut.Find("div.course-card").Attributes, a => a.Name.StartsWith("blazor:onclick"));
    }

    [Fact]
    public void Topic_pills_are_toggle_buttons_that_expose_whether_they_are_done()
    {
        var cut = Arrange(selected: true, done: ["Graphs"]);

        var pills = cut.FindAll("button.topic-pill");
        Assert.Equal(2, pills.Count);
        var sorting = pills.Single(p => p.TextContent.Contains("Sorting"));
        var graphs = pills.Single(p => p.TextContent.Contains("Graphs"));
        Assert.Equal("false", sorting.GetAttribute("aria-pressed"));
        Assert.Equal("true", graphs.GetAttribute("aria-pressed"));
        Assert.Equal("button", graphs.GetAttribute("type"));
        // The check mark is drawn, not spoken: the name is the topic.
        Assert.Equal("true", graphs.QuerySelector("span")!.GetAttribute("aria-hidden"));
    }

    [Fact]
    public void Activating_a_topic_toggles_that_topic_only()
    {
        var toggled = new List<string>();
        var cardClicks = 0;
        var cut = Arrange(selected: true, onTopic: toggled.Add, onCard: () => cardClicks++);

        cut.FindAll("button.topic-pill").Single(p => p.TextContent.Contains("Sorting")).Click();

        Assert.Equal(["Sorting"], toggled);
        Assert.Equal(0, cardClicks);
    }

    [Fact]
    public void An_inactive_card_shows_its_topics_as_plain_text()
    {
        var cut = Arrange();

        Assert.Empty(cut.FindAll("button.topic-pill"));
        Assert.Equal(2, cut.FindAll("span.topic-pill").Count);
    }

    [Fact]
    public void The_date_and_tag_fields_have_a_name_of_their_own()
    {
        var cut = Arrange(selected: true);

        Assert.Equal("Target date", cut.Find("input[type=date]").GetAttribute("aria-label"));
        Assert.Equal("Tag (optional)", cut.Find("input[type=text]").GetAttribute("aria-label"));
    }

    [Fact]
    public void The_resources_button_keeps_its_name()
    {
        Assert.Equal("Resources", Arrange().Find("button.cc-resources-btn").GetAttribute("aria-label"));
    }
}

public class SetupMotivationalStyleCardTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    public void Dispose() => _ctx.Dispose();

    private IRenderedComponent<SetupMotivationalStyleCard> Arrange(string selected, Action<string>? onSelected = null) =>
        _ctx.Render<SetupMotivationalStyleCard>(p =>
        {
            p.Add(c => c.Label, "Motivational style").Add(c => c.SelectedKey, selected);
            if (onSelected is not null) p.Add(c => c.OnStyleSelected, onSelected);
        });

    [Fact]
    public void The_choice_is_a_radio_group_named_by_its_label()
    {
        var cut = Arrange("zen");

        var group = cut.Find("[role=radiogroup]");
        var label = cut.Find(".ss-label");
        Assert.Equal(label.Id, group.GetAttribute("aria-labelledby"));
        Assert.Equal(4, cut.FindAll("input[type=radio]").Count);
    }

    [Fact]
    public void The_options_share_one_group_and_the_selected_one_is_checked()
    {
        var radios = Arrange("zen").FindAll("input[type=radio]");

        Assert.Single(radios.Select(r => r.GetAttribute("name")).Distinct());
        var checkedOnes = radios.Where(r => r.HasAttribute("checked")).ToList();
        Assert.Single(checkedOnes);
        Assert.Equal("zen", checkedOnes[0].GetAttribute("value"));
    }

    [Fact]
    public void Each_option_is_named_by_its_title_and_described_by_its_text()
    {
        var cut = Arrange("zen");

        var radio = cut.Find("input[value=hype]");
        Assert.Equal("Hype", cut.Find("#" + radio.GetAttribute("aria-labelledby")).TextContent);
        Assert.StartsWith("Energy", cut.Find("#" + radio.GetAttribute("aria-describedby")).TextContent);
        // The card is the radio's label, so a tap anywhere on it chooses it.
        Assert.NotNull(radio.Closest("label.style-card"));
    }

    [Fact]
    public void Choosing_an_option_reports_its_key()
    {
        string? chosen = null;
        var cut = Arrange("zen", k => chosen = k);

        cut.Find("input[value=intense]").Change("intense");

        Assert.Equal("intense", chosen);
    }
}

public class DashboardCourseDonutCardLinkTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    public void Dispose() => _ctx.Dispose();

    private IRenderedComponent<DashboardCourseDonutCard> Arrange() =>
        _ctx.Render<DashboardCourseDonutCard>(p => p
            .Add(c => c.Label, "Course focus")
            .Add(c => c.Slices, [new("Math", "#3366cc", 6, 60), new("Physics", "#cc6633", 4, 40)])
            .Add(c => c.Gradient, "conic-gradient(#3366cc 0 60%, #cc6633 60% 100%)")
            .Add(c => c.TotalHours, 10)
            .Add(c => c.StatsLinkHint, "Open statistics"));

    [Fact]
    public void The_legend_rows_are_links_to_the_stats_page_named_by_course_and_share()
    {
        var links = Arrange().FindAll("a.donut-legend-row");

        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Equal("/auswertung", l.GetAttribute("href")));
        Assert.Contains("Math", links[0].TextContent);
        Assert.Contains("60%", links[0].TextContent);
    }

    [Fact]
    public void The_ring_is_the_same_link_for_the_pointer_and_hidden_from_keyboard_and_screen_readers()
    {
        var ring = Arrange().Find("a.donut-chart");

        Assert.Equal("/auswertung", ring.GetAttribute("href"));
        Assert.Equal("-1", ring.GetAttribute("tabindex"));
        Assert.Equal("true", ring.GetAttribute("aria-hidden"));
    }
}
