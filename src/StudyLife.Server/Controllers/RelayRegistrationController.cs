// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

/// <summary>
/// The hand-over of a device's push-relay registration to this server (see
/// <see cref="IRelayRegistrationService"/>). Session-only: the registration belongs to the device
/// behind the calling sign-in session, so an API key has nothing to set or remove here. Neither
/// endpoint returns a stored value. Nothing sends through the relay yet.
/// </summary>
[ApiController]
[Route("api/push/relay-registration")]
[Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
public class RelayRegistrationController(IRelayRegistrationService registrations) : ControllerBase
{
    /// <summary>Stores or renews the calling device's relay registration. 204 without a body;
    /// 400 with the rule that failed (never with any part of the input).</summary>
    [HttpPut]
    public async Task<IActionResult> Set(RelayRegistrationDto dto, CancellationToken ct) =>
        (await registrations.SetAsync(dto, CurrentSessionId, ct)).ToNoContentResult(this);

    /// <summary>Removes the calling device's relay registration - the other devices of the user
    /// keep theirs. Idempotent: 204 whether or not one was stored.</summary>
    [HttpDelete]
    public async Task<IActionResult> Delete(CancellationToken ct) =>
        (await registrations.DeleteAsync(CurrentSessionId, ct)).ToNoContentResult(this);

    /// <summary>The session this request authenticated with (the device) - same source as
    /// PushController and TimerStateController.</summary>
    private int? CurrentSessionId => HttpContext?.Items[AuthSessionService.SessionItemKey] as int?;
}
