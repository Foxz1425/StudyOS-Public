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
/// V5.3.4: the explicit one-time opt-in and the small control surface for the automatic rolling
/// schedule. Writes still go through PlanAutoScheduleService → existing validator/ApplyAsync;
/// this controller contains no scheduling logic itself.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/studyplan/auto-schedule")]
public class PlanAutoScheduleController(
    IPlanAutoScheduleService scheduler,
    IAiCoachService coach) : ControllerBase
{
    private int UserId => HttpContext.SessionAuthUserId()!.Value;

    [HttpGet]
    public async Task<AutoScheduleStatusDto> Get(CancellationToken ct) =>
        await scheduler.GetStatusAsync(UserId, ct);

    /// <summary>One explicit activation. It persists the mode and immediately makes one bounded
    /// catch-up pass; later days need no further confirmation.</summary>
    [HttpPost("enable")]
    public async Task<ActionResult<AutoScheduleStatusDto>> Enable(CancellationToken ct) =>
        (await scheduler.EnableAsync(UserId, ct)).ToActionResult(this);

    [HttpPost("pause")]
    public async Task<ActionResult<AutoScheduleStatusDto>> Pause(CancellationToken ct) =>
        (await scheduler.PauseAsync(UserId, ct)).ToActionResult(this);

    /// <summary>Optional manual check; the daily hosted check calls the same service.</summary>
    [HttpPost("run")]
    public async Task<ActionResult<AutoScheduleStatusDto>> RunNow(CancellationToken ct) =>
        (await scheduler.RunNowAsync(UserId, ct)).ToActionResult(this);

    /// <summary>Rollback of one automatic batch and pause the mode so it cannot immediately
    /// recreate the removed tasks. Completed/timed/recorded tasks are kept by the existing
    /// rollback protection and reported in the result.</summary>
    [HttpPost("changes/{id:int}/undo")]
    public async Task<ActionResult<AutoScheduleUndoResultDto>> Undo(int id, CancellationToken ct) =>
        (await scheduler.UndoAsync(UserId, id, ct)).ToActionResult(this);

    /// <summary>The persisted item-level view of one automatic batch (same DTO as a coach draft).</summary>
    [HttpGet("changes/{id:int}")]
    public async Task<ActionResult<ScheduleProposalDto>> GetChange(int id) =>
        (await coach.GetProposalAsync(UserId, id)).ToActionResult(this);
}
