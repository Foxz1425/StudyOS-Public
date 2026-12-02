// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components.Calendar;
using StudyLife.Client.Models;
using Toolbelt.Blazor.Extensions.DependencyInjection;

namespace StudyLife.Client.Tests;

/// <summary>The calendar block spans exactly its session and shows completed sessions as done.
/// Texts render as their keys (see AiConsentFixtures.Register).</summary>
public class CalendarSessionBlockTests : ConsentBunitTest
{
    private sealed class FixedClock(DateTime local) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(local, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static readonly DateTime Start = new(2026, 11, 15, 13, 0, 0);

    private IRenderedComponent<CalendarSessionBlock> Arrange(int minutes, bool completed, DateTime now, string? topic = "Backprop", Action? onClick = null)
    {
        Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddI18nText();
        var session = new StudySession
        {
            CourseName = "Math",
            Topic = topic,
            StartTime = Start,
            EndTime = Start.AddMinutes(minutes),
            IsCompleted = completed,
        };
        Services.AddSingleton<TimeProvider>(new FixedClock(now));
        var cut = Render<CalendarSessionBlock>(p =>
        {
            p.Add(c => c.Session, session);
            if (onClick is not null) p.Add(c => c.OnClick, onClick);
        });
        cut.WaitForElement(".cal-session");
        return cut;
    }

    [Fact]
    public void An_openable_block_is_a_real_button_named_by_course_topic_and_time()
    {
        var cut = Arrange(90, false, Start.AddHours(-1), onClick: () => { });

        var button = cut.Find("button.cal-session");
        Assert.Equal("button", button.TagName.ToLowerInvariant());
        Assert.Equal("button", button.GetAttribute("type"));
        Assert.Equal("Math · Backprop · 13:00", button.GetAttribute("aria-label"));
    }

    [Theory]
    [InlineData(true, 20, "Math · Backprop · 13:00 · AriaSessionDone")]
    [InlineData(false, 20, "Math · Backprop · 13:00 · AriaSessionNotCompleted")]
    [InlineData(false, -10, "Math · Backprop · 13:00")]
    public void The_name_ends_with_the_state_of_the_session(bool completed, int minutesAfterStart, string expected)
    {
        var cut = Arrange(15, completed, Start.AddMinutes(minutesAfterStart), onClick: () => { });

        Assert.Equal(expected, cut.Find("button.cal-session").GetAttribute("aria-label"));
    }

    [Fact]
    public void A_running_session_says_so_in_its_name()
    {
        var cut = Arrange(60, false, Start.AddMinutes(10), onClick: () => { });

        Assert.EndsWith("AriaSessionRunning", cut.Find("button.cal-session").GetAttribute("aria-label"));
    }

    [Fact]
    public void Activating_the_button_runs_the_action_once()
    {
        // A native button turns Enter and Space into this same click event, so the one handler
        // covers pointer and keyboard (no key handler to keep in step).
        var clicks = 0;
        var cut = Arrange(90, false, Start.AddHours(-1), onClick: () => clicks++);

        cut.Find("button.cal-session").Click();

        Assert.Equal(1, clicks);
    }

    [Fact]
    public void Without_an_action_the_block_is_not_offered_as_a_button()
    {
        var cut = Arrange(90, false, Start.AddHours(-1));

        Assert.Empty(cut.FindAll("button.cal-session"));
        Assert.NotNull(cut.Find("div.cal-session"));
    }

    [Fact]
    public void A_15_minute_session_is_15px_high_and_compact()
    {
        var cut = Arrange(15, false, Start.AddHours(-1));

        var block = cut.Find(".cal-session");
        Assert.Contains("height:15px", block.GetAttribute("style"));
        Assert.Contains("cal-session-compact", block.ClassName);
        Assert.Empty(cut.FindAll(".cs-topic"));
        Assert.Contains("Math", cut.Find(".cs-name").TextContent);
        Assert.Contains("Backprop", block.GetAttribute("title"));
    }

    [Fact]
    public void A_90_minute_session_keeps_the_full_layout()
    {
        var cut = Arrange(90, false, Start.AddHours(-1));

        var block = cut.Find(".cal-session");
        Assert.Contains("height:90px", block.GetAttribute("style"));
        Assert.DoesNotContain("cal-session-compact", block.ClassName);
        Assert.Equal("Backprop", cut.Find(".cs-topic").TextContent);
    }

    [Fact]
    public void A_completed_session_is_marked_done_with_an_accessible_text()
    {
        var cut = Arrange(15, true, Start.AddMinutes(20));

        Assert.Contains("is-done", cut.Find(".cal-session").ClassName);
        Assert.Equal("AriaSessionDone", cut.Find(".cs-done-mark").GetAttribute("aria-label"));
    }

    [Fact]
    public void An_unfinished_past_session_is_muted_without_the_done_mark()
    {
        var cut = Arrange(15, false, Start.AddMinutes(20));

        Assert.Contains("is-past", cut.Find(".cal-session").ClassName);
        Assert.Empty(cut.FindAll(".cs-done-mark"));
    }

    [Fact]
    public void The_block_takes_its_surface_and_text_from_the_shared_tint_rule()
    {
        // Course colours are user data: the block only sets --c and on-tint (shared.css) decides the
        // surface and text colour. tools/check-contrast.py proves the ratios for any course colour.
        var cut = Arrange(90, false, Start.AddHours(-1));

        var block = cut.Find(".cal-session");
        Assert.Contains("on-tint", block.ClassName);
        Assert.Contains("--c:", block.GetAttribute("style"));
        Assert.DoesNotContain("color:", block.GetAttribute("style")!.Replace("--c:", ""));
    }

    [Fact]
    public void A_running_session_gets_the_now_accent()
    {
        var cut = Arrange(60, false, Start.AddMinutes(10));

        Assert.Contains("is-running", cut.Find(".cal-session").ClassName);
    }
}
