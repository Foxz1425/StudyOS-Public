// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.AspNetCore.Components;
using StudyLife.Client.Components.Dashboard;

namespace StudyLife.Client.Tests;

/// <summary>
/// The quota tile shows STUDIED hours only: planned time is its own line and never part of the
/// big number, and "still need" is the distance to the minimum (owner decision 2026-11-29).
/// </summary>
public class QuotaCardTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    private static DashboardQuotaCard.QuotaCardData Data(bool warning, string planned, MarkupString? hint) => new(
        "card-quota-week", "This week", "14h", "/ 25 – 30 h", warning, 40, 72,
        "0h", "25–30 h", hint, planned);

    private IRenderedComponent<DashboardQuotaCard> Render(DashboardQuotaCard.QuotaCardData data) =>
        _ctx.Render<DashboardQuotaCard>(p => p
            .Add(c => c.Data, data)
            .Add(c => c.OnTrackText, "On track")
            .Add(c => c.BelowTargetText, "Below target")
            .Add(c => c.PlanNowLinkText, "Plan now"));

    [Fact]
    public void The_big_number_is_the_studied_hours_and_planned_time_is_a_separate_line()
    {
        var cut = Render(Data(true, "3h planned – not counted yet", new MarkupString("Still need <strong>11h</strong> to reach the weekly minimum.")));

        Assert.Equal("14h", cut.Find(".stat-val").TextContent.Trim());
        Assert.Contains("3h planned", cut.Find(".quota-planned-note").TextContent);
        Assert.DoesNotContain("17h", cut.Markup); // studied + planned is never shown as one number
    }

    [Fact]
    public void Below_the_minimum_the_card_warns_and_names_what_is_still_needed()
    {
        var cut = Render(Data(true, "", new MarkupString("Still need <strong>11h</strong> to reach the weekly minimum.")));

        Assert.Contains("Below target", cut.Find(".quota-badge").TextContent);
        Assert.Contains("11h", cut.Find(".quota-hint").TextContent);
    }

    [Fact]
    public void At_the_minimum_the_card_is_on_track_without_a_hint()
    {
        var cut = Render(Data(false, "", null));

        Assert.Contains("On track", cut.Find(".quota-badge").TextContent);
        Assert.Empty(cut.FindAll(".quota-hint"));
        Assert.Empty(cut.FindAll(".quota-planned-note"));
    }
}
