// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;

import java.nio.charset.StandardCharsets;
import java.security.Key;
import java.security.KeyStore;
import java.util.UUID;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * D7 device credential storage, independent from the WebView session.
 *
 * <p>The stable device key is a non-secret opaque id kept in app-private SharedPreferences. The
 * device token is encrypted with an Android Keystore AES-256/GCM key (the key never leaves the
 * Keystore) and only the IV/ciphertext/expiry are written to SharedPreferences. A token is never
 * logged, never written to D4's state JSON and never read from localStorage/cookies. Corrupt,
 * undecryptable or wrongly-shaped values are dropped and reported as "no token".
 */
public final class ReminderDeviceCredentialStore {
    private static final String PREFS = "studyos_reminder_device";
    private static final String KEY_DEVICE_KEY = "deviceKey";
    private static final String KEY_TOKEN_IV = "tokenIv";
    private static final String KEY_TOKEN_CIPHERTEXT = "tokenCiphertext";
    private static final String KEY_EXPIRES_AT = "tokenExpiresAtEpochMs";
    private static final String ANDROID_KEYSTORE = "AndroidKeyStore";
    private static final String KEY_ALIAS = "studyos_reminder_device_token_v1";
    private static final String TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int GCM_IV_BYTES = 12;
    private static final int GCM_TAG_BITS = 128;

    private final Context appContext;
    private final SharedPreferences prefs;

    public ReminderDeviceCredentialStore(Context context) {
        if (context == null) throw new IllegalArgumentException("context");
        Context app = context.getApplicationContext();
        this.appContext = app == null ? context : app;
        this.prefs = appContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    /** Stable opaque key (UUID, 36 chars) for POST /api/reminder-sync/devices. */
    public synchronized String getOrCreateDeviceKey() {
        String existing = prefs.getString(KEY_DEVICE_KEY, null);
        if (ReminderRefreshPolicy.isValidDeviceKey(existing)) return existing;
        String created = UUID.randomUUID().toString();
        prefs.edit().putString(KEY_DEVICE_KEY, created).apply();
        return created;
    }

    /**
     * @return the decrypted device token, or null when absent/corrupt/undecryptable. A bad value
     *         is removed from SharedPreferences before returning.
     */
    public synchronized String getToken() {
        String iv = prefs.getString(KEY_TOKEN_IV, null);
        String ciphertext = prefs.getString(KEY_TOKEN_CIPHERTEXT, null);
        if (iv == null && ciphertext == null) return null;
        try {
            if (iv == null || ciphertext == null) {
                throw new IllegalStateException("credential_partial");
            }
            byte[] ivBytes = Base64.decode(iv, Base64.NO_WRAP);
            byte[] cipherBytes = Base64.decode(ciphertext, Base64.NO_WRAP);
            if (ivBytes.length != GCM_IV_BYTES || cipherBytes.length <= GCM_TAG_BITS / 8) {
                throw new IllegalStateException("credential_format");
            }
            Cipher cipher = Cipher.getInstance(TRANSFORMATION);
            cipher.init(Cipher.DECRYPT_MODE, getOrCreateSecretKey(),
                    new GCMParameterSpec(GCM_TAG_BITS, ivBytes));
            String token = new String(cipher.doFinal(cipherBytes), StandardCharsets.UTF_8);
            if (!ReminderRefreshPolicy.isValidDeviceToken(token)) {
                throw new IllegalStateException("credential_format");
            }
            return token;
        } catch (Exception e) {
            clearTokenValues();
            return null;
        }
    }

    public synchronized boolean hasCredential() {
        return getToken() != null;
    }

    /** @return local expiry epoch ms, or 0 when there is no stored credential. */
    public synchronized long getExpiresAtEpochMs() {
        if (!hasStoredToken()) return 0L;
        return prefs.getLong(KEY_EXPIRES_AT, 0L);
    }

    /**
     * Encrypts and stores a token. Only a syntactically valid {@code srd_} token with a positive
     * expiry is accepted; on encryption failure the Keystore entry is recreated once.
     */
    public synchronized boolean saveCredential(String token, long expiresAtEpochMs) {
        if (!ReminderRefreshPolicy.isValidDeviceToken(token) || expiresAtEpochMs <= 0L) {
            return false;
        }
        for (int attempt = 0; attempt < 2; attempt++) {
            try {
                Cipher cipher = Cipher.getInstance(TRANSFORMATION);
                cipher.init(Cipher.ENCRYPT_MODE, getOrCreateSecretKey());
                byte[] iv = cipher.getIV();
                byte[] encrypted = cipher.doFinal(token.getBytes(StandardCharsets.UTF_8));
                if (iv == null || iv.length != GCM_IV_BYTES || encrypted == null) {
                    throw new IllegalStateException("credential_encrypt");
                }
                prefs.edit()
                        .putString(KEY_TOKEN_IV, Base64.encodeToString(iv, Base64.NO_WRAP))
                        .putString(KEY_TOKEN_CIPHERTEXT, Base64.encodeToString(encrypted, Base64.NO_WRAP))
                        .putLong(KEY_EXPIRES_AT, expiresAtEpochMs)
                        .apply();
                ReminderBackgroundStatus.recordCredential(appContext, true, expiresAtEpochMs);
                return true;
            } catch (Exception e) {
                // A permanently invalidated/incompatible Keystore entry is recreated on retry.
                deleteSecretKey();
            }
        }
        return false;
    }

    /** Slides the locally remembered expiry without re-encrypting the token. */
    public synchronized boolean updateExpiry(long expiresAtEpochMs) {
        if (expiresAtEpochMs <= 0L || !hasStoredToken()) return false;
        prefs.edit().putLong(KEY_EXPIRES_AT, expiresAtEpochMs).apply();
        ReminderBackgroundStatus.recordCredential(appContext, true, expiresAtEpochMs);
        return true;
    }

    /** Removes the token/expiry (and any bad ciphertext) but keeps the stable device key. */
    public synchronized void clearToken() {
        clearTokenValues();
    }

    /** Removes device key, token and the Keystore entry (used only for full reset). */
    public synchronized void clearAll() {
        prefs.edit().clear().apply();
        deleteSecretKey();
        ReminderBackgroundStatus.recordCredential(appContext, false, 0L);
    }

    private boolean hasStoredToken() {
        return prefs.getString(KEY_TOKEN_IV, null) != null
                && prefs.getString(KEY_TOKEN_CIPHERTEXT, null) != null;
    }

    private void clearTokenValues() {
        prefs.edit()
                .remove(KEY_TOKEN_IV)
                .remove(KEY_TOKEN_CIPHERTEXT)
                .remove(KEY_EXPIRES_AT)
                .apply();
        ReminderBackgroundStatus.recordCredential(appContext, false, 0L);
    }

    private SecretKey getOrCreateSecretKey() throws Exception {
        KeyStore keyStore = KeyStore.getInstance(ANDROID_KEYSTORE);
        keyStore.load(null);
        Key existing = keyStore.containsAlias(KEY_ALIAS) ? keyStore.getKey(KEY_ALIAS, null) : null;
        if (existing instanceof SecretKey) return (SecretKey) existing;
        if (existing != null) keyStore.deleteEntry(KEY_ALIAS);

        KeyGenerator generator = KeyGenerator.getInstance(
                KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE);
        generator.init(new KeyGenParameterSpec.Builder(
                KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .setRandomizedEncryptionRequired(true)
                .build());
        return generator.generateKey();
    }

    private void deleteSecretKey() {
        try {
            KeyStore keyStore = KeyStore.getInstance(ANDROID_KEYSTORE);
            keyStore.load(null);
            if (keyStore.containsAlias(KEY_ALIAS)) keyStore.deleteEntry(KEY_ALIAS);
        } catch (Exception ignored) {
            // Best effort: a missing/unavailable Keystore simply means the next save recreates it.
        }
    }
}
