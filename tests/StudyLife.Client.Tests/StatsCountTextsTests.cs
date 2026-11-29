// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Bunit;
using StudyLife.Client.Components.Stats;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>
/// Stats texts that named a count or a course: "30 Sessions" (capital S, hard-wired English plural)
/// on the By-course card, and a course name that the drill-down heading title-cased
/// ("Analysis And Algebra" for "Analysis and Algebra").
/// </summary>
[Collection(LocalDateStateCollection.Name)]
public class StatsCountTextsTests : IDisposable
{
    private const string SessionFormat = "one={0} session|other={0} sessions";
    private readonly BunitContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "StudyLife.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }

    private static StatsCourseListCard.CourseStatRow Row(int sessions) =>
        new(new CourseDto { Name = "Algorithms", Color = "#6c8cff", Icon = "A", Ects = 5 }, 12.5, sessions, false, null, null, null, 50);

    [Theory]
    [InlineData(1, "1 session")]
    [InlineData(30, "30 sessions")]
    public void The_by_course_card_counts_sessions_with_the_plural_text(int sessions, string expected)
    {
        var cut = _ctx.Render<StatsCourseListCard>(p => p
            .Add(c => c.Rows, [Row(sessions)])
            .Add(c => c.SessionCountFormat, SessionFormat));

        Assert.Contains(expected, cut.Find(".csr-meta").TextContent);
        Assert.DoesNotContain("Session", cut.Find(".csr-meta").TextContent);
    }

    [Fact]
    public void The_course_drilldown_heading_keeps_the_name_as_entered_and_is_not_title_cased()
    {
        var slice = new StatsCourseDonutCard.DonutSlice("Analysis and Algebra", "#6c8cff", 10, 100, 3, [], []);
        var cut = _ctx.Render<StatsCourseDonutCard>(p => p
            .Add(c => c.Slices, [slice])
            .Add(c => c.SessionCountFormat, SessionFormat));
        cut.Find(".donut-legend-row").Click();

        Assert.Equal("Analysis and Algebra", cut.Find(".heatmap-detail-title").TextContent.Trim());
        Assert.Empty(cut.FindAll(".heatmap-detail-date"));

        // ...and the class it uses does not capitalise (the date class does, on purpose).
        var css = RepoFile("src", "StudyLife.Client", "wwwroot", "css", "stats.css");
        var title = Regex.Match(css, @"\.heatmap-detail-title\s*\{([^}]*)\}");
        Assert.True(title.Success);
        Assert.DoesNotContain("text-transform", title.Groups[1].Value);
    }
}
