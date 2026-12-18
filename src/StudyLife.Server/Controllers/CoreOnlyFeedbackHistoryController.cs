// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Controllers;

/// <summary>
/// Read-only history surface for the U3 records page. Session-only; the authenticated account is
/// the only account source. It never writes, migrates or rewrites legacy rows and never derives
/// minutes from timers, planned minutes or the passage of time. Existing D7 endpoints are left
/// untouched: GET lessons/{lessonId}, POST submissions, GET stats, GET minutes.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/core-only/feedback/history")]
public class CoreOnlyFeedbackHistoryController(
    UnifiedFeedbackHistoryService history,
    UnifiedFeedbackService unified) : ControllerBase
{
    public const string RoutePrefix = "/api/core-only/feedback/history";
    public const int MaxRangeDays = UnifiedFeedbackHistoryService.MaxRangeDays;

    /// <summary>All lessons + unified records of one date range (max 370 days), grouped by original study day.</summary>
    [HttpGet]
    public async Task<ActionResult<UnifiedFeedbackHistory>> Get(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        if (to < from) return BadRequest("from must be on or before to.");
        if (to.DayNumber - from.DayNumber + 1 > MaxRangeDays)
            return BadRequest($"range must not exceed {MaxRangeDays} days.");
        return Ok(await history.GetAsync(userId, from, to, cancellationToken));
    }

    /// <summary>All months that contain at least one record with a stored confirmed duration, plus legacy rows that cannot be placed on a day.</summary>
    [HttpGet("months")]
    public async Task<ActionResult<UnifiedFeedbackMonths>> GetMonths(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        return Ok(await unified.GetRecordedMonthsAsync(userId, cancellationToken));
    }
}
