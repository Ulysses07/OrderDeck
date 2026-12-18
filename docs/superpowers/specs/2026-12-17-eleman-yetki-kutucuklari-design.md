# Panelde eleman başına bölüm yetkisi (kutucuklar) — tasarım

Tarih: 2026-12-17 · Durum: sahip onaylı (bölüm listesi ve model), uygulama stok düzeltmeleri birleştikten sonra.

## 1. Amaç ve neden

Yayıncı (lisans sahibi) panelde her eleman için hangi bölümleri görebileceğini ve kullanabileceğini tek tek seçmek istiyor. Bugün yalnız iki sabit rol var (`staff`: neredeyse her şey, `stock`: yalnız Katalog ve Stok). Sahip ince ayar istiyor: örneğin bir elemana siparişleri açıp ödemeleri kapatmak. Kural sunucuda zorunlu olmalı; yalnız menüyü gizlemek yetmez.

## 2. Sahip kararları

- **Model:** eleman başına kutucuklar (hazır rol paketi değil).
- **9 kutucuk:**

| Anahtar | Kutucuk | Kapsadığı ekranlar (bugünkü panel yolları) |
|---|---|---|
| `payments` | Ödemeler | `/dekontlar` (Dekontlar ve Havaleler) |
| `orders` | Siparişler ve kargo | `/siparisler`, `/siparisler/:sessionId`, `/bekleyen-kargolar`, `/alici-odemeli`, `/kargo-dosyalari` |
| `catalog` | Katalog | `/katalog`, `/katalog/urun/*` |
| `stock` | Stok | `/stok`, `/stok/urun/:productId` |
| `customers` | Müşteriler | `/musteriler`, `/musteriler/:customerId`, `/arama` |
| `whatsapp` | WhatsApp | `/whatsapp-sohbetler/*`, `/whatsapp-mesaj-sablonlari/*`, `/whatsapp-sablonlari` |
| `announcements` | Duyurular | `/duyurular/*` |
| `reports` | Raporlar | `/hizli-istatistik`, `/yayin-raporu` |
| `returns` | İade | İade geldi ekranı (iade/değişim planıyla gelecek) |

- **Yalnız sahipte kalır (elemana hiçbir zaman açılmaz):** Ekip yönetimi (`/ekip` düzenleme), WhatsApp Bağla, SMS ve İYS kurulumu, Destek talepleri, Müşteri davet kodu.

## 3. Uygulayıcı kararları (Claude, gerekçeli)

- **Geçişte kimse yetki kaybetmez:** bugün `staff` olan her eleman 9 kutucuğun hepsi açık, `stock` olan eleman yalnız `catalog` + `stock` açık başlar. Yeni davetin varsayılanı: hiçbiri açık değil, sahip seçer (en az ayrıcalık).
- **Maliyet görünürlüğü:** ayrı kutucuk yok. Ürün maliyeti yalnız `reports` açık olana görünür. Bugünkü davranış aynen korunur (`staff` maliyeti görür, `stock` görmez).
- **Değişiklik anında geçerli:** sunucu zaten her istekte operatörü veritabanından doğruluyor (stok düzeltmeleri S05, `ValidateOperatorAsync`). Yetkiler bu okumaya eklenir; jetona gömülü eski yetkiye güvenilmez. Sahip bir kutucuğu kapatınca elemanın bir sonraki isteği reddedilir.
- **Varsayılan kapalı:** her panel ucu ya tek bir yetkiye ya "yalnız sahip"e ya da "her oturum açmış eleman"a (ör. kendi oturumu, çıkış) açıkça bağlanır. İşaretsiz uç elemana kapalıdır. Bugünkü `[AllowStockStaff]` + `StockStaffScopeFilter` kalıbı genelleştirilir; envanter testi işaretsiz yeni ucu yakalar.
- **Paylaşılan uçlar:** birden çok bölümün ekranı aynı okuma ucunu kullanıyorsa (ör. müşteri arama) uç, o bölümlerden **herhangi** biri açık olana açılır; ama yanıt yalnız o bölümün ekranının ihtiyaç duyduğu alanları döner. Plan her paylaşılan ucu tek tek listeler.
- **Panel:** menü, rozetler (ör. bekleyen ödeme rozeti yalnız `payments` açıksa) ve açılış ekranı yetkiye göre süzülür; açılış ekranı ilk açık bölümdür. Doğrudan adresle kapalı bir bölüme girilirse "Bu bölüme erişim yetkin yok" gösterilir. Hiç kutucuğu açık olmayan eleman yalnız çıkış görür.
- **Ekip ekranı:** sahip her elemanın satırında 9 kutucuğu görür ve değiştirir; kaydetme sunucuda doğrulanır. Elemanlar Ekip'i salt okunur görmeye devam eder ama başkalarının yetkilerini görmez.
- **`Role` sütunu:** geriye uyum için kalır (eski jetonlar ve `stock` maliyet kuralı geçiş boyunca); yeni yetki sütunu tek doğruluk kaynağı olur. Daraltma (eski rol mantığının silinmesi) ayrı, sonraki bir adımdır.
- **Masaüstü (WPF):** kapsam dışı. Stok düzeltmeleri S21 operatörleri masaüstü uçlarından zaten kapatıyor.

## 4. Hedefler, hedef dışı, ters hedefler

- **Hedef:** sahip her elemana bölüm bazında erişim verir; sunucu bunu her istekte uygular; mevcut ekip bugünkü erişimini korur.
- **Hedef dışı:** bölüm içinde okuma/yazma ayrımı, işlem bazında yetki, masaüstü yetkileri, yetki değişikliği denetim günlüğü (gerekirse sonra).
- **Ters hedef (çalışsa da başarısızlık sayılır):** sahibin kendini kilitlemesi; geçişte bir elemanın bugün kullandığı ekranı kaybetmesi; yalnız menüde gizlenip uçta açık kalan bölüm; yetkisi kapatılan elemanın eski jetonla bir süre daha erişmesi.

## 5. Bağımlılıklar ve sıra

- Taban: stok düzeltmeleri (`fix/stok-duzeltmeleri`) master'a birleştikten sonra master. Özellikle S05 (`ValidateOperatorAsync`, operatör yenileme) ve S21 (masaüstü uçları operatöre kapalı) üstüne kurulur.
- İade/değişim planı (`docs/iade-degisim-tasarim`) yeni uçlar ekliyor. Hangisi önce uygulanırsa uygulansın, iade uçları `returns` yetkisine bağlanır; bu plan `returns` anahtarını tanımlar, iade planı kendi uçlarını onunla işaretler.
- Göçler genişlet/daralt kuralına uyar (deploy otomatik geri alma göçü geri almaz).

## 6. Plana bırakılanlar

- Yetkilerin saklama biçimi (bit bayrağı, ayrı tablo vb.) ve göç adımları.
- Her panel ucunun hangi yetkiye bağlandığı tam envanteri (dosya:satır ile).
- Panelde yetki bilgisinin istemciye nasıl geldiği (ör. oturum yanıtı veya ayrı uç) ve değiştiğinde menünün nasıl tazelendiği.
