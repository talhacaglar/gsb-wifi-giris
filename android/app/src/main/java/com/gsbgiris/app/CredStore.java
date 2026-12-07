package com.gsbgiris.app;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;

import java.nio.charset.StandardCharsets;
import java.security.KeyStore;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/** TC ve sifreyi Android Keystore anahtariyla (AES-GCM) sifreleyip saklar. Anahtar cihazdan cikamaz. */
final class CredStore {
    private static final String ALIAS = "gsbgiris-anahtar";
    private final SharedPreferences prefs;

    CredStore(Context ctx) {
        prefs = ctx.getSharedPreferences("bilgiler", Context.MODE_PRIVATE);
    }

    /** {tc, sifre} ya da kayit yoksa null. */
    String[] load() {
        String tc = prefs.getString("tc", null);
        String pw = prefs.getString("pw", null);
        if (tc == null || pw == null) return null;
        try {
            return new String[] { decrypt(tc), decrypt(pw) };
        } catch (Exception e) {
            return null;
        }
    }

    void save(String tc, String pw) throws Exception {
        prefs.edit().putString("tc", encrypt(tc)).putString("pw", encrypt(pw)).apply();
    }

    private static SecretKey key() throws Exception {
        KeyStore ks = KeyStore.getInstance("AndroidKeyStore");
        ks.load(null);
        if (ks.containsAlias(ALIAS)) {
            return ((KeyStore.SecretKeyEntry) ks.getEntry(ALIAS, null)).getSecretKey();
        }
        KeyGenerator g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        g.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .build());
        return g.generateKey();
    }

    private static String encrypt(String s) throws Exception {
        Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
        c.init(Cipher.ENCRYPT_MODE, key());
        byte[] ct = c.doFinal(s.getBytes(StandardCharsets.UTF_8));
        return Base64.encodeToString(c.getIV(), Base64.NO_WRAP) + ":" + Base64.encodeToString(ct, Base64.NO_WRAP);
    }

    private static String decrypt(String s) throws Exception {
        String[] p = s.split(":", 2);
        Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
        c.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(128, Base64.decode(p[0], Base64.NO_WRAP)));
        return new String(c.doFinal(Base64.decode(p[1], Base64.NO_WRAP)), StandardCharsets.UTF_8);
    }
}
