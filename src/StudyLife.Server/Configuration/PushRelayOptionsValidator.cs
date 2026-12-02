// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using StudyLife.Server.Services;

namespace StudyLife.Server.Configuration;

/// <summary>
/// Startup validation (ValidateOnStart) of <see cref="PushRelayOptions"/>. The only thing that
/// can be wrong is the optional pinned private key: a malformed one stops the start instead of
/// silently falling back to a different identity. No message ever contains a configured value -
/// it is a private key. (The retired <c>AppId</c>/<c>BaseUrl</c> keys are not looked at.)
/// </summary>
public sealed class PushRelayOptionsValidator : IValidateOptions<PushRelayOptions>
{
    public ValidateOptionsResult Validate(string? name, PushRelayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Enabled && !string.IsNullOrWhiteSpace(options.PrivateKey))
        {
            if (!RelayContractSyntax.TryDecodeServerPrivateKey(options.PrivateKey, out var seed))
                return ValidateOptionsResult.Fail(
                    "PushRelay:PrivateKey must be the 32-byte Ed25519 seed as base64url without padding (43 characters).");
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(seed);
        }

        return ValidateOptionsResult.Success;
    }
}
