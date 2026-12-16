# İade, değişim ve iptalde stok — uygulama planı

> **Değişim v1 = iade + not; satış açma sonraki sürüm**

**Amaç** — Eleman paketi bir kez kaydetsin, dönen ürünün stoğu ve müşteri bakiyesi güncellensin, istenen beden veya renk panelde bekleyen not olarak görünsün.

**Mimari** — Sunucu paket, fiziksel dönüş, varsa alacak, değişim notu ve hazır WhatsApp metnini tek SQL işleminde kaydeder. Panel açık notları varyant başına sayar. Sahip yeni bedeni olağan satış olarak yazar ve notu panelden elle kapatır.

**Yığın** — ASP.NET Core 10, EF Core 10, SQL Server, Hangfire, xUnit ve Testcontainers · .NET 10 WPF, Core, SQLite ve Dapper · OrderDeck-Mobile paneli, React, TypeScript, TanStack Query, Zustand ve Vitest.

**Tasarım yolu** — [docs/superpowers/specs/2026-12-16-iade-degisim-stok-design.md](../specs/2026-12-16-iade-degisim-stok-design.md) §§3–6. [Stok sistemi](../specs/2026-08-07-stok-sistemi-design.md) ürün bağı, yetki ve senkron bağlamını verir. İptal ve hasar için ilk tur, değişim için dördüncü tur kararı ve üçüncü turda verilen mesaj geçerlidir. §3.2–3.4, §4 ve §6'daki yeni sipariş adımları sonraki sürüme kalır.

## Küresel kısıtlar

- Stok defteri yalnız ekleme yapar; hiçbir hareket silinmez (`Domain/StockMovement.cs`). Fire ve iade yeni hareket türleri ya da gerekçeleri olarak yazılır.
- Stok etkisi sipariş başına mutabakatla hesaplanır (`StockLedgerReconciler.Desired`). Yeni kural (kargodan sonra iptal −1 kalır, iade işlenince 0, hasarlı −1 ve fire) bu fonksiyona girer. Tekrar gelen istek çift hareket üretmemelidir.
- Satış senkronu (Mod On) açık lisanslarda değişim siparişi sunucuda yazılır ve masaüstüne iner; sunucu tarafında sipariş yazan komut örneği mevcuttur (`AddBackupCommandHandler.cs`). Mod Off lisanslarda değişim siparişinin nasıl oluşacağı uygulayıcı kararıdır (bkz. §6).
- Stok elemanı rolü bu ekranı kullanacağı için operatör oturumunun 15 dakikada kapanması (inceleme YH-05) bu işten önce ya da bu işle birlikte düzelmelidir.
- Depo PUBLIC: testlerde gerçek ad, telefon ya da kimlik bilgisi yazılmaz.
- Yayın penceresinde merge ve deploy yapılmaz.

> Yukarıdaki altı satır tasarımın §5 metnidir. Üçüncü satırın sipariş oluşturma hükmü v1'de uygulanmaz. **Mod On ve Mod Off** için iade, değişim notu, listeleme ve elle kapatma aynı biçimde çalışır.

## İnceleme odağı

Temel kabul örneklerinin tek başına kaçıracağı beş durum aşağıdaki görevlerin kırmızı testlerine dahildir.

| Risk | Ek test ve gözlenecek sonuç |
| --- | --- |
| 1. Kargodan önce iptal edilen satırın dosyası sonradan kargolanır, tekrar gönderim stoğu geri düşürür. | G14 `OnceIptal_SonraShipped_TekrarSifir` ilk kararın değişmediğini ve hareket sayısının sabit kaldığını sınar. |
| 2. İki terminal farklı paketlerde aynı siparişi kaydeder. | G29 `KesisenPaketler_TekKazanan` gerçek SQL Server'da kaybedenin diğer satırını, bakiyesini ve mesajını da geri alır. |
| 3. Fiziksel iadeden sonra v1 iptali yerelde satış katkısını sıfırlar. | G20 `V1_IadeSonrasiIptal_YenidenAcilis` yeniden açılan SQLite veritabanında 1000 ₺ satış katkısını ve düzeltilmiş etiketi doğrular. |
| 4. Tek müşterinin aynı varyanttan iki ayrı siparişi vardır. Barkod ikisini birden seçer. | G33 `AyniBarkod_IkiSiparis_SecimBekler` otomatik işaretleme yapmaz, elle seçimden sonra ikinci okutma seçimi bozmaz. |
| 5. Meta isteği kabul etmiş olabilir, çalışan sonuç yazmadan kapanır. | G30 `GonderimSonucuBelirsiz_TekrarYollamaz` ikinci gönderimi önler ve sonucu belirsiz gösterir. |

## Dosya yapısı

Kod dayanakları LiveDeck `docs/iade-degisim-tasarim` çalışma ağacında (taban `128b6e8a`) ve panel için verilen `p1` ağacındadır. Aşağıdaki önekler depo kökünden başlar. `+` yeni dosyayı, `:satır` mevcut dayanağı gösterir. Yeni dosyaların, önerilen imzaların ve testlerin henüz satır numarası yoktur.

| Önek | Kök |
| --- | --- |
| S, T | `OrderDeck.LicenseServer/`, `OrderDeck.LicenseServer.Tests/` |
| C, A, U | `OrderDeck.Core/`, `OrderDeck.App/`, `OrderDeck.Tests/` |
| H, L | `OrderDeck.Shared/`, `OrderDeck.Licensing/` |
| P | OrderDeck-Mobile içindeki `apps/panel/src/` |

| Dosyalar ve görevler | Sorumluluk |
| --- | --- |
| `C/Sales/LabelService.cs:509–536`, `S/Services/Sync/Commands/AddBackupCommandHandler.cs:154–195`, `U/Sync/FakeSalesServer.cs:2822–2865` · G01–03 | Yedeği yerelde, sunucuda ve sınama sunucusunda asıl ürünle aç. |
| `+S/Domain/OperatorRefreshToken.cs`, `+S/Services/Auth/OperatorRefreshTokenService.cs`, `S/Controllers/Auth/AuthController.cs:130–204`, `P/auth/store.ts:31–55`, `P/screens/LoginScreen.tsx:65–78` · G04–06 | Operatörün giriş, yenileme ve çıkış döngüsünü tamamla. |
| `+S/Services/Returns/ReturnContracts.cs`, `+ReturnPricing.cs`, `+ReturnPaymentEvidence.cs`, `+ReturnMessage.cs` ve `+S/Domain/ReturnKind.cs` · G07–09 | Şemadan önce işlem türünü, ödeme kanıtını, iade tutarını ve mesajı tanımla. |
| `S/Domain/Order.cs:37–68,95–127`, `S/Domain/License.cs:46–53`, `+S/Domain/ReturnBatch.cs`, `+S/Domain/PendingExchange.cs`, `S/Data/LicenseDbContext.cs:551–591`, `S/Data/Migrations/LicenseDbContextModelSnapshot.cs:14` · G04, G10 | İki eklemeli göçle operatör oturumunu, paketi, notu, sipariş durumunu ve gönderim niyetini sakla. |
| `S/Domain/StockMovement.cs:7–19,55–69`, `S/Services/Stock/StockLedgerReconciler.cs:13–22,46–94`, `StockLedgerWriter.cs:21–132` ve `+StockCancellationPolicy.cs` · G11–17 | Tek hedef hesapla, eski bağları tamamla, fiziksel olayı güvenle sırala. |
| `A/Services/Sales/SalesEditRouter.cs:208–219`, `H/Sales/OrderUnitMerge.cs:98–167`, `S/Controllers/Licenses/LicensesSessionsSyncController.cs:516–524,934–949`, `A/Services/Sync/SessionOrderSyncService.cs:447–474,492–566`, `S/Controllers/Licenses/LicensesWpfStockPullController.cs:64,107–111` · G18–21 | İptal uyarısını, işlenmiş satırı ve stok imlecini koru. v1 ret yanıtıyla yerel toplamı düzelt. |
| `S/Controllers/Panel/PanelSearchController.cs:64–97`, `+S/Controllers/Panel/PanelReturnsController.cs`, `+S/Services/Returns/ReturnQueries.cs`, `+ReturnEligibility.cs` · G22–23, G27, G29 | Müşteriyi bul, adayları doğrula, notları listele, elle kapat ve kayıt sonucunu okut. |
| `+S/Services/Returns/ReturnBalanceWriter.cs`, `+PendingExchangeService.cs`, `+ReturnService.cs`, `S/Controllers/Panel/PanelStockController.cs:46,73–92` · G24–28 | Paketle birlikte alacağı ve notu kaydet. Açık not sayısını yalnız panel stok yanıtına ekle. |
| `+S/Services/Returns/ReturnNotificationJob.cs`, `S/Services/WhatsApp/WhatsAppMessagingService.cs:150–179`, `S/Program.cs:452–477,1066–1072` · G30 | Bildirimi sahiplen, yalnız doğrulanan hattan gönder. |
| `+P/api/returns.ts`, `+P/screens/IadeGeldiScreen.tsx`, `+P/components/returns/ReturnLines.tsx`, `+ReturnResult.tsx`, `+PendingExchanges.tsx`, `P/router.tsx:87–109`, `P/lib/nav.ts:42–58`, `P/lib/stockReason.ts:5–14` · G31–37 | Müşteri, satırlar, hasar, iade, mesaj ve bekleyen değişimleri aynı ekranda sun. Kayıt anında hazırlanan metni göster. |
| `P/api/stock.ts:9–13,56–75`, `P/components/stock/StockList.tsx:17–37`, `StockEntryForm.tsx:15–38`, `P/screens/StokUrunScreen.tsx:35–53,130–150` · G36 | Varyantta açık not sayısını ve listede ürün toplamını göster. |
| `+S/Tools/EnableOrderReturns.cs` ve `+T/Tools/ReturnRollbackRelationalTests.cs` · G38 | İlk dağıtımda eski davranışı koru, uyumlu sürüme dönüşü kanıtla. |

Tabloda ve görevlerde dizinsiz dosya bir öncekinin dizinindedir. Her görevde test dosyaları ve ek değişiklik yerleri ayrıca yazılıdır. Yeni sunucu servislerini kullanıldıkları görevde `S/Program.cs:253,439` örneğiyle kapsam başına kaydet. Saf hesaplar kayıt gerektirmez.

## Uygulama kararları

- **İptal ve teslim.** İlk tur kararı §3.5'in iptal sınırını güncelliyor. Ödenmiş ve kargolanmış satış da iptal edilebilir. Çalışana G18 uyarısını göster. Stok için aynı lisansın dosyasında `Status == ShipmentStatus.Shipped` aranır (`S/Domain/Shipment.cs:12–21,35,51`). İlk kabulde kararı sakla. Geçmiş iptaller için toplu düzeltme yapma. İptal satış katkısını zaten sıfırlar (`H/Sales/LabelRules.cs:89–90`). Fiziksel dönüşte alacak 0 ₺ kalır. Sağlam ürün stokta net 0, hasarlı ürün tek fireyle net −1 olmalıdır. Önceden yazılmış +1'i G11 hesaba katar. İade kendisi hiçbir siparişi iptal etmez.
- **Tek iade.** Sipariş bir adettir. Sipariş üzerinde iade türünü ve paket bağını sakla. Boş bağ ve `SyncVersion` üzerinden koşullu güncelleme farklı paketler arasındaki yarışı önler. Bir çakışma tüm paketi geri alır. Aynı lisans ve paket kimliği ikinci kez yazılamaz. Sonucu kaybolan istek mevcut kaydı okur.
- **Ücret ve hasar.** `ReturnPricing.Calculate` için ortak türler ve tutarlar G07'de, ödeme kanıtı G08'de belirlenir. “Hata bizden mi?” paket başına bir kez, “Para iade edilsin mi?” her Hasarlı satır için ayrı sorulur. Hayır yalnız fire, Evet normal iade kuralıdır. İptal her iki yanıta da üstün gelir. Lisans ayarından gelen düzenlenebilir dönüş ücreti hak edilen toplamdan bir kez düşer. Hata bizdeyse kesinti yoktur. Değişim de yalnız aynı iade alacağını üretir. Para gönderimi ve bakiye kartı bugünkü gibi çalışır.
- **Arama ve bildirim.** Mevcut müşteri arama koşulunu kullan. Stok rolüne yalnız ekranın gerektirdiği alanları aç. G09 değişim metni sahibin verdiği metindir. Diğer iki metni onaya sun. Lisans hattı veya onaylı şablon yokken kopyalanabilir metin göster.

### Değişim notu ve stok gösterimi

Her değişim satırı için müşteri, istenen varyant, kaynak satır, paket ve durum saklanır. Panelde **ayrılmış: N** o varyantın açık not sayısıdır. Bu sayı stok hareketi, satış engeli veya sayım girdisi oluşturmaz. Sahip satışı yazmış, notu henüz kapatmamış olabilir. Aynı ürünü bu aralıkta iki kez düşmüş göstermemek için ayrıca satılabilir bakiye hesaplama. Masaüstü kartı ve ortak stok hesabı değişmez (`S/Services/Stock/StockBalanceService.cs:22–39`).

| Örnek işlem | Dönen beden | İstenen bedenin defter bakiyesi | Panelde açık not |
| --- | ---: | ---: | ---: |
| Başlangıç | — | 5 | 0 |
| 1000 ₺ değişim kaydı, 150 ₺ dönüş kesintisi, +850 ₺ alacak | +1 | 5 | 1 |
| Sahip sonraki yayında olağan etiketi yazar | 0 | 4 | 1 |
| Sahip panelde “Gönderildi” seçer | 0 | 4 | 0 |
| Ayrı örnekte satıştan önce “İptal” seçilir | 0 | 5 | 0 |

“Gönderildi” ve “İptal” elle verilen son kararlardır. Satış yazımı notu aramaz, not kapatma satış aramaz. İki karar da defteri, ilk iade alacağını ve paketin mesajını değiştirmez. Kaydet anında metin ve şablon parametreleri sabitlenir. Gönderim ve kopya aynı içeriği kullanır.

## Görevler

Komutlar ve commit'ler gelecekteki uygulayıcı içindir. Her kırmızı adımda önce adı verilen testi ekle, beklenen davranışın eksikliği yüzünden kırıldığını doğrula. Yeni bir imza gerekiyorsa önce derlenebilen en küçük bildirimi ekle. Yeşilde aynı seçimi ve belirtilen komşu testleri çalıştır. Her commit yalnız o görevin dosyalarını içerir. Panel commit'leri yalnız OrderDeck-Mobile deposunda yapılır.

| Kısa gösterim | Çalıştırılacak komut |
| --- | --- |
| `S(Sınıf)` | LiveDeck kökünde `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~Sınıf"` |
| `W(Sınıf)` | Windows'ta LiveDeck kökünde `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~Sınıf"` |
| `P(dosya)` | OrderDeck-Mobile `apps/panel` içinde `npx --no-install vitest run src/dosya` |

Virgülle ayrılan her sınıf veya dosya için komutu ayrı çalıştır. `SQL` işaretli testlerde Docker, `[Collection(SqlServerCollection.Name)]` ve `[Trait("Category", "Testcontainers")]` kullan. `T/TestHelpers/SqlServerContainerFixture.cs:178,371–375` ve `T/TestHelpers/RelationalApiFactory.cs:14–18` gerçek veritabanı ve HTTP sunucusu sağlar. InMemory yalnız kural ve HTTP biçimi testleri içindir. Test verisini koşumda üret. Parola, oturum değeri, telefon ve müşteri verisini test kaynaklarına veya günlüklere koyma.

### G01 · Yerel yedeğe ürün bağını geçir — 1,5 saat

**Dosyalar** — `C/Sales/LabelService.cs:43–47,69–72,509–536,589–619`, `U/Sales/LabelServiceBackupTests.cs:49,111`. Bağ alanları `C/Sales/Label.cs:62–66`, bekleyenler `C/Storage/Repositories/LabelRepository.cs:944–960`.

**Arayüzler** — **Tüketir** `Label LabelService.Add(string sessionId, ChatMessage message, decimal price, string? code, bool isBackupPromoted = false, string? parentLabelId = null, bool isTentativeBackup = false, string? productId = null, string? productVariantId = null)`. **Üretir** `Label LabelService.AddBackup(string parentLabelId, string platform, string username, string displayName, string? messageText, decimal? priceOverride = null, string? codeOverride = null)` ve `Label LabelService.ConfirmBackup(string backupLabelId, decimal? newPrice = null)` aynı imzayla çalışır.

- [ ] `AddBackup_OnaydaAyniVaryantBirDefaDuser` yaz. Kaydedip tekrar oku. Fiyat/kod değişse bile iki kimlik eşit, adayın etkisi 0, asıl iptal ve iki onay sonunda bekleyen net −1 olsun. Bağsız asıl bağsız kalsın.
- [ ] `W(LabelServiceBackupTests)` çalıştır, yedeğin kimlikleri boşken kırmızıyı gör.
- [ ] `LabelService.AddBackup` içindeki `Add` çağrısına asıl satırın iki kimliğini geçir. Kodla yeniden ürün arama. Mevcut `SyncOrderItem SessionOrderSyncService.ToSyncOrderItem(LabelPushRow l)` bu alanları taşır (`A/Services/Sync/SessionOrderSyncService.cs:616–641`).
- [ ] `W(LabelServiceBackupTests, LabelRepositoryPendingStockTests)` yeşil olsun (`U/Storage/LabelRepositoryPendingStockTests.cs:16`). `IReadOnlyList<PendingStockDelta> LabelRepository.GetPendingStockDeltas(string productId)` bir bekleyen adet döndürsün.
- [ ] LiveDeck'te commit et · `fix(core): yerel yedeğe ürün ve varyantı aktar`.

### G02 · Sunucuda gerçek yedek zincirini düzelt — 2 saat

**Dosyalar** — `S/Services/Sync/Commands/AddBackupCommandHandler.cs:13–25,58–67,154–195`, `T/Controllers/Licenses/SalesLabelCommandsTests.cs:44–52,105–115`, `T/Controllers/Licenses/SalesBackupCommandsTests.cs:26–52`, `T/Controllers/Licenses/SalesCommandTestKit.cs:194–233,253–258,298–321`.

**Arayüzler** — **Tüketir** `Task<IReadOnlyDictionary<Guid, Order>> SalesCommandScope.LoadOrdersAsync(IReadOnlyCollection<Guid> orderIds, CancellationToken ct)` ve `void SalesCommandScope.AddOrder(Order order, params OrderUnit[] units)` (`S/Services/Sync/Commands/SalesCommandScope.cs:62–69,560–573`). **Üretir** `Task<SalesCommandOutcome> AddBackupCommandHandler.Command.ExecuteAsync(SalesCommandScope scope, CancellationToken ct)`. Mevcut `POST /api/v1/licenses/{licenseId:guid}/sales/commands` ve `Task<IActionResult> LicensesSalesCommandsController.Post(Guid licenseId, SalesCommandRequest request, CancellationToken ct)` korunur (`S/Controllers/Licenses/LicensesSalesCommandsController.cs:18–37`).

- [ ] `AddBackup_Iptal_ConfirmBackup_AyniVaryantNetEksiBir` yaz. `Task SalesCommandTestKit.SeedSaleMovementAsync(Order order)` hazırlığında varyantı da yaz. Önceden bağlı yedek oluşturmadan gerçek `add-backup`, asıl iptali ve `confirm-backup` komutlarını gönder. Satış −1, aday 0, iptal +1, onay −1, tekrar 0 bekle.
- [ ] `S(SalesBackupCommandsTests, SalesLabelCommandsTests)` çalıştır. Bağlı asılda iki boş kimlik bekleyen eski iddiayı düzelt, kırmızıyı doğrula.
- [ ] `ExecuteAsync` içinde iki alanı yüklenmiş asıldan kopyala, tersini söyleyen açıklamayı düzelt. İstek gövdesini ve aday bayrağını kaldıran `S/Services/Sync/Commands/ConfirmBackupCommandHandler.cs:70–103` yolunu koru.
- [ ] `S(SalesBackupCommandsTests, SalesLabelCommandsTests)` çalıştır. Bağsız ürün ve tekrar dahil yeşili gör.
- [ ] LiveDeck'te commit et · `fix(sync): onaylanan yedeği asıl stoktan düş`.

### G03 · Uzak yedeği masaüstü akışında doğrula — 1 saat

**Dosyalar** — `U/Sync/FakeSalesServer.cs:2822–2865,3743–3747`, `U/Sync/SalesEditTestBed.cs:183–203`, `U/App/MainShellBackupRoutingTests.cs:40–45,55–94`, `A/Services/Sales/SalesEditRouter.cs:1040–1095`.

**Arayüzler** — **Tüketir** `Task<SalesBackupResult> SalesEditRouter.AddBackupAsync(SalesBackupRequest request, SalesCommandIntent? resend = null, CancellationToken ct = default)`. **Üretir** testte `Task<(Guid Session, Guid Customer, Guid Order)> SalesEditTestBed.RemoteLabelAsync(decimal price = 150m, bool printed = true, Guid? productId = null, Guid? productVariantId = null)`.

- [ ] `UzakYedek_BagSunucudanIner` yaz. Gövdede ürün ve varyant bulunmasın. Sunucu yanıtı ve yerel etiket asılla aynı iki kimliği taşısın. Eski boş bağ iddiasını bağsız örneğe taşı.
- [ ] `W(MainShellBackupRoutingTests)` çalıştır ve boş bağla kırmızıyı gör.
- [ ] `RemoteLabelAsync` ve `SalesEditTestBed.RemoteOrder` hazırlığından iki alanı geçir. İkinci imzanın sonuna da `Guid? productId = null, Guid? productVariantId = null` ekle. `bool FakeSalesServer.AddBackup(Guid licenseId, Guid replicaId, ParsedCommand command, DateTimeOffset now, out string resultJson, out HttpResponseMessage? rejected)` içinde G02 gibi asıldan al. Yönlendiricide yalnız eski açıklamayı düzelt.
- [ ] `W(MainShellBackupRoutingTests, LabelServiceBackupTests)` yeşil olsun.
- [ ] LiveDeck'te commit et · `test(wpf): yedek bağını satış akışından doğrula`.

### G04 · Operatör yenilemesini ayrı sakla ve döndür — 3 saat

**Dosyalar** — `+S/Domain/OperatorRefreshToken.cs`, `+S/Services/Auth/OperatorRefreshTokenService.cs`, `S/Data/LicenseDbContext.cs:446–464,620–631`, `S/Program.cs:253`, `+T/Controllers/Auth/OperatorRefreshConcurrencyTests.cs`. Göç `+S/Data/Migrations/<zaman>_OperatorRefresh.cs`, eş `.Designer.cs` ve `S/Data/Migrations/LicenseDbContextModelSnapshot.cs:14`. Zamanı EF üretir.

**Arayüzler** — **Tüketir** `OperatorUser` (`S/Domain/OperatorUser.cs:14–34`), `JwtOptions.RefreshTokenLifetimeDays` (`S/Services/Auth/JwtOptions.cs:9–12`). **Üretir** yeni `OperatorGrant(OperatorUser Operator, string Raw, DateTimeOffset ExpiresAt)` ile `OperatorRefreshTokenService` üzerinde `Task<OperatorGrant> IssueAsync(OperatorUser op, CancellationToken ct)`, `Task<OperatorGrant?> RotateAsync(string raw, CancellationToken ct)` ve `Task RevokeAsync(Guid operatorId, string raw, CancellationToken ct)`.

- [ ] SQL `AyniYenileme_TekKazanan` ve `SilinenOperator_Yenileyemez` yaz. Ayrı bağlamlarda tek kazanan, eski değerle tekrar ret, süresi geçmiş veya çıkış yapılmış oturumda ret, sahip tablosunda değişiklik yok. Örnek `T/Controllers/Auth/RefreshTokenConcurrencyTests.cs:29–69`.
- [ ] `S(OperatorRefreshConcurrencyTests)` çalıştır, ikinci tüketim önlenmeden kırmızıyı gör.
- [ ] Ayrı tabloya yalnız özet, benzersiz indeks, operatör dış anahtarı, üretim, bitiş ve iptal zamanlarını ekle. Operatör silinince alt kayıtları temizle (`S/Controllers/Panel/PanelOperatorsController.cs:125–141`). İptal damgasını eşzamanlılık denetimine al. Tek işlemde geçerli operatör ve lisansı yeniden oku, eskiyi tüket, yenisini üret. Sahip servisi müşteri kimliği üretir (`S/Services/Auth/RefreshTokenService.cs:45–65,73–149,190–202`), operatöre kullanma.
- [ ] `S(OperatorRefreshConcurrencyTests, RefreshTokenConcurrencyTests)` yeşil olsun. Göçte yalnız ekleme bulunduğunu denetle.
- [ ] LiveDeck'te commit et · `feat(auth): operatör yenileme oturumlarını ayır`.

### G05 · Operatör giriş, yenileme ve çıkış uçlarını bağla — 2 saat

**Dosyalar** — `S/Controllers/Auth/AuthController.cs:13,94,130–207`, `T/Auth/OperatorLoginTests.cs:79–130`, `T/Auth/StockStaffScopeTests.cs:224–248`.

**Arayüzler** — **Tüketir** G04 ve `(string Token, DateTimeOffset ExpiresAt) JwtTokenService.IssueOperatorToken(Guid operatorId, Guid tenantCustomerId, string email, string role)` (`S/Services/Auth/JwtTokenService.cs:40–54`). **Üretir** `AuthController` içinde mevcut `Task<IActionResult> OperatorLogin(LoginRequest req, CancellationToken ct)`, yeni `Task<IActionResult> OperatorRefresh(RefreshRequest req, CancellationToken ct)` ve `Task<IActionResult> OperatorLogout(LogoutRequest req, CancellationToken ct)`. `POST /api/v1/auth/` altındaki yollar sırasıyla `operator-login`, `operator-refresh`, `operator-logout`.

- [ ] `StockStaff_OnBesDakikaSonraAyniYetkiyleYenilenir` yaz. Giriş ve yenileme yanıtında iki süre, yenilemede yeni değer ve güncel rol bekle. Eski değerle, iptal edilmiş lisansla, silinmiş operatörle ve sahip uçlarıyla çapraz denemede ret bekle. Çıkış başka operatörün kaydını etkileyemesin.
- [ ] `S(OperatorLoginTests)` çalıştır, giriş yanıtının eksik alanlarıyla kırmızıyı gör.
- [ ] `OperatorLoginResponse(string Token, DateTimeOffset ExpiresAt, Guid OperatorId, Guid TenantCustomerId, string Email, string Name, string Role, string RefreshToken, DateTimeOffset RefreshExpiresAt)` döndür. Erişim 15 dk kalsın. Yenileme için mevcut 30 günlük varsayılanı kullan. İlk girişteki `sub`, `tcid`, `principal`, `op` ve `oprole` anlamlarını koru (`S/Services/Auth/TenantClaims.cs:15–32`). Yenilemede `auth-refresh` sınırını, geçersiz istekte 401'i, çıkışta oturumun operatör kimliğini ve stok rolü iznini kullan. Sahip girişini koru.
- [ ] `S(OperatorLoginTests, StockStaffScopeTests, StockStaffEndpointInventoryTests)` yeşil olsun. Çıkışta `[AllowStockStaff]` ve operatör kontrolünü birlikte kullan. Panel envanteri yalnız panel ad alanını tarar (`T/Auth/StockStaffEndpointInventoryTests.cs:87–101`).
- [ ] LiveDeck'te commit et · `feat(auth): operatör oturumunu rolünü koruyarak yenile`.

### G06 · Panelde 15 dakika dolunca çalışmayı sürdür — 3 saat

**Dosyalar** — `P/screens/LoginScreen.tsx:8–16,65–78`, `P/auth/store.ts:4–21,31–53,89–159,172–182,208,233–257`, `P/screens/LoginScreen.integration.test.tsx:97–110`, `P/auth/store.test.ts:127–213`, `P/auth/session.integration.test.tsx:230–255,462–490`, `P/api/refreshSession.test.ts:221–235,288–309`.

**Arayüzler** — **Tüketir** G05, `OperatorLoginRespDto` sonuna isteğe bağlı `refreshToken?: string`, `refreshExpiresAt?: string` ve `AuthState.requestSession(): PanelRequestSession` (tanım `P/auth/store.ts:11–20,233–257`, çağrı `P/api/client.ts:6–8`). **Üretir** `requestRefresh(token: AuthToken): Promise<AuthToken | "rejected" | "unreachable">`, `AuthState.hydrate(): Promise<void>` ve `AuthState.logout(): Promise<void>`.

- [ ] `Operator_16Dakikada_Iki401_TekYenileme` ve `Operator_SogukAcilis_HesapDegisirseYazmaz` yaz. Saat ilerleyince iki çağrı tek yenilemeyle birer kez dönsün. Web ve yerel depoda iki yeni değer saklansın. Eski sunucunun eksik çifti yeniden giriş istesin. Geçici ağ hatası oturumu silmesin.
- [ ] `P(auth/session.integration.test.tsx, api/refreshSession.test.ts)` çalıştır, operatörün koşulsuz çıkışıyla kırmızıyı gör.
- [ ] Girişte çifti sakla. `renew` içindeki operatör engelini kaldır. Tam çifti olan operatörü ayrı HTTP çağrısıyla G05'e yönlendir. `operatorId` ve `tenantCustomerId` eşleşmesini, yenilenen rolü ve hesap neslini kontrol et. Eksik çifti ya da karışmış sahip kaydını kullanma. Geç kalan yanıt çıkışı geri almasın. Çıkışta geçerli oturumu sunucuda iptal etmeyi dene, yerel temizliği ağ hatasına bağlama. `operatorBankClient` yolunu koru.
- [ ] Aynı ikiliyle `P(auth/store.test.ts, screens/LoginScreen.integration.test.tsx)` yeşil olsun. Sahip ve eski operatör örneklerini koru.
- [ ] OrderDeck-Mobile'da ayrı commit et · `fix(panel): operatör oturumunu otomatik yenile`.

### G07 · Tek paket için iade alacağını hesapla — 1,5 saat

**Dosyalar** — `+S/Domain/ReturnKind.cs`, `+S/Services/Returns/ReturnContracts.cs`, `+ReturnPricing.cs`, `+T/Services/Returns/ReturnPricingTests.cs`. Dayanaklar `S/Services/Sync/PaymentRequests/PaymentRequestRules.cs:21,149–151` ve `S/Controllers/Panel/PanelCustomerBalanceController.cs:121–181`.

**Arayüzler** — **Tüketir** `bool PaymentRequestRules.IsMoney(decimal? value)`, yeni `PricedReturnLine(ReturnKind Kind, bool Cancelled, bool? RefundDamaged, decimal EligibleAmount)`. **Üretir** `ReturnTotals ReturnPricing.Calculate(IReadOnlyList<PricedReturnLine> lines, bool ourFault, decimal? fee)` ve `ReturnTotals(decimal Original, decimal ReturnFee, decimal Credit)`. JSON'da `ReturnKind` yalnız `Refund, Exchange, Damaged` metinlerinden biridir.

- [ ] `IadeVeNot_AyniAlacak_TekKargo` ve `Hasar_ParaYaniti_IptalOncelikli` yaz. İade, değişim ve Hasarlı Evet için 1000 ₺ üründe Hayır ile 150 ₺ kesinti ve 850 ₺ alacak, Evet ile 0 ₺ kesinti ve 1000 ₺ alacak bekle. İki hak sahibi satırda 2000 − 150 = 1850 ₺ olsun. İptalli + normal pakette 850 ₺, yalnız iptalli veya Hasarlı Hayır için 0 ₺ bekle.
- [ ] `S(ReturnPricingTests)` çalıştır, ikinci kargo kesintisi veya iptalli satıra alacakla kırmızıyı gör.
- [ ] `Calculate` yalnız iptalsiz ve ödemesi kanıtlı satırları toplasın. Hasarlı yalnız para yanıtı Evet ise katılır. Eksik hasar yanıtını reddet. Hata bizdeyse veya matrah 0 ise ücret 0. Diğer durumda düzenlenebilir tek dönüş ücretini bekle. Pozitif matraha eşit veya daha yüksek kesintiyi reddet. Tutarları `decimal` ile hesapla. Girdi, toplam ve sonuç `decimal(18,2)` sınırında olmalı. Kuruş altını yuvarlama.
- [ ] `S(ReturnPricingTests)` yeşil olsun. 0,01 ₺ ürün ve sıfır ücret geçerli, negatif değer, 0,005 ₺ ve toplam taşması geçersiz. Ücret 100 ₺ yapılınca alacak 900 ₺. Bedeni değiştirmek tutarı değiştirmesin.
- [ ] LiveDeck'te commit et · `feat(returns): paket başına tek iade alacağı hesapla`.

### G08 · Ödeme kanıtını ve düzeltilmiş fiyatı siparişten çöz — 2,5 saat

**Dosyalar** — `+S/Services/Returns/ReturnPaymentEvidence.cs`, `+T/Services/Returns/ReturnPaymentEvidenceTests.cs`. `S/Domain/Order.cs:33,37–48,105–123`, `S/Domain/PaymentRequestRecord.cs:74–92,120–132`, `S/Domain/PaymentRequestRecordOrder.cs:12–22`, `S/Domain/PaymentExpectationAllocation.cs:5–22,32–45`, `S/Domain/PaymentShipmentStep.cs:84–96,132–160`, `S/Domain/Payment.cs:3–7,54–62`.

**Arayüzler** — **Tüketir** `decimal? LabelRules.PaidPriceOnCorrection(decimal? paidPrice, decimal priceBefore, bool linkedToShipment, bool paidFromBalance)` (`H/Sales/LabelRules.cs:93–103`) ve `S/Services/Bank/Shipping/ShippingStepBinding.cs:47–54` onay fiyatı. **Üretir** `Task<IReadOnlyDictionary<Guid, ReturnPayment>> ReturnPaymentEvidence.ReadAsync(Guid licenseId, IReadOnlyList<Order> orders, CancellationToken ct)`, `ReturnPayment(bool Paid, decimal EligibleAmount)`.

- [ ] `OdendiBin_DuzeltmeKanitsizArtmaz`, `Baglantisiz_IkisiDe200_SiparisTahminEdilmez` ve `Iptalli_Odenmemis_OncedenIadeEdilmis` yaz. 1000 → 1200 ₺ artışta +200 doğrulanmadan net 850, doğrulanınca 1050. 1000 → 800 ₺ düşüşte aynı müşterinin iki ayrı ürünü için kartta iki bağlantısız 200 ₺ iade bulunsun. Hiçbiri satışla kendiliğinden eşleşmesin. Kanıtlanan ödeme 1000 ₺ ise hesap 850 ₺ kalsın. Ödenmemiş, iptalli ve tamamen iade edilmişte alacak 0.
- [ ] `S(ReturnPaymentEvidenceTests)` çalıştır, yalnız güncel fiyat kullanıldığında kırmızıyı gör.
- [ ] İlgili lisans ve siparişin ödeme kanıtını aşağıdaki sırayla oku. Gerçekten ödenmiş ürün tutarına yalnız sonradan doğrulanan, henüz fiyata girmemiş farkı ekle. İptalli satırın ödeme geçmişi olsa da tutarını sıfırla. Önceki fiziksel iade bağı olan satır ikinci pakete giremez. Yeni satışta katalog fiyatı değişse bile eski ödemeyi değiştirme.
- [ ] `S(ReturnPaymentEvidenceTests, PaymentExpectationMathTests)` yeşil olsun. Geri alınan tahsis, ikinci talep, yalnız ücret, başka siparişin ödemesi ve kanıtsız `PaidPrice` ek alacak yaratmasın.
- [ ] LiveDeck'te commit et · `feat(returns): tahsil edilen tutarı sipariş bazında doğrula`.

**Ödeme kanıtı** — İptal izni bu okumanın sonucuna bağlı değildir. `PaidPrice` tek başına ödeme kanıtı değildir. Kanıt yoksa `Paid = false` ve `EligibleAmount = 0` döndür.

1. Masaüstündeki mevcut ölçüt kargo bağı veya etiketi kapsayan son tam bakiye ödemesidir (`A/ViewModels/PrintedLabelsViewModel.cs:357–367`, `A/Services/PriceCorrection/CorrectedPaymentRequests.cs:170–178,226–233`). Sunucuda aynı lisans ve müşterinin geçerli dosyasını, ayrıca siparişe `PaymentRequestRecordOrder.OrderId` ile bağlı son kesin `Delivered` kaydını ve `FullyFromBalance` değerini denetle (`S/Domain/PaymentRequestState.cs:9–22`). Salt istek, fiyat veya kargo tarihi tahsilat değildir.
2. Banka kaydı varsa ilgili `PaymentShipmentStepOrder` dışlanmamış, bağ ve damga güncel, ödeme `Approved` olmalı. Onay fiyatını, yoksa doğrulanmış ödemedeki ilk `PaidPrice` değerini, o da yoksa istek anındaki `PriceAtRequest` değerini esas al. Eski dekont akışında ürün bazında başka kayıt yoksa, mevcut sistemin ödeme onayı saydığı kargo bağıyla `PaidPrice ?? Price` kullan. Açıkça reddedilmiş veya geri alınmış ödemeyi bu yolla canlandırma.
3. Tutar farkında `ExpectationId` üzerinden yalnız geri alınmamış `Payment` ve `OffBank` tahsislerini, sipariş kapsamını ve kullanılan bakiyeyi bir kez say. `Waived` ve `Cancelled` tahsilat sayılmaz (`S/Services/Bank/Expectations/PaymentExpectationMath.cs:125–145`). Çok ürünlü belirsiz farkı her satıra dağıtma. Ürünle eşlenemeyen farkı otomatik ekleme. Karttaki serbest tutarlı elle iadeyi isim veya tutardan siparişe bağlama. `S/Controllers/Panel/PanelCustomerBalanceController.cs:121–140,150–176` sipariş kimliği almaz. `S/Domain/CustomerBalanceTransaction.cs:35–66` iade için satış kapsamı tutmaz. Düzeltilmiş fiyat da farkın geri ödendiğini kanıtlamaz. Bağlantısız geçmiş hareketleri otomatik saptama veya fiyat farkı muhasebesi ekleme. Bilinen eski elle ödeme varsa kaydetmeden kart geçmişini sahibiyle karşılaştır, aynı tutarı ikinci kez vermeme uyarısını göster.

### G09 · Mesajda gerçekleşen alacağı ve bakiyeyi ayır — 1 saat

**Dosyalar** — `+S/Services/Returns/ReturnMessage.cs`, `+T/Services/Returns/ReturnMessageTests.cs`, `S/Services/WhatsApp/IWhatsAppSender.cs:30`, `S/Domain/WhatsAppAccount.cs:13–22,41`.

**Arayüzler** — **Tüketir** G07 ve `WhatsAppTemplate(string Name, string LanguageCode, IReadOnlyList<string> BodyParams)`. **Üretir** `ReturnMessageDraft ReturnMessage.Build(ReturnTotals totals, bool containsExchange, decimal balanceAtSave)`, `ReturnMessageDraft(string Text, WhatsAppTemplate Template)`, `ReturnSender(Guid AccountId, string WabaId, string PhoneNumberId)` ve `CopyOnly, Pending, Claimed, Sending, Sent, Unknown` durumları.

- [ ] `Bakiye_Ekleme_Toplam` yaz. Başlangıç 0, alacak 850 ₺ ve değişim seçilen pakette tam olarak “İadeniz alındı. Bakiyeniz 850 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.” bekle. Önceki bakiye 200 ₺ ise mesaj 1050 ₺ desin. Bir iade ve bir değişimde başlangıç 0 ise 1850 ₺, hata bizde olan tek değişimde 1000 ₺ olsun.
- [ ] `S(ReturnMessageTests)` çalıştır, alacağı toplam sanan metinle kırmızıyı gör.
- [ ] `Build` için işlem türünü paketin satırlarından al. Değişim varsa kayıt anında alacak eklenmiş kart toplamını kullan. Diğer paketlerde pozitif iadede eklenen alacağı, sıfırda yalnız teslim bilgisini kullan. Notun durumunu okuma. Şablon ile kopyayı aynı Türkçe tutar biçiminden üret.
- [ ] `S(ReturnMessageTests)` yeşil olsun. İptalli teslim, hasarlı, karışık paket, kuruş, eksi bakiye ve birden çok notta da tek metin bekle.
- [ ] LiveDeck'te commit et · `feat(returns): mesajı kayıt anındaki bakiyeyle hazırla`.

| Önerilen ad | Metin | Sahip kararı |
| --- | --- | --- |
| `degisim_bekliyor` | İadeniz alındı. Bakiyeniz {{1}} ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek. | Üçüncü turda verildi |
| `iade_alindi` | İadeniz alındı. Bakiyenize {{1}} ₺ eklendi. | Onaylandı (16.12) |
| `iade_hasarli` | İadeniz teslim alındı. Ürün hasarlı geldiği için iade tutarı yatırılmadı. | Onaylandı (16.12) |

**Sahip kararı (16.12):** Ödenmeyen ürün kargoya çıkmadığı için "kargodan sonra iptal edilmiş, alacaksız dönüş" nadirdir; bu durumda **otomatik mesaj gönderilmez**, ekran yalnız stok ve fireyi işler. `iade_teslim` şablonu kaldırıldı; alacaksız tek mesaj hasarlı-iade-yok durumu içindir (`iade_hasarli`).

Otomatik gönderimde üçü için de Meta onayı gerekir.

### G10 · İade paketini ve bekleyen notu eklemeli göçle sakla — 2,5 saat

**Dosyalar** — `S/Domain/Order.cs:20–41,60–68,95,107,123–142`, `S/Domain/License.cs:46–53`, `+S/Domain/ReturnBatch.cs`, `+S/Domain/PendingExchange.cs`, `S/Data/LicenseDbContext.cs:113,551–591,1108–1139`, `+S/Data/Migrations/<zaman>_OrderReturns.cs`, eş `.Designer.cs`, model görüntüsü (G04), `+T/Data/OrderReturnsMigrationTests.cs`. Örnek `T/Data/SalesSyncS2MigrationTests.cs:23–29,101–132,168`.

**Arayüzler** — **Tüketir** G07–09, `Order.SyncVersion` ve `Order.ShipmentId`. **Üretir** `DbSet<ReturnBatch> LicenseDbContext.ReturnBatches`, `DbSet<PendingExchange> LicenseDbContext.PendingExchanges`, `PendingExchangeStatus` (`Open, Dispatched, Cancelled`), `DateTimeOffset? License.StockCancellationEnabledAt`. `Order` için `StockCancellation? StockCancellation` (`BeforeShipment, AfterShipment, AwaitingLink, AwaitingShipment`), `Guid? ReturnBatchId`, `ReturnKind? ReturnedAs`, `bool? RefundDamaged` ve `decimal? ReturnEligibleAmount`.

- [ ] SQL `EskiSemaYazari_GenisimdenSonraCalisir` ve `Not_TekKaynak_AyniVaryantIkiSatir` yaz. `S/Data/Migrations/20261214192511_BankManualShipmentBW1.cs:8–16` düzeyinde iptalli satış ve hareket oluştur. G04 ve bu göçten sonra eski kolonlarla ekle ve güncelle. Net, zaman ve sürüm korunmalı. Aynı lisans ve paket iki kez, aynı kaynak sipariş için iki not yazılamasın. Ayrı iki siparişin aynı varyanta ait iki notu geçerli olsun. Not eklenince defter satırı oluşmasın.
- [ ] `S(OrderReturnsMigrationTests)` çalıştır, eksik tablo ve tekilliklerle kırmızıyı gör.
- [ ] Aşağıdaki modeli boş bırakılabilir ek alanlar ve yeni tablolarla kur. G04'te `OperatorRefresh`, burada `OrderReturns` adıyla ayrı ayrı `dotnet ef migrations add <ad> --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations` ile üret. Eski satırları doldurma. Lisans damgası boşken mevcut iptal kuralı sürsün, yeni paket yazılmasın.
- [ ] `S(OrderReturnsMigrationTests, SalesSyncS2MigrationTests)` yeşil olsun. Eski görüntüyle okuma ve yazma çalışsın. Başka lisansın kaynağı, hareketi veya notu bağlanamasın.
- [ ] LiveDeck'te commit et · `feat(db): iade paketi ve bekleyen değişim bağlarını ekle`.

- `ReturnBatch` anahtarı `(LicenseId, Id)`. Asıl müşteri (`Guid WpfCustomerId`), operatör (`Guid? OperatorId`), kayıt zamanı (`DateTimeOffset CreatedAt`), hata yanıtı, ücret, ayar sürümü, G07 toplamları ve varsa lisans içinde tekil `Guid? CreditTransactionId` saklanır. G09'un kayıt anındaki sabit metni, şablon adı, dil ve sıralı parametreleri, beklenen hesap, WABA ve hat, durum, sahiplenme kimliği ve süresi, gönderim başlangıcı, ileti kimliği ve eşzamanlılık sürümü eklenir. Tutarlar `decimal(18,2)`. Siparişte `ReturnBatchId` eşzamanlılık alanıdır.
- `PendingExchange` anahtarı `(LicenseId, Id)`. `Guid BatchId, SourceOrderId, WpfCustomerId, ProductId, ProductVariantId`, beden ve rengin kayıt anındaki metni, `DateTimeOffset CreatedAt`, `PendingExchangeStatus Status`, `DateTimeOffset? ClosedAt` ve `Guid? ClosedByOperatorId` sakla. Başlangıçta `Open`. `Status` eşzamanlılık alanı olsun. `(LicenseId, SourceOrderId)` benzersiz olsun. Açık satırlar için lisans altında `(CreatedAt, Id)` ile sayfalamayı ve `(ProductId, ProductVariantId)` ile gruplamayı destekle. Yeni yabancı anahtarlarda lisans sınırını ve `NoAction` kuralını koru. Notu sonraki bir siparişe veya stok hareketine bağlama.

### G11 · İptal, iade ve fire hedefini tek yerde hesapla — 2 saat

**Dosyalar** — `S/Services/Stock/StockLedgerReconciler.cs:6–22,46–68,74–94`, `S/Domain/StockMovement.cs:7–19,55–69`, `T/Services/Stock/StockLedgerReconcilerTests.cs:56–98,146–157`.

**Arayüzler** — **Tüketir** `LedgerOrderState(Guid OrderId, Guid? ProductId, Guid? ProductVariantId, bool IsShippingFee, bool IsCancelled, bool IsTentativeBackup, StockCancellation? Cancellation = null, ReturnKind? ReturnedAs = null, bool HasWaste = false)`. **Üretir** `IReadOnlyList<LedgerDelta> StockLedgerReconciler.Reconcile(LedgerOrderState order, IReadOnlyDictionary<StockKey, int> existing)`. Yeni özel `(Dictionary<StockKey, int> Quantities, StockKey? Waste) Desired(LedgerOrderState o)` ve `LedgerDelta(StockKey Key, int QuantityDelta, StockMovementReason? Reason = null)`.

- [ ] `Desired_IptalIadeVeFireMatrisi` ve `EskiIptal_NetSifir_TekFire` yaz. −1 satıştan hareketle aşağıdaki farkları ve her sonucun ikinci çağrıda boş olduğunu sına. İlk kez gelen Shipped iptalinde boş defterden −1 bekle. Eski Shipped satışta −1 Sale ve +1 CancelReturn ile başla. Hasarda yalnız −1 Waste, normal iadede fark yok. Ürün bağı olmayan, ücret ve aday satışta hareket çıkmasın.
- [ ] `S(StockLedgerReconcilerTests)` çalıştır, kargo sonrası yanlış +1 ve net 0'dan başlayan hasarda hatalı gerekçeyle kırmızıyı gör.
- [ ] `Desired` içinde önce stokla ilgisiz satırları ayır, sonra iade sonucunu, ardından iptal sınıfını uygula. İki bekleme hali de −1 hedefler. Fiziksel dönüş gelene kadar eski sınıfsız iptalin hedefi 0 kalır. `StockMovementReason` 1–4 sabit kalsın, `Return = 5` ve `Waste = 6` ekle. `Reconcile` hasarlı anahtarda ilk fireyi hedef −1 ile önceki netin farkı olarak tek `Waste` satırına yazsın. Bu anahtarı ayrıca olağan fark döngüsünden geçirme. Fark 0 olsa da henüz fire yoksa bir kez yaz. `HasWaste` doğru ve hedefe ulaşılmışsa yeni hareket yok. Diğer anahtarlarda olağan mutabakatı koru.
- [ ] `S(StockLedgerReconcilerTests)` çalıştır, eski varyant değiştirme ve sıfır fark testleriyle yeşili gör.
- [ ] LiveDeck'te commit et · `feat(stock): fiziksel dönüşe göre stok hedefini hesapla`.

| Kabul edilen olay | Hedef net | Eklenecek hareket |
| --- | --- | --- |
| Bağsız olduğu biliniyor veya Pending, Held veya RecipientPays iken iptal | 0 | +1 CancelReturn |
| Shipped iken iptal | −1 | Yok |
| Bağ bilinmiyor (`AwaitingLink`) veya bağlı dosya eksik (`AwaitingShipment`) | −1 | Karar gelene dek artış yok |
| İptali geri alma | −1 | Önceki net 0 ise −1 Sale, zaten −1 ise yok |
| Sağlam iade veya değişimin dönen ürünü | 0 | Önceki net −1 ise +1 Return, eski telafiyle 0 ise yok |
| Hasarlı, önceki net −1 | −1 | Bir 0 Waste |
| Etkinleştirme öncesi Shipped iptali, −1 satış ve +1 telafi ile net 0, sonra hasarlı dönüş | −1 | Bir −1 Waste, toplam üç hareket |
| Sonraki yayında olağan satış | −1 | −1 Sale. Not durumu değişmez. |

### G12 · Defter yazıcısında nedeni, zamanı ve tek fireyi koru — 1,5 saat

**Dosyalar** — `S/Services/Stock/StockLedgerWriter.cs:21–24,45–70,99–132,142–170`, `T/Services/Stock/StockLedgerWriterTests.cs:133–160,236–259,292`. Zaman ve aktör `S/Domain/StockMovement.cs:73–88`, toplam `S/Services/Stock/StockBalanceService.cs:22–39`.

**Arayüzler** — **Tüketir** G11 ve `LedgerOrderInput(LedgerOrderState State, DateTimeOffset SoldAt, DateTimeOffset? CancelledAt, DateTimeOffset? ReturnedAt = null, Guid? OperatorId = null)`. **Üretir** mevcut `Task StockLedgerWriter.ApplyAsync(Guid licenseId, IReadOnlyList<LedgerOrderInput> orders, DateTimeOffset now, CancellationToken ct)` yanında yeni `Task StockLedgerWriter.ApplyOrdersAsync(Guid licenseId, IReadOnlyList<Order> orders, DateTimeOffset now, CancellationToken ct, ReturnBatch? batch = null)`.

- [ ] `Hasar_IkiYazim_TekFire` ve `Iade_GercekZamanda_TekArtiBir` yaz. Ayrı kayıtlarda aynı paketi yeniden uygula. Fire sayısı 1 ve toplam −1, iadede toplam 0 olsun. Eski telafili hasarda son hareketin miktarı −1, nedeni `Waste` olsun. İlk satış dışında `Sale` ve ayrıca sıfır miktarlı fire çıkmasın. Eski satış zamanı, yeni hareketin kayıt zamanı ve aktörü ayrı doğrulansın.
- [ ] `S(StockLedgerWriterTests)` çalıştır, işaretten türeyen yanlış nedenle kırmızıyı gör.
- [ ] Yazıcıda lisans ve sipariş bazında gerekçeleri de oku. `HasWaste` miktar toplamından anlaşılamaz. Sıfır ve negatif miktarlı `Waste` satırlarının ikisini de fire say. Kimlikleri tekilleştir, bilinen ürün ve varyant kontrolünü koru. G11'in belirlediği neden işaret kuralından önce gelir. −1 fireyi `Sale` olarak etiketleme. İade ve iki fire türünde `OccurredAt` paket anı, `CreatedAt` yazım anı olsun. Yalnız EF değişiklik izleyicisine ekle, kaydı çağıran tamamlasın.
- [ ] `S(StockLedgerWriterTests, StockLedgerReconcilerTests)` yeşil olsun. Başka lisansın hareketi hesaba girmesin.
- [ ] LiveDeck'te commit et · `feat(stock): iade ile fireyi ayrı ve tekil kaydet`.

### G13 · Eski masaüstünün gönderdiği yedeği asılla eşleştir — 2 saat

**Dosyalar** — `S/Controllers/Licenses/LicensesSessionsSyncController.cs:377–407,452–455,665–670,749–764,805–844`, `S/Controllers/Licenses/LicensesSalesController.cs:648–664,685–690`, `S/Services/Sync/Commands/ConfirmBackupCommandHandler.cs:70–101`, `+S/Services/Sync/BackupProductLink.cs`, `T/Controllers/Licenses/OrderSyncV2Tests.cs:20–35`, G02 testleri, `+T/Controllers/Licenses/LegacyBackupRelationalTests.cs`.

**Arayüzler** — **Tüketir** `Guid? Order.ParentOrderId` (`S/Domain/Order.cs:101–103`), `Task<SalesCommandOutcome> ConfirmBackupCommandHandler.Command.ExecuteAsync(SalesCommandScope scope, CancellationToken ct)`. **Üretir** `Task BackupProductLink.FillAsync(Guid licenseId, IReadOnlyList<Order> candidates, CancellationToken ct)`.

- [ ] SQL `EskiYedek_V2Push_Iptal_Onay_AyniVaryant` yaz. Gerçek `orders/sync` ile eski yerel boş yedeği yolla. Asıl iptali ve hem push hem komutla onay sonunda asıl +1, yedek −1, ilk satışla net −1 bekle. Aynı partide ters sıra, önceden açılmış aday, başka lisans/yayın ve ebeveynsiz v1 örneklerini ekle.
- [ ] `S(LegacyBackupRelationalTests, OrderSyncV2Tests, SalesBackupCommandsTests)` çalıştır, komutla açılmamış yedekte eksik düşümle kırmızıyı gör.
- [ ] Yeni v2 yedeği, geri doldurmayı ve önceden bekleyen adayın ilk onayını mutabakattan önce işle. Aslı izlenen satırlardan ve aynı lisansın veritabanından toplu bul. Yalnız aynı dolu yayına, geçerli yedek işaretine ve güvenilir ebeveyne sahip eksik bağı tamamla. Dolu ürünü değiştirme, çelişkili varyant taşıma. Ebeveyn taşımayan v1'de kod, müşteri veya fiyatla tahmin yapma. Güvenilir bağ gelmezse bu satırın stok etkisi belirlenemez. Önceden kesinleşmiş satırları tarama.
- [ ] `S(LegacyBackupRelationalTests, OrderSyncV2Tests, SalesBackupCommandsTests, SalesBackfillTests)` ve `W(MainShellBackupRoutingTests)` yeşil olsun. İkinci onayda hareket sayısı sabit kalsın.
- [ ] LiveDeck'te commit et · `fix(sync): eski yedeği güvenilir ebeveynden tamamla`.

### G14 · İptal anını ve kargo bağının bilinirliğini kaydet — 3,5 saat

**Dosyalar** — `S/Controllers/Licenses/LicensesSessionsSyncController.cs:23,377–407,479–485,526–542,636–642,665–731,755–764,805–844`, `S/Services/Sync/Commands/SalesCommandService.cs:117–119,202–229,255–256`, `S/Controllers/Licenses/LicensesSalesController.cs:38,454–455,648–664,685–690,713–759`, `+S/Services/Stock/StockCancellationPolicy.cs`. `T/Controllers/Licenses/OrderSyncShipmentRuleTests.cs:35,90,195–219,352`, `SalesCommandsTests.cs:269–330,359`, `SalesBackfillTests.cs:289–302`, `+T/Controllers/Licenses/StockCancellationRelationalTests.cs`.

**Arayüzler** — **Tüketir** G12 ve `Task<IActionResult> LicensesSessionsSyncController.SyncOrders(Guid licenseId, SyncOrdersRequest req, CancellationToken ct)`, `Task<SalesCommandReply> SalesCommandService.ExecuteAsync(Guid licenseId, SalesCommandRequest request, string? userAgent, CancellationToken ct)`, `Task<IActionResult> LicensesSalesController.Backfill(Guid licenseId, BackfillRequest req, CancellationToken ct)`. **Üretir** `StockCancellation? StockCancellationPolicy.Decide(Order current, bool wasCancelled, bool linkKnown, ShipmentStatus? status)`.

- [ ] SQL `V1_Aware_Iptal_ShippedBackfill_IkiTekrar`, `V2_BilinenBagsiz_HemenSifir` ve `OnceIptal_SonraShipped_TekrarSifir` yaz. v1 bilinmeyende +1 yok, mevcut siparişe v2 bağı gelince −1 ve iki turda hareket sayısı sabit. Gerçekten bağsız v2 ve açık dosyada net 0. Geri alma yalnız daha önce +1 varsa düşsün. Eski iptalin toplamı değişmesin.
- [ ] `S(StockCancellationRelationalTests, OrderSyncShipmentRuleTests, SalesCommandsTests, SalesBackfillTests)` çalıştır, v1'in erken +1'iyle kırmızıyı gör.
- [ ] Alttaki tabloyu yalnız kabul edilmiş birleşik satıra uygula. Etkinleştirme damgası boşken mevcut davranışı koru. İzlenen ilk `CancelledAt` ve bağlantıyı karşılaştır. Önceki Shipped bağını aynı istekte sildirme. Üç yolda aynı kararı sakla ve eski `LedgerOrderState` kurulumlarını G12 `ApplyOrdersAsync` çağrısıyla değiştir. Sonradan kabul edilen v2 bağı veya yetkili bağsızlık kanıtı, bekleyen sınıfı çözer. Eski v1 alanının eksikliği kararı geri açmaz. `CatalogAware` kargo bağının bilindiğini göstermez. Katalog bilmeyen yeni satışta stok bağı tahmin etme. Mevcut siparişte sunucunun ürün bağını koru. Kabul edilmiş iptal, geri alma ve yedek onayı için tek tek birleşik satırın stok dayanağını değerlendir. Geri doldurma sonunda eklenenlerle birlikte mevcut bekleyen satırları da değerlendir. Reddedilen birim durum ve defter üzerinde etkisiz kalsın.
- [ ] Dört sınıfla `S(SalesBackupCommandsTests, OrderSyncV2Tests)` yeşil olsun. Kaynak kopya bilinen ebeveynli v2 yedeği ve yalnız kargo bağlantılarıyla gelen geri doldurmayı da sına.
- [ ] LiveDeck'te commit et · `fix(stock): bilinmeyen kargo bağında stok artışını beklet`.

`S/Domain/Order.cs:105–112`, `H/Sales/OrderUnitMerge.cs:25–29,210–219` ve `A/Services/Sync/SessionOrderSyncService.cs:25–28,455–459` uyarınca biçimi ve sunucunun kabul ettiği bağı esas al. Güncel istemci de v1 gönderebilir.

| Yeni kural açıkken görülen kanıt | Karar |
| --- | --- |
| Yeni iptal, `ShipmentId` ve `OriginReplicaId` boş, bilinen bağı açıkça çözen komut da yok | `AwaitingLink`. Eksik v1 alanı bağsızlık kanıtı sayılmaz. |
| Geçerli v2 eklemesi, yetkili bağ birimi veya geri doldurma bağsızlığı doğruladı | `BeforeShipment`. Yok sayılmış v2 alanı kanıt değildir. |
| Geçerli kargo kimliği var, aynı lisansın dosyası eksik | `AwaitingShipment`. |
| Bağlı dosya bulundu | Yalnız `ShipmentStatus.Shipped` için `AfterShipment`. Pending, Held ve RecipientPays için `BeforeShipment`. |
| Beklerken bağlantı, kaynak kopya veya dosya geldi | `orders/sync`, `sales/backfill` ve `shipments/sync` kabulünden sonra aynı kuralla kesinleştir. Bilinen satışta yalnız bir kez defter farkını yaz. |
| Geri alma / yeniden iptal | Geri almada kararı temizle, yeniden iptalde güncel kanıtla sınıflandır. |
| Etkinleştirmeden önce iptal edilmiş, sınıfı boş satır | Tekrar veya geri doldurma için geçmişi atla. Sağlam dönüşte net 0 ise ikinci +1 yok. Hasarlı dönüşte G11 ile tek −1 fire yaz. |

### G15 · Katalog bilgisi eksik güncellemede kabul edilen stok değişikliğini işle — 1,5 saat

**Dosyalar** — `S/Controllers/Licenses/LicensesSessionsSyncController.cs:479–485,580–582,650–674,709–731,805–846`, `S/Services/Stock/StockLedgerWriter.cs:53–91,99–132,142–169`, `T/Controllers/Licenses/OrderSyncUnitRuleRelationalTests.cs:20–40,50–67,90–109,148–188` ve G14 SQL testleri. Kabul ölçütü `H/Sales/OrderUnitMerge.cs:85–108,129–153,225–242,387–394`.

**Arayüzler** — **Tüketir** G12 `StockLedgerWriter.ApplyOrdersAsync`, G13, G14 ve `OrderMergeResult.ChangedUnits`. **Üretir** `Task<IReadOnlyList<Order>> StockLedgerWriter.SelectLegacyChangesAsync(Guid licenseId, IReadOnlyList<Order> existing, IReadOnlyDictionary<Guid, OrderMergeResult> merges, CancellationToken ct)`. `SyncOrdersRequest` değişmez.

- [ ] SQL `V1_KatalogYok_Iptal_GeriAl_Tekrar` yaz. Mod Off ve etkin lisansla gerçek `orders/sync` üzerinden kargo bağı olmadığı bilinen, komut damgasız v2 satışını `CatalogAware=true` gönder. Varyant 5 → 4. Ürün kimlikleri boş v1 ile iptal, tekrar, geri alma ve tekrar gönder. Hem `CatalogAware=false` hem alanın eksik olduğu gövdeyle 5 → 5 → 4 → 4 ve toplam üç hareket bekle. Aynı partide bağsız yeni satışın hareketi 0 olsun. `V1_KatalogYok_YedekOnayi` testinde güvenilir ürün bağı olan bekleyen yedeğin onayı yalnız bir −1 üretsin.
- [ ] `S(OrderSyncUnitRuleRelationalTests, StockCancellationRelationalTests)` çalıştır. İstek düzeyindeki `if (req.CatalogAware)` kabul edilen iptali atlayınca kırmızıyı gör.
- [ ] Damga açıkken katalog bilen isteğin mevcut yolunu koru. Diğerinde önceki siparişlerle sınırla. `ApplyUnits` sonrasında gerçekten değişen `Cancel` veya onaylanan `Backup` birimlerini seç. İptal ve geri almada aynı lisans, sipariş ve doğrulanmış ürün/varyant anahtarı için defter geçmişini toplu denetle. Net 0 geçmişi de geçerlidir. Geçici yedek normalde henüz hareket üretmez. İlk onayda kendi doğrulanmış bağı veya G13'ün güvenilir ebeveyn bağı yeterlidir. Gövdeden eksik anahtar uydurma. G14 kararını ve G12 mutabakatını seçilen birleşik satırlara uygula. Sipariş, karar ve defter aynı SQL işleminde kesinleşsin. Bağı bekleyen iptal kesinleşince aynı dayanağı kullan.
- [ ] İki sınıf ve `S(LegacyBackupRelationalTests, SalesBackfillTests)` yeşil olsun. Shipped iptali −1 kalsın. Bilinmeyen kargo bağı artışı bekletsin. Salt fiyat değişikliği, damgalı birimin reddi, iade koruması, başka lisans ve tekrarda yeni hareket çıkmasın.
- [ ] LiveDeck'te commit et · `fix(stock): eski istemcinin kabul edilen iptalini sunucu bağından işle`.

### G16 · İlk Shipped aktarımını yeni kargolamadan ayır — 3 saat

**Dosyalar** — `S/Controllers/Licenses/LicensesShipmentsSyncController.cs:27,99–125,158–237,267–301,320–398`, `S/Services/Sync/ShipmentShipping.cs:32–45`, `S/Services/Stock/StockLedgerWriter.cs:21–24`, G12 ve G14. `T/Controllers/Licenses/ShipmentSyncModeOnTests.cs:230–263`, `ShipmentSyncOpeningWindowRelationalTests.cs:26–37`, `ShipmentSyncV2Tests.cs:16–32`.

**Arayüzler** — **Tüketir** `Task<IActionResult> LicensesShipmentsSyncController.Sync(Guid licenseId, SyncRequest req, CancellationToken ct)`, özel `Task<IActionResult> SyncOpeningWindowAsync(Guid licenseId, IReadOnlyList<SyncShipmentItem> items, Guid caller, CancellationToken ct)`, `IReadOnlyList<Order> ShipmentShipping.UnlinkCancelled(IEnumerable<Order> linked, IEnumerable<Shipment> shipping, DateTimeOffset now)`. **Üretir** `Task StockLedgerWriter.ResolvePendingAsync(Guid licenseId, IReadOnlyList<Shipment> accepted, DateTimeOffset now, CancellationToken ct)`.

- [ ] SQL `Acilis_IlkShipped_IkiGelisSirasiEsit` yaz. Gerçek açılış penceresinde aynı veriyi sipariş önce ve dosya önce gönder. Her iki sırada net −1, aynı bağ, Shipped, iade adayı ve eşit hareket sayısı bekle. `MevcutHeld_SimdiSevk_IptalliBagCozulur` için türetilmiş dosyada bağ boş ve net 0 olsun. İki tekrarı sına.
- [ ] `S(ShipmentSyncOpeningWindowRelationalTests, ShipmentSyncModeOnTests)` çalıştır, yeni dosyadaki bağlantı erken çözülünce kırmızıyı gör.
- [ ] Takip edilen ilk durumu ve `WindowDecision.Inserted` ile kabul edilen son durumu bağ çözümünden önce al. İlk gelişte Shipped, geçici Pending nesnesine üstün gelir. Sipariş daha geç geldiyse G14'te gerçek Shipped durumunu oku (`S/Controllers/Licenses/LicensesSessionsSyncController.cs:756–771,798–802`). Dosya geç geldiyse ilgili bekleyen satırları `AfterShipment` yapıp bağ çözümünün dışında tut. Yalnız önceden açık dosya şimdi Shipped oluyorsa normal bağ çözme kuralını uygula. Kabul edilmiş, türetilmemiş dosyada bağ kalsa bile önceki `BeforeShipment` kararı sabittir. Off senkronunda da ilk durumla bekleyeni aynı işlemde çöz. Sonradan kabul edilen ilk açık dosyada yalnız bir kez +1 yaz.
- [ ] `S(ShipmentSyncOpeningWindowRelationalTests, ShipmentSyncModeOnTests, ShipmentSyncV2Tests, OrderSyncShipmentRuleTests)` yeşil olsun. Reddedilen veya yabancı dosya, eski sınıfsız iptal ve sıradan bağ çözümü değişmesin.
- [ ] LiveDeck'te commit et · `fix(sync): geç gelen kargoyu mevcut açık dosyadan ayır`.

### G17 · Kargo kararları ve sipariş yazıcılarını aynı kilitte sırala — 4 saat

**Dosyalar** — `S/Services/Sync/Commands/SalesCommandLock.cs:23–35,58–84`, `SalesCommandScope.cs:256–263,275–282,317–347,407`, `ShipmentDecisionCommandHandler.cs:94–109`, `ShipmentDecisionCore.cs:31–72`, `SetCodePriceCommandHandler.cs:123–132`, `S/Services/Bank/Shipping/PaymentShipmentStepRunner.cs:251,427–447,997`, `ShippingStepDecisionService.cs:247–248,306–318,653`, G14–16 girişleri. `T/Controllers/Licenses/SalesCommandsRelationalTests.Shipments.cs:17–29`, `SalesCommandsRelationalTests.ShippingSteps.cs:33–49`, `T/Controllers/Panel/ShippingStepRaceTests.cs:57–75`.

**Arayüzler** — **Tüketir** `string SalesCommandLock.ShipmentResource(Guid licenseId, string customerId)`, `Task SalesCommandLock.AcquireAsync(LicenseDbContext db, string resource, TimeSpan timeout, CancellationToken ct, string lockMode = ExclusiveMode)` ve `Task<ShipmentDecisionCore.Result> ShipmentDecisionCore.ApplyAsync(SalesCommandScope scope, string customer, Shipment target, string decision, CancellationToken ct)`. **Üretir** `Task SalesCommandLock.AcquireShipmentsAsync(LicenseDbContext db, Guid licenseId, IReadOnlyCollection<string> canonicalCustomers, CancellationToken ct)`.

- [ ] SQL `IptalYarisi_Komut_Kosucu_ElleKarar` yaz. `shipment-decision`, `Task<StepRunOutcome> PaymentShipmentStepRunner.RunAsync(Guid stepId, CancellationToken ct)` ve `Task<ShippingDecideReply> ShippingStepDecisionService.DecideAsync(Guid licenseId, Guid stepId, ShippingDecideInput input, BankActor actor, CancellationToken ct)` yollarını iptalle ayrı ayrı yarıştır. Gerçek iki bağlantıda sırayı bariyerlerle ters çevir. Pending + Held, iki açık dosya, türetilmiş ve kabul edilmiş dosyaları kapsa.
- [ ] `S(SalesCommandsRelationalTests, ShippingStepRaceTests)` çalıştır, eski Held okumasıyla yanlış +1'i kırmızı gör.
- [ ] Açık SQL işleminde önce lisans kipini, gerekiyorsa yayınları (`Task SalesCommandScope.AcquireSessionLocksAsync(IEnumerable<Guid> sessionIds, CancellationToken ct)`), sonra tekilleştirilmiş asıl müşteri anahtarlarını ordinal sırayla kilitle. Banka ve komutların mevcut `ship` kilidini paylaş. Ön okumada sadece anahtarları belirle. Kilit altında dosyaları, ardından siparişleri ve asıl müşteri eşlemesini yeniden yükle. Küme değiştiyse işlemi baştan dene. Çekirdeğin etkilediği bütün açık dosyaları kapsa. G14–16, geri alma, bağlama, fiyat düzeltmesi ve iade aynı sırayı izlesin. Kilidi kayıt ve commit sonuna dek tut. Türetilmemiş dosyanın sürüm artışına güvenme (`S/Services/Sync/ShipmentAmountDeriver.cs:118–123`).
- [ ] İki sınıf ve `S(PaymentShipmentStepRunnerRelationalTests, PanelShippingStepsRelationalTests, OrderSyncConcurrencyTests)` yeşil olsun. Önce iptalde net 0, önce sevkte −1, hiçbir sırada çift fark olmasın (`T/Services/Bank/Shipping/PaymentShipmentStepRunnerRelationalTests.cs:42–60`, `T/Controllers/Panel/PanelShippingStepsRelationalTests.cs:42–49`, `T/Controllers/Licenses/OrderSyncConcurrencyTests.cs:66–96`).
- [ ] LiveDeck'te commit et · `fix(sync): kargo ve iptal yazıcılarını müşteri kilidinde sırala`.

### G18 · Kargolanmış siparişin iptalinde çalışanı uyar — 2 saat

**Dosyalar** — `A/Services/Sales/SalesEditRouter.cs:208–219,332–350`, `A/ViewModels/MainShellViewModel.PrintedLabels.cs:351–375,394–408`, `MainShellViewModel.cs:2195–2212`, `A/ViewModels/CustomerDetailViewModel.cs:526–541`, `C/Storage/Repositories/LabelRepository.cs:903–925`, `ShipmentRepository.cs:50`, `U/App/MainShellPrintedLabelsRoutingTests.cs:20–42`, `MainShellResidualQueueTests.cs:94–101,123–149`, `U/ViewModels/CustomerDetailRoutingTests.cs:23–27`.

**Arayüzler** — **Tüketir** `Shipment? ShipmentRepository.GetById(string id, DbWrite? write = null)`, `Task<SalesEditResult> SalesEditRouter.CancelAsync(IReadOnlyList<string> labelIds, string reason, CancellationToken ct = default)`, `Task<SalesEditResult> SalesEditRouter.CancelQueueAsync(IReadOnlyList<string> labelIds, string reason, CancellationToken ct = default)` ve `Task CustomerDetailViewModel.CancelLabelsAsync(IReadOnlyList<string> targets, string reason)`. **Üretir** `bool LabelRepository.AnyShipped(IReadOnlyCollection<string> labelIds)` ve ortak satır içi uyarı.

- [ ] `OdenmisShipped_Uyarir_IptaliSurdurur` yaz. Basılmış etiket, müşteri detayı, kuyruktan çıkarma ve karışık toplu seçimde Shipped varsa aşağıdaki metin bir kez görünsün. Ödenmiş olması işlemi engellemesin. Held ve bağsız satırda uyarı olmasın.
- [ ] `W(MainShellPrintedLabelsRoutingTests, CustomerDetailRoutingTests, MainShellResidualQueueTests)` çalıştır, eksik uyarıyla kırmızıyı gör.
- [ ] Seçime ait yerel kargo durumunu oku. “Bu sipariş kargolanmış; ürün dönerse İade geldi ekranından işleyin.” metnini göster. Ek stok seçimi veya zorunlu onay koyma. Sunucu kararı için G14 geçerlidir. Yerel ayna gerideyse komut sonrasında mevcut satış çekişiyle yenilenen dosyayı kontrol et. Aynı iptalde uyarıyı yineleme.
- [ ] Üç sınıf ve `W(PrintedLabelsBankPaymentBoundaryTests)` yeşil olsun. İptal nedeni ve yedek aktarımı değişmesin (`U/ViewModels/PrintedLabelsBankPaymentBoundaryTests.cs:9–16`).
- [ ] LiveDeck'te commit et · `feat(wpf): kargolu iptalde fiziksel iade uyarısını göster`.

### G19 · Kargodan sonra iptali kabul et, işlenmiş iadeyi koru — 1,5 saat

**Dosyalar** — `H/Sales/OrderUnitMerge.cs:54–79,98–167,306–326,353–406`, `S/Services/Sync/Commands/CancelCommandHandler.cs:61–82`, `UncancelCommandHandler.cs:53–73`, `SetCodePriceCommandHandler.cs:155–183`, G14 sipariş ve komut girişleri ile testleri. `T/Controllers/Licenses/SalesPriceCommandsTests.cs:23–50`.

**Arayüzler** — **Tüketir** `OrderMergeResult OrderUnitMerge.Merge(OrderServerRow server, OrderPush push, OrderMergeContext context)` ve `Task<SalesCommandOutcome> CancelCommandHandler.Command.ExecuteAsync(SalesCommandScope scope, CancellationToken ct)`. **Üretir** Yeni `bool OrderMergeContext.IsReturned`, varsayılan yanlış. `bool OrderUnitMerge.IsRejection(string reason)` yeni `ReasonOrderReturned` değerini de kapsar. `SyncOrdersRequest` ile `SalesCommandRequest` değişmez.

- [ ] `OdenmisShipped_Komut_V1_V2` yaz. Her bir izinli yazma yolunda önceden ödenmiş 1000 ₺ satış iptal edilebilsin. Katkı 0, net stok −1, iade bağı boş, yeni alacak yok. `EskiPush_IadeyiSilmez` ile iade sonrasındaki v1 ve v2 güncellemesinin iptal, fiyat, ürün ve kargo bağını bozamamasını, netin 0 veya hasarlıda −1 ve tek fire kalmasını sına.
- [ ] `S(OrderSyncShipmentRuleTests, SalesCommandsTests)` çalıştır, yanlış +1 veya iade sonrası ikinci telafiyle kırmızıyı gör.
- [ ] Yeni iptalde ödendi veya Shipped engeli koyma. Var olan devir, sürüm ve yetki kurallarını koru. Fiziksel iadesi tamamlanmış asıl satırın para ve stok etkisini sabitle. Eski push'ta iade nedeniyle korunan her farklı birimi `IgnoredOrderUnit` listesine yeni `order-returned` gerekçesiyle koy. İptal farkı için `OrderUnit.Cancel` dönsün. Bu alanlar `ChangedUnits` içine girmesin. `order-returned` bir ret gerekçesi olsun. Güncel sunucu satırını v2'de mevcut ret yanıtıyla taşı. Uyumsuz komutta açıklamalı çatışma döndür. İade kaydı `CancelledAt` ve `CancelReason` alanlarına dokunmasın. Sonraki yayında satılan ürünün ayrı sipariş kimliği kendi iptal ve iade kurallarına tabidir.
- [ ] `S(OrderSyncShipmentRuleTests, SalesCommandsTests, SalesPriceCommandsTests)` yeşil olsun. Gerçek iptal ve iade yarışını HTTP kaydı eklendiğinde ayrıca çalıştır.
- [ ] LiveDeck'te commit et · `fix(sync): fiziksel dönüşten sonra satış durumunu koru`.

### G20 · v1 yanıtıyla yerel iptali ve müşteri toplamını düzelt — 2,5 saat

**Dosyalar** — `S/Controllers/Licenses/LicensesSessionsSyncController.cs:501–528,934–949,995–1031`, `S/Services/Sync/SalesFeedItems.cs:83–95`, `T/Controllers/Licenses/OrderSyncV2Tests.cs:162–194` ve G14 SQL testleri. Masaüstü testi `U/Sync/SessionOrderSyncPushOutcomeTests.cs:41–74,154–187,235–269`, `FakeSalesServer.cs:723–749,829–838,3732–3734,3792–3801,3815–3819`. Uyarı testi `U/App/MainShellSalesPushWarningTests.cs:105–149,187–199`. Dosyalı SQLite örneği `U/Storage/SqliteConnectionFactoryTests.cs:14–37`, `C/Storage/SqliteConnectionFactory.cs:18,56`. Masaüstü üretim kodu mevcut yolu kullanır.

**Arayüzler** — **Tüketir** G19, `SalesOrderItem SalesOrderItem.From(Order o, SalesCustomerResolution customer)`, `Task<List<SyncedOrderV2Dto>> LicenseApiClient.SyncOrdersV2Async(Guid licenseId, SyncOrdersRequest req, CancellationToken ct = default)` ve `LabelPushApplyResult SalesPushApply.Apply(LabelPushVerdict verdict, long now)`. **Üretir** Sunucuda v1 `SyncedOrderDto` satırına yalnız iade korumasında isteğe bağlı `string? Status`, `IReadOnlyList<string>? IgnoredUnits`, `string? Reason` ve `SalesOrderItem? Current`. Adres, istek ve liste biçimi korunur.

- [ ] SQL `V1_IadeKoruma_EskiListe_GuncelSatir` ile biri korunmuş, biri sıradan iki satır gönder. G10 kayıtlarıyla basılı 1000 ₺ satışın iadesini ve tek +850 ₺ alacağı hazırla. Yalnız yerel iptal farkında korunan satır `rejected`, `["cancel"]`, `order-returned` ve güncel sunucu satırını dönsün. İptal alanları boş, satış katkısı 1000 ₺, defter neti 0 ve alacak tek kalsın. `V1_IadeSonrasiIptal_YenidenAcilis` ile Mod Off'ta kopya kimliği eksik masaüstünde `void LabelService.Cancel(IReadOnlyList<string> labelIds, string reason)` çağır. Yerel toplam 0'a iner. Gerçek v1 gövdesiyle gönder, düzeltmeden sonra aynı SQLite dosyasını kapatıp yeniden aç. Uyarı şeridinde bir değişikliğin uygulanamadığını doğrula. İptal alanları boş, `TotalLabelsPrinted = 1`, `TotalAmount = 1000`, sunucu sürümü ve eşitleme damgası kayıtlı olsun.
- [ ] `S(StockCancellationRelationalTests, OrderSyncV2Tests)` ve `W(SessionOrderSyncPushOutcomeTests)` çalıştır. Durumsuz v1 yanıtının iptali başarılı sayıp yerel toplamı 0 bıraktığını kırmızı gör.
- [ ] Eski v1 alanlarını koru. G19 nedeniyle reddedilen birim varsa `Status = rejected` ile kaydedilmiş satırın sürümünü içeren eksiksiz `Current` değerini v2 yanıtıyla aynı kaynaktan, müşteri maskelemesini koruyarak üret. `IgnoredUnits` yalnız gerçekten yok sayılan birimleri taşısın. Sıradan v1 satırlarında yeni alanları boş bırak ve yalnız bu dört alanı boşken JSON'dan çıkar. `V1_yaniti_eski_DTO_listesi_olarak_kalir` testi aynen geçsin. Test sunucusunun v1 listesinde aynı koşulu uygula. Aşağıdaki mevcut istemci yolunu kullan. V2 sözleşmesini ve sürümsüz eski sunucu yanıtını değiştirme.
- [ ] İlk üç sınıfla `W(SessionOrderSyncV2Tests, SalesPushApplyTests, MainShellSalesPushWarningTests)` yeşil olsun (`U/Sync/SessionOrderSyncV2Tests.cs:337–358,538–552`, `U/Sales/SalesPushApplyTests.cs:150–170,486–500`). Eski DTO yeni yanıtı okuyabilsin. Yeniden gönderimde ikinci alacak, hareket veya toplam farkı olmasın. İstek sürerken yerelde daha yeni düzenleme yapılırsa eski yanıt bunu onaylamasın. Bir sonraki turda güncel değer uzlaşsın.
- [ ] LiveDeck'te commit et · `fix(sync): v1 iade uyuşmazlığında sunucu değerini geri ilet`.

- `C/Sales/LabelService.cs:142,170–178` ve `C/Storage/Repositories/CustomerAggregateSql.cs:40–54,61–71` yerel iptalde satış katkısını düşürür. `A/Services/Sync/SalesSyncEnvelope.cs:185–197` kopya kimliği yokken v1 seçer. İstemci yine `SyncOrdersV2Async` ile okur. `IsLegacy` yalnız durum yokken doğrudur (`L/Api/LicenseApiClient.cs:256–272`, `L/Api/Models/SessionOrderSyncDtos.cs:100–138`).
- `A/Services/Sync/SessionOrderSyncService.cs:149–157,447–474,492–566` içinde bu satır `MarkSyncedBatch` yerine `ToVerdict` ve `ApplyVerdicts` yoluna gider. `C/Sales/SalesPushApply.cs:15–27,151–198,203–225,268–281` revizyonu korur, ret durumunda tüm birimleri güncel satırdan alır ve müşteri toplamını aynı yerel işlemde düzeltir. `Current` boş olursa yalnız onay verebildiğinden bu durumda eksiksiz gönderilmesi zorunludur.
- `A/Services/Sync/SalesPushOutcome.cs:18–24` ve `A/ViewModels/MainShellViewModel.SalesPush.cs:60–72,196–225` uyarıyı reddedilen satır veya atılacak etiket varsa gösterir. Tek başına `ignored` sessiz kalır. İade sonrası iptal için `rejected` bu yüzden gereklidir. Sıradan yok sayılan fiyat değişikliği uyarı üretmesin.
- Yalnız eski `SyncOrdersAsync` listesini okuyan sürümler ek alanları uygulayamaz. Sunucu toplamı ve iade korunur, bu bilgisayarda tutar 0 görünebilir. İade açılmadan önce yerel iptal yazan masaüstlerini durum okuyabilen sürüme geçir. Zaten eşitlendi sayılmış bir satırı yükseltme kendiliğinden yeniden göndermez. Geçişte bu satırları sunucu kaydıyla karşılaştır, yerel toplamı mali karar için kullanma.

### G21 · Stok çekme imlecini zaman sınırında doğrula — 1,5 saat

**Dosyalar** — `S/Controllers/Licenses/LicensesWpfStockPullController.cs:42,64,92–135`, `T/Controllers/Licenses/LicensesWpfStockPullControllerTests.cs:13,92`, `A/Services/Sync/StockSyncService.cs:59,99–131`, `U/Services/Sync/StockSyncServiceTests.cs:84`.

**Arayüzler** — **Tüketir** `Task<IActionResult> LicensesWpfStockPullController.BalancesSince(Guid licenseId, DateTimeOffset since, Guid sinceId, int take = 500, CancellationToken ct = default)`, `GET /api/v1/licenses/{licenseId:guid}/stock/balances/since`. **Üretir** `Task<int> StockSyncService.SyncOnceAsync(CancellationToken ct)` ile uygulanan `StockCursor(DateTimeOffset CreatedAt, Guid Id)` (`C/Catalog/StockBalance.cs:20`) ve mutlak stok.

- [ ] `AyniCreatedAt_AltmisSaniye_SayfaSiniri` yaz. Aynı anda +1, −1 ve 0 fire ekle. Sayfa boyutu 1 olsun. 59,999 saniyede imleç ilerlemesin. İki erken turdan sonra kabul tamamlanmasın. 59,999 saniyeyi gerçek duvar saatinden bağımsız, sabit bir test saatiyle kur. Tam 60 saniye ve sonrasında aynı zamanlı üç kimlik kayıpsız geçilsin. Mutlak stoklar beklentiye eşit olsun.
- [ ] `S(LicensesWpfStockPullControllerTests)` ve `W(StockSyncServiceTests)` çalıştır. Denetleyici test saatini yok sayıp henüz kararlı olmayan hareketi erken döndürdüğünde kırmızıyı gör.
- [ ] Denetleyicide zamanı testte denetlenebilir `TimeProvider` ile oku. Kabul testini başarılı tur sayısından çıkarıp son hareket anahtarına ve mutlak bakiyeye bağla. Mevcut 60 saniyelik kararlılık süresini ve `CreatedAt ≤ ufuk` koşulunu koru. Bileşik imleçte SQL'in kimlik sıralamasını kullan. Sayfada yoksa istemcide varsayımsal artış yapma.
- [ ] İki sınıf yeşil olsun. İmleç son ilgili anahtarı kapsayıp mutlak bakiyeler doğrulanınca bir tur daha yap. Yeni hareket ve ikinci düşüm çıkmasın.
- [ ] LiveDeck'te commit et · `test(stock): kararlılık süresini ve eşzamanlı hareketleri doğrula`.

### G22 · İade için lisansa bağlı müşteri araması aç — 2 saat

**Dosyalar** — `S/Controllers/Panel/PanelSearchController.cs:23–44,64–97,100–124`, `+S/Controllers/Panel/PanelReturnsController.cs`, `+S/Services/Returns/ReturnQueries.cs`, `S/Services/Returns/ReturnContracts.cs`, `+T/Controllers/Panel/PanelReturnsControllerTests.cs`, `T/Auth/StockStaffEndpointInventoryTests.cs:32–85,104–114`. Kapsam `S/Controllers/Panel/PanelLicenseScope.cs:19–29`, `S/Services/Auth/TenantClaims.cs:42–76`, `S/Services/Auth/StockStaffScopeFilter.cs:12–32`.

**Arayüzler** — **Tüketir** `Task<Guid?> PanelLicenseScope.ResolveAsync(LicenseDbContext db, Guid customerId, CancellationToken ct)`, `bool PhoneNormalizer.TryNormalize(string? raw, out string? result)` (`S/Services/Auth/PhoneNormalizer.cs:28–60`), `Task<Guid> CustomerIdResolver.CanonicalOfAsync(Guid licenseId, Guid id, CancellationToken ct)` (`S/Services/CustomerSync/CustomerIdResolver.cs:44,87–106`). **Üretir** yeni `POST /api/panel/returns/search`, `Task<IActionResult> PanelReturnsController.Search(ReturnSearchRequest req, CancellationToken ct)`, `ReturnSearchRequest(string Query)` → `ReturnCustomerDto(Guid CustomerId, string Name, string? Username)[]`.

- [ ] `StokElemani_AdVeTelefon_YalnizKendiLisansinda` yaz. İkinci lisansa bağlı operatör yalnız kendi lisansını görsün. Ad, kullanıcı adı ve çalışma anında üretilmiş telefon aynı asıl müşteriyi bulsun. Silinmiş veya diğer lisansın kişisi, telefonun kendisi, ödeme ve bakiye dönmesin. Genel arama stok rolüne kapalı kalsın.
- [ ] `S(PanelReturnsControllerTests, StockStaffEndpointInventoryTests)` çalıştır, yeni uç açılmadan kırmızıyı gör.
- [ ] Genel aramadaki müşteri koşulunu `IQueryable<Order> ReturnQueries.MatchCustomer(IQueryable<Order> orders, string term)` olarak paylaş. Mevcut arama ödeme de döndürür ve telefon aramaz. Yeni uçta `WpfCustomerProjection.FullName` ve normalize telefonla genişlet (`S/Domain/WpfCustomerProjection.cs:80–83,102,114,136,156`). En az iki karakter, en çok on eşleşme. Aramayı URL'ye koyma. Sahipte panel kapsamını, operatörde aktif `OperatorUser.LicenseId` ve sahibi doğrula. `Bearer-Customer` altında yalnız ilgili eylemlere `[AllowStockStaff]` ekle ve envanteri güncelle.
- [ ] Aynı sınıflarla `S(PanelSearchControllerTests, PanelControllerConventionTests, StockStaffScopeTests)` yeşil olsun (`T/Controllers/Panel/PanelSearchControllerTests.cs:85–124`, `T/Controllers/Panel/PanelControllerConventionTests.cs:42,67`).
- [ ] LiveDeck'te commit et · `feat(panel-api): iade müşterisini ad ve telefonla bul`.

### G23 · Liste ve kayıtta aynı uygunluk kuralını kullan — 2 saat

**Dosyalar** — `S/Controllers/Panel/PanelReturnsController.cs`, `S/Services/Returns/ReturnQueries.cs`, `ReturnContracts.cs`, `+ReturnEligibility.cs`, `T/Controllers/Panel/PanelReturnsControllerTests.cs` ve `T/Auth/StockStaffEndpointInventoryTests.cs:32–85`. Dayanaklar `S/Domain/Product.cs:42,60,71–86`, `S/Domain/ProductVariant.cs:25–27,45–65`, `S/Controllers/Panel/PanelProductsController.cs:198–215`, `S/Domain/LicenseShippingSettings.cs:29–36`, `S/Domain/WpfCustomerProjection.cs:86–87,136` ve `S/Services/CustomerSync/CustomerIdResolver.cs:87–106`.

**Arayüzler** — **Tüketir** `Task<IReadOnlyList<Guid>> CustomerIdResolver.CopiesOfAsync(Guid licenseId, IEnumerable<Guid> ids, CancellationToken ct)`, `Task<LicenseShippingSettingsStore.Snapshot> LicenseShippingSettingsStore.ReadAsync(LicenseDbContext db, Guid licenseId, CancellationToken ct)` (`S/Services/Sync/LicenseShippingSettingsStore.cs:23–46`), `Task<string> IBroadcastMediaStorage.CreateDownloadUrlAsync(string objectKey, CancellationToken ct = default)` (`S/Services/BroadcastPosts/IBroadcastMediaStorage.cs:3–6`). **Üretir** `bool ReturnEligibility.Allows(Order order, Shipment? shipment)` ve yeni `GET /api/panel/returns/customers/{id:guid}/orders`, `Task<IActionResult> PanelReturnsController.Orders(Guid id, CancellationToken ct)` → `ReturnOptionsDto(decimal? Fee, int SettingsVersion, ReturnOrderDto[] Orders)`.

- [ ] `Shipped_IptalliDahil_IslenmisHaric` yaz. Asıl ve birleşmiş kopyanın satırları görünsün. Pending, Held, RecipientPays, kargo ücreti, aday yedek, iade işlenmiş ve diğer müşterinin satırı görünmesin. Kargo sonrası iptal 0 ₺ alacakla görünsün. `IkiKip_AyniNot` testinde Mod On ve Mod Off için aynı üç türün seçilebilir olduğunu ve devredilmemiş yayında da aynı seçeneklerin geldiğini sına. Düzenlenebilir ücret 150 ₺, ayar eksikse boş gelsin. Aynı `GroupId` içindeki ayrı A ve B müşterilerinden A seçilince B'nin ürünü görünmesin.
- [ ] `S(PanelReturnsControllerTests)` çalıştır, eksik listeyle kırmızıyı gör.
- [ ] `ReturnOrderDto(Guid OrderId, int Version, string? Code, decimal Price, DateTimeOffset? ShippedAt, string? PhotoUrl, string? Size, string? Color, string? Barcode, bool Cancelled, decimal EligibleAmount, VariantOptionDto[] Variants)` üret. `VariantOptionDto(Guid Id, string? Size, string? Color)` için yalnız aynı lisans ve arşivlenmemiş ürünün etkin, farklı beden veya renk seçeneklerini getir. Eksen adı ve rolünü izle (`S/Domain/Product.cs:12–18`), en küçük fotoğraf sırasını al. Eski beden/renk için aynı lisansın pasif varyantını da okuyabilirsin. Yeni seçenekte mevcut varyantı sunma. Eski bağı eksikse uydurma. Aynı lisansın asıl müşterisi ve gerçek birleşmiş kopyaları için `Allows` kullan. Hem liste hem POST için aynı dosyaya bağlı Shipped, boş iade bağı, `!IsShippingFee`, `!IsTentativeBackup` ve `StockCancellation != BeforeShipment` şartlarını birlikte uygula. G08 matrahını göster. Seçenek yoksa yalnız değişim yapılamaz. Kayda gelen hedef varyantı da aynı koşullarla sunucuda doğrula. Önceden iptal edilmiş kargolu satır, sınıfı boş olsa da görünsün. Sonradan doğrulanmış kargo öncesi iptali hariç tut.
- [ ] `S(PanelReturnsControllerTests, StockStaffEndpointInventoryTests)` çalıştır. Fotoğrafsız, barkodsuz, ayarsız ve Mod Off yanıtları da yeşil olsun.
- [ ] LiveDeck'te commit et · `feat(panel-api): iade edilebilir siparişleri ve kargo ücretini getir`.

### G24 · Yalnız iade alacağını mevcut bakiyeye ekle — 2 saat

**Dosyalar** — `+S/Services/Returns/ReturnBalanceWriter.cs`, `+T/Services/Returns/ReturnBalanceWriterTests.cs`. Salt okuma dayanakları `S/Controllers/Panel/PanelCustomerBalanceController.cs:77–116,121–181,613–635,650–715`, `S/Domain/CustomerBalanceTransaction.cs:15–45`, `S/Domain/CustomerBalance.cs:13–26`, `S/Services/CustomerSync/PersonBalance.cs:48–86` ve `S/Data/LicenseDbContext.cs:1110–1141`.

**Arayüzler** — **Tüketir** G07, G10, `Task<PersonBalance.Person> PersonBalance.MembersAsync(Guid licenseId, Guid canonicalId, CancellationToken ct)` ve `Task<bool> PersonBalance.IsPoolModeAsync(Guid licenseId, CancellationToken ct)`. **Üretir** `Task<decimal> ReturnBalanceWriter.StageAsync(ReturnBatch batch, Guid createdByCustomerId, ReturnTotals totals, CancellationToken ct)`. Sonuç, kayıt anında alacak dahil kart bakiyesidir.

- [ ] SQL `IadeVeNot_TekAlacak_KartlaAyniToplam` yaz. 1000 − 150 = +850 ₺ için tek `refund-net`, hata bizdeyse tek +1000 ₺ `refund-full` bekle. Önceden 200 ₺ varsa toplam 1050 ₺. Aynı gruptaki B'nin satırına yazma. Havuz açık ve toplam −200 ₺ iken sonuç 650 ₺ olsun. Alacak 0 iken hareket ve yeni bakiye satırı olmasın.
- [ ] `S(ReturnBalanceWriterTests)` çalıştır, ikinci hareket, yanlış müşteri veya karttan farklı bakiye ile kırmızıyı gör.
- [ ] Asıl müşterinin satırını izle. Pozitif tutarda kartla aynı `Amount, OriginalAmount, ShippingDeducted, Kind, CreatedByCustomerId` değerlerini ve paketle tek hareket bağını hazırla. Tam iadede kesinti boş olsun. Paket işleminden bağımsız kayıt veya HTTP çağrısı yapma. Mesaj için satır kipinde o satırın, havuzda üyelerin işaretli toplamının üzerine alacağı bir kez ekle. Bu toplamı paket mesajı için aynı işlemde kullan. Üyelik değişimini, yeni satır yarışını ve `UpdatedAt` çakışmasını dış işlemde yeniden doğrula.
- [ ] `S(ReturnBalanceWriterTests, PanelCustomerBalanceControllerTests, CustomerBalanceConcurrencyTests)` yeşil olsun (`T/Controllers/Panel/PanelCustomerBalanceControllerTests.cs:67–116`, `CustomerBalanceConcurrencyTests.cs:32–41`). Taşmada işlem geri alınsın. Eşzamanlı elle giriş kaybolmasın. Kart, ödeme ve elle geri alma davranışı aynı kalsın.
- [ ] LiveDeck'te commit et · `feat(returns): iade alacağını tek hareketle yaz`.

### G25 · Değişim notunu oluştur ve elle kapat — 1,5 saat

**Dosyalar** — `+S/Services/Returns/PendingExchangeService.cs`, `+T/Services/Returns/PendingExchangeServiceTests.cs`, G10 modeli. Hedef bağı `S/Domain/Product.cs:42,71–86` ve `S/Domain/ProductVariant.cs:15–27,63–68`.

**Arayüzler** — **Tüketir** G10 ve G23. **Üretir** `PendingExchange PendingExchangeService.Create(ReturnBatch batch, Order source, ProductVariant target)` ve `Task<PendingExchangeStatus> PendingExchangeService.CloseAsync(Guid licenseId, Guid id, PendingExchangeStatus status, Guid? operatorId, CancellationToken ct)`. `Open` bekliyor, `Dispatched` Gönderildi, `Cancelled` İptal anlamındadır.

- [ ] SQL `NotKapat_IkiKarar_TekSonuc` ve `SatisYazildi_NotAcikKalir` yaz. Aynı müşteri ve varyanta iki ayrı kaynak için iki açık not oluştur. Hedefte 5 adet kalsın. Olağan satış sonrası 4 adet ve iki açık not bekle. Bir nota “Gönderildi” ve “İptal” kararlarını ayrı bağlantılardan aynı anda gönder. Biri geçsin, diğeri çatışsın. Aynı sonucu tekrar göndermek etkisiz olsun. Diğer not açık kalsın. Satışsız iptalde de hedef 5 kalsın.
- [ ] `S(PendingExchangeServiceTests)` çalıştır, işlem dışı stok hareketi veya çift kapanışla kırmızıyı gör.
- [ ] `Create` yalnız G23'te doğrulanmış hedef ve paket bilgileriyle bir `Open` kaydını çağıranın işlemine eklesin. `CloseAsync` yalnız aynı lisansın açık notunu istenen iki son durumdan birine koşullu güncellesin. Kapanış zamanını ve varsa operatörü kaydet. Yarışta kaybeden güncel kararı yeniden okusun. Eşit karar ilk zamanı korur, farklı karar çakışmadır. Notu yeniden açma. Satış sorgusu, defter yazıcısı, bakiye işlemi ve mesaj çağrısı ekleme.
- [ ] `S(PendingExchangeServiceTests, StockLedgerWriterTests)` yeşil olsun. İki son durumda da yalnız seçilen not değişsin. Olağan satışın tekrarı ve iptali notlara dokunmasın. Hedef sonradan pasife alınsa da eski not kapanabilsin.
- [ ] LiveDeck'te commit et · `feat(returns): bekleyen değişim notunu elle kapat`.

### G26 · Panelin stok yanıtına açık not sayısını ekle — 1,5 saat

**Dosyalar** — `S/Controllers/Panel/PanelStockController.cs:28,44–51,73–92,170–179,203–226,324–325`, `T/Controllers/Panel/PanelStockControllerTests.cs:13,138–159,185–211,231–249`, G25 SQL testleri. Ortak okuma `S/Services/Stock/StockBalanceService.cs:7,22–39`, WPF yolu `S/Controllers/Licenses/LicensesWpfStockPullController.cs:107–136`.

**Arayüzler** — **Tüketir** `Task<IReadOnlyList<StockBalance>> StockBalanceService.GetAsync(Guid licenseId, IReadOnlyCollection<Guid>? productIds, CancellationToken ct)` ve G10. **Üretir** `GET /api/panel/stock/balances` için `Task<IActionResult> PanelStockController.Balances(Guid[]? productId, CancellationToken ct)` yanıtında `StockBalanceDto(Guid ProductId, Guid? ProductVariantId, int Quantity, int? ReservedCount = null)`. Giriş ve sayım yanıtlarında yeni alan boş bırakılabilir.

- [ ] `AcikNotSayisi_VaryantLisansFiltre_SifirHareket` yaz. Defteri 5 olan varyantta iki açık, bir gönderilmiş, bir iptal edilmiş not için `quantity = 5` ve `reservedCount = 2` bekle. Başka varyantı, başka lisansı ve ürün geneli satırını ayır. Defter satırı bulunmayan hedefte bir açık not varsa 0 ve 1 dönsün. Tek not kapanınca sayı 1 olsun. Sayım 5 girildiğinde fark hareketi oluşmasın.
- [ ] `S(PanelStockControllerTests, PendingExchangeServiceTests)` çalıştır. Eksik sayıyla ve hareketi olmayan varyantın kaybolmasıyla kırmızıyı gör.
- [ ] Yalnız panelin liste sorgusunda aynı aktif lisans ve ürün filtresiyle `Status == Open` kayıtlarını ürün ve varyanta göre topluca say. G22 operatör kapsamını doğrula. Notların sayfalı listesinden toplam çıkarma. İki sorgunun anahtar birleşimini kullan. `Quantity` defterden gelir, hareketi yoksa 0. Açık not yoksa sayı 0. Varyantsız ürün geneli satırına not ekleme. Bu alanda ad, müşteri veya paket kimliği dönme. Ürün sınırı 200 olarak kalsın.
- [ ] Aynı iki sınıfla `S(LicensesWpfStockPullControllerTests)` yeşil olsun. Her iki elle kapatma durumunda yalnız açık sayı düşsün. Giriş, sayım farkı, defter, masaüstü yanıtı ve stok imleci değişmesin.
- [ ] LiveDeck'te commit et · `feat(panel-api): stok yanıtında varyantın açık not sayısını göster`.

### G27 · Bekleyen değişimleri listele ve iki kapatma kararını kabul et — 2 saat

**Dosyalar** — `S/Controllers/Panel/PanelReturnsController.cs`, `S/Services/Returns/ReturnQueries.cs`, `ReturnContracts.cs`, `+T/Controllers/Panel/PendingExchangeRelationalTests.cs`, `T/Auth/StockStaffEndpointInventoryTests.cs:32–85,104–114`. Kapsam G22, sayfalama örneği `S/Controllers/Licenses/LicensesWpfStockPullController.cs:105–119,135–137`.

**Arayüzler** — **Tüketir** G22, G25 ve `CloseExchangeRequest(PendingExchangeStatus Status)`. **Üretir** yeni `GET /api/panel/returns/pending-exchanges` için `Task<IActionResult> PanelReturnsController.PendingExchanges(Guid? customerId, DateTimeOffset? afterAt, Guid? afterId, int take = 50, CancellationToken ct = default)` ve `POST /api/panel/returns/pending-exchanges/{id:guid}/close` için `Task<IActionResult> PanelReturnsController.CloseExchange(Guid id, CloseExchangeRequest req, CancellationToken ct)`. Liste `PendingExchangePage(PendingExchangeDto[] Items, DateTimeOffset? NextAt, Guid? NextId)`, satır `PendingExchangeDto(Guid Id, Guid CustomerId, string Name, string Code, Guid ProductVariantId, string? Size, string? Color, DateTimeOffset CreatedAt)`.

- [ ] SQL `Bekleyenler_Sayfa_TekZaman_IkiLisans` ve `NotKapat_Yetki_IkiDurum` yaz. Aynı zamanda açılmış 51 nottan ilk 50'sini ve kalanı getir. İlk sayfanın son notu arada kapansa da sonraki kaydı atlama. Müşteri filtresini, iki lisansı, stok rolünü, iki kararın tekrarını ve yarışını dene. Açık sayı dışında stok değerleri, ilk sipariş, alacak ve mesaj aynı kalsın.
- [ ] `S(PendingExchangeRelationalTests, StockStaffEndpointInventoryTests)` çalıştır. Eksik uç, atlanan sayfa veya ikinci kararla kırmızıyı gör.
- [ ] İki eylemde G22 kapsamı ve stok iznini uygula. Lisans, açık durum ve varsa müşteri filtresini sayfalamadan önce uygula. Müşterisiz listede tüm lisansı, müşteri seçilince asıl satır ve kopyalarını tara. `(CreatedAt, Id)` artan sırada yalnız imleçten büyük kayıtları getir. Yarım imleci reddet. Sayfa boyutu 1–100, devam varsa son dönen satırdan ikili imleç üret. Telefon, tutar ve kaynak satış kimliği gönderme. Kapatmada yalnız `Dispatched` veya `Cancelled` metinlerini kabul et. G25 ile başarı veya aynı karar 204, farklı son karar 409, geçersiz durum 400, başka lisans 404 olsun.
- [ ] İlk iki sınıfla `S(PendingExchangeServiceTests, StockStaffScopeTests, PanelControllerConventionTests)` yeşil olsun. İki karardan sonra da satır açık listeden düşsün. Sonradan pasif olan varyantta kayıt anındaki beden ve renk okunabilsin.
- [ ] LiveDeck'te commit et · `feat(panel-api): bekleyen notları listele ve kararı kaydet`.

### G28 · İade, not, stok ve bildirim niyetini birlikte kaydet — 2,5 saat

**Dosyalar** — `+S/Services/Returns/ReturnService.cs`, `ReturnContracts.cs`, `ReturnQueries.cs`, `+T/Services/Returns/ReturnServiceTests.cs`. İşlem örneği `S/Services/Sync/Commands/SalesCommandService.cs:201–229,243–256`.

**Arayüzler** — **Tüketir** G07–12, G17, G23–25 ve yeni `SaveReturnRequest(Guid BatchId, Guid CustomerId, ReturnLineRequest[] Lines, bool? OurFault, decimal? ShippingFee, int SettingsVersion)` ile `ReturnLineRequest(Guid OrderId, int Version, ReturnKind Kind, bool? RefundDamaged, Guid? NewVariantId)`. **Üretir** `Task<ReturnResultDto> ReturnService.SaveAsync(Guid licenseId, Guid ownerId, Guid? operatorId, SaveReturnRequest request, CancellationToken ct)` ve `ReturnResultDto(Guid BatchId, ReturnTotals Totals, Guid[] ExchangeNoteIds, string Message, string MessageStatus)`.

- [ ] SQL `Kaydet_HepYaDaHic`, `Iade_SatildiKalir` ve `Degisim_YalnizNot_KipBagimsiz` yaz. İki kipte de 1000 ₺ değişimde kaynak +1, hedef 5 olarak sabit, tek +850 ₺ ve tek açık not bekle. İki değişimde iki nota karşılık bir 1850 ₺ alacak olsun. Bir normal iade, iki hasar yanıtı ve iptalli teslimi de dene. Yeni satış, yayın, kargo, ödeme veya ek bakiye hareketi oluşmasın. Notun, hareketin ya da son SQL yazımının hatasında hiçbiri kalmasın.
- [ ] `S(ReturnServiceTests)` çalıştır, kısmi kayıt veya eksik notla kırmızıyı gör.
- [ ] G17 kilitlerini al. Lisans damgasını, aktörü, tek asıl müşteriyi, farklı sipariş kimliklerini, güncel sürümü, G23 uygunluğunu ve G08 ödeme kanıtını yeniden oku. Hata yanıtı zorunludur, para yanıtı yalnız hasarlıya, yeni varyant yalnız değişime aittir. Değişimde hedefin kaynak ürünün farklı ve etkin bir varyantı olduğunu doğrula. İstemciden fiyat veya stok miktarı alma. Ayar veya satır sürümü bayatsa 409. G07'yi çalıştır. Kaynak satıra teslimi damgala, `SyncVersion` artır. `CancelledAt` ve `CancelReason` aynı kalsın. G12 dönüş ve fireyi, G24 tek alacağı, G25 her değişim satırı için bir açık not hazırlasın. Paketin değişim içerip içermediğine ve G24'ün iade sonrası toplamına göre G09 metnini bir kez oluştur. Metni, şablon parametrelerini ve varsa hat kimliklerini paketle sakla. Hat yoksa `CopyOnly`, varsa `Pending`. Tek SQL işlemi kesinleşene kadar dış çağrı yapma.
- [ ] `S(ReturnServiceTests, PendingExchangeServiceTests, ReturnBalanceWriterTests, StockLedgerWriterTests)` yeşil olsun. Sonucu ayrı bağlamdan kontrol et. Not kaydı ve sonradan kapanması ilk siparişi iptal etmesin. Hedef varyantta stok hareketi sayısı aynı kalırken G26 açık sayısı artsın.
- [ ] LiveDeck'te commit et · `feat(returns): iade ve değişim notunu tek işlemde kaydet`.

### G29 · İkinci kaydı reddet ve kaybolan sonucu okut — 2,5 saat

**Dosyalar** — `S/Controllers/Panel/PanelReturnsController.cs`, `S/Services/Returns/ReturnService.cs`, `T/Controllers/Panel/PanelReturnsControllerTests.cs`, `T/Auth/StockStaffEndpointInventoryTests.cs:32–85`, `+T/Controllers/Panel/PanelReturnsConcurrencyTests.cs`. Gerçek sunucu `T/TestHelpers/RelationalApiFactory.cs:14–18`.

**Arayüzler** — **Tüketir** `Guid TenantClaims.GetTenantCustomerId(this ClaimsPrincipal principal)`, `Guid? TenantClaims.GetOperatorId(this ClaimsPrincipal principal)` ve G28. **Üretir** `Task<IActionResult> PanelReturnsController.Save(SaveReturnRequest req, CancellationToken ct)` için `POST /api/panel/returns`, `Task<IActionResult> PanelReturnsController.Result(Guid batchId, CancellationToken ct)` için `GET /api/panel/returns/{batchId:guid}`. İki başarılı yanıt da `ReturnResultDto` verir. G22–23, G27 ve bu iki uçta eylem bazlı stok rolü izni vardır.

- [ ] SQL `KesisenPaketler_TekKazanan` yaz. İki bağımsız istemci ortak bir satır içeren iki ayrı paket göndersin. Bir başarı, bir 409, tek iade alacağı, tek not, hedefte sıfır hareket, tek mesaj, kaybedenin özgün satırında sıfır etki bekle. `AyniPaket_Ret_SonucOkunur` aynı kimliğin aynı veya farklı gövdeyle ikinci kaydını reddetsin. GET hiçbir yazma yapmasın. `Kopya_KayitMetni_Degismez` ile her iki son karardan sonra da ilk metni bekle. `DogrudanPost_Uygunluk` ve `IptalVeIade_TekEkonomikSonuc` aşağıdaki tüm örnekleri kapsasın.
- [ ] `S(PanelReturnsConcurrencyTests, PanelReturnsControllerTests)` çalıştır, eksik uç ve yarış için kırmızıyı gör.
- [ ] Lisans ve aktörü oturumdan çöz. Biçim veya satır tekrarı 400, kapsam dışı 404, daha önce işlenmiş satır, artık uygun olmayan hedef ve sürüm çakışması 409 olsun. Koşullu güncelleme sıfır satır etkilerse veya bilinen paket benzersizliği çakışırsa işlemi geri al. Diğer SQL hatalarını gizleme. Sonucu yalnız aynı lisansın sahibine veya işlemi yapmış operatöre aç. GET ilk paket tutarlarını, oluşturulan not kimliklerini, sabit metni ve gönderim durumunu dönsün. Açık not listesini ve bakiyeyi yeniden okumadan yanıtla. İki eylemi izin envanterine ekle.
- [ ] Aynı testler ile `S(StockStaffScopeTests, StockStaffEndpointInventoryTests, PanelControllerConventionTests)` yeşil olsun. SQL yarışlarında satış katkısı, alacak, net stok, hareket ve mesaj sayısını bağımsız bağlamdan oku.
- [ ] LiveDeck'te commit et · `feat(panel-api): iade kaydını ve sonucunu tekilleştir`.

- Listeye gitmeden POST ile ayrı ayrı ücret, geçici yedek, `BeforeShipment`, yanlış dosya, işlenmiş satır ve başka müşterinin siparişini gönder. Geçerli + geçersiz karışımında stok, bakiye, not, paket ve mesajın hiçbirini yazma. Aynı varyant, başka ürün, pasif hedef ve eksik varyantı doğrudan POST ile reddet. Uygun satışta Mod On, Mod Off ve devredilmemiş yayında iade, değişim ve iki hasarlı yanıtı başarılı olsun.
- SQL Server'da iki kilit sırasını da zorla. İptal kazanırsa 1000 ₺ satış katkısı 0, stok −1 kalır. Eski sürümlü iade 409 alır. Güncel fiziksel teslimde stok 0, alacak 0. İade kazanırsa katkı 1000 ₺, stok 0 ve tek 850 ₺ alacak kalır. Bayat iptal ödeme etkisini tekrar değiştiremez. Tekrarda da satış + iade için tam iki stok hareketi kalsın. Komut, v1 ve v2 yollarını izinli bağlamlarında ayrı sına.
- SQL `IkiKip_NotSatisElleKapat_UctanUca` ile gerçek POST'tan başla. Mod Off'ta ve Mod On'dan Off'a geçişte ayrı ayrı 5 adetlik hedefe not aç. Miktar 5, açık sayı 1. Olağan satışla 4 ve 1, “Gönderildi” ile 4 ve 0 bekle. Başka bir örnekte satışsız “İptal” ile 5 ve 0 kalsın. Tekrarlar +850 ₺ alacağı, defteri veya mesajı değiştirmesin.
- SQL `EskiIptal_Hasar_IkiYanit_TekFire` için damga öncesi Shipped satışta −1 Sale ve +1 CancelReturn oluştur. Etkinleştirdikten sonra iki ayrı siparişte Hasarlı için Evet ve Hayır dene. Her birinde alacak 0 ₺, tek −1 Waste, net −1, üç hareket ve değişmemiş iptal alanları bekle. Aynı paketi ve farklı paketle aynı satırı tekrarla. İki senkron turunda da hareket sayısı üç kalsın. Kontrol olarak eski telafisiz net −1'de yalnız 0 Waste bekle.

### G30 · Kesinleşmiş WhatsApp mesajını lisansın hattından gönder — 3 saat

**Dosyalar** — `+S/Services/Returns/ReturnNotificationJob.cs`, `S/Domain/WhatsAppAccount.cs:13–22,41`, `S/Services/WhatsApp/WhatsAppMessagingService.cs:42,150–179`, `S/Services/WhatsApp/WhatsAppAccountService.cs:87–133`, `S/Program.cs:452–463,1066–1072,1480–1486`, `+T/Services/Returns/ReturnNotificationJobTests.cs`. Katalog `S/Services/WhatsApp/WhatsAppTemplateCatalog.cs:27–40,48–53`.

**Arayüzler** — **Tüketir** `Task<WhatsAppWabaContext?> WhatsAppAccountService.ResolveWabaContextAsync(Guid licenseId, CancellationToken ct)`, `Task<GraphResult<IReadOnlyList<WabaTemplate>>> IWhatsAppTemplateCatalog.ListApprovedAsync(string wabaId, string businessToken, CancellationToken ct)`, `Task<WhatsAppMessagingService.SendOutcome> WhatsAppMessagingService.SendTemplateAsync(Guid licenseId, string toPhone, WhatsAppTemplate template, string origin, CancellationToken ct)`. **Üretir** `Task ReturnNotificationJob.RunAsync(CancellationToken ct)` ve `Task<WhatsAppMessagingService.SendOutcome> WhatsAppMessagingService.SendTemplateAsync(Guid licenseId, string toPhone, WhatsAppTemplate template, string origin, ReturnSender expected, CancellationToken ct)`.

- [ ] SQL `HatYok_MetinHazir_SifirGonderim`, `OnayliSablon_IkiCalisan_TekGonderim` ve `GonderimSonucuBelirsiz_TekrarYollamaz` yaz. Sahte göndericiyle 850 ₺ bakiye metnini, kopyanın birebir eşliğini, reddi ve işlem geri alındığında sıfır çağrıyı sına. `AyniWaba_YeniNumara_Kopyala` ile aynı WABA'da hat veya hesap değişsin. Ayrı SQL bağlantılarıyla sahiplenme yarışı, süresi dolan sahip, eski çalışanın geri gelişi ve sağlayıcı kabulünden sonra SQL hatasını ayrı sına. `Mesaj_KayitAnindaSabit` testinde +850 ₺ alacaktan sonra notu gönderildi veya iptal olarak kapat. Kartı ayrıca değiştir. Kapatma gönderimden önce, sırasında veya sonra olsa da saklanan metin, 850 ₺ parametresi ve kopya değişmesin. Kendiliğinden ikinci bildirim çıkmasın.
- [ ] `S(ReturnNotificationJobTests)` çalıştır. İkinci çalışanın da gönderebildiği durumu kırmızı gör.
- [ ] Hangfire işi kesinleşmiş `Pending` kaydını atomik `Claimed` geçişiyle sahiplensin. Geçerli sahiplik kimliği ve süresi yalnız bir çalışana `Sending` geçişi versin. Yalnız gerçek sağlayıcı, etkin lisans hattı, izinli güncel müşteri, geçerli telefon, sahip onayı ve Meta'da onaylı ad, dil, gövde ve parametre eşleşmesinde gönder. Yalnız paketin kayıt sırasında saklanan şablonunu ve parametrelerini kullan. Gönderimde not durumunu veya bakiyeyi sorgulama, metni yeniden oluşturma. Son karar bildirim işini tetiklemez. Gönderimden hemen önce aynı lisansın etkin hesabında `AccountId`, `WabaId` ve `PhoneNumberId` üçlüsünü yeniden doğrula. Doğrulanan telefonun bağlamını doğrudan göndericiye geçir. Değişiklikte HTTP çağrısı yapmadan `CopyOnly` seç. Genel hesaba düşme. Eksikte veya kesin rette `CopyOnly`, kabulde `Sent` ve ileti kimliği yaz. Yalnız süresi dolmuş `Claimed` kaydını yeni sahiplik kimliğiyle geri al. Dış çağrıdan hemen önce `Sending` durumunu kalıcılaştır. Gönderim süresi aşılmış `Sending` veya sonucu bilinmeyen çağrıda `Unknown` göster, kendiliğinden tekrar yollama.
- [ ] `S(ReturnNotificationJobTests, ReturnServiceTests)` yeşil olsun. Gönderim hatası satışı, iadeyi veya bakiyeyi değiştirmesin. Günlüklere alıcıyı ve mesajı yazma.
- [ ] LiveDeck'te commit et · `feat(whatsapp): kesinleşen iade bildirimini lisans hattına bağla`.

### G31 · Panel isteklerini ve önbelleği oturuma bağla — 1,5 saat

**Dosyalar** — `+P/api/returns.ts` ve `+P/api/returns.test.ts`. Örnekler `P/api/client.ts:6–27`, `P/auth/store.ts:11–20,233–257`, `P/api/stock.ts:56–110` ve `P/api/customerBalance.ts:34–36,110–145`.

**Arayüzler** — **Tüketir** G22–23, G27–29 JSON sözleşmeleri, `apiClient` ve `checkedAdapter(client: AxiosInstance, check: () => void): AxiosAdapter`. **Üretir** `searchReturnCustomers(query: string, signal?: AbortSignal): Promise<ReturnCustomerDto[]>`, `getReturnOptions(id: string): Promise<ReturnOptionsDto>`, `saveReturn(req: SaveReturnRequest, generation: number): Promise<ReturnResultDto>`, `getReturnResult(batchId: string): Promise<ReturnResultDto>`, `getPendingExchanges(customerId?: string, after?: { at: string, id: string }, signal?: AbortSignal): Promise<PendingExchangePage>` ve `closeExchange(id: string, status: "Dispatched" | "Cancelled", generation: number): Promise<void>`. Türler aynı dosyada camelCase, kimlik ve tarihler metin, tür `"Refund" | "Exchange" | "Damaged"`.

- [ ] `IadeSozlesmesi_401_AyniPaket` ve `NotKapat_OturumDegisti_Gonderme` yaz. Altı yolu, arama gövdesini, ayar sürümünü, paket kimliğini, `newVariantId` ve `exchangeNoteIds` alanlarını, iki parçalı imleci, iki son kararın `{ status }` gövdesini ve 204'ü sına. İstek bakiye, fiyat, lisans ve operatör belirlemesin. Hesap değişirse önceki isteği veya imleci taşıma.
- [ ] `P(api/returns.test.ts)` çalıştır, yanlış yol veya eksik kontrolle kırmızıyı gör.
- [ ] `useSaveReturn(): UseMutationResult<ReturnResultDto, Error, SaveReturnRequest>` ekle. 401'de G06'yı kullan. Yazımlarda oturum kuşağını gönderim anında doğrula. Bağlantısız kaydı sonradan sessizce gönderme. Başarıda aynı oturumun bekleyen notlarını ve `stock` sorgularını yenile. Yalnız paket kaydında iade adaylarını ve `customer-balance` sorgusunu da geçersiz kıl. Stok rolüne kapalı veriyi getirme.
- [ ] `P(api/returns.test.ts, api/refreshSession.test.ts)` yeşil olsun. 409 yeni kayıt üretmesin. Hesap değişiminde önceki liste veya yanıt görünmesin.
- [ ] OrderDeck-Mobile'da ayrı commit et · `feat(panel): iade ve not isteklerini oturuma bağla`.

### G32 · İade geldi ekranını menüden aç ve müşteri bul — 2 saat

**Dosyalar** — `P/router.tsx:85–109`, `P/lib/nav.ts:21–58`, `P/screens/DahaFazlaScreen.tsx:104–110`, `+P/screens/IadeGeldiScreen.tsx`, `+P/screens/IadeGeldiScreen.test.tsx`, `P/lib/nav.test.ts:14–29`, `P/components/SideNav.test.tsx:36–40`, `P/screens/DahaFazlaScreen.test.tsx:36–45`. Karşılaştır `P/screens/AramaScreen.tsx:16–21`.

**Arayüzler** — **Tüketir** G31 arama ve liste, `useDebounced<T>(value: T, ms = 300): T` (`P/lib/useDebounced.ts:11`), `formatTl(amount: number): string`, `formatDateTime(iso: string): string` (`P/lib/format.ts:7,11`). **Üretir** yeni `IadeGeldiScreen(): React.JSX.Element`, `/iade-geldi` rotası, mevcut `navItemsForRole(role: OperatorRole): NavItem[]`.

- [ ] `IadeGeldi_StokRolunde_AdVeTelefonlaListeler` yaz. Arama iki karakterden ve 300 ms beklemeden önce gitmesin. Seçilen kişinin fotoğrafı olan ve olmayan iki satırında ürün kodu, beden, kargo tarihi, 1000 ₺ fiyat ve varsa önceki iptal görünsün. Hızla müşteri değişince eski yanıt ve seçim kaybolsun.
- [ ] `P(lib/nav.test.ts, screens/IadeGeldiScreen.test.tsx)` çalıştır, eksik bağlantıyla kırmızıyı gör.
- [ ] `/iade-geldi` yolunu oturum altına ekle. Stok rolünde Stok ilk, Çıkış son kalsın. Sahip ve diğer elemanlarda Daha → Stok grubuna bağlantı ekle. Aynı ekranda ad veya telefon girişiyle müşteri seçtir. Yüklenirken, sonuç bulunamadığında ve hata durumunda açıklama göster. Hata halinde yeniden deneme sun. Kısıtlı rol genel aramaya gitmesin.
- [ ] İlk ikiliyle `P(components/SideNav.test.tsx, components/BottomNav.test.tsx, screens/DahaFazlaScreen.test.tsx)` yeşil olsun. Sahipte beş sekme korunsun (`P/components/BottomNav.test.tsx:36–43`).
- [ ] OrderDeck-Mobile'da ayrı commit et · `feat(panel): iade geldi ekranında müşteriden siparişe git`.

### G33 · Satırları elle veya barkodla seç — 2 saat

**Dosyalar** — `+P/components/returns/ReturnLines.tsx`, `+P/components/returns/ReturnLines.test.tsx` ve `P/screens/IadeGeldiScreen.tsx`.

**Arayüzler** — **Tüketir** `ReturnOptionsDto` ve `ReturnLineRequest` (G31). **Üretir** `ReturnLines(props: ReturnLinesProps): React.JSX.Element`. `ReturnLinesProps` içinde `options: ReturnOptionsDto`, `value: ReturnLineRequest[]` ve `onChange(lines: ReturnLineRequest[]): void` bulunur.

- [ ] `AyniBarkod_IkiSiparis_SecimBekler` ve `Etiketsiz_KarisikPaket_SatirlarBagimsiz` yaz. Tek eşleşme işaretlensin, tekrar okutma kaldırmasın. İki eşleşmede iki satır da kendiliğinden seçilmesin. Bilinmeyen barkod seçimi bozmasın. Elle bir İade, bir Değişim ve iki Hasarlı seçilebilsin. `HasarSorusu_SatirBazinda_IptalSifir` ile hasarlıların biri Evet, biri Hayır olsun. İptalli satırda Evet'in de 0 ₺ verdiğini göster.
- [ ] `P(components/returns/ReturnLines.test.tsx)` çalıştır, çift eşleşme ve eksik yeni varyantla kırmızıyı gör.
- [ ] Satır anahtarı sipariş kimliği olsun. Her Hasarlı satırında “Para iade edilsin mi?” sorusunu yanıtsız başlat. Tür değişince yanıtı temizle. İptalli satırda “Bu sipariş daha önce iptal edildi. Ürün teslim alınacak, bakiyeye 0 ₺ yazılacak.” açıklaması seçimden önce ve özette görünsün. Barkod metnini baştaki sıfırlarla koru. Okuyucunun Enter tuşu paketi kaydetmesin. İlgili müşterinin satırlarıyla eşleştir. Değişimde yeni beden veya renk zorunlu olsun, tür değişince önceki varyantı temizle. Etkin seçenek yoksa nedeni göstererek yalnız değişimi kapat. Seçenek varsa iki kipte de “Seçilen beden veya renk not alınacak. Satışı sonraki yayında mağaza sahibi yazacak.” bilgisini göster. Seçimi `newVariantId` ile gönder. Dokunma ve klavye ile aynı işlemler yapılabilsin.
- [ ] `P(components/returns/ReturnLines.test.tsx, screens/IadeGeldiScreen.test.tsx)` yeşil olsun. Barkodsuz işlem, renk seçimi, aynı üründen iki farklı satıra iki not ve işaret kaldırmayı doğrula.
- [ ] OrderDeck-Mobile'da ayrı commit et · `feat(panel): iade satırlarını elle veya barkodla seç`.

### G34 · Paketi kaydet, alacağı ve kopyalanabilir metni göster — 2 saat

**Dosyalar** — `P/screens/IadeGeldiScreen.tsx`, `P/screens/IadeGeldiScreen.test.tsx`, `+P/components/returns/ReturnResult.tsx`, `+P/components/returns/ReturnResult.test.tsx`.

**Arayüzler** — **Tüketir** G31 `useSaveReturn()`, `getReturnResult(batchId: string): Promise<ReturnResultDto>` ve G33. **Üretir** `ReturnResult(props: { result: ReturnResultDto }): React.JSX.Element`, `IadeGeldiScreen(): React.JSX.Element` içinden gösterilir.

- [ ] `Kaydet_PaketSorusu_VeHasarYanitlari` ve `YanitiKayip_SonucuBul_Kopyala` yaz. “Hata bizden mi?” paket başına bir kez sorulsun. Hayır ve 150 ₺ ile 850 ₺ alacak ve bir bekleyen değişim, Evet ile 1000 ₺ alacak bekle. Karışık pakette +1850 ₺ ve tek not göster. Hasarlı Hayır yalnız fire, Evet 850 veya 1000 ₺, iptallide iki yanıt da 0 ₺ olsun. Hat yoksa G09 metni kopyalansın. 16. dakikada form korunarak kayıt bitsin.
- [ ] `P(screens/IadeGeldiScreen.test.tsx, components/returns/ReturnResult.test.tsx)` çalıştır, çift tıklama ve eksik ücretle kırmızıyı gör.
- [ ] Ayardaki 150 ₺ değiştirilebilir olsun. Değişiklik lisans ayarını yazmasın. Hata bizdeyse dönüş ücretsiz görünsün. Alacaksız dönüşte ücret isteme. Eksik hasar yanıtı veya varyantla kaydetme. 0,005 ₺ girişini yuvarlamadan reddet. G08 uyarısını göster. Aynı paket için elle ikinci iade girilmemesini belirt. İlk gönderimde paket kimliğini sabitle, düğmeyi kilitle. Yanıt kaybında aynı kimlikle sonucu oku. Çakışmada sonuç yoksa listeyi yenile. Başarıda sunucudan gelen iade matrahını, kesintiyi, eklenen alacağı, pakette oluşturulan not sayısını ve mesajını göster. İşlenen satırları listeden çıkar.
- [ ] Aynı ikili ve `P(api/returns.test.ts)` yeşil olsun. Bekleyen mesajda sonucu sorgula. `CopyOnly` için kayıt anındaki metni kopyala, pano izni yoksa seçilebilir göster. Not sonradan kapansa bile kopya aynı kalsın. `Unknown` için göndermeden önce kontrol uyarısı ver. `Sent` durumunda tekrar gönderme.
- [ ] OrderDeck-Mobile'da ayrı commit et · `feat(panel): iade sonucunu ve değişim notunu göster`.

### G35 · İadeyi ve iki fire miktarını doğru göster — 1 saat

**Dosyalar** — `P/api/stock.ts:16–24`, `P/lib/stockReason.ts:5–14`, `P/lib/stockReason.test.ts:5–14`, `P/components/stock/StockMovementList.tsx:5–19,34–49`, `P/components/stock/StockMovementList.test.tsx:15–29`.

**Arayüzler** — **Tüketir** `useStockMovements(productId: string | null, take = 100): UseQueryResult<StockMovement[], Error>` (`P/api/stock.ts:82–87`) ve G11 sayıları. **Üretir** `stockReasonLabel(reason: number): string` ve `StockMovementList({ productId, variantLabels }: Props): React.JSX.Element`.

- [ ] `IadeArtiBir_FireStoguArtirmaz` yaz. 5 için “İade” ve +1, 6 için miktar 0 iken “Fire” ve “Stok değişmedi”, miktar −1 iken “Fire” ve “−1” bekle. Eski 2 “İptal/İade” kalsın. Bilinmeyen 9 bugünkü gibi gösterilsin.
- [ ] `P(lib/stockReason.test.ts, components/stock/StockMovementList.test.tsx)` çalıştır, bilinmeyen neden ve yeşil +0 ile kırmızıyı gör.
- [ ] İki etiketi ve tür açıklamasını güncelle. `S/Controllers/Panel/PanelStockController.cs:97–128` sayısal nedeni döndürüyor, stok rolünün sipariş kimliği maskesini koru. Sıfır miktarlı firede nötr metin göster, zamanı ve varyantı koru.
- [ ] `P(lib/stockReason.test.ts, components/stock/StockMovementList.test.tsx)` yeşil olsun. Eski iptalden sonraki −1 firenin satış etiketi almadığını ve değişim notunun hareket listesine girmediğini doğrula.
- [ ] OrderDeck-Mobile'da ayrı commit et · `feat(panel): stok geçmişinde sıfır ve eksi fireyi ayırt et`.

### G36 · Panelde varyantın açık not sayısını göster — 1,5 saat

**Dosyalar** — `P/api/stock.ts:9–13,56–75`, `P/components/stock/StockList.tsx:17–37,58–60,71–106`, `StockEntryForm.tsx:15–38,81–95,102–117`, `P/screens/StokUrunScreen.tsx:29–58,80–84,130–150`. Testler `P/api/stock.test.tsx:38–60`, `P/components/stock/StockList.test.tsx:52–99`, `StockEntryForm.test.tsx:64–99,116–121` ve `P/screens/StokUrunScreen.test.tsx:99–147`.

**Arayüzler** — **Tüketir** G26, `useStockBalances(productIds: string[]): UseQueryResult<StockBalance[], Error>` ve `StockBalance.reservedCount?: number | null`. **Üretir** `StockList({ q }: Props): React.JSX.Element`, `StokUrunScreen(): React.JSX.Element`, `StockEntryForm(props: Props): React.JSX.Element` için isteğe bağlı `reservedCount?: number`.

- [ ] `Varyant_Ayrilmis_SayimDegismez` yaz. Aynı üründe iki varyantın açık sayıları 2 ve 1 olsun. İlkinde 5 ile “ayrılmış: 2”, ikincisinde 0 ile “ayrılmış: 1”, ürün listesinde toplam “ayrılmış: 3” görünsün. Ürün geneli satırında sayı tekrar eklenmesin. Bir not kapandığında 5 sabit kalıp açık sayı 1'e insin.
- [ ] `P(screens/StokUrunScreen.test.tsx, components/stock/StockList.test.tsx)` çalıştır. Yalnız defter miktarı gösterildiğinde kırmızıyı gör.
- [ ] Detayda varyant kimliğiyle, listede ürün kimliğiyle açık sayıları topla. Her varyantta “ayrılmış: N” bilgisini giriş ve sayım kiplerinde göster. Eski yanıtta alan yoksa bilgiyi gizle. Yeni yanıttaki 0 değerini koru. `quantity`, `current`, stok rengi ve sayım girdisi defter miktarını kullanmaya devam etsin. `reservedCount` yalnız gösterimde kullanılır.
- [ ] İlk ikili ve `P(api/stock.test.tsx, components/stock/StockEntryForm.test.tsx)` yeşil olsun. Giriş ve sayım gövdelerinde açık sayı bulunmasın. Tüm listeyi çekmeden sayfadaki ürünlerle çalışsın.
- [ ] OrderDeck-Mobile'da ayrı commit et · `feat(panel): stok satırlarında açık değişim sayısını göster`.

### G37 · Bekleyen değişimleri panelden elle kapat — 2 saat

**Dosyalar** — `P/screens/IadeGeldiScreen.tsx`, `P/screens/IadeGeldiScreen.test.tsx`, `+P/components/returns/PendingExchanges.tsx`, `+P/components/returns/PendingExchanges.test.tsx`, `P/api/returns.ts`. Oturum ve önbellek örneği `P/auth/store.ts:89–108,233–257`, `P/api/stock.ts:82–94,109–110`.

**Arayüzler** — **Tüketir** G31 `getPendingExchanges(customerId?: string, after?: { at: string, id: string }, signal?: AbortSignal): Promise<PendingExchangePage>`, `closeExchange(id: string, status: "Dispatched" | "Cancelled", generation: number): Promise<void>` ve G32 ekranı. **Üretir** `PendingExchanges(props: { customerId?: string }): React.JSX.Element` ve `useCloseExchange(): UseMutationResult<void, Error, { id: string, status: "Dispatched" | "Cancelled" }>`.

- [ ] `Bekleyenler_Sayfa_FiltreVeYenile` ve `NotuKapat_GonderildiVeyaIptal` yaz. Müşteri seçmeden 51. satıra eriş. Seçilen kişide yalnız kendi beden ve renkleri görünsün. İlk sayfadaki elle kapatma sonraki sayfayı kaydırmasın. Satış girilmiş olsa bile not açık kalsın. Her iki düğmeyi ayrı sına. Çift tıklama tek istek yollasın. İki terminalde farklı kararlarda ikinci kapanış yazılmasın. Hesap değişince eski notlar kaybolsun.
- [ ] `P(components/returns/PendingExchanges.test.tsx, screens/IadeGeldiScreen.test.tsx)` çalıştır. Eksik devam sayfası ve eski sonuçla kırmızıyı gör.
- [ ] İade geldi içinde “Bekleyen değişimler” sekmesi aç. Sahip ve stok elemanı tüm açık notları veya seçilen müşteriyi görebilsin. Müşteri, ürün kodu, istenen beden/renk ve zamanı göster. Oturum ve filtreye göre sayfala. İmleci aynen ilet, kimlikle tekilleştir. Yeni not, ekran odağı ve Yenile ile ilk sayfayı tazele. Yükleme, boş ve hata hallerini göster. Satırda “Gönderildi” ve “İptal” sun. İlkini olağan satış yazıldıktan sonra seçmeyi açıkla. İki eylem de yalnız notu kapatır. Kararı G31 ile gönder, beklerken iki düğmeyi kilitle. Başarıda açık listeden çıkar. 409 veya belirsiz yanıtta listeyi ve stok ekranındaki açık sayıları yenile. Defter miktarını yerelde değiştirme.
- [ ] Aynı ikili ve `P(api/returns.test.ts, components/stock/StockMovementList.test.tsx)` yeşil olsun. Başka müşteriye geçiş, iki kip, satıştan bağımsız elle kapatma, pasif varyant, 401 sonrası tek karar ve son sayfa da sınansın.
- [ ] OrderDeck-Mobile'da ayrı commit et · `feat(panel): bekleyen değişim notlarını listele ve elle kapat`.

### G38 · Yeni kuralı iki aşamada aç ve geri dönüşü sına — 3,5 saat

**Dosyalar** — `S/Program.cs:62–64,1024–1034`, `+S/Tools/EnableOrderReturns.cs`, `+T/Tools/ReturnRollbackRelationalTests.cs`. Dağıtım dayanağı `.github/workflows/license-server-deploy.yml:582–585,594–599,643` ve `deploy/scripts/rollback-license-server.sh:102–111`.

**Arayüzler** — **Tüketir** G10 lisans damgası, G14 `POST /api/v1/licenses/{licenseId:guid}/orders/sync` ile G29 kayıt ucu ve G27 not kapatma. **Üretir** Yeni işletim komutu `Task<int> EnableOrderReturns.RunAsync(LicenseDbContext db, Guid licenseId, TextWriter output, CancellationToken ct)` ve bir kez yazılan `License.StockCancellationEnabledAt`.

- [ ] SQL `GeriDonus_OnceUyum_SonraEtkin_OldOrdersSync` ve `NotDurumuVeMesaj_GeriDonusteKorunur` yaz. Aynı genişletilmiş veritabanında sırayla gerçek uygulama imajlarını başlat. İlk sürümü geri alıp eski HTTP yolundan yaz. Sonraki etkin sürümden uyumlu sürüme dönüp aşağıdaki olayları hem v1 hem v2 ile ikişer kez gönder. Her adımda net stok ve toplam hareket sayısını ayrı bağlantıyla oku.
- [ ] `S(ReturnRollbackRelationalTests)` çalıştır. Yeni sınıflandırma yazıldıktan sonra eski imajın gerçek senkron yolunun yanlış +1 ürettiğini yalıtılmış prova verisinde kırmızı gör.
- [ ] İlk imaj A, G10–30 içindeki bütün yeni okuma ve yazma kurallarını taşısın. Damga boşken yeni sınıflandırmayı ve iade kaydını açma. A'dan önceki imaja dönüş bu aşamayla sınırlı. Bu aşamada etkin olmayan kayıt ucunun bakiye ve defter yazmadığını da doğrula. İkinci dağıtım B'nin geri dönüş hedefi A olunca komutu lisans bazında çalıştır. G17 ile aynı lisans kilidinde, yalnız boş damgayı sunucu saatiyle doldur. Tekrar çağrı damgayı değiştirmesin. B → A dönüşü de bu damgayı ve aynı kuralları kullanır. Şema veya damga geri alınmaz.
- [ ] `S(ReturnRollbackRelationalTests, OrderReturnsMigrationTests, StockCancellationRelationalTests, PanelReturnsConcurrencyTests)` yeşil olsun. A öncesi imajla etkinleştirme öncesinde olağan iptal ve yeni satış çalışsın. B → A sonrasında `/ready` başarılı olsun, aşağıdaki tüm çiftler sabit kalsın. Aynı pakete ikinci POST reddedilsin, bakiye ve bildirim artmasın. B'de açılan iki nottan birinin olağan satışını A'da yaz. İki not yine açık olsun. Panelden birini “Gönderildi”, diğerini “İptal” ile kapat. B'ye dönüp kararları yinele. Açık sayı 0, hedefte yalnız tek satış −1, ilk alacaklar ve mesajlar sabit kalsın. A'da G15 ile G20 v1 örneklerini de tekrarla.
- [ ] LiveDeck'te commit et · `test(deploy): iade kuralını uyumlu geri dönüşten sonra etkinleştir`.

Olağan stok örneklerini bir satıştan (−1, 1 hareket) başlat. Kargo sonrası iptal ve iptalini geri alma ayrı ayrı (−1, 1), kargo öncesi iptal (0, 2) ve geri alma (−1, 3), fiziksel iade (0, 2), hasarlı (−1, 2) olsun. Sonuncu çift sıfır miktarlı tek fireyi içerir. Ayrı olarak eski Shipped iptalinden (0, 2) başlayıp fiziksel hasarla (−1, 3) bekle. Üçüncü hareket −1 Waste olmalı. Göçten önceki imajda yeni sınıfı sınayan kırmızı örnek geri dönüş hedefinin neden A olması gerektiğini gösterir. Bu imaja etkin veritabanıyla üretimde dönme.

## Doğrulama ve dağıtım sırası

**38 görev, toplam 79,5 kişi-saat.** LiveDeck 30 görev ve 64,5 saat, OrderDeck-Mobile 8 görev ve 15 saat. Tahmin testleri, SQL yarışlarını ve geri dönüş provasını kapsar. Sahip ve Meta onaylarını bekleme süresi hariçtir. En büyük belirsizlik eski kargo bağlarının ve v1 ile çalışan masaüstlerinin doğrulanmasıdır.

1. G01–03 ve G13 SATIS-01 kapsamıdır. G02–03'ü birlikte incele. G04–06'yı iade ekranından önce tamamla. G05 sunucusu G06 panelinden önce hazır olsun. Eski operatör oturumu yenileme bilgisini sonraki girişte alır.
2. G07–09 sözleşmelerinden sonra G10 göçünü üret. G11–21 stok ve iptal, G22–24 müşteri ve iade alacağı, G25–27 not kaydını, açık sayılarını ve elle kapatmayı hazırlar. G28 hizmetini HTTP'den bağımsız doğrula. G29 HTTP ve SQL yarışlarını, G30 sahte sağlayıcıyla bildirimi sınar. G31–37 ayrı panel deposundadır. G32–34 ve G37 bir ekran olarak teslim edilir.
3. Windows'ta `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj`, Docker açıkken `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj` ve panel dizininde `npx --no-install vitest run` ile bütün takımları doğrula. SQL testlerinin atlanmadığını denetle. G38 kapsamında A ve B'yi önce prova ortamında çalıştır. Genişletmede yalnız yeni tablolar, indeksler ve boş bırakılabilir alanlar ekle. Dağıtımın otomatik geri dönüşü göçü geri almaz. Daraltmayı eski okuyucular ve geri dönüş imajları kullanımdan kalktıktan sonra ayrı sürüme bırak.
4. Yayın penceresi dışında önce A'yı kural kapalı kur. Eski masaüstü aynı satış gövdesini gönderip mevcut mutlak stok yanıtlarını okuyabilsin. Yedek ve iptal uyarısı için WPF güncellemesini ayrı doğrula. G20 ile yerel iptal yazan bilgisayarlarda v1 yanıtının müşteri toplamını düzelttiğini dene. Yalnız eski satır listesini okuyabilen sürümleri bu işlem için güncelle. B'nin geri dönüş hedefi A olunca lisans damgasını aç, paneli yayınla. Notlar iki kipte de bilgisayar kapalıyken kaydedilebilir.
5. Canlı mesaj ve gerçek müşteri kullanmadan iki kipte G07 ve G11 örneklerini, karışık hasar yanıtlarını, iptalli dönüşü ve kayıp yanıtı dene. Yayın bilgisayarı kapalıyken 1000 ₺ değişimde +850 ₺ alacak, kaynakta +1, hedefte 5 adet, panelde “ayrılmış: 1” ve G09 metnini doğrula. Sonraki olağan satışla hedef 4 olsun, not açık kalsın. Panelden “Gönderildi” seçince 4 ve “ayrılmış: 0” gör. Satışsız “İptal” örneğinde 5 ve “ayrılmış: 0” bekle. Her iki kapanışta da defter, alacak ve mesaj aynı kalsın. Ardından farklı bir satışta G15 iptal ve geri alma dizisini tekrarla.
6. Stok kabulünü tur sayısıyla bitirme. G21'deki 60 saniye dolmadan yeni hareket görünmeyebilir. İlgili son `(CreatedAt, Id)` anahtarına kadar sayfala. İmleç bu anahtara ulaştığında veya onu geçtiğinde mutlak ürün ve varyant bakiyelerini doğrula. Fazladan bir turda hareket sayısı ve toplamlar değişmesin.
