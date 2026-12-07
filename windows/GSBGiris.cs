// GSB WiFi otomatik portal girisi + WireSock (Discord) yonetimi
// Akis: portal kontrol -> (gerekirse) WireSock durdur -> portala giris (diger cihaz oturumunu kapatmayi dener)
//       -> internet gelene kadar bekle -> WireSock baslat.
// Derleme: build.ps1 (Windows'un kendi .NET Framework csc.exe'si ile, ek indirme yok)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

[assembly: System.Reflection.AssemblyTitle("GSB WiFi Giris")]
[assembly: System.Reflection.AssemblyProduct("GSB WiFi Giris")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace GsbGiris
{
    class Field
    {
        public string Tag = "", Type = "", Name = "", Id = "", Value = "", Text = "", OnClick = "", Href = "", Title = "";
        public bool Checked;
        public string Label { get { return (Text + " " + Value + " " + Title).Trim(); } }
    }

    class Form
    {
        public string Id = "", Name = "", Action = "", Method = "post";
        public List<Field> Inputs = new List<Field>();
        public List<Field> Buttons = new List<Field>();
    }

    class Page
    {
        public string Url = "", Html = "";
        public int Status;
    }

    static class Program
    {
        static string PortalBase = "https://wifi.gsb.gov.tr/";
        const string ServiceName = "wiresock-client-service";
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("GSBGiris-v1");
        static readonly CultureInfo Tr = new CultureInfo("tr-TR");

        static string DataDir, CredFile, LogDir;
        static string Tc, Pw;
        static CookieContainer Cookies = new CookieContainer();
        static int StepNo;

        // ------------------------------------------------------------------ giris noktasi
        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; Console.InputEncoding = Encoding.UTF8; } catch { }
            try { Console.Title = "GSB WiFi Giriş"; } catch { }
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)(3072 | 12288); }
            catch { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            ServicePointManager.Expect100Continue = false;

            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GSBGiris");
            string testPortal = Environment.GetEnvironmentVariable("GSBGIRIS_TEST_PORTAL"); // yalnizca test: sahte portal + ayri klasor
            if (!string.IsNullOrEmpty(testPortal)) { PortalBase = testPortal; DataDir = Path.Combine(Path.GetTempPath(), "GSBGiris-test"); }
            CredFile = Path.Combine(DataDir, "bilgiler.dat");
            LogDir = Path.Combine(DataDir, "log");

            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (mode == "--analiz" && args.Length > 1) { Analyze(File.ReadAllText(args[1], Encoding.UTF8)); return 0; }
            if (mode == "--dns-kontrol") { CheckDiscordDns(); return 0; }

            Directory.CreateDirectory(DataDir);
            PrepareLog();

            bool ok;
            try
            {
                Banner();
                if (mode == "--sifirla") { DeleteCreds(); Ok("Kayıtlı TC/şifre silindi, yeniden sorulacak."); }
                ok = mode == "--kontrol" ? CheckOnly() : Run();
            }
            catch (Exception ex) { Err("Beklenmeyen hata: " + ex.Message); Log("EXCEPTION " + ex); ok = false; }

            Console.WriteLine();
            if (ok && mode != "--kontrol")
            {
                Info("Bitti. Pencere kapanıyor...");
                Thread.Sleep(2500);
                return 0;
            }
            Info("Ayrıntılı kayıt klasörü: " + LogDir);
            Info("Kapatmak için bir tuşa bas (3 dk sonra kendiliğinden kapanır)...");
            try
            {
                DateTime until = DateTime.Now.AddMinutes(3);
                while (DateTime.Now < until && !Console.KeyAvailable) Thread.Sleep(100);
                if (Console.KeyAvailable) Console.ReadKey(true);
            }
            catch { }
            return ok ? 0 : 1;
        }

        static bool Run()
        {
            if (!IsAdmin()) Warn("Yönetici olarak çalışmıyor; WireSock açılıp kapatılamayabilir.");

            // Ilk is: WireSock aciksa (hizmet, pencere ya da ayri islem) kapat; portal kontrolune karismasin.
            EnsureWireSockOff();
            EnsurePortalDns();

            Info("Portal kontrol ediliyor...");
            Page p = WaitForPortal();
            if (p == null)
            {
                if (InternetOk())
                {
                    // Internet zaten var (giris yapilmis ya da GSB aginda degiliz): giris gerekmiyor.
                    Ok("Portala ulaşılamadı ama internet var; giriş gerekmiyor.");
                    FixDiscordDns();
                    return StartWireSock();
                }
                Err("GSB portalına ulaşılamadı. GSBWIFI ağına bağlı olduğundan emin ol.");
                return false;
            }

            if (IsLoggedIn(p) && InternetOk())
            {
                Ok("Portala zaten giriş yapılmış, internet var.");
                FixDiscordDns();
                return StartWireSock();
            }

            if (!LoadCreds()) return false;
            if (!Login()) return false;

            Info("İnternet bağlantısı bekleniyor...");
            if (!WaitInternet(25)) { Err("Portal girişi tamam ama internet gelmedi. Biraz bekleyip tekrar dene."); return false; }
            Ok("İnternet bağlantısı var.");
            FixDiscordDns();
            return StartWireSock();
        }

        // Hicbir seyi degistirmeden durumu gosterir (test/teshis icin)
        static bool CheckOnly()
        {
            Info("Kontrol modu: hiçbir şey değiştirilmeyecek.");
            Page p = Get(PortalBase + "index.html", "durum", 8000);
            Info("Portal erişimi   : " + (p != null ? "var (" + p.Status + ")" : "YOK"));
            Info("Portal oturumu   : " + (IsLoggedIn(p) ? "giriş yapılmış" : "giriş yapılmamış"));
            Info("İnternet         : " + (InternetOk() ? "var" : "yok"));
            Info("WireSock hizmeti : " + ServiceStatusText());
            if (ServiceStatusText() == "Running")
            {
                int t = WaitTunnel(0);
                Info("WireSock tüneli  : " + (t > 0 ? "çalışıyor (warp=on)" : t < 0 ? "test edilemedi" : "ÇALIŞMIYOR"));
            }
            Info("Kayıtlı bilgiler : " + (File.Exists(CredFile) ? "var (şifreli)" : "yok"));
            Info("Yönetici modu    : " + (IsAdmin() ? "evet" : "hayır"));
            if (p != null && !IsLoggedIn(p))
            {
                Page lp = Get(PortalBase + "login.html", "giris-sayfasi", 8000);
                if (lp != null) DescribeLogin(lp.Html);
            }
            return true;
        }

        // ------------------------------------------------------------------ portal girisi
        static bool Login()
        {
            bool triedTakeover = false;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                Page lp = Get(PortalBase + "login.html", "giris-sayfasi");
                if (lp == null) { Err("Portal giriş sayfası açılamadı."); return false; }
                if (IsLoggedIn(lp)) { Ok("Portala giriş yapıldı."); return true; }

                Info(attempt == 1 ? "Portala giriş yapılıyor..." : "Portala tekrar giriş yapılıyor...");
                Page res = null;
                Form f = FindLoginForm(ParseForms(lp.Html));
                if (f != null) res = SubmitFilled(lp, f, PickButton(f.Buttons, LoginBtnRx), "giris-sonuc");
                if (f == null || res == null)
                {
                    Log("Giriş formu bulunamadı/başarısız; standart j_spring_security_check deneniyor");
                    var data = new List<KeyValuePair<string, string>>();
                    data.Add(KV("j_username", Tc)); data.Add(KV("j_password", Pw)); data.Add(KV("submit", "Giriş"));
                    res = Post(PortalBase + "j_spring_security_check", data, lp.Url, null, "giris-sonuc-std");
                }
                if (res == null) { Err("Portal giriş isteğine yanıt vermedi."); return false; }
                if (IsLoggedIn(res)) { Ok("Portala giriş yapıldı."); return true; }

                Page idx = Get(PortalBase + "index.html", "giris-kontrol");
                if (IsLoggedIn(idx)) { Ok("Portala giriş yapıldı."); return true; }

                string msg = PortalMessage(res.Html);
                if (msg.Length == 0 && idx != null) msg = PortalMessage(idx.Html);
                if (msg.Length > 0) Warn("Portal mesajı: " + msg);

                if (IsSessionLimit(res.Html, msg, res.Url) || (idx != null && IsSessionLimit(idx.Html, "", idx.Url)))
                {
                    if (triedTakeover)
                    {
                        Err("Diğer cihazdaki oturum kapatılamadı. O cihazda portaldan çıkış yapıp bunu tekrar çalıştır.");
                        return false;
                    }
                    triedTakeover = true;
                    Warn("Hesabın başka bir cihazda açık görünüyor, o oturum kapatılıyor...");
                    if (EndOtherSession(res) || (idx != null && EndOtherSession(idx)))
                    {
                        Ok("Diğer oturum için kapatma isteği gönderildi.");
                        Thread.Sleep(3000);
                        attempt--; // bu deneme sayilmasin
                        continue;
                    }
                    Err("Diğer cihazdaki oturumu kapatacak bir seçenek bulunamadı. O cihazda portaldan çıkış yapıp tekrar dene.");
                    return false;
                }

                if (IsBadCredentials(res.Html, msg))
                {
                    Err("TC kimlik no veya şifre hatalı görünüyor.");
                    if (AskYesNo("Bilgileri yeniden girmek ister misin? (E/H): "))
                    {
                        DeleteCreds();
                        if (!LoadCreds()) return false;
                        attempt = 0;
                        continue;
                    }
                    return false;
                }

                if (attempt < 3) { Warn("Giriş doğrulanamadı, tekrar deneniyor..."); Thread.Sleep(2000); }
            }
            Err("Portala giriş yapılamadı.");
            return false;
        }

        static bool EndOtherSession(Page page)
        {
            Form bestForm = null; Field best = null; int bestScore = 0;
            List<Form> forms = ParseForms(page.Html);
            foreach (Form f in forms)
                foreach (Field b in f.Buttons)
                {
                    int sc = EndScore(b);
                    if (sc > bestScore) { bestScore = sc; best = b; bestForm = f; }
                }
            // form disindaki duz linkler (href ile)
            Field bestLink = null; int linkScore = 0;
            foreach (Field a in ParseLinks(page.Html))
            {
                int sc = EndScore(a);
                if (sc > linkScore) { linkScore = sc; bestLink = a; }
            }

            if (best != null && bestScore >= 3 && bestScore >= linkScore)
            {
                Log("Oturum kapatma butonu: '" + best.Label + "' id=" + best.Id + " skor=" + bestScore);
                return SubmitFilled(page, bestForm, best, "oturum-kapatma") != null;
            }
            if (bestLink != null && linkScore >= 3)
            {
                Log("Oturum kapatma linki: '" + bestLink.Label + "' href=" + bestLink.Href + " skor=" + linkScore);
                return Get(ResolveUrl(page.Url, bestLink.Href), "oturum-kapatma-link") != null;
            }
            Log("Oturum kapatma için uygun buton/link yok (en iyi skor " + Math.Max(bestScore, linkScore) + ")");
            return false;
        }

        static int EndScore(Field b)
        {
            if (!IsActionable(b)) return 0;
            string t = Fold(b.Label + " " + b.Id + " " + b.Name);
            int s = 0;
            if (Regex.IsMatch(t, @"sonlandir|terminate|kill|dusur|logout|log out|sign ?out|disconnect|cikis|oturumu kapat|kick")) s += 3;
            if (Regex.IsMatch(t, @"kapat|\bend\b|close")) s += 2;
            if (Regex.IsMatch(t, @"oturum|session|cihaz|device|diger|other|baska|onceki|previous")) s += 2;
            if (Regex.IsMatch(t, @"evet|\byes\b|devam|continue|onayla|confirm|tamam|\bok\b|zorla|force")) s += 2;
            if (Regex.IsMatch(t, @"iptal|cancel|hayir|\bno\b|vazgec|geri|back|sifre|password|degistir|change|sss|faq|soru")) s -= 6;
            return s;
        }

        static bool IsActionable(Field b)
        {
            string oc = b.OnClick ?? "";
            bool scripted = oc.Contains("PrimeFaces.ab") || oc.Contains("addSubmitParam") || oc.Contains("mojarra.") || oc.Contains("jsf.");
            if (b.Tag == "a") return scripted || (b.Href.Length > 0 && !b.Href.StartsWith("#") && !b.Href.StartsWith("javascript", StringComparison.OrdinalIgnoreCase));
            if (b.Type == "reset") return false;
            if (b.Type == "button") return scripted;
            return true; // submit / image
        }

        // ------------------------------------------------------------------ form doldurma / gonderme
        static Page SubmitFilled(Page page, Form f, Field btn, string label)
        {
            var data = new List<KeyValuePair<string, string>>();
            Field pass = f.Inputs.FirstOrDefault(i => i.Type == "password");
            Field user = pass != null ? PickUserField(f, pass) : null;
            if (pass != null && user == null && label.StartsWith("giris")) { Log("Kullanıcı adı alanı bulunamadı"); return null; }

            foreach (Field i in f.Inputs)
            {
                if (i.Name.Length == 0) continue;
                if (i.Type == "password") data.Add(KV(i.Name, Pw ?? ""));
                else if (i == user) data.Add(KV(i.Name, Tc ?? ""));
                else if (i.Type == "checkbox" || i.Type == "radio") { if (i.Checked) data.Add(KV(i.Name, i.Value.Length > 0 ? i.Value : "on")); }
                else if (i.Type == "file") continue;
                else data.Add(KV(i.Name, i.Value));
            }

            Dictionary<string, string> headers = null;
            if (btn != null)
            {
                string oc = btn.OnClick ?? "";
                Match ab = Regex.Match(oc, @"PrimeFaces\.ab\(\s*\{([\s\S]*?)\}\s*\)");
                if (ab.Success)
                {
                    string cfg = ab.Groups[1].Value;
                    string src = JsProp(cfg, "s");
                    if (src.Length == 0) src = btn.Id.Length > 0 ? btn.Id : btn.Name;
                    string proc = JsProp(cfg, "p"), upd = JsProp(cfg, "u");
                    data.Add(KV("javax.faces.partial.ajax", "true"));
                    data.Add(KV("javax.faces.source", src));
                    data.Add(KV("javax.faces.partial.execute", proc.Length > 0 ? proc : "@all"));
                    if (upd.Length > 0) data.Add(KV("javax.faces.partial.render", upd));
                    data.Add(KV(src, src));
                    headers = new Dictionary<string, string>();
                    headers["Faces-Request"] = "partial/ajax";
                    headers["X-Requested-With"] = "XMLHttpRequest";
                }
                else if (oc.Contains("addSubmitParam"))
                {
                    Match pm = Regex.Match(oc, @"addSubmitParam\([^,]+,\s*\{([^}]*)\}");
                    foreach (Match m in Regex.Matches(pm.Success ? pm.Groups[1].Value : oc, @"'([^']+)'\s*:\s*'([^']*)'"))
                        data.Add(KV(m.Groups[1].Value, m.Groups[2].Value));
                }
                else if (btn.Type == "image" && btn.Name.Length > 0)
                {
                    data.Add(KV(btn.Name + ".x", "1")); data.Add(KV(btn.Name + ".y", "1"));
                }
                else if (btn.Name.Length > 0)
                {
                    data.Add(KV(btn.Name, btn.Value.Length > 0 ? btn.Value : btn.Text));
                }
            }

            string action = ResolveUrl(page.Url, f.Action.Length > 0 ? f.Action : page.Url);
            Page r;
            if (f.Method == "get")
            {
                string q = Encode(data);
                r = Get(action + (action.Contains("?") ? "&" : "?") + q, label, 15000, MaskBody(data));
            }
            else r = Post(action, data, page.Url, headers, label);

            if (r != null)
            {
                Match red = Regex.Match(r.Html, @"<redirect\s+url\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
                if (red.Success) r = Get(ResolveUrl(r.Url, WebUtility.HtmlDecode(red.Groups[1].Value)), label + "-yonlendirme");
            }
            return r;
        }

        static Field PickUserField(Form f, Field pass)
        {
            var cands = f.Inputs.Where(i => i.Name.Length > 0 &&
                (i.Type == "text" || i.Type == "email" || i.Type == "tel" || i.Type == "number" || i.Type == "")).ToList();
            Field named = cands.FirstOrDefault(i => Regex.IsMatch(Fold(i.Name + " " + i.Id), @"user|kullanici|\btc|tckn|kimlik|login|uname|j_username|username"));
            if (named != null) return named;
            int pi = f.Inputs.IndexOf(pass);
            Field before = cands.LastOrDefault(i => f.Inputs.IndexOf(i) < pi);
            return before ?? cands.FirstOrDefault();
        }

        static readonly string LoginBtnRx = @"giris|login|log in|oturum ac|sign in|baglan|connect|gonder|submit|\bgir\b";

        static Field PickButton(List<Field> buttons, string preferRx)
        {
            var ok = buttons.Where(IsActionable).ToList();
            Field pref = ok.FirstOrDefault(b => Regex.IsMatch(Fold(b.Label + " " + b.Id + " " + b.Name), preferRx));
            if (pref != null) return pref;
            return ok.FirstOrDefault(b => !Regex.IsMatch(Fold(b.Label), @"sifre|password|unuttum|forgot|sss|faq|^(tr|en)$"));
        }

        static Form FindLoginForm(List<Form> forms)
        {
            Form best = null; int bestScore = -1;
            foreach (Form f in forms)
            {
                int pw = f.Inputs.Count(i => i.Type == "password");
                if (pw == 0) continue;
                int s = 10 - (pw - 1) * 4; // tek sifre alani olan form tercih
                if (Regex.IsMatch(Fold(f.Id + " " + f.Name + " " + f.Action), @"login|giris|security_check|auth")) s += 5;
                if (s > bestScore) { bestScore = s; best = f; }
            }
            return best;
        }

        // ------------------------------------------------------------------ durum tespiti
        static bool IsLoggedIn(Page p)
        {
            if (p == null || string.IsNullOrEmpty(p.Html)) return false;
            string h = p.Html;
            return h.Contains("servisUpdateForm") || h.Contains("mainPanel:kota");
        }

        static readonly string SessWords = @"oturum|session|cihaz|device|baglanti|connection|login";
        static readonly string LimitWords = @"baska|diger|another|other|maksimum|maximum|limit|sinir|zaten|already|es ?zamanli|concurrent|aktif|active|acik oturum|kullanimda|in use|halihazirda|devam eden|mevcut";

        static bool IsSessionLimit(string html, string msg, string url = "")
        {
            if (Regex.IsMatch((url ?? "").ToLowerInvariant(), "maksimumcihaz|cihazhakki|maxdevice|sessionlimit")) return true;
            string t = Fold(msg.Length > 0 ? msg : VisibleText(html));
            if (Regex.IsMatch(t, "maksimum giris|giris sayisi|cihaz hakk|birden fazla cihaz|onceki oturumunuzu")) return true;
            string rx = "(" + SessWords + ")[^.!?\\n|]{0,120}(" + LimitWords + ")|(" + LimitWords + ")[^.!?\\n|]{0,120}(" + SessWords + ")";
            return Regex.IsMatch(t, rx);
        }

        static bool IsBadCredentials(string html, string msg)
        {
            string t = Fold(msg + " " + (msg.Length > 0 ? "" : VisibleText(html)));
            return Regex.IsMatch(t, @"bad credentials|(kullanici adi|sifre|parola|password|username|kimlik|credential)[^.!?\n|]{0,60}(hatali|yanlis|gecersiz|incorrect|invalid|wrong)|(hatali|yanlis|gecersiz|incorrect|invalid|wrong)[^.!?\n|]{0,60}(kullanici|sifre|parola|password|username|credential|giris|login)");
        }

        static string PortalMessage(string html)
        {
            var parts = new List<string>();
            foreach (Match m in Regex.Matches(html, @"\b(?:summary|detail)\s*:\s*""((?:[^""\\]|\\.)*)"""))
                parts.Add(JsUnescape(m.Groups[1].Value));
            foreach (Match m in Regex.Matches(html, @"<(span|div|li|p|label)\b[^>]*class\s*=\s*""[^""]*(?:ui-messages?-(?:error|warn|info|fatal)|error|hata|alert|warning|uyari)[^""]*""[^>]*>([\s\S]*?)</\1>", RegexOptions.IgnoreCase))
                parts.Add(StripTags(m.Groups[2].Value));
            foreach (Match m in Regex.Matches(html, @"<div\b[^>]*class\s*=\s*""[^""]*ui-dialog-content[^""]*""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase))
                parts.Add(StripTags(m.Groups[1].Value));

            var clean = parts.Select(x => Regex.Replace(WebUtility.HtmlDecode(x), @"\s+", " ").Trim())
                             .Where(x => x.Length > 1 && !Regex.IsMatch(Fold(x), @"^(loading|yukleniyor|lutfen bekleyin|yes|no|evet|hayir)\b"))
                             .Distinct().ToList();
            string all = string.Join(" | ", clean);
            return all.Length > 300 ? all.Substring(0, 300) + "..." : all;
        }

        // ------------------------------------------------------------------ HTML ayristirma
        static readonly Regex FormRx = new Regex(@"<form\b([^>]*)>([\s\S]*?)</form>", RegexOptions.IgnoreCase);
        static readonly Regex InputRx = new Regex(@"<input\b((?:[^>""']|""[^""]*""|'[^']*')*)>", RegexOptions.IgnoreCase);
        static readonly Regex ButtonRx = new Regex(@"<button\b((?:[^>""']|""[^""]*""|'[^']*')*)>([\s\S]*?)</button>", RegexOptions.IgnoreCase);
        static readonly Regex LinkRx = new Regex(@"<a\b((?:[^>""']|""[^""]*""|'[^']*')*)>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
        static readonly Regex AttrRx = new Regex(@"([^\s=/>""']+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+)))?");

        static Dictionary<string, string> Attrs(string s)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in AttrRx.Matches(s))
            {
                string k = m.Groups[1].Value;
                string v = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Success ? m.Groups[4].Value : "";
                if (!d.ContainsKey(k)) d[k] = WebUtility.HtmlDecode(v);
            }
            return d;
        }

        static string A(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : ""; }

        static List<Form> ParseForms(string html)
        {
            var list = new List<Form>();
            html = UnwrapCdata(html);
            foreach (Match fm in FormRx.Matches(html))
            {
                var fa = Attrs(fm.Groups[1].Value);
                var f = new Form { Id = A(fa, "id"), Name = A(fa, "name"), Action = A(fa, "action"), Method = A(fa, "method").ToLowerInvariant() };
                if (f.Method.Length == 0) f.Method = "get";
                string body = fm.Groups[2].Value;
                foreach (Match im in InputRx.Matches(body))
                {
                    var a = Attrs(im.Groups[1].Value);
                    var fld = new Field { Tag = "input", Type = A(a, "type").ToLowerInvariant(), Name = A(a, "name"), Id = A(a, "id"),
                        Value = A(a, "value"), OnClick = A(a, "onclick"), Title = A(a, "title"), Checked = a.ContainsKey("checked") };
                    if (fld.Type.Length == 0) fld.Type = "text";
                    if (fld.Type == "submit" || fld.Type == "image" || fld.Type == "button" || fld.Type == "reset") f.Buttons.Add(fld);
                    else f.Inputs.Add(fld);
                }
                foreach (Match bm in ButtonRx.Matches(body))
                {
                    var a = Attrs(bm.Groups[1].Value);
                    var b = new Field { Tag = "button", Type = A(a, "type").ToLowerInvariant(), Name = A(a, "name"), Id = A(a, "id"),
                        Value = A(a, "value"), OnClick = A(a, "onclick"), Title = A(a, "title"), Text = StripTags(bm.Groups[2].Value) };
                    if (b.Type.Length == 0) b.Type = "submit";
                    f.Buttons.Add(b);
                }
                foreach (Match lm in LinkRx.Matches(body))
                {
                    var a = Attrs(lm.Groups[1].Value);
                    string oc = A(a, "onclick");
                    if (oc.Length == 0) continue;
                    f.Buttons.Add(new Field { Tag = "a", Type = "link", Id = A(a, "id"), Name = A(a, "name"), OnClick = oc, Href = A(a, "href"),
                        Title = A(a, "title") + " " + A(a, "aria-label"), Text = StripTags(lm.Groups[2].Value) });
                }
                list.Add(f);
            }
            return list;
        }

        static List<Field> ParseLinks(string html)
        {
            var list = new List<Field>();
            foreach (Match lm in LinkRx.Matches(UnwrapCdata(html)))
            {
                var a = Attrs(lm.Groups[1].Value);
                if (A(a, "onclick").Length > 0) continue; // form icindekiler ayrica ele aliniyor
                list.Add(new Field { Tag = "a", Type = "link", Id = A(a, "id"), Href = A(a, "href"), Title = A(a, "title"), Text = StripTags(lm.Groups[2].Value) });
            }
            return list;
        }

        static string UnwrapCdata(string s) { return s.Replace("<![CDATA[", "").Replace("]]>", ""); }

        static string StripTags(string s)
        {
            s = Regex.Replace(s, @"<script[\s\S]*?</script>", " ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<[^>]+>", " ");
            return Regex.Replace(WebUtility.HtmlDecode(s), @"\s+", " ").Trim();
        }

        static string VisibleText(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            string s = Regex.Replace(UnwrapCdata(html), @"<(script|style)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
            return StripTags(s);
        }

        static string JsProp(string cfg, string name)
        {
            Match m = Regex.Match(cfg, @"(?:^|[{,\s])" + Regex.Escape(name) + @"\s*:\s*(?:""([^""]*)""|'([^']*)')");
            return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : "";
        }

        static string JsUnescape(string s)
        {
            s = Regex.Replace(s, @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
            return s.Replace("\\n", " ").Replace("\\\"", "\"").Replace("\\'", "'").Replace("\\/", "/").Replace("\\\\", "\\");
        }

        // Turkce karakterleri ASCII'ye indirip kucuk harfe cevirir (eslestirme icin)
        static string Fold(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.ToLower(Tr).Replace("̇", "");
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                switch (c)
                {
                    case 'ı': sb.Append('i'); break;
                    case 'ğ': sb.Append('g'); break;
                    case 'ü': sb.Append('u'); break;
                    case 'ş': sb.Append('s'); break;
                    case 'ö': sb.Append('o'); break;
                    case 'ç': sb.Append('c'); break;
                    case 'â': sb.Append('a'); break;
                    case 'î': sb.Append('i'); break;
                    case 'û': sb.Append('u'); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ HTTP
        static Page Get(string url, string label, int timeoutMs = 15000, string logInfo = null)
        {
            return Send("GET", url, null, null, null, label, timeoutMs, logInfo);
        }

        static Page Post(string url, List<KeyValuePair<string, string>> data, string referer, Dictionary<string, string> headers, string label)
        {
            return Send("POST", url, Encode(data), referer, headers, label, 20000, MaskBody(data));
        }

        static Page Send(string method, string url, string body, string referer, Dictionary<string, string> headers, string label, int timeoutMs, string logInfo)
        {
            StepNo++;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.CookieContainer = Cookies;
                req.AllowAutoRedirect = true;
                req.MaximumAutomaticRedirections = 10;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
                req.Accept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
                req.Headers["Accept-Language"] = "tr-TR,tr;q=0.9,en;q=0.8";
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                if (referer != null) req.Referer = referer;
                if (headers != null) foreach (var h in headers) req.Headers[h.Key] = h.Value;
                if (body != null)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(body);
                    req.ContentType = "application/x-www-form-urlencoded";
                    req.ContentLength = bytes.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                }

                HttpWebResponse resp;
                try { resp = (HttpWebResponse)req.GetResponse(); }
                catch (WebException we)
                {
                    resp = we.Response as HttpWebResponse;
                    if (resp == null) throw;
                }
                using (resp)
                {
                    var page = new Page { Url = resp.ResponseUri.ToString(), Status = (int)resp.StatusCode };
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) page.Html = sr.ReadToEnd();
                    Log(string.Format("[{0}] {1} {2} -> {3} {4} ({5} karakter){6}", StepNo, method, MaskUrl(url), page.Status, MaskUrl(page.Url), page.Html.Length,
                        logInfo != null ? "\r\n      gönderilen: " + logInfo : ""));
                    SaveHtml(label, page);
                    return page;
                }
            }
            catch (Exception ex)
            {
                Log(string.Format("[{0}] {1} {2} -> HATA: {3}", StepNo, method, MaskUrl(url), ex.Message));
                return null;
            }
        }

        static bool InternetOk()
        {
            if (Probe("http://www.msftconnecttest.com/connecttest.txt", 200, "Microsoft Connect Test", 4000)) return true;
            return Probe("http://connectivitycheck.gstatic.com/generate_204", 204, null, 4000);
        }

        static bool Probe(string url, int expectStatus, string expectBody, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url + (url.Contains("?") ? "&" : "?") + "t=" + DateTime.Now.Ticks);
                req.AllowAutoRedirect = false;
                req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
                req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
                HttpWebResponse resp;
                try { resp = (HttpWebResponse)req.GetResponse(); }
                catch (WebException we) { resp = we.Response as HttpWebResponse; if (resp == null) return false; }
                using (resp)
                {
                    if ((int)resp.StatusCode != expectStatus) return false;
                    if (expectBody == null) return true;
                    using (var sr = new StreamReader(resp.GetResponseStream())) return sr.ReadToEnd().Trim() == expectBody;
                }
            }
            catch { return false; }
        }

        static bool WaitInternet(int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                if (Probe("http://www.msftconnecttest.com/connecttest.txt", 200, "Microsoft Connect Test", 3000)) return true;
                Thread.Sleep(1000);
            }
            return InternetOk();
        }

        static Page WaitForPortal()
        {
            for (int i = 0; i < 15; i++)
            {
                Page p = Get(PortalBase + "index.html", "durum", 5000);
                if (p != null && p.Status < 500) return p;
                if (InternetOk()) return null; // internet varsa portali beklemeye gerek yok
                if (i == 0) Warn("Portala ulaşılamıyor; Wi-Fi bağlantısı bekleniyor (30 sn'ye kadar)...");
                Thread.Sleep(2000);
            }
            return null;
        }

        static string Encode(List<KeyValuePair<string, string>> data)
        {
            return string.Join("&", data.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value ?? "")));
        }

        static string MaskBody(List<KeyValuePair<string, string>> data)
        {
            return string.Join("&", data.Select(kv => kv.Key + "=" + (IsSecret(kv.Value) ? "***" : (kv.Value.Length > 40 ? kv.Value.Substring(0, 20) + "..." : kv.Value))));
        }

        static bool IsSecret(string v)
        {
            return !string.IsNullOrEmpty(v) && ((Tc != null && v == Tc) || (Pw != null && v == Pw));
        }

        static string MaskUrl(string u) { return MaskSecrets(u); }

        static string MaskSecrets(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            if (!string.IsNullOrEmpty(Pw) && Pw.Length >= 3) s = s.Replace(Pw, "***SIFRE***").Replace(Uri.EscapeDataString(Pw), "***SIFRE***");
            if (!string.IsNullOrEmpty(Tc) && Tc.Length >= 4) s = s.Replace(Tc, "***TC***");
            return s;
        }

        static string ResolveUrl(string baseUrl, string rel)
        {
            try { return new Uri(new Uri(baseUrl), rel).ToString(); } catch { return rel; }
        }

        static KeyValuePair<string, string> KV(string k, string v) { return new KeyValuePair<string, string>(k, v); }

        // ------------------------------------------------------------------ WireSock
        static string ServiceStatusText()
        {
            try { using (var sc = new ServiceController(ServiceName)) return sc.Status.ToString(); }
            catch (Exception ex) { return "bulunamadı (" + Inner(ex) + ")"; }
        }

        static int ProcCount(string name)
        {
            var ps = System.Diagnostics.Process.GetProcessesByName(name);
            foreach (var pr in ps) pr.Dispose();
            return ps.Length;
        }

        // Ilk adim: WireSock hangi bicimde aciksa kapat (hizmet, "WireSock Secure Connect" penceresi
        // ya da elle/SplitWire ile baslatilmis wiresock-client islemi). Hepsi kapaninca devam edilir.
        static void EnsureWireSockOff()
        {
            Info("WireSock kontrol ediliyor...");
            string svc = ServiceStatusText();
            bool svcOn = svc == "Running" || svc == "StartPending" || svc == "StopPending" || svc == "Paused"
                         || svc == "PausePending" || svc == "ContinuePending";
            int gui = ProcCount("WiresockConnect"), cli = ProcCount("wiresock-client");
            Log("WireSock durumu: hizmet=" + svc + " pencere=" + gui + " islem=" + cli);
            if (!svcOn && gui == 0 && cli == 0) { Ok("WireSock kapalı (giriş bitene kadar kapalı kalacak)."); return; }

            Info("WireSock açık; portal girişi bitene kadar kapatılıyor...");
            if (svcOn)
            {
                try
                {
                    using (var sc = new ServiceController(ServiceName))
                    {
                        if (sc.Status == ServiceControllerStatus.StartPending) sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(5));
                        sc.Refresh();
                        if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                    }
                }
                catch (System.ServiceProcess.TimeoutException) { Log("WireSock hizmeti zamanında durmadı, işlem kapatılacak"); }
                catch (Exception ex) { Log("EnsureWireSockOff hizmet: " + ex); }
            }
            if (gui > 0) CloseWireSockGui();

            // Geriye kalan wiresock-client islemlerini kapat ve tamamen kapanmasini bekle.
            DateTime until = DateTime.Now.AddSeconds(8);
            while (true)
            {
                var left = System.Diagnostics.Process.GetProcessesByName("wiresock-client");
                if (left.Length == 0) break;
                foreach (var pr in left) { try { pr.Kill(); pr.WaitForExit(2000); } catch (Exception ex) { Log("wiresock-client kapatma: " + ex.Message); } finally { pr.Dispose(); } }
                if (DateTime.Now > until) break;
                Thread.Sleep(300);
            }

            svc = ServiceStatusText();
            bool still = svc == "Running" || svc == "StartPending" || ProcCount("wiresock-client") > 0 || ProcCount("WiresockConnect") > 0;
            if (still) { Warn("WireSock tam kapatılamadı (" + svc + "); yine de devam ediliyor."); Log("EnsureWireSockOff: kapanmadi, hizmet=" + svc); }
            else { Ok("WireSock kapatıldı."); Thread.Sleep(1500); } // ag yiginin toparlanmasi icin kisa bekleme
        }

        // WireSock'u baslatir ve tunelin GERCEKTEN calistigini dogrular (hizmetin "Running" olmasi yetmez:
        // giristen hemen sonra baslarsa Cloudflare adresini yanlis cozup olu bir tunelle acik kalabiliyor).
        static bool StartWireSock()
        {
            WaitWarpEndpointDns();
            for (int round = 1; round <= 3; round++)
            {
                if (!StartWireSockService()) return false;
                Info("WireSock tüneli kontrol ediliyor...");
                int r = WaitTunnel(20);
                if (r > 0) { Ok("WireSock tüneli çalışıyor, Discord kullanılabilir."); return true; }
                if (r < 0) { Warn("Tünel doğrulanamadı (test aracı yok); WireSock açık bırakıldı."); return true; }
                if (round < 3)
                {
                    Warn("WireSock açık ama tünel bağlanmadı; yeniden başlatılıyor (" + (round + 1) + "/3)...");
                    StopWireSockService();
                    Thread.Sleep(2000);
                    WaitWarpEndpointDns();
                }
            }
            Err("WireSock açıldı ama tünel bağlanmadı. İnternet çalışıyor; birkaç dakika sonra kısayola tekrar tıkla.");
            return false;
        }

        static void StopWireSockService()
        {
            try
            {
                using (var sc = new ServiceController(ServiceName))
                {
                    if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                }
            }
            catch (Exception ex) { Log("StopWireSockService: " + ex.Message); }
            foreach (var pr in System.Diagnostics.Process.GetProcessesByName("wiresock-client")) { try { pr.Kill(); pr.WaitForExit(2000); } catch { } finally { pr.Dispose(); } }
        }

        // WireSock uc noktasi (engage.cloudflareclient.com) dogru (Cloudflare 162.159.x) cozulene kadar bekle.
        static void WaitWarpEndpointDns()
        {
            DateTime until = DateTime.Now.AddSeconds(15);
            while (true)
            {
                string got = "";
                try
                {
                    DnsFlushResolverCache();
                    var ips = Dns.GetHostAddresses("engage.cloudflareclient.com");
                    got = string.Join(",", ips.Select(a => a.ToString()));
                    if (ips.Any(a => a.AddressFamily == AddressFamily.InterNetwork && a.ToString().StartsWith("162.159."))) { Log("WARP uç noktası: " + got); return; }
                }
                catch (Exception ex) { got = ex.Message; }
                if (DateTime.Now > until) { Log("WARP uç noktası doğru çözülemedi: " + got); return; }
                Thread.Sleep(1500);
            }
        }

        // 1: tunel calisiyor, 0: calismiyor, -1: test edilemiyor. Test: AllowedApps'teki "Discord.exe" adiyla
        // calisan curl kopyasi Cloudflare'e sorar; tunelden gidiyorsa yanit "warp=on" icerir.
        static int WaitTunnel(int seconds)
        {
            string probe = TunnelProbeExe();
            if (probe == null) return -1;
            DateTime until = DateTime.Now.AddSeconds(seconds);
            while (true)
            {
                string outp = RunCapture(probe, "-s --max-time 5 https://1.1.1.1/cdn-cgi/trace", 8000);
                Match m = Regex.Match(outp ?? "", @"warp=(\w+)");
                Log("Tünel testi: " + (m.Success ? m.Value : "yanıt yok"));
                if (m.Success && m.Groups[1].Value != "off") return 1;
                if (DateTime.Now > until) return 0;
                Thread.Sleep(2000);
            }
        }

        static string TunnelProbeExe()
        {
            try
            {
                string src = Path.Combine(Environment.SystemDirectory, "curl.exe");
                if (!File.Exists(src)) return null;
                string dir = Path.Combine(DataDir, "tunel-testi");
                string dst = Path.Combine(dir, "Discord.exe");
                Directory.CreateDirectory(dir);
                if (!File.Exists(dst) || new FileInfo(dst).Length != new FileInfo(src).Length) File.Copy(src, dst, true);
                return dst;
            }
            catch (Exception ex) { Log("Tünel test aracı hazırlanamadı: " + ex.Message); return null; }
        }

        static string RunCapture(string exe, string args, int timeoutMs)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe, args);
                psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                using (var pr = System.Diagnostics.Process.Start(psi))
                {
                    var task = pr.StandardOutput.ReadToEndAsync();
                    if (!pr.WaitForExit(timeoutMs)) { try { pr.Kill(); } catch { } return ""; }
                    return task.Wait(1000) ? task.Result : "";
                }
            }
            catch (Exception ex) { Log("RunCapture: " + ex.Message); return ""; }
        }

        static bool StartWireSockService()
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using (var sc = new ServiceController(ServiceName))
                    {
                        sc.Refresh();
                        if (sc.Status == ServiceControllerStatus.Running) { Ok("WireSock hizmeti açık."); return true; }
                        Info(attempt == 1 ? "WireSock başlatılıyor..." : "WireSock tekrar başlatılıyor (" + attempt + "/3)...");
                        CloseWireSockGui();
                        if (sc.Status == ServiceControllerStatus.StopPending) sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                        sc.Refresh();
                        if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                        Thread.Sleep(3000);
                        sc.Refresh();
                        if (sc.Status == ServiceControllerStatus.Running) { Ok("WireSock hizmeti açık."); return true; }
                    }
                }
                catch (System.ServiceProcess.TimeoutException) { Log("WireSock başlatma zaman aşımı"); }
                catch (InvalidOperationException ex)
                {
                    string m = Inner(ex);
                    Log("StartWireSock: " + ex);
                    if (Regex.IsMatch(m, "not exist|bulunamad|does not exist|installed", RegexOptions.IgnoreCase))
                    {
                        Warn("WireSock hizmeti yüklü değil; internet hazır, WireSock atlandı.");
                        return true;
                    }
                    if (Regex.IsMatch(m, "denied|erişim|reddedildi", RegexOptions.IgnoreCase))
                    {
                        Err("WireSock için yönetici izni gerekli. Programı yönetici olarak çalıştır.");
                        return false;
                    }
                    Warn("WireSock başlatılamadı: " + m);
                }
                Thread.Sleep(2000);
            }
            Err("WireSock başlatılamadı. SplitWire-Turkey'i açıp kontrol et (internet çalışıyor).");
            return false;
        }

        // ------------------------------------------------------------------ Discord DNS duzeltmesi
        // GSB/TT ag yolunda Windows'un cift yigin (A+AAAA) sorgusu bazi Discord adlarini engel sunucusuna
        // (195.175.254.2 / 2a01:358:...) cozuyor. Bu adlari Cloudflare DoH ile dogrulayip hosts'a yaziyoruz.
        static readonly string[] DiscordHosts = {
            "updates.discord.com", "discord.com", "www.discord.com", "gateway.discord.gg", "discord.gg", "discordapp.com",
            "cdn.discordapp.com", "media.discordapp.net", "images-ext-1.discordapp.net", "images-ext-2.discordapp.net",
            "dl.discordapp.net", "discord.media", "latency.discord.media", "status.discord.com",
            "remote-auth-gateway.discord.gg", "click.discord.com" };
        const string HostsBegin = "# >>> GSBGiris: Discord DNS duzeltmesi (otomatik, elle degistirmeyin)";
        const string HostsEnd = "# <<< GSBGiris";

        [System.Runtime.InteropServices.DllImport("dnsapi.dll")]
        static extern bool DnsFlushResolverCache();

        static string HostsPath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts"); } }

        static void FixDiscordDns()
        {
            string original;
            try { original = File.ReadAllText(HostsPath); }
            catch (Exception ex) { Warn("hosts dosyası okunamadı: " + ex.Message); return; }

            string without = RemoveHostsBlock(original);
            bool hadBlock = without != original;
            if (hadBlock && !WriteHosts(without)) return;
            FlushDns();

            var lines = new List<string>();
            var fixedNames = new List<string>();
            foreach (string h in DiscordHosts)
            {
                List<string> clean = DohLookup(h);
                if (clean.Count == 0) continue;
                List<string> sys = SystemLookup(h);
                if (IsPoisoned(sys, clean))
                {
                    foreach (string ip in clean.Take(4)) lines.Add(ip + " " + h);
                    fixedNames.Add(h);
                    Log("DNS zehirli: " + h + " sistem=[" + string.Join(",", sys) + "] doğru=[" + string.Join(",", clean) + "]");
                }
            }

            if (lines.Count == 0)
            {
                Ok("Discord DNS kayıtları temiz.");
                return;
            }
            string text = without.TrimEnd() + "\r\n\r\n" + HostsBegin + "\r\n" + string.Join("\r\n", lines) + "\r\n" + HostsEnd + "\r\n";
            if (!WriteHosts(text)) return;
            FlushDns();
            Ok("Discord için engellenen adres düzeltildi: " + string.Join(", ", fixedNames));
        }

        static bool IsPoisoned(List<string> sys, List<string> clean)
        {
            if (sys.Any(ip => ip.StartsWith("195.175.") || ip.StartsWith("2a01:358:"))) return true;
            var v4 = sys.Where(ip => ip.Contains(".")).ToList();
            return v4.Count > 0 && !v4.Any(ip => clean.Contains(ip));
        }

        static List<string> SystemLookup(string host)
        {
            try { return Dns.GetHostAddresses(host).Select(a => a.ToString()).ToList(); }
            catch { return new List<string>(); }
        }

        static List<string> DohLookup(string host)
        {
            foreach (string srv in new[] { "1.1.1.1", "1.0.0.1" })
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create("https://" + srv + "/dns-query?name=" + Uri.EscapeDataString(host) + "&type=A");
                    req.Accept = "application/dns-json";
                    req.Timeout = 5000; req.ReadWriteTimeout = 5000;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream()))
                    {
                        string json = sr.ReadToEnd();
                        return Regex.Matches(json, @"""type""\s*:\s*1\s*,\s*""TTL""\s*:\s*\d+\s*,\s*""data""\s*:\s*""(\d+\.\d+\.\d+\.\d+)""")
                                    .Cast<Match>().Select(m => m.Groups[1].Value).Distinct().ToList();
                    }
                }
                catch (Exception ex) { Log("DoH " + srv + " " + host + ": " + ex.Message); }
            }
            return new List<string>();
        }

        static string RemoveHostsBlock(string text) { return RemoveHostsBlock(text, HostsBegin, HostsEnd); }

        static string RemoveHostsBlock(string text, string begin, string endMark)
        {
            int a = text.IndexOf(begin, StringComparison.Ordinal);
            if (a < 0) return text;
            int b = text.IndexOf(endMark, a, StringComparison.Ordinal);
            if (b < 0) return text.Substring(0, a).TrimEnd() + "\r\n";
            int end = b + endMark.Length;
            return (text.Substring(0, a).TrimEnd() + "\r\n" + text.Substring(end).TrimStart('\r', '\n')).TrimEnd() + "\r\n";
        }

        // GSB DNS'i bazen (ozellikle giristen sonra) portal adina yanit vermiyor. O zaman bilinen portal adresini
        // hosts'a ayri bir bolumle yaz; her calismada once kaldirip gercek DNS'i yeniden dener (adres degisirse ogrenir).
        const string PortalHostsBegin = "# >>> GSB-portal: GSB DNS portal adini cozemediginde (GSBGiris, otomatik)";
        const string PortalHostsEnd = "# <<< GSB-portal";
        const string DefaultPortalIp = "10.106.7.25";

        static void EnsurePortalDns()
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GSBGIRIS_TEST_PORTAL"))) return;
            string host = new Uri(PortalBase).Host;
            string ipFile = Path.Combine(DataDir, "portal-ip.txt");
            string original;
            try { original = File.ReadAllText(HostsPath); } catch (Exception ex) { Log("hosts okunamadi: " + ex.Message); return; }
            string without = RemoveHostsBlock(original, PortalHostsBegin, PortalHostsEnd);
            if (without != original) { if (!WriteHosts(without)) return; FlushDns(); }

            string resolved = null;
            for (int i = 0; i < 2 && resolved == null; i++)
            {
                try
                {
                    var a = Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
                    if (a != null) resolved = a.ToString();
                }
                catch (Exception ex) { Log("Portal adı çözülemedi: " + Inner(ex)); }
                if (resolved == null) Thread.Sleep(1000);
            }
            if (resolved != null)
            {
                Log("Portal adı çözüldü: " + resolved);
                if (resolved.StartsWith("10.")) { try { File.WriteAllText(ipFile, resolved); } catch { } }
                return;
            }

            string ip = DefaultPortalIp;
            try
            {
                IPAddress learned;
                if (File.Exists(ipFile) && IPAddress.TryParse(File.ReadAllText(ipFile).Trim(), out learned)) ip = learned.ToString();
            }
            catch { }
            Warn("GSB DNS portal adresini çözemedi; bilinen adres kullanılıyor (" + ip + ").");
            string text = without.TrimEnd() + "\r\n" + PortalHostsBegin + "\r\n" + ip + " " + host + "\r\n" + PortalHostsEnd + "\r\n";
            if (WriteHosts(text)) FlushDns();
        }

        static bool WriteHosts(string text)
        {
            try
            {
                var attr = File.GetAttributes(HostsPath);
                if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(HostsPath, attr & ~FileAttributes.ReadOnly);
                File.WriteAllText(HostsPath, text, Encoding.ASCII);
                return true;
            }
            catch (Exception ex) { Warn("hosts dosyasına yazılamadı: " + ex.Message); Log("WriteHosts: " + ex); return false; }
        }

        static void FlushDns()
        {
            try { DnsFlushResolverCache(); } catch (Exception ex) { Log("FlushDns: " + ex.Message); }
        }

        static void CheckDiscordDns()
        {
            foreach (string h in DiscordHosts)
            {
                List<string> clean = DohLookup(h), sys = SystemLookup(h);
                Console.WriteLine("{0,-8} {1,-30} sistem={2}  doh={3}", clean.Count == 0 ? "?" : (IsPoisoned(sys, clean) ? "ZEHIRLI" : "temiz"),
                    h, string.Join(",", sys.Take(2)), string.Join(",", clean.Take(2)));
            }
        }

        // "WireSock Secure Connect" penceresi acikken ayni Global\WiresockClientService adini tuttugu icin
        // hizmet acilir acilmaz kapaniyor. Hizmeti baslatmadan once pencereyi kapat.
        static void CloseWireSockGui()
        {
            var procs = System.Diagnostics.Process.GetProcessesByName("WiresockConnect");
            if (procs.Length == 0) return;
            Info("WireSock Secure Connect penceresi hizmetle çakışıyor, kapatılıyor...");
            foreach (var pr in procs)
            {
                try
                {
                    pr.CloseMainWindow();
                    if (!pr.WaitForExit(3000)) { pr.Kill(); pr.WaitForExit(3000); }
                }
                catch (Exception ex) { Log("CloseWireSockGui: " + ex.Message); }
            }
            Thread.Sleep(500);
        }

        static string Inner(Exception ex)
        {
            while (ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }

        static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        // ------------------------------------------------------------------ kimlik bilgileri (DPAPI ile sifreli)
        static bool LoadCreds()
        {
            if (!string.IsNullOrEmpty(Tc) && !string.IsNullOrEmpty(Pw)) return true;
            if (File.Exists(CredFile))
            {
                try
                {
                    byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(CredFile), Entropy, DataProtectionScope.CurrentUser);
                    string s = Encoding.UTF8.GetString(raw);
                    int i = s.IndexOf('\n');
                    Tc = s.Substring(0, i); Pw = s.Substring(i + 1);
                    if (Tc.Length > 0 && Pw.Length > 0) return true;
                }
                catch (Exception ex) { Warn("Kayıtlı bilgiler okunamadı, yeniden girmen gerekiyor."); Log("LoadCreds: " + ex.Message); }
            }

            Console.WriteLine();
            Info("Portal bilgilerini bir kez gir. Bu bilgisayarda şifreli saklanır;");
            Info("dosyayı yalnızca senin Windows hesabın açabilir.");
            Console.Write("  TC Kimlik No : ");
            Tc = (Console.ReadLine() ?? "").Trim();
            Console.Write("  Portal şifresi: ");
            Pw = ReadPassword();
            if (Tc.Length == 0 || Pw.Length == 0) { Err("TC veya şifre boş olamaz."); return false; }

            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(Tc + "\n" + Pw), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(CredFile, enc);
            Ok("Bilgiler şifreli olarak kaydedildi.");
            return true;
        }

        static void DeleteCreds()
        {
            Tc = null; Pw = null;
            try { if (File.Exists(CredFile)) File.Delete(CredFile); } catch { }
        }

        static string ReadPassword()
        {
            var sb = new StringBuilder();
            while (true)
            {
                ConsoleKeyInfo k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Enter) break;
                if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); } continue; }
                if (k.KeyChar == '\0' || char.IsControl(k.KeyChar)) continue;
                sb.Append(k.KeyChar); Console.Write('*');
            }
            Console.WriteLine();
            return sb.ToString();
        }

        static bool AskYesNo(string q)
        {
            Console.Write("  " + q);
            while (true)
            {
                char c = char.ToLowerInvariant(Console.ReadKey(true).KeyChar);
                if (c == 'e' || c == 'y') { Console.WriteLine("E"); return true; }
                if (c == 'h' || c == 'n') { Console.WriteLine("H"); return false; }
            }
        }

        // ------------------------------------------------------------------ teshis (--analiz dosya.html)
        static void Analyze(string html)
        {
            Console.WriteLine("Formlar:");
            foreach (Form f in ParseForms(html))
            {
                Console.WriteLine("  form id=" + f.Id + " action=" + f.Action + " method=" + f.Method);
                foreach (Field i in f.Inputs) Console.WriteLine("     input  " + i.Type + " name=" + i.Name);
                foreach (Field b in f.Buttons) Console.WriteLine("     button " + b.Tag + "/" + b.Type + " id=" + b.Id + " name=" + b.Name + " '" + b.Label + "' ajax=" + (b.OnClick.Contains("PrimeFaces.ab") ? "evet" : "hayir") + " bitirSkor=" + EndScore(b));
            }
            DescribeLogin(html);
            string msg = PortalMessage(html);
            Console.WriteLine("Portal mesajı     : " + msg);
            Console.WriteLine("Giriş yapılmış    : " + IsLoggedIn(new Page { Html = html }));
            Console.WriteLine("Oturum sınırı     : " + IsSessionLimit(html, msg));
            Console.WriteLine("Hatalı bilgi      : " + IsBadCredentials(html, msg));
        }

        static void DescribeLogin(string html)
        {
            Form f = FindLoginForm(ParseForms(html));
            if (f == null) { Info("Giriş formu: bulunamadı (standart j_spring_security_check kullanılır)"); return; }
            Field pass = f.Inputs.First(i => i.Type == "password");
            Field user = PickUserField(f, pass);
            Field btn = PickButton(f.Buttons, LoginBtnRx);
            Info("Giriş formu: id=" + f.Id + " action=" + f.Action + " | kullanıcı=" + (user != null ? user.Name : "?") +
                 " | şifre=" + pass.Name + " | buton=" + (btn != null ? (btn.Id + " '" + btn.Label + "'") : "yok"));
        }

        // ------------------------------------------------------------------ cikti / kayit
        static void Banner()
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("  ==== GSB WiFi Giriş ====");
            Console.ResetColor();
        }

        static void Info(string s) { Write(ConsoleColor.Gray, "  ", s); }
        static void Ok(string s) { Write(ConsoleColor.Green, "  ✔ ", s); }
        static void Warn(string s) { Write(ConsoleColor.Yellow, "  ! ", s); }
        static void Err(string s) { Write(ConsoleColor.Red, "  ✖ ", s); }

        static void Write(ConsoleColor c, string prefix, string s)
        {
            Console.ForegroundColor = c;
            Console.WriteLine(prefix + s);
            Console.ResetColor();
            Log(prefix.Trim() + " " + s);
        }

        static void PrepareLog()
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                foreach (string f in Directory.GetFiles(LogDir)) File.Delete(f);
                Log("GSB WiFi Giriş - " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            }
            catch { }
        }

        static void Log(string s)
        {
            try { if (LogDir != null) File.AppendAllText(Path.Combine(LogDir, "kayit.txt"), MaskSecrets(s) + "\r\n", Encoding.UTF8); } catch { }
        }

        static void SaveHtml(string label, Page p)
        {
            try
            {
                string name = string.Format("{0:00}-{1}.html", StepNo, label);
                File.WriteAllText(Path.Combine(LogDir, name), "<!-- " + MaskSecrets(p.Url) + " (" + p.Status + ") -->\r\n" + MaskSecrets(p.Html), Encoding.UTF8);
            }
            catch { }
        }
    }
}
