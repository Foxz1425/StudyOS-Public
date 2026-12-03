// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Auth;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>
/// CRUD for OAuthClientEntity behind /api/developer/clients - lets any logged-in user
/// register/manage their own add-ons against the generic connect flow
/// (AuthController.10.OAuthClients.cs). Every method filters explicitly by OwnerAuthUserId:
/// OAuthClientEntity carries no query filter at the EF level (needed for the connect flow's own
/// by-ClientId lookup before any user is known, see StudyLifeDb's comment on it), so ownership
/// is enforced here instead - the same "user-specific accesses filter explicitly" pattern as
/// WebhookApiKeyEntity. <see cref="DeveloperController"/> keeps route binding and status-code
/// mapping.
///
/// Review state (2026-11-16 audit M5): a registration is instance-wide - every user's consent
/// screen trusts it - so <see cref="OAuthClientApprovalPolicy"/> decides it here: the owner's own
/// registrations are approved directly, anyone else's wait for the owner
/// (<see cref="OAuthClientReviewService"/>), and an edit by a non-owner sends an approved client
/// back to review.
/// </summary>
public interface IDeveloperClientService
{
    Task<List<DeveloperClientDto>> GetAllAsync();
    Task<ServiceResult<DeveloperClientDto>> CreateAsync(CreateDeveloperClientRequestDto request);
    Task<ServiceResult<DeveloperClientDto>> UpdateAsync(string clientId, UpdateDeveloperClientRequestDto request);
    Task<ServiceResult> DeleteAsync(string clientId);
}

public class DeveloperClientService(StudyLifeDb db, ICurrentUserAccessor currentUser, IOwnershipService ownership) : IDeveloperClientService
{
    public async Task<List<DeveloperClientDto>> GetAllAsync()
    {
        var userId = currentUser.AuthUserId;
        return await db.OAuthClients.AsNoTracking()
            .Where(c => c.OwnerAuthUserId == userId)
            .OrderBy(c => c.CreatedAt)
            .Select(c => ToDto(c))
            .ToListAsync();
    }

    public async Task<ServiceResult<DeveloperClientDto>> CreateAsync(CreateDeveloperClientRequestDto request)
    {
        var error = Validate(request.ClientId, request.Name, request.AllowedRedirectUris, request.RequestedScopes);
        if (error != null) return ServiceResult<DeveloperClientDto>.Invalid(error);

        // The ids of the built-in clients belong to the server (BuiltInOAuthClients): a registration
        // under one would only be shadowed, and could pose as it while the built-in client is off.
        if (BuiltInOAuthClients.IsReserved(request.ClientId)
            || await db.OAuthClients.AnyAsync(c => c.ClientId == request.ClientId))
            return ServiceResult<DeveloperClientDto>.Invalid($"ClientId '{request.ClientId}' is already taken.");

        var userId = currentUser.AuthUserId;
        var entity = new OAuthClientEntity
        {
            ClientId = request.ClientId,
            Name = request.Name.Trim(),
            Description = request.Description?.Trim() ?? "",
            AllowedRedirectUris = string.Join(',', request.AllowedRedirectUris),
            RequestedScopes = SerializeScopeStrings(request.RequestedScopes),
            OwnerAuthUserId = userId,
            CreatedAt = DateTime.UtcNow,
            Approval = OAuthClientApprovalPolicy.ForNewRegistration(await ownership.IsOwnerAsync(userId)),
        };
        db.OAuthClients.Add(entity);
        await db.SaveChangesAsync();
        return ServiceResult<DeveloperClientDto>.Success(ToDto(entity));
    }

    /// <summary>Name/Description/AllowedRedirectUris/RequestedScopes are all editable after the
    /// fact - adding a scope here never widens access already granted to an existing installer,
    /// see ClientApiKeyEntity.GrantedScopes for why. ClientId itself never changes once
    /// registered (it's the public identifier third parties and the marketplace manifest key
    /// off).</summary>
    public async Task<ServiceResult<DeveloperClientDto>> UpdateAsync(string clientId, UpdateDeveloperClientRequestDto request)
    {
        var userId = currentUser.AuthUserId;
        var entity = await db.OAuthClients.FirstOrDefaultAsync(c => c.ClientId == clientId && c.OwnerAuthUserId == userId);
        if (entity is null) return ServiceResult<DeveloperClientDto>.NotFound();

        var error = Validate(clientId, request.Name, request.AllowedRedirectUris, request.RequestedScopes);
        if (error != null) return ServiceResult<DeveloperClientDto>.Invalid(error);

        var name = request.Name.Trim();
        var description = request.Description?.Trim() ?? "";
        var redirectUris = string.Join(',', request.AllowedRedirectUris);
        var scopes = SerializeScopeStrings(request.RequestedScopes);
        var changed = entity.Name != name || entity.Description != description
            || entity.AllowedRedirectUris != redirectUris || entity.RequestedScopes != scopes;

        entity.Approval = OAuthClientApprovalPolicy.AfterEdit(entity.Approval, changed, await ownership.IsOwnerAsync(userId));
        entity.Name = name;
        entity.Description = description;
        entity.AllowedRedirectUris = redirectUris;
        entity.RequestedScopes = scopes;
        await db.SaveChangesAsync();
        return ServiceResult<DeveloperClientDto>.Success(ToDto(entity));
    }

    public async Task<ServiceResult> DeleteAsync(string clientId)
    {
        var userId = currentUser.AuthUserId;
        var entity = await db.OAuthClients.FirstOrDefaultAsync(c => c.ClientId == clientId && c.OwnerAuthUserId == userId);
        if (entity is null) return ServiceResult.NotFound();
        db.OAuthClients.Remove(entity);
        // Keys issued to end users for this client keep authenticating on their own (the scope
        // snapshot lives on the key row, see ClientApiKeyEntity.GrantedScopes) - a deleted
        // registration must take its issued keys with it, otherwise they become unrevocable
        // orphans (2026-09 audit S5).
        // Except under a reserved id: a stale row registered before a built-in client shipped must not
        // revoke that client's keys (they belong to the server, not to the row).
        if (!BuiltInOAuthClients.IsReserved(clientId))
            await db.ClientApiKeys.Where(k => k.ClientId == clientId).ExecuteDeleteAsync();
        await db.SaveChangesAsync();
        return ServiceResult.Success();
    }

    private static string SerializeScopeStrings(List<string> scopes) =>
        ApiKeyScopes.Serialize(scopes
            .Select(s => s.Split('.', 2))
            .Where(p => p.Length == 2)
            .Select(p => new ApiKeyScopes.Endpoint(p[0], p[1])));

    private static string? Validate(string clientId, string name, List<string> redirectUris, List<string> scopes)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 100
            || !clientId.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
        {
            return "ClientId must be a lowercase alphanumeric-and-hyphen slug, at most 100 characters.";
        }
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
            return "Name must not be empty and at most 100 characters long.";
        if (redirectUris.Count == 0)
            return "At least one redirect URI is required.";
        foreach (var uri in redirectUris)
        {
            if (!ConsentRedirectPolicy.IsAllowedRedirectUri(uri))
                return $"Redirect URI '{uri}' must be an absolute https URL, or an http://127.0.0.1|localhost loopback URL (RFC 8252).";
        }
        if (scopes.Count == 0)
            return "At least one scope is required.";
        foreach (var scope in scopes)
        {
            var parts = scope.Split('.', 2);
            if (parts.Length != 2 || !ApiKeyScopes.PubliclyGrantable.Contains(new ApiKeyScopes.Endpoint(parts[0], parts[1])))
                return $"Scope '{scope}' is not a publicly grantable scope.";
        }
        return null;
    }

    private static DeveloperClientDto ToDto(OAuthClientEntity e) => new()
    {
        ClientId = e.ClientId,
        Name = e.Name,
        Description = e.Description,
        AllowedRedirectUris = e.AllowedRedirectUris.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
        RequestedScopes = ApiKeyScopes.Parse(e.RequestedScopes).Select(x => $"{x.Controller}.{x.Action}").ToList(),
        CreatedAt = e.CreatedAt,
        Approval = OAuthClientApprovalPolicy.ToWire(e.Approval),
    };
}
