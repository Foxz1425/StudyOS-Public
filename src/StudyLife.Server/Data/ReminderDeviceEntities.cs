// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Data;

/// <summary>
/// D7 background reminder-refresh authorization for one device. It is deliberately separate
/// from the passkey session and from every existing API-key slot: the only token generated here
/// is a random, hashed-at-rest secret with the single scope <c>reminder_snapshot_read</c>, and
/// it is accepted by the authentication handler only on the reminder snapshot endpoint (plus
/// its own self-revocation endpoint). Revocation is immediate (checked on every request, no
/// cache) and expiry is sliding from the last successful use. No session token, cookie or full
/// account credential is ever copied to the device store.
/// </summary>
public class ReminderDeviceAuthorizationEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>Opaque client-generated device key (stable per app install); not a secret.</summary>
    public string DeviceKey { get; set; } = "";
    /// <summary>SHA-256 hex of the only token value; the plaintext is returned once on register.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>Fixed minimal scope: "reminder_snapshot_read".</summary>
    public string Scope { get; set; } = "reminder_snapshot_read";
    public string Label { get; set; } = "";
    public string Platform { get; set; } = "android";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedReason { get; set; }
}
