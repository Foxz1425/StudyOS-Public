// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Auth;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>What the connect flow needs to know about one client, whether registered or built in.</summary>
public sealed record ConnectableClient(
    string ClientId, IReadOnlyList<string> RedirectUris, string RequestedScopes, ClientKeyIssuance KeyIssuance);

/// <summary>Why <see cref="IOAuthClientCatalog.ResolveForConnectAsync"/> did or did not find a client.</summary>
public enum ConnectLookup
{
    Found,
    /// <summary>No such client, or a built-in client the operator has switched off.</summary>
    NotFound,
    /// <summary>A registered client the instance owner has not approved (2026-11-16 audit M5).</summary>
    NotApproved,
}

public sealed record ConnectResolution(ConnectLookup Outcome, ConnectableClient? Client = null);

/// <summary>
/// The one place that knows where an OAuth client comes from: a built-in client (code, switched by
/// its operator setting, <see cref="BuiltInOAuthClients"/>) or a registered one (a database row,
/// reviewed by the owner). The connect endpoints ask this port and only map the answers to status
/// codes; the built-in-versus-registered branching exists nowhere else.
/// </summary>
public interface IOAuthClientCatalog
{
    /// <summary>The client a connect may be started for, or why not.</summary>
    Task<ConnectResolution> ResolveForConnectAsync(string clientId);

    /// <summary>What the consent screen shows; null when there is no such client (or a switched-off
    /// built-in one).</summary>
    Task<OAuthClientInfoDto?> GetConsentInfoAsync(string clientId);

    /// <summary>Whether the consent info of this client may be read without a session. Only a built-in
    /// client's: its info is the same on every server and names no user.</summary>
    bool ConsentInfoIsPublic(string clientId);
}

public sealed class OAuthClientCatalog(
    StudyLifeDb db, IBuiltInOAuthClientRegistry builtIns, IOAuthClientReviewService reviews) : IOAuthClientCatalog
{
    public async Task<ConnectResolution> ResolveForConnectAsync(string clientId)
    {
        // A built-in client is code, approved by definition; switched off it does not exist. Its id is
        // reserved, so a registered row under it is never consulted (it would only be shadowed).
        if (BuiltInOAuthClients.IsReserved(clientId))
        {
            return builtIns.FindActive(clientId) is { } builtIn
                ? new ConnectResolution(ConnectLookup.Found,
                    new ConnectableClient(builtIn.ClientId, builtIn.RedirectUris, builtIn.SerializedScopes, builtIn.KeyIssuance))
                : new ConnectResolution(ConnectLookup.NotFound);
        }

        var registered = await db.OAuthClients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientId == clientId);
        if (registered is null) return new ConnectResolution(ConnectLookup.NotFound);
        // Only registrations the instance owner made or approved can receive a user's key.
        if (registered.Approval != OAuthClientApproval.Approved) return new ConnectResolution(ConnectLookup.NotApproved);

        return new ConnectResolution(ConnectLookup.Found, new ConnectableClient(
            registered.ClientId,
            registered.AllowedRedirectUris.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            registered.RequestedScopes,
            ClientKeyIssuance.Supersede));
    }

    public async Task<OAuthClientInfoDto?> GetConsentInfoAsync(string clientId)
    {
        if (!BuiltInOAuthClients.IsReserved(clientId)) return await reviews.GetConsentInfoAsync(clientId);
        return builtIns.FindActive(clientId) is { } builtIn ? ToConsentInfo(builtIn) : null;
    }

    public bool ConsentInfoIsPublic(string clientId) => BuiltInOAuthClients.IsReserved(clientId);

    /// <summary>Approved by definition; "registered" by the publisher rather than a user of this server (the
    /// consent screen then reads "Registered on this server by StudyAtrium.").</summary>
    private static OAuthClientInfoDto ToConsentInfo(BuiltInOAuthClient client) => new()
    {
        Name = client.Name,
        Description = client.Description,
        RequestedScopes = [.. ApiKeyScopes.Parse(client.SerializedScopes).Select(e => $"{e.Controller}.{e.Action}")],
        RegisteredBy = BuiltInOAuthClient.Publisher,
        RegisteredByOwner = false,
        Approval = OAuthClientApprovalStates.Approved,
        RedirectUris = [.. client.RedirectUris],
    };
}
