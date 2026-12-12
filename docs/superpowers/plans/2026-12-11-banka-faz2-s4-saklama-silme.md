# Banka Faz 2 — S4 (saklama, silme genişlemesi, imha kayıtları ve karar kilidi) Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Banka verisinin S2a-S3d'de doğan iki tablosu süreye bağlanır: `BankIbanState` son havaleden 12 ay, `BankDecisionEvent` 24 ay sonra saklama işinde silinir. Canlı banka ödemesinin durumunu taşıyan iki olay türü bu silmeden kişi alanı boşaltılarak ayrılır. "Kaldır ve sil", hizmet sonu, hesap reddi ve IBAN talebi `BankIbanState`'i de siler. Her silme imha kaydı yazar. Shopper silmesi ödemeyi `WpfCustomerId` ile de bulur, IBAN hafızasını, eşleşmeleri ve olayları birleştirilmiş kopyalarla arar. Birleştirici geçici kopyanın IBAN bağını ve karar satırını artık taşımaz. IBAN talebi kararları bağın kişisiyle arar ve olayların kişi alanını boşaltır. Silinen özetli eski hareketlerin yeniden öğretip öğretmeyeceği uygulamadan önce sahibe sorulur (Karar 11; işaret yalnız cevap "öğretmesin" ise, Görev 8b). Yayıncı silmesi ödemesiz tahsisi açıkça siler. Silme ile karar yazımı arasındaki yarış (S3a planı Karar 20; S3b'nin durdurma, silme ve hesap reddi devri) ihlal edilemez biçimde kapanır: silmeler lisansın karar kilidini özel alır, karar iskeleti hareketi ve kapıyı kilitten sonra yeniden okur. Son commit `DecisionLayerReady`'yi açar. PR başlığı `feat(kvkk): banka verisinin saklaması, silme genişlemesi ve karar kilidi (S4)` (tasarım §15 S4 satırı: `feat(kvkk)`).

**Architecture:** Karar katmanı uyuyor: prod'da hiçbir lisansta sorular açık değil, karar satırı, olay ve `BankIbanState` satırı yok. Merge'le canlı olanlar görev sonlarındaki **Prod** satırlarında ve "PR gövdesine"de. En görünürleri: shopper silmesinin ve IBAN talebinin genişleyen araması, birleştiricinin geçici kopyada bıraktığı bağlar, saklama işinin yeni koşu kaydı metni, durdurma, "Kaldır ve sil" ve hesap reddinin özel kilidi. Yeni kod: `LS/Services/Bank/BankDecisionExclusiveLock.cs`, sıralı özel kilidi ve meşgul iletisini taşır. Değişen kod: karar iskeleti (`BankPaymentDecisionService.InDecisionTransactionAsync`), `BankSubjectScrub` (madde 11 eşi, kişi kümesi, olay boşaltma), `ShopperPurgeService`, `BankSubjectRequestService`, `BankDataRetentionJob`, `BankConnectionTerminator`, `AdminCustomersController.Purge`, `CustomerIdentityMerger`, devralma yolu, `BankDecisionMetrics` (`proposed` anahtarı), `BankQuestionsCommand`. **Göç yok** (Karar 20): yeni şema gerekmez. `deploy/README.md`'ye "Banka Faz 2 S4 tabanı" geri alma bloğu eklenir.

**Tech Stack:** ASP.NET Core 10, EF Core 10.0.10 (prod'da SQL Server Express, RCSI açık; testte InMemory), Hangfire 1.8, Razor Pages, xunit + FluentAssertions 7, Testcontainers SQL Server 2022 (CI), LocalDB (yerel).

**Spec:** `docs/superpowers/specs/2026-10-10-banka-havale-onay-design.md`. Kaynaklar:
- §15 S4 satırı (567) ve "Akış" (583)
- §2 madde 2 (ödemesiz tahsis, 50) ve madde 3 (`Payment.WpfCustomerId`, 53)
- §2.5 `BankIbanState` (88), §2.6 (96), §2.7 (103)
- §11.2 (geri almanın olaydan okuduğu etkiler)
- §12: 493 ("eşleşen"), 494 (süreler), 498-504 (purge, öneri kuralı, TL dışı)
- §14: 536 ve 538 (kapılar), 546 (genişlet/daralt)
- §15 test listesi (599), §16-10 ve §16-11, §18.3 (756), §18.7 satır 2, 4, 5, 6 ve 13 (830-841), §18.9 satır 6-8 (885-887), §18.11 satır 7 (910)
- S2a planı satır 54 ve 439; S2b planı Karar 7 (53) ve satır 71; S3a planı Karar 11 (63), Karar 20 (72), satır 623; S3b planı Karar 6 (60), Karar 22 (76), Karar 27 (81), satır 503; S3c planı Karar 8 (58) ve satır 476; S3d planı satır 651

Keşif raporları dört tane: A saklama, B purge, C IBAN talebi, D yarış ve kapı. Bu ağaçta tutulmazlar; planın kanıtı dosya:satır olarak yazılıdır. Tasarım dosyası bu PR'da DEĞİŞMEZ: tasarımdan ayrılan yerler "Kararlar"da, metni ayrı `docs(bank)` işinde yazılır. **Saat:** ≈ 52,5 (görev başlıklarında; koşullu Görev 8b +1 hariç); tasarımın tahmini 18; döküm "Saat denetimi"nde.

**Taban:** Dal `feat/banka-faz2-s4` = `origin/master` `81b6ea2c` (S2a, S2b, S3a, S3b, S3c, S3d birleşmiş ve prod'da). Yığılma yok. Uygulama başlarken `git -C <WT> fetch origin && git -C <WT> log --oneline origin/master -5` koşulur; master ilerlediyse `git -C <WT> rebase origin/master`. Plandaki bütün satır numaraları `81b6ea2c`'ye göredir. [D] dosyada okundu, [C] çıkarım.

## Global Constraints

Tasarımdan (birebir):
- "o IBAN'dan son havaleden (`LastTransferAt`) **12 ay** sonra silinir; IBAN talep aracı (`BankSubjectRequestService`), hizmet sonu, "Kaldır ve sil" ve hesap reddi onu da kapsar, her silme imha kaydı yazar (S4)." (§2.5)
- "`Approved`, `AutoApproved` ve `ClosedByReceipt` "eşleşen" sayılır (`BankDataRetentionJob` 3. adım; bugünkü ölçüt gerçek müşteri ya da dekont bağı, `Decision` ölçütü de yazılır, S4)" (§12)
- "**180. gün, hesap reddi, "Kaldır ve sil" ve hizmet sonu silmeleri reddedilmez.** Payment, tahsis, bakiye satırı, olay ve kargo adımı hareketsiz yaşar; bekleyen soru düşer. `BankDecisionEvent` 24 ay (öneri, avukat), `BankIbanState` `LastTransferAt`'ten 12 ay (§2.5); ikisi IBAN talep aracına bağlanır, her silme `DataDestruction` kaydı yazar. Olayın hizmet sonu ve "Kaldır ve sil"de de silinip silinmeyeceği S4 planında kesinleşir; varsayılan yaşar (yalnız kimlik taşır)." (§12)
- Purge: "IBAN çiftleri silinir (kişi bağıdır) ve birleştirilmiş kopyalarla (`WithMergedCopiesAsync`) aranır" · "`BankIbanState` kalır (kişi bağı yok, süresi var)." · "S4 Payment'ı `ShopperId` yanında `WpfCustomerId` ile de bulur; banka kaynaklı satırda zaten ad yok, tutar, tarih ve ReferansNo kalır." (§12)
- "Karar katmanındaki satırda (`Decision ≠ None`, yayıncının önündeki soru) da öneri, IBAN desteği ve kanıt boşalır; `Decision` ve soru kalır, soru önerisiz sorulur ve yayıncı müşteriyi kendisi seçer (sahip kararı 30.11, §16-11 …). `Awaiting` satırda nedenler önerisiz alt kümeye iner, revizyon bir artar (§3). Soru geri çekilseydi havale eşleşmemiş kalır, ayrıca bakılmazsa gözden kaçardı. Kararları bağın kişisiyle (kopyanın asıl kaydı, kişinin öbür satırı) aramak S4'tedir" (§12)
- "Yaşam döngüsü silmeleri (saklama, hesap reddi, bank-data-cleanup) kurala girmez" (§12) · "**TL/TRY dışı havale** … shopper silmesinin kullanıcı adı aramasına girmez … (… varsayılan: kalsın)." (§12)
- §15 S4 satırı: "silme ∥ ilk değerlendirme penceresinin kapatılması (S3a planı Karar 20: RCSI'da silmenin okumasından önce hesaplanan satır silme commit olduktan sonra, silinen bağın önerisiyle yazılabilir …; silme lisansın karar kilidini (S3a planı Karar 2) özel alır (en yalını) ya da iki uçtan kapatılır …), `DecisionLayerReady` (§2.7; S3c ya da S3d daha geç birleşirse son birleşen)"
- "S4 açar; S3c ya da S3d daha geç birleşirse son birleşen yapar." (§2.7) · "**Saklama ve silme:** S4 bayraktan önce prod'da (§12)." (§14)
- "Ham açıklama, ad, IBAN ve serbest not yazılmaz. … Saklama 24 ay (öneri, §12)." (§2.6)
- "Merge ve deploy yayın penceresine denk gelmez (Paz/Pzt/Çar/Per 20:00–01:00)." (§14)

İşletim:
- **Yer:** `<WT>` = `bank-s4` çalışma ağacının mutlak yolu (`git worktree list`), dal `feat/banka-faz2-s4`. Her komut `cd <WT> &&` ile başlar. Başka ağaca yazılmaz. `git stash`, push, PR ve `amend` yok; `dotnet` süreçleri öldürülmez.
- **Bağlam:** her görevin **Bağlam** satırı, kontrolcünün görev metnine aynen eklediği bölümleri sayar (Global Constraints, Taban, andığı Kararlar ve Review Focus maddeleri). Görev o bölümler olmadan uygulanamaz.
- **Satırlar:** numaralar `81b6ea2c`'ye göredir. Önceki görevler sonrasını kaydırır: yer adıyla (tür, yöntem, test adı) bulunur, numara yalnız ipucudur.
- **Depo PUBLIC:** sır, kişi adı, gerçek ya da pilot Id yazılmaz. Test değerleri üretilir:
  - Id `Guid.NewGuid()`, kimlik `$"{prefix}-{Guid.NewGuid():N}"`, telefon `TestPhone.NewE164()`
  - banka anahtarı `$"{Guid.NewGuid():N}{Guid.NewGuid():N}"`, IBAN özeti `BankHasher` ile üretilmiş IBAN'dan
  - e-posta `$"ops-{Guid.NewGuid():N}@example.test"`, parola özeti `$"h-{Guid.NewGuid():N}"`
  - kişi adı üretilir; `password`/`secret`/`token` adlı değişkene literal atanmaz; doc yorumunda tırnaklı parola benzeri örnek yok
- **Kaynak düzenleme** yalnız Edit/Write (PowerShell 5.1 UTF-8'i bozar). `OrderDeck.LicenseServer` uyarıyı hata sayar. Sunucu projesinde `InternalsVisibleTo` yok: test edilen her tür ve yardımcı `public`.
- **Koşu.**
  - `T(x)`: `cd <WT> && ORDERDECK_TEST_SHARD=inmemory:0/1 DOTNET_CLI_UI_LANGUAGE=en dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo --filter "FullyQualifiedName~x"`. Birden çok ad `|FullyQualifiedName~y` ile eklenir.
  - `S(x)`: aynı komut, `ORDERDECK_TEST_SHARD` olmadan. İki yoldan biri, bu sırayla:
    1. Yerel LocalDB yaması uygulanmışsa (depoda yok; kontrolcü uygular, push'tan önce geri alınır) komutun başına `ORDERDECK_TEST_LOCALDB=OrderDeckTest ORDERDECK_TEST_LOCALDB_DIR='<ters eğik çizgili yazılabilir klasör>'` eklenir.
    2. Yama yoksa ve Docker açıksa bu iki değişken OLMADAN koşulur (Testcontainers, `SqlServerContainerFixture`; `DOCKER_HOST` yanıt veren boruya).
  - İkisi de yoksa `B` koşulur ve commit gövdesine "S koşulmadı" ile test adları yazılır. Görev 14 Step 5'te `S` zorunludur.
  - `B`: `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet build OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo`.
- **SQL Server testi:** `[Collection(SqlServerCollection.Name)]` + `[Trait("Category","Testcontainers")]`, RCSI önkoşulu `ReadCommittedSnapshot.IsOnAsync` (`T/TestHelpers/ReadCommittedSnapshot.cs` 28; fikstür RCSI açık kurar, `SqlServerContainerFixture.cs` 178-191). Yarış testleri var olan kalıpla kurulur: `ObifinConnectionServiceConcurrencyTests` 217 ve 269, `HoldBeforeCommit` (565, kopyalanır), `AppLockWaiterProbe.WaitForWaiterAsync`, `BlockedRequestProbe.WaitsOnAsync`. Önce sonuç iddia edilir, en sonda bekleme iddiası (S3a kuralı). Kırmızı Step 2'de görülür; görülemediyse commit gövdesine "kırmızı görülmedi".
- **Test sınıfları:** `ApiFactory` sınıf fikstürü paylaşılır. İddialar lisans, ödeme ya da müşteri Id'siyle süzülür. Yeni InMemory testleri dev sınıflara yığılmaz; yardımcılar sınıf başına kopyalanır (`BankRevertTests` 1340+ deseni).
- **Koruma testi:** bugünkü kodda da geçen test **(koruma)** diye işaretlenir; Step 2'de geçer, değişmez.
- **Commit:** görev başına bir. Tek istisna Görev 14'tür: README commit'i ve `DecisionLayerReady` commit'i ayrıdır, `DecisionLayerReady` PR'ın son commit'idir. `C(m, f)` = `cd <WT> && git add <f> && git commit -m "<m>" -m "<neden>" -m "Co-Authored-By: Claude Opus 4.6 <noreply@anthropic.com>"`. Mesaj Türkçe emir kipinde; yalnız görevin dosyaları eklenir.
- **Yayın:** master merge = prod deploy. İmaj otomatik geri alınır; göç yok. S4, S3c'nin deploy'u ve D sorguları temiz bittikten sonra merge edilir, başka bir PR'la art arda değil (otomatik geri dönüş iki PR atlar). Merge yayın penceresi dışında ve sahibindedir. PR TASLAK açılır, tabanı `master`.

## Review Focus

1. **Silme ile karar yazımı sıraya girer; arada yazılan satır silinen kişiyi taşımaz.**
   - Görev 7, shopper silmesi:
     - `Ucustaki_degerlendirme_bitmeden_silme_baslamaz_soru_onerisiz_revizyon_artar`
     - `Silme_kilidi_tutarken_baslayan_degerlendirme_silinmis_aciklamayi_gorur`
     - `Evet_once_commit_ederse_silme_banka_odemesini_bagi_ve_olayi_bosaltir`
     - `Silme_once_commit_ederse_Evet_CustomerPurged_odeme_ve_bag_yok`
     - `Iki_lisansli_iki_silme_kilitlenmeden_biter` (ilk kilitten sonraki test kancasıyla; kırmızısı sıralama geçici kaldırılarak alınır)
     - `Kilitlenme_kurbani_silme_bir_kez_bastan_dener_ikincide_BusyMessage` (1205; S3b "Bilinen kalıntılar")
     - `R2_hatasi_ve_kilit_beklerken_dogan_dekontta_anahtar_basina_tek_kuyruk_satiri` (yeni anahtar kuralı, tekil `ObjectKey`)
     - `Dekont_onayi_kilit_beklerken_silme_commit_ederse_silinen_musteriye_bag_ve_karar_yazmaz`
     - `Kilit_beklerken_dogan_dekontun_dosyasi_kuyruga_girer_PdfPurgedAt_bos`
   - Görev 9, IBAN talebi: `Ucustaki_degerlendirme_bitmeden_IBAN_talebi_baslamaz_soru_onerisiz`, `IBAN_talebi_ucustaki_Evet_bitince_yeni_bagi_ve_IBAN_durumunu_siler`.
   - Görev 1, iskelet: `Kilit_beklerken_aciklamasi_silinen_hareket_silinmis_gorulur_kanit_ve_oneri_yok`, `Kilit_beklerken_durdurulan_baglantida_Evet_matching_stopped_odeme_yok`, `Dekont_onayi_kilit_beklerken_kilitsiz_ret_commit_ederse_onay_yazilmaz_dekont_Rejected`.
   - Görev 2: `Durdurma_ucustaki_Evet_bitmeden_commit_etmez_sonraki_Evet_reddedilir`, `Hesap_reddi_ucustaki_Evet_bitince_onayi_kaldirir_sonraki_Evet_reddedilir`, `Durdurma_kilit_bekleyen_bagdastirmayi_yazdirmaz`.
2. **Silme kişinin izini bırakmaz, başkasınınkini silmez.**
   - Kopya araması ve yalnız `WpfCustomerId` ile bulunan ödeme (Görev 6): `Kopyadaki_IBAN_bagi_ve_kopyayi_gosteren_karar_silmede_bulunur`, `Baska_shopperin_dekontunda_yalniz_musteri_bagi_bosalir_ad_ve_dosya_kalir`, `Olaylarin_musterisi_kopyalarla_bosalir_baska_musterinin_olayi_kalir`, `Baska_shopperin_gecici_kopyasi_asil_kayda_birlesmis_olsa_da_bagi_karari_olayi_ve_dekont_bagi_kalir` (koruma sınırı, Karar 8).
   - Yeniden deneme sınıfa göre (Görev 7): `Baska_shopperin_dekontu_eszamanli_guncellenince_yeniden_deneme_yalniz_musteri_bagini_bosaltir`.
   - Kişi kümesinin sınırı (Görev 8): `Karar_kisinin_obur_satirinda_ve_kopyanin_asil_kaydinda_bulunur`, `Kisi_kumesi_gecici_kopyadan_gecen_zinciri_saymaz`.
   - Geçici kopya (Görev 5): `Gecici_kopyanin_IBAN_bagi_ve_karar_satiri_tasinmaz_kopyada_kalir`, `Gecici_kopyanin_kararsiz_satiri_bugunku_gibi_tasinir` (koruma).
3. **Silinen IBAN'ın bayat "Evet"i geçmez.**
   - Görev 3: `IBAN_talebinden_sonra_eski_revizyonla_Evet_stale_bag_ve_IBAN_durumu_yok`, `IBAN_talebinde_onerisiz_kanitli_soru_IBAN_nedenleri_iner_revizyon_bir_kez_artar`, `Onerisiz_soru_kurali_SQL_Serverda_ve_yeniden_denemede_ayni`.
   - Görev 8b (yalnız sahip sorusu 8'in cevabı "öğretmesin" ise): `Silinen_ozetli_hareket_Evet_ile_bag_ogretmez_IBAN_durumu_yazmaz`, `Silinen_ozetli_hareketin_geri_almasi_Disputed_yazmaz`, `Silmeden_sonra_ayni_IBANdan_yeni_havale_bag_ogretir` (koruma).
4. **Saklama kalıcı yolları kırmaz, SQL Server'da düşmez.**
   - Görev 11: `24_aydan_eski_onayin_geri_almasi_Ayni_odeme_dekontunu_yine_acar`, `24_aydan_eski_Evet_dekontu_onayinin_geri_almasi_dekontu_acar_Disputed_yazar`, `Olay_saklama_sorgusu_SQLe_cevrilir`.
   - Görev 10: `Kosu_kaydi_SQL_Serverda_yazilir_uzunluk_tasmaz`, `Karari_onayli_satirin_aciklamasi_PaymentId_bos_olsa_da_kalir`, `Hareket_180_gunde_silinince_banka_odemesi_tahsis_bakiye_olay_ve_kargo_adimi_kalir_soru_duser` (T ve S), `Bagi_yasayan_ozetin_IBAN_durumu_LastTransferAt_eski_olsa_da_kalir`.
   - Görev 12: `Hizmet_sonu_IBAN_durumlarini_siler_olay_ve_BankFeedAlerts_kalir`, `Hesap_reddi_baska_hesabin_bagi_kalan_ozetin_Disputed_satirini_silmez`.
5. **Ölçüm silmeyle kaymaz.** Görev 4: `Onerili_soru_olayin_musterisi_bosalsa_da_uyum_celiskide_sayilir`, `Proposed_anahtarsiz_olayda_WpfCustomerId_kurali` (koruma).
6. **Kapı açılınca hiçbir lisans kendiliğinden açılmaz.** Görev 14: `S4_ile_karar_katmani_hazir` ve `enable` kuru koşusunun koşul 3 iletisi (var olan `BankQuestionsCommandTests` kolları, koruma); README'nin S4 bloğu (yalnız o bloğun metni sınanır, Görev 14 Step 1), açık lisans varsa geri almadan önce `disable --apply` der.

## Kararlar

1. **Kapsam** (kontrolcü K1). Tasarımın S4 maddelerinin görev eşlemesi "S4 eşleme tablosu"nda.
   - İçeride:
     - (a) saklama: `BankIbanState` 12 ay, olay 24 ay, "eşleşen" ölçütü, koşu kaydı
     - (b) yaşam döngüsü silmelerinde `BankIbanState`
     - (c) shopper silmesinin genişlemesi ve geçici kopya (S3b Karar 27)
     - (d) IBAN talebi: IBAN durumu, kişi kümesi, olay; yeniden doğma işareti yalnız sahip sorusu 8'in cevabıyla (Karar 11, Görev 8b)
     - (e) kimlik kuralının karar satırı (S3a Karar 11) ve madde 11'in istisnası (PR #577 "Devredilenler": önerisiz soruda IBAN izi yalnız kanıtta)
     - (f) olayların kişi alanı ve ölçüm anahtarı (S3a satır 623, S3b satır 503)
     - (g) yayıncı silmesinde ödemesiz tahsis
     - (h) silme, durdurma ve hesap reddi kilidi; iskeletin kilit sonrası okuması (S3a Karar 20, S3b satır 503)
     - (i) `DecisionLayerReady` ve işletim notu
   - Dışarıda ("Sonraki PR'lara bırakılan"):
     - erişim talebinin dışa aktarımına IBAN durumu: spesin "IBAN talep aracına bağlanır"ı (§12 494) yalnız silme diye yorumlandı; kapsam yorumu olduğu için PR gövdesinde sahip sorusu 7 (cevap "alınsın" olsa da ayrı iştir: `DecisionLayerReady` commit'i PR'ın son commit'idir, ardına görev eklenmez)
     - gölge yolu ve yönetici elle eşlemesinin silmeyle yarışı
     - otomatik hizmet sonu durdurmasının kilidi (Karar 4; PR gövdesi "Bilgi"de kalıntı olarak)
     - `BankFeedAlerts`'ın hizmet sonu ve "Kaldır ve sil"de silinmesi (S3c Karar 8 sahibin seçimine bıraktı; varsayılan kalır, PR gövdesi sahip sorusu 1)
     - T1 metni
     - `CopiesOfAsync` ikilemesi
2. **Silme kilidi: özel kilit (Seçenek A)** (kontrolcü K2; §15 S4 satırı "en yalını"). Shopper silmesi ve IBAN talebi DB evresini ilişkisel sağlayıcıda açık işlemde koşar. Dokunduğu lisansların karar kilidini (`BankDecisionAppLock.AcquireExclusiveAsync`) lisans Id sırasıyla (`OrderBy(id => id)`) ve tek tek alır. Zaman aşımı 30 sn (`ObifinConnectionService.ResetLockTimeout` emsali, 89). Kilit R2 nesne silmesinden SONRA, satır okumalarından ÖNCE alınır: HTTP sırasında işlem tutulmaz, kilit beklenirken satır kilidi tutulmaz, uygulama kilidi ile satır kilidi arasında döngü doğmaz [C, keşif D 1.4]. Kilitten sonra lisans kümesi yeniden hesaplanır. Kilitlenmemiş bir lisans çıkarsa işlem geri alınır ve bir kez baştan denenir; ikinci kez de çıkarsa meşgul iletisi verilir. Shopper silmesinin işlemi kilitlenme kurbanı olursa (1205, `PersonBalance.IsDeadlock`'un dört biçimi, 902; S3b "Bilinen kalıntılar": aynı shopper'ın kesmesiyle döngü) aynı tek baştan deneme uygulanır (işlem geri alınmıştır; kilit ve okumalar dahil), ikincide meşgul iletisi. Bugün kurban olan silme yakalanmaz, sayfa 500 döner (`ShopperPurgeService` 633 yalnız jeton çakışmasını yakalar).
   - **Neden A, iki uç değil?** İki uç üç yerden yetmez [C, keşif D 1.4]:
     - `WithReadCommittedLock` (`LS/Data/ReadCommittedLock.cs` 39-50) S kilidini okuma bitince bırakır.
     - Kullanıcı adı ya da elle seçim yolunda silme hareketi hiç boşaltmaz; hareket kilidi hiçbir şeyi sıralamaz.
     - "Kayıttan sonra seçimi bir kez daha koşmak" olayları, banka ödemesini ve geç bağları da kapsamak zorundadır, yani silmeyi yeniden koşmaktır; ikinci seçimden sonra commit eden yazarı yine kaçırır.
   - **A neyi kapatır?** Bütün karar yazarları kilidi paylaşımlı alır (`BankPaymentDecisionService` 744 tahsis geri alması, 1087 dekont onayının banka dalı, 2376 iskelet). A ile ya yazar önce commit eder ve silme onun satırını, bağını, ödemesini ve olayını görür; ya silme önce commit eder ve yazar `PurgedAt`'i, silinmiş bağı ve boş açıklamayı görür. RCSI'da kilitten sonraki deyim silmenin commit'ini görür.
     - **Koşul:** yazar kişiye, hâle ve harekete ait okumalarını kilitten SONRA yapar. Bugün iki yer bunu sağlamaz:
       - Dekont onayı (`ApproveBankReceiptOnceAsync`) hâli (1067), dekontun müşterisini ve kişisini (1070-1073) kilitten önce çözer. Kilitten sonra o bayat müşteriyle soruyu kapatır, kararın `ActualWpfCustomerId`'sini yazar, IBAN bağı öğretir, `ReceiptClosed` olayı yazar ve tahsis eder (1110-1114, 1216-1224). Silme dekontun `Status` jetonuna dokunmaz (`ShopperPurgeService` 212-228), onay çakışmadan geçer. Görev 1 Step 0 bu okumaları kilit altında yeniden yapar. **İzlenen sorgu tazelemez** [C, EF kimlik çözümlemesi]: dekont çağıranda izlenerek okunuyor (1002-1005, aynı örnek 1017'de geçer) ve `CustomersOfAsync` müşteriyi bellekteki `WpfCustomerId`'den okur (`BankPaymentTraces` 96). İzleyerek yeniden sorgulamak aynı bayat örneği döndürür; `Entry.ReloadAsync` ise `Status` jetonunun özgün değerini tazeler ve kilit beklenirken kilitsiz yoldan commit olmuş bir reddi çakışmasız ezdirir. Bu yüzden yeniden okuma `AsNoTracking` ayrı örnektir (Karar 3 Step 0).
       - İskelet hareketi ve kapıyı kilitten önce okur (2368-2370): Karar 3. Bu Karar 20'nin penceresini, uçuştaki "Evet"i (`LiveCanonicalAsync` kilitsiz okuması, 1444-1454), eşzamanlı iki silmeyi ve silme ∥ geri almayı (geri alma paylaşımlı kilitle yazar) birlikte kapatır.
   - **Bedel:** silme sürerken o lisansın karar yazarları en çok 5 sn bekler (`SalesCommandLock.DefaultTimeout`, `LS/Services/Sync/Commands/SalesCommandLock.cs` 26). Değerlendirme `GaveUp` döner ve 1b telafi eder; "Evet" 409 `stale` alır.
   - **Ortak yardımcı:** `BankDecisionExclusiveLock.AcquireOrderedAsync`. Meşgulse `BankDecisionExclusiveBusyException(BusyMessage)` fırlar. Sayfalar iletiyi gösterir, 500 vermez. Silme yeniden uygulanabilir: R2'de silinmiş nesne bugünkü çakışma düşüşüyle aynı durumdur (`ShopperPurgeService` 573-575).
   - **Kilitsiz kalanlar:** `SaveAsync`'in jeton yeniden denemesi kalır, çünkü gölge yolu, yönetici elle eşlemesi ve düz dekont kararı kilit almaz. `Payment` girdisi de yeniden deneme süzgecine eklenir, sınıfına göre (S3b satır 503 "silme ∥ geri alma"; dekont onayı kilitsiz): tazelenen (i) ve (ii) satırına yalnız `WpfCustomerId = null`, 2. adımın bütün kuralı yalnız `ShopperId`'li ve (iii) satırlarına (Karar 8, Görev 7).
3. **İskelet: hareket ve kapı kilitten sonra** (kontrolcü K3; §15'in metninde yok).
   - **Yeniden okuma:** `InDecisionTransactionAsync` (2360-2401) kilidi aldıktan sonra hareketi `AsNoTracking` yeniden okur ve `decide`'a o geçer. Neden: silme özel kilidi tutarken başlayan değerlendirme hareketi kilitten önce okur (2368). Silme commit edince bayat `DescriptionPurgedAt` ile Karar 4(3) dalını (2600) atlar ve silinmiş açıklamanın metninden kanıt yazar [C, keşif D S-4]. Hareket artık yoksa hareketsiz yola ya da `missing`'e düşülür (bugünkü kural).
   - **Kilit altı kapı:** isteğe bağlı `lockedGate` kilit altında koşar.
     - İnsan kararları (`HumanGateAsync`'i geçen her çağıran): `HumanGateAsync` (2222-2231, yan etkisiz) yeniden koşar. Buna "açıkça onayı kaldırılmış hesap" eklenir: hareketin lisansında ve `ObifinAccountId`'sinde `BankAccount` satırı var ve `ApprovedAt` boşsa 409 `matching-stopped` (K-6). Yüklem `a.LicenseId == tx.LicenseId && a.ObifinAccountId == tx.ObifinAccountId && a.ApprovedAt == null`: tekil (`LicenseId`, `ObifinAccountId`)'dir (`LicenseDbContext` 1312) ve Obifin kullanıcısı başka lisansta da kayıtlı olabilir (`BankConnectionTerminator` 12, 266); lisans süzgeçsiz sorgu A lisansındaki reddin satırıyla B lisansının kararlarını durdururdu.
     - Değerlendirme ve `Unmatched → Awaiting`: yan etkisiz hâl okuması. `enabled` değilse ya da hesap onayı kaldırılmışsa satır yazılmaz, `GaveUp` / `false` döner; gölge yolu ve 1b sonra telafi eder.
     - Gecikmeli bağdaştırma (`ReconcileReceiptAsync` 839, iskeletin dördüncü `enabled`-yalnız çağıranı): kapısı bugün yalnız kilitten önce koşar (842-848). Aynı `LockedEvaluationGateAsync` eşi verilir: `enabled` değilse (`Since` sınaması dahil) ya da hesap onayı kaldırılmışsa `ReceiptReconcileStep.Shadow`, yazım yok. Neden: durdurma ya da hesap reddi commit ettikten sonra bekleyen bağdaştırma yine `ClosedByReceipt` satırı, `HumanApproval` bağı (`AttachVerifiedAsync`), IBAN durumunun son havalesi ve `Evaluated` olayı yazardı (962-974; K-6 "durdurulmuş bağlantının verisi işlenmez"). Planı ve dekont okuması zaten `decide` içinde, kilit altında (`ReconcileReceiptOnceAsync` 921-925).
   - **Neden kilit altı kapı?** Durdurma özel kilidi alsa bile, kapıyı kilitten önce geçmiş "Evet" kilidi durdurmanın commit'inden sonra alır ve yazardı.
   - **Hesap satırı yoksa görüş yok:** çekim yalnız onaylı hesabın hareketini yazar (`ObifinPollJob` 18, 339). Reddedilen hesabın satırı maske için kalır (`RejectAccountAsync` 577-587). Var olan testler hesap satırı tohumlamadan geçmeye devam eder [C].
   - **Kapsam dışı:** "üç hâlde açık" uçlar (geri alma, bağ kaldırma; §2.7) kilit altı kapı almaz.
   - **Step 0:**
     - 744 (tahsis geri alması, `ReverseAllocationAsync`): üç hâlde açık, hâl okumaz; değişiklik yok.
     - 1087 (dekont onayının banka dalı, `ApproveBankReceiptOnceAsync`): kilitten önceki hâl okuması ve aday araması işlem ya da kilit açılıp açılmayacağını seçer (S3b Karar 11 g), o yüzden kalır. Kilitten sonra dekont `AsNoTracking` ayrı örnek olarak okunur (`WpfCustomerId`, `ShopperId`, `Status`; izlenen örnek tazelenmez, `ReloadAsync` YOK). `Status` artık `Pending` değilse `NotPending` döner, hiçbir şey yazılmaz. İzlenen örneğin `Status` jetonu kilitten önceki değerinde kalır: araya giren kilitsiz karar (ret, düz onay) kayıtta çakışır, bugünkü yeniden deneme taze okumayla `NotPending` ya da 409 verir. Hâl (`BankQuestionGate.ReadAsync`), dekontun müşterisi (`CustomersOfAsync`, taze örnekle) ve kişisi (`PersonOfAsync`) kilit altında bu değerlerle yeniden çözülür. Soru kapanışı, karar, bağ, olay ve tahsis yalnız kilit altındaki değerlerle yazılır (Karar 2 "Koşul").
4. **Durdurma ve hesap reddi** (kontrolcü K4; S3b satır 503).
   - Özel kilit (Karar 2'nin yardımcısı, tek lisans) üç ilk adıma girer: `StopAsync` (146-156), "Kaldır ve sil"in `MarkStopped` adımı (198-205) ve `RejectAccountAsync`'in onay kaldırma adımı (577-587). Her biri açık işlemde koşar. Uçuştaki karar yazımı biter, sonrakiler kilit altı kapıda (Karar 3) durdurmayı ya da reddi görür.
   - Silme partileri kilitsiz kalır, çünkü sonraki kararları kilit altı kapı durdurur. Bugünkü kısmi kayıt ve yeniden deneme tasarımı değişmez.
   - Otomatik durdurma (hizmet sonu, lisans bitişi; çekim işinin yolu, `ObifinConnectionService.DisableEndedLicensesAsync` 181-199) kilitsiz kalır: tam o anda uçuşta olan tek karar yazılabilir, sonrakileri kilit altındaki kapı durdurur. Belgelenen kalıntıdır (S3b devrinin istisnası; eşleme tablosu ve PR gövdesi "Bilgi"), ayrı iş.
5. **Saklama işi kilitsiz** (kontrolcü K5). Açıklama boşaltmasıyla değerlendirme arasındaki yarış "önce değerlendirme, sonra iş" seri sırasına denk düşer; kanıtı ertesi koşu siler (`BankDataRetentionJob` 118-122) [C, keşif D S-5]. IBAN durumu ve olay partileri izlenen silmedir. IBAN durumunun `UpdatedAt` jetonu çakışırsa bugünkü davranış (iş düşer, e-posta gider, ertesi gün yeniden dener; 66-80) değişmez. Yarış 12 ay havale gelmemiş özete aynı anda yeni havale düşmesini ister.
6. **Kimlik kuralının karar satırı: madde 11'in eşi** (kontrolcü önerisi, sahibe bildirilir; S3a Karar 11).
   - `MatchForCustomer` (`BankSubjectScrub` 68-100) önerisi silinen kişi olan `Awaiting` satırda soruyu korur:
     - nedenler önerisiz alt kümeye (`ReceiptOtherCustomer`, `TooOld`) iner
     - `DecisionRevision` bir artar
     - `Decision` kalır
   - Bu adımlar `IbanDerivedProposal`'ın 182-190'ından ortak `AskWithoutProposal(LicenseDbContext, PaymentMatch)`'e çıkarılır. Bir kayıtta bir kez uygulanır: `DecisionRevision` özgün değerinden (`Entry.Property(...).OriginalValue`) zaten büyükse dokunmaz. Böylece kimlik kuralı ve öneri kuralı aynı satıra ikisi de dokunsa nedenler bir kez iner, revizyon bir kez artar. Yeniden deneme satırı tazeleyince özgün değer de tazelenir, kural ilk koşuyla aynı sonucu verir. Commit'ten sonraki yeniden uygulama tetiklemez (aşağıdaki tetik okunan hâlde öneri ya da kanıt ister).
   - **Madde 11'in istisnası** (PR #577 "Devredilenler": "karar katmanı açılmadan kapanmalı"). Önerisiz `Awaiting` soruda IBAN izi yalnız kanıttadır (`iban-memory-shared:N` → `IbanShared`, `conflict:…,iban-memory` → `IbanOtherCustomer`). Bugün kanıtı kimlik kuralı (`MatchForCustomer`) ya da kanıt kuralı (`MatchEvidence`) `IbanDerivedProposal`'dan önce boşaltırsa kural hedef bulamaz ve döner (`BankSubjectScrub` 162-165; kalıntı 141-145'te belgeli): kanıt gider, IBAN'dan doğan neden ve revizyon kalır. IBAN talebinde kanıtlı her satırda, KVKK silmesinde kullanıcı adı anahtarı kanıtta geçen satırda böyle [D].
     - Kapatma: `IbanDerivedProposal`'ın `Awaiting` kolunun tetiği okunan IBAN izidir: okunan hâlde (izlenen satırın özgün değerleri) katman IBAN hafızası, IBAN desteği ya da kanıtta `iban-memory` VE okunan hâlde öneri ya da kanıt dolu. Öneri kalan bağın kişisindeyse bugünkü gibi dokunulmaz (161). Hangi kural önce boşaltmış olursa olsun `AskWithoutProposal` çağrılır.
     - Geri almanın yolu (`RewoundBondProposalsAsync` 300-310) önerisiz satırı bilerek seçmez (özeti 264-271: paylaşımlı IBAN uyarısı geri almada kalmalı); değişmez, önerili satırda sonuç bugünküyle aynıdır (koruma: Görev 3 Step 4'te `BankRevertTests`). Öneri ve kanıt alanlarının boşaltması bugünkü gibi; dönen imha hedefi okunan hâlden hesaplanır (öneri okunduysa `LinkedMatchTarget`, yalnız kanıt okunduysa `MatchEvidenceTarget`). Satır kimlik kuralının sayımında da varsa çağıran onu bir kez sayar (bugünkü `linkedRows`/`evidenceRows` ayrımı).
     - Kural Karar 11'in (S3a) "yalnız kural yazınca" ölçütünü değiştirir; metni `docs(bank)` işinde.
   - Neden tasarımın §12 498-502'deki "`Unmatched` + revizyon" cümlesi değil? Aynı bölümün sonraki sahip kararı (30.11, §16-11, 503) "soru geri çekilseydi havale … gözden kaçardı" der; tek kural iki silme yolunu aynı tutar.
   - Revizyon artışı iki seçenekte de zorunludur: IBAN talebi müşteriyi silmediği için S3b'nin silinmiş müşteri reddi (1442-1453) onun bayat "Evet"ini durdurmaz (S3b Karar 6). "Evet"in tek bayatlık sınaması revizyondur (2245-2249).
   - Kişi kümesi genişleyince bugün `IbanDerivedProposal` ile revizyon alan "kişinin öbür satırı" soruları kimlik koluna düşer. Bu karar genişlemeyle (Görev 6, 8) aynı PR'dadır ve onlardan önce uygulanır [C, keşif C §4].
7. **Olayların kişi alanı ve ölçüm** (kontrolcü K6; S3a satır 623, S3b satır 503).
   - Shopper silmesi ve IBAN talebi `BankDecisionEvents.WpfCustomerId`'yi boşaltır, olayı SİLMEZ: silmek ölçümü ve geri almanın kaybeden ayrımını (1710) bozar. İmha hedefi `BankDecisionEvents.WpfCustomerId`, eylem `Nulled`.
   - Ölçüm önerili soruyu bugün bu alandan okur (`BankDecisionMetrics` 208). Bu yüzden `Evaluated` ve `Reevaluated` `DetailsJson`'una ikinci anahtar olarak `proposed` (bool: satırın önerisi yazıldı mı) eklenir (`EvaluationDetails` 3023, ilk anahtar `decision` kalır, `BankEvaluationRelationalTests` 237).
   - Ölçüm önce `proposed`'u okur; anahtar yoksa bugünkü `WpfCustomerId is not null` kuralını uygular (S3c imajının yazdığı olay).
   - Geri doldurma yok: prod'da olay yok (merge öncesi sorgu 2). §2.6'nın kapalı listesine bir kimliksiz bool eklenir (docs).
   - Kargo olayları müşteri taşımaz (S3d satır 651): kural onlara dokunmaz.
8. **Shopper silmesinin arama kümesi** (kontrolcü K7; §12, S2b Karar 7).
   - Lisans başına küme = projeksiyon anahtarları ({bağlantının Id'si, kanıtla çözülen asıl kayıt}) ∪ onlara birleştirilmiş kopyalar (`BankSubjectScrub.WithMergedCopiesAsync`, 363-381), **geçici kopya sınırıyla:** `CreatedByShopper` kopya kümeye yalnız silinen shopper'ın açtığı kopyaysa girer. Ölçüt verideki tek ayırt edici, iki koşul birlikte: (1) kopyanın (`Platform`, `IdentityKey`)'i silinen shopper'ın o lisanstaki müşterili (`WpfCustomerId` dolu, yani `projectionKeys`'e anahtar veren) bir bağlantısının (`Platform`, `WpfCustomerProjection.IdentityKeyOf(Username)`)'ine eşit; (2) o lisansta **başka bir shopper'ın** aynı (`Platform`, `IdentityKey`)'li bağlantısı yok, durumu ne olursa olsun (müşterili, beklemede, `ReproveLinksAsync`'in boşalttığı, `LeftAt` dolu). İzinli küme = (1)'in anahtarları eksi (2)'nin anahtarları; lisansın o platformlardaki bağlantıları (`ShopperId`, `Platform`, `Username`) izlemesiz okunur, anahtar bellekte `IdentityKeyOf` ile hesaplanır (C# işlevi, SQL'e çevrilmez; `WpfCustomerProjection` 73-74). **Neden (2):** anahtar eşitliği tek başına kopyayı açanı ayırmaz. S2 aday yokken (TT, x) ile kaydolur, K2 (TT, x) açılır (`ShopperAuthController` 255-260, 296-309); WPF'in W (TT, x) yazımı K2'yi devralır (`LicensesWpfCustomersSyncController` 576-579, yalnız aynı `KeyOf`), kanıt tutmaz ve S2'nin bağlantısı boşalır; S1 sonra (TT, x) ile W'ye telefonla kanıtlanır. S1 silinince `WithMergedCopiesAsync(W)` K2'yi verir ve K2'nin anahtarı S1'inkine eşittir, ama K2'deki bağ, karar ve dekont bağı S2'nindir. S2'nin bağlantısı durur: bağlantı yalnız shopper silmesinde silinir (`ShopperPurgeService` 445) ve kullanıcı adı güncellenmez. Olağan akışta bir (lisans, platform, anahtar) için en çok bir geçici kayıt açılır (canlı baş varken açılmaz; devralma ve olağan birleştirme aynı anahtarlı baş bırakır), yani (2) yalnız ikinci beyan edeni ayırır. Aynı koşul iki istisnayı da kapsar: `--at-twins` kipi farklı anahtarları birleştirir (`CustomerIdentityMergeJob` 363 `AtTwinKeyOf`, 409: "@ali" başı "ali"ye birleşince "@ali" anahtarının canlı başı kalmaz, ikinci shopper "@ali" ile yeni geçici kayıt açar, kipin yeniden koşusu onu da aynı asıl kayda birleştirir); A5c'den önce aday tam kullanıcı adıyla arandığı için aynı `IdentityKey`'li harf farklı iki geçici kayıt (`İrem`/`irem`) açılabildi. İkisinde de öbür shopper'ın aynı anahtarlı bağlantısı vardır. Bedel: aynı anahtarı başka bir shopper da beyan ettiyse silinen shopper'ın kendi geçici kopyası da girmez (güvenli yön, sahte hesap kenarıyla aynı; bağ 12 ay saklamasıyla gider; bilinen kalıntı, "Sonraki" Temizlik). Geçici kayıt bağlantının normalleştirilmiş platformu ve kullanıcı adıyla açılır (`ShopperAuthController` 296-309, `ShopperBroadcastersController` 148-161); devralma ve birleştirme kopyanın kullanıcı adını değiştirmez, `ScrubPersonal` boşaltmaz, `ShopperBroadcasterLink.Username` (18) devralmada değişmez. Bağlantının Id'si ölçüt olamaz: birleştirici bağlantıyı asıl kayda taşır (`CustomerIdentityMerger` 106-108; devralma 737-738'de aynı birleştiriciyi çağırır), kanıt tutmazsa `ReproveLinksAsync` boşaltır, yani devralmadan sonra K hiçbir bağlantının anahtarı değildir; projeksiyonda kopyayı açan shopper'ı gösteren sütun yok (`WpfCustomerProjection` 174, yalnız bool). Başka bir shopper'ın C'ye birleşmiş geçici kopyası (anahtarı silinen shopper'ın müşterili bağlantılarından hiçbirininki değil, ya da aynı anahtarı başka bir shopper'ın bağlantısı da taşıyor) ve ona birleşmiş kopyalar (sınırın ötesi, sonraki atlama) dışarıda kalır. **Sahte hesap kenarı:** beklemedeki (`WpfCustomerId` boş) bağlantı ölçüte girmez: başka birinin kullanıcı adını beyan eden kanıtsız hesap (aday varken geçici kayıt açılmaz, bağlantı beklemede kalır; `ShopperAuthController` 283-287) silinince gerçek sahibin geçici kopyasına dokunulmaz. Kanıtsız devralmada bağlantı boşaldığı için shopper'ın kendi geçici kaydı da bulunmaz (bilinen kalıntı, "Sonraki" Temizlik). Neden: `WithMergedCopiesAsync` `CreatedByShopper` süzmez (371-376); kanıtsız devralmadan sonra S2'nin geçici kaydı C'ye birleşmiş kalır (keşif B 1.4) ve onun bağı, kararı ve dekont bağı S2'nin verisidir. Bugünkü silme aynı gerekçeyle geçici kopyada C'yi eklemez (`ShopperPurgeService` 345-350); Karar 9 o bağı asıl kayda taşımaz, Karar 10 o zinciri saymaz. Sınır yardımcıda tek yerde (`WithMergedCopiesAsync`'e geçici kopya süzgeci parametresi, izinli (`Platform`, `IdentityKey`) kümesi, ya da eş yöntem; `BankSubjectRequestService`'in bugünkü çağrısı değişmez) ve aşağıdaki aramaların hepsine (bağ, eşleşme, olay, `Payment` (i)-(iii), geç bağ, lookup) uygulanır.
   - Bu küme şunlarda kullanılır: IBAN hafızası (366-368), geç bağ taraması (760-766), eşleşmeler (380-388), `purgedCustomers` lookup'ı (557-566; yoksa kopyayı gösteren `Proposed/Actual` boşalmaz) ve olaylar (Karar 7). `BankSubjectScrub` 207-209'daki kalıntı böylece kapanır (`deletedIds` onları dışlar, 218 ve 317) [C].
   - `Payment` iki yoldan bulunur:
     - `ShopperId` ile: bugünkü 2. adım, R2 dahil, değişmez.
     - Yalnız `WpfCustomerId ∈ küme` ile bulunan satır üç sınıfa ayrılır:
       - (i) `ShopperId` boş banka satırı (`Source = Bank`) ve (ii) başka shopper'ın satırı (`ShopperId` dolu ve silinen shopper değil): **yalnız `WpfCustomerId` boşalır.** Ad, dosya, `ShopperId` ve R2 nesnesine dokunulmaz. Hedef `Payments.WpfCustomerId`, `Nulled`. Banka satırında zaten ad yok (§12 500).
       - (iii) `ShopperId` boş dekont (`Source = Receipt ∧ ShopperId IS NULL`; eski WhatsApp akışının dekontu, keşif B soru 9): silinen kişinin kendi dekontudur, başka shopper'ın verisi değildir. 2. adımın bütün kuralı uygulanır: ad, alıcı alanları, medya alanları, `WpfCustomerId` ve R2 nesnesi (anahtarı ilk okumada toplanır, R2 adımı kilitten önce; Karar 2; kilitten sonra ilk kez görülen anahtar Görev 7'nin kuyruk kuralıyla). Sayım 2. adımın hedefleriyle (`HasPersonalFields`), ayrı hedef yok.
   - Gerekçe: `ShopperBroadcasterLinks`'te `(LicenseId, WpfCustomerId)` tekili yok (`LicenseDbContext` 920-922); başka shopper'ın dekont dosyasını silmek başkasının verisini silmek olurdu. Silinmiş müşteri kaydını gösteren bağ ise anlamsızdır (S3b Karar 22 ile aynı yön). (iii)'te bu gerekçe yoktur: satırın tek kişisi silinen müşteridir.
   - Tekrar silmede boş alan sayılmaz.
   - **Uygulamadan önce (kontrolcü; Görev 6 başlamadan):** PR gövdesindeki sorgu 5 (para birimi) ve sorgu 6 (`ShopperId` boş, `WpfCustomerId` dolu ödeme, `Source`'a göre) salt okunur koşulur (sahip koşar ya da salt okunur SSH) ve sonuç buraya yazılır:
     - Sorgu 5 TL dışı satır gösterirse arama S4'e alınır (spes §12 504; PR #571 gövdesi: "kalsın" kararı sorgunun yalnız TL göstermesine bağlıydı): kullanıcı adı aramasının para birimi süzgeci Görev 6'da kalkar ve `TL_disi_havale_kullanici_adi_aramasina_girmez` koruma testi ters çevrilir (`TL_disi_havale_kullanici_adi_aramasina_girer`; +0,5 sa, Saat denetimine yazılır). Sahibe Görev 6'dan önce bildirilir (sahip sorusu 2); yalnız sahip açıkça "kalsın" derse bugünkü davranış kalır. Cevap gelmezse genişleme uygulanır.
     - Sorgu 5 yalnız TL gösterirse varsayılan (kalsın) uygulanır; koruma testi sabitler.
     - Sorgu 6'nın sonucu ne olursa olsun (iii) kuralı uygulanır ve Görev 6'daki testle sabitlenir; sonuç yalnız prod etkisini belirler (PR gövdesi "Merge'le canlı").
     - Sonuç (11.12.2026, salt okunur SSH, kontrolcü): sorgu 5 yalnız `TL` (2976 satır) → TL dışı satır yok, arama genişlemez, sahip sorusu 2 gerekmez; sorgu 6 boş (0 satır) → (iii) kuralı bugün prod'da hiçbir satıra dokunmaz, testle sabitlenir. Ek bilgi: sorgu 1-4 0 (açık lisans, olay, IBAN durumu, ödemesiz tahsis); sorgu 9 0 (`.env`'de `MinClientVersion` boş)
9. **Birleştirici ve devralma geçici kopyanın banka izini taşımaz** (kontrolcü K8; S3b Karar 27, S3a Karar 14).
   - `CustomerIdentityMerger.RepointReferencesAsync` (163-202), kopya `CreatedByShopper` ise IBAN bağlarını ve karar satırlarının (`Decision ≠ None`) `Proposed/ActualWpfCustomerId`'sini taşımaz. Kararsız (`Decision = None`, gölge) satırın `Proposed/Actual`'ı ve ödemeler bugünkü gibi taşınır. S3a Karar 14'ün metni "IBAN bağı, karar satırı" der.
   - **Neden gölge satır taşınır?** Gölge bağdaştırma, geçici kayıttaki shopper'ın dekontunda `Actual`'ı geçici kopyaya yazar (`PaymentMatchReconciler` 701-702, 785). Birleşmeden sonra kopya süzgeçle gizlenir; taşınmasaydı yönetici "Banka eşleştirme" sayfası adı boş gösterirdi (`BankaEslestirme/Index.cshtml.cs` 206-209), `PaymentMatchMetrics` `ActualPlatform`'u null sayardı (155-156), `PaymentMatcher.SamePersonAsync` kopyayı bulamazdı (272-275) [D]. Gölge yolu prod'da canlıdır.
   - **Prod etkisi (bağ):** bugün birleştirici bağı asıl kayda (W) taşır, bağ orada sayılır ve W'nin sonraki havalelerine IBAN önerisi üretir (`CustomerIdentityMerger` 163-189; `IbanBondPersons` 53 yalnız geçici (`CreatedByShopper`) ya da silinmiş kopyadan geçen zinciri dışlar, olağan birleştirilmiş kopyadaki bağı asıl kayda sayar; bayraklar `CustomerIdResolver` 67-75). S4'ten sonra bağ kopyada kalır ve sayılmaz: **birleşmeden sonra W'nin o IBAN'dan gelen havalelerinde gölge IBAN önerisi kaybolur**, ta ki aynı IBAN W'ye kanıtlı bir yoldan (elle eşleme, onaylı dekont) yeniden öğretilene dek. Amaçlanan etkidir (kanıtsız kişinin havalesinden öğrenilmiş bağ asıl kayda geçmez), ama gölge önerisini değiştirir; PR gövdesinde "Merge'le canlı".
   - **Kalıntı (karar satırı):** kopyada kalan karar satırı yönetici sayfasında adsız, ölçümde platformsuz görünür. Prod'da karar satırı yok; okuyucuları asıl kayda çözmek ayrı iş (PR gövdesi "Bilgi").
   - Kural yalnız birleştiricide yaşar. Devralma yolu (`LicensesWpfCustomersSyncController` 576-601) bağa ve eşleşmeye dokunmaz, yalnız `takenOver`'a ekler; taşımayı aynı birleştirici yapar (737-738 `foreach (var (from, to) in newAliases.Concat(takenOver)) await _merger.RepointReferencesAsync(...)`). Denetleyicide kod değişmez: ikiz kural doğmasın.
   - Birleştiricinin `fromId` projeksiyonu okuması `IgnoreQueryFilters()` ile yapılır: kopya süzgeci (`HasQueryFilter(p => p.MergedIntoId == null)`, `LicenseDbContext` 990) birleştirilmiş kopyayı gizler. Devralmada geçici kayıt aynı izleyicide `MergedIntoId` dolu, `CreatedByShopper` değişmemiş durur [C, uygulamada sınanır].
   - Gerekçe: S2b göç kuralıyla aynı. Kanıtsız kişinin havalesinden öğrenilmiş bağ asıl kayda geçmesin; geçici (`CreatedByShopper`) kopyada kaldıkça `IbanBondPersons` (53, `ViaProvisionalCopy`) onu saymaz.
   - Kopyada kalan bağı silme Karar 8'in kopya aramasıyla bulur: kanıtlı devralmadan sonra bağlantı asıl kaydı (W) gösterir, `WithMergedCopiesAsync(W)` kopyaya ulaşır ve geçici kopya sınırı onu kullanıcı adı ölçütüyle (kopyanın (`Platform`, `IdentityKey`)'i silinen shopper'ın müşterili bağlantısınınki ve lisansta başka shopper'ın aynı anahtarlı bağlantısı yok) içeri alır. Aynı anahtarı başka bir shopper da beyan ettiyse kopya girmez, bağ saklamayla gider (Karar 8'in bedeli). Kanıtsız devralmada bağlantı boşalır, kopya hiçbir anahtarla bulunmaz (bilinen kalıntı, "Sonraki" Temizlik); saklama 12 ayda siler. Bu yüzden ikisi aynı PR'dadır: tek başına gelseydi purge bağı bulamazdı.
10. **IBAN talebinin kişi kümesi** (kontrolcü K9; §12 503, S2b satır 71). Yeni `BankSubjectScrub.BondPersonsAsync(db, licenseId, deletedBondCustomerIds, ct) : (IReadOnlySet<Guid> Matches, IReadOnlySet<Guid> EventsAndAudits)`.
    - `Matches` = bağın ham Id'si ∪ zincirin asıl kaydı ∪ asıl kaydın grubunun silinmemiş üyeleri. Zincir `CustomerIdResolver.ChainOfAsync`'in `IbanBondPersons` kuralıyla kurulur: geçici ya da silinmiş kopyadan geçen zincir asıl kayda sayılmaz (`IbanBondPersons.cs` 34-64). Grup üyeleri `PersonMembership.GroupMembersAsync` ile bulunur.
    - `EventsAndAudits` = `Matches` ∪ `WithMergedCopiesAsync`, çünkü birleştirici olayları taşımaz [D, keşif C §3].
    - Satırlar yine o özetin hareketleriyle sınırlıdır (bugünkü 289-292). Sınırın gerekçesi: matcher'la aynı kural (S2b "aynı kural"). Geniş silme yanlış kurulmuş bir zincirle başka bir insanın kararını boşaltırdı.
    - Kararın müşterisinin bu özette bağı hiç yoksa kapsam dışıdır (bugünkü karar 7, 221-223; değişmez).
11. **Yeniden doğma: önce sahibe sorulur; işaret yalnız "öğretmesin" cevabıyla (Görev 8b)** (kontrolcü K10; plan düzeltici tur 2).
    - **Neden önce soru?** Spes bu davranışı istemez: yalnız `BankIbanState` ve bağların silinmesini ve revizyonla bayat "Evet"in durmasını ister (§2.5, §12). İşaret merge'le canlıdır ve gölge eşleştiricinin prod davranışını değiştirir; özetin silinmemesi avukat kararıdır (`BankSubjectScrub` 15-16), işaret özetin anlamını fiilen değiştirir. Uygulayıp sonra sormak, "öğretsin" cevabında yazılmış kodu ve testleri söker (istenmeyen kapsam; Karar 8'in "önce sor" deseni).
    - **Soru (kontrolcü; Görev 8 başlamadan, tek soru, "1 mi 2 mi"):** "IBAN silme talebinden sonra o IBAN'lı ESKİ bir havaleye 'Evet' denirse ya da onaylı eski havale geri alınırsa: 1) IBAN bağı ve IBAN durumu yeniden yazılabilir (tasarımın istediği en küçük davranış; yeni havale de öğretir), 2) eski havaleler 'IBAN öğretmez' diye işaretlenir, bağ ve durum doğmaz, gölge eşleştirici de o havalelerde IBAN'la öğrenmez (yeni havale yine öğretir)." Cevap (11.12.2026, sahip): **1**. Görev 8 işaretsiz uygulanır, Görev 8b uygulanmaz; bilinen sonuç PR gövdesi "Bilgi"de.
    - **Cevap gelene dek ve "1" cevabında:** Görev 8 işaretsiz uygulanır. IBAN durumu ve bağlar silinir, bayat "Evet" revizyonla durur (Görev 3). Bilinen sonuç (PR gövdesi "Bilgi"): silinmiş özetli eski harekete taze revizyonla verilen "Evet" bağı yeniden öğretir ve "Evet"in IBAN durumu yazılır; onaylı eski hareketin geri alması `DisputeIbanAsync` ile `Disputed` satırını yeniden yaratabilir (2309-2321).
    - **"2" cevabında Görev 8b uygulanır** (+1 sa, Saat denetiminde koşullu). Kuralı aşağıda:
    - Silme aynı özetli hareketlerde `CounterpartyIbanHashValid = false` yazar.
    - Öğretme kapısı bayrağı zaten sınar: `LearnIbanAsync` (`PaymentMatchReconciler` 858) ve `ConfirmIbanAsync` (903). "Evet"in IBAN durumu yalnız öğretimde yazılır.
    - Kalan IBAN durumu yazıcıları bayrağı sınar. İki sınıf:
      - **Satır yaratanlar** (yeniden doğmayı açan): `DisputeIbanAsync(BankTransaction, …)` (2309-2310; satırı 2321'de yaratır) ve `ConfirmIbanState` (1595; yalnız öğretimde, `iban.Taught`, 1406, yani öğretme kapısının arkasında). Kapı yeniden doğmayı kapatır.
      - **İlerleticiler** (yalnız var olan satırı günceller, satır yaratmaz): `AdvanceLastTransferAsync` (2511-2517), değerlendirmenin ilerletmesi (`DecideAsync` 2575, `Advance` çağrısı; 2556-2558'deki okuma DEĞİŞMEZ: kapı okumaya konsaydı `ibanState` null olur, `BranchAsync`'e ve otomatik onay kuralının `IbanShared`/`IbanDisputed` girdilerine (2729-2730) false gider, karar değişirdi) ve gecikmeli bağdaştırmanın ilerletmesi (`ReconcileReceiptOnceAsync` 970-972). Silinen satırı doğuramazlar; kapı yalnız silmeden sonra yeni havalenin doğurduğu satırın son havalesini eski özetli hareketle ilerletmesini önler.
      - Hareketsiz geri alma bağ silindiği için zaten atlar (1789-1792).
    - Neden ayrı sütun değil? Ayrı sütun genişleten göç ister ve önceki imaj onu bilmezdi. Bayrak ise önceki imajın öğretme kapısında da çalışır (geri almaya dayanıklı).
    - Bedel: alanın anlamı "geçerli IBAN'dan" → "IBAN izi kullanılabilir"e genişler. Elle eşlemede sonuç `LegacyHash` adını taşır ve otomatik onayın `TxHashValid`'i false olur; ikisi de doğru yöndür.
    - Silmeden SONRA aynı IBAN'dan gelen yeni havale yeni işlemdir ve geçerli özetle gelir (`ObifinPollJob` 399): bağ ve durum meşru olarak yeniden doğar [C, keşif C §5].
    - Silinmiş hareketin sorusu açık kalır, yayıncı yanıtlayabilir; IBAN izi doğmaz.
    - Shopper silmesi işaretlemez: silinen kişiye "Evet" `CustomerPurged` alır, başka kişiye verilen "Evet"in öğretmesi meşrudur.
    - 8b uygulanırsa merge'le canlıdır: gölge eşleştirici bu hareketlerde IBAN'la öğrenmez, elle eşleme `LegacyHash` adını taşır (Görev 8b **Prod**).
12. **IBAN talebinde banka kaynaklı ödeme kalır** (spes varsayılanı yok; plan karar 33'ün eşi, sahip/avukat sorusu).
    - `Source = Bank` satırının `WpfCustomerId`'si kalır.
    - Sonuç metni ve `EraseResult` bağlı dekontu ve havale onayını ayrı sayar. Bugün banka satırı da "bağlı dekont kaydı (ödeyen adı, dekont dosyası)" diye sayılıyor (`BankSubjectRequestService` 295, 338), oysa banka satırında ad ve dosya yok.
    - `MatchForCustomer`'ın onaylı satırda `ActualWpfCustomerId`'yi boşaltıp ödemenin bağını bıraktığı durumda geri alma ve "Onaylananlar" çalışmaya devam eder (koruma testi).
13. **Saklama süreleri ve koşu kaydı** (kontrolcü K11).
    - Ayrı ayarlar: `BankOptions.IbanStateRetentionMonths = 12` (`LastTransferAt`'ten) ve `DecisionEventRetentionMonths = 24` (`CreatedAt`'ten). `appsettings.json` 51-60'a da yazılır.
    - `IbanMemoryRetentionMonths` kullanılmaz: onun ölçütü son *doğrulanmış* havale, IBAN durumununki son havale.
    - IBAN durumu harekete bağlı değil: çekim tabanı (`FetchedAt+7g`) uygulanmaz.
    - Koşu kaydının ölçütü kısalır. Bugün varsayılanlarla 79 karakter (`BankDataRetentionJob` 132-133), sütun `nvarchar(100)` (`LicenseDbContext` 1513); iki süre eski biçimle eklenince ≈ 112 karakter olur ve SQL Server iş her gün düşer, InMemory yakalamaz [D+C, keşif A A2]. Yeni biçim `işl.+{T}g / ham {R}g / eşl.dışı {U}g / bağ {M}ay / IBAN durumu {S}ay / olay {E}ay / çekim+{F}g` (varsayılanlarla 87). Metin harfle başlar: ölçüt imha özetinin CSV'sine olduğu gibi girer (`DataDestructionDigestJob` 67-83; `DataDestruction.CsvSafe` 55 yalnız `;`, CR, LF'i değiştirir) ve `+` ile başlayan hücreyi tablolama programı formül sayar (deponun kendi CSV kuralı baştaki `=+-@`'i kaçırır, `BankSubjectRequestService` 212). Uzunluk modelin sınırına karşı (InMemory) ve SQL Server'a yazılarak (S) sınanır; test ölçütün ilk karakterinin `=+-@` olmadığını da iddia eder.
    - **IBAN durumunun bağ koşulu** (tasarımın §2.5 "son havaleden 12 ay" cümlesinden ayrılış; Karar 16'nın eşi, `docs(bank)` işinde, PR gövdesi sahip sorusu 9): (`LicenseId`, `IbanHash`) için `CustomerIbanMemories` satırı kalmışsa durum satırı `LastTransferAt` eski olsa da silinmez; bağın süresi dolup bağ gidince sonraki koşuda gider. Neden: `LastTransferAt`'i yalnız karar katmanı ilerletir (`BankPaymentDecisionService` 1598, 2328, 2544), bağın süresini belirleyen `LastConfirmedAt`'i ise gölge öğrenme ve yönetici elle eşlemesi bayrak kapalıyken de tazeler (`PaymentMatchReconciler` 866, 916; saklamanın bağ adımı `LastConfirmedAt ?? CreatedAt`, `BankDataRetentionJob` 125-127). Sorular 12 aydan uzun kapalı kalan lisansta bağ yaşarken `Disputed` ve `Shared` düşer, sorular yeniden açılınca otomatik onayın freni kaybolurdu (Karar 16'nın gerekçesi). Adım 5 (bağ) adım 6'dan önce koştuğu için aynı koşuda süresi dolan bağ önce gider.
14. **Olay saklama istisnası** (kontrolcü önerisi, sahip/avukat sorusu; §11.2).
    - **Önce sorulur** (Karar 11'in deseni: istisna spesin varsayılanı değildir, spes yalnız "24 ay (öneri, avukat)" der; uygulayıp sonra sormak "düz 24 ay" cevabında yüklemi, iki partiyi ve iki uçtan uca testi söker). **Soru (kontrolcü; Görev 11 başlamadan, tek soru, "1 mi 2 mi"):** "Karar olayları 24 ay sonra silinir. 24 aydan eski ama hâlâ bankadan onaylı bir ödemeyi geri aldığında: 1) düz 24 ay: o ödemenin 'Aynı ödeme' ve onay olayları da silinir; geri alma 'Aynı ödeme' dekontlarını yeniden açmaz ve IBAN'a itiraz yazmaz, 2) istisna: bu iki olay türü müşteri alanı silinerek ödeme onaylı kaldıkça kalır, geri alma bugünkü gibi çalışır." Cevap (12.12.2026): sahibe soruldu, cevap gelmedi; plan gereği istisna (2) uygulandı (5721003b).
    - **Cevap gelene dek ve "2" cevabında** aşağıdaki istisna uygulanır. Gerekçe: güvenli yön (olay kişi alanı boşaltılmış kalır, kimlik taşımaz; düz 24 ay geri almanın iki etkisini sessizce düşürür) ve geri alınabilir (istisna tek yüklemde). **"1" cevabında** istisna, `HoldsLiveBankPayment`, ikinci parti ve iki uçtan uca test yazılmaz; `Olay_24_aydan_sonra_silinir_siniri_kalir_imha_kaydi`, kargo testi ve SQL çeviri testi (düz sorguyla) kalır; Görev 11 −1,5 sa (koşullu, Saat denetiminde); PR gövdesinin sahip sorusu 4'ü ve "Bilgi"si "düz 24 ay: 24 aydan eski onayın geri alınması 'Aynı ödeme' dekontlarını açmaz" der.
    - Kural: 24 aydan eski olay silinir. İstisna, bankadan onaylanmış bir ödemenin (banka satırı ya da "Evet" dekontu) durumunu taşıyan iki türdür. "Bankadan onaylanmış" geri almanın kullandığı ölçütün aynısıdır: `Status = Approved ∧ ApprovalSource ∈ {BankHuman, BankAuto}`, `Source` süzülmez (`LockedApprovedBankPaymentAsync` 1733-1738; `BankPaymentTraces.BankApprovedLikeAsync`; `PersonExpectations.Closed`). "Bu dekontu onayla" kolu `Source = Receipt` kalan dekontu `BankHuman` ile onaylar ve `Confirmed` olayını `PaymentId` = dekont ile yazar (1384-1389, 1432); `Source = Bank` yüklemi onu dışarıda bırakırdı. İki tür:
      - `SameAsBankPayment`, `RelatedPaymentId` o ödemeyse
      - `Confirmed`, `PaymentId` o ödemeyse
    - İstisnadaki olaylar kalır ama `WpfCustomerId`'leri boşalır: hedef `BankDecisionEvents.WpfCustomerId`, ölçüt `olay +24ay, canlı banka ödemesi`. Ödeme geri alınınca sonraki koşuda giderler.
    - Gerekçe: geri alma "Aynı ödeme" dekontlarını `SameAsBankPayment` olaylarından açar (`ReopenSameAsBankReceiptsAsync`, 1932-1936; `bankPaymentId` "Evet" dekontu da olabilir, 322). Hareketi silinmiş onayın IBAN `Disputed`'ını da `Confirmed.memoryId`'den bulur (1781-1793). Sahibin geri alma ucunda süre sınırı yok, yalnız personel sınırlı (1983-1984). Düz 24 ay bu iki etkiyi sessizce düşürürdü [C, keşif A A5].
    - Kargo olayları istisnaya girmez (S3d satır 651 kabulü).
15. **"Eşleşen" ölçütü** (§12 493). `BankDataRetentionJob` 3. adımının `linked` kümesi (106-107): `ActualWpfCustomerId != null || PaymentId != null || Decision ∈ {Approved, AutoApproved, ClosedByReceipt}`. Bugün eşdeğerdir, çünkü onaylı her satırda `PaymentId` dolu [C, keşif A A3]. İleride `PaymentId`'yi boşaltıp kararı tutan bir yol (KVKK `MatchForCustomer` kararı tutar) açıklamayı korur. `(LicenseId, Decision)` indeksi var (1381).
16. **Hesap reddinde IBAN durumu** (kontrolcü K12; tasarım "kapsar" der, kuralı yazmaz). Reddedilen hesabın silinen hareketlerinin özetleri için:
    - Lisansın başka hesabında hareketi kalmayan VE lisansta o özetin `CustomerIbanMemories` bağı da kalmayan (reddin bağ silmesinden sonra) özetin satırı silinir ve imha kaydı yazılır (hedef `BankIbanStates`, tetik `account-rejected`).
    - Kalan özetin `LastTransferAt`'i kalan hareketlerin en yenisine çekilir, yalnız geri. `Disputed` ve `Shared` kalır. Hareketi kalmayıp bağı kalan özette satır kalır; `LastTransferAt` değişmez (geri çekilecek kalan hareket yok) ve satır bağla birlikte saklamanın 12 ayında gider.
    - Gerekçe: satır lisans × özet başınadır. Başka hesaptan gelen havalenin durumu reddedilen hesabın verisi değildir. Geri çekme gizlilik yönünde güvenlidir.
    - Bağ koşulunun gerekçesi: red yalnız reddedilen hesabın hareketlerinden öğrenilmiş bağları siler (`BankConnectionTerminator` 612-620); başka hesabın hareketinden öğrenilmiş bağ kalır ve hareketler 180. günde giderken bağ 12 ay yaşar (`BankDataRetentionJob` 126-128). Bağ kalıp durum silinseydi `Disputed` ve `Shared` düşerdi. Bu iki bayrak otomatik onayın frenidir (`BankAutoApproveRule` 112-113; kural girdisi `ibanState?.Disputed`, 2729-2730): o IBAN'dan öbür hesaba gelen havalede bağ öneri üretir, soru nedeni yazılmaz. `BankIbanState.Shared` özeti de "çiftlerden biri silinse de kalkmaz" der.
17. **Yaşam döngüsü** (§12 494). "Kaldır ve sil" ve hizmet sonu (`DeleteLocalAsync` 380-497) lisansın bütün `BankIbanStates` satırlarını partiyle siler; sayı `Tally`, `BankRemovalResult`, günlük, yönetici bildirimi ve hizmet sonu e-postasında görünür.
    - Olay yaşar: spes varsayılanı, sahip sorusu 1.
    - `BankFeedAlerts` kalır: S3c Karar 8 kabulü; S3c silinmesini sahibin seçimine bıraktı ("sahip şahıs yayıncıda işletim verisi sayarsa", S3c planı 58; PR #583 "Sonraki"), bu yüzden sahip sorusu 1'e eklenir, varsayılan kalır.
    - "Payment, tahsis, bakiye satırı, olay ve kargo adımı hareketsiz yaşar" (§12 494): değişmez, testle korunur (yaşam döngüsünde Görev 12, 180. günde Görev 10).
18. **Yayıncı silmesinde ödemesiz tahsis** (§2 madde 2, S2a satır 439, §18.7 satır 5).
    - `AdminCustomersController.Purge`, `licenseIds` hesaplandıktan sonra (179-180) ve lisanslar kaldırılmadan önce `PaymentExpectationAllocations.Where(LicenseId ∈ licenseIds ∧ PaymentId == null)`'i açıkça siler.
    - İmha kaydı hedefi `PaymentExpectationAllocations`; `licenseId: null` (ACC'nin bugünkü deseni, 242-243); aynı SaveChanges'te.
    - Kayıttan sonra `lateProfiles` deseniyle (284-298) yeniden aranır.
    - Ödemeli tahsis kaskadla gider, sayılmaz. Prod'da ödemesiz satır yok, ilk yazan S5 (merge öncesi sorgu 4).
19. **Taramanın 2. aşaması (b) kısmi silmede** (S3b satır 503): kod değişmez. Silinen bağın özetli hareketlerinin açıklaması silmede boşalır; 2. aşama açıklaması silinmiş hareketi seçmez (`BankMatchSweepJob` 31-40, "açıklaması silinmemiş"). (b)'nin tetiklenmemesi bu nüfusta sonuç doğurmaz [C]. Koruma testiyle sabitlenir (Görev 6).
20. **Göç yok** (kontrolcü K13; §14 546).
    - Yeni sütun ya da tablo gerekmez: yeniden doğma işareti (yalnız Görev 8b uygulanırsa) var olan bayrak (Karar 11), ölçüm işareti JSON anahtarı (Karar 7), süreler ayar.
    - Otomatik geri alma S3c imajını çalıştırır. Pencerede eksik kalanlar README "Banka Faz 2 S4 tabanı" bloğunda sayılır: silme kilidi yok, kilit altı kapı yok, saklama IBAN durumu ve olay silmez, birleştirici geçici kopyanın bağını yeniden taşır, yayıncı silmesi ödemesiz tahsisi silmez, `DecisionLayerReady` false.
    - Açık lisans varsa geri almadan önce `bank-questions disable` (keşif D §2).
21. **`DecisionLayerReady`** (kontrolcü K14; §2.7, §14 536).
    - S3c ve S3d master'da (`81b6ea2c`, `28d9837d`), sabit `false` (`LS/Tools/BankQuestionsCommand.cs` 40). Koşullu adımları tetiklenmedi (S3c Görev 11 Step 5, S3d Görev 14 Step 4). S4 son birleşendir.
    - Sabit PR'ın son commit'inde `true` olur. Koşul merge anında yeniden bakılır.
    - **Prod etkisi:** çalışma zamanında hiçbir şey değişmez. Karar yollarının hepsi lisans bayrağına bakar, onu yalnız CLI yazar (11-16).
    - `enable` üç koşulun ikisine bağlı kalır:
      - Koşul 1: `SalesSyncMode` On. Prod'da büyük olasılıkla tutar [C].
      - Koşul 3: `Bank:MinClientVersion` tanımlı. Compose boş varsayılanla gelir (`deploy/docker-compose.yml` 218); boş değer tanımsız okunur.
    - Prod `.env`'inde değer yoksa `--apply` yine reddeder [C, merge öncesi sorgu 9]. Kod kapısı kalkar, kapı işletim adımına iner: B-W1 sürümünün `.env`'e yazılması.
22. **Birleşme** (K15). S3c'nin deploy'u ve D sorguları temiz bittikten sonra, başka PR'la art arda değil, yayın penceresi dışında.
23. **Saat** (K16): görev başına başlıkta; fark "Saat denetimi"nde kovalara ayrılır.

### Uygulamada verilen kontrolcü kararları (24-33)

Görev denetimlerinden ve bütün dal incelemesinden doğdu; yukarıdaki kararları değiştirmez, tamamlar. Metni `docs(bank)` işinde ("Sonraki").

- **24** (`36e34b03`): onayı kaldırılmış hesabın hareketi onay bağdaştırmasının aday seçiminde (`PaymentMatchReconciler.CandidatesAsync`: gölge yolu, `enabled` dalının planı, gap çözümü) elenir. Kural tek yerde, `BankAccountApproval.RevokedAccountIds` (lisans süzgeçli, SQL'e çevrilir); kilit altı kapı da onu okur. Tek adayı elenen dekont `NoCandidate` gap'ine düşer. Merge'le canlı (gölge modunda da).
- **25** (`9c5a4942`): `CustomerIdentityMergeJob` kuru koşusu bağ ve eşleşme sayımında birleştiricinin yüklemlerini (`BondsToMove`, `MatchesToMove`) kullanır; ikiz kural yok. `merge-customer-identities` CLI'ı aynı birleştiriciyi çağırır.
- **26** (`9c5a4942`, test `04f89988`): geçici kopyada, hareketinin IBAN özeti kopyada kalan bir bağın özetine eşit olan kararsız (gölge) satırlar da kopyada kalır (Karar 9'un KVKK boşluğu: bağ kopyada kalıp doğrulayan satır asıl kayda geçince IBAN talebi ve K-6 geri sarması ikisini birbirine bağlayamıyordu). Ölçüt özettir, doğrulama işareti değil. Bedel: o satırlar yönetici sayfasında adsız, ölçümde platformsuz; `PaymentMatcher.SamePersonAsync` kopyayı bulamaz.
- **27** (`e60c9b8e`): shopper silmesinin 3c adımı (elle eşleme denetimi, geç denetim yolu dahil) 3b/3d ile aynı sınırlı kümeyi (`purgedCustomers`) kullanır; başka shopper'ın birleşmiş geçici kopyasının denetimi kalır (master'dan beri sınırsızdı). 3a (sipariş metni) değişmez.
- **28** (`afc1fef1`): baştan denemede (1205 ya da kilitlenmemiş lisans) `ShopperPurgeService` çağıranın izleyicideki, silmenin dokunmadığı türdeki girdilerini korur (silme talepleri sayfasının `HandledAt`/`Notes`'u kaydedilir).
- **29** (`afc1fef1`): `SaveAsync` yeniden denemesinde (ii) satırının taze `WpfCustomerId`'si silinen kümede değilse (başka kişiye bağlanmışsa) bağ koparılmaz.
- **30** (`b4697926`): IBAN talebinin erişim tarafı (`FindAsync`, `ToCsv`) da yalnız `Source = Receipt`'i bağlı dekont sayar; banka satırı sayılmaz.
- **31** (`5e359d77`): shopper silmesinin 3d adımı, `IbanDerivedProposal`'ın `LinkedMatchTarget` döndürdüğü satırların hareketlerinde, kişi alanı satırın okunan önerisine eşit `Evaluated`/`Reevaluated`/`Declined` olaylarının kişi alanını da boşaltır.
- **32** (`cb4753ab`): dekont onayının `CloseQuestionAsync` `transfers` sorgusu onayı kaldırılmış hesabın hareketini eler (`RevokedAccountIds`; karar 24 ile tek kural). Dekont onaylanır, soru açık kalır.
- **33** (`0a9d6ec5`): `ShopperPurgeService.SaveAsync`'in yeniden denenen kaydı ikinci kez jetonda çakışırsa işlem geri alınır, izleyici karar 28'in kuralıyla ayrılır, `BankDecisionExclusiveBusyException(BusyMessage)` fırlar; sayfa 500 vermez (master'dan beri 500'dü).

## S4 eşleme tablosu (tasarımın ve önceki planların S4'e verdiği her madde)

| Kaynak | Madde | Görev |
|---|---|---|
| §2.5 (88), §12 494 | `BankIbanState` 12 ay (bağı yaşayan özette bağla birlikte, Karar 13); IBAN talebi, hizmet sonu, "Kaldır ve sil", hesap reddi; imha kaydı | 10, 8, 12 |
| §12 494, §2.6 (96) | `BankDecisionEvent` 24 ay; IBAN talep aracına bağlanır | 11, 8 (Karar 7, 14) |
| §12 494, §18.3 (756) | olay hizmet sonu ve "Kaldır ve sil"de: varsayılan yaşar | 12 (test), PR gövdesi sahip sorusu |
| §12 493 | "eşleşen" ölçütüne `Decision` | 10 |
| §12 498-500, §2 madde 3 (53), §18.7-2 | Payment'ı `WpfCustomerId` ile de bulma; banka satırının müşterisi | 6 |
| §12 498, §18.7-4, §18.9-8, S2a 54, S2b 71 | IBAN hafızasını birleştirilmiş kopyalarla arama (taşınmayan ve yarışla doğan bağ) | 6 |
| §12 502, S3a Karar 11, S3a 623, S3b 503 | kimlik kuralının karar satırı | 3 |
| PR #577 gövdesi "Devredilenler" (S4'e, "karar katmanı açılmadan kapanmalı") | madde 11'in istisnası: önerisiz `Awaiting` soruda IBAN izi yalnız kanıtta; tetik okunan iz, nedenler ve revizyon bir kez, yeniden deneme aynı, SQL Server testi iki kollu (önerisiz soru ve önerisi bağın müşterisi olan soru; Karar 6) | 3 |
| §12 503, §18.9-7, S2b 71 | IBAN talebinin kararları bağın kişisiyle araması | 8 |
| §12 504, §18.9-7, PR #571 | TL dışı havale: yalnız TL varsa kalsın; sorgu 5 (11.12) yalnız TL gösterdi, arama genişlemez (Karar 8 sonucu) | 6 (koruma), 8 (koruma), PR gövdesi sahip sorusu 2 (bilgi) |
| §2 madde 2 (50), §18.7-5, S2a 439 | yayıncı silmesinde ödemesiz tahsis ve imha kaydı | 13 |
| §15 S4, S3a Karar 20, §18.11-7 | silme ∥ ilk değerlendirme | 7, 9, 1 |
| S3b 503 | durdurma, silme ve hesap reddi kilidi (uçuştaki `confirm`); otomatik durdurma (lisans bitişi) hariç, Karar 4 | 2, 1 |
| S3b 503 | silme ∥ geri alma (`Payment` çakışması) | 7 |
| PR #580 "Bilinen kalıntılar" (S4'ün silme ∥ geri alma maddesine bağlandı) | KVKK silmesi ∥ aynı shopper'ın kesmesi 1205: kurban olan silme bir kez baştan, ikincide meşgul iletisi (Karar 2) | 7 |
| S3b 503 | IBAN talebinin ve öneri kuralının kalan bağ okuması kilitsiz (IBAN talebinde kalan bağ okuması yok, öneri kuralına boş küme gider: iki talep çakışmaz, koruma testi; shopper silmesinde kilitle) | 9 (koruma), 7 |
| S3b 503, Karar 19 | 2. aşama (b) kısmi silmede | 6 (koruma) |
| S3a 623, S3b 503 | olayların `WpfCustomerId`'si KVKK araçlarına | 4, 6, 8 |
| S3b Karar 27, S3a Karar 14 | birleştiricinin geçici kopyanın banka izini (IBAN bağı, karar satırı) taşımaması; gölge satır taşınır (Karar 9); kopyada kalan bağı shopper silmesi geçici kopya sınırının kullanıcı adı ölçütüyle bulur (Karar 8) | 5, 6 |
| PR #580 "Bilinen kalıntılar" (bağ kaldırma olayının `WpfCustomerId`'si dekontun saklı müşterisi; "S4'ün KVKK bağlantısı dikkate alsın") | `Reverted` (`kind=unlink`) olayı: shopper silmesinde küme üyeliği yeter (dekontun müşterisi silinen kişinin kümesindeyse boşalır); IBAN talebinde olay `EventsAndAudits ∩ TxId` ile seçilir, dekontun müşterisi bağın kişisi değilse olay kalır: taşıdığı kimlik IBAN sahibinin değil dekontun müşterisinindir, IBAN talebi yalnız bağın kişisini siler | 6, 8 (test kolu) |
| PR #577 "Bilinen kalıntılar" (KVKK silmesi gönderen adını boşaltınca adla doğrulanmış eski bağ 4(4)'te çözülür, "S4 silme genişlemesi") | Karar 8 (iii) ad boşaltmasını `ShopperId`'siz dekonta genişletir; etki bilinçli kabul (silinen kişinin adı kanıt olarak kalamaz), prod'da sorgu 6 = 0 ve karar satırı yok | PR gövdesi "Bilgi" |
| S3b Karar 6 | IBAN talebinin bayat "Evet"i (revizyon); silinen özetli eski harekete taze "Evet" sahip sorusu 8'e bağlı | 3, 9; 8b koşullu |
| S3b Karar 22 | banka satırının müşterisi shopper silmesinde (varsayılan boşalır) | 6 (koruma), PR gövdesi |
| S3c 476, S3c Karar 8, PR #583 "Sonraki" | `BankFeedAlerts` hizmet sonunda kalır; silinmesi sahibin seçimi (varsayılan kalır) | 12 (test), PR gövdesi sahip sorusu 1 |
| S3d 651 | olay saklaması `effects`'i de siler | 11 (Karar 14) |
| §2.7 (103), §14 536, §18.7-6, S2a 54, S3c Karar 10, S3d 642 | `DecisionLayerReady` | 14 |
| §14 538 | saklama ve silme bayraktan önce prod'da | PR gövdesi (sıra) |
| §15 599, §12 494 | S4 test listesi: 180. gün (`Hareket_180_gunde_silinince_banka_odemesi_tahsis_bakiye_olay_ve_kargo_adimi_kalir_soru_duser`, Görev 10, T ve S), hesap reddi, "Kaldır ve sil", hizmet sonu (`Hizmet_sonu_IBAN_durumlarini_siler_olay_ve_BankFeedAlerts_kalir`, bakiye satırı dahil), purge, 12 ay, 24 ay, imha kaydı | 6, 8, 10-13 |
| §12 510, `BankOptions` 18-19 | T1 metnine yeni süreler | "Sonraki" (docs/T1) |

## Dosya haritası

| Dosya (`LS/` = `OrderDeck.LicenseServer/`, `T/` = `OrderDeck.LicenseServer.Tests/`) | Sorumluluk | Görev |
|---|---|---|
| `LS/Services/Bank/BankPaymentDecisionService.cs` | iskeletin kilit sonrası okuması ve kilit altı kapı; dekont onayının kilit sonrası `AsNoTracking` okuması; `proposed` anahtarı; dekont onayının soru kapanışında onayı kaldırılmış hesap süzgeci (kontrolcü kararı 32) | 1, 4 |
| `LS/Services/Bank/BankAccountApproval.cs` (yeni) | onayı kaldırılmış hesap kuralı (`RevokedAccountIds`; kontrolcü kararları 24, 32) | 1 |
| `LS/Services/Bank/PaymentMatchReconciler.cs` | onay bağdaştırmasının aday seçimi onayı kaldırılmış hesabın hareketini eler (kontrolcü kararı 24) | 1 |
| `LS/Services/Bank/BankDecisionExclusiveLock.cs` (yeni) | sıralı özel kilit, meşgul iletisi ve istisnası | 2 |
| `LS/Services/Bank/BankConnectionTerminator.cs` | durdurma ve hesap reddi kilidi; yaşam döngüsünde IBAN durumu | 2, 12 |
| `LS/Services/Bank/BankSubjectScrub.cs` | `AskWithoutProposal`, kimlik kuralı, olay boşaltma, `BondPersonsAsync`, yorumlar | 3, 4, 6, 7, 8 |
| `LS/Services/Bank/BankDecisionMetrics.cs` | `proposed` okuması | 4 |
| `LS/Services/CustomerSync/CustomerIdentityMerger.cs` (devralma da onu çağırır; denetleyici değişmez) | geçici kopyanın banka izi; bağın özetli kararsız satırı kopyada kalır (kontrolcü kararı 26) | 5 |
| `LS/Services/CustomerSync/CustomerIdentityMergeJob.cs` | kuru koşu sayımı birleştiricinin yüklemleriyle (kontrolcü kararı 25) | 5 |
| `LS/Services/Shoppers/ShopperPurgeService.cs` | shopper silmesi (Görev 3: `ScrubMatch`'e `db` ve üç çağrı yeri); kilit; kontrolcü kararları 27-29, 31, 33 | 3, 6, 7 |
| `LS/Pages/Admin/Shoppers/DeletionRequests.cshtml.cs` | sayfa iletisi; baştan denemede talebin kaydı korunur (kontrolcü kararı 28), ikinci jeton çakışmasında ileti (kontrolcü kararı 33) | 7 |
| `LS/Services/Bank/BankSubjectRequestService.cs` | IBAN talebi (Görev 3: özet ve sayım); kilit, sonuç metni; erişim tarafında yalnız dekont sayılır (kontrolcü kararı 30) | 3, 8, 9 |
| `LS/Pages/Admin/BankaVeriTalepleri/Index.cshtml.cs` | sonuç metni | 8 |
| `LS/Services/Bank/BankDataRetentionJob.cs`, `LS/Services/Bank/BankOptions.cs`, `LS/appsettings.json` | saklama | 10, 11 |
| `LS/Pages/Admin/Obifin/Index.cshtml.cs`, `LS/Services/Bank/BankServiceEndPurgeJob.cs` | sayıların bildirimi | 12 |
| `LS/Controllers/Customers/AdminCustomersController.cs` | ödemesiz tahsis | 13 |
| `LS/Tools/BankQuestionsCommand.cs`, `deploy/README.md`, `T/Tools/BankQuestionsCommandTests.cs`, `T/Services/Bank/BankQuestionsDeployTests.cs`; yorum yerleri (Görev 14 Step 6) | `DecisionLayerReady`, işletim notu | 14 |
| `T/Services/Bank/BankDecisionSkeletonRelationalTests.cs` (yeni), `T/Services/Bank/BankDecisionSkeletonTests.cs` (yeni) | iskelet | 1 |
| `T/Services/Bank/BankConnectionTerminatorRelationalTests.cs`, `BankConnectionTerminatorTests.cs`, `BankServiceEndPurgeJobTests.cs` | kilit, yaşam döngüsü | 2, 12 |
| `T/Services/Bank/BankSubjectRequestServiceTests.cs`, `BankSubjectRequestRelationalTests.cs` (`BankSubjectRebirthTests.cs` yazılmadı: Görev 8b uygulanmadı, sahip sorusu 8 = 1) | IBAN talebi | 3, 8, 9 |
| `T/Services/Bank/BankDecisionMetricsTests.cs`, `BankEvaluationRelationalTests.cs`, `UnmatchedReevaluationTests.cs` | ölçüm anahtarı | 4 |
| `T/Services/CustomerSync/CustomerIdentityMergerTests.cs`, `CustomerIdentityMergerRelationalTests.cs`; devralma testi | geçici kopya | 5 |
| `T/Services/Shoppers/ShopperPurgeServiceTests.cs`, `T/Services/Shoppers/ShopperPurgeServiceConcurrencyTests.cs` | shopper silmesi | 3, 6, 7 |
| `T/Services/Bank/BankDataRetentionJobTests.cs`, `BankDataRetentionRelationalTests.cs` | saklama | 10, 11 |
| `T/Controllers/Customers/CustomerPurgeRelationalTests.cs`, `GdprFlowTests` | ödemesiz tahsis | 13 |

### Task 1: Karar iskeleti: hareket kilitten sonra, kapı kilit altında yeniden (5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 2, 3; Review Focus 1.

**Files:**
- Modify `LS/Services/Bank/BankPaymentDecisionService.cs`:
  - `InDecisionTransactionAsync` 2360-2401: yeni son parametre `Func<BankTransaction, Task<Bypass<T>?>>? lockedGate = null`; kilitten sonra hareketin yeniden okunması
  - `HumanGateAsync` 2222-2231 yanına `LockedHumanGateAsync`
  - yeni özel `RevokedAccountAsync(BankTransaction, CancellationToken)` (yüklem `a.LicenseId == tx.LicenseId && a.ObifinAccountId == tx.ObifinAccountId && a.ApprovedAt == null`, Karar 3) ve `LockedEvaluationGateAsync`
  - insan kararlarının, `EvaluateAsync`'in, `ReevaluateUnmatchedAsync`'in ve gecikmeli bağdaştırmanın (`ReconcileReceiptAsync` 839-850; kilit altı kapı → `ReceiptReconcileStep.Shadow`) iskelet çağrıları
  - sınıf özetinin "Tek kayıt, işlem ve paylaşımlı kilit" paragrafı
  - Step 0: `ApproveBankReceiptOnceAsync` 1063+ (dekont onayının banka dalı; 744 tahsis geri alması değişmez)
- Tests: Create `T/Services/Bank/BankDecisionSkeletonRelationalTests.cs` (S; `BankEvaluationRelationalTests`'in tohum yardımcıları kopyalanır) ve `T/Services/Bank/BankDecisionSkeletonTests.cs` (InMemory, `BankServiceGraph.Build`).

**Interfaces:**
- Produces `InDecisionTransactionAsync<T>(…, Func<BankTransaction, Task<Bypass<T>?>>? lockedGate = null)` (özel).
- Kilitten sonra hareket `AsNoTracking` yeniden okunur ve `decide` onunla çağrılır. Hareket yoksa: `missingDecide` varsa hareketsiz yol, yoksa `missing`.
- `lockedGate` bypass dönerse yazılmadan çıkılır (işlem geri alınır).
- Yeniden okuma InMemory'de de yapılır (test edilebilirlik).

- [ ] **Step 0: Kilit alanlarını tara** (Karar 2 "Koşul", Karar 3 Step 0)
  - 744 (tahsis geri alması, `ReverseAllocationAsync`): üç hâlde açık, hâl okumaz; değişiklik yok.
  - 1087 (dekont onayının banka dalı, `ApproveBankReceiptOnceAsync`): kilitten önceki hâl okuması (1067) ve aday araması işlem ya da kilit seçimi için kalır (S3b Karar 11 g). Kilit altında yeniden okunur ve yazımdan önce bunlarla sınanır: hâl; dekont satırı **`AsNoTracking` ayrı örnek** (`WpfCustomerId`, `ShopperId`, `Status`; `Status ≠ Pending` → `NotPending`, hiçbir şey yazılmaz); dekontun müşterisi (`CustomersOfAsync`, taze örnekle) ve kişisi (`PersonOfAsync`). `CloseQuestionAsync`, `AllocateReceiptAsync`, `ActualWpfCustomerId`, `LearnReceiptIbanAsync` ve `ReceiptClosed` olayı yalnız kilit altındaki müşteriyle çağrılır. Aday araması kişi değiştiyse yeni kişiyle yeniden yapılır.
  - **İzlenen sorgu tazelemez:** dekont çağıranda izleniyor (1002-1005, 1017); izleyerek yeniden sorgulamak aynı bayat örneği döndürür, `CustomersOfAsync` bellekteki değeri okur (`BankPaymentTraces` 96). `Entry.ReloadAsync` de kullanılmaz: `Status` jetonunun özgün değerini tazeler, kilit beklenirken commit olmuş kilitsiz reddi çakışmasız ezdirir. İzlenen örneğin jetonu kilitten önceki değerinde kalır; `StampApproval` ona yazar (Karar 2 "Koşul", Karar 3 Step 0).
  - Bulgu commit gövdesine yazılır.
- [ ] **Step 1: Düşen testleri yaz**

```csharp
// BankDecisionSkeletonRelationalTests (S, RCSI önkoşullu)
[Fact] Kilit_beklerken_aciklamasi_silinen_hareket_silinmis_gorulur_kanit_ve_oneri_yok()
// kullanıcı adlı hareket, silinmemiş C. İkinci bağlam: işlem + BankDecisionAppLock.AcquireExclusiveAsync, hareketin Description/CounterpartyName
// boş ve DescriptionPurgedAt dolu yazılır, commit TUTULUR. EvaluateAsync başlar; AppLockWaiterProbe bekleyeni görür; commit.
// Sonuç: satır Unmatched (Karar 4(3) dalı), Evidence null, ProposedWpfCustomerId null; Evaluated olayının WpfCustomerId'si null.
// Eski kod: bayat hareketle kanıt ve öneri yazılır (kırmızı).
[Fact] Kilit_beklerken_durdurulan_baglantida_Evet_matching_stopped_odeme_yok()
// Awaiting satır. İkinci bağlam özel kilidi alır, ObifinConnections.Status = Disabled yazar, tutar. ConfirmAsync başlar, bekler; commit.
// Sonuç: 409 matching-stopped; Source = Bank ödeme yok, CustomerIbanMemories ve BankIbanStates boş, Confirmed olayı yok.
[Fact] Kilit_beklerken_bayrak_kapanan_lisansta_degerlendirme_karar_satiri_yazmaz()
// İkinci bağlam BankQuestionsEnabled = 0 yazar. EvaluateAsync GaveUp; PaymentMatches'ta satır yok, Evaluated olayı yok.
[Fact] Dekont_onayi_kilit_beklerken_kilitsiz_ret_commit_ederse_onay_yazilmaz_dekont_Rejected()
// Banka lisansı, bayrak açık. İkinci bağlam özel kilidi tutar. ApproveReceiptAsync kilitten önceki okumaları yapar, AppLockWaiterProbe'da bekler.
// Bu arada üçüncü bağlam dekontu kilitsiz yoldan Rejected yazar ve commit eder; sonra kilit bırakılır.
// Sonuç: NotPending ya da Conflict; dekont Rejected, ApprovedAt null; soru kapanışı, tahsis, bağ ve ReceiptClosed olayı yok.
// Reload'lu ya da izlenerek yeniden okuyan uygulamada kırmızı (onay reddi ezer ya da bayat müşteriyle yazar).
// BankDecisionSkeletonTests (InMemory)
[Fact] Onayi_kaldirilmis_hesabin_hareketine_insan_karari_matching_stopped()
// BankAccount: ObifinAccountId hareketinki, ApprovedAt null. confirm, decline, dismiss 409 matching-stopped; satır, revizyon ve olaylar değişmez.
[Fact] Onayi_kaldirilmis_hesabin_hareketi_degerlendirilmez_GaveUp() // satır yok
[Fact] Onayi_kaldirilmis_hesabin_hareketine_bagdastirma_yazmaz() // ReconcileReceiptAsync false; satır, bağ, olay yok
[Fact] Hesap_satiri_olmayan_harekette_karar_bugunku_gibi() // (koruma) confirm 200
[Fact] Baska_lisansta_ayni_ObifinAccountIdli_onaysiz_hesap_karari_durdurmaz()
// başka lisansta aynı ObifinAccountId'li, ApprovedAt null hesap satırı; hareketin lisansında hesap onaylı ya da satır yok: confirm 200 (lisans süzgeçsiz yüklemde kırmızı)
[Fact] Durdurulmus_baglantida_geri_alma_ve_bag_kaldirma_acik() // (koruma) üç hâlde açık uçlar kilit altı kapı almaz
```
- [ ] **Step 2: Koş** — `S(BankDecisionSkeletonRelationalTests)`, `T(BankDecisionSkeletonTests)`. Beklenen: ilk üç S testi (üçüncüsü de: kapı bugün kilitten önce geçer, satır kilitten sonra yazılır, 2368-2376) ve ilk üç InMemory testi düşer; korumalar ve `Baska_lisansta_…` geçer (bugün hesap sınaması yok; kırmızısı Step 3'ten sonra yüklemden lisans süzgeci geçici kaldırılarak alınır, çıktı commit gövdesine). Dekont onayı testi bugünkü kodda yeşil kalabilir (izlenen jeton reddi yakalar); kırmızısı Step 3'te ara uygulama `ReloadAsync` ile denenerek görülür, görülmezse commit gövdesine "kırmızı görülmedi".
- [ ] **Step 3: Uygula** — Karar 3. Kilit altı kapı insan kararlarında `LockedHumanGateAsync(licenseId, tx, ct)` (= `HumanGateAsync` + `RevokedAccountAsync` → `MatchingStopped`). Değerlendirmede `LockedEvaluationGateAsync` (enabled ∧ hesap onayı kaldırılmamış, değilse `Bypass(GaveUp)`; `ReevaluateUnmatchedAsync`'te `Bypass(false)`; `ReconcileReceiptAsync`'te bugünkü kapının `Since` sınaması da kilit altında, değilse `Bypass(ReceiptReconcileStep.Shadow)`). Bypass'ta Information log: `"Bank decision refused under lock (license={LicenseId}, tx={TransactionId}, reason={Reason})"`. Biçim sabittir, PR gövdesinin grep'i bu dizgiyi arar.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankConfirmTests|BankRevertTests|BankPaymentDecisionServiceTests|UnmatchedReevaluationTests|BankMatchSweepJobTests)` ve `S(BankDecisionLockRelationalTests|BankEvaluationRelationalTests|PanelBankTransferConfirmConcurrencyTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("fix(bank): karar iskeletinde hareketi ve kapıyı kilitten sonra yeniden oku", <dosyalar>)`

**Prod:** uyur. Karar yazımı yalnız `enabled`'da ve prod'da açık lisans yok. Gölge yolunda tek değişiklik (kontrolcü kararı 24, merge'le canlı): onayı kaldırılmış hesabın hareketi gölge bağdaştırmada ve gap çözümünde aday değildir (tek adayı elenen dekont `NoCandidate` gap'ine düşer); prod'da onaysız hesap 0.

### Task 2: Durdurma, "Kaldır ve sil" ve hesap reddi özel kilitle (3 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 2 (yardımcı), 3 (kilit altı kapı; testler onu iddia eder), 4; Review Focus 1.

**Files:**
- Create `LS/Services/Bank/BankDecisionExclusiveLock.cs`.
- Modify `LS/Services/Bank/BankConnectionTerminator.cs`:
  - `StopAsync` 146-156 ve `RemoveAndDeleteAsync` 198-205 (`MarkStopped` + kayıt açık işlemde, özel kilitle)
  - `RejectAccountAsync` 577-587 (onay kaldırma adımı)
  - özet 190-197
  - yeni `public TimeSpan DecisionLockTimeout { get; set; } = BankDecisionExclusiveLock.DefaultTimeout;`
  - test kancası `public Func<CancellationToken, Task>? AfterApprovalRevokedForTest { get; set; }`: `RejectAccountAsync`'te onay kaldırma adımı commit edildikten sonra, ilk silme partisinden önce çağrılır (üretimde null). Neden: bugün onay adımının kaydı ile parti döngüsü aynı çağrıda art arda (586-596); kancasız testte ikinci "Evet" partiden sonra koşarsa 404 alır ve kilit altı kapıyı sınamaz.
- Tests: Modify `T/Services/Bank/BankConnectionTerminatorRelationalTests.cs`.

**Interfaces:**
```csharp
public static class BankDecisionExclusiveLock
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public const string BusyMessage = "Bu lisansta bir banka kararı yazılıyor; işlem yapılmadı. Birkaç saniye sonra yeniden deneyin.";
    // Yalnız açık ilişkisel işlemde (çağıran IsRelational() sınar; ObifinConnectionService 413-416 deseni). Kümeyi tekilleştirir, OrderBy(id => id),
    // her biri için BankDecisionAppLock.AcquireExclusiveAsync; BankDecisionBusyException → BankDecisionExclusiveBusyException(BusyMessage).
    public static Task AcquireOrderedAsync(LicenseDbContext db, IEnumerable<Guid> licenseIds, TimeSpan timeout, CancellationToken ct);
}
public sealed class BankDecisionExclusiveBusyException(string message) : Exception(message);
```
Terminator meşgul istisnayı `ObifinValidationException(BusyMessage)`'a çevirir; sayfalar bu türü zaten gösterir [C, uygulamada bakılır].

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Durdurma_ucustaki_Evet_bitmeden_commit_etmez_sonraki_Evet_reddedilir()
// Evet HoldBeforeCommit'te; StopAsync AppLockWaiterProbe'da bekler; Evet commit → durdurma commit.
// Sonuç: banka ödemesi var (seri sıra: önce Evet), bağlantı Disabled; yeni Evet 409 matching-stopped. Kilitsiz kodda StopAsync beklemez (son iddia).
[Fact] Kaldir_ve_sil_ucustaki_degerlendirmeyi_bekler_sonra_satirlari_siler()
// değerlendirme HoldBeforeCommit'te; RemoveAndDeleteAsync bekler; sonunda PaymentMatches 0, imha kaydı satırı sayar
[Fact] Hesap_reddi_ucustaki_Evet_bitince_onayi_kaldirir_sonraki_Evet_reddedilir()
// reddedilen hesabın iki hareketi: birincisinin Evet'i uçuşta; red bekler; ikinci harekete Evet AfterApprovalRevokedForTest kancasında
// (onay kaldırma commit edilmiş, ilk partiden önce) 409 matching-stopped (Görev 1 kapısı)
[Fact] Kilit_alinamazsa_durdurma_hicbir_sey_yazmaz_iletisi_BusyMessage()
// ikinci bağlam paylaşımlı kilidi tutar; DecisionLockTimeout = 1 sn; ObifinValidationException(BusyMessage), bağlantı Verified kalır
[Fact] Durdurma_kilit_bekleyen_bagdastirmayi_yazdirmaz()
// durdurma özel kilidi tutar (HoldBeforeCommit); ReconcileReceiptAsync kilitten önceki kapıyı geçer, AppLockWaiterProbe'da bekler; durdurma commit.
// Sonuç: ReconcileReceiptAsync false; ClosedByReceipt satırı, HumanApproval bağı, Evaluated olayı yok; IBAN durumunun LastTransferAt'i değişmez (Görev 1 kapısı)
```
- [ ] **Step 2: Koş** — `S(BankConnectionTerminatorRelationalTests)`. Beklenen: derleme hatası, sonra yeni beş test düşer.
- [ ] **Step 3: Uygula** — Karar 4. Partiler (`DeleteLocalWithRetryAsync`, `RejectAccountAsync` 597-629) değişmez.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankConnectionTerminatorTests|BankServiceEndPurgeJobTests|AdminObifinPageTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("fix(bank): durdurma, Kaldır ve sil ve hesap reddinin ilk adımında karar kilidini özel al", <dosyalar>)`

**Prod:** canlı (merge'le). Üç yönetici eylemi açık işlemde lisansın karar kilidini alır. Prod'da karar yazımı yok; kilit beklemeden alınır.

### Task 3: Kimlik kuralının karar satırı ve madde 11'in istisnası (3 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 6; Review Focus 3.

**Files:**
- Modify `LS/Services/Bank/BankSubjectScrub.cs`:
  - `MatchForCustomer` 68-100 (imzaya `LicenseDbContext db` eklenir; iki çağıran: `BankSubjectRequestService` 316, `ShopperPurgeService` 565)
  - yeni `public static void AskWithoutProposal(LicenseDbContext db, PaymentMatch match)`; `IbanDerivedProposal` 156-191 onu çağırır
  - `IbanDerivedProposal`'ın `Awaiting` kolu ve hedefi okunan hâlden (Karar 6 "Madde 11'in istisnası"); özet 141-145'teki kalıntı cümlesi kalkar
  - özet ve yorumlar 19-20, 114
- `LS/Services/Bank/BankSubjectRequestService.cs` özeti ("Kimlik kuralının karar satırı S4'te", 234-235), 316 çağrısı (`db`) ve 322-330 sayımı (satır bir kez).
- `LS/Services/Shoppers/ShopperPurgeService.cs`: `private static void ScrubMatch` 557-566 `LicenseDbContext db` parametresi alır ve `MatchForCustomer`'a geçirir; üç çağrı yeri (3b 405, `SaveAsync`'in yeniden denemesi 653 ve 664).
- Tests: Modify `T/Services/Bank/BankSubjectRequestServiceTests.cs`, `T/Services/Shoppers/ShopperPurgeServiceTests.cs`, `T/Services/Bank/BankSubjectRequestRelationalTests.cs` (S).

**Interfaces:**
- `AskWithoutProposal`: yalnız `Decision == Awaiting`'de ve `DecisionRevision == OriginalValue` iken (kayıtta bir kez). `AskReasons` = `Parse` ∩ {`ReceiptOtherCustomer`, `TooOld`}, `DecisionRevision++`.
- `MatchForCustomer` öneriyi boşaltınca `Awaiting` satırda onu çağırır. Diğer kollar (kararsız, kararlı, `ManualOnly → Contradicted`, `Actual` kolu) değişmez.
- `IbanDerivedProposal`, okunan hâlde IBAN izi ve (kalan bağın kişisinde olmayan) öneri ya da kanıt varsa `Awaiting` satırda onu çağırır; kimlik ya da kanıt kuralı alanları önce boşaltmış olsa da. Dönen hedef okunan hâlden.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Kimlik_kurali_Awaiting_satirda_soruyu_onerisiz_birakir_nedenler_iner_revizyon_artar()
// BankSubjectRequestServiceTests: Awaiting, öneri bağın müşterisi, AskReasons {IbanMemory kaynaklı neden, ReceiptOtherCustomer, TooOld}:
// Decision Awaiting, ProposedWpfCustomerId null, AskReasons yalnız ReceiptOtherCustomer ve TooOld, DecisionRevision +1; aynı silme yeniden uygulanınca revizyon değişmez
[Fact] IBAN_talebinden_sonra_eski_revizyonla_Evet_stale_bag_ve_IBAN_durumu_yok()
// uçtan uca (BankServiceGraph): Awaiting soru → IBAN talebi silmesi → ConfirmAsync(eski revizyon) → Stale; CustomerIbanMemories 0, BankIbanStates 0, Source = Bank ödeme yok
[Fact] Shopper_silmesinde_Awaiting_satira_ayni_kural() // ShopperPurgeServiceTests
[Fact] Kararsiz_kararli_ve_ManualOnly_satirda_kimlik_kurali_degismez() // (koruma)
[Fact] IBAN_talebinde_onerisiz_kanitli_soru_IBAN_nedenleri_iner_revizyon_bir_kez_artar()
// BankSubjectRequestServiceTests: Awaiting, öneri yok, kanıt "iban-memory-shared:2" (ya da "conflict:…,iban-memory"), AskReasons {IbanShared, TooOld}
// (ikinci satırda {IbanOtherCustomer, ReceiptOtherCustomer}). Talep: IbanShared/IbanOtherCustomer gider, TooOld/ReceiptOtherCustomer kalır, Evidence null,
// DecisionRevision +1 (kimlik kuralı ve öneri kuralı ikisi de dokunsa bir kez). Aynı talep yeniden uygulanınca revizyon ve nedenler değişmez.
// Bugünkü kodda nedenler kalır, revizyon artmaz (kırmızı).
[Fact] Shopper_silmesinde_kullanici_adi_anahtari_kanitta_gecen_onerisiz_soruda_ayni_kural()
// ShopperPurgeServiceTests: önerisiz Awaiting, kanıtta silinen kişinin kullanıcı adı anahtarı ve iban-memory; nedenler iner, revizyon +1
[Fact] Onerisiz_soru_kurali_SQL_Serverda_ve_yeniden_denemede_ayni()
// BankSubjectRequestRelationalTests (S, RCSI önkoşullu), iki kol. (a) önerisiz soru: aynı tohum gerçek SQL Server'da; jeton çakışmasıyla zorlanan tek
// yeniden denemeden sonra sonuç ilk koşununkiyle aynı (nedenler bir kez iner, revizyon bir kez +1). (b) önerili soru (PR #577 "Devredilenler"):
// IBAN talebinde Awaiting satırın önerisi bağın müşterisi, AskReasons {IbanMemory kaynaklı neden, TooOld}; kimlik kuralı ve öneri kuralı aynı satıra
// dokunur; aynı jeton çakışmasıyla tek yeniden deneme: nedenler bir kez iner, revizyon bir kez +1 (DecisionRevision özgün değeri tazelenir), öneri boş
```
- [ ] **Step 2: Koş** — `T(BankSubjectRequestServiceTests|ShopperPurgeServiceTests)`, `S(BankSubjectRequestRelationalTests)`. Beklenen: ilk üç test, iki önerisiz soru testi ve S testi düşer.
- [ ] **Step 3: Uygula** — Karar 6 (kimlik kuralı kolu ve madde 11'in istisnası).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankSubjectScrub|BankRevertTests)` (geri almanın `RewoundBondProposalsAsync` yolu da `IbanDerivedProposal`'ı çağırır) ve `S(ShopperPurgeServiceConcurrencyTests)` (Testcontainers sınıfı; `T`'nin `inmemory` parçası onu süzer). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): kimlik kuralında ve önerisiz soruda karar katmanındaki soruyu önerisiz bırak, revizyonu bir kez artır", <dosyalar>)`

**Prod:** canlı kod yolu (iki silme yolu), prod'da `Awaiting` satır yok: etkisiz.

### Task 4: Olayların kişi alanı: ölçüm anahtarı ve boşaltma yardımcısı (2,5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 7; Review Focus 5.

**Files:**
- Modify `LS/Services/Bank/BankPaymentDecisionService.cs`: `EvaluationDetails` 3023-3031 ikinci alan `bool Proposed`; kurulduğu yer 2775; özet 3018-3022.
- Modify `LS/Services/Bank/BankDecisionMetrics.cs`: `DecisionEvent` 347'ye `bool? Proposed`; JSON okuyucusu; `FoldFirstQuestion` 208 `hasProposal = first.Proposed ?? first.WpfCustomerId is not null`; özet.
- Modify `LS/Services/Bank/BankSubjectScrub.cs`: yeni sabit ve iki yardımcı.
- Tests: Modify `T/Services/Bank/BankDecisionMetricsTests.cs`, `T/Services/Bank/BankEvaluationRelationalTests.cs` (237-238 anahtar sırası), `T/Services/Bank/UnmatchedReevaluationTests.cs` (anahtar sabitlemesi varsa).

**Interfaces:**
```csharp
public const string DecisionEventCustomerTarget = "BankDecisionEvents.WpfCustomerId";
public static IQueryable<BankDecisionEvent> DecisionEventsOf(IQueryable<BankDecisionEvent> events, Guid licenseId,
    IReadOnlyCollection<Guid> customers);                  // WpfCustomerId ∈ customers, lisans süzgeçli
public static void DecisionEvent(BankDecisionEvent e) => e.WpfCustomerId = null;
```

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Evaluated_ve_Reevaluated_proposed_anahtari_ikinci_sirada_onerinin_varligi()
// BankEvaluationRelationalTests (S): ilk anahtar "decision", ikinci "proposed"; önerili true, önerisiz false; Reevaluated'da aynı
[Fact] Onerili_soru_olayin_musterisi_bosalsa_da_uyum_celiskide_sayilir()
// BankDecisionMetricsTests: Evaluated (decision awaiting, proposed true, WpfCustomerId null) + Confirmed proposal confirmsProposal true → Agreement 1
[Fact] Proposed_false_olayda_musteri_dolu_olsa_da_onerisiz() // uyum/çelişki dışı
[Fact] Proposed_anahtarsiz_olayda_WpfCustomerId_kurali() // (koruma) S3c imajının olayı
```
- [ ] **Step 2: Koş** — `T(BankDecisionMetricsTests)`, `S(BankEvaluationRelationalTests)`. Beklenen: düşer.
- [ ] **Step 3: Uygula** — Karar 7. `proposed` = değerlendirmenin yazdığı satırın `ProposedWpfCustomerId`'si dolu mu (olayın `WpfCustomerId`'siyle aynı kaynak).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankConfirmTests|UnmatchedReevaluationTests|BankPaymentDecisionServiceTests)` ve `S(BankDecisionLockRelationalTests)` (`Karar_olcumu_SQLe_cevrilir`). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): değerlendirme olayına önerinin varlığını yaz, ölçümü kişi alanından ayır", <dosyalar>)`

**Prod:** uyur (olay yok). Ölçüm kutusu 0 gösterir.

### Task 5: Birleştirici ve devralma geçici kopyanın IBAN bağını ve karar satırını taşımaz (2,5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 9; Review Focus 2.

**Files:**
- Modify `LS/Services/CustomerSync/CustomerIdentityMerger.cs` (`RepointReferencesAsync` 163-202: geçici kopyada bağ taşınmaz, eşleşmelerden yalnız `Decision == None` olanlar taşınır; `fromId`'nin projeksiyonunun `CreatedByShopper`'ı tek okumayla, `IgnoreQueryFilters()` ile alınır (kopya süzgeci, `LicenseDbContext` 990); özet).
- `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs` DEĞİŞMEZ: devralma (576-601) taşımayı 737-738'de aynı birleştiriciye bırakır (Karar 9).
- Tests: Modify `T/Services/CustomerSync/CustomerIdentityMergerTests.cs`, `CustomerIdentityMergerRelationalTests.cs`; devralmanın var olan test sınıfı (`LicensesWpfCustomersSync…Tests`, yer adıyla).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Gecici_kopyanin_IBAN_bagi_ve_karar_satiri_tasinmaz_kopyada_kalir()
// kopya CreatedByShopper, MergedIntoId → W: bağ ve karar satırının (Decision Awaiting / Approved) Proposed/Actual = kopya kalır; ödeme W'ye taşınır (değişmez)
[Fact] Gecici_kopyanin_kararsiz_satiri_bugunku_gibi_tasinir()
// (koruma) Decision None, Actual = kopya (gölge bağdaştırmanın yazdığı): Actual = W olur; yönetici sayfasının ad okuması W'nin adını bulur
[Fact] Gecici_olmayan_kopyanin_bagi_ve_karari_bugunku_gibi_tasinir() // (koruma)
[Fact] Devralmada_gecici_kopyanin_bagi_kopyada_kalir()
// birleştiricinin kuralını devralma çağrısı (müşteri senkronu ucu) üzerinden sınar; denetleyicide ayrı dal yok
[Fact] Eslestirici_kopyada_kalan_bagi_saymaz() // (koruma) IbanBondPersons
```
- [ ] **Step 2: Koş** — `T(CustomerIdentityMerger|LicensesWpfCustomersSync)`. Beklenen: iki yeni test düşer.
- [ ] **Step 3: Uygula** — Karar 9.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `S(CustomerIdentityMergerRelationalTests)` ve `T(ShopperPurgeServiceTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("fix(kvkk): birleştiricide ve devralmada geçici kopyanın IBAN bağını ve karar satırını taşıma", <dosyalar>)`

**Prod:** canlı (merge'le). Müşteri senkronunun birleştirmesi ve devralması, uygulamanın açtığı geçici kopyanın IBAN bağını artık asıl kayda taşımaz. **Gölge önerisi değişir:** bugün taşınan bağ W'de sayılır ve W'nin o IBAN'dan sonraki havalelerine IBAN önerisi üretir; S4'ten sonra bağ geçici kopyada kalır, sayılmaz (`IbanBondPersons` 53 geçici (`CreatedByShopper`) ya da silinmiş kopyadan geçen zinciri dışlar), öneri kaybolur (Karar 9) [D kod, C etki]. Kararsız gölge satırları bugünkü gibi taşınır, bir istisnayla (kontrolcü kararı 26): geçici kopyada kalan bağın özetli gölge satırları da kopyada kalır ve yönetici sayfasında adsız görünür; prod'da bu satırlar merge'den sonraki birleşmelerde oluşur. `CustomerIdentityMergeJob` kuru koşusu bağ ve eşleşmeyi aynı kuralla sayar (kontrolcü kararı 25). Karar satırı prod'da yok. Etkinin birikimli üst sınırı merge öncesi sorgu 7'de.

### Task 6: Shopper silmesi: kopyalarla arama, `WpfCustomerId` ile ödeme, olay (5,5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 7, 8, 19; Review Focus 2.

**Files:**
- Modify `LS/Services/Shoppers/ShopperPurgeService.cs`:
  - 2. adım 198-230: `WpfCustomerId` kolu
  - lisans başına `WithMergedCopiesAsync` kümesi; 3b 360-412 (366-368, 380-388); geç bağ 754-766; `purgedCustomers` 557-566
  - yeni 3d adımı (olaylar)
  - imha kaydı 493-516; `ShopperPurgeResult`
  - yorumlar 203-208, 340, 352-353
- `LS/Services/Bank/BankSubjectScrub.cs` 207-209 kalıntı yorumu; `WithMergedCopiesAsync` 363-381'e geçici kopya sınırı (Karar 8: `CreatedByShopper` kopya yalnız (`Platform`, `IdentityKey`)'i verilen izinli kümedeyse girer, yani silinen shopper'ın o lisanstaki müşterili bir bağlantısınınkiyse ve o lisansta başka shopper'ın aynı anahtarlı bağlantısı yoksa; girmeyenin ötesine atlanmaz; parametresiz çağıran bugünkü gibi). İzinli küme 3. adımdaki bağlantı okumasına `Platform` ve `Username` eklenerek kurulur; lisansın başka shopper'larına ait aynı platformlu bağlantıları (`ShopperId`, `Platform`, `Username`, izlemesiz) okunup anahtarı bellekte eşleşenler çıkarılır.
- Tests: Modify `T/Services/Shoppers/ShopperPurgeServiceTests.cs`:
  - `SeedCopyLink` genişler: ikinci kopya K2 → C, K2'de bağ, Actual = K2 karar
  - `Imha_kayitlari_lisans_basina_yazilir_yapan_silmeyi_isleyen_yoneticidir` 1265-1301: `HaveCount` yeni tohuma göre
  - `Silme_banka_satirinin_musterisini_bosaltir_ShopperId_kalir` 1366-1398 koruma

**Interfaces:**
- `ShopperPurgeService.PaymentCustomerTarget = "Payments.WpfCustomerId"` (yalnız `WpfCustomerId` ile bulunan satırların boşaltması).
- Olay hedefi `BankSubjectScrub.DecisionEventCustomerTarget`.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Kopyadaki_IBAN_bagi_ve_kopyayi_gosteren_karar_silmede_bulunur() // bağ silinir, Actual boşalır, imha kaydı CustomerIbanMemories + eşleşme
[Fact] Gecici_kopyada_kalan_bag_devralmadan_sonra_silinir()
// Görev 5'in kanıtlı devralması (müşteri senkronu ucu): K1 S1'in bağlantısının (Platform, Username)'iyle açılmış, MergedIntoId = W, bağlantı W'yi gösterir;
// bağ ve karar satırı K1'de. Silme K1'i Karar 8'in kullanıcı adı ölçütüyle bulur: bağ silinir, Actual boşalır. Geçici kopya sınırı bağlantı Id'siyle kurulursa kırmızı.
[Fact] ShopperIdsiz_banka_satiri_WpfCustomerId_ile_bulunur_yalniz_musteri_bagi_bosalir()
// Source Bank, ShopperId null, WpfCustomerId = kopya: null olur; PayerName, ReferansNo, Amount değişmez; imha Payments.WpfCustomerId 1
[Fact] Baska_shopperin_dekontunda_yalniz_musteri_bagi_bosalir_ad_ve_dosya_kalir()
// başka shopper'ın dekontu WpfCustomerId = C: yalnız müşteri bağı boşalır; R2 kaydedicisi o nesneyi görmez; ShopperId ve ad kalır
[Fact] ShopperIdsiz_dekont_WpfCustomerId_ile_bulunur_ad_medya_ve_R2_silinir()
// Karar 8 (iii): Source Receipt, ShopperId null, WpfCustomerId = kopya, PayerName ve MediaObjectKey dolu: ad, alıcı ve medya alanları boş, WpfCustomerId null;
// R2 kaydedicisi nesneyi görür; imha 2. adımın hedefleriyle sayılır
[Fact] Olaylarin_musterisi_kopyalarla_bosalir_baska_musterinin_olayi_kalir()
// Evaluated (proposed true), Reevaluated, Confirmed, Declined, Reverted, ReceiptClosed: altısında da WpfCustomerId null (S3a ve S3b devrinin türleri);
// başka lisans ve müşteri kalır; kargo olayı dokunulmaz; imha BankDecisionEvents.WpfCustomerId
[Fact] Tekrar_silme_bos_alanlari_saymaz() // ikinci silme Payments.WpfCustomerId ve olay hedefi yazmaz
[Fact] TL_disi_havale_kullanici_adi_aramasina_girmez() // (koruma; sorgu 5 yalnız TL gösterdi, Karar 8 sonucu)
[Fact] Ikinci_asama_b_silinen_bagin_hareketlerini_secmez_aciklama_bos() // (koruma; Karar 19)
[Fact] Baska_shopperin_gecici_kopyasi_asil_kayda_birlesmis_olsa_da_bagi_karari_olayi_ve_dekont_bagi_kalir()
// (koruma; Karar 8 sınırı; tohumlar doğrudan yazılır, kollar ayrı lisanslarda)
// Kol 1 (aynı anahtar, kanıtsız devralmanın sonucu): S2'nin (TT, x) bağlantısı boşalmış (WpfCustomerId null); K2 (TT, x) CreatedByShopper,
// MergedIntoId = W; K2'de IBAN bağı, Actual = K2 karar satırı, WpfCustomerId = K2 olay ve S2'nin dekontu (WpfCustomerId = K2). S1'in (TT, x)
// bağlantısı W'yi gösterir. S1 silinir: dördü de aynen. Ek: K1 (TT, x) de CreatedByShopper, MergedIntoId = W (at-twins ya da A5c öncesi yol):
// o da kalır (bedel). Yalnız anahtar eşitliğine bakan sınırla kırmızı.
// Kol 2 (anahtarın iki boyutu): S1'in (TT, s1ad) bağlantısı C'yi gösterir; K1 (TT, s1ad), K3 (TT, "@s1ad"; at-twins'in ulaştırdığı durum) ve
// K4 (IG, s1ad) CreatedByShopper, MergedIntoId = C, üçünde de bağ; K3'ün ve K4'ün anahtarını hiçbir bağlantı taşımaz. S1 silinir: K1'deki bağ
// silinir, K3'teki ve K4'teki kalır. Yalnız platforma bakan sınırla (K3) ya da yalnız kullanıcı adına bakanla (K4) kırmızı.
// Kol 3 (sahte hesap kenarı): K5 (TT, s5ad) CreatedByShopper, MergedIntoId = C2, bağı var, açanın bağlantısı yok (hesabı silinmiş). S3'ün
// beklemedeki (WpfCustomerId boş) (TT, s5ad) bağlantısı ve ayrılmış (LeftAt dolu) müşterili (TT, s3ad) bağlantısı, WpfCustomerId = C2
// (arama C2'ye ulaşır). S3 silinir: K5'in bağı kalır. Beklemedeki bağlantının anahtarını izinli kümeye katan uygulamada kırmızı.
// Sınırsız WithMergedCopiesAsync ile kırmızı (kırmızısı Step 3'ten sonra sınır ya da ilgili koşul geçici kaldırılarak alınır, çıktı commit gövdesine).
```
- [ ] **Step 2: Koş** — `T(ShopperPurgeServiceTests)`. Beklenen: ilk altı düşer, korumalar geçer. `Tekrar_silme_bos_alanlari_saymaz` eski kodda boşuna yeşildir (o hedefler hiç yazılmıyor); kırmızı beklenmez, Step 3'ten sonra anlam kazanır (commit gövdesine "kırmızı görülmedi: hedef yoktu").
- [ ] **Step 3: Uygula** — Karar 8 (geçici kopya sınırı dahil) ve 7. Sayım kuraldan önce, sıfır yazılmaz (bugünkü kural).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(GdprFlowTests|ShopperPaymentsViewTests)` ve `S(ShopperPurgeServiceConcurrencyTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): shopper silmesinde ödemeyi müşteri kaydıyla, IBAN izini ve olayları kopyalarla bul", <dosyalar>)`

**Prod:** canlı (merge'le, bir sonraki silme talebinde). Banka satırı ve olay yok; genişleme bugün yalnız kopyadaki IBAN bağlarını, başka shopper'ın dekontundaki müşteri bağını ve varsa eski akışın `ShopperId` boş dekontunu bulur (sorgu 6, uygulamadan önce, sonucu Karar 8'de; sorgu 7).

### Task 7: Shopper silmesi: işlem, sıralı özel kilit ve yarış testleri (8 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 2, 3, 8; Review Focus 1, 2.

**Files:**
- Modify `LS/Services/Shoppers/ShopperPurgeService.cs`:
  - `PurgeAsync` 111+: R2 adımından sonra DB evresi açık işlemde; kilitten sonra ödemeler, bağlantılar ve bütün satırlar yeniden okunur (aşağıdaki "Kilitten sonraki okuma"); R2 anahtarları ilk okumadan
  - `SaveAsync` 621-710: yeniden deneme süzgecine `Payment`, sınıfına göre (aşağıdaki "Yeniden deneme"); ödemelerin `UpdatedAt`'i SaveChanges'ten hemen önce basılır
  - `PendingBankScrub` 714+: sınıflı ödeme kümeleri (`FullScrubPayments`: `ShopperId`'li ve (iii); `CustomerOnlyPayments`: (i) ve (ii)) ve Görev 6'nın 3d adımının olay kümesi (`DecisionEvents`)
  - özetler 573-575, 605-618
  - `public TimeSpan DecisionLockTimeout { get; set; } = BankDecisionExclusiveLock.DefaultTimeout;`
  - test kancası `public Func<Guid, CancellationToken, Task>? AfterFirstLockForTest { get; set; }`: ilk lisans kilidi alındıktan hemen sonra, o lisansın Id'siyle çağrılır (üretimde null)

**Kilitten sonraki okuma** (EF: izlenen varlık izleyen sorguyla tazelenmez, kimlik çözümlemesi aynı örneği döndürür [C]):
- İlk okumanın izlediği `Shopper` (113) ve `Payment` (120-122) girdileri kilitten sonra `Entry.ReloadAsync` ile tazelenir; arada silinen ayrılır. R2 adımı bunlara yazmaz.
- İlk kilitte `ChangeTracker.Clear()` YOK: R2 adımının izleyicide bekleyen yazımları (`OrphanedMediaObject.DeletedAt`, yeni kuyruk satırları; 155-189) düşerdi. Baştan denemede izleyici aşağıdaki "Baştan deneme kuralı"yla ayrılır (R2 girdileri korunur).
- Sonra ödeme sorgusu (`ShopperId` ∪ Karar 8'in `WpfCustomerId` kümesi) izleyerek yeniden koşulur: tazelenmiş girdiler aynı örnekle, kilit beklenirken doğan satırlar yeni örnekle gelir. Öbür satırlar (bağlantı, projeksiyon, eşleşme, bağ, hareket, olay) kilitten sonra izlenerek okunur.
- **Kilitten önceki okumalar izlemesiz:** `Shopper` (113) ve `Payment` (120-122) dışında kilitten ve R2'den önce gereken her okuma (lisans kümesi için bağlantılar; (iii) R2 anahtarları için projeksiyon anahtarları, `ResolveLinkAsync`, Karar 8'in başka shopper bağlantıları, `WithMergedCopiesAsync`, `WpfCustomerId` ödeme sorgusu) `Select` ya da `AsNoTracking` ile yapılır; yalnız Id, lisans ve anahtar değerleri alınır. İzleyerek okuyan bir yardımcı varsa (`ShopperCustomerResolver.ResolveAsync` projeksiyon okuyabilir) onun bıraktığı girdiler kilitten önce ayrılır (`Detached`). Neden: kilitten önce izlenen satır kilitten sonraki izleyen sorguda kimlik çözümlemesiyle bayat örnek olarak döner, `ReloadAsync` listesi yalnız 113 ve 120-122'yi kapsar.
- **Yeni anahtar kuralı:** kilitten sonraki kümede, 2. adımın bütün kuralını alacak (`ShopperId`'li ya da (iii)) her ödemenin `MediaObjectKey`'i için:
  - anahtar bu koşunun R2 hedeflerindeyse ve silindiyse: bugünkü kural (anahtar boşalır, `PdfPurgedAt` basılır);
  - anahtar bu koşunun R2 hedeflerindeyse ve silinemediyse (R2 adımı kuyruk satırını zaten ekledi ya da var olan satırı izliyor, 167-189), ya da izleyicide `Added`/`Modified` bir `OrphanedMediaObject` satırında duruyorsa, ya da veritabanında o `ObjectKey`'le kuyruk satırı varsa: **yeni satır açılmaz**, var olan satır kullanılır, ödeme `pendingPaymentIds`'e eklenir;
  - yalnız bunların hiçbiri değilse yeni bekleyen `OrphanedMediaObject` satırı açılır (`ShopperId` = silinen shopper, `PaymentId`, `LastError` = "kilitten sonra bulundu") ve ödeme `pendingPaymentIds`'e eklenir.
  - Her iki kolda anahtar boşalır, `PdfPurgedAt` basılmaz (225-227 kuralı); `OrphanedMediaCleanupJob` nesneyi siler ve `PdfPurgedAt`'i basar (52, 87). Kilit beklenirken doğan dekont ve sonradan birleşmiş kopyanın (iii) dekontu böyle yakalanır.
  - Neden: `ObjectKey` tekildir (`LicenseDbContext` 1067-1071). "R2'de silinmiş olmayan her anahtar" kuralı R2'si düşen anahtara ikinci satır açar; SQL Server kayıt 2601 ile düşer, jeton çakışması olmadığı için yeniden denenmez ve silme her seferinde 500 verir (bugün aynı durumda silme tamamlanıp anahtarı kuyruğa alıyor). InMemory tekil indeksi zorlamaz; kanıt S testindedir.
  - Aynı kural yeniden denemede tazelenen satıra ve "bir kez baştan" denemede de uygulanır: R2 adımının `Added` kuyruk satırı izleyicide kalır (aşağıdaki baştan deneme kuralı onu tutar), baştan denemede taze okunan ödeme anahtarı yine taşır.

**Baştan deneme kuralı** (kilitlenmemiş lisans çıktığında ve kilitlenme kurbanında; işlem geri alınmıştır, SaveChanges başarısız olduğu için EF değişiklikleri kabul etmemiştir, ilk denemenin girdileri `Added`/`Modified`/`Deleted` durur):
- R2 adımı bittiğinde ürettiği `OrphanedMediaObject` girdileri (yeni `Added` satırlar ve `DeletedAt` yazılmış ya da hatası güncellenmiş `Modified` kuyruk satırları) bir listeye alınır (`r2Entries`).
- Baştan denemeden önce izleyicideki **bütün öbür girdiler** `Detached` yapılır: ilk denemenin `DataDestructionRecords` (`Record` → `DataDestruction.Record` izleyiciye ekler, `ShopperPurgeService` 493-494), `MarkPurged` görmüş projeksiyonlar, `ScrubMatch` ile boşaltılmış eşleşmeler, `RemoveRange` ile silinmek üzere işaretlenmiş bağlantı, cihaz, jeton ve bağlar, boşaltılmış hareket, ödeme, sipariş ve olaylar, ilk denemenin "kilitten sonra bulundu" kuyruk satırları, `Shopper` ve `Payment` dahil. `r2Entries` dokunulmadan kalır. (`ChangeTracker.Clear()` + `r2Entries`'i `Add`/`Attach` + `Modified` ile geri koymak eşdeğerdir; seçilen yol tek yerde.)
- Sonra ilk okumadan itibaren her şey taze okunur (R2 adımı tekrarlanmaz); sayımlar (`IsLinked`, `HasPersonalFields`, "kuraldan önce") taze değerlerden yeniden hesaplanır; yeni anahtar kuralı `r2Entries`'i izleyicide görür. Neden: izleyerek yeniden sorgu kimlik çözümlemesiyle ilk denemenin boşaltılmış örneklerini döndürür (`SaveAsync` 695-703 aynı gerekçeyle ayırır); sayımlar yanlış hedefe düşer ve ilk denemenin `Added` imha kayıtları ikinci denemeninkilerle birlikte yazılırdı. Depodaki emsal yollar da baştan denemede izleyiciyi boşaltır (`BankPaymentDecisionService` 88, `PersonBalance` 499).

**Yeniden deneme** (`SaveAsync`; Karar 2 "Kilitsiz kalanlar", Karar 8):
- Süzgece `Payment` girdisi yalnız `PendingBankScrub`'ın iki kümesinden biriyse girer.
- Tazelenen `FullScrubPayments` satırına 2. adımın bütün kuralı (ve yeni anahtar kuralı); tazelenen `CustomerOnlyPayments` satırına (i, ii) **yalnız** `WpfCustomerId = null` (`IsModified`). Başka shopper'ın dekontunda ad, alıcı, medya alanları ve `PdfPurgedAt` asla yazılmaz.
- Süzgece `BankDecisionEvent` girdisi de `PendingBankScrub.DecisionEvents` doluysa girer (hareketin kalıbı): tazelenir, arada silinmiş olan (Görev 11'in saklama işi kilitsiz siler, Karar 5; UPDATE 0 satır etkiler) ayrılır, kalanın `WpfCustomerId`'si yeniden boşaltılır. Sayım `SaveAsync` özetinin bugünkü sözleşmesiyle ilk okumadandır (`ShopperPurgeService` 586-589): imha kayıtları `SaveAsync`'ten önce izleyiciye eklenir (493-517, `DataDestruction.Record` 63-69), yeniden deneme onları düzeltmez; arada silinen olay iki kayıtta (bu ve saklamanınki) sayılabilir. Eklenmiş kaydı azaltan mekanizma yazılmaz (hareket ve hafıza da azaltmaz). Bugün süzgeçte olay yoktur (`ShopperPurgeService` 633-638), eklenmezse silme 500 ile düşer.
- **Kilitlenme kurbanı** (Karar 2; PR #580 "Bilinen kalıntılar": KVKK silmesi ∥ aynı shopper'ın kesmesi 1205): Step 3'ün bir kez baştan denemesine `PersonBalance.IsDeadlock` (902; sarılı ve sarılmamış dört biçim) da girer. İşlem geri alınmıştır; izleyici yukarıdaki baştan deneme kuralıyla ayrılır, kilit yeniden alınır, okumalar yeniden yapılır (R2 adımı tekrarlanmaz; yeni anahtar kuralı yukarıda). İkinci kurban `BankDecisionExclusiveBusyException(BusyMessage)`; talep işlenmemiş kalır, yeniden basılabilir.
- `LS/Pages/Admin/Shoppers/DeletionRequests.cshtml.cs` 78: `BankDecisionExclusiveBusyException` → `TempData["Error"]`.
- `LS/Services/Bank/BankSubjectScrub.cs` 272-283 ("Kalan pencere": KVKK silmesi kilitli; yönetici elle eşlemesi ve gölge yolu açık).
- Tests: Modify `T/Services/Shoppers/ShopperPurgeServiceConcurrencyTests.cs` (S).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Ucustaki_degerlendirme_bitmeden_silme_baslamaz_soru_onerisiz_revizyon_artar()
// değerlendirme C'yi IBAN hafızasıyla önerir, kaydetmiş, HoldBeforeCommit'te; silme AppLockWaiterProbe'da; commit sırası.
// Sonuç: satır Awaiting, önerisiz, revizyon +1 (madde 11), bağ silinmiş, olayın WpfCustomerId'si null. Kilitsiz kodda satır C'yi önerir.
[Fact] Silme_kilidi_tutarken_baslayan_degerlendirme_silinmis_aciklamayi_gorur()
// silme özel kilitle commit'ten önce bekler (test kancası: DB evresinden sonra), değerlendirme başlar ve bekler; sonunda Unmatched, kanıt ve öneri boş (Görev 1 olmadan kırmızı)
[Fact] Evet_once_commit_ederse_silme_banka_odemesini_bagi_ve_olayi_bosaltir()
// Evet (yayıncı C'yi seçti, öneri başka kişide) HoldBeforeCommit; silme bekler; sonra Source = Bank ödemenin WpfCustomerId'si null, BankConfirm bağı yok, Confirmed olayının WpfCustomerId'si null
[Fact] Silme_once_commit_ederse_Evet_CustomerPurged_odeme_ve_bag_yok()
// (koruma) bugün de yeşil (`LiveCanonicalAsync` 1445-1455 silinmiş müşteriyi reddeder); kilitle sırayı sabitler
[Fact] Olay_okunduktan_sonra_saklama_silerse_silme_yeniden_dener_biter()
// silme olayları okumuş (test kancası: kayıttan önce); ikinci bağlam aynı olayı siler (saklama işinin izlenen silmesi). Silme bir kez yeniden dener,
// biter; kalan olayların WpfCustomerId'si null; olay hedefinin imha kaydı tek (ilk okumanın sayısı, sözleşme gereği silinen olay dahil). Süzgeçte BankDecisionEvent yokken DbUpdateConcurrencyException (kırmızı).
[Fact] Iki_lisansli_iki_silme_kilitlenmeden_biter()
// iki shopper, ikisi de L1 ve L2'de bağlı; silmeler ters bağlantı sırasıyla eşzamanlı. AfterFirstLockForTest ile buluşma: her silme ilk kilidini
// aldıktan sonra kancada ötekinin de ilk kilidini almasını ya da AppLockWaiterProbe'da kendi tuttuğu kilidi beklemesini bekler (en çok 10 sn),
// sonra devam eder. Sıralı kodda ikinci silme ilk kilitte bekler, buluşma probe koluyla çözülür; ikisi de biter, BankDecisionExclusiveBusyException
// ve kilitlenme kurbanı (sp_getapplock -3) yok. Sırasız uygulamada iki silme L1 ve L2'yi çapraz tutar: biri kurban olur (kırmızı).
// Kırmızının kanıtı: Step 3'ten sonra OrderBy geçici kaldırılıp test koşulur, düştüğü görülür, geri konur; çıktı commit gövdesine yazılır.
[Fact] Kilit_beklerken_dogan_dekontun_dosyasi_kuyruga_girer_PdfPurgedAt_bos()
// silme R2 adımını bitirmiş, ilk kilitte bekler (ikinci bağlam paylaşımlı kilidi tutar); bu arada shopper'a MediaObjectKey'li yeni dekont commit edilir; kilit bırakılır.
// Sonuç: yeni dekontun MediaObjectKey'i null, PdfPurgedAt null; OrphanedMediaObjects'te o anahtarla DeletedAt'i boş bekleyen satır (PaymentId = dekont);
// ilk okumanın dekontları R2 kaydedicisinde, PdfPurgedAt dolu. Eski kodda yeni dekont hiç görülmez ya da anahtarı kuyruksuz boşalır (kırmızı).
[Fact] Baska_shopperin_dekontu_eszamanli_guncellenince_yeniden_deneme_yalniz_musteri_bagini_bosaltir()
// başka shopper'ın dekontu (ii), WpfCustomerId = C, PayerName ve MediaObjectKey dolu. Silme okuduktan sonra ikinci bağlam o dekontu kilitsiz yoldan Rejected yazar
// (jeton çakışması). Silme bir kez yeniden dener, biter. Sonuç: dekontun PayerName, MediaObjectKey, ShopperId aynen, PdfPurgedAt null, Status Rejected;
// yalnız WpfCustomerId null; R2 kaydedicisi o nesneyi görmez.
[Fact] Kilit_alinamazsa_silme_hicbir_satir_yazmaz_ileti_BusyMessage()
// ikinci bağlam paylaşımlı kilidi tutar; DecisionLockTimeout = 1 sn; BankDecisionExclusiveBusyException; satırlar aynen; R2 silmesi yapılmış (kaydedici), yeniden silme tamamlar
[Fact] Silme_ile_dekont_karari_ayni_odemede_yeniden_dener_500_yok()
// silme ödemeyi okuduktan sonra ikinci bağlam dekontu Rejected yazar (kilitsiz yol); silme bir kez yeniden dener, biter;
// ödemenin UpdatedAt'i dekont kararının damgasından geri gitmez (payments/since imleci, ReverseSyncCursor)
[Fact] Dekont_onayi_kilit_beklerken_silme_commit_ederse_silinen_musteriye_bag_ve_karar_yazmaz()
// banka lisansında dekont onayı (ApproveBankReceiptOnceAsync) kilitten önceki okumaları yapmış, AppLockWaiterProbe'da bekler; silme özel kilidi tutup commit eder.
// Sonuç: CustomerIbanMemories'te silinen müşteriye bağ 0; satırın ActualWpfCustomerId'si silinen müşteri değil; ReceiptClosed olayının WpfCustomerId'si
// silinen müşteri değil; tahsis silinen müşteriye yazılmaz (Görev 1 Step 0 olmadan kırmızı)
[Fact] R2_hatasi_ve_kilit_beklerken_dogan_dekontta_anahtar_basina_tek_kuyruk_satiri()
// depolama sahtesi ilk okumanın bir dekont nesnesinde hata verir; kilit beklenirken shopper'a yeni MediaObjectKey'li dekont commit edilir.
// Sonuç: silme tamamlanır (500 yok, 2601 yok); OrphanedMediaObjects'te her anahtar için tek satır (R2'si düşen ve yeni doğan), ikisinin ödemesinde
// MediaObjectKey null ve PdfPurgedAt null. İkinci kol: aynı kurulum + başka shopper'ın dekontuna eşzamanlı ret (jeton çakışması) → Payment yeniden
// denemesi; yine anahtar başına tek satır. "R2'de silinmiş olmayan her anahtar" kuralıyla kırmızı (SQL Server tekil indeksi).
[Fact] Kilitlenme_kurbani_silme_bir_kez_bastan_dener_ikincide_BusyMessage()
// 1205 gerçek strateji hattından (BankDecisionDeadlockRelationalTests'in kalıbı) silmenin kaydında bir kez: silme biter; imha kayıtları hedef başına
// (Target, Action, LicenseId, RowCount) tek denemeli aynı tohumun koşusununkiyle BeEquivalentTo (ikilenmez, yanlış hedefe düşmez); R2'si düşen anahtarın
// kuyruk satırı tek. İki kez: BankDecisionExclusiveBusyException(BusyMessage), satırlar aynen. Bugünkü kodda istisna yakalanmaz (kırmızı);
// izleyici ayrılmadan baştan denenirse imha kayıtları ikilenir (kırmızı).
```
- [ ] **Step 2: Koş** — `S(ShopperPurgeServiceConcurrencyTests)`. Beklenen: önce derleme hatası (`AfterFirstLockForTest`, `DecisionLockTimeout` Step 3'te eklenir); ikisi geçici boş gövdeyle eklenince yeni testler düşer (kırmızı her biri için yazılır); koruma `Silme_once_commit_ederse_…` geçer. `Iki_lisansli_…` sıralama olmadan da kilit olmadığı için eski davranışta yeşil olabilir; kırmızısı Step 3'ten sonra sıralama kaldırılarak alınır (test notunda).
- [ ] **Step 3: Uygula** — Karar 2, "Kilitten sonraki okuma" ve "Yeniden deneme". Lisans kümesi = bağlantıların lisansları ∪ ödemelerin lisansları. Kilitten sonra yeniden hesaplanır; kilitlenmemiş lisans çıkarsa ya da kayıt kilitlenme kurbanı olursa işlem geri alınır, bir kez baştan (toplamda tek baştan deneme).
  - Ödemelerin `UpdatedAt`'i işin başındaki `now` (`PurgeAsync` 115, R2 silmesinden önce alınır) ile değil, SaveChanges'ten hemen önce basılır: ilk denemede de `Payment` yeniden denemesinde de, değer `max(tazelenen değer, kayıt anı)`. Neden: kilit beklemesi (lisans başına en çok 30 sn) ve yeniden deneme commit'i geciktirir; uçuştaki dekont kararı ödemeyi kayıt anı damgasıyla (B2, `StampPaymentsAtSave`) yazmışsa geri çekilen damga WPF'in `payments/since` imlecinin gerisine düşer ve onay masaüstüne hiç inmez (`ReverseSyncCursor` 5 sn ufku; `LicensesPaymentsSyncController` 221-232).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(ShopperPurgeServiceTests|GdprFlowTests|DeletionRequests)`. Beklenen: geçer. InMemory'de işlem ve kilit yoktur, davranış değişmez.
- [ ] **Step 5: Commit** — `C("fix(kvkk): shopper silmesinde lisansların karar kilidini sırayla özel al, okumaları kilitten sonra yap", <dosyalar>)`

**Prod:** canlı (merge'le). Silme sayfası DB evresini açık işlemde ve kilitle koşar; prod'da karar yazımı yok, kilit beklemeden alınır. Meşgulse 500 yerine ileti gösterilir.

### Task 8: IBAN talebi: IBAN durumu, kişi kümesi, olay (3,5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 7, 10, 11, 12; Review Focus 2, 3.

**Önce (kontrolcü):** sahip sorusu 8 (Karar 11) bu görev başlamadan sorulur ve cevabı Karar 11'e yazılır. Görev 8 cevaptan bağımsızdır (işaret yok); cevap "2" ise Görev 8b bu görevin ardından uygulanır.

**Files:**
- Modify `LS/Services/Bank/BankSubjectRequestService.cs`:
  - `EraseOnceAsync` 268-349: IBAN durumu, `BondPersonsAsync`, olaylar, sayımlar
  - `EraseResult` (yeni `IbanStates`, `DecisionEvents`, `BankApprovals`)
  - sonuç metni 335-339; `OtherCopiesNotice` 41-44
  - özet 216-245
- Modify `LS/Services/Bank/BankSubjectScrub.cs` (`BondPersonsAsync`; `IbanStateTarget = "BankIbanStates"`).
- Modify `LS/Pages/Admin/BankaVeriTalepleri/Index.cshtml.cs` (196-205: başarı metni ve denetim alanları).
- Tests: Modify `T/Services/Bank/BankSubjectRequestServiceTests.cs`.

**Interfaces:**
- `public static Task<(IReadOnlySet<Guid> Matches, IReadOnlySet<Guid> EventsAndAudits)> BondPersonsAsync(LicenseDbContext db, Guid licenseId, IReadOnlyCollection<Guid> bondCustomers, CancellationToken ct)` (Karar 10).
- `EraseResult(int Transactions, int IbanMemories, int Matches, int ManualMatchAudits, int LinkedReceipts, int BankApprovals, int IbanStates, int DecisionEvents)`.
- `LinkedReceipts` artık yalnız `Source = Receipt`'i sayar.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Silme_IBAN_durumu_satirini_siler_imha_kaydi_BankIbanStates() // Disputed + Shared satır; imha Deleted 1, talep kimliğiyle
[Fact] Karar_kisinin_obur_satirinda_ve_kopyanin_asil_kaydinda_bulunur()
// bağ TT satırında, karar (Actual) aynı GroupId'li IG satırında → boşalır; bağ kopya K'de, karar asıl C'de → boşalır; satırlar yalnız bu özetin hareketlerinde
[Fact] Kisi_kumesi_gecici_kopyadan_gecen_zinciri_saymaz() // (koruma) bağ CreatedByShopper kopyada; asıl kaydın kararı kalır (Karar 10 sınırı).
// Bugün de yeşil (talep asıl kaydı aramaz, BankSubjectRequestService 283-289); kırmızısı Step 3'ten sonra BondPersonsAsync'in IbanBondPersons sınırı geçici kaldırılarak alınır
[Fact] Olaylarin_musterisi_ozetin_hareketlerinde_bosalir_baska_hareketin_olayi_kalir()
// kopyalarla; tohum Evaluated, Reevaluated, Confirmed, Declined, Reverted ve ReceiptClosed: altısında WpfCustomerId null; kişinin başka IBAN'dan hareketinin olayı kalır.
// Ek kol (PR #580 kalıntısı): Reverted kind=unlink, WpfCustomerId = dekontun saklı müşterisi (bağın kişisi değil) → kalır (eşleme tablosu)
[Fact] IBAN_talebi_hareketlerin_IBAN_ozeti_bayragina_dokunmaz() // (koruma; Görev 8b uygulanmazsa) CounterpartyIbanHashValid aynen
[Fact] Sonuc_metni_dekont_ve_havale_onayini_ayri_sayar_banka_odemesinin_musterisi_kalir()
// bir dekont (Receipt) ve bir banka satırı (Bank): LinkedReceipts 1, BankApprovals 1; metin "bağlı dekont" ve "havale onayı" ayrı; Payment.WpfCustomerId (Bank) kalır
[Fact] Onayli_satirin_musterisi_bosalinca_geri_alma_ve_Onaylananlar_calisir() // (koruma, Karar 12)
[Fact] TL_disi_havale_IBAN_talebine_girer() // (koruma; para birimi süzgeci yok)
```
- [ ] **Step 2: Koş** — `T(BankSubjectRequestServiceTests)`. Beklenen: derleme hatası, sonra yeni testler düşer; korumalar geçer (`Kisi_kumesi_…`'nin kırmızısı notundaki geçici bozmayla).
- [ ] **Step 3: Uygula** — Karar 10, 12 (Karar 11'in işareti burada YOK).
  - Sıra: IBAN durumu satırı okunur ve silinir; kişi kümesi kimlik kuralından önce çözülür; kimlik kuralı (Görev 3) `Matches` kümesinin her üyesi için uygulanır; olaylar `EventsAndAudits` ∩ `TxId ∈ ids`.
  - IBAN durumunun jetonu çakışırsa bugünkü tek yeniden deneme (254-264) devreye girer.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankRevertTests|BankConfirmTests|AdminBankaVeriTalepleri)` ve `S(BankSubjectRequestRelationalTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): IBAN talebinde IBAN durumunu sil, kararları bağın kişisiyle ara ve olayları boşalt", <dosyalar>)`

**Prod:** canlı (merge'le, bir sonraki IBAN silme talebinde). IBAN durumu, olay ve banka satırı yok. Sonuç metni yeni sayıları gösterir.

### Task 8b (KOŞULLU): IBAN talebinin öğretmez işareti (1 sa)

**Yalnız sahip sorusu 8'in cevabı "2" (öğretmesin) ise.** Cevap "1" ise ya da gelmezse uygulanmaz, Saat toplamına girmez; PR gövdesi "Bilgi"de bilinen sonuç yazılır (Karar 11).

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 11; Review Focus 3.

**Files:**
- Modify `LS/Services/Bank/BankSubjectRequestService.cs` (`EraseOnceAsync`: özetli hareketlere `CounterpartyIbanHashValid = false`; özet).
- Modify `LS/Services/Bank/BankPaymentDecisionService.cs` (Karar 11'in iki sınıfı): `DisputeIbanAsync(BankTransaction, …)` 2309-2310 (satır yaratan), `AdvanceLastTransferAsync` 2511-2517, değerlendirmenin IBAN durumu ilerletmesi (`DecideAsync` 2575, `Advance` çağrısı; 2556-2558'deki okuma değişmez) ve gecikmeli bağdaştırmanın ilerletmesi (`ReconcileReceiptOnceAsync` 970-972): `!tx.CounterpartyIbanHashValid` ise yazmaz. `ConfirmIbanState` (1595) öğretme kapısının arkasındadır, ayrı kapı almaz.
- Tests: Görev 8'in `IBAN_talebi_hareketlerin_IBAN_ozeti_bayragina_dokunmaz` koruması ters çevrilir; Create yardımcıları kopyalayan `T/Services/Bank/BankSubjectRebirthTests.cs` (`BankServiceGraph.Build`).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Silinen_ozetli_hareket_Evet_ile_bag_ogretmez_IBAN_durumu_yazmaz()
// talep → taze revizyonla Evet: ödeme yazılır, CustomerIbanMemories 0, BankIbanStates 0; hareketin CounterpartyIbanHashValid false
[Fact] Silinen_ozetli_hareketin_geri_almasi_Disputed_yazmaz() // talepten önce onaylı satır; talep; revert 200; BankIbanStates 0
[Fact] Silmeden_sonra_ayni_IBANdan_yeni_havale_bag_ogretir() // (koruma) yeni hareket geçerli özetle; Evet bağ ve durum yazar
```
- [ ] **Step 2: Koş** — `T(BankSubjectRequestServiceTests|BankSubjectRebirthTests)`. Beklenen: ilk ikisi düşer.
- [ ] **Step 3: Uygula** — Karar 11 (işaret ve dört yazıcının kapısı).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankRevertTests|BankConfirmTests|BankMatchSweepJobTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): IBAN talebinde özetli hareketleri öğretmez işaretle, silinen IBAN durumunun yeniden doğmasını kapat", <dosyalar>)`

**Prod:** canlı (merge'le). Talep hareketlere öğretmez işareti yazar: gölge eşleştirici bu hareketlerde IBAN'la öğrenmez, elle eşleme `LegacyHash` adını taşır.

### Task 9: IBAN talebi: işlem, özel kilit ve yarış testleri (2,5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 2, 6 (önerisiz soru ve revizyon; testler onu iddia eder), 12 (banka ödemesi kalır); Review Focus 1.

**Files:**
- Modify `LS/Services/Bank/BankSubjectRequestService.cs`:
  - `EraseOnceAsync`: talep okumasından ve denetimlerinden sonra açık işlem; `AcquireOrderedAsync([licenseId])`; satır okumaları kilitten sonra; her deneme kendi işlemi
  - meşgul → `ObifinValidationException(BankDecisionExclusiveLock.BusyMessage)`
  - `DecisionLockTimeout` özelliği; özet
- Tests: Modify `T/Services/Bank/BankSubjectRequestRelationalTests.cs` (S).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Ucustaki_degerlendirme_bitmeden_IBAN_talebi_baslamaz_soru_onerisiz()
[Fact] IBAN_talebi_ucustaki_Evet_bitince_yeni_bagi_ve_IBAN_durumunu_siler()
// Evet BankConfirm bağını ve durumu yazmış, HoldBeforeCommit; talep bekler; sonunda bağ 0, durum 0, ödeme kalır (Karar 12), satırın Actual'ı boş
[Fact] Ayni_lisansta_iki_ozetin_IBAN_talebi_eszamanli_biter_kisinin_onerisi_kalmaz()
// (koruma) iki özet, ortak kişi; ikisi de biter, kişinin önerisi kalmaz. İki talebin yazdığı eşleşme satırları kesişmez (satırlar yalnız kendi özetinin
// hareketlerinde, 283-289) ve öneri kuralı kalan bağı okumaz (boş küme, 320-321): bugünkü kodda da geçer; sıralamayı değil sonucu sabitler.
[Fact] Kilit_alinamazsa_talep_acik_kalir_hicbir_sey_silinmez_ileti_BusyMessage()
```
- [ ] **Step 2: Koş** — `S(BankSubjectRequestRelationalTests)`. Beklenen: koruma dışındakiler düşer.
- [ ] **Step 3: Uygula** — Karar 2 (tek lisans).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankSubjectRequestServiceTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("fix(kvkk): IBAN talebinin silmesinde lisansın karar kilidini özel al", <dosyalar>)`

**Prod:** canlı (merge'le): IBAN silmesi açık işlemde ve kilitle; prod'da karar yazımı yok.

### Task 10: Saklama: IBAN durumu 12 ay, "eşleşen" ölçütü, koşu kaydı ve 180. günün hareketsiz yaşayanları (4 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 5, 13 (bağ koşulu dahil), 15, 17 (hareketsiz yaşayanlar); Review Focus 4.

**Files:**
- Modify `LS/Services/Bank/BankOptions.cs`: `IbanStateRetentionMonths = 12` ve `DecisionEventRetentionMonths = 24`; 18-19 uyarısı iki yeni süreyi de sayar.
- Modify `LS/appsettings.json` 51-60.
- Modify `LS/Services/Bank/BankDataRetentionJob.cs`:
  - 3. adım `linked` 106-107
  - yeni 6. adım; `BankRetentionResult`'a `IbanStates`
  - `RecordRun` 132-133
  - özet 29-31, 42-43
- Tests: Modify `T/Services/Bank/BankDataRetentionJobTests.cs`, `T/Services/Bank/BankDataRetentionRelationalTests.cs`. Koşu kaydı metnini sabitleyen var olan iddialar çevrilir.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] IBAN_durumu_son_havaleden_12_ay_sonra_silinir_siniri_kalir()
// LastTransferAt = now − 12 ay − 1 gün silinir, − 12 ay + 1 gün kalır; imha lisans başına "BankIbanStates", ölçüt "LastTransferAt+12ay, bağ yok", tetik retention (özetin bağı yok)
[Fact] IBAN_durumu_silmesi_cekim_tabanina_bakmaz() // harekete bağlı değil
[Fact] Bagi_yasayan_ozetin_IBAN_durumu_LastTransferAt_eski_olsa_da_kalir()
// Karar 13 bağ koşulu: LastTransferAt = now − 13 ay, Disputed ve Shared; aynı (LicenseId, IbanHash) bağının LastConfirmedAt'i 2 ay önce (gölge tazeledi):
// durum satırı Disputed ve Shared ile kalır, imha kaydı yok. Bağ 12 aydan eskiyse aynı koşuda önce bağ (5. adım), sonra durum (6. adım) gider.
// Başka lisansta aynı özetin bağı durumu tutmaz (lisans × özet).
[Fact] Hareket_180_gunde_silinince_banka_odemesi_tahsis_bakiye_olay_ve_kargo_adimi_kalir_soru_duser()
// (koruma; §12 494, §15 599 "180. gün") T ve S (BankDataRetentionRelationalTests, gerçek FK'larla) ikisi de: 181 günlük hareket; Source = Bank ödeme,
// Kind = Payment tahsis, CustomerBalanceTransaction (bakiye satırı), Confirmed olayı (TxId = hareket), PaymentShipmentStep ve Awaiting eşleşme satırı tohumlanır.
// Saklama koşar: hareket ve eşleşme satırı (bekleyen soru) gider; ödeme, tahsis, bakiye satırı, olay ve kargo adımı aynen (olayın TxId'si ve
// ödemenin bağları değişmez). Kaskad ya da FK düşüşü kırmızı olurdu.
[Fact] Karari_onayli_satirin_aciklamasi_PaymentId_bos_olsa_da_kalir()
// Decision Approved / ClosedByReceipt, PaymentId ve Actual boş → açıklama kalır; Awaiting, Dismissed, Unmatched, Excluded'ınki 30. günde gider
[Fact] Kosu_kaydi_olcutu_sutun_sinirina_sigar()
// RecordRun ölçütü ≤ db.Model.FindEntityType(typeof(DataDestructionRecord))!.FindProperty("Criterion")!.GetMaxLength(); metin yeni biçim (Karar 13),
// harfle başlar (ilk karakter =, +, - ya da @ değil; CSV formül kuralı)
[Fact] Kosu_kaydi_SQL_Serverda_yazilir_uzunluk_tasmaz() // S: iş gerçek SQL Server'da koşar, run-completed satırı yazılır
// (koruma: bugünkü 79 karakter sığar; kırmızısı Step 3'ten sonra ölçüt geçici olarak eski biçimle iki süre eklenerek (≈ 112) alınır, çıktı commit gövdesine)
```
- [ ] **Step 2: Koş** — `T(BankDataRetentionJobTests)`, `S(BankDataRetentionRelationalTests)`. Beklenen: düşer; `Hareket_180_gunde_…` koruma olarak iki sağlayıcıda da geçer; `Kosu_kaydi_SQL_Serverda_…` bugün geçer (kırmızısı testin notundaki geçici bozmayla).
- [ ] **Step 3: Uygula** — Karar 13, 15. 6. adım `DeleteInBatchesAsync` kalıbıyla, `_db.BankIbanStates.Where(s => s.LastTransferAt < stateCutoff && !_db.CustomerIbanMemories.Any(m => m.LicenseId == s.LicenseId && m.IbanHash == s.IbanHash)).OrderBy(s => s.Id)` (`LastTransferAt` indeksi, `LicenseDbContext` 1433-1435; bağ koşulu Karar 13). Ölçüt metni `LastTransferAt+12ay, bağ yok`. 6. adım 5. adımdan (bağ) sonra koşar.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(DataDestructionDigestJobTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): IBAN durumunu son havaleden 12 ay sonra sil, eşleşen ölçütüne kararı ekle, koşu kaydını sütuna sığdır", <dosyalar>)`

**Prod:** canlı (merge'le, ilk 04:57 UTC koşusunda). Prod'da IBAN durumu satırı yok (merge öncesi sorgu 3): silinecek yok. Koşu kaydının ölçüt metni yeni biçime geçer (D1).

### Task 11: Saklama: olay 24 ay ve canlı banka ödemesinin istisnası (3,5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 5, 7, 14; Review Focus 4.

**Önce (kontrolcü):** sahip sorusu 4 (Karar 14) bu görev başlamadan sorulur ve cevabı Karar 14'e yazılır. Cevap gelene dek ve "2" cevabında görev aşağıdaki gibi uygulanır; "1" (düz 24 ay) cevabında istisna yüklemi, ikinci parti, `Canli_banka_odemesinin_…`, `Geri_alinan_…`, iki uçtan uca test yazılmaz (`BankEventRetentionRevertTests` oluşturulmaz); `Olay_saklama_sorgusu_SQLe_cevrilir` düz silme sorgusunu sınar; görev ≈ 2 sa.

**Files:**
- Modify `LS/Services/Bank/BankDataRetentionJob.cs`: yeni 7. adım, iki parti (silme; istisnanın kişi alanı); `BankRetentionResult`'a `DecisionEvents` ve `DecisionEventCustomers`; özet.
- Tests: Modify `T/Services/Bank/BankDataRetentionJobTests.cs`, `T/Services/Bank/BankDataRetentionRelationalTests.cs`; Create `T/Services/Bank/BankEventRetentionRevertTests.cs` (uçtan uca; `BankRevertTests` yardımcıları kopyalanır).

**Interfaces:** ikinci partinin (istisnanın kişi alanı) sorgusu `e.CreatedAt < cutoff && e.WpfCustomerId != null && HoldsLiveBankPayment` (boşaltılan alan süzgeçte: `PurgeInBatchesAsync`'in sözleşmesi, `BankDataRetentionJob` 193-194; yoksa her koşu aynı olaylara sahte `Nulled` kaydı yazar ve 500'den fazla satırda döngü bitmez). İstisna yüklemi tek yerde, `public static Expression<Func<BankDecisionEvent, bool>> HoldsLiveBankPayment(LicenseDbContext db)` (`Payments.Any(p => p.LicenseId == e.LicenseId ∧ p.Status == Approved ∧ (p.ApprovalSource == BankHuman ∨ p.ApprovalSource == BankAuto) ∧ (e.Action == SameAsBankPayment ? p.Id == e.RelatedPaymentId : e.Action == Confirmed ∧ p.Id == e.PaymentId))`). `Source` koşulu YOK: ölçüt `LockedApprovedBankPaymentAsync`'inkiyle aynıdır (Karar 14), "Evet" dekontu dahil.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Olay_24_aydan_sonra_silinir_siniri_kalir_imha_kaydi() // CreatedAt − 24 ay − 1 gün silinir, + 1 gün kalır; imha "BankDecisionEvents", ölçüt "CreatedAt+24ay"
[Fact] Canli_banka_odemesinin_SameAsBankPayment_ve_Confirmed_olaylari_kalir_musterisi_bosalir()
// ikinci koşu: aynı olaylar seçilmez, o hedef için imha kaydı yazılmaz
[Fact] Geri_alinan_banka_odemesinin_eski_olaylari_sonraki_kosuda_gider()
[Fact] Kargo_olaylari_24_ayda_gider_istisnaya_girmez() // TxId boş ShipmentBound
[Fact] 24_aydan_eski_onayin_geri_almasi_Ayni_odeme_dekontunu_yine_acar()
// uçtan uca: banka onayı + "Aynı ödeme" kapanışlı dekont, olaylar 25 ay geriye çekilir, saklama koşar, sahibin geri alması → dekont Pending
[Fact] 24_aydan_eski_Evet_dekontu_onayinin_geri_almasi_dekontu_acar_Disputed_yazar()
// uçtan uca: "Bu dekontu onayla" (Source Receipt, ApprovalSource BankHuman, Approved) + ona bağlı "Aynı ödeme" dekontu; hareket silinmiş (bağ kalır);
// olaylar 25 ay geriye çekilir, saklama koşar: Confirmed ve SameAsBankPayment kalır, WpfCustomerId null. Sahibin geri alması: "Evet" dekontu Pending'e döner,
// "Aynı ödeme" dekontu açılır, IBAN özeti Disputed (Confirmed.memoryId'den). Source = Bank yüklemiyle kırmızı.
[Fact] Olay_saklama_sorgusu_SQLe_cevrilir() // S: istisna yüklemi gerçek SQL Server'da; sonuç taze InMemory'ninkiyle BeEquivalentTo
```
- [ ] **Step 2: Koş** — `T(BankDataRetentionJobTests|BankEventRetentionRevertTests)`, `S(BankDataRetentionRelationalTests)`. Beklenen: düşer.
- [ ] **Step 3: Uygula** — Karar 14. İzlenen parti silmesi (InMemory `ExecuteDelete` desteklemez); lisans başına imha kaydı.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `T(BankRevertTests|BankDecisionMetricsTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): karar olaylarını 24 ay sonra sil, canlı banka ödemesinin durum olaylarını kişi alanı boşaltılmış tut", <dosyalar>)`

**Prod:** canlı (merge'le, 04:57 UTC). Prod'da olay yok (merge öncesi sorgu 2): silinecek yok.

### Task 12: Yaşam döngüsü: "Kaldır ve sil", hizmet sonu ve hesap reddinde IBAN durumu (4 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 16, 17; Review Focus 4.

**Files:**
- Modify `LS/Services/Bank/BankConnectionTerminator.cs`:
  - `BankRemovalResult` 20-23 ve `BankAccountRejectionResult` 69: sona `int IbanStates`
  - `Tally` 323-327
  - `DeleteLocalAsync` 406-409 yanına parti
  - günlük satırları 360-366, 647-648
  - `RejectAccountAsync` partisine Karar 16
- `LS/Pages/Admin/Obifin/Index.cshtml.cs` (457, 464, 524-525) ve `LS/Services/Bank/BankServiceEndPurgeJob.cs` 132: sayıyı gösterir.
- Tests: Modify `T/Services/Bank/BankConnectionTerminatorTests.cs`, `BankServiceEndPurgeJobTests.cs`, `BankConnectionTerminatorRelationalTests.cs`.

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Kaldir_ve_sil_lisansin_IBAN_durumlarini_siler_sayar_imha_kaydi() // Result.IbanStates, imha "BankIbanStates" tetik admin-remove
[Fact] Hizmet_sonu_IBAN_durumlarini_siler_olay_ve_BankFeedAlerts_kalir()
// olaylar ve BankFeedAlerts aynen; Payment, tahsis, bakiye satırı (CustomerBalanceTransaction) ve kargo adımı aynen (hareketsiz yaşar, §12 494, koruma kolu)
[Fact] Hesap_reddi_yalniz_o_hesaptan_gelen_ozetin_IBAN_durumunu_siler() // özetin bağı yalnız reddedilen hesabın hareketinden öğrenilmiş
[Fact] Hesap_reddi_baska_hesabin_bagi_kalan_ozetin_Disputed_satirini_silmez()
// (koruma: bugün red BankIbanStates'e dokunmaz, BankConnectionTerminator 568-650; kırmızısı Step 3'ten sonra bağ koşulu geçici kaldırılarak alınır)
// özetin hareketi yalnız reddedilen hesapta (başka hesabın hareketi 180. günde silinmiş), bağı başka hesabın hareketinden öğrenilmiş ve kalıyor:
// BankIbanStates satırı Disputed ve Shared ile kalır, LastTransferAt değişmez, imha kaydı yok (Karar 16 bağ koşulu)
[Fact] Hesap_reddi_baska_hesapta_hareketi_kalan_ozetin_son_havalesini_geri_ceker_bayraklar_kalir()
[Fact] Hesap_reddi_LastTransferAti_ileri_almaz() // (koruma) kalan hareketlerin en yenisi eski değerden yeniyse değişmez; kırmızısı Step 3'ten sonra "yalnız geri" koşulu geçici kaldırılarak alınır
[Fact] Yonetici_bildirimi_ve_hizmet_sonu_epostasi_IBAN_durumu_sayisini_tasir()
```
- [ ] **Step 2: Koş** — `T(BankConnectionTerminatorTests|BankServiceEndPurgeJobTests)`. Beklenen: düşer; iki koruma bugün geçer (kırmızıları notlarındaki geçici bozmayla, çıktı commit gövdesine).
- [ ] **Step 3: Uygula** — Karar 16, 17. Hesap reddinde kural partinin özetlerine uygulanır. Kalan hareket sorgusu reddedilen hesabın bütün hareketlerini dışlar (sonraki partide silinecek havale kalan sayılmaz; 605-606'nın kuralı). Kalan bağ sorgusu partinin bağ silmesinden sonra, aynı izleyicide (silinmek üzere işaretlenmiş bağ kalan sayılmaz) lisans × özet üstünden yapılır.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç ile `S(BankConnectionTerminatorRelationalTests|BankServiceEndPurgeJobRelationalTests)` ve `T(AdminObifinPageTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): Kaldır ve sil, hizmet sonu ve hesap reddinde IBAN durumunu sil ve imha kaydına yaz", <dosyalar>)`

**Prod:** canlı (merge'le). Yönetici ve hizmet sonu iletileri yeni sayıyı (0) gösterir. Prod'da IBAN durumu satırı yok.

### Task 13: Yayıncı silmesinde ödemesiz tahsis (2 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban; Karar 18.

**Files:**
- Modify `LS/Controllers/Customers/AdminCustomersController.cs`: `Purge` 179-191 arası (`licenseIds` 179-180'den sonra), imha 242-246, kayıttan sonra yeniden arama 284-298 deseni.
- `LS/Data/LicenseDbContext.cs` 1454-1456 ve `LS/Domain/PaymentExpectationAllocation.cs` 28-29 yorumları ("S4" → şimdiki zaman).
- Tests: Modify `T/Controllers/Customers/CustomerPurgeRelationalTests.cs` (85-101 yorumu; yeni test), `GdprFlowTests` (156-175).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Odemesiz_tahsis_lisansla_acikca_silinir_imha_kaydi()
// S: Waived ve OffBank (PaymentId null; CHECK DbC 1466-1468) + Kind Payment: 204; o lisansın tahsisi 0; imha Target PaymentExpectationAllocations RowCount 2
[Fact] Silme_kaydindan_sonra_yazilan_odemesiz_tahsis_yeniden_aranip_silinir() // S: lateProfiles testinin kalıbı
[Fact] Purge_kaydi_odemesiz_tahsisi_sayar() // T: GdprFlowTests Contains
```
- [ ] **Step 2: Koş** — `S(CustomerPurgeRelationalTests)`, `T(GdprFlowTests)`. Beklenen: düşer.
- [ ] **Step 3: Uygula** — Karar 18.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç (`Banka_onay_satirlari_lisansla_gider` koruma). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(kvkk): yayıncı silmesinde ödemesiz tahsisi açıkça sil ve imha kaydına yaz", <dosyalar>)`

**Prod:** canlı (merge'le). Prod'da ödemesiz tahsis yok (merge öncesi sorgu 4).

### Task 14: Son doğrulama, işletim notu, yorumlar ve `DecisionLayerReady` (3,5 sa)

**Bağlam (kontrolcü aynen ekler):** Global Constraints (tasarım alıntıları ve İşletim), Taban, "PR gövdesine"; Karar 1, 20, 21, 22.

**Files:**
- Modify `deploy/README.md` (S4 bloğu S3c bloğunun (802) altına). "Pilottan önce kapılar"ın koşul 2 maddesi (859-860) Step 6'da değişir, burada değil.
- Modify `T/Services/Bank/BankQuestionsDeployTests.cs`.
- Yorum taraması. Step 6'nın dosyaları ayrı.

- [ ] **Step 1: Düşen README testi** — `.And.Contain("Banka Faz 2 S4 tabanı", "geri alma bölümünde S4 bloğu olmalı")`; sonra yalnız S4 bloğunun metni alınır: `"Banka Faz 2 S4 tabanı"`'nın konumundan sonraki ilk `"> **Havale soruları"`'na kadar olan alt dizgi (S4 bloğu S3c bloğunun altına, o başlığın hemen önüne konur; başlık bulunamazsa test düşer, dosya sonuna uzanılmaz), ve onun üstünde `.Contain("Geri almadan önce", …).And.Contain("bank-questions disable --license <id> --apply", "S4 bloğu açık lisansın geri almadan önce kapatılmasını söylemeli")`. Neden: `bank-questions disable --license <id>` README'de zaten var (881-882) ve var olan test de onu arar (`BankQuestionsDeployTests` 74); bütün dosyada aranan iddia S4 bloğunun talimatını hiç sınamazdı. Son kalın `**UYARI` S3c'ninkidir (802); "sonraki `**UYARI`, yoksa dosya sonu" sınırı dizgiyi kill switch bloğuna (881-882) uzatır ve iddia yine boşa geçerdi. `T(BankQuestionsDeployTests)`. Beklenen: düşer.
- [ ] **Step 2: README** — **UYARI — Banka Faz 2 S4 tabanı (saklama, silme ve karar kilidi, spec 2026-10-10 §2.5, §12, §15).**
  - Göç yok. Otomatik geri alma S3c imajını çalıştırır.
  - **Geri almadan önce:** bir lisansta sorular açıksa (`SELECT Id FROM Licenses WHERE BankQuestionsEnabled = 1`) önce `bank-questions disable --license <id> --apply`. S3c imajında silme kilidi ve kilit altı kapı yok; açık lisansta silme ile karar yazımı yeniden yarışır.
  - Pencerede S3c imajı:
    - `DecisionLayerReady` false: yeni `enable --apply` reddedilir
    - saklama IBAN durumu ve olay silmez; S4 yeniden yayınlanınca ilk koşu yakalar
    - "Kaldır ve sil", hizmet sonu ve hesap reddi IBAN durumunu silmez
    - shopper silmesi ve IBAN talebi eski dar aramayla koşar; olayların kişi alanını boşaltmaz
    - birleştirici geçici kopyanın bağını yeniden taşır
    - yayıncı silmesi ödemesiz tahsisi silmez ve imha kaydına yazmaz; Licenses'a FK yok, lisans silinince satır yetim kalır (bugün satır yok, ilk yazan S5)
    - (yalnız Görev 8b uygulandıysa) IBAN talebinin öğretmez işareti kalır. S3c imajının öğretme kapısı onu sınar, ama `Disputed` ve son havale yazıcıları sınamaz
    - olayların `proposed` anahtarını S3c imajının ölçümü okumaz; boşaltılmış olayı önerisiz sayar
  - Pencere sayımı:
    - `SELECT COUNT(*) FROM DataDestructionRecords WHERE OccurredAt >= '<geri alma anı>' AND [Trigger] IN ('shopper-purge','customer-purge','subject-request','admin-remove','service-end','account-rejected')`
    - `SELECT COUNT(*) FROM PaymentExpectationAllocations a WHERE a.PaymentId IS NULL AND NOT EXISTS (SELECT 1 FROM Licenses l WHERE l.Id = a.LicenseId)` (yetim ödemesiz tahsis)
    - `SELECT COUNT(*) FROM BankIbanStates s WHERE s.LastTransferAt < DATEADD(month, -12, SYSUTCDATETIME()) AND NOT EXISTS (SELECT 1 FROM CustomerIbanMemories m WHERE m.LicenseId = s.LicenseId AND m.IbanHash = s.IbanHash)` (Görev 10'un bağ koşulu, Karar 13: bağı yaşayan özetin satırını S4 de silmez)
  - S3a ve S3b bloklarındaki "karar katmanı bu sürümde kapalı" cümleleri (719, 765) yalnız o imajlar için geçerlidir; S4'ten o imajlara dönülürse açılmış lisans açık kalır.
  - `T(BankQuestionsDeployTests)` geçer.
- [ ] **Step 3: Davranış ve yorum taraması**
  - `cd <WT> && git log --stat --format= origin/master..HEAD -- OrderDeck.App OrderDeck.Core OrderDeck.Licensing OrderDeck.Shared Extension web` boş.
  - `git grep -n "S4" -- OrderDeck.LicenseServer ':!*Migrations*'`: "S4'te" ve "S4 açar" cümlelerinin hepsi şimdiki zamana çevrilir, **`DecisionLayerReady`'yi anan cümleler HARİÇ** (sabit bu commit'te hâlâ false; onlar Step 6'da sabitle aynı commit'te değişir, yoksa sabit true olmadan "açıldı" diyen ara commit doğar: `BankQuestionsCommand.cs` 36-38, `PaymentExpectationReader` 231, README 859-860 ve Step 6'nın listesi). Başlıca yerler: `BankSubjectScrub` 19-20, 114, 207-209; `ShopperPurgeService` 207-208, 340, 352-353; `BankIbanState.cs` özeti; `LicenseDbContext` 1433-1435, 1454-1456; `BankSubjectRequestService` 234-235.
  - `git grep -nE "Bank decision refused under lock" -- OrderDeck.LicenseServer` yalnız `BankPaymentDecisionService`.
  - `git grep -n "BankIbanStates" -- OrderDeck.LicenseServer/Services` silen yerler: saklama, terminatör (iki yol), IBAN talebi.
  - `git grep -n "AcquireExclusiveAsync" -- OrderDeck.LicenseServer` yalnız `BankDecisionAppLock`, `BankDecisionExclusiveLock`, `ObifinConnectionService`.
- [ ] **Step 4: Commit** — `C("docs(bank): S4 geri alma penceresini işletim notuna yaz, S4 yorumlarını güncelle", <Step 1-3'ün dosyaları>)`. Step 6'nın README değişikliği bu commit'e karışmasın diye önce yapılır.
- [ ] **Step 5: Tam koşu ve SQL Server kanıtı** (`DecisionLayerReady` commit'inden ÖNCE)
  - `T(x)` süzgeçsiz: 0 hata. Yük altında düşen tek başına yeniden koşulur, sonuç yazılır.
  - `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet build OrderDeck.sln --nologo -c Release`: 0 hata, yeni uyarı yok.
  - Yerelde `S` (İşletim'deki iki yoldan biri). "S koşulmadı" bırakılmış görevlerin testleri burada zorunludur; yeşil olmadan PR hazır sayılmaz:
    - `BankDecisionSkeletonRelationalTests`, `BankConnectionTerminatorRelationalTests`, `ShopperPurgeServiceConcurrencyTests`
    - `BankSubjectRequestRelationalTests`, `BankDataRetentionRelationalTests`, `CustomerPurgeRelationalTests`
    - `CustomerIdentityMergerRelationalTests`, `BankEvaluationRelationalTests`, `BankDecisionLockRelationalTests`
    - `PanelBankTransferConfirmConcurrencyTests`, `BankServiceEndPurgeJobRelationalTests`, `BankQuestionsCommandRelationalTests`
    - göç testleri (değişmediklerini gösterir)
  - Düşen olursa düzeltme ayrı commit, burada, Step 6'dan önce. Step 6'nın commit'i ancak bu adım yeşilken atılır; ondan sonra düzeltme commit'i eklenmez (amend ve etkileşimli rebase yok).
- [ ] **Step 6: `DecisionLayerReady` (kendi commit'i, PR'ın SON commit'i)** — PR'ı açmadan `cd <WT> && git fetch origin && git log --oneline origin/master -20` ile S3c ve S3d'nin master'da, sabitin hâlâ false olduğu doğrulanır.
  - Sabit `true` yapılır (`BankQuestionsCommand.cs` 40). `RunAsync` 78'in sabiti geçirdiği satıra bakılır; test edilmiyor, S2a planı satır 54.
  - `S2a_surumunde_karar_katmani_kapali` (`BankQuestionsCommandTests` 239) `S4_ile_karar_katmani_hazir` olur, `BeTrue`.
  - README 846-847'deki "S2a'da `enable --apply` hep reddeder …" cümlesi kalkar. Yerine: "Koşul 2 kod sabitidir, S4'ten beri tutar; `--apply`'ı koşul 1 ve koşul 3 belirler".
  - README "Pilottan önce kapılar" 859-860'taki "karar katmanı bu sürümde (koşul 2; S4 açar, S3c ya da S3d daha geç birleşirse son birleşen)" maddesi "karar katmanı bu sürümde (koşul 2; S4'ten beri tutar)" olur.
  - Sabitin kendi özeti (`BankQuestionsCommand.cs` 36-38: "S2a'da kapalı … Pilottan önceki son sunucu PR'ı (S4) açar") "S4'ten beri tutar" diye güncellenir; erken `enable --apply` gerekçesi geçmiş zamana iner.
  - Sabiti yorumda anan yerler "hiçbir lisansta sorular açık değil" diye güncellenir:
    - sunucu: `PanelBankTransfersController` 62, `PanelPaymentExpectationsController` 33, `Domain/PaymentShipmentStep.cs` 81, `BankPaymentDecisionService` 388 ve 1639, `Expectations/PaymentExpectationReader.cs` 231
    - test: `LicensesSalesControllerTests` 483, `PanelBankTransfersControllerTests` 614, 898, 948, `PanelPaymentExpectationsControllerTests` 259, `BankDecisionDeadlockRelationalTests` 129
  - `T(BankQuestionsCommandTests|BankQuestionsDeployTests)` ve `S(BankQuestionsCommandRelationalTests)`: sabit değiştikten sonra yeşil olmalı. Düşen olursa düzeltme bu commit'e girer (commit henüz atılmadı); Step 5'in tam koşusu sabitin false olduğu ağaçta yapıldı, sabite bağlı kollar burada sınanır.
  - `C("feat(bank): karar katmanını hazır say (DecisionLayerReady)", <Step 6'nın dosyaları>)`.
  - Koşul merge anında da doğru olmalı (PR gövdesi "Merge'den önce").

**Prod:** canlı (merge'le). `enable` kuru koşusu "Koşul 2 … tutuyor" basar. `--apply` koşul 1 ve 3'e bağlıdır (Karar 21); hiçbir lisans kendiliğinden açılmaz.

## Sonraki PR'lara bırakılan (yazma)

- **`docs(bank)` işi:** tasarım metnine işlenecek kararlar.
  - §2.5: IBAN durumu IBAN talebinde silinir, sahip sorusu 8'in cevabı (Karar 11; "2" ise öğretmez işareti), hesap reddi kuralı (Karar 16), saklamanın bağ koşulu ("son havaleden 12 ay" cümlesinden ayrılış: bağı yaşayan özette bağla birlikte gider; Karar 13, sahip sorusu 9). §12 494 ile 499 netleşir: "shopper silmesinde kalır, IBAN talebinde ve yaşam döngüsünde silinir".
  - §2.6: `proposed` anahtarı (Karar 7).
  - §12:
    - 493: `Decision` ölçütü (Karar 15)
    - 494: olay 24 ay ve istisna (Karar 14); olay hizmet sonunda yaşar (sahip cevabına göre)
    - 498-502: arama kümesi, `WpfCustomerId`-yalnız kuralı (Karar 8); kimlik kuralının karar satırı madde 11 eşi (Karar 6; "`Unmatched`" cümlesi düşer)
    - 503: kişi kümesinin sınırı (Karar 10)
  - §15 S4 satırı: seçilen Seçenek A, iskeletin kilit sonrası okuması, durdurma ve hesap reddi kilidi (Karar 2-4); madde 11'in istisnası ve "yalnız kural yazınca" ölçütünün değişmesi (Karar 6); saat ≈ 52,5 ve "Etki".
  - Uygulamada verilen kontrolcü kararları: 24 (onayı kaldırılmış hesabın hareketi onay bağdaştırmasında aday değil), 26 (geçici kopyada bağın özetli kararsız satırı bağla kalır), 27 (3c sınırlı kümeyle), 31 (IBAN türevli önerinin olayları), 32 (dekont onayı onayı kaldırılmış hesabın sorusunu kapatmaz), 33 (ikinci jeton çakışması meşgul iletisi). Karar 3'ün gecikmeli bağdaştırma kapısı durdurmada savunma derinliğidir (karar içindeki plan kilit altında bağlantı hâlini okur; hesap reddinde karar 24 eler).
  - §18'e S4 planından gelen değişiklikler bölümü.
- **T1 metni (sahip, avukat):** gizlilik politikasının saklama satırlarına IBAN durumu son havaleden 12 ay (müşteri bağı yaşıyorsa bağla birlikte; Karar 13, sahip sorusu 9'un cevabına göre) ve karar olayı 24 ay (istisnasıyla, sahip sorusu 4'ün cevabına göre). `BankOptions` 18-19'un iki kopya kuralı; §12 510.
- **Erişim talebi (KVKK m. 11/1-b):** `FindAsync` ve CSV'ye IBAN durumu (Shared/Disputed/son havale ayı) ve karar sayısı, kimliksiz. Silmenin kapsamı genişledi; dışa aktarım ayrı iş. Spesin "IBAN talep aracına bağlanır"ı (§12 494) yalnız silme diye yorumlandı; sahip sorusu 7 PR gövdesinde, yani `DecisionLayerReady` commit'inden (PR'ın son commit'i) sonra sorulur; "alınsın" cevabında da en az kapsam (IBAN durumu ve karar sayısı, kimliksiz) bu PR'a değil, ayrı küçük işe girer (pilottan önce).
- **Gölge yolu ve yönetici elle eşlemesi ∥ silme:** iki yol işlemsiz ve kilitsiz koşar (`BankPaymentDecisionService` 2370, 497; `ShopperPurgeService` 605-618). Bayrağı kapalı lisansta da kalıntı `None` satır 180 güne dek silinen kişiyi önerebilir. Kapatmak gölge yolunu işleme ve paylaşımlı kilide sokar: prod davranışına dokunan ayrı iş. Aynı kilitsizlikten hesap reddiyle dar pencere: gölge yolu, reddin onay kaldırma adımından önce okuduğu hareketi bağlayıp `SourceBankTransactionId`'si FK'sız yetim bir `HumanApproval` IBAN bağı bırakabilir; bağ 12 aylık saklamaya dek kalır (kontrolcü kararı 24 yalnız aday seçimini kapatır).
- **Otomatik durdurmanın kilidi** (lisans bitişi; Karar 4).
- **Kimlik değişikliği sıfırlamasında IBAN durumu:** `ObifinConnectionService.ResetShadowData` IBAN hafızasını siler, `BankIbanStates`'i silmez. Bağ kalmadığından saklama en geç 12 ayda siler; tasarımın listesinde yok.
- **Kopyada kalan satırların okuyucuları:** Karar 9'un karar satırları ve kontrolcü kararı 26'nın kopyada kalan özetli gölge satırları yönetici "Banka eşleştirme" sayfasında adsız, `PaymentMatchMetrics`'te platformsuz; `PaymentMatcher.SamePersonAsync` kopyayı bulamaz. Okuyucuları asıl kayda çözmek ayrı iş.
- **Test temizliği:** `HoldBeforeCommit`'in dört kopyası (`ObifinConnectionServiceConcurrencyTests`, `BankConnectionTerminatorRelationalTests`, `BankSubjectRequestRelationalTests`, `ShopperPurgeServiceConcurrencyTests`) `T/TestHelpers`'a taşınır.
- **Olay tablosunda `CreatedAt` indeksi** (gerekirse): olay saklamasının gece taraması bugün önemsiz; tablo büyürse.
- **`BankFeedAlerts` hizmet sonunda** (sahip sorusu 1 "silinsin" derse): `BankServiceEndPurgeJob` ve "Kaldır ve sil" lisansın satırlarını da siler (S3c Karar 8).
- **S5:** ödemesiz tahsis yazıcısı lisansın varlığını kilitli okumayla sınasın. Lisans FK'sı yok; silmeyle yarışan INSERT yetim kalır. S4'ün kayıttan sonra yeniden araması dar pencereyi kapatır, yazıcının denetimi kalanını kapatır.
- **Temizlik:** `CustomerIdResolver.CopiesOfAsync` ile `BankSubjectScrub.WithMergedCopiesAsync` ikilemesi. Kanıtsız devralmadan sonra `ReproveLinksAsync`'in kestiği bağlantıda shopper'ın geçici kaydı hiçbir anahtarla bulunmaz (keşif B 1.4). Aynı (`Platform`, `IdentityKey`)'i başka bir shopper da beyan ettiyse silinen shopper'ın kendi geçici kopyası shopper silmesinde aranmaz (Karar 8'in (2) koşulu). Shopper hesabı olmayan müşteriyi silen yol (§12, kapsam dışı).
- **Saklamanın çakışma davranışı:** IBAN durumu partisinin jeton çakışması bugünkü gibi bütün işi düşürür (Karar 5). Gürültü olursa yalnız o parti ertesi güne bırakılır.
- **S6:** kill switch'in kilitli okuması (S3b Karar 27).
- **PİLOT (sahip):** `.env`'e `OrderDeck__Bank__MinClientVersion` (B-W1 sürümü), `enable` kuru koşusu, sonra `--apply`. T1 ve öbür §14 kapıları.

## PR gövdesine

**TASLAK**, taban `master`. S3c'nin deploy'u ve D sorguları temiz bittikten sonra merge edilir, başka PR'la art arda değil; merge'den önce aşağıdaki sorguların çıktısı beklenir. Sahibe bildirim:

- **Merge'le canlı:**
  - Müşteri uygulaması hesap silmesi (yönetici sayfası):
    - IBAN bağını, kararı, kopyaları gösteren gölge eşleşmelerin önerisini ve sonucunu (kontrolcü kararı 26 ile kopyada kalanlar dahil), kopya bağlarının özetli hareketlerinin açıklamasını ve kopyaların karar olaylarını birleştirilmiş kopyalarda da bulur. Elle eşleme denetimi de aynı sınırlı kümeyle aranır (kontrolcü kararı 27): başka bir hesabın asıl kayda birleşmiş geçici kaydının denetimi artık boşalmaz (master'dan beri sınırsızdı). Başka bir hesabın asıl kayda birleşmiş geçici kaydına dokunmaz. Aynı kullanıcı adını başka bir hesap da beyan ettiyse silinen hesabın kendi geçici kaydı da aranmaz (güvenli yön; bağ 12 ay saklamasıyla gider; sorgu 7(d)).
    - Silinen bağın IBAN'ından doğup kişinin öbür satırına giden önerinin karar olaylarının müşteri alanını da boşaltır (kontrolcü kararı 31).
    - Başka bir müşteri uygulaması hesabının dekontu silinen müşteri kaydını gösteriyorsa yalnız o bağ silinir; ad ve dosya kalır. O dekontun güncelleme anı ilerler (`StampPaymentsAtSave`): değişiklik WPF ve panel senkronuna iner. Yeniden denemede dekont başka bir müşteriye bağlanmış bulunursa bağ koparılmaz (kontrolcü kararı 29). Hesabı olmayan eski akış dekontu silinen müşteri kaydını gösteriyorsa ad ve dosyasıyla silinir (sorgu 6).
    - Kilitten sonra ilk kez görülen dekont dosyası temizlik kuyruğuna "kilitten sonra bulundu" satırıyla girer (anahtar başına tek satır). Yönetici sonuç notunda iki yeni cümle: shopper'sız ya da başka hesaba ait ödemelerin müşteri bağı ve karar olaylarının müşteri alanı.
    - İşlem lisansın banka karar kilidini alır. Kilit 30 sn'de alınamazsa, veritabanı kilitlenmesi ikinci kez olursa ya da kayıt yeniden denemede de eşzamanlı yazımla çakışırsa (kontrolcü kararı 33) 500 yerine "yeniden deneyin" iletisi çıkar, talep açık kalır (bugün kilitlenmede ve ikinci çakışmada sayfa hata verir). Baştan denemeden sonra talebin işlendi kaydı ve notu yazılır (kontrolcü kararı 28).
  - IBAN silme talebi: IBAN'ın durum satırını siler, kararları kişinin öbür satırında ve kopyanın asıl kaydında da arar; o satırlarda (gölge satırlar dahil) kararın müşterisini ve IBAN doğrulama işaretini boşaltır, gölge ölçümünde bu satırların platform kırılımı "bilinmeyen"e geçer. Bu IBAN'ın hareketlerinde asıl kayda birleşmiş geçici kopyayı taşıyan karar olayının ve elle eşleme denetiminin müşteri kimliğini de boşaltır. Lisansın karar kilidini özel alır: meşgulse "yeniden deneyin" iletisi (`BusyMessage`), kilitlenme kurbanı olursa (1205) bir kez baştan dener, ikincide ileti (bugün 500). Sonuç metni (talebin kapanış metni) IBAN durumu satırlarını, karar olaylarını, dekontu ve havale onayını ayrı sayar; bildirim metni (`OtherCopiesNotice`) havale onayıyla açılan ödeme kaydının müşteri bağının da silinmediğini söyler. Erişim tarafı (sayfa, CSV) havale onayının banka satırını bağlı dekont saymaz (kontrolcü kararı 30; CSV'deki "ad ve dosya bu dosyada yok" yanlış bilgisi düzelir).
  - Saklama işi 04:57 UTC'de IBAN durumunu son havaleden 12 ay sonra (IBAN bağı yaşıyorsa bağla birlikte), karar olaylarını 24 ay sonra siler (istisna: "Sahip soruları" 4). Koşu kaydının metni kısalır, çünkü eski biçim iki süre eklenince sütuna sığmazdı; harfle başlar (imha özetinin CSV'si).
  - "Kaldır ve sil", hizmet sonu ve hesap reddi IBAN durumunu da siler. Durdurma, "Kaldır ve sil" ve hesap reddi ilk adımda lisansın karar kilidini alır.
  - Onayı kaldırılmış hesabın hareketi (sorular kapalıyken de) onay bağdaştırmasında ve gap çözümünde aday değil (kontrolcü kararı 24): bağlanmaz, IBAN öğretmez; tek adayı elenen dekont "aday yok" gap'ine düşer; başka dekontun adayını belirsizliğe düşürmez. Sorgu k24a/k24b: bugün böyle hareket yok.
  - Müşteri birleştirmesi ve devralma, uygulamanın açtığı geçici kaydın IBAN bağını asıl kayda taşımaz. **Gölge önerisi değişir:** bugün taşınan bağ asıl kayıtta sayılıyor ve onun o IBAN'dan sonraki havalelerine IBAN önerisi üretiyor; bundan sonra bağ geçici kopyada kalır, sayılmaz, öneri kaybolur (kanıtsız kişinin havalesinden öğrenilmiş bağ asıl kayda geçmesin; S2b göç kuralı). Kararsız eşleşme satırları bugünkü gibi taşınır; **yalnız hareketinin IBAN özeti kopyada kalan bir bağın özetine eşit olanlar bağla birlikte kopyada kalır** (kontrolcü kararı 26): bunlar yönetici "Banka eşleştirme" sayfasında adsız, gölge ölçümünde "?" platformuyla görünür ve gap çözümünü etkiler ("Bilgi"). Birleştirme işinin kuru koşusu ve `merge-customer-identities` CLI'ı aynı kuralla sayar (kontrolcü kararı 25). Birikimli üst sınırı sorgu 7'de.
  - Yayıncı silmesi ödemesiz tahsisi siler; prod'da yok.
  - `DecisionLayerReady` açılır: kod kapısı kalkar, hiçbir lisans kendiliğinden açılmaz (aşağıda).
- **Prod'da uyku:** karar iskeletinin kilit sonrası okuması ve kilit altı kapısı, olayların `proposed` anahtarı, kimlik kuralının karar satırı, dekont onayının soru kapanışında onayı kaldırılmış hesabın elenmesi (kontrolcü kararı 32; soru yalnız sorular açık lisansta kapanır). Sorular açık lisans, karar satırı, olay ve IBAN durumu yok (sorgu 1-3).
- **`DecisionLayerReady` açıldı:** `bank-questions enable` artık iki koşula bakar: satış senkronu On (koşul 1) ve `Bank:MinClientVersion` (koşul 3). Prod `.env`'inde ikincisi yoksa `--apply` yine reddeder (sorgu 9). Pilotun tek teknik kapısı artık `.env` satırı ve `--apply` adımıdır. Geri almadan önce açık lisans `disable` ile kapatılır (README "Banka Faz 2 S4 tabanı").
- **Sahip soruları** (spesin varsayılanı uygulandı; cevap farklıysa küçük ayrı iş; numaralar plan ve kod yorumlarındaki "sahip sorusu N" ile aynı; 2 bilgi, 8 cevaplandı, ikisi aşağıda):
  - **1. Olay ve bekçi bildirim satırları (`BankFeedAlerts`), hizmet sonu ve "Kaldır ve sil"de:** varsayılan ikisi de **yaşar** (olay yalnız kimlik taşır, §12; bekçi satırı lisans başına en çok üç, kişi alanı yok, S3c bunu senin seçimine bıraktı). Olay silinsin mi, bekçi satırları silinsin mi?
  - **3. Kimlik kuralının karar satırı:** bekleyen soru, önerisi silinen müşteriyse **kalır**, önerisiz sorulur, revizyon artar. 30.11 kararınla aynı kural; tasarımdaki eski "eşleşmemişe düşer" cümlesi yerine. Değiştirmek istersen tek yöntem.
  - **4. Olay saklaması:** uygulamadan ÖNCE soruldu (Karar 14, Görev 11'den önce, "1 mi 2 mi"; 12.12 soruldu, cevap yok) → **istisna (2) uygulandı** (`5721003b`). 24 ay; istisna: hâlâ bankadan onaylı ödemenin (havaleyle açılan ödeme ya da havaleyle onaylanan dekont, "Bu dekontu onayla") "Aynı ödeme" ve onay olayları müşteri alanı silinerek kalır. Yoksa 24 aydan eski bir onayı geri aldığında "Aynı ödeme" dekontları yeniden açılmaz. **Pratik sonuç:** bankadan onaylı ödemelerin neredeyse hepsi onaylı kalır, yani `Confirmed` ve `SameAsBankPayment` olayları fiilen süresiz yaşar (kişi alanı boşaltılmış); 24 ay pratikte değerlendirme, ret, geri alma ve kargo olaylarına uygulanır. İstisnadaki olayda doğrudan kişi alanı yok (`SameAsBankPayment` ayrıntı yazmaz; `Confirmed` yalnız karar, revizyon, tür, tutar, kargo nedeni ve ödeme/beklenti/bağ Id'lerini taşır); Id'ler üzerinden takma adlı bağ kalır (T1 metni bunu anmalı). Avukat "düz 24 ay" derse küçük ayrı iş (tek yüklem).
  - **5. IBAN talebinde havaleyle onaylanmış ödemenin müşterisi:** kalır (dekont kuralının eşi; bildirimde gerekçeli kısmi ret). Avukatla.
  - **6. "Müşteri ödemesi değil / Diğer" notu** (tek serbest metin): spes gereği hareketle 180. günde gider. IBAN talebinde ve hesap silmesinde hemen silinsin mi? Varsayılan: dokunulmaz.
  - **7. IBAN talebinde erişim (KVKK m. 11/1-b):** tasarım IBAN durumunun ve karar olaylarının "IBAN talep aracına bağlanır" dediği yeri yalnız silme diye yorumladım. Talep aracının erişim ve dışa aktarım tarafına (IBAN durumu, karar sayısı; kimliksiz) bu PR'da dokunulmadı. Pilottan önce eklensin mi? "Evet" derse ayrı küçük iş olur (bu PR'ın son commit'i kapıyı açan commit; ardına görev eklenmez). Avukatla.
  - **9. IBAN durumunun saklaması:** tasarım "son havaleden 12 ay" der. Uygulanan: o IBAN'ın müşteri bağı hâlâ yaşıyorsa durum satırı (paylaşımlı ve itirazlı işaretleri) bağla birlikte, bağın 12 ayı dolunca gider. Neden: sorular uzun süre kapalı kalan lisansta bağ yaşarken itiraz işareti düşer, sorular yeniden açılınca otomatik onayın freni kaybolurdu (hesap reddindeki kuralın eşi). Düz 12 ay istersen küçük ayrı iş (tek koşul).
- **Cevaplananlar:**
  - **8. Silinen IBAN'a sonradan verilen "Evet":** uygulamadan ÖNCE soruldu (Karar 11, Görev 8'den önce, "1 mi 2 mi"). Cevap (11.12): **1**. İşaret yok, Görev 8b uygulanmadı: o IBAN'lı eski havaleye taze "Evet" bağı yeniden öğretir, onaylı eski havalenin geri alınması `Disputed` IBAN durumunu yeniden yaratabilir ("Bilgi").
- **Bilgi:**
  - TL dışı havale (eski sahip sorusu 2, soru değil): sorgu 5 (11.12) yalnız TL gösterdi (Karar 8). PR #571'in "kalsın" kararı geçerli: TL dışı havale shopper silmesinin kullanıcı adı aramasına girmez, IBAN talebine girer; koruma testi sabitler. Merge'den önce sorgu 5 yeniden bakılır; TL dışı satır çıkarsa merge durur ve sana sorulur.
  - Banka satırının müşterisi hesap silmesinde boşalır (S3b'de bildirildi, itiraz yok).
  - Hesabı olmayan eski akış dekontunun gönderen adı silmede boşalınca (Karar 8 (iii)) o adla doğrulanmış eski bağ dekont kararında (Karar 4(4)) doğrulanmamış görünür ve çözülür (PR #577 kalıntısı, "S4 silme genişlemesi"); silinen kişinin adı kanıt olarak kalamaz. Prod'da sorgu 6 = 0 ve karar satırı yok.
  - "Kişinin öbür satırı" form telefonuyla kurulmuş gruptan gelir; yanlış gruplanmış iki kişide fazladan kararın müşterisi silinebilir. Matcher'la aynı sınır.
  - Gölge eşleştirme ve yönetici elle eşlemesi silmeyle yarışabilir: 180 güne dek kalıntı öneri (ayrı iş).
  - Lisans bittiğinde bağlantıyı kendiliğinden durduran yol (çekim işi) karar kilidini almaz: tam o anda uçuşta olan tek karar yazılabilir, sonrakileri kilit altındaki kapı durdurur (ayrı iş). Yönetici durdurması, "Kaldır ve sil" ve hesap reddi kilitlidir.
  - `BankFeedAlerts` hizmet sonunda kalır (S3c; sahip sorusu 1).
  - Geçici kopyada kalan karar satırı (`Decision ≠ None`) yönetici "Banka eşleştirme" sayfasında adsız, gölge ölçümünde platformsuz görünür (okuyucular kopya süzgeçli). Prod'da karar satırı yok; okuyucuları asıl kayda çözmek ayrı iş (Karar 9).
  - Kontrolcü kararı 26'nın kopyada kalan özetli gölge satırları prod'da OLUŞUR (merge'den sonraki birleşmelerde): yönetici sayfasında adsız, ölçümde "?" platformu. `PaymentMatcher.SamePersonAsync` kopyayı bulamaz, bu yüzden birleşmeden önce geçici kayda elle eşlenmiş (karar verilmiş, ödemesiz) satırda asıl kaydın aynı tutarlı dekontu otomatik bağlanmaz, gap açık kalır (ihtiyatlı yön; yönetici kaldırıp asıl kayda yeniden eşleyebilir). Kopyada kalan bekleyen soru WPF ve panelde adsız, platformsuz öneriyle görünür, bekleyen siparişleri boştur; "Evet" doğru kişiye (asıl kayıt) yazar ama ölçümde başka müşteri / çelişki sayılır.
  - Kopyada kalan bağ IBAN durumunu da tutar (Karar 13 harfiyen; güvenli yön, sınırlı).
  - IBAN talebinden sonra o IBAN'lı eski havaleye taze "Evet" bağı yeniden öğretir; onaylı eski havalenin geri alınması `Disputed` IBAN durumunu yeniden yaratabilir (Karar 11, sahip sorusu 8 = 1).
  - IBAN talebi bu IBAN'ın hareketlerinde, asıl kayda birleşmiş başka hesabın geçici kopyasını taşıyan olayın ve elle eşleme denetiminin müşteri kimliğini de boşaltır; eşleşme satırı kopyada kalır (Karar 9). Yalnız talep edenin kendi hareketleri; ters yön KVKK eksiği doğururdu.
  - Kimlik kuralının boşalttığı kararlı satırda (gölge dahil) öneri kuralı IBAN desteğini de boşaltır; okuyucusu yalnız bekleyen soruda "Hayır" olduğu için görünür etki yok (spes §16-10/11 ile uyumlu).
  - Önceden silinmiş bir hesabın asıl kayda birleşmiş geçici kopyası sonraki silmede temizlenir; imha kaydı sonraki silmenin `SubjectId`'sine yazılır.
  - Bilinçli kalıntı (sahte hesap kenarı, Karar 8'in ikinci koşulu + Karar 9): başka bir hesabın (beklemedeki ya da kanıtsız dahil) aynı platform ve kullanıcı adı anahtarlı bağlantısı varsa geçici kopya K silmede aranmaz. K'nın bağı (12 ay), K'yı gösteren karar ve gölge satırları (en çok 180 gün), K'yı taşıyan olaylar (24 ay) ve elle eşleme denetimi (24 ay) kalır; sahte hesap kurbanın kullanıcı adını beyan ederek bunu tetikleyebilir. Telafi: IBAN talebi K'daki bağı ve satırları bulur.
  - Gölge yolu kilitsizdir: hesap reddiyle dar pencerede `SourceBankTransactionId`'si FK'sız yetim bir `HumanApproval` IBAN bağı kalabilir, 12 aylık saklamaya dek (kontrolcü kararı 24 aday seçimini kapatır, kilitsizliği değil; "Sonraki").
  - Kilit altında `GaveUp` dönen değerlendirme 1b'de her taramada yeniden denenir (yalnız hesap reddinin silme partileri yarıda kalırsa); hata sayılmaz, bedeli günlük satırı ve boş deneme.
  - Meşgul iletisi (`BusyMessage`) "işlem yapılmadı" der; shopper silmesinde R2 dosyaları kilitten önce silinmiş olabilir, yeniden silme tamamlar. Meşgul yolunda iç istisna taşınmaz: zaman aşımı ve kilit hataları ayırt edilmez, hepsi meşgul. 1205 yolu yalnız benzetimle (komut kancası) sınandı; gerçek 1205'te EF savepoint geri sarması düşer ve yutulur, işlem atılır, döngü baştan denemeye girer (denetçi inceledi: yanlış veri ya da çift kayıt yok).
  - Kilit beklerken shopper silmesinin arama kümesi daralırsa eski akış dekontunun (Karar 8 (iii)) dosyası silinmiş, satırı boşaltılmamış kalabilir (imha kaydı var; çok dar).
  - Özel kilidin tutulma süresi: çok lisanslı silmede lisans başına en çok 30 sn; karar yazarları 2×5 sn bekleyip `GaveUp`/409 alır, Hangfire yeniden dener; 30 sn yalnız yönetici HTTP isteklerinde.
  - Saklama işi kilitsiz: IBAN durumu partisinin yarışını kaybederse iş düşer, e-posta gider, kalan adımlar ertesi gece koşar (veri bozulmaz).
  - Hesap reddinin onay sayfasındaki ileti (`RejectConfirmMessage`, Obifin sayfası) silinenleri sayarken IBAN durumunu anmıyor ("Kaldır ve sil"inki "bütün banka verisi" der, kapsar). Prod'da IBAN durumu 0.
  - Gizlilik politikası (§5) IBAN durumunun 12 ayını ve karar olayının 24 ayını henüz anmıyor; prod'da ikisinin de satırı 0. T1 pilottan önce ("Sonraki").
- **Saat:** tasarım 18, plan **52,5** (kesin: Görev 8b uygulanmadı, sahip sorusu 8 = 1; olay istisnası uygulandı, sahip sorusu 4 cevapsız); "Saat denetimi". §15 ve "Etki" ayrı `docs(bank)` işinde.
- **Kararlarım:** "Sonraki"deki `docs(bank)` maddesi. En önemlileri Karar 2 (silme kilidi; kilitlenme kurbanında tek baştan deneme), 3 (kilitten sonra yeniden okuma), 6 (madde 11'in istisnası, PR #577 devri), 8 (arama kümesinin geçici kopya sınırı), 9 (geçici kopyanın bağı; gölge önerisi değişir), 13 (IBAN durumunun bağ koşulu; sahip sorusu 9) ve 14 (olay istisnası; sahip sorusu 4). Uygulamada verilen kontrolcü kararları 24-33 "Kararlar"ın sonunda.
- **Merge'den önce** (salt okunur, sen koşarsın; S3a gövdesindeki tek parça `sqlcmd` biçimi, SA parolası okunmaz; günlük komutu VPS'te tek satır):
  1. `SELECT COUNT(*) FROM Licenses WHERE BankQuestionsEnabled = 1` = 0
  2. `SELECT COUNT(*) FROM BankDecisionEvents` = 0 (`proposed` geri doldurması gerekmez)
  3. `SELECT COUNT(*) FROM BankIbanStates` = 0 (bilgi)
  4. `SELECT COUNT(*) FROM PaymentExpectationAllocations WHERE PaymentId IS NULL` = 0
  5. `SELECT Currency, COUNT(*) FROM BankTransactions GROUP BY Currency` (TL dışı satır var mı). **Uygulamadan önce koşulur** (Karar 8; sonuç orada); merge'den önce yeniden bakılır.
  6. `SELECT Source, COUNT(*) FROM Payments WHERE ShopperId IS NULL AND WpfCustomerId IS NOT NULL GROUP BY Source` (eski akış dekontu `Source = Receipt`; Karar 8 (iii)). **Uygulamadan önce koşulur** (sonuç Karar 8'de); merge'den önce yeniden bakılır.
  6b. Karar 8 (ii)'nin tavanı (bilgi): başka hesabın dekontu olup müşteri kaydı kendi hesabının bağlantısında olmayan ya da başka bir hesabın bağlantısının da gösterdiği ödeme; shopper silmesinde yalnız müşteri bağı boşalabilecek ve güncelleme anı ilerleyecek satırların üst sınırı: `SELECT COUNT(*) FROM Payments p WHERE p.ShopperId IS NOT NULL AND p.WpfCustomerId IS NOT NULL AND (NOT EXISTS (SELECT 1 FROM ShopperBroadcasterLinks l WHERE l.LicenseId = p.LicenseId AND l.ShopperId = p.ShopperId AND l.WpfCustomerId = p.WpfCustomerId) OR EXISTS (SELECT 1 FROM ShopperBroadcasterLinks l WHERE l.LicenseId = p.LicenseId AND l.ShopperId <> p.ShopperId AND l.WpfCustomerId = p.WpfCustomerId))`
  k24a. `SELECT COUNT(*) FROM BankAccounts WHERE ApprovedAt IS NULL` = 0 (kontrolcü kararı 24'ün eleyeceği hesap; 11.12'de 0)
  k24b. `SELECT COUNT(*) FROM BankTransactions t JOIN BankAccounts a ON a.LicenseId = t.LicenseId AND a.ObifinAccountId = t.ObifinAccountId WHERE a.ApprovedAt IS NULL` = 0 (onayı kaldırılmış hesabın hareketi; 11.12'de 0)
  7. Karar 9'un etkisinin boyu (bilgi, **birikimli üst sınır**). Bugünkü birleştirici bağı asıl kayda taşıdığı için kopyada kalan bağ sayısı geleceği ölçmez. Birleşme anı projeksiyonda tutulmaz: iki birleşme yolu da kopyanın `UpdatedAt`'ini KORUR (`LicensesWpfCustomersSyncController` 587-588, devralma; `CustomerIdentityMergeJob` 60-62), `WpfCustomerProjection`'da başka an sütunu yok (128). Bu yüzden zaman penceresi kurulamaz; ölçü bütün zamanların geçici kopya birleşmeleri ve onların asıl kaydındaki bağlardır:
     - (a) birleşmiş geçici kopya (bütün zamanlar): `SELECT COUNT(*) FROM WpfCustomerProjections WHERE CreatedByShopper = 1 AND MergedIntoId IS NOT NULL`
     - (b) onların asıl kaydındaki bağ (üst sınır: birleşmeden sonra kanıtlı yoldan öğrenilmiş meşru bağları da sayar; S4'ten sonra kopyada kalacak türün tavanı): `SELECT COUNT(*) FROM CustomerIbanMemories m JOIN WpfCustomerProjections c ON c.LicenseId = m.LicenseId AND c.MergedIntoId = m.WpfCustomerId WHERE c.CreatedByShopper = 1`
     - Gelecekteki hızın kabası: günlükte birleştirme işinin ve senkronun devralma sayısı (`takenOver`) son 30 gün, varsa.
     - (c) bugün kopyada duran bağ (taban): `SELECT COUNT(*) FROM CustomerIbanMemories m JOIN WpfCustomerProjections c ON c.LicenseId = m.LicenseId AND c.Id = m.WpfCustomerId WHERE c.CreatedByShopper = 1 AND c.MergedIntoId IS NOT NULL` (müşteri kimliği projeksiyonda `Id`, `WpfCustomerProjection.cs` 13)
     - (d) aynı anahtarlı birden çok birleşmiş geçici kopya (Karar 8'in iki istisnası, at-twins ve A5c öncesi; bilgi): `SELECT LicenseId, Platform, IdentityKey, COUNT(*) FROM WpfCustomerProjections WHERE CreatedByShopper = 1 AND MergedIntoId IS NOT NULL GROUP BY LicenseId, Platform, IdentityKey HAVING COUNT(*) > 1`. Satır çıkarsa Karar 8'in (2) koşulu o anahtarlarda kopyaları dışarıda bırakır; sonuç yalnız kalıntının boyunu söyler.
  8. `SELECT TOP 1 MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC` = `20261211002200_BankFeedAlertsS3c` (S3c deploy'u bitti; S4 göç eklemez)
  9. VPS'te `grep -c '^OrderDeck__Bank__MinClientVersion=..*' <compose klasörü>/.env` (0 bekleniyor; 1 ise deploy'dan sonra `enable --apply` koşul 1 tutan lisansta başarılı olabilir, bunu bil)
  10. günlük tabanı, merge'den hemen önce: `for s in "Banka veri saklama" "Bank decision refused under lock" "DbUpdateConcurrencyException"; do printf '%s: ' "$s"; docker logs orderdeck-license --since 24h 2>&1 | grep -c "$s"; done`
  - Ek olarak merge anında (kontrolcü): `origin/master` S3c'yi ve S3d'yi içeriyor ve sabit orada hâlâ false.
- **Deploy'dan sonra:**
  - (D1) ilk 04:57 UTC'den sonra: `SELECT TOP 1 Criterion FROM DataDestructionRecords WHERE Action = 'run-completed' AND Target = 'bank-data-retention' ORDER BY OccurredAt DESC`. Yeni biçimdir (`işl.+180g / ham 30g / … / IBAN durumu 12ay / olay 24ay / çekim+7g`; harfle başlar). Hangfire `bank-data-retention` Succeeded.
  - (D2) `SELECT Target, SUM(RowCount) FROM DataDestructionRecords WHERE OccurredAt >= '<deploy anı, UTC>' AND Target IN ('BankIbanStates','BankDecisionEvents','BankDecisionEvents.WpfCustomerId','PaymentExpectationAllocations','Payments.WpfCustomerId') GROUP BY Target`. Satır yok, ya da yalnız bir silme talebinden gelen `Payments.WpfCustomerId`.
  - (D3) gerçek etki: deploy'dan sonraki ilk müşteri hesabı silmesi ve ilk IBAN talebi (sen basarsın) hatasız biter; imha kaydı talep kimliğiyle yazılır.
  - (D4) (10)'un komutu ~24 saat sonra. "Bank decision refused under lock" 0; çakışma sayısı (10)'daki düzeyde.
  - (D5) konteynerde `bank-questions enable --license <bir lisans>` kuru koşusu (`--apply` YOK). "Koşul 2 … tutuyor" basar; koşul 3 (9)'un sonucuna göre.
- **Plan gereği değişen ve plandan sapan testler:**
  - `Silme_onerisiz_sorunun_IBAN_kanitini_kimlik_kurali_bosaltir_nedenler_ve_revizyon_kalir` silindi (Karar 6 davranışı ters çevirdi) → `IBAN_talebinde_onerisiz_kanitli_soru_IBAN_nedenleri_iner_revizyon_bir_kez_artar`.
  - `Silme_kisinin_obur_satirina_kararli_satirin_IBAN_destekli_onerisini_de_bosaltir_karar_ve_olcum_kalir` → `Silme_kisinin_obur_satirindaki_kararli_satirin_kararini_ve_IBAN_destekli_onerisini_bosaltir_durum_ve_olcum_kalir` (Karar 10: kişi kümesindeki satırın kararı da boşalır).
  - `Silme_gercek_SQL_Serverda_cevrilir_ayni_anda_ikinci_silme_geri_alinir_tek_kayit_kumesi_kalir` (IBAN talebi, Karar 2): ikinci silme artık ilkinin kilidinde bekler, kazanan ilk silmedir.
  - `Kilitlenme_kurbani_IBAN_talebi_bir_kez_bastan_dener_sayfa_kapatir_ikincide_BusyMessage` (plandan sapan, eklemeli): 1205'te tek baştan deneme IBAN talebine de genişletildi; eskiden 500.
  - `Yeniden_denemede_ikinci_kez_carpisirsa_istisna_yukari_gider_hicbir_sey_yazilmaz` → `Yeniden_denemede_ikinci_kez_carpisirsa_BusyMessage_hicbir_sey_yazilmaz` (kontrolcü kararı 33).
  - `WpfCustomerSyncRetryTests.Iban_tekiline_eszamanli_ogretilen_cift_yeniden_denemede_tekillesir_200` (S3b Karar 21'in SQL kanıtı) özgün adıyla yeni kopya (`newAliases`) yolundan, geçici olmayan asıl kayıt ve yapay yetim bağla yeniden kuruldu: Karar 9'dan sonra geçici kopyanın bağı taşınmadığı için eski kurulum tekile çarpmıyordu; `Devralmada_gecici_satirin_bagi_tasinmaz_IBAN_tekiline_carpmaz_200` Karar 9'un kanıtı.
  - "(koruma)" etiketli olup eski kodda kırmızı olanlar (plan gereği yeni davranış): `Baska_shopperin_gecici_kopyasi_asil_kayda_birlesmis_olsa_da_bagi_karari_olayi_ve_dekont_bagi_kalir` Kol 2 ve `Silme_once_commit_ederse_Evet_CustomerPurged_odeme_ve_bag_yok` (RCSI'da commit edilmemiş silme görünmüyordu).
  - Görev 1 Step 0'ın dekont onayı testi `BeOneOf(NotPending, Conflict)` yerine `Be(NotPending)` iddia eder (kilitten sonraki izlemesiz okuma reddi görür, yeniden denenecek çakışma doğmaz).
- "Bu PR'ın merge'ü prod deploy'dur: yayın penceresinin dışında merge edilmeli."

## Saat denetimi

Görevler: 5 + 3 + 3 + 2,5 + 2,5 + 5,5 + 8 + 3,5 + 2,5 + 4 + 3,5 + 4 + 2 + 3,5 = **52,5**. Tasarımın tahmini 18 (§15 S4 satırı; §18.7 satır 13'te 16 → 18). Fark +34,5, üç kovada. Plan düzeltici tur 1 +3,5 ekledi (Görev 1 +1, 2 +0,5, 6 +0,5, 7 +0,5, 11 +0,5, 12 +0,5). Tur 2 net +2 (Görev 1 +0,5 dekont onayının `AsNoTracking` okuması ve ret testi; 3 +1 madde 11'in istisnası; 5 +0,5 gölge satırın taşınması ve sorgu; 7 +1 kilitten sonraki okuma, yeni anahtar kuyruğu, sınıflı yeniden deneme ve sıralı kilit kancası; 8 −1 öğretmez işareti koşullu Görev 8b'ye). Tur 3 +2,5 (Görev 6 +0,5 arama kümesinin geçici kopya sınırı ve iki shopper'lı koruma testi; 7 +0,5 yeni anahtar kuralının tekil kuyruk satırı ve S testi, +0,5 kilitlenme kurbanında tek baştan deneme ve S testi; 10 +0,5 180. günün hareketsiz yaşayanları testi (T ve S), +0,5 IBAN durumunun bağ koşulu ve testi). Tur 4 +0,5 (Görev 7: baştan denemenin izleyici kuralı ve olay ∥ saklama yeniden denemesi, testiyle). Tur 5 +0,5 (Görev 6: geçici kopya sınırının ikinci koşulu (başka shopper'ın aynı anahtarlı bağlantısı) ve koruma testinin üç kolu). Koşullu değişiklikler toplama girmez: sahip sorusu 8 "2" ise Görev 8b +1 (Karar 11); sahip sorusu 4 "1" (düz 24 ay) ise Görev 11 −1,5 (Karar 14; kontrolcü kovasındaki 1,5 düşer). Bir görevin kovalardaki payları toplamı görevin saatini aşmaz; kalanı tasarımın payıdır.

Tasarım payları (toplam 18):

| Görev | Pay |
|---|---|
| 1 | 1 |
| 3 | 1 |
| 4 | 0,5 |
| 6 | 2 |
| 7 | 2 |
| 8 | 2,5 |
| 9 | 1 |
| 10 | 2 |
| 11 | 1,5 |
| 12 | 2 |
| 13 | 1,5 |
| 14 | 1 |

Görev 2 ve 5 tamamen tasarım dışıdır.

- **Kontrolcü kararlarının tasarımda olmayan kapsamı ≈ 11,5:**
  - iskeletin kilit sonrası okuması, kilit altı kapı (bağdaştırma dahil), hesap onayı ve dekont onayının kilit altı `AsNoTracking` okuması (`Pending` sınaması, ret testi dahil) 4 (Görev 1)
  - `proposed` anahtarı ve ölçüm okuması 1 (Görev 4)
  - sonuç metninde dekont ve havale onayı ayrımı 0,5 (Görev 8); öğretmez işareti ve dört yazıcının kapısı koşullu Görev 8b'de (+1, toplama girmez)
  - `Payment` yeniden denemesi (sınıfa göre), kayıt anı damgası, kilitten sonraki okumanın kuralları (yeni anahtar kuyruğu, anahtar başına tek kuyruk satırı ve S testi) ve dekont onayı ∥ silme testi 2 (Görev 7)
  - koşu kaydının ölçüt biçimi (harfle başlar) ve uzunluk testleri 0,5 (Görev 10)
  - IBAN durumu saklamasının bağ koşulu (§2.5'ten ayrılış) ve testi 0,5 (Görev 10)
  - olay istisnası ("Evet" dekontu kolu dahil) ve kişi alanının boşaltılması 1,5 (Görev 11)
  - hesap reddinin IBAN durumu kuralı (kalan bağ koşulu dahil) 1,5 (Görev 12)
- **Önceki PR'ların devirleri ≈ 11** (§15 "Etki": tahmine girmedi):
  - S3b'nin durdurma, silme ve hesap reddi kilidi 3 (Görev 2; durdurma ∥ bağdaştırma testi dahil)
  - S3b Karar 27, birleştirici 2,5 (Görev 5; S3b planı ≈ 1,5 dedi, devralma yolu +0,5, gölge satırın taşınması koruması ve sorgu 7 +0,5)
  - S3a ve S3b'nin olay kişi alanı 2 (Görev 4: 1, 6: 0,5, 8: 0,5)
  - S3a Karar 11, kimlik kuralı 1 (Görev 3)
  - PR #577'nin madde 11 istisnası (önerisiz soru, tetik okunan iz, bir kez, S testi) 1 (Görev 3)
  - S3b silme ∥ geri alma 0,5 ve KVKK silmesi ∥ kesme 1205 kalıntısı (PR #580 "Bilinen kalıntılar"; tek baştan deneme ve S testi) 0,5: 1 (Görev 7)
  - S3b 2. aşama (b) koruması 0,5 (Görev 6)
- **Tasarımın eksik tahmini ≈ 12:**
  - kopya aramasının test kurulumu (ikinci kopya, devralma, başka shopper), eski akış dekontu kuralı, altı olay türü ve başka shopper'ın geçici kopyası sınırı (iki koşul; üç kollu koruma testi) 2,5 (Görev 6)
  - gerçek SQL yarış testleri ve çok lisanslı sıralı kilit 3 (Görev 7: on senaryo (yeni iki senaryo kendi kovalarında), RCSI, iki lisans kilitlenmesi kancalı ve kırmızı kanıtlı, meşgul iletisi; baştan denemenin izleyici kuralı ve olay ∥ saklama yeniden denemesi 0,5)
  - IBAN talebinin yarış testleri 1,5 (Görev 9)
  - ayar, `appsettings` ve `BankOptions` uyarısı 0,5 (Görev 10)
  - §15 599'un "180. gün" maddesi: hareketsiz yaşayanların T ve S testi 0,5 (Görev 10)
  - istisnanın SQL çeviri testi 0,5 (Görev 11)
  - yaşam döngüsü sayılarının sonuç kayıtları, günlük, bildirim ve e-posta 0,5 (Görev 12)
  - kayıttan sonra yeniden arama ve S testi 0,5 (Görev 13)
  - README geri alma bloğu, yorum taraması, `DecisionLayerReady`'nin on iki yorum yeri ve tam koşu 2,5 (Görev 14)

Net etki (S3c planının tabanına göre [C]): pilota kadar ≈ 505,5 → ≈ 540 (S4 +34,5), toplam ≈ 600,5 → ≈ 635 (Görev 8b uygulanırsa +1; koşullu değişiklikler yukarıda).
