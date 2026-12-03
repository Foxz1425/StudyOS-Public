// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Auth;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

public partial class AuthController
{
    // ── Generic OAuth-style connect flow (add-on marketplace foundation) ──────────────────────
    // Generalizes BuildConnectRedirectAsync/RedeemConsentAssertionAsync (AuthController.5.Consent.cs)
    // for dynamically registered clients (OAuthClientEntity, see DeveloperController) instead of
    // one of the 5 hardcoded audiences there - those 5 are deliberately untouched. Reuses the
    // exact same single-use-assertion cache mechanism (ConsentAssertionCacheKey/
    // PendingConsentAssertion/McpAssertionLifetime); only the "audience" here is
    // "client:{clientId}" instead of a fixed string. Unlike the hardcoded audiences, the caller
    // must resolve WHICH client wants what before rendering consent (GetOAuthClientInfo below) -
    // the 5 hardcoded flows never needed this, their consent copy is baked into the client-side
    // Razor component per audience.

    /// <summary>403 problem code of a Connect against a client the owner has not approved.</summary>
    public const string ClientNotApprovedProblem = "client-not-approved";

    /// <summary>
    /// Consent info of one client. A registered client's info needs a signed-in session, as it always
    /// did (the consent screen is the only reader). A BUILT-IN client's info is public: it is the same
    /// for every server, names no user, and the voice bridge probes it without a session to learn
    /// that this server offers the client (voice-bridge ADR 0001, section 6 step 3). A built-in client
    /// that is switched off answers 404 to everyone (decision Q12, section 14).
    /// </summary>
    [Authorize(Policy = StudyLifeAuthorizationPolicies.PublicUnlessInvalidSession)]
    [HttpGet("oauth-clients/{clientId}")]
    public async Task<ActionResult<OAuthClientInfoDto>> GetOAuthClientInfo(string clientId,
        [FromServices] IOAuthClientCatalog catalog)
    {
        // Every other client keeps the former SessionOnly rule: no session, no answer.
        if (!catalog.ConsentInfoIsPublic(clientId) && HttpContext.SessionAuthUserId() is null) return Unauthorized();

        // Name, scopes, registrant, review state and redirect URIs (2026-11-16 audit M5): the
        // consent screen has to say who stands behind the client and where the key goes.
        var info = await catalog.GetConsentInfoAsync(clientId);
        return info is null ? NotFound() : info;
    }

    /// <summary>
    /// Step 3, generalized: same role as McpConnect/TrayConnect/etc., but resolves the client
    /// from OAuthClientEntity instead of a fixed audience string. redirectUri must EXACTLY match
    /// one of the client's own registered AllowedRedirectUris - stricter than
    /// IsAllowedRedirectUri's blanket https-or-loopback check the 5 hardcoded audiences use,
    /// since here the set of trusted values is itself developer-controlled data.
    /// </summary>
    [Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
    [HttpPost("connect")]
    public async Task<ActionResult<GenericConnectResponseDto>> Connect([FromBody] GenericConnectRequestDto request,
        [FromServices] IOAuthClientCatalog catalog, [FromServices] IClientKeyIssuer keyIssuer)
    {
        // Built-in or registered, approved or not, switched on or off: the catalog decides, this only
        // maps the answer. Only registrations the instance owner made or approved can receive a
        // user's key (2026-11-16 audit M5, see OAuthClientApprovalPolicy).
        var resolution = await catalog.ResolveForConnectAsync(request.ClientId);
        if (resolution.Outcome == ConnectLookup.NotFound) return NotFound();
        if (resolution.Outcome == ConnectLookup.NotApproved)
            return ServiceResultExtensions.ProblemResult(this, ClientNotApprovedProblem);
        var client = resolution.Client!;

        if (!ConsentRedirectPolicy.MatchesRegisteredRedirectUri(client.RedirectUris, request.RedirectUri))
            return BadRequest("redirectUri must exactly match one of this client's registered redirect URIs.");

        // PKCE (2026-09-11 audit, finding 6; audit M5): the assertion travels in a redirect URL, so
        // without a verifier anyone who sees that URL can redeem it at the anonymous exchange
        // endpoint. Always mandatory for dynamic clients (S256 only), independent of configuration.
        var pkce = ConsentPkce.Evaluate(request.CodeChallenge, request.CodeChallengeMethod);
        if (pkce.State == ConsentPkce.OfferState.None)
            return BadRequest("PKCE is required: send codeChallenge and codeChallengeMethod=S256.");
        if (pkce.State == ConsentPkce.OfferState.Invalid)
            return BadRequest(ConsentPkce.InvalidOfferMessage);
        var codeChallenge = pkce.Challenge;

        // The grant is exactly what the user SAW: the consent page echoes the scope list it
        // rendered, and a registration that changed in between (developer widening scopes after
        // the page loaded) is refused instead of silently granting the new set.
        var currentScopes = ApiKeyScopes.Parse(client.RequestedScopes)
            .Select(e => $"{e.Controller}.{e.Action}").ToHashSet(StringComparer.Ordinal);
        if (request.Scopes is null || !currentScopes.SetEquals(request.Scopes))
            return Conflict("This client's requested scopes changed since the consent screen was loaded - reload it and review them again.");

        var userId = HttpContext.SessionAuthUserId()!.Value; // guaranteed by [Authorize(SessionOnly)]
        // What happens to the user's earlier keys, and when the key row is written, is the issuer's
        // rule (ClientKeyIssuer): a registered client's re-consent supersedes, the Alexa skill adds
        // one key per link and writes it only when the assertion is redeemed.
        var issued = await keyIssuer.IssueAsync(userId, client);

        var audience = $"client:{client.ClientId}";
        var assertion = GenerateHandoffCode();
        await CacheSetAsync(ConsentAssertionCacheKey(assertion),
            new PendingConsentAssertion(userId, audience, issued.ApiKey, codeChallenge, issued.DeferredScopes), McpAssertionLifetime);

        var separator = request.RedirectUri.Contains('?') ? "&" : "?";
        var redirectTo = $"{request.RedirectUri}{separator}assertion={Uri.EscapeDataString(assertion)}&state={Uri.EscapeDataString(request.State)}";
        return new GenericConnectResponseDto { RedirectTo = redirectTo };
    }

    /// <summary>
    /// Step 4, generalized: unlike the 5 hardcoded per-audience exchange endpoints, this one is
    /// shared across every dynamic client, so ClientId has to be supplied explicitly (it used to
    /// be implicit in the endpoint's own URL, e.g. tray-assertion-exchange). Same non-
    /// distinguishing-401 and audience-isolation rules as every other *AssertionExchange action.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("assertion-exchange")]
    public async Task<ActionResult<GenericAssertionExchangeResponseDto>> AssertionExchange(
        [FromBody] GenericAssertionExchangeRequestDto request, [FromServices] IClientKeyIssuer keyIssuer)
    {
        var result = await RedeemConsentAssertionAsync($"client:{request.ClientId}", request.Assertion, request.CodeVerifier);
        if (result is null) return Unauthorized();

        // A deferred key (Additive client) gets its row now that the bridge holds the assertion. The
        // cache entry is consumed first, so the row is written once; a key hash is unique, so a
        // concurrent second redemption (the cache has no atomic get-and-remove) fails here.
        if (result.Value.DeferredScopes is { } scopes)
            await keyIssuer.CompleteAsync(result.Value.UserId, request.ClientId, result.Value.ApiKey, scopes);

        return new GenericAssertionExchangeResponseDto { UserId = result.Value.UserId, ApiKey = result.Value.ApiKey };
    }
}
