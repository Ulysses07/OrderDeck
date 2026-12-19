# Yayın dışı satış ve müşteri kartı işlemleri — tasarım

Tarih: 2026-12-18 · Durum: sahip onaylı. Uygulama sırası: stok düzeltmeleri → eleman yetkileri → **bu iş** → iade → ürün fotoğrafı → WhatsApp otomatik gönderim.

## 1. Amaç ve neden

Yayın dışında bir müşteri ürün isteyince (ör. ertesi gün WhatsApp'tan) yayıncı bunu bugün **sistem dışında elle** takip ediyor. Satış sisteme girmediği için stok, kargo dosyası, bakiye ve ödeme isteği bu satışı görmüyor. Sahip, müşteri kartından ürün ekleyebilmek; aynı karttan iptal ve iadeyi de seçerek yapabilmek istiyor. Hem panelden (telefon) hem masaüstünden.

## 2. Bugünkü durum (salt okunur keşif, `stok-fix` ağacı)

- Her satış bir yayın oturumuna bağlı olmak zorunda: WPF `Label.SessionId` NOT NULL, `StreamSession` FK ON DELETE CASCADE (`OrderDeck.Core/Storage/Migrations/002_pivot_to_labels.sql:16,25`). WPF etiketi yalnız canlı sohbet akışında oturumla yaratır (`OrderDeck.Core/Sales/LabelService.cs:47,66,147`; tek çağıran `OrderDeck.App/ViewModels/MainShellViewModel.cs:2163`).
- Sunucu siparişi yalnız WPF kopya uçlarından alır: `orders/sync` (`LicensesSessionsSyncController.cs:527`, lisansa ait olmayan SessionId tüm partiyi 400 ile reddeder :568-605), `sales/backfill` (`LicensesSalesController.cs:458`), `sales/commands` `AddBackup` (`AddBackupCommandHandler.cs:164-181`; komutlar Mode Off'ta 409 `mode-off`, `SalesCommandService.cs:134`). Panelde sipariş yaratan uç yok (`PanelOrdersController.cs` salt okunur).
- Oturumlar yalnız WPF `sessions/sync` ya da geri doldurmayla yaratılır (`Domain/StreamSession.cs`, `OwnerReplicaId`, `ReleasedAt`, `ForceEndedBy`). `SalesSyncMode` varsayılan Off, yalnız CLI değiştirir (`Domain/SalesSyncMode.cs:11-17`); sahibin lisansında On.
- Oturumsuz sipariş: değişiklik akışı taşımaz (`Services/Sync/SalesChangesFeed.cs:11-12,65-67`), WPF "Sipariş oturumsuz" ile reddeder (`OrderDeck.Core/Storage/Repositories/SalesFeedRepository.cs:261-262`), kargo filtresi `UnknownOrigin` sayar (`Services/Bank/Shipping/ShippingOrderFilter.cs:31-33,98-100`), oturum kapsamlı ödeme isteği görmez.
- Stok: `StockLedgerReconciler.Desired` oturuma bakmaz; ürün bağlı, ücret değil, iptal değil, geçici yedek değilse −1 (`Services/Stock/StockLedgerReconciler.cs:74-98`).
- WPF kargo dosyası müşteri başına tek açık dosya, oturumdan bağımsız (`OrderDeck.Core/Sales/ShipmentService.cs:55,78,117`).
- Panel müşteri kartı (`OrderDeck-Mobile .../screens/CustomerDetailScreen.tsx`): kimlik, istatistik, bakiye kartı, aktif kargolar, son siparişler; sipariş ekleme yok. Ürün arama: `GET /api/panel/products?q=` ad, SK kodu ya da tam varyant barkodu (`PanelProductsController.cs:107,143-167`). Yayın koduyla arama yok.

## 3. Sahip kararları

- **Müşteri kartında üç işlem:** Ürün ekle (yayın dışı satış), İptal et (kargoya çıkmamış ürünler, toplu seçim), İade al (iade planının ekranı, o müşteri seçili açılır).
- **Hem panelden hem masaüstünden**; ikisi de sunucudaki aynı kuralı kullanır.
- **Yaklaşım A — günlük yayın dışı oturum:** her gün için otomatik bir "Yayın dışı satışlar — GG.AA" oturumu; yayın dışı satış o günün oturumuna yazılır; gün bitince kendiliğinden kapanır. (Oturumsuz satış yaklaşımı B reddedildi: WPF şeması, akış, kargo ve ödeme kurallarının hepsini değiştirir.)
- **Etiket:** yayın dışı satışın etiketi masaüstü açılınca "Basılmamış yayın dışı etiketler" listesinden basılır; paketleme bugünkü gibi kalır, basılmamışlar birikir ve görünür.

## 4. Uygulayıcı kararları (Claude, sahibe yazıldı, itiraz gelmedi)

- **Ürün seçimi:** SK kodu, ürün adı ya da barkodla arama; varyantlı üründe beden seçimi; eksensiz ürün tek seçim. Bir müşteriye birden fazla ürün tek seferde eklenebilir.
- **Fiyat:** katalog fiyatı gelir, değiştirilebilir; boş ya da 0 TL açık onay ister.
- **Satışın etkileri:** normal satış gibi: stoktan düşer, müşterinin açık kargo dosyasına girer, bakiyeye ve toplu (`cumulative`) ödeme isteğine yansır, masaüstüne eşitleme ile iner.
- **İptal et:** kargoya çıkmamış ürünler (yayın satışları dahil) toplu seçilip tek seferde iptal edilir; mevcut iptal kuralları (stok +1, bakiye) aynen uygulanır.
- **Yetki:** eleman yetkileri planında `orders` ("Siparişler ve kargo") iznine bağlanır; iade girişi `returns` iznine.
- **Kapsam dışı:** WhatsApp ile otomatik fotoğraf/mesaj (ayrı iş; sonra yayın dışı satışları da kapsayacak), müşteri uygulamasında sipariş.

## 5. Hedefler, hedef dışı, ters hedefler

- **Hedef:** yayın dışı satış sisteme normal satış olarak girer; stok/kargo/bakiye/ödeme/etiket kendiliğinden doğru; iptal ve iade müşteri kartından toplu seçimle.
- **Hedef dışı:** oturumsuz sipariş modeli; yeni ödeme akışı.
- **Ters hedef:** aynı ürünün iki kez yazılması (çift tıklama, yanıt kaybı); yayın dışı oturumun canlı yayın oturumuyla karışması (bilgisayarlar arası devir, yayın raporu); etiketin hiç basılmadan unutulması; panelden yazılan satışın masaüstüne inmemesi.

## 6. Plana bırakılanlar (gerekçeli kararla)

- Günlük oturumu kim yaratır ve sahiplenir (sunucu tarafı oturum mu, WPF kopyası mı); `OwnerReplicaId`/devir/`ForceEnded` anlamı; "gün" sınırı (Europe/Istanbul); oturum kapanınca o güne geç gelen satış.
- Panelden satışın sunucu yolu (yeni panel ucu; `sales/commands` benzeri tekrar güvenceli komut, istek kimliği; Mode Off lisanslarda davranış).
- Masaüstünden yayın dışı satış (WPF'te müşteri kartı/arama ekranından) ve basılmamış yayın dışı etiketler listesi.
- Panelden toplu iptalin sunucu yolu ve WPF'e inişi; mevcut WPF iptal kuralıyla tutarlılık.
- Yayın raporu, hızlı istatistik ve oturum listelerinde yayın dışı oturumun gösterimi.
- Eski masaüstü sürümleriyle uyum (yayın dışı oturumu ve satışı nasıl görürler); sahibin "tüm işler bitince tek masaüstü sürümü" kararı.
