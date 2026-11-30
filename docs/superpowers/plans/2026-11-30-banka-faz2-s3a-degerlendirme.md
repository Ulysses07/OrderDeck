# Banka Faz 2 — S3a (değerlendirme, beklenti ve havale soruları) Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Havaleyi karar katmanına almak, onaylamadan. Sink ve tarama `BankPaymentDecisionService.EvaluateAsync`'i çağırır: `enabled` lisansta ve `BankQuestionsSince`'ten yeni harekette eşleşme satırı, karar (`Excluded`, `Awaiting`, `Unmatched`, `ClosedByReceipt`), `DecisionRevision`, `AskReasons`, `DecidedVia`, `BankIbanState.LastTransferAt` ve `Evaluated` olayı (`WouldAutoApprove`, `OrderSetReliable`, `RuleVersion`) tek SaveChanges'te yazılır; öbür hâlde bugünkü gölge yol birebir koşar. Beklenti istek kaydından türetilir (etkin tutar, kalan, güvenilmezlik, işaretler, varsayılan seçim); `begin` istekteki fiyatı ve kargo değerlerini yazar (yalnız genişleten göç). Panel ve WPF için liste (adaylar dahil), sayaç, seçici, `requests`, decline/dismiss/restore, okuma denetimi ve `sales/state` alanı. S2b devirleri (Unmatched kilidi, RCSI'da jeton, kilitli sıfırlama reddi, kanıt kurallı okuyucu, yönetici reddi) ve soru 9 (madde 11). PR başlığı `feat(bank): değerlendirme, beklenti ve havale soruları (S3a)` (tasarım §15 S3a satırı).

**Architecture:** Okuyucu önce ve uyku: `BankQuestionsCommand.DecisionLayerReady` S4'e dek `false`, prod'da hiçbir lisans `enabled` olmaz; karar satırı, olay ve `BankIbanState` doğmaz. Prod'da canlı olan: `begin`'in dört değeri yazması; sink ve taramanın gölge yola yönlenmesi (birebir; var olan `BankIbanState` satırında `LastTransferAt`, prod'da satır yok); kimlik değişiminde gölge sıfırlamasının açık işlem ve özel uygulama kilidiyle (en çok 30 sn) koşması; `/api/panel/bank-transfers` (listeler boş, karar uçları 409 `questions-off`, okuma denetimi yalnız satır dönen listede); `sales/state`'in eklemeli `bank` alanı (bağlantısız ve `Since`'siz lisansta ya da sayaç düşerse `null`; WPF bilinmeyen alanı yok sayar); yönetici reddi (prod'da `Decision ≠ None` satır yok, etkisiz). Karar davranışı testte bayrak ve `Since` tohumlanarak kanıtlanır. Saf çekirdekler (`PaymentExpectationMath`, `BankAutoApproveRule`) InMemory tablo testleriyle; okuyucular (`BankPaymentTraces`, `PaymentExpectationReader`, `BankTransferReader`); tek yazıcı servis (`BankPaymentDecisionService`: değerlendirme, `Unmatched → Awaiting`, decline/dismiss/restore). Eşleştirici "hesapla / kaydet", bağdaştırıcı "planla / bağla" diye ayrılır; gölge yolları değişmez. Eşzamanlılık: satır jetonu, tekil indeksler ve lisans başına `sp_getapplock` (karar yazarları paylaşımlı, gölge sıfırlaması özel); yarışlar #573'ün RCSI açık fikstüründe gerçek SQL Server'da sınanır. Arayüz yok (P1, B-W1).

**Tech Stack:** ASP.NET Core 10, EF Core 10.0.10 (SQL Server prod Express, RCSI açık; InMemory test), xunit + FluentAssertions 7, Testcontainers SQL Server 2022 (CI), LocalDB (yerel).

**Spec:** `docs/superpowers/specs/2026-10-10-banka-havale-onay-design.md` — §15 S3a satırı ve Testler; §2.1, §2.3, §2.4, §2.5, §2.6, §2.7, §3, §4.2, §4.4, §4.5, §4.6.1-2, §5 (5-5, 5-6 dahil), §5.2, §5.3, §6, §12, §13, §14 ("S2a'dan sonraki şema"), §16 (madde 11 dahil), §18.9, §18.10. Tasarım dosyası bu PR'da DEĞİŞMEZ; ayrılan yerler "Kararlar"da, metni ayrı `docs(bank)` işinde. **Saat:** ≈ 55,5 (görev başlıklarında); tasarım 36,5. Döküm sondaki "Saat denetimi"nde, sahibe PR gövdesinde.

## Global Constraints

Tasarımdan (birebir):
- "Bayrak kapalıyken bugünkü davranış birebir sınanır." (§3)
- "Eşleşme satırı, karar, varsa ödeme, kargo adımı ve olay **tek SaveChanges**'te yazılır." (§3)
- "`Decision` yazan her yol `PaymentMatch.UpdatedAt`'i ilerletir (izlenen kayıtta kendiliğinden, küme tabanlı yazımda açıkça)" (§2.4)
- "**Bir kez sorulmuş havale bir daha otomatik onaylanmaz**; yeniden değerlendirme hiç otomatik onay üretmez." (§3)
- "`PaymentId`'si dolu satır hiçbir zaman `Awaiting` ya da `AutoApproved` olmaz" (§3)
- "\"Hayır\" denmiş ya da onayı geri alınmış satıra dokunulmaz (reddedilen müşteri yeniden sorulmaz); ayrım hareketin `BankDecisionEvent` olaylarından okunur, ayrı sütun yoktur." (§3)
- "Bütün koşullar her zaman değerlendirilir; ilk tutmayan koşulda durulmaz." (§5.1)
- "Metni sunucu üretir; panel ve WPF aynı metni gösterir. Bayrak durumu hiçbir zaman neden olarak gösterilmez." (§5.2)
- "Soru listeleri (`awaiting`, `unmatched`, `dismissed`), karar uçları (seçici ve `requests` dahil), otomatik onay, tarama ve besleme bekçisi yalnız `enabled`'da çalışır" (§2.7)
- "Uçlar `[AllowStockStaff]` taşımaz." · "Hash ve RawJson hiçbir zaman dönmez." (§6)
- "Ham açıklama, ad, IBAN ve serbest not yazılmaz." (§2.6) · "IBAN yalnız hash ve maske olarak saklanır. Olay satırları ve loglar yalnız kimlik içerir." (§12)
- "Bu belgede \"en yeni\", \"daha yeni\", \"en eski\" ve süre hep istek anına göredir, `FinishedAt`'e göre değil." (§2.1)
- "Kaydın borcu istekteki siparişlerden (`RecordOrders`) her okumada hesaplanır, hiçbir yere yazılmaz" (§4.6.1-2)
- "Okuyucular (S3a) bağlantıyı `CustomerIdResolver` ile değil `ShopperCustomerResolver` kuralıyla çözer" (§2.3)
- "Her parça onu ilk kullanan PR'da, yalnız genişleten kendi göçüyle gelir; eski imaj yeni şemayla çalışır, deploy geri alması göçü geri almaz." (§14)
- "Merge ve deploy yayın penceresine denk gelmez (Paz/Pzt/Çar/Per 20:00–01:00)." (§14)

İşletim:
- **Yer:** `<WT>` = `bank-s3a` çalışma ağacının mutlak yolu (`git worktree list`), dal `feat/banka-faz2-s3a`. Ön koşul: #573, #574 ve soru 9'un tasarım metni (`d5a4bbf6`: #574'e eklenir ya da ayrı `docs(bank)` PR'ı) master'da. Önce `git fetch` ve `git show origin/master:docs/superpowers/specs/2026-10-10-banka-havale-onay-design.md | grep -c "Karar katmanındaki satır ve KVKK silmesi"` ≥ 1 (madde 11 master'da; 0 ise dur: rebase `d5a4bbf6`'yı düşürür, metin kaybolur). Sonra dal `git rebase --onto origin/master d5a4bbf6` ile tabana alınır: yalnız `d5a4bbf6`'dan sonraki commit'ler taşınır (yığılmış PR tuzağı); ardından `git diff --stat origin/master..HEAD -- docs/superpowers/specs` boş. Her komut `cd <WT> &&` ile başlar; başka ağaca yazma, `git stash`, push, PR, `amend` yok, `dotnet` süreçlerini öldürme.
- **Depo PUBLIC:** sır, kişi adı, gerçek ya da pilot Id yazılmaz. Test değerleri üretilir: Id `Guid.NewGuid()`, kimlik `$"{prefix}-{Guid.NewGuid():N}"`, telefon `TestPhone.NewE164()`, özet `$"{Guid.NewGuid():N}{Guid.NewGuid():N}"`, IBAN `BankHasherTests.TestIban()`; `password`/`secret`/`token` adlı değişkene değer atanmaz, doc yorumunda tırnaklı parola benzeri örnek yok.
- **Kaynak düzenleme** yalnız Edit/Write (PowerShell 5.1 UTF-8'i bozar). Göç dosyasını `dotnet ef` üretir. `OrderDeck.LicenseServer` uyarıyı hata sayar.
- **Koşu.** `T(x)`: `cd <WT> && ORDERDECK_TEST_SHARD=inmemory:0/1 DOTNET_CLI_UI_LANGUAGE=en dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo --filter "FullyQualifiedName~x"` (birden çok ad `|FullyQualifiedName~y`). `S(x)`: aynı komut `ORDERDECK_TEST_SHARD` olmadan, başında `ORDERDECK_TEST_LOCALDB=OrderDeckTest ORDERDECK_TEST_LOCALDB_DIR='<yazılabilir klasör>'`; ön koşul yereldeki LocalDB yaması (depoda yok, fikstürü `skip-worktree` yapar, push'tan önce geri alınır). LocalDB yoksa `B` + CI. `B`: `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet build OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo`.
- **SQL Server testi:** `[Collection(SqlServerCollection.Name)]` + `[Trait("Category","Testcontainers")]`; fikstür RCSI açık açar (#573), RCSI'ya dayanan test önkoşulunu `ReadCommittedSnapshot.IsOnAsync` ile sınar. Bekleme `BlockedRequestProbe.WaitsOnAsync` ya da `AppLockWaiterProbe.WaitForWaiterAsync` ile görülür, sabit süre yok; önce sonuç, en sonda bekleme iddia edilir. Kırmızı görülmediyse görülmüş gibi yazma: yeni ilişkisel test Step 2'de `S` ile de koşulur; görülemediyse commit gövdesine "kırmızı görülmedi".
- **Koruma testi:** bugünkü kodda da geçen test **(koruma)** diye işaretlenir; Step 2'de geçer, değişmez.
- **Commit:** görev başına bir; `C(m, f)` = `cd <WT> && git add <f> && git commit -m "<m>" -m "<neden>" -m "Co-Authored-By: Claude Opus 4.6 <noreply@anthropic.com>"`; Türkçe emir kipi, yalnız görevin dosyaları.
- **Yayın:** master merge = prod deploy; imaj otomatik geri alınır, göç alınmaz. Merge yayın penceresi dışında ve sahibindedir; PR TASLAK açılır.

## Review Focus

1. **Gölge yol birebir.** Bayrak kapalı, `Since` öncesi ya da `stopped` lisansta sink ve tarama bugünkü satırı yazar, karar ve olay yazmaz; `BankIbanState`'e yalnız var olan satırda `LastTransferAt` yazılır. Görev 10: `Golge_yol_birebir_karar_ve_olay_yazmaz` (üç hâl) ve değişmeyen `MatchingSinkTests`, `BankMatchSweepJobTests` (koruma).
2. **Dekont ile havale ilk değerlendirmede.** Para iki kez onaylanmaz, bir kişinin sorusu başka kişinin dekontuyla kapanmaz, `PaymentId`'li satır soru olmaz, ilk değerlendirmenin dekontu listede kişisine bakılmadan görünür. Görev 11: `Onceden_dogrulanmis_bag_ClosedByReceipt_dogrulanmamis_bag_cozulur_Awaiting`, `Dogrulanmamis_tek_aday_gap_baglanmaz_ReceiptOtherCustomer`, `BankEvaluationRelationalTests.Yalniz_tutar_ve_zamanla_baglanmis_baska_kisinin_satiri_cozulur_sorulur`; Görev 15: `Ilk_degerlendirmenin_dekontu_kisisine_bakilmadan_listelenir`.
3. **Etkin tutar, kalan ve liste kuralı.** İptal, ücretin doğması, ödemesiz kapanış tabanı, bağlı adımın `PriceAtApproval`'ı, boş küme, siparişsiz kayıt, kapanmış isteğin listelenmesi; hayalet kalan ya da kapanmayan istek sonraki "Evet"te yanlış seçim üretir. Görev 4: `Iptalle_kuculen_kume_H2_etkin_280_iki_odemeyle_kapanir`, `Odemesiz_kapanis_kalani_en_cok_sifira_indirir`; Görev 6: `Siparissiz_kayit_bagla_kapanmaz_butun_siparisi_iptal_kayit_kapanir`, `Kapanmis_istek_listelenmez_bagsiz_siparisli_ve_eksi_kalanli_isaretli`.
4. **Eşzamanlılık ve 409.** Tek SaveChanges atomik; sink ∥ tarama tek satır ve tek olay; RCSI'da uçuştaki karar yazımını yalnız jeton yakalar; sıfırlama uçuştaki kararı beklemeden silmez; yinelenen `requestId` kendi yanıtına 409 almaz. Görev 10: `Olay_yazilamazsa_karar_satiri_da_yazilmaz`, `Sink_ve_tarama_ayni_hareketi_tek_satir_tek_olayla_bitirir`; Görev 12: `Ucustaki_karar_yazimi_golge_yeniden_hesabi_bekletir_jeton_dusurur`; Görev 13: `Ucustaki_degerlendirme_bitmeden_sifirlama_baslamaz_kararla_reddedilir`; Görev 17: `Ayni_requestIdli_iki_eszamanli_Hayir_ikisi_de_200_tek_Declined`, `Ayni_revizyonda_UpdatedAt_degisirse_bir_kez_yeniden_dener_ikinci_carpismada_stale`.
5. **KVKK yüzeyi.** Madde 11: karar katmanındaki soruda silinen bağın türettiği öneri gider, soru kalır, revizyon yeniden denemede de bir kez artar. Banka verisi döndüren ilk uçlar: hash, RawJson ve ad dönmez, stok personeli 403, `enabled` değilken yalnız ödeme alanları, okuma denetimi. Görev 18: `Silme_karar_katmanindaki_satirin_IBAN_destekli_onerisini_bosaltir_soru_kalir`, `ShopperPurgeServiceConcurrencyTests.Karar_katmanindaki_IBAN_turevli_satirla_carpisan_silme_oneriyi_bosaltir_revizyonu_bir_kez_artirir`; Görev 15: `Awaiting_en_eskiden_imlecle_sayfalanir_hash_RawJson_ad_donmez`, `Stok_personeli_403_personel_ve_sahip_200`, `Enabled_degilken_soru_listeleri_bos_approved_yalniz_odeme_alanlariyla`, `Liste_satir_donunce_ListViewed_yazar_bos_sayfada_ve_sayacta_yazmaz`.

## Kararlar

1. **Gölge yol birebir; hâl tek yerde.** `EvaluateAsync` önce `BankQuestionGate.ReadAsync`'i okur (bayrak; `ObifinConnectionService.MatchingStateAsync`, bağlantısız `null` `stopped` sayılır; `BankHasher.IsValidKey`). `enabled` değilse ya da `OccurredAt < BankQuestionsSince` ise bugünkü `MatchAndResolveGapAsync`'i değiştirmeden çağırır, ardından yalnız `LastTransferAt`'e bakar. `LastTransferAt` her değerlendirmede ilerler (§2.5): karar yolunda kaydın içinde, gölge yolda (`off`, `Since` öncesi; `stopped`'ta K-6 gereği değil) ayrı kayıtla, jeton çakışmasında bir kez yeniden; yalnız satır VARSA, yaratmaz. Prod'da satır yok, görünür davranış aynı. Yalnız karar yolunda ilerleseydi uzun kapalı bayrakta `Disputed`/`Shared` satırı bayat değerle 12 ayda silinir, gölgenin dekont bağları ise `BankConfirm` bağını tazelerdi (`LearnIbanAsync` var olan bağda `LastConfirmedAt`'i ilerletir, `LearnedFrom`'u korur): bayrak dönünce koşul 3 yeni "Evet" olmadan tutardı; hareket 180. günde silindiği için değer sonradan kurulamaz. Hâl okuması düz okumadır (RCSI): uçuştaki `disable` birkaç `Awaiting` daha yazdırabilir, zararsız; kilitli okuma S6'da.
2. **Karar yazımı izlenen satırla, işlemde ve lisans başına paylaşımlı uygulama kilidiyle.** Karar yazan her yol (değerlendirme, `Unmatched → Awaiting`, decline/dismiss/restore) satırı izleyerek yazar (`StampPaymentMatchVersions` `UpdatedAt`'i ilerletir); küme tabanlı `Decision` yazımı yok, sözleşme testi korur (Görev 12). İlişkisel sağlayıcıda açık işlem ve `BankDecisionAppLock.AcquireSharedAsync` (`sp_getapplock 'bank-decisions:{lisans}'`, `Shared`, işlem sahipli); gölge sıfırlaması aynı kaynağı `Exclusive` alır, denetim, yükleme ve silme aynı işlemde (Görev 13). S2b'nin üç deliği kapanır: denetimle yükleme arasında commit olan karar, yüklemeden sonra doğup kaskadla jetonsuz silinen satır, RCSI'da görünmeyen uçuştaki karar. Seçilmeyenler: `ObifinConnections` satırı (çekim her turda yazar), `UPDLOCK, HOLDLOCK` aralığı (`Payments (LicenseId, Source)` indeksi yok), yalnız `READCOMMITTEDLOCK` (sonradan doğan satırı görmez). `SalesCommandLock.AcquireAsync` kip parametresi alır (varsayılan `Exclusive`).
3. **Yeniden deneme bir kez, temiz izleyiciyle.** Tetikler: jeton (`DbUpdateConcurrencyException`), her tekil ihlal (2601/2627; değerlendirmenin yazdıkları: `PaymentMatches.BankTransactionId` ve filtreli `PaymentId`, gap `PaymentId`, `BankIbanStates` ve `CustomerIbanMemories (LicenseId, IbanHash)`), 547 (sıfırlama hareketi sildi), kilit zaman aşımı. `ChangeTracker.Clear()`, hareket ve satır taze okunur, iş baştan kurulur (§4.1). Bağdaştırıcının `Discard`'ı olayı ve IBAN durumunu ayırmadığı için kullanılmaz. İkinci başarısızlıkta hiçbir şey yazılmaz, uyarı logu (yalnız Id ve tür), satır `None` kalır, tarama 1b telafi eder; uçlarda 409 `stale`. Çağıranın bağlamında bekleyen değişiklik bulunmaz (sink alt kapsamı, tarama, istek kapsamı).
4. **Değerlendirmenin dal sırası.** (1) Satır var ve `Decision ≠ None`: dokunma (idempotens). (2) Dışlanan (`PaymentMatcher.IsExcluded`, açıklamadan bağımsız): `Excluded`, kanıt `excluded:{neden}`. (3) Açıklaması silinmiş: `PaymentId` doluysa `ClosedByReceipt` (bağ alanları kalır), değilse `Unmatched`, gölgeden kalan öneri alanları boşalır (decline kuralı; silinen metnin izi kalmasın). (4) `PaymentId` dolu: bağ doğrulanmışsa (`Status = ConfirmedByHuman`, `NamesPayer` ya da dekont yönetici elle eşlemesine iliştirilmiş: hareketin en yeni `BankMatchManual`/`BankMatchUnmatch` denetimi `BankMatchManual`; `LinkAsync` kararlı satıra yalnız aynı müşterinin dekontunu iliştirir, Karar 12) `ClosedByReceipt`; değilse aynı SaveChanges'te `ReturnPaymentsToGapsAsync`, karar ve öneri alanları boşalır, hesap koşar, satır `Awaiting` olur, dekont aday (`DetailsJson.receiptPaymentId`) ve koşul 8'in girdisidir: aynı kayıtta açılan gap `PlanGapAsync`'te görünmez; dekontun kişisi öneriden farklıysa ya da öneri yoksa `ReceiptOtherCustomer`. (5) `DecidedAt` dolu, `PaymentId` boş (pencerede değerlendirmeden önce yönetici elle eşlemesi, Karar 12): `Unmatched`, alanlar kalır, uyarı logu. (6) Hesap ve gap planı: doğrulanmış tek aday → bağ, gap kapanışı, `LearnIbanAsync(HumanApproval)` → `ClosedByReceipt`; doğrulanmamış → bağ yok, gap açık, koşul 8 tutmaz. (7) Öneri, aday ya da doğrulanmamış dekont adayı → `Awaiting`. (8) Yoksa `Unmatched`. `BankAutoApproveEnabled` açık ve kural tutsa da S3a onaylamaz (S6).
5. **`DecidedAt` yalnız dekont ya da elle bağın anıdır.** Değerlendirme, `Unmatched → Awaiting`, decline, dismiss ve restore onu yazmaz. KVKK kuralı (`IbanDerivedProposal`) karar anına göre dallanır: boş kaldığı için soru kararsız kolla önerisiz kalır (madde 11); bağdaştırıcının kilitleri de ona bakar. Kararın anı (409 `already-decided`'ın `decidedAt`'i) hareketin son olayından okunur.
6. **409 ayrımı ve `requestId` sırası.** Her denemede önce satır okunur, sonra bu hareketin `(LicenseId, RequestId)` olayı aranır; varsa 200 ve ilk yanıt (Karar 19), hiçbir şey yazılmaz. Sıra şarttır: RCSI'da yinelenen istek (WPF dayanıklılık katmanı) ilkinin commit'ini iki okuma arasında ya da jeton çakışmasından sonraki denemede görür, kendi yanıtına 409 almaz. Sonra: gönderilen `decisionRevision` güncel değilse taze satır `Awaiting` ise `stale`, değilse `already-decided` (uzantılar `decision`, `decisionRevision`, `decidedVia`, `decidedAt`). İnsan yanıtı satırı `Awaiting`'den çıkarır, hiçbir insan eylemi oraya getirmez: taze satır `Awaiting` ise revizyonu sistem artırmıştır (değerlendirme, yeniden değerlendirme, Karar 11) ve "başka yerde yanıtlandı" yanlış olurdu; **tasarımdan ayrılır** (§3 her revizyon farkına `already-decided` der; docs işi). Geçersiz geçiş (decline yalnız `Awaiting`'den, dismiss `Awaiting`/`Unmatched`'ten, restore `Dismissed`'tan) revizyon tutsa da 409 `stale`. Revizyon aynı, `UpdatedAt` değişmişse bir kez yeniden denenir, yine çakışırsa `stale` (§3). S3b aynı kuralı kullanır.
7. **Sorma nedeni eşlemesi (tasarımda tek tek yok).** Koşul 3'ün her alt durumu kendi kodunu yazar: özet yok ya da geçersiz → `IbanHashUnverified`; IBAN kümesi birden çok kişi ya da `Shared` → `IbanShared`; öneri kişisinde `BankConfirm` bağı yok (bağ hiç yoksa da) → `IbanNotConfirmed`; `Disputed` → `IbanDisputed`. Koşul 2: yalnız kullanıcı adı → `UsernameOnly`, ad katmanı → `NameOnly`. Koşul 5: uygun beklenti yok ya da istenen bilinmiyor → `NoExpectation`; tek uygun beklenti ve eşit değil → `AmountMismatch` (X o kalan, olayın `DetailsJson.requested`'ında saklanır, metin oradan); iki ya da daha çok uygun beklenti, ne tek eşit ne toplam eşit → `AmbiguousExpectations`. Alt küme toplamı aranmaz: üç sonuç da "sor"dur, arama üsteldir, metin doğrudur. Öneri yokken yalnız `IbanShared`/`IbanOtherCustomer` (kanıttan), `ReceiptOtherCustomer` ve `TooOld` (`now − OccurredAt > 3 gün`). `ReceiptOtherCustomer` metni "{kullanıcı adı} adlı müşterinin dekontuyla aynı tutar" (dekontun müşterisinin kullanıcı adı; bilinmiyorsa "Başka bir müşterinin dekontuyla aynı tutar"): §5.2'nin sabit `'nin` eki ünsüzle biten adda ses uyumunu bozar; **tasarımdan ayrılır**, docs işi.
8. **Beklenti kuralının belirsizlikleri.** (a) Süre: `now ≥ StartedAt + ExpectationTtlDays` geçmiştir (sınır dahil; 0 ya da eksi: hepsi geçmiş). (b) Siparişi olmayan ya da siparişi sunucuda bulunmayan kayıt bağla kapanmaz; "hepsi bağlı" boş kümede doğru çıkar, siparişsiz kaydın güvenilmezliği hiç sayılmazdı. Bütün siparişleri iptal edilen kayıt kapanır (en az bir sipariş varken: "hepsi iptal" de boş kümede doğru çıkardı). Siparişsiz kayıt, bulunmayan sipariş ya da boş `PriceAtRequest`: etkin tutar istenen tutardır. (c) "Kiradan sonra alınmış kirasız kayıt" kapsam düzeyinde bayraktır, kapsamın beklentisine (en yeni `Delivered`) uygulanır, kirasız kaydın kendi süresi geçmiş olsa da. (d) "Hâlâ toplama giren" = `LabelRules.Contribution`, kişiden bağımsız. (e) `PriceAtApproval`'ın en küçüğü, kişi×kapsamın kayıtlarındaki siparişe `OrderId` ile eşlenir (adım siparişinin `RecordId`'si boş ya da başka kayıt olsa da), yalnız adım siparişi bağlıysa (`BoundShipmentId` ve `BoundSetAt` dolu; §4.6.1-2 "bağlandıysa") ve adım `Reverting`/`Closed` değilse: donmuş ama bağlanmamış satır borcu düşürmez. (f) Damgasız iptal (`CancelSetAt` boş) tahsisten "sonra" sayılır. (g) Boş `RecipientPaysAtRequest` ücret doğurmaz. (h) Aynı kapsamın `Delivered` ve `Unconfirmed` satırı ayrı listelenir, ikisi güvenilmez ve seçilmemiş gelir; ikisini birlikte seçmek S3b'nin tahsis kuralıdır. (i) "Ödemeden sonra daha büyük tutarla yinelenmiş istek" = kapsamın geri alınmamış `Payment`/`OffBank` tahsisi en yeni kaydın istek anından eski ve kalan > 0. (j) "En çok 20 kapsam": kapsamın en yeni isteğinin anına göre en yeni 20'si (eskileri süresi geçmiş olur).
9. **`OrderSetReliable` (§2.6'nın ölçüm değeri).** Seçim boş değil; her kayıt `Lease`, `session:`, `Delivered`/`Unconfirmed`; her kayıtta H1 ya da H2; H2'li kayıt varsa ödeme seçimin güncel borcuna eşit (§2.6'nın lafzı, varsayılan). Küçük ödemede de küme istekten bilinir: adım `Shortage`'la sorulur, sipariş seçme kartı açılmaz (§4.6.1-2/3); değişmemiş kümede (H1) eksik ödeme zaten `true` sayılır. "Büyük değil" de savunulur: sahibe tek soru (PR gövdesi); iki cevapta da yayıncının akışı aynıdır, yalnız pilot oranı değişir. Cevap "büyük değil" olursa Görev 4'ün teori satırı (H2, ödeme < borç) ve Görev 7'nin "200 ⇒ false" iddiası değişir, §2.6 ve §11.4 docs işinde. Öneri varken alan hep dolu (boş seçim `false`: "Evet" `OrderSetUnknown` verir), öneri yoksa boş. Tek tanım `PaymentExpectationMath.OrderSetReliable`. S3d adımın nedenini §4.6.1-3'ten aynı çekirdeğin H1/H2'si ve `CurrentDebt`'iyle kurar, `OrderSetReliable`'ı yalnız olay değeri için çağırır: varsayılanda H2 ve eksik ödeme `false`'tur ama neden `Shortage`'dır, `OrdersChanged` değil; cevap 2 olursa onu küme-bilinir sınaması olarak da kullanabilir.
10. **Şema.** Göç `BankExpectationsS3a`: `PaymentRequestRecordOrders.PriceAtRequest`, `PaymentRequestRecords.ShippingThresholdAtRequest` ve `ShippingFeeAtRequest` (`decimal(18,2) NULL`), `RecipientPaysAtRequest` (`bit NULL`); ad deseni `PriceAtRequest`'inki ("`ShippingFee`" hesaplanan ücretle karışırdı). `PaymentShipmentStepOrders.RecordId` NULL'a izin verir: tek `AlterColumn`, tablo prod'da boş, sütun indekste değil. Geri doldurma yok (S3a öncesi kayıtta değer bilinemez). `PaymentRequestRecordOrders (LicenseId, OrderId)` indeksi eklenmez: S3a kayıttan siparişe gider (PK öneki), adım siparişini `PaymentShipmentStepOrders`'ın var olan `(LicenseId, OrderId)` indeksiyle bulur (Karar 8e); S3d kendi göçünde karar verir.
11. **Soru 9 (madde 11).** `IbanDerivedProposal`'ın `Decision ≠ None` muafiyeti kalkar; madde 10'un kuralı karar satırına da uygulanır (S3a satırında karar anı boş: kararsız kol, `Proposed → NoProposal`; `ClosedByReceipt` kararlı kol). Kural `Awaiting` satıra yazınca `AskReasons` §5.1'in önerisiz alt kümesine iner: eski nedenlerden yalnız `ReceiptOtherCustomer` ve `TooOld` kalır (öneriden ve kanıttan doğanlar öneriyle gider; dekont ve yaş IBAN'dan doğmaz), `DecisionRevision` bir artar; yalnız kural yazdığında. `Decision` kalır, olay yazılmaz. Revizyon, bayat ekrandan silinen bağın türettiği öneriye verilecek "Evet"i 409'a düşürür; yoksa "yayıncı müşteriyi kendisi seçer" delinirdi. **Tasarımdan ayrılır:** §3'ün "purge yalnız `UpdatedAt`'i değiştirir" örneği madde 11'den eskidir (docs işi). Kimlik kuralı (`MatchForCustomer`) değişmez; önerisi silinen müşteri olan `Awaiting` satırda §12'nin S4 maddesi ("`Unmatched` + revizyon") madde 11'in gerekçesinden ayrışır, karar S4 planında (o satırda bayat "Evet"i S3b'nin silinmiş müşteri reddi durdurur).
12. **Yönetici reddi S3a'ya çekildi, tasarımın sınırıyla.** `ManualMatchAsync` ve `UnmatchAsync`, satır `Decision ≠ None` ise `DecisionLayerMessage` ile reddeder (§4.4; `DecidedAt` ve `PaymentId`'den bağımsız). Böyle satırı ilk S3a yazar. Değerlendirilmemiş `None` satır bayraktan ve pencereden bağımsız bugünkü gibi elle eşlenir (§3 "bayrak kapalıyken birebir"; kill switch'te o havaleler yalnız buradan yönetilir); pencerede elle eşleneni değerlendirme dekontsuzsa Karar 4(5) ile `Unmatched`, aynı müşterinin dekontu iliştirilmişse 4(4) ile `ClosedByReceipt` yapar (karar ve öğrettiği bağ kalır), `stuckCount`'ta kalmaz. S3b'nin "admin reddi" maddesi düşer (−1,5 sa).
13. **Okuyucu kuralı ve iki pencere.** `Payment.WpfCustomerId` okuyucusu (`BankPaymentTraces.CustomersOfAsync`) saklı Id'yi `ShopperCustomerResolver.ResolveLinkAsync` ile çözer; geçici kopyadan kanıtsız geçen zincir "bilinmeyen"dir. (ii) Taşımayı kabul etmek: hayır; dekont müşterisiz kalır, §5-6'da herkese iz sayılır (fazladan soru; `Gonderim_cozdukten_sonra_bag_baska_kayda_tasinirsa_dekont_musterisiz_kalir` koruma). (i) `UnbindPaymentsAsync`'in okuma→kayıt penceresi S3b'ye (dekonta indirirken kayıt anında küme tabanlı boşaltma): S3a otomatik onaylamaz, iz yalnız soruyu etkiler.
14. **Birleştiricinin kanıtsız taşıması S3b'ye.** S3a'da taşınan bağ yalnız öneri (soru) üretir; otomatik onayın tabanı `BankConfirm` bağıdır ve onu ilk S3b yazar. Önerilen çare: geçici kopyanın banka izini (IBAN bağı, karar satırı) taşımamak, S2b göç kuralıyla aynı.
15. **`Unmatched → Awaiting` ayrı yoldan, kilit gevşemez.** `BankPaymentDecisionService.ReevaluateUnmatchedAsync`; `Decision is not (None or Unmatched)` gibi bir gevşetme yazılmaz. Seçim: `enabled` lisans, `Decision = Unmatched`, `PaymentId` ve `DecidedAt` boş, açıklaması silinmemiş, dışlanmamış, `ReevaluationSince` penceresinde, olaylarında `Declined`/`Reverted` yok, özetinin aynı lisansta satırdan yeni bağı var (2. aşamanın (a) ölçütü). Öneri ya da aday çıkarsa `Awaiting`, revizyon +1, nedenler yeniden, kanıt `;reeval`, olay `Reevaluated` (`WouldAutoApprove = false`). Çıkmazsa yalnız kanıt yazılır (seçimden düşsün), revizyon ve olay yok. Tetik tarama 3. aşaması (saatlik) ve S3b'nin "Evet"i için açık API; bağdaştırıcıya bağımlılık eklenmez (yönetici yolu Karar 12 ile yalnız `None` satırın bağını değiştirir, tarama telafi eder; bağdaştırıcının kurucusu ve onu kuran test yardımcıları değişmez).
16. **Panel lisansı ve `{id}`.** Kiracının `ObifinConnection`'ı olan ya da `BankQuestionsSince`'i dolu (bayrak bir kez açılmış) lisanslarından `IssuedAt` en eskisi; süre ve iptal süzgeci yok (`PanelLicenseScope` süresi dolmuş lisansı dışlar, §2.7 Onaylananlar her hâlde açık). "Kaldır ve sil" bağlantı satırını siler, bayrağı yalnız CLI yazar: bağlantısı silinmiş, bayrağı açık lisans `stopped`'tır (Karar 1; sayaç `stopped`, şerit ve Onaylananlar, karar uçları 409 `matching-stopped`; §2.7, §7, §11.2). Böyle lisans yoksa sayaç `false`/0, listeler ve seçici boş, karar uçları 404. `{id}` = `BankTransactionId`, hareket o lisansta olmalı (yoksa 404). WPF sayacı `sales/state`'in kendi lisansından gelir: bağlantısız ve `Since`'siz lisansta `Bank = null`; sayaç düşerse uyarı logu (yalnız Id ve tür) ve `null`, 30 saniyelik kalp atışı banka yüzünden düşmez. Çok banka lisanslı kiracı bugün yok (§13 ayrı spec).
17. **Sayaca `feedStale`.** Eklemeli alan: `enabled ∧ (lastBankDataAt boş ya da StaleFeedAfter'dan eski ∨ stuckCount > 0)`. §7 şeridi sunucu ayarına bağlıyor, §6 alanı saymıyor; istemci eşiği sabit yazarsa ayarla ayrışırdı (`ForceEndSilenceMinutes` dersi). S3a `StaleFeedAfterMinutes`'i ve `ExpectationTtlDays`'i ilk okuyan PR: tek kaynak testi (S2a devri). `lastBankDataAt`: girdilerden biri boşsa boş (veri yok = bayat). `shippingPending` §4.6.3 tanımıyla şimdiden sayılır (S3b'ye dek 0).
18. **Okuma denetimi yalnız satır dönen listede.** Liste GET'i en az bir satır döndürünce `ListViewed` olayı yazar (aktör, `OperatorId`, yüzey, `ReasonCode` = durum, `DetailsJson` = listelenen hareket Id'leri); boş sayfa yazmaz (gösterilen kişisel veri yok; S3a'da prod'da satır yok, olay sayısı 0 kalır). **Tasarımdan ayrılır:** §6 ve §12 listeyi her açılışı denetler (docs işi). Sayaç, `sales/state`, `requests` ve seçici yazmaz: §6/§12 "havale listesini açması" diyor; `requests` ve seçici hareket metni ve IBAN döndürmez, sayaç 30 sn'de bir gelir.
19. **Küçük sözleşmeler.** Çözülen dekontun gap nedeni `UnlinkedByAdmin` (yeni enum değeri geri alınan imajı okumada düşürürdü). Dismiss gerekçesi telde kebab (`own-transfer`, `marketplace-payout`, `refund`, `other`; `decide`'ın emsali); not yalnız `other`'da, en çok 300; restore `DismissReason` ve `DismissNote`'u boşaltır (veri küçültme). Aynı `requestId`'nin yanıtı ilk yanıttır (§3 "aynı sonuç"): karar olayının `DetailsJson`'ı `decision` ve `decisionRevision`'ı da taşır. Sıralar: `awaiting`/`unmatched` `OccurredAt` artan, `dismissed` `OccurredAt` azalan, `approved` (S3a'da yalnız `ClosedByReceipt`) `DecidedAt` azalan, eşitlikte hareket Id'si, `TickCursor` (`UpdatedAt` saklama işiyle ilerler, sıra anahtarı olamaz). `WouldAutoApprove`: `Awaiting`'de hesaplanır (önerisizde `false`), `Unmatched` ve `ClosedByReceipt`'te `false` (kural tutamaz), yalnız `Excluded`'da boş. `Reevaluated` `Evaluated`'ın `DetailsJson` biçimini yazar; liste nedenlerin kodlarını satırın `AskReasons`'ından (madde 11 ve decline onu değiştirir), metin değişkenlerini (`requested`, dekontun müşterisi) ve dekont adayını hareketin son `Evaluated`/`Reevaluated` olayından okur.
20. **Silme ∥ ilk değerlendirme penceresi S4'e.** RCSI'da silmenin okumasından önce hesaplanan satır silme commit olduktan sonra yazılabilir (silinen bağın önerisiyle): madde 11 bu yarışta S3a'da garanti değildir. Kapatma S4'ün silme genişlemesindedir: silme lisansın karar kilidini özel alır (en yalını) ya da iki uç (değerlendirme kaydında `DescriptionPurgedAt` kilitli sınanır, silme kaydından sonra seçimi bir kez daha koşar). Bekleyebilir: S4 bayraktan önce prod'dadır, S3a'da prod'da karar satırı yok. §15'in S4 satırında yok: docs işi ekler, PR gövdesi söyler.

## Dosya haritası

| Dosya (`LS/` = `OrderDeck.LicenseServer/`, `T/` = `OrderDeck.LicenseServer.Tests/`) | Sorumluluk | Görev |
|---|---|---|
| `LS/Domain/PaymentRequestRecord.cs`, `PaymentRequestRecordOrder.cs`, `PaymentShipmentStep.cs`, `LS/Data/LicenseDbContext.cs`, `LS/Data/Migrations/*_BankExpectationsS3a*` | şema, göç | 1 |
| `LS/Services/Sync/PaymentRequests/PaymentRequestLeaseService.cs` | `begin`'in dört değeri, ortak sipariş süzgeci | 2, 6 |
| `LS/Services/Bank/BankQuestionGate.cs`, `BankDecisionAppLock.cs` (+ `BankDecisionBusyException`), `LS/Domain/Bank/BankDecisionActions.cs` (yeni), `LS/Services/Sync/Commands/SalesCommandLock.cs` | hâl, olay adları, kilit | 3 |
| `LS/Services/Bank/Expectations/PaymentExpectationSnapshot.cs`, `PaymentExpectationMath.cs` (yeni) | etkin tutar, kalan, H1/H2, güncel borç | 4 |
| `LS/Services/Bank/BankPaymentTraces.cs` (yeni), `LS/Services/Sync/SalesModeGate.cs` | dekont müşterisi, §5-6 izleri, hazırlık | 5 |
| `LS/Services/Bank/Expectations/PaymentExpectationReader.cs` (yeni), `PaymentRequestRules.cs`, `PaymentRequestRecordService.cs` | beklenti, liste, varsayılan seçim | 6, 7 |
| `LS/Services/Bank/BankAutoApproveRule.cs`, `LS/Domain/Bank/BankAskReasonTexts.cs` (yeni) | §5 kuralı, metinler | 8 |
| `LS/Services/Bank/PaymentMatcher.cs`, `PaymentMatchReconciler.cs` | hesap/kayıt, gap planı, yönetici reddi | 9, 14 |
| `LS/Services/Bank/BankPaymentDecisionService.cs`, `BankEvaluationQueue.cs` (yeni), `MatchingBankTransactionSink.cs`, `BankMatchSweepJob.cs`, `LS/Program.cs`, `T/TestHelpers/BankServiceGraph.cs` (yeni) | değerlendirme, `Unmatched → Awaiting`, kararlar | 10-12, 17 |
| `LS/Services/Bank/ObifinConnectionService.cs`; `LS/Pages/Admin/BankaEslestirme/Index.cshtml.cs` | sıfırlama kilidi; yönetici reddi mesajı, ortak arama | 13; 14, 16 |
| `LS/Services/Bank/BankTransferReader.cs`, `BankCustomerSearch.cs`, `BankDecisionContracts.cs`, `LS/Controllers/Panel/PanelBankTransfersController.cs`, `BankTransferDtos.cs` (yeni), `LS/Controllers/Licenses/LicensesSalesController.cs` | uçlar, `sales/state` | 15-17 |
| `LS/Services/Bank/BankSubjectScrub.cs` (+ yorumlar: `LS/Services/Bank/BankSubjectRequestService.cs`, `LS/Services/Shoppers/ShopperPurgeService.cs`) | madde 11 | 18 |
| `deploy/README.md`, `T/Services/Bank/BankQuestionsDeployTests.cs` | geri alma notu | 19 |

### Task 1: Şema ve yalnız genişleten göç `BankExpectationsS3a` (4 sa)

**Files:** Modify `LS/Domain/PaymentRequestRecordOrder.cs`, `LS/Domain/PaymentRequestRecord.cs` (79-95 bölgesi), `LS/Domain/PaymentShipmentStep.cs` (136), `LS/Data/LicenseDbContext.cs` (774-777, 805-808). Create (üretilir) `LS/Data/Migrations/<zaman>_BankExpectationsS3a.cs` ve `.Designer.cs`, snapshot. Test: Create `T/Data/BankExpectationsS3aMigrationTests.cs` (`…ScriptTests` Docker'sız, `…MigrationTests` SQL Server Developer, `internal static BankExpectationsS3aMigrationScenario`); Modify `T/Data/BankModelTests.cs`, `T/Data/SalesSyncS3PaymentRequestsMigrationTests.cs` (190-216, 232-239), `T/Data/BankDecisionsS2aMigrationTests.cs` (618, 630, 707: üç yardımcı `internal`).

**Interfaces:**
- Consumes: S2b şeması (son göç `_BankPersonMatchingS2b`).
- Produces: `PaymentRequestRecordOrder.PriceAtRequest` (`decimal?`); `PaymentRequestRecord.ShippingThresholdAtRequest`, `ShippingFeeAtRequest` (`decimal?`), `RecipientPaysAtRequest` (`bool?`); `PaymentShipmentStepOrder.RecordId` `Guid` → `Guid?`. Eşleme: üç `decimal` `HasPrecision(18, 2)`. Özetler: değeri `begin` yazar (Görev 2), boş = S3a öncesi kira, kirasız kayıt ya da geri alma penceresi; `RecordId` boşu S3d yazar, ilk okuyanı §2.1'in kuralıdır (Görev 6).
- Senaryo: `Migrations(db)` hedefi `EndsWith("_BankExpectationsS3a")` ile bulur, önceki `_BankPersonMatchingS2b`; `PreS3aRecordColumns` (Id, LicenseId, PersonKey, PersonKeyHash, ScopeKey, OwnerWpfCustomerId, ReplicaId, MachineName, Kind, State, ProductTotal, TotalBeforeBalance, NetAmount, AppliedAmount, FullyFromBalance, ShippingSettingsVersion, RequestHash, StartedAt, LeaseUntil, FinishedAt, Version), `PreS3aRecordOrderColumns` (RecordId, OrderId, LicenseId), `PreS3aStepOrderColumns` (StepId, OrderId, LicenseId, RecordId, PriceAtApproval, BoundShipmentId, BoundSetAt). S2a senaryosunun `NewDb`, `NewHash`, `CountAsync`, `ExecAsync`, `ScalarAsync` yardımcıları kullanılır (`using S2a = …BankDecisionsS2aMigrationScenario;`); bugün `private` olan `ColumnsAsync` (707), `InsertAccountAsync` (618) ve `InsertPreS2aLicenseAsync` (630) `internal` yapılır.

- [ ] **Step 1: Docker'sız düşen testleri ve senaryo iskeletini yaz**

```csharp
[Fact] public void Yalniz_genisletir_tek_AlterColumn_RecordId_bosa() // Up'ta Drop*/Rename*/DeleteData/SqlOperation yok; AddColumn tam dört (tablo, ad), hepsi IsNullable;
// tek AlterColumnOperation: Table "PaymentShipmentStepOrders", Name "RecordId", IsNullable true, OldColumn.IsNullable false
[Fact] public void Betikte_ONLINE_yok_RecordId_NULL()   // GenerateScript(previous, target), "Server=betik-uretimi;Database=yok": \bONLINE\b yok;
// "DROP INDEX|DROP COLUMN|DROP TABLE" yok; "ALTER COLUMN [RecordId] uniqueidentifier NULL" var (EF'in kısıt bloğu kalır, senaryo da sınar)
// BankModelTests: üç decimal sütun nullable ve (18,2); RecordId nullable (SqlServerDesignModel)
```

- [ ] **Step 2: Koş** — `T(BankExpectationsS3aMigrationScriptTests|BankModelTests)`. Beklenen: derleme hatası (`BankExpectationsS3a` yok).
- [ ] **Step 3: Modeli değiştir, göçü üret** — `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet ef migrations add BankExpectationsS3a --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations`. `Up`: dört `AddColumn` (nullable) + bir `AlterColumn`; elle SQL yok. `Down` EF'in ürettiği kalır, kullanılmaz (README).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç; `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet ef migrations has-pending-model-changes --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext` → "No changes". Beklenen: geçer.
- [ ] **Step 5: SQL Server senaryosu** — `Goc_genisletir_eski_imaj_yazar_ve_okur_bos_RecordId_okunur`: önceki göçe kur; üç tablonun sütunları `Pre…` listelerine eşit; ham SQL ile eski imajın satırları (lisans `S2a.InsertAccountAsync` ve `S2a.InsertPreS2aLicenseAsync` ile, `Kind = 0` kira + iki `RecordOrders`, ödeme + adım + `RecordId`'li adım siparişi); hedefi uygula (süre `ITestOutputHelper`'a). İddialar: yeni dört sütun eski satırlarda NULL; eski imajın kolon listesiyle INSERT göçten sonra da geçer (yeni sütunlar NULL); `RecordId` NULL'lı adım siparişi INSERT'i geçer (S3d geri alındı); S3a modeli `PaymentRequestRecords.Include(RecordOrders)` ve `PaymentShipmentStepOrders`'ı düşmeden okur; `RecordId`'de varsayılan kısıt yok.
- [ ] **Step 6: Eski iki göç testini onar** — `SalesSyncS3PaymentRequestsMigrationTests`'in iki testi S3 hedefindeki şemaya bugünkü modelle yazıyordu: S3 hedefinin şema iddiaları aynen kalır, EF adımından önce son göç uygulanır: ilk testte `await migrator.MigrateAsync()` (108'deki değişken), ikincisinde `await db.GetService<IMigrator>().MigrateAsync()` (232'den sonra). Yorum: "sonraki göç bu tablolara sütun ekledi (S3a)", emsal `CustomerProjectionUniqueIdentityMigrationTests`.
- [ ] **Step 7: Derle ve koş** — `B` 0 hata; `S(BankExpectationsS3aMigration|SalesSyncS3PaymentRequestsMigration|BankDecisionsS2aMigration|BankPersonMatchingS2bMigration)` ya da CI. Başka göç testi düşerse aynı çare.
- [ ] **Step 8: Commit** — `C("feat(bank): istekteki fiyat ve kargo değerleri için yalnız genişleten göç (S3a)", <yukarıdaki dosyalar>)`

### Task 2: `begin` istekteki fiyatı ve üç kargo değerini yazar (2 sa)

**Files:** Modify `LS/Services/Sync/PaymentRequests/PaymentRequestLeaseService.cs` ((f) 335-336, (g) 339, (h) 347-371, `CheckServerTotalAsync` 555-577, `CheckShippingAsync` 661-679). Tests: `T/Controllers/Licenses/PaymentRequestBeginTests.cs`, `PaymentRequestBackfillTests.cs` (InMemory), `PaymentRequestBeginRelationalTests.cs` (SQL Server).

**Interfaces:**
- Consumes: Görev 1 sütunları; `LicenseShippingSettingsStore.Snapshot`.
- Produces (private): `CheckServerTotalAsync(...) : Task<(PaymentRequestFailed? Failure, IReadOnlyList<CountedOrder> Counted)>`, `CheckShippingAsync(...) : Task<(PaymentRequestFailed? Failure, LicenseShippingSettingsStore.Snapshot Current)>`. (h): `var byId = counted.ToDictionary(c => c.Id);` … `PriceAtRequest = byId[o].Price` (AYNI okuma; yeniden sorgu yok, Orders payreq kilidi altında değil), `ShippingThresholdAtRequest = current.FreeShippingThreshold`, `ShippingFeeAtRequest = current.Fee`, `RecipientPaysAtRequest = begin.RecipientPays`. Değişmez: Σ `PriceAtRequest` = `ProductTotal` ((f) eşitliği garanti eder). Yeniden oynatma ve geri doldurma değişmez (yeni alanlar NULL).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] public async Task Kira_istekteki_fiyatlari_ve_kargo_ayarini_yazar() // siparişler 120 ve 80 (PT 200), eşik 500, ücret 40, recipientPays false, TBB 240
// ⇒ PriceAtRequest {120, 80}, Σ = PT, ShippingThresholdAtRequest 500, ShippingFeeAtRequest 40, RecipientPaysAtRequest false; sonra ayar 1000/60, fiyat 150 ⇒ kayıt aynı
[Fact] public async Task Ayar_satiri_yokken_esik_ve_ucret_bos_alici_oder_istegin_degeri() // recipientPays true ⇒ (null, null, true)
[Fact] public async Task Yeniden_oynatma_ve_geri_doldurma_yeni_alanlari_yazmaz() // replay ⇒ ikinci satır yok, değerler aynı; backfill (Kind=Record) ⇒ dördü NULL
// PaymentRequestBeginRelationalTests (SQL Server)
[Fact] public async Task Siparis_okumasindan_sonra_degisen_fiyat_istekteki_fiyati_degistirmez() // ReadQueryHook: ilk [Orders] okumasının kancası
// kendini sonraki [Orders] okumasına kurar, o okuma olursa fiyatı ayrı bağlamdan 999 yapar ⇒ kanca hiç ateşlenmez, PriceAtRequest okunan fiyat, Σ = PT
```

- [ ] **Step 2: Koş** — `T(PaymentRequestBeginTests|PaymentRequestBackfillTests)`, `S(PaymentRequestBeginRelationalTests)`. Beklenen: ilk test, kargo testi ve ilişkisel test düşer (`PriceAtRequest` boş); yeniden oynatma/geri doldurma geçer (koruma: yazım yok); ilişkisel testin "kanca hiç ateşlenmez" kısmı bugün de tutar.
- [ ] **Step 3: Uygula** — (h)'nin yorumuna değişmezin gerekçesi ve §4.6.1-2 dayanağı.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentRequestFinishTests|PaymentRequestListTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(payment-requests): begin istekteki fiyatı ve kargo değerlerini aynı okumadan yazsın", <dosyalar>)`

### Task 3: Üç hâl, olay adları, karar kilidi, ayarların tek kaynağı (2 sa)

**Files:** Create `LS/Services/Bank/BankQuestionGate.cs`, `LS/Services/Bank/BankDecisionAppLock.cs`, `LS/Domain/Bank/BankDecisionActions.cs`; Modify `LS/Services/Sync/Commands/SalesCommandLock.cs` (54-75). Tests: Create `T/Services/Bank/BankQuestionGateTests.cs` (InMemory), `T/Services/Bank/BankDecisionAppLockRelationalTests.cs` (SQL Server); Modify `T/Services/Bank/BankOptionsTests.cs` (koruma).

**Interfaces:**
- Consumes: `ObifinConnectionService.MatchingStateAsync`/`MatchingActive`, `BankHasher.IsValidKey`, `License.BankQuestionsEnabled`/`BankQuestionsSince`, `SalesCommandLock`.
- Produces: `public enum BankQuestionState { Off, Stopped, Enabled }`; `public sealed record BankQuestionStatus(BankQuestionState State, DateTimeOffset? Since);` `BankQuestionGate.ReadAsync(LicenseDbContext db, Guid licenseId, BankOptions bank, CancellationToken ct) : Task<BankQuestionStatus>` — Off = bayrak kapalı ya da lisans satırı yok (`Since` boş; var olan sink ve tarama testleri lisans tohumlamaz, Görev 10'un koruması); Stopped = bayrak açık ve (`MatchingStateAsync != true` ya da `!BankHasher.IsValidKey(bank.HashKey)`); `BankQuestionGate.EnabledLicenses(LicenseDbContext db, BankOptions bank) : IQueryable<License>` (anahtar geçersizse boş; `MatchingActive` alt sorgusu `BankMatchSweepJob` deseniyle yerel değişkende). `public static class BankDecisionActions { Evaluated, Reevaluated, Declined, Dismissed, Restored, Reverted, ListViewed }` (`const string`, ad = değer; `Reverted`'i S3b yazar, S3a okur).
- `BankDecisionAppLock.Resource(Guid licenseId) => $"bank-decisions:{licenseId:N}"`; `AcquireSharedAsync(LicenseDbContext db, Guid licenseId, CancellationToken ct)` (`SalesCommandLock.DefaultTimeout`); `AcquireExclusiveAsync(LicenseDbContext db, Guid licenseId, TimeSpan timeout, CancellationToken ct)`; zaman aşımında `BankDecisionBusyException` (`SalesCommandRejection` sarılır). `SalesCommandLock.AcquireAsync(…, CancellationToken ct, string lockMode = "Exclusive")`: yalnız `Exclusive`/`Shared` kabul; komutun `CommandTimeout`'u `Math.Max(command.CommandTimeout, kilit süresi + 5 sn)` (atanmazsa ADO.NET'in 30 sn'si Görev 13'ün 30 sn'lik beklemesini `SqlException`'la keser, `SalesCommandRejection`'a çevrilmez; bugünkü 5 sn'lik çağıranlar 30 sn'de kalır).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Theory] // BankQuestionGateTests (§15 "üç hâlin uç tablosu"); (bayrak, bağlantı, geçerli anahtar ⇒ hâl):
// (false, Verified, true ⇒ Off: bağlantı açık olsa da), (true, Verified, true ⇒ Enabled), (true, Disabled, true ⇒ Stopped), (true, Verified, false ⇒ Stopped: HashKey boş ya da kısa)
public async Task Hal_tek_yerde_hesaplanir(bool flag, ObifinConnectionStatus status, bool validKey, BankQuestionState expected)
[Fact] public async Task Baglantisiz_ve_verisi_silinmis_lisans_Stopped_EnabledLicenses_yalniz_enabled() // BankDataPurgedAt dolu; lisans satırı yok ⇒ Off, Since boş
[Fact] public void Bekleme_ve_bayatlik_esikleri_compose_sinif_ve_appsettings_te_ayni() // (koruma, BankOptionsTests'e) compose ":-14"/":-120", new BankOptions()
// ve ApiFactory'nin IOptions<BankOptions>'ı 14 ve 120 (GraphApiVersionSingleSourceTests deseni; S3a ilk okuyan)
// BankDecisionAppLockRelationalTests (SQL Server)
[Fact] public async Task Paylasimli_kilitler_birbirini_beklemez_ozel_kilit_paylasimliyi_bekler() // iki Shared hemen; Exclusive bekler (AppLockWaiterProbe), commit ⇒ alır
[Fact] public async Task Kilit_suresi_komut_suresinden_uzunken_de_BankDecisionBusyException() // bağlantı dizesinde "Command Timeout=1", Shared tutulurken
// AcquireExclusiveAsync(2 sn) ⇒ BankDecisionBusyException (SqlException değil; CommandTimeout atanmadan kırmızı)
```

- [ ] **Step 2: Koş** — `T(BankQuestionGateTests|BankOptionsTests)`, `S(BankDecisionAppLockRelationalTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — `BankQuestionGate` özetine §2.7 ve Karar 1 (düz okuma, kill switch kilitli okuması S6); `BankDecisionAppLock` özetine Karar 2.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(SalesCommandsTests)`, `S(SalesCommandsRelationalTests)` (koruma: varsayılan kip). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): soru hâli, karar olay adları ve lisans başına karar kilidi", <dosyalar>)`

### Task 4: Beklenti çekirdeği: etkin tutar, kalan, H1/H2, güncel borç, `OrderSetReliable` (saf) (5 sa)

**Files:** Create `LS/Services/Bank/Expectations/PaymentExpectationSnapshot.cs`, `PaymentExpectationMath.cs`. Test: Create `T/Services/Bank/Expectations/PaymentExpectationMathTests.cs` (saf, veritabanı yok).

**Interfaces:**
- Consumes: Görev 1 sütunları (değer olarak), `ShippingRules.FeeToRequest`, `PaymentAllocationKind`.
- Produces (snapshot, `sealed record`): `ExpectationRecord(Guid Id, int Version, PaymentRequestKind Kind, PaymentRequestState State /*etkin*/, string ScopeKey, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, DateTimeOffset? LeaseUntil, decimal? ProductTotal, decimal? TotalBeforeBalance, decimal? NetAmount, decimal? ShippingThresholdAtRequest, decimal? ShippingFeeAtRequest, bool? RecipientPaysAtRequest, IReadOnlyList<ExpectationRecordOrder> Orders, bool MembersOutsidePerson)`; `ExpectationRecordOrder(Guid OrderId, decimal? PriceAtRequest)`; `ExpectationOrder(Guid Id, decimal Price, bool Contributes, bool InPerson, DateTimeOffset? CancelledAt, DateTimeOffset? CancelSetAt, Guid? ShipmentId, DateTimeOffset? ShipmentSetAt)`; `ExpectationAllocation(Guid ExpectationId, PaymentAllocationKind Kind, decimal Amount, DateTimeOffset CreatedAt, DateTimeOffset? ReversedAt)`; `ExpectationStepOrder(Guid OrderId, Guid? RecordId, decimal PriceAtApproval, Guid? BoundShipmentId, DateTimeOffset? BoundSetAt, bool StepLive)`.
- `PaymentExpectationMath` (static): `decimal? Requested(ExpectationRecord r)` = `NetAmount ?? TotalBeforeBalance`; `RecordAmounts Evaluate(ExpectationRecord r, IReadOnlyDictionary<Guid, ExpectationOrder> orders, IReadOnlyList<ExpectationStepOrder> steps)` → `RecordAmounts(decimal? Effective, decimal Fee, bool H1, bool H2, decimal? CurrentNet)`; `decimal? Remaining(decimal? effective, IEnumerable<ExpectationAllocation> allocations)` (etkin boşsa boş; `P` = geri alınmamış `Payment`+`OffBank`, `W` = `Waived`+`Cancelled`; `taban = etkin − P`; `taban ≤ 0 ? taban : max(0, taban − W)`); `decimal CurrentDebt(IEnumerable<decimal?> remainings)` (Σ `max(0, kalan)`, boş kalan 0; §4.6.1-2 "Güncel borç"); `bool OrderSetReliable(IReadOnlyList<(ExpectationRecord Record, RecordAmounts Amounts)> selection, decimal payment, decimal currentDebt)` (Karar 9).
- Kural (§4.6.1-2, Karar 8): etkin = Σ (iptal → 0; değilse `min(Price, PriceAtRequest, canlı ve bağlı adım siparişinin PriceAtApproval'ı)`, Karar 8e) + ücret − (TBB − istenen), en çok istenen, tabanlanmaz; ücret: `TBB > PT` ise `TBB − PT`, değilse `ShippingRules.FeeToRequest(eşik, ücret, sayılan toplam, RecipientPaysAtRequest ?? true)`; sayılan toplam = yukarıdaki Σ (iptal edilmemiş bütün `RecordOrders`; `InPerson`'a bakılmaz, iptalsiz kişiden çıkan dahil, §4.6.1-2); en az bir sipariş varken hepsi iptal → 0. H1: güncel küme (`RecordOrders` ∩ `InPerson` ∩ `Contributes`) = `RecordOrders`, her fiyat = `PriceAtRequest`. H2: düşen her sipariş iptal, kalan her fiyat ≤ `PriceAtRequest`, güncel net ≤ `NetAmount ?? istenen`. `RecordOrders` boş, boş `PriceAtRequest` ya da bulunmayan sipariş: H1/H2 yok, etkin = istenen (`Kind = Record`'da PT ve TBB de boştur).

- [ ] **Step 1: Düşen testleri yaz** (kayıt varsayılanı: 3×100 + 80 ücret; PT 300, TBB 380, Net 380, `PriceAtRequest` 100'ler; §15 "Küçülen küme")

```csharp
[Fact] public void Degismemis_kume_H1_etkin_NetAmount()                    // 380, H1, H2; kalan(boş) 380
[Fact] public void Iptalle_kuculen_kume_H2_etkin_280_iki_odemeyle_kapanir() // bir iptal ⇒ 280, H2; Payment 100 ⇒ kalan 180; +180 ⇒ 0. Bu durumdan
// ayrı kollar: (a) ilki ReversedAt ⇒ 100; (b) onun yerine iptal geri ⇒ etkin 380, H1, kalan 100; (c) ikisi birden ⇒ 200
[Fact] public void Ucret_istemis_istekte_kuculen_kumenin_ucreti_istekteki_ucrettir() // PT 200 TBB 280, bir iptal ⇒ 180
[Fact] public void Ucretsiz_istekte_iptal_esigin_altina_inince_ucret_dogar() // 3×400, eşik 1000, ücret 80, alıcı-öder false, Net 1200, Payment 1200; bir iptal ⇒ etkin 880, kalan −320, H2
[Fact] public void Esik_altina_inip_ucret_dogan_kume_NetAmountu_asar_H2_degil() // 950 + 60, eşik 1000, ücret 80, alıcı-öder false, Net 1010; 60 iptal ⇒ güncel net 1030, H2 yok, etkin 1010
[Fact] public void Ucretin_kumesi_etkin_tutarinki_kisiden_cikis_ucret_dogurmaz() // 3×400 ücretsiz, eşik 1000, ücret 80, alıcı-öder false, Net 1200; biri iptalsiz
// kişiden çıkar ⇒ ücret 0, etkin 1200, H2 yok; ayrıca kişide kalan bir fiyat 400→300 ⇒ etkin 1100 (ücret kişideki kümeden hesaplansaydı 1180)
[Theory] public void Ucret_dogmaz(bool? recipientPays, decimal? esik, decimal? ucret) // (true,1000,80), (null,1000,80), (false,null,80), (false,1000,null)
[Fact] public void Butun_siparisler_iptal_ucret_yok()                      // ⇒ etkin 0; Payment 380 ⇒ kalan −380
[Fact] public void Odemesiz_kapanis_kalani_en_cok_sifira_indirir()         // Waived 380 ⇒ 0; sonra bir iptal ⇒ 0 (−100 değil); Payment 380 iptalden sonra ⇒ −100, iptal geri ⇒ 0
[Fact] public void Bagli_adimin_PriceAtApprovali_fiyat_donusunu_borca_yazmaz() // fiyat 100→50, Payment 330, adım siparişi bağlı (BoundShipmentId, BoundSetAt),
// PriceAtApproval 50 ⇒ 0; fiyat 100'e döner ⇒ 0; adım StepLive false ⇒ kalan 50; bağlanmamış (BoundShipmentId boş) canlı adım siparişi ⇒ kalan 50
[Fact] public void Kuculup_odenmis_istekte_fiyat_artisi_ve_Ayir_kalani_acmaz() // Payment 280; 100→120 ⇒ 0; iptalsiz kişiden çıkış ⇒ 0, H2 yok
[Fact] public void Fiyat_takasi_H1_ve_H2_degil()                            // 100→120 ve 100→80, toplam aynı ⇒ etkin 360
[Fact] public void Siparissiz_bos_PriceAtRequest_ya_da_bulunmayan_siparis_etkin_istenen() // Net 380 ⇒ 380; Net boş Unconfirmed ⇒ TBB 380; siparişsiz
// Record (PT, TBB boş) Net 200 ⇒ 200, hepsi-iptal kolu tutmaz; H1/H2 yok
[Fact] public void Istekten_sonra_eklenen_siparis_kumeyi_degistirmez()     // kişinin yeni siparişi ⇒ H1
[Fact] public void Guncel_borc_sifir_ve_alti_kalani_sifir_sayar()           // 180, −100, 0, boş ⇒ 180
[Theory] public void OrderSetReliable(string durum, bool beklenen) // H1 ⇒ true; H2 ödeme = borç ⇒ true; H2 ödeme < borç ⇒ false (§2.6 "eşit"; Karar 9'un sorusuna
// bağlı, Görev 7'de de); H2 ödeme > borç ⇒ false; Record, cumulative, legacy, Delivered/Unconfirmed dışı, boş seçim, boş PriceAtRequest ⇒ false
```

- [ ] **Step 2: Koş** — `T(PaymentExpectationMathTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — tutarlar `decimal`, eşitlik tam (tolerans ve `Round` yok); sınıf özetine §4.6.1-2, §18.10 ve Karar 8-9; "S3d H1/H2, `CurrentDebt` ve `OrderSetReliable`'ı buradan çağırır (Karar 9)".
- [ ] **Step 4: Yeniden koş** — aynı süzgeç. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): beklentinin etkin tutarı, kalanı ve sipariş kümesi kuralı", <dosyalar>)`

### Task 5: Dekontun müşterisi, çift ödeme izleri ve satış senkronu hazırlığı (3 sa)

**Files:** Create `LS/Services/Bank/BankPaymentTraces.cs`; Modify `LS/Services/Sync/SalesModeGate.cs` (309-347), `LS/Program.cs` (356-377). Tests: Create `T/Services/Bank/BankPaymentTracesTests.cs` (InMemory), `BankPaymentTracesRelationalTests.cs` (SQL Server); koruma: `T/Tools/SalesSyncTests.cs`, `SalesSyncEnableRelationalTests.cs` (kapının yedi maddesi değişmez).

**Interfaces:**
- Consumes: `ShopperCustomerResolver.ResolveLinkAsync`, `PaymentPersonKey.ForCanonical`, `PaymentMatchReconciler.CandidateWindow`, `SalesModeGate` 1-2. maddeleri.
- Produces: `public sealed record PersonRef(string PersonKey, IReadOnlySet<Guid> Members);` `public sealed record ReceiptCandidate(Guid PaymentId, PaymentStatus Status, decimal Amount, DateTimeOffset PaidAt, Guid? CustomerId);` `public sealed record TransferTraces(bool PendingReceipt, bool UnlinkedApprovedPayment, IReadOnlyList<ReceiptCandidate> Receipts);`
- `public sealed class BankPaymentTraces(LicenseDbContext db)` (scoped): `Task<IReadOnlyDictionary<Guid, Guid?>> CustomersOfAsync(Guid licenseId, IReadOnlyCollection<Payment> payments, CancellationToken ct)` — saklı Id → `ShopperCustomerResolver.ResolveLinkAsync` (telefon shopper'dan, yalnız zincir geçici kopyadan geçince); null = bilinmeyen (Karar 13). `Task<TransferTraces> ForTransferAsync(Guid licenseId, PersonRef? person, decimal amount, DateTimeOffset occurredAt, CancellationToken ct)` — §5-6 (a) `Pending`, (b) `Approved`, `BankTransactionId` boş ve `!PaymentMatches.Any(PaymentId)`; ikisinde aynı tutar, `PaidAt` ±`PaymentMatchReconciler.CandidateWindow`, müşteri kişide ya da bilinmeyen (`person` null ise yalnız bilinmeyen). `Task<IReadOnlyList<Guid>> UnallocatedApprovedAsync(Guid licenseId, PersonRef person, DateTimeOffset since, CancellationToken ct)` — (c): `Approved`, `ApprovedAt ≥ since`, müşteri kişide (bilinmeyen sayılmaz), geri alınmamış tahsisi yok.
- `SalesModeGate.AutoApproveReadyAsync(LicenseDbContext db, Guid licenseId, SalesSyncOptions options, DateTimeOffset now, CancellationToken ct) : Task<bool>` — mod On ∧ madde 1 ∧ madde 2 (var olan iki private yöntem; `SalesAuditReport` koşmaz).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] public async Task Bekleyen_dekont_kisinin_obur_satirinda_ya_da_musterisiz_izdir_baska_kisininki_degil() // kişi {IG, TT}; Pending dekont TT'de
// ⇒ PendingReceipt; müşterisiz ⇒ iz; başka kişide ⇒ yok; PaidAt = OccurredAt + 2 gün ⇒ iz, + 2 gün 1 dk ⇒ yok; adaylar ReceiptCandidate olarak döner
[Fact] public async Task Harekete_bagli_reddedilmis_ya_da_tutari_farkli_odeme_iz_degil() // (b): BankTransactionId dolu, PaymentMatches.PaymentId
[Fact] public async Task Gecici_kopyadan_kanitsiz_gecen_dekontun_musterisi_bilinmeyendir() // Kp→P, telefon kanıtsız ⇒ null; kanıtlı ⇒ P
[Fact] public async Task Yayin_basindan_beri_tahsissiz_onayli_odeme_kisinin_kaydinda_sayilir() // ApprovedAt ≥ since ⇒ sayılır; önce, müşterisiz ya da tahsisli ⇒ değil; tahsisi ReversedAt'li ⇒ sayılır
[Fact] public async Task Satis_senkronu_hazirligi_mod_On_ve_ilk_iki_madde() // Off ⇒ false; alt sürümün altında etkinleştirme ⇒ false; featureLevel 2 kopya ⇒ false; hepsi ⇒ true
// BankPaymentTracesRelationalTests (SQL Server)
[Fact] public async Task Iz_sorgulari_SQLe_cevrilir() // üç sorgu ve hazırlık gerçek SQL'de, aynı sonuçlar
```

- [ ] **Step 2: Koş** — `T(BankPaymentTracesTests|SalesSyncTests)`, `S(BankPaymentTracesRelationalTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — DI kaydı; sınıf özetine §5-6 ve Karar 13 (iki pencerenin kararı).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `S(SalesSyncEnableRelationalTests)` (koruma). Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): dekont müşterisini kanıt kuralıyla oku, çift ödeme izlerini bul", <dosyalar>)`

### Task 6: Beklenti okuyucu: kişi×kapsam, kalan, güvenilmezlik, liste ve işaretler (5 sa)

**Files:** Create `LS/Services/Bank/Expectations/PaymentExpectationReader.cs`; Modify `LS/Services/Sync/PaymentRequests/PaymentRequestRules.cs`, `PaymentRequestRecordService.cs` (284-294, `Effective` ortak yere), `PaymentRequestLeaseService.cs` (`ServerOrdersAsync` 594-625), `LS/Program.cs`. Tests: Create `T/Services/Bank/Expectations/PaymentExpectationReaderTests.cs` (InMemory), `PaymentExpectationReaderRelationalTests.cs` (SQL Server).

**Interfaces:**
- Consumes: Görev 4 (`PaymentExpectationMath`), Görev 5 (`PersonRef`, `UnallocatedApprovedAsync`), `PersonMembership.GroupMembersAsync`, `PaymentPersonResolver.WithCopiesAsync`, `CustomerIdResolver.CanonicalHexOfAsync`, `PaymentRequestRules.SessionOf`.
- Produces: `PaymentRequestRules.EffectiveState(PaymentRequestState state, DateTimeOffset? leaseUntil, DateTimeOffset startedAt, DateTimeOffset? finishedAt, DateTimeOffset now) : (PaymentRequestState State, DateTimeOffset? FinishedAt)`; liste ucu bunu çağırır (koruma: `PaymentRequestListTests`). `PaymentRequestRules.IsPersonOrder(string canonicalCustomerId, IReadOnlySet<Guid> guidMembers, IReadOnlySet<string> rawMembers, Order order) : bool` — `ServerOrdersAsync`'in üyelik (`IsMember`) ve katkı (`LabelRules.Contribution`) süzgeci; begin (f), okuyucu ve S3d aynı kodu çağırır (koruma: `PaymentRequestBeginTests`).
- `public sealed record ExpectationRow(Guid RecordId, int Version, string ScopeKey, PaymentRequestState State, decimal? Requested, decimal? Effective, decimal? Remaining, DateTimeOffset RequestedAt, DateTimeOffset? FinishedAt, bool Unreliable, bool Expired, bool PaidLooking, bool OverpaidLooking, bool Selected);` — `Requested` = `NetAmount ?? TotalBeforeBalance` ("Son istenen", §4.2), `Effective` güncel toplam (§2.1 "Ekran güncel toplamı da gösterir"). `public enum AmountRuleOutcome { NoExpectation, SingleEqual, AllSumEqual, Mismatch, Ambiguous }`; `public sealed record PersonExpectations(PersonRef Person, IReadOnlyList<ExpectationRow> Rows, bool LiveLease, bool AnyOpenUnreliable, bool RequestedAgainAfterPayment, bool UnallocatedSinceStream, AmountRuleOutcome Amount, decimal? SingleRemaining, IReadOnlyList<Guid> Chosen, decimal CurrentDebt, bool OrderSetReliable);` (son beşi ve `Selected` Görev 7'de).
- `public sealed class PaymentExpectationReader(LicenseDbContext db, PaymentPersonResolver people, CustomerIdResolver ids, BankPaymentTraces traces, IOptions<BankOptions> bank)`: `Task<PersonExpectations> ReadAsync(Guid licenseId, Guid canonicalCustomerId, decimal payment, DateTimeOffset now, CancellationToken ct)`.
- Okuma: kişi = `PersonMembership.GroupMembersAsync` (grupsuzsa kayıt), hex → `WithCopiesAsync` → `PaymentRequestMembers (LicenseId, WpfCustomerId)` kapsam süzgeçsiz, bellekte ordinal; `Abandoned` hariç; kapsam gruplaması `SessionOf` Guid'iyle, `legacy`/`legacy:` önekle; "en yeni" `StartedAt`, sonra Id (bellekte, ordinal). Siparişlerde üyelik `ServerOrdersAsync`'in Guid kuralıyla (`CanonicalHexOfAsync`). Güvenilmezlik kolları §2.1 1-8 (Karar 8), yalnız açık ve süresi geçmemiş kayıtta sayılır; Birleştir/Ayır kapsamında kalan kayıt düzeyi. Liste (§4.2): kalanı ≤ 0 kayıt listelenmez; süresi geçmemişse bağsız siparişi varsa `PaidLooking`, kalanı eksiyse `OverpaidLooking` ile listelenir; tahsissiz ve siparişleri bağlı istek `PaidLooking`; en çok 20 kapsam (Karar 8j). §5-6(c) penceresi (`UnallocatedApprovedAsync`): satırın `PaidLooking`'i için o isteğin yayını, `UnallocatedSinceStream` için kişinin açık beklentilerinin yayın başlangıçlarının en küçüğü (`StreamSession.StartedAt`); yayın satırı yoksa alt sınır yok, açık beklenti yoksa iz yok. Başlangıç istekten değil yayından alınır (ödeme istekten önce gelebilir, hatırlatma istek anını yeniler).

- [ ] **Step 1: Düşen testleri yaz** (§15 "Beklentide ayrıca" ve "Küçülen küme"; kayıt varsayılanı Görev 4'ünki, A: 3×100 + 80, istek t1, yayın s0 < t1; tahsis ve adım tohumlanır; her satır bir test)

| Test | Tohum ⇒ iddia |
|---|---|
| `Gec_finish_sonraki_istegi_en_yeni_olmaktan_cikarmaz` | A t1 `FinishedAt` t3, B t2 ⇒ kapsamın beklentisi B |
| `Suresi_dolmus_Sending_eski_Deliveredi_guvenilmez_yapar_kuculme_bir_kez` | A `Delivered` t1; B `Sending` t2, `LeaseUntil` geçmiş, Net boş ⇒ B `Unconfirmed`, ikisi listelenir ve `Unreliable`, B `Requested` 380 (TBB); B'de bir iptal ⇒ `Effective` 280, `Remaining` 280 |
| `Geri_doldurulan_eski_istek_kiranin_onune_gecmez_kapsami_guvenilmez_yapar` | kira A t2; `Record` R `StartedAt` t1, `FinishedAt` t3 ⇒ beklenti A, `Unreliable` (Karar 8c) |
| `Acik_cumulative_AnyOpenUnreliable_suresi_gecmisi_engellemez` | açık `cumulative` ⇒ `AnyOpenUnreliable`; 15 gün sonra ⇒ değil |
| `Birlestirde_iki_istek_kayit_duzeyinde_Ayirda_ortak_istek_guvenilmez` | A{o1,o2} t1 200 ve B{o3} t2 100, ücretsiz ⇒ iki satır, ikisi `Unreliable`; A'ya 200 tahsis ⇒ A 0, B 100; A'da o1 iptal ⇒ A −100 (küçülme bir kez); iki kişiye kesişen kayıt ⇒ `Unreliable` |
| `Tahsissiz_bagli_siparis_RecordId_bos_ya_da_baska_kayit_guvenilmez` | A'ya 200 tahsis t3; o1'in adım siparişi bağı t4, `RecordId` boş (kart seçimi) ⇒ `Unreliable`; başka kayıt ⇒ `Unreliable`; A ⇒ güvenilir, 180 |
| `Elle_gir_tahsisten_sonra_Eksigi_silmez_damgasiz_bag_tahsissiz` | A'ya 200 tahsis t3; adımsız bağ `ShipmentSetAt` t4 ⇒ güvenilir, 180; `ShipmentSetAt` boş ⇒ `Unreliable` |
| `Kumesi_degismis_iptal_ve_fiyat_takasi_guvenilmez` | bir iptal ⇒ `Unreliable`, `Effective` 280; takas 100→120, 100→80 ⇒ `Unreliable`, `Effective` 360 |
| `Odemeden_sonra_iptal_kapsami_guvenilmez_damgasiz_iptal_sonra` | A'ya 380 tahsis t3; o1 iptal t4; B t5 {o2, o3, o4}, bakiyeden 100 (Net 280) ⇒ B `Unreliable`, `Remaining` −100; `CancelSetAt` boş ⇒ aynı (Karar 8f); iptal t2 ⇒ B güvenilir |
| `Odenmis_yayinda_yeni_istek_kalanla_acik_kuculme_bir_kez` | A'ya 380 tahsis; B 480 (A'nın üçü + o4) ⇒ 100, `RequestedAgainAfterPayment`; onun yerine o1 iptalinden sonra B 280 ⇒ −100 (−200 değil), bayrak yok |
| `Siparissiz_kayit_bagla_kapanmaz_butun_siparisi_iptal_kayit_kapanir` | `legacy` siparişsiz Net 200 ⇒ listelenir, `Unreliable`, 200; A'nın üç siparişi iptal ⇒ `Effective` 0, listelenmez |
| `Eksik_odenip_baglanmis_istek_acik_geri_alinan_adimin_bagi_bagli_sayilmaz` | 200 tahsis, adım (`RecordId` A) üçünü bağlar ⇒ 180, işaretsiz; tahsis `ReversedAt`, adım `Closed`, bağ duruyor ⇒ 380, işaretsiz |
| `Kapanmis_istek_listelenmez_bagsiz_siparisli_ve_eksi_kalanli_isaretli` | 380 tahsis, üçü bağlı ⇒ listelenmez; biri bağsız ⇒ `PaidLooking`, 0; ödemeden sonra bir iptal ⇒ −100, `OverpaidLooking`; süresi geçmiş ⇒ listelenmez |
| `Siparisleri_bagli_ve_yayindan_beri_tahsissiz_odemeli_istek_PaidLooking` | tahsissiz, üçü bağlı ⇒ `PaidLooking`, 380. Onaylı tahsissiz ödeme s0+1 sa, istek s0+2 sa, hatırlatma (`Delivered`) s0+3 sa ⇒ `UnallocatedSinceStream`, tek satır (hatırlatma, kapsamın en yenisi) `PaidLooking`; ödeme s0−1 sa ⇒ iz yok; `StreamSession` satırı yok ⇒ bir ay önceki ödeme de iz; açık beklenti yok ⇒ iz yok |
| `Dogmus_ucret_kayittaki_degerlerden_ayar_ve_alici_oder_sonradan_degisse_de` | 3×400 ücretsiz (kayıtta eşik 1000, ücret 80, alıcı-öder false, Net 1200), 1200 tahsis, bir iptal ⇒ `Effective` 880, `Remaining` −320; sonra `LicenseShippingSettings` 2000/150 ve kişide `RecipientPaysActive` ⇒ aynı (okuyucu kaydın sütunlarını geçer) |
| `En_cok_20_kapsam_en_yenileri` | 21 kapsam ⇒ 20, en eskisi düşer |
| `Sure_sinir_dahil_TTL_sifir_hepsi_gecmis_canli_kira_LiveLease` | `now` = istek anı + 14 gün ⇒ `Expired`; TTL 0 ⇒ `Expired`; `Sending`, `LeaseUntil` ileride ⇒ `LiveLease` |
| SQL Server: `Bos_RecordIdli_adim_siparisi_ham_SQLle_yazilir_okuyucu_tahsissiz_bagli_sayar_kalan_ayni`, `Okuyucu_sorgulari_SQLe_cevrilir_harfle_ayrilan_session_kapsami_ayni_yayindir` | S3d geri alındı (§15 göç testleri); kapsam `SessionOf` Guid'iyle gruplanır |

- [ ] **Step 2: Koş** — `T(PaymentExpectationReaderTests|PaymentRequestListTests)`, `S(PaymentExpectationReaderRelationalTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — DI kaydı; sınıf özetine §2.1, §4.2, Karar 8 ve "tahsisi ilk S3b yazar; S3a'da prod'da tahsis ve adım yok, testler tohumlar".
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentRequest)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): kişinin isteklerinden beklenti, kalan ve istek listesi türet", <dosyalar>)`

### Task 7: Varsayılan seçim, güncel borç ve `OrderSetReliable` (2 sa)

**Files:** Modify `LS/Services/Bank/Expectations/PaymentExpectationReader.cs`. Tests: `T/Services/Bank/Expectations/PaymentExpectationReaderTests.cs`. **Interfaces:** Consumes Görev 4 (`CurrentDebt`, `OrderSetReliable`), Görev 6. Produces `PersonExpectations`'ın `Amount`, `SingleRemaining`, `Chosen`, `CurrentDebt`, `OrderSetReliable`'ı ve satırların `Selected`'ı. Uygun = açık, süresi geçmemiş, güvenilir, `session:`. `Amount` §5-5: tek eşit, yoksa bütün uygunların toplamı; tek uygun eşit değilse `Mismatch` (`SingleRemaining`), birden çoksa `Ambiguous`, uygun yoksa `NoExpectation`. Seçim §4.2: önce §5-5'in seçtiği, yoksa uygunlar en eskiden havale bitene dek; işaretli satırlar (süresi geçmiş, güvenilmez, `PaidLooking`, `OverpaidLooking`) seçilmez, yalnız kümesi değiştiği için güvenilmez olan tek açık istek seçili gelir. `CurrentDebt` = `CurrentDebt(seçilenlerin kalanları)`, `OrderSetReliable` = `OrderSetReliable(seçim, payment, CurrentDebt)` (boş seçim `false`, Karar 9).

- [ ] **Step 1: Düşen testleri yaz** — `Varsayilan_secim_tam_esit_one_gecer_toplam_esitse_hepsi_degilse_en_eskiden` (uygun A 200 t1, B 300 t2: 300 ⇒ `SingleEqual`, `Chosen` [B]; 500 ⇒ `AllSumEqual`, [A, B]; 400 ⇒ `Ambiguous`, [A, B]; yalnız A ve 150 ⇒ `Mismatch`, `SingleRemaining` 200, [A]); `Isaretli_istekler_secilmez_yalniz_kumesi_degismis_tek_acik_secili` (süresi geçmiş, `cumulative`, `PaidLooking`, `OverpaidLooking` satırları `Selected` false; tek açık isteğin bir siparişi iptal ⇒ `Unreliable` ve `Selected`; ikinci açık istek varken seçilmemiş; uygun yoksa `NoExpectation`); `Guncel_borc_ve_OrderSetReliable_varsayilan_secimden` (H1 tek istek, 380 ⇒ `CurrentDebt` 380, true; istek yok ⇒ `Chosen` boş, 0, false; H2 280 ve ödeme 280 ⇒ true, 200 ⇒ false, Karar 9).
- [ ] **Step 2: Koş** — `T(PaymentExpectationReaderTests)`. Beklenen: yeni testler düşer.
- [ ] **Step 3: Uygula** — sınıf özetine §4.2 ve §5-5.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentExpectationMathTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): beklentiden varsayılan istek seçimi ve sipariş kümesinin güvenilirliği", <dosyalar>)`

### Task 8: Otomatik onay kuralı ve sorma nedeni metinleri (saf) (2,5 sa)

**Files:** Create `LS/Services/Bank/BankAutoApproveRule.cs`, `LS/Domain/Bank/BankAskReasonTexts.cs`. Tests: Create `T/Services/Bank/BankAutoApproveRuleTests.cs`, `T/Domain/BankAskReasonTextsTests.cs` (saf).

**Interfaces:**
- Consumes: `BankAskReason`, `BankAskReasons.Format`, Görev 6 (`AmountRuleOutcome`).
- Produces: `public sealed record BankRuleInput(bool HasProposal, PaymentMatchLayer Layer, bool SupportedByIban, bool TxHashPresent, bool TxHashValid, int IbanPersonCount, bool ProposalHasBankConfirm, bool IbanShared, bool IbanDisputed, bool CustomerCanonical, AmountRuleOutcome Amount, bool AnyOpenUnreliable, bool RequestedAgainAfterPayment, bool LiveLease, bool SalesSyncReady, bool PendingReceipt, bool UnlinkedApprovedPayment, bool UnallocatedSinceStream, TimeSpan Age, bool UnverifiedGapReceipt, IReadOnlyList<BankAskReason> CandidateReasons);`
- `public sealed record BankRuleResult(IReadOnlyList<BankAskReason> Reasons, bool WouldAutoApprove);` `public static class BankAutoApproveRule { public const int Version = 1; public static readonly TimeSpan MaxAge = TimeSpan.FromDays(3); public static BankRuleResult Evaluate(BankRuleInput input); }` — koşullar 2-8 (Karar 7), ayrık ve enum sırasıyla; `WouldAutoApprove` = öneri var ∧ neden yok; bayrak girdi değildir.
- `BankAskReasonTexts.Text(BankAskReason reason, decimal? requested, decimal amount, string? receiptUsername) : string` — §5.2 metinleri birebir; `AmountMismatch` "İstenen {X} ₺, gelen {Y} ₺" (tr-TR, iki ondalık); `ReceiptOtherCustomer` Karar 7'nin eksiz metni (dekontun müşterisinin kullanıcı adı).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] public void Butun_kosullar_tutarsa_neden_yok_WouldAutoApprove()
[Theory] public void Her_kosulun_kodu(string durum, BankAskReason beklenen) // öneriyle doğan 17 kod (§5.2'nin 18'i, IbanOtherCustomer hariç: o yalnız
// önerisizde doğar, §2.4) ve Karar 7'nin alt durumları: UsernameOnly; NameOnly;
// IbanNotConfirmed (bağ yok / BankConfirm yok); IbanShared (küme 2 / Shared); IbanDisputed; IbanHashUnverified (özet yok / geçersiz); CustomerNotCanonical;
// NoExpectation; AmountMismatch; AmbiguousExpectations; ExpectationUnreliable (açık güvenilmez / yinelenmiş); RequestInProgress; SalesSyncNotReady;
// PendingReceipt; UnlinkedApprovedPayment ((b) / (c)); ReceiptOtherCustomer; TooOld (3 gün 1 dk; tam 3 gün tutar)
[Fact] public void Kosullar_durmadan_degerlendirilir() // UsernameOnly, IbanNotConfirmed, NoExpectation, TooOld birlikte
[Fact] public void Oneri_yoksa_yalniz_aday_nedenleri_ve_TooOld_WouldAutoApprove_false() // CandidateReasons'tan IbanShared ve
// IbanOtherCustomer, UnverifiedGapReceipt'ten ReceiptOtherCustomer, 3 gün 1 dk ⇒ TooOld; kişiye bağlı koşullar (2-6) tutmasa da kodları yazılmaz
// BankAskReasonTextsTests: her kodun metni §5.2 ile birebir; "İstenen 380,00 ₺, gelen 280,00 ₺"; ünsüzle biten kullanıcı adı "ornek_hesap adlı
// müşterinin dekontuyla aynı tutar"; kullanıcı adı yok ⇒ "Başka bir müşterinin dekontuyla aynı tutar" (Karar 7)
```

- [ ] **Step 2: Koş** — `T(BankAutoApproveRuleTests|BankAskReasonTextsTests)`. Beklenen: derleme hatası.
- [ ] **Step 3: Uygula** — özete §5.1-5.2, Karar 7; `Version` S5'te artar (§11.4).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): otomatik onay kuralı sorma nedenlerini ve ölçüm bayrağını üretsin", <dosyalar>)`

### Task 9: Eşleştiricide hesap/kayıt, bağdaştırıcıda gap planı (3 sa)

**Files:** Modify `LS/Services/Bank/PaymentMatcher.cs` (`MatchOnceAsync` 225-312, `IbanPersonsAsync` 351-376, `CandidatePersonsAsync` 182-198, `Set` 477-483), `LS/Services/Bank/PaymentMatchReconciler.cs` (`TryResolveGapOnceAsync` 285-317, `LinkAsync` 484-510). Tests: `T/Services/Bank/PaymentMatcherTests.cs`, `PaymentMatchReconcilerTests.cs` (InMemory).

**Interfaces:**
- Consumes: S2b eşleştiricisi ve bağdaştırıcısı (K1-K5 değişmez), `CustomerIbanMemory.LearnedFrom`.
- Produces: `public sealed record MatchComputation(Guid? ProposedWpfCustomerId, string? ProposedPersonKey, PaymentMatchLayer Layer, decimal Confidence, string Evidence, PaymentMatchStatus Status, bool SupportedByIbanMemory, string? Exclusion, int IbanPersonCount, bool ProposedPersonHasBankConfirm, IReadOnlyList<Guid> Candidates);` `public Task<MatchComputation> ComputeAsync(BankTransaction tx, string? evidenceSuffix, CancellationToken ct)` (izleyiciye dokunmaz, kaydetmez, kilit yok); `public static void Apply(PaymentMatch m, MatchComputation c)` (bugünkü `Set`). `MatchOnceAsync` = satır + K1 + `ComputeAsync` + `Apply` + `SaveAsync`; `CandidatePersonsAsync` = aynı geçişin adayları. `IbanPersonsAsync` bağın `LearnedFrom`'unu da okur: kişinin sayılan bağlarından biri `BankConfirm` mı.
- Bağdaştırıcı: `public sealed record GapPlan(Guid GapId, Guid PaymentId, string PayerName, Guid ReceiptCustomerId);` `public Task<GapPlan?> PlanGapAsync(BankTransaction tx, CancellationToken ct)` (`TryResolveGapOnceAsync`'in seçimi, yazmaz); `public Task<bool> ConfirmsAsync(PaymentMatch row, BankTransaction tx, Guid receiptCustomer, string? payerName, CancellationToken ct)` (`SameProposalPersonAsync` ∨ `NamesPayer`); `public Task<bool> ExistingLinkVerifiedAsync(PaymentMatch row, BankTransaction tx, CancellationToken ct)` (`Status = ConfirmedByHuman` ∨ dekontun `PayerName`'iyle `NamesPayer` ∨ hareketin en yeni `BankMatchManual`/`BankMatchUnmatch` denetimi (`AuditLogs`, `TargetId` = hareket) `BankMatchManual`; Karar 4(4)); `public Task LinkVerifiedAsync(PaymentMatch row, BankTransaction tx, GapPlan plan, CancellationToken ct)` (verilen izlenen satıra bağ, `Status`, `ActualWpfCustomerId`, `DecidedAt`, `LearnIbanAsync(HumanApproval)`, gap kapanışı; kaydetmez). `TryResolveGapOnceAsync` = plan + `LinkAsync` + kapanış + kayıt (davranış aynı).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] public async Task Hesap_kaydetmez_kayit_ayni_alanlari_yazar() // ComputeAsync ⇒ izleyici boş, satır yok; MatchAsync aynı öneri, katman, güven, kanıt, sürüm 2, IBAN desteği
[Fact] public async Task IBAN_kumesi_kisinin_BankConfirm_bagini_bilir()  // IG bağı HumanApproval, TT bağı BankConfirm ⇒ true; yalnız HumanApproval ⇒ false
[Fact] public async Task Adaylar_hesapla_ayni_gecisten_gelir()            // (koruma) CandidatePersonsAsync'in S2b testleri ve ComputeAsync.Candidates aynı
[Fact] public async Task Gap_plani_yazmaz_TryResolveGapin_bagladigi_dekontu_doner() // plan ⇒ izleyici boş, gap açık; ardından TryResolveGapAsync aynı dekontu bağlar
[Fact] public async Task Dogrulama_onerinin_kisisi_ya_da_gonderen_adi()  // ConfirmsAsync: kişinin öbür satırı (v2) ⇒ true; yalnız tutar/zaman ⇒ false
```

- [ ] **Step 2: Koş** — `T(PaymentMatcherTests|PaymentMatchReconcilerTests)`. Beklenen: derleme hatası; sonra yalnız yeni testler düşer.
- [ ] **Step 3: Uygula** — iki sınıf özetine "hesap/kayıt ayrımı karar katmanı içindir (Görev 10-11), gölge yolu aynı kalır".
- [ ] **Step 4: Yeniden koş** — `T(PaymentMatcherTests|PaymentMatchReconcilerTests|MatchingSinkTests|BankMatchSweepJobTests|PaymentMatchReconcileJobTests|AdminBankaEslestirmePageTests)`, `S(PaymentMatcherConcurrencyTests|PaymentMatchReconcilerConcurrencyTests|SharedIbanMatcherRelationalTests)`. Beklenen: hepsi geçer (koruma: var olan testler değişmez).
- [ ] **Step 5: Commit** — `C("refactor(bank): eşleştiricide hesap ile kaydı, gap çözümünde plan ile bağı ayır", <dosyalar>)`

### Task 10: Değerlendirme iskeleti: hâl, gölge yol, tek kayıt, yeniden deneme, sink ve tarama (3 sa)

**Files:** Create `LS/Services/Bank/BankPaymentDecisionService.cs`, `LS/Services/Bank/BankEvaluationQueue.cs`, `T/TestHelpers/BankServiceGraph.cs`; Modify `LS/Services/Bank/MatchingBankTransactionSink.cs` (38-70), `BankMatchSweepJob.cs` (kurucu, `RunAsync` 88-143, sınıf özeti), `LS/Program.cs`. Tests: Create `T/Services/Bank/BankPaymentDecisionServiceTests.cs` (InMemory), `BankEvaluationRelationalTests.cs` (SQL Server); Modify `MatchingSinkTests.cs` (`Provider` 70-84), `BankMatchSweepJobTests.cs` (`Job` 64-69), `BankDecisionLockRelationalTests.cs` (83), `IbanReevaluationRelationalTests.cs` (97), `BankJobsDiTests.cs` (57).

**Interfaces:**
- Consumes: Görev 3-9.
- `public enum BankEvaluationOutcome { Shadow, AlreadyDecided, Excluded, Awaiting, Unmatched, ClosedByReceipt, Missing, GaveUp }`; `public sealed class BankPaymentDecisionService(LicenseDbContext db, PaymentMatchReconciler reconciler, PaymentExpectationReader expectations, BankPaymentTraces traces, IOptions<BankOptions> bank, IOptions<SalesSyncOptions> sales, ILogger<BankPaymentDecisionService> log)`: `Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx, BankDecisionSurface surface, CancellationToken ct)`. Bu görev Karar 4'ün (1), (7) ve (8) dallarını kurar, öbürleri Görev 11.
- Girdiler: `ComputeAsync`, `PlanGapAsync`, öneri kişisinde `ReadAsync(…, tx.Amount)` (§5-6(c) onun `UnallocatedSinceStream`'i), `ForTransferAsync`, `AutoApproveReadyAsync`, `BankIbanStates`, önerisizde aday nedenleri kanıttan (`iban-memory-shared:` → `IbanShared`, `conflict:` → `IbanOtherCustomer`) → `BankAutoApproveRule.Evaluate`. Yazım: `Apply`, `Decision`, `DecisionRevision = 1`, `AskReasons`, `DecidedVia = surface`, `LastTransferAt` (Karar 1; `max(eski, min(OccurredAt, now))`, özet geçersiz olsa da), olay `Evaluated` (`ActorKind = System`, `Surface`, `TxId`, `WpfCustomerId` = öneri, `ExpectationId` tek seçimde, `AskReasons`, `WouldAutoApprove` ve `OrderSetReliable` (Karar 9, 19), `RuleVersion = BankAutoApproveRule.Version`, `DetailsJson` = `{expectations:[{id,version,remaining}], requested, receiptPaymentId, gapId}`).
- İskelet (Karar 2-3; testlerin belirlemediği sıra):

```csharp
for (var attempt = 1; ; attempt++)
{
    var fresh = await FreshAsync(tx.Id, ct); if (fresh is null) return BankEvaluationOutcome.Missing;       // her denemede taze
    var st = await BankQuestionGate.ReadAsync(_db, fresh.LicenseId, _bank.Value, ct);
    if (st.State != BankQuestionState.Enabled || fresh.OccurredAt < st.Since) return await ShadowAsync(fresh, st, ct); // Karar 1
    await using var trx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
    try {
        if (trx is not null) await BankDecisionAppLock.AcquireSharedAsync(_db, fresh.LicenseId, ct);
        var outcome = await DecideAsync(fresh, surface, ct);     // Karar 4; yalnız izleyiciye yazar
        await _db.SaveChangesAsync(ct);                          // satır, karar, gap, IBAN durumu, olay: tek kayıt
        if (trx is not null) await trx.CommitAsync(ct);
        return outcome;
    } catch (Exception ex) when (IsRetryable(ex)) { _db.ChangeTracker.Clear(); if (attempt == 2) return GaveUp(fresh.Id, ex); }
}
```

- `BankEvaluationQueue` (static): `IQueryable<BankTransaction> Pending(LicenseDbContext db, BankOptions bank, DateTimeOffset now)` — `EnabledLicenses` ile birleşen, gelen, tutarı sıfır olmayan, `OccurredAt ≥ BankQuestionsSince`, `FetchedAt < now − FetchGrace`, satırı yok ya da `Decision = None`; `LookbackDays` UYGULANMAZ (uzun kapalı bayrağın satırları da boşalsın). Tarama 1b ve `stuckCount` (Görev 15) bunu kullanır.
- `BankMatchSweepJob(LicenseDbContext db, PaymentMatchReconciler reconciler, BankPaymentDecisionService decisions, IOptions<BankOptions> bank, ILogger<BankMatchSweepJob> log)` (`Pending` ve 3. aşamanın `EnabledLicenses`'ı ayarı ister; bağdaştırıcınınki private): 1. aşama `EvaluateAsync(tx, Sweep)`; 1b `Pending` (en eskiden, `MaxPerRun`); 2. aşama değişmez. Sink alt kapsamdan `BankPaymentDecisionService` çözer, `EvaluateAsync(tx, Sink)`.
- `BankServiceGraph.Build(LicenseDbContext db, BankOptions? bank = null, SalesSyncOptions? sales = null)` → `(PaymentMatcher, PaymentMatchReconciler, BankPaymentDecisionService, BankMatchSweepJob)` doğrudan kuran üç test kurucusu için; `BankServiceGraph.AddTo(IServiceCollection services)` üretimin banka kayıtları, `MatchingSinkTests.Provider` ona geçer.

- [ ] **Step 1: Düşen testleri yaz** (tohum: lisans `BankQuestionsEnabled`, `Since` = hareketten önce, bağlantı `Verified`, geçerli anahtar; S2b'nin "okuyucu önce" deseni)

```csharp
[Theory] public async Task Golge_yol_birebir_karar_ve_olay_yazmaz(string hal) // bayrak kapalı / Since öncesi / Disabled ⇒ bugünkü satır
// (Proposed, sürüm 2), Decision None, rev 0, BankDecisionEvents 0; BankIbanState yaratılmaz, tohumlu satırın LastTransferAt'i ilk ikisinde ilerler, Disabled'da değil
[Fact] public async Task Oneri_Awaiting_revizyon_1_nedenler_ve_olay_tek_kayitta() // kullanıcı adı, geçerli özet, bağ yok, istek yok, mod Off ⇒ Awaiting, rev 1,
// AskReasons "UsernameOnly,IbanNotConfirmed,NoExpectation,SalesSyncNotReady" (enum sırası), DecidedVia Sink, DecidedAt boş; olay Evaluated, System,
// WpfCustomerId öneri, RuleVersion 1, WouldAutoApprove false, OrderSetReliable false (öneri var, seçim boş; Karar 9)
[Fact] public async Task Oneri_ve_aday_yoksa_Unmatched()            // no-signal, ambiguous:2, ambiguous-name:2 ⇒ WouldAutoApprove false, OrderSetReliable boş
[Fact] public async Task Ortak_IBAN_ve_celiski_adaylarla_Awaiting()  // iban-memory-shared:2 ⇒ IbanShared; conflict ⇒ IbanOtherCustomer; WouldAutoApprove false
[Fact] public async Task Otomatik_onay_bayragi_acik_ve_kural_tutsa_da_Awaiting() // BankConfirm bağı, eşit tek beklenti, mod On, hazır ⇒ Awaiting, AskReasons boş,
// WouldAutoApprove true, OrderSetReliable true, Payment yok; + istekten önce onaylanmış, yayından sonraki tahsissiz ödeme ⇒ UnlinkedApprovedPayment, false
[Fact] public async Task Karar_katmanindaki_satira_ikinci_degerlendirme_dokunmaz()  // sink iki kez ⇒ tek olay, rev 1
[Fact] public async Task LastTransferAt_ilerler_geri_gitmez_ileri_tarih_kirpilir_satir_yaratilmaz()
[Fact] public async Task Iki_cakismada_hicbir_sey_yazilmaz_GaveUp_log_yalniz_Id() // kanca iki kez DbUpdateConcurrencyException ⇒ GaveUp; satır ve olay yok;
// uyarı logunun özellikleri yalnız Id ve tür (§12); ardından tarama 1b ⇒ Awaiting
[Fact] public async Task Tarama_karar_bekleyen_None_satirini_30_gunden_eski_olsa_da_secer_FetchGrace_bekler()
// BankEvaluationRelationalTests (SQL Server)
[Fact] Olay_yazilamazsa_karar_satiri_da_yazilmaz()  // kanca olayın Action'ını 33 karaktere çıkarır (SQL 2628) ⇒ istisna, satır da olay da yok, gap ve IBAN
// durumu değişmez; kanca kapalı ikinci çağrı ⇒ ikisi birlikte
[Fact] Sink_ve_tarama_ayni_hareketi_tek_satir_tek_olayla_bitirir() // RaceSaveHook.Once: rakip önce commit ⇒ 2601, yeniden deneme AlreadyDecided; tek satır, tek Evaluated, rev 1
[Fact] Degerlendirme_ile_onay_bagdastirmasi_yarisinda_dekont_gape_duser() // bağdaştırmanın kaydından önce değerlendirme commit ⇒ MatchAsync 2601, kazanan
// Awaiting, K2 Stale, yeniden deneme K3 ⇒ gap NoCandidate, satırın PaymentId'si boş
[Fact] Bekleme_kuyrugu_SQLe_cevrilir()                     // BankEvaluationQueue.Pending
```

- [ ] **Step 2: Koş** — `T(BankPaymentDecisionServiceTests|MatchingSinkTests|BankMatchSweepJobTests|BankJobsDiTests)`, `S(BankEvaluationRelationalTests)`. Beklenen: derleme hatası; sonra yeni testler düşer, var olan sink/tarama testleri (koruma) geçer.
- [ ] **Step 3: Uygula** — DI kaydı; sink ve tarama özetlerine karar yolu, 1b ve `LookbackDays`'in yalnız gölgede geçtiği; servis özetine Karar 1-5.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentMatch|ObifinPollJobTests)`, `S(BankEvaluationRelationalTests|BankDecisionLockRelationalTests|IbanReevaluationRelationalTests|PaymentMatchRaceTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): havaleyi tek kayıtta değerlendir, sink ve tarama karar yoluna geçsin", <dosyalar>)`

### Task 11: Değerlendirmenin dalları: dışlama, silinmiş açıklama, dekont ve havale, yönetici kararı (5 sa)

**Files:** Modify `LS/Services/Bank/BankPaymentDecisionService.cs`. Tests: `T/Services/Bank/BankPaymentDecisionServiceTests.cs`, `BankEvaluationRelationalTests.cs`. **Interfaces:** Consumes Görev 9 (`PlanGapAsync`, `ConfirmsAsync`, `ExistingLinkVerifiedAsync`, `LinkVerifiedAsync`), Görev 10. Produces Karar 4'ün (2)-(6) dalları; koşul 8'in girdisi (`UnverifiedGapReceipt`) gap planından ya da (4)'ün çözdüğü dekonttan; `WouldAutoApprove` Karar 19'la.

- [ ] **Step 1: Düşen testleri yaz** (Görev 10'un tohumu)

```csharp
[Fact] public async Task Dislanan_hareket_Excluded()                 // CCP kodu ve USD ⇒ Excluded, olay, AskReasons boş, WouldAutoApprove boş
[Fact] public async Task Dogrulanmamis_tek_aday_gap_baglanmaz_ReceiptOtherCustomer() // başka kişinin dekontu ⇒ Awaiting, PaymentId boş, gap açık,
// DetailsJson.receiptPaymentId; öneri dekontun kişisi ⇒ ClosedByReceipt, WouldAutoApprove false, gap ResolvedBankTransactionId, bağ HumanApproval
[Fact] public async Task Onceden_dogrulanmis_bag_ClosedByReceipt_dogrulanmamis_bag_cozulur_Awaiting() // ConfirmedByHuman ⇒ ClosedByReceipt, alanlar aynı;
// tutar/zaman bağı (dekont başka kişinin) ⇒ PaymentId, Actual, DecidedAt, IbanConfirmedAt boş, gap UnlinkedByAdmin açık, Awaiting, receiptPaymentId,
// AskReasons ReceiptOtherCustomer içerir; hiçbir yolda PaymentId'li Awaiting yok
[Fact] public async Task Aciklamasi_silinmis_None_satir_bagliysa_ClosedByReceipt_degilse_Unmatched_oneri_bosalir()
[Fact] public async Task DecidedAt_dolu_PaymentId_bos_None_satir_Unmatched_alanlar_kalir() // Karar 4(5): Actual ve DecidedAt aynı, uyarı logu
[Fact] public async Task Elle_eslenip_ayni_musterinin_dekontu_ilistirilen_satir_ClosedByReceipt_karar_ve_bag_kalir() // bayrak kapalıyken elle
// eşleme (ManualOnly, öneri başka kişi; BankMatchManual denetimi), ReconcileApprovalAsync aynı müşterinin dekontunu iliştirir; bayrak açılır ⇒ ClosedByReceipt;
// Actual, DecidedAt, IbanConfirmedAt, ManualMatch bağı aynı, gap yok; denetimden sonra BankMatchUnmatch ve LinkAsync'in önerisiz bağı ⇒ çözülür, Awaiting
// BankEvaluationRelationalTests (SQL Server)
[Fact] Bayrak_kapaliyken_dekonta_baglanan_satir_bayrak_acilinca_soru_ve_odeme_olmadan_kapanir() // §15: bayrak kapalıyken sink gölgede yazar, ReconcileApprovalAsync
// bağlar (ConfirmedByHuman); bayrak açılır, Since hareketten önce ⇒ tarama 1b ClosedByReceipt, Payments sayısı aynı
[Fact] Yalniz_tutar_ve_zamanla_baglanmis_baska_kisinin_satiri_cozulur_sorulur()
[Fact] Sink_duserse_onay_isi_baglar_tarama_kapatir()       // sink yok, ReconcileApprovalAsync bağlar, tarama 1b ⇒ ClosedByReceipt
```

- [ ] **Step 2: Koş** — `T(BankPaymentDecisionServiceTests)`, `S(BankEvaluationRelationalTests)`. Beklenen: yeni testler düşer.
- [ ] **Step 3: Uygula** — servis özetine §3 "önceden dekonta bağlanmış `None` satır" ve §4.4.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(PaymentMatch|MatchingSinkTests|BankMatchSweepJobTests)`, `S(PaymentMatchReconcilerConcurrencyTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): değerlendirme dekont bağını doğrulasın, dışlananı ve silinmiş açıklamayı kapatsın", <dosyalar>)`

### Task 12: `Unmatched` kilidi, RCSI'da jeton, `Unmatched → Awaiting` (4 sa)

**Files:** Modify `LS/Services/Bank/BankPaymentDecisionService.cs`, `BankMatchSweepJob.cs` (3. aşama). Tests: Modify `PaymentMatcherTests.cs` (906), `PaymentMatchReconcilerTests.cs` (1562, 1581, 1604), `BankMatchSweepJobTests.cs` (576), `BankDecisionLockRelationalTests.cs` (47, 91, 125), `BankEvaluationRelationalTests.cs`; Create `T/Services/Bank/BankDecisionTokenRcsiRelationalTests.cs` (SQL Server), `T/Services/Bank/UnmatchedReevaluationTests.cs`, `T/Services/Bank/DecisionWriteConventionTests.cs` (InMemory).

**Interfaces:**
- Consumes: Görev 10-11, `BankDecisionActions.Declined`/`Reverted`, `PaymentMatchReconciler.ReevaluationSince`, #573'ün `BlockedRequestProbe`'u.
- Produces: `BankPaymentDecisionService.ReevaluateUnmatchedAsync(Guid transactionId, BankDecisionSurface surface, CancellationToken ct) : Task<bool>` (Karar 15; `ComputeAsync(tx, PaymentMatcher.ReevaluationEvidenceSuffix)`, K1 dışı; kural girdileri Görev 10'unkiler, gap planı yalnız koşul 8 için, bağ kurmaz; `Reevaluated` `Evaluated`'ın `DetailsJson` biçimini yazar). Tarama 3. aşaması `ReevaluateUnmatchedAfterIbanChangesAsync`: `EnabledLicenses`, `Decision = Unmatched`, Karar 15'in seçimi, en yeniden, `MaxReevaluationsPerRun`; sayaçlar 1-2. aşamayla ortak.
- Kilitler (K1-K5) DEĞİŞMEZ; testler genişler. Sözleşme testi (`GroupIdWriteConventionTests` deseni): sunucu kodunda `Decision`/`DecisionRevision`'a `ExecuteUpdate` (`SetProperty`) ya da ham SQL `UPDATE … SET` ile yazım yok (göçler hariç; Karar 2).

- [ ] **Step 1: Koruma testlerini yaz**

```csharp
// beş InMemory kilit testi ve üç ilişkisel kilit testi [Theory] olur:
[Theory] // InlineData: Awaiting, Unmatched, Excluded, Dismissed, ClosedByReceipt (koruma: kilit zaten != None)
public async Task Karar_katmanindaki_satir_yeniden_hesaplanmaz(PaymentMatchDecision decision)
// BankDecisionTokenRcsiRelationalTests (SQL Server; önkoşul ReadCommittedSnapshot.IsOnAsync)
[Fact] Ucustaki_karar_yazimi_golge_yeniden_hesabi_bekletir_jeton_dusurur() // ham SqlConnection işlemi: UPDATE … Decision = N'Awaiting', DecisionRevision = 1,
// UpdatedAt = @t (commit yok); ayrı bağlamda MatchAsync ⇒ WaitsOnAsync true; commit ⇒ satır Awaiting, öneri ve kanıt kararınki (K1 taze satırda dokunmadı)
[Fact] Ucustaki_karar_yazimi_dekont_baglamasini_bekletir_gap_yazilir()     // K2: ReconcileApprovalAsync ⇒ gap NoCandidate, PaymentId boş
[Fact] Ucustaki_karar_yazimi_yeniden_degerlendirmeyi_bekletir_sayilmaz()  // K4b: ReevaluateUndecidedAsync ⇒ null
// DecisionWriteConventionTests: kalıp teorileri (yasak ve izinli örnekler) + sunucu kaynağı taraması
```

- [ ] **Step 2: Koş** — `T(PaymentMatcherTests|PaymentMatchReconcilerTests|BankMatchSweepJobTests|DecisionWriteConventionTests)`, `S(BankDecisionLockRelationalTests|BankDecisionTokenRcsiRelationalTests)`. Beklenen: geçer (koruma: S2b kilitleri + jeton). Kırmızı bir kez gösterilir, geri alınır, sonuç commit gövdesine: uçuştaki ham UPDATE `Decision` ve `DecisionRevision`'ı `UpdatedAt` OLMADAN yazar ⇒ commit'ten sonra üç yazım da geçer (öneri ezilir, `Awaiting` satıra dekont bağlanır, yeniden değerlendirme sayılır); damga geri gelince yeşil. Kanıtlanan sözleşmedir (§2.4 "`Decision` yazan her yol `UpdatedAt`'i ilerletir"), S2b'nin kilidi değil.
- [ ] **Step 3: `Unmatched` testlerini yaz** — `UnmatchedReevaluationTests`: `Unmatched_satir_bag_gelince_Awaiting_revizyon_artar_reeval_olay_otomatik_olmaz` (rev 1→2, `;reeval`, `Reevaluated`, `WouldAutoApprove` false), `Hayir_denmis_ya_da_geri_alinmis_satira_dokunulmaz` (`Declined`/`Reverted` olayı ⇒ false, satır aynı), `Aciklamasi_silinmis_dislanan_pencere_disi_ve_enabled_olmayan_satira_dokunulmaz`, `Oneri_cikmazsa_Unmatched_kalir_yalniz_kanit_yazilir_tarama_ikinci_kez_secmez`; `BankEvaluationRelationalTests.Unmatched_yeniden_degerlendirmesi_araya_giren_kapatmayla_carpisinca_dokunmaz` (RaceSaveHook: `Dismissed` commit ⇒ `Reevaluated` yok).
- [ ] **Step 4: Koş** — `T(UnmatchedReevaluationTests)`, `S(BankEvaluationRelationalTests)`. Beklenen: derleme hatası (`ReevaluateUnmatchedAsync` yok).
- [ ] **Step 5: Uygula** — sınıf özetlerine `Unmatched` istisnasının ayrı yol olduğu (kilit gevşemedi) ve RCSI'da jetonun hakem olduğu.
- [ ] **Step 6: Yeniden koş** — Step 2 ve 4'ün süzgeçleri. Beklenen: geçer.
- [ ] **Step 7: Commit** — `C("feat(bank): eşleşmeyen havale IBAN değişince ayrı yoldan soruya dönsün; kilit Unmatched'ı da kapsar", <dosyalar>)`

### Task 13: Gölge sıfırlaması karar kilidini alsın (2 sa)

**Files:** Modify `LS/Services/Bank/ObifinConnectionService.cs` (`UpsertWithResultAsync` 390-421, `SaveAsync` 432-461, özet). Tests: `T/Services/Bank/ObifinConnectionServiceConcurrencyTests.cs` (SQL Server). **Interfaces:** Consumes Görev 3 (`BankDecisionAppLock`), Görev 10 (değerlendirmenin paylaşımlı kilidi). Produces: kimlik değişiminde ilişkisel yolda işlem açılır, `BankDecisionAppLock.AcquireExclusiveAsync(_db, licenseId, ResetLockTimeout = 30 sn)`; `HasBankDecisionsAsync`, yükleme, silme ve kayıt aynı işlemde, commit sonda; kilit alınamazsa `ConcurrentMatchWriteMessage` (Karar 2).

- [ ] **Step 1: Düşen testleri yaz** (ikisinde de önce `ReadCommittedSnapshot.IsOnAsync` doğru: RCSI kapalıyken düz okuma uçuştaki satırda bekler, ilk test boşuna geçer; var olan beş test koruma) — `Ucustaki_degerlendirme_bitmeden_sifirlama_baslamaz_kararla_reddedilir`: değerlendirme yeni satırı kaydeder, commit'ten önce kanca bekletir (oturum Id'si saklanır); sıfırlama Task'ı o oturumda bekler (`BlockedRequestProbe`: düzeltmeden önce kaskadın satır kilidinde, sonra uygulama kilidinde); commit ⇒ `ShadowResetRefusedException`; hareket, satır ve olay yerinde, imha kaydı yok. `Sifirlama_kilidi_tutarken_gelen_degerlendirme_silinen_harekete_yazmaz`: sıfırlamanın kaydından önce (`BeforeMatchDelete` deseni) kanca değerlendirmeyi başlatır, bitmesini ya da beklediğini görür, sürdürür; commit ⇒ değerlendirme 547 ya da hareket yok ⇒ `Missing`; `PaymentMatches` ve `BankDecisionEvents` 0 (düzeltmeden önce olay yetim kalır).
- [ ] **Step 2: Koş** — `S(ObifinConnectionServiceConcurrencyTests)`. Beklenen: ilk test düşer (düz okuma uçuştaki kararı görmez, kaskad commit'ten sonra onu siler, ret yok); ikincisi düşer (kaskad yeni satırı siler, olay yetim kalır).
- [ ] **Step 3: Uygula** — `UpsertAsync` özetine Karar 2 ve §13.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(ObifinConnectionServiceTests|AdminObifinPageTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("fix(bank): gölge sıfırlaması karar kilidini alsın, uçuştaki kararı beklesin", <dosyalar>)`

### Task 14: Yönetici reddi: karar katmanındaki havale (1 sa)

**Files:** Modify `LS/Services/Bank/PaymentMatchReconciler.cs` (`ManualMatchOnceAsync` 337, `UnmatchOnceAsync` 358-363, özet 96-107), `LS/Pages/Admin/BankaEslestirme/Index.cshtml.cs`. Tests: `T/Services/Bank/PaymentMatchReconcilerTests.cs`, `T/Pages/Admin/AdminBankaEslestirmePageTests.cs` (InMemory). **Interfaces:** Produces `public const string DecisionLayerMessage = "Bu hareket karar katmanında; panelden yönetin.";`; `ManualMatchOnceAsync` ve `UnmatchOnceAsync`: `match is { Decision: not PaymentMatchDecision.None }` → `ObifinValidationException(DecisionLayerMessage)` (Karar 12).

- [ ] **Step 1: Düşen testleri yaz** — `[Theory] Elle_esleme_ve_kaldirma_karar_katmaninda_reddedilir(PaymentMatchDecision decision)` (Awaiting, Unmatched, ClosedByReceipt, Excluded, Dismissed, Approved); var olan `Banka_odemesine_bagli_satirin_kaldirilmasi_gap_acmaz` (`PaymentMatchReconcilerTests` 1870: `Approved` satırı kaldırır, ret onu düşürür) silinir: kuralını `Banka_odemesi_gap_e_donmez_dekont_ve_baglanmamis_Id_doner` (1851) doğrudan sınar, `Approved` teoriye girer; `Elle_esleme_karar_penceresindeki_None_satirda_bugunku_gibi` (koruma: `Since` dolu, bayrak açık ya da kapalı ⇒ izinli); `Sayfa_karar_katmani_mesajini_gosterir` (AdminBankaEslestirmePageTests).
- [ ] **Step 2: Koş** — `T(PaymentMatchReconcilerTests|AdminBankaEslestirmePageTests)`. Beklenen: red testleri düşer, koruma geçer.
- [ ] **Step 3: Uygula** — bağdaştırıcı özetinde "reddi S3b" cümlesi düzelir.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("fix(bank): yönetici karar katmanındaki havaleyi elle eşlemesin ve kaldırmasın", <dosyalar>)`

### Task 15: Okuma uçları: liste, sayaç, Onaylananlar, okuma denetimi, `sales/state` (3,5 sa)

**Files:** Create `LS/Services/Bank/BankTransferReader.cs`, `LS/Controllers/Panel/PanelBankTransfersController.cs`, `LS/Controllers/Panel/BankTransferDtos.cs`, `LS/Services/Bank/BankDecisionContracts.cs` (`BankActor`); Modify `LS/Controllers/Licenses/LicensesSalesController.cs` (164-224), `LS/Program.cs`. Tests: Create `T/Controllers/Panel/PanelBankTransfersControllerTests.cs` (InMemory), `T/Controllers/Panel/PanelBankTransfersRelationalTests.cs` (SQL Server); Modify `T/Controllers/Licenses/LicensesSalesControllerTests.cs`.

**Interfaces:**
- Consumes: Görev 3, 5 (`ForTransferAsync`), 6-8 (`BankAskReasonTexts`), 10; `TenantClaims`, `TickCursor`, `PaymentMatcher.CandidatePersonsAsync`.
- `public sealed record BankActor(BankDecisionActorKind Kind, Guid? OperatorId, BankDecisionSurface Surface);` operatör → `Staff` + `GetOperatorId()` + `Panel`; değilse `Owner`, User-Agent `ClientVersion.RawFromUserAgent` doluysa `Wpf`, yoksa `Panel`.
- `BankTransferReader` (scoped): `Task<Guid?> BankLicenseAsync(Guid tenant, CancellationToken)` (Karar 16); `Task<BankCountDto> CountAsync(Guid? licenseId, bool staff, DateTimeOffset now, CancellationToken)`; `Task<BankTransferPage> ListAsync(Guid licenseId, string state, string? cursor, int take, BankActor actor, CancellationToken)` (Karar 18-19).
- Tel (`BankTransferDtos.cs`; camelCase, enum'lar küçük harf dize): `BankCountDto(bool Enabled, bool Stopped, bool Revertable, int Awaiting, int Unmatched, DateTimeOffset? LastBankDataAt, int StuckCount, int ShippingPending, bool FeedStale)`; `BankTransferPage(IReadOnlyList<BankTransferItem> Items, string? NextCursor)`; `BankTransferItem(Guid Id, int DecisionRevision, string Decision, decimal Amount, DateTimeOffset OccurredAt, string? IbanMasked, string? Description, bool DescriptionPurged, BankCustomerRef? Proposal, string? Layer, IReadOnlyList<BankCustomerRef> Candidates, IReadOnlyList<BankAskReasonDto> AskReasons, BankRequestsDto? Requests, string? DismissReason, DateTimeOffset? DecidedAt)`; `BankAskReasonDto(string Code, string Text)`; `BankRequestsDto(bool RequestInProgress, IReadOnlyList<BankRequestRowDto> Rows, IReadOnlyList<BankReceiptDto> Receipts)`, satır `ExpectationRow`'un alanları; `BankReceiptDto(Guid PaymentId, string Status, decimal Amount, DateTimeOffset PaidAt, BankCustomerRef? Customer)`; `BankCustomerRef(string Id /*hex*/, string? Username, string? Platform)`.
- Kurallar: nedenlerin kodları satırın `AskReasons`'ından, metin değişkenleri son olaydan (Karar 19). `awaiting`'de `Requests` önerinin kişisi için (önerisizde `Rows` boş); `Receipts` = son `Evaluated`/`Reevaluated` olayının `receiptPaymentId`'si kişisine bakılmadan ∪ `ForTransferAsync` adayları (kişi ya da bilinmeyen; önerisizde yalnız bilinmeyen; §4.4). Kişi adayları yalnız `awaiting`'de ve önerisiz satırda. `unmatched`'te kişi adayları ve istek satırları hesaplanmaz (reddedilen müşteri yeniden önerilmez); `Requests` yalnız `Receipts`'le döner: olayın dekontu ∪ müşterisi bilinmeyen adaylar (`person` null; §3 `Unmatched → ClosedByReceipt`, §4.4). `enabled` değilken yalnız `approved` dolu ve yalnız ödeme alanlarıyla (açıklama ve maske yok). `approved` = son 30 gün (personel 48 saat) `ClosedByReceipt`; `revertable` aynı sorgu.
- Uçlar (`[ApiController]`, `[Route("api/panel/bank-transfers")]`, `[Authorize(AuthenticationSchemes = "Bearer-Customer")]`, `[AllowStockStaff]` YOK): `GET ""?state=&cursor=&take=50`, `GET "count"`; hatalar `Problem(title: kod, detail: TR, statusCode)`. `SalesStateDto`'nun sonuna `BankCountDto? Bank` (lisansın kendi sayacı, sahip penceresi, okuma denetimi yazmaz; Karar 16'nın `null`'ları).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Fact] Stok_personeli_403_personel_ve_sahip_200()
[Theory] Enabled_degilken_soru_listeleri_bos_approved_yalniz_odeme_alanlariyla(string hal) // off, stopped; sayaç enabled false
[Fact] Awaiting_en_eskiden_imlecle_sayfalanir_hash_RawJson_ad_donmez() // CounterpartyName, hash, RawJson alanı yok; açıklama maskeli
[Fact] Liste_nedenleri_metniyle_ve_onerinin_istekleriyle_doner() // değerlendirme: 380'lik istekte 200 tahsis, havale 150 ⇒ AmountMismatch "İstenen 180,00 ₺,
// gelen 150,00 ₺" (olayın requested'ı kalandır, NetAmount değil); satırın AskReasons'ı olayınkinden farklıysa (madde 11, decline) kodlar satırınki
[Fact] Ilk_degerlendirmenin_dekontu_kisisine_bakilmadan_listelenir() // ReceiptOtherCustomer satırında başka kişinin dekontu Receipts'te; Karar 4(4)
// satırında çözülen dekont; önerinin kişisinin bekleyen dekontu da
[Fact] Onerisiz_satirda_adaylar_unmatched_te_yalniz_olayin_ve_musterisizin_dekontu() // reddedilmiş satırda kişi adayı ve istek satırı yok
[Fact] Liste_satir_donunce_ListViewed_yazar_bos_sayfada_ve_sayacta_yazmaz() // DetailsJson yalnız Id'ler; personelde Staff, OperatorId, Panel
[Fact] Approved_personelde_48_saat_sahipte_30_gun_revertable_role_gore() // ClosedByReceipt DecidedAt now−47 sa, −49 sa, −29 gün, −31 gün ⇒ personel 1,
// sahip 3; yalnız 49 saatlik varken personelde revertable false
[Fact] Sayac_lastBankDataAt_stuckCount_feedStale_shippingPending()     // FetchGrace içindeki sayılmaz; eşik StaleFeedAfterMinutes
[Fact] Panel_lisansi_baglantili_ya_da_Sinceli_en_eskisi_bankasiz_kiracida_sayac_bos() // Karar 16: süresi dolmuş olsa da; bağlantısı silinmiş, bayrağı açık
// lisans ⇒ sayaç stopped true, approved listesi açık
[Fact] Sales_state_bank_alanini_tasir_bankasiz_lisansta_null_sayac_duserse_eski_alanlar_doner() // LicensesSalesControllerTests; bağlantısız, Since'li ⇒ stopped
// PanelBankTransfersRelationalTests (SQL Server)
[Fact] Liste_ve_sayac_sorgulari_SQLe_cevrilir()
```

- [ ] **Step 2: Koş** — `T(PanelBankTransfersControllerTests|LicensesSalesControllerTests|PanelControllerConventionTests)`, `S(PanelBankTransfersRelationalTests)`. Beklenen: derleme hatası; sonra yeni testler düşer, koruma testleri geçer.
- [ ] **Step 3: Uygula** — denetleyici özetine §6, §2.7 ve Karar 16-19.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(Panel|LicensesSales)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): havale listesi, sayaç ve sales/state banka alanı", <dosyalar>)`

### Task 16: Seçici ve `requests` (1,5 sa)

**Files:** Create `LS/Services/Bank/BankCustomerSearch.cs`; Modify `LS/Services/Bank/BankTransferReader.cs`, `LS/Controllers/Panel/PanelBankTransfersController.cs`, `LS/Controllers/Panel/BankTransferDtos.cs`, `LS/Pages/Admin/BankaEslestirme/Index.cshtml.cs` (281-316). Tests: `T/Controllers/Panel/PanelBankTransfersControllerTests.cs`, `T/Pages/Admin/AdminBankaEslestirmePageTests.cs` (koruma). **Interfaces:** Consumes Görev 5-7, 15; `CustomerIdResolver.LocateForTenantAsync`. Produces `public sealed record BankCustomerHit(Guid Id, string Username, string? Name, string Platform);` (sayfanın `CustomerHit`'i buraya taşınır, sayfanın JSON'u aynı); panel ucu `BankCustomerHitDto(string Id /*ToString("N")*/, string Username, string? Name, string Platform)` döner (§6 hex, `BankCustomerRef`'le aynı biçim; `Guid` tireli yazılırdı); `BankCustomerSearch.SearchAsync(LicenseDbContext db, Guid licenseId, string? q, int max, CancellationToken ct) : Task<IReadOnlyList<BankCustomerHit>>` — yönetici aramasının gövdesi (en az 2, asıl ve silinmemiş, aynı sıra), sayfa 10, panel 20; `BankTransferReader.RequestsAsync(Guid licenseId, Guid txId, Guid customerId, DateTimeOffset now, CancellationToken) : Task<BankRequestsDto?>` (seçilen kişinin istekleri ve bu havaleye göre seçim; `Receipts` seçilen kişinin ya da bilinmeyenin adayları ∪ olayın dekontu, §4.4). Uçlar `POST "customers" {q}` ve `GET "{id:guid}/requests?wpfCustomerId="` karar ucudur: `stopped` 409 `matching-stopped`, `off` 409 `questions-off`.

- [ ] **Step 1: Düşen testleri yaz** — `Secici_POST_en_az_2_en_cok_20_asil_silinmemis_hex_Id` (sayfanın arama testleri koruma); `Requests_baska_kiracinin_hareketi_ya_da_musterisi_404_kopya_Id_asil_kayda_cozulur`; `Requests_secilen_kisinin_dekont_adaylarini_ve_ilk_degerlendirmenin_dekontunu_doner`; `[Theory] Secici_ve_requests_stopped_409_off_409(string uc)`.
- [ ] **Step 2: Koş** — `T(PanelBankTransfersControllerTests|AdminBankaEslestirmePageTests)`. Beklenen: derleme hatası; sonra yeni testler düşer, koruma geçer.
- [ ] **Step 3: Uygula** — sayfa aramayı `BankCustomerSearch`'e devreder (davranış aynı).
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(Panel)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): havale için müşteri seçici ve seçilen kişinin istekleri", <dosyalar>)`

### Task 17: Hayır, kapat, geri aç: 409, `requestId` ve IBAN durumu (3,5 sa)

**Files:** Modify `LS/Services/Bank/BankDecisionContracts.cs`, `LS/Services/Bank/BankPaymentDecisionService.cs`, `LS/Controllers/Panel/PanelBankTransfersController.cs`. Tests: `T/Controllers/Panel/PanelBankTransfersControllerTests.cs` (InMemory); Create `T/Controllers/Panel/PanelBankTransferDecisionConcurrencyTests.cs` (SQL Server; `PanelPaymentDecisionConcurrencyTests` deseni, ısınma turu).

**Interfaces:**
- Consumes: Görev 3, 10, 12, 15.
- `BankDecisionContracts.cs`: `public enum BankDecisionReplyKind { Ok, AlreadyDecided, Stale, MatchingStopped, QuestionsOff, NotFound }`; `public sealed record BankDecisionReply(BankDecisionReplyKind Kind, PaymentMatchDecision? Decision, int? DecisionRevision, BankDecisionSurface? DecidedVia, DateTimeOffset? DecidedAt);` (`already-decided` uzantıları; `DecidedAt` hareketin son karar olayından, Karar 5).
- `BankPaymentDecisionService`: `DeclineAsync(Guid licenseId, Guid txId, int revision, Guid requestId, BankActor actor, CancellationToken ct)`, `DismissAsync(…, BankDismissReason reason, string? note, …)`, `RestoreAsync(…)` → `Task<BankDecisionReply>`. Decline: `Unmatched`, `Status = NoProposal`, öneri alanları ve `AskReasons` boşalır; `SupportedByIbanMemory` idiyse ve özet varsa `BankIbanState` upsert (`Disputed = true`, `LastTransferAt` max/kırpılmış; ilk eklemede 2601 → yeniden deneme); olay `Declined` (`WpfCustomerId` = reddedilen öneri). Dismiss: `Dismissed`, gerekçe, not (olaya yazılmaz). Restore: `Unmatched`, gerekçe ve not boşalır. Hepsinde revizyon +1, `DecidedVia`, olayın `DetailsJson`'ı `{decision, decisionRevision}`; Karar 2, 3, 6, 19.
- Uçlar: `POST "{id:guid}/decline" {decisionRevision, requestId}`, `POST "{id:guid}/dismiss" {reason, note?, decisionRevision, requestId}`, `POST "{id:guid}/restore" {decisionRevision, requestId}`; `{id}` = `BankTransactionId`, hareket o lisansta olmalı (yoksa 404).

- [ ] **Step 1: Düşen testleri yaz**

```csharp
[Theory] Karar_uclari_stopped_409_off_409_bankasiz_kiracida_ya_da_baska_lisansin_hareketi_404(string uc) // decline, dismiss, restore; stopped:
// bağlantısı silinmiş, bayrağı açık lisans dahil (Karar 16)
[Fact] Hayir_Unmatched_oneri_ve_nedenler_bosalir_IBAN_destekliyse_Disputed() // öneri IBAN'sızsa BankIbanState yazılmaz
[Fact] Revizyon_tutmazsa_Awaitingde_stale_degilse_already_decided_uzantilariyla_gecersiz_gecis_stale() // already-decided'da decision, decisionRevision,
// decidedVia, decidedAt (son karar olayının anı) dolu
[Fact] Ayni_requestId_200_ilk_yanit_ikinci_olay_yok()   // araya restore girse de yanıt ilk kararınki
[Fact] Dismiss_gerekce_kapali_kume_not_yalniz_other_300_restore_gerekceyi_bosaltir_olaya_not_yazilmaz()
[Theory] Olay_aktoru_role_ve_yuzeye_gore(string cagiran) // personel ⇒ Staff, OperatorId, Panel; sahip ⇒ Owner, Panel; WPF User-Agent ⇒ Owner, Wpf
// PanelBankTransferDecisionConcurrencyTests (SQL Server)
[Fact] Ayni_revizyonla_sekiz_eszamanli_Hayirdan_biri_kazanir()      // 1×200, 7×409 already-decided; tek Declined, rev 2
[Theory] Ayni_revizyonda_UpdatedAt_degisirse_bir_kez_yeniden_dener_ikinci_carpismada_stale(string uc) // decline, dismiss, restore: RaceSaveHook.Once kanıtı
// boşaltır (revizyon aynı, UpdatedAt ilerler) ⇒ 200, tek olay; Always ⇒ 409 stale, olay yok, satır aynı
[Fact] Ayni_requestIdli_iki_eszamanli_Hayir_ikisi_de_200_tek_Declined() // RaceSaveHook.Once: ilkinin kaydından önce aynı requestId'li ikinci istek biter
// ⇒ ilki jetonda düşer, yeniden denemede olayı bulur; tek Declined, rev 2
[Fact] Ayni_IBANa_eszamanli_iki_Hayir_tek_BankIbanState_yazar()     // iki hareket; tek satır, Disputed, LastTransferAt büyüğü
[Fact] Hayir_ile_degerlendirmenin_LastTransferAt_yazimi_ayni_satirda_carpisir_ikisi_de_kalir()
[Fact] Hayir_denmis_havale_dekont_onayiyla_kapanmaz()               // ReconcileApprovalAsync ⇒ gap, satır Unmatched, PaymentId boş
```

- [ ] **Step 2: Koş** — `T(PanelBankTransfersControllerTests)`, `S(PanelBankTransferDecisionConcurrencyTests)`. Beklenen: derleme hatası; sonra yeni testler düşer.
- [ ] **Step 3: Uygula** — servis özetine Karar 6 ve 19.
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(Panel|BankPaymentDecisionServiceTests)`, `S(BankEvaluationRelationalTests)`. Beklenen: geçer.
- [ ] **Step 5: Commit** — `C("feat(bank): havalede Hayır, müşteri ödemesi değil ve geri aç", <dosyalar>)`

### Task 18: Soru 9 (madde 11): karar katmanındaki satırda IBAN'dan türeyen öneri (2 sa)

**Files:** Modify `LS/Services/Bank/BankSubjectScrub.cs` (135; özet 16-19, 104-105), yorumlar `LS/Services/Bank/BankSubjectRequestService.cs` (231-232), `LS/Services/Shoppers/ShopperPurgeService.cs` (328-329). Tests: `T/Services/Bank/BankSubjectRequestServiceTests.cs` (780), `T/Services/Shoppers/ShopperPurgeServiceTests.cs` (1748) (InMemory); `T/Services/Shoppers/ShopperPurgeServiceConcurrencyTests.cs`, `T/Services/Bank/BankSubjectRequestRelationalTests.cs` (SQL Server).

**Interfaces:** Consumes: Görev 10-11'in karar satırı (`DecidedAt` boş, Karar 5). Produces: imza aynı: `IbanDerivedProposal(LicenseDbContext db, PaymentMatch match, IReadOnlyCollection<Guid> remainingBondCustomers, DateTimeOffset now) : string?`. 135. satır kalkar; kural yazdıysa ve `match.Decision == Awaiting` ise `AskReasons = BankAskReasons.Format(Parse(eski) ∩ {ReceiptOtherCustomer, TooOld})` (§5.1'in önerisiz alt kümesi; boşsa null) ve `DecisionRevision++` (Karar 11). İmha kaydı hedefleri ve sayımı değişmez.

- [ ] **Step 1: Düşen testleri yaz** (iki koruma testi ters döner, adları değişir)

```csharp
// BankSubjectRequestServiceTests: Silme_karar_katmanindaki_satirin_IBAN_destekli_onerisine_dokunmaz ⇒
[Fact] public async Task Silme_karar_katmanindaki_satirin_IBAN_destekli_onerisini_bosaltir_soru_kalir() // Awaiting, öneri kişinin öbür satırı, IBAN destekli,
// AskReasons "IbanNotConfirmed", rev 1 ⇒ Awaiting, öneri boş, NoProposal, Layer None, Confidence 0, destek false, kanıt ve AskReasons boş, rev 2, MatcherVersion 2; imha kaydında satır bir kez
// ShopperPurgeServiceTests: Silinen_bagin_ozetinden_dogan_IBAN_onerisi_karar_katmanindaki_satirda_kalir ⇒
[Fact] public async Task Silinen_bagin_ozetinden_dogan_IBAN_onerisi_karar_katmanindaki_satirda_bosalir_soru_kalir()
[Fact] public async Task Yalniz_adayli_soruda_kanit_bosalir_revizyon_artar() // iban-memory-shared:2 ⇒ MatchEvidenceTarget, Awaiting, rev +1
[Fact] public async Task Silmede_dekont_ve_yas_nedenleri_kalir() // Awaiting, IBAN türevli öneri, 4 günlük, başka kişinin gap dekontu, AskReasons
// "IbanNotConfirmed,ReceiptOtherCustomer,TooOld" ⇒ "ReceiptOtherCustomer,TooOld", rev +1 (§5.1 önerisiz nedenler)
[Fact] public async Task ClosedByReceipt_satirda_kararli_kol_revizyon_degismez() // öneri, IBAN desteği ve kanıt boşalır (bugün 135. satır satırı hiç
// değiştirmez, kırmızı); Actual, PaymentId, Status, DecidedAt, AskReasons ve revizyon kalır
[Fact] public async Task Kural_ikinci_kez_uygulaninca_revizyon_bir_kez_artar()
// ShopperPurgeServiceConcurrencyTests (SQL Server; :241 deseni)
[Fact] Karar_katmanindaki_IBAN_turevli_satirla_carpisan_silme_oneriyi_bosaltir_revizyonu_bir_kez_artirir() // silmenin kaydından önce ayrı bağlamdan
// satıra yazım (AskReasons, UpdatedAt ilerler) ⇒ yeniden deneme taze satırda kuralı uygular; rev +1
// BankSubjectRequestRelationalTests
[Fact] IBAN_talebi_karar_katmanindaki_soruyu_birakir_oneriyi_bosaltir()
```

- [ ] **Step 2: Koş** — `T(BankSubjectRequestServiceTests|ShopperPurgeServiceTests)`, `S(ShopperPurgeServiceConcurrencyTests|BankSubjectRequestRelationalTests)`. Beklenen: yeni ve ters çevrilen testler düşer (muafiyet).
- [ ] **Step 3: Uygula** — özet ve üç yorum: "karar katmanındaki satırda da (madde 11, S3a): soru kalır, önerisiz sorulur; kimlik kuralının karar satırı S4'te".
- [ ] **Step 4: Yeniden koş** — aynı süzgeç + `T(BankSubjectRequest|ShopperPurgeService|PaymentMatchMetricsTests)`. Beklenen: geçer; ölçümün iki kutusu değişmez (karar katmanı sayılmaz).
- [ ] **Step 5: Commit** — `C("fix(kvkk): silme karar katmanındaki sorunun IBAN'dan türeyen önerisini de boşaltsın, soru kalsın", <dosyalar>)`

### Task 19: Son doğrulama, işletim notu ve PR gövdesi (1,5 sa)

**Files:** Modify `deploy/README.md` (S2b bloğunun altına, "Havale soruları"ndan önce), `T/Services/Bank/BankQuestionsDeployTests.cs` (43-54). **Interfaces:** Consumes Görev 1-18. Produces: PR'a hazır dal (push ve TASLAK PR sahibin onayıyla).

- [ ] **Step 1: Düşen README testi** — `README_komutlari_ve_geri_alma_uyarisi_var`'a `.And.Contain("Banka Faz 2 S3a tabanı", "geri alma bölümünde S3a bloğu olmalı")`; `T(BankQuestionsDeployTests)`. Beklenen: düşer.
- [ ] **Step 2: README bloğu** — **UYARI — Banka Faz 2 S3a tabanı:** göç yalnız genişletir (dört NULL sütun, `PaymentShipmentStepOrders.RecordId` NULL'a izin), otomatik geri alma güvenli: S2b imajı yeni sütunları vermez, adım siparişini okumaz; `Down` kullanılmaz. Pencerede açılan kiraların `PriceAtRequest`'i ve kargo değerleri boş kalır: H1/H2 tutmaz, ücret doğmaz, etkin tutar istenen tutardır, 14 günde biter; sayım `SELECT COUNT(*) FROM PaymentRequestRecords WHERE Kind = 0 AND StartedAt >= '<geri alma anı>'`. Prod'da karar satırı, olay ve `BankIbanStates` yoktur (`DecisionLayerReady`; okuma denetimi yalnız satır dönen listede). S2b imajının gölge sıfırlaması kilit almaz: pencerede kimlik değişimi yapılmaz. Karar satırları doğduktan sonra (S4) S2b öncesi imaja dönülmez. Sonra `T(BankQuestionsDeployTests)`: geçer.
- [ ] **Step 3: InMemory tam koşu** — `T(x)` süzgeçsiz. Beklenen: 0 hata; yük altında düşen tek başına yeniden koşulur, sonuç yazılır.
- [ ] **Step 4: Model ve derleme** — Görev 1 Step 4'ün komutu "No changes"; `cd <WT> && DOTNET_CLI_UI_LANGUAGE=en dotnet build OrderDeck.sln --nologo -c Release` 0 hata, yeni uyarı yok.
- [ ] **Step 5: Davranış taraması** — `cd <WT> && git log --stat --format= origin/master..HEAD -- OrderDeck.App OrderDeck.Core OrderDeck.Licensing Extension` boş. `cd <WT> && git grep -nE "Decision = PaymentMatchDecision\.|\.Decision = " -- OrderDeck.LicenseServer/Services` yalnız `BankPaymentDecisionService`'i gösterir (küme tabanlı yazımı `DecisionWriteConventionTests` korur); `git grep -n "PaymentMatchDecision.None" -- 'OrderDeck.LicenseServer/Services/*.cs'` beş kilit, ölçüm, sıfırlama reddi, değerlendirme kuyruğu, yönetici reddi ve karar servisi; `BankSubjectScrub`'da artık yok (Karar 11).
- [ ] **Step 6: SQL Server kanıtı** — yerelde `S` ya da CI; yeşil olmadan PR hazır sayılmaz: `BankExpectationsS3aMigrationTests`, `SalesSyncS3PaymentRequestsMigrationTests`, `BankDecisionsS2aMigrationTests`, `BankPersonMatchingS2bMigrationTests`, `PaymentRequestBeginRelationalTests`, `BankDecisionAppLockRelationalTests`, `BankPaymentTracesRelationalTests`, `PaymentExpectationReaderRelationalTests`, `BankEvaluationRelationalTests`, `BankDecisionTokenRcsiRelationalTests`, `BankDecisionLockRelationalTests`, `ObifinConnectionServiceConcurrencyTests`, `PanelBankTransfersRelationalTests`, `PanelBankTransferDecisionConcurrencyTests`, `ShopperPurgeServiceConcurrencyTests`, `BankSubjectRequestRelationalTests`, `PaymentMatcherConcurrencyTests`, `PaymentMatchReconcilerConcurrencyTests`, `IbanReevaluationRelationalTests`, `SharedIbanMatcherRelationalTests`, `PaymentMatchRaceTests`, `TestDatabaseIsolationTests`; korumada `SalesCommandsRelationalTests` (kilit kipi, Görev 3), `SalesSyncEnableRelationalTests` (Görev 5), `CustomerPurgeRelationalTests` (`RecordId` `Guid?`, Görev 1).
- [ ] **Step 7: Commit** — `C("docs(bank): S3a geri alma penceresini işletim notuna yaz", "deploy/README.md OrderDeck.LicenseServer.Tests/Services/Bank/BankQuestionsDeployTests.cs")`

## Sonraki PR'lara bırakılan (yazma)

- **S3b:** confirm ve her `Source = Bank` yazımı paylaşımlı karar kilidini alır (Karar 2), küme tabanlı `Decision` yazımı gerekirse `UpdatedAt`'le ve sözleşme testinin güncellenmesiyle; 409 ayrımı ve `requestId` sırası (Karar 6) ve `stale` metni; "Evet" bağ öğretince `ReevaluateUnmatchedAsync` (Karar 15) ve `Reverted` olayı; `approved` listesi banka ödemeleriyle birleşir (imleç: onay anı azalan, eşitlikte hareket Id'si) ve öğeye `ApprovalSource` ile onaylayan (Owner / Staff / System; olaydan, S3a'nın `ClosedByReceipt` satırları dahil, §6) eklenir, panel lisansı seçimine banka ödemesi olan lisans da girer (Karar 16); `requests`'e tahsis satırları; aynı kapsamın `Delivered` ve `Unconfirmed` satırı birlikte seçilirse tahsis kapsam düzeyinde bir kez (Karar 8h); `enabled` iken onay bağdaştırması doğrulanmış bağda aynı SaveChanges'te `ClosedByReceipt` yazar (§4.4; S3a'da bunu tarama 1b yapar); `UnbindPaymentsAsync` kayıt anında küme tabanlı boşaltma (Karar 13-i); birleştiricinin geçici kopya izini taşımaması (Karar 14); silinmiş müşteriye "Evet" reddi (Karar 11). "Admin reddi" maddesi S3a'ya geçti (Karar 12).
- **S3c:** bekçi ve ölçüm sayfası `Evaluated`/`Reevaluated` olaylarını ve `feedStale` eşiğini (Karar 17) kullanır; karar katmanı satır sayısı.
- **S3d:** adımın nedenini §4.6.1-3'ten `PaymentExpectationMath`'in etkin tutarı, H1/H2'si ve `CurrentDebt`'iyle kurar, `OrderSetReliable`'ı olay değeri için çağırır (Karar 9; varsayılanda küme-bilinir sınaması değildir); `PaymentRequestRecordOrders (LicenseId, OrderId)` indeksi kendi göçünde (adım siparişinde zaten var, Karar 10); boş `RecordId`'yi yazar (Görev 6 okur; Görev 1 boş bırakılabilir yapar); `Excluded` satır bağlanmadığı için `PriceAtApproval`'a girmez (Karar 8e), S3d sütunu eklerken bunu bir testle sabitler; §18.10'un iki S3b/S3d notu.
- **S4:** kimlik kuralının karar satırı: §12'nin S4 maddesi ("`Unmatched` + revizyon") madde 11'in gerekçesinden ayrışır, sahibe S4 planında (Karar 11); silme ∥ ilk değerlendirme penceresi (Karar 20; §15'in S4 satırına docs işi ekler); `Evaluated.WpfCustomerId`'nin KVKK araçlarına bağlanması; `DecisionLayerReady`.
- **S6:** kill switch'in kilitli okuması (`WithReadCommittedLock`, Karar 1); "Evet" anında §5-6 yarışları; hazırlık sonucunun lisans başına önbelleği.

## PR gövdesine

**TASLAK.** Merge'den önce sorgu çıktıları beklenir. Sahibe bildirim:
- Prod'da uyku: `DecisionLayerReady` false, hiçbir lisans `enabled` olmaz. Canlı olanlar: `begin`'in dört değeri; sink ve taramanın birebir gölge yolu (var olan `BankIbanState` satırında `LastTransferAt`; prod'da satır yok); kimlik değişiminde gölge sıfırlaması açık işlem ve özel uygulama kilidiyle (en çok 30 sn bekler); `/api/panel/bank-transfers` (listeler boş, karar uçları 409 `questions-off`); `sales/state`'in `bank` alanı (eski WPF yok sayar; bağlantısız ve `Since`'siz lisansta ve sayaç düşerse `null`); yönetici reddi (prod'da `Decision ≠ None` satır yok, etkisiz).
- Saat 36,5 → ≈ 55,5 (aşağıda); §15 ve "Etki" satırı ayrı `docs(bank)` işinde değişir.
- Sahibe tek soru (Karar 9): küçülmüş istekte eksik ödeme, sipariş seçme listesi açılmadan bağlanabilir sayılsın mı? Örnek: 380'lik istek bir iptalle 280'e iner, 200 gelir. İki cevapta da kargo adımı `Shortage` ile sorulur (Normal / Beklet / Alıcı öder), liste açılmaz; değişen yalnız pilotun "kart açılmadan bağlanır" oranıdır (değişmemiş istekte eksik ödeme zaten sayılıyor). 1) Hayır, yalnız ödeme güncel borca eşitse (tasarım §2.6'nın lafzı; planın varsayılanı). 2) Evet, ödeme borçtan büyük değilse. 2'de Görev 4'ün teori satırı ve Görev 7'nin "200 ⇒ false" iddiası değişir; S3d onu küme-bilinir sınaması olarak da kullanabilir.
- Kararlarım (varsayılan; tasarımdan ayrılır, metni docs işinde): madde 11 `Awaiting` satırın `AskReasons`'ını önerisiz alt kümeye (`ReceiptOtherCustomer`, `TooOld`) indirir ve revizyonu bir artırır (Karar 11); revizyonu sistem artırmış `Awaiting` satırda 409 `stale` (Karar 6); `ReceiptOtherCustomer` metni "… adlı müşterinin dekontuyla aynı tutar" (Karar 7); okuma denetimi yalnız satır dönen listede (Karar 18).
- Tasarımın bıraktığı ve planın verdiği kararlar: 2, 4, 8, 10, 12 (yönetici kararına iliştirilen dekont `ClosedByReceipt`), 15-17, 19. Devredilenler: 13 (i) ve 14 S3b'ye; 20 S4'e: silme ∥ ilk değerlendirme yarışında madde 11 S3a'da garanti değil (bayrak S4'ten sonra açılır; §15'in S4 satırına docs işi ekler). Yönetici reddi S3b'den S3a'ya geçti, tasarımın `Decision ≠ None` sınırıyla (Karar 12).
- Merge'den önce (salt okunur, sahip koşar; S2b gövdesindeki tek parça kabuk komutu biçiminde): `SELECT COUNT(*) FROM PaymentShipmentStepOrders` = 0 (`AlterColumn` boş tabloda); `SELECT COUNT(*) FROM PaymentMatches WHERE Decision <> 'None'` = 0 (yönetici reddi etkisiz); `SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME()` (bilgi, 1 beklenir).
- Deploy'dan sonra: `SELECT r.Id FROM PaymentRequestRecords r JOIN PaymentRequestRecordOrders o ON o.RecordId = r.Id WHERE r.Kind = 0 AND r.StartedAt >= '<deploy>' GROUP BY r.Id HAVING COUNT(o.PriceAtRequest) <> COUNT(*) OR SUM(o.PriceAtRequest) <> MAX(r.ProductTotal)` boş; `SELECT Decision, MatcherVersion, COUNT(*) FROM PaymentMatches WHERE CreatedAt >= '<deploy>' GROUP BY Decision, MatcherVersion` yalnız (None, 2); `SELECT (SELECT COUNT(*) FROM BankDecisionEvents), (SELECT COUNT(*) FROM BankIbanStates)` = (0, 0).
- Plandan sapan testler (uygulamada doldurulur).

## Saat denetimi

Görevler: 4 + 2 + 2 + 5 + 3 + 5 + 2 + 2,5 + 3 + 3 + 5 + 4 + 2 + 1 + 3,5 + 1,5 + 3,5 + 2 + 1,5 = **55,5**. Tasarım 36,5; fark +19 üç kovada:
- S2b devirleri (§15 Etki: "tahmine girmedi") ≈ 7: sıfırlama kilidi 2 (Görev 13); Görev 12'nin kilit teorileri, RCSI jeton testleri ve sözleşme testi ≈ 2 (`Unmatched → Awaiting` tasarımın kendi S3a kapsamıdır, aşağıda); soru 9 2 (Görev 18); okuyucu kuralı 1 (Görev 5).
- S3b'den taşınan 1: yönetici reddi (Görev 14; S3b −1,5).
- Tasarımın eksik tahmini ≈ 11. Tasarım bileşen başına saat vermiyor; tek dayanak şema ve `begin` ≈ 3,5 (§15 Etki). Nedene göre: şema, göç senaryosu ve iki eski göç testi +2,5 (Görev 1-2: 6'ya karşı 3,5); güvenilmezlik kolları, liste kuralı ve seçimin kenarları +2 (Görev 6-7); gölge yolun birebir kanıtı, hesap/kayıt ayrımı ve `Unmatched → Awaiting` +2 (Görev 9-12); uçların 409, `requestId`, denetim ve ilişkisel yarışları +2,5 (Görev 15-17); bu planın iki inceleme turunun eklediği vakalar +2 (ikinci tur: yönetici kararına iliştirilen dekont, Görev 11; durdurulmuş lisansın seçimi ve eşleşmeyenin dekont adayları, Görev 15). Net etki: pilota kadar 406 → ≈ 423,5, toplam 501 → ≈ 518,5.
