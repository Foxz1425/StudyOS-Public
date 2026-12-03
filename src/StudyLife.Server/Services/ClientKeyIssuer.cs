// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Services;

/// <summary>A key minted at consent. <see cref="DeferredScopes"/> is null when the key row already exists;
/// otherwise the row is written when the assertion is exchanged (<see cref="IClientKeyIssuer.CompleteAsync"/>).</summary>
public sealed record IssuedClientKey(string ApiKey, string? DeferredScopes);

/// <summary>
/// Issues the API key of a generic OAuth client for the user who consented, and owns the rules for
/// what happens to the user's earlier keys (<see cref="ClientKeyIssuance"/>).
/// <list type="bullet">
/// <item><b>Supersede</b> (every registered client): the row is written at consent and the user's
/// earlier keys for the client are removed, so a repeated click leaves one live key.</item>
/// <item><b>Additive</b> (the Alexa skill, one key per linked account): nothing is written at consent. The
/// key lives only in the single-use assertion until the bridge redeems it, and the row is written then, so a
/// link the user never completes leaves no orphan key and a new link never touches an earlier one.</item>
/// </list>
/// </summary>
public interface IClientKeyIssuer
{
    Task<IssuedClientKey> IssueAsync(int userId, ConnectableClient client);

    /// <summary>Writes the row of a deferred key, once its assertion was redeemed.</summary>
    Task CompleteAsync(int userId, string clientId, string apiKey, string grantedScopes);
}

public sealed class ClientKeyIssuer(StudyLifeDb db) : IClientKeyIssuer
{
    public async Task<IssuedClientKey> IssueAsync(int userId, ConnectableClient client)
    {
        var apiKey = AuthSessionService.GenerateToken();
        if (client.KeyIssuance == ClientKeyIssuance.Additive) return new IssuedClientKey(apiKey, client.RequestedScopes);

        // ClientApiKeys has no query filter, hence the explicit AuthUserId predicate.
        var superseded = await db.ClientApiKeys
            .Where(k => k.AuthUserId == userId && k.ClientId == client.ClientId).ToListAsync();
        db.ClientApiKeys.RemoveRange(superseded);
        db.ClientApiKeys.Add(NewRow(userId, client.ClientId, apiKey, client.RequestedScopes));
        await db.SaveChangesAsync();
        return new IssuedClientKey(apiKey, null);
    }

    public async Task CompleteAsync(int userId, string clientId, string apiKey, string grantedScopes)
    {
        // The key hash is unique: a second redemption of the same assertion fails here instead of
        // adding a second row.
        db.ClientApiKeys.Add(NewRow(userId, clientId, apiKey, grantedScopes));
        await db.SaveChangesAsync();
    }

    // GrantedScopes is a SNAPSHOT of what the user saw at consent (see ClientApiKeyEntity.GrantedScopes);
    // it is never re-read from the client's registration later.
    private static ClientApiKeyEntity NewRow(int userId, string clientId, string apiKey, string grantedScopes) => new()
    {
        AuthUserId = userId,
        ClientId = clientId,
        GrantedScopes = grantedScopes,
        KeyHash = AuthSessionService.HashToken(apiKey),
        CreatedAt = DateTime.UtcNow,
    };
}
