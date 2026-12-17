# Eleman başına bölüm yetkisi — uygulama planı

**Amaç** — Lisans sahibi her elemanın görebileceği ve kullanabileceği panel bölümlerini dokuz kutucukla seçer ve sunucu değişikliği sonraki istekte uygular.

**Mimari** — `OperatorUser` dokuz seçimi tek sayıda saklar, API anahtar dizileri kullanır. Sunucu S05'in aynı sorgusunda elemanın lisansını, kutucukların açılışını ve maskeyi okur, gereken sürümü ve bölüm iznini denetler. Panel izinleri yeniden okur ve değiştiğinde menüyü, rotayı ve önbelleği birlikte yeniler.

**Yığın** — ASP.NET Core 10, EF Core 10, SQL Server, xUnit, Testcontainers, React 18, TypeScript 5, Vite, React Router, TanStack Query, Zustand, Capacitor, Vitest ve Testing Library.

**Tasarım yolu** — [docs/superpowers/specs/2026-12-17-eleman-yetki-kutucuklari-design.md](../specs/2026-12-17-eleman-yetki-kutucuklari-design.md) §§2–6. Sürüm geçişinde 17.12 gece alınan sahip kararı geçerlidir.

## Küresel kısıtlar

- Yetki eleman başına seçilir. Hazır rol paketi, işlem bazında veya okuma ve yazma için ayrı kutucuk yok.
- `payments` — Ödemeler · `/dekontlar` (Dekontlar ve Havaleler).
- `orders` — Siparişler ve kargo · `/siparisler`, `/siparisler/:sessionId`, `/bekleyen-kargolar`, `/alici-odemeli`, `/kargo-dosyalari`.
- `catalog` — Katalog · `/katalog`, `/katalog/urun/*`.
- `stock` — Stok · `/stok`, `/stok/urun/:productId`.
- `customers` — Müşteriler · `/musteriler`, `/musteriler/:customerId`, `/arama`.
- `whatsapp` — WhatsApp · `/whatsapp-sohbetler/*`, `/whatsapp-mesaj-sablonlari/*`, `/whatsapp-sablonlari`.
- `announcements` — Duyurular · `/duyurular/*`.
- `reports` — Raporlar · `/hizli-istatistik`, `/yayin-raporu`.
- `returns` — İade · İade geldi ekranı iade/değişim planıyla gelecek.
- Yalnız sahipte kalır — Ekip yönetimi (`/ekip` düzenleme), WhatsApp Bağla, SMS ve İYS kurulumu, Destek talepleri, Müşteri davet kodu.
- Sahip her zaman tam erişir. Sahip bir eleman satırı olamaz, kendini kilitleyemez ve hiçbir eleman sahip olamaz.
- Mevcut `staff` → 9 açık. Mevcut `stock` → yalnız `catalog` + `stock` açık. Mevcut ekranları koru.
- Yeni davette hiçbiri açık gelmez. Sahip seçer. Boş seçim geçerlidir.
- Ayrı maliyet kutucuğu yok. Ürün maliyeti yalnız `reports` açık olana görünür. Geçişte `staff` görür, `stock` görmez.
- Kutucuklar, sahibin davette veya düzenlemede ilk geçerli seçim dizisini kaydettiği lisansta açılır. Boş dizi de seçimdir. O andan itibaren bu lisansın tüm elemanları için güncel panel gerekir. Sahip (`Customer`) oturumuna sürüm şartı uygulanmaz.
- Kutucuklar açıkken elemanın `X-OrderDeck-Panel-Version` başlığı yoksa, okunamıyorsa veya eşiğin altındaysa HTTP 409, `panel-update-required` ve “Paneli güncelleyin” döner. Bu başlık kimlik veya yetki vermez.
- `Role` sütunu ve S05 kimlik doğrulaması korunur. Bölüm izninin tek kaynağı yeni sütundur. Rol mantığını daraltma ayrı bir adımdır.
- Her istekte `ValidateOperatorAsync` içindeki mevcut veritabanı okumasını kullan. Jetondaki yetkiye güvenme. Kapatılan bölüm sonraki istekte reddedilir.
- Varsayılan kapalıdır. Her panel eylemi tek bir açık kurala bağlıdır. İşaretsiz uç elemana kapalıdır ve envanter testini kırar.
- Paylaşılan okumada ilgili bölümlerden herhangi biri kendi görünümüne yeter. Sunucu istenen görünümün iznini ayrıca doğrular. Yetkisi kalkan görünüm yerine farklı biçimde 200 dönmez.
- Menü ve rozetler yetkiye göre süzülür. Eleman ilk açık bölüme girer. Kapalı adreste “Bu bölüme erişim yetkin yok” gösterilir. Hiçbiri açık değilse yalnız çıkış görünür.
- Sahip Ekip'te her elemanın dokuz kutucuğunu değiştirir. Sunucu doğrular. En az bir kullanılabilir bölümü olan eleman Ekip'i salt okunur görür, başkalarının yetkilerini göremez.
- WPF ve yetki değişikliği denetim günlüğü kapsam dışıdır. S21 masaüstü engeli sürer. Panel yolundaki iki masaüstü kargo işlemi ayrıca yalnız sahibe ayrılır. Mevcut davet ve silme kayıtlarını koru.
- Uygulama ve yayın sırası **stok düzeltmeleri → yetki → iade**. Bu sürüm `returns` anahtarını saklar. Altı ucu ve ekranı yetki sonrası `master` üzerinde iade planı bağlar.
- Her işlemde stok sonrası mevcut lisans kapsamını koru. Bölüm seçimi işlemin açılıp kapanmasını belirler. Eleman kaydının lisansı, hesabın diğer lisanslarındaki mevcut işleri daraltmaz.
- Göçte önce genişlet, sonra daralt. Dağıtımın otomatik geri dönüşü veritabanı göçünü geri almaz.
- LiveDeck PUBLIC. Kodda, belgede, günlükte ve testte gerçek kişi adı, telefon, IBAN, belirteç veya müşteri verisi kullanma. Sahte olsa dahi literal kimlik bilgisi yazma. Test anında rastgele üret (`T/Services/Auth/AdminLoginLockoutTests.cs:41`).

## İnceleme odağı

Bu beş durum tek uçlu izin ve ret testlerinden kaçabilir. Her satırdaki sınama aşağıdaki görevde yer alır.

| Gözden kaçabilecek hata | Kanıt |
|---|---|
| Yeni EF modeli, S05'in eski şema kurulumunda henüz eklenmemiş sütuna yazar. Yeniden yükseltme, bilerek sıfırlanmış satırı da eski role göre açar. | Y02 · `EskiSema_OncekiYazici_SifirTekrarAcilmaz` |
| Yetkisiz banka isteğinde kaynak filtresi yetki kontrolünden önce lisans arar. Başlığa göre 403 yerine 404 gelir. | Y08 · `BankaBasligi_YetkisizkenSorgulanmaz` |
| Eleman giriş yaptıktan sonra yalnız bağlı lisansında kutucuklar açılır. Başlıksız istek eski oturumla sürer veya sürüm reddi yenileme hakkını tüketir. | Y03 · `EtkinLisans_BasliksizYenilemeTuketmez` |
| Kapanmış sipariş ekranının ayrıntıları, hâlâ açık yayın raporuna aynı sorgu anahtarından veya geciken yanıttan geri gelir. | Y25 · `Rapor_GecGelenSiparisDetayiniKullanmaz` |
| Paylaşılan Android cihazında önceki sahibin bildirimi, bölümü olmayan elemana teslim edilir. | Y19 · `OrtakAndroid_SahiptenBosSecime_IletiHazirlanmaz` |

## Dosya yapısı

Uygulama tabanı, [stok düzeltmeleri](2026-12-16-stok-duzeltmeleri.md) birleşmiş `master`. Tasarım dalının tabanı `a0bb6f72`. Sunucu satırları `fix/stok-duzeltmeleri` dalının `fef7468e` sürümünden, panel satırları aynı adlı dalın `c39401b7` tabanlı çalışma ağacından alındı. Paneldeki satır numaraları stok dalında sürmekte olan form, sayfalama ve yapı denetimi değişikliklerini de içerir. S16–S24 için stok planındaki sonuçları esas al. Uygulamada S16 sayfalama, S17 `HasBroadcastCode`, S18 ürün formu, S21 masaüstü engeli ve S24 geri dönüş koşulları dahil birleşmiş durumu al. S05 ve S21'i yeniden yapma. Birleşme sırasında satırı eylem adıyla yeniden bul.

`+` yeni dosya veya sözleşmedir. Yeni test adları hedeftir. Yeni dosya için yazılan mevcut satır komşu örneği gösterir. Kısaltmalar depo kökünden başlar.

| Kök | İş ve dayanak |
|---|---|
| `S` = `OrderDeck.LicenseServer` | `S/Program.cs:662,1006–1007,1040,1655–1697` doğrulama, filtre ve göç. `S/Domain/OperatorUser.cs:14–34`, `S/Data/LicenseDbContext.cs:622–633` ve `S/Data/Migrations/LicenseDbContextModelSnapshot.cs:2110–2153`. |
| `F` = `S/Services/Auth` | `F/OperatorRoles.cs:8–29`, `F/TenantClaims.cs:28–35,45–79`, `F/StockStaffScopeFilter.cs:12–32`. Yeni `+F/PanelSection.cs`, `+F/PanelAccess.cs`, `+F/OperatorPanelVersion.cs` ve `+F/PanelAccessFilter.cs`. |
| `C` = `S/Controllers/Panel` | Tablodaki denetleyiciler, `C/PanelLicenseScope.cs:13–35`, `C/PanelBankLicenseScopeFilter.cs:15–52` ve `+C/PanelAccessController.cs`. Oturum için `S/Controllers/Auth/AuthController.cs:97–234`. |
| `T` = `OrderDeck.LicenseServer.Tests`, `TC` = `T/Controllers/Panel` | `T/Auth/StockStaffEndpointInventoryTests.cs:32–117`, `T/Auth/StockStaffScopeTests.cs:174–207,289–345`, `TC/PanelControllerConventionTests.cs:42–77`. HTTP için `T/TestHelpers/ApiFactory.cs:27` ve `T/TestHelpers/RelationalApiFactory.cs:14–22`. |
| `P` = OrderDeck-Mobile `apps/panel/src` | `P/auth/store.ts:11–22,394–437`, `P/api/client.ts:6–26`, `P/auth/role.ts:6–27`, `P/auth/useOperatorRole.ts:5–7`, `P/lib/nav.ts:21–58`, `P/router.tsx:42–136`, `P/screens/DahaFazlaScreen.tsx:52–181`, `P/screens/EkipScreen.tsx:17–230` ve ilgili test dosyaları. Yeni `+P/auth/access.ts`, `+P/api/access.ts`, `+P/auth/AccessGate.tsx` ve `+P/components/SectionCheckboxes.tsx`. |
| Sürüm ve etkinleştirme | `S/Domain/License.cs:46–47`, `S/Services/Sync/ClientVersion.cs:40–79`, `S/Services/Sync/SalesSyncOptions.cs:9–17,42`, `S/Program.cs:197–201,928–938` ve `deploy/docker-compose.yml:227–239` örnek alınır. Yeni ayar Y03'te, lisansın açıldığı an Y02, Y07 ve Y09'da tanımlıdır. Panelde `apps/panel/package.json:3`, `apps/panel/vite.config.ts:6–15` ve `P/config.ts:10–16` kullanılır. |

## Uç envanteri

Her satır bir HTTP fiili ve rota şablonudur. Üçüncü sütun sunucudaki HTTP özniteliğinin satırını ve eylemi, son sütun `P/` altındaki istemci tanımını gösterir. Denetleyiciler aksi yazılmadıkça `C/` altındadır. `—` panel istemcisinde tanım yok, `†` tanım var ama ekran tüketicisi yok, `★` eski stok izni anlamına gelir.

Mevcut 31 panel denetleyicisinde **108 eylem** var. **93** eylemin istemci tanımı var. Bunların **90** tanesi ekran, bileşen veya uygulama olayından doğrudan ya da bir kanca üzerinden çağrılıyor, **3** tanesi yalnız tanımlı. Kalan **15** eylem sadece sunucu envanterinde. Oturumun beş çağrısı ve anonim CSP raporu ayrı. Tablo bölüm kurallarını gösterir. Y03'ün sürüm denetimi kutucukları açılmış lisansın operatör girişinde, yenilemesinde ve `/api/panel` altındaki her yetkili operatör isteğinde bu kurallardan önce uygulanır. İptal amaçlı operatör çıkışı her sürümde çalışır. CSP anonimdir. İmzalı adrese doğrudan PUT veya GET, yerel medya okuması ve harici bağlantılar LicenseServer eylemi değildir (`P/api/catalog.ts:523`, `P/lib/broadcastUpload.ts:20`, `P/screens/YeniDuyuruScreen.tsx:93`). İmza ömrünü Y17 ayrıca sınar.

| HTTP ve tam yol | Kural | Denetleyici · eylem | Panel |
|---|---|---|---|
| `POST /api/v1/auth/login` | yalnız sahip | `S/Controllers/Auth/AuthController.cs:106` Login | `screens/LoginScreen.tsx:32` |
| `POST /api/v1/auth/operator-login` | her eleman (Y03) | `S/Controllers/Auth/AuthController.cs:150` OperatorLogin | `screens/LoginScreen.tsx:57` |
| `POST /api/v1/auth/operator-refresh` | her eleman (Y03) | `S/Controllers/Auth/AuthController.cs:186` OperatorRefresh | `auth/store.ts:125` |
| `POST /api/v1/auth/refresh` | yalnız sahip | `S/Controllers/Auth/AuthController.cs:198` Refresh | `auth/store.ts:131` |
| `POST /api/v1/auth/operator-logout` | her eleman (yalnız oturum iptali) | `S/Controllers/Auth/AuthController.cs:225` OperatorLogout | `auth/store.ts:82` |
| `POST /api/public/csp-report` | her eleman (anonim) | `S/Controllers/CspReportController.cs:53` Report | `lib/cspReport.ts:50,81` |
| `GET /api/panel/bank-transfers` | `payments` | `PanelBankTransfersController.cs:173` List | `api/bankTransfers.ts:55` |
| `GET /api/panel/bank-transfers/count` | `payments` | `PanelBankTransfersController.cs:189` Count | `api/bankTransfers.ts:48` |
| `POST /api/panel/bank-transfers/customers` | `payments` | `PanelBankTransfersController.cs:197` Customers | `api/bankTransfers.ts:61` |
| `GET /api/panel/bank-transfers/{id:guid}/requests` | `payments` | `PanelBankTransfersController.cs:212` Requests | `api/bankTransfers.ts:139` |
| `POST /api/panel/bank-transfers/{id:guid}/decline` | `payments` | `PanelBankTransfersController.cs:231` Decline | `api/bankTransfers.ts:81` |
| `POST /api/panel/bank-transfers/{id:guid}/dismiss` | `payments` | `PanelBankTransfersController.cs:240` Dismiss | `api/bankTransfers.ts:94` |
| `POST /api/panel/bank-transfers/{id:guid}/restore` | `payments` | `PanelBankTransfersController.cs:263` Restore | `api/bankTransfers.ts:85` |
| `POST /api/panel/bank-transfers/{id:guid}/confirm` | `payments` | `PanelBankTransfersController.cs:273` Confirm | `api/bankTransfers.ts:171` |
| `POST /api/panel/bank-transfers/{id:guid}/revert` | `payments` | `PanelBankTransfersController.cs:305` Revert | `api/bankTransfers.ts:107` |
| `POST /api/panel/barcodes/next` | ★ `catalog` | `PanelBarcodesController.cs:47` Next | `api/catalog.ts:483` |
| `GET /api/panel/products/{productId:guid}/broadcast-codes` | ★ `catalog` veya `stock` | `PanelBroadcastCodesController.cs:69` Get | `api/catalog.ts:366` |
| `PUT /api/panel/products/{productId:guid}/broadcast-codes` | ★ `stock` | `PanelBroadcastCodesController.cs:120` Put | `api/catalog.ts:381` |
| `POST /api/panel/posts/upload-url` | `announcements` | `PanelBroadcastPostsController.cs:44` CreateUploadUrl | `api/queries.ts:625` |
| `POST /api/panel/posts` | `announcements` | `PanelBroadcastPostsController.cs:89` Create | `api/queries.ts:552` |
| `GET /api/panel/posts` | `announcements` | `PanelBroadcastPostsController.cs:240` List | `api/queries.ts:502` |
| `GET /api/panel/posts/{id:guid}` | `announcements` | `PanelBroadcastPostsController.cs:291` Get | `api/queries.ts:515` |
| `PUT /api/panel/posts/{id:guid}` | `announcements` | `PanelBroadcastPostsController.cs:304` Update | `api/queries.ts:566` |
| `GET /api/panel/posts/{id:guid}/media-url` | `announcements` | `PanelBroadcastPostsController.cs:330` GetMediaUrl | `api/queries.ts:528` |
| `POST /api/panel/posts/{id:guid}/pin` | `announcements` | `PanelBroadcastPostsController.cs:348` Pin | `api/queries.ts:582` |
| `DELETE /api/panel/posts/{id:guid}/pin` | `announcements` | `PanelBroadcastPostsController.cs:372` Unpin | `api/queries.ts:597` |
| `DELETE /api/panel/posts/{id:guid}` | `announcements` | `PanelBroadcastPostsController.cs:395` Delete | `api/queries.ts:611` |
| `GET /api/panel/categories` | ★ `catalog` | `PanelCategoriesController.cs:58` List | `api/catalog.ts:115` |
| `POST /api/panel/categories` | ★ `catalog` | `PanelCategoriesController.cs:73` Create | `api/catalog.ts:130` |
| `PUT /api/panel/categories/{id:guid}` | ★ `catalog` | `PanelCategoriesController.cs:120` Update | `api/catalog.ts:149` |
| `PUT /api/panel/categories/{id:guid}/parent` | ★ `catalog` | `PanelCategoriesController.cs:147` Move | `api/catalog.ts:162` † `useMoveCategory` |
| `DELETE /api/panel/categories/{id:guid}` | ★ `catalog` | `PanelCategoriesController.cs:203` Delete | `api/catalog.ts:177` |
| `GET /api/panel/customers/{wpfCustomerId:guid}/balance` | `customers` | `PanelCustomerBalanceController.cs:77` Get | `api/customerBalance.ts:30` |
| `POST /api/panel/customers/{wpfCustomerId:guid}/balance/refund-full` | `customers` | `PanelCustomerBalanceController.cs:123` RefundFull | `api/customerBalance.ts:56` |
| `POST /api/panel/customers/{wpfCustomerId:guid}/balance/refund-net` | `customers` | `PanelCustomerBalanceController.cs:155` RefundNet | `api/customerBalance.ts:71` |
| `POST /api/panel/customers/{wpfCustomerId:guid}/balance/manual-adjustment` | `customers` | `PanelCustomerBalanceController.cs:188` ManualAdjustment | `api/customerBalance.ts:86` † `useManualAdjustment` |
| `POST /api/panel/customers/{wpfCustomerId:guid}/balance/transactions/{transactionId:guid}/reverse` | `customers` | `PanelCustomerBalanceController.cs:288` Reverse | `api/customerBalance.ts:131` |
| `GET /api/panel/customers` | `customers` | `PanelCustomersController.cs:99` List | `api/queries.ts:680` |
| `GET /api/panel/customers/{customerId}` | `customers` | `PanelCustomersController.cs:408` Get | `api/queries.ts:429` |
| `GET /api/panel/data-controller` | yalnız sahip | `PanelDataControllerController.cs:26` GetAsync | — |
| `PUT /api/panel/data-controller` | yalnız sahip | `PanelDataControllerController.cs:30` PutAsync | — |
| `POST /api/panel/devices` | en az bir kullanılabilir bölüm (Android teslimi Y18) | `PanelDevicesController.cs:33` Register | `lib/push.ts:98` |
| `DELETE /api/panel/devices/{token}` | her eleman (yalnız kendi cihaz bağı, Y18) | `PanelDevicesController.cs:79` Unregister | `lib/push.ts:110` |
| `GET /api/panel/devices` | yalnız sahip | `PanelDevicesController.cs:92` List | — |
| `GET /api/panel/netgsm/account` | yalnız sahip | `PanelNetgsmAccountController.cs:69` GetAsync | `api/netgsmAccount.ts:47` |
| `POST /api/panel/netgsm/account/iys-mirror` | yalnız sahip | `PanelNetgsmAccountController.cs:85` StartIysMirrorAsync | — |
| `PUT /api/panel/netgsm/account` | yalnız sahip | `PanelNetgsmAccountController.cs:118` SaveAsync | `api/netgsmAccount.ts:69` |
| `POST /api/panel/operators` | yalnız sahip | `PanelOperatorsController.cs:46` Invite | `api/queries.ts:402` |
| `GET /api/panel/operators` | en az bir kullanılabilir bölüm | `PanelOperatorsController.cs:106` List | `api/queries.ts:381` |
| `DELETE /api/panel/operators/{id:guid}` | yalnız sahip | `PanelOperatorsController.cs:125` Delete | `api/queries.ts:415` |
| `GET /api/panel/sessions` | `orders` veya `reports` | `PanelOrdersController.cs:44` ListSessions | `api/queries.ts:251` |
| `GET /api/panel/sessions/{sessionId:guid}/orders` | `orders` veya `reports` | `PanelOrdersController.cs:95` ListOrdersBySession | `api/queries.ts:265`, `screens/YayinRaporuScreen.tsx:35` |
| `POST /api/panel/payment-expectations/allocations/{id:guid}/reverse` | yalnız sahip | `PanelPaymentExpectationsController.cs:47` ReverseAllocation | `api/bankTransfers.ts:184` |
| `GET /api/panel/payments` | `payments` | `PanelPaymentsController.cs:65` List | `api/queries.ts:61` |
| `POST /api/panel/payments/{id:guid}/approve` | `payments` | `PanelPaymentsController.cs:117` Approve | `api/queries.ts:103,119` |
| `POST /api/panel/payments/{id:guid}/reject` | `payments` | `PanelPaymentsController.cs:138` Reject | `api/queries.ts:103,124` |
| `POST /api/panel/products/{productId:guid}/photos/upload-url` | ★ `catalog` | `PanelProductPhotoController.cs:66` CreateUploadUrl | `api/catalog.ts:519` |
| `POST /api/panel/products/{productId:guid}/photos` | ★ `catalog` | `PanelProductPhotoController.cs:94` Attach | `api/catalog.ts:531` |
| `GET /api/panel/products/{productId:guid}/photos` | ★ `catalog` | `PanelProductPhotoController.cs:162` List | `api/catalog.ts:498` |
| `PUT /api/panel/products/{productId:guid}/photos/order` | ★ `catalog` | `PanelProductPhotoController.cs:188` Reorder | `api/catalog.ts:550` |
| `DELETE /api/panel/products/{productId:guid}/photos/{id:guid}` | ★ `catalog` | `PanelProductPhotoController.cs:223` Delete | `api/catalog.ts:565` |
| `POST /api/panel/products/{productId:guid}/variants` | ★ `catalog` | `PanelProductVariantsController.cs:53` Create | `api/catalog.ts:407` † `useCreateVariant` |
| `POST /api/panel/products/{productId:guid}/variants/bulk` | ★ `catalog` | `PanelProductVariantsController.cs:141` CreateBulk | `api/catalog.ts:423` |
| `PUT /api/panel/products/{productId:guid}/variants/{id:guid}` | ★ `catalog` | `PanelProductVariantsController.cs:296` Update | `api/catalog.ts:437` |
| `DELETE /api/panel/products/{productId:guid}/variants/{id:guid}` | ★ `catalog` | `PanelProductVariantsController.cs:423` Delete | `api/catalog.ts:450` |
| `GET /api/panel/products` | ★ `catalog` veya `stock` | `PanelProductsController.cs:106` List | `api/catalog.ts:215` |
| `GET /api/panel/products/axis-values` | ★ `catalog` | `PanelProductsController.cs:240` AxisValues | `api/catalog.ts:464` |
| `GET /api/panel/products/{id:guid}` | ★ `catalog` veya `stock` | `PanelProductsController.cs:281` Get | `api/catalog.ts:235` |
| `POST /api/panel/products` | ★ `catalog` | `PanelProductsController.cs:294` Create | `api/catalog.ts:245` |
| `PUT /api/panel/products/{id:guid}` | ★ `catalog` | `PanelProductsController.cs:350` Update | `api/catalog.ts:258` |
| `DELETE /api/panel/products/{id:guid}` | ★ `catalog` | `PanelProductsController.cs:520` Delete | `api/catalog.ts:272` |
| `POST /api/panel/products/{id:guid}/archive` | ★ `catalog` | `PanelProductsController.cs:623` Archive | `api/catalog.ts:299` |
| `POST /api/panel/products/{id:guid}/unarchive` | ★ `catalog` | `PanelProductsController.cs:692` Unarchive | `api/catalog.ts:319` |
| `GET /api/panel/search` | `customers` | `PanelSearchController.cs:64` Search | `api/queries.ts:315` |
| `GET /api/panel/shipments` | `orders` | `PanelShipmentsController.cs:67` List | `api/queries.ts:172` |
| `GET /api/panel/bank-transfers/shipping-steps` | `payments` | `PanelShippingStepsController.cs:64` List | `api/bankTransfers.ts:67` |
| `GET /api/panel/bank-transfers/shipping-steps/{stepId:guid}/candidates` | yalnız sahip | `PanelShippingStepsController.cs:79` Candidates | — |
| `POST /api/panel/bank-transfers/shipping-steps/{stepId:guid}/decide` | yalnız sahip | `PanelShippingStepsController.cs:103` Decide | — |
| `GET /api/panel/shopper-code` | yalnız sahip | `PanelShopperCodeController.cs:36` Get | `api/shopperCode.ts:16` |
| `PUT /api/panel/shopper-code` | yalnız sahip | `PanelShopperCodeController.cs:52` Set | `api/shopperCode.ts:45` |
| `GET /api/panel/stats` | `reports` | `PanelStatsController.cs:45` Get | `api/queries.ts:712` |
| `GET /api/panel/stock/balances` | ★ `stock` | `PanelStockController.cs:101` Balances | `api/stock.ts:111` |
| `GET /api/panel/stock/count-context` | ★ `stock` | `PanelStockController.cs:134` CountContext | `api/stock.ts:193` |
| `GET /api/panel/stock/movements` | ★ `stock` | `PanelStockController.cs:173` Movements | `api/stock.ts:143` |
| `POST /api/panel/stock/entries` | ★ `stock` | `PanelStockController.cs:209` CreateEntry | `api/stock.ts:250` |
| `POST /api/panel/stock/counts` | ★ `stock` | `PanelStockController.cs:281` CreateCount | `api/stock.ts:303` |
| `POST /api/panel/stock/full-counts` | ★ `stock` | `PanelStockController.cs:288` CreateFullCount | `api/stock.ts:307` |
| `GET /api/panel/support-requests` | yalnız sahip | `PanelSupportRequestsController.cs:54` List | `api/supportRequests.ts:20` |
| `POST /api/panel/support-requests/{id:guid}/issue-temp-password` | yalnız sahip | `PanelSupportRequestsController.cs:90` IssueTempPassword | `api/supportRequests.ts:47` |
| `POST /api/panel/whatsapp/account/embedded-signup` | yalnız sahip | `PanelWhatsAppAccountController.cs:81` Complete | `api/whatsappAccount.ts:84` |
| `GET /api/panel/whatsapp/account` | yalnız sahip | `PanelWhatsAppAccountController.cs:295` Get | `api/whatsappAccount.ts:67` |
| `DELETE /api/panel/whatsapp/account` | yalnız sahip | `PanelWhatsAppAccountController.cs:330` Disconnect | `api/whatsappAccount.ts:111` |
| `GET /api/panel/whatsapp/account/signup-config` | yalnız sahip | `PanelWhatsAppAccountController.cs:381` GetSignupConfig | `api/whatsappAccount.ts:48` |
| `GET /api/panel/whatsapp-approved-templates` | `whatsapp` | `PanelWhatsAppApprovedTemplatesController.cs:58` List | `api/whatsappApprovedTemplates.ts:44` |
| `GET /api/panel/whatsapp-conversations` | `whatsapp` | `PanelWhatsAppConversationsController.cs:69` List | `api/whatsappConversations.ts:72` |
| `GET /api/panel/whatsapp-conversations/dropped-inbound` | `whatsapp` | `PanelWhatsAppConversationsController.cs:164` DroppedInbound | `api/whatsappConversations.ts:103` |
| `GET /api/panel/whatsapp-conversations/{conversationId:guid}/messages` | `whatsapp` | `PanelWhatsAppConversationsController.cs:220` Messages | `api/whatsappConversations.ts:121` |
| `POST /api/panel/whatsapp-conversations/{conversationId:guid}/send` | `whatsapp` | `PanelWhatsAppConversationsController.cs:286` Send | `api/whatsappConversations.ts:162` |
| `POST /api/panel/whatsapp-conversations/{conversationId:guid}/send-template` | `whatsapp` | `PanelWhatsAppConversationsController.cs:351` SendTemplate | `api/whatsappApprovedTemplates.ts:73` |
| `POST /api/panel/whatsapp-conversations/{conversationId:guid}/read` | `whatsapp` | `PanelWhatsAppConversationsController.cs:418` MarkRead | `api/whatsappConversations.ts:191` |
| `POST /api/panel/whatsapp-conversations/{conversationId:guid}/labels/{labelId:guid}` | `whatsapp` | `PanelWhatsAppConversationsController.cs:439` Attach | — |
| `DELETE /api/panel/whatsapp-conversations/{conversationId:guid}/labels/{labelId:guid}` | `whatsapp` | `PanelWhatsAppConversationsController.cs:492` Detach | — |
| `GET /api/panel/whatsapp-label-rules` | `whatsapp` | `PanelWhatsAppLabelRulesController.cs:50` List | — |
| `PUT /api/panel/whatsapp-label-rules/{eventKey}` | `whatsapp` | `PanelWhatsAppLabelRulesController.cs:71` Put | — |
| `GET /api/panel/whatsapp-labels` | `whatsapp` | `PanelWhatsAppLabelsController.cs:44` List | — |
| `GET /api/panel/whatsapp-labels/palette` | `whatsapp` | `PanelWhatsAppLabelsController.cs:66` Palette | — |
| `POST /api/panel/whatsapp-labels` | `whatsapp` | `PanelWhatsAppLabelsController.cs:69` Create | — |
| `PATCH /api/panel/whatsapp-labels/{id:guid}` | `whatsapp` | `PanelWhatsAppLabelsController.cs:100` Update | — |
| `DELETE /api/panel/whatsapp-labels/{id:guid}` | `whatsapp` | `PanelWhatsAppLabelsController.cs:127` Delete | — |
| `GET /api/panel/whatsapp-message-templates` | `whatsapp` | `PanelWhatsAppMessageTemplatesController.cs:60` List | `api/whatsappMessageTemplates.ts:63` |
| `POST /api/panel/whatsapp-message-templates` | `whatsapp` | `PanelWhatsAppMessageTemplatesController.cs:92` Create | `api/whatsappMessageTemplates.ts:77` |
| `POST /api/panel/whatsapp-message-templates/{id}` | `whatsapp` | `PanelWhatsAppMessageTemplatesController.cs:116` Update | `api/whatsappMessageTemplates.ts:90` |
| `DELETE /api/panel/whatsapp-message-templates/{id}` | `whatsapp` | `PanelWhatsAppMessageTemplatesController.cs:142` Delete | `api/whatsappMessageTemplates.ts:100` |
| `GET /api/panel/whatsapp-templates` | `whatsapp` | `PanelWhatsAppTemplatesController.cs:36` Get | `api/queries.ts:454` |
| `GET /api/panel/access` | her eleman | `+PanelAccessController.cs` Get · Y04 | `+api/access.ts` |
| `PUT /api/panel/operators/{id:guid}/permissions` | yalnız sahip | `PanelOperatorsController.cs:125` yanına +SetPermissions · Y09 | `api/queries.ts:411` yanına Y27 |
| `POST /api/panel/returns/search` | `returns` | `+PanelReturnsController.cs` Search · G22 | `+api/returns.ts` |
| `GET /api/panel/returns/customers/{id:guid}/orders` | `returns` | `+PanelReturnsController.cs` Orders · G23 | `+api/returns.ts` |
| `GET /api/panel/returns/pending-exchanges` | `returns` | `+PanelReturnsController.cs` PendingExchanges · G27 | `+api/returns.ts` |
| `POST /api/panel/returns/pending-exchanges/{id:guid}/close` | `returns` | `+PanelReturnsController.cs` CloseExchange · G27 | `+api/returns.ts` |
| `POST /api/panel/returns` | `returns` | `+PanelReturnsController.cs` Save · G29 | `+api/returns.ts` |
| `GET /api/panel/returns/{batchId:guid}` | `returns` | `+PanelReturnsController.cs` Result · G29 | `+api/returns.ts` |

Tablonun son sekiz satırı öneridir. Son altı satır `docs/iade-degisim-tasarim` ağacındaki `docs/superpowers/plans/2026-12-16-iade-degisim-stok.md` G22–23, G27, G29 ve G31–32 sözleşmesidir. Bu altı eylemin henüz kod satırı yoktur. Dinamik banka yolları `P/api/bankTransfers.ts:13,70–77` üzerinden kurulur. Sahip oturumu yerel kapanır, Y29 ayrıca cihaz bağını kaldırır (`P/auth/store.ts:78–84,362–367`). `S/Controllers/Auth/AuthController.cs:233–234` altındaki `POST /api/v1/auth/logout` sahibi ilgilendirir ve operatöre kapalı kalır.

**Stok eşitliği** — `T/Auth/StockStaffEndpointInventoryTests.cs:32–88` ile yıldızlı eylem adlarını küme olarak karşılaştır. Kategori 5, ürün 8, varyant 4, barkod 1, yayın kodu 2, fotoğraf 5, stok 6, toplam **31**. Yeni karşılıkları 21 `catalog`, 7 `stock`, 3 ortak okumadır. `catalog` + `stock` ile 31'inin de kuralı geçilir. Ayrıca `S/Controllers/Auth/AuthController.cs:186–189,225–227` üzerindeki iki eski stok izni yenileme ve çıkışta korunur. Yenileme Y03 sürüm denetiminden geçer. Alan kısıtlarını koru. İadeyi bu kümeye katma.

**Mevcut sınırlar** — Tahsis geri alma (`C/PanelPaymentExpectationsController.cs:47–52`, `P/components/bank/BankAllocationRows.tsx:32–35`), hesap cihaz listesi ve panel tüketicisi olmayan veri sorumlusu profili (`C/PanelDataControllerController.cs:26–34`, GET ve PUT) yalnız sahibe ayrılır. `payments` yalnız kargo adımları listesini açar (`P/api/bankTransfers.ts:65–68`, `P/lib/bankPresentation.ts:69–76`). Aday yanıtı sipariş, fiyat ve yayın bilgileri içerir (`C/ShippingStepDtos.cs:87–104,121–134`). Aday ve karar masaüstünden gelir (`OrderDeck.Licensing/Api/LicenseApiClient.BankShipping.cs:17–28`, `C/PanelShippingStepsController.cs:10–12,79,103`), ikisi de yalnız sahip içindir. S21 bu panel rotalarını kapsamaz. Kargo dosyaları `orders` ister.

**Yalnız tanımlı üç işlem** — `useMoveCategory` ve `useCreateVariant` katalog yapısını düzenlediği ve eski 31 izne girdiği için `catalog` altında kalır. Varyant ekranı `useCreateVariantsBulk` kullanır (`P/components/catalog/VariantSection.tsx:27`). `useManualAdjustment` müşteri bakiyesini değiştiren mevcut `customers` işlemidir. İade ve ters kayıt çağrıları ayrı tüketilir (`P/components/RefundDialog.tsx:25–26`, `P/components/CustomerBalanceCard.tsx:181`). Bu üç tanımdan ekran ihtiyacı çıkarma. Y21 çağrı zincirini doğrular.

### Paylaşılan okumalar ve yanıt alanları

Yeni panel aşağıdaki beş GET'te `view` yollar. Y05 eylemin en az bir iznini, Y11–12 tam istenen görünümün iznini arar. Kapalı görünüm 403, izinli uçta geçersiz veya tekrarlı `view` 400 alır. Her görünüm için ayrı sorgu anahtarı ve `Cache-Control: no-store` kullan. Başka görünümün gövdesini 200 ile gönderme.

Kutucuklar açıkken eleman Y03 sürüm denetimini geçtikten sonra `view` eksikse 400 alır. `view` belirtmeyen sahipte ve henüz açılmamış lisansta mevcut uç davranışı sürer. Kutucuklar açıldıktan sonra elemanın görünümünü izin kombinasyonlarından tahmin etme. Yeni panel hatalı bir 200 yanıtını önbelleğe veya bileşene ulaştırmadan Y22'yi tetikler.

1. `GET /api/panel/products` — `view=catalog` veya `view=stock`. `ProductPageDto` içinde `total` ve `items` kalır. İki ızgara için `id, code, name, coverUrl, variantCount, hasBroadcastCode` yeterli. Katalogda ayrıca `isArchived` gerekir. Yalnız stokta arşiv/kategori seçimiyle kapsam genişlemez, fiyat, maliyet, raf, kategori ve güncelleme zamanı yok. `C/PanelProductsController.cs:79–91,106–142,187–220`, `P/components/catalog/ProductPager.tsx:8–25`, `P/components/catalog/ProductGrid.tsx:14–54`, `P/components/stock/StockList.tsx:17–30,78–105` ve S16–S17.
2. `GET /api/panel/products/{id:guid}` — `view=catalog` veya `view=stock`. Stok için `id, code, name, isArchived`, iki eksen adı ve rolü, varyantlarda `id, axis1Value, axis2Value, isActive`. Barkod, fiyat, raf, kategori, fotoğraf ve maliyet bu görünümde yok. Katalog için düzenlenen alanlar ve varyant barkodu eklenir. Fotoğraflar ayrı katalog okumasından gelir. `ProductDto.Cost` katalogda da yalnız `reports` ile görünür. `reports` tek başına ürün ucunu açmaz. `C/PanelProductsController.cs:58–77,796–831`, `P/screens/StokUrunScreen.tsx:44,61,77–78,100–124,168–170`, `P/screens/useStockStructure.ts:15–22,32–40,67–76`, `P/screens/UrunScreen.tsx:59–72,85–102`, `P/components/catalog/PhotoGallery.tsx:15–18`.
3. `GET /api/panel/products/{productId:guid}/broadcast-codes` — `view=catalog` arşiv uyarısı için yalnız toplamı alır (yeni `BroadcastCodeCountDto(int Count)`). `view=stock` düzenleyiciye güncel ve emekli `sellerAxisValue, code, isCurrent` alanlarını dizi olarak verir. PUT yalnız `stock`. `C/PanelBroadcastCodesController.cs:42–51,69–111,120–129`, `P/api/catalog.ts:360–369`, `P/screens/UrunScreen.tsx:71–72,159–168`, `P/components/stock/BroadcastCodeSection.tsx:35–36,58–98,217–227`.
4. `GET /api/panel/sessions` — `view=reports` yayın seçimi için `id, title, startedAt, endedAt, orderCount, totalAmount` alır. `view=orders` sipariş kartı için ayrıca zorunlu `platforms` metnini alır. `C/PanelOrdersController.cs:35–74`, `P/api/queries.ts:218–225,247–257`, `P/screens/SiparislerScreen.tsx:56–105`, `P/screens/YayinRaporuScreen.tsx:9–19,95–105`.
5. `GET /api/panel/sessions/{sessionId:guid}/orders` — `view=orders` veya `view=reports`. Ortak alanlar `addedAt, displayName, username, code, messageText, price, cancelledAt, isShippingFee, isTentativeBackup, printedAt`. CSV ayrıca `platform` kullanır. Sipariş listesi ayrıca `id, isBackupPromoted, cancelReason` kullanır. `customerId` yalnız müşteri bağlantısı da açıksa gerekir. Yalnız raporda sipariş, oturum ve müşteri kimliği veya iptal gerekçesi yok. `C/PanelOrdersController.cs:77–125`, `P/screens/SessionDetailScreen.tsx:67–137`, `P/lib/sessionExport.ts:20–36,107–112`.

Aşağıdaki okumaların birden çok tüketicisi veya başka bölüme ait alanları var. Bunlarda ikinci ekran, kendi başına yeni erişim vermez.

- `GET /api/panel/search` yalnız `customers`. `SearchResultDto.Customers` arama satırıdır. `orders` kapalıysa `Orders`, `payments` kapalıysa `Payments` boş dizidir, ilgili sorgular çalışmaz. `P/screens/AramaScreen.tsx:18–21,64–91` tek çağırandır. Havalelerin `POST /api/panel/bank-transfers/customers` seçicisi `payments` ister, `BankCustomerHitDto` ile sınırlıdır (`C/BankTransferDtos.cs:180–185`). İade araması kendi üç alanlı müşteri sonucunu kullanır. Bu iki seçici genel aramayı açmaz.
- `GET /api/panel/customers/{customerId}` müşteri özeti, profil ve bakiye bağı verir. `orders` yoksa `recentOrders, activeShipments` boş, `activeShipmentCount` kapalıdır. Müşteri listesi ve detayındaki müşteriye özgü sipariş sayısı, tarihler ve toplamlar kendi ekranlarının parçasıdır (`C/PanelCustomersController.cs:36–85`, `P/screens/CustomerDetailScreen.tsx:41–84`). Karta ürün maliyeti veya dekont bilgisi ekleme.
- `GET /api/panel/stock/movements` için `orders` yoksa `StockMovementDto.OrderId` null. `GET /api/panel/stock/count-context` yalnız sayım satırları, sürüm ve toplu adetlerle kalır (`C/PanelStockController.cs:59–66,163–169,189–201`). `GET /api/panel/stock/balances` liste ve detayda miktar verir. İade planındaki `StockBalanceDto.ReservedCount` alanını ve yalnız açık not yüzünden oluşan sıfır bakiyeli satırı (G26) ancak `stock` ve `returns` birlikte açıksa taşı.
- `GET /api/panel/operators` sahibi ve en az bir kullanılabilir bölümü olan elemanı kabul eder. Eleman listesinde yalnız `id, name, email, lastLoginAt` var. Başkasının maskesi, anahtarları, eski rolü ve lisansı yok. Kendi seçimleri yalnız `GET /api/panel/access` ile gelir. Kullanılabilir bölüm kalmadığında liste 403, erişim bilgisi 200 olur. Yenileme, kendi cihaz kaydını kaldırma ve çıkış sürer.
- `GET /api/panel/payments` ve `GET /api/panel/bank-transfers/count` Dekontlar, Ana ve iki menüde yalnız `payments` ile çalışır. Rozetler yalnız bekleyen sayıyı kullanır, banka sayacı mevcut personel sınırını korur (`C/PanelBankTransfersController.cs:189–193`). `GET /api/panel/shipments` yalnız `orders` ile üç kargo ekranına ve Daha'ya hizmet eder, rozet için aynı durum listelerinin uzunluğu kullanılır. Müşteri etiketi kalır, kapalı müşteri detayına bağlantı verilmez.
- `GET /api/panel/stats` Ana ve Hızlı istatistikte `reports` ister. `pendingPaymentCount` yalnız `payments`, `pendingShipmentCount` ve ayrıntıya giden `activeStreamId` yalnız `orders` da açıksa döner. Kapalı sayaç yerine sahte sıfır gösterme (`C/PanelStatsController.cs:31–43,93–121`, `P/screens/HizliIstatistikScreen.tsx:66–95`). Ana'daki yayın ve ödeme kartları kendi uçlarının kuralına bağlıdır.
- `GET /api/panel/whatsapp-conversations` liste, sohbet ve Daha'da `whatsapp` ile okunur. Rozet yalnız `unreadCount` toplamıdır. `payments` yoksa `latestDekont` null, varsa elemanın önizlemesinde yalnız `payerName, amount` gerekir (`C/PanelWhatsAppConversationsController.cs:48–67,119–146`, `P/screens/WhatsAppSohbetlerScreen.tsx:148–152`). Sohbet içeriği WhatsApp bölümünde kalır. `GET /api/panel/whatsapp-message-templates` liste ve düzenlemede aynı şablonları kullanır.
- `GET /api/panel/posts/{id:guid}/media-url` duyuru listesi ve detayında yalnız `announcements` ile `url, expiresAt` verir (`C/PanelBroadcastPostsController.cs:328–342`, `P/screens/DuyurularScreen.tsx:86`, `P/screens/DuyuruDetayScreen.tsx:18,79–83`). Yetki kapanınca LicenseServer yeni imza ve işlemi ilk istekte reddeder. R2'ye verilmiş imzalar hiç kullanılmamış olsa bile süre sonuna dek geçerli kalabilir. Y17 bu süreyi ve önceden indirilmiş içeriği ayrı ele alır. Doğrudan teslimde de anlık iptal için her GET ve PUT sırasında güncel yetkiyi doğrulayan bir teslim yolu gerekir. Bu turda doğrudan R2 aktarımı korunur.

### Lisans kapsamı ve geçiş ön kontrolü

X, stok düzeltmeleri birleşmiş rol tabanlı sürüm. A, yetkiyi sunucuda uygulayan ilk sürüm. B, sonraki uyumlu aday. Sürüm kararı daima elemanın bağlı olduğu lisans üzerinden verilir. L1'e bağlı elemanın L2 dekontunu işlemesi bu kararı L2'ye taşımaz. S05 her istekte elemanın etkin bağını ve müşterisini doğrular. Bu doğrulama ve bölüm denetimi geçildikten sonra aşağıdaki **mevcut** kaynak seçimi uygulanır. Aynı harflerle sürümleri karıştırmamak için örnek lisanslara L1, L2, L3 diyoruz.

| İş | X ve A için aynı kapsam | Dayanak |
|---|---|---|
| Katalog ve stok | Elemanın doğrulanmış bağlı lisansı. Sahipte ilk etkin lisans. | `C/PanelLicenseScope.cs:13–35`, `C/PanelProductsController.cs:835`, `C/PanelStockController.cs:521` |
| Ekip, arama, müşteri ve bakiye | Hesabın lisansları. Bakiye ve müşteri kimliği kendi kaydının lisansında çözülür. | `C/PanelOperatorsController.cs:109–119`, `C/PanelSearchController.cs:72–76`, `C/PanelCustomersController.cs:126–145,414–434`, `C/PanelCustomerBalanceController.cs:598–602` |
| Yayın, sipariş, kargo, istatistik ve dekont | Hesabın bütün lisansları. Alt kayıtlar yayın veya işlemin kendi lisansında kalır. | `C/PanelOrdersController.cs:49–66,101–115`, `C/PanelShipmentsController.cs:74–78,109–126`, `C/PanelStatsController.cs:64–105`, `C/PanelPaymentsController.cs:72–98` |
| Havale ve kargo adımları | Hesabın mevcut banka kuralıyla seçilen ilk uygun lisansı. Başlık yalnız bu seçimi doğrular. Bu kural dekont listesini daraltmaz. | `S/Services/Bank/BankTransferReader.cs:151–156,277–280`, `C/PanelBankLicenseScopeFilter.cs:36–52` |
| WhatsApp ve yeni duyuru | Hesabın veriliş sırasındaki ilk etkin lisansı. | `C/PanelWhatsAppConversationsController.cs:73,224`, `C/PanelWhatsAppTemplatesController.cs:43–54`, `C/PanelBroadcastPostsController.cs:62–68,95–96,419–425` |
| Mevcut duyurular ve medya | Liste hesap geneli. Tekil işlem müşteriye ait duyurunun kendi lisansında kalır. | `C/PanelBroadcastPostsController.cs:246–254,296,311,335,353,377,400` |

İlk etkin lisansı kullanan sorgularda X'in tarih, iptal ve sıralamasını, hesap genelinde de X'in geçmiş kayıtlarını koru. İstemciden müşteri veya lisans kümesi alma. Operatörün `LicenseId` alanını topluca değiştirme, ikinci kullanıcı açma, yeniden davet isteme. Yeni davet de bugünkü bağlama kuralıyla çalışır. Yalnız bölüm verisi ve izinli işlemler değişir. Y00 ve Y31 aynı müşterinin farklı lisansındaki mevcut işi ve başka müşteriden yalıtımı birlikte sınar.

## Görevler

Y00–Y20 LiveDeck, Y21–Y30 OrderDeck-Mobile, Y31–Y33 LiveDeck içindir. Her görev kendi deposunda ayrı commit ile biter. A, Y00–Y20 sunucu değişikliklerini içerir. Y31–Y32'yi yayından önce yalıtılmış ortamda geçir. İlk kesim için Y32'yi, lisansları açmadan önce Y21–Y30'u tamamla. Y33 ayrı sürümdür.

**Çalıştırma gösterimi** — Bunlar uygulayıcının komutlarıdır.

- `S(A,B)` LiveDeck kökünde `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~A|FullyQualifiedName~B"` anlamına gelir. Tek sınıfta yalnız ilk koşulu kullan. `S(tümü)` filtresiz aynı komuttur.
- `P(a,b)` OrderDeck-Mobile `apps/panel` içinde `npm test -- src/a src/b` anlamına gelir. Dosya adlarını uzantılarıyla geçir. `P(tümü)` için `npm test` ve `npm run typecheck` çalıştır. Her panel yeşilinde tip denetimi de geçsin (`apps/panel/package.json:9–12`).
- **SQL** işaretli testte Docker, `SqlServerCollection.Name`, `Category=Testcontainers`, `SqlServerContainerFixture.CreateDatabaseAsync()` ve `RelationalApiFactory(string connectionString)` kullan. Her senaryoda ayrı veritabanı ve `Database.IsSqlServer()` iddiası olsun (`T/TestHelpers/SqlServerContainerFixture.cs:178,223,373–375`, `T/Controllers/Auth/OperatorRefreshConcurrencyTests.cs:40–48,168–191`). Göç, SQL çevirisi, eşzamanlı yazma veya sürüm geçişi için InMemory ve atlanmış test yeterli olmaz.
- İlk koşumda beklenen iddia kırılmalı. Eksik yeni imza derlemeyi engelliyorsa önce sadece sözleşmeyi tanımlayıp aynı testi çalıştır. Yeşilde görev seçimini ve belirtilen regresyonları birlikte çalıştır. `S` ve `P` dosya önekleri yukarıdaki kökleri, parantezle yazıldığında komutları gösterir.
- Y14–15, Y17 ve Y20, Y08 ile değişen davranışı sınar. Bu görevlerin önce yalnız ret örneklerini Y07'de, Y08 filtresi bağlanmadan çalıştır. İlk koşumda maskeyi bağımsız SQL bağlantısından değiştir. Y09 sonrası aynı örnekleri gerçek sahip PUT isteğiyle tam döngüde çalıştır.
- Y03 sonrası izin ve iş akışı testlerinde güncel panel başlığını açıkça gönder. Ortak GET'lerde Y11–12'den itibaren testin hedeflediği `view` değerini belirt. Sürüm matrisinde başlıksız istekleri ayrı üret. Fabrikaya her isteği kendiliğinden güncel gösteren bir varsayılan ekleme.

### Y00 · Göç öncesi lisans kapsamını ölç — 2,5 saat

**Dosyalar** — `+deploy/scripts/operator-scope-preflight.sql`, `+T/Data/OperatorScopeParityTests.cs`. `S/Domain/OperatorUser.cs:14–34`, `S/Data/LicenseDbContext.cs:51,67`, `S/Program.cs:1679–1697` ve lisans tablosundaki sorgular.

**Arayüzler** — **Tüketir** `Task<string> SqlServerContainerFixture.CreateDatabaseAsync()` ve X şeması. **Üretir** salt okunur ön kontrol ve testte `Task OperatorScopeParityTests.CokLisans_EksilenVeEklenenIsiYakala()`. Karşılaştırma anahtarı eleman, işlem ve iş lisansıdır.

- [ ] **Test** · **SQL** `CokLisans_EksilenVeEklenenIsiYakala` yaz. L1'e bağlı personel L2 siparişini ve L3 dekontunu görebilsin. L2'ye bağlı stok elemanının kataloğu L2'de kalsın. İlk banka lisansı ve ilk etkin lisans ayrı olsun. Yabancı hesap, iptal ve süresi bitmiş bağ örneklerini ekle. Aynı sayıda lisansı yanlış lisansla değiştiren, tümünü L1'e indiren ve yabancı lisans ekleyen örneklerin her biri fark üretsin.
- [ ] **Kırmızı** · `S(OperatorScopeParityTests)` çalıştır. Yalnız rol ve satır sayarak eşit görünen yanlış kümeyi yakalayamadığını gör.
- [ ] **Uygulama** · Eski sütunlarla çalışan sorguda çok lisanslı hesapları, elemanın bağlı lisansını, rolü, S05 geçerliliğini ve işlem başına yukarıdaki lisans kümelerini çıkar. Bozuk bağ, bilinmeyen rol ve etkin olmayan satırları ayrı say. Geçerli satırlar için aynı veri ve zaman kesitinde iki yönlü küme farkı al. Seçilebilir iki ilk lisansın tarihi eşitse bağ belirsizliğini ayrıca göster. Kimlikleri yalnız karşılaştırma süresince bellekte tut, dışarıya yalnız adet ver.
- [ ] **Yeşil** · `S(OperatorScopeParityTests)` üç sapmayı da bulsun. X referansı kendiyle eşit, etkin olmayan bağdan elde edilen erişim sıfır olsun. Y02 ve Y31 bu karşılaştırmayı gerçek göç ve HTTP sonuçlarıyla kullanacak.
- [ ] **Commit** · LiveDeck'te commit et · `test(auth): göç öncesi lisans kapsamını karşılaştır`.

### Y01 · Dokuz anahtarı tek sözlükte sabitle — 1,5 saat

**Dosyalar** — `+F/PanelSection.cs`, `+T/Auth/PanelSectionTests.cs`. Dayanak `F/OperatorRoles.cs:8–16`.

**Arayüzler** — **Tüketir** `bool OperatorRoles.IsAssignable(string? role)`. **Üretir** `[Flags] PanelSection : int`, `bool PanelSections.TryParse(IReadOnlyList<string>? keys, out PanelSection value)` ve `string[] PanelSections.Keys(PanelSection value)`.

- [ ] **Test** · `DokuzAnahtar_512Kume_Kayipsiz` yaz. Tüm alt kümeler sabit sırayla geri gelsin. Boş dizi geçerli, null, tekrar, boşluk, farklı harf büyüklüğü, sayı, bilinmeyen anahtar ve `owner` geçersiz olsun.
- [ ] **Kırmızı** · `S(PanelSectionTests)` çalıştır, eksik dönüşümde kırmızıyı gör.
- [ ] **Uygulama** · `F/PanelSection.cs` içinde sırasıyla `Payments=1, Orders=2, Catalog=4, Stock=8, Customers=16, WhatsApp=32, Announcements=64, Reports=128, Returns=256` tanımla. `None=0` ve `All=511` dış anahtar değildir. Anahtar eşlemesi tam ve kültürden bağımsız olsun. Sıra ve bitleri sonradan değiştirme.
- [ ] **Yeşil** · `S(PanelSectionTests)` yeşil olsun. 12 yalnız iki anahtara, 511 dokuzuna dönüşsün. Bilinmeyen bitleri izin sayma.
- [ ] **Commit** · LiveDeck'te commit et · `feat(auth): bölüm anahtarlarını ve maskeyi tanımla`.

### Y02 · Mevcut elemanları eski yazıcıyla uyumlu şemaya taşı — 4 saat

**Dosyalar** — `S/Domain/OperatorUser.cs:14–34`, `S/Data/LicenseDbContext.cs:67,622–633`, `S/Data/Migrations/LicenseDbContextModelSnapshot.cs:2110–2153`, `+S/Data/Migrations/*_OperatorSections.cs` ve üretilen `.Designer.cs`, `+T/Data/OperatorSectionsMigrationTests.cs`, `T/Controllers/Auth/OperatorRefreshConcurrencyTests.cs:168–191,305–330`. S24'ün planladığı `T/Data/StockFixMigrationTests.cs` birleşince eski hazırlığını da kontrol et. `S/Domain/License.cs:46–47`, `S/Data/LicenseDbContext.cs:307–321` ve `S/Data/Migrations/LicenseDbContextModelSnapshot.cs:1795,1857`.

**Arayüzler** — **Tüketir** `Task<string> SqlServerContainerFixture.CreateDatabaseAsync()`, `Task OperatorRefreshConcurrencyTests.OperatorRefresh_GocSonrasiTekilOzetVeSilme(bool dolu)`, `Task<OperatorUser> OperatorRefreshData.SeedAsync(LicenseDbContext db)`. **Üretir** `int? OperatorUser.SectionMask`, `DateTimeOffset? License.OperatorSectionsEnabledAt`, `void OperatorSections.Up(MigrationBuilder migrationBuilder)` ve testte `Task RunUpgradeAsync(string connectionString, bool populated)`.

- [ ] **Test** · **SQL** `EskiSema_OncekiYazici_SifirTekrarAcilmaz` yaz. Önceki göçte sütun yokluğunu doğrula. Boş ve dolu şema, iki lisans, etkin ve iptal edilmiş satırlar, eski sütunlarla ekleme, eski okuyucu, tekrar göç ve yeni bağlamdan okumayı sına. `staff=511`, `stock=12`, beklenmedik rol için 0 bekle. Y00 görevindeki çok lisanslı veriyi de taşı. Her eski kayıtta müşteri bağı, operatör kimliği ve lisans aynı kalsın. 511 ve 12 için açık işlerde önceki lisans kümelerinden eksilen veya eklenen lisans sayısı sıfır olsun. Etkinleştirme zamanı genişletmede boş kalsın. Veri doldurma tekrarlandığında daha önce açılan lisansın zamanı değişmesin.
- [ ] **Kırmızı** · `S(OperatorSectionsMigrationTests,OperatorRefreshConcurrencyTests)` çalıştır. Hedef göç eksikken kırmızıyı gör. Yeni modelle eski şemaya yazan hazırlık da ayrıca kırılmalı.
- [ ] **Uygulama** · `OperatorUsers` tablosuna boş bırakılabilir tam sayı ve null veya 0–511 koşulu ekle. `Licenses` tablosuna boş bırakılabilir `OperatorSectionsEnabledAt` ekle. Maskeyi taşımak kutucukları açmaz. `dotnet ef migrations add OperatorSections --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations` ile üret. `Up` içinde yalnız null satırları tam rol eşleşmesiyle bir defa doldur. Doldurma komutunu ilk geçişin tekrarı için de üret ve SQL koşumunda ikinci kez dene. `Role`, kimlik, lisans, iptal, parola özeti ve yenileme kayıtları değişmesin. Yeni yazıcı 0 dahil sayıyı açıkça yazar. Eski sütunlarla eklenen null satır erişim vermez.
- [ ] Hedefin bir öncesini `GetMigrations()` listesinden bul (`T/Data/SalesSyncS1MigrationTests.cs:130–132,251–272`). S05 ve S24'ün göç öncesi hazırlığında yalnız eski sütunlarla parametreli ekleme kullan. Yeni modeli son göçten sonra oku.
- [ ] **Yeşil** · `S(OperatorSectionsMigrationTests,OperatorRefreshConcurrencyTests,StockFixMigrationTests)` yeşil olsun. Sıfıra indirip tekrar yükseltince 0 kalsın. −1 ve 512 SQL'de reddedilsin. `S(OperatorScopeParityTests)` ile eski ve genişletilmiş şemada aynı bağları doğrula. Hesaplar arası tek bir kayma bile geçişi durdursun.
- [ ] **Commit** · LiveDeck'te commit et · `feat(db): eleman yetkilerini mevcut erişimi koruyarak taşı`.

### Y03 · Elemanın bağlı lisansında panel sürümünü doğrula — 4 saat

**Dosyalar** — `S/Program.cs:197–201,260,662,928–938,1655–1697`, `deploy/docker-compose.yml:227–239`, `+F/OperatorPanelVersion.cs`, `+F/PanelAccess.cs`, `S/Controllers/Auth/AuthController.cs:150–171,186–196,225–230`, `F/OperatorRefreshTokenService.cs:42–48,60–99`, `+T/Auth/OperatorAccessTests.cs`, `T/Controllers/Auth/OperatorRefreshConcurrencyTests.cs:59,123–137,232–233`. Mevcut örnekler `S/Services/Sync/ClientVersion.cs:40–79`, `T/Services/Sync/ClientVersionTests.cs:76–110`, `S/Controllers/Licenses/LicensesCustomerBalanceApplyController.cs:1083–1084` ve `T/TestHelpers/ApiFactory.cs:59,97–114`. `F/TenantClaims.cs:28–35,45–79`, `F/JwtTokenService.cs:40–52` ve `C/PanelLicenseScope.cs:13–35` korunur.

**Arayüzler** — **Tüketir** `Task Program.ValidateOperatorAsync(TokenValidatedContext context)`, `ClientVersion? ClientVersion.Parse(string? raw)`, `bool ClientVersion.IsAtLeast(ClientVersion? client, ClientVersion? min)`. **Üretir** `string? OperatorPanelOptions.MinClientVersion`, istek ömründe `PanelAccess(bool IsOwner, Guid CustomerId, Guid? OperatorId, Guid? LicenseId, PanelSection Sections, bool SectionsEnabled)`, `PanelAccess? PanelAccess.Current(HttpContext context)`, `bool PanelAccess.Allows(PanelSection anyOf)`, `string? OperatorPanelVersion.Read(HttpRequest request)`, `bool OperatorPanelVersion.IsCurrent(string? version)`, `Task<OperatorGrant?> OperatorRefreshTokenService.RotateAsync(string raw, CancellationToken ct, string? panelVersion = null)` ve iç çağrısı `Task<OperatorGrant?> OperatorRefreshTokenService.ChangeSessionAsync(string raw, bool revoke, CancellationToken ct, string? panelVersion = null)`.

- [ ] **Test** · **SQL** `EtkinLisans_BasliksizYenilemeTuketmez` yaz. Aynı hesapta yalnız L1'i aç. L1'de başlıksız, boş, bozuk, çoklu, eşik altı ve aynı numaralı ön sürümle giriş ve yenileme 409 olsun. Eşit ve daha yüksek sürüm geçsin. L2'de ve sahipte eşik uygulanmasın. Geçersiz kimlik 401 kalsın. Sürüm reddinde son giriş, oturum, tüketim ve yeni yenileme satırı değişmesin. Aynı yenileme değeri güncel panelle bir kez çalışsın.
- [ ] `AyniJeton_AyniRol_SonrakiIstekteYeniMaske` yaz. Aynı erişimle iki bağımsız bağlamdan 511 → 2 → 0 → 12 seçimlerini ve L1'in kapalıdan açığa geçişini gözle. Rol, istemci iddiası ve işlem yapılan diğer lisans sonucu belirlemesin. Eşik eksik veya bozuksa yalnız kutucukları açılmış lisansın elemanına sürüm reddi ver.
- [ ] **Kırmızı** · `S(OperatorAccessTests,OperatorRefreshConcurrencyTests)` çalıştır. Başlıksız yenilemenin başarıp hakkı tükettiğini ve istekte güncel lisans işaretinin bulunmadığını gör.
- [ ] **Uygulama** · `F/OperatorPanelVersion.cs` içinde yeni `OperatorPanelOptions`, `OperatorPanelVersion` ve `PanelUpdateRequiredException` tanımla. `OperatorPanelOptions.MinClientVersion` için `OperatorPanel:MinClientVersion` ayarını `S/Program.cs` içinde bağla. Compose karşılığı `OperatorPanel__MinClientVersion` olsun. `S/Services/Sync/SalesSyncOptions.cs:9–17,42` örneğindeki gibi iki sürümü de `ClientVersion.Parse` ile oku. Değer ilk kutucuklu web ve Android paketinin ortak sürümüdür. Masaüstünün eşiğini veya User-Agent bilgisini kullanma. Tek `X-OrderDeck-Panel-Version` değerini oku. Eksik, bozuk veya birden fazla değeri eski say. `ClientVersion.IsAtLeast` sayısal karşılaştırsın. Alt sınır eksik veya bozuksa kutucukları açılmış lisansın elemanına aynı 409'u ver.
- [ ] S05'in mevcut `Select` ifadesine `SectionMask` ve `o.License.OperatorSectionsEnabledAt` ekle. İkincisinin dolu olması `SectionsEnabled` demektir. Kimlik, etkin lisans, müşteri, rol ve rolsüz `staff` denetimleri sürsün. Doğrulanmış lisans iddiasını koru. Null veya geçersiz maske erişim vermesin. `PanelAccess` değerini yalnız doğrulama sonrası istek özelliğine yaz. Eksik operatör verisinden sahip üretme. Sürümü, etkinlik işaretini ve izinleri JWT'ye yazma. Y05 bu istek verisini kullanır.
- [ ] `OperatorLogin` içinde geçerli kimlik ve lisanstan sonra, `LastLoginAt` ile `IssueAsync` öncesinde eşiği uygula. `OperatorRefresh` okunan sürümü `RotateAsync` üzerinden kilitli `ChangeSessionAsync` akışına iletsin. Yüklenen operatör ve lisans doğrulandıktan sonra, `ConsumedAt` ve `AddToken` öncesinde aynı kontrolü yap. Yenilemede sürüm reddini `PanelUpdateRequiredException` ile geçersiz oturumdan ayır. Her iki eylem ve Y05 aynı HTTP 409 `ProblemDetails` yanıtını versin. `title` değeri `panel-update-required`, `detail` değeri “Paneli güncelleyin” olsun. Oturum iptaline, müşteri girişine veya müşteri yenilemesine bu şartı ekleme.
- [ ] **Yeşil** · `S(OperatorAccessTests,ClientVersionTests,OperatorLoginTests,StockStaffScopeTests,OperatorRefreshConcurrencyTests)` geçsin. Komut sayacıyla doğrulamada tek operatör SELECT'i, yenileme yarışında tek kazanan, silinmiş veya iptal edilmiş operatör, süresi dolmuş lisans ve tutarsız erişimde 401 bekle. Yenilemeden sonra da güncel seçim geçsin. Sürüm hatası S05 doğrulamasında 401'e dönüşmesin.
- [ ] **Commit** · LiveDeck'te commit et · `feat(auth): etkin lisansta operatör panelinin sürümünü denetle`.

### Y04 · Oturuma yalnız kendi seçimlerini bildir — 1,5 saat

**Dosyalar** — `+C/PanelAccessController.cs`, `+TC/PanelAccessControllerTests.cs`, `T/Auth/StockStaffEndpointInventoryTests.cs:32–34,90–117`. Dayanak `S/Controllers/Auth/AuthController.cs:97–108,133–142,174–230`, `TC/PanelControllerConventionTests.cs:42–77`.

**Arayüzler** — **Tüketir** `PanelAccess? PanelAccess.Current(HttpContext context)` ve `string[] PanelSections.Keys(PanelSection value)`. **Üretir** `GET /api/panel/access`, `IActionResult PanelAccessController.Get()` → `PanelAccessDto(bool IsOwner, Guid CustomerId, Guid? OperatorId, Guid? LicenseId, string[] Permissions)`.

- [ ] **Test** · `Erisim_YalnizKendiSecimi_Onbelleksiz` yaz. Sahipte `isOwner=true`, iki isteğe bağlı kimlik null ve dokuz anahtar, elemanda kendi bağı ve yalnız kendi anahtarları, boş seçimde 200 ve `[]` bekle. Anonim istek 401 olsun.
- [ ] **Kırmızı** · `S(PanelAccessControllerTests)` çalıştır, olmayan GET için 404 gör.
- [ ] **Uygulama** · `PanelAccessController` üzerinde `ApiController` ve `Bearer-Customer` kullan. Salt istek bilgisinden üret, `Cache-Control: no-store` gönder. Hedef eleman parametresi alma. Y08 devreye girene kadar bu ortak GET için `AllowStockStaff` kullan. Envanter testinde geçici ek izni özgün 31 eylemden ayrı doğrula. Giriş ve yenileme yanıtlarının biçimini değiştirme.
- [ ] **Yeşil** · `S(PanelAccessControllerTests,PanelControllerConventionTests,OperatorLoginTests,StockStaffEndpointInventoryTests)` yeşil olsun. Güncel panelde sıfır seçimle erişim bilgisi, yenileme ve çıkış çalışsın.
- [ ] **Commit** · LiveDeck'te commit et · `feat(panel-api): oturumun bölüm listesini döndür`.

### Y05 · Tek eyleme tek kural bağlayan filtreyi tanımla — 2 saat

**Dosyalar** — `F/PanelAccess.cs` (Y03), `+F/PanelAccessFilter.cs`, `+T/Auth/PanelAccessFilterTests.cs`. Örnek `F/OperatorRoles.cs:18–29` ve `F/StockStaffScopeFilter.cs:12–32`.

**Arayüzler** — **Tüketir** `PanelAccess? PanelAccess.Current(HttpContext context)`, `bool PanelAccess.Allows(PanelSection anyOf)` ve `bool OperatorPanelVersion.IsCurrent(string? version)`. **Üretir** `PanelAccessAttribute(PanelAudience audience)` veya `PanelAccessAttribute(PanelSection anyOf)`, `bool PanelAccess.HasUsableSection()`, `bool PanelAccessFilter.IsAllowed(FilterContext context)`, `Task PanelAccessFilter.OnAuthorizationAsync(AuthorizationFilterContext context)`.

- [ ] **Test** · `TumMaskeler_IsaretsizCiftVeGecersizKuralKapali` yaz. 512 seçimi tek bit, iki bitli okuma, `PanelAudience.OwnerOnly`, `PanelAudience.AnyOperator` ve `PanelAudience.UsableSection` ile sına. Son kural 0 ve henüz kurulu olmayan yalnız `returns` için kapalı, kullanılabilir tek bölümde açık olsun. Boş, bilinmeyen, çoğul veya çelişkili metadata ve eksik istek verisinde elemanı reddet. Kural yalnız metoda konabilsin.
- [ ] `Surum_BolumdenVeBaglamadanOnce` yaz. Geçerli operatörün lisansı açılınca aynı jetonla başlıksız erişim, liste, banka ve yazma 409 alsın. Güncel sürümde izinli ve kapalı işlem sırasıyla geçsin ve 403 alsın. Sahip başlıksız çalışsın.
- [ ] **Kırmızı** · `S(PanelAccessFilterTests)` çalıştır, işaretsiz eylem ve sürümü atlayan istekte kırmızıyı gör.
- [ ] **Uygulama** · `F/PanelAccessFilter.cs` içinde özniteliği tekil ve kalıtımsız tanımla. Yetki kontrolünü model bağlamadan ve kaynak filtrelerinden önce çalışan `IAsyncAuthorizationFilter` olarak kur. Kimliği doğrulanmış operatörde `/api/panel` altında bağlı lisansın `SectionsEnabled` değeri doğruysa Y03 sürüm reddini önce döndür. Sürüm uygunluğu tek başına hiçbir ucu açmasın. `GET /api/panel/access` ve cihaz yolları da bu kapsamdadır. Tek ve ortak bölüm kurallarında kesişim gerekir. `AnyOperator` sıfırda da oturum, erişim bilgisi ve kendi cihazını kaldırma için geçerlidir. `UsableSection` verilenlerle sunucuda kullanıma açılmış bölümlerin kesişimini arar. Bu sürümde ilk sekiz kullanılabilir. Sahip bölüm maskesinden bağımsızdır. Kayıt değişimi Y08'de.
- [ ] **Yeşil** · `S(PanelAccessFilterTests)` yeşil olsun. İşaretsiz yeni metot, yanlış hedef, eksik operatör özelliği ve sahibe ayrılmış eylem için olumsuz örnekleri ayrı ayrı doğrula. Sürüm reddinde lisans çözen banka filtresine, model bağlamaya ve eyleme girilmesin.
- [ ] **Commit** · LiveDeck'te commit et · `feat(auth): eylem düzeyinde bölüm kuralını tanımla`.

### Y06 · Ekip listesini arayana göre daralt — 1,5 saat

**Dosyalar** — `C/PanelOperatorsController.cs:35–44,106–122,158–173`, `TC/PanelOperatorsControllerTests.cs:100–117`, `T/Auth/OperatorLoginTests.cs:355–370`.

**Arayüzler** — **Tüketir** `PanelAccess? PanelAccess.Current(HttpContext context)` ve `bool PanelAccess.HasUsableSection()`. **Üretir** `Task<IActionResult> PanelOperatorsController.List(CancellationToken ct)` içinde sahip için `OperatorDto(Guid Id, Guid LicenseId, string Email, string Name, string Role, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? RevokedAt, string[] Permissions)`, eleman için yeni `TeamMemberDto(Guid Id, string Name, string Email, DateTimeOffset? LastLoginAt)` dizisi.

- [ ] **Test** · `Ekip_HamJsonBaskaUyeninYetkisiniTasimaz` yaz. Sahip kendi lisanslarının satırlarını ve doğru dizileri görsün. Kullanılabilir bölümü olan eleman X'teki aynı hesabın ekip satırlarını görebilsin. Ham JSON'da diğer üyelerin rolü ve yetki alanları hiç bulunmasın. Sıfır veya yalnız kurulu olmayan bölümle liste 403 olsun.
- [ ] **Kırmızı** · `S(PanelOperatorsControllerTests,OperatorLoginTests)` çalıştır. Fazla alanları ve boş seçimle 200'ü gör. Bu testlerde izinli üyeyi göçteki gibi açık maskeyle hazırla.
- [ ] **Uygulama** · `List` için Y05'in `UsableSection` kuralını kullan. Y08'de genel filtre devreye girene kadar listeyi aynı koşulla koru, Y08'de geçici denetimi kaldır. Sorguda hesabın mevcut lisans kümesini koru. Sahip satırlarında maskeyi sorgudan sonra anahtarlara dönüştür, `ToDto` ile davet yanıtını tutarlı tut. Elemanda yalnız `TeamMemberDto` üret. Ekipte sahip satırı üretme. Yanıt saklanmasın.
- [ ] **Yeşil** · `S(PanelOperatorsControllerTests,OperatorLoginTests)` yeşil olsun. Başka müşteri için sıfır satır ve sahipte eski alanların korunmasını doğrula.
- [ ] **Commit** · LiveDeck'te commit et · `feat(panel-api): ekip listesindeki yetkileri yalnız sahibe göster`.

### Y07 · Daveti kapalı başlat ve seçimleri doğrula — 2,5 saat

**Dosyalar** — `C/PanelOperatorsController.cs:35–103`, `TC/PanelOperatorsControllerTests.cs:53–115`, `TC/PanelOperatorsAuditTests.cs:53–113`, `T/TestHelpers/PanelOperatorHelper.cs:15–26`, `T/Auth/OperatorLoginTests.cs:50–87,272–301`, `T/Auth/StockStaffScopeTests.cs:113–126,375–395,422–432,468–510`. Davetle erişim hazırlayan diğer testler aşağıdadır. `S/Domain/License.cs:46–47` (Y02), `+TC/OperatorInviteActivationTests.cs`.

**Arayüzler** — **Tüketir** `bool PanelSections.TryParse(IReadOnlyList<string>? keys, out PanelSection value)`, `bool OperatorRoles.IsAssignable(string? role)`. **Üretir** genişletilmiş `InviteRequest(string Email, string Name, string Password, string? Role, string[]? Permissions = null)`, `Task<IActionResult> PanelOperatorsController.Invite(InviteRequest req, CancellationToken ct)` → 201 ve Y06 `OperatorDto`.

- [ ] **Test** · `Davet_SecilmemisBolumlerKapali` yaz. Alan yok, null veya `[]` gelince 0, geçerli alt kümede yalnız seçilenler, geçersiz anahtar, tekrar, atanamayan rol veya sayısal maske denemesinde 400 ve sıfır kayıt bekle. Operatör 403, çakışma 409 alsın.
- [ ] **SQL** `IlkDavet_YalnizBagliLisanstaKutucuklariAcar` yaz. Başarısız davet iki lisansı da etkilemesin. İlk başarılı seçim kaydında, `[]` dahil, yalnız hedef lisansın zamanı dolsun. Dizi verilmeden oluşturulan sıfır maskeli hesap zamanı değiştirmesin. Sonraki davet zamanı değiştirmesin.
- [ ] **Kırmızı** · `S(OperatorInviteActivationTests,PanelOperatorsControllerTests)` çalıştır, seçim ve açılış zamanının saklanmadığını gör.
- [ ] **Uygulama** · `Invite` içinde önce sahip koşulunu doğrula. İstek türünde bilinmeyen alanları reddet. `role` alanını doğrulayıp koru, yoksa `staff` yaz. Rol seçim üretmez. Yeni panel yalnız anahtarları gönderir. Sahipten gelen dizi ile hesabı tek kayıtta sakla. `ResolveLicenseAsync` ilk etkin lisansa bağlamayı sürdürsün (`C/PanelOperatorsController.cs:72,162–173`). Sahip seçim dizisi verdiyse `License.OperatorSectionsEnabledAt` değerini yalnız boşken UTC olarak yaz. Davetle aynı veritabanı işlemini kullan. Yarışta dolu tarihi ezme. Tek bağ Y00'daki hesap geneli işleri daraltmasın.
- [ ] Geçişteki kullanıcıyı canlandıran hazırlıklara açık dizi ver. Rol değişimini sınayan S05 örneğinde rol ve maskeyi ayrı ayrı değiştir. Aynı düzeltmeyi `TC/PanelBankTransfersApprovedTests.cs:748`, `TC/PanelBankTransfersControllerTests.cs:1807`, `TC/PanelPaymentExpectationsControllerTests.cs:441`, `TC/PanelPaymentsBankChoiceTests.cs:597`, `TC/PanelShippingStepsControllerTests.cs:869`, `TC/PanelWhatsAppMessageTemplatesControllerTests.cs:385`, `T/Services/Bank/BankConfirmTests.cs:1803` ve `T/Services/Bank/BankRevertTests.cs:1460` için uygula. Seçimsiz daveti ayrıca sına. Üçüncü lisansa ait olumlu kararı koru. `TC/PanelPaymentsBankChoiceTests.cs:234–244,260–262,593–600` içinde personelin farklı bir lisansa bağlı olduğunu da doğrula.
- [ ] **Yeşil** · `S(OperatorInviteActivationTests,PanelOperatorsControllerTests,PanelOperatorsAuditTests,OperatorLoginTests,StockStaffScopeTests)` yeşil olsun. Yeni davet göç eşlemesini tetiklemesin.
- [ ] **Commit** · LiveDeck'te commit et · `feat(ekip): davet seçimlerini sunucuda doğrula`.

### Y08 · Envanteri doğrula ve varsayılan kapalı filtreyi devreye al — 3 saat

**Dosyalar** — Tablodaki mevcut 31 `C/` denetleyicisi ve Y04, `S/Controllers/Auth/AuthController.cs:186–189,225–234`, `S/Program.cs:1006–1007,1330–1360`, `F/OperatorRoles.cs:18–29`, `F/StockStaffScopeFilter.cs:12–32`, Y05 filtresi, `C/PanelBankLicenseScopeFilter.cs:15–35`. `T/Auth/StockStaffEndpointInventoryTests.cs:32–117`, `T/Auth/OperatorLoginTests.cs:111–119`, `T/Auth/StockStaffScopeTests.cs:514–582`, `T/Controllers/Licenses/LicensesWpfStockPullControllerTests.cs:28–39,83–122`, `+T/Auth/PanelEndpointInventoryTests.cs`, `TC/PanelControllerConventionTests.cs:42–77`. `C/PanelPaymentExpectationsController.cs:19–30,43–52`, `TC/PanelPaymentExpectationsControllerTests.cs:50–104,113–130`, `C/PanelShippingStepsController.cs:10–12,47–48,64–122`, `TC/PanelShippingStepsControllerTests.cs:112–167,601–650` ve `TC/PanelDataControllerControllerTests.cs:68–80`. Hata başlıkları için `T/Auth/StockStaffScopeTests.cs:535,551`, `TC/PanelBankTransfersControllerTests.cs:111`, `TC/PanelPaymentExpectationsControllerTests.cs:89`, `TC/PanelShippingStepsControllerTests.cs:167,650` ve `T/Services/Bank/BankRevertTests.cs:121`.

**Arayüzler** — **Tüketir** `Task PanelAccessFilter.OnAuthorizationAsync(AuthorizationFilterContext context)` ve `bool PanelAccessFilter.IsAllowed(FilterContext context)`. **Üretir** kayıtlı genel filtre, `Task PanelBankLicenseScopeFilter.OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)` ve testte `void PanelEndpointInventoryTests.HerPanelEylemiTekKuralli()`.

- [ ] **Test** · `HerPanelEylemiTekKuralli` ile çalışan uygulamanın `EndpointDataSource.Endpoints` kümesini tara. Rota öneki veya panel denetleyici alanından bulunan fiil, rota, eylem ve tek kuralı bağımsız beklenen tabloyla iki yönlü karşılaştır. Yeni/eksik eylem, başka ad alanında panel rotası, fazladan fiil, işaretsiz veya sınıftan miras izin, anonim erişim ve kural genişlemesi testi kırsın.
- [ ] `RotaRetleri_IsMantiginaGirmez` ve `StokGecisi_31EyleminTamami` yaz. Bağımsız tablodan geçerli yol değerleri üret. Bölüm kuralında tüm gerekli bitler eksikse, sahip kuralında 511'li elemanda, kullanılabilir bölüm kuralında 0 ve yalnız 256'da HTTP 403 bekle. Her eleman kuralında eksik maske örneği yoktur. Anonim korunan istekler 401 alsın. Eyleme girilmediğini doğrula. İzinli eşleşmeyi Y05 ve gerçek metadata üzerinden ölç.
- [ ] `EtkinLisans_GuncellemeReddiOnceGelir` yaz. Aynı tablodaki tüm korumalı panel yollarında başlıksız veya eşik altındaki geçerli eleman oturumu için 409 `panel-update-required` bekle. Yetki reddi, banka seçimi, bozuk gövde ve eksik `view` bu yanıtı değiştirmesin. Güncel sürümde üstteki 403 ve başlıksız sahipte olağan doğrulama geçsin.
- [ ] `SonKutu_EkipVeProfilKapali_OturumAcik` yaz. İlk Ekip okuması 200 olsun. Y09 öncesinde ikinci bağlamdan son izni kaldır, Y09'da aynı senaryoyu sahip PUT'uyla da çalıştır. Aynı jetonla Ekip, profil ve cihaz kaydı 403, gövdede üye bilgisi yok, erişim 200 ve boş dizi olsun. Yenileme çalışsın, yeni erişimle de liste 403 ve çıkış başarılı olsun. Profil okuma ve yazma 511'li elemana dahi kapalı olsun.
- [ ] `YalnizOdeme_KargoListesiVar_KararYok` yaz. `payments` tek başına ve 511'li elemanda bekleyen adımlar listesi 200, geçerli adımla aday ve karar 403 olsun. Adım, kargo sürümü ve karar olayı değişmesin. Sahip aynı adayları okuyup karar verebilsin.
- [ ] `BankaBasligi_YetkisizkenSorgulanmaz` yaz. Tahsis geri almada personel için doğru, yanlış ve eksik banka başlığını geçerli, bozuk GUID'li, boş, bozuk JSON ve desteklenmeyen içerikle çaprazla. Hepsi 403, banka okuyucusu ve model bağlama çağrısı sıfır, yazma yok. Sahipte doğru veya eksik başlıkla bağlanamayan JSON/GUID 400 `ValidationProblem`, eksik istek kimliği 400 `invalid-request`, uygunsuz içerik 415, yanlış başlık bağlamadan önce 404 olsun.
- [ ] **Kırmızı** · `S(PanelEndpointInventoryTests,StockStaffEndpointInventoryTests,PanelPaymentExpectationsControllerTests,PanelShippingStepsControllerTests,PanelDataControllerControllerTests)` çalıştır. Eksik kurallar, personel için eski 400, açık aday/karar ve profil 200'ünü gör.
- [ ] **Uygulama** · Tabloyu metotlara işle. Yalnız beş ortak GET için birden çok bit kabul et. Y04 geçici izni dahil eski stok işaretlerini ve filtresini kaldır. Y05'i genel filtre olarak kaydet. Y06 geçici liste denetimini kaldır. Banka filtresindeki eski `IsAllowed` çağrısını değiştir. Bölüm ve sahip ihlalleri 403 olsun. Sahip koşulu için `owner-only`, bölüm koşulu için `section-forbidden` kullan. Tahsis geri almanın mevcut hata ayrıntısını koru. Rol adına göre hata seçme. Dosyalar listesindeki hata başlığı iddialarını buna göre güncelle.
- [ ] `Tahsis_geri_almasi_yalniz_sahip_personel_403` içindeki personel 400 ve `errors` beklentisini 403 `owner-only` ile değiştir. `Tahsis_Wpf_kapsami_model_baglamasindan_once` sahibin 400/415 ve 404 ayrımını korusun. Denetleyicinin sınıf ve eylem açıklamalarında sahip kontrolünü bağlamanın önüne al. `PanelShippingStepsController` açıklamasını ve testte 161, 638–645'teki personel başarılarını yukarıdaki retlerle değiştir. `Personel_okur_ama_degistiremez` yerine profil GET/PUT için sahip ve eleman ayrımını sına.
- [ ] S05 yenileme ve çıkış işaretini yeni ortak kurala geçir. Giriş, yenileme, çıkış, CSP ve diğer kimlik şemalarının mevcut doğrulamasını bozma. Panel dışı işaretsiz kimliği doğrulanmış operatöre izin verme. S21 `MasaustuUclari_OperatoreKapali` testine dokuz izni açık ve eski rolsüz operatörü de dahil et (stok planı 342–353, `S/Controllers/Licenses/LicensesWpfStockPullController.cs:41–44,92–107`).
- [ ] **Yeşil** · Kırmızı adımındaki beş sınıf ile `S(PanelControllerConventionTests,StockStaffScopeTests,OperatorLoginTests,PanelBankTransfersControllerTests,BankRevertTests,MasaustuUclari_OperatoreKapali)` yeşil olsun. Eski 31'lik sabit listeyi koru. 108 mevcut eyleme Y04 eklenince 109, Y09 ile 110 eylem bekle. İade planı her yeni eylemi kendi görevinde ekler. Y08'de her rota için başarılı iş hazırlığı kurma. Başarı ve yan etki kanıtını aşağıdaki testlerden izle.
- [ ] **Commit** · LiveDeck'te commit et · `feat(auth): tüm panel eylemlerinde bölüm kuralını zorunlu tut`.

| Y08'in denetlediği kurallar | Başarılı işlemi ve alanları doğrulayan görev veya mevcut test |
|---|---|
| Erişim, Ekip ve oturum | Y03–04, Y06–07, Y09 · `PanelOperatorsControllerTests`, `OperatorLoginTests`, `OperatorAccessTests`, `OperatorInviteActivationTests`, `OperatorPermissionsRelationalTests` |
| Katalog, stok ve ortak ürün okumaları | Y10–11 · `PanelProductsControllerTests`, `PanelCategoriesControllerTests`, `PanelProductVariantsControllerTests`, `PanelBarcodesControllerTests`, `PanelProductPhotoControllerTests`, `PanelBroadcastCodesControllerTests`, `PanelStockControllerTests` |
| Siparişler, kargo, rapor, arama ve müşteri | Y12–13 · `PanelReportAccessTests`, `PanelCustomerAccessTests`, `PanelShipmentsControllerTests`, `PanelCustomerBalanceControllerTests` |
| Dekont, banka, kargo adımları ve tahsis | Y14–15 · `PanelPaymentDecisionConcurrencyTests`, `PanelPaymentsBankChoiceTests`, `PanelBankTransfersControllerTests`, `PanelShippingStepsControllerTests`, `PanelPaymentExpectationsControllerTests` |
| Sohbet, şablon, etiket, duyuru ve cihaz | Y16–19 · `PanelWhatsAppConversationsControllerTests` ve Y16'daki şablon/etiket testleri, `PanelBroadcastPostsControllerTests`, `PanelDevicesControllerTests`, `FcmPanelDeliveryTests` |
| Sahip ayarları, profil, destek ve davet kodu | `PanelWhatsAppAccountControllerTests`, `PanelNetgsmAccountControllerTests`, `PanelDataControllerControllerTests`, `PanelSupportRequestsControllerTests`, `PanelShopperCodeControllerTests` |

### Y09 · Sahibin seçimini tek koşullu güncellemeyle kaydet — 3 saat

**Dosyalar** — `C/PanelOperatorsController.cs:106–150`, `+TC/OperatorPermissionsRelationalTests.cs`, `T/Auth/PanelEndpointInventoryTests.cs` (Y08). Yarış örneği `T/Controllers/Auth/OperatorRefreshConcurrencyTests.cs:40–48,247–277`. `S/Domain/License.cs:46–47` (Y02).

**Arayüzler** — **Tüketir** `Guid TenantClaims.GetTenantCustomerId(this ClaimsPrincipal principal)` ve `bool PanelSections.TryParse(IReadOnlyList<string>? keys, out PanelSection value)`. **Üretir** `SetPermissionsRequest(string[] Permissions, string[] ExpectedPermissions)`, `Task<IActionResult> PanelOperatorsController.SetPermissions(Guid id, SetPermissionsRequest req, CancellationToken ct)` → 200 ve güncel `OperatorDto`. Yalnız sahip için `PUT /api/panel/operators/{id:guid}/permissions`.

- [ ] **Test** · **SQL** `SahipKilitlenmez_AyniJetonBirSonrakiIstekteReddedilir` yaz. 511'li operatör dahi başkasını veya kendini değiştiremesin. Sahip kimliği ve yabancı satır 404 olsun. Eksik, null, geçersiz, yinelenen seçim, rol veya sahip ekleme 400 alsın. `[]` geçerli olsun. Değişiklikten önce 200 veren aynı jeton hemen sonra 403, geri açılınca 200 alsın.
- [ ] `IkiSahipSekmesi_EskiSecimYeniKarariEzmez` yaz. `SonKutu_EkipVeProfilKapali_OturumAcik` senaryosunda son izni gerçek sahip isteğiyle kaldır. Aynı operatörün eski erişimiyle 403'ü doğrula.
- [ ] **SQL** `IlkSecim_LisansVeMaskeyiBirlikteKaydeder` yaz. Yalnız hedef lisans ve başarılı PUT için zaman dolsun. Boş dizi veya mevcut seçimi ilk kez onaylama da geçerli olsun. Hata, yarış kaybı ve başka müşteri sıfır etki bıraksın. Aynı lisansın ikinci elemanı başlıksızsa bir sonraki istekte 409, diğer lisansın elemanı olağan yanıtı alsın. Son kutuyu kaldırmak sürüm şartını kaldırmasın.
- [ ] **Kırmızı** · `S(OperatorPermissionsRelationalTests)` çalıştır, eksik PUT ve açılış kaydında kırmızıyı gör.
- [ ] **Uygulama** · `SetPermissions` için yalnız sahip kuralını ve beklenen envanteri ekle. Yalnız etkin, bu müşterinin sahip olduğu lisansa ait `OperatorUser` satırını hedefle. Sahip hesabı hiçbir güncelleme yoluna girmesin. İki diziyi doğrula. Kimlik, sahip, lisans, iptal ve eski maske koşullu `ExecuteUpdateAsync` ile yalnız maskeyi değiştir. Sıfır satırda aynı kapsamda yeniden oku, yoksa 404, farklıysa 409, istenen durum zaten varsa 200 ver. Rol, yenileme oturumu ve müşteri değişmesin. Y07 ile aynı açılış kuralını uygula. Koşullu maske yazımı ve bağlı lisansın yalnız boş tarihini doldurma tek veritabanı işleminde tamamlansın. Hata halinde ikisini de geri al.
- [ ] **Yeşil** · `S(OperatorPermissionsRelationalTests,PanelEndpointInventoryTests,PanelOperatorsControllerTests,OperatorAccessTests,SonKutu_EkipVeProfilKapali_OturumAcik)` yeşil olsun. Bağımsız bağlantılardan farklı iki değişiklikte tek kazanan, eski seçimle yazana 409, silmeyle yarışta yeniden oluşturma yok. Son eleman da kapalıyken sahip listeleyip tekrar açabilsin.
- [ ] **Commit** · LiveDeck'te commit et · `feat(ekip): bölüm seçimlerini yalnız sahibi için güncelle`.

### Y10 · Maliyet okumayı ve değiştirmeyi rapor iznine bağla — 2 saat

**Dosyalar** — `C/PanelProductsController.cs:47–77,103,290–346,350–352,463–480,637–715,718–734,796–815`, `TC/PanelProductsControllerTests.cs:15`, `T/Auth/StockStaffScopeTests.cs:598–635,686–712`.

**Arayüzler** — **Tüketir** `bool PanelAccess.Allows(PanelSection anyOf)`. **Üretir** `bool PanelProductsController.HidesCost`, `IActionResult? Validate(UpsertRequest req)`, `Task<ProductDto> ToDtoAsync(Product p, CancellationToken ct)` ve yalnız sunucunun ürettiği `bool UpsertRequest.CostSpecified`.

- [ ] **Test** · `RaporKapali_MaliyetOkunmazVeDegismez` yaz. Katalog açıkken raporsuz okuma null dönsün. Sayı veya `cost:null` göndermek 403 alsın, ad ve maliyet değişmesin. Alanı göndermeden ad değiştirilebilsin.
- [ ] `Maliyet_EksikAlanIleAcikNullAyrilir` yaz. Aynı jetonla rapor izni açılınca yalnız ad güncellemesi maliyeti korusun. `catalog+reports` ile sayı yazılabilsin ve açık `cost:null` maliyeti temizlesin. Sahipte aynı yazma sözleşmesi geçsin.
- [ ] **Kırmızı** · `S(PanelProductsControllerTests,StockStaffScopeTests)` çalıştır. `C/PanelProductsController.cs:463–468` atamasında gerçek maliyetin kaybolduğunu gör.
- [ ] **Uygulama** · `HidesCost` kararını Y03'teki `Reports` bitinden üret. GET, oluşturma, güncelleme, arşiv ve geri açmada erken dönüşler dahil maliyeti yetkisizse null tut. Listeye ekleme. JSON'da `cost` varlığını sunucuda izle. `CostSpecified` dışarıdan atanamasın. `reports` kapalıyken `cost` gönderilirse fiyat denetiminden önce 403 `cost-forbidden` ver. Güncellemede eksik alana dokunma. Yetkili açık null ile temizleyebilsin. Yeni üründe gönderilmeyen maliyet boş başlasın.
- [ ] **Yeşil** · Aynı sınıflar yeşil olsun. `staff` rolüyle `reports` kapalı ve `stock` rolüyle `catalog+reports` açık örneklerini karşılaştır. Yetkiyi geri çekince açık formdan gönderilen değer 403 alsın, başka alanlar da değişmesin.
- [ ] **Commit** · LiveDeck'te commit et · `fix(catalog): maliyeti rapor yetkisine bağla`.

### Y11 · Stok ve katalog okumalarını görünümle ayır — 3 saat

**Dosyalar** — `F/PanelAccess.cs` (Y03), `C/PanelProductsController.cs:79–91,106–220,281–290,835`, `C/PanelBroadcastCodesController.cs:42–43,69–111,120–129`, `C/PanelStockController.cs:63–66,173–201,521`, `+TC/PanelProductAccessTests.cs`, `T/Auth/StockStaffScopeTests.cs:253–345,636–680`.

**Arayüzler** — **Tüketir** `Task<IActionResult> PanelProductsController.List(Guid? categoryId, string? q, bool includeArchived, int page, int pageSize, CancellationToken ct)` ve `Task<IActionResult> PanelProductsController.Get(Guid id, CancellationToken ct)`. **Üretir** üç okumada `view` parametresini `HttpRequest.Query` üzerinden doğrulayan ortak `bool PanelAccess.TryResolveView(HttpRequest request, PanelSection allowed, out PanelSection view, out int errorStatus)`, dar stok projeksiyonu, `Task<IActionResult> PanelBroadcastCodesController.Get(Guid productId, CancellationToken ct)` → `BroadcastCodeCountDto(int Count)` veya `BroadcastCodeDto` dizisi ve `Task<IActionResult> PanelStockController.Movements(Guid productId, Guid? productVariantId, int take = 100, CancellationToken ct = default)`.

- [ ] **Test** · `StokTekBasina_ListedenSayima_KatalogYazamaz` yaz. Yalnız stokla ikinci sayfayı, eksenleri, yayın kodu geçmişini ve sayımı doğrula. Ürün değiştirmek 403 olsun. Yalnız katalog kod sayısını okuyabilsin, kod yazamasın, stok hareketi açamasın.
- [ ] `YalnizStok_KatalogKapanincaUrunOkunur` yaz. Katalog kapanınca aynı oturumla `view=stock` liste ve ayrıntı 200 dönsün. 1–2'deki alanları denetle, fiyat, barkod, fotoğraf galerisi ve maliyet bulunmasın. Listedeki `coverUrl` kalsın. `view=catalog` 403 olsun.
- [ ] `KodGorunumu_StokKapanincaDiziSayiyaDonusmez` yaz. İki izinle `view=stock` dizi, `view=catalog` yalnız sayı nesnesi alsın. Stok kapanınca ilki 403, ikincisi 200 olsun. Tersini ve üç GET'te eksik, geçersiz veya çift parametreyi de sına.
- [ ] **Kırmızı** · `S(PanelProductAccessTests)` çalıştır, fazla alan ve eski rol temelli `orderId` ile kırmızıyı gör.
- [ ] **Uygulama** · `F/PanelAccess.cs` içinde paylaşılan okuma 1–3'ün görünüm kurallarını uygula. Seçilen görünümü izinle doğrulamadan sorguya girme. Yalnız stok görünümünde tam ürün ve imzalı fotoğraf kümesi üretme. Kod sayısı emeklileri içersin. Stok düzenlemesinde kayıtlı ve emekli kodlar ayırt edilsin. Katalog dışındaki sorgularda kategori ve arşiv kapsamını açma. Hareketin sipariş bağını `orders` ile süz, sayımın toplu alanlarını koru.
- [ ] **Yeşil** · **SQL** `S(PanelProductAccessTests,PanelProductsControllerTests,PanelBroadcastCodesControllerTests,StockStaffScopeTests,CountContextRelationalTests)` yeşil olsun. S16–17'nin sayfa toplamı ve kod bayrağı, L1/L2 lisans ayrımı ve görünümlerin ayrı alan kümeleri korunsun. `reports` tek başına üç GET'te de 403 alsın.
- [ ] **Commit** · LiveDeck'te commit et · `feat(stock): stok ve katalog için gerekli ürün alanlarını döndür`.

### Y12 · Yayın, kargo ve rapor yanıtlarını sınırla — 3 saat

**Dosyalar** — `C/PanelOrdersController.cs:35–125`, `C/PanelShipmentsController.cs:49–78,93–126`, `C/PanelStatsController.cs:31–45,64–121`, `+TC/PanelReportAccessTests.cs`. Test dayanakları `TC/PanelOrdersControllerTests.cs:16`, `TC/PanelShipmentsControllerTests.cs:18` ve `TC/PanelStatsControllerTests.cs:13`.

**Arayüzler** — **Tüketir** `PanelAccess? PanelAccess.Current(HttpContext context)` ve Y11 `bool PanelAccess.TryResolveView(HttpRequest request, PanelSection allowed, out PanelSection view, out int errorStatus)`. **Üretir** `Task<IActionResult> PanelOrdersController.ListSessions(int take = 30, CancellationToken ct = default)`, `Task<IActionResult> PanelOrdersController.ListOrdersBySession(Guid sessionId, int take = 500, CancellationToken ct = default)`, `Task<IActionResult> PanelStatsController.Get(string? range, CancellationToken ct)` ve `Task<IActionResult> PanelShipmentsController.List(string? status, string? customerId, int take = 50, CancellationToken ct = default)` için kısıtlı gövdeler.

- [ ] **Test** · `Yayin_OzetCsvSiparis_AyriAlanKumeleri` yaz. `orders`, `reports`, ikisi, hiçbiri ve sahip için aynı yayını oku. Ham JSON anahtarlarını 4–5 ile karşılaştır. Rapor tek başına dosya için yeterli olsun. Kapalı ödeme sayısı ve yabancı hesabın siparişleri görünmesin. L1'e bağlı eleman L2 yayınını, kargosunu ve ilgili istatistiği X ile aynı kapsamda alabilsin.
- [ ] `MusterilerKapali_SiparisVeCsvBirbirindenBagimsiz` yaz. Yalnız `customers` kalkınca `view=orders` ayrıntısı ve `view=reports` CSV verisi 200 olsun. İkisinde de `customerId` bulunmasın. Yalnız sipariş ve yalnız raporla da kendi okumaları çalışsın.
- [ ] `SiparisGorunumu_KapanincaPlatformsKaybolmaz` yaz. `view=orders` listesinde `platforms` her satırda metin olsun. Sipariş izni kalkınca iki GET'te sipariş görünümü 403, rapor görünümü 200 olsun. Tersini de sına.
- [ ] **Kırmızı** · `S(PanelReportAccessTests)` çalıştır, geniş `OrderDto` ve kapalı bölüm sayaçlarında kırmızıyı gör.
- [ ] **Uygulama** · Y11 ile 4–5'in görünümünü doğrula. X'in müşteri genelindeki yayın, kargo ve istatistik sorgularını, toplamları ve sayfalamayı koru. Ayrıntıyı müşterinin yayını ve yayının kendi lisansıyla sınırla. Yabancı hesabın oturumu 404 olsun. Kapalı sayaçları hesaplama, null dön. Boş istatistikte de aynı kuralı kullan.
- [ ] **Yeşil** · **SQL** `S(PanelReportAccessTests,PanelOrdersControllerTests,PanelStatsControllerTests,PanelShipmentsControllerTests)` yeşil olsun. `orders` tek başına sipariş ve kargo alabilsin, istatistik ve ödeme 403 olsun. `reports` tek başına kargo kayıtlarını alamaz.
- [ ] **Commit** · LiveDeck'te commit et · `feat(reports): yayın verisini açık bölümlere göre süz`.

### Y13 · Arama ve müşteri kartındaki bağlı verileri süz — 3 saat

**Dosyalar** — `C/PanelSearchController.cs:35–124`, `C/PanelCustomersController.cs:36–85,126–145,408–445,502–548`, `C/PanelCustomerBalanceController.cs:77–98,123–135,155–171,188–205,288–300,598–602`, `+TC/PanelCustomerAccessTests.cs`. `S/Services/CustomerSync/CustomerIdResolver.cs:126–137`.

**Arayüzler** — **Tüketir** `Task<(Guid LicenseId, Guid CanonicalId)?> CustomerIdResolver.LocateForTenantAsync(Guid tenantCustomerId, Guid id, CancellationToken ct)`. **Üretir** `Task<IActionResult> PanelSearchController.Search(string? q, CancellationToken ct)` → `SearchResultDto`, `Task<IActionResult> PanelCustomersController.Get(string customerId, CancellationToken ct)` → `CustomerSummaryDto`, `Task<(Guid licenseId, Guid canonicalId, bool valid)> PanelCustomerBalanceController.ResolveAsync(Guid wpfCustomerId, Guid callerCustomerId, CancellationToken ct)`.

- [ ] **Test** · `Arama_MusteriTekBasina_DekontVeSiparisYok` yaz. Üç gruba eşleşen arama, ardından tek tek açılan ek yetkiler ve kapanmış seçimde boş diziler bekle. Yalnız `payments` veya `orders` genel aramaya 403 alsın.
- [ ] **Kırmızı** · `S(PanelCustomerAccessTests)` çalıştır, kapalı grupların hâlâ döndüğünü gör.
- [ ] **Uygulama** · X'in hesap genelindeki lisans kümesini ve `LocateForTenantAsync` ile bulunan kaydın lisansını koru. Arama ve kart alanlarını izinle süz. Sipariş ve kargo kapalıyken müşterinin kendi özetini koru. Bakiye okuma ve yazmada yabancı hesap 404 alsın.
- [ ] **Yeşil** · **SQL** `S(PanelCustomerAccessTests,PanelSearchControllerTests,PanelCustomersControllerTests,PanelCustomerBalanceControllerTests)` yeşil olsun. L1'e bağlı personel L2'deki müşteriyi X'teki gibi bulsun, imleç ve bakiye işlemi doğru kaydı kullansın. Aynı isimli yabancı hesaptan satır ve yan etki 0 olsun.
- [ ] **Commit** · LiveDeck'te commit et · `feat(customers): arama ve müşteri kartını bölüm sınırında tut`.

### Y14 · Çok lisanslı dekont işlerini gerçek SQL üzerinde koru — 3 saat

**Dosyalar** — `+TC/PanelPaymentScopeRelationalTests.cs`, `TC/PanelPaymentsBankChoiceTests.cs:234–244,260–262,593–600`, `TC/PanelPaymentDecisionConcurrencyTests.cs:34–58,83`, `T/TestHelpers/ApiFactory.cs:47,155–157`. Dayanak `C/PanelPaymentsController.cs:65–104,117–147`, `S/Services/Payments/PaymentApprovalService.cs:104–119,148–180`, `S/Services/Bank/BankPaymentDecisionService.cs:1020–1047`, `S/Data/LicenseDbContext.cs:63,91–92,106,126,128–130`.

**Arayüzler** — **Tüketir** `RelationalApiFactory(string connectionString)`, `Task<IActionResult> PanelPaymentsController.List(string? status, string? directive, int take = 50, CancellationToken ct = default)`, `Task<ReceiptApprovalResult> PaymentApprovalService.ApproveAsync(Guid paymentId, Guid customerId, Guid? operatorId, ReceiptBankChoice? choice, CancellationToken ct)` ve `Task<PaymentDecisionOutcome> PaymentApprovalService.RejectAsync(Guid paymentId, Guid customerId, string? reason, CancellationToken ct)`. **Üretir** `Task PanelPaymentScopeRelationalTests.Dekont_KaydinLisansindaKararVeTekEtki()`.

- [ ] **Test** · **SQL** `Dekont_KaydinLisansindaKararVeTekEtki` yaz. `RelationalApiFactory` üzerinden gerçek operatör girişiyle yalnız `payments` açık L1 elemanı L1 ve L2 dekontlarını HTTP listesinde görsün. L2'de ayrı kayıtlarla onay ve ret 204 olsun. Başka müşterinin satırı görünmesin, iki karar 404 olsun. Banka seçimi isteyen L2 kaydında adayların lisansını, yanlış eşleşmenin reddini ve doğru seçim sonrası aynı isteğin tekrarında ikinci karar çıkmadığını doğrula. Yetki kapanınca aynı erişimle liste ve iki yazma 403 olsun.
- [ ] Her adımda bağımsız SQL bağlantısından `Payments`, onaylayanın `ApprovedByOperatorId` değeri, ret sahibi, `BankDecisionEvents`, tahsis, etiket ve bakiye hareketlerini karşılaştır. Etiket ve alışveriş bildirimi üreten örnekte doğru alıcıyı ve tek gönderimi `ApiFactory.Push` ile doğrula. İkinci karar 409, reddedilen veya yinelenen isteğin ek etkisi ve L1'deki değişiklik sıfır olsun.
- [ ] **Kırmızı** · `S(PanelPaymentScopeRelationalTests)` testini önce Y07'nin rol filtresiyle çalıştır. İzin iptalinden sonra liste veya kararın geçtiğini gör. Y00 görevindeki tek lisansa indirilmiş karşı örneğinde L2 başarısı da kırılmalı.
- [ ] **Uygulama** · Y08'in `payments` kuralını kullan. `List`, `ApproveReceiptAsync` içindeki her deneme ve `RejectAsync` için X'in müşteri koşulunu koru. Yetkili dekontun banka eşleşmesi yalnız kendi lisansında çalışır. Elemanın kayıt lisansını servis imzalarına koşul olarak ekleme. Mevcut üç lisanslı testte `offLicense` kararını farklı lisansa bağlı personelle başarılı tut.
- [ ] **Yeşil** · `S(PanelPaymentScopeRelationalTests,PanelPaymentsControllerTests,PanelPaymentsBankChoiceTests,PaymentApprovalServiceTests,PanelPaymentDecisionConcurrencyTests,PanelPaymentDecisionSideEffectTests)` geçsin. İki lisanslı HTTP sınaması SQL Server üzerinde gerçekten çalışmış olsun.
- [ ] **Commit** · LiveDeck'te commit et · `test(payments): lisanslar arası mevcut dekont kapsamını doğrula`.

### Y15 · Havalenin mevcut banka lisansı seçimini gerçek HTTP ile doğrula — 3 saat

**Dosyalar** — `+TC/PanelBankScopeRelationalTests.cs`, `TC/PanelBankTransfersRelationalTests.cs:528–565`, `TC/PanelShippingStepsRelationalTests.cs:330–342`, `TC/PanelShippingStepsControllerTests.cs:159–167,638–650`, `TC/PanelBankTransfersControllerTests.cs:67–111,1807`. Dayanak `C/PanelBankLicenseScopeFilter.cs:15–52`, `S/Services/Bank/BankTransferReader.cs:151–167,277–280`, `C/PanelBankTransfersController.cs:69–73,98–119,173–203,212–224,273–325,365–386`, `C/PanelShippingStepsController.cs:64–83,103–122`.

**Arayüzler** — **Tüketir** `RelationalApiFactory(string connectionString)`, `Task<Guid?> PanelBankLicenseScopeFilter.ResolveAsync(HttpContext context, BankTransferReader reader, CancellationToken ct)` ve `Task<Guid?> BankTransferReader.BankLicenseAsync(Guid tenant, CancellationToken ct)`. **Üretir** `Task PanelBankScopeRelationalTests.Banka_BaslikliVeBasliksiz_AyniIsLisansi()`.

- [ ] **Test** · **SQL** `Banka_BaslikliVeBasliksiz_AyniIsLisansi` yaz. `RelationalApiFactory` ile aynı hesapta iki banka lisansı kur. L1'e bağlı operatörde ilk uygun lisans L2 olsun. Ters sırayı ve yalnız bir uygun lisansı da dene. Sadece `payments` ile başlıksız ve seçilen lisansın `X-OrderDeck-Bank-License` başlığıyla HTTP liste, sayaç, müşteri seçimi, istekler, kargo listesi, onay ve kararın tekrarını karşılaştır. Diğer lisans veya yabancı başlık 404, izin kapalıysa her başlıkta 403 bekle.
- [ ] Aynı istek kimliği ilk sonucu döndürsün. Başlıksız kullanıcı diğer lisansın işlemine erişemesin. Y08'deki aday ve karar 403'ünü SQL'de de doğrula. Her yazımdan sonra bağımsız bağlantıyla hareket, `Payments`, `BankDecisionEvents`, `PaymentShipmentSteps`, `Shipments`, tahsis ve `CustomerBalanceTransactions` farklarına bak. Fazla bakiye oluşturan örnekte tek hareket, uygun geri almada tek ters etki bekle. Bildirimleri kayıtçıdan say. İkinci deneme, yasak istek ve diğer lisansta ilave karar, gönderim ve bakiye etkisi sıfır olsun.
- [ ] **Kırmızı** · `S(PanelBankScopeRelationalTests)` testini önce Y07'de çalıştır. Yetkisi kaldırılmış personelde eski izin ve açık aday/karar yolunu gör. L1'e sabitlenmiş karşı örnekte L2 doğrulaması da kırılmalı.
- [ ] **Uygulama** · Y08 sonrası `VerifyAsync` ve başlıksız `ResolveAsync` aynı mevcut `BankLicenseAsync` sorgusunu kullansın. Banka koşullarını, `IssuedAt` ve ardından kimlik sırasını koru. Başlıkla lisans seçtirme. İşlemin lisansını elemanın bağlı lisansına zorlayan aşırı yük ekleme. Personelin 48 saatlik sınırını ve tahsis geri alma yasağını koru.
- [ ] **Yeşil** · `S(PanelBankScopeRelationalTests,PanelBankTransfersControllerTests,PanelShippingStepsControllerTests,PanelBankTransfersRelationalTests,PanelShippingStepsRelationalTests,PanelPaymentExpectationsControllerTests,BankConfirmTests,BankRevertTests)` geçsin. Doğrudan okuyucu sınamalarına ek olarak HTTP ve bağımsız SQL sonuçlarını doğrula.
- [ ] **Commit** · LiveDeck'te commit et · `test(bank): operatörün banka seçimini ve tek karar etkisini doğrula`.

### Y16 · WhatsApp izinlerini hesap kurulumundan ayır — 2 saat

**Dosyalar** — `C/PanelWhatsAppConversationsController.cs:64–73,119–146,167,224,298,387,421,443,496`, `C/PanelWhatsAppApprovedTemplatesController.cs:58–61`, `C/PanelWhatsAppMessageTemplatesController.cs:212–217`, `C/PanelWhatsAppLabelsController.cs:47,72,103,130`, `C/PanelWhatsAppLabelRulesController.cs:53,84`, `C/PanelWhatsAppTemplatesController.cs:31–58`, `TC/PanelWhatsAppConversationsControllerTests.cs:14`, `TC/PanelWhatsAppAccountControllerTests.cs:167,555`.

**Arayüzler** — **Tüketir** `Task<Guid?> PanelLicenseScope.ResolveAsync(LicenseDbContext db, Guid customerId, CancellationToken ct)`. **Üretir** `Task<IActionResult> PanelWhatsAppConversationsController.List(Guid? labelId, int limit, CancellationToken ct)` içinde süzülmüş `ConversationDto.LatestDekont` ve `Task<IActionResult> PanelWhatsAppTemplatesController.Get(CancellationToken ct)` içinde lisansa ait `TemplatesDto`.

- [ ] **Test** · `Sohbet_IlkEtkinLisans_Dekontsuz_BaglamaYasak` yaz. İlk etkin lisans L1, eleman bağı L2 olsun. Yalnız `whatsapp` ile X'teki L1 mesajları ve şablonları açılsın. Ödeme kapalıyken ayrıştırılmış dekont görünmesin. Dokuz seçimle bile `whatsapp/account` altındaki dört uç 403 olsun.
- [ ] **Kırmızı** · `S(PanelWhatsAppConversationsControllerTests,PanelWhatsAppAccountControllerTests)` çalıştır. Kapalı ödeme özetinin dönmesiyle kırmızıyı gör.
- [ ] **Uygulama** · İletişim denetleyicilerinde `PanelLicenseScope.ResolveAsync(_db, User.GetTenantCustomerId(), ct)` çağrısını ve eski şablonların eşdeğer ilk etkin lisans sorgusunu koru. Ödeme yokken dekont sorgusunu atla. İki izinle yalnız önizleme alanlarını ekle. Y08'in etiket ve şablon kuralları, hesap sahibinin bağlantı kontrolü ile birlikte geçsin. Dış gönderimleri test çiftleriyle sınırla.
- [ ] **Yeşil** · Aynı ikili ve `S(PanelWhatsAppApprovedTemplatesControllerTests,PanelWhatsAppMessageTemplatesControllerTests,PanelWhatsAppLabelsControllerTests,PanelWhatsAppLabelRulesControllerTests)` yeşil olsun. Seçilmeyen L2 veya yabancı hesap sohbetiyle okuma, mesaj ve etiket değişikliği yapılamasın.
- [ ] **Commit** · LiveDeck'te commit et · `feat(whatsapp): sohbetleri lisans ve ödeme seçimine göre süz`.

### Y17 · Medya imzası ile teslimin sınırını doğrula — 2,5 saat

**Dosyalar** — `C/PanelBroadcastPostsController.cs:44–70,89–155,240–254,291–342,348–425`, `C/PanelWhatsAppConversationsController.cs:31,220–252`, `C/PanelProductPhotoController.cs:66–88,261`, `C/PanelProductsController.cs:215,808`, `S/Services/BroadcastPosts/R2BroadcastMediaStorage.cs:47–69`, `S/Services/WhatsApp/R2WhatsAppMediaStore.cs:63–71`. `TC/PanelBroadcastPostsControllerTests.cs:13`, `TC/PanelWhatsAppConversationsControllerTests.cs:349–369`, `T/TestHelpers/ApiFactory.cs:53,169–171`, `+TC/PanelMediaAccessTests.cs`. Doğrudan kullanıcılar `P/screens/WhatsAppSohbetScreen.tsx:214–254`, `P/screens/DuyuruDetayScreen.tsx:79–83`.

**Arayüzler** — **Tüketir** `Task<string> IBroadcastMediaStorage.CreateUploadUrlAsync(string objectKey, string contentType, long sizeBytes, CancellationToken ct = default)`, `Task<string> IBroadcastMediaStorage.CreateDownloadUrlAsync(string objectKey, CancellationToken ct = default)` ve `Task<string> IWhatsAppMediaStore.CreateDownloadUrlAsync(string objectKey, TimeSpan? expiry = null, CancellationToken ct = default)`. **Üretir** testte `Task PanelMediaAccessTests.KullanilmamisImza_YeniIstektenFarkliSonaErer()`. `Task<IActionResult> PanelBroadcastPostsController.GetMediaUrl(Guid id, CancellationToken ct)` → `MediaUrlResponse` korunur.

- [ ] **Test** · `Duyuru_HesapListesiVeIlkEtkinLisans` yaz. L2'ye bağlı eleman X'teki gibi L1 ve L2 duyurularını okuyup doğru kaydı sabitleyebilsin. Oluşturma ve yükleme ilk etkin lisansta, tekil medya ilgili duyurunun lisansında kalsın. Yabancı hesap ve yanlış nesne öneki reddedilsin.
- [ ] `KullanilmamisImza_YeniIstektenFarkliSonaErer` yaz. Duyuru PUT/GET, sohbet GET ve katalog fotoğrafı PUT/GET imzalarını al, henüz kullanma. İlgili bölümü kapat. Aynı oturumun yeni adres, mesaj, ürün fotoğrafı veya gönderi isteği 403, yeni imza ve ekleme sayısı 0 olsun. Stok için izinli kapak okumasını ayrı tut. Önceden alınmış adresin **ilk** kullanımını iptalden önce yapma.
- [ ] **Kırmızı** · `S(PanelMediaAccessTests,PanelBroadcastPostsControllerTests)` ile önce Y07'de bölüm kapanınca yeni imzanın üretildiğini gör. Süreyi dikkate almayan test deposunun da süre sonrasını kabul ettiğini göster.
- [ ] **Uygulama** · Y08'in bölüm kuralını imzalama önünde tut. Duyurularda `ResolveActiveLicenseAsync` ve `License.CustomerId` koşullarını koru. İmzayı ve bildirim alıcılarını seçilmiş kaydın lisansıyla eşleştir. Testte gerçek imzalama süresini kontrol et, sahte saatli depolama çiftiyle dış ağa çıkmadan doğrudan teslimi ayrı sına. İmzaları kaydetme.
- [ ] **Yeşil** · `S(PanelMediaAccessTests,PanelBroadcastPostsControllerTests,PanelWhatsAppConversationsControllerTests,PanelProductPhotoControllerTests,BroadcastPostPushFanOutTests)` geçsin. İlk kullanım iptalden sonra ama süre dolmadan başarılı olabilir. İmza anından itibaren duyuru ve ürün PUT için 10 dakika, bunların GET'i ve sohbet GET için 5 dakika dolduktan sonra yeni aktarım reddedilsin. Eski PUT çalışsa dahi kapalı bölümde iliştirme veya yayımlama 403 kalsın. Anında ret garantisi LicenseServer içindir. R2'ye doğrudan teslim her istekte bölüm denetimi yapmaz. İndirilmiş içerik geri alınamaz.
- [ ] **Commit** · LiveDeck'te commit et · `test(media): yeni imza ile eski adresin geçerliliğini ayır`.

### Y18 · Android cihaz bağını hesap geçişinde kaldır — 2,5 saat

**Dosyalar** — `S/Domain/PushDevice.cs:9–26`, `S/Data/LicenseDbContext.cs:469–480`, `S/Data/Migrations/LicenseDbContextModelSnapshot.cs:3114–3151`, `+S/Data/Migrations/*_PanelDevicePrincipal.cs` ve `.Designer.cs`, `C/PanelDevicesController.cs:31–108`, `TC/PanelDevicesControllerTests.cs:19–65,116–157`, `+T/Data/PanelDevicePrincipalMigrationTests.cs`.

**Arayüzler** — **Tüketir** `PanelAccess? PanelAccess.Current(HttpContext context)`. **Üretir** `bool? PushDevice.RegisteredAsOwner`, `Guid? PushDevice.OperatorId`, `Guid? PushDevice.BindingId`, `RegisterDeviceRequest(string DeviceId, string Platform, string PushToken, Guid? BindingId = null)`, `Task<IActionResult> PanelDevicesController.Register(RegisterDeviceRequest req, CancellationToken ct)` ve `Task<IActionResult> PanelDevicesController.Unregister(string token, CancellationToken ct)` → 204.

- [ ] **Test** · **SQL** `OrtakAndroid_SahipKaydiHesapDegisinceKullanilmaz` yaz. Eski Android'de sahip POST'u 204 olsun. Aynı cihazda normal çıkıştan sonra yapay DELETE olmadan, kutucukları açık lisansın başlıksız eleman POST'u 409 alsın. Güncel uygulamada 0 ve yalnız 256 için POST 403 olsun. Hiçbirinde etkin bağ oluşmasın. Başka cihazdaki geçerli sahip bağı kalsın.
- [ ] `CihazBaginiKaldirmak_KayitYetkisiVermez` yaz. Güncel sahipten 0 veya 256'ya geçişte Y29'un gerçek kaldırması 204 alsın. Sonraki izinli eleman kaydolabilsin. Gecikmiş silme yeni bağı etkilemesin. Tek başına adres veya cihaz kimliği başka bağı silemesin. Eleman başkasının cihazlarını listeleyemesin.
- [ ] **Kırmızı** · `S(PanelDevicesControllerTests,PanelDevicePrincipalMigrationTests)` çalıştır, ortak cihazda sahibin etkin kalan kaydını ve gecikmiş silmeyi yakala.
- [ ] **Uygulama** · Y02 yöntemiyle üç boş bırakılabilir alan ekle. Mevcut satırlar doğrulanana kadar pasif kalsın. Sahibe sürüm şartı koyma. Güncel Android paneli her kayıt için yeni, rastgele `BindingId` üretir. Bu alanı göndermeyen Android'de normal 204 dön, yalnız ilgili kurulumun ve aynı teslim adresinin önceki bağını pasifleştir. `RegisteredAsOwner` ve `OperatorId` boş kalsın. Böylece eski sahip uygulamasından çıkışta veya elemanın POST'u eylemden önce reddedildiğinde o adrese bildirim gitmez.
- [ ] Geçerli kayıtta kullanıcıyı yalnız Y03'ten al. Android'de aynı teslim adresinin eski bağını kapatma ve yeni bağı kurma tek işlem olsun. Reddedilen POST'a temizleme işi yükleme. DELETE yalnız kendi cihaz bağını kaldırır. Android dışındaki kayıtlarda müşteri ve kullanıcıyı da eşleştir. Android'de kurulumun önceki bağını kaldırmak için Y29'un `X-OrderDeck-Device-Id`, `X-OrderDeck-Push-Binding` ve yoldaki adresi birlikte doğrula. Hesap değiştiğinde de yalnız bu üçüyle tam eşleşen eski kaydı kaldır, okuma veya kayıt hakkı verme. Eksik veya eski bağla başka kaydı silme. İptal edilmiş elemanı sahibe dönüştürme. Bağ değerini, adresi veya kimlik bilgilerini yanıta ve günlüğe ekleme.
- [ ] **Yeşil** · Aynı sınıflar SQL Server'da geçsin. Yeniden kayıt, adres değişimi, uygulamanın önceki sürümüne dönüş ve tekrarlı çıkıştan sonra etkin yanlış bağ sayısı sıfır olsun. Yeni bağ sonrasında önceki `BindingId` ile yapılan kaldırmanın etkisiz kaldığını, sahip girişinin ve diğer cihazların değişmediğini doğrula.
- [ ] **Commit** · LiveDeck'te commit et · `feat(panel): bildirim cihazını doğrulanmış oturuma bağla`.

### Y19 · Gerçek bildirim göndericisinin alıcılarını doğrula — 3,5 saat

**Dosyalar** — `S/Services/Push/INotificationSender.cs:22–27`, `S/Services/Push/FcmNotificationSender.cs:28–126,139–206`, `S/Program.cs:557–562`, `+S/Services/Push/PanelPushAudience.cs`, `+S/Services/Push/FcmBatchTransport.cs`, `+T/Services/Push/PanelPushAudienceTests.cs`, `+T/Services/Push/FcmPanelDeliveryTests.cs`, `T/Services/Push/FcmSenderTests.cs:8–25`, `T/TestHelpers/ApiFactory.cs:47,155–157`. Ortak cihaz kaynağı `C/PanelDevicesController.cs:31–90` ve `S/Controllers/Shopper/ShopperAuthController.cs:686–695`.

**Arayüzler** — **Tüketir** `Task FcmNotificationSender.SendToCustomerAsync(Guid customerId, string title, string body, IReadOnlyDictionary<string, string>? data = null, CancellationToken ct = default)`. **Üretir** `IQueryable<PushDevice> PanelPushAudience.For(LicenseDbContext db, Guid customerId, IReadOnlyDictionary<string, string>? data, DateTimeOffset now)`, `Task<IReadOnlyList<PushSendResult>> IFcmBatchTransport.SendEachAsync(IReadOnlyList<Message> messages, CancellationToken ct)` ve `PushSendResult(bool IsSuccess, MessagingErrorCode? Code, string? Error)`.

- [ ] **Test** · **SQL** `KayitliCihaz_SonrakiGonderimdeGuncelYetki` ve `GercekGonderici_IptaldenSonraHazirlananAlicilar` yaz. Sahip, farklı seçimli iki eleman, başka müşteri, iptal edilmiş eleman ve eski bağsız cihaz hazırla. Yalnız dış FCM aktarımını kaydeden bir çift kullan. `ApiFactory` içindeki `RecordingNotificationSender` yerine gerçek `FcmNotificationSender` ile üretim seçimini çalıştır.
- [ ] Beş olayın her biri için hazırlanan `Message` hedeflerini ve sayısını birebir karşılaştır. İki gönderim arasında başka SQL bağlantısından izni kaldır. Yeniden kayıt olmadan ikinci gönderimde o cihaz bulunmasın, diğer geçerli alıcılar korunsun. Son izin de kalkınca alıcı yoksa taşıyıcı çağrılmasın. Alıcı denetimini yalnız sorgunun sonucuna bağlama.
- [ ] `OrtakAndroid_SahiptenBosSecime_IletiHazirlanmaz` yaz. Y18'in eski sahip kaydı ve normal çıkışından sonra yapay DELETE çağırma. İlk kayıt anında, başlıksız elemanın 409'undan ve güncel 0 veya 256'lı elemanın kayıt denemesinden sonra gerçek göndericiyi çalıştır. `support-request` dahil beş olayda bu adres için başlık, gövde veya veri içeren tek `Message` hazırlanmasın. Diğer geçerli sahip cihazı kendi bildirimini alsın. Güncel uygulamanın hesap değişimindeki gerçek kaldırmayı da sına. Yeni geçerli kayıttan sonra yalnız yeni kullanıcının izinli olayları ulaşsın.
- [ ] **Kırmızı** · `S(PanelPushAudienceTests,FcmPanelDeliveryTests)` çalıştır. Önce yalnız dış çağrıyı ayır, eski müşteri sorgusunun fazladan cihazı gerçek ileti listesine koyduğunu gör.
- [ ] **Uygulama** · `FcmNotificationSender.SendToCustomerAsync` içinde cihazları doğrudan `PanelPushAudience.For` ile seç. Her gönderimde güncel eleman, etkin bağ, hesap, olayın iş lisansı ve maske Y00 ile uyuşsun. `payment` ve `bank-transfer` için `payments`, `orders` ve `session-started` için `orders` iste. `support-request` yalnız sahibe gider. Bilinmeyen veya lisanssız olay operatöre gitmez. Y18'in pasif satırlarını ve Android'de `BindingId` bulunmayanları ileti oluşturmadan önce dışarıda bırak. Bu koşul sahip cihazları için de geçerli olsun.
- [ ] Her alıcının verisine Y29'un hesap değişimini tanıması için doğrulanmış cihaz bağından `recipientCustomerId` ve elemanda `recipientOperatorId` ekle. Alıcıyı olay verisinden türetme. Dış `FirebaseMessaging.SendEachAsync` çağrısını ve sıralı sonuç dönüşümünü `FcmBatchTransport` içine al. `S/Program.cs` içinde bu taşıyıcıyı kaydet. Testte yalnız taşıyıcıyı değiştirerek gerçek göndericiyi kur. Başarısız adres temizliği yeni bağı silmesin. Alışveriş uygulamasının alıcı seçimi değişmesin.
- [ ] **Yeşil** · Olay kaynaklarını `S/Controllers/Licenses/LicensesPaymentsSyncController.cs:164–171`, `S/Controllers/Licenses/LicensesSessionsSyncController.cs:339–345,894–901`, `S/Services/Bank/BankTransferNotifier.cs:78–87`, `S/Services/Push/BroadcasterPushTexts.cs:40`, `S/Controllers/Shopper/ShopperAuthController.cs:686–695` ve `S/Services/ShopperPayments/ShopperPaymentSubmissionService.cs:349–360` ile karşılaştır. `S(PanelPushAudienceTests,FcmPanelDeliveryTests,FcmSenderTests,PushNotificationHookTests)` ağa çıkmadan geçsin. Test çifti gerçek ileti listesini almış olsun. Eski müşteri sorgusuna dönüş bu testi kırsın.
- [ ] **Commit** · LiveDeck'te commit et · `fix(push): bildirim alıcılarını güncel bölüm izniyle süz`.

### Y20 · İade anahtarını kullanılabilir bölümlerden ayrı tut — 0,5 saat

**Dosyalar** — `F/PanelSection.cs` (Y01), `F/PanelAccess.cs` (Y03–05), `T/Auth/PanelEndpointInventoryTests.cs` (Y08), `+T/Auth/ReturnsAccessTests.cs`. Bu sürümde iade denetleyicisi yok.

**Arayüzler** — **Tüketir** `bool PanelAccess.HasUsableSection()`, Y04 erişimi ve Y09 `SetPermissions`. **Üretir** `Task ReturnsAccessTests.IadeAnahtari_Saklanir_BugunIslemAcmaz()`.

- [ ] **Test** · `IadeAnahtari_Saklanir_BugunIslemAcmaz` yaz. Sahip eleman için yalnız `returns` kaydetsin. Tekrar okumada maske 256, elemanın kendi erişiminde yalnız bu anahtar olsun. Ekip, stok, genel müşteri ve sipariş 403 olsun. Mevcut hiçbir iş ucuna `returns` üzerinden erişilmesin.
- [ ] **Kırmızı** · Y07'de `S(ReturnsAccessTests)` ile yalnız ret örneğini çalıştır. 256 maskesinde eski rolün genel iş erişimi verdiğini gör.
- [ ] **Uygulama** · Bu sürüm yalnız anahtarı saklar. Y05'te kullanılabilir bölümlere iade ekleme. Gerçek iade uçlarını, örnek denetleyiciyi veya altı uç bekleyen bir testi burada kurma.
- [ ] **İade planına devir** · G22, G23, G27 ve G29 yetki sonrası `master` üzerinde her eklediği eyleme doğrudan `PanelAccessAttribute(PanelSection.Returns)` ve kendi beklenen envanter satırını ekler. İade eylemi sayısı geliştirmede 1, 2, 4, 6 ilerleyebilir. `AllowStockStaff` ve eski rol menüsü kullanılmaz. G26'da yalnız `stock` + `returns` birlikteyken `StockBalanceDto.ReservedCount` ve yalnız not nedeniyle oluşan sıfır bakiyeli satır döner. Stok tek başına ikisini de alamaz.
- [ ] **Yeşil** · `S(ReturnsAccessTests,PanelEndpointInventoryTests)` geçsin, 12 maskesine `returns` eklenmesin. İade yayını için G29 sonrası altı gerçek HTTP işlemi ve Y30'daki ekran kabulü birlikte geçsin. Her uçta yalnız `returns` ve sahip başarılı, `catalog+stock` ve `returns` dışındaki sekiz izin 403 olsun. Yalnız iade stok bakiyesine erişemesin. G26 birleşik izin testini de geçir. Bu kabulden önce ara iade sürümü yayımlama.
- [ ] **Commit** · LiveDeck'te commit et · `test(returns): iade anahtarını ekran kurulana kadar sakla`.

### Y21 · Panel sürümünü gönder ve erişimi sunucudan oku — 2,5 saat

**Dosyalar** — `+P/auth/access.ts`, `+P/api/access.ts`, `+P/auth/access.test.ts`, `P/auth/store.ts:11–22,50–84,120–146,171–200,320–367`, `P/api/client.ts:6–27` ve `P/auth/store.test.ts:165,251–276`. Eşleme için `P/api/catalog.ts:158–170,402–415`, `P/api/customerBalance.ts:81–94`, `P/components/catalog/VariantSection.tsx:27`, `P/components/RefundDialog.tsx:25–26`, `P/components/CustomerBalanceCard.tsx:181`. Sürüm için `apps/panel/package.json:3`, `package-lock.json:28–30`, `apps/panel/vite.config.ts:6–15`, `P/config.ts:10–16`, `P/screens/LoginScreen.tsx:52–62`, `packages/shared-api/src/index.ts:46–79`, `P/api/refreshSession.test.ts`, `P/screens/LoginScreen.integration.test.tsx`.

**Arayüzler** — **Tüketir** Y04 `GET /api/panel/access` ve `requestSession(): PanelRequestSession` (`P/auth/store.ts:394–437`). **Üretir** `config.panelVersion: string`, `panelVersionHeaders(): Record<string, string>`, `SectionKey` (Y01'in dokuz metni), `PanelAccess` (Y04'ün camelCase karşılığı), `readAccess(signal: AbortSignal): Promise<PanelAccess>`, `can(access: PanelAccess | null, section: SectionKey): boolean` ve `usePanelAccess(): PanelAccess | null`.

- [ ] **Test** · `YetkiYoksaSahipDegil` yaz. Geçersiz anahtar, yinelenen seçim, eksik alan, başka müşteri, farklı operatör, sahiple çelişen kimlik veya okunamayan yanıt yetki vermesin. Geçerli `[]` ile henüz okunmamış durum farklı olsun.
- [ ] `PanelSurumu_GirisYenilemeVeIkiIstemcideAyni` yaz. Operatör girişinde, erişimde, `apiClient` ve `operatorBankClient` isteklerinde, `operator-refresh`, çıkış ve 401 sonrası tekrar gönderimde tek `X-OrderDeck-Panel-Version` değeri bekle. Web ve Android paketinde kaynak sürümle aynı olsun. İmzalı harici yüklemeye eklenmesin.
- [ ] `IstemciTanimi_EkranTuketimiDegildir` kontrolünde X sürümünün 108 eylemini kullan. Her tanımı fiil ve yola göre tek say. İçe aktarmadan gerçek çağrıya, gerekiyorsa ara kanca veya olay dinleyicisinden ekrana kadar izle. Test, tanım ve yalnız dışa aktarmayı tüketici sayma. Üç † satırının tüketici sayısı sıfır, toplu varyant ve bakiye iade işlemlerinin en az bir olsun.
- [ ] **Kırmızı** · `P(auth/access.test.ts,auth/store.test.ts,api/refreshSession.test.ts,screens/LoginScreen.integration.test.tsx)` çalıştır. Başlıksız istekleri ve `roleOf` varsayımının erişim vermesini yakala (`P/auth/role.ts:9–17`). Salt URL sayımının 93 etkin çağrı sanarak 90 beklentisini bozduğunu doğrula.
- [ ] **Uygulama** · İlk kutucuklu sürümde `apps/panel/package.json:3` içindeki sayısal paket sürümünü artır, kilit dosyasıyla eşleştir. `vite.config.ts` içindeki `define` üzerinden aynı değeri `P/config.ts`'ye derlemede geçir. Web ve Capacitor derlemeleri aynı kaynağı kullanır (`.github/workflows/ci.yml:38,61`, `.github/workflows/release-android.yml:48–51,71–76`). Android mağaza numarasını (`apps/panel/android/app/build.gradle:24–26`) eşik olarak kullanma.
- [ ] `P/api/client.ts` içinde iki istemciye, `P/auth/store.ts` içinde doğrudan Axios kullanan `authOptions`'a aynı `panelVersionHeaders()` sonucunu ekle. Giriş ve yeniden gönderimde de koru. İzinli panel kökenleri için başlıklar zaten açık (`S/Program.cs:928–938`). Paylaşılan API paketinin diğer uygulamalarını değiştirme. `P/api/access.ts` içinde yanıtı doğrula. `P/auth/access.ts` ve `P/auth/store.ts`'da erişimi yalnız bellekte, doğrulanmış hesap, operatör, lisans ve oturum nesliyle tut. Sahipliği sunucu yanıtından al. Yeni hesap, kapanış ve rol değişiminde temizle. Saklanmış seçimden veya eksik rolden erişim çıkarma. Oturumun saklama biçimini ve S06 yenilemesini koru.
- [ ] **Yeşil** · Aynı dört dosya yeşil olsun. Paket sürümü Y03'ün ayrıştırıcısından geçsin. Geçerli eleman ve müşteri girişi çalışsın. Kaynak incelemesinde 90 tüketilen + 3 yalnız tanımlı + 15 istemcisiz = 108 olsun. Bu sayılar eski envantere aittir.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `feat(panel): kendi bölüm izinlerini sunucudan oku`.

### Y22 · Açık paneli tazele ve sürüm reddinde durdur — 5 saat

**Dosyalar** — `+P/auth/AccessGate.tsx`, `P/App.tsx:13–32,34–64`, `P/router.tsx:42–59`, `P/auth/store.ts:11,120–146,150–191,275–310,369–437`, `P/api/client.ts:6–27`, `P/api/queryClient.ts:8–15,41–44`, `P/api/stockEntryIntent.ts:25,48–52,77–90,108–118`, `P/api/stockCountReview.ts:13–22,32–43,55`, `P/api/stock.ts:224–263,276–297`, `P/auth/session.integration.test.tsx:543–583,609–718,780–804`, `P/screens/StokUrunScreen.integration.test.tsx:229,893`. `P/screens/LoginScreen.tsx:61–63,138–143,177–188`, `P/screens/LoginScreen.integration.test.tsx`, `P/api/refreshFailure.test.ts` ve `P/lib/bankErrors.ts:16`.

**Arayüzler** — **Tüketir** `readAccess(signal: AbortSignal): Promise<PanelAccess>`, `resetQueryCacheForAccountChange(isCurrent: () => boolean): Promise<void>`. **Üretir** `isPanelUpdateRequired(error: unknown): boolean`, `AuthStatus` için `"update-required"`, `requestRefresh(token: AuthToken): Promise<AuthToken | "rejected" | "unreachable" | "update-required">`, `AccessGate({ children }: { children: React.ReactNode }): React.JSX.Element`, `refreshAccess(reason: "start" | "resume" | "poll" | "forbidden" | "renew" | "shape"): Promise<void>`, `accessRevision: number` ve `rejectUnexpectedView(revision: number): Promise<never>`.

- [ ] **Test** · `AyniRolleIptal_403VeOdak_GecYanitYok` yaz. Sahte saatte aynı rol ve oturumla eski GET'i beklet. Başka sekmede kapat, 403 ile odağı çakıştır. Tek tazeleme, kapalı ekranın kaldırılması, sıfır eski veri ve yazma tekrarı bekle. Ardından izni aç, yeniden girişsiz görünsün.
- [ ] `YanlisGorunum200_CizmedenTekYenileme` yaz. Açık ekranı koruyup erişim tazelemesini beklet. Stok kaldırılıp katalog kaldığında dizi yerine sayı nesnesi, sipariş kaldırılıp rapor kaldığında `platforms` içermeyen dolu listeyi 200 ile ver. İki örnekte de bir erişim okuması, sıfır çizim, sıfır hatalı önbellek yazımı ve eski isteği tekrar göndermeme bekle.
- [ ] `SurumReddi_PaneliGuncelleyin` yaz. Operatör girişi, soğuk yenileme, açık ekran, erişim ve banka yoklamasında Y03'ün 409'u “Paneli güncelleyin” göstersin. Korunan içerik, bağlantı uyarısı, otomatik yenileme ve yazma tekrarı olmasın. Bankanın `client-update-required`, stok ve Ekip çakışmaları kendi davranışında kalsın. Hesap değişiminden önceki geç 409 sahip ekranını kapatmasın.
- [ ] **Kırmızı** · `P(auth/session.integration.test.tsx,screens/StokUrunScreen.integration.test.tsx,screens/LoginScreen.integration.test.tsx,api/refreshFailure.test.ts)` çalıştır. Sürüm reddinin genel giriş veya ağ hatasına dönmesini ve kapalı ekranın kalmasını gör.
- [ ] **Uygulama** · `P/auth/AccessGate.tsx` içinde kimlik hazır olunca kabuğu ilk başarılı okumaya kadar beklet. Mevcut oturum ve stok entegrasyon testlerinde erişim yanıtını gerçek hesabın seçimiyle hazırla. Görünürken 30 saniyede bir, görünürlük/odak ve ağ dönüşünde, başarılı yenilemede ve iki istemcideki bölüm 403'ünde tazele. Aynı nesilde istekleri birleştir. 403 öncesi başlamış okuma yeni kararı ezemesin, gerekirse arkasından tek güncel okuma yap. Erişim ucunun kendi hatası döngü yaratmasın. 401'i S06 yönetsin. 403 yazmasını tekrar yollama.
- [ ] `P/api/client.ts`, `extractLoginError` ve `requestRefresh` içinde yalnız HTTP 409 ile `title=panel-update-required` birlikteyse sürüm reddini ayır. Giriş formunda uyarıyı göster. Mevcut oturumda aynı nesil için bekleyen işleri durdur, korunan veriyi temizle, `App` içinde “Paneli güncelleyin” ve çıkış göster. Yenileme veya 403 döngüsüne girme. Başka hesapla giriş ve sahip oturumu açık kalsın.
- [ ] Y25–26'da sorgu işlevleri ham sonucu biçim denetiminden geçirsin. Beklenmeyen 200'de `rejectUnexpectedView` yalnız güncel nesilde ekranı örtüp `refreshAccess("shape")` başlatsın. Hatalı veriyi döndürme. Otomatik tekrar ve döngü olmasın. İzin aynı kalırsa veri yerine yeniden deneme sun. Önceki neslin geç sonucu yeni görünümü etkilemesin.
- [ ] Anahtarlar aynıysa formu ve sorguları koru. Değişirse önce eski görünümü kapat, `accessRevision` artır, eski okumaları iptal et ve önbelleği temizle. İstek, mutasyon, doğrudan önbellek yazımı ve paylaşım öncesi hesap nesli ile erişim sürümünü yeniden denetle. Oturum neslini gereksiz değiştirme. Stok izni devam ediyorsa sonucu belirsiz girişin S14 kimliğini koru, kapalıyken yeniden gönderme. Çıkışta veya hesap değişiminde eski kullanıcıyı temizle.
- [ ] **Yeşil** · Aynı dörtlü ve `P(api/refreshSession.test.ts)` yeşil olsun. Geçici ilk okuma hatasında ve doğrulanamayan dönüşte veriyi ört, tekrar deneme ve çıkış sun. Geçici erişim hatası oturumu silmesin. S15, değişmiş veya doğrulanamayan ürün yapısında eski sayım adedini yeni sayım olarak kullanmasın. 16. dakikada değişmeyen izinle form, değişen izinle yeni menü, eski hesap yanıtı ve çift dinleyici için sıfır etki bekle.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `feat(panel): yetki değişince açık oturumu ve sorguları tazele`.

### Y23 · Rota, açılış ve iki menüyü tek haritadan üret — 3 saat

**Dosyalar** — `P/lib/nav.ts:13–58`, `P/router.tsx:42–136`, `P/components/BottomNav.tsx:8–33`, `P/components/SideNav.tsx:13–30`, `P/screens/DahaFazlaScreen.tsx:88–179`, `P/screens/CikisScreen.tsx:12–19`, `P/lib/nav.test.ts:4–34`, `+P/router.test.tsx`, `P/components/BottomNav.test.tsx:20`, `P/components/SideNav.test.tsx:28–36`, `P/screens/DahaFazlaScreen.test.tsx:56,109,130,153`.

**Arayüzler** — **Tüketir** `can(access: PanelAccess | null, section: SectionKey): boolean`, `usePanelAccess(): PanelAccess | null`. **Üretir** `navItemsForAccess(access: PanelAccess): NavItem[]`, `homePathForAccess(access: PanelAccess): string | null`, `canOpen(access: PanelAccess, pathname: string): boolean` ve `SectionGuard(): React.JSX.Element`.

- [ ] **Test** · `Rotalar_512Secim_MenuAcilisVeAdresAyni` yaz. Her tekli seçimde çocuk rotalarını, kapalı doğrudan adresi, tarayıcı geri dönüşünü, sahibin beş bölümünü ve en çok beş alt sekmeyi dene. Boş kümede giriş sürsün ve kullanıcı çıkışı kendisi seçsin. Yalnız `returns` seçili ve iade kurulmamışken de Ekip kapalı, istek sayısı sıfır olsun.
- [ ] **Kırmızı** · `P(lib/nav.test.ts,router.test.tsx,components/BottomNav.test.tsx,components/SideNav.test.tsx,screens/DahaFazlaScreen.test.tsx)` çalıştır, mevcut sabit menü ve yönlendirmede kırmızıyı gör.
- [ ] **Uygulama** · `P/lib/nav.ts` içinde tüm ekranları tasarıma göre sınıflandır. `P/api/paymentMutation.ts:29–38` Y24'te taşınana kadar `navItemsForRole` dışa aktarımını koru. `/ekip` salt okunur erişimi ve `/daha-fazla` için Y05 ile aynı kullanılabilir bölüm koşulunu ara. `/cikis` ortak, `/whatsapp-bagla`, `/netgsm-kurulum`, `/destek-talepleri`, `/shopper-code` yalnız sahip olsun. Her çocuk rotayı bağla. Kapalı adreste hedef bileşen kurulmadan tam ret metnini göster. İşaretsiz yeni rotayı test yakalasın.
- [ ] Sahipte `/` Ana kalsın. Elemanda ilk kullanılabilir hedefi `/dekontlar`, `/siparisler`, `/stok`, `/katalog`, `/musteriler`, `/whatsapp-sohbetler`, `/duyurular`, `/hizli-istatistik`, varsa `/iade-geldi` sırasıyla seç. Böylece eski stok ikilisi Stok'ta açılır. İlk dört açık hedef ve Daha yeterli. Taşanları ve alt ekranları Daha'ya al. Ana özetini korumak için üç kaynağı da açık elemana Daha'dan mevcut `/` yolunda `?ozet=1` ile erişim ver.
- [ ] Hedef yoksa `homePathForAccess` null dönsün. Yalnız çıkış düğmesini göster. Bu durumda `/ekip` ve `/daha-fazla` da açılmasın. `CikisScreen` açılışta oturumu kapattığından otomatik olarak `/cikis` yoluna gitme.
- [ ] **Yeşil** · Aynı beş test dosyası yeşil olsun. `/login` dönüşünde döngü, kapalı adreste veri çağrısı, boş grup ve gizli yönetim bağlantısı olmasın.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `feat(panel): menü ve rotaları açık bölümlere göre kur`.

### Y24 · Rozetlerin veri isteklerini de kapat — 2,5 saat

**Dosyalar** — `P/components/AppShell.tsx:7–18`, `P/components/BottomNav.tsx:15–20`, `P/components/SideNav.tsx:18–23`, `P/components/bank/BankStatusProvider.tsx:6–14`, `P/api/paymentMutation.ts:29–38,149–159`, `P/api/bankQueries.ts:117–126,150–196,1039–1046`, `P/api/queries.ts:36–68,167–197`, `P/api/whatsappConversations.ts:68–76`, `P/screens/AnaScreen.tsx:20–42,114–150`, `P/screens/DahaFazlaScreen.tsx:57–67,88–143`. Testler `P/test/bankSession.ts:5–21`, `P/components/bank/BankStatusProvider.test.tsx:60,96`, `P/screens/AnaScreen.test.tsx:167,325`, `P/screens/DahaFazlaScreen.test.tsx:56`.

**Arayüzler** — **Tüketir** `can(access: PanelAccess | null, section: SectionKey): boolean`. **Üretir** `usePaymentSession()` içindeki `allowed(): boolean`, `useBankCount()`, `usePayments(opts: PaymentsQueryOptions = { status: "pending" })`, `useShipments(opts: ShipmentsQueryOptions = {})` ve `useWhatsAppConversations()` için güncel izin kapıları.

- [ ] **Test** · `KapaliRozet_SifirOkumaSifirYoklama` yaz. İki menü, Ana ve Daha'da dolu önbellek ve sahte saatle kapalı ödeme, banka, kargo ve sohbet için 0 istek ve 0 rozet bekle. Ödeme açılınca ortak banka sayacı bir kez başlasın.
- [ ] **Kırmızı** · `P(components/bank/BankStatusProvider.test.tsx,screens/AnaScreen.test.tsx,screens/DahaFazlaScreen.test.tsx)` çalıştır. Menüden bağımsız sorgularda kırmızıyı gör.
- [ ] **Uygulama** · `P/api/paymentMutation.ts` içindeki `usePaymentSession` işlevinden menü ve rol çıkarımını kaldır. `P/test/bankSession.ts` ile hazırlanan oturumlara doğrulanmış seçim ekle. Yetkiyi hem sorgunun etkinliğinde hem elle yenileme ve son gönderim denetiminde kullan. Sağlayıcıyı bağlam tüketicilerinden koparma. Daha'da kargo ve sohbet rozetlerini yalnız ilgili bölümde çalıştır. Ana kısayollarını hedefe göre süz. Özet parametresi üç izin denetimini atlayamasın. Tahsis geri alma yalnız sahipte kalsın.
- [ ] **Yeşil** · Aynı üçlü ile `P(api/bankQueries.test.tsx,api/paymentMutation.test.tsx,components/BottomNav.test.tsx,components/SideNav.test.tsx,screens/HavalelerIntegration.test.tsx)` yeşil olsun. Sekme dönüşü, ağ dönüşü ve bekleyen işlem sırasında kapanan izinde arka plan çağrısı veya tekrar yazma olmasın.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `fix(panel): kapalı bölüm rozetlerini ve yoklamalarını durdur`.

### Y25 · Dar yanıtları ve bölüm dışı bağlantıları işle — 3,5 saat

**Dosyalar** — `P/api/queries.ts:218–271,277–364,693–712`, `P/screens/YayinRaporuScreen.tsx:18–43`, `P/lib/sessionExport.ts:20–36,70–89,107–112`, `P/screens/SessionDetailScreen.tsx:67–137`, `P/components/ShipmentCustomer.tsx:12–28`, `P/screens/HizliIstatistikScreen.tsx:66–95`, `P/screens/AramaScreen.tsx:18–37,64–91,134–139,185`, `P/screens/CustomerDetailScreen.tsx:59–84`, `P/screens/WhatsAppSohbetlerScreen.tsx:148–152`, `P/api/whatsappConversations.ts:12–41`, `+P/screens/SectionLinks.test.tsx` ve `+P/screens/YayinRaporuScreen.test.tsx`. `P/screens/SiparislerScreen.tsx:15,46–57`, `P/screens/AnaScreen.tsx:42`, `P/auth/session.integration.test.tsx:543–583`.

**Arayüzler** — **Tüketir** `useSessions(take = 30)`, `useSessionOrders(sessionId: string | null)` ve Y12–13, Y16 gövdeleri. **Üretir** `useReportSessions(take = 30)`, `readReportOrders(sessionId: string, signal: AbortSignal): Promise<ReportOrder[]>`, `buildOrdersCsv(orders: ReportOrder[]): string` ve `shareSessionExport(sessionTitle: string | null, sessionId: string, orders: ReportOrder[]): Promise<void>`. `useSessions` ve `useSessionOrders` sipariş türlerinde kalır. Yeni `ReportOrder` paylaşılan okuma 5'in CSV alanlarını taşır.

- [ ] **Test** · `Rapor_GecGelenSiparisDetayiniKullanmaz` yaz. Sipariş önbelleği doluyken yalnız rapora geç. Eski ayrıntı en son dönsün. CSV yalnız yeni rapor alanlarından üretilsin. Aktarım sırasında `reports` kapanırsa dosya yazımı veya paylaşım başlamasın.
- [ ] `SiparislerAcikken_Rapor200SiparisKartinaGirmez` yaz. Gerçek `SiparislerScreen` açıkken `orders` kapansın, `reports` kalsın. `view=orders` 403, `view=reports` 200 olsun. Y22'nin bozuk 200 örneğini sipariş sorgusuna da ver. `split` hatası, yetkisiz kart veya eski veri çizilmesin. Erişim bir kez yenilensin.
- [ ] `MusteriKapali_AyrintiVeCsvCalisir` yaz. Yalnız `customers` kaldırıldığında `SessionDetailScreen` bağlantısız açılsın. `YayinRaporuScreen` üzerinden önbelleksiz CSV aktarımı kendi GET'iyle tamamlanabilsin. `customerId` ve müşteri detay isteği olmasın.
- [ ] **Kırmızı** · `P(screens/YayinRaporuScreen.test.tsx,screens/SectionLinks.test.tsx,auth/session.integration.test.tsx)` çalıştır. Paylaşılan `session-orders` anahtarı ve eksik `platforms` ile çizimde kırmızıyı gör.
- [ ] **Uygulama** · Y12'nin alanlarını TypeScript'te gerçek dar türlerle karşıla. İki yayın GET'inde Ana ve siparişler `view=orders`, rapor ve CSV `view=reports` göndersin. Anahtara görünüm, oturum, erişim sürümü ve varsa yayın girsin. Sipariş kartında metin `platforms`, sipariş ayrıntısında sipariş kimliği yoksa çizmeden Y22'yi çağır. Dışa aktarmadan önce güncel erişimi doğrula. Paylaşımda Y22 kontrolünü her beklemeden sonra tekrarla. `customerId` isteğe bağlı olsun (`P/api/queries.ts:231`, `P/screens/SessionDetailScreen.tsx:92`). Ayrıntıdaki müşteri bağlantısını ve kargo etiketini izin yoksa düz metne çevir. Rapor ekranında eksik sayaç ve sipariş bağlantısını gizle.
- [ ] Aramada kapalı sonuç gruplarını ve ipuçlarını, kartta kapalı sipariş/kargoyu ve sohbette kapalı dekont önizlemesini kaldır. Boş ve erişime kapalı durumu ayır.
- [ ] **Yeşil** · Aynı üçlü ile `P(screens/KargoDosyalariScreen.test.tsx,screens/BekleyenKargolarScreen.test.tsx,screens/WhatsAppSohbetlerScreen.test.tsx)` ve Y22'deki iki 200 geçişi yeşil olsun. Yalnız müşteri, yalnız sipariş ve yalnız raporla izinli ekranlar eksik alan yüzünden düşmesin.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `fix(panel): rapor verisini ve bölümler arası bağlantıları ayır`.

### Y26 · Ürün formu ve stok kartını ayrı seçimlerle çalıştır — 3 saat

**Dosyalar** — `P/auth/role.ts:15–27`, `P/auth/useOperatorRole.ts:5–7`, `P/api/catalog.ts:27–92,187–258,341–385`, `P/screens/UrunScreen.tsx:54–72,83–121,159–168,218–224,285–291`, `P/screens/StokUrunScreen.tsx:44,61,77–78,124,168–170`, `P/screens/useStockStructure.ts:15–22,32–40,67–76`, `P/components/catalog/ProductPager.tsx:8–25`, `P/components/catalog/ProductGrid.tsx:4–19,34–54`, `P/components/stock/StockList.tsx:6–30,78–105`, `P/components/stock/BroadcastCodeSection.tsx:35–36,58–98`. `P/auth/role.test.ts:4–24`, `P/screens/UrunScreen.test.tsx:70,107,204`, `P/api/catalog.test.tsx:42,215–233`, `P/screens/StokUrunScreen.test.tsx:121,288` ve `P/screens/StokUrunScreen.structure.test.tsx`. `P/components/stock/BroadcastCodeSection.test.tsx`, `P/components/catalog/ProductGrid.test.tsx`.

**Arayüzler** — **Tüketir** `useProducts(args: ProductListArgs)`, `useProduct(productId: string | null)`, `useBroadcastCodes(productId: string | null)`, Y10–11 ve Y22. **Üretir** `canSeeCost(access: PanelAccess | null): boolean`, `ProductListArgs.view: "catalog" | "stock"`, `useBroadcastCodeCount(productId: string | null)`, `useStockProduct(productId: string | null)` ve dar `StockProduct`. `toBody(): ProductUpsert` korunur.

- [ ] **Test** · `KatalogRaporYok_MaliyetGorunmezGonderilmez` yaz. Rolsüz eski eleman ve `staff` için `reports` kapalıyken alan ve gönderilen JSON anahtarı yok. `stock` rolünde `catalog+reports` ile alan düzenlenebilsin. İzin açık formda kapanınca önceki değer ne bellekteki forma ne isteğe geri gelsin.
- [ ] `Maliyet_FormDegismedikceGonderilmez` yaz. Maliyet kapalıyken açılan üründe yalnız adı değiştirmek, `reports` sonradan açılsa da `cost` göndermesin. Görünür dolu değeri bilinçli silmek `cost:null` göndersin.
- [ ] `KodDuzenleyiciAcikken_Katalog200DiziyeDonusmez` yaz. Gerçek `BroadcastCodeSection` açıkken `stock` kapansın, `catalog` kalsın. `view=stock` 403, `view=catalog` 200 olsun. Y22'deki yanlış 200 nesnesini stok sorgusuna da ver. Dizi üzerinde dönme hatası, hatalı çizim veya yazma olmasın. Tek erişim okuması başlasın.
- [ ] `KatalogKapali_StokListesiVeAyrintiCalisir` yaz. Yalnız `catalog` kaldırılınca `StockList` ve `StokUrunScreen` güncel stok görünümünden açılsın. Katalog çağrısı, barkod, fiyat veya maliyet olmasın.
- [ ] **Kırmızı** · `P(auth/role.test.ts,screens/UrunScreen.test.tsx,api/catalog.test.tsx,screens/StokUrunScreen.test.tsx,components/stock/BroadcastCodeSection.test.tsx)` çalıştır. Sabit rol, belirsiz null ve nesneyi dizi sayan okumada kırmızıyı gör.
- [ ] **Uygulama** · `UrunScreen` görünürlük, ilk değer ve gönderim için aynı güncel denetimi kullansın. `toBody()` yalnız yetkili kullanıcının değiştirdiği maliyeti göndersin. Dolu alan bilerek boşaltıldıysa null gönder. İzin veya ürün değişince formu güncel veriden kur.
- [ ] `PagedProducts` listeye ekranın görünümünü aktarsın. Katalog liste, ürün ve kod sayısında `view=catalog`, stok eşdeğerlerinde `view=stock` kullan. Katalogdaki arşiv uyarısı sayı, stok düzenleyicisi dizi beklesin. Beklenmeyen gövdeyi sorgu sonucuna yazmadan Y22'yi çağır. Önbellek ve geçici sayfa verisini görünümler arası paylaşma. `useStockProduct` ve `useStockStructure` içindeki `currentRead` aynı güncel stok ürün anahtarını kullansın (`P/screens/useStockStructure.ts:34,71`). Stok bağlantısını izne bağla. S16–S18 sayfalama, arşiv ve fiyat denetimini koru. Eski rol yardımcılarını yetki kararından çıkar.
- [ ] **Yeşil** · Aynı beşli, Y22'nin iki 200 geçişi ve `P(components/catalog/ProductGrid.test.tsx,components/stock/StockList.test.tsx,screens/StokUrunScreen.integration.test.tsx,screens/StokUrunScreen.structure.test.tsx)` yeşil olsun. Sırf stokla listeden tam sayıma kadar kategori, maliyet veya fotoğraf galerisi isteği çıkmasın.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `feat(panel): katalog ve stok alanlarını seçimlere bağla`.

### Y27 · Ekip isteklerini yeni sözleşmeye geçir — 1,5 saat

**Dosyalar** — `P/api/queries.ts:366–420`, `+P/api/operators.test.tsx` ve `P/screens/EkipScreen.tsx:17–21,78–95,138–147`.

**Arayüzler** — **Tüketir** Y06 `OperatorDto` ve `TeamMemberDto`, Y07 daveti, Y09 PUT'u. **Üretir** `useOperators()`, `useInviteOperator()`, `useSetOperatorPermissions()` ve `setOperatorPermissions(id: string, permissions: SectionKey[], expectedPermissions: SectionKey[]): Promise<Operator>`. `useDeleteOperator()` korunur.

- [ ] **Test** · `EkipSozlesmesi_BosDiziVeEskiSecim` yaz. Davet tüm anahtarları açıkça taşısın, boş dizi kaybolmasın. PUT yalnız satır kimliği, yeni dizi ve açılışta okunan diziyle gitsin. Salt okunur yanıt maskesiz işlenebilsin.
- [ ] **Kırmızı** · `P(api/operators.test.tsx)` çalıştır, zorunlu eski rol ve eksik PUT ile kırmızıyı gör.
- [ ] **Uygulama** · `P/api/queries.ts` içinde salt okunur satırı tam `Operator` türünden ayır. Düzenleme için sahip yanıtında geçerli seçim dizisi ara. Eksik diziyi boş seçim olarak kaydetme. Davetin seçim dizisini zorunlu yap. `InviteDialog` başlangıçta boş dizi kullansın. Başarıda aynı hesap ve sürümün ekip listesini tazele. Yalnız seçim çakışması 409'unda son satırı yeniden oku, otomatik üzerine yazma.
- [ ] **Yeşil** · `P(api/operators.test.tsx,auth/session.integration.test.tsx)` yeşil olsun. Bozuk sahip yanıtı, geç gelen eski hesap başarısı ve iki ayrı satırda yanlış önbellek yazımı 0 olsun.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `feat(panel): ekip seçimlerini API ile kaydet`.

### Y28 · Ekip satırına ve davete dokuz kutucuk koy — 2,5 saat

**Dosyalar** — `P/screens/EkipScreen.tsx:17–76,78–129,131–161,185–199,212–226`, `+P/components/SectionCheckboxes.tsx`, `P/api/queries.ts:388–409`, `+P/screens/EkipScreen.test.tsx`.

**Arayüzler** — **Tüketir** `useOperators()`, `useInviteOperator()`, `useSetOperatorPermissions()`, `useDeleteOperator()` ve `usePanelAccess(): PanelAccess | null`. **Üretir** `SectionCheckboxes({ value, onChange, disabled }: { value: SectionKey[], onChange: (next: SectionKey[]) => void, disabled: boolean }): React.JSX.Element`, `EkipScreen(): React.JSX.Element`, `InviteDialog({ onClose }: { onClose: () => void }): React.JSX.Element`.

- [ ] **Test** · `Sahip_DokuzKutucuk_ElemanSaltOkur` yaz. Sahip iki elemanda farklı seçimleri görsün. Bir satırdaki değişiklik diğerine taşınmasın. Güncel panel gereksinimi kaydetmeden önce görünsün. Yeni davette dokuzu boş, kayıtta seçilen iki anahtar, son kutuyu kaldırınca `[]` bekle. Operatörde rol, kutucuk, ekle, sil veya kaydet görünmesin.
- [ ] **Kırmızı** · `P(screens/EkipScreen.test.tsx)` çalıştır, rol seçicisinde kırmızıyı gör.
- [ ] **Uygulama** · Rol seçicisini kaldır. Sahiplik için doğrulanmış `isOwner` kullan. Dokuz tasarım etiketini aynı sırada, satıra özel başlık ve erişilebilir etiketlerle göster. İade seçimini koru, ekranın sonra açılacağını belirt. Satır bazında Kaydet, vazgeçme, beklerken kilit ve hata sun. Seçim çakışmasında güncel seçimi gösterip yeniden seçim iste. Boş seçimde yalnız çıkış kalacağını ve ilk kaydın o lisansın tüm elemanları için güncel panel gerektireceğini açıkla.
- [ ] **Yeşil** · `P(screens/EkipScreen.test.tsx,api/operators.test.tsx)` yeşil olsun. Sahip kendisini düzenleyemesin. Çift dokunuş tek kayıt, 400 taslağı koruma, 403 yenileme, silinen satırda 404, dar ekranda ve klavyeyle dokuz seçime erişim sınansın.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `feat(ekip): bölüm kutucuklarını davete ve eleman satırına ekle`.

### Y29 · Hesap değişiminde cihaz bağını ve bildirim hedefini doğrula — 3 saat

**Dosyalar** — `P/App.tsx:25–32`, `P/router.tsx:46–58`, `P/lib/push.ts:26–28,74–84,93–115,119–128,144–169,195–234`, `P/auth/store.ts:78–84,342–367`, `P/lib/deepLink.ts:8–17,25–37`, `P/lib/deepLink.test.ts:9–28,51–62`, `P/screens/DekontlarScreen.tsx:59–78`, `P/screens/DahaFazlaScreen.tsx:97–102,176,283–309`, `+P/lib/pushAccess.test.ts`. Kaynaklar Y19 ve `S/Services/Bank/BankTransferNotifier.cs:78–87`.

**Arayüzler** — **Tüketir** Y18 `RegisterDeviceRequest`, Y19 alıcı bağı, `canOpen(access: PanelAccess, pathname: string): boolean` ve `usePanelAccess(): PanelAccess | null`. **Üretir** `PushTarget = { path: string, required: "payments" | "orders" | "owner" }`, `resolveDeepLink(data: DeepLinkData | null | undefined): PushTarget | null`, `initPush(): Promise<void>`, `flushPendingDeepLink(): void` `disablePush(): Promise<void>`, `detachPushBinding(): Promise<void>` ve `logout(): Promise<void>`.

- [ ] **Test** · `SogukBildirim_HesapVeSecimHazirOlmadanAcmaz` yaz. Beş türün her birini izinli, izin sonradan kapalı ve beklerken hesap veya operatör değişmiş soğuk açılışta sına. Kimliği ve güncel erişimi ayrı geciktir. Doğru tam hedef bir kez açılsın. Kapanan bölümde “Bu bölüme erişim yetkin yok” ve sıfır hedef isteği bekle. Destekte sahip ve dokuz seçimli elemanı karşılaştır. Hesap değişmişse bekleyen hedefi at.
- [ ] `BesBildirim_HedefVeKuralAyni` yaz. `payment` → `payments` ve `/dekontlar`, `bank-transfer` → `payments` ve `/dekontlar?tab=havale`, `orders` ve `session-started` → `orders` ve `/siparisler`, `support-request` → yalnız sahip ve `/destek-talepleri`. Sipariş kapalı, ödeme açıkken eski yayın bildirimi köke veya Dekontlar'a gitmesin. Tanımsız tür hedef üretmesin.
- [ ] `OrtakAndroid_CikisTercihiKorur_BosSecimBaglanmaz` yaz. Bildirim açıkken gerçek `logout()` ve çıkışsız hesap değişimini ayrı çalıştır. Sahipten 0'a, yalnız 256'ya ve ardından izinli elemana geç. İlk bağ için DELETE, boş seçimlerde sıfır POST ve yeni hesap için tek yeni bağ bekle. Geciken kayıt olayı ve başarısız kaldırmanın tekrarını da sına.
- [ ] **Kırmızı** · `P(lib/pushAccess.test.ts,lib/deepLink.test.ts)` çalıştır. Eski dört tür listesini, `session-started` için kök yolunu, banka hedefinin boşluğunu ve çıkışta kaldırılmayan kaydı yakala.
- [ ] **Uygulama** · `P/lib/deepLink.ts` ve mevcut test beklentilerini beş eşleşmeye geçir. `P/lib/push.ts` bekleyen hedefle beraber alıcı bağını ve oturum neslini tutsun. Gövdeyle yetki verme. Erişimi tazele, güncel müşteri ve elemanla eşleştir, gerekli bölümü ve Y23'te yolun sorgusuz kısmını denetle, geçerse sorgu dahil aç. Türü bilinen eski bildirimin bağı yoksa kapalı bölümde ret göster, hesabı doğrulanamayan hedefi açma. Çıkış ve hesap değişiminde bekleyeni sil.
- [ ] `P/lib/push.ts` içinde her Android kaydına rastgele `BindingId` üret. Cihaz kimliği ve son adresle sakla. Çıkışta, hesap değişiminde ve son kullanılabilir izin kalkınca `detachPushBinding()` çağır. `disablePush()` içindeki tercih değişikliğini uygulama. Önceki kayıtla gönderilen DELETE'e Y18'in iki başlığını ekle. Ağ yoksa yerel çıkışı bekletme. Bekleyen kaldırmayı başarıya kadar koru ve bağlantı gelince yeni kayıttan önce tekrarla. Çevrimdışıyken sunucuya ulaşmamış bir çıkışın teslimi durdurduğunu varsayma.
- [ ] Dinleyicide oturum değiştiyse geç gelen kayıt sonucunu kullanma. Eski kaydın tamamlanmasını ve kaldırılmasını yeni kayıttan ayır. Yeniden kayıt için tercih, doğrulanmış güncel kullanıcı ve sahiplik veya kullanılabilir bölüm iste. 0 ve bu sürümde yalnız 256 için ayar açma, kayıt gönderme. Temizlemeyi POST'a bağlama.
- [ ] **Yeşil** · Aynı ikili ve `P(auth/session.integration.test.tsx,screens/DahaFazlaScreen.test.tsx)` yeşil olsun. Web'de cihaz kaydı yok, Android'de önceden izin verilmiş kayıtta yeni izin istemi yok. Beş türün üçer soğuk açılışını ve beklerken aynı müşteri içinde eleman değişimini doğrula.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `fix(panel): bildirim hedefini güncel oturumla doğrula`.

### Y30 · İade ekranı kurulana kadar yalnız seçimi sakla — 0,5 saat

**Dosyalar** — `P/lib/nav.ts:21–58`, `P/router.tsx:42–136`, `P/router.test.tsx` (Y23), `P/lib/nav.test.ts:4–34`, `P/screens/DahaFazlaScreen.tsx:104–110`. İade planı G31–G36 için dayanak `P/api/stock.ts:15–19,98–126`.

**Arayüzler** — **Tüketir** `homePathForAccess(access: PanelAccess): string | null`, `can(access: PanelAccess | null, section: SectionKey): boolean`. **Üretir** `firstOpenPath(access: PanelAccess, available: readonly SectionKey[]): string | null` ve `Iade_TekSecim_EkranKurulanaKadarCikis` testi.

- [ ] **Test** · `Iade_TekSecim_EkranKurulanaKadarCikis` yaz. Yalnız `returns` kaydı korunsun, menüde İade, Ekip ve Daha görünmesin. Yalnız çıkış olsun. Üretimde iade rotası ve isteği bulunmasın. `catalog+stock` stokta açılsın. Aynı seçimi testte kullanılabilir ekran listesine iade eklendiğinde de karşılaştır.
- [ ] **Kırmızı** · `P(router.test.tsx,lib/nav.test.ts)` çalıştır. Kullanılabilir hedef listesi değişirken ilk yolu yeniden hesaplamayan örnekte kırmızıyı gör.
- [ ] **Uygulama** · İlk yolu ve ortak ekran erişimini kurulu rotalarla etkin seçimlerin kesişiminden üret. Y28'in dokuzuncu kutusunu koru. Bu sürüme iade ekranı, menü öğesi veya API isteği ekleme.
- [ ] **İade planına devir** · Yetki sonrası `master` üzerinde G31–G36, `/iade-geldi` yolunu, menüyü, aramayı ve istekleri Y21–23 erişim sözleşmesine ve `returns` seçimine bağlar. `navItemsForRole` kullanma. G36, G26'nın `ReservedCount` değerini ve yalnız nottan gelen sıfır bakiyeli satırı ancak `stock` + `returns` birlikte açıksa gösterir. Altı eylem ve ekran kabulü tamamlanınca Y20'nin kullanılabilir bölüm listesine `returns` eklenir. Bu geçişte 12 maskesi değişmez.
- [ ] **Yeşil** · Aynı ikili ve `P(screens/DahaFazlaScreen.test.tsx,api/stock.test.tsx)` geçsin. İade planı yayından önce gerçek ekranla yalnız iade seçiliyken ilk ekranı, `catalog+stock` ile doğrudan adreste reddi, birleşik seçimin not sayısını ve izin çekilince sayının ve ek satırın kaybolduğunu Y20'deki altı HTTP işlemiyle birlikte doğrular.
- [ ] **Commit** · OrderDeck-Mobile'da commit et · `test(panel): iade seçimini kurulu ekranlardan ayır`.

### Y31 · Lisans açılışını ve güncel panelde iş kapsamını prova et — 2 saat

**Dosyalar** — `+TC/PanelVersionCutoverTests.cs`, `T/Data/OperatorScopeParityTests.cs` (Y00), `T/Services/Push/FcmPanelDeliveryTests.cs` (Y19). Giriş ve yenileme için `S/Controllers/Auth/AuthController.cs:150–171,186–196`, `P/screens/LoginScreen.tsx:52–62,177–188`, `P/auth/store.ts:120–146`, `P/lib/push.ts:93–115,156–169`. Y21–22, Y25–26 ve Y29 testleri kendi panel commit'lerinde kalır.

**Arayüzler** — **Tüketir** `Task<IActionResult> AuthController.OperatorLogin(LoginRequest req, CancellationToken ct)`, `Task<IActionResult> AuthController.OperatorRefresh(RefreshRequest req, CancellationToken ct)`, `bool OperatorPanelVersion.IsCurrent(string? version)` ve Y00, Y04, Y07, Y09, Y18–19. **Üretir** `Task PanelVersionCutoverTests.LisansAcilinca_EskiOturumDevamEtmez()` ve `Task PanelVersionCutoverTests.GocOncesiVeSonrasi_AyniLisansIsleri()`.

- [ ] **Test** · **SQL** `GocOncesiVeSonrasi_AyniLisansIsleri` yaz. Aynı başlangıç verisinin iki kopyasında X ve göç uygulanmış A'yı güncel panelle çalıştır. Y00'daki her eski eleman için X'te kullanılan panel işlerinin kayıtlarını ve işlem yapılabilen lisanslarını karşılaştır. L1'e bağlı personelin L2 siparişi, L2 dekont kararı ve L3 dekontunun kendi lisansındaki banka eşleştirmesi, ilk banka lisansı, WhatsApp, duyuru, müşteri ve ayrı lisansa bağlı stok elemanı dahil olsun. Her iki yöndeki fark ve yabancı hesap başarısı sıfır olsun. Yan etkili yolları bağımsız kopyalarda çalıştır.
- [ ] `LisansAcilinca_EskiOturumDevamEtmez` yaz. L1 ve L2'de açılış öncesi oturum kur. Y07 ve Y09 ile ayrı koşumlarda yalnız L1'i aç. Başlıksız, bozuk başlıklı ve eşik altı sürümde L1 için giriş, yenileme, aynı erişimle `/api/panel/access`, okuma, yazma ve cihaz kaydı 409 `panel-update-required` ile “Paneli güncelleyin” dönsün. Yenileme tüketimi ve iş yan etkisi olmasın. Çıkış, başlıksız sahip, açılmamış L2 ve eşik veya üstündeki sürümlerde olağan kurallar geçsin.
- [ ] **Kırmızı** · `S(PanelVersionCutoverTests)` çalıştır. Yalıtılmış provada sürüm kontrolünü uygulamayan örnekte başlıksız isteğin geçmesini, L1'e daraltılmış karşı örnekte Y00 iş kaybını göster.
- [ ] **Uygulama** · Y03 ve Y05'i gerçek HTTP ile sına. Web önbelleğindeki ve güncellenmemiş Android'deki operatörle 409'u doğrula. Y22'yi içeren iki derleme kullanıp deneme eşiğini yükselt. Alttaki derlemede giriş, açık ekran ve yenilemede “Paneli güncelleyin” görünsün. Güncelinde yalnız `customers` kaldırıldığında sipariş ayrıntısı ve önbelleksiz CSV, yalnız `catalog` kaldırıldığında stok listesi ve ürün ayrıntısı çalışsın. Kapalı bölümün özel alanları dönmesin.
- [ ] **Görüntüleme sınırı** · Dağıtılmış ilk Android paketi ve önbellekteki ilk web kodu 409 metnini göstermiyor. `extractLoginError` genel hata, `requestRefresh` bağlantı hatası döndürüyor. Sunucu bu kopyalarda erişimi durdurur ve doğru mesajı gönderir. Ekrandaki ifadeyi yalnız Y22'yi içeren paketlerde doğrulayabilirsin. Bu yüzden önce uyarıyı içeren web ve Android sürümlerini yayımla.
- [ ] Eski Android'de bildirim açık sahipten normal çıkış yap. Yapay DELETE çağırmadan başlıksız eleman reddini, sonra güncel sürümde 0 ve yalnız 256 ile kayıt açılmadığını doğrula. Y19'un gerçek göndericisinde bu cihaza hazırlanmış ileti olmasın. Güncel sahipten aynı geçişte Y29'un kaldırması çalışsın. Sonraki izinli kayıtta yalnız yeni kullanıcıya teslim hazırla.
- [ ] **Yeşil** · `S(PanelVersionCutoverTests,FcmPanelDeliveryTests,OperatorScopeParityTests,OperatorSectionsMigrationTests,OperatorPermissionsRelationalTests,PanelPaymentScopeRelationalTests,PanelBankScopeRelationalTests)` ve web ile Android'de yukarıdaki geçişler geçsin. Sürüm, HTTP durumları ve fark adetlerini kaydet. Kimlik, istek gövdesi veya belirteç kaydetme.
- [ ] **Commit** · LiveDeck'te commit et · `test(auth): lisans açılışında sürüm reddini ve iş kapsamını doğrula`.

### Y32 · İlk kesimde yazmayı engelle ve iki geri dönüşü prova et — 4 saat

**Dosyalar** — `deploy/Caddyfile:63,152–161`, `+T/Data/OperatorAccessRollbackTests.cs`. Dayanak `deploy/docker-compose.yml:48,317–338`, `S/Program.cs:1040`, `F/StockStaffScopeFilter.cs:30–32` (X), `.github/workflows/license-server-deploy.yml:445–503,556–565,588–609,615–666`, `deploy/scripts/rollback-license-server.sh:97–114` ve stok S24. İş akışını değiştirme.

**Arayüzler** — **Tüketir** Y00, Y02–03, Y07, Y09 ve Y18, `GET /ready`, mevcut geri alma betiğinin `--capture` ve `--apply` işlemleri. **Üretir** `Task OperatorAccessRollbackTests.X_A_HazirlikHatasi_X()`, `Task OperatorAccessRollbackTests.AyniSema_B_A_B()` ve kabul edilene kadar her iki sunucuda da aynı 503 sonucu.

- [ ] **Test** · **SQL** `X_A_HazirlikHatasi_X` yaz. Yalıtılmış Caddy ve aynı Testcontainers SQL Server önünde önce X'i, sonra gerçek genişletmeyi yapan A'yı çalıştır. A istek kabul edebiliyorken sağlık kontrolünü kontrollü biçimde başarısız kıl. Önceki imajı geri getiren yolu çalıştır. X → A → başarısız sağlık kontrolü → X boyunca her durakta daveti, yetki PUT'unu, eleman silmeyi, cihaz bağlamayı, yeniden bağlamayı ve kaydı kaldırmayı geçerli sahip veya kullanıcıyla dene. Hepsi uygulamaya ulaşmadan 503 alsın. Karma harf ve son eğik çizgiyle de aynı sonucu bekle. Sağlıklı aşamalarda giriş, izinli okuma ve yenileme engellenmesin.
- [ ] Bağımsız SQL bağlantısıyla operatör ve cihaz satırlarını, lisans açılış zamanlarını, bağları ve maskeleri karşılaştır. Yalnız Y02 ve Y18'in şema ve ilk doldurma farkları olabilir. Yeni sıfır maskeli `staff` satırı, değişmiş izin, açılmış lisans, yeni cihaz bağı ve davet kaydı sıfır olsun. X geri geldiğinde göçler yerinde kalsın. `AyniSema_B_A_B` için B'de kapatılmış ödeme ile farklı 511, 12, 0 ve özel maskeli satırlar hazırla.
- [ ] **Kırmızı** · `S(OperatorAccessRollbackTests)` ve yalıtılmış sürüm provasını önce engel olmadan çalıştır. A'da boş seçimli davet 201, X'e dönünce aynı yeni kullanıcının rolüyle geniş erişim aldığını gör. Ayrı kopyada B → X kapatılmış ödemeyi yeniden açsın. Bu iki kopyayı yeşil provada kullanma.
- [ ] **Uygulama** · İmajdan bağımsız, geçici bakım kuralını izlenen `deploy/Caddyfile` içinde lisans sunucusunun ters vekilinden önce tanımla. Kalıcı `caddy_data` biriminde bu geçişe özel kabul işareti yokken `/api/panel/operators` ve `/api/panel/devices` ile alt yollarındaki tüm yazmaları 503 ile durdur. Yol eşleşmesi uygulamanın kabul ettiği harf ve eğik çizgi biçimlerini kapsasın. `/ready` ve dağıtımın diğer sağlık yoklamaları açık kalsın. Elle değiştirilmiş sunucu dosyasına güvenme. Bu geçici kural istemci sürümünden ve oturum türünden bağımsızdır. Kuralı X üzerinde etkinleştir, bekleyen yazımların bitmesini bekle. Caddy yeniden yüklenince, imaj değişince ve geri dönüşte engel sürsün. İşaret yalnız yayın işlemini yürüten taraftan değiştirilebilsin. Doğrudan sunucuya açık ikinci giriş veya engeli aşan başka yazıcı varsa kesime geçme.
- [ ] A'yı aynı kuralla dağıt. Başarısız ilk denemede X'e otomatik dön, engeli koru. Başarılı denemede A'nın sağlık kontrolü ve X'e otomatik dönüş penceresi bitsin. SQL göçleri, Y00 farkları, Y31'in yalıtılmış kabulü, iki panel paketinin dağıtımı ve Y03 eşiği doğrulansın. A'yı uyumlu dönüş hedefi yap. X'i dönüş listesinden çıkar. Ardından bakım işaretini oluştur. Bu işaret lisans açmaz. Yalıtılmış provada seçimli davet 201, PUT 200, geçerli cihaz kaydı 204 dönsün. İlk seçimden sonra eski sürümlü eleman 409 alsın.
- [ ] **Yeşil** · `S(OperatorAccessRollbackTests,PanelVersionCutoverTests,StockFixFlowTests)`, `S(tümü)` ve `P(tümü)` geçsin. Ayrı süreçlerle ilk başarısız X → A → X, başarılı X → A ve A yeniden başlatma provasını tamamla. Sonraki B dağıtımında sağlık hatasıyla B → A → B'yi aynı şemada çalıştır. Her durakta çalışan imajı, göçleri, yenilemeyi ve SQL durumunu karşılaştır. İlk açılıştan sonraki B → A → B boyunca değişmeyen lisans zamanını, sürüm reddini ve güncel panelin kapalı işlemde 403 aldığını doğrula. Tek başına `/ready` yeterli değildir.
- [ ] **Commit** · LiveDeck'te commit et · `test(deploy): ilk yetki geçişinde yazımları ve geri dönüşü doğrula`.

### Y33 · Bölüm maskesini zorunlu yap ve geçici bakım kuralını kaldır — 1,5 saat

**Dosyalar** — `S/Domain/OperatorUser.cs:27–34`, `S/Data/LicenseDbContext.cs:622–633`, `S/Data/Migrations/LicenseDbContextModelSnapshot.cs:2110–2153`, `+S/Data/Migrations/*_RequireOperatorSections.cs` ve `.Designer.cs`, `F/PanelAccess.cs` (Y03), `T/Data/OperatorSectionsMigrationTests.cs` (Y02), `T/Data/OperatorAccessRollbackTests.cs` (Y32), `deploy/Caddyfile:152–161`. İlk yayına dahil etme.

**Arayüzler** — **Tüketir** `int? OperatorUser.SectionMask`, `PanelAccess? PanelAccess.Current(HttpContext context)` ve `Task OperatorAccessRollbackTests.AyniSema_B_A_B()`. **Üretir** `int OperatorUser.SectionMask`, `void RequireOperatorSections.Up(MigrationBuilder migrationBuilder)` ve `Task OperatorSectionsMigrationTests.Daraltma_RoldenIzinUretmez()`.

- [ ] **Test** · **SQL** `Daraltma_RoldenIzinUretmez` yaz. Null kalan eski satır varsa daraltma durmalı. Tamamlanmış tabloda null yazılamasın. Sıfır, özel seçim ve lisans açılış zamanı ve bütün eski rol değerleri korunsun.
- [ ] **Kırmızı** · `S(OperatorSectionsMigrationTests)` çalıştır, null kabul eden şemada kırmızıyı gör.
- [ ] **Uygulama** · Eski yazıcı ve uyumsuz geri dönüş hedefleri kalkınca null sayısını doğrula. Beklenmeyen satırı otomatik tam yetkili yapma. Null kalmadığında Y02 yöntemiyle sütunu zorunlu yap. Geçiş döneminin boş maske denetimini kaldır. Y03 sürüm şartı kalsın. `Role` sütununu, atanabilir rol doğrulamasını ve halen desteklenen oturum sözleşmesini koru. Rolün değişmesi tek başına bölüm kazandırmasın. Y32 bakım kuralını yalnız X dönüş listesinden kalktıktan sonra kaldır.
- [ ] **Yeşil** · `S(OperatorSectionsMigrationTests,OperatorAccessRollbackTests,StockStaffScopeTests,PanelEndpointInventoryTests)` ve `S(tümü)` yeşil olsun. Kutucukları açılmış lisansın başlıksız elemanı 409 almaya devam etsin. Son uyumlu imajda davet, kaydetme ve yenileme tekrar geçsin.
- [ ] **Commit** · LiveDeck'te ayrı sürüm için commit et · `refactor(auth): geçiş sonrası bölüm maskesini zorunlu tut`.

## Yayın ve geri dönüş sırası

**Toplam 34 görev, 88 kişi-saat.** LiveDeck Y00–Y20 için 53,5, OrderDeck-Mobile Y21–Y30 için 27, kabul ve geri dönüş provaları Y31–Y32 için 6 saat. İlk yayın 86,5 saat, sonraki Y33 daraltması 1,5 saat. İade planının uygulama süresi ve yayın penceresi bekleyişi hariçtir.

Önceki tahmin 89 saatti. Y10–12, Y26, Y31 ve Y33'ten eski panelin yanıt, yazma ve geçiş adımları çıkınca 4 saat azaldı. Y03, Y18, Y21–22 ve Y29'daki sürüm ve cihaz kontrolleri 3 saat ekledi. Y31 artık lisans açılışını sınadığı için görev sayısı aynı kaldı.

1. **Birleşim ve ön kontrol** — Stok S05, S16–S18, S21 ve S24'ü birleşmiş `master` üzerinde doğrula. EF göç sırasını ve model görüntüsünü buradan üret. Filtresiz SQL dahil sunucu testleri, panel testleri ve tip denetimi, Y20, Y30–32 geçsin. X üzerinde Y00 ile çok lisanslı hesapları ve operatör bağlarını ölç. Rol dağılımı, eksik veya belirsiz bağ, beklenmeyen rol ve lisans farkı adetlerini incele. Açıklanmayan farkta yazımları açma. `OperatorPanel__MinClientVersion` değerinin ilk kutucuklu paket sürümüyle aynı olduğunu ve `ClientVersion.Parse` ile okunduğunu doğrula.
2. **İlk kesim** — Onaylı yayın penceresinde Y32'nin geçici Caddy kuralını önce X üzerinde doğrula. Kabul işareti yokken davet, yetki PUT'u, eleman silme ve cihaz yazımları hem X hem A'da 503 almalı. Devam eden yazımlar bittikten sonra Y00 ölçümünü sabitle. X ve A aynı anda panel isteği işlemesin. A'nın genişletmesi ve ilk doldurması tamamlanınca etkin satırlarda null sayısı, 511/12 eşleme hatası ve Y00'daki lisans kapsamı farkları sıfır olsun. Y08 envanteri, `/ready`, çalışan sürüm ve lisans açılış zamanlarının boş kaldığını doğrula.
3. **Başarısız ilk kesim** — A kabul edilmeden sağlık kontrolü başarısızsa X'e dön. 503 engeli sürsün. Y32'nin SQL karşılaştırması yeni davet, yetki ve cihaz yazılmadığını göstersin. Göçleri yerinde bırak. Tekrarda EF'nin eski göçü yeniden çalıştıracağını varsayma. Yalnız eski yazıcıdan kalmış null satırlar için Y02 doldurmasını yinele, sıfır veya seçilmiş maskeyi değiştirme.
4. **A kabulü ve lisans açılışı** — X'e otomatik dönüş penceresi kapandıktan sonra uyumlu A'yı geri dönüşe hazır tut. Y21–22'li web ve Capacitor Android paketlerini dağıt. İki derlemenin başlığını, Y31'in uyarı ve cihaz sonuçlarını doğrula. Y32'nin geçici yazma engelini kaldır. Her lisansta ilk başarılı seçim kaydı sürüm denetimini o lisansın bütün elemanları için açar. Uygun sürümde aynı oturumla kapalı görünüm 403, kalan izinli görünüm 200 alsın. Eşik altındaki eleman 409 alsın. Sahip erişimi sürsün. Y17 adres sürelerini ve Y19 teslim listesini yeniden denetle.
5. **Sonraki geri dönüş** — Panel yalnız eşiği karşılayan ve yeni sözleşmeleri uygulayan pakete dönebilir. Eşiği düşürme veya lisans açılış zamanını silme. Yazma engeli kalktıktan sonra sunucu yalnız Y32'yi geçen A veya eşdeğerine dönebilir. Her yeni dağıtımın önceki imajının uyumlu olduğunu doğrula. Otomatik geri dönüş imajı geri getirir, göçü geri almaz. Uyumlu hedef yoksa yazımları yeniden durdur ve uyumlu sürüme ilerle. `Down` çalıştırma, role göre yeniden doldurma yapma. Maskeleri, maliyeti, Y00 lisans farkını, bildirim alıcılarını ve S21'i tekrar ölç.
6. **İade ve daraltma** — İade, yetki birleşmiş `master` üzerinden Y20 ve Y30'daki koşullarla uygulanır. Altı işlem ve gerçek ekran kabulü birlikte geçmeden iade erişimini yayımlama. Y33 ilk yayının dışında kalır. Eski yazıcılar ve uyumsuz geri dönüş hedefleri kalkınca ayrı bir sürümde uygula.
