// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using StudyLife.Server.Auth;
using StudyLife.Server.Configuration;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Push;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

/// <summary>
/// Per-user token for the subscribable ICS calendar feed (AuthUserEntity.CalendarTokenHash).
/// Replaces the former global CalendarTokenProvider (a single, process-wide token for
/// all users) - which, in multi-user operation, would have shown every caller the same
/// calendar (that of the first registered user), regardless of who is actually fetching
/// the token. Both endpoints require a REAL passkey session (SessionItemKey), not just
/// any gate authentication - same rationale as for the ha-api-key endpoints in
/// SettingsController: a leaked API key must not be able to issue or regenerate its own
/// calendar token.
/// </summary>
[ApiController]
[Route("api/system")]
public class SystemController : ControllerBase
{
    private readonly ICalendarTokenService _calendarTokens;
    private readonly bool _rawBackupSupported;
    private readonly IOptionsMonitor<TelemetryOptions> _telemetryOptions;
    private readonly IAiConsentService _aiConsent;
    private readonly IRegistrationGateService _registrationGate;
    private readonly IPushRelayServerInfo _pushRelay;
    private readonly IBuiltInOAuthClientRegistry _builtInClients;
    private readonly IServerTimeZone _serverTimeZone;

    // IConfiguration stays only for DemoModeGuard (two top-level env vars, not a section - see
    // AuthController's field comment).
    public SystemController(ICalendarTokenService calendarTokens,
        IConfiguration config,
        IOptionsMonitor<TelemetryOptions> telemetryOptions,
        IAiConsentService aiConsent,
        IRegistrationGateService registrationGate,
        IPushRelayServerInfo pushRelay,
        IBuiltInOAuthClientRegistry builtInClients,
        IServerTimeZone serverTimeZone,
        Services.DatabaseBackupService? backupService = null,
        Services.DatabaseRestoreService? restoreService = null)
    {
        _calendarTokens = calendarTokens;
        _telemetryOptions = telemetryOptions;
        _aiConsent = aiConsent;
        _registrationGate = registrationGate;
        _pushRelay = pushRelay;
        _builtInClients = builtInClients;
        _serverTimeZone = serverTimeZone;
        // Same derivation as BackupController.IsRawBackupAvailable: both services are
        // only registered in SQLite mode (Program.cs) - on Postgres the external backup
        // path (e.g. R2) takes over, and the raw endpoints report 501.
        // Demo instances additionally report false regardless of provider: the demo
        // middleware 403s the whole /api/backup path (raw DB downloads would leak
        // SystemSecrets), and rawBackupSupported=false is exactly the existing signal the
        // setup page already uses to hide the backup/restore cards - no client change needed.
        // DemoModeGuard.IsEnabled (not a bare DEMO_MODE check) so this agrees with Program.cs
        // about whether the write-block middleware is actually registered.
        _rawBackupSupported = backupService is not null && restoreService is not null
            && !DemoModeGuard.IsEnabled(config);
    }

    /// <summary>
    /// Server capabilities for the client UI: "which controls make sense here".
    /// Sits behind the session gate like almost everything under /api - the querying
    /// setup cards only exist while logged in anyway. SetupBackupCard/SetupRestoreCard
    /// hide their raw-backup parts when rawBackupSupported is false (Postgres operation,
    /// backup runs externally there).
    /// </summary>
    [HttpGet("capabilities")]
    public async Task<ActionResult<SystemCapabilitiesResponseDto>> GetCapabilities(CancellationToken ct)
    {
        // no-store: this response must never end up in an HTTP cache - a client with
        // stale capability info would otherwise show/hide UI incorrectly (see the
        // /api fallback comment in Program.cs about NSURLCache poisoning).
        Response.Headers.CacheControl = "no-store";
        return Ok(BuildCapabilities(_telemetryOptions.CurrentValue, _rawBackupSupported,
            await _aiConsent.GetCapabilitiesAsync(ct), _registrationGate.CurrentMode, _pushRelay.Current,
            AlexaOffered(_builtInClients)));
    }

    /// <summary>Whether this server offers the Alexa skill: its built-in client is switched on.</summary>
    internal static bool AlexaOffered(IBuiltInOAuthClientRegistry builtInClients) =>
        builtInClients.FindActive(BuiltInOAuthClients.Alexa.ClientId) is not null;

    // internal instead of private: reused by SetupController (bundle endpoint) so both call
    // sites compute the exact same DTO for the same rawBackupSupported input.
    internal static SystemCapabilitiesResponseDto BuildCapabilities(
        TelemetryOptions telemetry, bool rawBackupSupported, AiCapabilities ai, RegistrationMode registrationMode,
        PushRelayServerInfo? pushRelay, bool alexa)
    {
        var sampleRatio = telemetry.ClientSampleRatio ?? TelemetryOptions.DefaultSampleRatio;
        return new SystemCapabilitiesResponseDto
        {
            RawBackupSupported = rawBackupSupported,
            RegistrationMode = RegistrationGateService.ToWireValue(registrationMode),
            TelemetryClientSampleRatio = Math.Clamp(sampleRatio, 0, 1),
            AiAvailable = ai.Available,
            AiProvider = ai.Provider,
            // Null while the integration is off. Never a relay host or URL: the app has its own.
            PushRelay = pushRelay is null ? null : new PushRelayCapabilityDto
            {
                Enabled = true,
                AppId = pushRelay.AppId,
                Contract = RelayContractSyntax.ContractVersion,
                ServerId = pushRelay.ServerId,
                // What is actually sent through the relay today.
                Types = [.. RelayPushTypes.SentThroughRelay],
            },
            Alexa = alexa,
        };
    }

    /// <summary>
    /// Whether the user has a calendar link, and since when. Read-only (no lazy creation any
    /// more) and never the token: it is stored only as a hash (audit 2026-11-16 L5).
    /// </summary>
    [Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
    [HttpGet("calendar-token")]
    public async Task<ActionResult<CalendarTokenResponseDto>> GetCalendarToken()
    {
        var userId = HttpContext.SessionAuthUserId()!.Value; // guaranteed by [Authorize(SessionOnly)]
        var result = await _calendarTokens.GetStatusAsync(userId);
        if (result.Outcome == CalendarTokenOutcome.UnknownUser) return Unauthorized();
        return result.Status!;
    }

    /// <summary>
    /// Creates the calendar link, or replaces it (e.g. on suspicion of a leak), and returns the
    /// token - the only time it is shown. Replacing immediately breaks every existing calendar
    /// subscription of this user; the user must resubscribe to the ICS URL afterward.
    /// </summary>
    [Authorize(Policy = StudyLifeAuthorizationPolicies.SessionOnly)]
    [HttpPost("regenerate-calendar-token")]
    public async Task<ActionResult<RegenerateCalendarTokenResponseDto>> RegenerateCalendarToken()
    {
        var userId = HttpContext.SessionAuthUserId()!.Value; // guaranteed by [Authorize(SessionOnly)]
        var result = await _calendarTokens.RegenerateAsync(userId);
        if (result.Outcome == CalendarTokenOutcome.UnknownUser) return Unauthorized();
        return new RegenerateCalendarTokenResponseDto { CalendarToken = result.Token! };
    }

    /// <summary>
    /// Deliberately unauthenticated (pure build metadata, no user relation) - shows on the
    /// setup page which version is actually running. InformationalVersion instead of the
    /// numeric AssemblyVersion, because "-p:Version=$NEXT_VERSION" (.gitlab-ci.yml) sets
    /// exactly this attribute (e.g. "1.16.0"), not the AssemblyVersion, which is usually
    /// padded to x.x.0.0. PublicUnlessInvalidSession (not plain [AllowAnonymous]): reachable
    /// without any credential, but an X-Session-Token that IS present and invalid is still
    /// rejected - matches the former resolution middleware's behavior for this exempt path.
    /// </summary>
    [Authorize(Policy = StudyLifeAuthorizationPolicies.PublicUnlessInvalidSession)]
    [HttpGet("version")]
    public ActionResult<VersionResponseDto> GetVersion() => BuildVersion(_serverTimeZone);

    // internal instead of private: reused by SetupController (bundle endpoint), like BuildCapabilities.
    internal static VersionResponseDto BuildVersion(IServerTimeZone serverTimeZone) => new()
    {
        Version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev",
        TimeZone = serverTimeZone.IanaId,
    };
}
