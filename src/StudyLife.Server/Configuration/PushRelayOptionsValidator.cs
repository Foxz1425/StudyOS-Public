// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using StudyLife.Server.Services;

namespace StudyLife.Server.Configuration;

/// <summary>
/// Startup validation (ValidateOnStart) of <see cref="PushRelayOptions"/>. An absent section is
/// the supported default (integration off) and passes. A half-configured one stops the start:
/// silently staying off would leave an operator wondering why no device registers. No message
/// ever contains a configured value - one of them is a private key.
/// </summary>
public sealed class PushRelayOptionsValidator : IValidateOptions<PushRelayOptions>
{
    public ValidateOptionsResult Validate(string? name, PushRelayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var hasAppId = !string.IsNullOrWhiteSpace(options.AppId);
        var hasBaseUrl = !string.IsNullOrWhiteSpace(options.BaseUrl);

        // A key without the two values that switch the integration on is inert, like a
        // Vapid:Subject without keys: nothing reads it.
        if (!hasAppId && !hasBaseUrl) return ValidateOptionsResult.Success;

        if (!hasAppId || !hasBaseUrl)
            return ValidateOptionsResult.Fail(
                "PushRelay:AppId and PushRelay:BaseUrl must be set together (both unset = push relay integration off).");

        if (!RelayContractSyntax.IsAppId(options.AppId))
            return ValidateOptionsResult.Fail(
                "PushRelay:AppId must be 1 to 63 characters of a-z, 0-9 and -, not starting with - (relay.v1 section 1).");

        if (!IsRelayAddress(options.BaseUrl!))
            return ValidateOptionsResult.Fail(
                "PushRelay:BaseUrl must be an absolute https:// URL with only a host and an optional port " +
                "(no path, query, fragment or user info), for example https://push.example.org.");

        if (!string.IsNullOrWhiteSpace(options.PrivateKey))
        {
            if (!RelayContractSyntax.TryDecodeServerPrivateKey(options.PrivateKey, out var seed))
                return ValidateOptionsResult.Fail(
                    "PushRelay:PrivateKey must be the 32-byte Ed25519 seed as base64url without padding (43 characters).");
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(seed);
        }

        return ValidateOptionsResult.Success;
    }

    /// <summary>The relay signs for a host (relay.v1 section 6.1), so the address is a host and
    /// nothing else; https only, because the transport of the client library accepts nothing
    /// else.</summary>
    private static bool IsRelayAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.OriginalString.StartsWith("https://", StringComparison.Ordinal)
        && string.IsNullOrEmpty(uri.UserInfo)
        && uri.Host.Length > 0
        && uri.AbsolutePath == "/"
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment);
}
