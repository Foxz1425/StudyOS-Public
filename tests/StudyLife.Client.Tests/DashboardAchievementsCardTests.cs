// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using StudyLife.Client.Components.Dashboard;

namespace StudyLife.Client.Tests;

/// <summary>An achievement's progress is shown against its goal and never beyond it: "4/2" read as
/// a bug, the tier is simply reached.</summary>
public class DashboardAchievementsCardTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    [Theory]
    [InlineData(1, 2, 1)]
    [InlineData(2, 2, 2)]
    [InlineData(4, 2, 2)]
    [InlineData(-1, 2, 0)]
    public void Progress_is_clamped_to_the_goal(double current, double threshold, double expected)
    {
        var achievement = new DashboardAchievementsCard.Achievement("🎯", "name", current >= threshold, current, threshold);

        Assert.Equal(expected, achievement.Progress);
        Assert.Equal(current, achievement.Current); // the true value stays available
    }

    [Fact]
    public void The_badge_tooltip_never_shows_more_than_the_goal()
    {
        var cut = _ctx.Render<DashboardAchievementsCard>(p => p
            .Add(c => c.Achievements, new List<DashboardAchievementsCard.Achievement>
            {
                new("🎯", "2 courses in one week", true, 4, 2),
                new("⏱", "100 hours", false, 40, 100),
            }));

        var titles = cut.FindAll(".achievement-badge").Select(b => b.GetAttribute("title")).ToList();

        Assert.Equal(["2 courses in one week: 2/2", "100 hours: 40/100"], titles);
    }
}
