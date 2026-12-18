// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Gaokao.CoreOnly.ReminderDevices;

namespace StudyLife.Server.Controllers;

/// <summary>
/// D7 management surface for background reminder-refresh authorizations. Session-only: only a
/// real signed-in session can issue, list or revoke a device credential. The plaintext token is
/// returned exactly once by the register action and is stored only as a SHA-256 verifier.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
[Route("api/reminder-sync/devices")]
public class ReminderDeviceController(ReminderDeviceService devices) : ControllerBase
{
    public const string RoutePrefix = "/api/reminder-sync/devices";

    [HttpPost]
    public async Task<ActionResult<ReminderDeviceRegistration>> Register(
        [FromBody] ReminderDeviceRegisterRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        if (request is null || !ReminderDeviceContract.IsValidDeviceKey(request.DeviceKey))
            return BadRequest(new { error = "invalid_device_key" });
        var registration = await devices.RegisterAsync(
            userId, request.DeviceKey, request.Label, request.Platform, cancellationToken);
        if (registration is null) return BadRequest(new { error = "invalid_device_registration" });
        return Ok(registration);
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ReminderDeviceInfo>>> List(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        return Ok(await devices.ListAsync(userId, cancellationToken));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Revoke(int id, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = HttpContext.SessionAuthUserId()!.Value;
        var revoked = await devices.RevokeAsync(
            userId, id, ReminderDeviceContract.UserRevokeReason, cancellationToken);
        return revoked ? NoContent() : NotFound();
    }
}

/// <summary>
/// The only non-snapshot endpoint reachable with a device credential: the device revokes itself
/// (used on logout). It cannot browse, list or revoke any other authorization.
/// </summary>
[ApiController]
[Authorize(Policy = StudyLifeAuthorizationPolicies.ReminderDeviceOnly)]
[Route("api/reminder-sync/devices/current")]
public class ReminderDeviceSelfController(ReminderDeviceService devices) : ControllerBase
{
    [HttpPost("revoke")]
    public async Task<IActionResult> RevokeSelf(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (HttpContext.Items[ReminderDeviceContract.DeviceIdItemKey] is not int deviceId || deviceId <= 0)
            return Unauthorized();
        await devices.SelfRevokeAsync(deviceId, cancellationToken);
        return NoContent();
    }
}
