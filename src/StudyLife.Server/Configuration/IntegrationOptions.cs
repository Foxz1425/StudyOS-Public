// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Configuration;

/// <summary>
/// studylife-ai integration (see <see cref="Services.AiProxyClient"/> for the full contract,
/// including the audit-A5 secret split and the /internal port cutover).
/// </summary>
public sealed class StudyLifeAiOptions
{
    public const string SectionName = "StudyLifeAi";

    /// <summary>Public port serving /chat|/agent|/agent/confirm.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Dedicated /internal/* port; falls back to <see cref="BaseUrl"/> when unset.</summary>
    public string? InternalBaseUrl { get; set; }

    /// <summary>Legacy single secret; still accepted as a fallback for the two below.</summary>
    public string? SharedSecret { get; set; }

    /// <summary>Comma-separated "kid:secret" entries; the first signs new proxy tokens.</summary>
    public string? TokenSigningSecret { get; set; }

    /// <summary>Raw bearer sent as X-StudyLife-Shared-Secret to /internal/*.</summary>
    public string? InternalApiSecret { get; set; }
}

/// <summary>studylife-webhooks integration (see <see cref="Services.WebhooksProxyClient"/>).</summary>
public sealed class StudyLifeWebhooksOptions
{
    public const string SectionName = "StudyLifeWebhooks";

    public string? BaseUrl { get; set; }
    public string? SharedSecret { get; set; }
}

/// <summary>studylife-developers integration (see <see cref="Services.DeveloperProxyClient"/>).</summary>
public sealed class StudyLifeDevelopersOptions
{
    public const string SectionName = "StudyLifeDevelopers";

    public string? BaseUrl { get; set; }
    public string? SharedSecret { get; set; }
}

/// <summary>
/// The account-deletion purge call to one add-on that keeps per-user data of its own
/// (<see cref="Services.AddonPurgeClient"/>). One named instance per add-on, bound from
/// <c>AddonPurge:Mcp</c>, <c>AddonPurge:Alexa</c> and <c>AddonPurge:Telegram</c>
/// (<see cref="Services.Account.AddonPurgeTarget"/>). No BaseUrl = that add-on is not part of this
/// installation and there is nothing to purge; a BaseUrl without SharedSecret queues the purges
/// until the secret is set (see the client).
/// </summary>
public sealed class AddonPurgeOptions
{
    public const string SectionName = "AddonPurge";

    /// <summary>The add-on's in-cluster base URL; the call goes to
    /// <c>{BaseUrl}/internal/users/{id}/purge</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Sent as X-StudyLife-Shared-Secret; the add-on's <c>STUDYLIFE_PURGE_SECRET</c>.</summary>
    public string? SharedSecret { get; set; }

    /// <summary>Only for add-ons whose keys are <see cref="Data.ClientApiKeyEntity"/> rows: the
    /// OAuth client id the add-on registered under. Empty = the add-on's default
    /// (<see cref="Services.Account.AddonPurgeTarget.DefaultClientId"/>).</summary>
    public string? ClientId { get; set; }

    /// <summary>Exempts this add-on's BaseUrl from <see cref="AddonTlsOptions.RequireHttps"/>.
    /// For add-ons that do not serve TLS yet; the deployment states the exception explicitly
    /// instead of the code making it silently (docs/SECURITY-ASSURANCE.md 8.3).</summary>
    public bool AllowPlainHttp { get; set; }
}

/// <summary>
/// TLS for the in-cluster hops to the add-ons (studylife-ai, studylife-webhooks,
/// studylife-developers), see <see cref="Services.AddonTlsConfiguration"/>. Both settings are off
/// by default, which keeps today's behaviour: the scheme of each add-on BaseUrl decides, and an
/// https:// URL is validated against the system trust store.
/// </summary>
public sealed class AddonTlsOptions
{
    public const string SectionName = "AddonTls";

    /// <summary>PEM file with the CA certificate(s) that issue the add-ons' server certificates
    /// (in the cluster: the ca.crt of studylife-internal-ca-issuer). When set, https:// add-on
    /// URLs are validated against this CA only (host name included); a missing or empty file is a
    /// startup error.</summary>
    public string? CaCertificatePath { get; set; }

    /// <summary>When true, a configured add-on BaseUrl/InternalBaseUrl that is not https:// stops
    /// the process at startup instead of sending the shared secrets in plain text.</summary>
    public bool RequireHttps { get; set; }
}

/// <summary>
/// Push relay integration (contract <c>relay.v1</c>, see
/// <see cref="Services.PushRelayIdentityProvider"/>): the one way a server sends notifications to
/// the native iOS app. Part of the standard and ON by default, on every server. The relay itself
/// (app id <c>studyatrium</c>, https://push.studyatrium.app) is built in, like the app's copy of it
/// (<see cref="Services.Push.PushRelayApp"/>), not configuration.
/// <para>While on, the server holds its relay identity, tells the app its <c>server_id</c> (GET
/// api/system/capabilities) and sends alerts and Live Activity pushes to devices that registered
/// with the relay (<see cref="Services.Push.RelayDevicePush"/>). Switched off, iOS devices get no
/// notifications from this server; Web Push for browsers is unaffected. The relay address is for
/// this server's own outbound calls and is never handed to a client.</para>
/// <para>The former <c>AppId</c> and <c>BaseUrl</c> keys are gone; a deployment that still sets them
/// starts as before and the values are ignored (<see cref="Services.PushRelayIdentityProvider"/>
/// logs one line about it).</para>
/// </summary>
public sealed class PushRelayOptions
{
    public const string SectionName = "PushRelay";

    /// <summary>The only operator setting: <c>PushRelay__Enabled</c>, default true. False switches
    /// the integration off: no identity is created, nothing is sent through the relay.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Optional operator-pinned private key of the server's relay identity: the 32-byte
    /// Ed25519 seed as base64url without padding (43 characters). When set it wins over the
    /// database-backed key and nothing is written to the database - the same shape as the
    /// <see cref="VapidOptions"/> override. A secret: supply it from a secret store.</summary>
    public string? PrivateKey { get; set; }
}

/// <summary>
/// The Alexa skill integration (voice-bridge ADR 0001, section 14): the server ships the skill's
/// OAuth client <c>studyatrium-alexa</c> built in (<see cref="Services.BuiltInOAuthClients.Alexa"/>),
/// like the push relay address, so nothing is registered by hand. ON by default, on every server.
/// <para>While on, a user can link the skill to this server (the connect flow serves the built-in
/// client, one key per link) and <c>GET api/system/capabilities</c> reports <c>alexa: true</c>.
/// Switched off, the client answers 404, no new link is possible and every key already issued to it
/// is refused with 401 (decision Q12: "off" means off).</para>
/// </summary>
public sealed class AlexaOptions
{
    public const string SectionName = "Alexa";

    /// <summary>The only operator setting: <c>Alexa__Enabled</c>, default true. A value that is
    /// not a boolean stops the start (<c>ValidateOnStart</c>); there is nothing else to validate.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Apple App Site Association. Without a team id the well-known endpoint 404s.</summary>
public sealed class AppleOptions
{
    public const string SectionName = "Apple";

    public string? TeamId { get; set; }
}
