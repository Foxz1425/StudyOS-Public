// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using PushRelay.Client;
using PushRelay.Client.Adapters;

namespace StudyLife.Server.Tests;

/// <summary>
/// Proves that the push relay client library (git submodule external/push-relay) is wired into the
/// server build. No production code uses it yet; it needs no network and no database.
/// </summary>
public class PushRelayClientReferenceTests
{
    [Fact]
    public void ServerIdentity_Generate_DerivesStableServerIdFromTheKey()
    {
        using var identity = ServerIdentity.Generate(new SystemRandomSource());
        var privateKey = identity.ExportPrivateKey();
        using var again = ServerIdentity.FromPrivateKey(privateKey);

        Assert.Equal(32, privateKey.Length);
        Assert.Equal(32, identity.PublicKey.Length);
        Assert.False(string.IsNullOrEmpty(identity.ServerId));
        Assert.Equal(identity.ServerId, again.ServerId);
    }
}
