// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

/// <summary>
/// The demo Gaokao plan: read the active plan, preview/apply the embedded seed, and
/// record mastery / exam / lesson progress. Every endpoint is session-only (the plan is private
/// study data) and writes only through <see cref="IStudyPlanService"/> - no arbitrary SQL and no
/// client-supplied plan document, so a caller can never fabricate "completed" chapters.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/studyplan")]
public class StudyPlanController(IStudyPlanService plans) : ControllerBase
{
    private int UserId => HttpContext.SessionAuthUserId()!.Value;

    /// <summary>Null before the first import - the client then shows the import card.</summary>
    [HttpGet]
    public async Task<ActionResult<StudyPlanOverviewDto>> GetOverview()
    {
        var overview = await plans.GetOverviewAsync(UserId);
        return overview is null ? NoContent() : overview;
    }

    [HttpPost("import/preview")]
    public async Task<PlanImportPreviewDto> PreviewImport() => await plans.PreviewImportAsync(UserId);

    [HttpPost("import/apply")]
    public async Task<IActionResult> ApplyImport(PlanImportApplyRequestDto request)
    {
        var result = await plans.ApplyImportAsync(UserId, request);
        return result.Status switch
        {
            "applied" or "noop" => Ok(result),
            "conflict" => Conflict(result),
            "stale" => Conflict(result),
            _ => BadRequest(result),
        };
    }

    [HttpPut("mastery")]
    public async Task<ActionResult<MasteryRecordDto>> UpdateMastery(UpdateMasteryRequestDto request) =>
        (await plans.UpdateMasteryAsync(UserId, request)).ToActionResult(this);

    [HttpPost("exams")]
    public async Task<ActionResult<ExamResultDto>> AddExam(CreateExamResultRequestDto request) =>
        (await plans.AddExamResultAsync(UserId, request)).ToActionResult(this);

    [HttpPut("lesson-progress")]
    public async Task<IActionResult> SaveLessonProgress(UpdateLessonProgressRequestDto request) =>
        (await plans.SaveLessonProgressAsync(UserId, request)).ToNoContentResult(this);
}
