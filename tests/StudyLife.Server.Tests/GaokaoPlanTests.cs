// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Gaokao;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>The embedded seed contract from PROJECT_MASTER.md §3/§4: six subjects, five phases,
/// 13 weeks, 78 goals, 19 catalogue folders, 1800/1200 minutes, 600/323, no fabricated history.</summary>
public class GaokaoSeedValidatorTests
{
    [Fact]
    public void The_embedded_seed_has_no_validation_errors()
    {
        var issues = GaokaoSeedValidator.Validate(GaokaoSeedStore.LoadSeed());

        Assert.DoesNotContain(issues, i => i.Severity == "error");
    }

    [Fact]
    public void The_summary_matches_the_agreed_counts()
    {
        var summary = GaokaoSeedValidator.BuildSummary(GaokaoSeedStore.LoadSeed());

        Assert.Equal(6, summary.Subjects);
        Assert.Equal(5, summary.Phases);
        Assert.Equal(13, summary.Weeks);
        Assert.Equal(78, summary.Goals);
        Assert.Equal(19, summary.CurriculumItems);
        Assert.Equal(2, summary.TimetableTemplates);
        Assert.Equal(18, summary.TimetableSlots);
        Assert.Equal(45, summary.SessionTemplates);
        Assert.Equal(1800, summary.StandardWeeklyMinutes);
        Assert.Equal(1200, summary.LowLoadWeeklyMinutes);
        Assert.Equal(620, summary.TargetScore);
        Assert.Equal(378, summary.ReferenceTotalScore);
        Assert.Equal(6, summary.CourseNames.Count);
    }

    [Fact]
    public void The_seed_hash_is_stable_across_reads()
        => Assert.Equal(GaokaoSeedStore.SeedHash(), GaokaoSeedStore.SeedHash());

    [Fact]
    public void A_missing_subject_is_rejected()
    {
        var seed = GaokaoSeedStore.LoadSeed();
        seed.Subjects.RemoveAt(0);

        var issues = GaokaoSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "subjects.count");
    }

    [Fact]
    public void Wrong_weekly_minutes_are_rejected()
    {
        var seed = GaokaoSeedStore.LoadSeed();
        seed.Schedule.StandardWeeklyMinutes = 1000;

        var issues = GaokaoSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "schedule.standard");
    }

    [Fact]
    public void Fabricated_actual_records_are_rejected()
    {
        var seed = GaokaoSeedStore.LoadSeed();
        seed.ActualRecords.ConfirmedSessions.Add(new object());

        var issues = GaokaoSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "actual_records");
    }

    [Fact]
    public void A_goal_marked_as_completed_is_rejected()
    {
        var seed = GaokaoSeedStore.LoadSeed();
        seed.FirstRoundWeeks[0].Goals[0].Mastery = "L2";

        var issues = GaokaoSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "goal.mastery");
    }

    [Fact]
    public void A_gap_between_phases_is_rejected()
    {
        var seed = GaokaoSeedStore.LoadSeed();
        seed.Phases[1].Start = "2027-01-20";

        var issues = GaokaoSeedValidator.Validate(seed);

        Assert.Contains(issues, i => i.Severity == "error" && i.Code == "phase.contiguous");
    }
}

/// <summary>Import flow against the real HTTP stack: preview, transactional apply, idempotent
/// re-import, and the preservation rules (no fabricated completion, no duplicated tasks).
/// One pristine factory per test: the fresh-database precondition ("GET is 204 before the first
/// import") and the exact row counts would otherwise depend on the order the tests in this class
/// run in.</summary>
public class StudyPlanEndpointTests
{
    private static async Task<HttpClient> AuthedClientAsync(CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, "Plan user", new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);
        return client;
    }

    [Fact]
    public async Task Preview_then_apply_creates_the_plan_and_reimport_is_a_noop()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);

        var before = await client.GetAsync("/api/studyplan");
        Assert.Equal(HttpStatusCode.NoContent, before.StatusCode);

        var previewResponse = await client.PostAsJsonAsync("/api/studyplan/import/preview", new { });
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = (await previewResponse.Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        Assert.True(preview.CanApply);
        Assert.False(preview.AlreadyApplied);
        Assert.DoesNotContain(preview.Issues, i => i.Severity == "error");
        Assert.Equal(78, preview.Summary.Goals);

        var applyResponse = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash, AllowReplace = false });
        Assert.Equal(HttpStatusCode.OK, applyResponse.StatusCode);
        var applied = (await applyResponse.Content.ReadFromJsonAsync<PlanImportResultDto>())!;
        Assert.Equal("applied", applied.Status);
        Assert.True(applied.PlanProfileId > 0);

        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        Assert.Equal(6, overview.Subjects.Count);
        Assert.Equal(5, overview.Phases.Count);
        Assert.Equal(13, overview.Weeks.Count);
        Assert.Equal(78, overview.Weeks.Sum(w => w.Goals.Count));
        Assert.Equal(19, overview.Curriculum.Count);
        // Fixed seven-period school day runs on all seven weekdays; V4 tables remain history.
        Assert.Equal(7, overview.Timetables.Count);
        Assert.All(overview.Timetables, t => Assert.Equal(350, t.StandardMinutes));
        Assert.Equal(2, overview.HistoricalTimetables.Count);
        Assert.NotNull(overview.Import);
        Assert.Equal("applied", overview.Import!.Status);
        Assert.Equal(620, overview.TargetScore);
        Assert.Equal(378, overview.ReferenceTotalScore);
        Assert.True(overview.ScheduleIsTemplateOnly);
        Assert.Contains(overview.ExamResults, e => e.Source == "reference_2026_09");
        Assert.Contains(overview.LegacyRules, r => r.Contains("不等于已完成"));
        // Fixed seven-period rules in force, not the V4 chapter rules or V5 old window.
        Assert.Contains(overview.Rules, r => r.Contains("10:00") && r.Contains("18:00"));
        Assert.Contains(overview.Rules, r => r.Contains("350") && r.Contains("2450"));

        var again = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash, AllowReplace = false });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var noop = (await again.Content.ReadFromJsonAsync<PlanImportResultDto>())!;
        Assert.Equal("noop", noop.Status);
        Assert.True(noop.NoOp);

        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(6, await db.CustomCourses.CountAsync());
            Assert.Equal(78, await db.PlanGoals.CountAsync());
            Assert.Equal(19, await db.PlanCurriculumItems.CountAsync());
            Assert.Equal(45, await db.SessionTemplates.CountAsync(t => t.Name.StartsWith("备考·")));
            Assert.Equal(7, await db.ExamResults.CountAsync());
            Assert.Equal(6, await db.CourseGoals.CountAsync());
            Assert.Equal(0, await db.Sessions.CountAsync());
            var settings = await db.Settings.AsNoTracking().FirstAsync();
            Assert.NotNull(settings.ActiveStudyProgramId);
            Assert.Equal("100001,100002,100003,100004,100005,100006", settings.SelectedCourseIds);
            Assert.Equal(20, settings.WeeklyGoalMinHours);
            Assert.Equal(30, settings.WeeklyGoalMaxHours);
        });
    }

    [Fact]
    public async Task Mastery_requires_independent_evidence_and_never_writes_planned_completion()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await EnsureImportedAsync(client);
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var math = overview.Subjects.Single(s => s.Name == "数学");

        var withoutEvidence = await client.PutAsJsonAsync("/api/studyplan/mastery", new UpdateMasteryRequestDto
        {
            CourseId = math.CourseId,
            Topic = "集合",
            Level = "L2",
        });
        Assert.Equal(HttpStatusCode.BadRequest, withoutEvidence.StatusCode);

        var withEvidence = await client.PutAsJsonAsync("/api/studyplan/mastery", new UpdateMasteryRequestDto
        {
            CourseId = math.CourseId,
            Topic = "集合",
            Level = "L2",
            Evidence = "独立完成 10 题，正确 8 题",
            CorrectCount = 8,
            TotalCount = 10,
        });
        Assert.Equal(HttpStatusCode.OK, withEvidence.StatusCode);
        var record = (await withEvidence.Content.ReadFromJsonAsync<MasteryRecordDto>())!;
        Assert.Equal("L2", record.Level);
        Assert.Equal(8, record.CorrectCount);

        // The weekly goal is still "planned": an assessment record must not silently mark it done.
        await factory.WithDbAsync(async db =>
        {
            Assert.All(await db.PlanGoals.ToListAsync(), g => Assert.Equal("planned", g.Status));
            Assert.Equal(0, await db.Sessions.CountAsync());
            Assert.Equal(1, await db.MasteryRecords.CountAsync());
        });
    }

    [Fact]
    public async Task An_exam_result_stores_raw_and_scaled_scores_separately()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await AuthedClientAsync(factory);
        await EnsureImportedAsync(client);
        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var chemistry = overview.Subjects.Single(s => s.Name == "化学");

        var response = await client.PostAsJsonAsync("/api/studyplan/exams", new CreateExamResultRequestDto
        {
            CourseId = chemistry.CourseId,
            Name = "12 月月考",
            ExamDate = new DateTime(2026, 12, 18),
            RawScore = 61,
            ScaledScore = 72,
            Rank = 120,
            PaperDifficulty = "中等",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<ExamResultDto>())!;
        Assert.Equal(61, dto.RawScore);
        Assert.Equal(72, dto.ScaledScore);
        Assert.Equal(120, dto.Rank);
    }

    private static async Task EnsureImportedAsync(HttpClient client)
    {
        var current = await client.GetAsync("/api/studyplan");
        if (current.StatusCode != HttpStatusCode.NoContent) return;
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
    }
}
