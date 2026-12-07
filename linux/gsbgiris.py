#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
GSB WiFi Giris (Linux) - GSB/KYK WiFi portalina tek tikla giris.

Akis (Windows surumuyle ayni):
  1. Ilk is VPN'e (Cloudflare WARP / WireGuard) bakar; aciksa kapatir.
  2. GSB DNS portal adini cozemezse bilinen portal adresini kullanir (root gerekmez).
  3. Portala giris yapar; hesap baska cihazda aciksa o oturumu kapatip tekrar dener.
  4. Internet gelince VPN'i acar ve tunelin gercekten calistigini (warp=on) dogrular.

Yalnizca Python 3 standart kutuphanesi kullanir. Resmi degildir.
"""
import getpass
import html as htmllib
import http.client
import http.cookiejar
import json
import os
import re
import shutil
import socket
import ssl
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

PORTAL_BASE = os.environ.get("GSBGIRIS_TEST_PORTAL") or "https://wifi.gsb.gov.tr/"
PORTAL_HOST = urllib.parse.urlsplit(PORTAL_BASE).hostname
DEFAULT_PORTAL_IP = "10.106.7.25"
TEST_MODE = bool(os.environ.get("GSBGIRIS_TEST_PORTAL"))

XDG_CONFIG = os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config")
XDG_STATE = os.environ.get("XDG_STATE_HOME") or os.path.expanduser("~/.local/state")
CONF_DIR = os.path.join(XDG_CONFIG, "gsbgiris" + ("-test" if TEST_MODE else ""))
STATE_DIR = os.path.join(XDG_STATE, "gsbgiris" + ("-test" if TEST_MODE else ""))
CONF_FILE = os.path.join(CONF_DIR, "ayarlar.conf")
CRED_FILE = os.path.join(CONF_DIR, "bilgiler.json")
LOG_FILE = os.path.join(STATE_DIR, "kayit.txt")
SECRET_ATTRS = ["service", "gsbgiris" + ("-test" if TEST_MODE else ""), "kind", "bilgiler"]

TC = PW = None
TTY = sys.stdout.isatty()

# ------------------------------------------------------------------ cikti / kayit
def _c(code, s):
    return "\033[%sm%s\033[0m" % (code, s) if TTY else s

def mask(s):
    s = str(s)
    if PW and len(PW) >= 3:
        s = s.replace(PW, "***SIFRE***").replace(urllib.parse.quote_plus(PW), "***SIFRE***")
    if TC and len(TC) >= 4:
        s = s.replace(TC, "***TC***")
    return s

def log(s):
    try:
        with open(LOG_FILE, "a", encoding="utf-8") as f:
            f.write(mask(s) + "\n")
    except OSError:
        pass

def info(s): print(" " + s); log(" " + s)
def ok(s): print(_c("32", "✔ " + s)); log("✔ " + s)
def warn(s): print(_c("33", "! " + s)); log("! " + s)
def err(s): print(_c("31", "✖ " + s)); log("✖ " + s)

# ------------------------------------------------------------------ portal adi yedegi
# GSB DNS'i portal adina bazen yanit vermiyor. O zaman bu islem icinde bilinen adrese yonlendir
# (SNI/sertifika yine wifi.gsb.gov.tr ile dogrulanir; /etc/hosts'a dokunulmaz).
_orig_gai = socket.getaddrinfo
_fallback_used = [False]

def _portal_ip():
    try:
        with open(os.path.join(STATE_DIR, "portal-ip.txt")) as f:
            ip = f.read().strip()
        socket.inet_aton(ip)
        return ip
    except (OSError, ValueError, socket.error):
        return DEFAULT_PORTAL_IP

def _gai(host, *a, **k):
    try:
        res = _orig_gai(host, *a, **k)
        if host == PORTAL_HOST and not TEST_MODE:
            for r in res:
                ip = r[4][0]
                if r[0] == socket.AF_INET and ip.startswith("10."):
                    try:
                        with open(os.path.join(STATE_DIR, "portal-ip.txt"), "w") as f:
                            f.write(ip)
                    except OSError:
                        pass
                    break
        return res
    except socket.gaierror:
        if host == PORTAL_HOST and not TEST_MODE:
            ip = _portal_ip()
            if not _fallback_used[0]:
                _fallback_used[0] = True
                warn("GSB DNS portal adresini çözemedi; bilinen adres kullanılıyor (%s)." % ip)
            return _orig_gai(ip, *a, **k)
        raise

socket.getaddrinfo = _gai

# ------------------------------------------------------------------ HTTP
class Page(object):
    def __init__(self, url, status, html):
        self.url, self.status, self.html = url, status, html

_jar = http.cookiejar.CookieJar()
_opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(_jar),
                                      urllib.request.HTTPSHandler(context=ssl.create_default_context()))
UA = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36"
_step = [0]

def send(method, url, data=None, referer=None, headers=None, timeout=15):
    _step[0] += 1
    body = urllib.parse.urlencode(data).encode("utf-8") if data is not None else None
    req = urllib.request.Request(url, data=body, method=method)
    req.add_header("User-Agent", UA)
    req.add_header("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8")
    req.add_header("Accept-Language", "tr-TR,tr;q=0.9,en;q=0.8")
    if body is not None:
        req.add_header("Content-Type", "application/x-www-form-urlencoded")
    if referer:
        req.add_header("Referer", referer)
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    try:
        try:
            r = _opener.open(req, timeout=timeout)
            status, final, raw = r.status, r.geturl(), r.read()
        except urllib.error.HTTPError as e:
            status, final, raw = e.code, e.geturl() or url, e.read() or b""
        page = Page(final, status, raw.decode("utf-8", "replace"))
        log("[%d] %s %s -> %d %s (%d karakter)" % (_step[0], method, url, status, final, len(page.html)))
        if data is not None:
            log("      gönderilen: " + "&".join("%s=%s" % (k, "***" if v in (TC, PW) and v else (v if len(v) <= 40 else v[:20] + "..."))
                                                for k, v in data))
        return page
    except Exception as e:  # ag hatalari
        log("[%d] %s %s -> HATA: %s" % (_step[0], method, url, e))
        return None

def get(url, timeout=15): return send("GET", url, timeout=timeout)
def post(url, data, referer=None, headers=None): return send("POST", url, data, referer, headers, 20)

def probe(host, path, expect_status, expect_body=None, timeout=4):
    try:
        c = http.client.HTTPConnection(host, 80, timeout=timeout)
        c.request("GET", path, headers={"User-Agent": UA, "Cache-Control": "no-cache"})
        r = c.getresponse()
        b = r.read(200).decode("utf-8", "replace").strip()
        c.close()
        return r.status == expect_status and (expect_body is None or b == expect_body)
    except Exception:
        return False

def internet_ok():
    return (probe("connectivitycheck.gstatic.com", "/generate_204", 204)
            or probe("www.msftconnecttest.com", "/connecttest.txt", 200, "Microsoft Connect Test"))

def wait_internet(seconds):
    end = time.time() + seconds
    while time.time() < end:
        if internet_ok():
            return True
        time.sleep(1)
    return internet_ok()

def wait_for_portal():
    for i in range(15):
        p = get(PORTAL_BASE + "index.html", 5)
        if p is not None and p.status < 500:
            return p
        if internet_ok():
            return None  # internet varsa portali beklemeye gerek yok
        if i == 0:
            warn("Portala ulaşılamıyor; Wi-Fi bağlantısı bekleniyor (30 sn'ye kadar)...")
        time.sleep(2)
    return None

# ------------------------------------------------------------------ HTML ayristirma
_FORM = re.compile(r"<form\b([^>]*)>([\s\S]*?)</form>", re.I)
_INPUT = re.compile(r"<input\b((?:[^>\"']|\"[^\"]*\"|'[^']*')*)>", re.I)
_BUTTON = re.compile(r"<button\b((?:[^>\"']|\"[^\"]*\"|'[^']*')*)>([\s\S]*?)</button>", re.I)
_LINK = re.compile(r"<a\b((?:[^>\"']|\"[^\"]*\"|'[^']*')*)>([\s\S]*?)</a>", re.I)
_ATTR = re.compile(r"([^\s=/>\"']+)(?:\s*=\s*(?:\"([^\"]*)\"|'([^']*)'|([^\s>]+)))?")

class Field(object):
    def __init__(self, tag, **kw):
        self.tag = tag
        for k in ("type", "name", "id", "value", "text", "onclick", "href", "title"):
            setattr(self, k, kw.get(k, "") or "")
        self.checked = kw.get("checked", False)

    def label(self):
        return (self.text + " " + self.value + " " + self.title).strip()

class Form(object):
    def __init__(self, id_, name, action, method):
        self.id, self.name, self.action, self.method = id_, name, action, method
        self.inputs, self.buttons = [], []

def attrs(s):
    d = {}
    for m in _ATTR.finditer(s):
        k = m.group(1).lower()
        v = next((g for g in m.groups()[1:] if g is not None), "")
        d.setdefault(k, htmllib.unescape(v))
    return d

def unwrap_cdata(s): return s.replace("<![CDATA[", "").replace("]]>", "")

def strip_tags(s):
    s = re.sub(r"(?i)<script[\s\S]*?</script>", " ", s)
    s = re.sub(r"<[^>]+>", " ", s)
    return re.sub(r"\s+", " ", htmllib.unescape(s)).strip()

def visible_text(h):
    if not h:
        return ""
    return strip_tags(re.sub(r"(?i)<(script|style)[\s\S]*?</\1>", " ", unwrap_cdata(h)))

def parse_forms(h):
    forms = []
    for fm in _FORM.finditer(unwrap_cdata(h)):
        fa = attrs(fm.group(1))
        f = Form(fa.get("id", ""), fa.get("name", ""), fa.get("action", ""), (fa.get("method") or "get").lower())
        body = fm.group(2)
        for im in _INPUT.finditer(body):
            at = attrs(im.group(1))
            x = Field("input", type=(at.get("type") or "text").lower(), name=at.get("name"), id=at.get("id"),
                      value=at.get("value"), onclick=at.get("onclick"), title=at.get("title"), checked="checked" in at)
            (f.buttons if x.type in ("submit", "image", "button", "reset") else f.inputs).append(x)
        for bm in _BUTTON.finditer(body):
            at = attrs(bm.group(1))
            f.buttons.append(Field("button", type=(at.get("type") or "submit").lower(), name=at.get("name"), id=at.get("id"),
                                   value=at.get("value"), onclick=at.get("onclick"), title=at.get("title"),
                                   text=strip_tags(bm.group(2))))
        for lm in _LINK.finditer(body):
            at = attrs(lm.group(1))
            if not at.get("onclick"):
                continue
            f.buttons.append(Field("a", type="link", id=at.get("id"), name=at.get("name"), onclick=at.get("onclick"),
                                   href=at.get("href"), title=(at.get("title", "") + " " + at.get("aria-label", "")),
                                   text=strip_tags(lm.group(2))))
        forms.append(f)
    return forms

def parse_links(h):
    out = []
    for lm in _LINK.finditer(unwrap_cdata(h)):
        at = attrs(lm.group(1))
        if at.get("onclick"):
            continue
        out.append(Field("a", type="link", id=at.get("id"), href=at.get("href"), title=at.get("title"),
                         text=strip_tags(lm.group(2))))
    return out

_FOLD = str.maketrans({"ı": "i", "ğ": "g", "ü": "u", "ş": "s", "ö": "o", "ç": "c", "â": "a", "î": "i", "û": "u",
                       "İ": "i", "I": "ı"})

def fold(s):
    """Turkce karakterleri ASCII'ye indirip kucuk harfe cevirir."""
    if not s:
        return ""
    s = s.replace("I", "ı").replace("İ", "i").lower().replace("̇", "")
    return s.translate(_FOLD)

def find(text, rx): return re.search(rx, text) is not None

def js_prop(cfg, name):
    m = re.search(r"(?:^|[{,\s])" + re.escape(name) + r"\s*:\s*(?:\"([^\"]*)\"|'([^']*)')", cfg)
    if not m:
        return ""
    return m.group(1) if m.group(1) is not None else m.group(2)

def js_unescape(s):
    s = re.sub(r"\\u([0-9a-fA-F]{4})", lambda m: chr(int(m.group(1), 16)), s)
    return s.replace("\\n", " ").replace('\\"', '"').replace("\\'", "'").replace("\\/", "/").replace("\\\\", "\\")

# ------------------------------------------------------------------ durum tespiti
def is_logged_in(p):
    return p is not None and ("servisUpdateForm" in p.html or "mainPanel:kota" in p.html)

SESS = r"oturum|session|cihaz|device|baglanti|connection|login"
LIMIT = (r"baska|diger|another|other|maksimum|maximum|limit|sinir|zaten|already|es ?zamanli|concurrent|aktif|active|"
         r"acik oturum|kullanimda|in use|halihazirda|devam eden|mevcut")

LIMIT_PAGE = r"maksimumcihaz|cihazhakki|maxdevice|sessionlimit"
LIMIT_PHRASE = r"maksimum giris|giris sayisi|cihaz hakk|birden fazla cihaz|onceki oturumunuzu"

def is_session_limit(h, msg, url=""):
    if find(url.lower(), LIMIT_PAGE):
        return True
    t = fold(msg if msg else visible_text(h))
    return find(t, LIMIT_PHRASE) or find(t, r"(%s)[^.!?\n|]{0,120}(%s)|(%s)[^.!?\n|]{0,120}(%s)" % (SESS, LIMIT, LIMIT, SESS))

def is_bad_credentials(h, msg):
    t = fold(msg + " " + ("" if msg else visible_text(h)))
    return find(t, r"bad credentials|(kullanici adi|sifre|parola|password|username|kimlik|credential)[^.!?\n|]{0,60}"
                   r"(hatali|yanlis|gecersiz|incorrect|invalid|wrong)|(hatali|yanlis|gecersiz|incorrect|invalid|wrong)"
                   r"[^.!?\n|]{0,60}(kullanici|sifre|parola|password|username|credential|giris|login)")

def portal_message(h):
    parts = []
    for m in re.finditer(r"\b(?:summary|detail)\s*:\s*\"((?:[^\"\\]|\\.)*)\"", h):
        parts.append(js_unescape(m.group(1)))
    for m in re.finditer(r"<(span|div|li|p|label)\b[^>]*class\s*=\s*\"[^\"]*(?:ui-messages?-(?:error|warn|info|fatal)|error|hata|"
                         r"alert|warning|uyari)[^\"]*\"[^>]*>([\s\S]*?)</\1>", h, re.I):
        parts.append(strip_tags(m.group(2)))
    for m in re.finditer(r"<div\b[^>]*class\s*=\s*\"[^\"]*ui-dialog-content[^\"]*\"[^>]*>([\s\S]*?)</div>", h, re.I):
        parts.append(strip_tags(m.group(1)))
    seen, out = set(), []
    for x in parts:
        c = re.sub(r"\s+", " ", htmllib.unescape(x)).strip()
        if len(c) <= 1 or c in seen or find(fold(c), r"^(loading|yukleniyor|lutfen bekleyin|yes|no|evet|hayir)\b"):
            continue
        seen.add(c)
        out.append(c)
    s = " | ".join(out)
    return s[:300] + "..." if len(s) > 300 else s

# ------------------------------------------------------------------ form doldurma
LOGIN_BTN = r"giris|login|log in|oturum ac|sign in|baglan|connect|gonder|submit|\bgir\b"

def is_actionable(b):
    oc = b.onclick
    scripted = "PrimeFaces.ab" in oc or "addSubmitParam" in oc or "mojarra." in oc or "jsf." in oc
    if b.tag == "a":
        return scripted or (b.href and not b.href.startswith("#") and not b.href.lower().startswith("javascript"))
    if b.type == "reset":
        return False
    if b.type == "button":
        return scripted
    return True

def pick_button(buttons, prefer_rx):
    okb = [b for b in buttons if is_actionable(b)]
    for b in okb:
        if find(fold(b.label() + " " + b.id + " " + b.name), prefer_rx):
            return b
    for b in okb:
        if not find(fold(b.label()), r"sifre|password|unuttum|forgot|sss|faq|^(tr|en)$"):
            return b
    return None

def find_login_form(forms):
    best, best_score = None, -1
    for f in forms:
        pw_count = sum(1 for i in f.inputs if i.type == "password")
        if pw_count == 0:
            continue
        s = 10 - (pw_count - 1) * 4
        if find(fold(f.id + " " + f.name + " " + f.action), r"login|giris|security_check|auth"):
            s += 5
        if s > best_score:
            best, best_score = f, s
    return best

def pick_user_field(f, pw_field):
    c = [i for i in f.inputs if i.name and i.type in ("text", "email", "tel", "number")]
    for i in c:
        if find(fold(i.name + " " + i.id), r"user|kullanici|\btc|tckn|kimlik|login|uname|username"):
            return i
    pi = f.inputs.index(pw_field)
    before = [i for i in c if f.inputs.index(i) < pi]
    return before[-1] if before else (c[0] if c else None)

def submit_filled(page, f, btn, is_login):
    data = []
    pw_field = next((i for i in f.inputs if i.type == "password"), None)
    user = pick_user_field(f, pw_field) if pw_field else None
    if is_login and (pw_field is None or user is None):
        return None
    for i in f.inputs:
        if not i.name or i.type == "file":
            continue
        if i.type == "password":
            data.append((i.name, PW))
        elif i is user:
            data.append((i.name, TC))
        elif i.type in ("checkbox", "radio"):
            if i.checked:
                data.append((i.name, i.value or "on"))
        else:
            data.append((i.name, i.value))

    headers = None
    if btn is not None:
        ab = re.search(r"PrimeFaces\.ab\(\s*\{([\s\S]*?)\}\s*\)", btn.onclick)
        if ab:
            cfg = ab.group(1)
            src = js_prop(cfg, "s") or btn.id or btn.name
            proc, upd = js_prop(cfg, "p"), js_prop(cfg, "u")
            data += [("javax.faces.partial.ajax", "true"), ("javax.faces.source", src),
                     ("javax.faces.partial.execute", proc or "@all")]
            if upd:
                data.append(("javax.faces.partial.render", upd))
            data.append((src, src))
            headers = {"Faces-Request": "partial/ajax", "X-Requested-With": "XMLHttpRequest"}
        elif "addSubmitParam" in btn.onclick:
            pm = re.search(r"addSubmitParam\([^,]+,\s*\{([^}]*)\}", btn.onclick)
            part = pm.group(1) if pm else btn.onclick
            data += re.findall(r"'([^']+)'\s*:\s*'([^']*)'", part)
        elif btn.type == "image" and btn.name:
            data += [(btn.name + ".x", "1"), (btn.name + ".y", "1")]
        elif btn.name:
            data.append((btn.name, btn.value or btn.text))

    action = urllib.parse.urljoin(page.url, f.action or page.url)
    if f.method == "get":
        r = get(action + ("&" if "?" in action else "?") + urllib.parse.urlencode(data))
    else:
        r = post(action, data, page.url, headers)
    if r is not None:
        red = re.search(r"<redirect\s+url\s*=\s*\"([^\"]+)\"", r.html, re.I)
        if red:
            r = get(urllib.parse.urljoin(r.url, htmllib.unescape(red.group(1))))
    return r

def end_score(b):
    if not is_actionable(b):
        return 0
    t = fold(b.label() + " " + b.id + " " + b.name)
    s = 0
    if find(t, r"sonlandir|terminate|kill|dusur|logout|log out|sign ?out|disconnect|cikis|oturumu kapat|kick"): s += 3
    if find(t, r"kapat|\bend\b|close"): s += 2
    if find(t, r"oturum|session|cihaz|device|diger|other|baska|onceki|previous"): s += 2
    if find(t, r"evet|\byes\b|devam|continue|onayla|confirm|tamam|\bok\b|zorla|force"): s += 2
    if find(t, r"iptal|cancel|hayir|\bno\b|vazgec|geri|back|sifre|password|degistir|change|sss|faq|soru"): s -= 6
    return s

def end_other_session(page):
    best_form = best = None
    best_score = 0
    for f in parse_forms(page.html):
        for b in f.buttons:
            s = end_score(b)
            if s > best_score:
                best_form, best, best_score = f, b, s
    best_link, link_score = None, 0
    for a in parse_links(page.html):
        s = end_score(a)
        if s > link_score:
            best_link, link_score = a, s
    if best is not None and best_score >= 3 and best_score >= link_score:
        log("Oturum kapatma butonu: '%s' id=%s skor=%d" % (best.label(), best.id, best_score))
        return submit_filled(page, best_form, best, False) is not None
    if best_link is not None and link_score >= 3:
        log("Oturum kapatma bağlantısı: '%s' skor=%d" % (best_link.label(), link_score))
        return get(urllib.parse.urljoin(page.url, best_link.href)) is not None
    return False

def login():
    tried_takeover = False
    attempt = 1
    while attempt <= 3:
        lp = get(PORTAL_BASE + "login.html")
        if lp is None:
            err("Portal giriş sayfası açılamadı.")
            return False
        if is_logged_in(lp):
            ok("Portala giriş yapıldı.")
            return True
        info("Portala giriş yapılıyor..." if attempt == 1 else "Portala tekrar giriş yapılıyor...")
        res = None
        f = find_login_form(parse_forms(lp.html))
        if f is not None:
            res = submit_filled(lp, f, pick_button(f.buttons, LOGIN_BTN), True)
        if res is None:
            log("Giriş formu bulunamadı/başarısız; standart j_spring_security_check deneniyor")
            res = post(PORTAL_BASE + "j_spring_security_check", [("j_username", TC), ("j_password", PW), ("submit", "Giriş")], lp.url)
        if res is None:
            err("Portal giriş isteğine yanıt vermedi.")
            return False
        if is_logged_in(res):
            ok("Portala giriş yapıldı.")
            return True
        idx = get(PORTAL_BASE + "index.html")
        if is_logged_in(idx):
            ok("Portala giriş yapıldı.")
            return True

        msg = portal_message(res.html)
        if not msg and idx is not None:
            msg = portal_message(idx.html)
        if msg:
            warn("Portal mesajı: " + msg)

        if is_session_limit(res.html, msg, res.url) or (idx is not None and is_session_limit(idx.html, "", idx.url)):
            if tried_takeover:
                err("Diğer cihazdaki oturum kapatılamadı. O cihazda portaldan çıkış yapıp bunu tekrar çalıştır.")
                return False
            tried_takeover = True
            warn("Hesabın başka bir cihazda açık görünüyor, o oturum kapatılıyor...")
            if end_other_session(res) or (idx is not None and end_other_session(idx)):
                ok("Diğer oturum için kapatma isteği gönderildi.")
                time.sleep(3)
                continue  # bu deneme sayilmasin
            err("Diğer cihazdaki oturumu kapatacak bir seçenek bulunamadı. O cihazda portaldan çıkış yapıp tekrar dene.")
            return False
        if is_bad_credentials(res.html, msg):
            err("TC kimlik no veya şifre hatalı görünüyor.")
            if not (TTY and sys.stdin.isatty()):
                return False
            delete_creds()
            if not load_creds():
                return False
            continue
        if attempt < 3:
            warn("Giriş doğrulanamadı, tekrar deneniyor...")
            time.sleep(2)
        attempt += 1
    err("Portala giriş yapılamadı.")
    return False

# ------------------------------------------------------------------ kimlik bilgileri
# Varsa sistem anahtarligi (secret-tool / libsecret: GNOME Keyring, KWallet), yoksa yalnizca senin
# okuyabilecegin (chmod 600) bir dosya.
def _secret_tool():
    return shutil.which("secret-tool")

def load_creds():
    global TC, PW
    if TC and PW:
        return True
    raw = None
    st = _secret_tool()
    if st:
        try:
            r = subprocess.run([st, "lookup"] + SECRET_ATTRS, capture_output=True, text=True, timeout=15)
            if r.returncode == 0 and r.stdout.strip():
                raw = r.stdout.strip()
        except Exception as e:
            log("secret-tool lookup: %s" % e)
    if raw is None and os.path.exists(CRED_FILE):
        try:
            with open(CRED_FILE, encoding="utf-8") as f:
                raw = f.read()
        except OSError:
            pass
    if raw:
        try:
            d = json.loads(raw)
            TC, PW = d["tc"], d["pw"]
            if TC and PW:
                return True
        except (ValueError, KeyError):
            pass

    if not sys.stdin.isatty():
        err("Kayıtlı TC/şifre yok. Programı bir kez terminalden çalıştırıp bilgileri gir.")
        return False
    print()
    info("Portal giriş bilgileri (yalnızca bu bilgisayarda saklanır):")
    tc = input("  TC kimlik no: ").strip()
    pw = getpass.getpass("  Portal şifresi: ")
    if not tc or not pw:
        err("TC ve şifre boş olamaz.")
        return False
    TC, PW = tc, pw
    save_creds()
    return True

def save_creds():
    payload = json.dumps({"tc": TC, "pw": PW})
    st = _secret_tool()
    if st:
        try:
            r = subprocess.run([st, "store", "--label=GSB WiFi Giris"] + SECRET_ATTRS, input=payload,
                               capture_output=True, text=True, timeout=30)
            if r.returncode == 0:
                if os.path.exists(CRED_FILE):
                    os.remove(CRED_FILE)
                ok("Bilgiler sistem anahtarlığına (şifreli) kaydedildi.")
                return
            log("secret-tool store: %s" % r.stderr.strip())
        except Exception as e:
            log("secret-tool store: %s" % e)
    old = os.umask(0o077)
    try:
        with open(CRED_FILE, "w", encoding="utf-8") as f:
            f.write(payload)
        os.chmod(CRED_FILE, 0o600)
    finally:
        os.umask(old)
    warn("Anahtarlık (secret-tool) yok; bilgiler yalnızca senin okuyabileceğin dosyaya kaydedildi: " + CRED_FILE)

def delete_creds():
    global TC, PW
    TC = PW = None
    st = _secret_tool()
    if st:
        subprocess.run([st, "clear"] + SECRET_ATTRS, capture_output=True, timeout=15)
    if os.path.exists(CRED_FILE):
        os.remove(CRED_FILE)

# ------------------------------------------------------------------ VPN (WARP / WireGuard)
def read_conf():
    d = {}
    try:
        with open(CONF_FILE, encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if line and not line.startswith("#") and "=" in line:
                    k, v = line.split("=", 1)
                    d[k.strip().lower()] = v.strip()
    except OSError:
        pass
    return d

def run(cmd, timeout=40, root=False):
    if root and os.geteuid() != 0:
        if shutil.which("sudo") and sys.stdin.isatty():
            cmd = ["sudo"] + cmd
        elif shutil.which("pkexec"):
            cmd = ["pkexec"] + cmd
        elif shutil.which("sudo"):
            cmd = ["sudo", "-n"] + cmd
    try:
        r = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout)
        log("$ %s -> %d %s" % (" ".join(cmd), r.returncode, (r.stdout + r.stderr).strip()[:300]))
        return r.returncode, r.stdout + r.stderr
    except Exception as e:
        log("$ %s -> HATA %s" % (" ".join(cmd), e))
        return -1, str(e)

class Vpn(object):
    """kind: warp (warp-cli), nm:<baglanti> (NetworkManager), wg:<arayuz> (wg-quick / systemd), cmd (ozel)."""

    def __init__(self, kind):
        self.kind = kind

    @property
    def name(self):
        k = self.kind
        return {"warp": "Cloudflare WARP"}.get(k, k.replace("nm:", "WireGuard (NetworkManager) ").replace("wg:", "WireGuard ")
                                               .replace("cmd", "VPN (özel komut)"))

    def is_on(self):
        k = self.kind
        if k == "warp":
            _, out = run(["warp-cli", "status"], 15)
            return re.search(r"Status update:\s*Connect(ed|ing)", out, re.I) is not None
        if k.startswith("nm:"):
            return k[3:] in active_nm_wireguard()
        if k.startswith("wg:"):
            return k[3:] in active_wg_links()
        c = read_conf().get("vpn_durum")
        return bool(c) and run(["sh", "-c", c], 20)[0] == 0

    def down(self):
        k = self.kind
        if k == "warp":
            run(["warp-cli", "disconnect"])
        elif k.startswith("nm:"):
            run(["nmcli", "connection", "down", k[3:]])
        elif k.startswith("wg:"):
            i = k[3:]
            if systemd_active("wg-quick@" + i):
                run(["systemctl", "stop", "wg-quick@" + i], root=True)
            else:
                run(["wg-quick", "down", i], root=True)
        else:
            c = read_conf().get("vpn_kapat")
            if c:
                run(["sh", "-c", c], root=False)

    def up(self):
        k = self.kind
        if k == "warp":
            return run(["warp-cli", "connect"])[0] == 0
        if k.startswith("nm:"):
            return run(["nmcli", "connection", "up", k[3:]])[0] == 0
        if k.startswith("wg:"):
            i = k[3:]
            if systemd_enabled("wg-quick@" + i):
                return run(["systemctl", "start", "wg-quick@" + i], root=True)[0] == 0
            return run(["wg-quick", "up", i], root=True)[0] == 0
        c = read_conf().get("vpn_ac")
        return bool(c) and run(["sh", "-c", c])[0] == 0

def active_nm_wireguard():
    if not shutil.which("nmcli"):
        return []
    rc, out = run(["nmcli", "-t", "-f", "NAME,TYPE", "connection", "show", "--active"], 10)
    return [l.rsplit(":", 1)[0].replace("\\:", ":") for l in out.splitlines() if l.endswith(":wireguard")] if rc == 0 else []

def active_wg_links():
    if not shutil.which("ip"):
        return []
    rc, out = run(["ip", "-o", "link", "show", "type", "wireguard"], 10)
    return re.findall(r"^\d+:\s*([^:@\s]+)", out, re.M) if rc == 0 else []

def systemd_active(unit):
    return shutil.which("systemctl") is not None and run(["systemctl", "is-active", "--quiet", unit], 10)[0] == 0

def systemd_enabled(unit):
    return shutil.which("systemctl") is not None and run(["systemctl", "is-enabled", "--quiet", unit], 10)[0] == 0

def remembered_vpn(value=None):
    path = os.path.join(STATE_DIR, "vpn.txt")
    if value is not None:
        try:
            with open(path, "w") as f:
                f.write(value)
        except OSError:
            pass
        return value
    try:
        with open(path) as f:
            return f.read().strip() or None
    except OSError:
        return None

def detect_vpn():
    """Ayar dosyasi > su an acik olan > son kullanilan > kurulu warp-cli."""
    c = read_conf().get("vpn", "").strip()
    if c.lower() in ("yok", "none", "kapali"):
        return None
    if c:
        if c.lower() in ("warp", "warp-cli"):
            return Vpn("warp")
        if c.lower() in ("komut", "cmd"):
            return Vpn("cmd")
        return Vpn(c)  # nm:<ad> ya da wg:<arayuz>
    if shutil.which("warp-cli"):
        v = Vpn("warp")
        if v.is_on():
            return v
    nm = active_nm_wireguard()
    if nm:
        return Vpn("nm:" + nm[0])
    wg = [i for i in active_wg_links() if not i.startswith("CloudflareWARP")]
    if wg:
        return Vpn("wg:" + wg[0])
    r = remembered_vpn()
    if r:
        return Vpn(r)
    if shutil.which("warp-cli"):
        return Vpn("warp")
    return None

def ensure_vpn_off(vpn):
    info("VPN kontrol ediliyor...")
    if vpn is None:
        ok("VPN bulunamadı (WARP/WireGuard); yalnızca portal girişi yapılacak.")
        return
    remembered_vpn(vpn.kind)
    if not vpn.is_on():
        ok(vpn.name + " kapalı (giriş bitene kadar kapalı kalacak).")
        return
    info(vpn.name + " açık; portal girişi bitene kadar kapatılıyor...")
    vpn.down()
    for _ in range(10):
        if not vpn.is_on():
            ok(vpn.name + " kapatıldı.")
            time.sleep(1.5)
            return
        time.sleep(1)
    warn(vpn.name + " tam kapatılamadı; yine de devam ediliyor.")

def tunnel_state():
    """'on' / 'off' / None (cevap yok). Cloudflare, tunelden gelen istege warp=on der."""
    try:
        req = urllib.request.Request("https://1.1.1.1/cdn-cgi/trace", headers={"User-Agent": UA})
        with urllib.request.urlopen(req, timeout=5, context=ssl.create_default_context()) as r:
            m = re.search(r"warp=(\w+)", r.read().decode("utf-8", "replace"))
            if m:
                log("Tünel testi: " + m.group(0))
                return "off" if m.group(1) == "off" else "on"
    except Exception as e:
        log("Tünel testi: yanıt yok (%s)" % e)
    return None

def start_vpn(vpn):
    if vpn is None:
        return True
    for rnd in range(1, 4):
        info(vpn.name + (" başlatılıyor..." if rnd == 1 else " yeniden başlatılıyor (%d/3)..." % rnd))
        vpn.up()
        info("Tünel kontrol ediliyor...")
        end = time.time() + 20
        while time.time() < end:
            st = tunnel_state()
            if st == "on":
                ok("Tünel çalışıyor (warp=on), Discord kullanılabilir.")
                return True
            time.sleep(2)
        if vpn.kind != "warp" and vpn.is_on() and tunnel_state() == "off":
            # WARP olmayan bir WireGuard (ozel sunucu) warp=on demez; arayuz aciksa yeterli say.
            ok(vpn.name + " açık.")
            return True
        if rnd < 3:
            warn("VPN açık ama tünel bağlanmadı.")
            vpn.down()
            time.sleep(2)
    err("VPN açıldı ama tünel bağlanmadı. İnternet çalışıyor; birkaç dakika sonra tekrar dene.")
    return False

# ------------------------------------------------------------------ akis
def main_flow():
    vpn = detect_vpn()
    ensure_vpn_off(vpn)  # ilk is

    info("Portal kontrol ediliyor...")
    p = wait_for_portal()
    if p is None:
        if internet_ok():
            ok("Portala ulaşılamadı ama internet var; giriş gerekmiyor.")
            return start_vpn(vpn)
        err("GSB portalına ulaşılamadı. GSBWIFI ağına bağlı olduğundan emin ol.")
        return False
    if is_logged_in(p) and internet_ok():
        ok("Portala zaten giriş yapılmış, internet var.")
        return start_vpn(vpn)

    if not load_creds():
        return False
    if not login():
        return False
    info("İnternet bağlantısı bekleniyor...")
    if not wait_internet(25):
        err("Portal girişi tamam ama internet gelmedi. Biraz bekleyip tekrar dene.")
        return False
    ok("İnternet bağlantısı var.")
    return start_vpn(vpn)

def check_only():
    info("Kontrol modu: hiçbir şey değiştirilmeyecek.")
    p = get(PORTAL_BASE + "index.html", 8)
    info("Portal erişimi   : " + ("var (%d)" % p.status if p else "YOK"))
    info("Portal oturumu   : " + ("giriş yapılmış" if is_logged_in(p) else "giriş yapılmamış"))
    info("İnternet         : " + ("var" if internet_ok() else "yok"))
    vpn = detect_vpn()
    info("VPN              : " + (vpn.name + (" (açık)" if vpn.is_on() else " (kapalı)") if vpn else "bulunamadı"))
    st = tunnel_state()
    info("Tünel (warp)     : " + {"on": "çalışıyor", "off": "kapalı"}.get(st, "yanıt yok"))
    has = bool(_secret_tool() and subprocess.run([_secret_tool(), "lookup"] + SECRET_ATTRS, capture_output=True).stdout) \
        or os.path.exists(CRED_FILE)
    info("Kayıtlı bilgiler : " + ("var" if has else "yok"))
    return True

def main():
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8", errors="replace")  # LANG=C ortamlarinda da Turkce yazilsin
        except Exception:
            pass
    for d in (CONF_DIR, STATE_DIR):
        os.makedirs(d, mode=0o700, exist_ok=True)
    mode = sys.argv[1].lower() if len(sys.argv) > 1 else ""
    if mode in ("-h", "--help", "--yardim"):
        print("Kullanım: gsbgiris [--kontrol | --sifirla]\n"
              "  (seçeneksiz)  VPN'i kapat, portala giriş yap, VPN'i aç\n"
              "  --kontrol     yalnızca durumu göster\n"
              "  --sifirla     kayıtlı TC/şifreyi sil (sonra yeniden sorar)\n"
              "Ayarlar: " + CONF_FILE + "   Kayıt: " + LOG_FILE)
        return 0
    with open(LOG_FILE, "w", encoding="utf-8") as f:
        f.write("GSB WiFi Giriş (Linux) - %s\n" % time.strftime("%Y-%m-%d %H:%M:%S"))
    print(_c("1", "  ==== GSB WiFi Giriş ===="))
    try:
        if mode == "--sifirla":
            delete_creds()
            ok("Kayıtlı TC/şifre silindi, yeniden sorulacak.")
        good = check_only() if mode == "--kontrol" else main_flow()
    except KeyboardInterrupt:
        print()
        err("İptal edildi.")
        good = False
    except Exception as e:
        err("Beklenmeyen hata: %s" % e)
        import traceback
        log(traceback.format_exc())
        good = False
    print()
    if good and mode != "--kontrol":
        info("Bitti.")
        if os.environ.get("GSBGIRIS_PENCERE"):
            time.sleep(2.5)
        return 0
    info("Ayrıntılı kayıt: " + LOG_FILE)
    if os.environ.get("GSBGIRIS_PENCERE") and sys.stdin.isatty():
        try:
            input("Kapatmak için Enter'a bas...")
        except EOFError:
            pass
    return 0 if good else 1

if __name__ == "__main__":
    sys.exit(main())
