# Birleşik müşteri: bağlı hesaplar her ekranda tek kişi — tasarım

Tarih: 2026-12-21 · Durum: sahip kararı bağlayıcı (seçenek 1 + iki koruma). Masaüstü 0.9.16 bu işi bekler. Dallar: sunucu + WPF `fix/birlesik-musteri-grup` (bu ağaç), panel `OrderDeck-Mobile` `grup-okuma` ağacı. Teşhis: `codex-pm/birlesen-musteri/teshis.md`. Satır numaraları bu dalın tabanındaki `master`'a (`615312ca`) göredir.

## 1. Amaç ve neden

21.12'de bir müşteri formda kullanıcı adını alt çizgisiz yazdı. Form kaydı (telefon var, 0 sipariş) sohbet kaydıyla (telefon yok, 77 sipariş) eşleşmedi. Sahip ikisini "Seçilenleri Birleştir" ile bağladı ama birleşik kartta etiketler görünmedi.

Birleştirme yalnız `GroupId` yazar (`OrderDeck.Core/Storage/Repositories/CustomerRepository.cs:561`). Kart ise etiketleri tek satırdan okur (`CustomerDetailViewModel.cs:478,483` → `LabelRepository.cs:891,1056`). Kargo, Elle gir, iade ve panel de tek satırdan okur. Ödeme isteği, banka eşleşmesi ve arama listesindeki toplam ise grubu doğru görür.

Bu iş "kişi" kuralını bütün okuma yollarına yayar. Kuralın sonradan çiğnenmesini bir kural testi engeller.

## 2. Bugünkü durum (kodla)

**Kişinin tanımı iki yerde zaten var.**
- WPF: `PaymentPersonSql.ReadMembers` (`OrderDeck.Core/Storage/Repositories/PaymentPersonSql.cs:24-37`). Sorgu `WHERE GroupId = @groupId OR Id = @customerId` (:30). Önce Id, `CustomerIdSql.Resolve` ile güncel kayda çözülür (`CustomerRepository.cs:764-767`). Grup kuralı tek yerdedir (`OrderDeck.Core/Customers/CustomerGroup.cs`): boş ya da yalnız boşluk değilse gruplu sayılır, eşitlik ham ve ordinaldır. Sahip satırını `PaymentOwnerRule` seçer (`OrderDeck.Core/Customers/PaymentPerson.cs`): GUID ve gönderilebilir, silinmemiş, geçerli TR telefonu, Id.
- Sunucu: `PersonMembership.GroupMembersAsync` (`OrderDeck.LicenseServer/Services/CustomerSync/PersonMembership.cs:24`) asıl kayıtları döner, silinmişler dahil, kopyalar hariç. Bunu kullananlar: `PersonBalance.MembersAsync`, `PaymentExpectationReader.ReadPersonAsync` (`Services/Bank/Expectations/PaymentExpectationReader.cs:726-738`) ve `PaymentPersonResolver`. Kopyaları `CustomerIdResolver.CopiesOfAsync` verir (`Services/CustomerSync/CustomerIdResolver.cs:87`). İndeks var: `(LicenseId, GroupId)`, `MergedIntoId IS NULL` süzgeçli (`Data/LicenseDbContext.cs:1040-1043`).

**Bugün tek satırdan (artı kopyalardan) okuyan yollar:**
- WPF kartı. Toplamlar (`CustomerDetailViewModel.cs:234-235`), telefon ve adres (:244-246), çekilişler (:258), açık kargo uyarısı (:263), etiketler (:478, :483) ve bakiye anahtarı (:385) tek satırdan gelir.
- WPF kargo. `ShipmentService.AttachAndDecide` (`OrderDeck.Core/Sales/ShipmentService.cs:143-162`) → `GetUnattachedByCustomer` (`LabelRepository.cs:1029-1041`). Eşik `GetAllOpenByCustomer` ile hesaplanır (:199), karar havuzu da onunla kurulur (:284).
- Elle gir, WPF tarafı: `SalesEditRouter.cs:1366-1367` ve dekont adımı (:1680). Başka üyenin siparişi varsa yalnız ön işaret kapanır (`DekontEkleViewModel.ManualShipment.cs:505-512`).
- Elle gir ve mod On kargo adımı, sunucu tarafı: `SalesCommandScope.AttachCandidates` (`Services/Sync/Commands/SalesCommandScope.cs:384-388`, `o.CustomerId == customerId`) ve `LicensesSalesController.cs:322`. Kargo kararı müşteri kilidiyle çalışır (`ShipmentDecisionCommandHandler.cs:99`).
- İade. Arama kişileri ayrı döner (`Services/Returns/ReturnQueries.cs:76-123`). Seçenekler satır + kopya okur ve yorumu açıkça "aynı kişi grubundaki ayrı müşteriler taranmaz" der (:129, :145-152). Değişim notları (:219-221) ve kayıt doğrulaması (`ReturnService.cs:226-234`) da aynı kapsamdadır.
- Panel müşteri listesi `Orders.CustomerId` ile gruplar (`Controllers/Panel/PanelCustomersController.cs:173-174`). Kopya Id'li siparişler bile ayrı satır olur. Kart da satır kapsamındadır (:478, aktif kargolar :564).
- Panel yayın dışı satış eylemleri satır + kopya okur (`PanelOffBroadcastSalesController.cs:183-185`; `CancelUnshippedCommandHandler.cs:102`).
- Basılan Etiketler araması yalnız kod, görünen ad ve etiketteki kullanıcı adında arar (`PrintedLabelsViewModel.cs:250`).

**Banka kargo yolu kişiyi görür ama dosyayı satır başına tutar.** Adaylar kişinin bütün kayıtlarından gelir (`ShippingStepCandidates`). Seçilen siparişler satıra göre `own`/`others` diye ayrılır (`ShippingStepDecisionService.cs:433-434`). Öbür satırlar için kardeş adım açılır (`NewSibling`, :734). Sonuçta kargo dosyası satır başına kalır. Bu iş aynı deseni izler (§7.1).

**Otomatik gruplama da var.** Kayıt formu aynı telefonlu satırları gruba bağlar (`CustomerRepository.cs:1280-1300`). Telefon doğrulanmamıştır (`PaymentMatchReconciler.cs:166`). Prod'da yüzlerce grup var (`CustomerGroupingJob.cs` özeti: 570 damgasız grup). Yani bu iş yalnız elle birleştirilenleri değil, bütün grupları "tek kişi" yapar (§9.2, §12).

## 3. Sahip kararları (bağlayıcı, 21.12)

- Seçenek 1: `GroupId` ile bağlı satırlar, etiket, sipariş, kargo, iade ya da bakiye okuyan her ekranda tek kişidir.
- Tek ortak "kişinin kayıtları" sorgusu kullanılır. Tek satırdan okumayı yakalayan bir kural testi yazılır.
- Veri taşınmaz. "Ayır" bugünkü gibi tam geri almadır.
- İki koruma: (1) birleştirme onayında ad, telefon ve adres yan yana gösterilir; iki farklı telefon ya da iki farklı adres varsa kırmızı uyarı çıkar. (2) Kargo ekranında hangi hesaptan kaç etiket olduğu görünür.
- Ret: alt çizgiyi ya da noktayı yok sayan otomatik eşleşme. "Benzer ad var, bağlansın mı?" önerisi bu işin kapsamında değil; sahip onu ayrıca onaylamadı.
- Teslim: sunucu deploy + panel + masaüstü 0.9.16.

## 4. Hedefler, hedef dışı, ters hedefler

- **Hedef:** bağlı hesapların hangisinden açılırsa açılsın aynı etiketler, toplamlar, kargo havuzu, iade seçenekleri ve bakiye görünür. WPF, sunucu ve panel aynı kişiyi görür.
- **Hedef dışı:**
  - kimlik anahtarı (`IdentityKey`) ya da form eşleşme kuralı değişikliği;
  - etiket veya dosya taşıma;
  - yeni ödeme ya da bakiye kipi (satır/havuz kipi kuralları aynen kalır);
  - benzer ad önerisi;
  - dekont eşleştirici (`PaymentMatcherService.cs:61`), çünkü dekont kaldırılacak.
- **Ters hedef:**
  - "Ayır" sonrası bir hesabın etiketinin öbür hesabın dosyasında kalması;
  - silinmiş (KVKK) bir üyenin telefonu ya da adresinin karta veya koliye taşınması;
  - iki bilgisayarın ya da WPF ile sunucunun aynı kişiye farklı temsil satırı seçmesi;
  - yanlış gruplanmış iki gerçek kişinin kolisinin operatör görmeden tek karara bağlanması.

## 5. Kavramlar

- **Kişi:** bir satırın güncel kaydı ve `CustomerGroup` kuralıyla aynı `GroupId`'yi taşıyan bütün satırlar. Silinmiş üyeler de kişiye dahildir ama işaretlidir.
- **Canlı üye:** `PurgedAt` boş üye.
- **Sipariş anahtarları (sunucu):** üyelerin asıl kayıtları ve bunların `MergedIntoId` kopyaları, "N" hex. Yerelde kopya kalmaz, çünkü `MoveReferences` etiketi taşır (`CustomerSyncRepository.cs:520-541`). Yerelde üye Id'leri yeterlidir.
- **Temsil satırı:** WPF'te `PaymentPerson.OwnerId`. Sunucuda aynı kuralın aynası: önce canlı üye, sonra geçerli TR cep telefonu olan, sonra küçük harf "N" Id, ordinal. Sunucudaki her satır GUID'dir ve gönderilebilirdir; WPF sırasının ilk anahtarı ("GUID + `IsServerAcceptable`") sunucuda hep doğrudur, sunucunun sırası fiilen silinmemiş → telefon → Id'dir. Bu yüzden iki kural, senkron yakınsadıktan sonra aynı satırı seçer. Panel liste satırının ve iade aramasının Id'si bu satırdır. Para yazımı bu satıra **taşınmaz**: bakiye anahtarı bugünkü gibidir (§6), iade alacağı siparişin kendi satırına yazılır (§7.3). Gerekçe: "Ayır" tam geri alma kalsın; Ayır'dan sonra hiçbir hesabın parası öbür hesapta kalmasın.
  - **Telefon kuralı farkı (denetimde bulundu):** iki `IsValidTr` aynı değil. Masaüstü (`OrderDeck.Core/Customers/PhoneNormalizer.cs:36`) abonenin 5 ile başlamasını ister; sunucu (`Services/IntakeForm/PhoneNormalizer.cs:21`) istemez. `+90212…` gibi sabit hat sunucuda geçerli, masaüstünde geçersiz sayılırdı ve iki taraf farklı temsil satırı seçerdi. **Uygulayıcı kararı:** sunucu aynası masaüstü kuralının birebir kopyasını kullanır (abone 5 ile başlar); kayıt formunun normalizer'ı değişmez (başka akışları etkiler). Aynalar ortak vektörlerle sınanır: mevcut `OrderDeck.Tests/Customers/PaymentOwnerRuleVectors.json` sunucu testine bağlanır, dosyaya "sabit hat" telefon sembolü eklenir.
  - **Kısa süreli fark:** henüz itilmemiş taze form satırı (telefonlu) WPF'te sunucudan önce sahip olur. Ödeme isteğindeki `customer-not-synced` davranışının aynısıdır; itiş yakınsayınca kapanır.

## 6. Ekran ekran kapsam

| Ekran / yol | Kapsam | Gerekçe ve kod |
|---|---|---|
| WPF müşteri kartı: etiketler (yayın içi ve tümü), başlık adet/tutar, çekilişler, açık kargo uyarısı | **kişi** | Hatanın kendisi (`CustomerDetailViewModel.cs:234-235,258,263,478,483`). Toplam, arama kartıyla aynı olur: `Members.Sum` (`CustomerSearchViewModel.cs:98`). |
| WPF kartı: ad, telefon, e-posta, adres | **kişi** (gösterim) | Önce açılan satırın değeri; boşsa sahip sırasıyla ilk canlı üyenin değeri. Silinmiş üyeden hiçbir alan alınmaz (`PaymentPerson.ContactPhone` ile aynı ilke). Değer başka hesaptan geliyorsa yanına "(@hesap kaydından)" yazılır. Gerekçe: B'den açılan kartta adres ve telefon yoktu (teşhis). |
| WPF kartı: TCKN, not | satır | TCKN KVKK'da hassas alandır, başka hesaptan taşınmaz; not açılan hesaba yazılır. İkisi de sahibin listesinde yok. |
| WPF kartı: kara liste gösterimi | satır (değişmez) | Birleştirme kara listeyi bütün üyelere yayıyor (`CustomerRepository.cs:565`), kartın düğmesi de bütün gruba yazıyor (`CustomerService.cs:160-173`); üyeler zaten aynı durumdadır, yeni gösterim kuralı gerekmez. |
| WPF kartı ve panel: bakiye | anahtar **değişmez** (A2), öbür üyeler **kişi** | Anahtar bugünkü gibidir: WPF'te açılan GUID satırı (`CustomerDetailViewModel.cs:381-388`), panelde açılan kartın asıl kaydı (`WpfCustomerProjectionId`, `PanelCustomersController.cs:506`). Panel listesi kişi başına tek satır döndüğü ve satırın Id'si temsil satırı olduğu için listeden açılan panel kartında anahtar fiilen temsil satırıdır (`MusterilerScreen.tsx:332`); bu A2'de sorulur. Satır kipinde **bakiyesi gösterilen satır dışındaki bütün üyelerin** sıfır olmayan bakiyeleri bilgi olarak listelenir ("Diğer hesaplardaki bakiye"); `members[]` iki kipte de döner (`PanelCustomerBalanceController.cs:92-130`). Böylece hangi satırdan açılırsa açılsın kişinin bütün bakiyesi görünür. Havuz kipi değişmez. |
| WPF arama listesi kartı | kişi (değişmez) | Zaten kişi (`CustomerSearchViewModel.cs:239-256`). Çift tıklamayla hangi satır açılırsa açılsın kart aynı olur. |
| Kargoya ekleme, dekont kargo adımı, eşik ve karar (mod Off) | **kişi** (dosya satırda) | `ShipmentService.cs:143-162,199,284`. Yazma kuralı §7.1. |
| Mod On kargo adımı (`attach-shipment`) ve kargo kararı (`shipment-decision`) | **kişi** (sunucu) | `SalesCommandScope.cs:384-388`, `ShipmentDecisionCommandHandler.cs:99`. Bütün üyelerin kargo kilidi alınır (§7.1). |
| Elle gir adayları (WPF ve sunucu) | **kişi** | `SalesEditRouter.cs:1366-1367`, `LicensesSalesController.cs:322`. "Başka üyede sipariş var" ön işaret kapatması kalkar (`DekontEkleViewModel.ManualShipment.cs:505-506`). |
| İade: arama, seçenekler, değişim notları, kayıt | **kişi** (yazım siparişin satırında) | `ReturnQueries.cs:76,136-152,219-221`, `ReturnService.cs:205-234`. Arama kişi başına tek satır döner (Id = temsil satırı). Seçenekler kişinin bütün canlı hesaplarının siparişlerini listeler; kişinin birden çok hesabı varsa her satırda hesabın tanıtıcısı görünür. Yazım kuralı §7.3. WPF'te iade ekranı yok, sonuç eşitlemeyle iner. |
| Panel müşteri listesi | **kişi** | `PanelCustomersController.cs:173-174`. Tek satır, Id = temsil satırı. Platform süzgeci bugünkü gibi siparişe uygulanır; kişi, eşleşen siparişlerin toplamıyla görünür. `GroupBy` sonrası her şey (süzgeç, sıra, imleç, sınır) zaten bellekte koşuyor (:166-276); kişiye eşleme süzgeçlerden **önce** yapılır ve `activeWithinDays`, min/max tutar, min/max sipariş **kişi toplamına** uygulanır. Platform süzgeci açıkken projeksiyonlar süzülmüş okunuyor (:200-202); grup haritası bu yüzden ayrı ve süzgeçsiz okunur. Kiracının birden çok lisansı olabilir (`licenseIds`): kişi anahtarı (LicenseId, GroupId)'dir. |
| Panel müşteri kartı | **kişi** | `PanelCustomersController.cs:478,564`. Herhangi bir üyenin ya da kopyanın Id'si aynı kartı açar. Bugünkü kartın sipariş sorgusu kopya Id'li siparişleri de almıyor (`o.CustomerId == customerId`); kişi kapsamı kopyaları da ekler. |
| Shopper uygulaması: sipariş listesi ve bakiye | satır (değişmez, **sahibe soru A2**) | Sipariş listesi bağlı tek satırdan, kopyasız okur (`ShopperBroadcastersController.cs:239`); bakiye satır kipinde bağlı satırın asıl kaydından (`ShopperBalanceController.cs:70-90`). Bu iş Shopper'a dokunmaz. İade alacağı siparişin satırına yazıldığı için (§7.3) Shopper, bağlı satırın siparişinin alacağını görür. Panelde listeden açılan kartta Bakiye Ekle temsil satırına yazar (§6); Shopper başka satıra bağlıysa o bakiyeyi görmez: sahibe sorulur (A2). |
| Panel yayın dışı satış: iptal listesi ve toplu iptal | **kişi** | `PanelOffBroadcastSalesController.cs:183-185`, `CancelUnshippedCommandHandler.cs:102`. Kişinin birden çok hesabı varsa her iptal satırında hesabın tanıtıcısı görünür (koruma 2'nin iptal hâli). |
| Yayın dışı satış yazımı (WPF ve panel) | yazma kuralı §7.2 | `CustomerDetailViewModel.cs:706`, `PanelOffBroadcastSalesController.cs:322`. |
| Basılan Etiketler araması | **kişi** | `PrintedLabelsViewModel.cs:250`. Arama, etiketin kişisindeki bütün üyelerin kullanıcı adı, ad soyadı ve normalize telefonuyla da eşleşir. Liste kapsamı oturumdur, değişmez. |
| Ödeme isteği, banka eşleşmesi, banka kargo adımı adayları, dönem raporu | kişi (değişmez) | Zaten kişi. Dönem raporunun `GroupId.Trim()` farkı (`PeriodReport.cs:163-164`) sahibin listesinde değil; bu işte dokunulmaz. Banka kargo adımının seçim ekranı bugün de kişinin bütün hesaplarının siparişlerini listeler ama hesabı göstermez (`MainShellViewModel.BankShipping.cs:97-99`): koruma 2 oraya da eklenir (§9.2). Banka adımının eşik sorusu kişi havuzundan okunur, karar satırda kalır (§7.1). |
| Satır kalanlar | satır | Sohbetten etiket yaratma (yazan hesap), müşteri senkron itişi, KVKK silme, `MoveReferences`, ödeme işinin `CustomerId`'si, bakiye defteri satırları, basılmamış yayın dışı etiket listesi (`OffBroadcastLabelsViewModel.cs:86`: basım listesi hesabı gösterir), panel genel sipariş araması, dekont eşleştirici. |

## 7. Yazma kuralı

### 7.1 Kargo dosyası satırda kalır, havuz kişinindir

- Her etiket kendi satırının açık dosyasına bağlanır. Dosya yoksa açılır. **Boş dosya kuralı (denetimde düzeltildi):** bir üye için dosya yalnız bağlanacak etiketi varsa açılır; açılan satır da buna dahildir. Tek istisna bugünkü davranıştır: kişide hiç açık dosya yoksa ve bağlanacak etiket de yoksa açılan satırın dosyası açılır (`GetOrCreateOpenShipment`, "boş dosya da kalıcıdır", `LocalShipmentEditor.cs:74`). Gerekçe: olaydaki A'dan (0 etiket) her kargo, B'nin dosyasının yanında A'ya boş bir Pending dosya bırakırdı; kart "2 açık kargo dosyası" der, "Kargola" boş dosyayı da kargolanmış yapardı. Yönerge (Beklet/Alıcı öder) açılan satırın dosyasına, o yoksa kişinin en yeni açık dosyasına verilir. Etiket sayısı 0 olan açık dosyalar hesap dökümlerine ve "N açık dosya" sayımına girmez.
- Eşik ve kargo kararı, kişinin canlı üyelerinin bütün açık (Pending/Held) dosyalarını tek havuz sayar. Bu, bugünkü U12 kuralının (aynı müşterinin birden çok açık dosyası tek havuzdur, `ShipmentService.cs:284`; `ShipmentDecisionCore`) kişiye genişletilmesidir. "Kargola", "Beklet" ve "Alıcı öder" kararları kişinin bütün açık dosyalarına birlikte uygulanır.
- Neden satırda: "Ayır" tam geri alma kalsın. Ayırınca her dosya ve etiketi kendi hesabında kalır, havuz kendiliğinden bölünür. Banka yolu da dosyayı satır başına tutuyor (§2). Tek dosyaya bağlamak, ayırmadan sonra karışık bir koli bırakırdı.
- Sunucuda `attach-shipment`'ın adayları ve açık dosyaları kişiden okunur. `ShipmentBindCore.BindAsync` üye başına çağrılır (`Services/Sync/Commands/ShipmentBindCore.cs`). Komutun önerdiği dosya Id'si (`proposedShipmentId`) bu komutun açtığı ilk dosyaya verilir: açılan üyeye dosya açılıyorsa ona, açılmıyorsa üye sırasındaki ilk yeni dosyaya. Öbür yeni dosyaların Id'lerini sunucu üretir; tekrar güvencesi komut kimliğindedir. Yanıt bağlanan **bütün** dosyaları taşır; istemci yanıtın dosyalarını zaten yerele yazar (`SalesCommandClient.cs:139`, `ApplyShipments: true`), böylece eşik ve döküm yeni dosyaları da görür. Yanıtın `Pool` alanı kişi havuzudur.
- **Kilit kuralı (denetimde düzeltildi):** kilitler tek çağrıda, sıralı alınır: `ActionMembers` ∪ {açılan anahtarın asıl kaydı} (bağlamada) ya da ∪ {hedef dosyanın sahibinin asıl kaydı} (kararda). Gerekçe: hedef dosya grubun silinmiş bir üyesine ya da kopya anahtara aitse sahibinin `ship:` kilidi bugün alınıyor (`ShipmentDecisionCommandHandler.cs:97-99`); kişi kümesine geçince düşmemeli, yoksa aynı satırda çalışan banka adımı (`PaymentShipmentStepRunner.cs:441`) yarışır. Kilit altında kişi yeniden okunur; `ActionMembers` ya da `ActionOrderKeys` değiştiyse `stale` döner. Kilitten sonraki bütün yüklemeler (açık dosyalar, adaylar) kilit altında okunan kapsamla yapılır.
- `ShipmentDecisionCore`'a havuz kapsamı parametresi eklenir. Banka adım koşucusunun **kararı** bugünkü satır kapsamında kalır, çünkü her satır için kendi kardeş adımını açıyor; iki karar birbirinin dosyasını kapatmasın.
- **Banka adımının eşik sorusu kişi havuzundan (denetimde eklendi):** bugün eşik satır havuzundan soruluyor (`PaymentShipmentStepRunner.cs:1024-1028`, `ShippingStepDecisionService.cs:416`). Masaüstü ve Elle gir kişi havuzunu kullanınca aynı kişi için biri "eşik doldu", öbürü "dolmadı" derdi. Eşik sorusu kişinin canlı üyelerinin açık dosyalarının toplamından okunur (salt okuma); karar yine yalnız adımın satırına uygulanır, öbür satırların kardeş adımları kendi kararını verir.
- **Kişi kapsamlı karar tam iki yerdedir (denetimde netleşti):** WPF `ShipmentService.ApplyDecision` (`ShipmentService.cs:265-292`) ve sunucuda `ShipmentDecisionCommandHandler` (`:96-109`; bugün tek müşteri kilidi alıyor, `:98`). Panel `shipment-decision` ya da `attach-shipment` göndermez, `PanelShipmentsController`'ın POST'u yoktur; panelin tek kargo kararı banka kargo adımıdır (`ShippingStepDecisionService.cs:653` → `ShipmentDecisionCore`) ve satır kapsamında kalır. Masaüstünün kişi kapsamlı kararı, bir banka adımının beklediği dosyayı kapatırsa bu durum bugün de karşılanıyor (`PaymentShipmentStepRunner.cs:134`: adımın açık dosyası kalmadıysa).
- **Eski masaüstü kişi kapsamı almaz (denetimde düzeltildi, §12):** `attach-shipment`, `shipment-decision` ve Elle gir aday ucu kişi kapsamını yalnız istemci sürümü `CustomerPersonScope:DesktopMinClientVersion`'ı (0.9.16) karşılıyorsa uygular; sürüm bilinmiyorsa satır kapsamı (kapalı-hata). Gerekçe: 0.9.15'te birleştirme onayı ve hesap dökümü yok; sunucu önce deploy edilince o bilgisayarlar korumasız kişi kapsamlı bağlama ve karar alırdı.

### 7.2 Yayın dışı satış hangi hesaba yazılır

- Satış, kişinin **satış hesabına** yazılır: canlı ve sunucuya gönderilebilir üyeler arasında son etiketi (`AddedAt`) en yeni olan. İptal edilmiş, geçici yedek ve kargo ücreti satırları sayılmaz; iki ayna (WPF etiket, sunucu sipariş) aynı süzgeci uygular. Hiç etiket yoksa açılan satır yazılır (gönderilebilirse); o da olmazsa sahip satırı.
- **Sonucu bilinmeyen satış önce gelir (denetimde eklendi):** WPF, sonucu bilinmeyen `add-sale` niyetini müşteri Id'siyle tutuyor ve aynı müşteriye ikinci satışı `OffBroadcastSalePending` ile durduruyor (`SalesEditRouter.cs:1248,1271,1288`). Kişinin herhangi bir üyesinde böyle bir niyet varsa satış hesabı o üyedir. Aksi hâlde B'deki bekleyen satıştan sonra A'ya yeni bir etiket inince kural A'yı seçer, koruma A'da bir şey bulamaz ve aynı satış ikinci kez gidebilirdi.
- Gerekçe: etikete basılan kullanıcı adı müşterinin alışverişte gerçekten kullandığı hesap olur. Olaydaki müşteride bu `@inci_ali_kartal`'dır, formdaki hatalı ad değil. Okumalar kişi kapsamında olduğu için siparişin hangi satırda durduğu artık hiçbir ekranı bölmez.
- Çekmece hesabı açıkça yazar: "Satış Instagram @inci_ali_kartal hesabına yazılır." Seçici yoktur. Değerlendirilip reddedildi: hesap seçici. Kural belirlenimlidir, metin hesabı gösterir; yanlış birleştirmeyi önlemek koruma 1'in işidir. Birleşikken yazılan satış Ayır'dan sonra yazıldığı hesapta kalır (A4).
- Sunucuda `sales-actions` yanıtına `saleCustomerId` eklenir. Panel satışı bu Id'nin yoluna gönderir. `off-broadcast-sales` uç sözleşmesi değişmez. Eski panel açılan Id'ye yazmaya devam eder, bugünkü davranış budur.
- İki bilgisayar aynı anda farklı satış hesabı seçebilir. Okumalar kişi kapsamında olduğu için bu zararsızdır.
- **Yalnız mod On (denetimde netleşti):** `sales-actions` mod On değilse kapalı döner (`PanelOffBroadcastSalesController.cs:173-178`); WPF'te düğme mod Off'ta gizlidir (`CustomerDetailViewModel.cs:688-689`). Satış hesabı yalnız mod On'da gerekir.
- **Uygulayıcı kararı (WPF):** WPF `sales-actions` çağırmaz; satışı `add-sale` komutuyla gönderir (`SalesEditRouter.cs:1231`). Satış hesabını aynı kuralla yerelde seçer (`SaleAccountRule`, Core). Mod On'da siparişler her bilgisayara indiği için yerel küme sunucununkine yakınsar; kalan fark yukarıdaki madde gereği zararsızdır. Sunucunun `saleCustomerId`'si yalnız paneli besler. Kuralın iki aynası aynı test vakalarıyla sınanır.
- **Uygulayıcı kararı (panel tekrarı):** panelin satış niyeti, ilk gönderimde seçilen `saleCustomerId`'yi saklar; yeniden deneme aynı yola gider. Aksi hâlde aynı `requestId` başka müşteri yoluna gidip `content-conflict` alırdı.

### 7.3 Diğer yazımlar

- **İade (denetimde değişti):** paketin çapası, alacağı ve değişim notları **paketteki siparişlerin sahibi üyedir** (siparişin `CustomerId`'sinin asıl kaydı), temsil satırı değil. Gerekçe: temsil satırına yazılsaydı satır kipinde B'nin ürününün alacağı A'ya düşer, B'den açılan kartta ve Shopper'da görünmez, Ayır'dan sonra da A'da kalırdı; sahibin "Ayır tam geri almadır" kararıyla çelişir.
  - Seçenek yanıtının `customerId`'si kişiyi tanıtır (temsil satırı); panel kayıtta bu alanı göndermeye devam eder (`IadeGeldiScreen.tsx:66,373`). Sunucu kişiyi bu Id'den çözer, çapayı satırlardan bulur.
  - Bir pakette iki hesabın siparişi varsa kayıt 409 `return-mixed-accounts` ile reddedilir: "Bu pakette birden çok hesabın siparişi var. Her hesabın ürünlerini ayrı paket olarak kaydet." Eski panel bilinmeyen kodu sunucunun metniyle gösterir (`IadeGeldiScreen.tsx:207`, `problemMessage`). Böyle paket nadirdir (yayın dışı satış son etiketin hesabına yazılır, §7.2); sahibe sorulur (A4).
  - Kilitler tek `StockCancellationPolicy.LockCustomersAsync` çağrısında alınır: ön okumanın müşterileri ∪ kişinin `ActionMembers`'ı (`StockCancellationPolicy.cs:242-252`). İkinci bir kilit çağrısı, iade ile bağlamanın aynı kilitleri ters sırayla almasına yol açardı. Kilit altında kişi yeniden okunur; üyelik değiştiyse `stale` döner.
  - İade mesajının telefonu (`ReturnNotificationJob.cs:308-318`): önce çapanın geçerli ve WhatsApp izinli telefonu; yoksa kişinin canlı üyelerinden temsil sırasıyla ilk geçerli ve izinli telefon. `PaymentPerson.ContactPhone` ile aynı ilke; silinmiş üyeden asla. Gerekçe: olaydaki gibi sipariş telefonsuz hesaptaysa mesaj hiç gitmezdi.
- Bakiye Ekle (WPF) ve panel bakiye işlemleri bakiyesi gösterilen satıra (anahtara, §6) gider; bu iş anahtarı değiştirmez.
- İptal siparişin kendi satırında kalır, değişmez.
- Kartta telefon ya da adres düzenlemesi, değerin gösterildiği satıra yazılır; değer boşsa açılan satıra. **Denetimde netleşti:** kartta bugün telefon ya da adres düzenleme komutu yok, yalnız not var (`CustomerDetailViewModel.cs:491`, `SaveNotes`). Bu kural ileride eklenecek düzenleme içindir; bu işte değişecek kod yoktur.

## 8. Ortak sorgu

**WPF.** Tek giriş `CustomerRepository.GetPerson(string id, DbWrite? write = null)` olur. Bugünkü `ReadPaymentPerson` ile aynı tanımdır (`PaymentPersonSql.ReadMembers`) ve `PaymentPerson` döner (`LeasedId`, `Members` ile `Purged` işaretleri, `MemberIds`, `OwnerId`). Sözleşme şudur: ödeme ve ekranlar aynı kişiyi görür. Yeni bir normalize yok.

Depolar kişi metotları kazanır. **Bu metotlar ham Id listesi almaz, `PaymentPerson` ve küme seçimi alır** (`PersonSet.History` = `MemberIds`, `Action` = `ActionMemberIds`, `Server` = `ServerMemberIds`; `PaymentPerson.IdsOf(PersonSet)`). Gerekçe (denetimde düzeltildi): ham liste alan metot `GetByPerson([_customerId])` ile tek satıra geri çağrılabilirdi ve kaynak taraması bunu göremezdi. `PaymentPerson` üretimdeki tek yerde kurulur (`CustomerRepository.cs:767`); kural testi `new PaymentPerson(` ifadesinin üretim kodunda başka yerde geçmesini yasaklar (§10). Böylece kural tür düzeyinde zorlanır.
- `LabelRepository.GetByPerson` ve `GetByPersonAndSession`;
- `GetUnattachedByPerson`, satır sonuçları `CustomerId` taşır;
- `ShipmentRepository.GetAllOpenByPerson` ve `CountOpenByPerson` (yalnız en az bir etkin etiketi olan dosyalar, §7.1);
- `GiveawayRepository.GetParticipationsByPerson`.

Bunların SQL örneği hazırdır: `GetPrintedTotal(memberIds)` (`LabelRepository.cs:826-841`). Hesap metni her yerde `CustomerIdentityText.AtHandle` ile kurulur (YouTube'da kanal kimliği değil handle, #596); sorgular bunun için `DisplayName` ve `FullName`'i de seçer. SQL `CustomerId IN @memberIds` olur ve mevcut indeksleri kullanır (`IX_Label_Customer`, `IX_Shipment_Customer_Status`, `IX_Customer_GroupId`). Yazma yollarında üyelik ve etiket okuması aynı `DbWrite` içindedir; ara senkron üye ekleyemez. Kart okumasında `GetPaymentPersonForCard` gibi tek ertelenmiş işlem kullanılır (`CustomerRepository.cs:752-762`). Tek satırlık eski metotlardan çağıranı kalanlar `...ForRow` diye yeniden adlandırılır, çağırıcıları kural testindeki izin listesine bağlanır (§10). **Uygulayıcı kararı:** kişi metoduna geçtikten sonra çağıranı kalmayan satır metodu (`GetUnattachedByCustomer`, `GetAllOpenByCustomer`, `CountOpenByCustomer`, `GetByCustomer`, `GetByCustomerAndSession`, `GetParticipationsByCustomer`) yeniden adlandırılmaz, silinir.

`PaymentPerson` iki üye kümesi kazanır (kural tek yerde):
- `ActionMemberIds`: kargo bağlama, Elle gir, iade, iptal ve satış hesabının üyeleri. Gruplu kişide yalnız canlı üyeler. **Tek üyeli (grupsuz) kişide üyenin kendisi, silinmiş olsa da** (denetim tuzağı: aksi hâlde grupsuz silinmiş müşteri hiç kargolanamazdı; bugün silinmiş satırdan kargo etiketleri bağlıyor, `GetUnattachedByCustomer` silinmişliğe bakmıyor). Gruplu kişide canlı üye hiç yoksa açılan satır.
- `ServerMemberIds`: mod On'da sunucuya gönderilen aday kümesinin üyeleri. Açılan satır GUID değilse yalnız o; değilse `ActionMemberIds` içinden `PaymentOwnerRule.IsOwnerCandidate` olanlar. Gerekçe: gönderilemeyen yerel üyenin `GroupId`'si sunucuya hiç ulaşmaz (`PaymentPerson.cs` sahip kuralı, `ServerCustomerRule`); WPF onların etiketlerini de gönderseydi o kişinin her Elle gir'i `stale` dönerdi.

`ShipmentService` `CustomerRepository`'yi bağımlılık olarak alır; kişi kümesini `GetPerson(id, write)` ile aynı yazma işleminde okur.

**Sunucu.** `Services/CustomerSync/PersonScope.cs` eklenir. Kapsamlı servis (`PersonScopeReader`), çünkü anahtarı yapılandırmadan okur (§8 kill switch):
`ReadAsync(Guid licenseId, string anyKey, CancellationToken ct, bool hold = false, string? desktopUserAgent = null) → PersonScope(CanonicalKey, GroupId, Members[MemberRow], ActionMembers, OrderKeys, ActionOrderKeys, Representative, MemberKey, ScopeKey)`. `desktopUserAgent` masaüstü komut yollarında verilir (sürüm kapısı, aşağıda).

**Anahtar string'dir (denetimde netleşti).** Sunucunun bağlama ve Elle gir yolları ham string anahtar alıyor ve GUID olmayanı ayrıca koruyor (`LicensesSalesController.cs:310-325`, `canReadPayment`); siparişin `CustomerId`'si GUID'siz yerel Id de olabilir. GUID olmayan anahtar tek üyeli kapsam döner: `OrderKeys = [anahtar]`, `Representative = anahtar`. Bu, banka kargo adımının bugünkü kuralıdır (`ShippingStepCandidates.cs:172-181`). **Sunucunun tanımadığı GUID** (henüz itilmemiş taze form satırı) da aynı tek üyeli kapsamı döner, istisna atmaz.

**Henüz itilmemiş üye (denetimde eklendi).** WPF'in sunucu kümesinde olan ama sunucunun tanımadığı ya da gruba henüz bağlamadığı bir üye varsa `attach-shipment` `stale` + daha küçük kümeyle döner, tek yeniden deneme o kümeyi bağlar. Yeniden denemenin kümesi yerel kişi kümesinden küçükse adım şu metni döner: "Kişinin bazı hesapları sunucuda henüz eşitlenmedi. Etiketlerin bir kısmı bağlanmadı; eşitleme bitince yeniden dene." Bugün bu durumda adım sessizce eksik bağlıyordu.

**Kişi metotları `PersonScope` alır.** `SalesCommandScope`'un aday ve açık dosya yüklemeleri, `ShipmentDecisionCore`'un havuzu ve panel uçları ham anahtar listesi değil `PersonScope` alır. Banka satır yolu için ayrı, adı açık bir fabrika vardır (`PoolScope.Rows(...)`); kural testi onu `Services/Bank` dışında yasaklar. `new PersonScope(` yalnız `PersonScope.cs` içinde geçer.

Adımlar (GUID anahtarda):
1. `CanonicalHexOfAsync`: kopya Id'si asıl kayda çözülür; bu `CustomerIdResolver` ile birleşir.
2. Baş satırın `GroupId`'si okunur. Gruplu ise `PersonMembership.GroupMembersAsync` (silinmişler dahil, `hold` ile).
3. `CopiesOfAsync(members)`; `OrderKeys = members ∪ copies` ("N" hex), `ActionOrderKeys` = `ActionMembers` ∪ onların kopyaları. Kopyadan asıl kayda eşleme kapsamın içinde tutulur (`CanonicalOfKey`): üye başına bağlama siparişleri buna göre böler.
4. `Representative`: §5'teki ayna kural.
5. `ScopeKey`: `ActionOrderKeys`'in sıralı birleşimi. Kilit altındaki yeniden okumada bu anahtar karşılaştırılır; yalnız üye kümesine bakmak, arada açılan bir kopyayı kaçırırdı.

`PaymentExpectationReader.ReadPersonAsync` ve `PersonBalance.MembersAsync` aynı `PersonMembership`'te kalır. Üçü de tek üyelik kaynağını kullanır. Mevcut `PaymentExpectationReader.PersonOfAsync` + `PaymentPersonResolver.WithCopiesAsync` zinciri (banka kargo adımı ve Elle gir kanıtı bunu kullanıyor) aynı sonucu verir; yeni yollar `PersonScope`'u kullanır, eski zincir yerinde kalır.

SQL çevirisi:
- Sorgularda yalnız `List<string>.Contains(o.CustomerId)` / `List<Guid>.Contains` kullanılır. EF bunları parametreli koleksiyona çevirir; `ReturnQueries.cs:152`'de zaten böyle kullanılıyor.
- `GroupId` SQL'de BIN2 ile daraltılır, kesin eşitlik bellekte ordinal kurulur (`PersonMembership` deseni). SQL içinde `Trim` ya da C# yardımcısı kullanılmaz.
- 1000'i aşan Id listeleri parçalanır (`ReturnQueries.LoadChunk` deseni).

Panel listesinde sipariş toplamı bugünkü gibi SQL'de `CustomerId`'ye göre çıkar. Kişiye eşleme bellekte yapılır. Kaynak, zaten okunan projeksiyonlar (`LicenseId`, `GroupId` eklenir) artı lisansların kopya eşlemesini (`Id → MergedIntoId`, `IgnoreQueryFilters`) okuyan tek ek sorgudur.

**Kill switch ve sürüm kapısı.** Sunucu yapılandırmasında iki ayar olur (`builder.Services.Configure<CustomerPersonScopeOptions>(builder.Configuration.GetSection("CustomerPersonScope"))`):
- `CustomerPersonScope:Enabled`, varsayılan true. Kapalıyken `PersonScope` bugünkü satır + kopya kümesini döner. Yalnız geri dönüş içindir.
- `CustomerPersonScope:DesktopMinClientVersion`, varsayılan "0.9.16". Masaüstü komut yolları (`attach-shipment`, `shipment-decision`, Elle gir aday ucu) kişi kapsamını yalnız istemcinin `User-Agent` sürümü bunu karşılıyorsa uygular (`ClientVersion.IsAtLeast`, `LicensesCustomerBalanceApplyController.cs:1068-1071` deseni); karşılamıyorsa ya da sürüm bilinmiyorsa satır kapsamı. Panel yolları yalnız `Enabled`'a bakar.

Masaüstünde bayrak yok. **Denetimde kabul edildi:** sunucu anahtarı kapalıyken mod On'daki 0.9.16 `attach-shipment`'ı kişi kümesiyle gönderir, sunucu `stale` + satır kümesiyle döner, mevcut tek yeniden deneme o kümeyi bağlar ve yukarıdaki "eşitlenmedi" metni çıkar. WPF kartı yerelde kişi kapsamlı kalır. Geri dönüş olarak yeterli.

## 9. Korumalar

### 9.1 Birleştirme onayı (WPF, `MergeSelected`, `CustomerSearchViewModel.cs:261-271`)

Onay, `MergeIntoGroup`'tan önce açılan bir çekmecedir. Seçilen kartların bütün satırları sütun sütun gösterilir.
- Başlık: **Müşterileri birleştir**
- Metin: "Bu hesaplar tek kişi sayılacak. Siparişleri, kargoları, iadeleri ve bakiyesi her ekranda birlikte görünecek."
- Her hesap için satırlar: Hesap (Instagram @inci_ali_kartal) · Ad Soyad · Telefon · Adres (adres, ilçe, il) · Sipariş sayısı. Boş alan "—" ile gösterilir. Sahibin kararı ad, telefon ve adresi sayar; sipariş sayısı satırı ve aşağıdaki kara liste bilgisi uygulayıcı önerisidir, ekranın gerçek görüntüsüyle sahibe gösterilir ve istemezse çıkarılır (Görev 15).
- Kırmızı uyarı (telefon): "Dikkat: iki farklı telefon var. Bunlar farklı kişiler olabilir." Canlı hesapların dolu telefonlarının anahtarları ≥2 farklı değerse çıkar. Anahtar `PhoneNormalizer.NormalizeTr` sonucu; o null ise (sabit hat, yabancı numara: `PhoneNormalizer.cs:15-33`) yalnız rakamlar, baştaki "90" ya da "0" atılarak. Gerekçe (denetimde düzeltildi): yalnız `NormalizeTr` iki farklı sabit hattı ya da sabit hat + cep çiftini uyarısız bırakırdı.
- Kırmızı uyarı (adres): "Dikkat: iki farklı adres var. Kargo yanlış adrese gidebilir." Kırpılmış, `tr-TR` harf duyarsız, boşlukları teklenmiş adres + ilçe + il dizeleri dolu ve farklıysa çıkar.
- Bilgi: "Hesaplardan biri kara listede. Birleştirince hepsi kara listeye girer, Ayır bunu geri almaz." Gerekçe: yayılım `CustomerRepository.cs:565`'te; `UnmergeGroup` kara listeye dokunmaz (:770-771).
- Alt metin: "Yanlışsa Müşteriler listesindeki Ayır düğmesiyle geri alabilirsin."
- Düğmeler: [Birleştir] [Vazgeç]. Kırmızı uyarı varsa varsayılan düğme Vazgeç olur.
- Silinmiş üyenin alanları gösterilmez, yalnız "(silinmiş hesap)" yazılır.

### 9.2 Kargo ekranında hesap dökümü

Döküm yalnız havuzdaki etiketler birden çok hesaptan geldiğinde görünür. Metin her yerde noktayla biter. Etiketi 0 olan hesap dökümde yer almaz.
- **WPF eşik çekmecesi** (`ShipmentThresholdDialogViewModel.cs:49-50`, "Bekleyen tüm etiketleri tek koliyle kargolansın mı?") altına şu satır eklenir: "Bu kolide 2 hesabın etiketi var: Instagram @inci_ali_kartal 72 · Instagram @incialikartal 3."
- **Dekont Ekle çekmecesi** (denetimde eklendi): müşteri seçilince, kişinin bağlanacak etiketleri ve açık dosyaları birden çok hesaptan geliyorsa aynı döküm Kaydet'ten önce görünür. Gerekçe: mod Off'ta seçim listesi yok ("Mod kapalı: müşterinin bütün ödenmemiş siparişleri bağlanır.", `DekontEkleDrawer.xaml:25`); Beklet ve Alıcı öder yönergesi çekmece açmadan kişinin bütün dosyalarına uygulanır (`ShipmentService.cs:157-162`, `SalesEditRouter.cs:1736-1743`); eşik dolmazsa eşik çekmecesi de açılmaz. Döküm yerel veriden bir önizlemedir; mod On'da yerel ayna geride olabilir.
- **Elle gir seçim listesi** (`ShipmentOrderSelectionViewModel`): her satırda hesabın tanıtıcısı görünür. Grup başlığında aynı döküm yer alır.
- **Banka kargo adımının seçim listesi** (denetimde eklendi): aynı `ShipmentOrderSelectionViewModel`'i kullanır (`MainShellViewModel.BankShipping.cs:89-99`) ve kişinin bütün hesaplarının siparişlerini listeler, ama satırlar bugün hesap taşımaz. Sunucu `ShippingCandidateDto`'ya sona isteğe bağlı `Handle` ekler (`ShippingStepDtos.cs:125-131`), WPF onu satırın hesabı yapar; alan yoksa (eski sunucu) yerel müşteriden kurar. Havale pilotu açık olduğu için bu ekran bugün kullanılıyor. Panelde banka adımının seçim ekranı yok (`BankShippingSteps.tsx` adım başına salt okunur liste, satır zaten kendi hesabını gösteriyor): panelde değişiklik gerekmez.
- **WPF kartının açık kargo uyarısı:** "Bu kişinin 2 açık kargo dosyası var (Instagram @a: 72 etiket, Instagram @b: 3 etiket). Bir sonraki kargo kararı hepsine birden uygulanır."
- **Panel kargo dosyası kartları** (`components/ShipmentCustomer.tsx`; Bekleyen Kargolar, Alıcı Ödemeli, Kargo Dosyaları): "Aynı kişinin 2 dosyası birlikte kargolanır: @inci_ali_kartal 72 · @incialikartal 3." Sunucu `PanelShipmentsController` yanıtına isteğe bağlı `personFiles: [{ shipmentId, handle, labelCount }]` ekler; etiketi 0 olan dosya listeye girmez.
- **Panel toplu iptal ve iade seçenekleri:** kişinin birden çok hesabı varsa her satırda hesabın tanıtıcısı görünür (`sales-actions` ve iade seçenekleri satırlarına isteğe bağlı `handle`).
- **Kırmızı ek (uygulayıcı önerisi, sahibe sorulacak):** havuza katkı veren canlı üyelerin adresleri §9.1 kuralına göre farklıysa şu yazılır: "Dikkat: hesapların adresleri farklı. Göndermeden önce adresi kontrol et." Gerekçe: form, doğrulanmamış telefonla da gruplar (§2). Bu iş o grupların kolisini de tek karara bağlıyor.

## 10. Kural testi

Kural iki katmanlıdır (denetimde düzeltildi: yalnız metin taraması tek elemanlı liste çağrısını, ters eşitliği ve başka yerde tanımlanmış SQL sabitlerini kaçırıyordu).

- **Tür katmanı:** kişi metotları ham Id listesi değil `PaymentPerson` (WPF) ya da `PersonScope` (sunucu) alır (§8).
- **WPF** (`OrderDeck.Tests`; desen sunucudaki `OrderDeck.LicenseServer.Tests/Services/CustomerSync/GroupIdWriteConventionTests.cs`):
  - (a) Yansıma: `LabelRepository`, `ShipmentRepository`, `GiveawayRepository`'nin hiçbir genel metodu `string customerId` ya da `IEnumerable<string>`/`IReadOnlyCollection<string>` müşteri listesi almaz; istisna adı `ForRow` ile biten ve izin listesinde olan metotlar.
  - (b) Kaynak taraması: `new PaymentPerson(` üretim kodunda yalnız `CustomerRepository.cs`'te geçer.
  - (c) Kaynak taraması: `OrderDeck.Core` ve `OrderDeck.App`'teki SQL dizelerinde `Label`/`Shipment`/`GiveawayParticipant` ile birlikte `CustomerId\s*=\s*@` ya da `CustomerId = " + CustomerIdSql.Resolve` kalıbı yalnız izin listesindeki metotlarda bulunabilir; LINQ'da `\.CustomerId\s*==` ya da `==\s*\w+\.CustomerId` kalıbı `Label`/`Shipment` koleksiyonu üzerinde yalnız izin listesinde.
  - (d) `...ForRow` **çağrıları** yalnız izin listesindeki yerlerde; bildirim satırları (erişim belirteciyle başlayan) taranmaz.
  - Liste: §7.1'deki üye başına bağlama, satır kalan yollar (§6). Her girdinin gerekçesi yanında yazılır. Testin kaynak kökü bulunamazsa test patlar.
  - **İzin listesinin denetimde bilinen girdileri:** `LabelRepository.GetCustomerSessionLabelTotal` (`:967-978`) yalnız dekont eşleştiricisinden çağrılıyor (`PaymentMatcherService.cs:61`), kapsam dışı; `ShipmentRepository.GetOpenByCustomer` (üye başına bağlamanın "satırın açık dosyası"); `CustomerSyncRepository.MoveReferences` (yazma). Sunucuda `PanelShipmentsController.List`'in `customerId` süzgeci (`:98-102`) panelce hiç kullanılmıyor (`queries.ts:178-190` yalnız `status` geçiyor): izin listesine "kullanılmıyor, satır" gerekçesiyle girer. `ShopperBroadcastersController.cs:239` A2'nin cevabına göre izin listesindedir (bugün: satır).
- **Ortak vektörler:** temsil satırı için `OrderDeck.Tests/Customers/PaymentOwnerRuleVectors.json` zaten var ve "sunucu ileride aynı kuralı uygularsa bu dosya ona da koşturulur" diyor. Sunucu testi dosyayı bağlantıyla alır, yalnız bütün üyeleri GUID ve gönderilebilir olan vektörleri koşar.
- **Sunucu** (`OrderDeck.LicenseServer.Tests`): tarama kökleri `Controllers/Panel`, `Services/Returns`, `Services/Sync/Commands`, `LicensesSalesController.cs`. Tarama **deyim** düzeyindedir: `_db.Orders`, `db.Orders`, `.Shipments`, `.ReturnBatches`, `.PendingExchanges`, `UnattachedOrders(` ya da `ordersQuery` ile başlayan deyim `;`'e kadar okunur. `CustomerBalances` bilerek dışarıdadır: bakiye defteri satır kalır (§6), anahtarla tek satır okuması tasarımdır. O deyimde `CustomerId`/`WpfCustomerId` eşitliği (iki yön, `.Equals` dahil) ya da tek elemanlı `[x].Contains(…CustomerId)` yalnız izin listesindeki **metotlarda** bulunabilir. `License`/`Licenses` üzerindeki kiracı süzgeçleri (`l.CustomerId == customerId`; bugün ~30 satır, ör. `PanelCustomersController.cs:146,459`, `PanelBroadcastPostsController.cs:250`) ve istek doğrulaması (`request.CustomerId == Guid.Empty`, `ReturnService.cs:450`) bu deyimlere girmediği için işaretlenmez; kalıp testi bunu ayrıca gösterir. Ayrıca `PoolScope.Rows(` ve `new PersonScope(` belirli dosyalar dışında yasaktır. İzin listesi metot düzeyindedir (dosya düzeyi değil): `PersonScope.cs` içi, `PanelShipmentsController.List`'in `customerId` süzgeci, banka satır yolu (`Services/Bank/**` taranmaz).
- **Davranış testleri**, olayın birebir fikstürüyle. A: form satırı, telefon var, 0 sipariş. B: sohbet satırı, telefon yok, 77 sipariş. İkisinde aynı `GroupId`.
  - Her kişi kapsamlı yol A'dan da B'den de açılınca aynı kümeyi döner.
  - `UnmergeGroup` sonrası her yol tek satıra döner, dosyalar karışmaz.
  - Silinmiş üyenin iletişim alanı hiçbir yere taşınmaz.
  - Sunucu tarafında EF çevirisi gerçek SQL Server'da sınanır (`SqlServerContainerFixture`; Docker kapalıysa yerelde LocalDB).
  - Temsil satırı kuralının WPF ve sunucu aynaları ortak test vektörleriyle sınanır (`PaymentOwnerRuleVectors.json`, yukarıda).
- **Panel** (Vitest): kartta hesap listesi, satış çekmecesinin `saleCustomerId` yolu, iade aramasında kişi başına tek satır, eski sunucunun alan göndermediği durum.

## 11. Senkron, çok bilgisayar, sunucu, panel

- **GroupId senkronu:** müşteri itişi yayar, her alan kendi damgasıyla birleşir (`CustomerFieldMerge.cs:54-56`). Birleştiren bilgisayar itmeden önce mod On'da `attach-shipment` gönderirse WPF kişi kümesi bekler, sunucu satır kümesi görür. Sonuç `stale` olur. Mevcut tek yeniden deneme sunucunun kümesiyle bağlar (`SalesEditRouter.cs:1686-1695`). Küme küçüldüyse adım "eşitlenmedi" metnini döner (§8); kalan etiketler bir sonraki bağlamada gelir.
- **Aynı kişinin başka bilgisayardaki etiketleri:** mod On'da satış akışı siparişleri her bilgisayara indirir. `GroupId` çekilince yerel kişi sorgusu hepsini görür. Mod Off'ta her bilgisayar yalnız kendi etiketlerini görür; bu sınır bugün de var, değişmez.
- **MergedIntoId ile birleşim:** önce `CustomerIdResolver` çözer, sonra grup genişler, sonra kopyalar eklenir (§8). Yerelde `CustomerIdSql.Resolve` aynı sırayı izler.
- **KVKK:**
  - Silinmiş üye kişide kalır, işaretlidir.
  - Geçmiş okumaları (kart etiketleri, panel toplamları) silinmiş üyenin siparişlerini sayar; satırları "(silinmiş hesap)" diye gösterir.
  - Kargo bağlama, Elle gir, iade, iptal ve satış hesabı yalnız canlı üyelerle çalışır (`PersonBalance` çekim kuralı gibi). **İstisna (denetim tuzağı):** kural yalnız gruplu kişiye uygulanır; tek üyeli kişide bugünkü davranış sürer (`PaymentPerson.ActionMemberIds`, §8). Gruplu kişide silinmiş üyenin açık etiketlerinin ne olacağı **sahibe soru A3**; plan bu bölümün kuralını (dışarıda kalır) uygular, değişiklik tek yüklemdir.
  - Silinmiş satırdan ad, telefon ya da adres hiçbir yere taşınmaz.
- **Kara liste:** birleştirmede zaten yayılıyor (`CustomerRepository.cs:565`). Kartın kara liste düğmesi de koyma ve kaldırmada bütün gruba yazıyor (`CustomerService.cs:160-173`). Üyeler aynı durumda olduğu için kartın gösterimi değişmez. `UnmergeGroup` kara listeyi geri almaz (`:770-778`); bu bugünkü davranıştır. Geri almak için birleştirme öncesi durumun saklanması gerekirdi (şema + senkron alanı); veri taşınmaz ve göç yok kararıyla çelişir, yapılmaz. Birleştirme onayı bunu söyler (§9.1).
- **Alıcı öder:** zaten kişi düzeyinde (`PaymentPerson.RecipientPaysActive`; sunucuda "kişinin herhangi bir asıl kaydında"). Değişmez.
- **Büyük gruplar:** gruplar tipik olarak 2-5 satırdır. Telefonla otomatik gruplama geçişlidir ve telefon doğrulanmamıştır (`CustomerRepository.cs:1280-1300`); ortak ya da sahte bir telefon büyük bir grup kurabilir. Ön ölçüm en büyük grubu ve 3'ten, 5'ten büyük grupların sayısını da raporlar (§12); sonuç A1 sorusuna eklenir. Aday tavanı (`SalesCommandService.MaxSetOrders`) kişi kümesine uygulanır, `too-many-candidates` daha erken gelebilir. Üye sayısı 20'yi aşan kişi günlüğe sayıyla yazılır, kişisel veri yazılmaz. Büyük kişide eylemleri otomatik satıra düşürmek bu işte yok: hesap dökümü (koruma 2) çok hesaplı koliyi zaten gösterir; ölçüm büyük grup gösterirse sahibe sorulur.
- **Panel:** yeni alanlar isteğe bağlıdır (`identities`, `memberCount`, `personFiles`, `saleCustomerId`, `poolMode`, satırların `handle`'ı). Panel bunların yokluğunda bugünkü gibi çizer. Bakiye yanıtının `members[].wpfCustomerId`'si tireli GUID, `identities[].customerId` "N" hex'tir; panel eşlemeden önce ikisini de `canonicalGuid` ile normalize eder.

## 12. Yayına alma ve uyum

**Sıra:**
1. **Ön ölçüm (salt okunur):** prod'da kaç grupta iki farklı telefon ya da iki farklı adres var, en büyük grup kaç üyeli, kaç grup 3'ten ve 5'ten büyük? Telefon ve adres §9.1'e yakın biçimde normalize edilir (telefon yalnız son 10 rakam; adres Türkçe küçük harf, boşluklar teklenmiş). Sorguyu ben yazarım, SSH'ten salt okunur koşarım; kişisel veri değil, yalnız sayı raporlanır. Sonuç §9.2'deki kırmızı ekin (A5) ve A1'in girdisidir.
2. **Sunucu deploy** (göç yok, alanlar eklemeli), yayın penceresi (20:00–01:00) dışında. `CustomerPersonScope:Enabled=true`, `DesktopMinClientVersion=0.9.16` (varsayılanlar). Panel yolları hemen kişi kapsamına geçer; 0.9.15 masaüstlerinin komutları satır kapsamında kalır.
3. **Panel deploy.**
4. **Masaüstü 0.9.16.** Zamanını sahip söyler.

**Uyum:**
- **Eski masaüstü (0.9.15) + yeni sunucu (denetimde düzeltildi):** sürüm kapısı yüzünden `attach-shipment`, `shipment-decision` ve Elle gir adayları bugünkü satır kapsamında kalır. Gerekçe: 0.9.15'te birleştirme onayı ve hesap dökümü yok; 0.9.16 iade işini de beklediği için arada uzun bir süre olabilir ve A1 açıkken bu ~570 grubun hepsine uygulanırdı. Eski kart tek satır göstermeye devam eder. Banka adımının eşik sorusu sürümden bağımsız kişi havuzundan okunur (§7.1, salt okuma).
- **Karışık sürüm:** 0.9.16 bilgisayar kişiyi bağlar ve kararı kişiye uygular; 0.9.15 bilgisayarın kararı yalnız kendi satırının dosyalarına uygulanır. Bu bugünkü davranıştır.
- **Eski panel + yeni sunucu:** liste kişi başına tek satırdır, kart kişi toplamını gösterir, iade kaydı siparişin satırına gider, karışık hesaplı paketin reddi sunucunun metniyle görünür. Bilinmeyen alanlar yok sayılır.
- **Yeni panel + eski sunucu:** sıra 2 → 3 olduğu için olmaz. Yine de alanlar isteğe bağlıdır.
- **Geri dönüş:**
  - Sunucu: `CustomerPersonScope:Enabled=false`.
  - Veri: veri taşınmadığı için "Ayır" her grubu eski hâline döndürür. Kara liste yayılımı bunun dışındadır (bugünkü davranış), §9.1 bunu söyler. Birleşikken yazılan yeni kayıtlar (yayın dışı satış, panelde temsil satırına yazılan Bakiye Ekle) yazıldıkları hesapta kalır (A4).

## 13. Uygulayıcıya kalanlar

- WPF depo metotlarının adları, `...ForRow` izin listesinin son hâli ve kartın hesap kaynağı göstergesinin (`(@hesap kaydından)`) yerleşimi.
- `ShipmentService`'in üye başına bağlamasının tek `DbWrite` içinde kurulması. Mod On'da tek komut mu, üye başına komut mu? Öneri: tek komut, sunucu üye başına bağlar (§7.1).
- `ShipmentDecisionCore` kapsam parametresi. Banka koşucusunun satır kapsamında kaldığı, iki kardeş adımın birbirinin dosyasını kapatmadığı testle gösterilir.
- Panel liste imlecinin temsil satırına geçişi. Temsil satırı değişirse imleç atlayabilir; kabul ya da imleçte kişi anahtarı. **Uygulayıcı kararı:** kabul. İmleç bugünkü biçimde kalır, Id alanı temsil satırıdır. Temsil satırı yalnız telefon ya da silinme değişince değişir; sayfalar arası kayma o anla sınırlıdır.
- **Uygulayıcı kararı (mod On kargo):** tek `attach-shipment` komutu, sunucu üye başına bağlar (öneri benimsendi). Komut sözleşmesi değişmez.
- §9.1 ve §9.2 ekranlarının sahibe gerçek çizimle gösterilmesi (ASCII onayı geçersiz sayılmıştı, #560). §9.2'deki kırmızı ekin sahibe tek soruyla sorulması.
- Elle gir ve kargo ekranlarındaki etiket sayısının kaynağı, yani bağlanan ya da seçilen satırların hesaba göre sayımı.

## 14. Doğrulanmayanlar

- Olaydaki lisansın bakiye kipi (satır mı havuz mu). Tasarım iki kipte de doğru, ama gösterim farklıdır (§6).
- ~~Kargo adresinin kaynağı~~ **netleşti (denetim):** hiçbir yer kargo fişi basmıyor (WPF, sunucu, panel). Panelde adres alanı yok: kart yalnız ad ve tanıtıcı döner; `returnDesk.ts`'teki "adres" geçişleri rota anahtarıdır. Adres yalnız WPF kartında (`CustomerDetailViewModel.cs:244-246`) ve dönem raporu dışa aktarımında görünür (`PeriodReport.cs:194-196`; kişideki en son görülen hesap). KVKK silme alanları temizler (`CustomerSyncState.cs:88`). Değişmesi gereken tek yer §6'daki kart gösterim kuralıdır.

## 15. Komşu tasarım notu

WhatsApp otomatik ürün fotoğrafı tasarımı (`docs/superpowers/specs/2026-12-21-wa-otomatik-urun-fotografi-design.md`) telefon bekler, gelmezse mesajı atlar. Bu olayda etiketler B'de, telefon A'dadır; o tasarım kişinin iletişim telefonunu (`PaymentPerson.ContactPhone`) kullanmalı. Bu işin kapsamı dışında, ama aynı kuraldır.

## 16. Denetim sonuçlarının özeti (21.12, `615312ca` / panel `9539cef`)

Kodun ya da belgenin cevapladığı sorular yukarıya işlendi:
- B1 string anahtar ve GUID'siz tek üyeli kapsam, WPF'in mod On aday kümesi → §8.
- B2 panel liste süzgeçleri, süzgeçsiz grup haritası, (LicenseId, GroupId) → §6.
- B3 panelde karar komutu yok, iki kişi kapsamlı karar yeri, kilit sırası → §7.1.
- B4 adres kaynağı → §14.
- B5 yayın dışı satış yalnız mod On; WPF yerel kural (uygulayıcı kararı) → §7.2.
- B6 kara liste düğmesi gruba yazıyor → §11.
- B7 temsil satırı aynası, iki telefon kuralı farkı, taze form satırı → §5.
- B8 kill switch ile 0.9.16 → §8.
- B9 izin listesi girdileri → §10.
- B10 komşu tasarım → §15.
- A3'teki tek üyeli kişi tuzağı → §8, §11.

**İkinci tur (21.12, plan denetimi):**
- İade çapası temsil satırından siparişin satırına; karışık hesaplı paket reddi; tek kilit çağrısı; iade mesajı telefonu → §7.3.
- "Diğer hesaplardaki bakiye" gösterilen satır dışındaki bütün üyeler; panel listesinin anahtarı fiilen temsil satırına taşıması → §6, A2.
- Eski masaüstü için sürüm kapısı → §7.1, §8, §12.
- Boş dosya kuralı, önerilen dosya Id'si, yanıtın bütün dosyaları, kilit kümesine hedefin sahibi, `ScopeKey` → §7.1, §8.
- Banka adımının seçim listesinde hesap ve eşik sorusunun kişi havuzu → §7.1, §9.2.
- Dekont Ekle çekmecesinde döküm (mod Off, Beklet, Alıcı öder) → §9.2.
- Bekleyen satış korumasının kişiye yayılması; sunucu satış kuralının süzgeçleri → §7.2.
- Tür düzeyinde kural ve deyim düzeyinde sunucu taraması → §8, §10.
- Telefon uyarısında sabit hat ve yabancı numara → §9.1.
- Kapsamdan çıkarılanlar: dönem raporu kırpma farkı, kartta yeni kara liste gösterimi, kartta TCKN'nin başka hesaptan gösterilmesi → §6.

## Sahibe sorular

Yalnız sahibin cevaplayabileceği sorular, önem sırasıyla. Plan bu bölümün altındaki varsayımla yazıldı; cevap varsayımı değiştirirse ilgili görev yeniden açılır.

1. **(A1) "Tek kişi" kuralı her `GroupId` grubu için mi, yalnız "Seçilenleri Birleştir" ile kurulan gruplar için mi?** Karar düğmeyi anıyor; tasarım (§2, §9.2) kuralı bütün gruplara uyguluyor: doğrulanmamış telefonla formun kurduğu gruplar (`CustomerRepository.cs:1280-1300`), `CustomerGroupingJob` çiftleri ve "@" ikizi birleşimleri (`CustomerGroupUnion`). Kod bunları ayıramıyor, grubun kaynağı kaydedilmiyor. Yalnız elle birleştirilenler denirse yeni bir kaynak işareti gerekir: şema değişikliği, senkron alanı ve göç. Böyle bir işaret olmadan, aynı telefonu yazmış iki gerçek kişinin kolileri tek karara bağlanır (Kargola, Beklet, Alıcı öder); iadeleri ve panel satırları da birleşir. Emsal: ödeme isteği ve banka eşleşmesi bugün de her grubu tek kişi sayıyor. Ön ölçüm (Görev 0) kaç grupta iki farklı telefon ya da adres olduğunu ve en büyük grubun kaç üyeli olduğunu bu soruyla birlikte verir. **Plan varsayımı:** her grup (tasarımın bugünkü hâli). **CEVAP (21.12, sahip "1"): her grup.** Ön ölçüm (prod, 21.12): 240 gruplu kişi; 3 grupta iki farklı telefon, 30 grupta iki farklı adres; en büyük grup 15 üye; 28 grup 3'ten, 4 grup 5'ten büyük.
2. **(A2) Shopper ve bakiye anahtarı.** Sipariş listesi bağlı tek satırdan okur (`ShopperBroadcastersController.cs:239`), bakiye satır kipinde bağlı satırın asıl kaydından (`ShopperBalanceController.cs:70-90`). İade alacağı artık siparişin satırına yazılıyor (§7.3), bu yüzden Shopper bağlı satırın siparişinin alacağını görür. Kalan fark Bakiye Ekle'dedir: panel listesi kişi başına tek satır gösterdiği için listeden açılan panel kartı temsil satırını açar ve Bakiye Ekle oraya yazar; WPF kartı ise açıldığı satıra yazar. Shopper'a başka bir üye bağlıysa o bakiyeyi görmez. Kart her iki yerde de öbür hesapların bakiyesini "Diğer hesaplardaki bakiye" diye gösterir. İki soru: (a) Shopper siparişleri satır kapsamında kalsın mı? (Uygulayıcının önerisi evet: doğrulanmamış telefon gruplarıyla müşteriye açık ekranı genişletmek KVKK açığıdır.) (b) Satır kipinde Bakiye Ekle her zaman temsil satırına mı yazsın, yoksa kartın açıldığı satıra mı (bugünkü)? **CEVAP (a) (21.12, sahip "1"): Shopper siparişleri satır kapsamında kalır, Shopper'a dokunulmaz.** **(b) (21.12, sahip "1"): Bakiye Ekle her zaman temsil satırına (telefonlu ana hesap) yazar; WPF ve panel aynı; kartın hangi satırdan açıldığı önemsiz.** **Plan varsayımı:** Shopper'a dokunulmaz; WPF'te bakiye anahtarı bugünkü gibi, panelde listeden açılan kartın anahtarı temsil satırı. Görev 13'ün bakiye adımı ve Görev 5'in `WpfCustomerProjectionId` değişikliği bu cevabı bekler.
3. **(A3) Gruplu kişide KVKK ile silinmiş üyenin açık etiketleri ne olsun?** Bugün silinmiş satırdan kargo yapılınca etiketleri bağlanıyor (`LabelRepository.cs:1029-1041` silinmişliğe bakmıyor). Kart kişi kapsamlı olunca o etiketlere hiçbir ekrandan ulaşılamaz (canlı üyeler kuralı). Havuza alınırlarsa canlı bir üyenin adresine giderler. **Plan varsayımı:** dışarıda kalırlar (§11); kart onları "(silinmiş hesap)" satırı olarak gösterir. **CEVAP (21.12, sahip "1"): gruplu kişide silinmiş üyenin açık etiketleri kişinin havuzuna katılır (kargo bağlama, Elle gir, iptal dahil), canlı üyenin adresine gider; silinmiş üyenin adı/telefonu/adresi hiçbir yere taşınmaz, kartta "(silinmiş hesap)" diye listelenir. Varsayım geçersiz; §11 ve ActionMembers buna göre değişir.**
4. **(A4) İki hesabın ürünü tek iade paketinde gelirse ne olsun?** "Ayır tam geri alma" kalsın diye iade alacağı ve paketi siparişin kendi hesabına yazılıyor (§7.3). Bu yüzden bir pakette iki hesabın siparişi varsa kayıt reddediliyor: "Bu pakette birden çok hesabın siparişi var. Her hesabın ürünlerini ayrı paket olarak kaydet." Operatör iki paket girer; iade kargo ücretini yalnız birine yazar. Seçenek 2: karışık paketi temsil satırına yazmak. Kayıt tek seferde biter, ama Ayır'dan sonra öbür hesabın alacağı temsil satırında kalır. Birleşikken yazılan yayın dışı satış ve panelden yazılan Bakiye Ekle de Ayır'dan sonra yazıldıkları hesapta kalır; Ayır bugün yalnız bakiye varsa uyarıyor (`CustomerSearchViewModel.cs:276-279,324-331`). **Plan varsayımı:** karışık paket reddedilir; Ayır onayı değişmez. **CEVAP (21.12, sahip "1"): karışık paket tek kayıt olarak kabul edilir; iade alacağı, değişim notları ve paket çapası temsil satırına (telefonlu ana hesap) yazılır — A2b ile tutarlı. Varsayım geçersiz; §7.3 ("siparişin sahibi üye") ve red metni kalkar. Ayır'dan sonra alacak temsil satırında kalır.**
5. **(A5) Kargo ekranındaki kırmızı adres satırı (§9.2).** Tasarım bunu ön ölçümden sonra gerçek çizimle tek soru olarak sormayı söylüyor. **Plan varsayımı:** ön ölçüm yapılır, satır sorulana kadar eklenmez (görev bayrakla ayrı). **CEVAP (21.12, sahip "1", gerçek çizimle sorulup onaylandı): kırmızı satır eklenir** — "Dikkat: hesapların adresleri farklı. Göndermeden önce adresi kontrol et." Yalnız havuza katkı veren hesapların adresleri §9.1 kuralına göre farklıysa görünür; aynıysa hiç görünmez. Bayrak kalkar, Görev 20 normal görevdir.
