// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel.DataAnnotations;

namespace StudyLife.Shared;

/// <summary>
/// PUT api/push/relay-registration - what the app hands its server after it registered the device
/// with the push relay (contract <c>relay.v1</c>): the relay's ticket, when it expires, and the
/// content key the device generated for end-to-end encrypted alerts. The server stores it for the
/// calling device (its sign-in session), so the body carries no device id. The same request
/// renews: it always carries the complete registration and replaces what the device stored
/// before. Every value is checked against the contract's syntax and refused, never shortened.
/// The endpoint answers 204 and returns none of these values.
/// </summary>
public class RelayRegistrationDto
{
    /// <summary>The ticket as the relay issued it: <c>t1.&lt;kid&gt;.&lt;base64url&gt;</c>.</summary>
    [Required]
    [MaxLength(RelayRegistrationLimits.MaxTicketLength)]
    public string Ticket { get; set; } = "";

    /// <summary>The ticket's expiry in Unix seconds: the <c>expires_at</c> of the relay's answer.</summary>
    public long TicketExpiresAt { get; set; }

    /// <summary>The device's content key: base64url without padding of exactly 32 bytes.</summary>
    [Required]
    [MaxLength(RelayRegistrationLimits.ContentKeyEncodedLength)]
    public string ContentKey { get; set; } = "";

    /// <summary>The key id of <see cref="ContentKey"/>: 1 to 32 characters of A-Z a-z 0-9 _ -.</summary>
    [Required]
    [MaxLength(RelayRegistrationLimits.MaxContentKeyIdLength)]
    public string ContentKeyId { get; set; } = "";

    /// <summary>Optional: the <c>device_ref</c> of the relay's answer (base64url without padding
    /// of 32 bytes). A hint that can change at any renewal; left out, the stored one is cleared.</summary>
    [MaxLength(RelayRegistrationLimits.DeviceRefLength)]
    public string? DeviceRef { get; set; }

    /// <summary>Optional display name of the device (e.g. "Alex's iPhone").</summary>
    [MaxLength(RelayRegistrationLimits.MaxDeviceNameLength)]
    public string? DeviceName { get; set; }
}

/// <summary>
/// Sizes of a relay registration. The first five come from the relay contract (<c>relay.v1</c>,
/// sections 1, 5 and 9); they are shared by the DTO bounds, the server's validation and the column
/// sizes so the three cannot drift.
/// </summary>
public static class RelayRegistrationLimits
{
    /// <summary>"A ticket string is at most 2048 characters" (section 5).</summary>
    public const int MaxTicketLength = 2048;

    /// <summary>A content key is 32 bytes (section 9).</summary>
    public const int ContentKeyBytes = 32;

    /// <summary>32 bytes in base64url without padding.</summary>
    public const int ContentKeyEncodedLength = 43;

    /// <summary>"kid of a content key: 1 to 32 characters" (section 1).</summary>
    public const int MaxContentKeyIdLength = 32;

    /// <summary>device_ref is base64url of an HMAC-SHA-256 value: 32 bytes, 43 characters (section 5).</summary>
    public const int DeviceRefLength = 43;

    /// <summary>The app's own bound for a device name; not part of the relay contract.</summary>
    public const int MaxDeviceNameLength = 100;
}
