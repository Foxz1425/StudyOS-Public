// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components.Setup;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>
/// Setup switches: the text next to a switch is part of its label, so a tap on the text toggles it
/// (it used to be only the switch itself) and a screen reader names the switch by that text.
/// </summary>
public class SetupToggleRowTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "StudyLife.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }

    [Fact]
    public void The_switch_and_its_text_are_one_label()
    {
        var cut = _ctx.Render<SetupToggleRow>(p => p.Add(c => c.Label, "Session reminders").Add(c => c.Checked, true));

        var label = cut.Find("label.toggle-row");
        Assert.Contains("Session reminders", label.TextContent);
        var input = label.QuerySelector("input[type=checkbox][role=switch]");
        Assert.NotNull(input);
        Assert.True(input!.HasAttribute("checked"));
    }

    [Fact]
    public void Changing_the_switch_reports_the_new_value()
    {
        bool? reported = null;
        var cut = _ctx.Render<SetupToggleRow>(p => p
            .Add(c => c.Label, "Weekly report")
            .Add(c => c.Checked, false)
            .Add(c => c.CheckedChanged, (bool v) => reported = v));

        cut.Find("input").Change(true);

        Assert.True(reported);
    }

    [Fact]
    public void A_disabled_switch_stays_disabled()
    {
        var cut = _ctx.Render<SetupToggleRow>(p => p.Add(c => c.Label, "x").Add(c => c.Disabled, true));

        Assert.True(cut.Find("input").HasAttribute("disabled"));
    }

    [Fact]
    public void Every_notification_category_is_a_labelled_switch()
    {
        var cut = _ctx.Render<SetupNotificationTogglesCard>(p => p
            .Add(c => c.SessionRemindersLabel, "Session reminders")
            .Add(c => c.MonthlyReportLabel, "Monthly report"));

        var rows = cut.FindAll(".toggle-row");
        Assert.Equal(14, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal("label", row.TagName.ToLowerInvariant());
            Assert.NotNull(row.QuerySelector("input[role=switch]"));
        });
        Assert.Contains("Session reminders", rows[0].TextContent);
    }

    [Fact]
    public void The_hidden_checkbox_stays_focusable()
    {
        // display:none would take the switch out of the keyboard order and the accessibility tree.
        var css = RepoFile("src", "StudyLife.Client", "wwwroot", "css", "setup.css");
        var rule = System.Text.RegularExpressions.Regex.Match(css, @"\.toggle input\s*\{([^}]*)\}");

        Assert.True(rule.Success);
        Assert.DoesNotContain("display: none", rule.Groups[1].Value);
        Assert.Contains(".toggle input:focus-visible + .toggle-track", css);
    }
}

/// <summary>The invite card has nothing to offer on an installation that is closed for registration
/// (it rejects invite links), so it stays away there and does not even load the invites.</summary>
public class SetupInvitesCardRegistrationModeTests : ConsentBunitTest
{
    private ScriptedServer Prepare()
    {
        var server = new ScriptedServer().OnJson("GET api/auth/invites", Array.Empty<InviteListItemDto>());
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<IServerLinks>(new HttpServerLinks(new HttpClient { BaseAddress = new Uri("https://studylife.test/") }));
        return server;
    }

    [Fact]
    public void A_closed_installation_shows_no_invite_card_and_asks_for_no_invites()
    {
        var server = Prepare();

        var cut = Render<SetupInvitesCard>(p => p.Add(c => c.RegistrationMode, RegistrationModes.Closed));

        Assert.Empty(cut.FindAll(".setup-section"));
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData(RegistrationModes.Invite)]
    [InlineData(RegistrationModes.Open)]
    public void Other_modes_keep_the_card(string mode)
    {
        var server = Prepare();

        var cut = Render<SetupInvitesCard>(p => p.Add(c => c.RegistrationMode, mode));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".setup-section")), ChainTimeout);
        cut.WaitForAssertion(() => Assert.Equal(1, server.Count("GET api/auth/invites")), ChainTimeout);
    }

    [Fact]
    public void A_server_that_does_not_report_a_mode_keeps_the_card()
    {
        Prepare();

        var cut = Render<SetupInvitesCard>(); // default = today's behavior

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".setup-section")), ChainTimeout);
    }
}
