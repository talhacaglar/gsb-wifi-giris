package com.gsbgiris.app;

import android.app.Activity;
import android.content.Context;
import android.graphics.Color;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.os.Bundle;
import android.text.SpannableStringBuilder;
import android.text.Spanned;
import android.text.style.ForegroundColorSpan;
import android.view.View;
import android.view.inputmethod.InputMethodManager;
import android.widget.Button;
import android.widget.EditText;
import android.widget.TextView;

/** Tek ekran: TC + sifre, "Giris Yap". Bilgiler kayitliysa uygulama acilinca kendiliginden giris yapar. */
public class MainActivity extends Activity {
    private EditText tcBox, pwBox;
    private Button loginBtn;
    private TextView logView;
    private final SpannableStringBuilder logText = new SpannableStringBuilder();
    private CredStore store;
    private volatile boolean running;

    @Override
    protected void onCreate(Bundle state) {
        super.onCreate(state);
        setContentView(R.layout.activity_main);
        tcBox = findViewById(R.id.tc);
        pwBox = findViewById(R.id.pw);
        loginBtn = findViewById(R.id.login);
        logView = findViewById(R.id.log);
        store = new CredStore(this);

        String[] saved = store.load();
        if (saved != null) {
            tcBox.setText(saved[0]);
            pwBox.setText(saved[1]);
        }
        loginBtn.setOnClickListener(v -> start());
        if (saved != null && state == null) start(); // kayitli bilgi varsa dokunmadan giris
    }

    private void start() {
        if (running) return;
        String tc = tcBox.getText().toString().trim();
        String pw = pwBox.getText().toString();
        if (tc.isEmpty() || pw.isEmpty()) {
            append(PortalClient.ERR, "TC ve şifreyi gir.");
            return;
        }
        try {
            store.save(tc, pw);
        } catch (Exception e) {
            append(PortalClient.WARN, "Bilgiler kaydedilemedi: " + e.getMessage());
        }
        hideKeyboard();
        running = true;
        loginBtn.setEnabled(false);
        loginBtn.setText("Giriş yapılıyor...");
        logText.clear();
        logView.setText("");

        new Thread(() -> {
            ConnectivityManager cm = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
            Network wifi = findWifi(cm);
            boolean ok = false;
            if (wifi == null) {
                post(PortalClient.ERR, "Wi-Fi'a bağlı değilsin. Önce GSBWIFI ağına bağlan.");
            } else {
                // Internet yokken Android istekleri mobil veriden gondermesin: her seyi Wi-Fi'a bagla.
                cm.bindProcessToNetwork(wifi);
                try {
                    ok = new PortalClient(this::post).run(tc, pw);
                } finally {
                    cm.bindProcessToNetwork(null);
                }
                if (ok) cm.reportNetworkConnectivity(wifi, true); // Android "internet yok" uyarisini hemen kaldirsin
            }
            final boolean done = ok;
            runOnUiThread(() -> {
                running = false;
                loginBtn.setEnabled(true);
                loginBtn.setText(done ? "Tekrar Dene" : "Giriş Yap");
                if (done) append(PortalClient.OK, "Hazır, internete bağlısın.");
            });
        }).start();
    }

    private static Network findWifi(ConnectivityManager cm) {
        for (Network n : cm.getAllNetworks()) {
            NetworkCapabilities c = cm.getNetworkCapabilities(n);
            if (c != null && c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return n;
        }
        return null;
    }

    private void post(int kind, String msg) {
        runOnUiThread(() -> append(kind, msg));
    }

    private void append(int kind, String msg) {
        String prefix = kind == PortalClient.OK ? "✔ " : kind == PortalClient.WARN ? "! " : kind == PortalClient.ERR ? "✖ " : "• ";
        int start = logText.length();
        logText.append(prefix).append(msg).append("\n");
        int color = kind == PortalClient.OK ? Color.rgb(46, 160, 67)
                : kind == PortalClient.WARN ? Color.rgb(210, 140, 20)
                : kind == PortalClient.ERR ? Color.rgb(215, 58, 73) : 0;
        if (color != 0) logText.setSpan(new ForegroundColorSpan(color), start, logText.length(), Spanned.SPAN_EXCLUSIVE_EXCLUSIVE);
        logView.setText(logText);
    }

    private void hideKeyboard() {
        View v = getCurrentFocus();
        if (v != null) {
            InputMethodManager imm = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
            imm.hideSoftInputFromWindow(v.getWindowToken(), 0);
        }
    }
}
