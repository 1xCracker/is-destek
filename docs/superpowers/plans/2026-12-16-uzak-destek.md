# Uzak Destek Uygulaması Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Windows için, internet üzerinden çalışan, tek kullanımlık kodla bağlanan, uçtan uca şifreli ve müşteri onaylı bir uzak destek uygulaması (istemci + destek + aracı sunucu).

**Architecture:** Üç çalışan parça ve ortak bir protokol kütüphanesi. `Client` müşterinin ekranını yakalayıp şifreleyerek gönderir; `Support` görüntüyü açar ve kontrol girdilerini gönderir; `Relay` iki tarafı kod üzerinden eşleştirir ve yalnızca şifreli çerçeveleri iletir. Eşleştirme ve anahtar anlaşması SPAKE2 ile yapılır; kod parola olarak kullanılır, böylece aracı sunucu kodu da anahtarı da bilmez.

**Tech Stack:** .NET 8, C#, WPF (Client, Support), ASP.NET Core minimal API + WebSocket (Relay), Vortice.Direct3D11 / Vortice.DXGI (Desktop Duplication), System.Security.Cryptography (AES-GCM, HKDF, HMAC, ECC P-256), SkiaSharp veya `System.Drawing` yerine `WriteableBitmap` + JPEG (`System.Drawing.Common` ile encode), xUnit, Microsoft.AspNetCore.Mvc.Testing.

**Spec:** `docs/superpowers/specs/2026-12-16-uzak-destek-tasarim.md`

## Global Constraints

- Platform: Windows 11, .NET 8 (`net8.0-windows` for Client and Support; `net8.0` for Relay and Shared).
- Oturum kodu: 9 hane, rakamlardan oluşur, 5 dakika (300 sn) geçerli, tek kullanımlık.
- Arayüz dilleri: `tr` ve `en`. Varsayılan işletim sistemi diline göre, yoksa `en`.
- Aracı sunucu ekran verisini ve oturum kodunu hiçbir zaman düz metin olarak görmez ve loglamaz.
- Müşteri onayı olmadan görüntü akışı ve kontrol başlamaz.
- Mac/Linux, dosya aktarımı, ses, onaysız erişim v1 kapsamı dışıdır.

## Review Focus

1. **Yanlış, süresi dolmuş veya kullanılmış kod:** Relay bağlantıyı reddeder ve hata döner; istemci net bir mesaj gösterir.
2. **Oturum ortasında ağ kopması:** Destek ve müşteri tarafı bağlantı kesildiğini algılar, oturum temiz biçimde kapanır, kontrol girdisi yarıda kalmaz.
3. **Yüksek DPI ve birden fazla ekran:** Seçilen ekran doğru yakalanır; destek tarafında fare koordinatları doğru ekrana çevrilir.
4. **UAC / güvenli masaüstü:** `SendInput` bu pencerelere komut gönderemez; uygulama bunu sessizce yutmaz, destek tarafına "bu pencere kontrol edilemiyor" durumunu bildirir.
5. **Oturum sonrası kod yeniden kullanımı:** Aynı kodla ikinci bağlantı kesinlikle reddedilir.

---

### Task 0: Depo ve çözüm iskeleti

**Files:**
- Create: `RemoteSupport.sln`, `.gitignore`, `src/Shared/Shared.csproj`, `src/Relay/Relay.csproj`, `src/Client/Client.csproj`, `src/Support/Support.csproj`, `tests/Shared.Tests/Shared.Tests.csproj`, `tests/Relay.Tests/Relay.Tests.csproj`

**Interfaces:**
- Consumes: yok
- Produces: Her proje derlenir; `Shared` diğer dört projeye referans verilir (`Client`, `Support`, `Relay`, testler).

- [ ] **Step 1: Git deposunu başlat**

Run: `git init` (klasör kökünde)
Expected: "Initialized empty Git repository"

- [ ] **Step 2: Projeleri ve çözümü oluştur**

Run: `dotnet new sln -n RemoteSupport`, `dotnet new classlib -n Shared -o src/Shared`, `dotnet new web -n Relay -o src/Relay`, `dotnet new wpf -n Client -o src/Client`, `dotnet new wpf -n Support -o src/Support`, `dotnet new xunit -n Shared.Tests -o tests/Shared.Tests`, `dotnet new xunit -n Relay.Tests -o tests/Relay.Tests`, ardından tüm projeleri `.sln`'e ekle ve test projelerine proje referansları ekle.
Expected: `dotnet build RemoteSupport.sln` hata olmadan biter.

- [ ] **Step 3: Commit**

```bash
git add -A
git commit -m "chore: solution skeleton"
```

---

### Task 1: Oturum kodu ve protokol çerçeveleme (Shared)

**Files:**
- Create: `src/Shared/SessionCode.cs`, `src/Shared/Envelope.cs`, `src/Shared/MessageType.cs`
- Test: `tests/Shared.Tests/SessionCodeTests.cs`, `tests/Shared.Tests/EnvelopeTests.cs`

**Interfaces:**
- Consumes: Task 0
- Produces:
  - `static class SessionCode { string Generate(); bool IsValidFormat(string code); }`
  - `enum MessageType { Hello, Joined, Spake, Ciphertext, Error, Close }`
  - `record Envelope(MessageType Type, string SessionId, byte[] Payload);` ve `byte[] Envelope.Serialize()`, `static Envelope Envelope.Parse(byte[] data)`

- [ ] **Step 1: Failing test — kod biçimi**

```csharp
[Fact] public void Generate_returns_nine_digits() {
    var code = SessionCode.Generate();
    Assert.Matches(@"^\d{9}$", code);
}
[Theory]
[InlineData("12345678")]   // 8 hane
[InlineData("1234567890")] // 10 hane
[InlineData("12345678a")]  // harf
public void IsValidFormat_rejects(string code) => Assert.False(SessionCode.IsValidFormat(code));
```

- [ ] **Step 2: Failing test — zarf serileştirme round-trip**

```csharp
[Fact] public void Serialize_then_parse_roundtrips() {
    var env = new Envelope(MessageType.Ciphertext, "abc", new byte[] {1,2,3});
    var back = Envelope.Parse(env.Serialize());
    Assert.Equal(env, back);
}
```

- [ ] **Step 3: Testleri çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Shared.Tests --filter "SessionCode|Envelope"`
Expected: FAIL (tipler tanımlı değil)

- [ ] **Step 4: Uygulama**

`Generate` kriptografik olarak güvenli rastgele (`RandomNumberGenerator`) ile 0-999999999 arası sayı üretip 9 haneye sabitler. `Serialize` yapısı: 1 bayt tür, 1 bayt session id uzunluğu, session id UTF-8, kalan bayt payload. `Parse` bozuk girdide `FormatException` atar.

- [ ] **Step 5: Testleri çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Shared.Tests`
Expected: PASS

- [ ] **Step 6: Commit**

```bash
git add src/Shared tests/Shared.Tests
git commit -m "feat(shared): session code and envelope framing"
```

---

### Task 2: SPAKE2 anahtar anlaşması ve şifreleme (Shared)

Bu görev, tasarımın ECDH + kod-tuzu yaklaşımından bilinçli bir sapmadır: aracı sunucu eşleştirmeyi kendisi yapıyorsa, kodu bildiği için oturum anahtarını türetip trafiği çözebilir. SPAKE2 (RFC 9382, P-256) kodu parola olarak kullanır; sunucu parolayı öğrenemez ve kod çevrimdışı tahmin edilemez.

**Files:**
- Create: `src/Shared/Spake2.cs`, `src/Shared/SecureChannel.cs`
- Test: `tests/Shared.Tests/Spake2Tests.cs`, `tests/Shared.Tests/SecureChannelTests.cs`

**Interfaces:**
- Consumes: Task 1 (`SessionCode`)
- Produces:
  - `class Spake2 { Spake2(string password, bool isClient); byte[] Start(); byte[] Finish(byte[] peerMessage); }` — `Finish` ortak 32 baytlık anahtar üretir ve doğrulama için `byte[] ConfirmationTag` açığa çıkarır.
  - `class SecureChannel { SecureChannel(byte[] key, bool isClient); byte[] Seal(ReadOnlySpan<byte> plaintext); byte[] Open(ReadOnlySpan<byte> sealed); }` — AES-GCM, nonce yönlü sayaçtan türetilir; sayaç tekrarında `CryptographicException`.

- [ ] **Step 1: Failing test — iki taraf aynı anahtarı üretir**

```csharp
[Fact] public void Client_and_server_derive_same_key_with_same_code() {
    var c = new Spake2("123456789", isClient: true);
    var s = new Spake2("123456789", isClient: false);
    var key1 = c.Finish(s.Start()); var key2 = s.Finish(c.Start());
    Assert.Equal(key1.Key, key2.Key);
}
```

- [ ] **Step 2: Failing test — yanlış kod eşleşmez**

```csharp
[Fact] public void Wrong_code_yields_different_key() { /* farklı parola ile Finish; anahtarlar eşit değil; ConfirmationTag doğrulanmaz */ }
```

- [ ] **Step 3: Failing test — RFC 9382 test vektörü**

Test vektörünü RFC 9382 Appendix'ten al ve sabit olarak test dosyasına yaz. Beklenen: `Start()` çıktısı vektörle birebir eşit.

- [ ] **Step 4: Failing test — şifreli kanal**

```csharp
[Fact] public void Seal_open_roundtrip_and_tamper_detected() {
    var key = new byte[32];
    var a = new SecureChannel(key, isClient: true);
    var b = new SecureChannel(key, isClient: false);
    var box = a.Seal(new byte[] {9,9});
    Assert.Equal(new byte[] {9,9}, b.Open(box));
    box[^1] ^= 1;
    Assert.Throws<CryptographicException>(() => b.Open(box));
}
```

- [ ] **Step 5: Testleri çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Shared.Tests --filter "Spake2|SecureChannel"`
Expected: FAIL

- [ ] **Step 6: Uygulama**

SPAKE2'yi P-256 üzerinde RFC 9382'ye göre uygula (`ECDiffieHellman` ile nokta işlemleri, `M` ve `N` sabitleri RFC'den). Anahtar türetme: HKDF-SHA256, bilgi etiketi `"remote-support-v1"`. `SecureChannel` AES-256-GCM kullanır; nonce = 4 bayt yön öneki + 8 bayt sayaç; her yön ayrı sayaç.

- [ ] **Step 7: Testleri çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Shared.Tests`
Expected: PASS

- [ ] **Step 8: Commit**

```bash
git add src/Shared tests/Shared.Tests
git commit -m "feat(shared): SPAKE2 pairing and AES-GCM secure channel"
```

---

### Task 3: Aracı sunucu eşleştirme ve oturum yaşam döngüsü (Relay)

**Files:**
- Create: `src/Relay/Sessions/SessionRegistry.cs`, `src/Relay/Sessions/PendingSession.cs`
- Test: `tests/Relay.Tests/SessionRegistryTests.cs`

**Interfaces:**
- Consumes: Task 1 (`SessionCode`, `Envelope`)
- Produces:
  - `class SessionRegistry { string Create(TimeSpan ttl); JoinResult TryJoin(string code, Guid connectionId); void Remove(string code); }`
  - `enum JoinResult { Paired, NotFound, Expired, AlreadyUsed }`
  - Oturum kimliği olarak kodun SHA-256 özeti kullanılır; sunucu ham kodu saklamaz.

- [ ] **Step 1: Failing test — tek kullanımlık kod**

```csharp
[Fact] public void Second_join_with_same_code_is_rejected() {
    var reg = new SessionRegistry(TimeProvider.System);
    var code = reg.Create(TimeSpan.FromMinutes(5));
    Assert.Equal(JoinResult.Paired, reg.TryJoin(code, Guid.NewGuid()));
    Assert.Equal(JoinResult.AlreadyUsed, reg.TryJoin(code, Guid.NewGuid()));
}
```

- [ ] **Step 2: Failing test — süre dolumu**

`FakeTimeProvider` ile 5 dakika ileri al; `TryJoin` `Expired` dönmeli.

- [ ] **Step 3: Failing test — bilinmeyen kod**

`TryJoin("000000000", ...)` → `NotFound`.

- [ ] **Step 4: Testleri çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Relay.Tests --filter SessionRegistry`
Expected: FAIL

- [ ] **Step 5: Uygulama**

`ConcurrentDictionary<string, PendingSession>` ile, anahtar `SHA-256(code)`. `Create` için bir süre sonra süresi dolmuş kayıtları temizleyen bir arka plan görevi ekle. `TryJoin` iki katılımcıyı bekleyen kayıtla eşleştirir.

- [ ] **Step 6: Testleri çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Relay.Tests`
Expected: PASS

- [ ] **Step 7: Commit**

```bash
git add src/Relay tests/Relay.Tests
git commit -m "feat(relay): one-time session registry with hashed codes"
```

---

### Task 4: Relay WebSocket uç noktası ve çerçeve yönlendirme

**Files:**
- Create: `src/Relay/Program.cs` (değişiklik), `src/Relay/Sessions/RelayHub.cs`
- Test: `tests/Relay.Tests/RelayWebSocketTests.cs`

**Interfaces:**
- Consumes: Task 3 (`SessionRegistry`), Task 1 (`Envelope`)
- Produces:
  - `GET /ws` WebSocket uç noktası. İlk mesaj `Hello` (payload: ham kod UTF-8, yalnızca bağlantı kurulurken). Sunucu kodu hash'ler, hemen unutur.
  - Eşleşme sonrası iki bağlantı arasında `Ciphertext` ve `Spake` çerçeveleri değişmeden iletilir.
  - `GET /health` → `200 OK`.

- [ ] **Step 1: Failing test — iki istemci eşleşir ve çerçeve iletilir**

`WebApplicationFactory<Program>` ile iki WebSocket aç; biri `Hello` gönderir, diğeri de aynı kodla; sonra A'nın `Ciphertext` çerçevesi B'de aynen görünmeli.

- [ ] **Step 2: Failing test — ikinci kullanım reddedilir**

Üçüncü bir bağlantı aynı kodla `Error` çerçevesi almalı ve kapanmalı.

- [ ] **Step 3: Failing test — ham kod loglarda yok**

Test sırasında oluşan log çıktısında kodun düz metin olarak geçmediğini doğrula.

- [ ] **Step 4: Testleri çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Relay.Tests --filter RelayWebSocket`
Expected: FAIL

- [ ] **Step 5: Uygulama**

`app.UseWebSockets()` ile `/ws`; her bağlantı için `RelayHub` çerçeveleri karşı tarafa `SendAsync` ile iletir. Kayıt yoksa veya dolmuşsa `Error` ile kapat. Üretimde TLS, reverse proxy arkasında (`ForwardedHeaders`) çalışacak şekilde yapılandır.

- [ ] **Step 6: Testleri çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Relay.Tests`
Expected: PASS

- [ ] **Step 7: Commit**

```bash
git add src/Relay tests/Relay.Tests
git commit -m "feat(relay): websocket pairing endpoint with opaque frame relay"
```

---

### Task 5: Yerelleştirme altyapısı (Client ve Support ortak)

**Files:**
- Create: `src/Client/Resources/Strings.resx`, `src/Client/Resources/Strings.tr.resx`, `src/Support/Resources/Strings.resx`, `src/Support/Resources/Strings.tr.resx`
- Test: `tests/Shared.Tests/LocalizationTests.cs`

**Interfaces:**
- Consumes: Task 0
- Produces: `Strings.<Key>` (anahtarlar: `CodeLabel`, `Connect`, `ConsentPrompt`, `Disconnect`, `AccessOn`, `ErrorCodeInvalid`, `ErrorCodeUsed`, `ErrorCodeExpired`, `ErrorNetwork`). Dil seçimi `CultureInfo.CurrentUICulture`; `tr*` ise Türkçe, değilse İngilizce.

- [ ] **Step 1: Failing test — her anahtar iki dilde de var**

Her iki `.resx` dosyasındaki anahtar kümesinin eşit olduğunu test et.

- [ ] **Step 2: Testi çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Shared.Tests --filter Localization`
Expected: FAIL

- [ ] **Step 3: Uygulama**

`.resx` dosyalarını yaz. Anahtar adlarını yukarıdaki listeye göre sabitle.

- [ ] **Step 4: Testi çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Shared.Tests --filter Localization`
Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add src tests
git commit -m "feat: tr and en resources for client and support"
```

---

### Task 6: Müşteri — ekran yakalama (Desktop Duplication)

**Files:**
- Create: `src/Client/Capture/ScreenCapturer.cs`, `src/Client/Capture/FrameDiff.cs`
- Test: `tests/Client.Tests/FrameDiffTests.cs` (tests/Client.Tests projesini Task 0 sonrası ekle)

**Interfaces:**
- Consumes: Task 0
- Produces:
  - `class ScreenCapturer : IDisposable { ScreenCapturer(int monitorIndex); bool TryCaptureFrame(out Bitmap? frame, out Rectangle[] dirtyRects, int timeoutMs); }`
  - `static class FrameDiff { Rectangle[] Diff(Bitmap previous, Bitmap current, int tileSize); }` — 64x64 karolar; değişen karoların birleşik dikdörtgenleri.

- [ ] **Step 1: Failing test — FrameDiff değişmeyen karoyu atlar**

İki aynı bitmap verildiğinde `Diff` boş dizi döner; bir pikseli değiştirince yalnızca o karoyu içeren dikdörtgen döner.

- [ ] **Step 2: Testi çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Client.Tests --filter FrameDiff`
Expected: FAIL

- [ ] **Step 3: Uygulama**

`FrameDiff` tile karşılaştırması için `LockBits` ile ham bayt karşılaştırır. `ScreenCapturer` Vortice ile `IDXGIOutputDuplication.AcquireNextFrame` kullanır; DPI için her monitörü `DXGI_OUTPUT_DESC` ile al. Hata `DXGI_ERROR_ACCESS_LOST` ise duplication'ı yeniden oluşturur.

- [ ] **Step 4: Testi çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Client.Tests`
Expected: PASS

- [ ] **Step 5: Manuel doğrulama**

Client projesinde küçük bir konsol modu ya da test: bir saniyede kaç karede değişiklik yakalandığını yazdır. Expected: boşta iken 0 karo, pencere hareket ederken değişen karolar.

- [ ] **Step 6: Commit**

```bash
git add src/Client tests/Client.Tests
git commit -m "feat(client): desktop duplication capture with tile diff"
```

---

### Task 7: Müşteri — giriş enjeksiyonu (SendInput)

**Files:**
- Create: `src/Client/Input/InputInjector.cs`, `src/Shared/InputEvent.cs`
- Test: `tests/Client.Tests/InputEventTests.cs`

**Interfaces:**
- Consumes: Task 1 (serileştirme deseni)
- Produces:
  - `record InputEvent(InputKind Kind, int X, int Y, int Button, int KeyCode, bool Down)` — `enum InputKind { MouseMove, MouseButton, Wheel, Key, Text }`; `byte[] Serialize()`, `static InputEvent Parse(byte[])`
  - `class InputInjector { void Inject(InputEvent e, Rectangle monitorBounds); bool TryInject... }` — `X/Y` koordinatları `[0,65535]` normalize; `Inject` yerel ekran koordinatına çevirir.

- [ ] **Step 1: Failing test — serileştirme round-trip** (Shared'a taşınan InputEvent için)

- [ ] **Step 2: Failing test — koordinat dönüşümü**

Monitör sınırı `(1920, 0, 1920, 1080)` iken `X=32767` → yerel `x ≈ 1920 + 960`.

- [ ] **Step 3: Testleri çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Client.Tests --filter InputEvent`
Expected: FAIL

- [ ] **Step 4: Uygulama**

`SendInput` P/Invoke ile; `INPUT` yapısını `MOUSEINPUT`/`KEYBDINPUT` için doğru düzenle. `Text` için `KEYEVENTF_UNICODE`. `SendInput` 0 döndürürse (UAC/güvenli masaüstü) bir `InjectionBlocked` olayı yükselt.

- [ ] **Step 5: Testleri çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Client.Tests`
Expected: PASS

- [ ] **Step 6: Commit**

```bash
git add src/Client src/Shared tests/Client.Tests
git commit -m "feat(client): input event protocol and SendInput injection"
```

---

### Task 8: Müşteri — onay, izin ve oturum göstergesi

**Files:**
- Create: `src/Client/Consent/ConsentWindow.xaml`, `src/Client/Consent/ConsentWindow.xaml.cs`, `src/Client/Session/ClientSession.cs`, `src/Client/Session/AccessState.cs`
- Test: `tests/Client.Tests/AccessStateTests.cs`

**Interfaces:**
- Consumes: Task 2 (`SecureChannel`, `Spake2`), Task 4 (relay), Task 5 (resources)
- Produces:
  - `class AccessState { bool ViewAllowed { get; } bool ControlAllowed { get; } void Grant(AccessKind k); void RevokeAll(); }` — `enum AccessKind { View, Control }`
  - `class ClientSession { Task RunAsync(string code, CancellationToken ct); }` — onay isteği, izin durumu, bağlantı kesme.

- [ ] **Step 1: Failing test — kontrol izni yoksa girdi reddedilir**

```csharp
[Fact] public void Control_requires_explicit_grant() {
    var s = new AccessState();
    s.Grant(AccessKind.View);
    Assert.False(s.ControlAllowed);
}
```

- [ ] **Step 2: Failing test — RevokeAll her iki izni de kaldırır**

- [ ] **Step 3: Testleri çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Client.Tests --filter AccessState`
Expected: FAIL

- [ ] **Step 4: Uygulama**

`ConsentWindow` iki ayrı onay düğmesi sunar ("Görüntüyü paylaş" / "Kontrole izin ver"), varsayılan kapalı. Oturum sırasında ekranın üstünde kalıcı "Uzaktan erişim açık" şeridi ve "Bağlantıyı kes" düğmesi. Kesme, relay'e `Close` gönderir ve yakalamayı durdurur.

- [ ] **Step 5: Testleri çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Client.Tests`
Expected: PASS

- [ ] **Step 6: Commit**

```bash
git add src/Client tests/Client.Tests
git commit -m "feat(client): consent prompt, per-kind access state, session banner"
```

---

### Task 9: Müşteri — kod ekranı ve oturum döngüsü

**Files:**
- Create: `src/Client/MainWindow.xaml`, `src/Client/MainWindow.xaml.cs`, `src/Client/Session/CodeGenerator.cs`
- Modify: `src/Client/App.xaml.cs`

**Interfaces:**
- Consumes: Task 1 (`SessionCode`), Task 2, Task 4, Task 8
- Produces: Uygulama açılınca 9 haneli kod ve 5 dakikalık geri sayım gösterilir; süre dolunca yeni kod üretilir; eşleşme gelince `ClientSession` başlar.

- [ ] **Step 1: Manuel test senaryosu**

Client'ı başlat; kodu, geri sayımı ve yenilenmeyi gözle. Expected: 300 saniyede bir yeni kod; eşleşme olunca onay penceresi açılır.

- [ ] **Step 2: Uygulama ve kısa doğrulama**

Run: `dotnet build src/Client`
Expected: Build başarılı.

- [ ] **Step 3: Commit**

```bash
git add src/Client
git commit -m "feat(client): code screen with countdown and session loop"
```

---

### Task 10: Destek uygulaması — bağlantı, görüntüleme ve kontrol gönderimi

**Files:**
- Create: `src/Support/MainWindow.xaml`, `src/Support/MainWindow.xaml.cs`, `src/Support/Session/SupportSession.cs`, `src/Support/Viewer/RemoteViewer.cs`
- Test: `tests/Support.Tests/RemoteViewerCoordinateTests.cs` (tests/Support.Tests projesini ekle)

**Interfaces:**
- Consumes: Task 2 (`Spake2`, `SecureChannel`), Task 4 (relay), Task 6 (`FrameDiff` mantığının karşı tarafı: tile çerçeveleri), Task 7 (`InputEvent`), Task 5
- Produces:
  - `class RemoteViewer { PointF ToRemote(PointF viewPoint, Size viewSize, Size remoteSize); }`
  - `class SupportSession { Task ConnectAsync(string code, CancellationToken ct); void SendInput(InputEvent e); }`

- [ ] **Step 1: Failing test — koordinat dönüşümü**

Görüntü boyutu `(800, 450)`, uzak ekran `(1920, 1080)`; görüntüdeki `(400, 225)` → uzak `(960, 540)`.

- [ ] **Step 2: Testi çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/Support.Tests`
Expected: FAIL

- [ ] **Step 3: Uygulama**

`ToRemote` ölçekleme ve en-boy oranı için letterbox ofsetini hesaba katar. `SupportSession` kod girişinden `Spake2` ile anahtarı çıkarır, `SecureChannel` ile tile çerçevelerini çözer ve `WriteableBitmap` üzerine çizer. Kontrol olaylarını yalnızca müşteri tarafından `ControlAllowed` bildirildiğinde gönderir.

- [ ] **Step 4: Testi çalıştır, geçtiğini doğrula**

Run: `dotnet test tests/Support.Tests`
Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add src/Support tests/Support.Tests
git commit -m "feat(support): viewer, coordinate mapping and encrypted control channel"
```

---

### Task 11: Uçtan uca test

**Files:**
- Create: `tests/EndToEnd/EndToEndTests.cs`, `tests/EndToEnd/EndToEnd.csproj`

**Interfaces:**
- Consumes: Task 2–4, Task 6–10 çekirdeği (headless mod: yakalama ve giriş arayüzle değil, test sahtesiyle)
- Produces: Üç senaryo.

- [ ] **Step 1: Failing test — doğru kodla eşleşme ve çerçeve gidişi**

Relay'i `WebApplicationFactory` ile aç; iki headless sahte istemci ve destek bağlanır; bir çerçeve iki yönde de çözülür.

- [ ] **Step 2: Failing test — relay trafiği çözemez**

Relay tarafındaki kayıtlarda çerçeve içeriğinin düz metin olmadığını ve kodun geçmediğini doğrula.

- [ ] **Step 3: Failing test — izin verilmezse kontrol gitmez**

Müşteri yalnızca `View` verdiğinde destek gönderdiği `InputEvent`'in istemci tarafında uygulanmadığını doğrula.

- [ ] **Step 4: Testleri çalıştır, başarısız olduğunu doğrula**

Run: `dotnet test tests/EndToEnd`
Expected: FAIL

- [ ] **Step 5: Gerekli düzeltmeleri uygula ve testleri geçir**

Run: `dotnet test tests/EndToEnd`
Expected: PASS

- [ ] **Step 6: Commit**

```bash
git add tests/EndToEnd
git commit -m "test: end-to-end pairing, opaque relay, and consent enforcement"
```

---

### Task 12: Paketleme ve kurulum

**Files:**
- Modify: `src/Client/Client.csproj`, `src/Support/Support.csproj`
- Create: `publish.ps1`

**Interfaces:**
- Consumes: tüm görevler
- Produces: Tek dosya `Client.exe` ve `Support.exe`; `publish.ps1` iki uygulamayı `dist/` altına yayınlar.

- [ ] **Step 1: Yayın ayarlarını ekle**

`PublishSingleFile=true`, `SelfContained=true`, `RuntimeIdentifier=win-x64` her iki WPF projesine.

- [ ] **Step 2: Yayınla**

Run: `powershell -File publish.ps1`
Expected: `dist/Client.exe` ve `dist/Support.exe` oluşur.

- [ ] **Step 3: Commit**

```bash
git add src publish.ps1
git commit -m "build: single-file self-contained publish for client and support"
```

---

## Kapsam dışı ve sonraya bırakılanlar

- Aracı sunucunun barındırılması (VPS seçimi, alan adı, TLS sertifikası).
- Kod imzalama (SmartScreen).
- H.264 görüntü aktarımı.
- Oturum kayıtları.
