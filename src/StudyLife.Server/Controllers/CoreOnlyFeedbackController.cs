// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Controllers;

/// <summary>
/// D6 service surface for D5. It is deliberately API-only under the UI freeze: no page, form,
/// navigation entry or visible copy is added. The authenticated session is the only account
/// source; path/body can never select another account. Original lesson identity is the D2 id
/// "s:&lt;Sessions.Id&gt;", never the currently active class.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/core-only/feedback")]
public class CoreOnlyFeedbackController(
    FeedbackService feedback,
    UnifiedFeedbackService unified,
    SingleNoteProbe notes) : ControllerBase
{
    public const string RoutePrefix = "/api/core-only/feedback";

    [HttpGet("lessons/{lessonId}")]
    public async Task<ActionResult<FeedbackLessonView>> GetLesson(
        string lessonId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        var view = await unified.GetLessonAsync(userId, lessonId, cancellationToken);
        return view is null ? NotFound() : view;
    }

    [HttpPost("lessons/{lessonId}/submissions")]
    public async Task<ActionResult<FeedbackSaveResult>> Submit(
        string lessonId, [FromBody] FeedbackSubmission submission, CancellationToken cancellationToken)
    {
        var userId = HttpContext.SessionAuthUserId()!.Value;
        var normalized = submission with { AccountId = userId, LessonId = lessonId };
        var result = await feedback.SaveAsync(userId, normalized, cancellationToken);
        var current = await unified.GetLessonAsync(userId, lessonId, cancellationToken);
        if (current is not null) result = result with { Current = current };
        return result.Outcome switch
        {
            FeedbackSaveOutcome.Invalid => BadRequest(result),
            FeedbackSaveOutcome.Forbidden => StatusCode(StatusCodes.Status403Forbidden, result),
            FeedbackSaveOutcome.LessonNotFound => NotFound(result),
            FeedbackSaveOutcome.LessonWithdrawn => Conflict(result),
            FeedbackSaveOutcome.Conflict => Conflict(result),
            FeedbackSaveOutcome.Retryable => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
            _ => Ok(result),
        };
    }

    [HttpGet("stats")]
    public async Task<ActionResult<UnifiedFeedbackStats>> GetStats(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        if (to < from) return BadRequest("from must be on or before to.");
        return await unified.GetStatsAsync(userId, from, to, cancellationToken);
    }

    [HttpGet("minutes")]
    public async Task<ActionResult<IReadOnlyList<FeedbackDayStats>>> GetMinutesByDay(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        if (to < from) return BadRequest("from must be on or before to.");
        return Ok(await unified.GetConfirmedMinutesByDayAsync(userId, from, to, cancellationToken));
    }

    [HttpGet("notes/{noteId:int}/capability")]
    public async Task<ActionResult<NoteCapabilityResult>> GetNoteCapability(
        int noteId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        return await notes.CheckAsync(userId, noteId, cancellationToken);
    }
}
