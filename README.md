# GSB WiFi Giriş

GSB (KYK yurt) WiFi portalına tek dokunuşla giriş yapar. **Resmi değildir**, GSB/KYK ile bir bağı yoktur; yalnızca kendi hesabınla girişi otomatikleştirir.

- Hesabın başka bir cihazda açıksa, portal üzerinden o oturumu kapatmayı dener ve tekrar giriş yapar.
- TC ve şifre yalnızca senin cihazında, şifreli tutulur (Windows: DPAPI, Android: Android Keystore). Portal (`wifi.gsb.gov.tr`) dışında hiçbir yere gönderilmez.

## Windows (`windows/`)

Tek tıkla portala giriş yapar; giriş bitene kadar WireSock'u (Discord) kapalı tutar, sonra açar.

Ne yapar:
1. İlk iş WireSock'a bakar: hizmet, "WireSock Secure Connect" penceresi ya da ayrı bir `wiresock-client` işlemi açıksa kapatır.
2. GSB DNS'i portal adını çözemezse bilinen portal adresini `hosts` dosyasına yazar (`GSB-portal` bölümü).
3. Portalı kontrol eder; zaten giriş yapılmışsa ve internet varsa doğrudan 5. adıma geçer.
4. Portala giriş yapar (gerekirse diğer cihazdaki oturumu kapatır) ve internet gelene kadar bekler.
5. Discord adreslerinden biri Türk Telekom'un engel sunucusuna yönleniyorsa, doğru adresi `hosts` dosyasına yazar (`GSBGiris` bölümü).
6. WireSock'u başlatır ve tünelin gerçekten çalıştığını (`warp=on`) doğrular; çalışmıyorsa 3 kez yeniden başlatır.

Kurulum (PowerShell 7 ve Windows'la gelen .NET Framework 4.8 yeterli, ek indirme yok):

```powershell
cd windows
.\build.ps1
```

`build.ps1` programı Windows'un kendi C# derleyicisiyle derler ve bir kez UAC onayı ister. Sonra:
- program `C:\Program Files\GSBGiris\` klasörüne kopyalanır,
- **GSB WiFi Giris** adlı zamanlanmış görev kurulur (yönetici izniyle, ama her tıklamada UAC sormadan, yalnızca sen tıklayınca çalışır),
- masaüstüne **GSB WiFi Giriş** kısayolu konur.

İlk çalıştırmada TC ve portal şifresini bir kez sorar ve `%APPDATA%\GSBGiris\bilgiler.dat` dosyasına şifreli kaydeder.
Son çalıştırmanın kaydı: `%APPDATA%\GSBGiris\log\kayit.txt` (TC ve şifre maskelenir).

Kaldırmak için: Görev Zamanlayıcı'dan "GSB WiFi Giris" görevini ve `C:\Program Files\GSBGiris` klasörünü sil; `hosts` dosyasında `GSBGiris` / `GSB-portal` bölümleri varsa onları da kaldır.

## Android (`android/`)

Tek ekranlı basit uygulama: TC, şifre, **Giriş Yap**. Bilgiler kayıtlıysa uygulamayı açar açmaz kendiliğinden giriş yapar.

- WiFi'da henüz internet yokken bile istekleri mobil veriden değil WiFi üzerinden gönderir.
- İndirme: **[GSBGiris.apk](../../releases/latest/download/GSBGiris.apk)** (ya da bu reponun **Releases** sayfasındaki en son "Android APK" sürümü). Android ilk seferde "bilinmeyen kaynaklardan yükleme" izni ister.
- `android/` altında her değişiklikte GitHub Actions APK'yı otomatik derler ve sürümü günceller.
- Android'de Discord için ayrı bir VPN uygulaması gerekir (ör. Cloudflare 1.1.1.1 / WARP); bu uygulama yalnızca portal girişini yapar.

## Notlar

- Portal giriş formu sayfanın kendisinden okunur, sabit alan adlarına bağlı değildir. Portal değişir ve giriş başarısız olursa, Windows'taki kayıt dosyası hangi adımda takıldığını gösterir.
- Kullanım sorumluluğu sana aittir; portalın kullanım koşullarına uy.
