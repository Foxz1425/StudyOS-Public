// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Reversible at-rest encryption for user-supplied secrets (the AI provider API key). The app has
/// no DataProtection key ring configured (and must not write one to the C: drive), so the instance
/// key lives in <see cref="InstanceInfoEntity"/> as 32 random bytes, and values are sealed with
/// AES-256-GCM (nonce + tag + ciphertext, base64). A database copy therefore stays decryptable -
/// which is the point of a backup - but the plaintext key never leaves the server: the DTO only
/// exposes a last-four hint, and the key is not written to logs.
/// </summary>
public sealed class SecretBox(StudyLifeDb db)
{
    private const string KeyName = "ai-key-secret";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly SemaphoreSlim KeyLock = new(1, 1);

    public async Task<string> ProtectAsync(string plaintext)
    {
        var key = await GetOrCreateKeyAsync();
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[bytes.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, bytes, cipher, tag);
        var payload = new byte[NonceSize + TagSize + cipher.Length];
        nonce.CopyTo(payload, 0);
        tag.CopyTo(payload, NonceSize);
        cipher.CopyTo(payload, NonceSize + TagSize);
        return Convert.ToBase64String(payload);
    }

    public async Task<string?> UnprotectAsync(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue)) return null;
        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(protectedValue);
        }
        catch (FormatException)
        {
            return null;
        }
        if (payload.Length <= NonceSize + TagSize) return null;
        var key = await GetOrCreateKeyAsync();
        var nonce = payload.AsSpan(0, NonceSize);
        var tag = payload.AsSpan(NonceSize, TagSize);
        var cipher = payload.AsSpan(NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
        return Encoding.UTF8.GetString(plain);
    }

    private async Task<byte[]> GetOrCreateKeyAsync()
    {
        var stored = await db.InstanceInfo.AsNoTracking()
            .Where(i => i.Key == KeyName).Select(i => i.Value).FirstOrDefaultAsync();
        if (stored is not null && TryDecode(stored, out var existing)) return existing;

        await KeyLock.WaitAsync();
        try
        {
            stored = await db.InstanceInfo.AsNoTracking()
                .Where(i => i.Key == KeyName).Select(i => i.Value).FirstOrDefaultAsync();
            if (stored is not null && TryDecode(stored, out existing)) return existing;

            var key = RandomNumberGenerator.GetBytes(32);
            db.InstanceInfo.Add(new InstanceInfoEntity { Key = KeyName, Value = Convert.ToBase64String(key) });
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // A concurrent request created it first - use the winner's key.
                db.ChangeTracker.Clear();
                var winner = await db.InstanceInfo.AsNoTracking()
                    .Where(i => i.Key == KeyName).Select(i => i.Value).FirstAsync();
                if (TryDecode(winner, out var winnerKey)) return winnerKey;
                throw;
            }
            return key;
        }
        finally
        {
            KeyLock.Release();
        }
    }

    private static bool TryDecode(string value, out byte[] key)
    {
        try
        {
            key = Convert.FromBase64String(value);
            return key.Length == 32;
        }
        catch (FormatException)
        {
            key = [];
            return false;
        }
    }
}
