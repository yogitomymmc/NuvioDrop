package com.nuviodrop.sender;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;

import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class PairKeys {
    private static final String ALIAS = "NuvioDrop.Pairings";
    private final SharedPreferences storage;

    PairKeys(Context context) { storage = context.getSharedPreferences("trusted_receivers", Context.MODE_PRIVATE); }

    String read(Wire.Peer peer) {
        String encoded = storage.getString(peer.pin, null);
        if (encoded == null) return null;
        try {
            byte[] value = Base64.decode(encoded, Base64.NO_WRAP);
            ByteBuffer packed = ByteBuffer.wrap(value);
            byte[] iv = new byte[12], ciphertext = new byte[value.length - 12];
            packed.get(iv);
            packed.get(ciphertext);
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(128, iv));
            cipher.updateAAD(peer.pin.getBytes(StandardCharsets.US_ASCII));
            String decoded = new String(cipher.doFinal(ciphertext), StandardCharsets.US_ASCII);
            return Wire.validKey(decoded) ? decoded : null;
        } catch (Exception error) {
            return null;
        }
    }

    void save(Wire.Peer peer, String secret) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, key());
        cipher.updateAAD(peer.pin.getBytes(StandardCharsets.US_ASCII));
        byte[] iv = cipher.getIV();
        if (iv.length != 12) throw new IllegalStateException("Неверный размер IV");
        byte[] value = cipher.doFinal(secret.getBytes(StandardCharsets.US_ASCII));
        byte[] packed = ByteBuffer.allocate(iv.length + value.length).put(iv).put(value).array();
        if (!storage.edit().putString(peer.pin, Base64.encodeToString(packed, Base64.NO_WRAP)).commit()) {
            throw new IllegalStateException("Не удалось сохранить сопряжение.");
        }
    }

    void forgetAll() { storage.edit().clear().apply(); }

    private static SecretKey key() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(ALIAS)) return (SecretKey) store.getKey(ALIAS, null);
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(ALIAS,
                KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());
        return generator.generateKey();
    }
}
