// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>
/// The StudyOS plan block of the personal data export: present, free of secrets, and restorable
/// through the JSON import (plan, mastery, exams, lesson progress and the AI change log).
/// </summary>
public class StudyPlanBackupTests
{
    private static async Task<HttpClient> NewUserClientAsync(CustomWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var token = await PasskeyHttp.RegisterAsync(factory, client, "Plan backup user", new FakePasskey());
        client.DefaultRequestHeaders.Add("X-Session-Token", token);
        return client;
    }

    private static async Task ImportPlanAsync(HttpClient client)
    {
        var preview = (await (await client.PostAsJsonAsync("/api/studyplan/import/preview", new { }))
            .Content.ReadFromJsonAsync<PlanImportPreviewDto>())!;
        var applied = await client.PostAsJsonAsync("/api/studyplan/import/apply",
            new PlanImportApplyRequestDto { SeedHash = preview.SeedHash });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
    }

    [Fact]
    public async Task The_export_carries_the_plan_but_never_the_ai_key()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);
        await ImportPlanAsync(client);

        // Save a key through the real endpoint - it is encrypted server-side and must not appear
        // in the export in any form (neither the plaintext nor the stored ciphertext column).
        var save = await client.PutAsJsonAsync("/api/ai/settings", new AiSettingsUpdateDto
        {
            BaseUrl = "https://api.example.com/v1",
            Model = "m",
            ApiKey = "unit-test-only-api-key-1234",
            TimeoutSeconds = 30,
            Enabled = false,
            ConsentGiven = true,
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);

        var json = await client.GetStringAsync("/api/backup/export");
        Assert.DoesNotContain("unit-test-only-api-key-1234", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ProtectedApiKey", json, StringComparison.Ordinal);

        var document = JsonNode.Parse(json)!;
        Assert.Equal(6, document["studyPlan"]!["subjects"]!.AsArray().Count);
        Assert.Equal(13, document["studyPlan"]!["weeks"]!.AsArray().Count);
        Assert.Equal(78, document["studyPlan"]!["goals"]!.AsArray().Count);
        Assert.Equal(19, document["studyPlan"]!["curriculumItems"]!.AsArray().Count);
        Assert.Equal(7, document["studyPlan"]!["examResults"]!.AsArray().Count);
        Assert.Equal("https://api.example.com/v1", (string?)document["account"]!["aiProvider"]!["baseUrl"]);
        Assert.True((bool)document["account"]!["aiProvider"]!["hasApiKey"]!);
    }

    [Fact]
    public async Task Plan_progress_and_the_ai_change_log_round_trip_through_the_backup_file()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);
        await ImportPlanAsync(client);

        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var math = overview.Subjects.Single(s => s.Name == "数学");
        var chemistry = overview.Subjects.Single(s => s.Name == "化学");

        var mastery = await client.PutAsJsonAsync("/api/studyplan/mastery", new UpdateMasteryRequestDto
        {
            CourseId = math.CourseId,
            Topic = "集合",
            Level = "L2",
            Evidence = "独立完成 10 题，正确 8 题",
            CorrectCount = 8,
            TotalCount = 10,
        });
        Assert.Equal(HttpStatusCode.OK, mastery.StatusCode);

        var exam = await client.PostAsJsonAsync("/api/studyplan/exams", new CreateExamResultRequestDto
        {
            CourseId = chemistry.CourseId,
            Name = "12 月月考",
            ExamDate = new DateTime(2026, 12, 18),
            RawScore = 61,
            ScaledScore = 72,
            Rank = 120,
        });
        Assert.Equal(HttpStatusCode.OK, exam.StatusCode);

        var progress = await client.PutAsJsonAsync("/api/studyplan/lesson-progress", new UpdateLessonProgressRequestDto
        {
            CourseId = math.CourseId,
            ResourceTitle = "集合精讲",
            PositionSeconds = 600,
            TotalSeconds = 5400,
        });
        Assert.Equal(HttpStatusCode.NoContent, progress.StatusCode);

        // An applied AI change set whose session is linked only through the string group id
        // "ai-{changeSetId}" - the import has to re-point it after the ids change.
        var userId = await factory.WithDbAsync(async db =>
            (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.DisplayName == "Plan backup user")).Id);
        var (oldChangeSetId, sessionStart) = await factory.WithDbAsync(async db =>
        {
            var changeSet = new AiChangeSetEntity
            {
                AuthUserId = userId,
                Kind = "schedule",
                Status = "applied",
                Title = "旧建议",
                RequestText = "帮我排明天",
                Model = "mock",
                PayloadJson = "{}",
                CreatedAt = DateTime.Now,
                AppliedAt = DateTime.Now,
            };
            db.AiChangeSets.Add(changeSet);
            await db.SaveChangesAsync();
            var start = DateTime.Today.AddDays(1).Date.AddHours(15);
            db.Sessions.Add(new StudySessionEntity
            {
                AuthUserId = userId,
                CourseId = math.CourseId,
                CourseName = "数学",
                CourseColor = "#6C5CE7",
                StartTime = start,
                EndTime = start.AddMinutes(45),
                Topic = "集合补练",
                IsCompleted = false,
                TimerModeId = 1,
                RecurrenceGroupId = $"ai-{changeSet.Id}",
            });
            await db.SaveChangesAsync();
            return (changeSet.Id, start);
        });

        var exportJson = await client.GetStringAsync("/api/backup/export");
        Assert.Contains("studyPlan", exportJson, StringComparison.Ordinal);

        // Restore the same file over the same account: a full replace, so every row must come
        // back with new database ids while keeping its content and references.
        using var content = new StringContent(exportJson, Encoding.UTF8, "application/json");
        var importedResponse = await client.PostAsync("/api/backup/import-json", content);
        Assert.Equal(HttpStatusCode.OK, importedResponse.StatusCode);
        var imported = (await importedResponse.Content.ReadFromJsonAsync<BackupImportResponseDto>())!;
        Assert.Equal(78, imported.Imported["studyPlanGoals"]);
        Assert.Equal(13, imported.Imported["studyPlanWeeks"]);
        Assert.Equal(1, imported.Imported["studyPlanAiChangeSets"]);
        Assert.Equal(1, imported.Imported["studyPlanLessonProgress"]);

        var restored = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        Assert.Equal(6, restored.Subjects.Count);
        Assert.Equal(78, restored.Weeks.Sum(w => w.Goals.Count));
        Assert.Single(restored.Mastery);
        Assert.Equal("集合", restored.Mastery[0].Topic);
        Assert.Equal("L2", restored.Mastery[0].Level);
        Assert.Equal(8, restored.ExamResults.Count);
        Assert.Contains(restored.ExamResults, e => e.Name == "12 月月考" && e.RawScore == 61 && e.ScaledScore == 72);
        Assert.NotEqual(overview.PlanProfileId, restored.PlanProfileId);

        await factory.WithDbAsync(async db =>
        {
            var progressRow = await db.LessonProgress.AsNoTracking().SingleAsync();
            Assert.Equal("集合精讲", progressRow.ResourceTitle);
            Assert.Equal(600, progressRow.PositionSeconds);

            var changeSet = await db.AiChangeSets.AsNoTracking().SingleAsync();
            Assert.NotEqual(oldChangeSetId, changeSet.Id);
            Assert.Equal("旧建议", changeSet.Title);

            var session = await db.Sessions.AsNoTracking().SingleAsync(s => s.Topic == "集合补练");
            Assert.Equal(sessionStart, session.StartTime);
            Assert.Equal($"ai-{changeSet.Id}", session.RecurrenceGroupId);

            // Every plan course reference points at one of the re-created custom courses.
            var courseIds = await db.CustomCourses.AsNoTracking().Select(c => c.Id).ToListAsync();
            var expected = courseIds.Select(id => StudyProgramCatalog.CustomCourseIdOffset + id).ToHashSet();
            Assert.All(await db.PlanSubjects.AsNoTracking().ToListAsync(), s => Assert.Contains(s.CourseId, expected));
        });
    }

    [Fact]
    public async Task A_file_without_the_plan_block_keeps_the_existing_plan()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);
        await ImportPlanAsync(client);

        var overview = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        var math = overview.Subjects.Single(s => s.Name == "数学");
        var mastery = await client.PutAsJsonAsync("/api/studyplan/mastery", new UpdateMasteryRequestDto
        {
            CourseId = math.CourseId,
            Topic = "集合",
            Level = "L1",
            Evidence = "课堂提问",
            CorrectCount = 3,
            TotalCount = 10,
        });
        Assert.Equal(HttpStatusCode.OK, mastery.StatusCode);

        // Simulate an export written before the plan block existed: strip it and import.
        var document = JsonNode.Parse(await client.GetStringAsync("/api/backup/export"))!.AsObject();
        document.Remove("studyPlan");
        using var content = new StringContent(document.ToJsonString(), Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/backup/import-json", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var restored = (await client.GetFromJsonAsync<StudyPlanOverviewDto>("/api/studyplan"))!;
        Assert.Equal(6, restored.Subjects.Count);
        Assert.Equal(78, restored.Weeks.Sum(w => w.Goals.Count));
        Assert.Single(restored.Mastery);
        Assert.Equal("L1", restored.Mastery[0].Level);

        // The custom courses were re-created with new ids; the plan must still reference them.
        await factory.WithDbAsync(async db =>
        {
            var courseIds = await db.CustomCourses.AsNoTracking().Select(c => c.Id).ToListAsync();
            var expected = courseIds.Select(id => StudyProgramCatalog.CustomCourseIdOffset + id).ToHashSet();
            Assert.All(await db.PlanSubjects.AsNoTracking().ToListAsync(), s => Assert.Contains(s.CourseId, expected));
            Assert.All(await db.PlanGoals.AsNoTracking().ToListAsync(), g => Assert.Contains(g.CourseId, expected));
        });
    }

    [Fact]
    public async Task Timer_anchor_and_banked_seconds_survive_export_and_restore()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = await NewUserClientAsync(factory);
        await ImportPlanAsync(client);
        var launchPreview = await client.PostAsJsonAsync("/api/studyplan/launch/preview", new { });
        Assert.Equal(HttpStatusCode.OK, launchPreview.StatusCode);
        var launchApply = await client.PostAsJsonAsync("/api/studyplan/launch/apply", new { });
        Assert.Equal(HttpStatusCode.OK, launchApply.StatusCode);

        var taskKey = "demo-launch-2026-12-04-01";
        var anchor = DateTime.Today.AddMinutes(-12);
        await factory.WithDbAsync(async db =>
        {
            var task = await db.PlanLaunchTasks.SingleAsync(t => t.TaskKey == taskKey);
            task.RunStartedAt = anchor;
            task.AccumulatedSeconds = 725;   // 12 min 5 s, a real running timer
            await db.SaveChangesAsync();
        });

        var exportJson = await client.GetStringAsync("/api/backup/export");
        var document = JsonNode.Parse(exportJson)!;
        var exported = document["studyPlan"]!["launchTasks"]!.AsArray()
            .Single(t => (string?)t!["taskKey"] == taskKey)!;
        Assert.Equal(725, (int)exported["accumulatedSeconds"]!);
        var exportedAnchor = (DateTime)exported["runStartedAt"]!;
        Assert.Equal(anchor.Hour, exportedAnchor.Hour);
        Assert.Equal(anchor.Minute, exportedAnchor.Minute);

        using var content = new StringContent(exportJson, Encoding.UTF8, "application/json");
        var importedResponse = await client.PostAsync("/api/backup/import-json", content);
        Assert.Equal(HttpStatusCode.OK, importedResponse.StatusCode);

        await factory.WithDbAsync(async db =>
        {
            var restored = await db.PlanLaunchTasks.AsNoTracking().SingleAsync(t => t.TaskKey == taskKey);
            Assert.Equal(725, restored.AccumulatedSeconds);
            Assert.NotNull(restored.RunStartedAt);
            Assert.Equal(anchor.Hour, restored.RunStartedAt!.Value.Hour);
            Assert.Equal(anchor.Minute, restored.RunStartedAt.Value.Minute);
        });
    }
}
