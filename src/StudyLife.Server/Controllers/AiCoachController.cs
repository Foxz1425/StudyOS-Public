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
/// AI 学习教练: provider settings, connection test, chat, and the preview → apply → rollback flow
/// for schedule suggestions. Session-only throughout; the API key never leaves the server (the
/// settings DTO carries only a masked hint) and no endpoint accepts SQL or a client-built plan.
/// V5.3's seven coach conversations live in <see cref="AiTeachingController"/> (api/ai/coaches and
/// api/ai/sessions) so the V5.2 endpoints below keep their exact contract.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/ai")]
public class AiCoachController(IAiCoachService coach) : ControllerBase
{
    private int UserId => HttpContext.SessionAuthUserId()!.Value;

    [HttpGet("settings")]
    public async Task<AiSettingsDto> GetSettings() => await coach.GetSettingsAsync(UserId);

    [HttpPut("settings")]
    public async Task<ActionResult<AiSettingsDto>> SaveSettings(AiSettingsUpdateDto request) =>
        (await coach.SaveSettingsAsync(UserId, request)).ToActionResult(this);

    /// <summary>Sends only a fixed "reply OK" probe - no study data - and records the outcome.</summary>
    [HttpPost("test")]
    public async Task<AiTestResultDto> Test() => await coach.TestAsync(UserId);

    [HttpPost("coach")]
    public async Task<ActionResult<AiCoachResponseDto>> Ask(AiCoachRequestDto request) =>
        (await coach.CoachAsync(UserId, request)).ToActionResult(this);

    [HttpGet("schedule/proposals/{id:int}")]
    public async Task<ActionResult<ScheduleProposalDto>> GetProposal(int id) =>
        (await coach.GetProposalAsync(UserId, id)).ToActionResult(this);

    /// <summary>Writes the proposal's still-valid sessions in one transaction. Never partial.
    /// A clearly short week needs <c>ConfirmShortWeek</c> first (the preview shows the gap).</summary>
    [HttpPost("schedule/apply")]
    public async Task<ActionResult<ScheduleApplyResultDto>> Apply(ApplyScheduleRequestDto request) =>
        (await coach.ApplyAsync(UserId, request.ChangeSetId, request.ConfirmShortWeek)).ToActionResult(this);

    /// <summary>Removes the AI-created sessions that are still untouched; completed ones stay.</summary>
    [HttpPost("schedule/{id:int}/rollback")]
    public async Task<ActionResult<ScheduleRollbackResultDto>> Rollback(int id) =>
        (await coach.RollbackAsync(UserId, id)).ToActionResult(this);

    /// <summary>Retires any still-unconfirmed schedule draft (for example suggestions for an
    /// older study window). It never changes a calendar session or a real study record.</summary>
    [HttpPost("schedule/{id:int}/discard")]
    public async Task<IActionResult> DiscardInvalidDraft(int id) =>
        (await coach.DiscardDraftAsync(UserId, id)).ToNoContentResult(this);

    [HttpGet("schedule/changes")]
    public async Task<List<ScheduleChangeSetDto>> ListChanges() => await coach.ListChangesAsync(UserId);
}
