// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao.CoreOnly.ReminderDevices;

/// <summary>Wire constants shared by the auth handler, the device API and the snapshot endpoint.</summary>
public static class ReminderDeviceContract
{
    public const string TokenHeaderName = "X-Reminder-Device-Token";
    public const string AuthType = "reminder_device";
    public const string Scope = "reminder_snapshot_read";
    public const string TokenPrefix = "srd_";
    public const string ExpiresAtHeaderName = "X-Reminder-Credential-Expires-At-Ms";
    public const string ExpiresAtItemKey = "StudyOS.ReminderDevice.ExpiresAtUtc";
    public const string DeviceIdItemKey = "StudyOS.ReminderDevice.AuthorizationId";
    public const int DeviceKeyMinLength = 16;
    public const int DeviceKeyMaxLength = 100;
    public const int MaxActiveAuthorizationsPerUser = 10;
    public static readonly TimeSpan SlidingWindow = TimeSpan.FromDays(30);
    public const string SelfRevokeReason = "device_self_revoked";
    public const string UserRevokeReason = "user_revoked";
    public const string ReplacedCapReason = "replaced_device_cap";

    /// <summary>Create a 256-bit random bearer token. Only its SHA-256 is ever persisted.</summary>
    public static string CreateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var body = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return TokenPrefix + body;
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static bool IsValidTokenFormat(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length is < 44 or > 120) return false;
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal)) return false;
        for (var i = TokenPrefix.Length; i < token.Length; i++)
        {
            var c = token[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        }
        return true;
    }

    public static bool IsValidDeviceKey(string? deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) return false;
        if (deviceKey.Length is < DeviceKeyMinLength or > DeviceKeyMaxLength) return false;
        foreach (var c in deviceKey)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.')) return false;
        return true;
    }
}

public sealed record ReminderDeviceRegisterRequest(string DeviceKey, string? Label = null, string? Platform = null);

public sealed record ReminderDeviceRegistration(
    int Id,
    string DeviceKey,
    string Label,
    string Platform,
    string Scope,
    string Token,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? LastUsedAtUtc,
    DateTimeOffset? RevokedAtUtc);

public sealed record ReminderDeviceInfo(
    int Id,
    string DeviceKey,
    string Label,
    string Platform,
    string Scope,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastUsedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? RevokedAtUtc,
    string? RevokedReason,
    bool Active);

/// <summary>
/// Issuance, listing and revocation of the narrow background-reminder credential. A token has
/// exactly one capability: read the current reminder snapshot for the owning account (the
/// authentication handler enforces the path/method whitelist); it is not a session, not an API
/// key slot, and cannot be exchanged for a broader credential.
/// </summary>
public sealed class ReminderDeviceService(StudyLifeDb db, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ReminderDeviceRegistration?> RegisterAsync(
        int accountId, string? deviceKey, string? label, string? platform, CancellationToken ct = default)
    {
        if (accountId <= 0 || !ReminderDeviceContract.IsValidDeviceKey(deviceKey)) return null;
        deviceKey = deviceKey!.Trim();
        label = string.IsNullOrWhiteSpace(label) ? "StudyOS Android" : label.Trim();
        if (label.Length > 120) label = label[..120];
        platform = string.IsNullOrWhiteSpace(platform) ? "android" : platform.Trim();
        if (platform.Length > 32) platform = platform[..32];

        var now = _clock.GetUtcNow().UtcDateTime;
        var token = ReminderDeviceContract.CreateToken();
        var hash = ReminderDeviceContract.HashToken(token);
        var expiry = now.Add(ReminderDeviceContract.SlidingWindow);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = await db.ReminderDeviceAuthorizations
            .FirstOrDefaultAsync(x => x.AuthUserId == accountId && x.DeviceKey == deviceKey, ct);
        if (row is null)
        {
            row = new ReminderDeviceAuthorizationEntity
            {
                AuthUserId = accountId,
                DeviceKey = deviceKey,
                CreatedAtUtc = now,
            };
            db.ReminderDeviceAuthorizations.Add(row);
        }

        row.TokenHash = hash;
        row.Scope = ReminderDeviceContract.Scope;
        row.Label = label;
        row.Platform = platform;
        row.ExpiresAtUtc = expiry;
        row.LastUsedAtUtc = null;
        row.RevokedAtUtc = null;
        row.RevokedReason = null;
        row.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);

        // Bound the number of active authorizations per account: the oldest-used extra ones are
        // revoked (never deleted, so the user keeps a record of what was issued).
        var active = await db.ReminderDeviceAuthorizations
            .Where(x => x.AuthUserId == accountId && x.Id != row.Id
                        && x.RevokedAtUtc == null && x.ExpiresAtUtc > now)
            .OrderByDescending(x => x.LastUsedAtUtc ?? x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip(ReminderDeviceContract.MaxActiveAuthorizationsPerUser - 1)
            .ToListAsync(ct);
        foreach (var stale in active)
        {
            stale.RevokedAtUtc = now;
            stale.RevokedReason = ReminderDeviceContract.ReplacedCapReason;
            stale.UpdatedAtUtc = now;
        }
        if (active.Count > 0) await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new ReminderDeviceRegistration(
            row.Id,
            row.DeviceKey,
            row.Label,
            row.Platform,
            row.Scope,
            token,
            ToOffset(row.CreatedAtUtc),
            ToOffset(row.ExpiresAtUtc),
            row.LastUsedAtUtc is { } last ? ToOffset(last) : null,
            null);
    }

    public async Task<IReadOnlyList<ReminderDeviceInfo>> ListAsync(int accountId, CancellationToken ct = default)
    {
        if (accountId <= 0) return [];
        var now = _clock.GetUtcNow().UtcDateTime;
        var rows = await db.ReminderDeviceAuthorizations.AsNoTracking()
            .Where(x => x.AuthUserId == accountId)
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .ToListAsync(ct);
        return rows.Select(x => new ReminderDeviceInfo(
            x.Id,
            x.DeviceKey,
            x.Label,
            x.Platform,
            x.Scope,
            ToOffset(x.CreatedAtUtc),
            x.LastUsedAtUtc is { } last ? ToOffset(last) : null,
            ToOffset(x.ExpiresAtUtc),
            x.RevokedAtUtc is { } revoked ? ToOffset(revoked) : null,
            x.RevokedReason,
            x.RevokedAtUtc is null && x.ExpiresAtUtc > now)).ToList();
    }

    public async Task<bool> RevokeAsync(
        int accountId, int authorizationId, string reason, CancellationToken ct = default)
    {
        if (accountId <= 0 || authorizationId <= 0) return false;
        var row = await db.ReminderDeviceAuthorizations
            .FirstOrDefaultAsync(x => x.AuthUserId == accountId && x.Id == authorizationId, ct);
        if (row is null) return false;
        if (row.RevokedAtUtc is null)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            row.RevokedAtUtc = now;
            row.RevokedReason = reason.Length > 80 ? reason[..80] : reason;
            row.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
        }
        return true;
    }

    public async Task<bool> SelfRevokeAsync(int deviceAuthorizationId, CancellationToken ct = default)
    {
        if (deviceAuthorizationId <= 0) return false;
        var row = await db.ReminderDeviceAuthorizations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == deviceAuthorizationId, ct);
        if (row is null) return false;
        if (row.RevokedAtUtc is null)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            row.RevokedAtUtc = now;
            row.RevokedReason = ReminderDeviceContract.SelfRevokeReason;
            row.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
        }
        return true;
    }

    private static DateTimeOffset ToOffset(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
