// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Server.Controllers;

/// <summary>
/// Read-only D2 status for a future UI surface. Session-only, no writes and no page/navigation
/// changes: it exposes the active period, previous/current/next class and next boundary so a
/// caller never has to poll a timer to discover a class transition.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/class-clock")]
public class ClassroomClockController(StudyLifeDb db) : ControllerBase
{
    public const string StatusPath = "/api/class-clock/status";

    [HttpGet("status")]
    public async Task<ActionResult<ClassClockStatus>> GetStatus(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        return await new CoreOnlyReminderSnapshotService(db)
            .GetClockStatusAsync(userId, DateTimeOffset.UtcNow, cancellationToken);
    }
}
