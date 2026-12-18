// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.ReminderDevices;
using StudyLife.Server.Services;

namespace StudyLife.Server.Auth;

public class StudyLifeAuthenticationSchemeOptions : AuthenticationSchemeOptions;

/// <summary>
/// Single AuthenticationHandler replacing the two hand-rolled inline middleware lambdas that
/// used to live in Program.cs (audit finding A3). Resolves exactly the same three credential
/// kinds, in exactly the same priority order, as the former "API gate" middleware:
///
/// 1. ICS calendar feed (GET /api/sessions/ics exactly, ?calendarToken=) - EXCLUSIVE: this
///    route never falls through to session/API-key resolution, matching the former gate's ICS
///    branch which returned/continued without ever looking at X-Session-Token or X-Api-Key.
/// 2. X-Session-Token header - if present, it EXCLUSIVELY applies (an invalid/expired token
///    fails authentication even if a valid API key is ALSO present), extending the session on
///    a sliding basis via AuthSessionService.ValidateAndRefreshAsync exactly as before.
/// 3. X-Api-Key header ONLY, matched against the seven independent hash column slots on
///    AuthUserEntity (ApiKeyHash/AiApiKeyHash/McpApiKeyHash/CaptureApiKeyHash/
///    FocusGuardApiKeyHash/FocusTunesApiKeyHash/TrayApiKeyHash), falling back to the
///    WebhookApiKeyEntity table (Webhooks is the one slot that supports multiple named keys
///    per user instead of a single column - see that entity's own doc comment). The former
///    ?apiKey= query string fallback was removed (audit finding A12a): a credential in the URL ends up in
///    server access logs, browser history, and Referer headers of any outbound request the
///    page makes, none of which apply to a header. No known consumer ever used the query
///    form (see the removal commit for the cross-repo grep); the ICS feed's ?calendarToken=
///    above and the progress-share token in the URL PATH (ProgressController) are unrelated,
///    intentionally-URL-borne mechanisms and are untouched by this.
///
/// HttpContext.Items keeps being populated exactly like before (CurrentUserAccessor.
/// HttpContextItemKey, AuthSessionService.SessionItemKey, AuthSessionService.ApiKeySlotItemKey) -
/// that contract is load-bearing (EF global query filters, whoami, the session-required checks
/// across several controllers) and is NOT replaced by the ClaimsPrincipal, only complemented by
/// it (the principal is what makes [Authorize]/policies work; Items remains authoritative for
/// every existing consumer).
///
/// Which /api paths need no credential at all (open registration/login, the public progress
/// link, /api/system/version) is now expressed via [AllowAnonymous] / the PublicUnlessInvalidSession
/// policy on the individual controller actions, not via path-string checks here - this handler
/// only ever answers "who, if anyone, does this request's credential belong to", regardless of
/// whether the endpoint actually requires one.
/// </summary>
public class StudyLifeAuthenticationHandler : AuthenticationHandler<StudyLifeAuthenticationSchemeOptions>
{
    public const string SchemeName = "StudyLife";

    /// <summary>HttpContext.Items marker set ONLY when an X-Session-Token was present but
    /// failed validation - consumed exclusively by the PublicUnlessInvalidSessionRequirement
    /// (progress/shared, system/version), which must reject an invalid session token even
    /// though the endpoint is otherwise reachable without any credential at all. Mirrors the
    /// former resolution middleware's behavior precisely: it re-validated X-Session-Token even
    /// on exempt paths and 401'd on an invalid one there too (except on /api/auth, which
    /// tolerates it - those actions are plain AllowAnonymous and never consult this marker).</summary>
    public const string InvalidSessionTokenItemKey = "StudyLife.InvalidSessionTokenAttempted";

    /// <summary>Claim carrying which credential kind authenticated the request ("session",
    /// "apikey", or "calendarToken") - the SessionOnly policy requires "session" specifically,
    /// the same distinction AuthController.SessionAuthUserId/SettingsController.SessionUser
    /// used to make by checking AuthSessionService.SessionItemKey presence.</summary>
    public const string AuthTypeClaim = "auth_type";

    /// <summary>Claim carrying a ClientApiKeyEntity's GrantedScopes snapshot (see that entity's
    /// doc comment) - only present when api_key_slot starts with "client:". Read exclusively by
    /// ApiKeyScopeAuthorizationHandler, which parses it via ApiKeyScopes.Parse instead of looking
    /// up ApiKeyScopes.BySlot for this one dynamic case.</summary>
    public const string GrantedScopesClaim = "granted_scopes";

    private const string AuthTypeSession = "session";
    private const string AuthTypeApiKey = "apikey";
    private const string AuthTypeCalendarToken = "calendarToken";
    private const string AuthTypeReminderDevice = ReminderDeviceContract.AuthType;

    private readonly StudyLifeDb _db;
    private readonly AuthSessionCache _sessionCache;
    private readonly IBuiltInOAuthClientRegistry _builtInClients;

    public StudyLifeAuthenticationHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<StudyLifeAuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        StudyLifeDb db,
        AuthSessionCache sessionCache,
        IBuiltInOAuthClientRegistry builtInClients)
        : base(options, logger, encoder)
    {
        _db = db;
        _sessionCache = sessionCache;
        _builtInClients = builtInClients;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var request = Context.Request;

        // ICS calendar feed: own permanent per-user token (AuthUserEntity.CalendarTokenHash,
        // compared by hash only - audit 2026-11-16 L5),
        // because subscribing calendar apps can neither set headers nor go through a login.
        // Deliberately limited to GET + exact path (like the former gate), so no other
        // /api/sessions/... endpoint is accidentally reachable via a stray ?calendarToken=
        // query parameter, and deliberately EXCLUSIVE (no fallback to session/API key below) -
        // identical scoping to the removed gate branch.
        if (HttpMethods.IsGet(request.Method)
            && request.Path.StartsWithSegments("/api/sessions/ics", out var icsRemainder)
            && string.IsNullOrEmpty(icsRemainder.Value))
        {
            var calendarToken = request.Query["calendarToken"].FirstOrDefault();
            if (string.IsNullOrEmpty(calendarToken))
                return AuthenticateResult.Fail("Missing calendar token.");

            var calendarTokenHash = AuthSessionService.HashToken(calendarToken);
            var calendarOwner = await _db.AuthUsers.AsNoTracking()
                .FirstOrDefaultAsync(u => u.CalendarTokenHash == calendarTokenHash);
            if (calendarOwner is null)
                return AuthenticateResult.Fail("Invalid calendar token.");

            Context.Items[CurrentUserAccessor.HttpContextItemKey] = calendarOwner.Id;
            return AuthenticateResult.Success(BuildTicket(calendarOwner.Id, AuthTypeCalendarToken));
        }

        // Session token has highest priority - if one is present, it EXCLUSIVELY applies, and
        // an invalid/expired token fails authentication even alongside a valid API key.
        var sessionToken = request.Headers[AuthSessionService.TokenHeaderName].FirstOrDefault();
        if (!string.IsNullOrEmpty(sessionToken))
        {
            var utcNow = DateTime.UtcNow;
            var tokenHash = AuthSessionService.HashToken(sessionToken);
            Context.Items[AuthSessionService.SessionTokenHashItemKey] = tokenHash;

            // Per-pod 30s cache in front of the DB lookup (2026-09 audit P6) - only VALID
            // sessions are ever cached, and the expiry columns are re-checked on every hit; see
            // AuthSessionCache for the accepted staleness window on revocation from elsewhere.
            if (_sessionCache.TryGet(tokenHash, utcNow, out var cached))
            {
                Context.Items[CurrentUserAccessor.HttpContextItemKey] = cached.AuthUserId;
                Context.Items[AuthSessionService.SessionItemKey] = cached.SessionId;
                return AuthenticateResult.Success(BuildTicket(cached.AuthUserId, AuthTypeSession));
            }

            var session = await AuthSessionService.ValidateAndRefreshAsync(_db, sessionToken, utcNow);
            if (session is null)
            {
                // Consumed only by PublicUnlessInvalidSessionRequirement - see its comment.
                Context.Items[InvalidSessionTokenItemKey] = true;
                return AuthenticateResult.Fail("Invalid or expired session token.");
            }

            _sessionCache.Set(tokenHash, new AuthSessionCache.Entry(session.Id, session.AuthUserId, session.ExpiresAt, session.HardExpiresAt));
            Context.Items[CurrentUserAccessor.HttpContextItemKey] = session.AuthUserId;
            Context.Items[AuthSessionService.SessionItemKey] = session.Id;
            return AuthenticateResult.Success(BuildTicket(session.AuthUserId, AuthTypeSession));
        }

        // D7: a background reminder-refresh device credential. This is a separate, narrow bearer
        // token (never the passkey session token, never an API-key slot). It is honoured ONLY for
        // GET /api/reminder-sync/snapshot and its own POST .../current/revoke endpoint. Every other
        // path/method fails authentication instead of falling through to another credential.
        var reminderDeviceToken = request.Headers[ReminderDeviceContract.TokenHeaderName].FirstOrDefault();
        if (!string.IsNullOrEmpty(reminderDeviceToken))
        {
            if (!IsReminderDeviceAllowedPath(request)
                || !ReminderDeviceContract.IsValidTokenFormat(reminderDeviceToken))
            {
                return AuthenticateResult.Fail("Reminder device token is not valid for this endpoint.");
            }

            var deviceTokenHash = ReminderDeviceContract.HashToken(reminderDeviceToken);
            var device = await _db.ReminderDeviceAuthorizations.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(d => d.TokenHash == deviceTokenHash);
            var deviceNow = DateTime.UtcNow;
            if (device is null
                || device.RevokedAtUtc is not null
                || device.ExpiresAtUtc <= deviceNow
                || !string.Equals(device.Scope, ReminderDeviceContract.Scope, StringComparison.Ordinal))
            {
                return AuthenticateResult.Fail("Invalid, expired or revoked reminder device token.");
            }

            // Sliding expiry: each successful use extends the credential while it stays in active
            // use. Revocation is checked above on every request (no cache), so it is immediate.
            var extendedExpiry = deviceNow.Add(ReminderDeviceContract.SlidingWindow);
            await _db.ReminderDeviceAuthorizations.IgnoreQueryFilters()
                .Where(d => d.Id == device.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.LastUsedAtUtc, deviceNow)
                    .SetProperty(d => d.ExpiresAtUtc, extendedExpiry)
                    .SetProperty(d => d.UpdatedAtUtc, deviceNow));
            Context.Items[CurrentUserAccessor.HttpContextItemKey] = device.AuthUserId;
            Context.Items[ReminderDeviceContract.DeviceIdItemKey] = device.Id;
            Context.Items[ReminderDeviceContract.ExpiresAtItemKey] = extendedExpiry;
            return AuthenticateResult.Success(
                BuildTicket(device.AuthUserId, AuthTypeReminderDevice, deviceId: device.Id));
        }

        // Without a session token: per-user API key, matched against seven independent column
        // slots in one step (see AuthUserEntity.ApiKeyHash/AiApiKeyHash/McpApiKeyHash/
        // CaptureApiKeyHash/FocusGuardApiKeyHash/FocusTunesApiKeyHash/TrayApiKeyHash) - any one
        // of them authenticates AND identifies the user. Header only (audit finding A12a) - a
        // ?apiKey= query string is deliberately NOT accepted.
        var providedKey = request.Headers["X-Api-Key"].FirstOrDefault();
        if (!string.IsNullOrEmpty(providedKey))
        {
            var keyHash = AuthSessionService.HashToken(providedKey);
            var keyOwner = await _db.AuthUsers.AsNoTracking()
                .FirstOrDefaultAsync(u => u.ApiKeyHash == keyHash || u.AiApiKeyHash == keyHash
                    || u.McpApiKeyHash == keyHash || u.CaptureApiKeyHash == keyHash
                    || u.FocusGuardApiKeyHash == keyHash || u.FocusTunesApiKeyHash == keyHash
                    || u.TrayApiKeyHash == keyHash || u.DeveloperApiKeyHash == keyHash);
            if (keyOwner is not null)
            {
                var slot = keyOwner.ApiKeyHash == keyHash ? "ha"
                    : keyOwner.AiApiKeyHash == keyHash ? "ai"
                    : keyOwner.McpApiKeyHash == keyHash ? "mcp"
                    : keyOwner.CaptureApiKeyHash == keyHash ? "capture"
                    : keyOwner.FocusGuardApiKeyHash == keyHash ? "focusguard"
                    : keyOwner.FocusTunesApiKeyHash == keyHash ? "focustunes"
                    : keyOwner.TrayApiKeyHash == keyHash ? "tray"
                    : "developer";

                Context.Items[CurrentUserAccessor.HttpContextItemKey] = keyOwner.Id;
                // Which slot matched (identity contract v1 §1) - only consumed by whoami today,
                // but cheap to set unconditionally here instead of re-deriving it per caller.
                Context.Items[AuthSessionService.ApiKeySlotItemKey] = slot;
                return AuthenticateResult.Success(BuildTicket(keyOwner.Id, AuthTypeApiKey, slot));
            }

            // Unlike the seven slots above (one key per user, a column on AuthUserEntity),
            // Webhooks supports multiple NAMED keys per user (WebhookApiKeyEntity, see
            // SettingsController's webhooks-api-keys trio) - looked up by hash in its own table
            // instead of an equality check against a fixed column. No query filter on that
            // table (see StudyLifeDb's own comment on it) - this lookup is exactly the
            // before-any-user-is-known case that exempts it.
            var webhookKey = await _db.WebhookApiKeys.AsNoTracking()
                .FirstOrDefaultAsync(k => k.KeyHash == keyHash);
            if (webhookKey is not null)
            {
                Context.Items[CurrentUserAccessor.HttpContextItemKey] = webhookKey.AuthUserId;
                Context.Items[AuthSessionService.ApiKeySlotItemKey] = "webhooks";
                return AuthenticateResult.Success(BuildTicket(webhookKey.AuthUserId, AuthTypeApiKey, "webhooks"));
            }

            // Dynamically registered clients (OAuthClientEntity, see its own doc comment and
            // ApiKeyScopes.PubliclyGrantable) - a THIRD kind of lookup, again by hash in its own
            // table, no query filter, same before-any-user-is-known reasoning. The slot is the
            // ClientId itself (prefixed, not one of the 8 fixed strings above) so Whoami usefully
            // shows WHICH app authenticated, not just "some dynamic client".
            var clientKey = await _db.ClientApiKeys.AsNoTracking()
                .FirstOrDefaultAsync(k => k.KeyHash == keyHash);
            if (clientKey is not null)
            {
                // A key of a BUILT-IN client the operator has switched off (Alexa__Enabled=false) is
                // refused like an unknown key: "off" means off (voice-bridge ADR 0001, decision Q12).
                // The row stays and the user can still list and revoke it. Switching the client back on
                // revives only the links the bridge did not refresh meanwhile: its refresh calls whoami,
                // gets this 401 and ends the link with invalid_grant (voice-bridge ADR section 6 step 8).
                if (_builtInClients.IsRefused(clientKey.ClientId))
                    return AuthenticateResult.Fail("Invalid API key.");

                var clientSlot = $"client:{clientKey.ClientId}";
                Context.Items[CurrentUserAccessor.HttpContextItemKey] = clientKey.AuthUserId;
                Context.Items[AuthSessionService.ApiKeySlotItemKey] = clientSlot;
                return AuthenticateResult.Success(BuildClientTicket(clientKey.AuthUserId, clientSlot, clientKey.GrantedScopes));
            }

            return AuthenticateResult.Fail("Invalid API key.");
        }

        // No credential attempted at all - NoResult (not Fail): endpoints that require ApiAccess
        // will Challenge (401) via the policy pipeline; AllowAnonymous endpoints simply run
        // unauthenticated, exactly like the former exemption branches did.
        return AuthenticateResult.NoResult();
    }

    private AuthenticationTicket BuildTicket(
        int userId, string authType, string? apiKeySlot = null, int? deviceId = null)
    {
        AssertTicketMatchesQueryFilterUser(userId);
        Debug.Assert(authType is AuthTypeSession or AuthTypeApiKey or AuthTypeCalendarToken or AuthTypeReminderDevice,
            "unknown authentication type");
        Debug.Assert((apiKeySlot is not null) == (authType == AuthTypeApiKey), "exactly the API-key branch names a key slot");
        Debug.Assert((deviceId is not null) == (authType == AuthTypeReminderDevice), "exactly the device branch names a device");
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString(CultureInfo.InvariantCulture)),
            new(AuthTypeClaim, authType),
        };
        if (apiKeySlot is not null) claims.Add(new Claim("api_key_slot", apiKeySlot));
        if (deviceId is not null) claims.Add(new Claim("reminder_device_id", deviceId.Value.ToString(CultureInfo.InvariantCulture)));

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        return new AuthenticationTicket(principal, Scheme.Name);
    }

    private static bool IsReminderDeviceAllowedPath(HttpRequest request)
    {
        var path = (request.Path.Value ?? "").TrimEnd('/');
        if (string.Equals(path, "/api/reminder-sync/snapshot", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(request.Method);
        if (string.Equals(path, "/api/reminder-sync/devices/current/revoke", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsPost(request.Method);
        return false;
    }

    /// <summary>Same shape as BuildTicket, plus the GrantedScopesClaim a dynamic client's scope
    /// check needs - kept separate rather than adding an optional parameter to BuildTicket since
    /// only this one credential kind ever carries it.</summary>
    private AuthenticationTicket BuildClientTicket(int userId, string apiKeySlot, string grantedScopes)
    {
        AssertTicketMatchesQueryFilterUser(userId);
        Debug.Assert(apiKeySlot.StartsWith("client:", StringComparison.Ordinal), "dynamic client slots are prefixed with client:");
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString(CultureInfo.InvariantCulture)),
            new(AuthTypeClaim, AuthTypeApiKey),
            new("api_key_slot", apiKeySlot),
            new(GrantedScopesClaim, grantedScopes),
        };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        return new AuthenticationTicket(principal, Scheme.Name);
    }

    /// <summary>
    /// Tenant-isolation invariant: the user named in the ticket (what the authorization policies
    /// see) must be the user the EF global query filters scope every query to (what
    /// <see cref="CurrentUserAccessor"/> reads from HttpContext.Items). Every success branch above
    /// sets both; if they ever diverged, a request would be authorized as one user while reading
    /// and writing another user's rows.
    /// </summary>
    private void AssertTicketMatchesQueryFilterUser(int userId)
    {
        Debug.Assert(userId > 0, "an authenticated request must resolve to a real user id");
        Debug.Assert(Context.Items[CurrentUserAccessor.HttpContextItemKey] is int filterUserId && filterUserId == userId,
            "ticket user and query-filter user must be the same");
    }

    /// <summary>
    /// Plain 401, no body, no WWW-Authenticate header, no redirect - byte-identical to the
    /// former gate's "context.Response.StatusCode = 401; return;" for every rejection case.
    /// </summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Plain 403, no body - only ever reached via an EXPLICIT Forbid() call in controller code
    /// (BackupController.IsOwnerAsync callers); automatic policy failures never reach this
    /// (see AlwaysChallengeAuthorizationMiddlewareResultHandler), so today's 401s stay 401s.
    /// </summary>
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
