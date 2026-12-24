# Yanlış yazılmış adı düzelt (gerçek birleştirme) — tasarım

Tarih: 2026-12-22 · Durum: sahip kararları S1–S6 bağlayıcı (22.12); kurucu kararları ve kurucu sorularının cevapları "(karar: Claude)" diye işaretli. Dallar: sunucu `fix/yazim-hatasi-duzelt` (bu ağaç), tabanı `fix/birlesik-musteri-grup` @ `0ad161dc` (PR #603, GroupId kişi kapsamı); panel `OrderDeck-Mobile`, yeni dal (okuma `grup-okuma` ağacından yapıldı). Karar notu: `codex-pm/birlesen-musteri/yazim-hatasi-duzelt.md`; bu belge onu bu dalın koduna göre yeniden doğrular ve farklı olduğu yerde onun yerine geçer. Satır numaraları `0ad161dc`'ye göredir. Sunucu yolları `OrderDeck.LicenseServer/` altındadır, panel yolları `apps/panel/src/` altındadır.

Kısaltmalar: **T** = yazım hatalı satır (ör. `@ornekhesap`; formdan gelen telefon, adres, KVKK onayı; çoğunlukla siparişsiz, ama S6'dan beri siparişi ve kargo dosyası olabilir). **R** = gerçek satır (ör. `@ornek_hesap`; siparişler burada, telefon yok).

## 1. Amaç ve neden

21.12'de bir müşteri formda kullanıcı adını alt çizgisiz yazdı. Form satırı T ile sohbet satırı R eşleşmedi, çünkü kimlik anahtarı alt çizgiyi silmez (`Domain/WpfCustomerProjection.cs:73-74`; WPF `OrderDeck.Core/Customers/CustomerIdentity.cs:17-18`).

PR #603 ikisini "tek kişi" okutur ama sorunu bitirmez:
- T telefonlu olduğu için temsil satırıdır (`Services/CustomerSync/PersonScope.cs:127-155`). Para yazımı ona gider (`:89-91`): Bakiye Ekle, iade alacağı, değişim notu, paket çapası.
- Panel listesi ve kartı kişiyi temsil satırının tanıtıcısıyla gösterir (`Controllers/Panel/PanelCustomersController.cs:360`; kart `:614-616`, tanıtıcı `:726`). Görünen ad yanlış yazım olur.
- Shopper'da müşteri doğru adı yazarsa bağ beklemede kalır (R'de telefon yok); yanlış adı yazarsa T'ye bağlanır ve siparişler görünmez (`Controllers/Shopper/ShopperBroadcastersController.cs:239`).
- Olmayan bir hesap her ekranda durmaya devam eder.

Bu iş T'yi R'nin kopyası yapar (`MergedIntoId`). Form verisi R'ye geçer, T her ekrandan kalkar, Shopper bağı R'ye taşınır. Kalıcı bir takma ad kaydı T'nin elle yazılan kaynaklardan (form, Shopper) geri doğmasını engeller. Sohbette görülen eski yazım ise başka bir gerçek hesaptır; takma ad ona hiç uygulanmaz (S5).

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
- Taşınır: siparişler (`:101-111`; `UpdatedAt = now`, `SyncVersion` bilerek artırılmaz `:106-110`), kargo dosyaları (`:113-115`; `UpdatedAt = now`), Shopper bağları, ayrılmışlar dahil (`:117-119`), bakiye hareketleri (`:121-123`), bakiye (R'ye toplanır, T'nin satırı 0 kalır, `:138-172`), IBAN bağları (`:180-212`), eşleşmeler (`:216-222`), ödemeler (`:226-228`), WhatsApp sohbetleri (`:230-232`).
- Taşınmaz: SMS kampanya alıcısı (bilerek, `:28-29`); `ReturnBatch`, `PendingExchange`, `PaymentShipmentStep.CustomerKey`, `PersonBalanceBaseline`, ödeme isteği sahibi ve üyeleri (`Domain/PaymentRequestRecord.cs:56,66`, `Domain/PaymentRequestMember.cs:17`), banka kararı (`Domain/Bank/BankDecisionEvent.cs:59`).
- Taşınmayanların okuyucuları kopyayı çözer: değişim notu (`Services/Returns/ReturnQueries.cs:270-279`, `:297`), iade bildirimi (`Services/Returns/ReturnNotificationJob.cs:316-323`), banka kargo adımı (`Services/Bank/Shipping/PaymentShipmentStepRunner.cs:376,442,448,576,715,1035`; `ShippingStepCandidates.cs:174,248-249`; `ShippingStepDecisionService.cs:330`), kişi bakiye doğrulayıcısı (`Services/CustomerSync/PersonBalanceVerifier.cs:320-326,494-497`). Ödeme isteği ve banka kararı da kopyayı çözen ya da kişiye bakmayan okuyuculardan okunur; tek istisna grupsuz çiftteki açık ödeme isteğidir: saklı kişi anahtarı `c:{T}` R'ye kaymaz (§6).

**Panelde birleştirme yok.** Ne düğme ne uç var (`components/customer/CustomerActions.tsx:55` yalnız bir yorum). Kart kişi kapsamlıdır: herhangi bir üye ya da kopya Id'si aynı kartı açar (`PanelCustomersController.cs:556-566`), hesapları `Identities` ile döner (`:85-93`, `:566-573`). Panel "Bağlı hesaplar"ı salt okunur listeler (`screens/CustomerDetailScreen.tsx:69-82`).

**Panelde T'yi bulacak arama yok.** Genel arama yalnız siparişlerde arar (`Controllers/Panel/PanelSearchController.cs:110-118`); siparişsiz T'yi (form satırının olağan hâli) bulmaz. Projeksiyonda arayan tek yol iade aramasıdır (`ReturnQueries.cs:81-140`). O da İadeler bölümüne bağlıdır, silinmişleri atar ve kişiyi temsil satırına indirger (`:119-131`).

**Panel müşteri iletişim verisi hiç göstermez.** Kargo yanıtı bile yalnız `personAddressDiffers` bayrağı taşır (`Controllers/Panel/PanelShipmentsController.cs:66-69`). `PiiMasker.MaskPhone` son 4 haneyi gösterir (`Services/Observability/PiiMasker.cs:58-73`).

**Müşteri yazma yetkisi.** Panelde müşteri bakiyesi uçları `[PanelAccess(PanelSection.Customers)]` taşır (`Controllers/Panel/PanelCustomerBalanceController.cs`: okuma `:82`, para yazan uçlar `:129,162,196,297`); kart ve liste de öyle (`PanelCustomersController.cs:169,540`). Bölüm biti `PanelSection.Customers = 16` (`Services/Auth/PanelSection.cs:15`), API anahtarı `"customers"`. Panelde karşılığı `can(access, "customers")`, `useSectionOpen("customers")` ve gönderimden hemen önce `assertSectionOpen("customers")` (`auth/access.ts:73,83,99`). İşlemi yapan eleman `User.GetOperatorId()` ile okunur, sahipte null döner (`Services/Auth/TenantClaims.cs:75-80`).

## 3. Sahip kararları (bağlayıcı, 22.12)

- **S1 "2" — gerçek hesap arama kutusuyla seçilir.** Yalnız bağlı hesaplar değil, herhangi bir müşteri. Arama aynı lisans, aynı platform, asıl ve silinmemiş satırlarla sınırlıdır; `CreatedByShopper` satırlar ve T dışarıdadır. T'nin grubu varsa üyeleri en üstte hızlı seçim olarak durur. Her satırda tanıtıcı, görünen ad, sipariş sayısı, son sipariş tarihi ve maskeli telefon görünür. T her zaman eylemin başlatıldığı hesaptır: kartın hesabı ya da gruplu kartta "Bağlı hesaplar"da seçilen hesap.
- **S2 "2" — "Müşteriler" kutusu işaretli her eleman basabilir.** Sunucuda `[PanelAccess(PanelSection.Customers)]`, panelde `can(access, "customers")` (§2). Denetim kaydı işlemi yapanı yazar: sahip Id'si ya da eleman Id'si.
- **S3 "1" — iki telefon farklıysa reddedilir.** İki satırda da telefon dolu ve normalize edilince farklıysa işlem yapılmaz. Metin: "Telefonlar farklı, bunlar farklı kişiler olabilir. Aynı kişiyse masaüstünde Seçilenleri Birleştir ile bağla." Biri boşsa satır kuralı ret vermez.
  - **Satır kuralı bağlayıcıdır, kişi düzeyi yalnız ret ekler** (karar: Claude). Satır kuralı her durumda, gruplardan bağımsız ve istisnasız uygulanır: T satırının ve R satırının telefonu dolu ve normalize edilince farklıysa ret (`phones-differ`). Kişi kuralı bunun üstüne ek ret getirir. T tarafının kümesi: T'nin kişisinin (T'nin grubu, grupsuzsa yalnız T) bütün canlı asıl üyelerinin normalize, boş olmayan telefonları. R tarafının kümesi aynı kuralla R'nin kişisinden. İki küme de boş değilse ve ortak hiçbir telefon yoksa ret: `phones-differ`, metin aynı. Bir küme boşsa kişi kuralı ret eklemez. T ile R zaten aynı gruptaysa iki küme aynıdır; kişi kuralı ret eklemez, yalnız satır kuralı uygulanır. Neden: R'nin grubunda başka telefonlu bir üye varken telefonsuz R üzerinden farklı telefonlu T'nin kişisi sessizce o kişiye katılırdı (§4 ters hedef). Operatöre hiçbir durumda telefon seçtirilmez (§7). Kilit altında yeniden denetlenir (§10). Önizleme grubu değişecek hesapları listeler (§8).
  - **Not:** satır kuralı her zaman uygulanır; kişi kuralı yalnız ret ekler, hiçbir reddi kaldırmaz.
- **S6 "1" — T'nin siparişi ve kargo dosyası olabilir (22.12).** Sipariş ve kargo dosyası için ret kodu yoktur (eski iki ret kodu düştü). Siparişler ve kargo dosyaları R'ye taşınır; `RepointReferencesAsync` bunu zaten yapar (`Services/CustomerSync/CustomerIdentityMerger.cs:101-111`, `:113-115`). Önizleme hesap başına sayıları gösterir: sipariş, kargo dosyası, açık dosyalardaki etiket. T'nin canlı (iptal edilmemiş) siparişi R'ninkinden çoksa kırmızı uyarı çıkar: "Yön ters olabilir, doğru hesabı mı seçtin?" Bu bir **uyarıdır, ret değil**; Birleştir düğmesi durur. Taşımanın sonuçları §7 "Siparişler ve kargo dosyaları (S6)"tadır.
- **S4 "1" — takma ad kalıcıdır.** Kartta "eski yazım: @…" satırı ve yanında "Kaldır" düğmesi durur (aynı yetki). Kaldır yalnız bundan sonra gelen yeni kayıtların bağlanmasını durdurur; düzeltme kaydının gönderim listesindeki formlar (düzeltmede kaydedilenler ve Kaldır'dan önce telefonu R'ninkine eşit gelenler) R'de kalır, form akışı yeniden yazımı ve KVKK 3b kanıtı onlar için sürer (karar: Claude, §9, §13). Birleştirmeyi geri almaz. S5'ten sonra Kaldır seyrek gerekir. Onay ekranı riski tek cümleyle söyler (S5 ile yeni hâli): sohbet hiçbir zaman yönlendirilmez; eski yazımla ve farklı telefonla gelen form ayrı müşteri olur ve uyarı verir.
- **S5 "1" — takma ad yalnız elle yazılan kaynaklarda uygulanır (22.12).** Yazım hatası yalnız elle yazılan kaynaktan gelir: kayıt formu ile Shopper kaydı ve katılması. Sohbet ve yorumdaki kullanıcı adını platform verir; eski yazıma eşit bir sohbet adı gerçekten başka bir hesaptır. Kurallar ("telefon eşit" her yerde §6'daki normalize karşılaştırmadır):
  1. **Sohbet ve yorum kaynakları** (her platformun WPF sohbet alımı, sunucunun Instagram yorum işi, platformun verdiği her kullanıcı adı): takma ad hiç uygulanmaz. Gerçek bir @eski-yazım hesabı olağan yeni müşteri olur.
  2. **Form akışı** (`GET me/form-submissions` yanıtı): platform kullanıcı adı yalnız gönderimin telefonu R'nin telefonuna eşitse R'ninkiyle değiştirilir. Bu, telefonu R'ye geçen T'nin kendi formlarını kapsar. Aksi hâlde değiştirilmez; WPF bugünkü gibi ayrı yeni müşteri açar.
  3. **Farklı telefonlu form:** takma adlı kullanıcı adıyla ve boş olmayan, R'ninkinden farklı telefonla form gelirse takma ad satırına işlenir (zaman ve gönderim Id'si; kişisel veri kopyalanmaz). R'nin panel kartında "eski yazım" satırının yanında "Eski yazımla (@…) başka biri kayıt oldu" uyarısı çıkar.
  4. **Senkron itişinde takma ad yedeği** (anahtarda asıl kayıt yok): yalnız itilen satırın telefonu dolu ve R'nin telefonuna eşitse uygulanır; aksi hâlde olağan yeni asıl kayıt açılır. Id'yle gelen ve zaten kopya olan satırlar Id'ye dayalı kopya yolunda kalır (değişmez).
  5. **Shopper kaydı, katılması, OTP sonrası yeniden bağlama ve geriye dönük bağ eşleştirmesi:** takma ad yalnız R'ye karşı telefon kanıtıyla (`PhoneProves`) bağlar. Anahtarda asıl kayıt varsa (gerçek öbür kişi) önce olağan eşleşme koşar; takma ad yalnız yedektir ve yine telefon kanıtı ister. Takma ad, olağan adaylar telefonla kanıtlanmadığında yedektir; anahtarda asıl kayıt olsa da (KVKK ile silinmiş dahil) sorulur; eşitlikte olağan aday kazanır (karar: Claude, Görev 20 uçtan uca: dar kural sıraya bağlıydı; asıl kişi eski yazımla gerçek başka bir hesap doğunca R'ye hiç bağlanmıyordu). Güvenlidir: bağ yalnız R'nin telefonunu OTP ile kanıtlayan Shopper'a kurulur ve `Shopper.Phone` tekildir; eski yazımın gerçek öbür sahibi R'nin telefonunu kanıtlayamaz. Kural 4'teki itiş yedeği dar kalır, çünkü itilen masaüstü satırının kimliği kendi tanıtıcısıdır (anahtarın asıl kaydı varsa satır ona katılır), Shopper'ın kimliği ise doğrulanmış telefonudur.
  6. **KVKK silme 3b:** takma ad adı kanıt olarak yalnız düzeltme kaydındaki gönderimler (form Id'leri) ya da telefonu R'nin telefonuna eşit gönderimler için eklenir. Yalnız eski yazımı paylaşan başka birinin formları asla eklenmez.
  7. **Kaldır** (S4) kalır; artık seyrek gerekir. Yalnız yeni kaynakların takma adla bağlanmasını durdurur: yeni form gönderimleri (alınışta listeye ekleme ve çakışma işareti), senkron itişi yedeği, Shopper kaydı/katılması/OTP sonrası yeniden bağlama ve geriye dönük bağ eşleştirmesi. Düzeltme kaydının gönderim listesi (kural 2 ve 6) Kaldır'dan etkilenmez (§9, §13). Onay ekranındaki risk cümlesi S4'teki yeni hâlidir.

## 4. Hedefler, hedef dışı, ters hedefler

- **Hedef:**
  - T, R'nin kopyası olur; T her ekrandan kalkar, kart R'nin tanıtıcısıyla görünür.
  - Form verisi (telefon, adres, e-posta, TCKN, ad soyad, izinler) kurallı biçimde R'ye geçer.
  - T'ye yazılmış para, bağ ve referanslar R'de görünür; T'nin siparişleri ve kargo dosyaları R'ye taşınır (S6).
  - Yanlış yazım elle yazılan yollardan yeniden asıl kayıt olarak doğmaz: T'nin kendi formları, telefonu R'ninkine eşit form, telefonla kanıtlanan Shopper bağı, yeni bilgisayarda form oynatma (S5).
  - Eski yazımla gelen sohbet ve farklı telefonlu form ayrı müşteri olur; farklı telefonlu form R'nin kartında uyarı verir (S5).
  - Sunucu ve panel deploy'u gerekir. Masaüstü sürümü de gerekir (0.9.16): Görev 19, farklı anahtarlı kopyada masaüstünün yönlendirmeyi kaybettiğini gösterdi; düzeltmesi SQLite 055'tir (§11).
- **Hedef dışı:**
  - masaüstünde düğme;
  - kimlik anahtarı kuralı değişikliği, bulanık eşleşme, "benzer ad var" önerisi;
  - kargo dosyalarının otomatik birleştirilmesi: T'nin dosyaları R'ye olduğu gibi geçer (§7, S6);
  - siparişlerin kendi `Username`/`DisplayName` alanlarının yeniden yazılması (tarihî kayıt, §7);
  - farklı platformdaki hesapların birleştirilmesi (bu `GroupId`'nin işi);
  - iade ve genel aramanın eski yazımı bulması (T'nin taşınan siparişi varsa genel arama onu sipariş metninden eski yazımla bulur ve R'yi gösterir; yan etkidir, kabul);
  - form gönderiminin (`IntakeFormSubmission`) silinmesi; ayrı hukuk kararı olarak kalır;
  - WPF'te takma ad ya da yönlendirme okuyan her iş (`FindExistingForIntake`, mezar taşı). Eskiden isteğe bağlı 0.9.17+ işiydi; S5 ile düştü (§11).
- **Ters hedef:**
  - para ya da kişisel verinin görünmeyen kopya satırda kalması;
  - farklı iki gerçek kişinin sessizce birleşmesi;
  - eski yazımla gelen gerçek bir hesabın (sohbet ya da farklı telefonlu form) satışının, bağının ya da verisinin R'ye gitmesi (S5);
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
| (404) | Kapatma anahtarı kapalı (yalnız aday arama, önizleme ve uygulama; §17); T ya da R bu kiracının değil, GUID değil ya da sunucuda projeksiyonu yok | Bugünkü panel kuralı (`PanelOffBroadcastSalesController.cs:182-188` deseni) | — (düğme görünmez) |
| (409 `different-license`) | T ve R farklı lisansta | Kiracının birden çok lisansı olabilir | "Hesaplar farklı lisanslarda." |
| `same-account` | T = R | — | "Aynı hesap seçildi." |
| `different-platform` | Platformlar farklı | Farklı platform `GroupId`'nin işi | "Hesaplar farklı platformda. Bağlamak için Seçilenleri Birleştir'i kullan." |
| (200 / 409 `already-merged-elsewhere`) | T zaten kopya | `MergedIntoId = R` ise tekrar sayılır, ilk sonuç döner; başka hedefse 409 | "Bu hesap zaten başka bir hesaba birleştirilmiş." |
| `real-not-canonical` | R kopya | Arama yalnız asıl kayıt döner; arada kopya olduysa bayattır | "Seçilen hesap değişti, yeniden ara." |
| `wrong-purged`, `real-purged` | T ya da R KVKK ile silinmiş | Silinmiş R'ye alan yazılmaz (`CustomerFieldMerge.cs:42`); silinmiş T silinmeyi R'ye yayar (`CustomerIdentityMergeJob.cs:449,525-532`) | "Silinmiş hesapla düzeltme yapılamaz." |
| `wrong-shopper-created`, `real-shopper-created` | `CreatedByShopper` | O satırların kendi devralma yolu var (`LicensesWpfCustomersSyncController.cs:545-603`) | "Bu hesap uygulamadan açılmış, düzeltilemez." |
| `phones-differ` | Satır kuralı (S3, bağlayıcı, her durumda): T satırının ve R satırının telefonu dolu ve normalize edilince farklı. Ek ret, kişi düzeyi (karar: Claude): T'nin kişisinin ve R'nin kişisinin canlı asıl üyelerinden toplanan normalize telefon kümeleri ikisi de dolu ve ortak telefon yok. | Farklı kişi olabilir | S3 metni |
| `alias-exists` | T'nin anahtarında (`LicenseId`, `Platform`, `IdentityKeyOf(T.Username)`) kaldırılmamış takma ad var (karar: Claude, §20) | Takma ad tekil indeksi ikinci satırı almaz (§9). T, eski yazımla sonradan açılmış başka bir asıl kayıttır (S5 kural 1); eski takma adı sessizce kaldırmak öbür kişinin bağlamasını operatöre sormadan keserdi. | "Bu yazım zaten @… hesabına bağlı. Önce o hesabın kartından eski yazımı Kaldır, sonra tekrar dene." |
| `open-payment-request` | T'de açık ödeme isteği (sahip ya da üye) var ve T ile R aynı gruptan değil (karar: Claude, Q4) | Grupsuzda saklı kişi anahtarı `c:T` kalır, R'ninki `c:R` olur (`Services/Sync/PaymentRequests/PaymentPersonKey.cs:46-47`); açık istek bölünürdü. Aynı grupta `g:G` birleştirmeden sonra da aynıdır. Aşağıdaki okuyucu kuralına bakın. | "Bu hesaba açık bir ödeme isteği var. İstek kapanınca ya da iki hesabı önce Seçilenleri Birleştir ile bağlayınca tekrar dene." |
| `person-key-change-open-request` | Grup kuralı (§8) R'nin ya da T'nin grubundaki bir üyenin grubunu değiştiriyor ve o üyenin bugünkü kişi anahtarında açık ödeme isteği var (karar: Claude) | Açık isteğin anahtarı bölünürdü (critic boşluk 3) | "Bu kişinin açık ödeme isteği var. İstek kapanınca tekrar dene." |

**Ret değil, uyarı** (önizlemede, Birleştir düğmesi durur):
- **Yön uyarısı** (S6): T'nin canlı siparişi R'ninkinden çoksa kırmızı kutu: "Yön ters olabilir, doğru hesabı mı seçtin?" ve iki sayı. Canlı sipariş (karar: Claude): `CancelledAt` boş, kargo ücreti değil (`IsShippingFee`), onaysız yedek değil (`IsTentativeBackup`); satırın kendisi ve kopyaları üzerinden sayılır; değer `Side.liveOrderCount`'tur (§16). Eşitlikte uyarı yok.
- **Sohbet siparişi notu** (karar: Claude): T'nin yayın dışı olmayan bir oturumda siparişi varsa (`StreamSession.OffBroadcastDay` boş, `Domain/StreamSession.cs:56`) T'nin adı sohbette platformdan gelmiştir, yani gerçek bir hesaptır. S5 kural 1 gereği o hesabın sonraki sohbet satışları R'ye gitmez, yeni müşteri açar (§9 #1). Sarı not: "@ornekhesap sohbette satış yapmış. Bu gerçek bir hesapsa sonraki sohbet satışları ayrı müşteri açar. İki hesap aynı kişiyse yazım düzeltme yerine Seçilenleri Birleştir'i kullan."

**`customer-not-synced` yok** (karar: Claude). T panel kartından, R sunucu aramasından gelir; ikisinin de projeksiyonu her zaman vardır. Projeksiyonu olmayan GUID mevcut desendeki gibi 404 döner (`PanelOffBroadcastSalesController.cs:186-188`): "sunucuda yok" ile "başka kiracının" ayırt edilmez.

**Ödeme isteği ve banka kararı** (karar: Claude, Q4). `BankDecisionEvents`, `PaymentRequestRecords` ve `PaymentRequestMembers` yeniden yazılmaz; geçmiş olduğu gibi kalır. Kural: `BankDecisionEvent.WpfCustomerId`, `PaymentRequestRecord.OwnerWpfCustomerId` ve `PaymentRequestMember.WpfCustomerId`'nin her okuyucusu kopyayı (`MergedIntoId` zinciri) çözüyorsa ya da kişiyle anahtarlıyorsa izin verilir. Görev 2 her okuyucuyu dosya:satır ile listeler. Kopyayı çözmeyen bir okuyucu çıkarsa aynı görevde küçük bir düzeltme ve testle çözer hâle getirilir. Kurucunun kısa okuması (`0ad161dc`):
- **Banka kararı:** `WpfCustomerId`'yi okuyan yerler şunlar. Ölçüm yalnız dolu mu boş mu diye bakar (`Services/Bank/BankDecisionMetrics.cs:110-120,210`). Saklama işi alanı yaşa göre boşaltır (`Services/Bank/BankDataRetentionJob.cs:165-173`). KVKK silmeleri arama kümesine birleştirilmiş kopyaları katar (`BankSubjectScrub.DecisionEventsOf`, `Services/Bank/BankSubjectScrub.cs:397-403`; çağıranlar `ShopperPurgeService.cs:592-593`, küme `SearchCustomersAsync` `:922` içinde `WithMergedCopiesAsync` ile; `BankSubjectRequestService.cs:378-380,407`). Öneri kuralı hareket + öneri çiftine bakar (`ShopperPurgeService.cs:1050-1066`); T'nin olayları kopya olarak zaten 3d kümesindedir. Öbür okumalar olayı hareket, ödeme, istek ya da adım Id'siyle bulur, müşteriye bakmaz (`BankTransferReader.cs:458,519,686`; `PaymentShipmentSteps.cs:318,382`; `Shipping/ShippingStepDecisionService.cs:819,865`; `Shipping/ShortageTracker.cs:1334`; `BankPaymentDecisionService.cs:1762,1833,1984,2092,2528-2574`). Sonuç: banka kararı grup ne olursa olsun izinlidir; eski `bank-decision-other-person` ret kodu düştü.
- **Ödeme isteği:** sahip karşılaştırması iki tarafı bugünkü asıl kayda çözer (`PaymentPersonResolver.cs:141-149`). Üye araması kopyaları katar (`:117-131`; kullanım `Services/Bank/Expectations/PaymentExpectationReader.cs:763-775`). Beklenti ayrıntısı üyeleri asıl kayda çözer (`PaymentExpectationReader.cs:851`). Görev 2'de ayrıca doğrulanacaklar: `PaymentExpectationReader.cs:472`, `Services/Bank/Expectations/PaymentAllocationWriter.cs:132-140`, `Shipping/ShortageTracker.cs:1177-1190`, `PaymentRequestLeaseService.cs:438,488`, `PaymentRequestRecordService.cs:232`. Saklı kişi anahtarı ise okuyucunun çözemeyeceği bir değerdir. Bu yüzden aynı grup kuralı geçerlidir: aynı grupta `g:G` durur, izin; grupsuz çiftte T'de açık istek varsa ret (`open-payment-request`). Kapanmış istek yalnız geçmiştir, izinlidir.

**İzin verilenler** (önizleme sayar; işin raporu, `CustomerIdentityMergeJob.cs:192-243`, bakiye, hareket, IBAN bağı, eşleşme, ödeme, WhatsApp sohbeti ve bağı sayar ama iade paketi, değişim notu ve banka kargo adımını saymaz): siparişler ve kargo dosyaları (taşınır, S6; `RepointCounts.Orders`/`Shipments`, `CustomerIdentityMerger.cs:81-83`), bakiye ve hareketleri (taşınır), iade paketi ve değişim notu (zincirle çözülür), banka kargo adımı (okuyucular çözer), banka kararı ve kapanmış ödeme isteği (yukarıdaki okuyucu kuralı), IBAN bağı, eşleşme, ödeme, WhatsApp sohbeti, Shopper bağı (taşınır). PR #603'ten sonra T temsil satırı olduğu için bunlar T'de sık görülür.

**"Aynı grup"** `CustomerGroup` kuralıdır: iki `GroupId` boş değil ve ordinal eşit (`OrderDeck.Core/Customers/CustomerGroup.cs:17`; sunucu `PersonMembership.IsGrouped`, `Services/CustomerSync/PersonMembership.cs:21`, ordinal eşitlik `:33`).

**Telefon karşılaştırması:** anahtar sunucu `PhoneNormalizer.NormalizeTr` (`Services/IntakeForm/PhoneNormalizer.cs:11-19`); null ise yalnız rakamlar, baştaki "90" ya da "0" atılarak. Birleşik müşteri tasarımının §9.1 uyarı kuralıyla aynıdır (sabit hat ve yabancı numara da yakalanır).

**Kişinin telefon kümesi** (S3 kişi düzeyi, karar: Claude): grupluysa `PersonMembership.GroupMembersAsync` (`Services/CustomerSync/PersonMembership.cs:25-38`; asıl kayıtlar, kopyalar hariç, telefon alanıyla) üyelerinden silinmemiş olanların telefonları; grupsuzsa yalnız satırın kendi telefonu. Her biri yukarıdaki anahtarla normalize edilir, boşlar atılır. Kopyaların telefonu sayılmaz: `ScrubPersonal` onu zaten boşaltır (`WpfCustomerProjection.cs:183-201`).

## 7. Veri taşıma ve alan kuralları

Çekirdek `MergeGroupAsync`'ten çıkarılan `ApplyMerge(R, [T], options)` olur; R parametredir. Mevcut iş testleri yeşil kalır (B1 görev 1). `CustomerFieldMerge.Apply(R, T)` aşağıdaki birimler **çıkarılarak** çağrılır; çıkarılan birimleri uç kendisi yazar. Operatörün seçtiği değer `StampAt(now, max(damgalar))` ile taze damgalanır (`Services/CustomerSync/CustomerGroupUnion.cs:27-30`); böylece saati ileri bir bilgisayarın damgası da geçilir (B3).

| Birim | Kural | Gerekçe ve kod |
|---|---|---|
| Username, Platform, IdentityKey | R'nin kalır. T'ninki asla yeniden yazılmaz. | §4 ters hedef. |
| DisplayName | R'nin kalır. | Kurala bırakılırsa form adı sohbet adını siler. WPF form eklemesi de yalnız boşu doldurur (`OrderDeck.Core/Storage/Repositories/CustomerRepository.cs:1602-1607`). |
| Notlar | R'nin kalır. T'de dolu not varsa önizleme "kaybolacak" diye gösterir. | Form not yazmaz (`CustomerRepository.cs:1616-1632`); T'deki not ancak masaüstünden elle yazılmıştır. |
| Ad soyad | Biri boşsa dolu olan. İkisi dolu ve farklıysa **operatör seçer; formun (T, daha yeni) değeri önceden seçili** (karar: Claude, Q6). | Form adı damgalar (`CustomerRepository.cs:1355-1363`); damga kuralı zaten T'yi seçerdi, ama seçim açıkça gösterilir. |
| Telefon | Biri boşsa dolu olan. Aynıysa değişmez. İkisi dolu ve farklıysa bu duruma hiç gelinmez: satır kuralı reddeder (S3, §6). Operatör seçimi yoktur. | §6. R'nin sonuçtaki telefonu takma adın telefon kanıtının karşılaştırıldığı değerdir (§9). |
| E-posta, TCKN | Biri boşsa dolu olan. İkisi dolu ve farklıysa operatör seçer; damgası yeni olan önceden seçili. Maskeli gösterilir (§12). | — |
| Adres (adres + ilçe + il, tek birim) | Biri boşsa dolu olan. İkisi farklıysa operatör seçer; R'de daha yeni damgalı adres yoksa T önceden seçili. Panel yalnız il/ilçe ve "adres satırı farklı" işaretini gösterir. | Karar notu §2.3. |
| WhatsApp ve SMS izni | Mevcut kural: damgası en yeni olan kazanır (karar: Claude, Q7). Önizlemede sonucu yazar. | Form "hayır"ı da damgalar (WPF `CustomerRepository.cs:1362`, `:1598-1601`; sunucu alanları `WpfCustomerProjection.cs:110-117`; damga kuralı `CustomerFieldMerge.cs:135-146`). İYS izni telefona bağlıdır, etkilenmez (`Domain/IysConsent.cs:50-51`). |
| Kara liste | Hiç kaybolmaz: sonuç iki satırın VEYA'sıdır, biri listedeyse R listede. Birim bu yolda `Apply`'dan çıkarılır ve uçta açıkça yazılır; değer değişirse damga `StampAt` (karar: Claude). | `FillBlacklist` (`CustomerFieldMerge.cs:206-213`) yalnız iki taraf da damgasızken koşar; damgalı birimde damga kuralı (`:83-90`) T'nin daha yeni "listede değil"ini R'ye yazardı. |
| Alıcı öder | Mevcut damga kuralı. Farklıysa önizlemede yazar. | — |
| `GroupId` | Damga kuralına **bırakılmaz**; §8. | Formun damgası R'yi formun grubuna taşırdı (`CustomerFieldMerge.cs:54-56`). |
| Bakiye | R'ye toplanır, T'nin satırı 0 kalır. Önizleme tutarı gösterir. | `CustomerIdentityMerger.cs:138-172`. |
| T'nin kişisel alanları | `ScrubPersonal`: ad, görünen ad, telefon, e-posta, TCKN, adres, izinler temizlenir; Username, anahtar, not, kara liste, `GroupId` kalır. | `WpfCustomerProjection.cs:183-201`. Kopyanın `GroupId`'si okumalarda etkisizdir (`PersonMembership.cs:29`, `Data/LicenseDbContext.cs:1055`). |
| T'nin eski kopyaları | R'ye düzleştirilir. | Zincir `CustomerIdResolver.MaxHops = 3` içinde kalır (`CustomerIdResolver.cs:20`; B9). |
| Referanslar | `RepointReferencesAsync(T → R)`, siparişler ve kargo dosyaları dahil (S6); taşınmayanlar §2'deki gibi bırakılır (B10). | Gerileme testleri: "paket T'de, alacak hareketi R'de" ve "paket T'de, siparişleri R'de" (§18). |

**Birleştirme sonrası temsil satırı** önizlemede gösterilir: `PersonRepresentativeRule` (`PersonScope.cs:127-155`) "R'nin hedef grubu eksi T" üzerinde, kartın kipinde (kişi ya da satır kapsamı; `CustomerPersonScope:Enabled`) hesaplanır (B13). Grupta telefonlu üçüncü bir üye X varsa temsil satırı X olabilir; bu mevcut kuraldır, kabul (karar: Claude, Q14).

**Kart başlığı değişir** (karar: Claude, Q9). R tek üyeli kalırsa başlık en son siparişin görünen adı ve R'nin tanıtıcısı olur (`PanelCustomersController.cs:610-616`, tanıtıcı `:726`); "Bağlı hesaplar" kaybolur. Onay ekranı bunu söyler. T'nin taşınan siparişleri başlığı belirlemez; aşağıdaki kimlik kuralına bakın.

### Siparişler ve kargo dosyaları (S6)

Hepsi kodla doğrulandı (`0ad161dc`).

- **Sunucuda siparişler.** `Order.CustomerId` R olur, `UpdatedAt = now`. `SyncVersion` artırılmaz (`CustomerIdentityMerger.cs:104-110`), ama EF jetonu olduğu için UPDATE'in WHERE'inde durur (`Domain/Order.cs:95`). Bu yüzden T'nin bir siparişine aynı anda yazan `orders/sync` ya da satış komutu düzeltmenin kaydını eşzamanlılık hatasına düşürür; uç onu 409 `stale` yapar, 500 değil (§10). `ChangeSeq` rowversion'dır ve kendiliğinden ilerler (`Order.cs:142`). Böylece devredilmiş oturumların siparişleri satış akışına yeniden girer (`Services/Sync/SalesChangesFeed.cs:64-70`). Siparişin kendi `Username`'i ve `DisplayName`'i yanlış yazımda kalır (`Order.cs:28-29`); tarihî kayıttır, yeniden yazılmaz.
- **Masaüstleri taşımayı nereden öğrenir.** Satış akışı var olan etikette `CustomerId` yazmaz; yalnız beş birimi ve sürümü yazar (`OrderDeck.Core/Storage/Repositories/SalesFeedRepository.cs:37`, `:384-385`). Etiketin anahtarı `Label.Id`'dir (= `Order.Id`); `CustomerId` yerel bir kolondur. Taşımayı müşteri akışındaki yönlendirme yapar: `ApplyFeedRedirect` → `RekeyCore` → `MoveReferences` yerel `Label`, `GiveawayParticipant`, `Shipment` ve `PaymentJob` satırlarını R'ye geçirir (`CustomerSyncRepository.cs:91-97`, `:257-278`, `:520-541`). Akıştan yeni inen etiketin `CustomerId`'si yönlendirmeden çözülür (`SalesFeedRepository.cs:228-241`). Ödeme akışı süren bilgisayarda yönlendirme ertelenir, akış durmaz (U13, `:269-273`). Hedef yereldeyse bu yol bugünkü masaüstünde de çalışır; hedef yerelde yokken bekletme, kopyanın yerel kimliğinin emekliye ayrılması ve silinmiş asıl kayıtların kaydı 055'li masaüstü sürümünü gerektirir (§11, §17).
- **Düzeltmeden sonra T'nin Id'siyle gelen sipariş.** `orders/sync` eklemesi müşteriyi asıl kayda çözer (`Controllers/Licenses/LicensesSessionsSyncController.cs:713-715`, `:870`); sipariş R'ye yazılır. Kalan geç yazımları süpürme yakalar (§10).
- **Kargo dosyaları.** T'nin bütün dosyaları R'ye **olduğu gibi** geçer; dosya birleştirmesi yoktur (karar: Claude). Siparişlerin `ShipmentId` bağı değişmez (`Order.cs:107`). İkisinin de açık (Pending/Held) dosyası varsa R iki açık dosyayla kalır. Bu bugün de bilinen bir durumdur (U12) ve okuyucular onu taşır:
  - sunucu kargo kararı kişinin bütün açık dosyalarına birlikte uygulanır (`Services/Sync/Commands/ShipmentDecisionCore.cs:8-26`, `:63-77`; çağrı `ShipmentDecisionCommandHandler.cs:129`);
  - masaüstü yeni etiketi en yeni açık dosyaya bağlar, eşik ve karar bütün açık dosyaları tek havuz sayar (`OrderDeck.Core/Storage/Repositories/ShipmentRepository.cs:64-100`; `OrderDeck.Core/Sales/ShipmentService.cs:54-79`);
  - masaüstü müşteri penceresi uyarır: "Bu kişinin 2 açık kargo dosyası var … Bir sonraki kargo kararı hepsine birden uygulanır." (`OrderDeck.App/ViewModels/CustomerDetailViewModel.cs:324-337`; PR #603 ile 0.9.16'da gelir, bu iş ondan sonradır);
  - panel kargo listesi her dosyayı ayrı satır gösterir ve kişinin dosya dökümünü taşır (`Controllers/Panel/PanelShipmentsController.cs:62-65`, `:87-90`).
  
  Operatöre etkisi: kargo ekranında R için iki satır görünür; bir sonraki kargo kararı ikisini birlikte kapatır. Önizleme bunu söyler: "@ornek_hesap'ın 2 açık kargo dosyası olacak; bir sonraki kargo kararı ikisine birden uygulanır." Dosyalarda `UpdatedAt = now` eski `shipments/since` çekişine de girer (`LicensesShipmentsSyncController.cs:637-665`); masaüstü dosya aynası `CustomerId`'ye dokunmaz (`SalesFeedRepository.cs:486-487`).
- **Yayın dışı satışlar.** Günün yayın dışı oturumundaki sıradan siparişlerdir (`Services/Sync/Commands/OffBroadcastSessions.cs:8-19`); müşteriye ayrı bir anahtarla bağlı değildir. Öbür siparişlerle taşınır. Satış hesabı kuralı (`SaleAccountRule`, `PanelOffBroadcastSalesController.cs:241`) sonra kişinin hesabını R'den seçer.
- **İadeler.** `Order.ReturnBatchId` siparişle birlikte gider (`Order.cs:157`). `ReturnBatch.WpfCustomerId` ve `PendingExchange.WpfCustomerId` T'de kalır (`Domain/ReturnBatch.cs:21`, `Domain/PendingExchange.cs:25`); okuyucuları kopya zincirini çözer (§2). Değişim notunun kaynağı sipariş Id'sidir (`PendingExchange.SourceOrderId`, `:22`), etkilenmez. Sonuç "paket T'de, siparişleri R'de" karışık durumudur; gerileme testi korur (§18).
- **Stok.** `StockMovement` ürün ve `OrderId` ile bağlıdır, müşteri alanı yoktur (`Domain/StockMovement.cs:47-81`). `SyncVersion` artmadığı için defter yazıcısı tetiklenmez. Etkilenmez.
- **KVKK.** R silinirse `ScrubOrderTextOnPurge` taşınan siparişlerin metnini de boşaltır (`ShopperPurgeService.cs:434-448`); aynı kişi sayıldığı için doğrudur.

**Kimlik kuralı: taşınan sipariş tanıtıcıyı belirlemez** (karar: Claude). Tek hesaplı siparişli kişi liste satırında ve kartta kimliğini **en son güncellenen** siparişten okur (liste `PanelCustomersController.cs:414-422`, `LoadLatestIdentitiesAsync` `:433-447`; kart `:607-616`); genel arama da öyle (`Controllers/Panel/PanelSearchController.cs:110-118`). Taşıma T'nin siparişlerine `UpdatedAt = now` yazdığı için, kural olmasa R'nin kartı ve liste satırı "@ornekhesap" gösterirdi; T'nin siparişleri gerçekten daha yeniyse taşımasız da gösterirdi. Kural: okunan siparişin (platform, `IdentityKeyOf(Username)`) çifti bu kişinin asıl kaydına hedeflenen bir takma ada (kaldırılmış olsa da) eşitse, tanıtıcı ve görünen ad asıl kaydın projeksiyonundan alınır. Takma adın güncel hedefi KVKK ile silinmişse kimlik (hedefin platformu, `CustomerIdentity.PurgedText`, null) olur: ne hedefin saklı kullanıcı adı ne siparişteki eski yazım taşınır. Başka hiçbir durumda bugünkü davranış değişmez. Takma ad yoksa (düzeltme hiç yapılmadıysa) kural hiç devreye girmez.

## 8. Grup kuralı

`GroupId` açıkça yazılır, damga kuralına bırakılmaz (B6, critic boşluk 3). Formun açtığı T'nin her zaman `GroupId`'si vardır: grup yoksa yedek değer `formId`'dir (`CustomerRepository.cs:1420-1450`) ve form her zaman damgalar.

Hedef grup:
1. R'nin grubu varsa R'nin grubu.
2. Yoksa, T'nin grubunda T dışında canlı bir asıl üye varsa T'nin grubu (form aynı anda IG ve YouTube satırı açabilir).
3. Yoksa grup yok: R grupsuz kalır.

Uygulama:
- Hedef grup uçta yukarıdaki kuralla hesaplanır ve açıkça verilir. `UnionGroupsAsync` (`CustomerIdentityMergeJob.cs:575-605`) burada **çağrılmaz** (karar: Claude). Hedefi kendisi seçer ("asıl kaydın önceki grubu, yoksa kopyaların ordinal en küçük grubu", `:579-582`) ve 3. durumda R'yi T'nin grubuna yazardı (`:596-598`).
- Hedef var: R'nin `GroupId`'si hedef olur. T'nin grubu hedeften farklıysa T'nin grubundaki öbür canlı üyeler hedefe taşınır. Yardımcılar doğrudan kullanılır: `CustomerGroupUnion.LoadGroupRowsAsync`, `MoveToGroup`, `PropagateBlacklist` (`CustomerGroupUnion.cs:45,63,87-105`). Damga `StampAt`'tir; kara liste grup boyunca yayılır.
- Hedef yok (3. durum): R grupsuz kalır, ama R'nin `GroupIdChangedAt`'i yine `StampAt(now, max(damgalar))` ile taze damgalanır (değer null). Neden: bilgisayar yönlendirmede kopyanın yerel satırını asıl kayda birim kuralıyla katar (`RekeyCore`). T'nin damgalı numarası yerelde kazanır ve R'yi T'nin grubuna geri gönderirdi (aynı gerekçe `CustomerIdentityMergeJob.cs:591-595` yorumunda).
- Önizleme grubu değişecek her hesabı tanıtıcısıyla listeler: "@ornek_yt hesabı da bu kişiye katılır."
- Yazım izlenen varlıklar üzerinde ve `SaveChanges` ile yapılır; `ExecuteUpdate` ya da ham SQL yasak (`OrderDeck.LicenseServer.Tests/Services/CustomerSync/GroupIdWriteConventionTests.cs`). Böylece `PersonGroupSaveHook` R'nin yeni grubunu bellekten görür (`Services/CustomerSync/PersonGroupSaveHook.cs:166-176`) ve bakiye belirteçlerini ilerletir.
- T kopya olunca grubun üyeliğinden düşer (`PersonMembership.cs:29`). Kanca T için "ayrılma" kaydeder ama hedef aynı grupsa taşıma yapmaz (`PersonGroupSaveHook.cs:91-93,126`).
- R'nin ya da taşınan bir üyenin kişi anahtarı değişecekse ve o anahtarda açık ödeme isteği varsa ret: `person-key-change-open-request` (§6).

Sonradan gelen grup yazımları için §11'deki "takma ad ve T itişinde `GroupId` yok sayılır" kuralı geçerlidir.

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
| `ConflictSeenAt?`, `ConflictSubmissionId?` | Eski yazımla, farklı telefonla gelen son form (S5 kural 3). Yalnız zaman ve gönderim Id'si; telefon ya da ad kopyalanmaz. |

Tekil indeks `(LicenseId, Platform, IdentityKey)`, `RemovedAt IS NULL` süzgeçli. Göç eklemelidir (genişlet). Aynı anahtarda kaldırılmamış takma ad varken ikinci düzeltme önizlemede ve kilit altında `alias-exists` ile reddedilir (§6; karar: Claude). Yine de indekse çarpan yarış 409 `not-eligible` + `alias-exists`'e çevrilir, 500 dönmez.

**Telefon kanıtı** (S5): her yerde §6'daki normalize karşılaştırma, R'nin **güncel** telefonuna karşı. R'nin telefonu boşsa hiçbir telefon eşit sayılmaz. Shopper yollarında kural `PhoneProves`'tur (`Services/ShopperLinking/WpfCustomerLinkMatcher.cs:56-63`): Shopper telefonu OTP ile doğrulanmış olmalı, karşılaştırma `Services/Auth/PhoneNormalizer.TryNormalize` ile yapılır. Yeni Shopper kaydında telefon henüz doğrulanmamıştır (`ShopperAuthController.cs:191-208`; doğrulama `:496-497`), yani yeni Shopper'ın kayıt anında kanıt hiç tutmaz.

**Bakan yerler.** #1–#5 ve #7 yalnız kaldırılmamış (`RemovedAt IS NULL`) takma adları okur; Kaldır yeni kaynakların bağlanmasını burada durdurur. #6 ve #8 takma ad satırının `RemovedAt`'ine bakmaz, düzeltme kaydı ve gönderim listesi üzerinden okur (karar: Claude): listedeki formlar aynı kişinindir, Kaldır'dan sonra da R'de kalır (§13). #9'daki §7 kimlik kuralı da kaldırılmış takma adı sayar.

| # | Yer | Davranış |
|---|---|---|
| 1 | Müşteri senkron itişi, asıl kayıt anahtar araması (`LicensesWpfCustomersSyncController.cs:511-518`) | Anahtarda asıl kayıt yoksa takma ada bakar. Takma ad yalnız itilen satırın telefonu dolu ve R'ninkine eşitse uygulanır: yeni satır `AddCanonical`'a (`:729`, tanım `:769-780`) değil, mevcut kopya yoluna (`:694-727`) gider (kopya + alan birleştirme + yönlendirme). Aksi hâlde olağan yeni asıl kayıt. İtiş satırın kaynağını (sohbet ya da form) bilmez; sohbetten açılan satır telefonsuz geldiği için yeni asıl kayıt olur (S5 kural 1, 4). Tek istisna: operatör ilk itişten önce (çevrimdışı) o satıra R'nin telefonunu elle yazdıysa satır R'ye bağlanır; aynı telefon aynı kişi sayılır (kabul, karar: Claude, doğrulamada). Id'yle gelen ve zaten kopya olan satırlar Id yolunda kalır. `GroupId` birimi yok sayılır (§11). |
| 2 | Senkronun geriye dönük bağ eşleştirmesi (`:402-442`, anahtar `:428-431`) | Önce olağan eşleşme (partideki asıl kayıtlar). Yukarıda bağlanmayan bekleyen bağın anahtarı partideki bir asıl kayda (R) hedeflenen etkin takma adsa R yedek adaydır, anahtarda asıl kayıt olsa da (KVKK ile silinmiş ya da aynı partide itilmiş dahil): bağın kendi anahtarının canlı asıl kayıtlarından biri (bu partide olmasa da) bağı `PhoneProves` ile kanıtlıyorsa bağ R'ye kurulmaz, o kayda da bu yolda bağlanmaz (olağan eşleşmenin alanı, eşitlikte olağan aday kazanır); yoksa bağ yalnız R'ye karşı `PhoneProves` tutarsa kurulur (S5 kural 5; karar: Claude, Görev 20). Okuma bütçesi: takma adsız lisansta yalnız tek parametreli EXISTS; sonra takma ad hedefleri; eşleşen anahtar varsa o anahtarların canlı asıl kayıtları telefonlarıyla tek sorguda. |
| 3 | Shopper kaydı (`Controllers/Shopper/ShopperAuthController.cs:253-310`; adaylar `:256-262`, geçici satır `:294-310`) | Olağan aday araması önce. Takma ada her zaman bakar, eski yazımla asıl kayıt (KVKK ile silinmiş dahil) olsa da: R olağan adayların ardına yedek aday olarak eklenir (listede yoksa), bağ yalnız `PhoneProves` ile; olağan aday kanıtlanırsa o kazanır (S5 kural 5; karar: Claude, Görev 20). Yeni `CreatedByShopper` satır yalnız olağan aday hiç yokken ve takma ad isabeti de yokken açılır (bugünkü gibi). Takma ad isabeti varken kanıt tutmazsa **geçici satır açılmaz, bağ beklemede kalır** (R aday sayılır; bugünkü "aday varken kanıt yoksa satır açılmaz" kuralı, `:283-288`) (karar: Claude, doğrulamada). Neden: yeni Shopper'ın telefonu kayıtta doğrulanmamıştır, kanıt orada hiç tutmaz. Bugünkü yola düşseydi asıl kişi (T'nin sahibi) yanlış yazımla yeni bir geçici asıl kayıt açar, bağ ona kurulur; OTP sonrası #5 bekleyen bağa baktığı için bağ R'ye hiç geçmez, siparişler görünmez ve T panelde geri doğardı. Beklemedeki bağ OTP'de (#5) ya da R'nin itişinde (#2) R'ye kanıtla bağlanır. |
| 4 | Shopper katılması (`ShopperBroadcastersController.cs:75`, adaylar `:114-120`, geçici satır `:146-161`) | Aynı (takma ad her zaman yedek, olağan aday kanıtlanırsa o kazanır; isabet varken kanıt tutmazsa geçici satır yok, bağ beklemede). |
| 5 | OTP sonrası yeniden bağlama (`ShopperAuthController.ResolvePendingLinksAsync`, takma ad yedeği `AliasCandidateAsync`; çağıranlar `ConfirmPhoneVerification` ve `ResetPassword`), parola sıfırlaması dahil | `IdentityKeyOf(link.Username)` ile olağan adaylar (silinmişler hariç) önce; takma adın hedefi R (silinmişse değil) her zaman ardına eklenir, anahtarda asıl kayıt (KVKK ile silinmiş dahil) olsa da. Telefon doğrulanınca olağan aday kanıtlanmazsa ve R'yi kanıtlarsa R'ye otomatik bağlanır (karar: Claude, Q11; S5 kural 5, Görev 20). Geçici satır açmaz. |
| 6 | Form akışı yanıtı (`GET api/v1/me/form-submissions`, `Controllers/IntakeFormController.cs:91-101`; `Services/IntakeForm/IntakeFormService.cs:250`) | Yalnız yanıtta değişir. Listedeki gönderimin platform kullanıcı adı (ve aynı adı taşıyorsa eski `Username` alanı, `Domain/IntakeFormSubmission.cs:13-16`) R'nin güncel adıyla değiştirilir. Koşul: gönderim düzeltme kaydının gönderim listesinde. Okuma düzeltme kaydı üzerinden birleşir (`CustomerUsernameFixSubmissions` → `CustomerUsernameFixRecords.RealCustomerId`, kopya zinciriyle güncel asıl kayda çözülür); takma ad satırı `RemovedAt IS NULL` ile süzülmez. Kaldır'dan sonra da listedeki gönderimler yeniden yazılır; yoksa yeni bilgisayarda T geri doğar, R silinmişse verisi yeniden açılırdı (§13). Liste iki yerden dolar: düzeltme anında T'nin kendi formları (§13) ve sonradan alınan, telefonu **alınış anında** R'ninkine eşit formlar (#7; S5 kural 2). Telefon karşılaştırması akış okumasında (`GET`) yeniden yapılmaz (karar: Claude, doğrulamada). Neden: okuma anında R'nin güncel telefonuna bakılsaydı, R'nin telefonu sonradan değişince aynı form eski bilgisayarlarda R'ye, yeni bilgisayarın oynatmasında ayrı bir yanlış yazımlı müşteriye giderdi; o satır itişte de telefon tutmadığı için yeni asıl kayıt olurdu (T asıl kişi için geri doğardı). Gönderim listesi R'nin telefonu KVKK ile boşaltıldıktan sonra da yeniden yazımı sürdürür (karar: Claude, §13). Öbür gönderimler değişmez; WPF onlardan ayrı müşteri açar. Kayıtlı gönderim hiç değişmez (KVKK kanıtı). Yeni bilgisayar formu oynatınca `FindExistingForIntake` (`CustomerRepository.cs:1704-1740`) R'yi bulur; R'nin mezar taşı eşleşir (critic boşluk 4, B8). |
| 7 | Form gönderimi alınırken (`IntakeFormService.SaveSubmissionAsync`, `:159`) | Takma adın platformunun alanı kaldırılmamış bir takma ada eşleşirse: telefon R'ninkine eşitse gönderim aynı işlemde düzeltme kaydının gönderim listesine eklenir (#6; karar: Claude, doğrulamada); telefon dolu ama R'ninkinden farklıysa aynı işlemde takma ada `ConflictSeenAt` + `ConflictSubmissionId` yazılır (S5 kural 3); telefon boşsa ikisi de yazılmaz. Düzeltme anında da var olan gönderimler aynı kuralla taranır (§10 adım 6). Akış okuması (`GET`) yazmaz (karar: Claude). Kaldır'dan sonra alınan gönderim ne listeye eklenir ne çakışma işareti alır; ayrı müşteri olur. |
| 8 | KVKK silme 3b anahtarları (`Services/Shoppers/ShopperPurgeService.cs:422`, `:519-536`) ve kendi anahtarlar kümesi (`:929-952`) | R silinirken takma ad adı kanıt olarak yalnız düzeltme kaydındaki gönderimler ve telefonu R'ninkine eşit gönderimler için eklenir (S5 kural 6). Eski yazımı paylaşan başka birinin gönderimi eklenmez. Kanıt düzeltme kaydı üzerinden okunur: R'ye (kopya zinciriyle) çözülen `CustomerUsernameFixRecords` satırları, eski anahtar `WrongCustomerId` satırından (kopya Username'i ve anahtarı korur), `At` ve gönderim listesi. Takma ad satırı `RemovedAt IS NULL` ile süzülmez; Kaldır'dan sonra da R'nin silinmesi listedeki formların kanıtını kapsar (karar: Claude, §13). Not (doğrulama): 3b form gönderimlerine değil, banka eşleşmelerinin kanıtındaki `username={anahtar}` işaretlerine bakar (`ShopperPurgeService.cs:519-536`; işaretleri `PaymentMatcher.cs:233-236` havale açıklamasında adı geçen müşteri adayından yazar). Gönderim Id'siyle süzülecek bir alan yoktur. Uygulanabilir eşdeğeri (karar: Claude, doğrulamada): takma ad işareti yalnız `CreatedAt`'i düzeltme kaydının `At`'inden önce olan eşleşmelere uygulanır. O ana kadar anahtar yalnız T'deydi (T'nin kişisi, R'ye birleşti); sonra eşleştirici kopyaları aday almaz (`PaymentMatcher.cs:421-426`, varsayılan süzgeç), aynı anahtarlı yeni işaret ancak eski yazımlı başka bir asıl kayıttan, yani başka kişiden gelir. Kurucu görev 5'te kesinleştirir (§20). |
| 9 | Panel kartı | "eski yazım" satırları, çakışma uyarısı ve Kaldır (§15); kapatma anahtarından bağımsız. Taşınan siparişlerin tanıtıcıyı belirlememesi de buradan okunur (§7 kimlik kuralı). |
| 10 | `identity-key-repair` (`IdentityKeyRepairJob.cs:148-177`) | Anahtar kuralı değişirse takma adın `IdentityKey`'i de aynı işle yeniden hesaplanır (karar: Claude). |

**Takma ada hiç bakmayanlar** (S5 kural 1): WPF sohbet alımı (bütün platformlar) ve sunucunun Instagram yorum işi (`Services/Instagram/InstagramLiveCommentJob.cs:84,105`; form davet DM'i, bağlantıyı yalnız kullanıcı adıyla üretir, `from.id` yalnız bekleme anahtarındadır `:101`). Eski yazımla yorum yapan gerçek hesap davetle form doldurursa kendi telefonuyla gelir; 6. ve 7. satırlara göre ayrı müşteri olur ve uyarı verir.

Kimliğe göre gelen yollar takma ada bakmaz, çünkü Id zaten kopyadır: satış (`LicensesSalesController.cs:683-686`), kargo (`LicensesShipmentsSyncController.cs:198,381`), oturum (`LicensesSessionsSyncController.cs:713`).

**Kapatma anahtarı takma adı kapatmaz** (karar: Claude). Anahtar yalnız aday aramayı, önizlemeyi ve uygulamayı kapatır (§16 uç 1–3). Şunlar anahtardan bağımsız her zaman çalışır: takma ad bakışı (bu tablonun bütün satırları), kartın "eski yazım" satırı ve çakışma uyarısı, Kaldır (`DELETE`, §16 uç 4) ve §7 kimlik kuralı. Bakış kapansaydı T'nin formu yeni bilgisayarda T'yi yeniden doğururdu. Kart ve Kaldır kapansaydı anahtar kapalıyken var olan takma adlar görünmez ve kaldırılamaz olurdu; geri dönüşte (§17) operatörün tek aracı tam da odur.

**Kalan risk (S4, S5 ile daraldı):** Müşteri kimliği platform + kullanıcı adı anahtarıdır (`Domain/WpfCustomerProjection.cs:73-74`); hesabın kalıcı platform kimliği tutulmaz. S5 ile sohbet hiç yönlendirilmez ve farklı telefonlu form ayrı müşteri olur. Kalan tek dar pencere: düzeltmeden önce yerel T'si olan ve yönlendirmeyi henüz çekmemiş bir bilgisayarda, gerçek @eski-yazım hesabının sohbet satışı yerel T'ye yazılır. Bu satış Id'yle gelir ve R'ye düşer (Id yolu, kural 4). Pencere o bilgisayarın ilk çekişine kadardır. S6'dan önce "T siparişsiz" ön koşulu o hesabın o ana dek satış yapmadığını gösteriyordu; S6 ile bu kanıt yok. T'nin sohbet siparişi varsa operatör onları bilerek R'ye taşır ve önizleme sohbet siparişi notunu gösterir (§6). Pencere yine ilk çekişle sınırlıdır. Kabul (karar: Claude).

**Kopya anahtarı farklıdır.** T, anahtarı asıl kaydınkinden farklı ilk kopyadır. Kod ve yorumlar ikisinin eşit olduğunu varsayıyor: `LicenseDbContext.cs:1029-1031,1044-1046`, `CustomerIdentityIndex.cs:18-21`, `ShopperPurgeService.cs:909-915`, WPF `ReadHolders` (`CustomerSyncRepository.cs:494-503`). Kurucu bunları tek tek denetler (§17).

## 10. Eşzamanlılık

Projeksiyonun tek eşzamanlılık belirteci bugün `PurgedAt`'tir (`LicenseDbContext.cs:1024`); `ChangeSeq` belirteç değil (`:262-275`). Senkron itişi satırları kilitsiz okur (`LicensesWpfCustomersSyncController.cs:491-493,511-518`) ve prod'da RCSI açık (`Data/ReadCommittedLock.cs:9-12`). Yalnız birleştirme tarafını kilitlemek yetmez.

**Kilit taneciği: müşteri başına** (karar: Claude, kurucu sorusu 1). Lisans düzeyinde kilit yoktur. Kaynak `customer-sync:{licenseId:N}:{customerId:N}`, yeni `SalesCommandLock.CustomerResource` ile. `sp_getapplock` iki kipi zaten taşıyor (`Services/Sync/Commands/SalesCommandLock.cs:32-36,126-133`, `SharedMode`/`ExclusiveMode`). Bu kilit GroupId işinin açık maddesi olan `PersonGroupSaveHook`'un numara başına kalıcı hakeminin (`PersonGroupSaveHook.cs:52-54`, "sahip kararı, §10 açık kalanlar") yerine geçmez ve onu kurmaz. O ayrı, açık bir iştir; bu belge onu verilmiş saymaz.

Uygulama ucu tek işlemde, şu sırayla:
1. Düzeltmenin **yazacağı ya da telefonuna dayandığı her satırın** müşteri kilidi **özel** kipte, Id sırasıyla: T, R, §8'de grubu taşınacak ya da kara listesi yayılacak her üye ve S3'ün kişi düzeyi denetiminin telefonunu okuduğu iki kişinin bütün canlı asıl üyeleri (karar: Claude, doğrulamada; üyeler kümesi kişi düzeyi için genişletildi). Yalnız T ve R kilitlenseydi, taşınan bir üyeyi aynı anda güncelleyen itiş onun `GroupId`'sini ya da kara listesini sessizce ezebilirdi (o birimlerde eşzamanlılık belirteci yok). Yalnız okunan üye paylaşımlı kipte kilitlenseydi, itiş de paylaşımlı aldığı için birbirini beklemezlerdi ve telefon denetimden sonra değişebilirdi; bu yüzden özel kip. Küme küçüktür (iki kişinin üyeleri). Üye kümesi kilitten önce okunur, kilitten sonra 3. adımda yeniden okunur; küme değiştiyse 409 `stale`. Zaman aşımı kısa (öneri 2 sn); dolarsa 409 `busy`: "Bu müşteri şu an eşitleniyor, birkaç saniye sonra tekrar dene." `SalesCommandLock.AcquireAsync` zaman aşımında `SalesCommandRejection` (409 `stale`) atar (`SalesCommandLock.cs:125`); uç onu `busy`'ye çevirir. Yeniden deneme güvenlidir (istek tekrarı aşağıda).
2. `AcquireShipmentsAsync([T, R])`, sıralı. Kişi kapsamlı komutlar (iade, `attach-shipment`, `shipment-decision`, iptal) T'yi içeren kişide T'nin kilidini aldığı için serileşir; arada kalanlar `stale` döner (`ReturnService.cs:218-232`, `AttachShipmentCommandHandler.cs:130-136`).
3. T ve R `WithHoldLock` ile yeniden okunur (`WITH (HOLDLOCK)`, `Data/ReadCommittedLock.cs:54-55,68`). 1. adımdaki özel kilit bu iki satırı güncelleyen her itişi zaten serileştirdiği için bu yeterlidir; yeni bir `UPDLOCK` yardımcısı eklenmez (karar: Claude). `ChangeSeq`'ler `wrongVersion`/`realVersion` ile karşılaştırılır; farklıysa 409 `stale`. Ön koşullar yeniden denetlenir: kişi düzeyi telefon kümeleri (`PersonMembership.GroupMembersAsync(..., hold: true)`, `PersonMembership.cs:25-38`) ve `alias-exists` dahil.
4. `MergedIntoId` eşzamanlılık belirteci olur. Birleştirmeden önce T'yi asıl kayıt diye yüklemiş bir itiş 0 satır günceller. Mevcut tek yeniden deneme taze okur ve kopya yoluna girer (`LicensesWpfCustomersSyncController.cs:306-321`). T tarafındaki yarış böyle kapanır (critic boşluk 6).
5. **Önce R, sonra T yazılır** (iki `SaveChanges`, aynı işlem). T'nin `ChangeSeq`'i R'ninkinden büyük olur; her bilgisayar R'yi T'nin yönlendirmesinden önce alır ve `ApplyFeedRedirect` hiçbir zaman "hedef yok" diye yok saymaz (`CustomerSyncRepository.cs:264-269`). Eski WPF görevi bununla düşer (B7). R ikinci kayıtta da izlenir; kanca R'nin yeni grubunu görür.
6. Referans taşıma (siparişler ve kargo dosyaları dahil, S6), takma ad satırı (var olan farklı telefonlu gönderimlerin çakışma işaretiyle, §9 #7), kalıcı kayıt (T'nin gönderim listesiyle, §13) ve denetim satırı aynı işlemde yazılır. T'nin bir siparişine (`SyncVersion` jetonu) ya da dosyasına (`Version` jetonu) aynı anda yazan `orders/sync`, `shipments/sync` ya da satış komutu kaydı `DbUpdateConcurrencyException`'a düşürür; işlem geri alınır, uç 409 `stale` döner (karar: Claude). Kişi kapsamlı satış komutları 2. adımdaki kargo kilidiyle zaten serileşir; bu yalnız kilit almayan push yollarının yarışıdır.

**Senkron itişi** (görev 4):
- Var olan asıl kayıtları **güncelleyen** parti, güncellediği her satırın müşteri kilidini **paylaşımlı** kipte, Id sırasıyla alır. Kilit, itişin o parti için açtığı işlemin içinde alınır. Bugün itiş açık işlemi yalnız kanıt kaybı olan partide açar (`LicensesWpfCustomersSyncController.cs:296-303,753-759`); güncelleme içeren parti için de açık işlem açılır. Yalnız ekleyen parti kilit almaz.
- **Kilit, yazılacak satırlar okunmadan önce tutulmalıdır** (karar: Claude, doğrulamada). Bugün parti satırları `ApplyBatchAsync` içinde kilitsiz okur, birim kurallarını bellekte uygular ve sonra kaydeder (`:294-297`, okumalar `:491-532`). Kilit yalnız `SaveChanges`'ten hemen önce alınsaydı, düzeltme R'yi kilit öncesi okuma ile kayıt arasında yazdığında itiş bayat R'ye göre karar verip düzeltmenin seçtiği birimleri ezerdi (R'de `ChangeSeq` belirteç değil, kayıp güncelleme). Biçim: güncellenecek Id'ler ilk geçişte bulunur, kilitler alınır, izleyici temizlenir ve parti kilit altında taze okumayla yeniden uygulanır; ikinci geçişte kilitsiz bir Id çıkarsa kilit genişletilir ya da parti `SyncConflict` döner. Kesin biçim görev 4'te; §18'deki "R'de kayıp güncelleme yok" testi bu sırayı sınar.
- Paylaşımlı kipler birbirini beklemez: iki bilgisayarın itişi birbirine takılmaz. Yalnız düzeltmeyle aynı satırı güncelleyen itiş bekler. Kilitler tek komut gönderiminde, sıralı `sp_getapplock` çağrılarıyla toplu alınabilir.
- Kilit zaman aşımında itiş mevcut çakışma yanıtını döner (`SyncConflict`, `:313-321`); `AcquireAsync`'in attığı `SalesCommandRejection` yakalanıp ona çevrilir, bugünkü yeniden deneme kolları onu tanımaz. Bilgisayar sonraki turda yeniden gönderir.
- Ekleme yolu: kilitsiz ekleme T'nin anahtarıyla, T daha asıl kayıtken yeni satır açmaya kalkarsa tekil indekse çarpar. Mevcut yeniden deneme (`CustomerIdentityIndex.IsViolation`, `:323`) taze okur. T artık kopyaysa takma ad yedeği §9 #1 kuralıyla (telefon şartı) koşar.

**Kabul ölçütü (ölçülebilir):** Testcontainers takımında 500 satırlık güncelleme partisi paylaşımlı kilitli ve kilitsiz koşulur (10 koşu, ortanca). Kilitli koşunun ortancası en çok 250 ms ve en çok %20 artabilir (karar: Claude). Aşılırsa görev 4 durur ve sahibe sorulur.

**Geç yazım süpürmesi** (critic boşluk 2, B5): panel `manual-adjustment` hiç uygulama kilidi almaz (`PanelCustomerBalanceController.cs:195-240,659-722`). T'yi commit'ten hemen önce çözen bir yazıcı parayı kopyaya bırakabilir.
- `ApplyTransactionAsync` eşzamanlılık yeniden denemesinde asıl kaydı yeniden çözecek şekilde değiştirilir (görev 4). Bugün yeniden deneme (`:713-721`) yalnız çakışan girdileri tazeler ve deltayı aynı Id'ye yeniden uygular; asıl kaydı yeniden çözmez. T'de bakiye satırı yoksa yeni satır eklenir ve yeniden deneme hiç olmaz (`:684-699`); o hâli yalnız süpürme yakalar.
- Commit'ten sonra `RepointReferencesAsync(T → R)` bir kez hemen, bir kez de gecikmeli Hangfire işiyle yeniden koşar (gecikme 5 dk, karar: Claude). İkisi de tekrarlanabilir.

**İstek tekrarı:** `requestId` ile. Aynı istek ya da `T.MergedIntoId == R` ise ilk sonuç 200 döner. Panel isteği `saleIntent` deseninde saklar (`api/saleIntent.ts`), cevap kaybolursa aynı gövdeyle yeniden dener.

**Takma ad tekilliği:** iki eşzamanlı düzeltme aynı anahtara takma ad yazamaz. Aynı T'yi isteyen ikincisi 1. adımda T'nin özel kilidinde bekler, sonra `already-merged-elsewhere` alır; tekil indeks son güvencedir.

## 11. Senkron ve çok bilgisayar

- **Yakınsama, hedef yereldeyse 0.9.15'te de çalışıyor.** Akış kopyayı yönlendirme olarak gönderir (`LicensesWpfCustomersPullController.cs:158-175,248-249`). WPF `ApplyFeedRedirect` → `RekeyCore` ile etiketleri, çekilişleri, kargoları ve ödeme işlerini R'ye taşır, yerel T'yi siler, kalıcı `CustomerRedirect` yazar (`CustomerSyncRepository.cs:257-278,440-452,471-479`).
- **Hedef henüz yerelde değilse 0.9.15 yönlendirmeyi kaybeder** (Görev 19'un bulgusu). Yazım düzeltmede T'nin anahtarı R'ninkinden farklıdır, bu yüzden "kimlik sahibi" yedeği işlemez. Sonuç: T o bilgisayarda öksüz kalır ve R'nin KVKK silmesi T'ye ulaşmaz.
  - Düzeltme masaüstündedir (T19W, SQLite 055): hedefi gelmemiş yönlendirme bekletilir ve hedef inince aynı işlemde uygulanır. Silme kararı da yönlendirmeyi izler.
  - Bütün dal düzeltmesi bunu tamamlar:
    - Bekleyen kopya başka bir asıl kaydın kimlik sahibi sayılmaz.
    - Silinmiş asıl kayıt yerelde hatırlanır.
    - 055'li ilk açılışta müşteri akışı bir kez baştan okunur. Böylece eski sürümün geçtiği yönlendirmeler ve "@" ikizi birleştirmesinin eski öksüzleri de toparlanır. Kabul edilen sınır (w10 kararı, Claude): göç imleci SQL'de sıfırladığı için yükseltmeden sonraki ilk tur sunucunun `CursorReset`'ini (gönderimi de geri saran tek otomatik yol) göremez; sunucu veritabanı yedekten döndüyse, geri yüklenen sunucuya eski sürümle hiç bağlanmamış ve 055'li sürüme geçtikten sonra sunucuyla ilk teması geri yüklenen sunucuyla olan bilgisayar (geri yüklemede kapalı olan da, sunucuya ulaşamadan indirilmiş güncellemeyle yeniden başlayan da) sunucunun kaybettiği satırları kendiliğinden yeniden göndermez (olasılık çok düşük; geri yüklemede her masaüstünde "Müşteri senkronunu baştan al…", deploy/README.md "Geri yükleme").
  - Bu yüzden **masaüstü sürümü gerekir** ve anahtar ancak bütün bilgisayarlar o sürüme geçince açılır (§17).
- **T'nin taşınan siparişleri ve kargo dosyaları** (S6): satış akışı onları yeniden verir ama var olan etiketin `CustomerId`'sini yazmaz; yerel etiketleri ve dosyaları R'ye müşteri yönlendirmesinin `RekeyCore`'u taşır (§7 "Siparişler ve kargo dosyaları"). İki akışın sırası önemsizdir: yönlendirme önce gelirse yeni inen etiket R'ye çözülür, sonra gelirse yerel T'nin etiketlerini taşır. Yerel etiketlerde eski yazım tarihî olarak kalır.
- **Çevrimdışı bilgisayarın T'ye yazdığı etiket, kargo ve oturum** sunucuda R'ye düşer (§9, kimliğe göre gelen yollar). Bu, yerel T'ye yazılmış eski yazımlı sohbet satışını da kapsar; dar pencere §9 "Kalan risk"te.
- **Çevrimdışı alan düzenlemesi** kopya yolundan R'ye damga kuralıyla birleşir. Birleştirmeden önce yapılıp gönderilmemiş bir düzenleme R'deki daha eski damgayı geçebilir (`CustomerFieldMerge.cs:135-146`); operatörün seçtiği birimler taze damga ile korunur. Kabul.
- **Takma ad ve T üzerinden gelen itişte `GroupId` birimi yok sayılır**, form itişleri dahil (karar: Claude, Q8). Gerekçe: çevrimdışı bir bilgisayarın T'deki "Ayır"ı ya da yeniden gönderilen formun damgası (`CustomerRepository.cs:1385-1400,1586-1587`) R'yi grubundan çıkarabilirdi (`CustomerFieldMerge.cs:54-56`; itiş birleşmesi `LicensesWpfCustomersSyncController.cs:651,722,881-886`).
- **Yeni bilgisayar:** form oynatma (`OrderDeck.App/Services/IntakeForm/IntakeFormSyncService.cs:128-141,305-320`) yeniden yazılan gönderimlerde (gönderim listesi: T'nin kendi formları ve alınış anında telefonu R'ninkine eşit formlar) R'yi bulur, takma ad kaldırılmış olsa da (§9 #6). Listede olmayan eski yazımlı bir formdan açılan satır, takma ad kaldırılmamışsa ve itişte telefonu R'ninkine o an eşitse takma ad yedeğiyle yine R'ye katlanır (§9 #1). Öbür eski yazımlı formlar ayrı müşteri açar (S5 kural 2).
- **Sohbetten eski yazımla açılan satır** (yeni ya da eski bilgisayarda, yönlendirme alındıktan sonra) hayalet değildir: S5'e göre gerçekten başka bir hesaptır. Takma ad uygulanmaz; ilk itişte telefonsuz geldiği için olağan yeni asıl kayıt olur (§9 #1). Yerelde de ayrı kart olarak durur ve öyle kalır: telefonla gruba çekme (`CustomerRepository.cs:1389-1400`) yalnız aynı telefonlu ya da zaten gruplu satırlara uygulanır; `:1436-1443` yalnız formun grubunu seçen bir okumadır (`ResolveIntakeGroup`). Bu satır sunucuda R'nin kişisine hiç girmez (karar: Claude).
- **İsteğe bağlı WPF işi düştü** (karar: Claude). Eskiden 0.9.17+ için önerilen iki iş vardı: `FindExistingForIntake`'in `CustomerRedirect`'i okuması ve `ApplyPurge`'ün R'ye yönlenen adlara da mezar taşı yazması. İkisi de eski yazımı telefonsuz, yalnız anahtarla R'ye bağlardı. Bu, S5'in 1. ve 2. kuralını aşar ve gerçek öbür hesabı yerelde engellerdi.
- **Kişi kapsamı ve sürüm kapısı:** `CustomerPersonScope:DesktopMinClientVersion` yalnız masaüstü komut yollarını kapılar; panel çağrıları sürüm taşımaz (`PersonScope.cs:21-31,197-199`). Bu uç sürüm kapısı istemez (B12). Satır kapsamı da kopyayı çözdüğü için birleştirme iki kipte de doğrudur.

## 12. Shopper

- Bağlar R'ye taşınır (`CustomerIdentityMerger.cs:117-119`). Siparişlerim (`ShopperBroadcastersController.cs:239`) ve bakiye (`Controllers/Shopper/ShopperBalanceController.cs:59-91`) R'den okunur; siparişler hemen görünür.
- **Her taşınan bağ R'nin son telefonuna karşı yeniden kanıtlanır**, form satırı geçici kopya olmasa da (B11). Desen `ReproveLinksAsync` (`LicensesWpfCustomersSyncController.cs:831-854`), kural `PhoneProves` (`Services/ShopperLinking/WpfCustomerLinkMatcher.cs:56-63`).
- R'nin adıyla ve takma adla **bekleyen bağlar** için `PhoneProves` (R'ye karşı), ardından `TryRederivePaymentsAsync` (`LicensesWpfCustomersSyncController.cs:471-473`). Yoksa doğru adla kayıtlı Shopper beklemede kalırdı; geriye dönük eşleştirme yalnız itişteki Id'ler için koşar. Takma adla bekleyen bağda R olağan adayların yedeğidir ve eski yazımla asıl kayıt olsa da ele alınır; o kayıt bağı telefonla kanıtlıyorsa bağ ona kalır (S5 kural 5; karar: Claude, Görev 20 uçtan uca: dar kural sıraya bağlıydı; asıl kişi eski yazımla gerçek başka bir hesap doğunca R'ye hiç bağlanmıyordu). Düzeltme anında olağan aday zaten yoktur: eski yazımın tek asıl kaydı T'ydi ve T kopya olur.
- Bağın Username'i yanlış yazımda kalır (`ShopperAuthController.cs:757-768`); uygulama yayıncının altında "@ornekhesap" göstermeye devam eder (`OrderDeck-Shopper/apps/shopper/src/screens/ProfilScreen.tsx:345`). Kabul (karar: Claude, Q10): adı değiştirmek KVKK silme kapsamını kaydırırdı (`ShopperPurgeService.cs:706,929-952`).
- Müşteri uygulamaya yanlış adı yeniden yazarsa takma ad R'yi yedek aday yapar, eski yazımla asıl kayıt olsa da; telefon doğrulanıp R'yi kanıtlayınca otomatik bağlanır (§9 #3–5, Q11). Eski yazımla asıl kayıt varsa (gerçek öbür hesap) önce olağan eşleşme koşar: o kayıt bağı telefonla kanıtlıyorsa bağ ona kurulur (eşitlikte olağan aday kazanır), kanıtlamıyorsa R denenir. Sonuç eski yazımlı hesabın kayıttan önce ya da sonra doğmasına bağlı değildir (karar: Claude, Görev 20 uçtan uca: dar kural sıraya bağlıydı; asıl kişi eski yazımla gerçek başka bir hesap doğunca R'ye hiç bağlanmıyordu). Telefonu R'yi kanıtlamayan kullanıcı R'ye hiç bağlanmaz (S5 kural 5); bağı beklemede kalır, takma ad isabeti varken geçici satır açılmaz (§9 #3, karar: Claude, doğrulamada). Kaldır'lanmış takma ad yedek olmaz.
- Birleşik müşteri tasarımının A6 durumu bu kişi için kalkar: tek canlı üye kalır, bağ ona taşınır.

## 13. KVKK ve denetim

- **Form gönderimi değişmez.** "Okudum" kanıtı yalnız gönderimde ve yazılan adla durur (`Domain/IntakeFormSubmission.cs:16-23,60-76`). İz: gönderimin platform alanı (ör. `InstagramUsername`, `:21`; `Username` yalnız ilk dolu platformdur, `:13-16`) → takma ad → R. Kopya da Username'i korur (`WpfCustomerProjection.cs:183-201`).
- **R silinirse** Shopper silme talebi R'ye ulaşır (`ShopperPurgeService.cs:722-746`). Takma ad adı 3b kanıtına yalnız düzeltme kaydındaki gönderimler ve telefonu R'ninkine eşit gönderimler için eklenir (§9 #8, S5 kural 6); başka birinin eski yazımlı formu silinmez ve işaretlenmez.
- **Takma ad satırı ve düzeltme kaydının gönderim listesi silmeden sonra da kalır** (yalnız anahtar ve Id). Silmeden sonra R'nin telefonu boştur; telefon kuralı artık eşleşmez. Bu yüzden yeni bilgisayarda T'nin formu oynatılınca yeniden yazımı gönderim listesi sürdürür (§9 #6). Ad R'ninkine döner ve R'nin mezar taşına çarpar. Liste olmasaydı form silinmiş kişinin verisini yeniden açardı (WPF mezar taşı yalnız Platform + ad/anahtar eşler, `CustomerRepository.cs:82-93`). Liste Kaldır'dan da etkilenmez (karar: Claude): form akışı yeniden yazımı ve 3b kanıtı takma ad satırının `RemovedAt`'ini değil düzeltme kaydını okur (§9 #6, #8). Kaldır'la bu kapılar açılsaydı listedeki formlar yeni bilgisayarda yeniden doğar ve silinmiş R'nin verisi yeniden görünürdü.
- **Yanlış hedefin bedeli yüksektir:** R'nin silinmesi T'nin kişisini de siler; `ScrubOrderTextOnPurge` açıksa R'nin siparişlerindeki takma ad ve yorumlar da boşaltılır (`ShopperPurgeService.cs:434-448`). S6 ile T'nin siparişleri de R'ye geçer; yön ters seçilirse etkin hesap kopya olur. Karşılığı: satır ve kişi düzeyi telefon reddi (S3), hesap başına sipariş ve dosya sayıları, yön uyarısı (S6), yan yana önizleme ve onay. ("T'de sipariş yok" ön koşulu S6 ile düştü.)
- **Maskeleme** (karar: Claude, Q13): telefon, e-posta ve TCKN son 2 hane (ör. `*** ** 12`, `o***@***.com`'da yalnız son 2 karakter); adres yalnız il/ilçe. `PiiMasker.MaskPhone` 4 hane gösterdiği için ayrı bir son-2 yardımcısı eklenir. Ad soyad maskelenmez; kart onu bugün de gösterir.
- **Denetim** (karar: Claude, Q12, B16):
  - Olağan denetim satırı `IAuditService.LogCustomerEventAsync` ile (`Services/Audit/AuditService.cs:48-52`; imza `customerId, customerEmail, eventType, targetType, targetId, details, ip`). Eleman Id'si için ayrı parametre yoktur; `Details`'e girer, yeni parametre eklenmez. Olaylar: `customer.username-fix`, `customer.username-alias-removed`. `Details` yalnız Id ve sayı taşır, tanıtıcı taşımaz. İşlemi yapan: kiracı Id'si `customerId`'de, `User.GetOperatorId()` (sahipte null) `Details`'te. `AuditService` kendi `SaveChangesAsync`'ini çağırır (`:54-73`, kayıt `:72`); aynı `DbContext` ve açık işlem içinde çağrılır, birleştirmeyle atomik olur. 24 ayda budanır (`Services/Audit/AuditRetentionJobs.cs:16`).
  - Kalıcı, kişisel verisiz kayıt: yeni tablo `CustomerUsernameFixRecords` (`Id`, `LicenseId`, `WrongCustomerId`, `RealCustomerId`, `ActorCustomerId`, `ActorOperatorId?`, `At`, sayılar) ve alt tablosu `CustomerUsernameFixSubmissions` (`FixRecordId`, `IntakeFormSubmissionId`). Liste iki kaynaktan dolar. Düzeltme anında: lisansın, T'nin platformunun alanı T'nin anahtarına eşleşen ve telefonu boş ya da T'ninkine ya da R'ninkine eşit gönderimleri (karar: Claude; "R'ninkine" doğrulamada eklendi: T'nin telefonu boş, R'ninki doluyken T'nin telefonlu formu dışarıda kalırdı). Sonradan: form alınırken telefonu o an R'ninkine eşit gönderimler (§9 #7). Telefonu farklı olanlar listeye girmez, takma adın çakışma işaretine gider (§9 #7). Budanmaz. Aynı işlemde yazılır. `DataDestructionRecord` kullanılmaz; o tablo silme içindir.
- Mevcut durum, bu işin sebep olmadığı: form gönderimleri kişi bazında hiç silinmez, yalnız yayıncı hesabı silinince gider (`Controllers/Customers/AdminCustomersController.cs:215-223`). Ayrı hukuk kararıdır.

## 14. Geri alma yok

İşlem geri döndürülemez:
- T'nin kişisel verisi temizlenir (`WpfCustomerProjection.cs:195-201`);
- R'nin üzerine yazılan birimler kaybolur;
- bakiye R'de toplanır;
- T'nin siparişleri ve kargo dosyaları R'de kalır; hangilerinin T'den geldiği yalnız denetim satırındaki sayılardan ve siparişin tarihî `Username`'inden anlaşılır;
- her bilgisayar T'yi siler ve kalıcı yönlendirme tutar (`CustomerSyncRepository.cs:446-450`);
- kopya satır sunucuda hiç silinmez.

Yanlış bir alan karttan düzenlenerek düzeltilir; form sunucuda durur. Takma adın "Kaldır"ı yalnız bundan sonra gelen yeni kayıtların (form, senkron itişi, Shopper, geriye dönük bağ) takma adla bağlanmasını durdurur; düzeltme kaydının gönderim listesindeki eski formlar R'de kalır (§9 #6, #8). "Ayır" bu işi geri almaz (T artık grup üyesi değildir).

## 15. Panel ekranları

Yeni bileşen `components/customer/UsernameFix*.tsx`. `CustomerActions` kullanılmaz; o bileşen sipariş/iade bölümüne bağlıdır ve "Satış işlemleri" başlığı taşır (`CustomerActions.tsx:91,128`). Düğme `can(access, "customers")` ile kapılanır, gönderimden önce `assertSectionOpen("customers")` çağrılır.

**Giriş.** Kart özetine sona isteğe bağlı alan eklenir: `usernameFix: { fixEnabled: boolean, wrongCandidateIds: string[], aliases: [{ aliasId, platform, handle, createdAt, conflictSeenAt }] } | null` (`conflictSeenAt` null olabilir). Alan anahtardan bağımsız döner (karar: Claude, §9): anahtar kapalıyken `fixEnabled = false` ve `wrongCandidateIds = []`, ama `aliases` dolu gelir. Alan yalnız anahtar kapalı **ve** kişinin takma adı yokken null'dur. Eski panel alanı yok sayar.
- Düzeltme girişleri yalnız `fixEnabled` doğruyken çizilir. "Eski yazım" satırı, çakışma uyarısı ve Kaldır `aliases` doluysa her zaman çizilir.
- Tek hesaplı kart: hesap `wrongCandidateIds` içindeyse "Yanlış yazılmış adı düzelt" bağlantısı. S6'dan sonra neredeyse her kart aday olduğu için bağlantı başlığın altında değil, kartın en altında düz metin bağlantıdır (karar: Claude).
- Gruplu kart: "Bağlı hesaplar" (`CustomerDetailScreen.tsx:69-82`) listesinde uygun hesabın yanında "Yanlış yazım mı?" düğmesi. T o hesaptır.
- `wrongCandidateIds`: canlı, asıl, `CreatedByShopper` değil GUID hesaplar (S6 ile sipariş ve kargo koşulu düştü; kart okumasına sorgu eklemez). Kesin denetim önizlemededir.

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

**Adım 2 — önizleme.** İki sütun: "Yanlış yazım" (T) ve "Gerçek hesap" (R). Satırlar: hesap, ad soyad, telefon (maskeli), e-posta (maskeli), il/ilçe, sipariş (canlı / toplam), kargo dosyası (toplam / açık), açık dosyalardaki etiket, bakiye, iade paketi, değişim notu, WhatsApp/SMS izni, kara liste. Boş alan "—". Altında:
- Yön uyarısı (S6), varsa en üstte kırmızı kutuda: "Yön ters olabilir, doğru hesabı mı seçtin? @ornekhesap: 12 sipariş, @ornek_hesap: 3 sipariş." Birleştir düğmesi kalır.
- Sohbet siparişi notu (§6), varsa sarı kutuda.
- "Taşınacaklar: 4 sipariş, 1 kargo dosyası, 1 bakiye (120,00 ₺), 2 bakiye hareketi, 1 uygulama bağı."
- İki taraf da açık kargo dosyalıysa: "@ornek_hesap'ın 2 açık kargo dosyası olacak; bir sonraki kargo kararı ikisine birden uygulanır." (§7)
- Grubu değişecek hesaplar (§8), tanıtıcılarıyla.
- Düzeltmeden sonra ana hesap: "@ornek_hesap" (ya da üçüncü üye).
- Kaybolacak not varsa söyler.
- Eski yazımla farklı telefonlu form varsa: "Eski yazımla farklı telefonlu 1 form var; o kişi ayrı müşteri kalır ve kartta uyarı görünür." (S5)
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
- (varsa) @ornekhesap'ın 4 siparişi ve 1 kargo dosyası @ornek_hesap'a geçer.
- Eski yazımın formları kalıcı olarak @ornek_hesap'a bağlanır. Sohbet hiçbir
  zaman yönlendirilmez; eski yazımla ve farklı telefonla gelen form ayrı müşteri
  olur ve uyarı verir.
[Vazgeç]  [Birleştir]
```
Varsayılan düğme Vazgeç. Gönderimden sonra `['customer', id]`, liste, arama, `sales-actions` ve bakiye sorguları geçersizlenir; `navigate('/musteriler/{R}', { replace: true })`. Eski T bağlantısı R'nin kartını açar (`PanelCustomersController.cs:556-564`).

**"Eski yazım" satırı** (kapatma anahtarından bağımsız, §9). Kartta tanıtıcının altında: `eski yazım: @ornekhesap  [Kaldır]`. `conflictSeenAt` doluysa satırın yanında uyarı: "Eski yazımla (@ornekhesap) başka biri kayıt oldu · 23.12.2026" (S5 kural 3). Uyarı o kişinin adını ya da telefonunu göstermez; o kişi ayrı müşteri olarak listede durur. Takma adın hedefi KVKK ile silinmişse eski yazım da gösterilmez: satır `eski yazım: (silinmiş hesap)` olur, uyarı tanıtıcısız yazılır: "Eski yazımla başka biri kayıt oldu · 23.12.2026" (tanıtıcı okunamıyorsa da aynı; karar: Claude, 23.12). Kaldır onayı: "Bundan sonra eski yazımla gelen yeni kayıtlar @ornek_hesap hesabına bağlanmaz. Bu hesaba daha önce bağlanmış eski yazımlı formlar bu hesapta kalır. [Vazgeç] [Kaldır]".

Pencere düzeni mevcut alt sayfa desenidir (`CancelOrdersSheet.tsx:414-428`), geri tuşu `pushBackHandler` ile. İstek `apiClient` (`api/client.ts:7-10`) ile gider; yanıt şekli doğrulanır, uymazsa `rejectUnexpectedView` (tanım `api/access.ts:159`; kullanım deseni `api/offBroadcastSales.ts:241-284`).

## 16. Uçlar

Hepsi `api/panel/customers` altında, `[Authorize(AuthenticationSchemes = "Bearer-Customer")]`, her metotta tek `[PanelAccess(PanelSection.Customers)]`; `PanelEndpointInventoryTests`'e girer (`OrderDeck.LicenseServer.Tests/Auth/PanelEndpointInventoryTests.cs:81-82` yanına). Okuma uçları `Cache-Control: no-store`. Anahtar kapalıysa 1–3 404 döner; 4 (`DELETE`) anahtardan bağımsız çalışır (karar: Claude, §9). Yeni hız sınırı politikası yok (B17).

1. `GET {wrongId}/username-fix/candidates?q=` →
   `{ items: [{ customerId, platform, handle, displayName, orderCount, lastOrderAt, phoneMasked, sameGroup }] }`. `q` boşsa yalnız T'nin grup üyeleri. Eşleşme: Username, DisplayName, FullName içerir ya da normalize telefon tam eşit (`ReturnQueries.cs:98-105` deseni). Sipariş sayısı ve son tarih aday asıl kayıtlar + kopyaları üzerinden, kartın satış tanımıyla sayılır: iptal, kargo ücreti ve onaysız yedek hariç; kart basılmışlık koşulu da arıyorsa o da uygulanır. Böylece aynı hesap aramada ve kartta aynı sayıyla görünür (karar: Claude). Kapsam S1.
2. `GET {wrongId}/username-fix?into={realId}` → önizleme:
   `{ eligible, reasons[], wrong: Side, real: Side, wrongVersion, realVersion, conflicts: [{ unit, wrong, real, preselect }], automatic: [{ unit, result }], moves: { orders, shipments, balance, balanceTransactions, returnBatches, pendingExchanges, shopperLinks, ibanMemories, payments, waConversations }, directionWarning, wrongHasChatOrders, openShipmentFilesAfter, groupChanges: [{ customerId, handle }], representativeAfter: { customerId, handle }, titleChanges, lostNotes, otherPhoneForms }`. `otherPhoneForms`: eski yazımla farklı telefonlu gönderim sayısı (S5). `directionWarning`: T'nin canlı siparişi R'ninkinden çok (S6; `eligible`'ı etkilemez). `wrongHasChatOrders`: §6 sohbet siparişi notu. `openShipmentFilesAfter`: birleştirmeden sonra R'nin açık dosya sayısı. `Side`: `{ customerId, platform, handle, displayName, fullName, phoneMasked, emailMasked, tcknMasked, city, district, addressLinePresent, orderCount, liveOrderCount, shipmentFileCount, openShipmentFileCount, openFileLabelCount, balance, whatsAppConsent, smsConsent, blacklisted }`. Sayılar satırın kendisi ve kopyaları üzerindendir. `openFileLabelCount`: açık (Pending/Held) dosyalara bağlı, iptal edilmemiş sipariş sayısı. Sürüm belirteci `ChangeSeq` (rowversion), base64.
3. `POST {wrongId}/username-fixes` gövde `{ requestId, into, wrongVersion, realVersion, choices: { fullName?, address?, email?, tckn? } }` → 200 `{ requestId, canonicalId, aliasId }`. Seçim gerektiren birimin seçimi eksikse 400 `invalid-request`. Telefon seçimi yoktur: iki dolu ve farklı telefon S3 satır kuralıyla reddedilir (§7).
4. `DELETE {customerId}/username-aliases/{aliasId}` → 204. Zaten kaldırılmışsa yine 204. Takma adın hedefi bu kişinin asıl kaydı değilse 404. Yazımın anahtar kilidi dolarsa (aynı yazımda düzeltme, form alınışı ya da başka bir Kaldır sürüyor) 409 `busy`: hiçbir şey yazılmaz, yeniden denemek güvenlidir (bütün dal düzeltmesi W7A). Kapatma anahtarı kapalıyken de çalışır.

Hatalar ProblemDetails, başlık koddur (B1): 400 `invalid-request`; 403 `section-forbidden` (mevcut filtre, `PanelAccessFilter.cs`); 404; 409 `busy` (müşteri kilidi zaman aşımı, §10; Kaldır'da yazımın anahtar kilidi, madde 4), `stale` (sipariş ya da dosya jetonu çakışması dahil, §10 adım 6), `not-eligible` (+ `reasons`: §6'daki `same-account`, `different-platform`, `real-not-canonical`, `wrong-purged`, `real-purged`, `wrong-shopper-created`, `real-shopper-created`, `phones-differ`, `alias-exists`, `open-payment-request`, `person-key-change-open-request`; takma ad indeksi ihlali `alias-exists` olarak), `different-license`, `already-merged-elsewhere`. Panel her birini Türkçe cümleye çevirir (`CancelOrdersSheet.tsx:51-59` deseni); `stale`: "Bilgi değişti; önizlemeyi yenile."; `busy`: §10'daki metin.

## 17. Kapatma anahtarı ve teslim

- `CustomerUsernameFix:Enabled`, `IOptionsMonitor` ile her istekte okunur, **varsayılan false** (desen `CustomerPersonScopeOptions`, `PersonScope.cs:12-32`; kayıt `Program.cs:197-202`). Compose'da ortam değişkeni `CustomerUsernameFix__Enabled`. Yalnız aday aramayı, önizlemeyi ve uygulamayı kapatır (§16 uç 1–3) ve kartta `fixEnabled = false` döner. Takma ad bakışı, kartın "eski yazım" satırı ve çakışma uyarısı, Kaldır (`DELETE`) ve §7 kimlik kuralı açık kalır (karar: Claude, §9). Masaüstü sürüm kapısı yok.
- Dal `fix/birlesik-musteri-grup` (PR #603) üstüne yığılıdır. PR #603 masaüstü 0.9.16 ile aynı gün yayına girer; bu iş ondan **sonra** gelir. Yığılmış PR'ın taban değiştirme tuzağına dikkat: #603 birleşince bu PR'ın tabanı `master`'a çevrilir.
- Sıra:
  1. Sunucu deploy (anahtar kapalı). Göç eklemelidir: üç yeni tablo (takma ad, düzeltme kaydı, kaydın gönderim listesi). Takma ad bakışı hemen devrede ama tablo boş. İtişin müşteri kilidi de bu deploy'la gelir.
  2. Panel deploy. Alan null olduğu için düğme görünmez.
  3. Anahtar açılır. İlk gerçek kullanım asıl müşteri üzerinde yapılır ve sahibin son kabulüdür: deploy'dan sonra sahip panelde önce önizlemeyi denetler, sonra uygular (karar: Claude, kurucu sorusu 3). Ardından deploy doğrulaması DB satırından (kopya, takma ad, kalıcı kayıt ve gönderim listesi, denetim satırı; T'nin siparişi varsa `Orders.CustomerId`'nin R olması).
- Masaüstü sürümü gerekir: T19W ve bütün dal düzeltmesinin masaüstü parçası (SQLite 055) 0.9.16 ile çıkar. Anahtar (3. adım), bütün bilgisayarlar 055'li sürüme geçmeden açılmaz; bu, eski sürümdeki bir bilgisayarın yönlendirmeyi kaybetmesini önler (§11). Anahtar geneldir: kural bütün lisansların bilgisayarları içindir. Sunucuda sürüm kapısı yoktur (w8 kararı, Claude): replika ile lisans aktivasyonu arasında güvenilir bir bağ olmadan, aktivasyonu iptal edilmiş eski bir bilgisayar kapıyı haftalarca kilitleyebilirdi. Kural, açılış adımındaki denetimle ve operasyon belgesindeki (deploy/README.md, compose) ön koşul notuyla korunur (w9 kararı, Claude): anahtarı açmadan önce her lisansta (1) Admin → Müşteriler → müşteri → lisansın "Detay"ı → Aktivasyonlar bölümünde "Tümünü gör + yönet" (Sürüm ve Durum sütunları o sayfada): Durum'u Aktif olan her cihazın Sürüm'ü 0.9.16 ya da üstüdür (sürüm her lisans doğrulamasında güncellenir); (2) `sales-sync off-broadcast status --license <id>` son 14 günde görülmüş ve bilgisayarı iptal edilmemiş kopyaları sürümleriyle listeler, iptal edilenleri yalnız sayar; listede 0.9.16'dan eski kopya yoktur (satırlardaki "güncel"/"ESKİ" hükmü, "eski, boş ya da bozuk sürümlü" sayısı ve "Açılış koşulları tutuyor." / "Açılış koşulu tutmuyor: …" satırı `OffBroadcast:MinClientVersion`'a göredir, bu kararı VERMEZ: her kopyanın `sürüm=` değerine bakılır; `sürüm=boş` ya da ayrıştırılamayan sürüm eski sayılır). `sales-sync status` bütün kopyaları basar ama iptal edilmiş bilgisayarı ayırmaz; bu karar için tek başına yetmez. Şüphe kalırsa anahtar açılmaz. Deploy ve sürüm zamanını sahip söyler.
- Geri dönüş: anahtar kapatılır; yeni düzeltme yapılamaz. Yapılmış birleştirmeler, taşınan siparişler ve kargo dosyaları kalır (§14). Var olan takma adlar çalışmayı sürdürür, kartta görünür ve operatör onları Kaldır ile tek tek durdurabilir; geri dönüşün tek aracı budur.

## 18. Test listesi

**Sunucu, gerçek SQL Server** (`SqlServerContainerFixture`; Docker açık olmalı, kapalıysa yerelde LocalDB):
- Birleştirmeden önce T'yi yüklemiş itiş birleştirmeyle yarışır: `MergedIntoId` belirteci çakışır, yeniden deneme kopya yoluna girer, kişisel veri R'ye iner, T kopyasına yazılmaz.
- R'yi güncelleyen itiş birleştirmeyle yarışır: müşteri kilidi (paylaşımlı/özel) serileştirir, R'de kayıp güncelleme yok; R'yi düzeltmeden önce okuyup kilidi düzeltmeden sonra alan itiş de düzeltmenin seçtiği birimleri ezmez. Grubu taşınan bir üyeyi güncelleyen itiş de serileşir. Düzeltmenin yazmadığı satırları güncelleyen itiş beklemez; iki bilgisayarın paylaşımlı itişi birbirini beklemez.
- Kilit zaman aşımı: düzeltme 409 `busy`, itiş mevcut çakışma yanıtı.
- Yük ölçümü: 500 satırlık güncelleme partisi kilitli ve kilitsiz, 10 koşu; ortanca artış §10 bütçesinde.
- Panel Bakiye Ekle (`manual-adjustment`) T'ye birleştirmeyle yarışır, T'de bakiye satırı var ve yok iki hâlde: para R'de görünür (yeniden çözme + süpürme).
- İade kaydı T çapasıyla yarışır: `stale` ya da `VerifyAsync` reddi (`ReturnService.cs:165-172`); para kopyada kalmaz.
- `attach-shipment` ve `cancel-unshipped` yarışı: `stale`.
- T'nin `ChangeSeq`'i R'ninkinden büyük (gerçek rowversion).
- Aynı T için iki farklı hedefe eşzamanlı istek: biri kazanır, öbürü `already-merged-elsewhere`; takma ad tekil.
- `wrongVersion` bayatsa `stale`.
- T'nin siparişine aynı anda yazan `orders/sync` (ya da dosyasına yazan `shipments/sync`) düzeltmeyle yarışır: düzeltme 409 `stale`, 500 değil; hiçbir şey yarım yazılmaz (S6).
- Taşınan siparişlerin ve dosyaların `ChangeSeq`'i ilerler; satış akışı (`sales/changes`) onları R'nin `CustomerId`'siyle yeniden verir.
- Kişi düzeyi telefon denetimi kilit altında: R'nin grubundaki üyenin telefonunu önizlemeden sonra değiştiren itiş düzeltmeyi `stale` ya da `phones-differ`'a düşürür; o üyeyi güncelleyen itiş düzeltmeyi bekler.
- İki eşzamanlı düzeltme aynı anahtara takma ad yazmaya kalkar (farklı T, aynı yazım): biri kazanır, öbürü 409 `not-eligible` + `alias-exists`, 500 değil.
- Önizleme ve ön koşul sorgularının EF çevirisi (hesap başına sipariş/dosya sayıları ve kişi telefon kümeleri dahil).

**Sunucu, olağan:**
- Her ret kodu (§6) ayrı test: 404 (anahtar kapalı, başka kiracı, projeksiyonsuz GUID), `different-license`, `same-account`, `different-platform`, `already-merged-elsewhere` (aynı hedefte 200), `real-not-canonical`, `wrong-purged`, `real-purged`, `wrong-shopper-created`, `real-shopper-created`, `phones-differ`, `alias-exists`, `open-payment-request`, `person-key-change-open-request`. İzin verilenler (sipariş, kargo dosyası, bakiye, iade paketi, değişim notu, IBAN, ödeme) geçer; sipariş ve kargo dosyası için ret kodu yok: siparişli ve dosyalı T `eligible`.
- S6, taşıma: T'nin siparişleri (yayın içi ve yayın dışı) ve dosyaları R'ye geçer; `SyncVersion` değişmez; siparişin `Username`'i yanlış yazımda kalır; R'nin kartında ve Siparişlerim'de (Shopper) görünür.
- S6, iki açık dosya: T ve R'nin açık dosyası varsa R iki açık dosyayla kalır, dosya birleşmez; önizleme `openShipmentFilesAfter = 2` ve uyarı metni; sonraki `shipment-decision` iki dosyaya birden uygulanır.
- S6, yön uyarısı: T'nin canlı siparişi R'ninkinden çoksa `directionWarning = true`, `eligible` değişmez, uygulama yine başarılı; eşitlikte ve azlıkta uyarı yok; iptal edilmiş, kargo ücreti ve onaysız yedek satırlar sayılmaz.
- S6, sohbet notu: T'nin yayın dışı olmayan oturumda siparişi varsa `wrongHasChatOrders = true`; yalnız yayın dışı siparişi varsa false. Düzeltmeden sonra eski yazımla telefonsuz sohbet itişi yeni asıl kayıt açar (S5 kural 1).
- S6, iade: T'nin iade paketli siparişi R'ye geçer, paket T'de kalır; R'nin iade ekranı, değişim notu ve bildirimi paketi ve siparişi birlikte bulur ("paket T'de, siparişleri R'de" gerileme testi).
- S6, stok: taşıma hiçbir `StockMovement` yazmaz ve var olanları değiştirmez.
- S6, geç sipariş: düzeltmeden sonra T'nin Id'siyle gelen `orders/sync` eklemesi R'ye yazılır.
- Kimlik kuralı (§7): T'nin siparişleri daha yeni olsa da R'nin liste satırı, kartı ve genel arama sonucu R'nin tanıtıcısını gösterir; takma ad kaldırıldıktan sonra da; takma adı olmayan kişide davranış değişmez.
- S3 kişi düzeyi: (a) iki grupsuz satır, farklı telefon → ret; (b) R telefonsuz ama R'nin grubunda farklı telefonlu üye var, T telefonlu → ret; (c) aynı durumda grupta T'ninkiyle aynı telefonlu bir üye de var → geçer; R satırı telefonsuz olduğu için T'nin telefonu R'ye geçer, seçim istenmez; (c2) iki satır dolu ve farklı, iki kişinin kümeleri ortak bir telefon paylaşıyor → yine ret (satır kuralı bağlayıcı); önizleme ve `POST` hiçbir durumda telefon seçimi istemez; (d) T ile R aynı grupta, iki satır dolu ve farklı → ret; (e) aynı grupta biri boş → geçer; (f) bir tarafın kümesi boş → geçer; silinmiş üye ve kopya telefonu sayılmaz.
- `alias-exists`: aynı anahtarda kaldırılmamış takma ad varken önizleme ret döner; takma ad kaldırılınca aynı düzeltme geçer.
- Açık ödeme isteği: aynı grupta izin, grupsuzda `open-payment-request`; kapanmış istek ve banka kararı grup ne olursa olsun izinli; `person-key-change-open-request`.
- Görev 2'nin okuyucu listesindeki her ödeme isteği ve banka kararı okuyucusu için: T'ye yazılmış kayıt birleştirmeden sonra R'nin kişisinden bulunur (düzeltilen okuyucular dahil).
- Alan kuralları tablosunun her satırı (§7); taze damga gelecek damgalı bilgisayarı geçer; kara liste iki satırın VEYA'sı, T'nin daha yeni "listede değil"i R'yi listeden çıkarmaz.
- Grup kuralının üç durumu (§8); 3. durumda R grupsuz kalır ve `GroupIdChangedAt` taze damgalanır; `UnionGroupsAsync` çağrılmaz; T'nin grubundan üyelerin taşınması; kara liste yayılımı; `ExecuteUpdate` yok.
- Temsil satırı önizlemesi iki kipte; üçüncü üye X.
- Geri doğma (elle yazılan yollar): form oynatma (T'nin listedeki gönderimleri ve alınışta telefonu R'ninkine eşit olup listeye giren gönderim yeniden yazılır, R'nin telefonu silindikten sonra da liste çalışır), yeniden gönderilen form, Shopper kaydı, katılması ve OTP (telefon kanıtıyla); yeniden doğan yanlış yazım hiçbir zaman asıl kayıt ya da temsil satırı olmaz.
- S5, sohbet: eski yazımla telefonsuz sohbet itişi yeni asıl kayıt açar, R'ye bağlanmaz; Instagram yorum işi takma ada bakmaz.
- S5, form: farklı telefonlu form yeniden yazılmaz, ayrı müşteri olur; takma ada `ConflictSeenAt` + gönderim Id'si yazılır, kişisel veri yazılmaz; kart uyarısı görünür. Boş telefonlu yeni form yeniden yazılmaz ve uyarı vermez. Düzeltme anındaki var olan farklı telefonlu gönderim de işaretlenir.
- S5, itiş yedeği: anahtarda asıl kayıt yokken takma ad yalnız telefon R'ninkine eşitse uygulanır; telefon boş ya da farklıysa yeni asıl kayıt. Id'yle gelen kopya satır Id yolunda kalır.
- S5, Shopper: olağan eşleşme önce; takma ad her zaman yedektir, eski yazımla asıl kayıt (KVKK ile silinmiş dahil) olsa da, ve yalnız `PhoneProves` ile bağlar; eski yazımın asıl kaydı da bağı kanıtlıyorsa o kazanır; isabet varken kanıt tutmazsa geçici satır açılmaz, bağ beklemede kalır; Kaldır'lanmış takma ad yedek olmaz (asıl kayıt varken de beklemede, geçici satır yok). Yola göre sınananlar (`ShopperUsernameAliasTests`; X = eski yazımla açılmış gerçek öbür hesabın asıl kaydı). **Kayıt** (§9 #3): X yokken doğrulanmamış kayıt geçici satır açmaz, bağ beklemede (R silinmişse de); telefonsuz ya da silinmiş X varken de geçici satır yok; Kaldır'dan sonra bugünkü gibi geçici satır; telefonu doğrulanmış Shopper'ın kaydı telefonsuz X varken R'ye, X de Shopper'ın telefonunu taşıyorsa X'e bağlanır (eşitlik). **Katılma** (§9 #4): doğrulanmış telefon R'yi kanıtlarsa R'ye, kanıtlamazsa beklemede (geçici satır yok); telefonsuz X varken R'ye, eşitlikte X'e; silinmiş X varken doğrulanmış telefonla R'ye, doğrulanmamışla beklemede; Kaldır'lanmış takma adla X varken beklemede; hedef çözülemezse geçici satır yok. **OTP** (§9 #5): telefon R'yi kanıtlarsa R'ye bağlanır, siparişler görünür; telefon farklıysa beklemede; telefonsuz X kayıttan önce ya da kayıtla OTP arasında doğsa da R'ye (Görev 20); eşitlikte X'e; silinmiş X varken R'ye; Kaldır'lanmış takma adla X varken beklemede; R başka kayda birleştiyse ya da hedef okunurken kopyaya döndüyse zincirin güncel ucuna (kayıtta geçici satır yok). **Parola sıfırlaması** (§9 #5, OTP ile aynı `ResolvePendingLinksAsync`): silinmiş X ya da canlı telefonsuz X varken R'ye, eşitlikte X'e; farklı telefon ve Kaldır'lanmış takma ad sıfırlamada ayrıca sınanmaz. Eşitliğin dört vakasında (kayıt, katılma, OTP, sıfırlama) Siparişlerim R'nin siparişini göstermez: yalnız bağlı satırın siparişlerini okur. Geriye dönük eşleştirme (`WpfCustomersAliasPushTests`): bağın anahtarının canlı asıl kaydı bağı kanıtlıyorsa R'ye kurulmaz (o kaydın itişi bağlar); telefonsuz, farklı telefonlu, silinmiş ya da aynı partide itilen ama kanıtlamayan asıl kayıtta R'yi kanıtlayan bağ R'ye kurulur; ikisi de kanıtlamıyorsa beklemede. İtiş yedeği (§9 #1) anahtarda asıl kayıt varken takma ada bakmaz (değişmedi).
- Akış yeniden yazımı zamanla değişmez: form alınırken telefonu R'ninkine eşit gönderim listeye girer; R'nin telefonu sonradan değişse de akış o gönderimi R'nin adıyla vermeyi sürdürür.
- Takma ad itişinde `GroupId` yok sayılır, form itişi dahil.
- `identity-key-repair` T'nin anahtarını değiştirmez; takma ad anahtarını kuralla tutar.
- Kaldır: sonraki itiş (telefon R'ninkine eşit olsa da) yeni asıl kayıt açar; birleştirme yerinde kalır; denetim satırı yazılır.
- Kaldır kapsamı: Kaldır'dan sonra yeni bilgisayarda listedeki bir formun oynatılması yine R'ye düşer (akış onu R'nin adıyla verir); Kaldır'dan sonra eski yazımla ve R'nin telefonuyla gelen yeni form listeye girmez, çakışma işareti almaz, ayrı müşteri olur; Kaldır'dan sonra R'nin KVKK silmesi listedeki formların 3b kanıtını yine kapsar.
- KVKK: R silinince 3b takma ad adını yalnız listedeki ve R'nin telefonlu gönderimleri için içerir; aynı eski yazımla başka telefonlu gönderim 3b'ye girmez; takma ad satırı ve gönderim listesi kalır.
- Shopper: taşınan bağ yeniden kanıtlanır; R'nin adıyla bekleyen bağ telefonla bağlanır ve ödemeler yeniden türetilir.
- Gerileme: paket T'de, alacak hareketi R'de; değişim notu ve bildirim R'yi bulur.
- Arama kapsamı: başka lisans, başka platform, kopya, silinmiş, `CreatedByShopper` ve T dönmez; telefon son 2 hane.
- Yetki: Müşteriler kutulu eleman geçer, kutusuz eleman 403; denetimde eleman Id'si; sahipte null.
- Anahtar kapalıyken aday arama, önizleme ve uygulama 404; `DELETE` 204 döner ve takma adı kaldırır; kart `usernameFix`'i `fixEnabled = false`, boş `wrongCandidateIds` ve dolu `aliases` ile verir (çakışma uyarısı dahil); takma adı olmayan kişide alan null; takma ad bakışı ve kimlik kuralı açık.
- İstek tekrarı aynı sonucu döner.
- `PanelEndpointInventoryTests`, `GroupIdWriteConventionTests`, `PersonScopeConventionTests` yeşil.

**Panel (Vitest):** bağlantı yalnız `fixEnabled`, `wrongCandidateIds` ve Müşteriler yetkisiyle görünür; `fixEnabled = false` iken bağlantı yok ama "eski yazım" satırı, uyarı ve Kaldır çizilir; yön uyarısı kırmızı kutuda ve Birleştir düğmesi etkin kalır; sohbet notu ve iki açık dosya metni; hesap başına sipariş ve dosya sayıları; telefon için seçim hiç çizilmez; hızlı seçimler üstte; ret kutusu yalnız Kapat; önceden seçili ad formunki; onay metni maddeleri (siparişli T'de taşınan sipariş ve dosya satırı dahil) ve S5 risk cümlesini içerir; Kaldır onayı iki cümleyi (yeni kayıtlar bağlanmaz, eski formlar kalır) içerir; kayıp cevapta aynı `requestId` ile yeniden deneme; `busy`'de metin ve yeniden deneme; başarıda R'ye `replace` ile gidiş ve sorgu geçersizleme; "eski yazım" satırı, çakışma uyarısı (yalnız `conflictSeenAt` doluyken) ve Kaldır onayı; alan yoksa (eski sunucu) hiçbir şey çizilmez.

**Uçtan uca** (karar: Claude, kurucu sorusu 3): yerel sunucu + Docker SQL, **sentetik** tohum veriyle. Prod verisinin kopyası hiçbir zaman kullanılmaz (KVKK). Aynı makinede üç WPF örneği, biri çevrimdışı; artı panel geliştirme sunucusu. Tohum: T/R çifti (formlu T, siparişli R), ikinci bir T/R çifti (T'de siparişler ve açık kargo dosyası, R'de de açık dosya), eski yazımla farklı telefonlu bir form, eski yazımla bir sohbet hesabı, T'de bakiye ve bekleyen Shopper bağı. Senaryolar: düzeltme, siparişli T'nin düzeltmesi (üç masaüstünde etiketlerin R'ye geçmesi, iki açık dosya uyarısı ve tek kargo kararının ikisini kapatması), çevrimdışı bilgisayarın geri gelince yakınsaması, yeni bilgisayarda form oynatma, eski yazımla sohbet satışı (ayrı müşteri), uyarı. Asıl müşteri üzerindeki ilk gerçek kullanım uçtan uca denemeye sayılmaz; o, deploy'dan sonra sahibin panelde yaptığı son kabuldür (§17).

## 19. Görevler

| # | Görev | Taraf | Saat |
|---|---|---|---|
| 1 | Çekirdeği aç: `ApplyMerge(R, [T], options)`; birim çıkarma seçeneği; mevcut iş testleri yeşil | Sunucu | 4 |
| 2 | Önizleme servisi ve `GET username-fix`: ham okuma, ön koşullar ve ret kodları (açık ödeme isteği, anahtar değişimi, `phones-differ`'in bağlayıcı satır kuralı ve kişi düzeyi ek reddi, `alias-exists` dahil), **ödeme isteği ve banka kararı okuyucularının dosya:satır listesi**, kopyayı çözmeyen okuyucu varsa küçük düzeltme + test, sayılar (`otherPhoneForms`, hesap başına sipariş/dosya/etiket, yön uyarısı, sohbet notu, açık dosya sayısı dahil), çakışma birimleri (telefon yok), temsil satırı önizlemesi, maskeleme yardımcısı, sürüm belirteçleri | Sunucu | 11,5 |
| 3 | `POST username-fixes`: istek tekrarı, kilit sırası, alan kuralları ve seçimler (kara liste VEYA), grup kuralı (hedef açıkça, `UnionGroupsAsync` yok), kopya/düzleştirme/taşıma (siparişler ve dosyalar dahil; jeton çakışması → `stale`), R sonra T, bağ yeniden kanıtı ve bekleyen bağlar, `TryRederivePayments`, denetim, kalıcı kayıt ve gönderim listesi, var olan çakışmaların işaretlenmesi, takma ad indeksi ihlali → `alias-exists`, anahtar | Sunucu | 13 |
| 4 | Eşzamanlılık: müşteri başına kilit (`CustomerResource`, düzeltmede özel, iki kişinin bütün canlı üyeleri dahil, `busy`), itişte güncellenen satırlara paylaşımlı kilit + açık işlem, `MergedIntoId` belirteci, `ApplyTransactionAsync` yeniden çözme, süpürme işi, Testcontainers testleri, 500 satırlık yük ölçümü | Sunucu | 11 |
| 5 | Takma ad tablosu ve göç (çakışma alanları dahil); §9'daki bütün bakan yerler S5 telefon kurallarıyla (itiş yedeği, geriye dönük bağ, Shopper üç yol, kanıtsızda geçici satır yok); form akışı yeniden yazımı (yalnız liste, düzeltme kaydı üzerinden, Kaldır'dan bağımsız); form alınırken listeye ekleme ya da çakışma işareti (yalnız kaldırılmamış takma adda); KVKK 3b (düzeltme kaydı üzerinden, Kaldır'dan bağımsız); kart alanı (anahtardan bağımsız, `fixEnabled`) | Sunucu | 12,5 |
| 6 | Takma ad ve T itişinde `GroupId` yok sayma (form dahil) | Sunucu | 1,5 |
| 7 | Aday arama ucu + panel arama adımı ve hızlı seçimler | Sunucu + panel | 4,5 |
| 8 | Takma ad Kaldır ve "eski yazım" satırı: uç (anahtardan bağımsız), panel düğmesi ve onayı, çakışma uyarısı, testler (Kaldır kapsamı: listedeki formlar R'de kalır, yeni kayıt bağlanmaz) | Sunucu + panel | 2 |
| 9 | Panel: giriş noktaları (`fixEnabled`), önizleme (hesap başına sayılar, yön uyarısı, sohbet notu, iki açık dosya metni), çakışma seçimi, onay, istek deposu, geçersizleme ve yönlendirme | Panel | 9 |
| 10 | Kalan sunucu testleri (§18 olağan; S5, S6, kişi düzeyi S3, anahtar kapsamı ve `alias-exists` testleri dahil) | Sunucu | 10,5 |
| 11 | Uçtan uca: sentetik tohum (siparişli ve dosyalı ikinci T dahil), yerel sunucu + Docker SQL, üç WPF örneği (biri çevrimdışı), panel geliştirme sunucusu | Hepsi | 4,5 |
| 12 | Kimlik kuralı (§7): liste, kart ve genel aramada takma ada eşleşen sipariş kimliğinin asıl kayıtla değiştirilmesi, testler | Sunucu | 2 |
| | **Toplam** | | **≈ 86 sa (aralık 80–92)** |

Önceki toplam 75 sa idi. Artış 11 sa. S6 (siparişler ve dosyalar taşınır) 7,5 sa: önizleme sayıları, yön uyarısı ve sohbet notu (görev 2, 9), jeton çakışmasının `stale`'e çevrilmesi (görev 3), kimlik kuralı (görev 12), testler ve tohum (görev 10, 11). S3'ün kişi düzeyi 2 sa: telefon kümeleri, kilit kümesinin genişlemesi, testler (görev 2, 3, 4, 10). Anahtar kapsamı ve `alias-exists` 1,5 sa (görev 2, 3, 5, 10). Kart okumasındaki sipariş/kargo varlık sorgusu S6 ile düştü; tasarrufu küçük, hesaba katılmadı.

Bir önceki tur: 66,5 → 75 sa. S5'in telefon kuralları, çakışma işareti ve gönderim listesi 4,5 sa; okuyucu listesi ve yük ölçümü 3 sa; sentetik tohum 1 sa. Eski WPF "hedefi olmayan yönlendirme" görevi düştü (R sonra T sırası). İsteğe bağlı WPF işi S5 ile düştü (§11).

## 20. Kurucuya kalanlar

- Süpürme gecikmesi (öneri 5 dk) ve süpürme işinin tekrar sayısı.
- Müşteri kilidinin zaman aşımları (öneri: düzeltme 2 sn, itiş mevcut `DefaultTimeout` 5 sn) ve itişte kilitlerin toplu alınma biçimi. Maliyet sınırı §10'daki ölçülebilir kabul ölçütüdür; aşılırsa sahibe sorulur. `PersonGroupSaveHook`'un numara başına hakemi bu işin parçası değildir, ayrı açık maddedir.
- Ödeme isteği okuyucularından kısa okumada doğrulanmamış olanlar (§6 listesi); çözmeyen çıkarsa görev 2'de düzeltilir.
- Form gönderimi alınırken çakışma işaretinin `SaveSubmissionAsync` işlemindeki yeri; düzeltme kaydının gönderim listesinin kuruluş sorgusu (platform alanı başına anahtar bellekte hesaplanır, `IdentityKeyOf` SQL'e çevrilmez).
- Sürüm belirtecinin biçimi (base64 rowversion) ve InMemory testlerde taklidi.
- Ret ve hata metinlerinin son Türkçe hâli; sahibe uygulanmış ekranın gerçek görüntüsü gösterilir (ASCII onayı geçmez).
- Son-2 maskeleme yardımcısının yeri (`PiiMasker` yanında yeni metot).
- Kopya anahtarının asıl kayıtla aynı olduğunu varsayan yerlerin denetimi (§9 son paragraf), WPF `ReadHolders` dahil.
- (çözüldü, S6) `wrongCandidateIds`'in kart okumasına maliyeti: sipariş ve kargo koşulu düştüğü için varlık sorgusu yok; kişi üyeleri zaten okunuyor.
- Kimlik kuralının (§7) takma ad okuması: liste sayfası başına tek sorgu (sayfadaki asıl kayıtların takma adları), satır başına sorgu yok.
- Yön uyarısının sayımı: canlı sipariş tanımı (§6) kart istatistiğiyle aynı süzgeci kullanır; basılmamış siparişin sayılıp sayılmayacağı (kart yalnız basılmışı sayar, `PanelCustomersController.cs:621-625`) görev 2'de kesinleşir. Öneri: basılmamış da sayılır, çünkü yön sorusu satıştır, baskı değil.
- (doğrulamada eklendi) KVKK 3b'de takma ad işaretinin kapsamı: §9 #8 notundaki "düzeltmeden önce yazılmış eşleşme" süzgecinin alanı (`CreatedAt` ya da değerlendirme anı) ve yeniden değerlendirilen eski havalenin durumu.
- (çözüldü, karar: Claude) Aynı anahtarda kaldırılmamış takma ad varken ikinci düzeltme: ret, `alias-exists` (§6). Operatör önce eski takma adı o hesabın kartından Kaldır'ır, sonra tekrar dener. Eski takma adı aynı işlemde sessizce kaldırmak seçilmedi: öbür hesabın bağlamasını operatöre sormadan keserdi. İndekse çarpan yarış 409 olur, 500 değil (§9).
- (doğrulamada eklendi) İtişte "kilit okumadan önce" biçimi (§10): iki geçişin maliyeti 500 satırlık ölçüme dahil edilir.

## 21. Açık riskler

- **Takma ad başka bir gerçek hesabı yakalamaz** (S5). Sohbet hiç yönlendirilmez; farklı telefonlu form ayrı müşteri olur ve kartta uyarı verir; Shopper telefon kanıtı ister. Shopper yollarında takma ad, eski yazımla gerçek bir hesabın asıl kaydı varken de yedektir (S5 kural 5, karar: Claude, Görev 20); bağ yalnız R'nin telefonunu OTP ile kanıtlayan Shopper'a kurulur, `Shopper.Phone` tekildir, eski yazımın öbür sahibi R'ye bağlanamaz; iki aday da kanıtlanırsa olağan aday kazanır. Kalan dar pencere: düzeltmeden önce yerel T'si olan, yönlendirmeyi henüz çekmemiş bilgisayarda gerçek eski yazımlı hesabın sohbet satışı Id yoluyla R'ye düşer (§9 "Kalan risk", kabul).
- **Çok lisanslı kiracıda form yeniden yazımı kiracı genelidir.** Form akışı kiracı başına, düzeltme kaydı lisans başınadır. L1'deki T→R düzeltmesi aynı kiracının L2 masaüstlerine de form akışında R'nin adıyla iner; L2 o kişiyi düzeltmemişse yeni kurulan bir L2 bilgisayarında kişi iki satır görünebilir (eski yazımlı satır ve R adlı satır). Seyrek; L2'de aynı düğmeyle düzeltilir. Akışa lisans parametresi eklemek masaüstü sürümü isterdi. Kabul (sahip kararı, 23.12: "böyle kalsın"); davranışı bir test sabitler.
- **Eski yazımla telefonsuz yeni form ayrı müşteri olur** (S5 kural 2). Aynı kişiyse operatör masaüstünde Seçilenleri Birleştir ile bağlar. Kabul.
- **T'nin farklı telefonlu eski formu yeni bilgisayarda ayrı müşteri açar** (doğrulamada bulundu). Kişi formu önce yanlış telefonla doldurup sonra düzelttiyse, düzeltmeden önceki o form T'ye katılmıştı ama telefonu T'ninkinden de R'ninkinden de farklıdır: listeye girmez, çakışma işareti alır. Eski bilgisayarlarda verisi R'de kalır; yeni bilgisayarın oynatması onu ayrı yanlış yazımlı müşteri olarak açar ve itiş yeni asıl kayıt yapar. Karşılık: önizleme sayıyı gösterir (`otherPhoneForms`), kartta uyarı görünür; aynı kişiyse Seçilenleri Birleştir. Listeye almak S5 kural 6'yı çiğneyebilirdi (form başka birinin olabilir). Kabul (karar: Claude, doğrulamada).
- **R'nin telefonu değiştikten sonra eski numarayla gelen yeni form** ayrı müşteri olur ve "başka biri kayıt oldu" uyarısını yanlışlıkla verir. Önceki formlar listede olduğu için etkilenmez (§9 #6). Seyrek; kabul.
- **Eski yazımla Shopper'a kaydolan başka bir kişi** (eski yazımla asıl kayıt yokken) geçici satır almaz, bağı beklemede kalır; panelde ancak yayıncının bilgisayarı onu sohbette görünce belirir. Bugün adayı olan ama kanıtı olmayan kayıtla aynı davranış (§9 #3). Kabul.
- **Yanlış hedef ya da ters yön geri alınamaz.** Arama her çifte açık ve S6 ile siparişli T de düzeltilebilir; ters yönde etkin hesap kopya olur, siparişleri öbürüne geçer. Kalkanlar: satır ve kişi düzeyi telefon reddi (S3), hesap başına sipariş ve dosya sayıları, yön uyarısı (ret değil), sohbet siparişi notu, yan yana önizleme, onay, denetim.
- **T sohbette gerçek bir hesapsa** (S6 + S5 kural 1): siparişleri R'ye geçer ama o hesabın sonraki sohbet satışları yeni müşteri açar. Önizleme notu Seçilenleri Birleştir'i önerir. Kabul.
- **R iki açık kargo dosyasıyla kalabilir** (S6). Dosyalar birleşmez; sunucu ve masaüstü kararı kişinin bütün açık dosyalarına uygular, masaüstü penceresi uyarır, önizleme söyler. Kabul (karar: Claude).
- **Siparişler eski yazımı taşır** (S6): `Order.Username` tarihîdir. Kart, liste ve genel arama kimlik kuralıyla R'yi gösterir (§7); masaüstü etiketlerinde ve sipariş satırlarında eski yazım görünür. Kabul.
- **Müşteri kilidi itişe gecikme ekler.** Yalnız güncellenen satırlarda, paylaşımlı kipte; bütçe §10'da ölçülür.
- **Gönderilmemiş çevrimdışı düzenleme** R'deki eski damgayı geçebilir; seçilen birimler korunur.
- **Üçüncü üye temsil satırı olabilir** (Q14, kabul).
- **Shopper eski yazımı gösterir** (Q10, kabul).
- **Form gönderimi silinmez;** ayrı hukuk kararı.
- **Kart başlığı değişir** (Q9, kabul; onayda söylenir).
- **Paket T'de, alacak R'de** karışık durumu: gelecekte eşitlikle birleştiren bir okuyucu bozulur. Gerileme testi korur.
