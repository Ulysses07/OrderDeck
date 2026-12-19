# Yayın dışı satış ve müşteri kartı işlemleri — uygulama planı

**Amaç** — Yayın dışında istenen ürün, panelden veya masaüstünden müşteri kartında satış olarak yazılsın. Satış normal satış gibi stoktan düşsün, kargo dosyasına bağlanabilsin, basılınca bakiyeye ve toplu ödeme isteğine girsin, masaüstüne insin. Kargoya çıkmamış satırlar aynı karttan toplu seçilip tek seferde iptal edilsin.

**Mimari** — Sunucu her lisans ve İstanbul günü için tek bir "Yayın dışı satışlar — GG.AA" oturumu açar. Bu oturum doğduğu anda devredilmiş sayılır, hiçbir bilgisayarın değildir ve yalnız sunucu komutuyla yazılır. Satış ve toplu iptal mevcut `sales/commands` hattına iki yeni komut türü olarak eklenir. Panel aynı hatta kopyasız bir girişle bağlanır, masaüstü bugünkü komut istemcisini kullanır. Satırlar değişiklik akışıyla bütün bilgisayarlara iner. Masaüstü bu oturumu "son yayın" okuyucularından ayırır ve basılmamış satırları ayrı bir listede gösterir.

**Yığın** — ASP.NET Core 10, EF Core 10, SQL Server, xUnit, Testcontainers · .NET 10 WPF, Core, SQLite, Dapper · OrderDeck-Mobile paneli, React 18, TypeScript 5, TanStack Query, Zustand, Capacitor, Vitest, Testing Library.

**Tasarım yolu** — [docs/superpowers/specs/2026-12-18-yayin-disi-satis-musteri-karti-design.md](../specs/2026-12-18-yayin-disi-satis-musteri-karti-design.md) §§3–6. Çoklu bilgisayar kuralları [2026-10-13 yayın ve etiket senkronu](../specs/2026-10-13-yayin-etiket-senkron-design.md) §2, §3.3 (DM1–DM8), §4.4, §4.6, §5.9 ve M22'den gelir.

**Uygulama tabanı** — Sıra **stok düzeltmeleri → eleman yetkileri → bu iş → iade**. Stok ve yetki planları birleştikten sonra LiveDeck'in güncel `master` dalından, panelde yetkilerin birleştiği `main` dalından yeni dal aç. Satır numaraları `stok-fix` çalışma ağacından (`1a796bf4` ve commit edilmemiş S19–S23 dosyaları) ve `stok-panel` ağacından (`c0c944b`) okundu. Birleşmeden sonra satır kayarsa üye ve test adını izle. Yetki planı adımları (Y01–Y33) [2026-12-17-eleman-yetki-kutucuklari.md](2026-12-17-eleman-yetki-kutucuklari.md) dosyasına aittir.

## Yetki dalına göre ön denetim (18.12)

Plan, yetki dalının `81d5cbf6` (LiveDeck) ve `e0d6920` (panel) başlarına karşı denetlendi. Yaklaşık 170 dayanak doğru. Eksik dosya, eksik test sınıfı veya eksik üye yok. Aşağıdaki satırlar plandaki eski satır numaralarının yerine geçer. Davranışı değiştiren düzeltmeler (W06, D14, P04) ayrıca görevlerin içine işlendi.

| Görev | Güncel dayanak |
|---|---|
| D02 | `LicenseDbContext.cs`: `Entity<License>` 307, `Entity<StreamSession>` 539–561, indeksler 548–560 (`IX_StreamSessions_LicenseId_Unreleased` 558–560). Açılış damgası için örnek `License.OperatorSectionsEnabledAt` (`License.cs:74`). En yeni sunucu göçü `20261218090725_PanelDevicePrincipal`. |
| D03, §6 | `sales/state` canlı listesi `LicensesSalesController.cs:211`, `SalesStateDto` 178–190. |
| D05, D11 | `Program.cs`: ayarlar 207–208, `SalesCommandService` 228, `ISalesCommandHandler` kayıtları 229–248 (sonuncusu `ForceEndCommandHandler`). |
| D06 | `ProductStructureLock` `internal` ve kurucusunda `db` alır (`ProductStructureLock.cs:46`). İşleyici kendi `new ProductStructureLock(db)` örneğini kurar. Defter (`StockLedgerWriter.PrepareAsync`, satır 62) aynı `Shared` kilidi aynı işlemde yeniden alır, zararsızdır. |
| D07, Küresel | Masaüstündeki silme: `SalesFeedRepository.cs` silme SQL'i 560–566, `PurgeRemoteRows` 580, `ApplyModeOff` 638. |
| D12 | `PanelProductsController.List` 154–289, eşleşme bloğu 220–235 (`NameSearch`, `Code`, tam `Barcode`), kapak adresi 262–281. Liste ucu Y12 ile `Catalog\|Stock` ve `PanelViewScope` taşır, satış araması bu kuralı almaz. |
| P01 | `apiError.ts`: `problemMessage` 14, `problemTitle` 51, `isPanelUpdateRequired` 32, `isSectionForbidden` 37. `stockEntryIntent.ts` 154 satır, `newRequestId` 63. `accessRevision` mağazada (`auth/store.ts:33`), `useAuthStore(s => s.accessRevision)` ile okunur. |
| R01 | `TwoPcSalesStack.cs` bir dosyadır, içindeki sınıf `SalesPc` (satır 49). `TwoPcSalesConvergenceTests` `.cs` ve `.BankShipping.cs` olarak bölünmüştür. |
| W01 | En yüksek yerel göç `051_stock_wait.sql`, `052_off_broadcast_session.sql` doğru numara. |

Yetki dalında doğrulanan sözleşmeler: `PanelSection.Orders = 2`, `Returns = 256`, `All = 511`. Öznitelik `[PanelAccess(PanelSection.Orders)]` biçimindedir, yalnız yöntemlere ve eylem başına tek. Y08 `Expected` satırı `Row(Verb, Route, "Controller.Action", "orders")` biçimindedir, yeni eylemler `SharedReads`'e girmez. Yeni denetleyici `[Authorize(AuthenticationSchemes = "Bearer-Customer")]` taşır ve `OrderDeck.LicenseServer.Controllers.Panel` ad alanındadır. Panel sürüm başlığı `OperatorPanelVersion.Header`.

## Küresel kısıtlar

- **Günlük oturum (sahip kararı, Yaklaşım A).** Her lisans ve her İstanbul günü için en çok bir yayın dışı oturum vardır. Yayın dışı satış yalnız o günün oturumuna yazılır. Oturumsuz satış yoktur.
- **Gün.** Gün `Europe/Istanbul` saatine göre 00:00'da başlar, ertesi 00:00'da biter. Satışın günü sunucunun komutu uyguladığı andan belirlenir. İstemci saati hiçbir kararda kullanılmaz.
- **Etiket (sahip kararı).** Yayın dışı satışın etiketi masaüstünde "Basılmamış yayın dışı etiketler" listesinden basılır. Paketleme bugünkü gibi kalır. Basılmayanlar birikir ve görünür kalır.
- **Fiyat.** Katalog fiyatı (`Product.DefaultPrice`) önerilir ve satır başına değiştirilebilir. 0 TL ancak açık onayla geçer. Boş fiyat gönderilemez. Yayın dışı oturumda "bir kodun tek fiyatı" kuralı (DM5) uygulanmaz: her satış ayrı anlaşmadır, "Fiyatı düzelt" bu oturumda kapalıdır, düzeltme iptal edip yeniden eklemektir.
- **Satışın etkileri.** Sipariş −1 stok yazar, akışla masaüstüne iner, müşterinin açık kargo dosyasına bağlanabilir. Müşteri toplamı ve toplu ödeme isteği yalnız basılmış etiketi sayar (`H/Sales/LabelRules.cs:89–90`). Yayın dışı satış da basıldığında bakiyeye ve ödeme isteğine girer. Bildirim, WhatsApp etiket kuralı ve shopper bildirimi üretilmez.
- **Toplu iptal.** Panelde kargoya çıkmamış, devredilmiş yayındaki satırlar toplu seçilir. Kayıt tek SQL işleminde müşterinin kargo kilidi altında yeniden denetlenir. Seçilen satırlardan biri bile bu arada kargoya çıkmış, iptal edilmiş veya değişmişse seçimin tamamı reddedilir. Birim değişikliği bugünkü `cancel` komutuyla aynıdır: `CancelledAt`, `CancelReason`, `CancelSetAt`, K7 dosya türetmesi ve stok +1.
- **İzinler.** Ürün ekleme, satış araması, iptal listesi ve toplu iptal yalnız `orders` (`PanelSection.Orders = 2`) ister. Müşteri kartını görmek için `customers` gerekir. İade girişi `returns` ister ve iade planında gelir. Sahip her zaman tam erişir. Her yeni panel eylemi tek bir `PanelAccessAttribute` kuralı taşır ve Y08 envanterine satır ekler.
- **Kip.** Bu işin sunucu yolları yalnız `SalesSyncMode.On` lisansta çalışır. Mod Off'ta panel 409 `mode-off` alır, masaüstünde "Ürün ekle" görünmez, masaüstünün bugünkü yerel iptali değişmez.
- **Acil kapatma.** `sales-sync disable` sonrası her masaüstü akıştan inmiş (`Origin='remote'`) oturum ve etiketleri siler (`C/Storage/Repositories/SalesFeedRepository.cs:527–564`). Yayın dışı satışın hiçbir masaüstünde yerel kopyası yoktur: stok düşmüş kalır, etiket basılamaz, satış bakiye ve ödeme isteğinden çıkar, Mod Off'ta panel de düzeltemez. Bu yüzden `disable` iptal edilmemiş yayın dışı satış varken açık kabul bayrağı olmadan uygulanmaz (D07).
- **Masaüstünde iade yok (PM kararı).** "İade al" yalnız panel müşteri kartında, iade planıyla gelir. Masaüstü müşteri kartına iade düğmesi eklenmez.
- **Masaüstü sürümü (sahip kararı).** Masaüstü sürümü bütün işler bitince tek seferde çıkacak. Sunucu ve panel önce yayımlanır. "Ürün ekle" lisans başına açılış damgası (`License.OffBroadcastSalesEnabledAt`) dolana kadar 409 `off-broadcast-not-ready` döner. Toplu iptal eski masaüstüyle de çalışır.
- **Stok sözleşmeleri.** Defter yalnız `SalesCommandService` içindeki `StockLedgerWriter.PrepareAsync` ve `ApplyAsync` ile, siparişle aynı `SaveChanges` içinde yazılır (`S/Services/Sync/Commands/SalesCommandService.cs:219–230`). Doğrudan `StockMovement` ekleme yok. S10: kilit sırası oturum ve müşteri kilitleri, ardından `ProductStructureLock.AcquireForSalesAsync` ile sıralı ve `Shared` ürün kilitleri. Katalog doğrulaması ilk kez ürün kilidi altında yapılır. Bekleme süresi sıfırdır, yapı meşgulse işlem geri alınır.
- **Göç.** Sunucu göçü yalnız ekler. Yerel SQLite göçü yalnız sütun ekler. Dağıtımın otomatik geri dönüşü göçü geri almaz.
- **Yayın penceresi.** Pazar, Pazartesi, Çarşamba ve Perşembe 20:00–01:00 (TR) arasında birleştirme, dağıtım veya sürüm yok. `master`'a birleştirme prod dağıtımıdır.
- **Depo PUBLIC.** Kodda, testte, günlükte ve belgede gerçek kişi adı, telefon, IBAN, belirteç veya müşteri verisi yok. Sahte olsa dahi literal kimlik bilgisi yazma. Parolayı ve belirteci koşumda üret: `$"{prefix}-{Guid.NewGuid():N}"` (`T/Services/Auth/AdminLoginLockoutTests.cs:41`). Günlüğe yalnız kimlik, sayı ve tutar yaz.

## İnceleme odağı

Aşağıdaki beş hata ve incelemede bulunan üç açık, tek uçlu birim testlerinden kaçabilir. Her satırın sınaması ilgili görevdedir.

| Gözden kaçabilecek hata | Kanıt |
|---|---|
| Gün dönümünde yazılan satış dünkü kapanmış oturuma gider. Yanıtı kaybolan isteğin gece yarısından sonraki tekrarı ikinci gün için ikinci satış açar. | D03 `GunDonumu_SunucuSaatiyleYeniGuneYazar`, D06 `Tekrar_GeceYarisindanSonra_IlkGunuDoner` |
| Çift dokunuş veya yanıt kaybı aynı ürünü iki kez yazar, stok iki düşer. | D06 `AyniIstekKimligi_EsZamanliIkiIstek_TekSatis`, P01 `IkinciDokunus_AyniIstekKimligiGider` |
| Yayın dışı oturum canlı yayın gibi görünür: bilgisayarlar arası devre, zorla bitirmeye veya masaüstünün "son yayın" seçimine girer. | D03 `GunlukOturum_CanliDegil_DevirYok`, W02 `SonYayin_YayinDisiGunuSecmez` |
| Panelden yazılan satış masaüstüne inmez ya da kargo dosyasına hiç bağlanamaz (`OriginReplicaId` boş, M22). | D06 `PanelSatisi_AkistaOturumuylaGelir`, D07 `PanelSatisi_AttachAdayi_HavuzaGirer`, W01 `AkisOturumu_GunuSaklar_GetActiveGormez` |
| Aynı anda iki eleman kesişen satırları iptal eder ya da iptal sırasında satırın dosyası kargoya çıkar. | D11 `IkiEleman_KesisenIptal_TekKazanan`, D11 `Iptal_KargoKarariArada_TumSecimReddedilir` |
| Acil kapatma (`sales-sync disable`) yayın dışı satışları masaüstlerinden sessizce siler. Panelde "Yayın dışı" gün Ana'daki son yayın kartına çıkar ya da başka bir oturumun seçimiyle fiyatı değişir. | D07 `Disable_YayinDisiSatirVarken_BayraksizUygulanmaz`, P04 `Ana_SonYayinKartiYayinDisiGunuGostermez`, D09 `KodFiyati_DigerSecimYayinDisi_Reddedilir` |

## Tasarım §6 kararları

| Konu | Karar ve gerekçe |
|---|---|
| Günlük oturumu kim açar, kim sahiplenir | Sunucu açar, ilk yayın dışı satış komutunun işleminde, gün kilidi (`SalesCommandLock.OffBroadcastResource`) altında. `OwnerReplicaId` ve `OwnerMachineName` boş, `ReleasedAt` açılış anı. Oturum hiçbir hâlde canlı veya devrediliyor değildir. Bu yüzden devir, `force-end` ve sahibin push kuralları ona hiç uygulanmaz: `sales/state` canlı listesi `ReleasedAt IS NULL` ister (`S/Controllers/Licenses/LicensesSalesController.cs:223`), `force-end` canlı oturum ister (`S/Services/Sync/Commands/SalesCommandScope.cs:209`), `sessions/sync` devredilmiş oturumun başlık alanlarını yok sayar. WPF kopyası olsaydı o bilgisayar kapalıyken panel yazamazdı ve devir zinciri gerekirdi. |
| `EndedAt` ve gün sınırı | `StartedAt` İstanbul gününün 00:00'ı, `EndedAt` ertesi 00:00'ı (UTC olarak). Kapanış zamana bağlıdır, iş gerekmez. `EndedAt` dolu olduğu için onarım işi (`S/Services/Sync/SalesReleaseRepairJob.cs:163–168`) ve aktif yayın sayacı (`S/Controllers/Panel/PanelStatsController.cs:93–97`) oturuma dokunmaz. Uzak oturum yerelde açık inmez (`C/Storage/Repositories/SalesFeedRepository.cs:24–27`). Saat dilimi `PanelStatsController.cs:21–22` kalıbıyla çözülür. |
| Kapanmış güne geç gelen satış | Kapanmış güne hiç yazılmaz. Sunucu her yeni komutta uygulama anının gününü seçer. 23:59'da gönderilip 00:00'dan sonra işlenen satış yeni günün oturumuna gider. Aynı istek kimliğinin tekrarı ise `SalesCommandLogs` kaydından ilk sonucu döner, ikinci satış açmaz. |
| Panel ucu ve tekrar güvencesi | Panel `POST /api/panel/customers/{customerId}/off-broadcast-sales` ve `…/order-cancellations` ile istemcide üretilmiş `requestId` gönderir. Sunucu bunu komut kimliği (`CommandId`) olarak kullanır. Kayıt, özet ve tekrar `SalesCommandService`'in mevcut yolundan geçer (`SalesCommandService.cs:140–142,341–371`). Aynı kimlik ve içerik aynı sonucu alır, farklı içerik 409 `content-conflict` alır. Panel kopyası `Guid.Empty`'dir (banka koşucusunun emsali, `S/Services/Bank/Shipping/ShippingOrderFilter.cs:54–58`). Panel `WpfReplicas` satırı açmaz ve masaüstü sürüm kapısına girmez. Yükün müşterisi istemcinin gönderdiği **ham** kimliktir, asıl kayıt komut uygulanırken çözülür (`add-backup` emsali). Böylece iki deneme arasında müşteri birleştirilse de tekrar aynı özeti üretir ve `content-conflict` almaz. |
| Panel satışının kargo bağı | Sunucuda doğan satırın kargo bağı sunucuda bilinir. `OriginReplicaId` panelde `Guid.Empty`, masaüstünde çağıran kopyadır (`add-backup` emsali, `AddBackupCommandHandler.cs:180`). Böylece `attach-shipment` adayı (`SalesCommandScope.cs:376–380`), kargo adımı ve stok sayımı (`UnshippedSalesQuery.cs:26`) onu görür. `disable` planı `Guid.Empty` payını gerçek bilgisayarın önüne koymaz. |
| Mod Off | Panelin iki yazma ucu 409 `mode-off` döner. `sales-actions` okuması `modeOn=false` ve boş liste verir. Masaüstünde "Ürün ekle" gizlenir. Masaüstü kartının toplu iptali bugünkü yerel yolla sürer (`A/ViewModels/CustomerDetailViewModel.cs:501–561`). Gerekçe: Mod Off'ta sunucu satırların yazıcısı değildir ve akış masaüstünde uygulanmaz (§2). On'dan Off'a dönüş yayın dışı satırları masaüstlerinden siler. `sales-sync disable` kuru koşuda iptal edilmemiş ve basılmamış yayın dışı satış sayısını basar, `--accept-off-broadcast-loss` verilmeden `--apply`'ı reddeder. Önerilen yol önce etiketleri basmak ve gerekiyorsa satırları panelden iptal etmektir. |
| Masaüstü ekranları | Müşteri kartında "Ürün ekle" çekmecesi yerel katalog kopyasında arar ve `add-sale` komutunu yönlendiriciden gönderir. Toplu iptal mevcut kart seçimiyle sürer. Sağ panelde "Yayın dışı (N)" düğmesi basılmamış listeyi açar. Seçilenler yazdırma kuyruğuna eklenir, basım mevcut `mark-printed` yolundan geçer. İki bilgisayar aynı satırı basarsa ikincisi bugünkü "kâğıdı imha et" uyarısını alır. Çevrimdışı satış kuyruğu yok: satış stok yazdığı için sonucu bilinmeden ikinci kez denenmemeli. Sonucu bilinmeyen niyet aynı kimlikle "Tekrar dene" ile gönderilir. |
| Toplu iptalin sunucu yolu ve WPF'e inişi | Yeni `cancel-unshipped` komutu. Kart açılırken ayrı okuma (`sales-actions`) müşterinin **bütün** uygun satırlarını verir, son 20 sipariş yetmez (`S/Controllers/Panel/PanelCustomersController.cs:496–510`). Kayıt müşterinin her asıl kaydı için `ship:` kilidini sıralı alır (`SalesCommandLock.cs:64`), `shipment-decision` ile aynı kilit (`ShipmentDecisionCommandHandler.cs:99`). Satırları ve dosyaları kilit altında yeniden okur. Biri uygun değilse 409 `selection-changed`, sıfır yazım. Birim değişikliği `cancel` ile aynı fonksiyondur. Sonuç akışla bütün masaüstlerine iner (sunucu otoriteli oturum). |
| Raporlar ve listeler | Panel `GET /api/panel/sessions` yeni `kind` sorgusunu alır. Varsayılan `broadcast` yalnız yayınları, `all` yayın dışı günleri de `offBroadcastDay` ile döner. Süzgeç `Take`'ten önce uygulanır, `StartedAt` sıralı pencere günlük oturumlarla dolmaz (`S/Controllers/Panel/PanelOrdersController.cs:54–57`). Varsayılan `broadcast` olduğu için Ana'daki "son yayın" kartı (`P/screens/AnaScreen.tsx:42–46,124–137`), Yayın raporu ve eski panel sürümleri yayın dışı günü hiç görmez. `view=reports` her zaman yalnız yayın verir. Siparişler ve sipariş ayrıntısı `kind=all` ister. Yayın dışı günün kartında göreli bitiş yerine gün ve "Yayın dışı" rozeti gösterilir, çünkü `EndedAt` gelecektedir ve `formatRelative` onu "az önce" yazar (`P/screens/SiparislerScreen.tsx:56–58`). Hızlı istatistiğin cirosu tarih aralığıdır, basılmış yayın dışı satışı sayar. Masaüstünde "Yayın geçmişi" yalnız yayınları listeler, dönem raporu yayın dışı satışı sayar. |
| Eski masaüstü uyumu | Sunucu ve panel önce çıkar. Toplu iptal eski masaüstüyle uyumludur: iptal birimi bugünkü akış alanlarıyla iner. Ürün ekleme açılış damgası dolana dek kapalıdır, böylece eski masaüstü yayın dışı oturumu hiç görmez. Tek masaüstü sürümü çıkıp bütün bilgisayarlar güncellenince `sales-sync off-broadcast enable` son 14 günde görülmüş her kopyanın `ClientVersion` değerini `OffBroadcast:MinClientVersion` ile karşılaştırır, uygunsa damgayı yazar. Geç uyanan eski bilgisayar oturumu sıradan bir uzak yayın gibi görür ve "son yayın" seçiminde onu seçebilir. Bu kalan risk `sales-sync status` çıktısındaki eski sürümlü kopya sayısıyla izlenir. |

## Dosya yapısı

`+` yeni dosya, `:satır` okunan dayanak. Yeni dosyalara satır numarası verilmedi.

| Önek | Kök |
|---|---|
| S, T | `OrderDeck.LicenseServer/`, `OrderDeck.LicenseServer.Tests/` |
| C, A, U | `OrderDeck.Core/`, `OrderDeck.App/`, `OrderDeck.Tests/` |
| H, L | `OrderDeck.Shared/`, `OrderDeck.Licensing/` |
| P | OrderDeck-Mobile içindeki `apps/panel/src/` |

| Alan | Dosyalar |
|---|---|
| Gün ve oturum | `+S/Services/Sales/OffBroadcastCalendar.cs`, `+S/Services/Sync/Commands/OffBroadcastSessions.cs`, `S/Domain/StreamSession.cs:10–55`, `S/Domain/License.cs:46–47,67`, `S/Data/LicenseDbContext.cs:307,529–544`, `+S/Data/Migrations/*_OffBroadcastSessions.cs` |
| Komutlar | `+S/Services/Sync/Commands/AddSaleCommandHandler.cs`, `+CancelUnshippedCommandHandler.cs`, `+UnshippedCancellation.cs`, `S/Services/Sync/Commands/SalesCommandService.cs:56–150,188–330`, `SalesCommandScope.cs:31–58,563–586`, `SalesCommandLock.cs:51–64`, `CancelCommandHandler.cs:61–86`, `SetCodePriceCommandHandler.cs:125–135`, `SalesCommandRejection.cs` |
| Açılış ve kapı | `+S/Services/Sync/OffBroadcastOptions.cs`, `+S/Services/Sync/OffBroadcastGate.cs`, `+S/Tools/SalesSync.OffBroadcast.cs`, `S/Tools/SalesSync.cs:187–200`, `S/Tools/SalesSync.Disable.cs:8–90,169–177`, `S/Program.cs:201–236`, `deploy/docker-compose.yml:239` |
| Akış ve kargo | `S/Services/Sync/SalesFeedItems.cs:14–32`, `C/Storage/Repositories/SalesFeedRepository.cs:527–564` (dayanak), `S/Services/Sync/SalesModeDisable.cs:47–58,141–175`, `S/Services/Bank/Shipping/ShippingStepBinding.cs:189–204`, `S/Services/Sync/SalesAuditReport.cs:224–240` |
| Panel API | `+S/Controllers/Panel/PanelOffBroadcastSalesController.cs`, `+S/Services/Catalog/ProductSearch.cs`, `S/Controllers/Panel/PanelProductsController.cs:106–167`, `S/Controllers/Panel/PanelOrdersController.cs:35–74`, `S/Controllers/Licenses/LicensesSalesController.cs:178–199` |
| Masaüstü | `+C/Storage/Migrations/052_off_broadcast_session.sql` (sıradaki boş numara), `C/Sessions/StreamSession.cs:26–42`, `C/Storage/Repositories/SessionRepository.cs:236–282`, `C/Storage/Repositories/LabelRepository.cs:81–101`, `C/Storage/Repositories/SalesFeedRepository.cs:133–206`, `C/Storage/Repositories/CatalogReplicaRepository.cs:182–278`, `L/Api/Models/SalesSyncDtos.cs:57,166–179`, `L/Api/Models/SalesCommandDtos.cs:12,96–111`, `A/Services/Sales/ILabelEditor.cs`, `A/Services/Sales/SalesEditRouter.cs:1040–1131`, `A/Services/Sync/SalesSyncStateService.cs:30–43`, `+A/ViewModels/OffBroadcastSaleViewModel.cs`, `+A/ViewModels/OffBroadcastLabelsViewModel.cs`, `+A/ViewModels/MainShellViewModel.OffBroadcast.cs`, `+A/Views/Drawers/OffBroadcastSaleDrawer.xaml`, `+A/Views/Drawers/OffBroadcastLabelsDrawer.xaml`, `A/Views/Drawers/CustomerDetailDrawer.xaml:327`, `A/Views/Shell/PrintQueuePanel.xaml` |
| Panel | `+P/api/offBroadcastSales.ts`, `+P/api/saleIntent.ts`, `+P/components/customer/CustomerActions.tsx`, `+P/components/customer/AddSaleSheet.tsx`, `+P/components/customer/CancelOrdersSheet.tsx`, `P/screens/CustomerDetailScreen.tsx:16–94`, `P/screens/SiparislerScreen.tsx:52–105`, `P/screens/AnaScreen.tsx:42–46,124–137`, `P/screens/SessionDetailScreen.tsx:15`, `P/screens/YayinRaporuScreen.tsx:19`, `P/api/queries.ts:218–257` |

## Görevler

D01–D15 sunucu, W01–W07 masaüstü (LiveDeck), P01–P04 panel (OrderDeck-Mobile), R01 uçtan uca prova (LiveDeck). Her görev kendi deposunda ayrı commit ile biter. Panel commit'leri yalnız OrderDeck-Mobile deposunda yapılır. Commit mesajının sonuna depo kuralındaki ortak yazar satırını ekle.

| Gösterim | Komut |
|---|---|
| `S(Sınıf)` | LiveDeck kökünde `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~Sınıf"` |
| `W(Sınıf)` | Windows'ta LiveDeck kökünde `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~Sınıf"` |
| `P(dosya)` | OrderDeck-Mobile `apps/panel` içinde `npx --no-install vitest run src/dosya`, her yeşilde ayrıca `npm run typecheck` |

Virgülle ayrılan her sınıf için komutu ayrı çalıştır. **SQL** işaretli testlerde Docker açık olmalı; `[Collection(SqlServerCollection.Name)]`, `[Trait("Category", "Testcontainers")]`, `SqlServerContainerFixture.CreateDatabaseAsync()` ve `RelationalApiFactory(string connectionString)` kullan (`T/TestHelpers/SqlServerContainerFixture.cs:178,373–375`, `T/TestHelpers/RelationalApiFactory.cs:14–22`). Her senaryoda ayrı veritabanı ve `Database.IsSqlServer()` iddiası olsun. Kilit, tekil indeks, eşzamanlı yazma ve göç InMemory'de kanıtlanamaz. Sunucu komut testleri `T/Controllers/Licenses/SalesCommandTestKit.cs:45,84,111,150,176,194,215` yardımcılarını kullanır. Y03 sonrası panel testlerinde güncel `X-OrderDeck-Panel-Version` başlığını açıkça gönder. Yeni imza derlemeyi engelliyorsa önce yalnız bildirimi ekleyip testi kırmızı çalıştır.

### D01 · İstanbul gününü ve oturum penceresini hesapla — 1 saat

**Dosyalar** — `+S/Services/Sales/OffBroadcastCalendar.cs`, `+T/Services/Sales/OffBroadcastCalendarTests.cs`. Saat dilimi kalıbı `S/Controllers/Panel/PanelStatsController.cs:21–22`.

**Arayüzler** — **Üretir** `static DateOnly OffBroadcastCalendar.DayOf(DateTimeOffset now)`, `static (DateTimeOffset Start, DateTimeOffset End) OffBroadcastCalendar.Window(DateOnly day)`, `static string OffBroadcastCalendar.Title(DateOnly day)`.

- [ ] **Test** · `GunSiniri_IstanbulGeceYarisi` yaz. `2026-12-18T20:59:59.999Z` → 18.12, `2026-12-18T21:00:00Z` → 19.12. `Window(18.12)` = [`2026-12-17T21:00Z`, `2026-12-18T21:00Z`). `Title(18.12)` = `Yayın dışı satışlar — 18.12`. 31.12 → 01.01 geçişini ve yerel saat diliminden bağımsızlığı da sına.
- [ ] **Kırmızı** · `S(OffBroadcastCalendarTests)` çalıştır, eksik sınıfla kırmızıyı gör.
- [ ] **Uygulama** · Windows'ta `Turkey Standard Time`, diğerlerinde `Europe/Istanbul` çöz. Pencereyi yerel 00:00'lardan UTC'ye çevir. Başlıkta tire uzun tire, tarih `dd.MM` ve kültürden bağımsız olsun.
- [ ] **Yeşil** · `S(OffBroadcastCalendarTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(sales): yayın dışı gününü İstanbul saatiyle hesapla`.

### D02 · Günlük oturum ve açılış damgası için eklemeli göç — 2,5 saat

**Dosyalar** — `S/Domain/StreamSession.cs:10–55`, `S/Domain/License.cs:46–47,67`, `S/Data/LicenseDbContext.cs:307,529–544`, `+S/Data/Migrations/*_OffBroadcastSessions.cs` ve `.Designer.cs`, `S/Data/Migrations/LicenseDbContextModelSnapshot.cs`, `+T/Data/OffBroadcastMigrationTests.cs`. Göç öncesi hazırlık örneği `T/Data/SalesSyncS1MigrationTests.cs:130–132`.

**Arayüzler** — **Üretir** `DateOnly? StreamSession.OffBroadcastDay`, `DateTimeOffset? License.OffBroadcastSalesEnabledAt`, süzgeçli tekil indeks `(LicenseId, OffBroadcastDay) WHERE OffBroadcastDay IS NOT NULL`.

- [ ] **Test** · **SQL** `GunlukOturum_AyniGunIkinciSatirReddedilir` yaz. Göçten önceki şemaya iki lisans, yayın oturumu ve sipariş ekle, göçü uygula. Eski satırlarda iki yeni sütun boş, satır sayıları aynı olsun. Aynı lisans ve günde ikinci yayın dışı oturum `DbUpdateException` alsın. Başka lisansın aynı günü ve boş günlü birden çok yayın oturumu geçsin.
- [ ] **Kırmızı** · `S(OffBroadcastMigrationTests)` çalıştır, eksik göçle kırmızıyı gör.
- [ ] **Uygulama** · İki sütunu boş bırakılabilir ekle, `date` ve `datetimeoffset`. `dotnet ef migrations add OffBroadcastSessions --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations` ile üret. Veri doldurma yok. Mevcut indeksleri (`LicenseDbContext.cs:538–544`) değiştirme.
- [ ] **Yeşil** · `S(OffBroadcastMigrationTests,SalesSyncS1MigrationTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(db): yayın dışı günü ve açılış damgası sütunlarını ekle`.

### D03 · Günün oturumunu kilit altında bul ya da aç — 3,5 saat

**Dosyalar** — `+S/Services/Sync/Commands/OffBroadcastSessions.cs`, `S/Services/Sync/Commands/SalesCommandLock.cs:51–64`, `S/Services/Sync/Commands/SalesCommandScope.cs:31–58,563–586`, `S/Services/Sync/Commands/SalesCommandService.cs:92–114,198`, `+T/Services/Sync/OffBroadcastSessionsRelationalTests.cs`. Sabit saat örneği `T/Services/Bank/BankFeedWatchdogJobTests.cs:38`.

**Arayüzler** — **Tüketir** D01, D02, `Task SalesCommandScope.AcquireLockAsync(string resource, CancellationToken ct)`. **Üretir** `static string SalesCommandLock.OffBroadcastResource(Guid licenseId, DateOnly day)`, `Task<StreamSession> OffBroadcastSessions.GetOrCreateAsync(SalesCommandScope scope, CancellationToken ct)`, `internal void SalesCommandScope.AddSession(StreamSession session)`, isteğe bağlı `TimeProvider? clock` alan `SalesCommandService` kurucusu.

- [ ] **Test** · **SQL** `IkiIstek_AyniGun_TekOturum` yaz. İki ayrı bağlam ve işlemde aynı anda `GetOrCreateAsync` çağır. Tek satır oluşsun, iki çağrı aynı kimliği dönsün.
- [ ] **SQL** `GunDonumu_SunucuSaatiyleYeniGuneYazar` yaz. Sabit saatle `20:59:59Z` ve `21:00:00Z` çağrıları iki ayrı oturum versin. İlkinin `EndedAt` değeri ikincinin `StartedAt` değerine eşit olsun. Ertesi gün dünkü oturum hiç seçilmesin.
- [ ] `GunlukOturum_CanliDegil_DevirYok` yaz. Açılan satırda `OwnerReplicaId` ve `OwnerMachineName` boş, `ReleasedAt` = komut anı, `StartedAt`/`EndedAt` = D01 penceresi, `Platforms` boş, `Title` D01 başlığı olsun. `GET sales/state` canlı listesinde bulunmasın. Aynı oturuma `force-end` komutu yazmadan `alreadyReleased` alsın. `SalesReleaseRepairJob` turu satırı değiştirmesin. Aynı kimlikle gelen v2 `sessions/sync` başlığı ve bitişi değiştirmesin.
- [ ] **Kırmızı** · `S(OffBroadcastSessionsRelationalTests)` çalıştır, eksik açıcıyla kırmızıyı gör.
- [ ] **Uygulama** · Kapsamın anından günü bul, gün kilidini al, aynı işlemde `(LicenseId, OffBroadcastDay)` ile oku. Yoksa yukarıdaki alanlarla ekle ve `UpdatedAt` = an yaz. `AddSession` yalnız kendi lisansının satırını izlesin. Servis `now` değerini `TimeProvider.GetUtcNow()` ile alsın, varsayılan `TimeProvider.System`. Gün istemciden hiç gelmesin.
- [ ] **Yeşil** · `S(OffBroadcastSessionsRelationalTests,SalesCommandsRelationalTests)` yeşil olsun. Mevcut `force-end` testleri değişmesin.
- [ ] **Commit** · LiveDeck · `feat(sales): günün yayın dışı oturumunu sunucuda aç`.

### D04 · `add-sale` yükünü doğrula — 2 saat

**Dosyalar** — `+S/Services/Sync/Commands/AddSaleCommandHandler.cs` (yalnız ayrıştırma), `S/Services/Sync/Commands/SalesCommandPayload.cs` (`TryRead`, `TryReadPrice`), `+T/Services/Sync/AddSaleCommandParseTests.cs`. Örnek `AddBackupCommandHandler.cs:78–141`.

**Arayüzler** — **Üretir** `AddSaleCommandHandler.KindName = "add-sale"`, `const int MaxItems = 50`, `sealed record Payload(string CustomerId, IReadOnlyList<Item> Items)`, `sealed record Item(Guid NewOrderId, Guid ProductId, Guid? ProductVariantId, decimal Price, bool ZeroPriceConfirmed)`, `bool TryParse(JsonElement payload, IReadOnlyList<SalesCommandExpected> expected, out ISalesCommand? command, out string? error)`.

- [ ] **Test** · `Yuk_FiyatSifirOnaysizReddedilir` yaz. 0 TL onaysız, fiyat yok, negatif, üç ondalık, boş liste, 51 satır, tekrarlı veya boş `newOrderId`, boş ürün, 64 karakteri aşan müşteri ve dolu `expected` hata versin. 0 TL onaylı ve iki ondalıklı fiyat geçsin. Kanonik yük satırları verildiği sırada taşısın.
- [ ] **Kırmızı** · `S(AddSaleCommandParseTests)` çalıştır.
- [ ] **Uygulama** · Ayrıştırmayı yaz. `Command.ExecuteAsync` bu görevde `NotSupportedException` atsın, işleyiciyi DI'ya kaydetme (D05).
- [ ] **Yeşil** · `S(AddSaleCommandParseTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(sales): yayın dışı satış yükünü doğrula`.

### D05 · Komut hattına panel girişi ve açılış kapısı — 3,5 saat

**Dosyalar** — `S/Services/Sync/Commands/SalesCommandService.cs:56–150,188–257,340–371`, `+S/Services/Sync/OffBroadcastOptions.cs`, `+S/Services/Sync/OffBroadcastGate.cs`, `S/Program.cs:201–236`, `deploy/docker-compose.yml:239`, `+T/Services/Sync/SalesCommandPanelEntryTests.cs`. Ayar örneği `S/Services/Sync/SalesSyncOptions.cs:9–17,42`.

**Arayüzler** — **Üretir** `Task<SalesCommandReply> SalesCommandService.ExecutePanelAsync(Guid licenseId, Guid commandId, string kind, JsonElement payload, IReadOnlyList<SalesCommandExpectedDto>? expected, CancellationToken ct)`, `static readonly Guid SalesCommandService.PanelReplicaId` (= `Guid.Empty`), `const string SalesCommandService.CodeOffBroadcastNotReady = "off-broadcast-not-ready"`, `sealed class OffBroadcastOptions { const string Section = "OffBroadcast"; string? MinClientVersion; ClientVersion? ParseMinClientVersion(); }`, `static Task<bool> OffBroadcastGate.IsReadyAsync(LicenseDbContext db, Guid licenseId, OffBroadcastOptions options, CancellationToken ct)`.

- [ ] **Test** · `PanelGirisi_YalnizIkiTur` yaz. Panel girişinde `cancel`, `mark-printed` ve bilinmeyen tür 400 `unknown-kind` alsın. `add-sale` ve `cancel-unshipped` (D11 kaydedilene dek yalnız ad listesi) kabul edilsin. `WpfReplicas` satırı oluşmasın.
- [ ] `ModOff_HicbirSeyYazmaz` yaz. Mod Off lisansta panel girişindeki iki tür 409 `mode-off`, sıfır sipariş, sıfır günlük satırı versin.
- [ ] `AcilisDamgasiYok_UrunEklenemez` yaz. Damga boşken, alt sürüm ayarı boş veya bozukken `add-sale` 409 `off-broadcast-not-ready` alsın. Aynı durumda `cancel-unshipped` bu kapıya takılmasın.
- [ ] `WpfSurumu_AltSinirAltinda_UrunEklemez` yaz. `sales/commands` üzerinden `add-sale`, `User-Agent` sürümü `OffBroadcast:MinClientVersion` altındaysa 409 `client-update-required` alsın. `SalesSync:MinClientVersion` kapısı ve öbür türler değişmesin.
- [ ] **Kırmızı** · `S(SalesCommandPanelEntryTests,SalesCommandsTests)` çalıştır.
- [ ] **Uygulama** · `ExecuteAsync` içinde zarf ve kalp atışından sonraki adımları (beklenen sürümler, yük, kip, tekrar, uygulama) ortak özel yönteme al. Panel girişi zarf, `AcceptAsync` ve masaüstü sürüm kapısını atlar, kopya olarak `PanelReplicaId` kullanır. Kip On değilse `mode-off`. `add-sale` için iki girişte de tekrar denetiminden **önce** değil **sonra** `OffBroadcastGate.IsReadyAsync` çağır: uygulanmış isteğin tekrarı kapıya takılmasın (banka kapısı emsali, `SalesCommandService.cs:144–147`). Kapı: lisans On, damga dolu, alt sürüm ayrıştırılabilir. `OffBroadcast__MinClientVersion` Compose ortamına eklensin. `AddSaleCommandHandler` DI'ya kaydedilsin.
- [ ] **Yeşil** · `S(SalesCommandPanelEntryTests,SalesCommandsTests,SalesBackupCommandsTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(sales): panel için kopyasız komut girişi ve açılış kapısı`.

### D06 · Satışı günün oturumuna yaz ve stoktan düş — 6,5 saat

**Dosyalar** — `S/Services/Sync/Commands/AddSaleCommandHandler.cs`, `S/Services/Sync/Commands/OffBroadcastSessions.cs`, `S/Services/Sync/Commands/SalesCommandRejection.cs`, `S/Services/Stock/ProductStructureLock.cs:46–51`, `S/Services/Stock/StockKeyPolicy.cs`, `S/Services/CustomerSync/CustomerIdResolver.cs`, `+T/Services/Sync/AddSaleRelationalTests.cs`. Ekleme örneği `AddBackupCommandHandler.cs:153–196`, akış `S/Services/Sync/SalesChangesFeed.cs:56–70`.

**Arayüzler** — **Tüketir** D03–D05, `Task ProductStructureLock.AcquireForSalesAsync(Guid licenseId, IEnumerable<Guid> productIds, CancellationToken ct)`, `void SalesCommandScope.AddOrder(Order order, params OrderUnit[] units)`, `Task<bool> SalesCommandScope.OrderIdTakenAsync(Guid orderId, CancellationToken ct)`. **Üretir** `SalesCommandRejection.ProductUnavailable(IReadOnlyList<Guid> productIds)` → 409 `product-unavailable`, `SalesCommandRejection.CustomerUnavailable()` → 409 `customer-unavailable`.

- [ ] **Test** · **SQL** `IkiUrun_GununOturumunaYazilir_StokIkiDuser` yaz. Panel girişiyle eksenli üründen bir varyant ve eksensiz bir ürün sat. İki sipariş günün oturumunda olsun: `Code` = ürünün SK kodu, `MessageText` = ürün adı ve varsa eksen değerleri, fiyat istenen, `AddedAt` = komut anı, `SessionReleasedAt` = oturumun `ReleasedAt`'i, `OriginReplicaId` = `Guid.Empty`, eksenlide varyant dolu, eksensizde boş, müşteri asıl kayıt ve ad alanları projeksiyondan. Her ürün için tek −1 hareket, `OccurredAt` = `AddedAt` olsun.
- [ ] **SQL** `PanelSatisi_AkistaOturumuylaGelir` yaz. Satıştan sonra `GET sales/changes` oturumu (`ReleasedAt` dolu) ve iki siparişi, yan listede müşteri taslağını versin.
- [ ] **SQL** `AyniIstekKimligi_EsZamanliIkiIstek_TekSatis` yaz. Aynı kimlik ve içerikle iki eşzamanlı istek iki 200 ve aynı sonucu alsın, sipariş ve hareket sayısı tek satışınki kadar olsun. Aynı kimlik farklı fiyatla 409 `content-conflict` alsın. `Tekrar_GeceYarisindanSonra_IlkGunuDoner` ile saat ertesi güne geçtikten sonra aynı istek ilk oturumu döndürsün, yeni oturum açılmasın.
- [ ] **SQL** `Katalog_KilitAltindaDogrulanir` yaz. Arşivli ürün, pasif varyant, başka ürünün varyantı, eksenli üründe eksik varyant ve ikinci lisansın ürünü 409 `product-unavailable` ile sıfır yazım versin. Ürünün yapı kilidini başka işlem `Exclusive` tutarken istek 409 `stale` alsın, oturum dahil hiçbir satır kalmasın.
- [ ] `Musteri_SilinmisVeyaEslesmemis` yaz. Projeksiyonu silinmiş (`PurgedAt` dolu), projeksiyonu olmayan veya lisansta bulunmayan müşteri 409 `customer-unavailable` alsın.
- [ ] **Kırmızı** · `S(AddSaleRelationalTests)` çalıştır.
- [ ] **Uygulama** · Sıra: müşteriyi asıl kayda çöz ve projeksiyonu oku → gün oturumunu D03 ile bul ya da aç → ürünleri `Distinct().Order()` ile `Shared` kilitle → kilit altında ürün ve varyantı oku (aynı lisans, arşivsiz, etkin varyant, varyant ürüne ait). Eksensiz kararı `StockKeyPolicy.ForProducts` ile ver, eksensizde varyantı boş yaz (S09). Her satır için kimlik boşluğunu denetle ve `AddOrder` ile ekle. Defteri servis yazar. Bildirim çağırma. **Panel incelemesinden (18.12):** panel, tekrar denemesinde `product-unavailable` ve `customer-unavailable` alırsa niyeti bırakır, çünkü bunların tekrar aramasından sonra geldiğini varsayar. İlk istek hâlâ işlenirken gelen tekrar günlüğü boş bulup katalog retti alabilir. Bu yüzden `add-sale` için `SalesCommandRejection` yakalamasında geri almadan sonra günlüğü yeniden oku ve kayıt varsa ilk sonucu döndür (`DbUpdateException` yolunun yaptığı gibi, `SalesCommandService.cs:266–282`). Ayrıca `OrderIdTakenAsync` denetimini katalog denetiminden önce yap. **SQL** `Tekrar_IlkIstekSurerken_KatalogRettiIlkSonucuDoner` ile ilk istek işlenirken ürün arşivlensin, tekrar ilk sonucu alsın, ikinci satış yazılmasın.
- [ ] **Yeşil** · `S(AddSaleRelationalTests,SalesChangesFeedRelationalTests,SalesCommandsRelationalTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(sales): yayın dışı satışı günün oturumuna yaz`.

### D07 · Sunucuda doğan satışı kargoya bağlanabilir tut, acil kapatmada koru — 4 saat

**Dosyalar** — `S/Services/Sync/SalesModeDisable.cs:47–58,141–175`, `S/Services/Bank/Shipping/ShippingStepBinding.cs:189–204`, `S/Services/Sync/Commands/SalesCommandScope.cs:376–386`, `S/Services/Stock/UnshippedSalesQuery.cs:12–36`, `S/Services/Bank/Shipping/ShippingOrderFilter.cs:90–104`, `S/Tools/SalesSync.Disable.cs:8–90,169–177`, `+T/Services/Sync/OffBroadcastShipmentRelationalTests.cs`, `T/Tools/SalesSyncTests.cs`. Masaüstündeki silme dayanağı `C/Storage/Repositories/SalesFeedRepository.cs:527–564`.

**Arayüzler** — **Tüketir** `SalesModeDisable.Plan SalesModeDisable.Build(IEnumerable<Shipment> shipments, IReadOnlyCollection<LinkedOrder> linked, IReadOnlyCollection<ReplicaLink> replicas)`. **Üretir** `Build` içinde `PanelReplicaId` payını en sona sıralayan kural, `NewOriginReplicaId == Guid.Empty` için `ShipmentOutcome.NoKnownOwner`, genişletilmiş `DisableArgs(Guid License, bool Apply, bool AcceptOffBroadcastLoss)` ve `--accept-off-broadcast-loss` bayrağı.

- [ ] **Test** · **SQL** `PanelSatisi_AttachAdayi_HavuzaGirer` yaz. D06 satışından sonra masaüstü kopyasının `attach-shipment` komutu satırı bağlasın, tutar satış fiyatını içersin. Bağdan önce `UnshippedSalesQuery` satırı bekleyen saysın, `ShippingOrderFilter.Classify` `Bindable` versin.
- [ ] `Disable_SunucuKaynakliPayPcyiEzmez` yaz. 100 TL bilgisayar satışı ve 500 TL panel satışı aynı dosyadaysa yeni kaynak bilgisayar olsun. Yalnız panel satışı olan dosya `NoKnownOwner` kalsın, yeniden yazılmasın.
- [ ] `BankaKosucusu_YalnizPanelSatisi_DosyaAcar` yaz. Kargo adımı yalnız panel satışını bağlarken dosya `OriginReplicaId = Guid.Empty` ile açılsın, `InvalidOperationException` olmasın.
- [ ] **SQL** `Disable_YayinDisiSatirVarken_BayraksizUygulanmaz` yaz. İptal edilmemiş iki yayın dışı satış (biri basılmamış) varken kuru koşu iki sayıyı ve "masaüstlerinden silinecek" uyarısını bassın, hiçbir şey yazmasın. Bayraksız `--apply` 1 dönsün; mod On, dosyalar ve siparişler değişmesin. Bayraklı `--apply` bugünkü gibi uygulasın. Yayın dışı satış yoksa ya da hepsi iptal edilmişse bayrak gerekmesin. Çıktıda müşteri, ad ve metin olmasın.
- [ ] **Kırmızı** · `S(OffBroadcastShipmentRelationalTests,SalesSyncTests)` çalıştır.
- [ ] **Uygulama** · Aday ve sayım süzgeçleri dolu `OriginReplicaId` ile zaten geçer, değiştirme. `Build` paylarında `Guid.Empty`'yi tutardan bağımsız en sona al, tek sahip `Guid.Empty` ise sonucu `NoKnownOwner` yap. Koşucunun kaynağı `NewOriginReplicaId` boş değilse onu kullansın. `disable` lisansın `OffBroadcastDay` dolu oturumlarındaki iptal edilmemiş sipariş sayısını ve bunların basılmamış olanlarını kuru koşuda ve `--apply`'da okusun. Sayı sıfırdan büyükse ve bayrak yoksa mod yazımından **önce** 1 dönsün. Çıktı, önce etiketlerin basılmasını ve gerekirse panelden iptali önersin. Argüman ayrıştırması katı kurala uysun (bayrak iki kez verilemez, `--apply`'sız bayrak kullanım hatasıdır).
- [ ] **Yeşil** · `S(OffBroadcastShipmentRelationalTests,SalesModeDisableTests,SalesCommandsRelationalTests,SalesSyncTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `fix(shipping): sunucu kaynaklı satışı kargoda tanı, kapatmada koru`.

### D08 · Akışta yayın dışı gününü taşı — 1 saat

**Dosyalar** — `S/Services/Sync/SalesFeedItems.cs:14–32`, `T/Controllers/Licenses/SalesChangesFeedRelationalTests.cs`.

**Arayüzler** — **Üretir** `SalesSessionItem(…, long ChangeSeq, DateOnly? OffBroadcastDay = null)` ve `From` eşlemesi.

- [ ] **Test** · `Akis_YayinDisiGunuTasir_YayinOturumundaNull` yaz. Akış ve komut yanıtındaki yayın dışı oturum `offBroadcastDay` = `yyyy-MM-dd`, yayın oturumu `null` taşısın. Eski alan sırası değişmesin.
- [ ] **Kırmızı** · `S(SalesChangesFeedRelationalTests)` çalıştır.
- [ ] **Uygulama** · Alanı kaydın sonuna ekle. Masaüstünün eski sürümü bilinmeyen alanı yok sayar.
- [ ] **Yeşil** · Aynı sınıf ve `S(SalesCommandsTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(sync): akışta yayın dışı gününü bildir`.

### D09 · Yayın dışı satışta kod fiyatı birliğini uygulama — 2 saat

**Dosyalar** — `S/Services/Sync/Commands/SetCodePriceCommandHandler.cs:121–168`, `S/Services/Sync/Commands/SalesCommandRejection.cs`, `S/Services/Sync/SalesAuditReport.cs:224–240`, `T/Controllers/Licenses/SalesCommandsTests.cs`, `T/Controllers/Licenses/SalesCommandsRelationalTests.cs`, `T/Tools/SalesAuditRelationalTests.cs`.

**Arayüzler** — **Üretir** `SalesCommandRejection.OffBroadcastPrice(IReadOnlyList<Guid> orderIds)` → 409 `off-broadcast-price`.

- [ ] **Test** · `KodFiyati_YayinDisiOturumdaReddedilir` yaz. Aynı SK kodu iki müşteriye 500 ve 450 TL satılmışken yayın dışı oturuma `set-code-price` 409 alsın, iki fiyat ve sürüm değişmesin.
- [ ] **SQL** `KodFiyati_DigerSecimYayinDisi_Reddedilir` yaz. Komutun `sessionId` değeri bir yayın oturumu, `alsoSelectedIds` içinde yayın dışı bir sipariş olsun. Komut 409 `off-broadcast-price` alsın. Yayın oturumundaki satırlar dahil hiçbir fiyat, `PaidPrice`, sürüm ve dosya tutarı değişmesin.
- [ ] **SQL** `Denetim_YayinDisiFarkliFiyatIhlalDegil` ile `SalesAuditReport` yayın dışı oturumu DM5 ihlali saymasın, yayın oturumundaki ihlali saymaya devam etsin.
- [ ] **Kırmızı** · `S(SalesCommandsTests,SalesCommandsRelationalTests,SalesAuditRelationalTests)` çalıştır.
- [ ] **Uygulama** · Oturum kilitleri alındıktan ve adaylar (`codeOrders` ile `AlsoSelectedIds`) yüklendikten sonra, plan kurulmadan önce adayların bütün oturumlarını tek sorguda oku. Komutun oturumu veya adaylardan birinin oturumu `OffBroadcastDay` doluysa yayın dışı sipariş kimlikleriyle reddet. Denetim sorgusunda `OffBroadcastDay` dolu oturumları dışla.
- [ ] **Yeşil** · Aynı sınıflar yeşil olsun.
- [ ] **Commit** · LiveDeck · `fix(sales): yayın dışı satışta kod fiyatını satır başına bırak`.

### D10 · İptal edilebilir satırların tek kuralı ve okuması — 2,5 saat

**Dosyalar** — `+S/Services/Sync/Commands/UnshippedCancellation.cs`, `+S/Controllers/Panel/PanelOffBroadcastSalesController.cs` (yalnız `SalesActions`), `S/Services/CustomerSync/CustomerIdResolver.cs` (`LocateForTenantAsync`, `CopiesOfAsync`), `T/Auth/PanelEndpointInventoryTests.cs` (Y08), `+T/Controllers/Panel/PanelSalesActionsTests.cs`. Mevcut kart okuması `S/Controllers/Panel/PanelCustomersController.cs:408–445,496–510`.

**Arayüzler** — **Tüketir** `PanelAccessAttribute(PanelSection anyOf)` (Y05), `Task<(Guid LicenseId, Guid CanonicalId)?> CustomerIdResolver.LocateForTenantAsync(Guid tenantCustomerId, Guid id, CancellationToken ct)`. **Üretir** `static bool UnshippedCancellation.IsEligible(Order order, StreamSession? session, Shipment? shipment)`, `static IQueryable<Order> UnshippedCancellation.Candidates(LicenseDbContext db, Guid licenseId, IReadOnlyCollection<string> customerIds)`, `GET /api/panel/customers/{customerId}/sales-actions` → `Task<IActionResult> PanelOffBroadcastSalesController.SalesActions(string customerId, CancellationToken ct)`, `SalesActionsDto(bool ModeOn, bool OffBroadcastReady, IReadOnlyList<CancellableOrderDto> Orders, int LiveOrderCount, bool Truncated)`, `CancellableOrderDto(Guid Id, int Version, string? Code, string MessageText, decimal Price, DateTimeOffset AddedAt, bool Printed, string? SessionTitle, bool OffBroadcast, string? ShipmentStatus)`.

- [ ] **Test** · `Liste_SonYirmiyleSinirliDegil` yaz. Üç oturumda 45 uygun satır 45 olarak gelsin. Shipped dosyadaki, iptal edilmiş, kargo ücreti ve geçici yedek satırlar gelmesin. Pending, Held ve RecipientPays dosyadakiler ile bağsızlar gelsin. Canlı ve devrediliyor yayındaki satırlar listede değil `LiveOrderCount` içinde olsun. Birleşmiş kopya kaydın satırları gelsin, başka müşterininki gelmesin. 500'ü aşarsa en yeni 500 ve `Truncated=true`.
- [ ] `SatisIslemleri_YalnizSiparisIzni` yaz. Sahip ve yalnız `orders` 200, yalnız `customers`, yalnız `returns` ve boş seçim 403 `section-forbidden`, anonim 401, başka hesabın müşterisi 404 alsın. Mod Off'ta `modeOn=false` ve boş liste dönsün. `Cache-Control: no-store` olsun. Y08 beklenen envanterine satırı ekle.
- [ ] **Kırmızı** · `S(PanelSalesActionsTests,PanelEndpointInventoryTests)` çalıştır.
- [ ] **Uygulama** · Kural: aynı lisans, kişinin asıl ve kopya kayıtları, `CancelledAt` boş, `!IsShippingFee`, `!IsTentativeBackup`, oturum devredilmiş, dosya yok veya `Status != Shipped`. Liste ve D11 aynı `IsEligible` kuralını kullansın. Müşteri kimliği GUID değilse 409 `customer-not-synced`.
- [ ] **Yeşil** · `S(PanelSalesActionsTests,PanelEndpointInventoryTests,PanelCustomerAccessTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(panel-api): müşterinin iptal edilebilir satırlarını getir`.

### D11 · `cancel-unshipped` kilit altında hepsini ya da hiçbirini iptal etsin — 6 saat

**Dosyalar** — `+S/Services/Sync/Commands/CancelUnshippedCommandHandler.cs`, `S/Services/Sync/Commands/CancelCommandHandler.cs:61–86`, `S/Services/Sync/Commands/SalesCommandRejection.cs`, `S/Program.cs:222–236`, `+T/Services/Sync/CancelUnshippedRelationalTests.cs`. Kilit dayanağı `SalesCommandLock.cs:64`, `ShipmentDecisionCommandHandler.cs:99`.

**Arayüzler** — **Tüketir** D10, `Task<IReadOnlyDictionary<Guid, Order>> SalesCommandScope.LoadOrdersAsync(...)`, `Task SalesCommandScope.EnsureReleasedAsync(IEnumerable<Order> orders, CancellationToken ct)`, `void SalesCommandScope.EnsureExpectedVersions(IEnumerable<Order> orders)`. **Üretir** `CancelUnshippedCommandHandler.KindName = "cancel-unshipped"`, `sealed record Payload(string CustomerId, IReadOnlyList<Guid> Items, string Reason)`, `internal static bool CancelCommandHandler.Apply(SalesCommandScope scope, Order order, string reason)`, `SalesCommandRejection.SelectionChanged(IReadOnlyList<Guid> orderIds)` → 409 `selection-changed` ve güncel satırlar.

- [ ] **Test** · **SQL** `Iptal_KargoKarariArada_TumSecimReddedilir` yaz. Üç satır okunduktan sonra birinin dosyası `shipment-decision` ile Shipped olsun. İptal 409 `selection-changed` alsın. Üç satırın iptal alanları, sürümleri, dosya tutarı ve stok hareketleri değişmesin.
- [ ] **SQL** `Iptal_KargoKarariEsZamanli_KilitSiralar` yaz. Aynı müşteri için iptal ve kargo kararını eşzamanlı çalıştır. İkisi de başarılıysa her iptal anı kargoya veriliş anından önce olsun ve dosyanın donmuş tutarı iptalleri içermesin. Biri 409 alırsa diğerinin etkisi tam kalsın.
- [ ] **SQL** `IkiEleman_KesisenIptal_TekKazanan` yaz. İki elemanın kesişen seçimleri yarışsın. Biri 200, diğeri 409 alsın. Her sipariş bir kez iptal edilsin, her ürün için tek +1 yazılsın.
- [ ] **SQL** `Iptal_StokDosyaVeAkis` yaz. Türetilmiş dosyanın tutarı iptal kadar düşsün, kargo bağı kalsın. `CancelledAt`, `CancelReason`, `CancelSetAt` dolsun. Akış iptali versin. Canlı yayındaki satır 409 `session-live`, sıfır yazım alsın.
- [ ] **Kırmızı** · `S(CancelUnshippedRelationalTests)` çalıştır.
- [ ] **Uygulama** · Yük: en çok 500 tekil satır, `expected` her satırın sürümünü taşır, neden `cancel` ile aynı sınır. Uygulama sırası: müşterinin asıl ve kopya kayıtlarını çöz → her asıl kayıt için `ShipmentResource` kilidini ordinal sırayla al → siparişleri izleyerek yükle, kişiye ait olmayanı `SelectionChanged` say → `EnsureReleasedAsync` → `EnsureExpectedVersions` → bağlı dosyaları izleyerek yükle → her satıra `IsEligible`, biri bile uymazsa `SelectionChanged` → her satıra `CancelCommandHandler.Apply`. `cancel` işleyicisi de aynı `Apply`'ı kullansın. Ürün kilitlerini servisin defter hazırlığı müşteri kilitlerinden sonra alır (S10 sırası). İşleyiciyi DI'ya kaydet.
- [ ] **Yeşil** · `S(CancelUnshippedRelationalTests,SalesCommandsTests,SalesCommandsRelationalTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(sales): kargoya çıkmamış satırları tek işlemde iptal et`.

### D12 · Satış için dar ürün araması — 2 saat

**Dosyalar** — `+S/Services/Catalog/ProductSearch.cs`, `S/Controllers/Panel/PanelProductsController.cs:106–167,187–220`, `S/Controllers/Panel/PanelOffBroadcastSalesController.cs`, `+T/Controllers/Panel/PanelSaleProductsTests.cs`, `T/Auth/PanelEndpointInventoryTests.cs`.

**Arayüzler** — **Üretir** `static IQueryable<Product> ProductSearch.Match(IQueryable<Product> query, Guid licenseId, string q)`, `GET /api/panel/customers/{customerId}/sale-products?q=` → `Task<IActionResult> PanelOffBroadcastSalesController.SaleProducts(string customerId, string? q, CancellationToken ct)`, `SaleProductDto(Guid Id, string Code, string Name, decimal Price, string? CoverUrl, string? Axis1Name, string? Axis2Name, IReadOnlyList<SaleVariantDto> Variants, Guid? MatchedVariantId)`, `SaleVariantDto(Guid Id, string? Axis1Value, string? Axis2Value)`.

- [ ] **Test** · `SatisAramasi_KodAdBarkod_DarAlan` yaz. SK kodu, Türkçe harfli ad ve tam varyant barkodu aynı ürünü bulsun, barkodda `matchedVariantId` dolsun. Arşivli ürün ve pasif varyant gelmesin. Eksensiz üründe varyant dizisi boş olsun. Ham JSON'da maliyet, raf, kategori ve barkod alanı olmasın. Arama müşterinin lisansıyla sınırlı olsun. İki karakterden kısa sorgu 400, en çok 20 sonuç. Yalnız `orders` 200, yalnız `catalog` veya `stock` 403 alsın.
- [ ] **Kırmızı** · `S(PanelSaleProductsTests,PanelEndpointInventoryTests)` çalıştır.
- [ ] **Uygulama** · `PanelProductsController.List` içindeki eşleşmeyi `ProductSearch.Match`'e taşı, iki uç aynı kuralı kullansın. Kapak adresini liste ucundaki üretimle aynı yoldan al. Yetki planının `view` kuralı bu uca uygulanmaz, ayrı uçtur.
- [ ] **Yeşil** · `S(PanelSaleProductsTests,PanelProductsControllerTests,PanelProductAccessTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(panel-api): satış için dar ürün araması`.

### D13 · Panelden ürün ekleme ve toplu iptal uçları — 3,5 saat

**Dosyalar** — `S/Controllers/Panel/PanelOffBroadcastSalesController.cs`, `+T/Controllers/Panel/PanelOffBroadcastSalesControllerTests.cs`, `T/Auth/PanelEndpointInventoryTests.cs`.

**Arayüzler** — **Tüketir** D05, D06, D11. **Üretir** `POST /api/panel/customers/{customerId}/off-broadcast-sales` → `Task<IActionResult> AddSale(string customerId, AddOffBroadcastSaleRequest req, CancellationToken ct)`, `AddOffBroadcastSaleRequest(Guid RequestId, IReadOnlyList<AddSaleLineRequest> Lines)`, `AddSaleLineRequest(Guid NewOrderId, Guid ProductId, Guid? ProductVariantId, decimal? Price, bool ZeroPriceConfirmed)`, yanıt `OffBroadcastSaleResultDto(Guid RequestId, Guid SessionId, string SessionTitle, IReadOnlyList<OffBroadcastSaleOrderDto> Orders)`, `OffBroadcastSaleOrderDto(Guid Id, string? Code, string MessageText, decimal Price)`. `POST /api/panel/customers/{customerId}/order-cancellations` → `Task<IActionResult> CancelOrders(string customerId, CancelOrdersRequest req, CancellationToken ct)`, `CancelOrdersRequest(Guid RequestId, IReadOnlyList<CancelOrderLine> Lines, string Reason)`, `CancelOrderLine(Guid OrderId, int Version)`, yanıt `CancelOrdersResultDto(Guid RequestId, IReadOnlyList<Guid> Cancelled)`.

- [ ] **Test** · `UrunEkle_IzinVeKapsam` yaz. Sahip ve yalnız `orders` 200, yalnız `customers` ve yalnız `returns` 403, boş seçim 403, anonim 401, başka hesabın müşterisi 404, GUID olmayan müşteri 409 `customer-not-synced`, boş `requestId` 400 alsın. Aynı istek kimliği aynı gövdeyle ikinci kez 200 ve aynı yanıtı alsın. **SQL** `Tekrar_BirlesmeArasi_AyniSonuc` ile ilk istekten sonra müşteri başka bir kayda birleştirilsin, aynı istek yine 200 ve ilk sonucu alsın, `content-conflict` olmasın.
- [ ] `TopluIptal_RetBicimi` yaz. Komutun 409 retleri `title` olarak `selection-changed`, `stale`, `session-live`, `mode-off` taşısın. `current` yalnız sipariş kimliği, sürüm ve iptal durumu versin, ad ve mesaj metni içermesin.
- [ ] **Kırmızı** · `S(PanelOffBroadcastSalesControllerTests,PanelEndpointInventoryTests)` çalıştır.
- [ ] **Uygulama** · İki eyleme `[PanelAccessAttribute(PanelSection.Orders)]` koy. Kiracı denetimini ve lisansı `LocateForTenantAsync` ile al. Komut yüküne çözülmüş asıl kaydı değil, rotadaki **ham** kimliği küçük harf `N` biçiminde koy. Asıl kayıt `add-sale` ve `cancel-unshipped` içinde uygulama anında çözülür, özet ve tekrar ham kimlikle kurulur. `ExecutePanelAsync` sonucunu 200 veya `ProblemDetails` olarak döndür. Günlüğe yalnız lisans, istek kimliği ve sayı yaz. Y08 envanterine iki satırı ekle.
- [ ] **Yeşil** · `S(PanelOffBroadcastSalesControllerTests,PanelEndpointInventoryTests,PanelAccessFilterTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(panel-api): müşteri kartından satış ekle ve toplu iptal et`.

### D14 · Sipariş ve rapor listelerinde yayın dışı günü — 2,5 saat

**Dosyalar** — `S/Controllers/Panel/PanelOrdersController.cs:35–74` (Y12 `view` kuralı), `S/Controllers/Panel/PanelStatsController.cs:93–97`, `T/Controllers/Panel/PanelOrdersControllerTests.cs`, `T/Controllers/Panel/PanelStatsControllerTests.cs`, `T/Controllers/Panel/PanelReportAccessTests.cs` (Y12).

**Arayüzler** — **Üretir** `Task<IActionResult> PanelOrdersController.ListSessions(int take = 30, string? kind = null, CancellationToken ct = default)`, `kind` ∈ {`broadcast` (varsayılan), `all`}, `SessionSummaryDto(…, decimal TotalAmount, DateOnly? OffBroadcastDay)`.

- [ ] **Test** · **SQL** `Oturumlar_VarsayilanYalnizYayin_PencereDolmaz` yaz. Üç yayından daha yeni 40 yayın dışı gün varken `take=5` ve `kind` yok iken üç yayın gelsin, yayın dışı gün gelmesin. `kind=all` yayın dışı günleri `offBroadcastDay` ile versin. `view=reports` `kind=all` ile de yalnız yayın versin. Bilinmeyen `kind` 400 alsın.
- [ ] `HizliIstatistik_YayinDisiBasilmisSatisCiroda` ile basılmış yayın dışı satış ciroya girsin, `activeStreamId` boş kalsın.
- [ ] **Kırmızı** · `S(PanelOrdersControllerTests,PanelStatsControllerTests,PanelReportAccessTests)` çalıştır.
- [ ] **Uygulama** · Y12'den sonra `ListSessions` (`PanelOrdersController.cs:63–103`) `PanelViewScope.Resolve(this, Orders|Reports, out view)` çağırır ve rapor görünümü ayrı `ReportSessionDto` (51–57) döner. `OffBroadcastDay` yalnız `SessionSummaryDto`'ya (41–48) eklenir. Süzgeci `OrderByDescending(StartedAt)` ve `Take`'ten (77–79) önce uygula. `view == Reports` ise `kind` ne olursa olsun `broadcast` uygula. Eski panel `kind` göndermez ve yalnız yayın görür. Sipariş ayrıntısı (`sessions/{id}/orders`) iki türde de çalışır. İstatistik koduna dokunma. Aktif yayın sayacı artık `PanelStatsController.cs:104–105`'te ve 133'te `showOrders ? activeStream?.Id : null` olarak döner. İstatistik testi sahip veya `orders` bölümüyle çağrılmalıdır.
- [ ] **Yeşil** · Aynı sınıflar yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(reports): yayın dışı günleri yayın listelerinden ayır`.

### D15 · Masaüstüne hazır bilgisini ver, açılışı komutla yap — 3 saat

**Dosyalar** — `S/Controllers/Licenses/LicensesSalesController.cs:178–230`, `+S/Tools/SalesSync.OffBroadcast.cs`, `S/Tools/SalesSync.cs:1–60,187–200`, `S/Domain/WpfReplica.cs:38,62`, `+T/Tools/SalesSyncOffBroadcastRelationalTests.cs`, `T/Controllers/Licenses/LicensesSalesControllerTests.cs`. Kapı örneği `S/Tools/SalesSync.cs:125–184`, pencere `S/Tools/SalesSync.cs:72`.

**Arayüzler** — **Üretir** `SalesStateDto(…, BankCountDto? Bank, bool OffBroadcastReady = false)`, `sealed record OffBroadcastArgs(Guid License, bool Enable, bool Apply) : SalesSyncArgs`, `Task<int> SalesSync.RunAsync(LicenseDbContext db, OffBroadcastArgs args, OffBroadcastOptions options, TextWriter output, TextWriter error, CancellationToken ct)`, alt komutlar `off-broadcast status --license <guid>` ve `off-broadcast enable --license <guid> [--apply]`.

- [ ] **Test** · **SQL** `Acilis_EskiKopyaVarkenYazmaz` yaz. Son 14 günde görülmüş bir kopyanın sürümü eski, boş veya bozuksa `enable --apply` 1 dönsün, damga boş kalsın, çıktı kopya kimliği ve sürümü versin, makine adı vermesin. `Acilis_HepsiGuncel_DamgaBirKez` ile koşul sağlanınca damga yazılsın, ikinci çalıştırma eski damgayı korusun. Mod Off ve tanımsız alt sürüm 1 dönsün, kuru koşu hiç yazmasın.
- [ ] `State_HazirBilgisi` yaz. `GET sales/state` damga ve kapı sağlanınca `offBroadcastReady=true`, aksi `false` versin.
- [ ] **Kırmızı** · `S(SalesSyncOffBroadcastRelationalTests,LicensesSalesControllerTests)` çalıştır.
- [ ] **Uygulama** · Damgayı yalnız boşken koşullu güncelle. Pencere dışında kalan kopyalar yalnız sayılsın. `status` hiç yazmasın. Argüman ayrıştırması mevcut katı kurala uysun.
- [ ] **Yeşil** · Aynı sınıflar ve `S(SalesSyncTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(sales-sync): yayın dışı satışı güncel masaüstlerinden sonra aç`.

### W01 · Yayın dışı gününü yerel oturumda sakla — 2,5 saat

**Dosyalar** — `+C/Storage/Migrations/052_off_broadcast_session.sql`, `C/Sessions/StreamSession.cs:26–42`, `C/Storage/Repositories/SessionRepository.cs:53,284–302`, `C/Storage/Repositories/SalesFeedRepository.cs:133–144,158–206`, `L/Api/Models/SalesSyncDtos.cs:166–179`, `A/Services/Sync/SalesFeedMapper.cs`, `U/Storage/SalesFeedRepositoryTests.cs`, `U/Storage/FreshDatabaseMigrationTests.cs`.

**Arayüzler** — **Üretir** `StreamSession(…, string? OffBroadcastDay = null)`, istemcide `SalesSessionItem(…, long ChangeSeq, DateOnly? OffBroadcastDay = null)`.

- [ ] **Test** · `AkisOturumu_GunuSaklar_GetActiveGormez` yaz. Akıştan inen yayın dışı oturum `Origin='remote'`, `Authority='server'`, gün `yyyy-MM-dd` ile saklansın, güncellemede gün korunsun. `GetActive` onu döndürmesin. `EskiSunucuYaniti_AlanYok_Null` ile alansız öğe boş gün yazsın. Dolu veritabanında göç satırları korusun.
- [ ] **Kırmızı** · `W(SalesFeedRepositoryTests,FreshDatabaseMigrationTests)` çalıştır.
- [ ] **Uygulama** · `ALTER TABLE StreamSession ADD COLUMN OffBroadcastDay TEXT NULL`. Numara stok sonrası `master`'daki ilk boş numaradır. Uzak oturum ekleme ve güncellemesi günü yazsın, yerel oturuma dokunmasın.
- [ ] **Yeşil** · Aynı sınıflar ve `W(SalesFeedMapperTests,Migration049RehearsalTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(wpf): yayın dışı gününü akıştan yerele indir`.

### W02 · "Son yayın" okuyucularından yayın dışı günü çıkar — 2 saat

**Dosyalar** — `C/Storage/Repositories/SessionRepository.cs:236–282`, `C/Customers/CustomerService.cs:188–199`, `A/ViewModels/CustomerSearchViewModel.cs:172`, `A/ViewModels/DekontEkleViewModel.cs:312`, `A/ViewModels/StreamHistoryViewModel.cs:35`, `C/Storage/Repositories/LabelRepository.cs:833`, `U/Storage/SessionRepositoryTests.cs`, `U/Storage/LabelRepositoryPeriodTests.cs`.

**Arayüzler** — **Tüketir** W01. **Üretir** `GetActive`, `GetLatestEnded` ve `GetAllEnded` için `OffBroadcastDay IS NULL` koşulu.

- [ ] **Test** · `SonYayin_YayinDisiGunuSecmez` yaz. 01:00'da biten yayın ve daha geç bitişli yayın dışı gün varken `GetLatestEnded` yayını, `GetAllEnded` yalnız yayınları döndürsün. `GetLastStreamShoppers` yayının alıcılarını versin. `DonemRaporu_YayinDisiSatisiSayar` ile dönem satırları basılmış yayın dışı satışı içersin.
- [ ] **Kırmızı** · `W(SessionRepositoryTests,LabelRepositoryPeriodTests,CustomerSearchViewModelTests)` çalıştır.
- [ ] **Uygulama** · Koşulu üç sorguya ekle. Dönem ve oturum toplam sorgularını değiştirme.
- [ ] **Yeşil** · Aynı sınıflar ve `W(SessionRepositoryApplyReleaseTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `fix(wpf): yayın dışı günü son yayın sayma`.

### W03 · Basılmamış yayın dışı etiketleri oku — 1,5 saat

**Dosyalar** — `C/Storage/Repositories/LabelRepository.cs:81–101`, `U/Storage/LabelRepositoryTests.cs`.

**Arayüzler** — **Üretir** `IReadOnlyList<Label> LabelRepository.GetUnprintedOffBroadcast()`, `int LabelRepository.CountUnprintedOffBroadcast()`.

- [ ] **Test** · `BasilmamisYayinDisi_BekleyenKomutOrtusuHaric` yaz. Basılmamış, iptalsiz, geçici yedek olmayan yayın dışı satırlar gün ve `AddedAt` sırasıyla gelsin. Basılmış, iptalli, yayın oturumundaki ve `PendingSalesCommandLabel` örtüsündeki satır gelmesin. Sayaç listeyle eşit olsun.
- [ ] **Kırmızı** · `W(LabelRepositoryTests)` çalıştır.
- [ ] **Uygulama** · `NotCoveredByPendingCommand` koşulunu ve `GetUnprintedBySession` seçim kuralını kullan, oturuma gün koşuluyla bağlan.
- [ ] **Yeşil** · `W(LabelRepositoryTests,ResidualQueueRoutingTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(wpf): basılmamış yayın dışı etiketleri oku`.

### W04 · Basılmamış yayın dışı etiketler listesi — 6 saat

**Dosyalar** — `+A/ViewModels/OffBroadcastLabelsViewModel.cs`, `+A/Views/Drawers/OffBroadcastLabelsDrawer.xaml` ve `.xaml.cs`, `+A/ViewModels/MainShellViewModel.OffBroadcast.cs`, `A/ViewModels/MainShellViewModel.cs:118,1406–1411,1853–1866,2614`, `A/ViewModels/MainShellViewModel.SalesFeed.cs:51`, `A/Views/Shell/PrintQueuePanel.xaml`, `U/App/MainShellSalesFeedTests.cs`, `U/App/MainShellTestHarness.cs`.

**Arayüzler** — **Tüketir** W03, `event EventHandler<SalesChangedEventArgs>? SalesChangesPullService.SalesChanged` (`A/Services/Sync/SalesChangesPullService.cs:299`). **Üretir** `int MainShellViewModel.OffBroadcastUnprintedCount`, `IAsyncRelayCommand MainShellViewModel.OpenOffBroadcastLabelsCommand`, `int MainShellViewModel.EnqueueOffBroadcastLabels(IReadOnlyList<string> labelIds)`, `OffBroadcastLabelsViewModel.Load()`, `IReadOnlyList<string> OffBroadcastLabelsViewModel.SelectedIds`.

- [ ] **Test** · `YayinDisi_SayacAkislaGuncellenir` yaz. Açılışta ve akış uygulamasından sonra sayaç güncellensin. `Kuyruga_IkiKezEklenmez` ile aynı satır iki kez seçilince kuyrukta bir kez olsun, yerel yayın kuyruğu bozulmasın. `BaskaPcBasti_ListedenDuser` ile başka bilgisayarın `mark-printed` sonucu akışla gelince satır listeden ve kuyruktan düşsün. Basım bugünkü `MarkPrintedAsync` yolundan geçsin, `AlreadyPrinted` için bugünkü imha uyarısı çıksın.
- [ ] **Kırmızı** · `W(MainShellSalesFeedTests)` çalıştır.
- [ ] **Uygulama** · Sağ panele sayaçlı "Yayın dışı (N)" düğmesi ekle, sıfırda gizle. Çekmece gün ve müşteriye göre gruplu, çoklu seçimli liste ve "Kuyruğa ekle" düğmesi göstersin. Ekleme `AppendToQueue` ile yapılsın, kimlikle tekilleşsin. Canlı yayın sırasında pencere açma, yalnız sayaç göster. Yazma yetkisi yokken (`CanWrite`) düğme pasif olsun.
- [ ] **Yeşil** · `W(MainShellSalesFeedTests,MainShellResidualQueueTests,MainShellPrintedLabelsRoutingTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(wpf): basılmamış yayın dışı etiketleri listele ve kuyruğa al`.

### W05 · Yönlendiriciye yayın dışı satışı ekle — 4,5 saat

**Dosyalar** — `A/Services/Sales/ILabelEditor.cs:358,422`, `A/Services/Sales/SalesEditRouter.cs:81–117,1040–1131`, `A/Services/Sales/LocalLabelEditor.cs`, `L/Api/Models/SalesCommandDtos.cs:12,96–111`, `L/Api/Models/SalesSyncDtos.cs:57`, `A/Services/Sync/SalesSyncStateService.cs:30–43`, `A/Services/Sync/SalesCommandMessages.cs`, `A/AppHost.cs`, `U/Sync/FakeSalesServer.cs`, `U/Sync/SalesEditRouterTests.cs`, `U/Sync/SalesEditTestBed.cs`.

**Arayüzler** — **Üretir** `SalesCommandKinds.AddSale = "add-sale"`, `SalesAddSaleItem(Guid NewOrderId, Guid ProductId, Guid? ProductVariantId, decimal Price, bool ZeroPriceConfirmed)`, `SalesAddSalePayload(string CustomerId, IReadOnlyList<SalesAddSaleItem> Items) : SalesCommandPayload`, `Task<SalesOffBroadcastSaleResult> ILabelEditor.AddOffBroadcastSaleAsync(SalesOffBroadcastSaleRequest request, SalesCommandIntent? resend = null, CancellationToken ct = default)`, `string? ILabelEditor.OffBroadcastSaleBlockedReason { get; }`, `SalesOffBroadcastSaleRequest(string CustomerId, IReadOnlyList<SalesOffBroadcastSaleLine> Lines)`, `SalesOffBroadcastSaleLine(string ProductId, string? VariantId, decimal Price, bool ZeroPriceConfirmed)`, `SalesOffBroadcastSaleResult(IReadOnlyList<Label> Added, string? Error, SalesCommandIntent? Resend)`, istemci `SalesStateDto(…, bool OffBroadcastReady = false)`, `SalesStateSnapshot(…, bool OffBroadcastReady = false)`.

- [ ] **Test** · `YayinDisiSatis_KomutlaYazilir_YereleIner` yaz. Mod On ve hazırken niyet `add-sale` gönderilsin, yanıt satırları yerelde uzak oturuma insin, sonuç eklenen etiketleri versin. `SonucuBilinmeyen_AyniKimlikleYinelenir` ile zaman aşımından sonra "Tekrar dene" aynı `CommandId` ve `newOrderId` değerlerini göndersin, sahte sunucuda tek satış olsun. Mod Off, hazır değil ve çevrimdışı durumda istek gitmesin, `OffBroadcastSaleBlockedReason` sebebi versin. `LocalLabelEditor` hep hata dönsün.
- [ ] **Kırmızı** · `W(SalesEditRouterTests,SalesCommandClientTests)` çalıştır.
- [ ] **Uygulama** · `FakeSalesServer`'a `add-sale` kuralını ekle: günün oturumunu açar, tekrar kimliğini tanır. Yönlendiricide `AddBackupAsync` desenini izle: niyet bir kez kurulur, çözülmemiş niyet müşteri anahtarıyla saklanır. Çevrimdışı kuyruğa alma. Hazır bilgisini `AppHost` içinde `SalesSyncStateService`'in son anlık görüntüsünden ver.
- [ ] **Yeşil** · `W(SalesEditRouterTests,SalesCommandClientTests,SalesSyncStateServiceTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(wpf): yayın dışı satışı sunucu komutuyla yaz`.

### W06 · Müşteri kartında "Ürün ekle" — 6,5 saat

**Dosyalar** — `C/Storage/Repositories/CatalogReplicaRepository.cs:182–278`, `H/Text/SearchNormalizer.cs:22`, `+A/ViewModels/OffBroadcastSaleViewModel.cs`, `+A/Views/Drawers/OffBroadcastSaleDrawer.xaml` ve `.xaml.cs`, `A/ViewModels/CustomerDetailViewModel.cs:60–69,161–200,501–561`, `A/Views/Drawers/CustomerDetailDrawer.xaml:327`, `U/Storage/CatalogReplicaRepositoryTests.cs`, `+U/ViewModels/OffBroadcastSaleViewModelTests.cs`, `U/ViewModels/CustomerDetailViewModelTests.cs`.

**Arayüzler** — **Tüketir** W05. **Üretir** `IReadOnlyList<OrderDeck.Core.Catalog.CatalogProduct> CatalogReplicaRepository.SearchForSale(string query, int take = 20)` (tür iç içe değildir, `OrderDeck.Core/Catalog/CatalogReplica.cs:14`), `OffBroadcastSaleViewModel.SearchText`, `ObservableCollection<OffBroadcastSaleLine> OffBroadcastSaleViewModel.Lines`, `IAsyncRelayCommand OffBroadcastSaleViewModel.SaveCommand`, `IAsyncRelayCommand CustomerDetailViewModel.AddOffBroadcastSaleCommand`.

- [ ] **Test** · `YerelArama_KodAdBarkod` yaz. SK kodu, Türkçe harfli ad ve tam barkod ürünü bulsun, barkod varyantı seçili gelsin. `UrunEkle_SifirFiyatOnayIster` ile katalog fiyatı önerilsin, değiştirilebilsin, 0 TL onaysız kaydedilmesin, boş fiyat kaydedilmesin, eksenli üründe varyant seçmeden kaydedilmesin. İki satır tek niyetle gitsin. Kayıt sürerken ikinci tıklama yeni niyet açmasın. Başarıdan sonra kartın etiket listesi yenilensin.
- [ ] `UrunEkle_ModOffGizli` ile Mod Off ve hazır olmayan lisansta düğme gizli veya sebebiyle pasif olsun.
- [ ] **Kırmızı** · `W(CatalogReplicaRepositoryTests,OffBroadcastSaleViewModelTests,CustomerDetailViewModelTests)` çalıştır.
- [ ] **Uygulama** · Aramada katalog kopyasını oku, kod ve adı `SearchNormalizer.Normalize` ile bellekte süz, barkodu ham ve tam eşleştir. Çekmeceyi `IDrawerService.ShowAsync` ile aç. Hata ve "Tekrar dene" satır içinde kalsın. Masaüstü kartına "İade al" düğmesi ekleme (PM kararı).
- [ ] **Yeşil** · Aynı sınıflar ve `W(CustomerDetailRoutingTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `feat(wpf): müşteri kartından yayın dışı satış ekle`.

### W07 · Yayın dışı etikette fiyat düzeltmeyi kapat — 2 saat

**Dosyalar** — `A/Services/Sales/SalesEditRouter.cs:123,913`, `A/Services/Sync/SalesCommandMessages.cs`, `A/ViewModels/MainShellViewModel.PrintedLabels.cs`, `U/Sync/SalesEditRouterTests.cs`.

**Arayüzler** — **Üretir** `SalesCommandMessages.OffBroadcastPrice`.

- [ ] **Test** · `FiyatDuzelt_YayinDisiEtikette_Pasif` yaz. Seçimde yayın dışı etiket varsa fiyat düzeltme komut göndermesin, sebep "Yayın dışı satışın fiyatı satır başına. İptal edip yeniden ekleyin." olsun. Sunucunun `off-broadcast-price` retti aynı metinle gösterilsin.
- [ ] **Kırmızı** · `W(SalesEditRouterTests)` çalıştır.
- [ ] **Uygulama** · Kod fiyatı planı kurulmadan önce oturumun gününü denetle.
- [ ] **Yeşil** · `W(SalesEditRouterTests,PrintedLabelsBankPaymentBoundaryTests)` yeşil olsun.
- [ ] **Commit** · LiveDeck · `fix(wpf): yayın dışı satışta toplu fiyat düzeltmeyi kapat`.

### P01 · Panel istemcisi ve istek niyeti — 3 saat

**Dosyalar** — `+P/api/offBroadcastSales.ts`, `+P/api/saleIntent.ts`, `+P/api/saleIntent.test.ts`. Desen `P/api/stockEntryIntent.ts:23–120` (`newRequestId` 57–75), `P/api/client.ts:6–9`, `P/lib/apiError.ts:14,24`. Erişim Y21 `P/auth/access.ts`.

**Arayüzler** — **Üretir** `useSalesActions(customerId: string | null)`, `searchSaleProducts(customerId: string, q: string, signal?: AbortSignal): Promise<SaleProduct[]>`, `postOffBroadcastSale(customerId: string, body: AddOffBroadcastSaleRequest): Promise<OffBroadcastSaleResult>`, `postOrderCancellations(customerId: string, body: CancelOrdersRequest): Promise<CancelOrdersResult>`, `getOrCreateSaleIntent(generation: number, customerId: string, kind: "add" | "cancel", body: object)`, `settleSaleIntent(generation: number, customerId: string, kind: "add" | "cancel", error: unknown)`, `useSaleIntent(generation: number, customerId: string, kind: "add" | "cancel")`. Türler camelCase, kimlik ve tarih metin.

- [ ] **Test** · `IkinciDokunus_AyniIstekKimligiGider` yaz. Bekleyen niyet varken ikinci çağrı yeni istek açmasın. Yanıtı kaybolan istek "sonuç bilinmiyor" kalsın, tekrar aynı `requestId` ve `newOrderId` değerlerini göndersin. 401 sonrası yenilemede kimlik değişmesin. 409 `content-conflict` kesin ret sayılsın. Oturum nesli değişince niyetler silinsin. Sonucu belirsiz niyet varken sayfadan çıkış uyarısı açılsın.
- [ ] **Kırmızı** · `P(api/saleIntent.test.ts)` çalıştır.
- [ ] **Uygulama** · Niyeti yalnız oturum belleğinde tut. Okuma anahtarlarına oturum neslini ve Y22'nin `accessRevision` değerini kat. `requestId` üretilemezse istek gönderme, hata göster.
- [ ] **Yeşil** · Aynı dosya ve `npm run typecheck` yeşil olsun.
- [ ] **Commit** · OrderDeck-Mobile · `feat(panel): yayın dışı satış istemcisi ve istek niyeti`.

### P02 · Ürün ekle sayfası — 4,5 saat

**Dosyalar** — `+P/components/customer/AddSaleSheet.tsx`, `+P/components/customer/AddSaleSheet.test.tsx`. `P/lib/useDebounced.ts:11`, `P/lib/format.ts:7`.

**Arayüzler** — **Tüketir** P01. **Üretir** `AddSaleSheet({ customerId, onClose }: { customerId: string; onClose: () => void }): React.JSX.Element`.

- [ ] **Test** · `UrunEkle_AraSecKaydet` yaz. Arama iki karakterden ve 300 ms'den önce gitmesin. Ürün seçilince katalog fiyatı gelsin ve değiştirilebilsin. Eksenli üründe beden seçilmeden "Kaydet" pasif olsun, eksensizde seçim istenmesin. Fiyat silinince kayıt pasif olsun, 0 TL onay penceresi istesin. İki ürün tek istekte gitsin. Başarıda "Masaüstünde basılmayı bekliyor" iletisi ve oturum başlığı görünsün. `off-broadcast-not-ready`, `mode-off` ve `product-unavailable` anlaşılır Türkçe ileti versin.
- [ ] **Kırmızı** · `P(components/customer/AddSaleSheet.test.tsx)` çalıştır.
- [ ] **Uygulama** · Eski aramanın yanıtı yenisini ezmesin (`AbortSignal`). Kayıt sürerken form kilitlensin. Başarıda müşteri ve `sales-actions` sorgularını geçersiz kıl.
- [ ] **Yeşil** · Aynı dosya ve tip denetimi yeşil olsun.
- [ ] **Commit** · OrderDeck-Mobile · `feat(panel): müşteri kartından ürün ekle`.

### P03 · Toplu iptal sayfası — 3 saat

**Dosyalar** — `+P/components/customer/CancelOrdersSheet.tsx`, `+P/components/customer/CancelOrdersSheet.test.tsx`.

**Arayüzler** — **Tüketir** P01. **Üretir** `CancelOrdersSheet({ customerId, onClose }: { customerId: string; onClose: () => void }): React.JSX.Element`.

- [ ] **Test** · `TopluIptal_SecimVeRet` yaz. Uygun bütün satırlar listelensin, yalnız son 20 değil. Canlı yayındaki satır sayısı "Yayın sürüyor, masaüstünden iptal edin" notuyla gösterilsin. Çoklu seçim, neden seçimi (`customer`, `wrong-product`, `duplicate`, `out-of-stock`, özel metin) ve adet ile tutarlı onay iste. 409 `selection-changed` veya `stale` gelince liste yenilensin, seçim temizlensin, "Seçim bu arada değişti" görünsün. Mod Off'ta düğme yerine sebep görünsün.
- [ ] **Kırmızı** · `P(components/customer/CancelOrdersSheet.test.tsx)` çalıştır.
- [ ] **Uygulama** · Gönderimde her satırın okunan `version` değerini taşı. Başarıda müşteri ve `sales-actions` sorgularını geçersiz kıl.
- [ ] **Yeşil** · Aynı dosya ve tip denetimi yeşil olsun.
- [ ] **Commit** · OrderDeck-Mobile · `feat(panel): kargoya çıkmamış satırları toplu iptal et`.

### P04 · Müşteri kartına işlem çubuğu, yayın listelerinde yayın dışı gün — 3,5 saat

**Dosyalar** — `+P/components/customer/CustomerActions.tsx`, `P/screens/CustomerDetailScreen.tsx:16–94`, `+P/screens/CustomerDetailScreen.test.tsx`, `P/api/queries.ts:218–257`, `P/screens/SiparislerScreen.tsx:15,52–105`, `P/screens/SessionDetailScreen.tsx:15`, `P/screens/AnaScreen.tsx:42–46,124–137`, `P/screens/AnaScreen.test.tsx`, `+P/screens/SiparislerScreen.test.tsx`.

**Arayüzler** — **Tüketir** P02, P03, D14, Y21 `usePanelAccess(): PanelAccess | null`, `can(access: PanelAccess | null, section: SectionKey): boolean`. **Üretir** `CustomerActions({ customerId }: { customerId: string }): React.JSX.Element | null`, `useSessions(take = 30, kind: "broadcast" | "all" = "broadcast")`, `SessionSummary.offBroadcastDay?: string | null`.

- [ ] **Test** · `Kart_IzneGoreIslemler` yaz. Sahip ve `customers+orders` ile "Ürün ekle" ve "İptal et" görünsün. Yalnız `customers` ile hiçbiri görünmesin ve `sales-actions` isteği gitmesin. `offBroadcastReady=false` iken "Ürün ekle" "Masaüstü güncellemesi bekleniyor" sebebiyle pasif olsun. İzin oturum içinde kalkınca düğmeler kaybolsun ve açık sayfa kapansın.
- [ ] `Ana_SonYayinKartiYayinDisiGunuGostermez` yaz. Ana ekranı `kind` göndermeden çağırsın, son yayın kartı yayın dışı günü göstermesin.
- [ ] `Siparisler_YayinDisiGun_GoreliBitisYok` yaz. Siparişler `kind=all` istesin. Gelecekteki `endedAt` taşıyan yayın dışı gün "az önce" değil "18.12 · Yayın dışı" göstersin, canlı rozeti almasın. Sipariş ayrıntısı yayın dışı günün başlığını bulsun.
- [ ] **Kırmızı** · `P(screens/CustomerDetailScreen.test.tsx)`, `P(screens/AnaScreen.test.tsx)` ve `P(screens/SiparislerScreen.test.tsx)` çalıştır.
- [ ] **Uygulama** · Çubuğu müşteri özetinin altına koy. İade düğmesi için yer bırak, bu planda ekleme (iade planı G32). İzin için `CustomerDetailScreen.tsx:22`'deki mevcut `useSectionOpen` (`auth/access.ts:83`) kalıbını kullan. Y12/Y22'den sonra oturum kodu bölündü: `SessionSummary` `queries.ts:250`, `useSessions(take)` 352 (`view:"orders"` gönderir, anahtar `["sessions","orders",generation,revision,take]`), `useReportSessions` 372. `useSessions` anahtarına `kind` girsin. **`pickOrderSession` (`queries.ts:304–313`) yalnız bildiği alanları kopyalar.** `offBroadcastDay`'i oraya isteğe bağlı metin olarak ekle, yoksa alan sessizce düşer. `useSessions` çağıranlar yalnız Ana (`AnaScreen.tsx:47`, kart 131–145), `SiparislerScreen.tsx:15` ve `SessionDetailScreen.tsx:16`'dır. Siparişler ve ayrıntı `kind=all`, Ana varsayılanı kullansın. Yayın raporu `useReportSessions` (`view=reports`) kullanır ve D14 o görünümü yayınla sınırlar, ona dokunma. Yayın dışı kartta zamanı `offBroadcastDay`'den yaz.
- [ ] **Yeşil** · Aynı dosyalar, `P(components/SideNav.test.tsx)` ve tip denetimi yeşil olsun.
- [ ] **Commit** · OrderDeck-Mobile · `feat(panel): müşteri kartında satış işlemleri ve yayın dışı gün listesi`.

### R01 · Uçtan uca prova ve iki bilgisayar yakınsaması — 4 saat

**Dosyalar** — `+T/Controllers/Panel/OffBroadcastEndToEndRelationalTests.cs`, `U/Sync/TwoPcSalesConvergenceTests.cs`, `U/Sync/TwoPcSalesStack.cs`.

**Arayüzler** — **Tüketir** D01–D15, W01–W07.

- [ ] **Test** · **SQL** `PanelSatisi_UctanUca_StokKargoAkisIptal` yaz. Elemanla panelden iki ürün sat, akışta oturum ve satırları gör, masaüstü kopyasının `mark-printed` ve `attach-shipment` komutlarıyla bas ve bağla, müşteri toplamına girdiğini doğrula. Birini panelden iptal et, stok +1 ve dosya tutarı düşsün. Dosya Shipped olduktan sonra kalan satır `sales-actions`'tan düşsün, eski sürümle iptal 409 alsın.
- [ ] **SQL** `Disable_UctanUca_YayinDisiUyarisi` yaz. Panel satışı varken `sales-sync disable` kuru koşusu sayıyı bassın, bayraksız `--apply` modu değiştirmesin. Satır panelden iptal edilince bayraksız `--apply` geçsin.
- [ ] `YayinDisiSatis_IkiBilgisayardaAyniListe` yaz. Bilgisayar A satış eklesin, B akışla aynı basılmamış listeyi görsün. B bassın, A'da liste boşalsın. A eski kuyrukla basarsa imha uyarısı alsın.
- [ ] **Kırmızı** · `S(OffBroadcastEndToEndRelationalTests)` ve `W(TwoPcSalesConvergenceTests)` çalıştır, eksik bağlantıyla kırmızıyı gör.
- [ ] **Uygulama** · Yalnız test yardımcısı ekle, üretim kodu bu görevde değişmez. Eksik çıkan davranış ilgili göreve geri döner.
- [ ] **Yeşil** · İki komut ve `dotnet test` tam koşuları yeşil olsun. SQL testlerinin atlanmadığını denetle.
- [ ] **Commit** · LiveDeck · `test(sales): yayın dışı satışı uçtan uca ve iki bilgisayarda doğrula`.

## Doğrulama ve dağıtım sırası

**27 görev, toplam 88,5 kişi-saat.** LiveDeck 23 görev, 74,5 saat (sunucu 45,5, masaüstü 25, prova 4). OrderDeck-Mobile 4 görev, 14 saat. İnceleme sonrası D06, D11 ve W04–W06 gerçek SQL yarışları ve WPF kabuk testleri için uzatıldı.

1. Stok ve yetki planları birleştikten sonra dalları aç. D01–D15 ve W01–W07'yi sırayla uygula. Panel P01–P04 yetki planının Y21–Y23 erişim katmanını kullanır.
2. Sunucuyu yayın penceresi dışında dağıt. `OffBroadcast__MinClientVersion` boş kalsın: "Ürün ekle" kapalı, toplu iptal Mod On lisansta açıktır. Dağıtımı gerçek etkiden doğrula: panelden bir test müşterisinde toplu iptal yap, `Orders` satırının `CancelSetAt` alanını ve akışın masaüstüne indirdiğini gör.
3. Paneli yayımla. Elemanlar yeni panel sürümünü zaten kullanıyor (Y03). Yeni düğmeler eski panelde görünmez, zararı yok. Panel alt sürümünü yükseltmek gerekmez.
4. Tek masaüstü sürümü çıkınca bütün bilgisayarları güncelle. `OffBroadcast__MinClientVersion` değerini o sürüme ayarla. `sales-sync off-broadcast status --license <id>` ile kopyaları gör, `enable` kuru koşusundan sonra `--apply` ver.
5. Sahada test müşterisiyle panelden satış ekle. Masaüstünde "Yayın dışı (1)" görünsün, bas, toplu ödeme isteğine girdiğini doğrula. Gün dönümünden sonra yeni günün oturumunun açıldığını sunucu satırından doğrula.
6. Geri dönüş: sunucu imajı geri alınırsa yeni sütunlar yok sayılır, yayın dışı oturumlar sıradan devredilmiş yayın gibi akmaya devam eder. Damga kalır ama eski imajda kapı yoktur, bu yüzden geri dönüşten önce panelde "Ürün ekle" kullanılmamalıdır. **Uyarı:** Mod On'dan Off'a dönüş (`sales-sync disable`) yayın dışı satırları bütün masaüstlerinden siler, stok düşmüş kalır ve Mod Off'ta panel düzeltemez. Önce bekleyen etiketleri bas, gerekirse satırları panelden iptal et, ancak bundan sonra `disable` çalıştır. Eski imajın `disable` komutunda D07'nin korumasının olmadığını unutma.

## İade planına devredilenler

İade planı bu işten sonra uygulanır. Bu plan iade planını değiştirmez. İade uygulamasında aşağıdakiler gerekir:

- **G32** — `/iade-geldi?musteri=<asıl müşteri hex>` adresi müşteriyi seçili açsın, aramayı atlayıp G23 seçeneklerini doğrudan okusun. Panel müşteri kartındaki `CustomerActions` çubuğuna `can(access, "returns")` ile "İade al" düğmesini G32 eklesin. Masaüstü kartına iade düğmesi eklenmez (PM kararı).
- **G14 ve G17** — `add-sale` ve `cancel-unshipped` `SalesCommandService.ApplyAsync` içinden geçer, G14'ün komut satırı onları kapsar. G17 lisans kilidini en başa koyarken bu iki türde sıra lisans → gün veya müşteri kargo kilitleri → ürün kilitleri olmalı.
- **G15** — Masaüstü sürüm kapısı panel girişine (`ExecutePanelAsync`) uygulanmaz, panel masaüstü değildir.
- **G23** — Yayın dışı satış Shipped olduktan sonra olağan iade adayıdır. `ReturnOrderDto` oturum başlığı olarak "Yayın dışı satışlar — GG.AA" gösterebilir.
