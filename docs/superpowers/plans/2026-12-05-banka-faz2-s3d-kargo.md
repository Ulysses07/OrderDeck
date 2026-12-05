# Banka Faz 2 — S3d (kargo: adım, koşucu, karar ve sipariş seçimi) Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** "Evet" nerede verilirse verilsin siparişi kargo dosyasına sunucu bağlar (§16-8, §16-9). "Evet"in tek SaveChanges'i adımı nedeniyle doğurur (`OrderSetUnknown` > `OrdersChanged` > `Shortage` > `RecipientPays`; kurala uyarak küçülüp kuruşu kuruşuna ödenen küme kendiliğinden bağlanır); commit'ten sonra koşucu `Waiting` adımı bağlar, `Reverting` adımın kurduğu bağı çözer ya da kapsayan adıma devreder; 5 dakikalık iş çökmeyi, yayın devrini, deneme sınırını ve kapanan dosyayı yakalar, bir günü geçen adımı yöneticiye yazar; `Shortage` isteğin kalanını izler (tahsiste aynı kayıtta kalkar, geri almada yeniden sorulur); `shipping-steps` listesi, `candidates` ve `decide` (soru 6: kart seçimi, ön işaret, `Excluded`, satır başına kilit, fark); "Elle gir"in `attach-shipment`'ı işaretli istekte alt kümeyi bağlar, `Bank:MinClientVersion` sorular açılmış lisansta eski WPF'i durdurur, `bank-questions enable` üçüncü koşulu ister; göç `PaymentShipmentStepOrder.Excluded`. PR başlığı `feat(bank): kargo adımı, koşucu, karar ve sipariş seçimi (S3d)` (tasarım §15 S3d satırı).

**Architecture:** Karar katmanı uyuyor: `BankQuestionsCommand.DecisionLayerReady` false (Görev 14 açsa da hiçbir lisansta sorular açık değil), prod'da adım doğmaz; koşucu, iş, uçlar ve kapı canlı ama verisiz. Merge'le canlı olanlar görev sonlarındaki **Prod** satırlarında ve "PR gövdesine"de; satış senkronu komutları (`attach-shipment`, `shipment-decision`) bugünkü mod On WPF'leriyle birebir geriye uyumlu kalır (Karar 2-3). Yeni kod `LS/Services/Bank/Shipping/`'te: saf kurallar (`PaymentShipmentStepRules`, `ShippingOrderFilter`, `ShippingPreMark`), koşucu (`PaymentShipmentStepRunner`: komut hattı dışında, `SalesCommandScope`'un internal kurucusu ve S1b çekirdekleriyle; adım başına tek işlem, tek `ship` kilidi), iş (`PaymentShipmentStepJob`), tetik (`ShippingStepTrigger`: commit sonrası Hangfire kuyruğu), `ShortageTracker`, liste, aday ve karar servisleri; uçlar `PanelShippingStepsController`'da. Doğum ve `Shortage` kancaları S3b'nin karar servisinde (onun iskeleti: işlem, paylaşımlı karar kilidi, `IsRetryable`). Eşzamanlılık: adım `Version`, sipariş `SyncVersion`, dosya `Version`, filtreli tekil `UX_PaymentShipmentSteps_Open`, `SalesCommandLock.ShipmentResource`; banka karar kilidi ile `ship` kilidi aynı işlemde alınmaz (döngü yok), ikisinin ortak noktası yalnız adım satırıdır. Yarışlar #573'ün RCSI açık fikstüründe gerçek SQL Server'da. Arayüz yok (P1, B-W1).

**Tech Stack:** ASP.NET Core 10, EF Core 10.0.10 (SQL Server prod Express, RCSI açık; InMemory test), Hangfire 1.8, xunit + FluentAssertions 7, Testcontainers SQL Server 2022 (CI), LocalDB (yerel).

**Spec:** `docs/superpowers/specs/2026-10-10-banka-havale-onay-design.md` — §15 S3d satırı ve Testler'in S3d maddeleri; §2.1, §2.6, §2.7, §4.1-4.3, §4.6 (4.6.1-4.6.7), §6, §7, §8, §9, §11.1-2, §12, §14, §16-8/9 ve soru 7-8, §18.8, §18.9, §18.10; S2a, S3a ve S3b planlarının "Sonraki PR'lara bırakılan"ı, S3a PR gövdesi (#577), bekleyen docs dalının §18.12'si (yalnız destek). Tasarım dosyası bu PR'da DEĞİŞMEZ; ayrılan yerler "Kararlar"da, metni ayrı `docs(bank)` işinde. **Saat:** ≈ 72 (görev başlıklarında); tasarım 54,5; döküm "Saat denetimi"nde.

**Yığılma:** Dal `feat/banka-faz2-s3d`, birleşmemiş S3b dalının (`feat/banka-faz2-s3b`) `5c8b7f82` ucundan açıldı (S3b Görev 1-10 içeride, 11-18 yok). Üst sınır sabit çatal commit'idir (S3b planının deseni): `<ÇATAL>` = S3d'nin üstünde durduğu son S3b commit'i (bugün `5c8b7f82`; her taşımadan sonra, S3b'nin dalı yeniden yazılmadan ya da silinmeden `git merge-base HEAD feat/banka-faz2-s3b` ile yeniden kaydedilir). Görev 8, 9'un geri alma kolları, 12 ve 13'ün geri alma yarışları S3b'nin Görev 12-17'sine dayanır ("S3b'den beklenenler"): onlar dalda bitince, bu görevlerden önce `git rebase --onto feat/banka-faz2-s3b <ÇATAL> feat/banka-faz2-s3d`; öbür görevler şimdi başlayabilir. S3b'nin PR'ı squash ile birleşince `git rebase --onto origin/master <ÇATAL> feat/banka-faz2-s3d` ("birleşme anındaki uç" değil: S3b yeniden yazılırsa eski S3b commit'lerini de taşırdı); ardından `git log --oneline origin/master..HEAD` yalnız S3d commit'lerini, `git diff --stat origin/master..HEAD -- docs/superpowers/specs` boş gösterir. Rebase sıcak noktaları: `BankPaymentDecisionService.cs`, `PaymentShipmentSteps.cs`, `BankTransferReader.cs`, `BankTransferDtos.cs`, `Program.cs`, `BankServiceGraph.cs`, `deploy/README.md`.

## Global Constraints

Tasarımdan (birebir):
- "Kargo bağının kendisi bu SaveChanges'in dışındadır: adım kalıcıdır, bağı commit'ten sonra koşucu kurar (§4.6)." (§4.1)
- "Kendiliğinden bağlanan küme yalnız istekten gelir: değişmemiş ya da kurala uyarak küçülmüş `RecordOrders` (§4.6.1-2)." · "Sunucuda \"hepsi\" parametresi yok." (§4.6.6-1)
- "Her bağlama, çözme ve `decide` adımı jetonla (`Version`) yazar; geri alınmış ödeme bağlı kalamaz." (§4.6.6-2)
- "İşlem başına tek `ship` kilidi; dosyalar siparişlerden önce yüklenir (`ShipmentAmountDeriver` 21-26)." (§4.6.6-3)
- "`WpfReplicas` ve `SalesCommandLogs` satırı yazılmaz." · "`Held` dosya `normal` kararında `Held` kalır." (§4.6.6-4/5)
- "Kümesi boş kalan ya da denemesi tükenen adım sessizce kapanmaz, listede görünür (§4.6.3)." (§4.6.6-6)
- "Birden çok neden varsa tek `Reason` yazılır, sıra: `OrderSetUnknown`, `OrdersChanged`, `Shortage`, `RecipientPays`; karar hepsini kapatır." (§4.6.1-3)
- "Sorular bayrağına, banka anahtarına ve bağlantı durumuna bakmaz: onaylanmış ya da geri alınmış ödemenin adımı her durumda biter." (§4.6.1-4)
- "Bağ alanları komutla aynı: `ShipmentId`, `ShipmentSetAt` (sunucu saati), `SyncVersion` + 1; `CommandedAt` ve `Version` dosyada." (§4.6.4)
- "Koşucu yalnız **adımın kurduğu** (`BoundShipmentId` ve `BoundSetAt`, siparişin `ShipmentId` ve `ShipmentSetAt`'ine eşit) ve kargoya verilmemiş bağı çözer (`ShipmentId` boş, `ShipmentSetAt` sunucu saati; damga hiç silinmez), dosyayı yeniden türetir, adımı `Closed` yapar." · "Adımda verilmiş kargo kararının etkisi geri alınmaz (§4.6.7, soru 8)." (§4.6.5)
- "Canlı (`live`) siparişte yalnız üyeliğe ve bağsızlığa bakılır, sürüm istenmez" · "Kümesi aynı kişi×kapsamın başka onaylı adımıyla bağlanmış adımda bağlama yapılmaz; karar kümenin bağlı olduğu dosyaya uygulanır ve `shipmentVersion` zorunludur." (§4.6.2)
- "`Orders`, `Shipments`, `SalesCommandLogs`, `WpfReplicas` ve SQLite şeması değişmez; iz `BankDecisionEvent` (yalnız Id)." (§4.6.3) · "Kargo olayları (bağlama, çözme, karar) yalnız Id." (§2.6)
- "`SalesSync:MinClientVersion` artmaz (§14)." (§4.6.7)
- "Uçlar `[AllowStockStaff]` taşımaz." · "Ad ve mesaj metni dönmez." · "`pending` tanımı §4.6.3'te; üç uç da üç hâlde açıktır (§2.7)." (§6)
- "Banka enum'ları string saklanıyor; otomatik geri alma imajı geri alır ama veriyi almaz, eski kod bilmediği değerde düşer." · "Merge ve deploy yayın penceresine denk gelmez (Paz/Pzt/Çar/Per 20:00–01:00)." (§14)

İşletim:
- **Yer:** `<WT>` = `bank-s3d` çalışma ağacının mutlak yolu (`git worktree list`), dal `feat/banka-faz2-s3d`. Her komut `cd <WT> &&` ile başlar; başka ağaca yazma, `git stash`, push, PR, `amend` yok, `dotnet` süreçlerini öldürme. Rebase "Yığılma"daki gibi.
- **Depo PUBLIC:** sır, kişi adı, gerçek ya da pilot Id yazılmaz. Test değerleri üretilir: Id `Guid.NewGuid()`, kimlik `$"{prefix}-{Guid.NewGuid():N}"`, telefon `TestPhone.NewE164()`, özet `$"{Guid.NewGuid():N}{Guid.NewGuid():N}"`, IBAN `BankHasherTests.TestIban()`; `password`/`secret`/`token` adlı değişkene değer atanmaz, doc yorumunda tırnaklı parola benzeri örnek yok. Sürüm dizeleri (`0.9.20` gibi) kimlik değildir, yazılabilir.
- **Kaynak düzenleme** yalnız Edit/Write (PowerShell 5.1 UTF-8'i bozar). Göç dosyasını `dotnet ef` üretir. `OrderDeck.LicenseServer` uyarıyı hata sayar. Sunucu projesinde `InternalsVisibleTo` yok: testler yeni sınıflara DI'dan (`ApiFactory`'nin kapsamı, `BankServiceGraph`) ya da HTTP'den girer; test edilen her tür `public`'tir.
- **Koşu.** `T(x)`: `cd <WT> && ORDERDECK_TEST_SHARD=inmemory:0/1 DOTNET_CLI_UI_LANGUAGE=en dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo --filter "FullyQualifiedName~x"` (birden çok ad `|FullyQualifiedName~y`). `S(x)`: aynı komut `ORDERDECK_TEST_SHARD` olmadan, başında `ORDERDECK_TEST_LOCALDB=OrderDeckTest ORDERDECK_TEST_LOCALDB_DIR='<ters eğik çizgili yazılabilir klasör>'`; ön koşul yerel LocalDB yaması (depoda yok, push'tan önce geri alınır); yoksa `B` + CI. `B`: `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet build OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo`. İş akışları koşarken paralel `S` yok (bellek).
- **SQL Server testi:** `[Collection(SqlServerCollection.Name)]` + `[Trait("Category","Testcontainers")]`; RCSI'ya dayanan test önce `ReadCommittedSnapshot.IsOnAsync`. Bekleme `BlockedRequestProbe.WaitsOnAsync` ya da `AppLockWaiterProbe.WaitForWaiterAsync` ile, sabit süre yok; önce sonuç, en sonda bekleme. Yeni ilişkisel test Step 2'de `S` ile de koşulur; kırmızı görülemediyse commit gövdesine "kırmızı görülmedi". Yeni InMemory testleri tek dev sınıfa yığılmaz (`BankConfirmTests` 2357 satır).
- **Kilitli okuma:** `WithReadCommittedLock` işlemde kendi yazımından sonra çağrılmaz (1205; `ReadCommittedLock` özeti, S3b `d8341e60`); koşucu ve `decide` modu işlemin başında, yazımdan önce okur.
- **Koruma testi:** bugünkü kodda da geçen test **(koruma)**; Step 2'de geçer, değişmez.
- **Commit:** görev başına bir; `C(m, f)` = `cd <WT> && git add <f> && git commit -m "<m>" -m "<neden>" -m "Co-Authored-By: Claude Opus 4.6 <noreply@anthropic.com>"`; Türkçe emir kipi, yalnız görevin dosyaları.
- **Yayın:** master merge = prod deploy; imaj otomatik geri alınır, göç alınmaz. S3d yalnız S3b'nin deploy'u ve D sorguları temiz bittikten sonra merge edilir; S3c ya da S4 ile art arda değil (tek deploy olur, otomatik geri dönüş iki PR atlar). Merge yayın penceresi dışında ve sahibindedir; PR TASLAK açılır.

## Review Focus

1. **Geri alınmış ödemenin siparişi kargoda kalmaz, başkasının bağı çözülmez.** Bağ eşitliği, devir, `Excluded`, kargolanmış dosya. Görev 8: `Cozme_yalniz_adimin_kurdugu_kargolanmamis_bagi_cozer_damga_ilerler`, `Elle_gir_ve_baska_PCnin_sonradan_kurdugu_bag_korunur`, `Bag_kapsayan_en_eski_canli_adima_gecer_Excluded_satira_gecmez`; Görev 13: `Kosucu_ile_geri_alma_iki_sira_geri_alinmis_odeme_bagli_kalmaz`.
2. **Ödenmemiş ürün kendiliğinden kargoya girmez.** Küme yalnız istekten; kart seçimi aday kümesinin alt kümesi; bugünkü WPF'in işaretsiz "Elle gir"i eşitlikte. Görev 2: `Dogum_nedeni_tablosu`; Görev 11: `Decide_dogrulamasi`; Görev 4: `Attach_aday_kumesi_beklenenden_farkliysa_409_stale_guncel_kume_yazim_yok` (koruma), `Isaretli_attach_yalniz_secilenleri_baglar_yanit_baglananlari_doner`.
3. **`Shortage` kalanı izler, ödenmiş kargo yeniden istenmez.** 500 + 80, 380 → 280, saklı karar, geri alma. Görev 9: `Ikinci_Evet_ilk_adimin_Shortage_sorusunu_ayni_kayitta_kaldirir`, `Kalkan_Shortagein_saklanmis_karari_duser_baska_nedeninki_kalir`, `Geri_alma_kalani_buyutunce_secmis_adim_yeniden_sorulur`; Görev 11: `Shortage_kalani_sifirsa_karari_uygulamaz_kaldirir_409_stale_LastRequestId_yok`; Görev 13: `Ikinci_Evet_ile_decide_recipient_pays_iki_sira`, `Decide_ship_kilidini_beklerken_Evet_Shortagei_kaldirirsa_409_stale`.
4. **Bir sipariş iki dosyaya bağlanmaz, kilit sırası kilitlenmez.** Görev 13: `Decide_ile_attach_iki_sira`, `Kosucu_ile_attach_iki_sira`, `IG_TT_seciminde_tek_kilit_TT_kosucusu_TT_kilidiyle`, `Iki_decide_ayni_satira_yeni_adim_2601_409_stale`, `Decide_ile_shipment_decision_ayni_dosya`; Görev 6: `Kosucu_ship_kilidini_attach_ile_ayni_adla_alir`.
5. **Merge'le canlı yüzeyler bugünkü davranışı bozmaz.** Görev 4: `Isaretsiz_yukun_ozeti_degismez`, `Banka_kapisi` (Since boş satırı), `Banka_kapisi_yeniden_oynatmadan_sonra_ilk_yanit_doner`; Görev 3: `Suzgecin_baglanabilir_kumesi_attach_adaylariyla_ayni` ve K7'nin koruma testleri; Görev 7: `Is_bos_tabloda_yazmaz_uyari_gondermez`; Görev 10: `Sayac_lastBankDataAt_stuckCount_feedStale_shippingPending` (koruma).

## Kararlar

1. **Seçimin izi `Confirmed` olayındadır, şema yok.** "Onayda seçilen kayıtlar" (ön işaret (a), `inRequest`, `decide`'ın `RecordId`'si) ödemenin en yeni `Confirmed` olayının `DetailsJson.expectations[].id`'sinden okunur (`PaymentShipmentSteps.SelectionOfAsync`; `PaymentId` indeksli; "Bu dekontu onayla"nın yeniden onayında en yenisi). Donmuş satırlar yalnız kira + `session:` kayıtlarını taşır; `cumulative`, `legacy` ve kirasız seçimin tek izi olaydır. `Shortage`'ın "seçtiği kişi×kapsamlar"ı ise ödemenin bütün adımlarının satırlarındaki `RecordId`'lerin birimleridir: `Shortage` yalnız seçimi baştan sona kira + `session:` olan onayda doğar ve kalanı > 0 her birimin donmuş satırı vardır (Görev 2 sabitler). S6 aynı biçimi yazar. Tasarımın bıraktığı yer (docs).
2. **`attach-shipment`'ın alt küme kabulü yalnız işaretli yükte (`subset: true`); tasarımdan ayrılır** (§4.6.7, §4.6.6-1, §18.8-9/19). Tasarım "eski sürüm WPF mod On'da tam kümeyi gönderir" diyor; bugünkü WPF `expected`'ı yerel bağsız etiketlerden kurar ve `stale`'de sunucunun kümesiyle bir kez yeniden gönderir (`SalesEditRouter.DekontShipmentStepModeOnAsync` 1159-1175). İşaretsiz kabul merge günü üç PC'de iki yolu sessizce değiştirirdi: yerel küme sunucununkinin öz alt kümesiyken (başka PC'nin yeni devredilen yayını henüz inmemiş) yalnız o kısım bağlanır, kalan bağsız kalır; yerel küme boşken hiçbir şey bağlanmaz. İşaretsiz istek bugünkü eşitlikte kalır (`SalesCommandScope.MatchesExpected`); işaret kanonik yüke yalnız `true` iken girer (`JsonIgnore(WhenWritingDefault)`): bugünkü istemcinin özeti, deploy sınırındaki yeniden gönderim ve WPF test ikizi (`FakeSalesServer`) değişmez. İşaretli istekte `expected ⊆ adaylar` ve sürümler eşitse yalnız `expected` bağlanır, `changed` bağlananlardır; aday olmayan ya da bayat sürümlü Id 409 `stale` (`candidates`, `current` korunur); boş `expected` eşitlik kuralına düşer. B-W1 işareti gönderir.
3. **`Bank:MinClientVersion` kapısı** (§4.6.7, §2.7). Anahtar `OrderDeck:Bank:MinClientVersion` (`BankOptions` bu bölüme bağlı, `Program.cs` 110-111; env `OrderDeck__Bank__MinClientVersion`). Yalnız `attach-shipment`, yalnız `BankQuestionsSince`'i dolu lisansta; `SalesCommandService.ExecuteAsync`'te mod ve satış kapısından sonra, **yeniden oynatmadan sonra** (`FindLogAsync`), `ApplyAsync`'ten önce: uygulanmış komutun yinelenmesi yazmaz, ilk yanıtını alır. User-Agent sürümü ayardan eski ya da okunamıyorsa, ya da ayar tanımsız/bozuksa 409 `client-update-required`, metin satış kapısınınki (bugünkü WPF tanır: `SalesCommandClient` 373, şerit "Kargo adımı yapılamadı: Bu işlem için uygulamayı güncelle."); tanımsız ayar Error, eski istemci Information logu (`LicensesCustomerBalanceApplyController` 1091-1124 emsali). Mod Off'ta WPF sunucuya gitmez, kapı onu etkilemez. Lisans düz okunur (`BankQuestionsSince` bir kez yazılır, silinmez).
4. **`enable`'ın üçüncü koşulu "tanımlı ve ayrıştırılabilir"dir** (§2.7, §14; Ç15). CLI yalnız `OrderDeck:Bank:MinClientVersion`'ı okur (bütün `BankOptions` bağlanmaz, `HashKey` okunmaz); değeri B-W1 sürümüyle karşılaştırmaz: "B-W1 sürümüne ayarlı" PİLOT'un işletim adımıdır (README). Kuru koşu "Koşul 3" satırını değeriyle basar.
5. **Doğum nedeni tek saf fonksiyondan** (`PaymentShipmentStepRules.BirthReason`; §4.6.1-2/3; S3a Karar 9). Girdi okuyucunun seçilen kayıtlarının tutarları (`PersonExpectations.Facts`; çekirdek doğrudan çağrılmaz: "bütün siparişi iptal edilen kayıt kapanır" kuralı okuyucunun `AmountsOf`'ındadır) ve seçimin güncel borcu (`ConfirmUnits`'in birim kalanlarıyla `CurrentDebt`: aynı kapsamın `Delivered` + `Unconfirmed` satırı bir kez sayılır). Sıra: (1) seçim boş ya da bir kayıt kira + `session:` + etkin `Delivered`/`Unconfirmed` değil → `OrderSetUnknown`; (2) bir kayıtta ¬H1 ∧ ¬H2, ya da H1'siz kayıt varken ödeme > borç → `OrdersChanged`; (3) ödeme < borç → `Shortage`; (4) Karar 6 → `RecipientPays`; (5) neden yok. Kural `OrderSetReliable`'ın son satırına bağlanmaz: S3a Karar 9'un cevabı (varsayılan 2, `<=`; §2.6 "eşit" der, Ç1) yalnız olay değerini değiştirir. Değer `Confirmed` olayının `OrderSetReliable` sütununa yazılır (insanın seçtiği kümenin değeri; S3c ölçer); cevap 2'de `OrderSetReliable == (neden ∉ {OrderSetUnknown, OrdersChanged})` değişmezi testle sabit, sahip 1 derse yalnız o test döner. `Shrunk` yazılmaz (§18.10, Ç3); boş `PriceAtRequest`'li kayıtta kod geçerlidir (Ç2).
6. **`RecipientPays` = kişi bayrağı ∧ bugünkü çekmecenin koşulu** (Ç10; §4.6.1-3). Bayrak kişinin herhangi bir asıl kaydında `WpfCustomerProjection.RecipientPaysActive`; koşul `PaymentMatcherService.Match`'inki: lisansın bugünkü kargo ayarı açık (`LicenseShippingSettingsStore.ReadAsync`, `ShippingRules.IsEnabled`), seçimin birimlerinin `ProductTotal` toplamı eşiğin altında ve aralarında kargo istememiş istek var. Birim Karar 5'inkidir (`ConfirmUnits`'in temsilcisi, kapsamın seçilen en yeni kaydı: `Delivered` + ondan yeni `Unconfirmed` bir kez sayılır). Kargo istememiş = temsilcinin etkin tutarında ücret yok (`RecordAmounts.Fee == 0`: `TotalBeforeBalance == ProductTotal` ve küçülmeyle ücret doğmamış). **Tasarımdan ayrılır** (§4.6.1-3'ün ölçütü yalnız `TotalBeforeBalance = ProductTotal`): küçülmeyle doğup ödenen ücret "istenip ödenmiş" sayılır, yoksa "Alıcı öder" aynı cümlenin "ücret iki kez alınırdı"sını doğururdu (3×400 ücretsiz, bir iptal, 880 ödendi, kişi sonradan alıcı ödemeli ⇒ sorulmaz). Bugünkü ayar okunur, çünkü soru masaüstünün bugünkü sorusudur; etkin tutarın ücreti istekteki ayardan kalır (§4.6.1-2).
7. **Koşucunun tetiği commit sonrası Hangfire kuyruğu** (`ShippingStepTrigger.Enqueue` → `PaymentShipmentStepJob.RunStepsAsync(Guid[])`, Hangfire'ın DI kapsamında; §4.6.1-4). Kuyruğa alınamazsa log, karar kalır, 5 dakikalık iş telafi eder. İstek içinde koşmaz: yanıt `ship` kilidinin 5 sn'lik beklemesine bağlanmaz; `Testing`'de Hangfire sunucusu yok, testler koşucuyu doğrudan çağırır.
8. **Yayın devri tetik değildir; devri 5 dakikalık iş yakalar** (§4.6.1-5). `SessionLive` adımın `NextAttemptAt`'i her geçişte +4 dk (iş 5 dakikada bir koşar ve vadeyi başında okur; +5 dk her seferinde bir tık kaçırır, aralık ≈ 10 dk olurdu), bağ devirden en geç ≈ 5 dk sonra kurulur. `SessionReleaser`'ın beş çağıranına dokunulmaz: canlı satış uçları merge'le değişmez, CLI `force-end`'in kuyruğu yok.
9. **Deneme sınırı ve tek kullanımlık dosya Id'si** (§4.6.1-5; sayı tasarımda yok). Koşu başına en çok 3 deneme (jeton, 1205, 2601/2627, kilit zaman aşımı: izleyici temizlenir, baştan); düşerse ayrı küçük işlemde adım jetonuyla `Attempts + 1`, `NextAttemptAt = now + 4 dk` (Karar 8); `Attempts` 12'ye varınca (≈ bir saat) `Reason = RetryExhausted`, `NextAttemptAt = now + 1 sa` (bekleyen sayılır); başarıda `Attempts = 0`, nedeni yeni hâl belirler. Koşucu ve `decide` `BindAsync`'e her denemede yeni Guid verir; `ProposedShipmentId` yalnız son önerilen Id'nin izidir, yeniden kullanılmaz: kısmen bağlanıp (`SessionLive`) açtığı dosya sonradan kargolanan ya da alıcı ödemeli olan adım ikinci bağında açık türetilmiş dosya bulamaz, saklı Id'yle her denemede `ShipmentContentConflict` alır ve `RetryExhausted`'da takılırdı.
10. **Tek süzgeç** (H4; §4.6.2, §4.6.1-4). `ShippingOrderFilter.Classify` saf yüklemdir: `Bindable` (bağsız, iptalsiz, yedek değil, `OriginReplicaId` ve `SessionId` dolu, yayını devredilmiş, müşterisi beklenen kümede), `Live` (aynısı, yayın devredilmemiş ya da devrediliyor) ya da düşme nedeni (`Cancelled`, `BoundElsewhere`, `Backup`, `UnknownOrigin`, `OtherCustomer`, `Missing`). Koşucu, `candidates` ve `decide` siparişleri Id'den (ya da kişi üyeliğiyle) yükleyip müşteriyi asıl kayda çözerek uygular: kopya Id'li donmuş sipariş düşmez. `attach-shipment`'ın SQL süzgeci (`LoadAttachCandidatesAsync`) değişmez; ikisinin aynı kümeyi verdiğini ilişkisel eşdeğerlik testi sabitler. Siparişin müşterisi SQL'de birleştirilmez (BIN2 ↔ varsayılan harman, 468; S2a devri): değerler parametreyle, eşitlik bellekte ordinal. `candidates` ve `decide` çağıran kopyayı taşımaz (§6 gövdesinde `replicaId` yok): yayını açan PC'nin kendi devredilmemiş yayını da `live` gelir, kararı saklanır, bağ devirde (≈ 5 dk içinde) kurulur. **Tasarımdan ayrılır** (§4.6.2 Aday, §6 `live`, §8: "başka bilgisayarda"); yön güvenli: bağ gecikir, yanlış kurulmaz.
11. **`ship` kilidinin adı tek yerde normalleştirilir:** `SalesCommandLock.ShipmentResource` GUID Id'yi küçük harf "N"ye çevirir, GUID'siz Id'yi ham bırakır. Adımın `CustomerKey`'i küçük harf, `CanonicalHexOfAsync` asıl kaydı harfiyle döndürür, `sp_getapplock` adları ikili karşılaştırır: koşucu ve `decide` ile iki kargo komutu aynı müşteride hep aynı kilidi alır. Bugünkü WPF küçük harf gönderir; prod'da kilit adı değişmez.
12. **K7 ortak:** `SalesCommandService.ApplyAsync`'in K7 bloğu (157-170) davranış değişmeden `SalesCommandScope.RederiveAffectedAsync`'e taşınır; koşucu ve `decide` aynısını çağırır (çözülen bağın eski dosyası türetilir). Defter çağrılmaz (`LedgerOrderState` bağı taşımaz).
13. **`Decision`, boş seçim ve geri almanın verisi** (Ç5, Ç12). Her başarılı `decide` `Decision`'ı yazar; hâl ayırır: `Waiting`'te saklı karar (koşucu uygulayacak), `Bound`/`BoundNeedsDecision`'da uygulanmış karar. Boş seçimde `normal` adımı **`Bound`** yapar (`Closed` geri almanın sonudur; Testler'in "boş seçimden sonra öbür adım geri alınınca bağ bu adıma geçer"i adımın canlı kalmasını ister; tasarımın "kapatır"ı böyle okunur). Geri alma (`PaymentShipmentSteps.Revert`) `Reason`'ı boşaltır (eski `ModeOff`/`RetryExhausted` bekleyen sayılmasın). Yanıt: `shipmentDecisionKept` = adımın önceki hâli `Bound` ya da `BoundNeedsDecision` ∧ `Decision ∈ {Hold, RecipientPays}` (saklı karar sayılmaz: dosyaya uygulanmadı, geri almada düşer; S3b Görev 12'nin "tohumlanmış `Decision`'lı adım" testi buna göre); `shipped` = adımın kurduğu bağın dosyası geri alma anında `Shipped` (son sözü koşucunun olayı söyler).
14. **Bağ devri** (§4.6.5): hedef, aynı siparişi `Excluded` olmayan ve bağsız satırında taşıyan canlı (`Reverting`/`Closed` değil) başka adımlardan `CreatedAt` en eski, eşitlikte Id; o satıra siparişin `ShipmentId`/`ShipmentSetAt`'i yazılır, hedefin `Version`'ı +1, olay `ShipmentBondMoved`. Aynı sipariş aynı müşteri satırıdır: aynı kilit. Devir hedefin hâlini değiştirmez: `Waiting` hedefi koşucu bağlı satırıyla, `NeedsDecision` hedefi seçimsiz nedende `decide`'ın dosya yolu (Karar 23), seçimli nedende operatörün seçimi işler (devredilen bağ satırında kalır).
15. **Damgalar ve `PaidPrice`** (§4.6.4-5). Bağlarken `Price ≠ PriceAtApproval` ve `PaidPrice` boşsa `PaidPrice = PriceAtApproval`, `PriceSetAt` bağ anı (`MarkChanged(Shipment, Price)`). Çözülen siparişte `ShipmentId` boşalır, `ShipmentSetAt` sunucu saati; `PaidPrice` yalnız `PriceSetAt == BoundSetAt` ∧ `PaidPrice == PriceAtApproval` ise boşalır ve `PriceSetAt` çözme anını alır (birim damgası silinmez, `Order.PriceSetAt` özeti).
16. **Kargolanmış dosyada geri alma:** bağ kalır, olay `ShipmentKeptShipped`, adım `Closed`; isteğin kalanı açık görünür (okuyucu `Reverting`/`Closed` adımın bağını saymaz, `CountsAsBound`). Ayrı yönetici e-postası yok: uyarı olay ve geri alma yanıtının `shipped`'idir.
17. **Soru 8'in varsayılanı (1):** çözme dosyanın durumuna ve kişinin alıcı-öder bayrağına dokunmaz; yanıt `shipmentDecisionKept`'le uyarır. Cevap 2 olursa S3d'de ≈ 7 sa değişir: göçe `PaymentShipmentStep.ShipmentStatusBefore` ve `HeldAtBefore` (nullable) +1 (Görev 1); `decide` ve koşucunun kararı uygularken önceki hâli yazması +1,5 (Görev 6, 11); çözme dalında dosya hâlâ o hâldeyse ve kargolanmadıysa geri çevirme, U12'nin öbür dosyaları dahil +2,5 (Görev 8); testler (Beklet ve Alıcı öder sonrası dönüş, kargolanmış dosya, araya giren başka karar) +2 (Görev 8, 13); `shipmentDecisionKept` o zaman yalnız dönemeyen dosyada true. B-W1 ≈ 5 sa (işareti kapatma düğmesi). Toplam ≈ 12, tasarımın sayısı.
18. **Soru 7'nin varsayılanı (2):** `Shortage` adımında `hold` ya da `recipient-pays` tahsis ve kapanış yazmaz, kalan açık kalır. `ShipmentDecided` olayı `fee` ve `shortBy`'ı yazar; cevap 1 olursa S5 `Waived`'ı olaydan kurup kararın kaydına ekler. S3d'nin görev ve saati değişmez; Görev 11'in `Shortage_karari_kalan_acik_kalir_tahsis_yazmaz`'ı S5'te döner.
19. **`Shortage` kalanı izler** (§4.6.1-3, §18.10; `ShortageTracker`). Kalkma: ödemenin seçtiği her birimin kalanı ≤ 0; okunmayan birim (okuyucunun 20 kapsam ve süre sınırı dışında) bilinmiyor sayılır, soru kalkmaz (temkinli). Yerleri: tahsis ("Evet" ve bayrak açıkken dekont tahsisi, aynı SaveChanges), 5 dakikalık iş, `decide` (Karar 20). "Bağlı" adım hâlidir (`Bound`/`BoundNeedsDecision`; kalan ödemesiyle `Bound` olmuş, satırları bağsız adım dahil). Kalkınca öbür nedenler yeniden bakılır (`RecipientPays`); yoksa bağlı adım koşucunun (d) kuralıyla (`PaymentShipmentStepRules.AsksThreshold`; havuz ve ayar kilitsiz okunur, yalnız soru doğurur) `Bound` ya da `BoundNeedsDecision(Threshold)`, bağsız adım `Waiting` (`NextAttemptAt = now`, tetik); `Version` + 1, olay `ShipmentStepChanged`. Koşucu `Bound` adımı işlemez, eşik burada sorulmazsa kaybolurdu; bağlı adımı `Waiting`'e döndürmek ise uygulanmış kararı saklı sanıp yeniden uygulatırdı (Karar 13). **Saklı karar da düşer** (yoksa devirde "Alıcı öder" ödenmiş kargoyu yeniden isterdi; tasarımın bıraktığı yer): `Waiting`/`SessionLive` adımda saklanmış karar `Shortage`'a verilmişse (adımın son `ShipmentDecided` olayının `ReasonCode`'u) koşucu onu uygulamadan önce ((c)) birimlerin kalanını `ShortageTracker` ile yeniden okur; ≤ 0 ise (tahsis ya da iptalle) `Decision` boşalır, adım bağlandıktan sonra bu kuralın "kalkınca" dalıyla (öbür nedenler, sonra (d)) biter; okunmayan birimde karar uygulanır. Bekleyen sayılmayan bu adımı tahsis ve iş taramaz: karar yalnız uygulanırken etkilidir. Yeniden sorma: geri alma ya da tek tahsisin geri alınması bir birimin kalanını büyütüp 0'ın üstünde bırakınca ("kalanı büyütürse", §4.6.1-3; −100 → −20 eksik değildir), o birimi seçmiş, başka ödemenin, dosyası `Shipped` olmayan canlı adımı `Shortage` ile sorulur (bağlıysa `BoundNeedsDecision`, değilse `NeedsDecision`; saklı karar düşer); `OrderSetUnknown`/`OrdersChanged`/`NothingToBind` bekleyen adım korunur (sipariş sorusu `Shortage`'tan önce gelir; `NothingToBind`'in donmuş kümesi zaten düşmüştür), `RecipientPays` ve `Threshold`'un yerine geçer; `Version` koşulsuz + 1 (işin bayat okumayla kaldırması jetonda düşer). İptalin geri alınması soru doğurmaz. Kalan okuyucunun birim kalanına bu yazımın tahsis farkı eklenip `PaymentExpectationMath.Remaining` ile (ayrı hesap yok; ödemesiz türler S5'te).
20. **`decide` kalanı yeniden okur:** `Shortage` adımında kalan ≤ 0 ise karar uygulanmaz, adım Karar 19 ile kalkar, bu yazım commit edilir, 409 `stale`; `LastRequestId` yazılmaz.
21. **§18.10'un iki notu S3d'nindir** (Ç17; S3b planı "Sonraki"). Gerekçe: (a)'nın ikinci sinyali (fark) yalnız S3d'de doğar ve pilotta, S5'ten önce Onaylananlar'da görünür; S5'in fazla hesabı güvenilmez (kümesi değişmiş) isteğe hiç dokunmaz (§4.3), çift sinyali S5 çözmezdi. (b)'nin sorusunu koşucu doğurur; S5'te kargo kodu yok. İkisi de para kaybı değil. **(b):** onaydan sonra iptal edilip düşen sipariş `BoundNeedsDecision(OrdersChanged)`'ı yalnız satırının biriminin kalanı < 0 iken sordurur (ödenmiş ürün iptal edildi); kalan ≥ 0 ise sorulmaz; kart satırında (`RecordId` boş) ve bilinmeyen kalanda sorulur. "Sonra" = `CancelSetAt` adımın son kart kararının (`ShipmentDecided`) anından, kart kararı yoksa adımın `CreatedAt`'inden sonra (damgasız iptal sonra sayılır): kart kararından önce iptal edilmiş dokunulmamış donmuş satır devirde yeniden sormaz. **(a):** Onaylananlar'ın farkı tahsisin emdiği parayı göstermez ve ödeme düzeyindedir: fark = ödeme − bu ödemenin geri alınmamış tahsisleri − ödemenin canlı adımlarında (adım başına en yeni kart kararının `orders`'ı) kartta seçilip bu tahsislerin kayıtlarında olmayan siparişlerin borcu (hiçbir istekte olmayan dahil; kart başına ürün + `FeeToRequest`; ücret satırı ve `paidRequest` hariç, §4.6.2); kayıttaki eksi kalan ("X ₺ fazla ödenmiş görünüyor") tek sinyaldir. Fark yalnız kart kararında doğar (§6 "kart kararının farkı") ve yalnız onun olayı yazar (`shownDifference`): karardan önce ve ödemenin seçimli nedenle karar bekleyen adımı varken (IG ve TT kartı ayrı kararlanır) Onaylananlar fark göstermez; sonraki eşik ya da seçimsiz karar onu değiştirmez. Olaylar ham farkı (`payment − debt`) da yazar. **Tasarımdan ayrılır** (§4.6.2 "Fark", §7). Kalıntı: artmış fiyatı ödeyen müşteri istek satırında "fazla ödenmiş" görünür (kaynağı S3a'nın en küçük fiyat kuralı ve S3b'nin küçülme payı; düzeltmesi etkin tutarı değiştirirdi): para hareketi yok, sahibe bildirilir.
22. **Liste, aday ve karar sözleşmesi** (§6, §8; tasarımın bıraktığı biçim). Liste: bekleyen adımlar (`PaymentShipmentStepRules.Pending`, sayaçla tek ifade; düz dekont onayı adım doğurmadığı için S3a gövdesinin "bankasız kiracıda `shippingPending`" notu S3b Karar 25 ile kapalı), `StateChangedAt` sırasıyla en çok 200, sayfasız; öğe §6'nın beş alanına B-W1 çekmecelerinin girdilerini ekler (`debt`, `pool`, `live`, `selectable`, `allowedDecisions`): `debt` seçimin okuma anındaki güncel borcu (Karar 5'in hesabı, ödemenin kendi tahsisi düşülmüş: 500 + 80'e 500 ⇒ 80; kişi başına bir okuma; seçimli nedende ve okunmayan birimde boş), `pool` koşucunun (d)'sindeki havuz; `shipment` adımın bağlı (ya da kümesinin başka adımca bağlandığı) en yeni dosyasıdır, doluysa seçimsiz nedende `decide` `shipmentVersion` ister (seçimli nedende yalnız bilgi, Karar 23). `candidates`'in ücret girdisi lisansın bugünkü ayarı ve kişinin alıcı-öder bayrağı; yanıt onları taşır (`shipping`), `decide`'ın farkı aynısıyla hesaplanır (Ç16). Tel: hâl ve neden küçük harf, karar ve `preMarked.kind` kebab (`request`, `single-stream`; tasarım `singleStream` yazar, S3a'nın tel kuralı). Kodlar: 400 `invalid-request` (eksik alan, boş Guid, yinelenen Id, tavan, seçimli nedende `orderIds` yok), 400 `invalid-decision` (nedene uymayan karar), 400 `orders-not-allowed`; 409 `stale`, `mode-off`, `too-many-candidates` (aday tavanı `SalesCommandService.MaxSetOrders`); "zaten kargolandı" 200 + `shipped: true` (komut hattının 409 `shipment-shipped`'i yazmaz, `decide` adımı `Bound` yazar; Ç13). Personel listeyi okur ve karar verir (§16-1), stok personeli 403. İdempotens `ShipmentDecided` olayından (`(LicenseId, RequestId)` indeksi), S3a Karar 6'nın sırasıyla (önce adım, sonra olay); yanıt olayın `DetailsJson`'ından, `CustomerKey` adımınkinin asıl kaydından (olay müşteri taşımaz, Karar 27). Çok lisanslı kiracıda uçlar panel lisansınındır (S3a Karar 16).
23. **`decide`'ın yazımı** (§4.6.2). Kendi satırının seçilenleri adımın satırlarına (yoksa eklenir): `PriceAtApproval` decide anındaki fiyat, var olan donmuş satırınki de (operatör o fiyatı gördü; Ç11); `RecordId` seçimdeki kayıtlardan siparişi içeren en yenisi, yoksa boş. Aday olup seçilmeyen donmuş satır `Excluded`. Kişinin başka satırının seçilenleri o satırın bu ödemeye ait yeni adımına (`Waiting`, saklı karar). Bağlanacaklardan biri canlıysa hiçbir şey bağlanmaz: karar ve seçim saklanır, adım `Waiting`/`SessionLive`, tetik; koşucu devredilen kısmı bağlar, saklı kararı devir bekleyen kalmayınca bir kez uygular (`RecipientPays` dosyası açık sayılmaz, erken uygulama ikinci dosya doğururdu). Eşik yalnız `normal` (ya da kararsız) bağlamadan sonra sorulur (`SalesEditRouter` 1196-1211). SaveChanges'ten sonra, commit'ten önce müşteri bir kez daha çözülür (birleştirme yarışı; tasarım yalnız koşucuda anar). Başka satırın yeni adımı eşzamanlı ikinci `decide`'da 2601 verirse 409 `stale`. **Seçimli nedende** dosya yolu yoktur: donmuş kümenin başka adımca (ya da devirle bu adıma geçmiş bağla) bağlı ya da kargolanmış olması erken çıkış değildir; seçim doğrulanıp bağlanır, karar seçimin bağlandığı dosyaya uygulanır (§4.6.2 "operatörün seçtiği küme bağlanır"). **Seçimsiz nedende** donmuş küme kilit altında koşucunun süzgecinden geçer (tasarımın bıraktığı yer): adım bağlıysa ya da kümenin bir kısmı bir adımın bağıyla bağlıysa dosya o bağınkidir (`shipmentVersion` zorunlu), bağlanabilir kalan bağlanır (hepsi bağlıysa bağlama yok), karar dosyaya uygulanır, adım `Bound`; bağlanabilir ve adımca bağlı hiçbir sipariş kalmadıysa (iptal, "Elle gir", silinme) karar uygulanmaz, adım `NeedsDecision(NothingToBind)` olur, yazım commit edilir, 409 `stale`, `LastRequestId` yazılmaz (Karar 20 gibi; operatör seçimli kartla karar verir).
24. **İndeks eklenmez; `paidRequest` okuyucunun sınırıyla.** `PaymentRequestRecordOrders (LicenseId, OrderId)` (S3a Karar 10) gerekmez: sipariş → kayıt aramaları kişinin kayıtlarından `RecordId` ile; prod'da dolu tabloya merge anında indeks kurulmaz. `paidRequest` siparişi içeren en yeni kaydın kalanından (okuyucunun okuduğu kapsamlar): 20 kapsamı aşan kişinin süresi geçmiş eski kapsamındaki sipariş normal grupta, işaretsiz gelir (para hareketi yok; (b) en çok işaretsiz kalır).
25. **Uyarı günde bir, aynı işin günlük girişiyle** (§14 "Gözlem"). `PaymentShipmentStepJob.AlertAsync` 05:23 UTC: bir günü geçen bekleyen adım ve bir günü geçen `Waiting`/`SessionLive` adım (`StateChangedAt`), lisans başına sayı, sorular kapalıyken de; tekilleştirme deposu gerekmez. "Yazan 5 dakikalık kargo işidir" cümlesi işin günlük girişi olarak okunur (docs).
26. **İşin kaydı bayraktan ve anahtardan bağımsız** (§2.7): `Program.ScheduleShippingStepJobs` `ScheduleBankJobs`'ın anahtar dalının dışında, `Testing` dışı blokta koşulsuz; `shipping-steps` `1-59/5 * * * *` (5 dakikalık ızgaranın, :02, :07, :13, :25'in ve günlük işlerin dakikalarının dışında), `shipping-steps-alert` `23 5 * * *`. Süresi dolmuş lisansın adımı da işlenir.
27. **Olaylar** (§2.6, §11.1). Yeni `Action`'lar: `ShipmentBound`, `ShipmentUnbound`, `ShipmentBondMoved`, `ShipmentKeptShipped`, `ShipmentDecided`, `ShipmentStepChanged`; `DecisionActions`'a girmez (karar anı ve onaylayan bozulmaz, S3b Karar 19). `StepId` ve `PaymentId` dolu, `TxId` ve `WpfCustomerId` boş; koşucu ve iş `System`/`Runner`, `decide` `BankActor.From`. `DetailsJson` yalnız Id (müşteri anahtarı değil), sayı, tutar ve kod. `Confirmed` olayına `shippingReason`, `shrunk[{id, amount, dropped}]` (kendiliğinden bağlanan küçülmüş kayıtlar) ve `difference` eklenir; §2.6'nın kapalı listesi docs işinde.
28. **Onaylananlar ve P1'in satırı.** Öğeye S3b Görev 15'in `ShipmentState`'i "en acil adım"dan (`PaymentShipmentStepRules.MostUrgent`: karar bekleyen > `ModeOff`/`RetryExhausted` > `SessionLive` > `Waiting` > `Reverting` > `Bound` > `Closed`), S3d `ShipmentReason` ve `ShipmentDifference` (Karar 21 a) ekler; `enabled` değilken de döner. P1'in "Evet" sayfasındaki kargo satırı sabit "Kargo kararı masaüstünde"dir; onaydan önce kesinleşmeyen canlı yayın hâlini onaydan sonra Onaylananlar verir: sunucu alanı eklenmez. **Tasarımdan ayrılır** (§7: "ya da 'yayın devredilince bağlanacak'").

## S3b'den beklenenler

Kodda yok; S3d tam bu adlarla tüketir, S3b birleşince (ya da dalda bitince) her biri yeniden denetlenir, ayrılırsa ilgili görev uyarlanır:
- **Görev 12:** `PaymentShipmentSteps.Revert(IEnumerable<PaymentShipmentStep> steps, DateTimeOffset now)` (izlenen, `Version + 1`, `StateChangedAt`, `NextAttemptAt = now`, `Attempts = 0`); `BankPaymentDecisionService.RevertAsync(Guid licenseId, Guid txId, BankRevertReason reason, int? revision, Guid requestId, BankActor actor, string destructionActor, CancellationToken ct) : Task<BankRevertReply>`; `BankRevertReply(BankDecisionReplyKind Kind, PaymentMatchDecision? Decision, int? DecisionRevision, PaymentStatus? PaymentStatus, bool ShipmentDecisionKept, bool Shipped, BankDecisionSurface? DecidedVia, DateTimeOffset? DecidedAt, bool Replayed)`; `BankRevertResultDto(string? Decision, int? DecisionRevision, string PaymentStatus, bool ShipmentDecisionKept, bool Shipped)`; `Reverted` olayının `DetailsJson {…, steps[], shipmentDecisionKept, shipped}`; testler `Kargo_adimlari_Reverting_yanit_kargo_alanlari`, SQL `Reverting_surerken_ayni_dekonta_Evet_yeni_adim`.
- **Görev 13:** `InDecisionTransactionAsync<T>`'nin `Func<Task<T>>? missingDecide` kolu (hareketsiz ödeme yolu).
- **Görev 14:** `BankPaymentDecisionService.ReverseAllocationAsync(Guid tenant, Guid allocationId, Guid requestId, BankActor actor, CancellationToken ct) : Task<AllocationReverseReply>`; içinde `PaymentAllocationWriter.ReverseAsync(IReadOnlyList<PaymentExpectationAllocation> tracked, DateTimeOffset now, CancellationToken ct)` (kodda var).
- **Görev 15:** `BankTransferItem` sonunda `string? ShipmentState` ("en acil adım"), Onaylananlar'ın iki kaynaklı tek imleçli birleşimi (`BankTransferReader`).
- **Görev 11, 17, 18:** `PaymentMatchReconcileJob` kurucusu ve `Program.cs` DI satırları; `PanelBankTransferConfirmConcurrencyTests` (fabrikası Görev 13'ün "Evet" yarışına emsal); README "Banka Faz 2 S3b tabanı" bloğu (S3d bloğu altına gelir), `BankQuestionsDeployTests`'in S3b iddiası.
- **Kodda olan dayanaklar:** `PaymentShipmentSteps.AddWaitingAsync` (Görev 5 `AddAsync` ile değiştirir), `ConfirmOnceAsync` 889-909, `AllocateReceiptAsync` 727-735, `ApproveBankReceiptOnceAsync` 616-625, `ConfirmDetails` 1784, `ConfirmFollowUp` 1827, `AfterConfirmAsync` 747, `IsRetryable` 1742.

## Dosya haritası

| Dosya (`LS/` = `OrderDeck.LicenseServer/`, `T/` = `OrderDeck.LicenseServer.Tests/`) | Sorumluluk | Görev |
|---|---|---|
| `LS/Domain/PaymentShipmentStep.cs`, `LS/Data/LicenseDbContext.cs`, `LS/Data/Migrations/*_BankShippingStepsS3d*` | `Excluded`, göç | 1 |
| `LS/Services/Bank/Expectations/PaymentExpectationReader.cs` | seçilen kayıtların tutarları (`Facts`) | 2 |
| `LS/Services/Bank/Shipping/PaymentShipmentStepRules.cs` (yeni), `LS/Domain/Bank/BankDecisionActions.cs` | saf kurallar, olay adları | 2 |
| `LS/Services/Bank/Shipping/ShippingOrderFilter.cs` (yeni), `LS/Services/Sync/Commands/SalesCommandLock.cs`, `SalesCommandScope.cs`, `SalesCommandService.cs` | süzgeç, kilit adı, K7, izleyen yükleme | 3 |
| `LS/Services/Sync/Commands/AttachShipmentCommandHandler.cs`, `SalesCommandService.cs`, `LS/Services/Bank/BankOptions.cs`, `LS/Tools/BankQuestionsCommand.cs`, `deploy/docker-compose.yml` | "Elle gir", kapı, CLI | 4 |
| `LS/Services/Bank/PaymentShipmentSteps.cs`, `LS/Services/Bank/BankPaymentDecisionService.cs` | doğum, kancalar, geri alma verisi | 5, 7-9 |
| `LS/Services/Bank/Shipping/PaymentShipmentStepRunner.cs` (yeni) | koşucu | 6, 8, 9 |
| `LS/Services/Bank/Shipping/PaymentShipmentStepJob.cs`, `ShippingStepTrigger.cs` (yeni), `LS/Program.cs` | iş, tetik, takvim, DI | 6-11 |
| `LS/Services/Bank/Shipping/ShortageTracker.cs` (yeni) | `Shortage` | 9, 11 |
| `LS/Services/Bank/Shipping/ShippingStepReader.cs`, `ShippingStepCandidates.cs`, `ShippingPreMark.cs`, `ShippingStepDecisionService.cs` (yeni); `LS/Controllers/Panel/PanelShippingStepsController.cs`, `ShippingStepDtos.cs` (yeni); `LS/Services/Bank/BankTransferReader.cs` | uçlar, sayaç ifadesi | 10, 11 |
| `LS/Services/Bank/BankTransferReader.cs`, `LS/Controllers/Panel/BankTransferDtos.cs` | Onaylananlar | 12 |
| `T/TestHelpers/BankServiceGraph.cs` | test grafiği (kurucu) | 5, 7, 9 |
| `deploy/README.md`, `T/Services/Bank/BankQuestionsDeployTests.cs` | işletim notu | 4, 14 |

### Task 1: Göç `BankShippingStepsS3d`: `PaymentShipmentStepOrder.Excluded` (2,5 sa)

**Files:** Modify `LS/Domain/PaymentShipmentStep.cs` (`PaymentShipmentStepOrder` 121-148 + `Excluded`; `RecordId` özeti 135-137 "boş hâlini S3d yazar" → yazar), `LS/Data/LicenseDbContext.cs` (1484-1490: eşleme düz bool, `HasDefaultValue` yok; S2a `SupportedByIbanMemory` emsali). Create (üretilir) `LS/Data/Migrations/<zaman>_BankShippingStepsS3d.cs`, `.Designer.cs`, snapshot. Test: Create `T/Data/BankShippingStepsS3dMigrationTests.cs` (`…ScriptTests` Docker'sız, `…MigrationTests`, `internal static BankShippingStepsS3dMigrationScenario`); Modify `T/Data/BankExpectationsS3aMigrationTests.cs` (174-178), `T/Data/BankModelTests.cs` (464 yanına), `T/Services/Bank/Expectations/PaymentExpectationReaderTests.cs` (`AddStep` 1412), `PaymentExpectationReaderRelationalTests.cs` (53).

**Interfaces:** Consumes S3b şeması (son göç `_BankSharedIbanS3b`), S2a senaryosunun yardımcıları (`NewDb`, `ExecAsync`, `CountAsync`, `ColumnsAsync`, `InsertAccountAsync`, `InsertPreS2aLicenseAsync`), `BankExpectationsS3aMigrationScenario.PreS3aStepOrderColumns`. Produces `public bool Excluded { get; set; }` (özet: "Kartta aday olup seçilmeyen donmuş satır (§4.6.2): koşucu ve bağ devri bağlamaz; bağlanmadığı için etkin tutarın `PriceAtApproval` kuralına girmez (S3a Karar 8e)"); `Up` yalnız `AddColumn<bool>("Excluded", "PaymentShipmentStepOrders", nullable: false, defaultValue: false)`, Türkçe özet, "`Down` kullanılmaz" (S3a göçü deseni).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Yalniz_Excluded_sutununu_ekler()                    // UpOperations: tek AddColumnOperation (tablo, ad, bool, NOT NULL, DefaultValue false); Drop/Rename/Sql yok
[Fact] Betikte_ONLINE_yok_Excluded_bit_NOT_NULL_DEFAULT()   // GenerateScript(_BankSharedIbanS3b, hedef): \bONLINE\b yok; "[Excluded] bit NOT NULL DEFAULT"
[Fact] Adim_siparisinin_Excluded_alani_zorunlu_varsayilani_false() // BankModelTests
[Fact] Excluded_satir_PriceAtApprovala_girmez()             // ReaderTests: 3×100 + 80, fiyat 100; Excluded ve bağsız satırın PriceAtApproval'ı 50 ⇒ etkin 380; aynı satır bağlı ⇒ 330 (koruma kolu)
```
- [ ] **Step 2: Koş** — `T(BankShippingStepsS3dMigrationScriptTests|BankModelTests|PaymentExpectationReaderTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Modeli değiştir, göçü üret** — `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet ef migrations add BankShippingStepsS3d --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations`; elle SQL yok.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç; `… dotnet ef migrations has-pending-model-changes …` → "No changes". Beklenen: geçer.
- [ ] **Step 5: SQL Server senaryosu** — `Goc_eski_imajin_INSERTi_Excluded_0_alir_eski_imaj_okur_varsayilan_kisit_var`: `_BankSharedIbanS3b`'ye kur, kolon listesi `PreS3aStepOrderColumns` ile eşit; S3b imajının ham INSERT'iyle adım ve iki satır (biri boş `RecordId`); hedefi uygula (süre `ITestOutputHelper`'a). İddialar: eski satırlar `Excluded = 0`; göçten sonra eski kolon listesiyle INSERT de 0; `sys.default_constraints`'te kısıt var; güncel model okur. `PaymentExpectationReaderRelationalTests.Bos_RecordIdli_adim_siparisi_…` ham SQL'le `Excluded = 1` bağsız satır da yazar: okuyucu düşmeden okur, kalan aynı (§15 Testler Göç: S3d geri alınınca önceki imaj S3d'nin yazdığı satırı okur).
- [ ] **Step 6: Eski senaryoları modelden bağımsızlaştır** — `BankExpectationsS3aMigrationTests` 174-178 `ToListAsync`'ten önce `.Select(o => new { o.OrderId, o.RecordId })` (veritabanı yalnız `_BankExpectationsS3a`'ya göçmüş; tam varlık `[Excluded]` seçip düşerdi; S3b Görev 1'in uyarlama emsali). S2a'nın `AssertOpenStepIndexAsync`'i adım siparişi yazmaz (koruma).
- [ ] **Step 7: Derle ve koş** — `B`; `S(BankShippingStepsS3dMigration|BankSharedIbanS3bMigration|BankExpectationsS3aMigration|BankDecisionsS2aMigration|BankPersonMatchingS2bMigration|PaymentExpectationReaderRelationalTests)`. Beklenen: geçer.
- [ ] **Step 8: Commit** — `C("feat(bank): adım siparişine Excluded sütunu ekleyen yalnız genişleten göç (S3d)", <dosyalar>)`

**Prod:** göç merge'te koşar: boş tabloya (merge öncesi sorgu 1) sabit varsayılanlı NOT NULL sütun, yalnız meta veri, kısa Sch-M. Okuyan ve yazan yok; S3b imajının INSERT'ini DEFAULT karşılar.

### Task 2: Okuyucunun kayıt tutarları ve adımın saf kuralları (4,5 sa)

**Files:** Modify `LS/Services/Bank/Expectations/PaymentExpectationReader.cs` (`PersonExpectations` 163-178 sonuna `Facts`; `ReadAsync` 391-405, `NoRequests` 410-413; özet 185 "S3d"), Create `LS/Services/Bank/Shipping/PaymentShipmentStepRules.cs`, Modify `LS/Domain/Bank/BankDecisionActions.cs`. Tests: Create `T/Services/Bank/Shipping/PaymentShipmentStepRulesTests.cs`; Modify `T/Services/Bank/Expectations/PaymentExpectationReaderTests.cs` (848 yanına).

**Interfaces:**
- `public sealed record RecordFacts(ExpectationRecord Record, RecordAmounts Amounts, int DroppedOrders);` `PersonExpectations` + `IReadOnlyDictionary<Guid, RecordFacts> Facts` (okunan her kayıt, listede olmayan dahil; tutarlar `AmountsOf`'tan; `DroppedOrders` istekteki siparişlerden iptal edilmiş ya da kişiden çıkmış olanlar).
- `public static class PaymentShipmentStepRules`: `PaymentShipmentStepReason? BirthReason(IReadOnlyList<RecordFacts> selection, decimal payment, decimal currentDebt, bool recipientPaysQuestion)` (Karar 5); `bool RecipientPaysQuestion(bool personRecipientPays, decimal? threshold, decimal? fee, IReadOnlyList<RecordFacts> units)` (Karar 6; `units` birim başına temsilcinin olgusu); `bool IsSelective(PaymentShipmentStepState state, PaymentShipmentStepReason? reason)` (`NeedsDecision` ∧ {`OrderSetUnknown`, `OrdersChanged`, `NothingToBind`}); `IReadOnlyList<PaymentShipmentStepDecision> AllowedDecisions(PaymentShipmentStepReason? reason, bool emptySelection)` (§4.6.2 "Geçerlilik"); `Expression<Func<PaymentShipmentStep, bool>> Pending` ve `bool IsPending(PaymentShipmentStep step)` (§4.6.3); `bool DecisionKept(PaymentShipmentStepState prior, PaymentShipmentStepDecision? decision)` (Karar 13); `bool AsksThreshold(PaymentShipmentStepDecision? decision, bool shipmentOpen, decimal pool, LicenseShippingSettingsStore.Snapshot settings)` (§4.6.1-6: karar yok ya da `normal`, dosya açık, ayar açık, havuz ≥ eşik; koşucunun (d)'si ve Karar 19'un kaldırması); `PaymentShipmentStep? MostUrgent(IEnumerable<PaymentShipmentStep> steps)` (Karar 28); `string Wire(PaymentShipmentStepDecision d)`, `bool TryParseDecision(string? wire, out PaymentShipmentStepDecision d)` (kebab).
- `BankDecisionActions` + `ShipmentBound`, `ShipmentUnbound`, `ShipmentBondMoved`, `ShipmentKeptShipped`, `ShipmentDecided`, `ShipmentStepChanged` (Karar 27); `DecisionActions` aynı.

- [ ] **Step 1: Düşen testleri yaz** (varsayılan istek 3×100 + 80 = 380, istekte eşik 500, ücret 80, alıcı-öder false; tutarlar `PaymentExpectationMath.Evaluate`'ten)

```csharp
[Theory] Dogum_nedeni_tablosu(string vaka)
// bir iptal (etkin 280, H2): 280 ⇒ yok; 200 ⇒ Shortage; 380 ⇒ OrdersChanged; 300 ⇒ OrdersChanged
// 3×400 ücretsiz (eşik 1000), bir iptal ⇒ etkin 880: 880 ⇒ yok; 2×100 + 80, bir iptal ⇒ 180: 180 ⇒ yok; fiyat 100→50: 330 ⇒ yok
// 950 + 60, 60 iptal (güncel net 1030 > 1010) ⇒ her tutarda OrdersChanged
// iptalsiz kişiden çıkan, fiyat artışı (damgasız push dahil), boş PriceAtRequest, takas 100→120 + 100→80 ⇒ OrdersChanged
// istekten sonra eklenen sipariş ⇒ yok; boş seçim, cumulative, legacy, kirasız ⇒ OrderSetUnknown;
// sıra: kirasız + fazla ödemeli H2 ⇒ OrderSetUnknown; H1, eksik ödeme ve alıcı-öder koşulu ⇒ Shortage
[Theory] Esik_sorusu(string vaka) // karar yok ya da normal, dosya açık, ayar açık, havuz ≥ eşik ⇒ true; hold, dosya kapalı, ayar yarım, havuz < eşik ⇒ false
[Theory] RecipientPays_kisi_bayragi_ve_cekmece_kosulu(string vaka) // bayrak + ayar açık + PT < eşik + ücretsiz birim ⇒ true;
// kargosu istenmiş (TBB > PT) ⇒ false; ücretsiz istek küçülmeyle ücret doğurmuş (3×400, eşik 1000, bir iptal; bugün 2000/150) ⇒ false;
// aynı istek değişmemiş, bugünkü eşik PT'nin üstünde ⇒ true; bayrak yok ⇒ false; ayar kapalı ya da yarım ⇒ false; PT ≥ eşik ⇒ false
[Fact] Cevap_2_ile_OrderSetReliable_secimsiz_nedenle_ayni() // Dogum_nedeni_tablosu'nun her satırında (S3a Karar 9; cevap 1'de döner)
[Theory] Gecerli_kararlar_ve_secimli_nedenler(string neden) // Threshold: ship-now, hold; boş seçim: normal; öbürleri: normal, hold, recipient-pays
[Theory] Bekleyen_adim_tanimi(string hal) // NeedsDecision, BoundNeedsDecision, Waiting/Reverting + ModeOff ya da RetryExhausted ⇒ true; SessionLive, nedensiz Waiting, Bound, Closed ⇒ false
[Theory] Karar_duruyor_mu(string vaka) // Bound+Hold, BoundNeedsDecision+RecipientPays ⇒ true; Waiting(SessionLive)+Hold, Bound+Normal, Bound+ShipNow ⇒ false
[Fact] En_acil_adim_sirasi_ve_kebab_tel()
[Fact] Kargo_olaylari_karar_anina_girmez()           // DecisionActions altı adı içermez
[Fact] Okuyucu_kayit_tutarlarini_ve_dusen_siparis_sayisini_verir() // ReaderTests: listede olmayan kayıt dahil; bütün siparişi iptal edilen kayıtta etkin 0
```
- [ ] **Step 2: Koş** — `T(PaymentShipmentStepRulesTests|PaymentExpectationReaderTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — kural özetine Karar 5, 6, 13 ve §4.6.3'ün bekleyen tanımı; okuyucu özetine "`Facts` doğumun girdisidir (S3d)".
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentExpectationMathTests|PaymentAllocationMathTests|BankDecisionCodesTests)` (koruma). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): kargo adımının doğum nedeni ve hâl kuralları (saf), okuyucunun kayıt tutarları", <dosyalar>)`

**Prod:** okuyucu her okumada var olan değerlendirmelerden bir sözlük daha kurar; görünür alan yok.

### Task 3: Ortak sipariş süzgeci, kilit adı, K7 ve izleyen yükleme (3 sa)

**Files:** Create `LS/Services/Bank/Shipping/ShippingOrderFilter.cs`; Modify `LS/Services/Sync/Commands/SalesCommandLock.cs` (`ShipmentResource` 57-58), `SalesCommandScope.cs` (`TryLoadOrdersAsync`, `RederiveAffectedAsync`), `SalesCommandService.cs` (157-170 → kapsam). Tests: Create `T/Services/Bank/Shipping/ShippingOrderFilterTests.cs` (InMemory saf), `T/Services/Sync/ShipmentLockNameTests.cs`, `T/Controllers/Licenses/SalesCommandsRelationalTests.ShippingFilter.cs` (partial, SQL).

**Interfaces:** `public enum ShippingOrderVerdict { Bindable, Live, Cancelled, BoundElsewhere, Backup, UnknownOrigin, OtherCustomer, Missing }`; `public static ShippingOrderVerdict ShippingOrderFilter.Classify(Order? order, StreamSession? session, string? canonicalCustomer, IReadOnlySet<string> customers)` (Karar 10; `session.ReleasedAt` dolu ⇒ devredilmiş; çağıranın kendi yayını kavramı yok, koşucu kopyası `Guid.Empty`). `public Task<IReadOnlyDictionary<Guid, Order>> SalesCommandScope.TryLoadOrdersAsync(IReadOnlyCollection<Guid> orderIds, CancellationToken ct)` (`LoadOrdersAsync` gibi izler ve K7 için bağı saklar; bulunmayanı atlar, `unknown-order` atmaz: silinmiş sipariş düşer). `internal Task<(IReadOnlyDictionary<Guid, Shipment> Shipments, IReadOnlyList<Guid> Derived)> SalesCommandScope.RederiveAffectedAsync(CancellationToken ct)` (Karar 12). `ShipmentResource` Karar 11.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Theory] Kilit_adi_GUIDde_kucuk_harf_ham_Idde_aynen(string id, string beklenen)
[Theory] Suzgec_siniflari(string vaka) // devredilmiş ⇒ Bindable; canlı ya da devrediliyor ⇒ Live; iptal, başka dosyada, yedek, OriginReplicaId ya da SessionId boş,
// asıl kaydı kümede olmayan, bulunmayan ⇒ düşme nedeni; ücret satırı Bindable
// SQL (SalesCommandsRelationalTests partial): Suzgecin_baglanabilir_kumesi_attach_adaylariyla_ayni — matris (devredilmiş, canlı, devrediliyor, iptal,
// bağlı, yedek, kaynaksız, yayınsız, ücret satırı, başka müşteri; çağıranın kendi yayını yok); süzgecin Bindable kümesi expected olarak gider
// ⇒ 200, changed = küme; bir eleman eksik ⇒ 409 stale (eşdeğerlik attach'ın kendi kuralıyla kanıtlanır, internal kurucu gerekmez)
```
- [ ] **Step 2: Koş** — `T(ShippingOrderFilterTests|ShipmentLockNameTests)`, `S(SalesCommandsRelationalTests.Suzgecin)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — K7 bloğu birebir taşınır (sıra: `AffectedBy` → `LoadAsync` → izlenen dosyalar → `DeriveAsync`); süzgeç özetine §4.6.2 H3/H4 ve harman notu.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(SalesShipmentCommandsTests|SalesCommandsTests|SalesLabelCommandsTests|SalesPriceCommandsTests|SalesBackupCommandsTests|SalesForceEndCommandTests)`, `S(SalesCommandsRelationalTests|ShipmentVersionTokenRelationalTests)` (koruma: K7 ve kilit davranışı aynı). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("refactor(sales-sync): kargo süzgecini, kilit adını ve K7'yi ortaklaştır", <dosyalar>)`

**Prod:** canlı: `attach-shipment`, `shipment-decision` ve öbür komutlar K7'yi taşınmış yardımcıdan koşar (davranış aynı, koruma testleri); kilit adı bugünkü küçük harfli istemcide değişmez.

### Task 4: "Elle gir": işaretli alt küme, `Bank:MinClientVersion` kapısı ve `enable`'ın üçüncü koşulu (4 sa)

**Files:** Modify `LS/Services/Sync/Commands/AttachShipmentCommandHandler.cs` (özet 8-39, `Payload` 57, `Body` 59, `TryParse` 80-83, `ExecuteAsync` 104-118), `SalesCommandService.cs` (kurucuya `IOptions<BankOptions>`; kapı ve lisansın `BankQuestionsSince` okuması 127-130 arasına), `LS/Services/Bank/BankOptions.cs`, `LS/Tools/BankQuestionsCommand.cs` (özet 10-31, `RunAsync` 57-72, `RunEnableAsync` 80-147), `deploy/docker-compose.yml` (211'den sonra), `deploy/README.md` (.env şablonu 152-155). Tests: `T/Controllers/Licenses/SalesShipmentCommandsTests.cs` (211 koruma; yeni), `T/Tools/BankQuestionsCommandTests.cs` (90 çağrı, 128-192), `T/Tools/BankQuestionsCommandRelationalTests.cs` (87'deki yardımcı geçerli sürüm geçirir; 126-131, 170-175, 196-201 ve 218-223'ün birebir çıktısına "Koşul 3 — Bank:MinClientVersion tanımlı: TUTUYOR (0.9.20)" satırı, "Plan gereği değişen"), `T/Services/Bank/BankQuestionsDeployTests.cs` (17-35).

**Interfaces:** `public sealed record Payload(string CustomerId, Guid ProposedShipmentId, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Subset = false);` `Body(string? CustomerId, Guid? ProposedShipmentId, bool? Subset)` (Karar 2). `BankOptions.MinClientVersion` (`string?`) ve `public ClientVersion? ParseMinClientVersion() => ClientVersion.Parse(MinClientVersion);` (Karar 3). `BankQuestionsCommand.RunEnableAsync(LicenseDbContext db, ToggleArgs args, bool decisionLayerReady, string? bankMinClientVersion, TextWriter output, TextWriter error, CancellationToken ct)`; `RunAsync` `config["OrderDeck:Bank:MinClientVersion"]`'ı okur (Karar 4). Compose: `OrderDeck__Bank__MinClientVersion: "${OrderDeck__Bank__MinClientVersion:-}"` (metin, boş varsayılan güvenli). README şablonu: `# OrderDeck__Bank__MinClientVersion=` ve açıklaması (B-W1 sürümü; boşken `enable` reddeder; sorular açılmış lisansta eski WPF'in "Elle gir"i 409).

- [ ] **Step 1: Düşen testleri yaz** (fabrika `ExtraConfig` ile `OrderDeck:Bank:MinClientVersion = 0.9.20`; kit'in User-Agent'ı `OrderDeck-WPF/0.9.11`)

```csharp
[Fact] Attach_aday_kumesi_beklenenden_farkliysa_409_stale_guncel_kume_yazim_yok() // (koruma) işaretsiz: "eksik", "aday olmayan fazla", "bayat sürüm" aynen
[Fact] Isaretli_attach_yalniz_secilenleri_baglar_yanit_baglananlari_doner() // a, b, ücret satırı; expected [a] ⇒ 200, changed [a], b bağsız ve sürümü aynı
[Fact] Isaretli_attach_aday_olmayan_ya_da_bayat_surumlu_Id_409_stale_candidates_ve_current_korunur()
[Fact] Isaretli_bos_expected_esitlik_kuralinda()       // aday varken 409 stale, yokken unchanged
[Fact] Isaretsiz_yukun_ozeti_degismez()                // SalesCommandHash.Compute(new Payload(c, p)) == Compute(new { customerId = c, proposedShipmentId = p }); işaretli farklı
[Theory] Banka_kapisi(string vaka) // Since dolu: UA 0.9.11 ⇒ 409 client-update-required, dosya, bağ ve günlük yok; UA yok ⇒ 409; ayar tanımsız ⇒ 409 + Error logu;
// UA 0.9.20 ⇒ 200; Since boş + UA 0.9.11 ⇒ 200 (bugünkü); shipment-decision Since dolu + UA 0.9.11 ⇒ 200; mod Off ⇒ mode-off (koruma, kapıdan önce)
[Fact] Banka_kapisi_yeniden_oynatmadan_sonra_ilk_yanit_doner() // Since boşken uygulanan komut, Since dolunca aynı CommandId ⇒ 200 ilk yanıt
[Fact] Kuru_enable_kosul_3_satirini_basar() // "Koşul 3 — Bank:MinClientVersion tanımlı: TUTUYOR (0.9.20)"; boş ⇒ TUTMUYOR (boş); bozuk ⇒ TUTMUYOR
[Theory] Mod_Off_iken_apply_1_yazmaz(...) // teoriye koşul 3 satırları; ayar tanımsızken --apply 1, hiçbir şey yazılmaz (koşul 1 ve 2 tutsa da)
[Fact] Compose_MinClientVersion_bos_varsayilanla_gecirir()  // ve README_env_sablonunda_MinClientVersion_satiri_var
```
- [ ] **Step 2: Koş** — `T(SalesShipmentCommandsTests|BankQuestionsCommandTests|BankQuestionsDeployTests)`. Beklenen: derleme hatası; sonra yeni testler düşer, koruma geçer.
- [ ] **Step 3: Uygula** — işleyici özetine işaretli kip ve Karar 2; servis özetine kapının yeri (Karar 3); CLI özetinde "başka ayar okunmaz" → yalnız bu anahtar; `RunEnableAsync` özetine koşul 3.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `S(BankQuestionsCommandRelationalTests)` (dört birebir çıktı Koşul 3 satırıyla), `S(SalesCommandsRelationalTests)`, `T(SalesCommandsTests|SalesReplicaTouchTests|ClientVersionTests)` (koruma). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(sales-sync): Elle gir'in işaretli alt kümesi, Bank:MinClientVersion kapısı ve enable'ın üçüncü koşulu", <dosyalar>)`

**Prod:** canlı ve davranışsız: bugünkü PC'ler işaret göndermez, işaretsiz istek bugünkü eşitlikte; kapı uyur (merge öncesi sorgu 2: `BankQuestionsSince` dolu lisans yok); kuru `enable` "Koşul 3 … TUTMUYOR (boş)" basar (`--apply` koşul 2 ile zaten reddediyordu); compose'a boş anahtar (compose değişince deploy `.prev` yolunu kullanır).

### Task 5: Doğum: neden "Evet"in SaveChanges'inde (5 sa)

**Files:** Modify `LS/Services/Bank/PaymentShipmentSteps.cs` (`AddWaitingAsync` → `AddAsync`, `NewStep` 112-136, özet 10-29; `BirthAsync`, `SelectionOfAsync`), `LS/Services/Bank/BankPaymentDecisionService.cs` (`ConfirmOnceAsync` 889-909, `ConfirmDetails` 1784-1795; özet 216). Tests: Modify `T/Services/Bank/BankConfirmTests.cs` (596, 653 ve adım iddiası taşıyan öbürleri; `ConfirmDetailsOf`'un birebir anahtar listesi 2252-2253), Create `T/Services/Bank/Shipping/ShippingStepBirthTests.cs`.

**Interfaces:**
- `public sealed record ShrinkTrace(Guid Id, decimal Amount, int Dropped);` (Web seçenekleri `{id, amount, dropped}` yazar, `ConfirmDetails.Pick` gibi) `public sealed record ShippingBirth(PaymentShipmentStepReason? Reason, bool OrderSetReliable, IReadOnlyList<ShrinkTrace> Shrunk, decimal? Difference);`
- `PaymentShipmentSteps.BirthAsync(LicenseDbContext db, Guid licenseId, PersonExpectations person, IReadOnlyCollection<Guid> selected, decimal payment, CancellationToken ct) : Task<ShippingBirth>` (Karar 5-6; bugünkü kargo ayarı ve kişinin bayrağı burada okunur; `Shrunk` yalnız neden yokken H2'li kayıtlar, `Difference` yalnız fazla ödemeli `OrdersChanged`'da `payment − debt`).
- `PaymentShipmentSteps.AddAsync(LicenseDbContext db, Guid licenseId, Guid paymentId, IReadOnlyCollection<Guid> selectedRecords, Guid approvedCanonical, PaymentShipmentStepReason? reason, DateTimeOffset now, CancellationToken ct) : Task<IReadOnlyList<PaymentShipmentStep>>` (neden yoksa `Waiting`, `NextAttemptAt = now`; varsa `NeedsDecision` + neden, `NextAttemptAt` boş; donmuş küme, `RecordId`, `PriceAtApproval` ve `CustomerKey` S3b Karar 25'in kuralı; kümesiz onayda siparişsiz adım). S6 ikisini çağırır.
- `PaymentShipmentSteps.SelectionOfAsync(LicenseDbContext db, Guid licenseId, Guid paymentId, CancellationToken ct) : Task<IReadOnlyList<Guid>>` (Karar 1).
- `ConfirmDetails` + `string? ShippingReason, IReadOnlyList<ShrinkTrace>? Shrunk, decimal? Difference` (993'teki dekonta bağlama kurucusu boşlarla; boşlar da yazılır); olayın `OrderSetReliable` sütunu `ShippingBirth.OrderSetReliable`.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Istek_secilmeden_ve_cumulative_secimde_tahsis_yok_siparissiz_adim() // DEĞİŞİR: adım NeedsDecision(OrderSetUnknown), siparişsiz, NextAttemptAt boş
[Fact] Kargo_adimi_musteri_satiri_basina_donmus_kume()   // DEĞİŞİR: iptal, kişiden çıkan ve 100→95 ⇒ IG ve TT adımı NeedsDecision(OrdersChanged); donmuş satırlar aynı
[Theory] Dogum_her_adima_ayni_neden(string vaka) // bir iptal: 280 ⇒ iki adım Waiting nedensiz, olay {shippingReason: null, shrunk: [{id, 100, 1}]};
// 200 ⇒ Shortage; 380 ⇒ OrdersChanged, difference 100, bakiye satırı yok
[Fact] Ucretsiz_istekte_esik_altina_dusen_kume_istekteki_ucretle_ayar_sonradan_degisse_de() // 3×400, bir iptal, 880 ⇒ etkin 880, ücret 80 (istekteki eşikten),
// kalan 0, Shortage ve OrdersChanged yok; bugün 2000/150 ve kişi sonradan alıcı ödemeli olsa da ücret kalır, nedensiz (doğmuş ücret ödendi, Karar 6)
[Fact] Ucret_istemis_istekte_kucuk_kume_istekteki_ucretle()  // 2×100 + 80, bir iptal, 180 ⇒ nedensiz
[Fact] Iptalden_sonra_330_ve_50_ikisi_de_OrdersChanged()     // kalan −50, sonra −100
[Fact] RecipientPays_bayragi_yalniz_IG_satirinda_TT_adimi_da_sorulur_kargosu_istenmiste_sorulmaz()
[Fact] Bu_dekontu_onayla_ayni_dogum_kurali_dekontun_Idsiyle()
[Fact] Confirmed_olayinin_OrderSetReliable_degeri_secilen_kumeden() // A 200 + B 300, 400: yalnız B ⇒ true; A+B ⇒ true (H1, eksik ödeme; cevap 2)
[Fact] Secim_olaydan_okunur_cumulative_dahil_yeniden_onayda_en_yenisi()
[Fact] Guncel_borc_secimin_birimlerinden_cift_sayim_yok() // Delivered 380 + ondan yeni Unconfirmed 380 seçili, 380 ⇒ nedensiz (borç 760 değil);
// A 200 (t1) + B 300 (t2), 400: A+B ⇒ Shortage (borç 500), yalnız B ⇒ nedensiz; alıcı ödemeli kişide ücretsiz 300 + ondan yeni hatırlatması,
// 300, eşik 500 ⇒ RecipientPays (PT birim başına 300; toplam 600 eşiği geçip soruyu yutardı)
```
- [ ] **Step 2: Koş** — `T(BankConfirmTests|ShippingStepBirthTests)`. Beklenen: derleme hatası; sonra yeni testler, iki S3b testi (eski adım iddiası) ve `ConfirmDetailsOf`'u (`DecisionDetails` yoluyla da) kullanan testler (anahtar listesi) düşer.
- [ ] **Step 3: Uygula** — `ConfirmOnceAsync`: tahsisten önce (`person` ödeme öncesi okumadır) `BirthAsync`, sonra `AddAsync(…, birth.Reason, …)`; `AddWaitingAsync` silinir; `PaymentShipmentSteps` özetinin "Neden yok … S3d'dedir" paragrafı doğum kuralına döner; `BankConfirmTests`'te `PaymentShipmentSteps` ya da adım hâli iddia eden öbür testler yeni kuralla gözden geçirilir, `ConfirmDetailsOf`'un listesi `shippingReason`, `shrunk`, `difference` ile uzar; değişen her iddia "Plan gereği değişen" listesine.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentExpectationReaderTests|PaymentShipmentStepRulesTests|PanelBankTransfersControllerTests|DecisionWriteConventionTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): kargo adımı Evet'in kaydında nedeniyle doğsun, seçim olaydan okunsun", <dosyalar>)`

**Prod:** uyur (`confirm` 409 `questions-off`).

### Task 6: Koşucu: bağlama (8,5 sa)

**Files:** Create `LS/Services/Bank/Shipping/PaymentShipmentStepRunner.cs`; Modify `LS/Program.cs` (DI). Tests: Create `T/Services/Bank/Shipping/PaymentShipmentStepRunnerTests.cs` (InMemory), `PaymentShipmentStepRunnerRelationalTests.cs` (SQL).

**Interfaces:** `public sealed class PaymentShipmentStepRunner(LicenseDbContext db, ShipmentAmountDeriver shipmentAmounts, SessionReleaser releaser, CustomerIdResolver customerIds, PaymentExpectationReader expectations, LabelRuleApplier labels, ILogger<PaymentShipmentStepRunner> log)`; `public const int AttemptsPerRun = 3; public const int ExhaustAfter = 12;` `RetryDelay` 4 dk, `ExhaustedDelay` 1 sa, `LiveDelay` 4 dk (Karar 8); `public Task<StepRunOutcome> RunAsync(Guid stepId, CancellationToken ct)`; `public enum StepRunOutcome { Skipped, ModeOff, Waiting, Bound, NeedsDecision, Closed, Retried, Exhausted }`. Kullanır: `ShipmentBindCore.BindAsync`, `ShipmentDecisionCore.ApplyAsync`, `SalesModeDisable.Build(...).Shipments[0].NewOriginReplicaId`, `LicenseShippingSettingsStore.ReadAsync`, `ShippingRules.IsEnabled`/`ReachesThreshold`, `TryApplyAndSaveByWpfCustomersAsync(licenseId, WaLabelEvent.ShipmentStatusChanged, …)`. Bir denemenin sırası (testlerin belirlemediği):

```text
adım (izlemesiz): Waiting/Reverting değilse Skipped → işlem → mod (WithReadCommittedLock): Off ⇒ Reason ModeOff, NextAttemptAt +4 dk, Version+1, commit
→ müşteri = CanonicalHexOf(CustomerKey) → scope (kopya Guid.Empty, sunucu anı) → ship kilidi → adım izlenerek yeniden (satırlarıyla); hâl değiştiyse Skipped
→ müşteri yeniden; değiştiyse baştan → açık dosyalar (LoadOpenShipmentsAsync) → satırların siparişleri (TryLoadOrdersAsync) ve yayınları
→ Reverting ⇒ Görev 8 → Classify; adımın bağı siparişinkine eşit satır "bağlı"; Excluded atlanır
→ Bindable varsa: ProposedShipmentId = yeni Guid (her denemede, Karar 9); köken SalesModeDisable kuralı; BindAsync; satırlara Bound* = siparişin ShipmentId/ShipmentSetAt; PaidPrice (Karar 15)
→ hâl: Live kaldıysa Waiting/SessionLive, NextAttemptAt +4 dk (saklı karar bekler); değilse sırayla
   (a) hiçbir satır bağlı değil ve hepsi düştü: kalan ödemesi ⇒ Bound, değilse NeedsDecision(NothingToBind)
   (b) Karar 21 (b)'nin iptali ⇒ BoundNeedsDecision(OrdersChanged), saklı karar yine uygulanır
   (c) saklı karar ⇒ ShipmentDecisionCore (normal: yok; dosya Shipped ise yazılmaz; kaynağı Shortage ise önce kalan, Görev 9)
   (d) AsksThreshold (karar normal ya da yok, dosya açık, havuz = müşteri satırının Pending/Held dosyaları eşikte) ⇒ BoundNeedsDecision(Threshold)
   (e) Bound; Attempts 0
→ RederiveAffectedAsync → olaylar (ShipmentBound: bağlanan ve düşen sayıları nedenine göre) → SaveChanges → müşteri yeniden; değiştiyse geri al, baştan → commit
→ durum değiştiyse ShipmentStatusChanged etiketi. Yeniden denenebilir hata: izleyici temizlenir, en çok 3; sonra Karar 9
```
"Kalan ödemesi" (§4.6.1-5): düşenlerin hepsi başka canlı adımın kurduğu bağla bağlı (okuyucunun `SetBy` eşitliği), o adımın satırının kaydı bu satırınkiyle aynı normalleştirilmiş kapsamda (`PaymentExpectationReader.ScopeOf`) ve bu ödemenin o kapsamın bir kaydına geri alınmamış tahsisi var. "Elle gir"le önceden bağlanmış ödemeye "Evet" ve mod On'a dönüşte bağlanmış küme bu kuralla bir kez `NothingToBind` sorar.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Nedensiz_adim_bagi_kurar_satir_bagi_siparisinkiyle_ayni_olay_ShipmentBound() // istekten sonra basılan etiket bağsız kalır
[Fact] Yeni_dosya_Pending_turetilmis_komut_damgali_koken_SalesModeDisable_kuraliyla() // yayının sahibi B, sipariş kaynağı A ⇒ B; zincir en yeniye
[Fact] Fiyati_duzeltilmis_siparis_PaidPrice_onay_fiyati_PriceSetAt_bag_ani() // onay 100, güncel 120 ⇒ PaidPrice 100; PaidPrice doluysa dokunulmaz
[Fact] Fiyati_dusup_odenen_siparis_kosucu_baglayinca_fiyat_donusu_kalani_acmaz() // 100→50, 330 ödenir, koşucu bağlar (PriceAtApproval 50), fiyat 100'e döner ⇒ kalan 0
[Fact] Canli_yayin_bekler_kismen_devredilen_baglanir_SessionLive_dort_dakika()
[Theory] Kismen_baglanan_adimin_dosyasi_kapaninca_kalan_yeni_dosyaya_baglanir(string vaka) // SessionLive kısmı P'yi açar; P ship-now ya da
// recipient-pays ile kapanır; devirden sonra kalan yeni Id'li dosyaya, ShipmentContentConflict yok, Attempts 0 (Karar 9)
[Theory] Dusen_siparis_baglanmaz_sayisi_olaya(string neden) // iptal, başka dosyada, kaynaksız, yedek, silinmiş, başka müşteri
[Fact] Kopya_Idli_donmus_siparis_asil_kayda_cozulerek_baglanir()
[Fact] Birlestirmeden_sonra_iki_adim_ayni_asil_kayda_cozulur_tek_dosya()
[Theory] Onaydan_sonra_iptal(string vaka) // 280 ödenmiş + iptal (kalan 0) ⇒ sorulmaz, Bound; tam ödenmiş + iptal (kalan −100) ⇒ BoundNeedsDecision(OrdersChanged);
// kart satırı ⇒ sorulur; kart kararından önce iptal edilmiş dokunulmamış satır ⇒ sorulmaz; damgasız iptal ⇒ sorulur
[Fact] Hepsi_dusen_kume_NothingToBind_kalan_odemesinde_Bound()
[Fact] Elle_girle_baglanmis_odemeye_Evet_ve_mod_Ona_donuste_NothingToBind_bir_kez()
[Fact] Esik_devir_bekleyen_kalmayinca_havuz_esige_ulastiysa_Threshold_bekleyen_iptal_once_sorulur()
[Fact] Saklanan_karar_devirde_bir_kez_uygulanir_nedeni_sormaz_esik_yalniz_normalde()
[Fact] Mod_Offta_ModeOff_bekler_bekleyen_sayilir_Ona_donunce_baglar()
[Fact] Uc_denemede_dusen_adim_dort_dakika_ileri_on_ikide_RetryExhausted_saatte_bir_basarida_sifir() // RaceSaveHook
[Fact] Kosucu_bayrak_anahtar_ve_baglantiya_bakmaz()          // off lisans, anahtarsız fabrika
[Fact] Durum_degisince_commit_sonrasi_ShipmentStatusChanged_etiketi()
// SQL: Kosucu_sorgulari_SQLe_cevrilir_musteri_parametreyle_468_yok; Kosucu_ship_kilidini_attach_ile_ayni_adla_alir (AppLockWaiterProbe: tutulan attach kilidi bekletir)
```
- [ ] **Step 2: Koş** — `T(PaymentShipmentStepRunnerTests)`, `S(PaymentShipmentStepRunnerRelationalTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — özete §4.6.1-4/5/6/7, §4.6.4, Karar 7-12, 15, 21 (b); log yalnız sayı ve Id.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(SalesShipmentCommandsTests|ShipmentSyncModeOnTests|OrderSyncShipmentRuleTests)` (koruma: K4, çekirdekler). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): kargo adımını bağlayan koşucu", <dosyalar>)`

**Prod:** uyur: kod ve DI canlı, adım yok, tetik yok.

### Task 7: 5 dakikalık iş, tetik ve günlük uyarı (4 sa)

**Files:** Create `LS/Services/Bank/Shipping/PaymentShipmentStepJob.cs`, `ShippingStepTrigger.cs`; Modify `LS/Program.cs` (DI; `ScheduleShippingStepJobs` ve 1196-1199 yanında çağrısı), `LS/Services/Bank/BankPaymentDecisionService.cs` (kurucu; `ConfirmFollowUp` + `IReadOnlyList<Guid> WaitingSteps`; `AfterConfirmAsync` sonu), `T/TestHelpers/BankServiceGraph.cs`. Tests: Create `T/Services/Bank/Shipping/PaymentShipmentStepJobTests.cs`; Modify `T/Services/Bank/BankConfirmTests.cs` (commit sonrası).

**Interfaces:** `[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)] public sealed class PaymentShipmentStepJob(LicenseDbContext db, PaymentShipmentStepRunner runner, AdminJobAlerts alerts, ILogger<PaymentShipmentStepJob> log)`; `JobId = "shipping-steps"`, `Cron = "1-59/5 * * * *"`, `AlertJobId = "shipping-steps-alert"`, `AlertCron = "23 5 * * *"`, `BatchSize = 200`; `[DisableConcurrentExecution(300)] public Task RunAsync(CancellationToken ct)` (vadesi gelen `Waiting`/`Reverting`, `RetryExhausted` dahil, `IX_PaymentShipmentSteps_Due` ile; `Threshold` ya da `Shortage` bekleyen bağlı adımın dosyası artık `Pending`/`Held` değilse `Bound`, `OrdersChanged` kalır; `BankMatchSweepJob`'ın hata yalıtımı: adım başına hata loglanır, sıradaki koşar, sonda istisna); `public Task RunStepsAsync(Guid[] stepIds, CancellationToken ct)` (Hangfire arayüz tipini açamaz: dizi); `[DisableConcurrentExecution(300)] public Task AlertAsync(CancellationToken ct)` (Karar 25; konu "Kargo adımları bekliyor", gövde lisans Id'si ve iki sayı). `public sealed class ShippingStepTrigger(IBackgroundJobClient jobs, ILogger<ShippingStepTrigger> log) { public void Enqueue(IReadOnlyCollection<Guid> stepIds); }` (boşsa yok; hata yutulur, log). `public static void Program.ScheduleShippingStepJobs(IRecurringJobManager manager)` (Karar 26). Karar servisinin kurucusuna `ShippingStepTrigger`; "Evet" yalnız `Ok` ∧ `!Replayed`'de nedensiz adımları kuyruğa alır.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Is_bos_tabloda_yazmaz_uyari_gondermez()
[Fact] Cokmeden_sonra_vadesi_gelen_Waiting_adimi_is_baglar()           // tetik düşmüş, NextAttemptAt geçmiş ⇒ Bound
[Fact] SessionLive_adim_her_tikta_islenir_devirden_sonra_baglanir()  // NextAttemptAt +4 dk, sonraki tıkta vadeli (Karar 8)
[Fact] RetryExhausted_adim_saatte_bir_denenir()
[Fact] Esik_ya_da_Shortage_bekleyen_bagli_adimin_dosyasi_kapandiysa_Bound_OrdersChanged_kalir()
[Fact] Uyari_bir_gunu_gecen_bekleyen_ve_SessionLive_adimi_lisans_basina_sayar_kisisel_veri_yok_sorular_kapaliyken_de()
[Fact] Takvim_anahtarsiz_da_iki_isi_UTC_kaydeder()  // ScheduleShippingStepJobs(new RecurringJobManager(new MemoryStorage())): iki iş, Cron'lar
[Fact] Is_ve_servisler_DI_kapsamindan_HashKey_olmadan_cozulur()
[Fact] Evet_commit_sonrasi_nedensiz_adimlari_kuyruga_alir_yinelenen_istekte_ve_NeedsDecisionda_almaz() // BankConfirmTests: EnqueuedJobs'ta RunStepsAsync
[Fact] Tetik_kuyruga_alamazsa_log_karar_kalir()
```
- [ ] **Step 2: Koş** — `T(PaymentShipmentStepJobTests|BankConfirmTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — `Program.cs` özetine takvimin dakika gerekçesi (ızgara, :02, :07, :13, :25, 04:xx ve 05:17 dışı); `ScheduleBankJobs`'a dokunulmaz.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(BankJobsDiTests|SalesCommandLogRetentionJobTests|PersonBalanceVerifyJobTests)` (koruma; `SalesCommandLogRetentionJobTests` `ScheduleSalesSyncJobs`'u InMemory koşar, `SalesReleaseRepairJobTests` SQL Server sınıfıdır ve `T`'de hiç koşmaz). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): kargo adımının 5 dakikalık işi, commit sonrası tetiği ve günlük uyarısı", <dosyalar>)`

**Prod:** canlı: iki yinelenen iş kaydolur; 5 dakikada bir boş tabloyu filtreli indeksle tarar, günlük uyarı boş geçer (e-posta yok). Tetik "Evet"te (uyur).

### Task 8: Koşucu: çözme, bağ devri ve geri alma yanıtının verisi (5 sa)

**Files:** Modify `LS/Services/Bank/Shipping/PaymentShipmentStepRunner.cs` (`Reverting` dalı), `LS/Services/Bank/PaymentShipmentSteps.cs` (`Revert` + `Reason = null`; `RevertEffectsAsync`), `LS/Services/Bank/BankPaymentDecisionService.cs` (`RevertAsync` ve hareketsiz yol: yanıtın iki alanı ve olayın aynıları; commit sonrası `Reverting` adımların tetiği). Tests: Create `T/Services/Bank/Shipping/PaymentShipmentStepRevertTests.cs`; Modify `T/Services/Bank/BankRevertTests.cs`, SQL `T/Controllers/Panel/PanelBankTransferRevertConcurrencyTests.cs`.

**Interfaces:** `public sealed record RevertEffects(bool ShipmentDecisionKept, bool Shipped);` `PaymentShipmentSteps.RevertEffectsAsync(LicenseDbContext db, IReadOnlyList<PaymentShipmentStep> steps, CancellationToken ct) : Task<RevertEffects>` (`Revert`'ten ÖNCE, önceki hâlden; Karar 13). Koşucunun `Reverting` dalı (Görev 6'nın sırasında "Reverting ⇒" noktası):

```text
her satır: bağı adımın değilse dokunulmaz ("Elle gir", başka PC, başka adım) → dosya Shipped ⇒ bağ kalır, ShipmentKeptShipped
→ değilse bağ devri (Karar 14) ⇒ hedef satıra Bound*, hedefin Version+1, ShipmentBondMoved
→ yoksa çözme: ShipmentId boş, ShipmentSetAt = scope.Now, MarkChanged(Shipment); PaidPrice (Karar 15) ⇒ MarkChanged(Price); ShipmentUnbound
→ saklı karar ve devri bekleyen seçim düşer; adım Closed, Version+1, StateChangedAt; RederiveAffectedAsync (eski dosya); hiç bağlanmamış adım doğrudan Closed
mod Off ⇒ Reverting/ModeOff bekler; Excluded satır korunur; satır silinmez
```

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Cozme_yalniz_adimin_kurdugu_kargolanmamis_bagi_cozer_damga_ilerler() // ShipmentSetAt sunucu saati, dosya türetilir, adım Closed
[Fact] Elle_gir_ve_baska_PCnin_sonradan_kurdugu_bag_korunur()
[Fact] Bag_kapsayan_en_eski_canli_adima_gecer_Excluded_satira_gecmez()       // hedefin Version'ı +1; boş seçimle Bound olmuş NothingToBind adımına geçer
[Fact] Kargolanmis_dosyada_bag_kalir_ShipmentKeptShipped_kalan_acik_gorunur() // okuyucu Closed adımın bağını saymaz
[Fact] Hic_baglanmamis_adim_dogrudan_Closed_saklanan_karar_ve_secim_duser()
[Fact] PaidPrice_yalniz_adimin_yazdigi_ise_silinir_PriceSetAt_cozme_ani()
[Fact] Kart_seciminin_bagi_bos_RecordIdli_satir_dahil_cozulur_satir_silinmez()
[Fact] Mod_Offta_Reverting_ModeOff_bekler()
[Fact] Hareketi_silinmis_onayin_adimi_da_cozulur()                          // S3b Görev 13'ün yolu; koşucu hareket okumaz
[Fact] Kargo_adimlari_Reverting_yanit_kargo_alanlari() // S3b testi Karar 13'le: Bound+Hold ⇒ kept; Waiting(SessionLive)+Hold ⇒ false;
// ship-now'la kargolanmış ⇒ shipped; Reverting'de Reason boş; olayın DetailsJson'ı aynı değerler
// SQL: Reverting_surerken_ayni_dekonta_Evet_yeni_adim genişler: eski adımın koşusu kilit zaman aşımıyla ertelenmişken dekont yeniden onaylanır,
// RunStepsAsync yalnız yeni adımın Id'siyle ⇒ koşucu önce eski adımı işler (bağ yeni adıma geçer), yeni adım NothingToBind'e düşmeden Bound
```
- [ ] **Step 2: Koş** — `T(PaymentShipmentStepRevertTests|BankRevertTests)`, `S(PanelBankTransferRevertConcurrencyTests)`. Beklenen: derleme hatası; sonra yeni kollar düşer.
- [ ] **Step 3: Uygula** — koşucu özetine §4.6.5 ve Karar 13-17; "aynı müşteride önce `Reverting`" (§4.6.1-4) yalnız bir partide değil: koşucu bir `Waiting` adımdan önce aynı asıl müşterinin `Reverting` adımlarını veritabanından okur (tetik yalnız yeni adımı verse, vadeleri gelmemiş olsa da) ve ayrı işlemlerde önce onları koşar; biri bitmezse (`ModeOff`, deneme düşmesi) `Waiting` adım o koşuda bağlamaz, `NextAttemptAt` +4 dk (yoksa eski bağ yeni adımı `NothingToBind`'e düşürür, sonra devirle ona geçip boş kart sordururdu).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentShipmentStepRunnerTests|PaymentExpectationReaderTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): geri alınan onayın kargo bağını çöz ya da kapsayan adıma devret", <dosyalar>)`

**Prod:** uyur (onay yok; geri alma ucu `stale`/404).

### Task 9: `Shortage` kalanı izler (6 sa)

**Files:** Create `LS/Services/Bank/Shipping/ShortageTracker.cs`; Modify `LS/Services/Bank/BankPaymentDecisionService.cs` (`ConfirmOnceAsync` 894'ten sonra; `AllocateReceiptAsync` 727-735 ve `ApproveBankReceiptOnceAsync`'in commit'i (624) sonrası tetik; `RevertAsync`, hareketsiz yol ve `ReverseAllocationAsync`'te `ReverseAsync`'ten sonra), `PaymentShipmentStepJob.cs` (kurucuya `ShortageTracker`; `RunAsync`'e bekleyen `Shortage` adımlarının kaldırma geçişi, ödeme başına bir okuma), `PaymentShipmentStepRunner.cs` (kurucuya `ShortageTracker`; (c)'den önce saklı kararın kalanı, Karar 19), `LS/Program.cs`, `T/TestHelpers/BankServiceGraph.cs`. Tests: Create `T/Services/Bank/Shipping/ShortageTrackerTests.cs`.

**Interfaces:** `public sealed class ShortageTracker(LicenseDbContext db, PaymentExpectationReader expectations, CustomerIdResolver customerIds)` (Karar 19): `Task<IReadOnlyList<Guid>> LiftOnAllocationAsync(Guid licenseId, PersonExpectations person, IReadOnlyList<AllocationLine> lines, Guid payingPaymentId, DateTimeOffset now, CancellationToken ct)` (izleyiciye yazar; `Waiting`'e dönen adımları tetik için döner); `Task ReaskOnReversalAsync(Guid licenseId, IReadOnlyList<PaymentExpectationAllocation> reversed, Guid revertedPaymentId, DateTimeOffset now, CancellationToken ct)` (izlenen tahsisler henüz kaydedilmemiştir: okuyucu "önce"yi görür, kalan = önceki + geri alınan); `Task<bool> LiftIfSettledAsync(PaymentShipmentStep tracked, DateTimeOffset now, CancellationToken ct)` (iş, `decide` ve koşucunun (c)'si; okuyucuyla yeniden; `Waiting` adımda yalnız `Shortage`'a verilmiş saklı kararı boşaltır, hâli koşucu kurar). İki kaldırma yolu kalkan bağlı adımda `AsksThreshold`'u çağırır (müşteri satırının `Pending`/`Held` dosyaları, `LicenseShippingSettingsStore.ReadAsync`). Kişi adımın `CustomerKey`'inin asıl kaydının kişisi; birimler ödemenin adım satırlarının `RecordId`'lerinin `PersonExpectations.Allocation`'daki `UnitKey`'leri.

- [ ] **Step 1: Düşen testleri yaz** (500 + 80 isteği 5×100 + 80, eşik 1000)

```csharp
[Fact] Ikinci_Evet_ilk_adimin_Shortage_sorusunu_ayni_kayitta_kaldirir() // 500 ⇒ ilk adım Shortage; 80 ⇒ aynı kayıtta ilk adım Waiting (bağlıysa Bound, havuz eşikteyse BoundNeedsDecision(Threshold)),
// Version+1, ShipmentStepChanged; 380 → 280'de 100 ⇒ Shortage (kalan 180), 180 ⇒ borç 180 (80 değil), kalkar, kalan 0
[Fact] Kalan_hala_pozitifse_soru_kalir()
[Theory] Dekont_tahsisi_Shortagei_kaldirir(string hal)     // enabled, stopped ⇒ kalkar ve tetik; off ⇒ tahsis yok, kalkmaz
[Fact] Kumenin_kuculmesiyle_sifira_inen_kalanda_is_kaldirir() // 380'lik istekte 280 ödenmiş (Shortage, kalan 100), bir iptal ⇒ kalan 0, iş kaldırır; 200 ödenmiş + iptal ⇒ kalan 80, sürer
[Fact] Geri_almayla_BoundNeedsDecision_Shortage_olan_adimda_iptal_kalani_eksiye_indirince_is_kaldirir_Bound()
[Fact] Geri_alma_kalani_buyutunce_secmis_adim_yeniden_sorulur() // 500 + 80'de ikincinin geri alınması ⇒ kalan 80, ilk adım (bağlı) BoundNeedsDecision(Shortage);
// onun yerine ilkinin geri alınması ⇒ kalan 500, ikinci adım (kalan ödemesiyle Bound, satırları bağsız) BoundNeedsDecision(Shortage), koşucu bağı
// ona devreder, hâli değişmez; kargolanmış dosyalı adım sorulmaz; OrdersChanged ve NothingToBind bekleyen korunur; kalanı 0'ın altında bırakan geri alma (−100 → −20) sormaz;
// Threshold'un yerine geçer, Shortage kalkınca havuz hâlâ eşikteyse Threshold yeniden sorulur; Version koşulsuz +1
[Fact] Tek_tahsisin_geri_alinmasi_da_yeniden_sordurur()
[Fact] Iptalin_geri_alinmasi_soru_dogurmaz()                 // 380 → 280, 100 + 180 ödenmiş, iptal geri alınır ⇒ kalan 100, soru yok
[Theory] Kalkan_Shortagein_saklanmis_karari_duser_baska_nedeninki_kalir(string yol) // 500 + 80, 500, canlıda "Alıcı öder" saklandı; ikinci Evet 80 (kalan 0)
// ya da 100'lük iptal (kalan −20) ⇒ devirde koşucu kararı uygulamaz, normal bağ; RecipientPays'e verilmiş saklı karar kalır; okunmayan birimde uygulanır
[Fact] Okunmayan_birimde_soru_kalkmaz()
```
- [ ] **Step 2: Koş** — `T(ShortageTrackerTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — izleyici özetine §4.6.1-3'ün son paragrafı, §18.10 ve Karar 19; dekont tahsisinin kancası yalnız bayrak açık dalda (düz dekont onayı prod'da canlı yoldur, değişmez).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(BankConfirmTests|BankRevertTests|PanelPaymentsBankChoiceTests|PanelPaymentExpectationsControllerTests|PaymentShipmentStepJobTests|PaymentShipmentStepRunnerTests)`, `S(ReceiptBankInteractionRelationalTests)` (koruma). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): Shortage kargo sorusu isteğin kalanını izlesin", <dosyalar>)`

**Prod:** uyur: tahsis ve adım yok; dekont onayının tahsis dalı bayrak kapalıyken koşmaz.

### Task 10: Liste ve `candidates` (6,5 sa)

**Files:** Create `LS/Controllers/Panel/PanelShippingStepsController.cs`, `ShippingStepDtos.cs`; `LS/Services/Bank/Shipping/ShippingStepReader.cs`, `ShippingStepCandidates.cs`, `ShippingPreMark.cs`; Modify `LS/Services/Bank/BankTransferReader.cs` (`CountAsync` 128-134 → `PaymentShipmentStepRules.Pending`), `LS/Program.cs`. Tests: Create `T/Services/Bank/Shipping/ShippingPreMarkTests.cs` (InMemory saf), `T/Controllers/Panel/PanelShippingStepsControllerTests.cs`, `PanelShippingStepsRelationalTests.cs` (SQL).

**Interfaces:**
- `[ApiController] [Route("api/panel/bank-transfers/shipping-steps")] [Authorize(AuthenticationSchemes = "Bearer-Customer")] public sealed class PanelShippingStepsController(BankTransferReader reader, ShippingStepReader steps, ShippingStepCandidates candidates)`: `[HttpGet] List([FromQuery] string? state)` (yalnız `pending`, değilse 400 `invalid-state`; banka lisansı yoksa boş); `[HttpGet("{stepId:guid}/candidates")]`; `[HttpPost("{stepId:guid}/decide")]` ve kurucunun `ShippingStepDecisionService`'i Görev 11'de.
- Tel: `ShippingStepItemDto(Guid Id, int Version, string State, string? Reason, string? Decision, Guid PaymentId, decimal Amount, BankCustomerRef Customer, ShippingStepShipmentDto? Shipment, int OrderCount, bool Live, bool Selectable, IReadOnlyList<string> AllowedDecisions, decimal? Debt, decimal? Pool, DateTimeOffset StateChangedAt)`, `ShippingStepShipmentDto(Guid Id, int Version, string Status, decimal Amount)`, `ShippingStepListDto(IReadOnlyList<ShippingStepItemDto> Items)`; `ShippingCandidatesDto(int StepVersion, string Reason, decimal Payment, ShippingRulesDto Shipping, IReadOnlyList<ShippingStreamDto> Streams, IReadOnlyList<ShippingCandidateDto> Orders, ShippingPreMarkDto? PreMarked, decimal? ShortBy, ShippingPrefixDto? OldestPrefix, ShippingLastStreamDto? LastStream)`, `ShippingStreamDto(Guid Id, DateTimeOffset StartedAt, bool Live, int OrderCount, decimal Total)`, `ShippingCandidateDto(Guid Id, int Version, string CustomerId, string Platform, string? Code, decimal Price, Guid StreamId, bool IsShippingFee, bool InRequest, bool UnallocatedRequest, bool PaidRequest, bool Blocked, bool Live)`, `ShippingPreMarkDto(string Kind, IReadOnlyList<Guid> OrderIds)`, `ShippingRulesDto(decimal? Threshold, decimal? Fee, bool RecipientPays)`, `ShippingPrefixDto(int OrderCount, decimal ProductTotal, decimal Fee)`, `ShippingLastStreamDto(Guid StreamId, decimal ProductTotal, decimal Fee, decimal Difference)`. Liste öğesinin `Customer`'ı Onaylananlar'ınki gibi kullanıcı adını taşır (silinmişse boş; panel yalnız bu listeyi okur, yerel müşteri tablosu yok); ad (FullName) hiçbir uçta, kullanıcı adı ve mesaj metni aday ucunda dönmez (§6 yasağı `candidates` için).
- `public sealed record PreMarkResult(ShippingPreMarkDto? PreMarked, decimal? ShortBy, ShippingPrefixDto? OldestPrefix, ShippingLastStreamDto? LastStream);` `public static PreMarkResult ShippingPreMark.Compute(IReadOnlyList<PreMarkOrder> orders, IReadOnlySet<Guid> requestOrders, bool requestAllSession, decimal payment, ShippingRulesDto shipping)` (`PreMarkOrder(Guid Id, Guid StreamId, DateTimeOffset StreamStartedAt, DateTimeOffset AddedAt, decimal Price, bool IsShippingFee, bool PaidRequest, bool Blocked)`; sıra `StartedAt`, `AddedAt`, Id; ücret satırı ve `paidRequest` toplamlara, farka ve (b)'nin tek yayın hesabına girmez, `blocked` işaret almaz; §4.6.2 ön işaret, yeterlilik, önek, son yayın).
- `ShippingStepCandidates.ReadAsync(Guid licenseId, Guid stepId, CancellationToken ct) : Task<ShippingCandidatesResult>` (`ShippingCandidatesResult(ShippingCandidatesKind Kind, ShippingCandidatesDto? Candidates)`) ve `decide`'ın kilit altında çağırdığı `internal Task<ShippingCandidateSet> LoadAsync(SalesCommandScope scope, PaymentShipmentStep step, CancellationToken ct)` (`ShippingCandidateSet(bool TooMany, IReadOnlyList<ShippingCandidate> Orders)`, `ShippingCandidate(Order Order, bool Live, bool Blocked, bool InRequest, bool UnallocatedRequest, bool PaidRequest)`; `Order` kapsamın `TryLoadOrdersAsync` ile izlediği varlık, sürümü `SyncVersion`: `decide` onu doğrudan bağlar; `ReadAsync` aynısını kilitsiz bir kapsamla çağırıp tele çevirir; aynı kod, H4): kişinin asıl kayıtları ve kopyaları (`PaymentPersonResolver.WithCopiesAsync`), SQL süzgeç sabit sütunlarla, sınıflama `ShippingOrderFilter` ile bellekte; `inRequest` seçimin `RecordOrders`'ı (Karar 1), `unallocatedRequest` ve `paidRequest` kişinin kayıtlarından (Karar 24), `blocked` bu ödemenin başka satırdaki açık adımı. Sonuçlar: `Ok`, `NotFound`, `Stale` (seçimsiz neden ya da hâl), `ModeOff`, `TooMany`.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
// ShippingPreMarkTests (§15 Testler "Ön işaret"):
[Fact] Session_kaydin_bagsiz_kumesi_isaretli_odeme_kucuk_olsa_da()
[Fact] Cumulative_kumesi_ve_tek_yayinin_hepsi_odeme_borctan_kucukse_isaretsiz_shortBy() // 5×100 tek yayın, eşik 500, ücret 80, 280 ⇒ işaretsiz, shortBy 220
[Fact] Istek_yoksa_ve_bagsizlar_tek_yayindaysa_hepsi_isaretli_cok_yayinda_hicbiri()
[Fact] Onek_ve_son_yayin_yalniz_bilgi_tam_karsilayan_onek_yoksa_donmez() // eski 2×100 + yeni 3×100, 280 ⇒ önek {2, 200, 80}; son yayın {300, 80, −100}; 290 ⇒ önek yok
[Fact] Onek_sirasi_StartedAt_sonra_AddedAt_sonra_Id()
[Fact] Ucret_satiri_listelenir_secilebilir_toplama_girmez()
[Fact] Odenmis_istekteki_siparis_ayri_isaretsiz_toplamsiz_b_yi_bozmaz()
// Controller (InMemory):
[Fact] Liste_bekleyen_tanimi_sayacla_ayni_uc_halde_acik_stok_personeli_403_kullanici_adi_var_ad_yok() // silinmiş müşteride kullanıcı adı boş
[Fact] Liste_ogesi_borc_havuz_canli_secimli_gecerli_kararlar_ve_dosya_surumu() // Shortage 500 + 80'e 500 ⇒ debt 80; seçimli nedende debt boş
[Fact] Aday_kisi_duzeyinde_butun_yayinlardan_canli_isaretli_yedek_kaynaksiz_iptal_bagli_yok()
[Fact] Aday_paidRequest_ve_inRequest_kayitlardan() // NetAmount 0, bakiyeden ödenmiş isteğin bağsız siparişi ve başka ödemenin tahsisiyle kapanmış
// isteğinki ⇒ paidRequest, işaretsiz, toplamsız, (b)'yi bozmaz; onayda seçilen kaydın siparişi ⇒ paidRequest değil, inRequest (Confirmed olayından)
[Fact] Baska_satirin_acik_adiminin_siparisi_blocked()
[Fact] Tahsis_yazmayan_istege_giren_siparis_isaretli()
[Theory] Candidates_red(string vaka) // seçimsiz neden ya da BoundNeedsDecision ⇒ 409 stale; mod Off ⇒ 409 mode-off; tavan ⇒ 409 too-many-candidates; başka kiracının adımı ⇒ 404
// SQL: Liste_ve_aday_sorgulari_SQLe_cevrilir_musteri_parametreyle (iki sağlayıcıda aynı sonuç)
```
- [ ] **Step 2: Koş** — `T(ShippingPreMarkTests|PanelShippingStepsControllerTests)`, `S(PanelShippingStepsRelationalTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — denetleyici özetine §6'nın üç ucu, §2.7 (üç hâl), Karar 22, 24; okuma denetimi yazmaz (hareket metni ve IBAN dönmez, S3a Karar 18 emsali).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PanelBankTransfersControllerTests|PanelControllerConventionTests|LicensesSalesControllerTests)` (koruma; 541'deki `Sayac_lastBankDataAt_stuckCount_feedStale_shippingPending` aynı ifadeyle), `S(PanelBankTransfersRelationalTests)` (sayaç ifadesinin SQL çevirisi; `/count` ve `sales/state` merge'le canlı). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): kargo adımı listesi ve sipariş seçme kartının aday ucu", <dosyalar>)`

**Prod:** canlı ve verisiz: liste boş, `candidates` 404; sayaç (`/count`, kalp atışındaki `sales/state`) aynı ifadeyi paylaşır, sonuç değişmez.

### Task 11: `decide` (10,5 sa)

**Files:** Create `LS/Services/Bank/Shipping/ShippingStepDecisionService.cs`; Modify `LS/Controllers/Panel/PanelShippingStepsController.cs`, `ShippingStepDtos.cs`, `LS/Program.cs`. Tests: Create `T/Services/Bank/Shipping/ShippingStepDecideTests.cs` (InMemory); Modify `T/Controllers/Panel/PanelShippingStepsControllerTests.cs` (tel), `PanelShippingStepsRelationalTests.cs` (idempotens).

**Interfaces:**
- Tel: `ShippingDecideRequest(string? Decision, int? StepVersion, int? ShipmentVersion, Guid? RequestId, IReadOnlyList<ShippingOrderTokenDto>? OrderIds)`, `ShippingOrderTokenDto(Guid? Id, int? Version)`; 200 `ShippingDecideResultDto(string State, string? Reason, int StepVersion, bool Stored, bool Shipped, Guid? ShipmentId, int? ShipmentVersion, decimal? Pool, string CustomerKey, string? Decision, decimal? Difference)` (WPF'in yapışkan alıcı-öder bayrağı ve "kazandın" mesajı için havuz, müşteri satırı ve uygulanan karar).
- `public sealed record ShippingOrderToken(Guid Id, int Version);` `public sealed record ShippingDecideInput(PaymentShipmentStepDecision Decision, int StepVersion, int? ShipmentVersion, Guid RequestId, IReadOnlyList<ShippingOrderToken>? Orders);` `public enum ShippingDecideKind { Ok, NotFound, Stale, ModeOff, InvalidRequest, InvalidDecision, OrdersNotAllowed }`; `public sealed record ShippingDecideReply(ShippingDecideKind Kind, ShippingDecideResultDto? Result);`
- `public sealed class ShippingStepDecisionService(LicenseDbContext db, ShipmentAmountDeriver shipmentAmounts, SessionReleaser releaser, CustomerIdResolver customerIds, ShippingStepCandidates candidates, ShortageTracker shortages, LabelRuleApplier labels, ShippingStepTrigger trigger, ILogger<ShippingStepDecisionService> log)`: `Task<ShippingDecideReply> DecideAsync(Guid licenseId, Guid stepId, ShippingDecideInput input, BankActor actor, CancellationToken ct)`. Sıra (testlerin belirlemediği):

```text
adım (izlemesiz; lisansın değilse NotFound) → aynı requestId'nin ShipmentDecided olayı (StepId bu) ⇒ 200 ilk yanıt (önce adım, sonra olay)
→ mod Off ⇒ ModeOff (erken çıkış) → hâl NeedsDecision|BoundNeedsDecision değil ya da Version ≠ stepVersion ⇒ Stale
→ geçerlilik: AllowedDecisions; seçimli ⇒ orderIds zorunlu (boş geçerli), seçimsiz ⇒ yok; yinelenen, tavan ⇒ 400'ler
→ işlem → mod (WithReadCommittedLock, yazımdan önce; Off ⇒ ModeOff, yazım yok) → müşteri → ship kilidi (yalnız kendi satırı) → adım izlenerek
  yeniden → yeniden: aynı requestId'nin olayı ya da LastRequestId ⇒ 200 ilk yanıt; hâl ya da Version ≠ stepVersion ⇒ Stale, yazım yok (kilit öncesi
  denetim yalnız erken çıkış: "Evet", iş ve geri alma ship kilidi almaz, jetonun asıl değeri bu okumadandır) → müşteri yeniden
→ Shortage ⇒ LiftIfSettledAsync: kalktıysa SaveChanges, commit, tetik, Stale (Karar 20)
→ dosya (yalnız seçimsiz nedende: bağlı adımda ya da kümesinin bir kısmı bir adımın bağıyla bağlıysa; Karar 23): shipmentVersion zorunlu ve eşit,
  değilse Stale; Shipped ⇒ Bound, 200 shipped
→ seçimli (dosya yolu yok, devredilmiş bağ dahil): candidates.LoadAsync ⊇ orderIds; devredilmişte sürüm eşit, canlıda bakılmaz; blocked yok; değilse Stale
→ yazım (Karar 23); bağlanacaklardan biri canlıysa sakla (Waiting/SessionLive); seçimsizde bağlanabilir ve adımca bağlı hiçbiri yoksa NothingToBind,
  commit, Stale; değilse BindAsync (yeni Id, Karar 9), karar (ShipmentDecisionCore; normal yok),
  Threshold ⇒ satırın öbür Threshold adımları Bound (Version+1), eşik yalnız normalde
→ RederiveAffectedAsync → ShipmentDecided (ReasonCode yanıtlanan neden; DetailsJson: decision, reason, payment, debt, fee, shortBy, difference,
  shownDifference (yalnız kart kararında, ödeme düzeyinde; Karar 21 a), orders, stored, shipped, CustomerKey'siz yanıt) → LastRequestId, Version+1,
  StateChangedAt → SaveChanges → müşteri yeniden; değiştiyse baştan
→ commit → durum değiştiyse ShipmentStatusChanged etiketi → yeni ve saklı adımlar için tetik
çakışma (jeton, 1205, yeni adım tekilinde 2601, kilit zaman aşımı): bir kez baştan, ikincide Stale
```
- Uç: gövde 400'leri (`invalid-request`, `invalid-decision`, `orders-not-allowed`) → banka lisansı yoksa 404 → servis; 409 `stale` ("Bilgi değişti; listeyi yenileyin."), `mode-off` ("Satış senkronu kapalı; 'Elle gir' kullanın.").

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Theory] Decide_dogrulamasi(string vaka) // aday dışı, sürümü değişmiş devredilmiş, başka kişinin, iptal, bağlı, yedek, blocked (TT satırının bu
// ödemeye açık adımı varken IG kartında TT siparişi) ⇒ 409 stale, yazım yok;
// seçimsiz nedende orderIds ⇒ 400 orders-not-allowed; seçimli nedende orderIds yok ⇒ 400 invalid-request; yinelenen Id, tavan ⇒ 400;
// boş seçimde hold ⇒ 400 invalid-decision; Threshold'da normal ⇒ 400; Waiting, Reverting, RetryExhausted ⇒ 409 stale; mod Off ⇒ 409 mode-off;
// gövdedeki bilinmeyen "all": true yok sayılır, seçim yine orderIds'tir (istek şeması "hepsi" taşımaz)
[Fact] Secimli_karar_satirlara_decide_fiyatiyla_yazar_RecordId_kurali_secilmeyen_aday_Excluded_donmus_satir_silinmez()
[Fact] Bos_secimde_normal_adimi_Bound_yapar_hicbir_sey_baglamaz()
[Fact] Baska_satirin_secilen_siparisi_o_satirin_yeni_adimina_saklanan_kararla_yazilir()
[Fact] Canli_siparis_secilince_karar_ve_secim_saklanir_SessionLive_surum_istenmez()
[Fact] Kargolanmis_dosyada_karar_yazmaz_Bound_200_shipped()
[Fact] Normal_kararda_Held_dosya_Held_kalir()
[Fact] Esik_karari_satirin_obur_esik_adimlarini_Bound_yapar()
[Fact] Secimli_kararla_havuz_esige_ulasinca_Threshold()
[Fact] Shortage_kalani_sifirsa_karari_uygulamaz_kaldirir_409_stale_LastRequestId_yok() // kümenin küçülmesiyle kalkan Shortage'da eski karar
[Fact] Fark_olayi_odeme_borc_fark_bakiyeye_yazilmaz() // 280 ödeme, kart 2×100 + 80 ⇒ fark 0; 3×100 + 80 ⇒ −100; bakiye satırı yok;
// eşik kararının olayı shownDifference yazmaz; IG ve TT kartı ayrı kararlanınca ikincinin shownDifference'ı iki kartın seçimini sayar
[Fact] Secimsiz_BoundNeedsDecision_OrdersChanged_karari_dosyaya_uygular()
[Theory] Secimsiz_kararda_kume_bagli_kismen_bagli_ya_da_bos(string vaka) // Karar 23: 380 isteği 200 + 100 ⇒ iki Shortage adımı, ilkine normal bağlar,
// ikincisine hold ⇒ bağlama yok, dosya Held, shipmentVersion eksik ya da eski ⇒ 409; A ilk ödemeyle bağlı, ikinci ödeme A+B Shortage ⇒ B bağlanır,
// karar A'nın dosyasına; RecipientPays kümesinin hepsi "Elle gir"le bağlanmış ⇒ NothingToBind, 409 stale, LastRequestId yok
[Fact] Secimli_nedende_kargolanmis_dosya_erken_cikis_degil_secim_baglanir() // NothingToBind; donmuş küme başka adımın bağıyla (ya da devirle bu
// adıma geçmiş bağla) kargolanmış dosyada; x seçilir ⇒ x bağlanır, karar x'in dosyasına, shipmentVersion istenmez, 200 shipped değil
[Fact] Shortage_karari_kalan_acik_kalir_tahsis_yazmaz()       // soru 7'nin varsayılanı; olay fee 80, shortBy 80
[Fact] Ayni_requestId_200_ilk_yanit_ikinci_yazim_ve_olay_yok() // yanıtın CustomerKey'i adımdan; olayın DetailsJson'ında müşteri anahtarı yok
[Fact] Durum_degisince_commit_sonrasi_ShipmentStatusChanged_etiketi_yanit_havuz_ve_musteri()
// SQL: Ayni_requestIdli_iki_decide_ikinci_okumalar_arasinda_commiti_gorurse_200_tek_olay (RCSI önkoşulu; sıra ters çevrilince kırmızı);
// Ayni_requestIdli_ikinci_decide_ilkinin_ship_kilidini_bekleyince_200_tek_olay (AppLockWaiterProbe; kilit altındaki denetim kalkınca kırmızı)
```
- [ ] **Step 2: Koş** — `T(ShippingStepDecideTests|PanelShippingStepsControllerTests)`, `S(PanelShippingStepsRelationalTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — servis özetine §4.6.2 ("Karar" ve "Sipariş seçimi"), Karar 13, 18, 20-23; `Decision` adım varlığında izlenerek yazılır (`DecisionWriteConventionTests`'in küme tabanlı yasağına takılmaz).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentShipmentStepRunnerTests|ShortageTrackerTests|DecisionWriteConventionTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): kargo kararı ve sipariş seçimi ucu (decide)", <dosyalar>)`

**Prod:** canlı ve verisiz: `decide` 404 (adım yok).

### Task 12: Onaylananlar: kargo hâli, nedeni ve farkı (2,5 sa)

**Files:** Modify `LS/Services/Bank/BankTransferReader.cs` (Onaylananlar öğesi, S3b Görev 15'in birleşimi), `LS/Controllers/Panel/BankTransferDtos.cs` (`BankTransferItem` sonuna). Tests: `T/Controllers/Panel/PanelBankTransfersControllerTests.cs` (166'nın alan adı sabitlemesi), SQL `PanelBankTransfersRelationalTests.cs` (49).

**Interfaces:** `BankTransferItem` + `string? ShipmentReason, decimal? ShipmentDifference` (`ShipmentState`'ten sonra). `ShipmentState`/`ShipmentReason` ödemenin adımlarının `PaymentShipmentStepRules.MostUrgent`'ından (küçük harf); `ShipmentDifference` ödemenin `shownDifference` taşıyan (kart kararı) en yeni `ShipmentDecided`'ından; kart kararı yoksa, 0 ise ya da ödemenin seçimli nedenle karar bekleyen adımı varken boş (Karar 21 a; `Confirmed`'ın ham `difference`'ı okunmaz: tahsisin emdiği parayı ikinci kez gösterirdi). Sayfa başına iki toplu okuma (adımlar, olaylar), satır başına sorgu yok; `enabled` değilken de döner.

- [ ] **Step 1: Düşen testleri yaz** — `Onaylananlar_kargo_hali_en_acil_adimdan_nedeni_ve_canli_isareti` (`SessionLive` ⇒ `waiting`/`sessionlive`; `ModeOff`; karar bekleyen önce); `Tek_sinyal_tahsisin_emdigi_fark_gosterilmez` (§18.10 (a): 3×100 + 80, bir iptal, 380 ⇒ kart kararından önce ve sonra fark boş, istek satırı −100 "fazla ödenmiş"; `cumulative` seçim, 280, kartta 3×100 + 80 ⇒ fark −100; istek seçilmeden 280, kartta istek dışı 2×100 + 80 ⇒ boş; kartta ayrıca `paidRequest` siparişi ⇒ fark değişmez); `Fark_kart_kararindan_ve_odeme_duzeyinde` (kart kararından sonra eşik kararı ⇒ fark değişmez; IG ve TT kartı ayrı ⇒ ilk karardan sonra boş, ikincisinden sonra iki kartın seçimiyle); `Enabled_degilken_de_kargo_alanlari_doner`; 166 alan adlarına `shipmentReason`, `shipmentDifference`; SQL çeviri.
- [ ] **Step 2: Koş** — `T(PanelBankTransfersControllerTests)`, `S(PanelBankTransfersRelationalTests)`. Beklenen: yeni testler düşer.
- [ ] **Step 3: Uygula** — S3b Görev 15 "en acil adım"ı başka sırayla kurduysa Karar 28'in sırasına çekilir, onun testi "Plan gereği değişen"e.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(LicensesSalesControllerTests|Panel)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): Onaylananlar'da kargo adımının hâli, nedeni ve tek sinyalli farkı", <dosyalar>)`

**Prod:** canlı: Onaylananlar'da iki alan, boş (banka ödemesi yok).

### Task 13: Yarışlar gerçek SQL Server'da (7,5 sa)

**Files:** Create `T/Controllers/Licenses/SalesCommandsRelationalTests.ShippingSteps.cs` (partial: `CommandHookFactory`, problar), `T/Controllers/Panel/ShippingStepRaceTests.cs` (`DecisionApiFactory` deseni, ısınma turu). Üretim kodu yalnız düşen testin gösterdiği yerde.

- [ ] **Step 1: Testleri yaz**

```csharp
// Kargo (§15 Testler "Kargo"; RCSI önkoşulu)
[Fact] Iki_odemenin_kosucusu_ayni_kume_siparis_bir_kez_baglanir()        // "Evet" ∥ "Evet": tek dosya, kaybeden başka adımca bağlı sayar
[Theory] Kosucu_ile_attach_iki_sira(string sira)                       // önce bağlanan öbüründe boş aday ya da stale; sipariş iki dosyaya bağlanmaz
[Theory] Kosucu_ile_geri_alma_iki_sira_geri_alinmis_odeme_bagli_kalmaz(string sira)
[Fact] Kosucu_ile_cancel_ve_ship_now()                                  // SyncVersion jetonu; ship-now önce ⇒ yeni dosya
[Fact] Kosucu_birlestirmeyi_commit_oncesi_yeniden_cozumle_yakalar()     // RaceSaveHook: SaveChanges'ten önce commit olan birleştirme ⇒ baştan
[Theory] Kosucu_ve_decide_ile_disable_kilitli_mod_okumasi_ucustaki_disablei_bekler(string yol) // BlockedRequestProbe ⇒ ModeOff, yazım yok; dar yarış bugünkü gibi (belgeli)
[Theory] Ikinci_Evet_ile_decide_recipient_pays_iki_sira(string sira)    // 500 + 80: Evet önce ⇒ decide 409; decide önce ⇒ RecipientPays, Evet'in kaldırması jetonda düşer, yeniden denemede kaldıracak şey yok
[Fact] Decide_ship_kilidini_beklerken_Evet_Shortagei_kaldirirsa_409_stale() // kilit tutulur, decide ön denetimi geçip bekler (AppLockWaiterProbe), Evet commit, kilit bırakılır ⇒ 409, RecipientPays yok
[Fact] Eski_WPF_kosucunun_bagini_akistan_alir()                          // sales/changes: sipariş ve dosya iner
// Sipariş seçimi (§15 Testler "Sipariş seçimi")
[Theory] Decide_ile_attach_iki_sira(string sira)
[Theory] Decide_ile_baska_adimin_kosucusu_iki_sira(string sira)         // decide önce ⇒ koşucu düşmüş sayar (kart satırı istisnaya girmez ⇒ NothingToBind)
[Fact] Decide_ile_Elle_girin_isaretli_alt_kumesi()
[Fact] IG_TT_seciminde_tek_kilit_TT_kosucusu_TT_kilidiyle()              // ∥ TT'nin attach-shipment'ı; AppLockWaiterProbe; TT'nin açık adımı varken TT siparişi blocked, seçilirse 409
[Fact] Iki_decide_ayni_satira_yeni_adim_2601_409_stale()
[Fact] OrdersChanged_normal_sonra_geri_alma_adimin_baglarini_cozer_satir_silinmez() // onaydan sonraki iptal ⇒ BoundNeedsDecision(OrdersChanged), decide(normal), geri alma: seçimsiz, Excluded yok
[Fact] Canli_siparisin_surumu_pushla_degisince_decide_409_almaz_saklanan_secim_duserse_NothingToBind()
[Fact] Baska_PCnin_canli_yayinindan_secilen_devirde_baglanir_devirden_once_iptalde_yeniden_sorulur()
// S1b'nin bıraktığı shipment-decision yarışı
[Fact] Decide_ile_shipment_decision_ayni_dosya()                         // ship kilidi ve shipmentVersion: kaybeden 409
[Fact] Shipment_decision_ile_kosucu()                                    // ship-now önce ⇒ koşucu yeni dosya; koşucu önce ⇒ kargoya verme yeni bağı da kapsar
[Theory] Shipment_decision_ile_attach_iki_sira(string sira)              // attach önce ⇒ shipment-decision dosya sürümünde 409; ship-now önce ⇒ attach yeni dosya; sipariş iki dosyaya bağlanmaz
```
- [ ] **Step 2: Koş** — `S(SalesCommandsRelationalTests|ShippingStepRaceTests)` (partial'ın testleri sınıf adıyla süzülür; dosya adı test adında yoktur). Beklenen: önceki görevlerin kodu doğruysa geçer; her yarışın kırmızısı geçici bir bozmayla bir kez gösterilir (ship kilidi, adım jetonu ya da commit öncesi yeniden çözüm kaldırılır), geri alınır, sonuç commit gövdesine; düşen yarış görev sahibine döner.
- [ ] **Step 3: Gerekirse düzelt** — düzeltme ilgili görevin dosyasında, testle.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `S(SalesCommandsRelationalTests|PanelBankTransferRevertConcurrencyTests|PanelBankTransferConfirmConcurrencyTests|SalesSyncDisableRelationalTests|CustomerIdentityMergeJobTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("test(bank): kargo koşucusu, kart kararı ve Elle gir yarışları gerçek SQL Server'da", <dosyalar>)`

### Task 14: Son doğrulama, işletim notu ve yorumlar (2,5 sa)

**Files:** Modify `deploy/README.md` (S3b bloğunun altına S3d bloğu; "Havale soruları" 728-770), `T/Services/Bank/BankQuestionsDeployTests.cs` (43-54); yorumlar: `LS/Services/Bank/Expectations/PaymentExpectationReader.cs` (185), `PaymentExpectationSnapshot.cs` (6, 91), `PaymentExpectationMath.cs` (41-43, 182), `LS/Services/Sync/PaymentRequests/PaymentRequestRules.cs` (120), `LS/Domain/PaymentShipmentStep.cs` (79-80, 100-101), `LS/Services/Bank/BankTransferReader.cs` (32-33).

- [ ] **Step 1: Düşen README testi** — `README_komutlari_ve_geri_alma_uyarisi_var`'a `.And.Contain("Banka Faz 2 S3d tabanı", …)` ve `.And.Contain("Koşul 3", …)`; `T(BankQuestionsDeployTests)`. Beklenen: düşer.
- [ ] **Step 2: README** — **UYARI — Banka Faz 2 S3d tabanı:** göç yalnız `PaymentShipmentStepOrders.Excluded`'ı (NOT NULL DEFAULT 0) ekler; otomatik geri alma önceki imajı çalıştırır, göç kalır, `Down` kullanılmaz. Pencerede önceki imaj: `Excluded`'ı bilmez (INSERT'ini DEFAULT karşılar), boş `RecordId`'li satırı okur; koşucusu yoktur (adımlar bekler, bağ ve çözme durur); doğum kuralı yoktur (yeni adım nedensiz `Waiting` doğar, S3d geri gelince koşucu onu sorusuz bağlar); `attach-shipment` işareti tanımaz (işaretli istek eşitlikle düşer, yalnız B-W1'de); `bank-questions enable` iki koşula döner; `shipping-steps` uçları 404; Hangfire `shipping-steps` ve `shipping-steps-alert` tipini yükleyemez, "can't be scheduled" logu yazar (ölümcül değil; S3d kalıcı geri çekilirse ikisi panodan ya da `RemoveIfExists` ile silinir). Pencere sayımı: `SELECT State, Reason, COUNT(*) FROM PaymentShipmentSteps WHERE CreatedAt >= '<geri alma anı>' GROUP BY State, Reason`. Pilottan sonra S3d öncesine dönülmez (geri alınmış ödemenin siparişi kargoda kalırdı). "Havale soruları": koşul (3) `Bank:MinClientVersion` tanımlı; `.env`'e `OrderDeck__Bank__MinClientVersion=<B-W1 sürümü>`, ardından `docker compose up -d license-server` (`docker exec` konteynerin ortamını okur); pilot kapılarında kargo kümesi ölçümü "bilgi ölçümü, kapı değil" olur (§14, Ç7). `T(BankQuestionsDeployTests)` geçer.
- [ ] **Step 3: Yorumlar** — yukarıdaki satırlarda "S3d yazar/çağırır" geçmiş zamana; `PaymentShipmentStep` özetinin "S2a'da hiçbir kod okumaz ve yazmaz" cümlesi güncellenir.
- [ ] **Step 4: `DecisionLayerReady` (koşullu)** — PR'ı açmadan `git log origin/master` ile bakılır: S3c ve S4 master'daysa ve sabit hâlâ false ise S3d son birleşendir: sabit `true`, `S2a_surumunde_karar_katmani_kapali` testi çevrilir, README'nin "S2a'da `enable --apply` hep reddeder" cümlesi kalkar, `RunAsync`'in sabiti geçirdiği satıra bakılır (test edilmiyor; S2a planı "Sonraki" S4). Değilse dokunulmaz; son birleşen yapar (§2.7, §14).
- [ ] **Step 5: InMemory tam koşu ve derleme** — `T(x)` süzgeçsiz: 0 hata (yük altında düşen tek başına yeniden koşulur, sonuç yazılır); Görev 1'in `has-pending-model-changes`'i "No changes"; `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet build OrderDeck.sln --nologo -c Release` 0 hata, yeni uyarı yok.
- [ ] **Step 6: Davranış taraması** — `cd <WT> && git log --stat --format= origin/master..HEAD -- OrderDeck.App OrderDeck.Core OrderDeck.Licensing OrderDeck.Shared Extension` boş; `git grep -n "AddWaitingAsync" -- OrderDeck.LicenseServer OrderDeck.LicenseServer.Tests` boş (planlar onu anar); `git grep -n "ShipmentBindCore.BindAsync\|ShipmentDecisionCore.ApplyAsync" -- OrderDeck.LicenseServer | grep -v "///"` yalnız iki işleyici, koşucu ve `decide` (iki çekirdeğin `<see cref>` özet satırı yorumdur); `git grep -nE "\.Decision = " -- OrderDeck.LicenseServer/Services` yalnız `BankPaymentDecisionService` (satır kararı) ve `Services/Bank/Shipping` (adım kararı; S3b taramasının deseni buna göre daralır); `git grep -n "S3d" -- OrderDeck.LicenseServer ':!*Migrations*'` her yorumu günceller.
- [ ] **Step 7: SQL Server kanıtı** — yerelde `S` ya da CI; yeşil olmadan PR hazır sayılmaz: `BankShippingStepsS3dMigrationTests`, `BankSharedIbanS3bMigrationTests`, `BankExpectationsS3aMigrationTests`, `BankDecisionsS2aMigrationTests`, `BankPersonMatchingS2bMigrationTests`, `PaymentExpectationReaderRelationalTests`, `PaymentShipmentStepRunnerRelationalTests`, `PanelShippingStepsRelationalTests`, `ShippingStepRaceTests`, `SalesCommandsRelationalTests` (partial'larıyla), `BankQuestionsCommandRelationalTests`, `PanelBankTransferRevertConcurrencyTests`, `PanelBankTransferConfirmConcurrencyTests`, `ReceiptBankInteractionRelationalTests`, `PanelBankTransfersRelationalTests`, `SalesSyncDisableRelationalTests`, `CustomerIdentityMergeJobTests`, `SalesChangesFeedRelationalTests`, `ShipmentVersionTokenRelationalTests`.
- [ ] **Step 8: Commit** — `C("docs(bank): S3d geri alma penceresini ve üçüncü koşulu işletim notuna yaz", <dosyalar>)`

## Sonraki PR'lara bırakılan (yazma)

- **S3c:** ölçüm sayfası `Confirmed`'ın `OrderSetReliable`'ını (insanın seçtiği küme) `Evaluated`'ınkinden ayrı sayar; kart açılmadan bağlanan "Evet" oranı buradan.
- **S4:** `DecisionLayerReady` (S3d son birleşen değilse; Görev 14). Kargo olayları müşteri taşımaz, adım ödemeyle silinir (§12): KVKK araçlarına bağlanacak alan yok.
- **S5:** soru 7'nin cevabı 1 ise `Shortage`'ın `hold`/`recipient-pays` kararında `Waived` (olayın `fee`/`shortBy`'ından); ödemesiz türler yazılınca `ShortageTracker`'ın tahsis anı hesabı ödemesiz tutarı da sayar; Onaylananlar farkının "bakiyeye yazılmadı" metni fazla yazımıyla; artmış fiyatı ödeyenin "fazla ödenmiş" görünmesi (Karar 21 kalıntısı) S5'in fazla tanımında yeniden tartılır.
- **S6:** otomatik onay `PaymentShipmentSteps.BirthAsync` + `AddAsync`'i çağırır ve olayına `Confirmed` biçimli `expectations` yazar (ya da `SelectionOfAsync` onun adını da okur); Testler'in "sink otomatik onayı ∥ panel Evet" kargo kolu.
- **P1:** kargo listesi salt okunur; "Evet" sayfasında sabit "Kargo kararı masaüstünde" (Karar 28); Onaylananlar'ın `shipmentState`/`shipmentReason`/`shipmentDifference` metinleri ("yayın devredilince bağlanacak", "X ₺ fark, bakiyeye yazılmadı"); geri alma yanıtının `shipmentDecisionKept` ve `shipped` uyarıları.
- **B-W1:** "Kargo kararı bekleyenler" kartı ve iki çekmece `decide`'ı çağırır (`allowedDecisions`, `debt`, `pool`; `ShipmentDirectiveDrawer`'ın girdisi `MatchResult` değil `amount` ve `debt`'tir, ürün toplamı ve ücret satırı değişir); sipariş seçimi kartı (`candidates`, `shipping` ile alt şerit; `live` kendi yayınında da gelir, Karar 10); "Elle gir"in mod On listesi `attach-shipment`'a `subset: true` gönderir, `stale`'de kendiliğinden yeniden göndermez, liste kapatılınca yazmaz, "Bağlamadan kapat"; `FakeSalesServer.AttachShipment` aynası ve `ShipmentCommandServerRulesTests` işaretli kolu alır; mod Off formu uyarısı; `SalesStateDto`'ya `bank` alanı (menü sayısı `awaiting + shippingPending`); yapışkan alıcı-öder ve "kazandın" mesajı `decide` yanıtından; ödeme isteği listesinde eklemeli "ödendi" işareti (§4.6.7; sunucu verisi gerekirse S3d'nin uçlarına eklemeli alan).
- **PİLOT (sahip):** `.env`'e `OrderDeck__Bank__MinClientVersion` = B-W1 sürümü ve `docker compose up -d license-server`; üç PC B-W1'e; pilot günü `sales-sync status` (lisansın modu depodan görülmez).
- **`docs(bank)` işi:** Karar 1, 2, 3 (yer ve `OrderDeck:` önekli anahtar), 4, 6 (birim başına; küçülmeyle doğup ödenen ücret "istenmiş"), 9, 10 (`live` çağıranın kendi yayınında da), 13 (`normal` boş seçimde `Bound`; `shipmentDecisionKept`; `Reverting`'in nedeni), 14 (seçimli hedef), 19 (saklı kararın koşucuda düşmesi; bilinmeyen birim; "bağlı" tanımı ve kalkmada eşik), 21 (tek sinyal, ödeme düzeyinde ve yalnız kart kararında fark; iptal sorusunun kalan ve "sonra" kuralı), 22 (tel, kodlar, `single-stream`, liste alanları ve `debt`), 23 (seçimsiz kararın üç kümesi, seçimlide dosya yolu yok), 24, 25, 27 (`Confirmed` ve kargo olaylarının `DetailsJson` anahtarları, §2.6), 28 (P1'in sabit kargo satırı, §7); §15 S3d saati ve "Etki"; README'deki kargo kümesi ölçümünün kapı değil bilgi olduğu (§14).

## PR gövdesine

**TASLAK.** S3b birleşip deploy'u ve D sorguları temiz bittikten sonra rebase edilir; merge'den önce aşağıdaki sorguların çıktısı beklenir; S3c ya da S4 ile art arda merge edilmez. Sahibe bildirim:
- **Prod'da uyku:** adımın doğumu, koşucunun ve işin işleyeceği adım, `Shortage` izleme, kart seçimi ve kararı (`candidates`, `decide`), geri alma yanıtının kargo verisi: hiçbir lisansta sorular açık değil (sorgu 2), `confirm` 409 `questions-off`, prod'da adım yok. Karar katmanı kapalı (`DecisionLayerReady`); Görev 14 Step 4 sabiti açarsa da `enable --apply` boş `Bank:MinClientVersion` yüzünden koşul 3'te reddedilir.
- **Merge'le canlı:** göç (boş tabloya `Excluded`); `attach-shipment` işaretsiz istekte birebir aynı (bugünkü PC'ler işaret göndermez, "Elle gir" bugünkü gibi hepsini bağlar), işaretli yol yalnız B-W1'de, `Bank:MinClientVersion` kapısı uyur, K7 taşındı, kilit adı aynı; `shipment-decision` değişmez; sayaç (`/count` ve PC'lerin 30 saniyelik `sales/state` kalp atışı) bekleyen adım ifadesini ortak kuraldan okur, sonuç aynı (hata verirse `sales/state`'in `bank` alanı boş döner, kalp atışı düşmez); iki yinelenen iş boş tabloyu tarar; `shipping-steps` uçları boş/404; Onaylananlar'da iki boş alan; kuru `enable` "Koşul 3" satırı basar; compose'a boş anahtar.
- **Soru 7 (açık, varsayılan 2):** Müşteriden 500 ₺ ürün + 80 ₺ kargo istendi, 500 ₺ geldi; masaüstünün kargo kartı "kargo ücreti eksik" diye sorar. Operatör "Alıcı öder" derse 80 ₺'lik borç kapansın mı (1: kapansın, müşteri kuryeye öder; "Beklet"te açık kalır), yoksa iki kararda da "Eksik 80 ₺" olarak açık mı kalsın (2: gerekirse "Kalanı sil")? Cevaba dek 2 geçerli; S3d'de değişen yok, karar kaydı ücreti (80) ve eksiği (80) şimdiden yazar, 1 gelirse S5 onu kullanır.
- **Soru 8 (açık, varsayılan 1):** 300 ₺'lik "Evet" yanlış müşteriye (A) verildi, kargo kartında "Alıcı öder" seçildi, sonra onay geri alındı. 1) A'nın dosyası "Alıcı öder" kalır, A alıcı ödemeli işaretli kalır, geri alma ekranı "kargo kararı duruyor" der (bugünkü varsayılan). 2) Dosya eski hâline (Bekliyor) döner, masaüstünde işareti kapatma düğmesi çıkar: ≈ 12 saat daha (S3d ≈ 7, B-W1 ≈ 5).
- **Tek iade sinyali (§18.10):** 3×100 + 80'lik istekte bir ürün iptal edildi (borç 280 ₺), müşteri 380 ₺ gönderdi: "100 ₺ fazla ödenmiş görünüyor" yalnız istek satırında görünür, Onaylananlar ayrıca "100 ₺ fark" demez (aynı para iki kez iade edilmesin). Kalıntı: bir ürün iptal edilip öbürü 100'den 120 ₺'ye çıkarsa ve müşteri yeni fiyatla 300 ₺ öderse istek satırı yine "20 ₺ fazla ödenmiş görünüyor" der; para hareketi yok, iade etme.
- **Eski PC ve "Elle gir":** bugün değişmez. Havale soruları açıldığında B-W1'den eski PC "Elle gir"de kargoyu bağlayamaz ("uygulamayı güncelle" şeridi): üç PC pilottan önce güncellenir ve `.env`'e `OrderDeck__Bank__MinClientVersion` yazılır (yazılmazsa `enable` reddeder). Canlı yayında onaylanan ödemenin ve canlı yayındaki siparişe verilen kart kararının kargosu (yayını açan PC'de verilse de) yayın devredildikten en geç ≈ 5 dk sonra bağlanır; bir günden uzun bekleyen adım yöneticiye e-postayla bildirilir.
- **Saat:** tasarım 54,5, plan ≈ 72 ("Saat denetimi"); §15 ve "Etki" ayrı `docs(bank)` işinde.
- **Kararlarım** (tasarımdan ayrılır ya da tasarım bırakmıştı; metni docs işinde): "Sonraki PR'lara bırakılan"daki `docs(bank)` maddesi; en önemlileri Karar 2 (alt küme yalnız işaretli istekte), 6 (ücretsiz istek iptalle küçülüp doğan 80 ₺ kargo ücretiyle 880 ₺ ödendiyse alıcı ödemeli kişiye "Alıcı öder" sorulmaz: kargo iki kez alınmasın), 10 (yayını açan PC'nin kendi yayını da "canlı"), 28 (P1'de kargo satırı hep "Kargo kararı masaüstünde").
- **Merge'den önce** (salt okunur, sen koşarsın; S3a gövdesindeki tek parça `sqlcmd` biçimi, SA parolası okunmaz): (1) `SELECT (SELECT COUNT(*) FROM PaymentShipmentSteps), (SELECT COUNT(*) FROM PaymentShipmentStepOrders)` = (0, 0); (2) `SELECT COUNT(*) FROM Licenses WHERE BankQuestionsEnabled = 1 OR BankQuestionsSince IS NOT NULL` = 0 (kapı uyur); (3) `SELECT COUNT(*) FROM PaymentMatches WHERE Decision <> 'None'` = 0; (4) `SELECT COUNT(*) FROM Payments WHERE Source <> 'Receipt' OR ApprovalSource IN ('BankHuman', 'BankAuto')` = 0; (5) `SELECT (SELECT COUNT(*) FROM PaymentExpectationAllocations), (SELECT COUNT(*) FROM BankDecisionEvents)` = (0, 0); (6) `SELECT ClientVersion, COUNT(*) FROM WpfReplicas WHERE LastSeenAt > DATEADD(day, -14, SYSUTCDATETIME()) GROUP BY ClientVersion` (bilgi; B-W1 geçişinin tabanı); (7) `SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME()` (bilgi, 1).
- **Deploy'dan sonra:** (D1) `SELECT c.is_nullable, d.definition FROM sys.columns c JOIN sys.default_constraints d ON d.parent_object_id = c.object_id AND d.parent_column_id = c.column_id WHERE c.object_id = OBJECT_ID(N'PaymentShipmentStepOrders') AND c.name = N'Excluded'`: tek satır, 0, `(CONVERT([bit],(0)))` (EF'in `DEFAULT CAST(0 AS bit)`'inin SQL Server'daki okunuşu; `((0))` beklenmez, o int varsayılanının biçimidir); (D2) (1)'in sorgusu (0, 0); (D3) `SELECT [Value] FROM [HangFire].[Set] WHERE [Key] = N'recurring-jobs' AND [Value] IN (N'shipping-steps', N'shipping-steps-alert')`: iki satır; (D4) ilk yayından sonra `docker logs orderdeck-license --since 24h 2>&1 | grep -c "attach-shipment reddedildi: stale"`, merge öncesi bir yayın günüyle aynı düzeyde ("Elle gir" değişmedi; gerçek etki).
- Plan gereği değişen ve plandan sapan testler (uygulamada doldurulur). "Bu PR'ın merge'ü prod deploy'dur: yayın penceresinin dışında merge edilmeli."

## Saat denetimi

Görevler: 2,5 + 4,5 + 3 + 4 + 5 + 8,5 + 4 + 5 + 6 + 6,5 + 10,5 + 2,5 + 7,5 + 2,5 = **72**. Tasarım 54,5 (§15 S3d satırı; soru 6'nın S3d payı ve PR #574'ün −1'i içinde); fark +17,5 dört kovada:
- Önceki PR'ların devirleri (§15 "Etki": S3a ve S3b'nin bıraktıkları "tahmine girmedi") ≈ 5: okuyucunun kayıt tutarları 1 (Görev 2); §18.10'un iki notu 1,5 (tek sinyal 1, Görev 12; iptal sorusunun kalan ve "sonra" kuralı 0,5, Görev 6); `Excluded`/`PriceAtApproval` testi ve S3a göç testinin uyarlanması 0,5 (Görev 1); geri alma yanıtının verisi ve `Reverting`'in nedeni 1 (Görev 8); S1b'nin üç `shipment-decision` yarış testi 1 (Görev 13).
- Tasarımın eksik tahmini ≈ 5,5 (tasarım bileşen başına saat vermiyor; nedene göre): bugünkü WPF'le uyum (işaretli alt küme, özet kararlılığı, kapının yeniden oynatmadan sonraki yeri) +1 (Görev 4); tek süzgecin eşdeğerliği, K7'nin çıkarımı ve kilit adı +1,5 (Görev 3); seçimin olaydan okunması +0,5 (Görev 5); kalkan `Shortage`'ın saklı kararı ve bilinmeyen birim +0,5 (Görev 9); günlük uyarı girişi +0,5 (Görev 7); `decide`'ın olaydan idempotensi ve yeni adım tekilinin 2601 → 409'u +0,5 (Görev 11); S3b'nin adım iddialarının yeni doğuma taşınması +1 (Görev 5).
- Planın 1. inceleme turunda bulunan eksikleri ≈ 4: tek kullanımlık dosya Id'si ve testi 0,5 (Görev 6); tetiğin yeni adımında da önce `Reverting` 0,5 (Görev 8); kalkan `Shortage`'da eşik 0,5 (Görev 9); seçimsiz kararın üç kümesi 1 ve kilit altındaki ikinci denetim 0,5 (Görev 11); `OrdersChanged` → `normal` → geri alma ve kilidi bekleyen `decide` ∥ "Evet" 1 (Görev 13).
- Planın 2. inceleme turunda bulunan eksikleri ≈ 3: `RecipientPays`'in birim başına ve doğmuş ücretle hesabı 0,5 (Görev 2); saklı `Shortage` kararının koşucuda yeniden okunması 0,5 (Görev 9); `debt` tanımı ve `paidRequest`/`inRequest` testi 0,5 (Görev 10); ödeme düzeyinde fark, seçimli nedende dosya yolunun kalkması ve işlem içi mod okuması 1 (Görev 11); farkın yalnız kart kararından okunması 0,5 (Görev 12).

İndeks (`PaymentRequestRecordOrders (LicenseId, OrderId)`) eklenmediği için saatte yok (Karar 24). Net etki: pilota kadar ≈ 444,5 → ≈ 462, toplam ≈ 539,5 → ≈ 557. Soru 8'in cevabı 2 olursa ayrıca ≈ 12 (S3d ≈ 7, B-W1 ≈ 5; Karar 17); soru 7'nin cevabı 1 olursa S3d değişmez (S5'te; Karar 18).
