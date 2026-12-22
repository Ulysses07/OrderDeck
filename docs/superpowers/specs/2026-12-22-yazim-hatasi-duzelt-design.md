# Yanlış yazılmış adı düzelt (gerçek birleştirme) — tasarım

Tarih: 2026-12-22 · Durum: sahip kararları S1–S4 bağlayıcı (22.12); kurucu kararları "(karar: Claude)" diye işaretli. Dallar: sunucu `fix/yazim-hatasi-duzelt` (bu ağaç), tabanı `fix/birlesik-musteri-grup` @ `0ad161dc` (PR #603, GroupId kişi kapsamı); panel `OrderDeck-Mobile`, yeni dal (okuma `grup-okuma` ağacından yapıldı). Karar notu: `codex-pm/birlesen-musteri/yazim-hatasi-duzelt.md`; bu belge onu bu dalın koduna göre yeniden doğrular ve farklı olduğu yerde onun yerine geçer. Satır numaraları `0ad161dc`'ye göredir. Sunucu yolları `OrderDeck.LicenseServer/` altındadır, panel yolları `apps/panel/src/` altındadır.

Kısaltmalar: **T** = yazım hatalı satır (ör. `@ornekhesap`; formdan gelen telefon, adres, KVKK onayı; sipariş yok). **R** = gerçek satır (ör. `@ornek_hesap`; siparişler burada, telefon yok).

## 1. Amaç ve neden

21.12'de bir müşteri formda kullanıcı adını alt çizgisiz yazdı. Form satırı T ile sohbet satırı R eşleşmedi, çünkü kimlik anahtarı alt çizgiyi silmez (`Domain/WpfCustomerProjection.cs:73-74`; WPF `OrderDeck.Core/Customers/CustomerIdentity.cs:17-18`).

PR #603 ikisini "tek kişi" okutur ama sorunu bitirmez:
- T telefonlu olduğu için temsil satırıdır (`Services/CustomerSync/PersonScope.cs:127-155`). Para yazımı ona gider (`:89-91`): Bakiye Ekle, iade alacağı, değişim notu, paket çapası.
- Panel listesi ve kartı kişiyi temsil satırının tanıtıcısıyla gösterir (`Controllers/Panel/PanelCustomersController.cs:360`; kart `:614-616`, tanıtıcı `:726`). Görünen ad yanlış yazım olur.
- Shopper'da müşteri doğru adı yazarsa bağ beklemede kalır (R'de telefon yok); yanlış adı yazarsa T'ye bağlanır ve siparişler görünmez (`Controllers/Shopper/ShopperBroadcastersController.cs:239`).
- Olmayan bir hesap her ekranda durmaya devam eder.

Bu iş T'yi R'nin kopyası yapar (`MergedIntoId`). Form verisi R'ye geçer, T her ekrandan kalkar, Shopper bağı R'ye taşınır. Kalıcı bir takma ad kaydı T'nin geri doğmasını engeller.

## 2. Bugünkü durum (kodla)

**Kendiliğinden birleşmezler.**
- Kopya yolu yalnız aynı anahtarlı asıl kayıt varsa çalışır (`Controllers/Licenses/LicensesWpfCustomersSyncController.cs:511-518`, `:694-727`).
- Birleştirme işi satırları aynı anahtarla gruplar (`Services/CustomerSync/CustomerIdentityMergeJob.cs:356-376`).
- Kullanıcı adını değiştiren yol yok. Sunucu var olan Id'nin Username'ini yok sayar (`LicensesWpfCustomersSyncController.cs:684-688`).

**Birleştirme çekirdeği var ama kapalı.**
- `MergeGroupAsync` private'tır ve asıl kaydı kendi seçer (`CustomerIdentityMergeJob.cs:382-383`, sıralama `:399-416`).
- Uygulama bloğu `:482-524`: `CustomerFieldMerge.Apply` (`:494`), `ScrubPersonal` (`:514`), `MergedIntoId` (`:515`), eski kopyaların düzleştirilmesi (`:517-521`), `RepointReferencesAsync` (`:523`).
- Grup birleşimi yalnız "@ ikizi" kipinde koşar (`:533-534`; `UnionGroupsAsync` `:575-605`).
- Silinmişlik bütün kişiye yayılır (`:449`, `:525-532`).
- Bağların yeniden kanıtı yalnız geçici kopyadan gelen bağlar içindir (`:501-505`, `:538-550`).
- İş kilit almaz (`:474-562`) ve denetim kaydı yazmaz.

**Taşınan ve taşınmayan referanslar** (`Services/CustomerSync/CustomerIdentityMerger.cs:85-236`):
- Taşınır: siparişler (`:101-111`), kargolar (`:113-115`), Shopper bağları, ayrılmışlar dahil (`:117-119`), bakiye hareketleri (`:121-123`), bakiye (R'ye toplanır, T'nin satırı 0 kalır, `:138-172`), IBAN bağları (`:180-212`), eşleşmeler (`:216-222`), ödemeler (`:226-228`), WhatsApp sohbetleri (`:230-232`).
- Taşınmaz: SMS kampanya alıcısı (bilerek, `:28-29`); `ReturnBatch`, `PendingExchange`, `PaymentShipmentStep.CustomerKey`, `PersonBalanceBaseline`, ödeme isteği sahibi ve üyeleri (`Domain/PaymentRequestRecord.cs:56,66`, `Domain/PaymentRequestMember.cs:17`), banka kararı (`Domain/Bank/BankDecisionEvent.cs:59`).
- Taşınmayanların okuyucuları kopyayı çözer: değişim notu (`Services/Returns/ReturnQueries.cs:270-279`, `:297`), iade bildirimi (`Services/Returns/ReturnNotificationJob.cs:316-323`), banka kargo adımı (`Services/Bank/Shipping/PaymentShipmentStepRunner.cs:376,442,448,576,715,1035`; `ShippingStepCandidates.cs:174,248-249`; `ShippingStepDecisionService.cs:330`), kişi bakiye doğrulayıcısı (`Services/CustomerSync/PersonBalanceVerifier.cs:320-326,494-497`). İstisna ödeme isteği ve banka kararıdır: anahtar `c:{T}` ise R'ye taşınmaz (§6).

**Panelde birleştirme yok.** Ne düğme ne uç var (`components/customer/CustomerActions.tsx:55` yalnız bir yorum). Kart kişi kapsamlıdır: herhangi bir üye ya da kopya Id'si aynı kartı açar (`PanelCustomersController.cs:556-566`), hesapları `Identities` ile döner (`:85-93`, `:566-573`). Panel "Bağlı hesaplar"ı salt okunur listeler (`screens/CustomerDetailScreen.tsx:69-82`).

**Panelde T'yi bulacak arama yok.** Genel arama yalnız siparişlerde arar (`Controllers/Panel/PanelSearchController.cs:110-118`); T'nin siparişi yok. Projeksiyonda arayan tek yol iade aramasıdır (`ReturnQueries.cs:81-140`). O da İadeler bölümüne bağlıdır, silinmişleri atar ve kişiyi temsil satırına indirger (`:119-131`).

**Panel müşteri iletişim verisi hiç göstermez.** Kargo yanıtı bile yalnız `personAddressDiffers` bayrağı taşır (`Controllers/Panel/PanelShipmentsController.cs:66-69`). `PiiMasker.MaskPhone` son 4 haneyi gösterir (`Services/Observability/PiiMasker.cs:58-73`).

**Müşteri yazma yetkisi.** Panelde müşteri bakiyesi uçları `[PanelAccess(PanelSection.Customers)]` taşır (`Controllers/Panel/PanelCustomerBalanceController.cs`: okuma `:82`, para yazan uçlar `:129,162,196,297`); kart ve liste de öyle (`PanelCustomersController.cs:169,540`). Bölüm biti `PanelSection.Customers = 16` (`Services/Auth/PanelSection.cs:15`), API anahtarı `"customers"`. Panelde karşılığı `can(access, "customers")`, `useSectionOpen("customers")` ve gönderimden hemen önce `assertSectionOpen("customers")` (`auth/access.ts:73,83,99`). İşlemi yapan eleman `User.GetOperatorId()` ile okunur, sahipte null döner (`Services/Auth/TenantClaims.cs:75-80`).

## 3. Sahip kararları (bağlayıcı, 22.12)

- **S1 "2" — gerçek hesap arama kutusuyla seçilir.** Yalnız bağlı hesaplar değil, herhangi bir müşteri. Arama aynı lisans, aynı platform, asıl ve silinmemiş satırlarla sınırlıdır; `CreatedByShopper` satırlar ve T dışarıdadır. T'nin grubu varsa üyeleri en üstte hızlı seçim olarak durur. Her satırda tanıtıcı, görünen ad, sipariş sayısı, son sipariş tarihi ve maskeli telefon görünür. T her zaman eylemin başlatıldığı hesaptır: kartın hesabı ya da gruplu kartta "Bağlı hesaplar"da seçilen hesap.
- **S2 "2" — "Müşteriler" kutusu işaretli her eleman basabilir.** Sunucuda `[PanelAccess(PanelSection.Customers)]`, panelde `can(access, "customers")` (§2). Denetim kaydı işlemi yapanı yazar: sahip Id'si ya da eleman Id'si.
- **S3 "1" — iki telefon farklıysa reddedilir.** İki satırda da telefon dolu ve normalize edilince farklıysa işlem yapılmaz. Metin: "Telefonlar farklı, bunlar farklı kişiler olabilir. Aynı kişiyse masaüstünde Seçilenleri Birleştir ile bağla." Biri boşsa sorun yok.
- **S4 "1" — takma ad kalıcıdır.** Kartta "eski yazım: @…" satırı ve yanında "Kaldır" düğmesi durur (aynı yetki). Kaldırmak yalnız bundan sonraki bağlamayı durdurur, birleştirmeyi geri almaz. Onay ekranı riski tek cümleyle söyler: eski yazımla gerçekten başka bir hesap açılırsa onun satışları R'ye gider.

## 4. Hedefler, hedef dışı, ters hedefler

- **Hedef:**
  - T, R'nin kopyası olur; T her ekrandan kalkar, kart R'nin tanıtıcısıyla görünür.
  - Form verisi (telefon, adres, e-posta, TCKN, ad soyad, izinler) kurallı biçimde R'ye geçer.
  - T'ye yazılmış para, bağ ve referanslar R'de görünür.
  - Yanlış yazım hiçbir yoldan (form, sohbet, Shopper, yeni bilgisayar) yeniden asıl kayıt olarak doğmaz.
  - Yalnız sunucu ve panel deploy'u; masaüstü sürümü gerekmez.
- **Hedef dışı:**
  - masaüstünde düğme;
  - kimlik anahtarı kuralı değişikliği, bulanık eşleşme, "benzer ad var" önerisi;
  - siparişi olan T (v1 ön koşulu, §6);
  - farklı platformdaki hesapların birleştirilmesi (bu `GroupId`'nin işi);
  - iade ve genel aramanın eski yazımı bulması;
  - form gönderiminin (`IntakeFormSubmission`) silinmesi; ayrı hukuk kararı olarak kalır;
  - WPF'te `FindExistingForIntake`'in yönlendirmeyi okuması (isteğe bağlı, 0.9.17+, §11).
- **Ters hedef:**
  - para ya da kişisel verinin görünmeyen kopya satırda kalması;
  - farklı iki gerçek kişinin sessizce birleşmesi;
  - T'nin kullanıcı adının ya da anahtarının yeniden yazılması (günlük `identity-key-repair` geri alır, `Services/CustomerSync/IdentityKeyRepairJob.cs:148-151,162-177`);
  - panelde tam telefon, e-posta ya da açık adres gösterilmesi;
  - denetim kaydında tanıtıcı ya da kişisel veri.

## 5. Değerlendirilen yaklaşımlar

| Yaklaşım | Artı | Eksi | Sonuç |
|---|---|---|---|
| **A. Panelde gerçek birleştirme** | Birleştirme zaten sunucuda olmak zorunda. Yalnız sunucu + panel deploy'u ister. 0.9.15 masaüstleri yönlendirmeyi bugün de uygular (`LicensesWpfCustomersPullController.cs:158-175,248-249`; `OrderDeck.Core/Storage/Repositories/CustomerSyncRepository.cs:257-278,440-452`). | Panel ilk kez maskeli iletişim verisi gösterir. Yeni arama ucu gerekir. Geri alınamaz. | **Seçildi.** |
| B. WPF'te, "Seçilenleri Birleştir"in yanında | Operatör alıştığı ekranda kalır. | Yerel birleştirme güvenli değil: yerel `MoveReferences` etiketi yeniden göndermez, sunucunun taşıdığını varsayar (`CustomerSyncRepository.cs:514-518`). Yine sunucu ucu gerekir, üstüne sürüm kapısı (`LicensesCustomerBalanceApplyController.cs:1065-1071` deseni) ve 0.9.16 bağımlılığı gelir. | Reddedildi. |
| C. Yalnız `GroupId` (PR #603, bugünkü yol) | Yeni iş yok, Ayır ile tam geri alınır. | Görünen tanıtıcı yanlış yazım olur (§1). Para T'ye yazılır. Doğru adla gelen Shopper beklemede kalır. Olmayan hesap durur. | Tek başına yetmez; bu iş onun üstüne kurulur. |
| D. Otomatik bulanık eşleşme (alt çizgi ve noktayı yok saymak) | Operatör işi yok. | 21.12'de reddedildi (birleşik müşteri tasarımı §3). Gerçekten farklı iki hesabı sessizce birleştirir. Anahtar kuralı değişir, bütün kopya yolları ve `identity-key-repair` etkilenir. | Reddedildi. |
| E. T'nin kullanıcı adını R'ninkiyle değiştirmek | Basit görünür. | Senkron var olan Id'nin adını yok sayar (`LicensesWpfCustomersSyncController.cs:684-688`); `identity-key-repair` geri alır; asıl kayıt tekil indeksiyle çakışır. | Reddedildi. |

## 6. Ön koşullar

Önizleme `eligible` ve `reasons[]` döner. Uygulama aynı denetimi kilit altında yeniden yapar; tutmazsa 409 `not-eligible` + `reasons[]` döner. Sorgular tarama köklerinin dışındaki bir serviste durur (`Services/CustomerSync/UsernameFix/`), çünkü `PersonScopeConventionTests` panel denetleyicilerinde `o.CustomerId == x` kalıbını yasaklar (`OrderDeck.LicenseServer.Tests/Services/CustomerSync/PersonScopeConventionTests.cs:22-28,51-61`). İzin listesine girdi eklenmez (B14).

T ve R ham okunur, `IgnoreQueryFilters` ile. `LocateForTenantAsync` kullanılmaz, çünkü kopyayı sessizce asıl kayda çözer (`Services/CustomerSync/CustomerIdResolver.cs:126-138`); kopya T "R'yi R'ye birleştir"e dönerdi (B2).

| Kod | Koşul | Neden | Panel metni |
|---|---|---|---|
| (404) | Kapatma anahtarı kapalı, ya da T veya R bu kiracının değil | Bugünkü panel kuralı | — (düğme görünmez) |
| (409 `customer-not-synced`) | T veya R GUID değil ya da sunucuda projeksiyonu yok | `PanelOffBroadcastSalesController.cs:182-184` deseni | "Bu hesap henüz eşitlenmedi." |
| (409 `different-license`) | T ve R farklı lisansta | Kiracının birden çok lisansı olabilir | "Hesaplar farklı lisanslarda." |
| `same-account` | T = R | — | "Aynı hesap seçildi." |
| `different-platform` | Platformlar farklı | Farklı platform `GroupId`'nin işi | "Hesaplar farklı platformda. Bağlamak için Seçilenleri Birleştir'i kullan." |
| (200 / 409 `already-merged-elsewhere`) | T zaten kopya | `MergedIntoId = R` ise tekrar sayılır, ilk sonuç döner; başka hedefse 409 | "Bu hesap zaten başka bir hesaba birleştirilmiş." |
| `real-not-canonical` | R kopya | Arama yalnız asıl kayıt döner; arada kopya olduysa bayattır | "Seçilen hesap değişti, yeniden ara." |
| `wrong-purged`, `real-purged` | T ya da R KVKK ile silinmiş | Silinmiş R'ye alan yazılmaz (`CustomerFieldMerge.cs:42`); silinmiş T silinmeyi R'ye yayar (`CustomerIdentityMergeJob.cs:449,525-532`) | "Silinmiş hesapla düzeltme yapılamaz." |
| `wrong-shopper-created`, `real-shopper-created` | `CreatedByShopper` | O satırların kendi devralma yolu var (`LicensesWpfCustomersSyncController.cs:545-603`) | "Bu hesap uygulamadan açılmış, düzeltilemez." |
| `wrong-has-orders` | T'nin ya da kopyalarının siparişi var | v1 kalkanı: arama her çifte izin verdiği için etkin bir gerçek hesabın başkasına eritilmesini önler. Siparişin kendi Username'i yanlış yazımda kalırdı (`Domain/Order.cs:27-29`). | "Bu hesabın siparişi var. Yanlış yazım düzeltmesi yalnız siparişsiz hesapta yapılır." |
| `wrong-has-shipments` | T'nin kargo dosyası var | Aynı kalkan | "Bu hesabın kargo dosyası var." |
| `phones-differ` | İkisinde de telefon dolu ve farklı (S3) | Farklı kişi olabilir | S3 metni |
| `payment-request-other-person` | T'de ödeme isteği (sahip ya da üye) var ve T ile R aynı gruptan değil (karar: Claude, Q4) | Aynı grupta kişi anahtarı `g:G` birleştirmeden sonra da durur, sahip kopyası çözülür (`PaymentPersonResolver.cs:141-149`). Grupsuzda anahtar `c:T`'den `c:R`'ye kayardı (`Services/Sync/PaymentRequests/PaymentPersonKey.cs:46-47`). | "Bu hesaba ödeme isteği gönderilmiş. Önce iki hesabı Seçilenleri Birleştir ile bağla." |
| `bank-decision-other-person` | T'de banka kararı var ve aynı grup değil (karar: Claude, Q4) | Aynı gerekçe | Aynı metin |
| `person-key-change-open-request` | Grup kuralı (§8) R'nin ya da T'nin grubundaki bir üyenin grubunu değiştiriyor ve o üyenin bugünkü kişi anahtarında açık ödeme isteği var (karar: Claude) | Açık isteğin anahtarı bölünürdü (critic boşluk 3) | "Bu kişinin açık ödeme isteği var. İstek kapanınca tekrar dene." |

Not (doğrulama): `customer-not-synced` deseni (`PanelOffBroadcastSalesController.cs:182-184`) yalnız GUID olmayan Id'yi 409'a çevirir; projeksiyonu olmayan GUID orada `LocateForTenantAsync` null döndüğü için 404'tür (`:186-188`), çünkü "sunucuda yok" ile "başka kiracının" ayırt edilmez. "Projeksiyonu yok → 409" için ham okuma kiracı denetiminden ayrı yapılmalı.

Not (doğrulama): `bank-decision-other-person` satırının "aynı gerekçe"si kişi anahtarına (`g:`/`c:`) dayanır; `BankDecisionEvent` kişi anahtarı tutmaz, yalnız `WpfCustomerId` (Guid) tutar (`Domain/Bank/BankDecisionEvent.cs:59`). Gruplu/grupsuz ayrımının banka kararında neyi koruduğu kurucu tarafından okuyucular üzerinden ayrıca gösterilmeli.

**İzin verilenler** (önizleme sayar; işin raporu, `CustomerIdentityMergeJob.cs:192-243`, bakiye, hareket, IBAN bağı, eşleşme, ödeme, WhatsApp sohbeti ve bağı sayar ama iade paketi, değişim notu ve banka kargo adımını saymaz): bakiye ve hareketleri (taşınır), iade paketi ve değişim notu (zincirle çözülür), banka kargo adımı (okuyucular çözer), IBAN bağı, eşleşme, ödeme, WhatsApp sohbeti, Shopper bağı (taşınır). PR #603'ten sonra T temsil satırı olduğu için bunlar T'de sık görülür.

**"Aynı grup"** `CustomerGroup` kuralıdır: iki `GroupId` boş değil ve ordinal eşit (`OrderDeck.Core/Customers/CustomerGroup.cs:17`; sunucu `PersonMembership.IsGrouped`, `Services/CustomerSync/PersonMembership.cs:21`, ordinal eşitlik `:33`).

**Telefon karşılaştırması:** anahtar sunucu `PhoneNormalizer.NormalizeTr` (`Services/IntakeForm/PhoneNormalizer.cs:11-19`); null ise yalnız rakamlar, baştaki "90" ya da "0" atılarak. Birleşik müşteri tasarımının §9.1 uyarı kuralıyla aynıdır (sabit hat ve yabancı numara da yakalanır).

## 7. Veri taşıma ve alan kuralları

Çekirdek `MergeGroupAsync`'ten çıkarılan `ApplyMerge(R, [T], options)` olur; R parametredir. Mevcut iş testleri yeşil kalır (B1 görev 1). `CustomerFieldMerge.Apply(R, T)` aşağıdaki birimler **çıkarılarak** çağrılır; çıkarılan birimleri uç kendisi yazar. Operatörün seçtiği değer `StampAt(now, max(damgalar))` ile taze damgalanır (`Services/CustomerSync/CustomerGroupUnion.cs:27-30`); böylece saati ileri bir bilgisayarın damgası da geçilir (B3).

| Birim | Kural | Gerekçe ve kod |
|---|---|---|
| Username, Platform, IdentityKey | R'nin kalır. T'ninki asla yeniden yazılmaz. | §4 ters hedef. |
| DisplayName | R'nin kalır. | Kurala bırakılırsa form adı sohbet adını siler. WPF form eklemesi de yalnız boşu doldurur (`OrderDeck.Core/Storage/Repositories/CustomerRepository.cs:1602-1607`). |
| Notlar | R'nin kalır. T'de dolu not varsa önizleme "kaybolacak" diye gösterir. | Form not yazmaz (`CustomerRepository.cs:1616-1632`); T'deki not ancak masaüstünden elle yazılmıştır. |
| Ad soyad | Biri boşsa dolu olan. İkisi dolu ve farklıysa **operatör seçer; formun (T, daha yeni) değeri önceden seçili** (karar: Claude, Q6). | Form adı damgalar (`CustomerRepository.cs:1355-1363`); damga kuralı zaten T'yi seçerdi, ama seçim açıkça gösterilir. |
| Telefon | Biri boşsa dolu olan. İkisi dolu ve farklıysa ret (S3). Aynıysa değişmez. | §6. |
| E-posta, TCKN | Biri boşsa dolu olan. İkisi dolu ve farklıysa operatör seçer; damgası yeni olan önceden seçili. Maskeli gösterilir (§12). | — |
| Adres (adres + ilçe + il, tek birim) | Biri boşsa dolu olan. İkisi farklıysa operatör seçer; R'de daha yeni damgalı adres yoksa T önceden seçili. Panel yalnız il/ilçe ve "adres satırı farklı" işaretini gösterir. | Karar notu §2.3. |
| WhatsApp ve SMS izni | Mevcut kural: damgası en yeni olan kazanır (karar: Claude, Q7). Önizlemede sonucu yazar. | Form "hayır"ı da damgalar (WPF `CustomerRepository.cs:1362`, `:1598-1601`; sunucu alanları `WpfCustomerProjection.cs:110-117`; damga kuralı `CustomerFieldMerge.cs:135-146`). İYS izni telefona bağlıdır, etkilenmez (`Domain/IysConsent.cs:50-51`). |
| Kara liste | Hiç kaybolmaz. Biri listedeyse R listede kalır. | `FillBlacklist` (`CustomerFieldMerge.cs:206-213`) yalnız iki taraf da damgasızken koşar; damgalı birimde damga kuralı (`:83-90`) T'nin daha yeni "listede değil"ini R'ye yazar. Kuralın tutması için birim `Apply`'dan çıkarılıp uçta yazılmalı. |
| Alıcı öder | Mevcut damga kuralı. Farklıysa önizlemede yazar. | — |
| `GroupId` | Damga kuralına **bırakılmaz**; §8. | Formun damgası R'yi formun grubuna taşırdı (`CustomerFieldMerge.cs:54-56`). |
| Bakiye | R'ye toplanır, T'nin satırı 0 kalır. Önizleme tutarı gösterir. | `CustomerIdentityMerger.cs:138-172`. |
| T'nin kişisel alanları | `ScrubPersonal`: ad, görünen ad, telefon, e-posta, TCKN, adres, izinler temizlenir; Username, anahtar, not, kara liste, `GroupId` kalır. | `WpfCustomerProjection.cs:183-201`. Kopyanın `GroupId`'si okumalarda etkisizdir (`PersonMembership.cs:29`, `Data/LicenseDbContext.cs:1055`). |
| T'nin eski kopyaları | R'ye düzleştirilir. | Zincir `CustomerIdResolver.MaxHops = 3` içinde kalır (`CustomerIdResolver.cs:20`; B9). |
| Referanslar | `RepointReferencesAsync(T → R)`; taşınmayanlar §2'deki gibi bırakılır (B10). | Bir gerileme testi: "paket T'de, alacak hareketi R'de" (§16). |

**Birleştirme sonrası temsil satırı** önizlemede gösterilir: `PersonRepresentativeRule` (`PersonScope.cs:127-155`) "R'nin hedef grubu eksi T" üzerinde, kartın kipinde (kişi ya da satır kapsamı; `CustomerPersonScope:Enabled`) hesaplanır (B13). Grupta telefonlu üçüncü bir üye X varsa temsil satırı X olabilir; bu mevcut kuraldır, kabul (karar: Claude, Q14).

**Kart başlığı değişir** (karar: Claude, Q9). R tek üyeli kalırsa başlık en son siparişin görünen adı ve R'nin tanıtıcısı olur (`PanelCustomersController.cs:610-616`, tanıtıcı `:726`); "Bağlı hesaplar" kaybolur. Onay ekranı bunu söyler.

## 8. Grup kuralı

`GroupId` açıkça yazılır, damga kuralına bırakılmaz (B6, critic boşluk 3). Formun açtığı T'nin her zaman `GroupId`'si vardır: grup yoksa yedek değer `formId`'dir (`CustomerRepository.cs:1420-1450`) ve form her zaman damgalar.

Hedef grup:
1. R'nin grubu varsa R'nin grubu.
2. Yoksa, T'nin grubunda T dışında canlı bir asıl üye varsa T'nin grubu (form aynı anda IG ve YouTube satırı açabilir).
3. Yoksa grup yok: R grupsuz kalır.

Uygulama:
- Hedef var ve T'nin grubu ondan farklıysa, T'nin grubundaki öbür üyeler hedefe taşınır. Bu `UnionGroupsAsync`'in davranışıdır (`CustomerIdentityMergeJob.cs:575-605`), burada "@ ikizi" kipinden bağımsız çağrılır. Damga `StampAt`'tir; kara liste grup boyunca yayılır (`CustomerGroupUnion.cs:87-105`).
  - Not (doğrulama): `UnionGroupsAsync` bugünkü hâliyle 3. durumu (R grupsuz kalır) vermez. Hedefi "asıl kaydın önceki grubu, yoksa kopyaların ordinal en küçük grubu"dur (`CustomerIdentityMergeJob.cs:579-582`); R grupsuz, T gruplu ve T'nin grubunda başka canlı üye yokken de R'yi T'nin grubuna yazar (`:596-598`). 3. durum için ya çağrılmaz ya da hedef dışarıdan verilir.
- Önizleme grubu değişecek her hesabı tanıtıcısıyla listeler: "@ornek_yt hesabı da bu kişiye katılır."
- Yazım izlenen varlıklar üzerinde ve `SaveChanges` ile yapılır; `ExecuteUpdate` ya da ham SQL yasak (`OrderDeck.LicenseServer.Tests/Services/CustomerSync/GroupIdWriteConventionTests.cs`). Böylece `PersonGroupSaveHook` R'nin yeni grubunu bellekten görür (`Services/CustomerSync/PersonGroupSaveHook.cs:166-176`) ve bakiye belirteçlerini ilerletir.
- T kopya olunca grubun üyeliğinden düşer (`PersonMembership.cs:29`). Kanca T için "ayrılma" kaydeder ama hedef aynı grupsa taşıma yapmaz (`PersonGroupSaveHook.cs:91-93,126`).
- R'nin ya da taşınan bir üyenin kişi anahtarı değişecekse ve o anahtarda açık ödeme isteği varsa ret: `person-key-change-open-request` (§6).

Sonradan gelen grup yazımları için §10'daki "takma ad itişinde `GroupId` yok sayılır" kuralı geçerlidir.

## 9. Takma ad

**Tablo** `CustomerUsernameAliases` (karar: Claude, B9):

| Alan | Not |
|---|---|
| `Id` (Guid) | |
| `LicenseId` | |
| `Platform` | |
| `IdentityKey` | `WpfCustomerProjection.IdentityKeyOf(T.Username)` |
| `Username` | T'nin ham adı; kartta "eski yazım" gösterimi için |
| `SourceCustomerId` | T |
| `TargetCustomerId` | R; okumada kopya zinciriyle güncel asıl kayda çözülür |
| `CreatedAt`, `CreatedByCustomerId`, `CreatedByOperatorId?` | |
| `RemovedAt?`, `RemovedByOperatorId?` | "Kaldır" satırı silmez, işaretler |

Tekil indeks `(LicenseId, Platform, IdentityKey)`, `RemovedAt IS NULL` süzgeçli. Göç eklemelidir (genişlet).

**Bakan yerler** (hepsi yalnız `RemovedAt IS NULL` satırları okur):

| # | Yer | Davranış |
|---|---|---|
| 1 | Müşteri senkron itişi, asıl kayıt anahtar araması (`LicensesWpfCustomersSyncController.cs:511-518`) | Anahtarda asıl kayıt yoksa takma ada bakar. Bulursa yeni satırı `AddCanonical`'a (`:729`, tanım `:769-780`) değil, mevcut kopya yoluna (`:694-727`) verir: kopya + alan birleştirme + yönlendirme. `GroupId` birimi yok sayılır (§10). |
| 2 | Senkronun geriye dönük bağ eşleştirmesi (`:402-442`, anahtar `:428-431`) | Bekleyen bağın anahtarı takma adsa adayı R'dir; bağ `PhoneProves` ile kurulur. |
| 3 | Shopper kaydı (`Controllers/Shopper/ShopperAuthController.cs:254-305`) | Aday yoksa yeni `CreatedByShopper` satır açmadan önce takma ada bakar; aday R olur. |
| 4 | Shopper katılması (`ShopperBroadcastersController.cs:74`, adaylar `:114-120`, geçici satır `:145-160`) | Aynı. |
| 5 | OTP sonrası yeniden bağlama (`ShopperAuthController.cs:772-796`, `:788`) | `IdentityKeyOf(link.Username)` asıl kayıt bulmazsa takma ada bakar. Telefon doğrulanınca R'ye otomatik bağlanır (karar: Claude, Q11). |
| 6 | Form akışı yanıtı (`GET api/v1/me/form-submissions`, `Controllers/IntakeFormController.cs:91-101`; `Services/IntakeForm/IntakeFormService.cs:250`) | Yalnız yanıtta, takma adla eşleşen platform kullanıcı adı R'nin güncel adıyla değiştirilir. Kayıtlı gönderim değişmez (KVKK kanıtı). Yeni bilgisayar formu oynatınca `FindExistingForIntake` (`CustomerRepository.cs:1704-1740`) R'yi bulur; R'nin mezar taşı eşleşir (critic boşluk 4, B8). |
| 7 | KVKK silme 3b anahtarları (`Services/Shoppers/ShopperPurgeService.cs:422`, `:519-536`) ve kendi anahtarlar kümesi (`:929-952`) | R silinirken R'ye bağlı takma ad adları da eklenir; `username=` kanıt işaretleri kaçmaz. |
| 8 | Panel kartı | "eski yazım" satırları (§14). |
| 9 | `identity-key-repair` (`IdentityKeyRepairJob.cs:148-177`) | Anahtar kuralı değişirse takma adın `IdentityKey`'i de aynı işle yeniden hesaplanır (karar: Claude). |

Kimliğe göre gelen yollar takma ada bakmaz, çünkü Id zaten kopyadır: satış (`LicensesSalesController.cs:683-686`), kargo (`LicensesShipmentsSyncController.cs:198,381`), oturum (`LicensesSessionsSyncController.cs:713`).

**Kapatma anahtarı takma adı kapatmaz** (karar: Claude). Anahtar yalnız panel uçlarını kapatır. Takma ad bakışı her zaman açıktır; kapansaydı T yeniden doğardı.

**Bilinen risk (S4):** Müşteri kimliği platform + kullanıcı adı anahtarıdır (`Domain/WpfCustomerProjection.cs:73-74`); hesabın kalıcı platform kimliği tutulmaz. (Sunucudaki `Services/Instagram/InstagramLiveCommentJob.cs:84,105` satış yolu değil, form davet DM'idir; o da bağlantıyı yalnız kullanıcı adıyla üretir, `from.id` yalnız bekleme anahtarındadır `:101`.) Eski yazımla gerçekten başka bir hesap açılırsa onun satışları R'ye gider. Onay ekranı bunu söyler; "Kaldır" bundan sonrasını durdurur.

**Kopya anahtarı farklıdır.** T, anahtarı asıl kaydınkinden farklı ilk kopyadır. Kod ve yorumlar ikisinin eşit olduğunu varsayıyor: `LicenseDbContext.cs:1029-1031,1044-1046`, `CustomerIdentityIndex.cs:18-21`, `ShopperPurgeService.cs:909-915`, WPF `ReadHolders` (`CustomerSyncRepository.cs:494-503`). Kurucu bunları tek tek denetler (§17).

## 10. Eşzamanlılık

Projeksiyonun tek eşzamanlılık belirteci bugün `PurgedAt`'tir (`LicenseDbContext.cs:1024`); `ChangeSeq` belirteç değil (`:262-275`). Senkron itişi satırları kilitsiz okur (`LicensesWpfCustomersSyncController.cs:491-493,511-518`) ve prod'da RCSI açık (`Data/ReadCommittedLock.cs:9-12`). Yalnız birleştirme tarafını kilitlemek yetmez.

Uygulama ucu tek işlemde, şu sırayla:
1. Lisans düzeyinde müşteri senkron kilidi, **özel** kipte. Senkron itişi aynı kaynağı **paylaşımlı** kipte, açık işlem içinde alır (bugün yok: itiş açık işlemi yalnız kanıt kaybı olan partide açar, `LicensesWpfCustomersSyncController.cs:296-303,753-759`; bu iş ekler, görev 4). `SalesCommandLock` iki kipi zaten taşıyor (`Services/Sync/Commands/SalesCommandLock.cs`, `SharedMode`/`ExclusiveMode`). Bu, GroupId işinin açık hakem kararıyla (`PersonGroupSaveHook.cs:50-55`) aynı işlemdir; bir kez kurulur (B4).
2. `AcquireShipmentsAsync([T, R])`, sıralı. Kişi kapsamlı komutlar (iade, `attach-shipment`, `shipment-decision`, iptal) T'yi içeren kişide T'nin kilidini aldığı için serileşir; arada kalanlar `stale` döner (`ReturnService.cs:218-232`, `AttachShipmentCommandHandler.cs:130-136`).
3. T ve R kilitli yeniden okunur. Not (doğrulama): `WithHoldLock` `UPDLOCK` değil, `WITH (HOLDLOCK)` üretir (`Data/ReadCommittedLock.cs:54-55,68`); depoda `UPDLOCK` yardımcısı yok (`UPDLOCK, HOLDLOCK` yalnız ham SQL'de, ör. `Services/Auth/OperatorRefreshTokenService.cs:68`). 1. adımın özel kilidi yazıcıları zaten serileştirdiği için `HOLDLOCK` yeterli olabilir; `UPDLOCK` isteniyorsa yeni bir ipucu yardımcısı gerekir. `ChangeSeq`'ler `wrongVersion`/`realVersion` ile karşılaştırılır; farklıysa 409 `stale`. Ön koşullar yeniden denetlenir.
4. `MergedIntoId` eşzamanlılık belirteci olur. Birleştirmeden önce T'yi asıl kayıt diye yüklemiş bir itiş 0 satır günceller, mevcut tek yeniden deneme taze okur ve kopya yoluna girer (`LicensesWpfCustomersSyncController.cs:306-321`). T tarafındaki yarış böyle kapanır (critic boşluk 6).
5. **Önce R, sonra T yazılır** (iki `SaveChanges`, aynı işlem). T'nin `ChangeSeq`'i R'ninkinden büyük olur; her bilgisayar R'yi T'nin yönlendirmesinden önce alır ve `ApplyFeedRedirect` hiçbir zaman "hedef yok" diye yok saymaz (`CustomerSyncRepository.cs:264-269`). Eski WPF görevi bununla düşer (B7). R ikinci kayıtta da izlenir; kanca R'nin yeni grubunu görür.
6. Referans taşıma, takma ad satırı, kalıcı kayıt ve denetim satırı aynı işlemde yazılır.

**Geç yazım süpürmesi** (critic boşluk 2, B5): panel `manual-adjustment` hiç uygulama kilidi almaz (`PanelCustomerBalanceController.cs:195-240,659-722`). T'yi commit'ten hemen önce çözen bir yazıcı parayı kopyaya bırakabilir.
- `ApplyTransactionAsync` eşzamanlılık yeniden denemesinde asıl kaydı yeniden çözecek şekilde değiştirilir (görev 4). Bugün yeniden deneme (`:713-721`) yalnız çakışan girdileri tazeler ve deltayı aynı Id'ye yeniden uygular; asıl kaydı yeniden çözmez. T'de bakiye satırı yoksa yeni satır eklenir ve yeniden deneme hiç olmaz (`:684-699`); o hâli yalnız süpürme yakalar.
- Commit'ten sonra `RepointReferencesAsync(T → R)` bir kez hemen, bir kez de gecikmeli Hangfire işiyle yeniden koşar (gecikme 5 dk, karar: Claude). İkisi de tekrarlanabilir.

**İstek tekrarı:** `requestId` ile. Aynı istek ya da `T.MergedIntoId == R` ise ilk sonuç 200 döner. Panel isteği `saleIntent` deseninde saklar (`api/saleIntent.ts`), cevap kaybolursa aynı gövdeyle yeniden dener.

**Takma ad tekilliği:** iki eşzamanlı düzeltme aynı anahtara takma ad yazamaz; ikincisi 1. adımdaki özel kilitte bekler, sonra `already-merged-elsewhere` alır.

## 11. Senkron ve çok bilgisayar

- **Yakınsama 0.9.15'te çalışıyor.** Akış kopyayı yönlendirme olarak gönderir (`LicensesWpfCustomersPullController.cs:158-175,248-249`). WPF `ApplyFeedRedirect` → `RekeyCore` ile etiketleri, çekilişleri, kargoları ve ödeme işlerini R'ye taşır, yerel T'yi siler, kalıcı `CustomerRedirect` yazar (`CustomerSyncRepository.cs:257-278,440-452,471-479`). Masaüstü sürümü gerekmez.
- **Çevrimdışı bilgisayarın T'ye yazdığı etiket, kargo ve oturum** sunucuda R'ye düşer (§9 son paragraf).
- **Çevrimdışı alan düzenlemesi** kopya yolundan R'ye damga kuralıyla birleşir. Birleştirmeden önce yapılıp gönderilmemiş bir düzenleme R'deki daha eski damgayı geçebilir (`CustomerFieldMerge.cs:135-146`); operatörün seçtiği birimler taze damga ile korunur. Kabul.
- **Takma ad ve T üzerinden gelen itişte `GroupId` birimi yok sayılır**, form itişleri dahil (karar: Claude, Q8). Gerekçe: çevrimdışı bir bilgisayarın T'deki "Ayır"ı ya da yeniden gönderilen formun damgası (`CustomerRepository.cs:1385-1400,1586-1587`) R'yi grubundan çıkarabilirdi (`CustomerFieldMerge.cs:54-56`; itiş birleşmesi `LicensesWpfCustomersSyncController.cs:651,722,881-886`).
- **Yeni bilgisayar:** form oynatma (`OrderDeck.App/Services/IntakeForm/IntakeFormSyncService.cs:128-141,305-320`) form akışı yeniden yazımı sayesinde R'yi bulur (§9 #6). Sohbetten açılan hayalet satır ilk itişte takma ad + yönlendirmeyle R'ye katlanır; bu kısa pencere kabul. Telefonu R'ye geçtiği için hayalet satır o arada yerelde R'nin grubuna girer (`CustomerRepository.cs:1436-1443`); sunucuda hiçbir zaman asıl kayıt ya da temsil satırı olmaz.
  Not (doğrulama): `:1436-1443` formun grubunu telefona göre seçen bir okumadır (`ResolveIntakeGroup`), sohbetten açılan satırı gruba sokan bir yazım değil. Telefonla gruba çekme `:1389-1400`'dedir ve yalnız `Phone = @phoneValue` satırlarına ya da zaten gruplu satırlara uygulanır; telefonsuz, grupsuz hayalet satır yerelde grupsuz kalır (yerelde ayrı kart olarak görünür). Kabulün gerekçesi buna göre yeniden yazılmalı. İsteğe bağlı sonraki iş (0.9.17+, ~4 sa): `FindExistingForIntake` `CustomerRedirect`'i okur, `ApplyPurge` R'ye yönlenen adlara da mezar taşı yazar.
- **Kişi kapsamı ve sürüm kapısı:** `CustomerPersonScope:DesktopMinClientVersion` yalnız masaüstü komut yollarını kapılar; panel çağrıları sürüm taşımaz (`PersonScope.cs:21-31,197-199`). Bu uç sürüm kapısı istemez (B12). Satır kapsamı da kopyayı çözdüğü için birleştirme iki kipte de doğrudur.

## 12. Shopper

- Bağlar R'ye taşınır (`CustomerIdentityMerger.cs:117-119`). Siparişlerim (`ShopperBroadcastersController.cs:239`) ve bakiye (`Controllers/Shopper/ShopperBalanceController.cs:59-91`) R'den okunur; siparişler hemen görünür.
- **Her taşınan bağ R'nin son telefonuna karşı yeniden kanıtlanır**, form satırı geçici kopya olmasa da (B11). Desen `ReproveLinksAsync` (`LicensesWpfCustomersSyncController.cs:831-854`), kural `PhoneProves` (`Services/ShopperLinking/WpfCustomerLinkMatcher.cs:56-63`).
- R'nin adıyla ve takma adla **bekleyen bağlar** için `PhoneProves`, ardından `TryRederivePaymentsAsync` (`LicensesWpfCustomersSyncController.cs:471-473`). Yoksa doğru adla kayıtlı Shopper beklemede kalırdı; geriye dönük eşleştirme yalnız itişteki Id'ler için koşar.
- Bağın Username'i yanlış yazımda kalır (`ShopperAuthController.cs:757-768`); uygulama yayıncının altında "@ornekhesap" göstermeye devam eder (`OrderDeck-Shopper/apps/shopper/src/screens/ProfilScreen.tsx:345`). Kabul (karar: Claude, Q10): adı değiştirmek KVKK silme kapsamını kaydırırdı (`ShopperPurgeService.cs:706,929-952`).
- Müşteri uygulamaya yanlış adı yeniden yazarsa takma ad R'yi aday yapar; telefon doğrulanınca otomatik bağlanır (§9 #3–5, Q11).
- Birleşik müşteri tasarımının A6 durumu bu kişi için kalkar: tek canlı üye kalır, bağ ona taşınır.

## 13. KVKK ve denetim

- **Form gönderimi değişmez.** "Okudum" kanıtı yalnız gönderimde ve yazılan adla durur (`Domain/IntakeFormSubmission.cs:16-23,60-76`). İz: gönderimin platform alanı (ör. `InstagramUsername`, `:21`; `Username` yalnız ilk dolu platformdur, `:13-16`) → takma ad → R. Kopya da Username'i korur (`WpfCustomerProjection.cs:183-201`).
- **R silinirse** Shopper silme talebi R'ye ulaşır (`ShopperPurgeService.cs:722-746`); takma ad adları 3b anahtarlarına eklenir (§9 #7). Takma ad satırı silmeden sonra da kalır (yalnız anahtar), yoksa yeniden doğan satır silinmiş kişinin verisini açardı (WPF mezar taşı yalnız Platform + ad/anahtar eşler, `CustomerRepository.cs:82-93`).
- **Yanlış hedefin bedeli yüksektir:** R'nin silinmesi T'nin kişisini de siler; `ScrubOrderTextOnPurge` açıksa R'nin siparişlerindeki takma ad ve yorumlar da boşaltılır (`ShopperPurgeService.cs:434-448`). Karşılığı: "T'de sipariş yok" ön koşulu, telefon reddi, yan yana önizleme ve onay.
- **Maskeleme** (karar: Claude, Q13): telefon, e-posta ve TCKN son 2 hane (ör. `*** ** 12`, `o***@***.com`'da yalnız son 2 karakter); adres yalnız il/ilçe. `PiiMasker.MaskPhone` 4 hane gösterdiği için ayrı bir son-2 yardımcısı eklenir. Ad soyad maskelenmez; kart onu bugün de gösterir.
- **Denetim** (karar: Claude, Q12, B16):
  - Olağan denetim satırı `IAuditService.LogCustomerEventAsync` ile (`Services/Audit/AuditService.cs:48-52`; imza `customerId, customerEmail, eventType, targetType, targetId, details, ip`, eleman Id'si için ayrı parametre yok, `Details`'e girer). Olaylar: `customer.username-fix`, `customer.username-alias-removed`. `Details` yalnız Id ve sayı taşır, tanıtıcı taşımaz. İşlemi yapan: kiracı Id'si ve `User.GetOperatorId()` (sahipte null). `AuditService` kendi `SaveChangesAsync`'ini çağırır (`:54-73`, kayıt `:72`); aynı `DbContext` ve açık işlem içinde çağrılır, birleştirmeyle atomik olur. 24 ayda budanır (`Services/Audit/AuditRetentionJobs.cs:16`).
  - Kalıcı, kişisel verisiz kayıt: yeni tablo `CustomerUsernameFixRecords` (`Id`, `LicenseId`, `WrongCustomerId`, `RealCustomerId`, `ActorCustomerId`, `ActorOperatorId?`, `At`, `IntakeFormSubmissionId?`, sayılar). Budanmaz. Aynı işlemde yazılır. `DataDestructionRecord` kullanılmaz; o tablo silme içindir.
- Mevcut durum, bu işin sebep olmadığı: form gönderimleri kişi bazında hiç silinmez, yalnız yayıncı hesabı silinince gider (`Controllers/Customers/AdminCustomersController.cs:215-223`). Ayrı hukuk kararıdır.

## 14. Geri alma yok

İşlem geri döndürülemez:
- T'nin kişisel verisi temizlenir (`WpfCustomerProjection.cs:195-201`);
- R'nin üzerine yazılan birimler kaybolur;
- bakiye R'de toplanır;
- her bilgisayar T'yi siler ve kalıcı yönlendirme tutar (`CustomerSyncRepository.cs:446-450`);
- kopya satır sunucuda hiç silinmez.

Yanlış bir alan karttan düzenlenerek düzeltilir; form sunucuda durur. Takma adın "Kaldır"ı yalnız bundan sonraki bağlamayı durdurur. "Ayır" bu işi geri almaz (T artık grup üyesi değildir).

## 15. Panel ekranları

Yeni bileşen `components/customer/UsernameFix*.tsx`. `CustomerActions` kullanılmaz; o bileşen sipariş/iade bölümüne bağlıdır ve "Satış işlemleri" başlığı taşır (`CustomerActions.tsx:91,128`). Düğme `can(access, "customers")` ile kapılanır, gönderimden önce `assertSectionOpen("customers")` çağrılır.

**Giriş.** Kart özetine sona isteğe bağlı alan eklenir: `usernameFix: { wrongCandidateIds: string[], aliases: [{ aliasId, platform, handle, createdAt }] } | null`. Anahtar kapalıysa null; eski panel alanı yok sayar.
- Tek hesaplı kart: hesap `wrongCandidateIds` içindeyse başlığın altında "Yanlış yazılmış adı düzelt" bağlantısı.
- Gruplu kart: "Bağlı hesaplar" (`CustomerDetailScreen.tsx:69-82`) listesinde uygun hesabın yanında "Yanlış yazım mı?" düğmesi. T o hesaptır.
- `wrongCandidateIds`: canlı, asıl, `CreatedByShopper` değil, siparişi ve kargosu olmayan GUID hesaplar. Kesin denetim önizlemededir.

**Adım 1 — arama.**
```
Yanlış yazılmış adı düzelt
@ornekhesap hangi hesabın yanlış yazımı?

Bu kişinin öbür hesapları
  @ornek_hesap · Örnek Ad · 42 sipariş · son 20.12.2026 · tel ** 12

[ Kullanıcı adı, ad ya da telefon ara        ]
  @ornek_hesap  · Örnek Ad   · 42 sipariş · son 20.12.2026 · tel ** 12
  @ornek.hesap2 · Örnek B.   ·  3 sipariş · son 02.11.2026 · tel yok
```
En az 2 karakter; en çok 20 sonuç.

**Adım 2 — önizleme.** İki sütun: "Yanlış yazım" (T) ve "Gerçek hesap" (R). Satırlar: hesap, ad soyad, telefon (maskeli), e-posta (maskeli), il/ilçe, sipariş, bakiye, iade paketi, değişim notu, WhatsApp/SMS izni, kara liste. Boş alan "—". Altında:
- "Taşınacaklar: 1 bakiye (120,00 ₺), 2 bakiye hareketi, 1 uygulama bağı."
- Grubu değişecek hesaplar (§8).
- Düzeltmeden sonra ana hesap: "@ornek_hesap" (ya da üçüncü üye).
- Kaybolacak not varsa söyler.
Ret varsa kırmızı kutuda nedenler (§6 metinleri) ve yalnız [Kapat] düğmesi.

**Adım 3 — çakışma seçimleri.** Yalnız iki tarafı dolu ve farklı birimler:
```
Ad soyad      (•) Örnek Ali Ad   (form, daha yeni)
              ( ) Örnek A.
Adres         (•) Kadıköy / İstanbul (form)   — adres satırları farklı
              ( ) Kadıköy / İstanbul
E-posta       (•) ...@...42  ( ) ...@...17
Otomatik: WhatsApp izni → Hayır (en yeni cevap). Kara liste → yok.
```

**Adım 4 — onay.**
```
@ornekhesap → @ornek_hesap birleştirilsin mi?
- Bu işlem geri alınamaz.
- @ornekhesap her yerden kalkar; kartın başlığı "Örnek Ad · @ornek_hesap" olur.
- Eski yazım kalıcı olarak @ornek_hesap'a bağlanır. Bu adla gerçekten başka bir
  hesap açılırsa onun satışları da @ornek_hesap'a gider.
[Vazgeç]  [Birleştir]
```
Varsayılan düğme Vazgeç. Gönderimden sonra `['customer', id]`, liste, arama, `sales-actions` ve bakiye sorguları geçersizlenir; `navigate('/musteriler/{R}', { replace: true })`. Eski T bağlantısı R'nin kartını açar (`PanelCustomersController.cs:556-564`).

**"Eski yazım" satırı.** Kartta tanıtıcının altında: `eski yazım: @ornekhesap  [Kaldır]`. Kaldır onayı: "Bu yazım bundan sonra @ornek_hesap hesabına bağlanmaz. Birleştirme geri alınmaz. [Vazgeç] [Kaldır]".

Pencere düzeni mevcut alt sayfa desenidir (`CancelOrdersSheet.tsx:414-428`), geri tuşu `pushBackHandler` ile. İstek `apiClient` (`api/client.ts:7-10`) ile gider; yanıt şekli doğrulanır, uymazsa `rejectUnexpectedView` (tanım `api/access.ts:159`; kullanım deseni `api/offBroadcastSales.ts:241-284`).

## 16. Uçlar

Hepsi `api/panel/customers` altında, `[Authorize(AuthenticationSchemes = "Bearer-Customer")]`, her metotta tek `[PanelAccess(PanelSection.Customers)]`; `PanelEndpointInventoryTests`'e girer (`OrderDeck.LicenseServer.Tests/Auth/PanelEndpointInventoryTests.cs:81-82` yanına). Okuma uçları `Cache-Control: no-store`. Anahtar kapalıysa dördü de 404. Yeni hız sınırı politikası yok (B17).

1. `GET {wrongId}/username-fix/candidates?q=` →
   `{ items: [{ customerId, platform, handle, displayName, orderCount, lastOrderAt, phoneMasked, sameGroup }] }`. `q` boşsa yalnız T'nin grup üyeleri. Eşleşme: Username, DisplayName, FullName içerir ya da normalize telefon tam eşit (`ReturnQueries.cs:98-105` deseni). Sipariş sayısı ve son tarih aday asıl kayıtlar + kopyaları üzerinden. Kapsam S1.
2. `GET {wrongId}/username-fix?into={realId}` → önizleme:
   `{ eligible, reasons[], wrong: Side, real: Side, wrongVersion, realVersion, conflicts: [{ unit, wrong, real, preselect }], automatic: [{ unit, result }], moves: { balance, balanceTransactions, returnBatches, pendingExchanges, shopperLinks, ibanMemories, payments, waConversations }, groupChanges: [{ customerId, handle }], representativeAfter: { customerId, handle }, titleChanges, lostNotes }`. `Side`: `{ customerId, platform, handle, displayName, fullName, phoneMasked, emailMasked, tcknMasked, city, district, addressLinePresent, orderCount, balance, whatsAppConsent, smsConsent, blacklisted }`. Sürüm belirteci `ChangeSeq` (rowversion), base64.
3. `POST {wrongId}/username-fixes` gövde `{ requestId, into, wrongVersion, realVersion, choices: { fullName?, address?, email?, tckn?: "wrong" | "real" } }` → 200 `{ requestId, canonicalId, aliasId }`. Seçim gerektiren birimin seçimi eksikse 400 `invalid-request`.
4. `DELETE {customerId}/username-aliases/{aliasId}` → 204. Zaten kaldırılmışsa yine 204. Takma adın hedefi bu kişinin asıl kaydı değilse 404.

Hatalar ProblemDetails, başlık koddur (B1): 400 `invalid-request`; 403 `section-closed` (mevcut filtre, `PanelAccessFilter.cs`); 404; 409 `customer-not-synced`, `stale`, `not-eligible` (+ `reasons`), `different-license`, `already-merged-elsewhere`. Panel her birini Türkçe cümleye çevirir (`CancelOrdersSheet.tsx:51-59` deseni); `stale`: "Bilgi değişti; önizlemeyi yenile."

## 17. Kapatma anahtarı ve teslim

- `CustomerUsernameFix:Enabled`, `IOptionsMonitor` ile her istekte okunur, **varsayılan false** (desen `CustomerPersonScopeOptions`, `PersonScope.cs:12-32`; kayıt `Program.cs:197-202`). Compose'da ortam değişkeni `CustomerUsernameFix__Enabled`. Yalnız panel uçlarını kapatır; takma ad bakışı açık kalır (§9). Masaüstü sürüm kapısı yok.
- Dal `fix/birlesik-musteri-grup` (PR #603) üstüne yığılıdır. PR #603 masaüstü 0.9.16 ile aynı gün yayına girer; bu iş ondan **sonra** gelir. Yığılmış PR'ın taban değiştirme tuzağına dikkat: #603 birleşince bu PR'ın tabanı `master`'a çevrilir.
- Sıra:
  1. Sunucu deploy (anahtar kapalı). Göç eklemelidir: iki yeni tablo. Takma ad bakışı hemen devrede ama tablo boş.
  2. Panel deploy. Alan null olduğu için düğme görünmez.
  3. Anahtar açılır. İlk kullanım sahiple birlikte, gerçek bir çift üzerinde; sonra deploy doğrulaması DB satırından (kopya, takma ad, kalıcı kayıt, denetim satırı).
- Masaüstü sürümü gerekmez. Deploy zamanını sahip söyler.
- Geri dönüş: anahtar kapatılır. Yapılmış birleştirmeler kalır (§14).

## 18. Test listesi

**Sunucu, gerçek SQL Server** (`SqlServerContainerFixture`; Docker açık olmalı, kapalıysa yerelde LocalDB):
- Birleştirmeden önce T'yi yüklemiş itiş birleştirmeyle yarışır: `MergedIntoId` belirteci çakışır, yeniden deneme kopya yoluna girer, kişisel veri R'ye iner, T kopyasına yazılmaz.
- R'ye itiş birleştirmeyle yarışır: paylaşımlı/özel kilit serileştirir, R'de kayıp güncelleme yok.
- Panel Bakiye Ekle (`manual-adjustment`) T'ye birleştirmeyle yarışır, T'de bakiye satırı var ve yok iki hâlde: para R'de görünür (yeniden çözme + süpürme).
- İade kaydı T çapasıyla yarışır: `stale` ya da `VerifyAsync` reddi (`ReturnService.cs:165-172`); para kopyada kalmaz.
- `attach-shipment` ve `cancel-unshipped` yarışı: `stale`.
- T'nin `ChangeSeq`'i R'ninkinden büyük (gerçek rowversion).
- Aynı T için iki farklı hedefe eşzamanlı istek: biri kazanır, öbürü `already-merged-elsewhere`; takma ad tekil.
- `wrongVersion` bayatsa `stale`.
- Önizleme ve ön koşul sorgularının EF çevirisi.

**Sunucu, olağan:**
- Her ret kodu (§6) ayrı test; izin verilenler (bakiye, iade paketi, değişim notu, IBAN, ödeme) geçer.
- Ödeme isteği ve banka kararı: aynı grupta izin, grupsuzda ret; `person-key-change-open-request`.
- Alan kuralları tablosunun her satırı (§7); taze damga gelecek damgalı bilgisayarı geçer.
- Grup kuralının üç durumu (§8); T'nin grubundan üyelerin taşınması; kara liste yayılımı; `ExecuteUpdate` yok.
- Temsil satırı önizlemesi iki kipte; üçüncü üye X.
- Geri doğma: form oynatma (akış yeniden yazımı), yeniden gönderilen form, sohbet itişi, Shopper kaydı, katılması ve OTP; yeniden doğan yanlış yazım hiçbir zaman asıl kayıt ya da temsil satırı olmaz.
- Takma ad itişinde `GroupId` yok sayılır, form itişi dahil.
- `identity-key-repair` T'nin anahtarını değiştirmez; takma ad anahtarını kuralla tutar.
- Kaldır: sonraki itiş yeni asıl kayıt açar; birleştirme yerinde kalır; denetim satırı yazılır.
- KVKK: R silinince 3b takma ad adını içerir; takma ad satırı kalır.
- Shopper: taşınan bağ yeniden kanıtlanır; R'nin adıyla bekleyen bağ telefonla bağlanır ve ödemeler yeniden türetilir.
- Gerileme: paket T'de, alacak hareketi R'de; değişim notu ve bildirim R'yi bulur.
- Arama kapsamı: başka lisans, başka platform, kopya, silinmiş, `CreatedByShopper` ve T dönmez; telefon son 2 hane.
- Yetki: Müşteriler kutulu eleman geçer, kutusuz eleman 403; denetimde eleman Id'si; sahipte null.
- Anahtar kapalıyken dört uç 404, takma ad bakışı açık.
- İstek tekrarı aynı sonucu döner.
- `PanelEndpointInventoryTests`, `GroupIdWriteConventionTests`, `PersonScopeConventionTests` yeşil.

**Panel (Vitest):** bağlantı yalnız `wrongCandidateIds` ve Müşteriler yetkisiyle görünür; hızlı seçimler üstte; ret kutusu yalnız Kapat; önceden seçili ad formunki; onay metni üç cümleyi içerir; kayıp cevapta aynı `requestId` ile yeniden deneme; başarıda R'ye `replace` ile gidiş ve sorgu geçersizleme; "eski yazım" satırı ve Kaldır onayı; alan yoksa (eski sunucu) hiçbir şey çizilmez.

**Uçtan uca:** üç bilgisayar, biri çevrimdışı; yerel derleme gerçek veriyle, salt okunur.

## 19. Görevler

| # | Görev | Taraf | Saat |
|---|---|---|---|
| 1 | Çekirdeği aç: `ApplyMerge(R, [T], options)`; birim çıkarma seçeneği; mevcut iş testleri yeşil | Sunucu | 4 |
| 2 | Önizleme servisi ve `GET username-fix`: ham okuma, ön koşullar ve ret kodları (Q4 grup gevşetmesi ve anahtar değişimi dahil), sayılar, çakışma birimleri, temsil satırı önizlemesi, maskeleme yardımcısı, sürüm belirteçleri | Sunucu | 8 |
| 3 | `POST username-fixes`: istek tekrarı, kilit sırası, alan kuralları ve seçimler, grup kuralı, kopya/düzleştirme/taşıma, R sonra T, bağ yeniden kanıtı ve bekleyen bağlar, `TryRederivePayments`, denetim ve kalıcı kayıt, anahtar | Sunucu | 11 |
| 4 | Eşzamanlılık: `MergedIntoId` belirteci, itişte paylaşımlı kilit + açık işlem, `ApplyTransactionAsync` yeniden çözme, süpürme işi, Testcontainers testleri | Sunucu | 9 |
| 5 | Takma ad tablosu ve göç; §9'daki bütün bakan yerler; form akışı yeniden yazımı; KVKK 3b; kart alanı | Sunucu | 10 |
| 6 | Takma ad ve T itişinde `GroupId` yok sayma (form dahil) | Sunucu | 1,5 |
| 7 | Aday arama ucu + panel arama adımı ve hızlı seçimler | Sunucu + panel | 4,5 |
| 8 | Takma ad Kaldır: uç, panel düğmesi ve onayı, testler | Sunucu + panel | 1,5 |
| 9 | Panel: giriş noktaları, önizleme, çakışma seçimi, onay, istek deposu, geçersizleme ve yönlendirme | Panel | 8 |
| 10 | Kalan sunucu testleri (§18 olağan) | Sunucu | 6 |
| 11 | Uçtan uca | Hepsi | 3 |
| | **Toplam** | | **≈ 66,5 sa (aralık 62–70)** |

Eski WPF "hedefi olmayan yönlendirme" görevi düştü (R sonra T sırası). İsteğe bağlı WPF işi (0.9.17+, ~4 sa) bu tabloda yok.

## 20. Kurucuya kalanlar

- Süpürme gecikmesi (öneri 5 dk) ve süpürme işinin tekrar sayısı.
- Senkron itişindeki paylaşımlı kilidin maliyeti; her itişe açık işlem eklenmesi. Ölçüm yük testinde yapılır; GroupId işinin hakem kararıyla tek seferde kurulur.
- Sürüm belirtecinin biçimi (base64 rowversion) ve InMemory testlerde taklidi.
- Ret ve hata metinlerinin son Türkçe hâli; sahibe uygulanmış ekranın gerçek görüntüsü gösterilir (ASCII onayı geçmez).
- Son-2 maskeleme yardımcısının yeri (`PiiMasker` yanında yeni metot).
- Kopya anahtarının asıl kayıtla aynı olduğunu varsayan yerlerin denetimi (§9 son paragraf), WPF `ReadHolders` dahil.
- `wrongCandidateIds`'in kart okumasına maliyeti (kişi üyeleri için tek sipariş/kargo varlık sorgusu).

## 21. Açık riskler

- **Takma ad başka bir gerçek hesabı yakalayabilir** (S4, kabul). Kart satırı ve Kaldır karşılar; onay ekranı söyler.
- **Yanlış hedef geri alınamaz.** Arama her çifte açık; kalkanlar: siparişsiz T, telefon reddi, yan yana önizleme, onay, denetim.
- **Yeni bilgisayarda sohbetten açılan hayalet satır** ilk itişe kadar görünür. Form yolu kapalı; sohbet yolu WPF işi ister (isteğe bağlı).
- **Gönderilmemiş çevrimdışı düzenleme** R'deki eski damgayı geçebilir; seçilen birimler korunur.
- **Üçüncü üye temsil satırı olabilir** (Q14, kabul).
- **Shopper eski yazımı gösterir** (Q10, kabul).
- **Form gönderimi silinmez;** ayrı hukuk kararı.
- **Kart başlığı değişir** (Q9, kabul; onayda söylenir).
- **Paket T'de, alacak R'de** karışık durumu: gelecekte eşitlikle birleştiren bir okuyucu bozulur. Gerileme testi korur.
