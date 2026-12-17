# Uzak Destek

Windows için, teknik destek amaçlı bir uzaktan masaüstü uygulaması. Müşteri bir kod okur, destek uzmanı o kodla bağlanır; ekran görüntüsü ve fare-klavye kontrolü uçtan uca şifreli olarak iletilir. Arayüz Türkçe ve İngilizce.

> **Durum:** İç test aşamasında. Gerçek müşterilerle kullanmadan önce aşağıdaki [Bilinen sınırlamalar](#bilinen-sınırlamalar) bölümündeki maddeler çözülmeli.

## Nasıl çalışır

1. **Müşteri uygulaması** (`Client`) açılır ve 12 haneli bir kod gösterir. Kod 5 dakika geçerlidir ve tek kullanımlıktır.
2. Müşteri kodu destek uzmanına söyler.
3. **Destek uygulaması** (`Support`) kodu alır ve bağlanır. İki taraf SPAKE2 ile eşleşir; kod hiçbir zaman açık metin olarak aracı sunucuya gitmez.
4. Eşleşme tamamlanınca destek uzmanı müşterinin ekranını görür ve (izin verilmişse) kontrol eder.
5. Müşteri, ana penceredeki **Bağlantıyı sonlandır** düğmesiyle oturumu istediği an bitirebilir.

**Yerel öncelik:** Müşteri kendi fare veya klavyesini kullanırsa uzak giriş 1 saniye duraklatılır. Müşteri boşta kalınca destek kontrolü yeniden alabilir.

## Proje yapısı

| Klasör | Ne içerir |
|---|---|
| `src/Shared` | Protokol, kod üretimi ve doğrulama, SPAKE2 eşleşmesi, AES-GCM kanalı, dil seçimi. Platform bağımsız, test edilebilir çekirdek. |
| `src/Relay` | ASP.NET Core WebSocket aracı sunucu. Yalnızca kodun özetini (hash) görür, ekran ve giriş verisini çözemez. |
| `src/Client` | Müşterinin WPF uygulaması: ekran yakalama (DXGI Desktop Duplication), girişi enjekte etme (SendInput), oturum kodu ekranı. |
| `src/Support` | Destek uzmanının WPF uygulaması: kod girişi, uzak ekran görüntüsü, fare-klavye iletimi, son bağlantılar listesi. |
| `tests/` | Birim testleri (`Shared.Tests`, `Relay.Tests`, `Client.Tests`, `Support.Tests`) ve uçtan uca testler (`EndToEnd`). |
| `docs/superpowers/` | Onaylanmış tasarım dokümanı ve uygulama planı. |
| `publish.ps1` | Client ve Support'u tek dosya `.exe` olarak `dist/` klasörüne üretir. |

## Gereksinimler

- Windows 10/11 (x64)
- .NET 8 SDK

## Geliştirme ortamında çalıştırma

Aracı sunucuyu başlat (ayrı bir PowerShell penceresinde, açık kalmalı):

```powershell
dotnet run --project src/Relay --urls http://localhost:5113
```

Sunucunun çalıştığını kontrol et:

```powershell
Invoke-WebRequest http://localhost:5113/health | Select-Object StatusCode
```

Sonuç `200` olmalı. Uygulamalar varsayılan olarak `ws://localhost:5113/ws` adresine bağlanır.

Müşteri ve destek uygulamalarını iki ayrı pencerede aç:

```powershell
dotnet run --project src/Client
dotnet run --project src/Support
```

Tek bilgisayarda iki uygulamayı da çalıştırarak uçtan uca denemek mümkün.

### Aracı sunucu adresini değiştirme

Varsayılan adres yerel geliştirme içindir. Başka bir adres vermek için iki yol var:

- Komut satırı: `--relay wss://relay.ornek.com/ws`
- Ortam değişkeni: `REMOTE_SUPPORT_RELAY=wss://relay.ornek.com/ws`

Yerel dışındaki adresler **`wss://`** ile başlamak zorunda. Düz `ws://` yalnızca `localhost` ve `127.0.0.1` için kabul edilir.

## Derleme ve yayınlama

Çözümü derle ve testleri çalıştır:

```powershell
dotnet build RemoteSupport.sln -c Debug
dotnet test tests/Shared.Tests
dotnet test tests/Relay.Tests
dotnet test tests/Client.Tests
dotnet test tests/Support.Tests
dotnet test tests/EndToEnd
```

Tek dosya `.exe` üret (çıktı `dist/` klasöründe, git tarafından yok sayılır):

```powershell
powershell -ExecutionPolicy Bypass -File publish.ps1
```

Her `.exe` yaklaşık 70 MB'tır; .NET çalışma zamanını içerir, bu yüzden .NET kurulu olmayan bilgisayarlarda da çalışır.

## Güvenlik modeli

- **Kod:** 12 haneli, 5 dakika geçerli, tek kullanımlık. Aracı sunucu kodu ve eşleşme anahtarını bilmez; yalnızca Argon2id ile türetilmiş bir yönlendirme özeti görür.
- **Eşleşme:** SPAKE2 (RFC 9382 vektörleriyle doğrulanmış). Her iki taraf da karşı tarafın doğrulamasını görmeden anahtar kullanmaz.
- **Kanal:** AES-256-GCM, yön başına ayrı sayaçlı nonce; tekrar gönderilen veya sırası bozulmuş kayıt reddedilir.
- **Giriş:** Uzaktan giriş yalnızca oturumda kontrol yetkisi açıkken ve müşterinin yerel girişi yokken enjekte edilir. Oturum bitince basılı tuşlar ve fare düğmeleri bırakılır.
- **Kayıt:** Uygulamalar kod, anahtar veya ekran içeriği loglamaz. Destek tarafındaki "son bağlantılar" yalnızca kodun son 4 hanesini ve sonucu tutar.

Ayrıntılı tasarım: [docs/superpowers/specs/2026-12-16-uzak-destek-tasarim.md](docs/superpowers/specs/2026-12-16-uzak-destek-tasarim.md). Not: tasarımda her oturum için ayrı onay istenmesi öngörülmüştü; mevcut sürümde onay otomatik veriliyor (bkz. aşağıdaki sınırlamalar).

## Bilinen sınırlamalar

- **Aracı sunucu TLS taşımaz.** Üretimde bir ters vekil (Caddy, nginx vb.) önüne konmalı; uygulamalar `wss://` bekler.
- **Otomatik onay:** Kodu gören biri oturum sırasında kontrol alabilir. Oturum açılırken ayrı bir kullanıcı onayı yok.
- **Yönetici pencereleri:** UAC istemleri ve yönetici yetkili pencereler kontrol edilemez; bu pencerelerde tıklamalar sessizce yok sayılır. Müşteri bu istemleri kendisi onaylamalı.
- **GDI yedeği yok:** Desktop Duplication desteklenmeyen ortamlarda (bazı sanal makineler, RDP oturumları) oturum başlamaz.
- **Çok ekran:** Yalnızca birincil ekran paylaşılır.
- **Büyük ekran değişikliği:** Oturum sırasında çözünürlük değişirse görüntü eşleştirmesi güncellenmez.
- **Bağımlılıklar:** Vortice.Direct3D11 üzerinden gelen SharpGen paketi prerelease sürümünde; BouncyCastle sabit zamanlı olmayan çarpım kullanıyor. v1 için kabul edildi.
- **Mac ve Linux yok;** dosya aktarımı, ses ve panoya erişim kapsam dışı.

## Dil desteği

Metinler `Resources/Strings.resx` (İngilizce, varsayılan) ve `Resources/Strings.tr.resx` (Türkçe) dosyalarında. Uygulama, sistem dilinin `tr` ile başlamasına göre dili seçer; diğer dillerde İngilizce kullanılır. Yeni bir dil eklemek için yalnızca `Strings.<kültür>.resx` dosyası eklemek yeterli (ör. `Strings.de.resx`), anahtarların İngilizce dosyayla aynı olması gerekir.

## Lisans

Henüz belirlenmedi.
