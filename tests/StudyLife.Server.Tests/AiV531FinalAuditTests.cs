// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Encodings.Web;
using System.Text.Json;
using StudyLife.Server.Gaokao;

namespace StudyLife.Server.Tests;

/// <summary>
/// Independent final-integration checks for problems found while merging the timetable and the AI
/// teaching core: the day capacity the model is shown must be the capacity the deterministic
/// validator enforces, a fenced teaching example must survive the user-facing cleaner, and a
/// missing score must be labelled missing rather than presented as a real 0.
/// </summary>
public class AiV531FinalAuditTests
{
    private static AiPlanSlot Slot(DateTime day, int startHour, int minutes, bool completed) => new(
        1, "", "math", "数学", "数学", "集合的运算",
        day.AddHours(startHour), day.AddHours(startHour).AddMinutes(minutes), minutes,
        completed, completed, false, completed ? minutes : null, null, null, null,
        "", "", "", "independent_practice", "", "", false, null, false, "");

    /// <summary>A finished task still consumed study time: the model must see the same remaining
    /// capacity the validator enforces (before, a 120-minute completed task left "120 free" and the
    /// validator then rejected the very proposal that the context had invited).</summary>
    [Fact]
    public void Completed_tasks_count_against_the_day_budget()
    {
        var day = new DateTime(2026, 12, 4);
        var view = new AiPlanDay(
            day, "", 240,
            [Slot(day, 15, 120, completed: true), Slot(day, 18, 60, completed: false)]);

        Assert.Equal(180, view.PlannedMinutes);
        Assert.Equal(120, view.CompletedMinutes);
        Assert.Equal(60, view.RemainingMinutes);
    }

    /// <summary>The cleaner removes a JSON dump but never a legitimate fenced teaching example.</summary>
    [Fact]
    public void Fenced_teaching_content_is_kept_and_only_json_fences_are_removed()
    {
        var json = AiUserFacingText.Clean("先复习。\n```json\n{\"a\":1}\n```");
        Assert.Equal("先复习。", json.Trim());

        var lesson = AiUserFacingText.Clean(
            "看这个例句：\n```text\nShe has lived here since 2020.\n```\n注意 since 后面接时间点。");
        Assert.Contains("She has lived here since 2020.", lesson);
        Assert.Contains("注意 since 后面接时间点。", lesson);

        var formula = AiUserFacingText.Clean("```math\nx^2 + y^2 = r^2\n```");
        Assert.Contains("x^2 + y^2 = r^2", formula);
    }

    /// <summary>An account without a plan or exam rows must say so instead of showing six zero
    /// scores as if they were results.</summary>
    [Fact]
    public async Task Missing_scores_are_labelled_missing_not_zero()
    {
        using var factory = new CustomWebApplicationFactory();
        var json = await factory.WithDbAsync(async db =>
        {
            var snapshot = await AiLearnerSnapshot.LoadAsync(db, 987654);
            return JsonSerializer.Serialize(new
            {
                scores = snapshot.BuildScoreSemantics(),
                subjects = snapshot.BuildSubjectScores(),
            }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        });

        Assert.Contains("历史参考状态", json);
        Assert.Contains("不是 0 分", json);
        Assert.Contains("\"subjects\":[]", json);
        Assert.DoesNotContain("\"历史参考\":0", json);
    }
}
