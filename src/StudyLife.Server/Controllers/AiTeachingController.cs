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
/// V5.3 AI teaching core: the seven fixed coach roles, persistent per-role conversations with
/// history, budgeted turns, simplified feedback and structured teaching summaries.
///
/// Independent of <see cref="AiCoachController"/> on purpose: the old single-shot
/// <c>POST /api/ai/coach</c> and the schedule preview/apply/rollback endpoints keep their exact
/// contract, and a head-coach turn that requests a schedule still goes through that same flow.
/// Nothing here accepts a system prompt, another user's session id, or a mastery write.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/ai")]
public class AiTeachingController(IAiTeachingService teaching) : ControllerBase
{
    private int UserId => HttpContext.SessionAuthUserId()!.Value;

    /// <summary>The seven roles are fixed; the client renders names from here.</summary>
    [HttpGet("coaches")]
    public List<AiCoachRoleDto> GetCoaches() => teaching.GetRoles().ToList();

    [HttpGet("sessions")]
    public async Task<List<AiCoachSessionDto>> ListSessions(
        [FromQuery] string? roleId, [FromQuery] bool includeArchived = false,
        [FromQuery] int offset = 0, [FromQuery] int limit = 50) =>
        await teaching.ListSessionsAsync(UserId, roleId, includeArchived, offset, limit);

    [HttpPost("sessions")]
    public async Task<ActionResult<AiCoachSessionDto>> CreateSession(CreateAiCoachSessionRequestDto request) =>
        (await teaching.CreateSessionAsync(UserId, request)).ToActionResult(this);

    [HttpGet("sessions/{id:int}")]
    public async Task<ActionResult<AiCoachSessionDetailDto>> GetSession(
        int id, [FromQuery] int? beforeSequence = null, [FromQuery] int limit = 50) =>
        (await teaching.GetSessionAsync(UserId, id, beforeSequence, limit)).ToActionResult(this);

    /// <summary>Sends one message; the provider is called at most once per request, and a retried
    /// <c>clientMessageId</c> returns the stored turn instead of calling again.</summary>
    [HttpPost("sessions/{id:int}/messages")]
    public async Task<ActionResult<AiCoachTurnResponseDto>> SendMessage(
        int id, AiCoachTurnRequestDto request, CancellationToken ct) =>
        (await teaching.SendMessageAsync(UserId, id, request, ct)).ToActionResult(this);

    /// <summary>One-click, server-built request for a complete next natural week (Monday–Sunday).
    /// The result is still a draft; only the existing explicit apply endpoint writes sessions.</summary>
    [HttpPost("schedule/next-week")]
    public async Task<ActionResult<WeeklyScheduleStartDto>> StartNextWeekSchedule(CancellationToken ct) =>
        (await teaching.StartNextWeekScheduleAsync(UserId, ct)).ToActionResult(this);

    /// <summary>Hides the conversation from the list. Transcript and summaries stay stored.</summary>
    [HttpDelete("sessions/{id:int}")]
    public async Task<IActionResult> ArchiveSession(int id) =>
        (await teaching.ArchiveSessionAsync(UserId, id)).ToNoContentResult(this);

    /// <summary>Simplified feedback (mastered / shaky / not_understood): stores a deterministic
    /// summary, makes no model call and never writes a mastery record.</summary>
    [HttpPost("sessions/{id:int}/feedback")]
    public async Task<ActionResult<AiTeachingSummaryDto>> SaveFeedback(
        int id, AiTeachingFeedbackRequestDto request, CancellationToken ct) =>
        (await teaching.SaveFeedbackAsync(UserId, id, request, ct)).ToActionResult(this);

    /// <summary>Ends a session and may make exactly one explicit summary call (never per message).</summary>
    [HttpPost("sessions/{id:int}/finish")]
    public async Task<ActionResult<AiTeachingSummaryDto>> Finish(
        int id, FinishAiCoachSessionRequestDto request, CancellationToken ct) =>
        (await teaching.FinishSessionAsync(UserId, id, request, ct)).ToActionResult(this);

    /// <summary>Structured summaries for the client and the head-coach context; never the raw
    /// transcript of another role.</summary>
    [HttpGet("summaries")]
    public async Task<List<AiTeachingSummaryDto>> ListSummaries([FromQuery] string? subjectId, [FromQuery] int limit = 20) =>
        await teaching.ListSummariesAsync(UserId, subjectId, limit);
}
