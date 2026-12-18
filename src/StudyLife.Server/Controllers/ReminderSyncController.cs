// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly;
using StudyLife.Server.Gaokao.CoreOnly.ReminderDevices;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

/// <summary>
/// D4 minimal snapshot endpoint for the authenticated device-side reminder store.
///
/// Session-only (the same X-Session-Token the Blazor client already sends - no API-key scope,
/// no new credential, no cookie). Read-only and side-effect free. The body contains only the
/// reminder fields from <see cref="ReminderScheduleSnapshotDto"/>; never notes, completion,
/// timer or credential data. D2's generated future reminders are included by D6.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.ReminderSnapshotRead)]
[Route("api/reminder-sync")]
public class ReminderSyncController(StudyLifeDb db) : ControllerBase
{
    public const string SnapshotPath = "/api/reminder-sync/snapshot";

    [HttpGet("snapshot")]
    public async Task<ActionResult<ReminderScheduleSnapshotDto>> GetSnapshot(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (HttpContext.Items.TryGetValue(ReminderDeviceContract.ExpiresAtItemKey, out var expiry)
            && expiry is DateTime expiresAtUtc)
        {
            Response.Headers[ReminderDeviceContract.ExpiresAtHeaderName] =
                new DateTimeOffset(DateTime.SpecifyKind(expiresAtUtc, DateTimeKind.Utc))
                    .ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        }
        var userId = HttpContext.AuthenticatedUserId()!.Value;
        var snapshot = await new CoreOnlyReminderSnapshotService(db).BuildAsync(userId, DateTimeOffset.UtcNow, cancellationToken);
        return snapshot;
    }
}
