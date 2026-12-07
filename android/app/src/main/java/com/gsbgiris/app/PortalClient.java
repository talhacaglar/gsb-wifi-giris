package com.gsbgiris.app;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.CookieHandler;
import java.net.CookieManager;
import java.net.CookiePolicy;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * GSB WiFi portal girisi. Windows surumundeki (windows/GSBGiris.cs) mantigin Java karsiligi:
 * giris formunu sayfadan okur, doldurur, "baska cihazda oturum acik" durumunda o oturumu kapatip tekrar dener.
 */
final class PortalClient {
    interface Log { void line(int kind, String msg); }

    static final int INFO = 0, OK = 1, WARN = 2, ERR = 3;
    private static final String BASE = "https://wifi.gsb.gov.tr/";

    private final Log log;
    private String tc, pw;

    PortalClient(Log log) {
        this.log = log;
        CookieHandler.setDefault(new CookieManager(null, CookiePolicy.ACCEPT_ALL));
    }

    // ------------------------------------------------------------ akis
    boolean run(String tc, String pw) {
        this.tc = tc;
        this.pw = pw;
        log.line(INFO, "Portal kontrol ediliyor...");
        Page p = get(BASE + "index.html", 8000);
        if (p == null) {
            log.line(ERR, "GSB portalına ulaşılamadı. GSBWIFI ağına bağlı olduğundan emin ol.");
            return false;
        }
        if (isLoggedIn(p) && internetOk()) {
            log.line(OK, "Portala zaten giriş yapılmış, internet var.");
            return true;
        }
        if (!login()) return false;

        log.line(INFO, "İnternet bağlantısı bekleniyor...");
        for (int i = 0; i < 20; i++) {
            if (internetOk()) {
                log.line(OK, "İnternet bağlantısı var.");
                return true;
            }
            sleep(1000);
        }
        log.line(ERR, "Portala giriş yapıldı ama internet gelmedi. Biraz bekleyip tekrar dene.");
        return false;
    }

    private boolean login() {
        boolean triedTakeover = false;
        for (int attempt = 1; attempt <= 3; attempt++) {
            Page lp = get(BASE + "login.html", 15000);
            if (lp == null) { log.line(ERR, "Portal giriş sayfası açılamadı."); return false; }
            if (isLoggedIn(lp)) { log.line(OK, "Portala giriş yapıldı."); return true; }

            log.line(INFO, attempt == 1 ? "Portala giriş yapılıyor..." : "Portala tekrar giriş yapılıyor...");
            Page res = null;
            Form f = findLoginForm(parseForms(lp.html));
            if (f != null) res = submitFilled(lp, f, pickButton(f.buttons, LOGIN_BTN), true);
            if (res == null) {
                List<String[]> d = new ArrayList<>();
                d.add(new String[] { "j_username", tc });
                d.add(new String[] { "j_password", pw });
                d.add(new String[] { "submit", "Giriş" });
                res = post(BASE + "j_spring_security_check", d, lp.url, null);
            }
            if (res == null) { log.line(ERR, "Portal giriş isteğine yanıt vermedi."); return false; }
            if (isLoggedIn(res)) { log.line(OK, "Portala giriş yapıldı."); return true; }

            Page idx = get(BASE + "index.html", 15000);
            if (isLoggedIn(idx)) { log.line(OK, "Portala giriş yapıldı."); return true; }

            String msg = portalMessage(res.html);
            if (msg.isEmpty() && idx != null) msg = portalMessage(idx.html);
            if (!msg.isEmpty()) log.line(WARN, "Portal mesajı: " + msg);

            if (isSessionLimit(res.html, msg, res.url) || (idx != null && isSessionLimit(idx.html, "", idx.url))) {
                if (triedTakeover) {
                    log.line(ERR, "Diğer cihazdaki oturum kapatılamadı. O cihazda portaldan çıkış yapıp tekrar dene.");
                    return false;
                }
                triedTakeover = true;
                log.line(WARN, "Hesabın başka bir cihazda açık görünüyor, o oturum kapatılıyor...");
                if (endOtherSession(res) || (idx != null && endOtherSession(idx))) {
                    log.line(OK, "Diğer oturum için kapatma isteği gönderildi.");
                    sleep(3000);
                    attempt--;
                    continue;
                }
                log.line(ERR, "Diğer oturumu kapatacak bir seçenek bulunamadı. O cihazda portaldan çıkış yapıp tekrar dene.");
                return false;
            }
            if (isBadCredentials(res.html, msg)) {
                log.line(ERR, "TC kimlik no veya şifre hatalı görünüyor. Düzeltip tekrar dene.");
                return false;
            }
            if (attempt < 3) { log.line(WARN, "Giriş doğrulanamadı, tekrar deneniyor..."); sleep(2000); }
        }
        log.line(ERR, "Portala giriş yapılamadı.");
        return false;
    }

    private boolean endOtherSession(Page page) {
        Form bestForm = null; Field best = null; int bestScore = 0;
        for (Form f : parseForms(page.html)) {
            for (Field b : f.buttons) {
                int s = endScore(b);
                if (s > bestScore) { bestScore = s; best = b; bestForm = f; }
            }
        }
        Field bestLink = null; int linkScore = 0;
        for (Field a : parseLinks(page.html)) {
            int s = endScore(a);
            if (s > linkScore) { linkScore = s; bestLink = a; }
        }
        if (best != null && bestScore >= 3 && bestScore >= linkScore) {
            return submitFilled(page, bestForm, best, false) != null;
        }
        if (bestLink != null && linkScore >= 3) {
            return get(resolve(page.url, bestLink.href), 15000) != null;
        }
        return false;
    }

    private static int endScore(Field b) {
        if (!isActionable(b)) return 0;
        String t = fold(b.label() + " " + b.id + " " + b.name);
        int s = 0;
        if (find(t, "sonlandir|terminate|kill|dusur|logout|log out|sign ?out|disconnect|cikis|oturumu kapat|kick")) s += 3;
        if (find(t, "kapat|\\bend\\b|close")) s += 2;
        if (find(t, "oturum|session|cihaz|device|diger|other|baska|onceki|previous")) s += 2;
        if (find(t, "evet|\\byes\\b|devam|continue|onayla|confirm|tamam|\\bok\\b|zorla|force")) s += 2;
        if (find(t, "iptal|cancel|hayir|\\bno\\b|vazgec|geri|back|sifre|password|degistir|change|sss|faq|soru")) s -= 6;
        return s;
    }

    private static boolean isActionable(Field b) {
        String oc = b.onclick;
        boolean scripted = oc.contains("PrimeFaces.ab") || oc.contains("addSubmitParam") || oc.contains("mojarra.") || oc.contains("jsf.");
        if (b.tag.equals("a")) {
            return scripted || (!b.href.isEmpty() && !b.href.startsWith("#") && !b.href.toLowerCase(Locale.ROOT).startsWith("javascript"));
        }
        if (b.type.equals("reset")) return false;
        if (b.type.equals("button")) return scripted;
        return true;
    }

    // ------------------------------------------------------------ form doldurma
    private Page submitFilled(Page page, Form f, Field btn, boolean isLogin) {
        List<String[]> data = new ArrayList<>();
        Field pass = null;
        for (Field i : f.inputs) if (i.type.equals("password")) { pass = i; break; }
        Field user = pass != null ? pickUserField(f, pass) : null;
        if (isLogin && (pass == null || user == null)) return null;

        for (Field i : f.inputs) {
            if (i.name.isEmpty() || i.type.equals("file")) continue;
            if (i.type.equals("password")) data.add(new String[] { i.name, pw });
            else if (i == user) data.add(new String[] { i.name, tc });
            else if (i.type.equals("checkbox") || i.type.equals("radio")) {
                if (i.checked) data.add(new String[] { i.name, i.value.isEmpty() ? "on" : i.value });
            } else data.add(new String[] { i.name, i.value });
        }

        Map<String, String> headers = null;
        if (btn != null) {
            Matcher ab = Pattern.compile("PrimeFaces\\.ab\\(\\s*\\{([\\s\\S]*?)\\}\\s*\\)").matcher(btn.onclick);
            if (ab.find()) {
                String cfg = ab.group(1);
                String src = jsProp(cfg, "s");
                if (src.isEmpty()) src = !btn.id.isEmpty() ? btn.id : btn.name;
                String proc = jsProp(cfg, "p"), upd = jsProp(cfg, "u");
                data.add(new String[] { "javax.faces.partial.ajax", "true" });
                data.add(new String[] { "javax.faces.source", src });
                data.add(new String[] { "javax.faces.partial.execute", proc.isEmpty() ? "@all" : proc });
                if (!upd.isEmpty()) data.add(new String[] { "javax.faces.partial.render", upd });
                data.add(new String[] { src, src });
                headers = new LinkedHashMap<>();
                headers.put("Faces-Request", "partial/ajax");
                headers.put("X-Requested-With", "XMLHttpRequest");
            } else if (btn.onclick.contains("addSubmitParam")) {
                Matcher pm = Pattern.compile("addSubmitParam\\([^,]+,\\s*\\{([^}]*)\\}").matcher(btn.onclick);
                String part = pm.find() ? pm.group(1) : btn.onclick;
                Matcher m = Pattern.compile("'([^']+)'\\s*:\\s*'([^']*)'").matcher(part);
                while (m.find()) data.add(new String[] { m.group(1), m.group(2) });
            } else if (btn.type.equals("image") && !btn.name.isEmpty()) {
                data.add(new String[] { btn.name + ".x", "1" });
                data.add(new String[] { btn.name + ".y", "1" });
            } else if (!btn.name.isEmpty()) {
                data.add(new String[] { btn.name, !btn.value.isEmpty() ? btn.value : btn.text });
            }
        }

        String action = resolve(page.url, f.action.isEmpty() ? page.url : f.action);
        Page r;
        if (f.method.equals("get")) r = get(action + (action.contains("?") ? "&" : "?") + encode(data), 15000);
        else r = post(action, data, page.url, headers);

        if (r != null) {
            Matcher red = Pattern.compile("<redirect\\s+url\\s*=\\s*\"([^\"]+)\"", Pattern.CASE_INSENSITIVE).matcher(r.html);
            if (red.find()) r = get(resolve(r.url, decode(red.group(1))), 15000);
        }
        return r;
    }

    private static Field pickUserField(Form f, Field pass) {
        List<Field> c = new ArrayList<>();
        for (Field i : f.inputs) {
            if (!i.name.isEmpty() && (i.type.equals("text") || i.type.equals("email") || i.type.equals("tel") || i.type.equals("number"))) c.add(i);
        }
        for (Field i : c) if (find(fold(i.name + " " + i.id), "user|kullanici|\\btc|tckn|kimlik|login|uname|username")) return i;
        int pi = f.inputs.indexOf(pass);
        Field before = null;
        for (Field i : c) if (f.inputs.indexOf(i) < pi) before = i;
        return before != null ? before : (c.isEmpty() ? null : c.get(0));
    }

    private static final String LOGIN_BTN = "giris|login|log in|oturum ac|sign in|baglan|connect|gonder|submit|\\bgir\\b";

    private static Field pickButton(List<Field> buttons, String preferRx) {
        List<Field> ok = new ArrayList<>();
        for (Field b : buttons) if (isActionable(b)) ok.add(b);
        for (Field b : ok) if (find(fold(b.label() + " " + b.id + " " + b.name), preferRx)) return b;
        for (Field b : ok) if (!find(fold(b.label()), "sifre|password|unuttum|forgot|sss|faq|^(tr|en)$")) return b;
        return null;
    }

    private static Form findLoginForm(List<Form> forms) {
        Form best = null; int bestScore = -1;
        for (Form f : forms) {
            int pwCount = 0;
            for (Field i : f.inputs) if (i.type.equals("password")) pwCount++;
            if (pwCount == 0) continue;
            int s = 10 - (pwCount - 1) * 4;
            if (find(fold(f.id + " " + f.name + " " + f.action), "login|giris|security_check|auth")) s += 5;
            if (s > bestScore) { bestScore = s; best = f; }
        }
        return best;
    }

    // ------------------------------------------------------------ durum tespiti
    private static boolean isLoggedIn(Page p) {
        return p != null && (p.html.contains("servisUpdateForm") || p.html.contains("mainPanel:kota"));
    }

    private static final String SESS = "oturum|session|cihaz|device|baglanti|connection|login";
    private static final String LIMIT = "baska|diger|another|other|maksimum|maximum|limit|sinir|zaten|already|es ?zamanli|concurrent|aktif|active|acik oturum|kullanimda|in use|halihazirda|devam eden|mevcut";

    private static boolean isSessionLimit(String html, String msg, String url) {
        if (find(url == null ? "" : url.toLowerCase(Locale.ROOT), "maksimumcihaz|cihazhakki|maxdevice|sessionlimit")) return true;
        String t = fold(!msg.isEmpty() ? msg : visibleText(html));
        if (find(t, "maksimum giris|giris sayisi|cihaz hakk|birden fazla cihaz|onceki oturumunuzu")) return true;
        return find(t, "(" + SESS + ")[^.!?\\n|]{0,120}(" + LIMIT + ")|(" + LIMIT + ")[^.!?\\n|]{0,120}(" + SESS + ")");
    }

    private static boolean isBadCredentials(String html, String msg) {
        String t = fold(msg + " " + (msg.isEmpty() ? visibleText(html) : ""));
        return find(t, "bad credentials|(kullanici adi|sifre|parola|password|username|kimlik|credential)[^.!?\\n|]{0,60}(hatali|yanlis|gecersiz|incorrect|invalid|wrong)|(hatali|yanlis|gecersiz|incorrect|invalid|wrong)[^.!?\\n|]{0,60}(kullanici|sifre|parola|password|username|credential|giris|login)");
    }

    private static String portalMessage(String html) {
        LinkedHashSet<String> parts = new LinkedHashSet<>();
        Matcher m = Pattern.compile("\\b(?:summary|detail)\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"").matcher(html);
        while (m.find()) parts.add(jsUnescape(m.group(1)));
        m = Pattern.compile("<(span|div|li|p|label)\\b[^>]*class\\s*=\\s*\"[^\"]*(?:ui-messages?-(?:error|warn|info|fatal)|error|hata|alert|warning|uyari)[^\"]*\"[^>]*>([\\s\\S]*?)</\\1>", Pattern.CASE_INSENSITIVE).matcher(html);
        while (m.find()) parts.add(stripTags(m.group(2)));
        m = Pattern.compile("<div\\b[^>]*class\\s*=\\s*\"[^\"]*ui-dialog-content[^\"]*\"[^>]*>([\\s\\S]*?)</div>", Pattern.CASE_INSENSITIVE).matcher(html);
        while (m.find()) parts.add(stripTags(m.group(1)));

        StringBuilder sb = new StringBuilder();
        for (String x : parts) {
            String c = decode(x).replaceAll("\\s+", " ").trim();
            if (c.length() <= 1 || find(fold(c), "^(loading|yukleniyor|lutfen bekleyin|yes|no|evet|hayir)\\b")) continue;
            if (sb.length() > 0) sb.append(" | ");
            sb.append(c);
        }
        String all = sb.toString();
        return all.length() > 300 ? all.substring(0, 300) + "..." : all;
    }

    // ------------------------------------------------------------ HTML ayristirma
    static final class Page { String url = "", html = ""; int status; }

    static final class Field {
        String tag = "", type = "", name = "", id = "", value = "", text = "", onclick = "", href = "", title = "";
        boolean checked;
        String label() { return (text + " " + value + " " + title).trim(); }
    }

    static final class Form {
        String id = "", name = "", action = "", method = "get";
        final List<Field> inputs = new ArrayList<>();
        final List<Field> buttons = new ArrayList<>();
    }

    private static final Pattern FORM = Pattern.compile("<form\\b([^>]*)>([\\s\\S]*?)</form>", Pattern.CASE_INSENSITIVE);
    private static final Pattern INPUT = Pattern.compile("<input\\b((?:[^>\"']|\"[^\"]*\"|'[^']*')*)>", Pattern.CASE_INSENSITIVE);
    private static final Pattern BUTTON = Pattern.compile("<button\\b((?:[^>\"']|\"[^\"]*\"|'[^']*')*)>([\\s\\S]*?)</button>", Pattern.CASE_INSENSITIVE);
    private static final Pattern LINK = Pattern.compile("<a\\b((?:[^>\"']|\"[^\"]*\"|'[^']*')*)>([\\s\\S]*?)</a>", Pattern.CASE_INSENSITIVE);
    private static final Pattern ATTR = Pattern.compile("([^\\s=/>\"']+)(?:\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+)))?");

    private static Map<String, String> attrs(String s) {
        Map<String, String> d = new LinkedHashMap<>();
        Matcher m = ATTR.matcher(s);
        while (m.find()) {
            String k = m.group(1).toLowerCase(Locale.ROOT);
            String v = m.group(2) != null ? m.group(2) : m.group(3) != null ? m.group(3) : m.group(4) != null ? m.group(4) : "";
            if (!d.containsKey(k)) d.put(k, decode(v));
        }
        return d;
    }

    private static String a(Map<String, String> d, String k) {
        String v = d.get(k);
        return v == null ? "" : v;
    }

    private static List<Form> parseForms(String html) {
        List<Form> list = new ArrayList<>();
        Matcher fm = FORM.matcher(unwrapCdata(html));
        while (fm.find()) {
            Map<String, String> fa = attrs(fm.group(1));
            Form f = new Form();
            f.id = a(fa, "id"); f.name = a(fa, "name"); f.action = a(fa, "action");
            f.method = a(fa, "method").toLowerCase(Locale.ROOT);
            if (f.method.isEmpty()) f.method = "get";
            String body = fm.group(2);

            Matcher im = INPUT.matcher(body);
            while (im.find()) {
                Map<String, String> at = attrs(im.group(1));
                Field x = new Field();
                x.tag = "input"; x.type = a(at, "type").toLowerCase(Locale.ROOT); x.name = a(at, "name"); x.id = a(at, "id");
                x.value = a(at, "value"); x.onclick = a(at, "onclick"); x.title = a(at, "title"); x.checked = at.containsKey("checked");
                if (x.type.isEmpty()) x.type = "text";
                if (x.type.equals("submit") || x.type.equals("image") || x.type.equals("button") || x.type.equals("reset")) f.buttons.add(x);
                else f.inputs.add(x);
            }
            Matcher bm = BUTTON.matcher(body);
            while (bm.find()) {
                Map<String, String> at = attrs(bm.group(1));
                Field x = new Field();
                x.tag = "button"; x.type = a(at, "type").toLowerCase(Locale.ROOT); x.name = a(at, "name"); x.id = a(at, "id");
                x.value = a(at, "value"); x.onclick = a(at, "onclick"); x.title = a(at, "title"); x.text = stripTags(bm.group(2));
                if (x.type.isEmpty()) x.type = "submit";
                f.buttons.add(x);
            }
            Matcher lm = LINK.matcher(body);
            while (lm.find()) {
                Map<String, String> at = attrs(lm.group(1));
                if (a(at, "onclick").isEmpty()) continue;
                Field x = new Field();
                x.tag = "a"; x.type = "link"; x.id = a(at, "id"); x.name = a(at, "name"); x.onclick = a(at, "onclick");
                x.href = a(at, "href"); x.title = a(at, "title") + " " + a(at, "aria-label"); x.text = stripTags(lm.group(2));
                f.buttons.add(x);
            }
            list.add(f);
        }
        return list;
    }

    private static List<Field> parseLinks(String html) {
        List<Field> list = new ArrayList<>();
        Matcher lm = LINK.matcher(unwrapCdata(html));
        while (lm.find()) {
            Map<String, String> at = attrs(lm.group(1));
            if (!a(at, "onclick").isEmpty()) continue;
            Field x = new Field();
            x.tag = "a"; x.type = "link"; x.id = a(at, "id"); x.href = a(at, "href"); x.title = a(at, "title");
            x.text = stripTags(lm.group(2));
            list.add(x);
        }
        return list;
    }

    private static String unwrapCdata(String s) { return s.replace("<![CDATA[", "").replace("]]>", ""); }

    private static String stripTags(String s) {
        s = s.replaceAll("(?i)<script[\\s\\S]*?</script>", " ").replaceAll("<[^>]+>", " ");
        return decode(s).replaceAll("\\s+", " ").trim();
    }

    private static String visibleText(String html) {
        if (html == null) return "";
        return stripTags(unwrapCdata(html).replaceAll("(?i)<(script|style)[\\s\\S]*?</\\1>", " "));
    }

    private static String jsProp(String cfg, String name) {
        Matcher m = Pattern.compile("(?:^|[{,\\s])" + Pattern.quote(name) + "\\s*:\\s*(?:\"([^\"]*)\"|'([^']*)')").matcher(cfg);
        if (!m.find()) return "";
        return m.group(1) != null ? m.group(1) : m.group(2);
    }

    private static String jsUnescape(String s) {
        Matcher m = Pattern.compile("\\\\u([0-9a-fA-F]{4})").matcher(s);
        StringBuffer sb = new StringBuffer();
        while (m.find()) m.appendReplacement(sb, Matcher.quoteReplacement(String.valueOf((char) Integer.parseInt(m.group(1), 16))));
        m.appendTail(sb);
        return sb.toString().replace("\\n", " ").replace("\\\"", "\"").replace("\\'", "'").replace("\\/", "/").replace("\\\\", "\\");
    }

    private static String decode(String s) {
        if (s.indexOf('&') < 0) return s;
        Matcher m = Pattern.compile("&(#[xX][0-9a-fA-F]+|#\\d+|amp|lt|gt|quot|apos|nbsp);").matcher(s);
        StringBuffer sb = new StringBuffer();
        while (m.find()) {
            String e = m.group(1), r;
            if (e.startsWith("#x") || e.startsWith("#X")) r = String.valueOf((char) Integer.parseInt(e.substring(2), 16));
            else if (e.startsWith("#")) r = String.valueOf((char) Integer.parseInt(e.substring(1)));
            else if (e.equals("amp")) r = "&";
            else if (e.equals("lt")) r = "<";
            else if (e.equals("gt")) r = ">";
            else if (e.equals("quot")) r = "\"";
            else if (e.equals("apos")) r = "'";
            else r = " ";
            m.appendReplacement(sb, Matcher.quoteReplacement(r));
        }
        m.appendTail(sb);
        return sb.toString();
    }

    /** Turkce karakterleri ASCII'ye indirip kucuk harfe cevirir. */
    private static String fold(String s) {
        if (s == null) return "";
        s = s.toLowerCase(new Locale("tr", "TR")).replace("\u0307", "");
        StringBuilder b = new StringBuilder(s.length());
        for (char c : s.toCharArray()) {
            switch (c) {
                case '\u0131': b.append('i'); break; // ı
                case '\u011f': b.append('g'); break; // ğ
                case '\u00fc': b.append('u'); break; // ü
                case '\u015f': b.append('s'); break; // ş
                case '\u00f6': b.append('o'); break; // ö
                case '\u00e7': b.append('c'); break; // ç
                case '\u00e2': b.append('a'); break;
                case '\u00ee': b.append('i'); break;
                case '\u00fb': b.append('u'); break;
                default: b.append(c);
            }
        }
        return b.toString();
    }

    private static boolean find(String text, String rx) { return Pattern.compile(rx).matcher(text).find(); }

    // ------------------------------------------------------------ HTTP
    private Page get(String url, int timeout) { return send("GET", url, null, null, null, timeout); }

    private Page post(String url, List<String[]> data, String referer, Map<String, String> headers) {
        return send("POST", url, encode(data), referer, headers, 20000);
    }

    private Page send(String method, String url, String body, String referer, Map<String, String> headers, int timeout) {
        HttpURLConnection c = null;
        try {
            c = (HttpURLConnection) new URL(url).openConnection();
            c.setRequestMethod(method);
            c.setInstanceFollowRedirects(true);
            c.setConnectTimeout(timeout);
            c.setReadTimeout(timeout);
            c.setUseCaches(false);
            c.setRequestProperty("User-Agent", "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Mobile Safari/537.36");
            c.setRequestProperty("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            c.setRequestProperty("Accept-Language", "tr-TR,tr;q=0.9,en;q=0.8");
            if (referer != null) c.setRequestProperty("Referer", referer);
            if (headers != null) for (Map.Entry<String, String> h : headers.entrySet()) c.setRequestProperty(h.getKey(), h.getValue());
            if (body != null) {
                byte[] b = body.getBytes(StandardCharsets.UTF_8);
                c.setDoOutput(true);
                c.setRequestProperty("Content-Type", "application/x-www-form-urlencoded");
                c.setFixedLengthStreamingMode(b.length);
                try (OutputStream o = c.getOutputStream()) { o.write(b); }
            }
            Page p = new Page();
            p.status = c.getResponseCode();
            InputStream in = p.status >= 400 ? c.getErrorStream() : c.getInputStream();
            p.html = in == null ? "" : readAll(in);
            p.url = c.getURL().toString();
            return p;
        } catch (Exception e) {
            return null;
        } finally {
            if (c != null) c.disconnect();
        }
    }

    private static boolean internetOk() {
        HttpURLConnection c = null;
        try {
            c = (HttpURLConnection) new URL("https://www.google.com/generate_204").openConnection();
            c.setInstanceFollowRedirects(false);
            c.setConnectTimeout(4000);
            c.setReadTimeout(4000);
            c.setUseCaches(false);
            return c.getResponseCode() == 204;
        } catch (Exception e) {
            return false;
        } finally {
            if (c != null) c.disconnect();
        }
    }

    private static String readAll(InputStream in) throws Exception {
        try (InputStream is = in) {
            ByteArrayOutputStream bo = new ByteArrayOutputStream();
            byte[] buf = new byte[8192];
            int n;
            while ((n = is.read(buf)) > 0) bo.write(buf, 0, n);
            return new String(bo.toByteArray(), StandardCharsets.UTF_8);
        }
    }

    private static String encode(List<String[]> data) {
        StringBuilder sb = new StringBuilder();
        try {
            for (String[] kv : data) {
                if (sb.length() > 0) sb.append('&');
                sb.append(URLEncoder.encode(kv[0], "UTF-8")).append('=').append(URLEncoder.encode(kv[1] == null ? "" : kv[1], "UTF-8"));
            }
        } catch (Exception ignored) { }
        return sb.toString();
    }

    private static String resolve(String base, String rel) {
        try { return new URL(new URL(base), rel).toString(); } catch (Exception e) { return rel; }
    }

    private static void sleep(long ms) {
        try { Thread.sleep(ms); } catch (InterruptedException ignored) { }
    }
}
