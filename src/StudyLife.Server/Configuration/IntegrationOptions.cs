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
/// APNs delivery channel for the native iOS shell (see <see cref="Services.ApnsSender"/>). The
/// channel stays inert until KeyPath/KeyId/TeamId/BundleId are all set - that "power switch"
/// stays a runtime check rather than a DataAnnotation, because "none of them set" is the
/// supported default, not a misconfiguration.
/// </summary>
public sealed class ApnsOptions
{
    public const string SectionName = "Apns";

    public string? KeyPath { get; set; }
    public string? KeyId { get; set; }
    public string? TeamId { get; set; }
    public string? BundleId { get; set; }

    /// <summary>Overrides the target URL - test use only.</summary>
    public string? Endpoint { get; set; }

    /// <summary>True targets api.sandbox.push.apple.com (development-profile installs).</summary>
    public bool UseSandbox { get; set; }
}

/// <summary>
/// Push relay integration (contract <c>relay.v1</c>, see
/// <see cref="Services.PushRelayIdentityProvider"/>). Off by default: the integration is on once
/// <see cref="AppId"/> and <see cref="BaseUrl"/> are both set. Only one of the two is a
/// configuration error that stops the start (<see cref="PushRelayOptionsValidator"/>).
/// <para>While on, the server holds its relay identity, tells the app its <c>server_id</c> (GET
/// api/system/capabilities) and sends alerts to devices that registered with the relay through
/// it (<see cref="Services.Push.RelayDevicePush"/>); Live Activity pushes still go to Apple
/// directly. The relay address is for this server's own outbound calls and is never handed to a
/// client: the app has its relay host compiled in.</para>
/// </summary>
public sealed class PushRelayOptions
{
    public const string SectionName = "PushRelay";

    /// <summary>The app id of the relay instance this server sends for (relay.v1 section 1:
    /// 1 to 63 characters of a-z, 0-9 and -, not starting with -).</summary>
    public string? AppId { get; set; }

    /// <summary>The relay's address for this server's own calls: an absolute https:// URL with
    /// nothing but a host (and an optional port), for example https://push.example.org.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional operator-pinned private key of the server's relay identity: the 32-byte
    /// Ed25519 seed as base64url without padding (43 characters). When set it wins over the
    /// database-backed key and nothing is written to the database - the same shape as the
    /// <see cref="VapidOptions"/> override. A secret: supply it from a secret store.</summary>
    public string? PrivateKey { get; set; }

    /// <summary>The "power switch": both required values are present.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(AppId) && !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>Apple App Site Association. Without a team id the well-known endpoint 404s.</summary>
public sealed class AppleOptions
{
    public const string SectionName = "Apple";

    public string? TeamId { get; set; }
}
