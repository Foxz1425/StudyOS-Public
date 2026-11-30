// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Auth;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

[ApiController]
[Route("api/timerstate")]
public class TimerStateController : ControllerBase
{
    private readonly ITimerStateService _timerState;

    public TimerStateController(ITimerStateService timerState) => _timerState = timerState;

    /// <summary>The calling device's own timer (a signed-in session); for any other credential (an
    /// add-on's API key) the user's representative timer - the most recently active running one,
    /// or the most recently changed one if none runs. Same route and shape as before the
    /// per-device timers, so existing clients keep working unchanged.</summary>
    [HttpGet]
    public async Task<TimerStateDto> Get() => await _timerState.GetAsync(CurrentSessionId);

    /// <summary>Every focus timer of the user, one per device, in representative order (the first
    /// entry is what GET api/timerstate answers a credential that is not a session).</summary>
    [HttpGet("devices")]
    public async Task<List<DeviceTimerStateDto>> GetDevices() => await _timerState.ListAsync(CurrentSessionId);

    /// <summary>
    /// Best effort, last-write-wins: a stale push is silently dropped rather than rejected, and a
    /// conflicting concurrent write is re-applied on top of the fresh row instead of answering
    /// 409 - see TimerStateService.SaveAsync for both, and why 409 would be useless on this
    /// fire-and-forget path. Writes the calling device's timer, or the representative one for a
    /// credential that is not a session (the one GET answers it with).
    /// </summary>
    [HttpPut]
    public async Task<TimerStateDto> Save(TimerStateDto dto) => await _timerState.SaveAsync(dto, CurrentSessionId);

    /// <summary>Deliberately a SEPARATE endpoint instead of a field on TimerStateDto/Save(): the
    /// normal state push from TimerService (start/pause/stop, runs on every platform incl. web)
    /// doesn't know about this app-only field and would otherwise overwrite it with null on
    /// every call. Only invoked by the app with the push entitlement (paid profile). The token is
    /// stored for the device (sign-in session) that sends it, so the request body needs no device
    /// id - and an app version from before the per-device storage keeps working unchanged.</summary>
    [HttpPut("liveactivity-token")]
    public async Task<IActionResult> SetLiveActivityPushToken(LiveActivityPushTokenDto dto)
    {
        var result = await _timerState.SetLiveActivityPushTokenAsync(dto, CurrentSessionId);
        return result.Outcome == ServiceOutcome.Invalid ? BadRequest(result.Error) : Ok();
    }

    /// <summary>Deletes the Live Activity push token of the calling device - the other devices of
    /// the user keep theirs. Session-only: the token is registered by the app of a signed-in user,
    /// and a bare API key has no business removing it. Idempotent - 204 whether or not a token
    /// was stored.</summary>
    [Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
    [HttpDelete("liveactivity-token")]
    public async Task<IActionResult> DeleteLiveActivityPushToken() =>
        (await _timerState.DeleteLiveActivityPushTokenAsync(CurrentSessionId)).ToNoContentResult(this);

    /// <summary>The session this request authenticated with (the device), or null for any other
    /// credential - same source as PushController. The one device key of the timer and the Live
    /// Activity token.</summary>
    private int? CurrentSessionId => HttpContext?.Items[AuthSessionService.SessionItemKey] as int?;
}
