// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>
/// The syntax rules of the push relay contract (<c>relay.v1</c>) for the values a device hands
/// this server (ticket, content key, key id and device reference) and for the two an operator
/// configures (app id, private key). Pure functions, no I/O - the one place the server knows
/// these shapes, used by <see cref="RelayRegistrationService"/> before anything is stored and by
/// <see cref="Configuration.PushRelayOptionsValidator"/> at startup. Each rule names the contract section it implements. A value that fails is
/// refused as a whole; nothing here trims, pads or shortens.
/// <para>The ticket stays opaque: only its outer shape is checked. It is encrypted for the relay,
/// and this server neither can nor tries to read it.</para>
/// </summary>
public static class RelayContractSyntax
{
    private const string TicketPrefix = "t1.";

    /// <summary>Section 1: the kid of a key ring (tickets) is 1 to 16 characters.</summary>
    private const int MaxTicketKeyIdLength = 16;

    /// <summary>Section 5: nonce (12 bytes) plus the GCM tag (16 bytes) - a shorter blob is
    /// malformed for the relay, whatever it contains.</summary>
    private const int MinTicketBlobBytes = 28;

    /// <summary>
    /// Section 5: <c>ticket = "t1." kid "." b64(...)</c>, at most 2048 characters, the kid 1 to
    /// 16 characters of A-Z a-z 0-9 _ - (section 1), the blob strict base64url (section 1) of at
    /// least 28 bytes.
    /// </summary>
    public static bool IsTicket(string? value)
    {
        if (value is null || value.Length > RelayRegistrationLimits.MaxTicketLength
            || !value.StartsWith(TicketPrefix, StringComparison.Ordinal))
            return false;

        var separator = value.IndexOf('.', TicketPrefix.Length);
        if (separator < 0) return false;
        var keyId = value.AsSpan(TicketPrefix.Length, separator - TicketPrefix.Length);
        if (keyId.Length is < 1 or > MaxTicketKeyIdLength || !IsIdentifier(keyId)) return false;

        return TryDecodeBase64Url(value.AsSpan(separator + 1), out var blob) && blob.Length >= MinTicketBlobBytes;
    }

    /// <summary>Section 1: the kid of a content key is 1 to 32 characters of A-Z a-z 0-9 _ -.</summary>
    public static bool IsContentKeyId(string? value) =>
        value is { Length: >= 1 and <= RelayRegistrationLimits.MaxContentKeyIdLength } && IsIdentifier(value);

    /// <summary>Section 9: a content key is exactly 32 bytes; it travels as strict base64url
    /// (section 1).</summary>
    public static bool TryDecodeContentKey(string? value, out byte[] key) =>
        TryDecodeExact(value, RelayRegistrationLimits.ContentKeyBytes, out key);

    /// <summary>Section 5: <c>device_ref = b64(HMAC-SHA-256(...))</c>, strict base64url of
    /// exactly 32 bytes (43 characters).</summary>
    public static bool IsDeviceRef(string? value) => TryDecodeExact(value, 32, out _);

    /// <summary>The contract version this server implements, as the app is told it.</summary>
    public const string ContractVersion = "relay.v1";

    /// <summary>Section 2: a server's private key is the 32-byte Ed25519 seed (RFC 8032).</summary>
    public const int ServerPrivateKeyBytes = 32;

    /// <summary>Section 1: an <c>app_id</c> is 1 to 63 characters of a-z, 0-9 and -, not starting
    /// with -.</summary>
    public static bool IsAppId(string? value)
    {
        if (value is not { Length: >= 1 and <= 63 } || value[0] == '-') return false;
        foreach (var c in value)
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')) return false;
        return true;
    }

    /// <summary>The server's own private key as an operator configures it: strict base64url
    /// (section 1) of exactly <see cref="ServerPrivateKeyBytes"/> bytes. The caller owns
    /// <paramref name="seed"/> and wipes it after use.</summary>
    public static bool TryDecodeServerPrivateKey(string? value, out byte[] seed) =>
        TryDecodeExact(value, ServerPrivateKeyBytes, out seed);

    private static bool TryDecodeExact(string? value, int byteLength, out byte[] bytes)
    {
        bytes = [];
        return value is not null && TryDecodeBase64Url(value, out bytes) && bytes.Length == byteLength;
    }

    private static bool IsIdentifier(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
            if (Base64UrlValue(c) < 0) return false;
        return true;
    }

    /// <summary>
    /// Section 1, "Encodings": base64url (RFC 4648, section 5) without padding. Refuses
    /// <c>=</c>, <c>+</c>, <c>/</c>, white space and line breaks, a length no byte sequence
    /// encodes to, and unused trailing bits that are not zero - so one byte sequence has exactly
    /// one spelling. Written out because the framework decoders accept padding and ignore the
    /// trailing bits.
    /// </summary>
    private static bool TryDecodeBase64Url(ReadOnlySpan<char> text, out byte[] bytes)
    {
        bytes = [];
        var remainder = text.Length % 4;
        if (text.IsEmpty || remainder == 1) return false;

        var decoded = new byte[text.Length / 4 * 3 + remainder switch { 2 => 1, 3 => 2, _ => 0 }];
        var written = 0;
        var buffer = 0;
        var bits = 0;
        foreach (var c in text)
        {
            var value = Base64UrlValue(c);
            if (value < 0) return false;
            buffer = (buffer << 6) | value;
            bits += 6;
            if (bits < 8) continue;
            bits -= 8;
            decoded[written++] = (byte)(buffer >> bits);
            buffer &= (1 << bits) - 1;
        }

        // What is left in the buffer are the unused trailing bits of the last character.
        if (buffer != 0) return false;
        bytes = decoded;
        return true;
    }

    private static int Base64UrlValue(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= 'a' and <= 'z' => c - 'a' + 26,
        >= '0' and <= '9' => c - '0' + 52,
        '-' => 62,
        '_' => 63,
        _ => -1,
    };
}
