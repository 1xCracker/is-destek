# Uzak Destek Uygulaması — Tasarım (Taslak)

## Amaç
Teknik destek ekibinin, destek aldığı kişinin Windows bilgisayarına internet üzerinden bağlanıp ekranı görmesi ve izin verilmesi halinde fare-klavye kontrolü alması. AnyDesk benzeri, ama önce teknik destek senaryosu için.

## Hedefler (v1)
- Farklı ağlarda ve şehirlerde çalışan internet bağlantısı (aracı sunucu üzerinden).
- Müşteri tarafı küçük bir Windows uygulaması; destek tarafı ayrı bir Windows uygulaması.
- Tek kullanımlık oturum kodu ile bağlantı.
- Uçtan uca şifreli görüntü ve kontrol verisi.
- Türkçe ve İngilizce arayüz; yeni dil eklenebilir olmalı.
- Müşteri her an bağlantıyı görebilir ve kesebilir.

## Hedef dışı (v1)
- Mac / Linux desteği.
- Dosya aktarımı, ses, pano senkronizasyonu.
- Onaysız (unattended) erişim.
- Birden fazla ekran aynı anda (tek ekran seçimi yeterli).

## Karşıt hedefler (olmaması gerekenler)
- Müşterinin onayı olmadan bağlantı kurulamaz.
- Aracı sunucu ekran içeriğini ya da kontrol verisini okuyamaz.
- Oturum kodu ve ekran içeriği log'lara yazılmaz.

## Kısıtlar
- Geliştirme ortamı: Windows 11, .NET 8.
- Aracı sunucu için bir sunucu (VPS) gerekir; hosting kararı sonraya bırakıldı.
- Klasör henüz git deposu değil.

## Yaklaşım (seçildi: .NET 8)
- **Dil ve platform:** C# / .NET 8.
- **Arayüz:** WPF (hem müşteri hem destek uygulaması). Dil dosyaları `.resx` ile; varsayılan işletim sistemi diline göre, yoksa İngilizce.
- **Ekran yakalama:** Desktop Duplication API (DXGI), yedek olarak GDI.
- **Kontrol:** Windows `SendInput` (P/Invoke).
- **Görüntü aktarımı v1:** Değişen bölgelerin JPEG olarak gönderilmesi. H.264 sonraki sürüm.
- **Aracı sunucu:** ASP.NET Core, WebSocket üzerinden TLS. Sadece şifreli çerçeveleri yönlendirir.

## Bağlantı ve güvenlik modeli
1. Müşteri uygulamasını açar; ekranda 9 haneli tek kullanımlık kod ve oturum süresi (5 dk) görünür.
2. Destek kişisi kodu girer; aracı sunucu iki tarafı eşleştirir.
3. İki taraf ephemeral ECDH ile anahtar değişimi yapar; kod, anahtar türetmede doğrulama olarak kullanılır (kod doğru değilse bağlantı kurulmaz).
4. Görüntü ve komutlar AES-GCM ile şifrelenir. Sunucu sadece şifreli veri görür.
5. Müşteri tarafında "Bağlanmak istiyor — izin ver?" penceresi çıkar. Görüntü izni ve kontrol izni ayrı düğmelerle verilir.
6. Oturum boyunca ekranda "Uzaktan erişim açık" göstergesi ve "Bağlantıyı kes" düğmesi bulunur. Kesilince oturum hemen biter.
7. Kod tek kullanımlıktır ve 5 dakikada sona erer.

## Dil desteği
- Tüm metinler `.resx` dosyalarında. Başlangıçta tr ve en.
- Yeni dil için sadece yeni bir `.resx` eklenir.

## Yaklaşımlar (değerlendirilenler)
1. **C#/.NET 8 — seçildi:** Windows API'lerine doğrudan erişim, düşük gecikme, tek `.exe` paketleme.
2. **Electron:** Çok platforma daha kolay taşınır, ama ekran yakalama için yerel modüller ve daha yüksek kaynak kullanımı.
3. **Python:** Hızlı prototip için iyi, ama ürün ve paketleme için zayıf.

## Benim kararlarım (onayınla kesinleşir)
- Görüntü aktarımı v1'de JPEG; H.264 sonra.
- Arayüz WPF (WinForms yerine; dil ve tema desteği daha iyi).
- Proje iskeleti: `Client` (müşteri), `Support` (destek), `Relay` (aracı sunucu), `Shared` (ortak protokol).

## Kalan açık konular (sonraya)
- Aracı sunucunun nerede barındırılacağı.
- Kod imzalama (Windows SmartScreen uyarısını azaltmak için).
- Oturum kayıtları tutulacak mı, tutulacaksa nasıl.
