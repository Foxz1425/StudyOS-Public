// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Mvc;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

[ApiController]
[Route("api/push")]
public class PushController : ControllerBase
{
    private readonly IPushService _push;

    public PushController(IPushService push) => _push = push;

    /// <summary>The session this request authenticated with, or null for any other credential -
    /// what a registration is bound to (see PushSubscriptionEntity.AuthSessionId).</summary>
    private int? CurrentSessionId => HttpContext.Items[AuthSessionService.SessionItemKey] as int?;

    [HttpGet("publickey")]
    public ActionResult<PushPublicKeyResponseDto> GetPublicKey() =>
        Ok(new PushPublicKeyResponseDto { PublicKey = _push.PublicKey });

    // The four subscribe/unsubscribe endpoints answer a bare Ok() (and, for subscribe-apns, a
    // bodyless BadRequest()) rather than the 200-with-body/400-with-message shape the
    // ServiceResult extensions produce - so their mapping is written out here instead, keeping
    // the responses byte-identical to what the clients have always received.

    [HttpPost("subscribe")]
    public async Task<IActionResult> Subscribe(PushSubscribeRequest dto)
    {
        var userAgent = Request.Headers.UserAgent.ToString();
        if (string.IsNullOrWhiteSpace(userAgent)) userAgent = null;

        var result = await _push.SubscribeAsync(dto, userAgent, CurrentSessionId);
        return result.Outcome == ServiceOutcome.Invalid ? BadRequest(result.Error) : Ok();
    }

    /// <summary>Retired: the native app is reached through the push relay (<c>api/push/relay-registration</c>), not through a stored device token. Older app builds still call this at
    /// sign-in; it answers as it always did (a bodyless 400 for a malformed token) and otherwise
    /// stores nothing.</summary>
    [HttpPost("subscribe-apns")]
    public IActionResult SubscribeApns(ApnsSubscribeRequest dto) =>
        PushService.IsValidApnsToken(dto.Token) ? Ok() : BadRequest();

    /// <summary>Retired, see <see cref="SubscribeApns"/>: there is nothing to remove, answers Ok.</summary>
    [HttpPost("unsubscribe-apns")]
    public IActionResult UnsubscribeApns(ApnsSubscribeRequest dto) => Ok();

    [HttpPost("unsubscribe")]
    public async Task<IActionResult> Unsubscribe(PushSubscribeRequest dto)
    {
        await _push.UnsubscribeAsync(dto.Endpoint);
        return Ok();
    }

    [HttpGet("subscriptions")]
    public async Task<IActionResult> GetSubscriptions() => Ok(await _push.GetSubscriptionsAsync(CurrentSessionId));

    [HttpDelete("subscriptions/{id:int}")]
    public async Task<IActionResult> DeleteSubscription(int id) =>
        (await _push.DeleteSubscriptionAsync(id)).ToNoContentResult(this);
}
