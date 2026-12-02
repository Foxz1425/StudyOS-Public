// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using PushRelay.Client;
using PushRelay.Client.Adapters;
using StudyLife.Server.Configuration;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Services;

/// <summary>
/// What a client may know about this server's push relay integration: the app id of the relay
/// instance it sends for (<see cref="PushRelayApp.AppId"/>) and its public <c>server_id</c>. Plain strings, no key material and no
/// relay address.
/// </summary>
public sealed record PushRelayServerInfo(string AppId, string ServerId);

/// <summary>The read side of <see cref="PushRelayIdentityProvider"/> for everything that only
/// reports the integration (the capabilities endpoints) and must not see a key.</summary>
public interface IPushRelayServerInfo
{
    /// <summary>Null while the push relay integration is off.</summary>
    PushRelayServerInfo? Current { get; }
}

/// <summary>
/// The server's long-lived identity towards the push relay (contract <c>relay.v1</c>, section 2):
/// an Ed25519 key whose public half names the server, <c>server_id = base64url(SHA-256(public
/// key))</c>. The app registers its device with the relay for exactly this <c>server_id</c>, and
/// the sender (<c>Services/Push/RelayDevicePush</c>) signs every push with the key. This class
/// is the only place in the server that creates or stores the client library's identity type.
/// <para>
/// Where the key comes from, following the VAPID pattern (<see cref="SystemSecretsService"/>):
/// <c>PushRelay:PrivateKey</c> when configured (nothing is written to the database), otherwise the
/// one key in the shared <c>SystemSecrets</c> row, generated on the first start with the
/// integration on. Web and worker pods therefore hold the same identity without a shared volume.
/// Losing the key is a new identity: every device has to register again.
/// </para>
/// <para>
/// A mutable singleton like <see cref="VapidKeysHolder"/>, for the same reason: the key is only
/// known after Build() and Migrate(). Program.cs calls <see cref="InitializeAsync"/> once in the
/// startup scope, before app.Run() constructs any consumer. With the integration switched off
/// (<c>PushRelay:Enabled=false</c>) nothing is generated, read or stored and both properties stay
/// null.
/// </para>
/// <para>
/// The private key is never logged, never part of an exception and never returned: the seed
/// buffers this class handles are wiped as soon as the identity holds its own copy, and
/// <see cref="ToString"/> shows the public <c>server_id</c> only.
/// </para>
/// </summary>
public sealed class PushRelayIdentityProvider : IPushRelayServerInfo, IDisposable
{
    private readonly PushRelayOptions _options;
    private readonly ILogger<PushRelayIdentityProvider> _logger;
    private readonly IConfiguration? _configuration;

    public PushRelayIdentityProvider(
        IOptions<PushRelayOptions> options, ILogger<PushRelayIdentityProvider> logger, IConfiguration? configuration = null)
    {
        // Read once: the identity is settled at startup and does not follow a configuration reload.
        _options = options.Value;
        _logger = logger;
        _configuration = configuration;
    }

    /// <summary>The signing identity for a sender. Null while the integration is off.</summary>
    public ServerIdentity? Identity { get; private set; }

    /// <inheritdoc />
    public PushRelayServerInfo? Current { get; private set; }

    /// <summary>Loads or creates the identity. Call once, after the schema is up to date.</summary>
    public async Task InitializeAsync(SystemSecretsService secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (Identity is not null) throw new InvalidOperationException("The push relay identity is already initialised.");
        NoteRetiredSettings();
        if (!_options.Enabled)
        {
            _logger.LogInformation("The push relay integration is switched off (PushRelay:Enabled=false): iOS devices receive no notifications from this server.");
            return;
        }

        byte[] seed;
        string source;
        if (!string.IsNullOrWhiteSpace(_options.PrivateKey))
        {
            // Config override first, as for VAPID: an operator pins an externally managed key
            // without touching the database.
            if (!RelayContractSyntax.TryDecodeServerPrivateKey(_options.PrivateKey, out seed))
                throw new InvalidOperationException(
                    "PushRelay:PrivateKey must be the 32-byte Ed25519 seed as base64url without padding.");
            source = "configuration";
        }
        else
        {
            (seed, var created) = await secrets.EnsurePushRelayPrivateKeyAsync(GenerateSeed);
            source = created ? "database (generated now)" : "database";
        }

        try
        {
            // Not repaired by generating a new key: that would silently be a new identity.
            if (seed.Length != RelayContractSyntax.ServerPrivateKeyBytes)
                throw new InvalidOperationException(
                    "The stored push relay private key (SystemSecrets.PushRelayPrivateKey) is not a 32-byte Ed25519 seed. " +
                    "Restore the column from a backup, or set it to NULL to start a new identity (every device then registers again).");
            Identity = ServerIdentity.FromPrivateKey(seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        Current = new PushRelayServerInfo(PushRelayApp.AppId, Identity.ServerId);
        _logger.LogInformation(
            "Push relay identity ready: app id {AppId}, server_id {ServerId}, key from {KeySource}.",
            Current.AppId, Current.ServerId, source);
    }

    /// <summary>PushRelay:AppId and PushRelay:BaseUrl were operator settings before the relay became
    /// part of the standard; the relay is built in now. A deployment that still sets them starts
    /// normally: one Information line says they are ignored (never their values).</summary>
    private void NoteRetiredSettings()
    {
        var section = _configuration?.GetSection(PushRelayOptions.SectionName);
        if (section is null) return;
        var retired = new[] { "AppId", "BaseUrl" }.Where(key => !string.IsNullOrWhiteSpace(section[key])).ToList();
        if (retired.Count > 0)
            _logger.LogInformation(
                "PushRelay:{Settings} is no longer used (the push relay is built in) and is ignored; remove it from the configuration.",
                string.Join(" and PushRelay:", retired));
    }

    /// <summary>A new seed from the client library's own key generation, so the server and the
    /// library can never disagree about what a private key is.</summary>
    private static byte[] GenerateSeed()
    {
        using var fresh = ServerIdentity.Generate(new SystemRandomSource());
        return fresh.ExportPrivateKey();
    }

    /// <summary>Wipes the in-memory copy of the private key.</summary>
    public void Dispose() => Identity?.Dispose();

    /// <summary>Redacted by construction: only public values.</summary>
    public override string ToString() =>
        Current is null ? "PushRelayIdentityProvider { off }" : $"PushRelayIdentityProvider {{ ServerId = {Current.ServerId} }}";
}
