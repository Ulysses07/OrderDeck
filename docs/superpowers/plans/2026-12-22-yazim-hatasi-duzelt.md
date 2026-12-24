# Yanlış yazılmış adı düzelt (gerçek birleştirme) — Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Panelde operatör, kullanıcı adı yanlış yazılmış müşteri satırını (T) gerçek hesabın (R) kopyası yapsın; form verisi, siparişler, kargo dosyaları, para ve Shopper bağı R'ye geçsin, yanlış yazım elle yazılan yollardan yeniden doğmasın.

**Architecture:** Var olan birleştirme çekirdeği (`CustomerIdentityMergeJob`) `CustomerMergeCore`'a çıkar; yeni `Services/CustomerSync/UsernameFix/` klasörü önizleme, uygulama, takma ad okuma ve form kurallarını taşır; `PanelUsernameFixController` dört ucu açar. Eşzamanlılığı müşteri başına `sp_getapplock` (düzeltmede özel, senkron itişinde paylaşımlı) ve `MergedIntoId` belirteci korur. Kalıcı takma ad ve düzeltme kaydı form akışını, itişi, Shopper'ı ve KVKK silmesini telefon kanıtıyla yönlendirir.

**Tech Stack:** .NET 10 (ASP.NET Core, EF Core 10, SQL Server, Hangfire), xUnit + FluentAssertions, Testcontainers; panel React 18 + TypeScript 5 + TanStack Query + Zustand + Vitest.

**Spec:** `docs/superpowers/specs/2026-12-22-yazim-hatasi-duzelt-design.md` (bu dalda, sahip onayı 22.12). Kararın kaynağı spec'tir; bu plan ona "spec §x" diye gönderir. Satır numaraları `0ad161dc`'ye göredir.

## Global Constraints

- **Kısaltmalar:** T = yazım hatalı satır, R = gerçek satır. `LS/` = `OrderDeck.LicenseServer/`, `LT/` = `OrderDeck.LicenseServer.Tests/`, `UF/` = `Services/CustomerSync/UsernameFix/`. Panel yolları `apps/panel/` altındadır.
- **Dallar.** Sunucu: `fix/yazim-hatasi-duzelt`, ağaç `<ROOT>` (LiveDeck deposunun `.claude/worktrees/yazim-duzelt` çalışma ağacı), tabanı `fix/birlesik-musteri-grup` (PR #603). Panel: **var olan** ağaç `<PANEL>` (OrderDeck-Mobile deposunun `.claude/worktrees/yazim-duzelt` çalışma ağacı), dal `fix/yazim-hatasi-duzelt`, tabanı panelin `fix/birlesik-musteri-grup` dalı (Görev 16 denetler, yeniden açmaz). `grup-okuma` ağaçlarına yazılmaz. `git stash` yok. Push ve PR sahibin sözüyle.
- **Kapatma anahtarı** `CustomerUsernameFix:Enabled` (ortam `CustomerUsernameFix__Enabled`), `IOptionsMonitor` ile her istekte okunur, **varsayılan `false`**. Yalnız aday arama, önizleme ve uygulamayı 404 yapar. Takma ad bakışı, kart alanı, Kaldır ve kimlik kuralı anahtardan bağımsızdır (spec §9).
- **Uçlar** (`api/panel/customers`, `[ApiController]`, `[Authorize(AuthenticationSchemes = "Bearer-Customer")]`, her metotta tek `[PanelAccess(PanelSection.Customers)]`, okumada `Cache-Control: no-store`): `GET {wrongId}/username-fix/candidates?q=`, `GET {wrongId}/username-fix?into={realId}`, `POST {wrongId}/username-fixes`, `DELETE {customerId}/username-aliases/{aliasId}`. Gövde ve alan adları Görev 4, 7, 13, 15'te; Görev 4 ve 13'te yazılı ekler dışında spec §16'dan birebirdir.
- **Hata başlıkları** (ProblemDetails `title`): 400 `invalid-request`; 403 `section-forbidden` (var olan `PanelAccessFilter`'ın başlığı); 404; 409 `busy`, `stale`, `not-eligible` (+ `reasons`), `different-license`, `already-merged-elsewhere` (+ `canonicalId`: T'nin güncel asıl kaydı). `reasons` kodları: `same-account`, `different-platform`, `real-not-canonical`, `wrong-purged`, `real-purged`, `wrong-shopper-created`, `real-shopper-created`, `phones-differ`, `alias-exists`, `open-payment-request`, `person-key-change-open-request`. Sipariş ve kargo dosyası için ret kodu yoktur (S6).
- **Telefon.** "Eşit" her yerde `UsernameFixPhone.Same` (spec §6), R'nin güncel telefonuna karşı; R'ninki boşsa hiçbir telefon eşit değildir. Shopper yollarında yalnız `WpfCustomerLinkMatcher.PhoneProves`. Operatöre telefon seçtirilmez.
- **Takma ada bakabilecek dosyalar** yalnız spec §9 tablosundakilerdir. Sohbet yolları ve `InstagramLiveCommentJob` bakmaz (S5); kural testi Görev 1'de.
- **T'nin `Username` ve `IdentityKey`'i hiçbir yerde yeniden yazılmaz.** Siparişin `Username`/`DisplayName`'i de. Tek istisna masaüstündedir: bekleyen kopya satırının yerel kimliği emekliye ayrılır (`CustomerSyncRepository.RetireIdentity`, bütün dal düzeltmesi madde 30); emekli ad cihazdan çıkmaz, sunucuya ve tele gitmez. `GroupId` yalnız izlenen varlıkla yazılır (`GroupIdWriteConventionTests`).
- Müşteri sorguları `LS/UF/` altında durur; `PersonScopeConventionTests` izin listesine girdi eklenmez.
- **Kişisel veri.** Telefon, e-posta, TCKN son 2 karakter; adres yalnız il/ilçe. Günlük ve denetimde yalnız Id ve sayı. Depo herkese açıktır: örnek adlar `@ornekhesap`, `@ornek_hesap`; testte telefon `TestPhone.NewE164()`, TCKN `TestTckn`, kimlik bilgisi `$"{prefix}-{Guid.NewGuid():N}"`; değişken adında password/secret/token yok.
- **Göç yalnız genişletir.** Yeni tablo ve indeks; var olan kolona dokunmaz, geri doldurma yok. Desen: `LS/Data/Migrations/20261219015617_OrderReturns.cs` (Türkçe özet, "genişletme", `Down` elle çalıştırılmaz) + `.Designer.cs` + `LicenseDbContextModelSnapshot.cs`.
- **Test komutları.** Aynı makinede iki `dotnet` işi aynı anda koşmaz (iki derleme aynı `obj/` klasörünü bozar); uygulayan ajana yerel sıralama aracı ayrıca verilir, plan yalnız düz komutu yazar. `<ROOT>` sunucu ağacının köküdür. Görevlerdeki kısaltmalar (her ad `FullyQualifiedName~` önekini alır):
  - `T(A|B)`: `cd <ROOT> && dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo --filter "(FullyQualifiedName~A|FullyQualifiedName~B)&Category!=Testcontainers"`. SQL sınıflarını koşmaz, Docker istemez.
  - `S(A|B)`, **gerçek SQL, Docker açık olmalı**: `cd <ROOT> && dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo --filter "FullyQualifiedName~A|FullyQualifiedName~B"`. Windows'ta `DOCKER_HOST` Docker Desktop'un Linux borusunu (`npipe://./pipe/dockerDesktopLinuxEngine`) göstermelidir. Önce `docker info` yanıt vermeli; vermiyorsa koşma, söyle.
  - Yeni SQL sınıfı `[Collection(SqlServerCollection.Name)]`, `[Trait("Category", "Testcontainers")]` taşır, `SqlServerContainerFixture.CreateDatabaseAsync()` + `RelationalApiFactory` kullanır (desen `LT/Controllers/Licenses/WpfCustomerIdentityRaceTests.cs`) ve `*RelationalTests` adını alır (göç testi ve var olan dosyalar dışında). Yarışlar `LT/TestHelpers/RaceSaveHook.cs`'teki `RaceRelationalApiFactory(connectionString).Hook` ile kurulur; aşağıda "kanca" budur ve test, rakip yazımın hangi kayıttan önce koştuğunu söyler.
  - Panel: `npm run typecheck` ve `npx vitest run <dosya>` panel ağacının `apps/panel` klasöründe, `npm run lint` ağacın kökünde; `&&`'li komutlar Git Bash'te.
- **İşlem açan her yeni yol** InMemory'ye güvenli deseni kullanır: `_db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null` (`LicensesWpfCustomersSyncController.cs:755`). `ApiFactory` InMemory'dir; korumasız çağrı atar.
- **Takma ad yolları anahtar kapalıyken sınanır.** Görev 9, 10, 11 ve 14'ün testleri `CustomerUsernameFix:Enabled=false` ile koşar; kurulum `IOptionsMonitor<CustomerUsernameFixOptions>.CurrentValue.Enabled == false` iddiasını taşır (spec §9, §18).
- **Yayın.** Merge, deploy ve anahtarın açılması yayın sırasında yapılmaz; zamanı sahip söyler. Sıra: #603 → sunucu (anahtar kapalı) → panel → masaüstü sürümü (0.9.16; SQLite 055, T19W ve bütün dal düzeltmesinin masaüstü parçası) bütün bilgisayarlarda → anahtar (Görev 20). Masaüstü sürümü gerekir (spec §11, §17); anahtar 055'siz bir bilgisayar varken açılmaz.
- **Commit.** Görevlerdeki `git commit -m "…"` şunun kısaltmasıdır: `git add -- <görevin Files yolları>`, sonra `git commit -m "…" -m "Co-Authored-By: Claude Opus 4.6 <noreply@anthropic.com>" -- <aynı yollar>`. `git add -A` yok. Mesaj Türkçe, emir kipinde.

## Review Focus

1. **Arama kutusuna `_`, `.`, `%`, baştaki `@` ya da büyük/Türkçe `İ` yazılması.** Alt çizgi bu işin konusudur ve SQL `LIKE`'ta jokerdir. Beklenen: `ornek_h` yalnız `@ornek_hesap`'ı bulur, `@ornekhesap2`'yi bulmaz; `@` önemsiz. Test: Görev 15.
2. **R'nin kendi grubu var, T'nin grup damgası daha yeni** (formun `formId`'si ya da sonradan yapılmış "Ayır"). Beklenen: bilgisayar yönlendirmeyi işleyip R'yi kendi Id'siyle yeniden gönderdikten sonra da R grubunda kalır. Test: Görev 6, 7, 19.
3. **Bir formda iki platform, yalnız biri yanlış yazılmış; YouTube'da kanal kimliği.** Beklenen: yalnız T'nin platformunun alanı R'nin adıyla değişir, öbür alan ve başka adlı eski `Username` aynen kalır; R kanal kimlikliyse `YouTubeChannelId` yazılır. Test: Görev 11.
4. **Çift dokunma ya da aynı anda iki eş `POST`.** Beklenen: tek düzeltme kaydı, iki yanıt da aynı 200 gövdesi, bakiye iki kez eklenmez. Test: Görev 7 (sunucu), Görev 18 (panel).
5. **R değişir.** Önizleme açıkken silinir ya da birleşirse 409 `stale` ya da `not-eligible`, hiçbir satır değişmez (Görev 7). Düzeltmeden sonra S'ye birleşirse takma ad, form akışı, kart satırı ve Kaldır S'yi izler, T'nin zinciri tek adımdır (Görev 9, 11, 13).

## Dosya haritası

**Sunucu, yeni:** `LS/Domain/CustomerUsernameAlias.cs`, `CustomerUsernameFixRecord.cs`, `CustomerUsernameFixSubmission.cs`; `LS/Services/CustomerSync/CustomerMergeCore.cs`; `LS/UF/` altında `CustomerUsernameFixOptions`, `CustomerUsernameAliasIndex`, `UsernameFixPhone`, `UsernameFixReasons`, `UsernameAliasReader`, `UsernameFixOpenRequests`, `CustomerSyncLockPolicy`, `UsernameFixSubject`, `UsernameFixPreviewService`, `UsernameFixModels`, `UsernameFixFieldRules`, `UsernameFixGroupRule`, `UsernameFixService`, `UsernameFixLinks`, `UsernameFixForms`, `UsernameFixSweepJob`, `UsernameFixCandidateReader`, `UsernameIdentityRule`; `LS/Controllers/Panel/PanelUsernameFixController.cs`.

**Sunucu, değişen:** `LS/Data/LicenseDbContext.cs`, `LS/Program.cs`, `deploy/{docker-compose.yml,README.md}`, `LS/Services/CustomerSync/{CustomerIdentityMergeJob,CustomerSyncFields,IdentityKeyRepairJob}.cs`, `LS/Services/CustomerSync/CustomerIdentityIndex.cs` (yalnız yorum), `LS/Services/Sync/Commands/SalesCommandLock.cs`, `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs`, `LS/Controllers/Panel/{PanelCustomersController,PanelSearchController,PanelCustomerBalanceController}.cs`, `LS/Controllers/Shopper/{ShopperAuthController,ShopperBroadcastersController}.cs`, `LS/Controllers/IntakeFormController.cs`, `LS/Services/IntakeForm/IntakeFormService.cs`, `LS/Services/Shoppers/ShopperPurgeService.cs`, `LS/Services/Bank/Expectations/PaymentExpectationReader.cs`, `LS/Services/Observability/PiiMasker.cs`, `LS/Services/Audit/AuditEvents.cs`.

**Sözleşmesi değişen mevcut testler:** `PanelEndpointInventoryTests` (Görev 4, 7, 13, 15), `WpfCustomerSyncRetryTests` (Görev 5), `PanelCustomerAccessTests` (Görev 13). Öbür mevcut testler değişmeden yeşil kalır.

**Panel, yeni:** `src/api/usernameFix.ts`, `src/api/usernameFixIntent.ts`, `src/components/customer/{UsernameFixSheet,UsernameFixPreview,UsernameAliasRows}.tsx`. **Değişen:** `src/api/queries.ts`, `src/api/offBroadcastSales.ts`, `src/screens/CustomerDetailScreen.tsx`.

## Görev sırası ve paralellik

| Görev | Spec §19 | Saat | Bekler | Paylaşılan dosya |
|---|---|---|---|---|
| 1 Tablolar, göç, takma ad okuyucu | 5, 10 | 3 | — | `Program.cs` |
| 2 Birleştirme çekirdeği | 1 | 4 | — | `Program.cs` |
| 3 Ödeme isteği ve banka kararı okuyucuları | 2, 10 | 3 | — | `Program.cs` |
| 4 Önizleme ucu | 2 | 10,5 | 1, 2, 3 | `Program.cs`, yeni denetleyici, uç envanteri, `PanelCustomersController.cs` |
| 5 İtişte müşteri kilidi | 4 | 7,5 | 1 | `Program.cs`, itiş denetleyicisi |
| 6 Alan ve grup kuralları | 3 | 4,5 | 2, 4 | — |
| 7 Uygulama ucu | 3, 4, 10 | 13 | 4, 5, 6 | `Program.cs`, yeni denetleyici, uç envanteri |
| 8 Geç yazımlar | 4, 10 | 2,5 | 7 | `Program.cs`, `UsernameFixService.cs` |
| 9 İtişte takma ad | 5, 6, 10 | 5 | 1, 5 | itiş denetleyicisi |
| 10 Shopper yolları | 5, 10 | 3,5 | 1 | — |
| 11 Form akışı ve alınışı | 5, 10 | 4 | 1, 4 | `UsernameFixForms.cs` |
| 12 KVKK ve anahtar onarımı | 5, 10 | 3 | 1 | — |
| 13 Kart alanı ve Kaldır | 5, 8, 10 | 3 | 1, 4, 7, 8 | yeni denetleyici, uç envanteri, `UsernameFixService.cs`, `PanelCustomersController.cs` |
| 14 Kimlik kuralı | 12 | 2 | 1, 13 | `Program.cs`, `PanelCustomersController.cs` |
| 15 Aday arama | 7 | 2,5 | 4, 13 | `Program.cs`, yeni denetleyici, uç envanteri |
| 16 Panel: eski yazım satırı | 8, 9 | 2 | sözleşme (13) | panel |
| 17 Panel: arama ve önizleme | 7, 9 | 6,5 | 16, sözleşme (4, 15) | panel |
| 18 Panel: seçim, onay, gönderim | 9 | 3,5 | 17, sözleşme (7) | panel |
| 19 S6 gerileme testleri | 10 | 3 | 7–14 | — |
| 20 Uçtan uca ve teslim | 11 | 5,5 | hepsi | — |
| **Toplam** | | **91,5** | | |

- **Panel (16–18) sunucuyla paralel gider:** sözleşme bu planda sabittir, ayrı depo ve ağaçtır, `dotnet` kilidini kullanmaz. Son denetim ve ekran görüntüleri Görev 20'de gerçek sunucuyla.
- **Sunucu görevleri bu ağaçta sırayla gider (1 → 15, sonra 19, 20):** kırmızı adımların çoğu derleme hatasıdır ve aynı test projesindeki öbür görevi durdurur; çoğu `LS/Program.cs`'i de yazar. Birbirini beklemeyen kollar (1'den sonra 5, 10, 12) ancak ayrı çalışma ağacında paralel yürür ve sırayla bu dala alınır.
- Aynı dosyaya yazanlar: itiş denetleyicisi 5 → 9; yeni denetleyici ve uç envanteri 4 → 7 → 13 → 15; `PanelCustomersController.cs` 4 → 13 → 14; `UsernameFixForms.cs` 4 → 11; `UsernameFixService.cs` 7 → 8 → 13.

---

### Görev 1: Tablolar, göç, seçenekler ve takma ad okuyucu

**Files:**
- Create: `LS/Domain/CustomerUsernameAlias.cs`, `LS/Domain/CustomerUsernameFixRecord.cs`, `LS/Domain/CustomerUsernameFixSubmission.cs`
- Create: `LS/UF/CustomerUsernameFixOptions.cs`, `LS/UF/CustomerUsernameAliasIndex.cs`, `LS/UF/UsernameFixPhone.cs`, `LS/UF/UsernameAliasReader.cs`
- Create: `LS/Data/Migrations/<zaman>_CustomerUsernameFix.cs` (+ `.Designer.cs`)
- Modify: `LS/Data/LicenseDbContext.cs` (üç `DbSet`, eşleme; `:1024` yanına `b.Property(c => c.MergedIntoId).IsConcurrencyToken()`), `LS/Data/Migrations/LicenseDbContextModelSnapshot.cs`, `LS/Program.cs` (`:197-202` yanı), `deploy/docker-compose.yml` (`environment` bloğu, `OrderReturns__MinClientVersion` yanına), `deploy/README.md` (`.env` örneğinde `OrderReturns__MinClientVersion=` altına `CustomerUsernameFix__Enabled=` ve açıklaması: compose'da listeli, varsayılan `false`, neyi açıp neyi kapatmadığı, değişince `docker compose up -d license-server`)
- Test: `LT/Data/CustomerUsernameFixMigrationTests.cs` (**SQL**; desen `OrderReturnsMigrationTests.cs`), `LT/Services/CustomerSync/UsernameFix/UsernameFixPhoneTests.cs`, `UsernameAliasReaderTests.cs`, `UsernameAliasConventionTests.cs`, `CustomerUsernameFixOptionsTests.cs`

**Interfaces:**
- Produces:
  - `CustomerUsernameAlias { Guid Id; Guid LicenseId; string Platform; string IdentityKey; string Username; Guid SourceCustomerId; Guid TargetCustomerId; DateTimeOffset CreatedAt; Guid CreatedByCustomerId; Guid? CreatedByOperatorId; DateTimeOffset? RemovedAt; Guid? RemovedByOperatorId; DateTimeOffset? ConflictSeenAt; Guid? ConflictSubmissionId; }` → tablo `CustomerUsernameAliases`. `Platform` 32, `Username` ve `IdentityKey` 128; `IdentityKey` harmanı `Latin1_General_100_BIN2` (projeksiyonla aynı, `LicenseDbContext.cs:1008`).
  - `CustomerUsernameFixRecord { Guid Id; Guid LicenseId; Guid WrongCustomerId; Guid RealCustomerId; Guid ActorCustomerId; Guid? ActorOperatorId; DateTimeOffset At; int Orders, Shipments, Links, BalanceTransactions, Balances, IbanMemories, PaymentMatches, WaConversations, Payments; }` → `CustomerUsernameFixRecords` (sayı adları `RepointCounts` ile aynı).
  - `CustomerUsernameFixSubmission { Guid FixRecordId; Guid IntakeFormSubmissionId; }` → `CustomerUsernameFixSubmissions`, birincil anahtar ikisi birlikte.
  - Yabancı anahtar: ilk iki tablo → `Licenses` (Cascade); alt tablo → `CustomerUsernameFixRecords` (Cascade). Projeksiyona ve `IntakeFormSubmissions`'a yabancı anahtar **yok** (silinen gönderim listeyi kilitlemesin, ikinci cascade yolu doğmasın).
  - İndeksler: tekil `UX_CustomerUsernameAliases_Identity (LicenseId, Platform, IdentityKey)` süzgeç `[RemovedAt] IS NULL`; `(LicenseId, TargetCustomerId)`; `(LicenseId, RealCustomerId)`; `(LicenseId, WrongCustomerId)`; `(IntakeFormSubmissionId)`.
  - `CustomerUsernameAliasIndex.Name`, `.Filter`, `.IsViolation(DbUpdateException)`, `.IsViolation(SqlException)` (desen `CustomerIdentityIndex.cs`; ikincisi Görev 12'nin karşılaştırıp yazan güncellemesi için).
  - `CustomerUsernameFixOptions { public const string Section = "CustomerUsernameFix"; public bool Enabled { get; set; } }`.
  - `UsernameFixPhone.KeyOf(string? phone) : string?` — `Services/IntakeForm/PhoneNormalizer.NormalizeTr`; null ise yalnız rakamlar, baştaki "90" ya da "0" atılmış; rakam yoksa null. `Same(string? a, string? b) : bool` — iki anahtar da dolu ve ordinal eşit.
  - `UsernameAliasHit(Guid AliasId, Guid SourceCustomerId, Guid TargetCustomerId, string? TargetPhone)`; `TargetCustomerId` ve `TargetPhone` zincirle çözülmüş **güncel** asıl kayıttandır.
  - `UsernameAliasReader(LicenseDbContext db)`: `FindActiveAsync(Guid licenseId, IReadOnlyCollection<(string Platform, string IdentityKey)> keys, CancellationToken ct) : Task<IReadOnlyDictionary<(string Platform, string IdentityKey), UsernameAliasHit>>` (yalnız `RemovedAt IS NULL`); `OfTargetsAsync(IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<Guid> canonicalIds, bool includeRemoved, CancellationToken ct) : Task<ILookup<Guid, CustomerUsernameAlias>>` (bütün lisanslar tek sorguda; anahtar = güncel asıl kayıt; hedef satırla birleşir, hedef kopyaysa `MergedIntoId`'si sayılır, kopyalar düz olduğu için tek adım yeter).
- Compose: `CustomerUsernameFix__Enabled: "${CustomerUsernameFix__Enabled:-false}"`.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// UsernameFixPhoneTests (saf)
[Fact] public void Ayni_cebin_farkli_yazimlari_esittir() { /* "+90…", "0…", "90 …" (TestPhone.NewE164()'ten) → Same true */ }
[Fact] public void Sabit_hat_rakamlariyla_karsilastirilir() { /* "0212"+7 hane ↔ "+90 212"+aynı 7 hane → true; farklı 7 hane → false */ }
[Fact] public void Bos_telefon_hicbir_seye_esit_degildir() { /* Same(null,null), Same("",x) → false */ }
// UsernameAliasReaderTests
[Fact] public async Task Kaldirilmis_takma_ad_FindActive_ile_donmez_OfTargets_ile_doner() { }
[Fact] public async Task Hedef_baska_kayda_birlesince_guncel_asil_kayit_ve_telefonu_doner() { /* R.MergedIntoId = S → hit.TargetCustomerId == S.Id, TargetPhone == S.Phone */ }
[Fact] public async Task Baska_lisansin_takma_adi_donmez() { }
// CustomerUsernameFixOptionsTests
[Fact] public void Varsayilan_kapali() { /* yapılandırma yok → Enabled == false */ }
[Fact] public void Compose_ortam_degiskeni_varsayilani_false() { /* deploy/docker-compose.yml "CustomerUsernameFix__Enabled: \"${CustomerUsernameFix__Enabled:-false}\"" satırını içerir */ }
// UsernameAliasConventionTests: kaynak taraması
[Fact] public void Takma_adi_yalniz_izinli_dosyalar_okur() { /* "CustomerUsernameAliases" ya da "UsernameAliasReader" geçen LS dosyaları izin listesinin içinde: UF/, LicenseDbContext, Program, migrations, LicensesWpfCustomersSyncController, ShopperAuthController, ShopperBroadcastersController, IntakeFormService, IdentityKeyRepairJob, PanelCustomersController, PanelSearchController. InstagramLiveCommentJob ve PaymentMatcher listede değil */ }
// CustomerUsernameFixMigrationTests (SQL)
[Fact] public async Task Goc_uc_tabloyu_ve_suzgecli_tekil_indeksi_kurar() { }
[Fact] public async Task Ayni_anahtarda_ikinci_etkin_takma_ad_reddedilir_kaldirilmis_olan_engellemez() { /* 2. INSERT → IsViolation true; ilkinde RemovedAt doluyken geçer */ }
[Fact] public async Task Ikinci_DbContext_MergedIntoId_degistirince_eski_yazim_cakisir() { /* iki bağlam aynı T'yi okur; biri MergedIntoId yazar; öbürünün Phone yazımı → DbUpdateConcurrencyException */ }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFix)`. Expected: derleme FAIL (tipler yok).
- [ ] **Step 3: Varlıklar, eşleme, seçenekler, okuyucu, telefon anahtarı** (DI: `Configure<CustomerUsernameFixOptions>` + `AddScoped<UsernameAliasReader>()`).
- [ ] **Step 4: Göçü üret** — Run (Git Bash): `cd <ROOT> && dotnet ef migrations add CustomerUsernameFix --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations`. `Up` yalnız üç `CreateTable` ve indeksleri içerir (belirteç şemaya yansımaz); başka fark varsa dur.
- [ ] **Step 5: Koş** — Run: `T(UsernameFix)`, `S(CustomerUsernameFixMigrationTests)`; belirtecin yan etkisi için `S(CustomerIdentityMergeJob|WpfCustomerIdentityRace)`. Expected: PASS.
- [ ] **Step 6: Commit** — `git commit -m "feat(müşteri): takma ad ve düzeltme kaydı tabloları, okuyucu ve kapatma anahtarı"`

---

### Görev 2: Birleştirme çekirdeği `ApplyMergeAsync`

**Files:**
- Create: `LS/Services/CustomerSync/CustomerMergeCore.cs`
- Modify: `LS/Services/CustomerSync/CustomerIdentityMergeJob.cs` (`:482-524` çekirdeğe taşınır; `Conflicting` ve `AddressConflicting` `:628-642` `internal static` olur, Görev 4 kullanır), `LS/Services/CustomerSync/CustomerSyncFields.cs`, `LS/Program.cs` (`AddScoped<CustomerMergeCore>()`)
- Test: `LT/Services/CustomerSync/CustomerMergeCoreRelationalTests.cs` (**SQL**), `LT/Services/CustomerSync/CustomerSyncFieldsWithoutTests.cs`; mevcut `CustomerIdentityMergeJobTests`, `CustomerIdentityMergeJobAtTwinsTests` değişmeden yeşil

**Interfaces:**
- Consumes: `CustomerIdentityMerger.RepointReferencesAsync(Guid licenseId, Guid fromId, Guid toId, CancellationToken ct) : Task<RepointCounts>`, `CustomerFieldMerge.Apply`.
- Produces:
  - `[Flags] enum CustomerFieldUnits { None = 0, DisplayName = 1, FullName = 2, GroupId = 4, Address = 8, Phone = 16, Email = 32, Tckn = 64, Blacklist = 128, Notes = 256 }`
  - `CustomerSyncFields.Without(CustomerFieldUnits units) : CustomerSyncFields` — seçilen birimin değeri **ve** damgası boşalır; `Apply` öyle birimi hiç yazmaz.
  - `sealed record CustomerMergeOptions(CustomerFieldUnits Exclude = CustomerFieldUnits.None, bool SaveCanonicalFirst = false, Func<WpfCustomerProjection, CancellationToken, Task>? BeforeRetire = null)`
  - `CustomerMergeCore(LicenseDbContext db, CustomerIdentityMerger merger)`; `ApplyMergeAsync(Guid licenseId, WpfCustomerProjection canonical, IReadOnlyList<WpfCustomerProjection> copies, CustomerMergeOptions options, CancellationToken ct) : Task<RepointCounts>` — çağıranın açık işleminde. Kopya başına sıra: kaynak süzgeçleri (bugünkü `:494-496`: `CreatedByShopper` → `StampedOnly()`, silinmiş → `WithoutScrubbedUnits()`) → `Without(options.Exclude)` → `CustomerFieldMerge.Apply` → `BeforeRetire(copy)` → (`SaveCanonicalFirst` ise `SaveChangesAsync`) → `ScrubPersonal` → `MergedIntoId = canonical.Id` → kopyanın kopyalarını düzleştir → `RepointReferencesAsync`. Dönen sayı kopyaların toplamıdır. Son `SaveChangesAsync` çağıranındır.
- İş (`MergeGroupAsync`) yalnız `BeforeRetire` verir (geçici bağ yüklemesi `:501-505`), öbür seçenekler varsayılandır; purge yayılımı, `UnionGroupsAsync`, yeniden kanıt ve kayıt işte kalır. **İşin kurucusu değişmez:** çekirdeği kendi `db` ve `merger`'ından kurar; işi elle kuran yerler (`LS/Tools/MergeCustomerIdentities.cs:97` ve testler) olduğu gibi derlenir.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Theory] /* her CustomerFieldUnits değeri */ public void Without_birimin_degerini_ve_damgasini_bosaltir_otekileri_birakir(CustomerFieldUnits unit) { }
[Fact] public async Task Cikarilan_birim_daha_yeni_damgayla_da_asil_kayda_yazilmaz() { /* T.DisplayName yeni damgalı, Exclude DisplayName → R.DisplayName değişmez, R.WhatsAppConsent T'den gelir */ }
[Fact] public async Task Kopyanin_eski_kopyalari_asil_kayda_duzlesir() { /* C.MergedIntoId=T → birleşme → C.MergedIntoId == R */ }
[Fact] public async Task SaveCanonicalFirst_ile_kopyanin_ChangeSeqi_asildan_buyuktur() { /* gerçek rowversion: T.ChangeSeq > R.ChangeSeq */ }
[Fact] public async Task Siparis_ve_dosyalar_tasinir_SyncVersion_degismez() { /* RepointCounts.Orders==2, Shipments==1; SyncVersion ilk değerinde */ }
```

- [ ] **Step 2: Doğrula** — Run: `S(CustomerMergeCore|CustomerSyncFieldsWithout)`. Expected: derleme FAIL.
- [ ] **Step 3: Uygula** — bloğu taşı, işi çekirdeğe bağla.
- [ ] **Step 4: Koş** — Run: `S(CustomerMergeCore|CustomerSyncFieldsWithout|CustomerIdentityMerge)`. Expected: PASS, iş testlerinde değişiklik yok.
- [ ] **Step 5: Commit** — `git commit -m "refactor(müşteri): birleştirme çekirdeğini ApplyMergeAsync olarak ayır"`

---

### Görev 3: Ödeme isteği ve banka kararı okuyucuları, açık istek sorusu

**Files:**
- Create: `LS/UF/UsernameFixOpenRequests.cs`
- Modify: `LS/Services/Bank/Expectations/PaymentExpectationReader.cs` (`PersonExpectations` ve iki kurulduğu yer `:434`, `:602`), `LS/Program.cs` (`AddScoped<UsernameFixOpenRequests>()`); kopyayı çözmeyen okuyucu çıkarsa o dosya
- Test: `LT/Services/CustomerSync/UsernameFix/MergedCopyReadersRelationalTests.cs` (**SQL**), `UsernameFixOpenRequestsRelationalTests.cs` (**SQL**), `LT/Services/Bank/Shipping/ShortageTrackerTests.Person.cs` (ekleme); tohum `LT/Controllers/Licenses/PaymentRequestTestKit.cs` (`MergeAsync`, `GroupAsync`)

**Interfaces:**
- Produces:
  - `PersonExpectations.OpenRecordIds : IReadOnlyList<Guid> { get; init; } = []` = okumanın `open` kümesi (`Open && !Expired`, `:431`) ile canlı kiranın kayıtları; `NoRequests` yolunda yalnız canlı kiranınkiler. Konumsal kurucu değişmez. **Açık istek tanımı budur:** canlı kira ya da kalanı olan (veya bilinmeyen), siparişleri kargoya bağlanmamış, süresi geçmemiş istek.
  - `UsernameFixOpenRequests(LicenseDbContext db, PaymentExpectationReader expectations, PaymentPersonResolver people)`, iki soru, ikisi de `ReadAsync(licenseId, id, 0m, now, ct)` üzerinden:
    - `PersonHasOpenAsync(Guid licenseId, Guid canonicalId, DateTimeOffset now, CancellationToken ct) : Task<bool>` — `OpenRecordIds` boş değil (`person-key-change-open-request`).
    - `RowHasOpenAsync(Guid licenseId, Guid rowId, DateTimeOffset now, CancellationToken ct) : Task<bool>` — `OpenRecordIds` ile satırın kendi kayıtları (`PaymentExpectationReader.MemberRecordIdsAsync(db, people, licenseId, [rowId], ct)`, kopyaları dahil) kesişiyor (`open-payment-request`). Kayıt sahibini daima üye taşır; ayrı sahip sorgusu gerekmez.
- Okuyucu listesi (plan yazılırken kodla okundu; Step 1'in testleri kanıtlar). Spec §6'daki doğrulanmış okuyuculara ek:

| Okuyucu | Kopyayı nasıl çözer |
|---|---|
| `PaymentExpectationReader.cs:472` (`ReadOrderProofAsync`), `:766` (`MemberRecordIdsAsync`) | arama kümesi `WithCopiesAsync` ile |
| `PaymentExpectationReader.cs:788` (spec listesinde yok), `:851` | ayrıntı üyeleri `CanonicalHexOfAsync` ile |
| `PaymentAllocationWriter.cs:132-140` | `CanonicalOfAsync`, sonra kişi okuması |
| `Shipping/ShortageTracker.cs:1177-1190` (`ReaskOnReversalAsync`'in yolu) | `CanonicalOfAsync` |
| `PaymentRequestLeaseService.cs:488` (`RelatedAsync`) | üyeler kopyalarıyla verilir |
| `PaymentRequestLeaseService.cs:438` | kaydın kendi üyelerini döner, kişi aramaz |
| `PaymentRequestRecordService.cs:232` | `CanonicalMembersAsync` + `WithCopiesAsync` |

- [ ] **Step 1: Testleri yaz** — her satır için: T'ye yazılmış kayıt, `T.MergedIntoId = R`, sonra okuma R ile.

```csharp
[Fact] public async Task Beklenti_okumasi_T_ye_yazilmis_istegi_R_den_bulur() { /* ReadAsync(R).Rows tek satır, RecordId == kayıt; ayrıntı üyesi R'ye çözülür: satır Unreliable == false, Facts[kayıt].DroppedOrders == 0 */ }
[Fact] public async Task Siparis_kaniti_T_uyeli_kayitla_calisir() { }
[Fact] public async Task Tahsis_yazicisinin_kapsam_kumesi_T_nin_kaydini_icerir() { /* ScopeRecordsAsync([kayıt]) jetonu döner */ }
[Fact] public async Task Begin_ayni_kapsamda_T_nin_kaydini_zaten_istendi_sayar() { /* R ile begin → already-requested */ }
[Fact] public async Task Liste_ucu_R_uyesiyle_T_nin_kaydini_doner() { }
[Fact] public async Task Banka_karari_olayi_T_Idsiyle_kalir_KVKK_kumesi_R_uzerinden_bulur() { }
// ShortageTrackerTests.Person.cs (InMemory)
[Fact] public async Task Birlesmis_T_nin_istegi_geri_almada_R_nin_kisisinden_yeniden_sorulur() { /* PaidInTwoAsync T'de; T → R (RepointReferencesAsync + MergedIntoId); ikinci onay geri alınır → ilk adım BoundNeedsDecision(Shortage) */ }
// UsernameFixOpenRequestsRelationalTests
[Fact] public async Task Acik_istek_canli_kirada_ve_kalanli_istekte_true_kapanmista_ve_suresi_gecende_false() { /* iki soru için de */ }
[Fact] public async Task Satir_sorusu_yalniz_o_satirin_istegini_sayar() { /* T ve X aynı grupta, istek yalnız X'te → PersonHasOpen(T) true, RowHasOpen(T) false; istek T'nin kopyasına yazılmışsa RowHasOpen(T) true */ }
```

- [ ] **Step 2: Koş** — Run: `S(MergedCopyReaders|UsernameFixOpenRequests)`, `T(ShortageTracker)`. Expected: `UsernameFixOpenRequests` yokken derleme FAIL; o eklendikten sonra okuyucu testleri PASS beklenir. Düşen okuyucu gerçek bulgudur: aynı görevde `WithCopiesAsync`/`CanonicalOfAsync` ile düzeltilir ve tabloya "düzeltildi" yazılır.
- [ ] **Step 3: Uygula** — `OpenRecordIds` ve `UsernameFixOpenRequests`.
- [ ] **Step 4: Koş** — Run: `S(MergedCopyReaders|UsernameFixOpenRequests|PaymentExpectationReader)`, `T(ShortageTracker)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "test(ödeme isteği): kopyaya yazılmış kayıt asıl kişiden bulunur; açık istek sorusu"`

---

### Görev 4: Önizleme servisi ve `GET username-fix`

**Files:**
- Create: `LS/UF/UsernameFixReasons.cs`, `LS/UF/UsernameFixModels.cs`, `LS/UF/UsernameFixSubject.cs`, `LS/UF/UsernameFixForms.cs`, `LS/UF/UsernameFixGroupRule.cs` (yalnız `TargetOf`), `LS/UF/UsernameFixFieldRules.cs` (yalnız `ConflictsOf`), `LS/UF/UsernameFixPreviewService.cs`, `LS/Controllers/Panel/PanelUsernameFixController.cs`
- Modify: `LS/Services/Observability/PiiMasker.cs`, `LS/Program.cs`, `LS/Controllers/Panel/PanelCustomersController.cs` (`PersonName` `:395` `internal static` olur), `LT/Auth/PanelEndpointInventoryTests.cs` (`:81-82` yanı ve `:253`)
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixReasonsTests.cs`, `UsernameFixPhoneRuleTests.cs`, `UsernameFixPreviewTests.cs`, `UsernameFixPreviewRelationalTests.cs` (**SQL**), `UsernameFixTestKit.cs` (tohum), `LT/Controllers/Panel/PanelUsernameFixControllerTests.cs`, `LT/Services/Observability/PiiMaskerTests.cs`

**Interfaces:**
- Consumes: Görev 1; Görev 2 `CustomerIdentityMergeJob.Conflicting`, `.AddressConflicting`; Görev 3 `RowHasOpenAsync`, `PersonHasOpenAsync`; `PersonMembership.GroupMembersAsync`, `PersonRepresentativeRule.Pick`, `CustomerIdentity.HandleOf`, `CustomerIdResolver.CopiesOfAsync`.
- Produces (statik sınıflar: `UsernameFixReasons`, `UsernameFixGroupRule`, `UsernameFixFieldRules`; `AddScoped`: `UsernameFixSubjectReader(LicenseDbContext, UsernameFixOpenRequests, UsernameAliasReader)`, `UsernameFixForms(LicenseDbContext)`, `UsernameFixPreviewService(LicenseDbContext, UsernameFixSubjectReader, UsernameAliasReader, UsernameFixForms, TcknProtector, IOptionsMonitor<CustomerPersonScopeOptions>)`):
  - `UsernameFixReasons`: Global Constraints'teki on bir kodun sabitleri + `NotFound` (yanıtta kodsuz 404), `DifferentLicense`, `AlreadyMergedElsewhere`, `Busy`, `Stale`, `NotEligible`, `InvalidRequest`.
  - `UsernameFixSubject(Guid LicenseId, WpfCustomerProjection Wrong, WpfCustomerProjection Real, IReadOnlyList<WpfCustomerProjection> WrongPerson, IReadOnlyList<WpfCustomerProjection> RealPerson)`; kişiler satırın kendisi dahil canlı asıl üyelerdir. İki okumayla kurulur: `GroupMembersAsync(…, hold)` yalnız Id, silinmişlik ve telefon döner; projeksiyonlar bu Id'lerle ayrıca okunur (`hold` ise izlenerek ve `WithHoldLock` ile, değilse izlemesiz). Grupsuz satırın kişisi kendisidir.
  - `UsernameFixSubjectReader.ReadAsync(Guid tenantCustomerId, Guid wrongId, Guid realId, bool hold, CancellationToken ct) : Task<UsernameFixSubjectResult>` (`NotFound` | `DifferentLicense` | `Found(subject)`). Ham okur (`IgnoreQueryFilters`); `LocateForTenantAsync` kullanılmaz.
  - `UsernameFixSubjectReader.ReadWrongAsync(Guid tenantCustomerId, Guid wrongId, CancellationToken ct) : Task<UsernameFixWrong?>`, `UsernameFixWrong(Guid LicenseId, WpfCustomerProjection Wrong, IReadOnlyList<WpfCustomerProjection> Person)` — aynı ham okumanın hedefsizi (Görev 15); null = 404.
  - `UsernameFixSubjectReader.ReasonsAsync(UsernameFixSubject s, DateTimeOffset now, CancellationToken ct) : Task<IReadOnlyList<string>>` — spec §6 tablosu, tablo sırasıyla, bulunanların hepsi. `same-account` tek başına döner. `open-payment-request`: T ile R aynı grupta değilken `RowHasOpenAsync(T)`; grubun başka üyesinin isteği sayılmaz. `person-key-change-open-request`: `TargetOf`'un `Moving` üyelerinden birinde `PersonHasOpenAsync`. Üyeler ve telefonlar özneden gelir (kilit altında `hold: true` ile okunmuş); takma ad okuması kilitsizdir, yarışını tekil indeks tutar.
  - `UsernameFixGroupRule.TargetOf(UsernameFixSubject s) : (string? Target, IReadOnlyList<WpfCustomerProjection> Moving)` — spec §8'in üç durumu; `Moving` = grubu değişecek canlı üyeler (R dahil, T hariç).
  - `UsernameFixFieldRules.ConflictsOf(WpfCustomerProjection wrong, WpfCustomerProjection real, TcknProtector tckn) : IReadOnlyList<string>` — çakışan birimler (`fullName|address|email|tckn`). **Çakışmanın tek kuralı budur;** önizleme ile Görev 6'nın `MissingChoices` ve `Write`'ı bunu kullanır. Ad soyad ve e-posta işin `Conflicting`'i (iki dolu, `CustomerFieldMerge.SameText` değil), adres `AddressConflicting`, TCKN iki dolu ve `Unprotect` sonrası ordinal farklı (aynı değerin şifreleri farklıdır).
  - `UsernameFixForms.FieldOf(IntakeFormSubmission s, string platform) : string?` (statik) — `instagram|facebook|tiktok` alanı; `youtube`'da `YouTubeChannelId` doluysa o, değilse `YouTubeUsername` (masaüstü formu bu sırayla uygular, `IntakeFormSyncService.cs:419-422`). Eşleşme bellekte: `WpfCustomerProjection.IdentityKeyOf(FieldOf(...)) == anahtar`.
  - `UsernameFixForms.MatchingAsync(Guid licenseId, string platform, string identityKey, CancellationToken ct) : Task<IReadOnlyList<FormMatch>>`, `FormMatch(Guid Id, string? Phone, DateTimeOffset SubmittedAt)` — lisansın kiracısının formları; SQL `Id`, `Phone`, `SubmittedAt`, platform alanları ve `Username`'i okur.
  - `UsernameFixForms.Classify(IReadOnlyList<FormMatch> matches, string? wrongPhone, string? realPhone) : (IReadOnlyList<Guid> Listed, IReadOnlyList<FormMatch> Conflicting)` (statik) — `Listed`: telefonu boş ya da T'ninkine ya da R'ninkine eşit; `Conflicting`: dolu ve ikisine de eşit değil. Önizleme ile Görev 7 aynı ayrımı kullanır.
  - `PiiMasker.PhoneLast2(string?)`, `TcknLast2(string?)` → `"*** ** 12"`; `EmailLast2(string?)` → yerel bölümün son 2 karakteri, ör. `"***42@***.com"`. Boşsa null; değer (e-postada yerel bölüm) 3 karakterden kısaysa hiç karakter görünmez: `"***"`, e-postada `"***@***.com"`.
  - `UsernameFixPreviewService.BuildAsync(UsernameFixSubject s, DateTimeOffset now, CancellationToken ct) : Task<UsernameFixPreviewDto>`; 404 ve 409'ları denetleyici verir.
  - `GET {wrongId}/username-fix?into=` yanıtı `UsernameFixPreviewDto`, iki sütunu `UsernameFixSideDto`; alanlar spec §16-2 ile birebir. Sabitlenen değerler: `conflicts[].unit` ∈ `fullName|address|email|tckn`, `preselect` ∈ `wrong|real`; `automatic[].unit` ∈ `whatsAppConsent|smsConsent|recipientPays|blacklist`, `result` ∈ `yes|no`, yalnız iki taraf farklıyken; adres çakışmasının değeri `"İlçe / İl"`; `wrongVersion`/`realVersion` = `ChangeSeq`'in 8 baytlık büyük uçlu hâli, base64; `titleChanges`, `lostNotes` `bool`; Id'ler "N" hex.
  - Ön seçim (`ConflictsOf`'un döndürdüğü birimlerde): `fullName` → `wrong`; `address` → R'nin damgası daha yeniyse `real`, yoksa `wrong`; `email`, `tckn` → damgası yeni olan, eşitse `real`.
  - Sayımlar satırın kendisi + kopyaları üzerinden. `liveOrderCount`: `CancelledAt == null && !IsShippingFee && !IsTentativeBackup` (**basılmamış da sayılır**; spec §20 önerisi). `directionWarning = wrong.live > real.live`. `wrongHasChatOrders`: T'nin siparişinin oturumunda `OffBroadcastDay == null` (oturumsuz sipariş saymaz). `openShipmentFilesAfter` = iki tarafın açık (Pending/Held) dosya toplamı. `otherPhoneForms` = `Classify(…).Conflicting` sayısı.
  - `representativeAfter: { customerId, handle, displayName }`: hedef gruptaki canlı üyeler eksi T, `PersonRepresentativeRule.Pick`; `CustomerPersonScope:Enabled` kapalıysa R. R'nin telefonu ve adı burada birleşme sonrası değeriyle girer (T'den gelirse o). `displayName` = kartın düzeltmeden sonra göstereceği ad: gruplu kişide `PanelCustomersController.PersonName`, tek hesapta T'nin siparişi varsa ya da R'nin hiç siparişi yoksa R'nin projeksiyon adı (Görev 14'ün kuralı), yoksa R'nin en son siparişinin adı. Bu ad operatörün ad soyad seçimine bağlıysa null; panel seçilen adı yazar.
  - `titleChanges`: T'nin açık kartının bugünkü başlığına göre ad ya da tanıtıcı değişiyorsa ya da `displayName` null ise true.
  - T kopyaysa önizleme hedef ne olursa olsun 409 `already-merged-elsewhere` + `canonicalId`; `canonicalId` seçilen hesapsa panel "zaten yapılmış" der (Görev 17). `different-license` 409; anahtar kapalı, GUID değil, başka kiracı, projeksiyonsuz → 404. Ret varken gövde yine tam döner, `eligible = false`.
  - **Spec §16'ya ekler** (ekran metinleri bunlarsız yazılamaz): `aliasOwner: { customerId, handle } | null` (`alias-exists` metnindeki "@… hesabına", spec §6); iki sütunda `returnBatchCount`, `pendingExchangeCount` (spec §15); `representativeAfter.displayName`; 409 `already-merged-elsewhere` gövdesinde `canonicalId`.

Üç dilim; her dilim kendi testleri, koşusu ve commit'iyle kapanır.

- [ ] **Step 1 (A: özne, nedenler, hedef grup): başarısız testleri yaz** — Run: `T(UsernameFixReasons|UsernameFixPhoneRule)`. Expected: derleme FAIL.

```csharp
// UsernameFixReasonsTests — SubjectReader doğrudan
[Theory] /* same-account, different-platform, real-not-canonical, wrong-purged, real-purged, wrong-shopper-created, real-shopper-created, alias-exists, open-payment-request, person-key-change-open-request */
public async Task Her_ret_kodu_tek_basina_doner(string code) { /* ReasonsAsync == [code] */ }
[Fact] public async Task Kaldirilmis_takma_ad_engellemez() { }
[Fact] public async Task Acik_istek_ayni_grupta_izinli_kapanmis_istek_ve_banka_karari_hep_izinli() { }
[Fact] public async Task Durum2_de_acik_istek_yalniz_X_teyse_uygundur() { /* T ve X aynı grupta, R grupsuz, istek yalnız X'te → ReasonsAsync boş */ }
// UsernameFixPhoneRuleTests — spec §18 S3 (a), (b), (c), (c2), (d), (e), (f); silinmiş üye ve kopya sayılmaz
[Theory] public async Task Telefon_kurali(string scenario, bool rejected) { }
```

- [ ] **Step 2 (A): uygula ve koş** — nedenler, özne okuyucusu, `TargetOf`. Run: `T(UsernameFixReasons|UsernameFixPhoneRule|PersonScopeConvention)`. Expected: PASS.
- [ ] **Step 3 (A): commit** — `git commit -m "feat(müşteri): yazım düzeltmenin ön koşulları ve hedef grubu"`
- [ ] **Step 4 (B: sayılar, çakışma, maskeleme, DTO): başarısız testleri yaz** — Run: `T(UsernameFixPreview|PiiMasker)`. Expected: derleme FAIL.

```csharp
// UsernameFixPreviewTests — BuildAsync doğrudan
[Fact] public async Task Ret_varken_govde_yine_tam_doner_eligible_false() { }
[Fact] public async Task Siparisli_dosyali_bakiyeli_iadeli_T_uygundur() { /* eligible true; moves.orders/shipments/balance/returnBatches/pendingExchanges doğru; birer IBAN bağı, ödeme, Shopper bağı ve WhatsApp sohbeti → ibanMemories, payments, shopperLinks, waConversations == 1 */ }
[Fact] public async Task Yon_uyarisi_yalniz_canli_siparis_coksa() { /* T 3 canlı + 2 iptal + 1 kargo ücreti + 1 yedek, R 3 → false; T 4, R 3 → true ve eligible true */ }
[Fact] public async Task Sohbet_notu_yalniz_yayin_ici_siparisle() { }
[Fact] public async Task Iki_acik_dosyada_openShipmentFilesAfter_2_ve_acik_etiket_sayisi() { }
[Fact] public async Task Cakisma_yalniz_iki_dolu_ve_farkli_birimde_telefon_hic_yok() { }
[Fact] public async Task On_secimler_fullName_wrong_adres_ve_email_damgaya_gore() { }
[Fact] public async Task Ayni_TCKN_farkli_sifrede_cakisma_degildir() { /* TestTckn, iki ayrı Protect */ }
[Fact] public async Task Otomatik_sonuclar_ve_kara_liste_VEYA() { }
[Fact] public async Task Temsil_satiri_kisi_kipinde_telefonlu_X_satir_kipinde_R() { /* representativeAfter.displayName: X'te X'in adı, R'de R'nin projeksiyon adı */ }
[Fact] public async Task Ad_soyad_cakisirken_displayName_null_ve_titleChanges_true() { }
[Fact] public async Task Grup_degisenler_ve_kaybolacak_not_listelenir() { }
[Fact] public async Task Farkli_telefonlu_form_sayisi() { }
// PiiMaskerTests
[Fact] public void Son_iki_hane_gorunur() { /* PhoneLast2, TcknLast2 */ }
[Fact] public void Epostada_yerel_bolumun_son_iki_karakteri_gorunur() { /* → "***42@***.com" */ }
[Fact] public void Bos_deger_null() { }
[Fact] public void Uc_karakterden_kisa_deger_tamamen_yildiz() { /* "12" → "***"; "ab@example.com" → "***@***.com" */ }
// UsernameFixPreviewRelationalTests (SQL)
[Fact] public async Task Butun_onizleme_sorgulari_SQLe_cevrilir_ve_sayilar_dogrudur() { /* kopyalı, gruplu, siparişli, dosyalı, istekli tohum */ }
[Fact] public async Task Surum_belirteci_ChangeSeqin_base64udur_ve_yazimda_degisir() { }
```

- [ ] **Step 5 (B): uygula ve koş** — Run: `T(UsernameFixPreview|PiiMasker)`, `S(UsernameFixPreviewRelational)`. Expected: PASS.
- [ ] **Step 6 (B): commit** — `git commit -m "feat(müşteri): yazım düzeltme önizlemesinin sayıları, çakışmaları ve maskelemesi"`
- [ ] **Step 7 (C: uç): başarısız testleri yaz** — Run: `T(PanelUsernameFixController)`. Expected: FAIL (404).

```csharp
// PanelUsernameFixControllerTests
[Fact] public async Task Anahtar_kapaliyken_404() { }
[Fact] public async Task Baska_kiracinin_projeksiyonsuz_ve_GUID_olmayan_Id_404() { }
[Fact] public async Task Farkli_lisans_409_different_license() { }
[Fact] public async Task Kopya_T_409_already_merged_elsewhere_ve_canonicalId() { /* hedef T'nin asıl kaydıyken ve başka hesapken; canonicalId == T'nin güncel asıl kaydı */ }
[Fact] public async Task Kutusuz_eleman_403_kutulu_eleman_200_ve_no_store() { }
[Fact] public async Task Yanitta_tam_telefon_eposta_TCKN_ve_adres_satiri_gecmez() { /* ham gövde metninde aranır */ }
```

- [ ] **Step 8 (C): uygula ve koş** — denetleyici; envanter satırı `new("GET", "api/panel/customers/{wrongId}/username-fix", "PanelUsernameFixController.Preview", "customers")` ve `:253` sayısı **121** (gerekçe metnine "yazım düzeltme önizlemesi"). Run: `T(UsernameFix|PanelEndpointInventory|PersonScopeConvention|PanelControllerConvention)`. Expected: PASS.
- [ ] **Step 9 (C): commit** — `git commit -m "feat(panel): yazım düzeltme önizleme ucu"`

---

### Görev 5: Senkron itişinde paylaşımlı müşteri kilidi ve `MergedIntoId` yarışı

**Files:**
- Modify: `LS/Services/Sync/Commands/SalesCommandLock.cs`, `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs` (`:287-323` deneme döngüsü, `:753-759` işlem), `LS/Program.cs` (`AddSingleton(new CustomerSyncLockPolicy())`), `LT/Controllers/Licenses/WpfCustomerSyncRetryTests.cs` (**SQL**; `:243` `Kesmesiz_parti_bugunku_gibi_islem_acmaz_Payments_e_dokunmaz` güncelleyen partide işlem açılmamasını iddia eder, sözleşme değişir)
- Create: `LS/UF/CustomerSyncLockPolicy.cs`
- Test: `LT/Controllers/Licenses/CustomerSyncLockRelationalTests.cs` (**SQL**), `LT/Controllers/Licenses/CustomerSyncLockLoadRelationalTests.cs` (**SQL**, elle); Step 4'teki öbür sınıflar değişmeden yeşil

**Interfaces:**
- Consumes: Görev 1'in belirteci.
- Produces:
  - `SalesCommandLock.CustomerResource(Guid licenseId, Guid customerId) : string` = `customer-sync:{licenseId:N}:{customerId:N}`.
  - `SalesCommandLock.AcquireCustomersAsync(LicenseDbContext db, Guid licenseId, IReadOnlyCollection<Guid> customerIds, TimeSpan timeout, CancellationToken ct, string lockMode) : Task` — tekil, "N" hex ordinal sıralı; tek komut gönderiminde sıralı `sp_getapplock` döngüsü, `timeout` **bütün küme için tek süredir** (her çağrıya kalan süre verilir); -1/-2/-3 → `SalesCommandRejection` (uç 409 `busy`), -999 ya da açık işlem yokluğu → `InvalidOperationException` (programlama hatası; 23.12 düzeltmesi, kod esastır). İlişkisel değilse hiçbir şey yapmaz; açık işlem yoksa atar (`AcquireAsync` ile aynı).
  - `CustomerSyncLockPolicy(bool Enabled = true)`, singleton. `false` = bugünkü yol: tek geçiş, açık işlem ve kilit yok. Yalnız yük ölçümünün tabanı `false` ile koşar; böylece ikinci geçişin maliyeti de ölçüme girer (spec §20).
- **İtişin biçimi** (spec §10 "Kilit, yazılacak satırlar okunmadan önce tutulmalıdır"):
  1. `ApplyBatchAsync` bugünkü gibi kilitsiz koşar; izleyicide `Modified` durumda olup `OriginalValues[MergedIntoId]`'si null olan projeksiyonların Id'leri toplanır. Ölçüt özgün değerdir: devralmada aynı geçişte kopyaya dönen geçici satır (`:590`) da kümeye girer.
  2. Küme boşsa bugünkü yol, kilit ve işlem yok (yalnız ekleyen parti).
  3. Doluysa işlem açılır (InMemory'ye güvenli desen; orada kilit de boş iştir), küme `SharedMode` ve `DefaultTimeout` (5 sn) ile kilitlenir, `ChangeTracker.Clear()`, `ApplyBatchAsync` yeniden koşar.
  4. İkinci geçişin aynı ölçütle bulunan bir satırı kilitli kümede değilse geri al; var olan deneme döngüsü (`MaxAttempts`) genişlemiş kümeyle yeniden dener, bitince `SyncConflict()`.
  5. `SalesCommandRejection` → `SyncConflict()`. Kanıt kesme (`SaveWithUnboundPaymentsAsync`) aynı işlemi kullanır, ikincisini açmaz.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Kaynak_adi_ve_sirasi_sabittir() { /* küçük harf N hex; ters sırayla verilen iki Id aynı sırayla alınır (sys.dm_tran_locks) */ }
[Fact] public async Task Guncelleyen_itis_ozel_kilidi_bekler_ekleyen_itis_beklemez() { /* test R'yi Exclusive tutar: R'yi güncelleyen itiş AppLockWaiterProbe'da görünür; yalnız yeni müşteri ekleyen itiş hemen 200 */ }
[Fact] public async Task Baska_satiri_guncelleyen_itis_beklemez() { }
[Fact] public async Task Iki_itis_ayni_satirda_birbirini_beklemez() { /* biri Shared tutulurken öbürü 200 */ }
[Fact] public async Task Kilit_beklerken_degisen_R_ezilmez() { /* itiş kilitte beklerken R.FullName taze damgayla yazılır → itişin eski damgalı FullName'i onu değiştirmez */ }
[Fact] public async Task Kilit_zaman_asiminda_bugunku_cakisma_yaniti() { /* SyncConflict gövdesi birebir, satır yazılmadı */ }
[Fact] public async Task T_yi_asil_diye_yuklemis_itis_kopya_yoluna_doner() { /* kanca, itişin ilk kaydından önce T.MergedIntoId = R yazar → yanıt 200, redirect T→R; T'nin Phone'u boş kalır, veri R'de */ }
[Fact] public async Task Devralinan_gecici_satir_da_kilitlenir() { /* test CreatedByShopper S'yi Exclusive tutar; S'nin kimliğiyle yeni Id iten parti AppLockWaiterProbe'da görünür */ }
// WpfCustomerSyncRetryTests:243 → yeni sözleşme
[Fact] public async Task Kesmesiz_guncelleyen_parti_tek_islem_acar_Payments_e_dokunmaz() { /* SyncProbe.Started ve Committed birer kez, "[Payments]" yok */ }
[Fact] public async Task Yalniz_ekleyen_parti_islem_acmaz() { }
```

- [ ] **Step 2: Doğrula** — Run: `S(CustomerSyncLock|WpfCustomerSyncRetry)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `S(CustomerSyncLockRelational|WpfCustomerIdentityRace|PurgedMemberFollow|WpfCustomerSyncRetry|WpfCustomerProjectionPurgeConcurrency|WpfCustomerProjectionConcurrencyHandling|PaymentSubmitConcurrency|ShopperIdentityTakeover)`, `T(LicensesWpfCustomersSyncController)`. Expected: PASS.
- [ ] **Step 5: Yükü ölç** — `CustomerSyncLockLoadRelationalTests`: 500 satırlık güncelleme partisi, ısınma + 10 koşu, politika açık ve kapalı (bugünkü yol) dönüşümlü; ortancaları `ITestOutputHelper`'a yazar. Makine gürültüsü CI'yı düşürmesin diye `ORDERDECK_RUN_LOAD=1` yokken hiçbir şey koşmadan döner. Run: başına `$env:ORDERDECK_RUN_LOAD='1';` konmuş `S(CustomerSyncLockLoad)`, sonra `Remove-Item Env:ORDERDECK_RUN_LOAD`. **Kabul: ortanca artış ≤ 250 ms ve ≤ %20.** Aşılırsa dur, sayıları sahibe götür. Sayılar commit gövdesine ve PR'a yazılır.
- [ ] **Step 6: Commit** — `git commit -m "feat(senkron): güncellenen müşteri satırlarına paylaşımlı kilit; birleşme yarışında kopya yoluna dön"`

---

### Görev 6: Alan ve grup kuralları

**Files:**
- Modify: `LS/UF/UsernameFixFieldRules.cs`, `LS/UF/UsernameFixGroupRule.cs`
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixFieldRulesTests.cs`, `UsernameFixGroupRuleTests.cs`

**Interfaces:**
- Consumes: Görev 2 `CustomerFieldUnits`; Görev 4 `UsernameFixSubject`, `TargetOf`, `ConflictsOf`; `CustomerGroupUnion.StampAt/LoadGroupRowsAsync/MoveToGroup/PropagateBlacklist`.
- Produces:
  - `UsernameFixChoices(string? FullName, string? Address, string? Email, string? Tckn)`, değerler `wrong|real`.
  - `UsernameFixFieldRules.ExcludedUnits` = `CustomerFieldUnits`'in dokuz üyesinin hepsi. `Apply`'a kalan: alıcı öder, WhatsApp, SMS (damga kuralı).
  - `UsernameFixFieldRules.MissingChoices(WpfCustomerProjection wrong, WpfCustomerProjection real, UsernameFixChoices choices, TcknProtector tckn) : IReadOnlyList<string>` — `ConflictsOf` birimlerinden seçimi olmayan ya da değeri `wrong|real` olmayanlar.
  - `UsernameFixFieldRules.Write(WpfCustomerProjection wrong, WpfCustomerProjection real, UsernameFixChoices choices, TcknProtector tckn, DateTimeOffset now) : void` — spec §7 tablosu: biri boşsa dolu olan, `ConflictsOf` biriminde seçilen, iki dolu ama çakışmayan birimde R'ninki. Çakışmayan iki dolu adreste R'nin boş parçaları T'den tamamlanır (`CustomerFieldMerge.FillAddressBlock` ile aynı sonuç; yoksa T'nin ilçesi ve adres satırı temizlenirken kaybolurdu). Sonuç iki taraftan birinin değerinden ordinal farklıysa (TCKN'de açılmış değer) birim `StampAt(now, max(iki damga))` ile damgalanır; iki taraf da aynıysa damga değişmez. Bu, R'de kalan `DisplayName` ve `Notes` için de geçerlidir: damga tazelenmezse masaüstünün `RekeyCore`'u yerel T'nin daha yeni damgalı değerini R'ye yazıp geri gönderir. TCKN şifreli değeriyle kopyalanır. Kara liste VEYA; sebep ve tarih listede olan taraftan, ikisi de listedeyse R'ninki.
  - `static UsernameFixGroupRule.WriteAsync(LicenseDbContext db, UsernameFixSubject s, DateTimeOffset now, CancellationToken ct) : Task`. Hedef varsa R doğrudan yazılır: `GroupId = hedef`, `GroupIdChangedAt = StampAt(now, max(R, T))`, **R zaten hedefte olsa da.** `MoveToGroup` o satırın damgasına dokunmaz; T'nin yeni damgalı numarası (ya da damgalı null'ı) bilgisayarda R'yi hedeften çıkarır, R'nin kendi Id'siyle gelen itiş de bunu sunucuya yazardı (`CustomerIdentityMergeJob.cs:591-598`). Tek istisna: R ile T ikisi de zaten hedefte (ordinal). Öbür `Moving` üyeleri `MoveToGroup` ile; sonra hedefin son üyelerinde (T hariç) `PropagateBlacklist`. Hedef yoksa `R.GroupId = null`, `R.GroupIdChangedAt = StampAt(now, max(R, T))`. `UnionGroupsAsync` çağrılmaz.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// Alanlar — spec §7 tablosu, satır başına bir test
[Fact] public void DisplayName_ve_notlar_R_de_kalir_T_farkliysa_taze_damgalanir() { }
[Theory] /* FullName, Phone, Email, Tckn, Address */ public void Biri_bossa_dolu_olan_yazilir(string unit) { }
[Theory] /* choice × unit */ public void Secilen_deger_iki_damgadan_yeni_damgayla_yazilir(string unit, string choice) { }
[Fact] public void Gelecek_damgali_bilgisayar_gecilir() { /* T damgası now+2 gün → sonuç damgası onun 1 ms sonrası */ }
[Fact] public void Adres_ilce_il_tek_birimdir() { }
[Fact] public void Uyumlu_iki_adreste_R_nin_bos_parcalari_T_den_tamamlanir() { /* R yalnız il; T aynı il + ilçe + satır → R'de üçü de dolu, taze damga */ }
[Fact] public void Yalniz_harf_farkinda_R_nin_degeri_kalir_ve_taze_damgalanir_sifresi_farkli_ayni_TCKN_damgalanmaz() { }
[Fact] public void Kara_liste_VEYA_T_nin_daha_yeni_listede_degili_R_yi_cikarmaz() { }
[Fact] public void Izinler_ve_alici_oder_Write_tarafindan_yazilmaz() { }
[Fact] public void Eksik_ya_da_gecersiz_secim_birimi_bildirir() { }
// Grup — spec §8
[Theory] /* T'nin damgası: R'ninkinden eski | yeni | now+2 gün; T'nin grubu: formId | damgalı null */
public async Task Durum1_R_nin_grubu_kalir_damgasi_T_ninkinden_yeni_olur(string stamp, string group) { }                       // Review Focus 2
[Fact] public async Task Durum1_de_T_nin_oteki_uyeleri_hedefe_tasinir() { }
[Fact] public async Task R_ve_T_ayni_gruptaysa_R_nin_grubu_ve_damgasi_degismez() { }
[Fact] public async Task Durum2_R_T_nin_grubuna_girer() { }
[Fact] public async Task Durum3_grup_yok_ama_damga_taze() { /* T.GroupId = formId, tek üye → R.GroupId null, GroupIdChangedAt > T.GroupIdChangedAt */ }
[Fact] public async Task Silinmis_uye_hedef_olusturmaz_ve_tasinmaz() { }
[Fact] public async Task Kara_liste_yeni_grup_boyunca_yayilir() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFixFieldRules|UsernameFixGroupRule)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre + `|GroupIdWriteConvention`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): yazım düzeltmenin alan ve grup kuralları"`

---

### Görev 7: Uygulama ucu `POST username-fixes`

**Files:**
- Create: `LS/UF/UsernameFixService.cs`, `LS/UF/UsernameFixLinks.cs`
- Modify: `LS/Controllers/Panel/PanelUsernameFixController.cs`, `LS/Services/Audit/AuditEvents.cs`, `LS/Program.cs`, `LT/Auth/PanelEndpointInventoryTests.cs`
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixApplyTests.cs`, `UsernameFixApplyRelationalTests.cs` (**SQL**), `UsernameFixRaceRelationalTests.cs` (**SQL**), `LT/Controllers/Panel/PanelUsernameFixControllerTests.cs`

**Interfaces:**
- Consumes: Görev 2 `ApplyMergeAsync`, Görev 4 `UsernameFixSubjectReader`, `MatchingAsync`, `Classify`, Görev 5 `AcquireCustomersAsync`, Görev 6 kuralları; `SalesCommandLock.AcquireShipmentsAsync`, `ShopperCustomerResolver.TryRederivePaymentsAsync`, `CustomerIdentityMerger.UnbindPaymentsAsync/ClearUnboundPaymentsAsync`, `IAuditService.LogCustomerEventAsync`.
- Produces (`AddScoped`: `UsernameFixLinks(LicenseDbContext, CustomerIdentityMerger)`, `UsernameFixService`):
  - `UsernameFixRequest(Guid? RequestId, string? Into, string? WrongVersion, string? RealVersion, UsernameFixChoices? Choices)` → 200 `UsernameFixResult(Guid RequestId, string CanonicalId, Guid? AliasId)` (`AliasId` yalnız T bu uçtan önce, takma adsız R'ye kopya olmuşsa boş).
  - `UsernameFixService.ApplyAsync(UsernameFixActor actor, Guid wrongId, UsernameFixRequest request, CancellationToken ct) : Task<UsernameFixOutcome>`; `UsernameFixActor(Guid CustomerId, string Email, Guid? OperatorId, string? Ip)`.
  - `UsernameFixOutcome(UsernameFixResult? Result, string? Error, IReadOnlyList<string>? Reasons = null, Guid? CanonicalId = null)` — ilk ikisinden biri dolu. `Error` → yanıt: `NotFound` 404; `InvalidRequest` 400; `Busy`, `Stale`, `NotEligible` (+ `reasons`), `DifferentLicense`, `AlreadyMergedElsewhere` (+ `canonicalId`) 409.
  - `UsernameFixLinks.ReproveAsync(Guid licenseId, Guid wrongId, WpfCustomerProjection real, string aliasKey, CancellationToken ct) : Task<UsernameFixLinkResult>`, `UsernameFixLinkResult(IReadOnlyList<Guid> BoundShopperIds, IReadOnlyList<UnboundLink> UnboundLinks)`; kaydetmez. T'den taşınan bağ, veritabanında hâlâ `WpfCustomerId == wrongId` olandır (ayrılmışlar dahil); her biri `PhoneProves` ile R'ye karşı yeniden kanıtlanır, tutmayan beklemeye düşer ve ödemesi `UnbindPaymentsAsync` ile kesilir. Sonra R'nin anahtarıyla ve `aliasKey` ile bekleyen, ayrılmamış bağlar tutarsa bağlanır.
  - `AuditEvents.CustomerUsernameFix = "customer.username-fix"`, `CustomerUsernameAliasRemoved = "customer.username-alias-removed"`. Denetim hedefi `AuditTargets.Customer` + kiracı Id'si (`customer` hedefi her yerde kiracı hesabıdır); `Details` = `{ wrongId, realId, operatorId, submissions }` + düzeltme kaydının sayıları. `submissions` bir sayıdır (`int`: listeye giren gönderim sayısı); Id'ler kalıcı kaydın listesindedir (denetim 24 ayda budanır, kayıt budanmaz).
- **Sıra** (tek işlem, spec §10):
  1. Tekrar denetimi (kilitsiz): `(WrongCustomerId = T, RealCustomerId = R)` düzeltme kaydı varsa ya da `T.MergedIntoId == R` ise 200; `canonicalId` zincirin güncel ucu, `aliasId` T'nin takma adı (kaldırılmış da olsa), `requestId` istekteki. T başka hedefe kopyaysa 409 `already-merged-elsewhere` + `canonicalId`.
  2. Özne okunur; işlem açılır; kilit kümesi = T ∪ R ∪ `WrongPerson` ∪ `RealPerson` ∪ `Moving`. `AcquireCustomersAsync(..., 2 sn, ExclusiveMode)`, sonra `AcquireShipmentsAsync([T, R])`. İki kilidin de zaman aşımı → 409 `busy`.
  3. İzleyici temizlenir; özne `hold: true` ile yeniden okunur; 1. adım yinelenir (ikinci eş istek burada 200 alır). Küme değiştiyse ya da `wrongVersion`/`realVersion` tutmuyorsa `stale`. Ardından `ReasonsAsync` boş değilse `not-eligible` + `reasons`.
  4. Eksik seçim → 400 `invalid-request`.
  5. T ile R'nin telefonları saklanır. R'ye önce alanlar, sonra grup yazılır (Görev 6; VEYA'lanan kara liste gruba da yayılır). `ApplyMergeAsync(Exclude: ExcludedUnits, SaveCanonicalFirst: true)`: **ilk kayıt** R'dir; T'nin yazımları izleyicide bekler.
  6. Sırası kesindir: `ReproveAsync` (bağlar veritabanında hâlâ T'deyken) → takma ad, düzeltme kaydı ve liste eklenir (`MatchingAsync` + saklanan telefonlarla `Classify`; en yeni `Conflicting` → `ConflictSeenAt = SubmittedAt`, `ConflictSubmissionId`) → `LogCustomerEventAsync`: kendi `SaveChangesAsync`'i **ikinci kayıttır**, servis ayrıca kaydetmez → `ClearUnboundPaymentsAsync(UnboundLinks)` → commit → `BoundShopperIds` için `TryRederivePaymentsAsync`.
  7. `DbUpdateConcurrencyException` ve kilitlenme kurbanı (1205) → 409 `stale`; `CustomerUsernameAliasIndex.IsViolation` → 409 `not-eligible` + `["alias-exists"]`. Üçünde de hiçbir şey yazılmaz.
- Gövde denetimi: `into` GUID değil → 404 (önizlemeyle aynı, spec §6); `requestId` boş ya da sürümler 8 baytlık base64 değil → 400 `invalid-request`.

Dört dilim; her dilim kendi testleri, koşusu ve commit'iyle kapanır. SQL testlerinde **K1** = kanca düzeltmenin ilk kaydından (R) önce; **K2** = kanca ilk kayıtta kendini yeniden kurar ve ikinci kayıttan (T, denetim) önce koşar. "Bekler" = kanca rakip isteği arka planda başlatır, `AppLockWaiterProbe` onu kilitte görünce döner.

- [ ] **Step 1 (A: tekrar, kilitler, sürüm, birleştirme, uç): başarısız testleri yaz** — Run: `T(UsernameFixApplyTests)`. Expected: FAIL (404).

```csharp
// UsernameFixApplyTests
[Fact] public async Task Duzeltme_T_yi_kopya_yapar_form_verisi_R_ye_gecer() { /* T.MergedIntoId==R; T kişisel alanları boş, Username duruyor; R.Phone==T'ninki */ }
[Fact] public async Task Siparis_dosya_bakiye_baglar_R_de_siparis_Username_i_ayni_kalir() { }
[Fact] public async Task Ters_yon_uyarisi_uygulamayi_engellemez() { }
[Fact] public async Task Eksik_secim_bos_requestId_ve_bozuk_surum_400_invalid_request() { }
[Theory] /* iki kişinin telefonları ayrık | S3 (c2) */ public async Task Reddedilen_istek_409_not_eligible_reasons_phones_differ(string scenario) { }
[Fact] public async Task Ayni_istek_ikinci_kez_ayni_sonucu_doner_bakiye_iki_kez_eklenmez() { }
[Theory] /* T'nin R'ninkinden yeni damgalı grubu: formId | null */
public async Task R_T_nin_grup_birimiyle_kendi_Idsinden_yeniden_itilince_grubunda_kalir(string wrongGroup) { }              // Review Focus 2
// PanelUsernameFixControllerTests
[Fact] public async Task POST_anahtar_kapaliyken_404_ve_hicbir_sey_yazilmaz() { }
[Fact] public async Task POST_into_GUID_degilse_404() { }
[Fact] public async Task POST_farkli_lisansta_409_different_license() { }
// UsernameFixApplyRelationalTests (SQL)
[Fact] public async Task T_nin_ChangeSeqi_R_ninkinden_buyuk() { }
[Fact] public async Task Tasinan_siparis_ve_dosyalar_satis_akisina_R_Idsiyle_yeniden_girer() { }
[Fact] public async Task Bayat_surum_stale() { }
[Fact] public async Task Onizlemeden_sonra_silinen_ya_da_birlesen_R_stale_ve_yazim_yok() { }       // Review Focus 5
[Fact] public async Task Onizlemeden_sonra_degisen_uye_telefonu_not_eligible_phones_differ() { }
[Fact] public async Task Musteri_kilidi_dolunca_busy() { /* test T'yi Shared tutar → 2 sn sonra busy */ }
[Fact] public async Task Kargo_kilidi_dolunca_busy() { }
```

- [ ] **Step 2 (A): uygula ve koş** — 1–5. adımlar ve uç; ikinci kaydı bu dilimde servis yapar, C'de yerini denetim çağrısı alır. Envanter `new("POST", "api/panel/customers/{wrongId}/username-fixes", "PanelUsernameFixController.Apply", "customers")`, `:253` sayısı **122** (gerekçe metniyle). Run: `T(UsernameFix|PanelEndpointInventory|GroupIdWriteConvention|PersonScopeConvention|PanelControllerConvention)`, `S(UsernameFixApplyRelational)`. Expected: PASS.
- [ ] **Step 3 (A): commit** — `git commit -m "feat(panel): yanlış yazılmış adı gerçek hesaba birleştir"`
- [ ] **Step 4 (B: Shopper bağları): başarısız testleri yaz** — Run: `T(UsernameFixApplyTests)`. Expected: yeni ikisi FAIL.

```csharp
// UsernameFixApplyTests
[Fact] public async Task Tasinan_bag_R_yi_kanitlamazsa_beklemeye_duser_dekontu_kesilir() { }
[Theory] /* R'nin adıyla | eski yazımla */ public async Task Bekleyen_dogrulanmis_shopper_R_ye_baglanir_ve_odemesi_turetilir(string pendingAs) { }
// UsernameFixApplyRelationalTests (SQL)
[Fact] public async Task Kesilen_baga_arada_gelen_dekont_da_bosalir() { /* K2: Shopper T'ye bağlı yeni dekont ekler → commit'ten sonra WpfCustomerId null */ }
```

- [ ] **Step 5 (B): uygula ve koş** — `UsernameFixLinks`, `ClearUnboundPaymentsAsync` ve `TryRederivePaymentsAsync` 6. adımdaki yerlerinde. Run: `T(UsernameFixApplyTests)`, `S(UsernameFixApplyRelational)`. Expected: PASS.
- [ ] **Step 6 (B): commit** — `git commit -m "feat(müşteri): yazım düzeltmede Shopper bağlarını R'ye karşı yeniden kanıtla"`
- [ ] **Step 7 (C: takma ad, kayıt, liste, denetim): başarısız testleri yaz** — Run: `T(UsernameFixApplyTests)`. Expected: yeni ikisi FAIL.

```csharp
// UsernameFixApplyTests
[Fact] public async Task Takma_ad_kayit_liste_ve_denetim_ayni_istekte_yazilir() { /* yanıtta aliasId dolu, tekrarında aynı; denetim Details'ında tanıtıcı ve telefon yok; sahipte operatorId null, elemanda dolu */ }
[Fact] public async Task Gonderim_listesi_bos_T_ve_R_telefonlulari_alir_en_yeni_farkliyi_cakisma_isaretler() { /* iki farklı telefonlu form → ConflictSeenAt == yenisinin SubmittedAt'i */ }
// UsernameFixApplyRelationalTests (SQL)
[Fact] public async Task Ikinci_kayit_dusunce_hicbir_sey_yazilmaz() { /* K2 atar → 500; R, T, siparişler ilk hâlinde; takma ad, kayıt, liste, denetim yok */ }
```

- [ ] **Step 8 (C): uygula ve koş** — Run: `T(UsernameFix)`, `S(UsernameFixApplyRelational)`. Expected: PASS.
- [ ] **Step 9 (C): commit** — `git commit -m "feat(müşteri): yazım düzeltmede takma ad, kalıcı kayıt ve denetim"`
- [ ] **Step 10 (D: yarışlar ve hata eşlemesi): başarısız testleri yaz** — Run: `S(UsernameFixRace)`. Expected: en az `stale` ve `alias-exists` eşlemeleri FAIL (500).

```csharp
// UsernameFixRaceRelationalTests (SQL)
[Fact] public async Task Iki_es_POST_ikisi_de_200_tek_kayit() { /* K1: ikinci POST bekler → iki gövde aynı, bakiye bir kez */ }      // Review Focus 4
[Fact] public async Task Ayni_T_iki_farkli_hedef_oburu_already_merged_elsewhere() { /* K1: ikinci POST bekler */ }
[Fact] public async Task Arada_yazilan_takma_ad_not_eligible_alias_exists_500_degil() { /* K1: aynı anahtara etkin takma ad eklenir → hiçbir şey yazılmaz */ }
[Fact] public async Task R_yi_onceden_okuyan_itis_secilen_birimi_ezmez() { /* K1: R'yi güncelleyen itiş bekler → 200, R.FullName seçilen değer */ }
[Theory] /* taşınan üye | yalnız telefonu okunan üye */ public async Task Uyeyi_guncelleyen_itis_bekler_grubu_ezmez(string member) { /* K1 */ }
[Fact] public async Task T_nin_siparisine_yazan_orders_sync_ile_stale_yarim_yazim_yok() { /* K2: istek gönderilir, 200 */ }
[Fact] public async Task T_nin_dosyasina_yazan_shipments_sync_ile_stale() { /* K2 */ }
[Theory] /* attach-shipment → stale | cancel-unshipped → stale | iade kaydı → stale ya da VerifyAsync reddi */
public async Task Kisi_komutu_yarisinda_para_ve_siparis_kopyada_kalmaz(string command) { /* K2: komut T'nin kargo kilidinde bekler */ }
```

- [ ] **Step 11 (D): uygula ve koş** — 7. adımın eşlemeleri. Run: `T(UsernameFix)`, `S(UsernameFixApplyRelational|UsernameFixRace)`. Expected: PASS.
- [ ] **Step 12 (D): commit** — `git commit -m "feat(müşteri): yazım düzeltme yarışlarını stale ve alias-exists'e çevir"`

---

### Görev 8: Geç yazımlar — bakiye yeniden çözme ve süpürme

**Files:**
- Create: `LS/UF/UsernameFixSweepJob.cs`
- Modify: `LS/Controllers/Panel/PanelCustomerBalanceController.cs` (`ApplyTransactionAsync` `:659-722`), `LS/UF/UsernameFixService.cs` (commit sonrası), `LS/Program.cs` (`AddScoped<UsernameFixSweepJob>()`)
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixLateWritesRelationalTests.cs` (**SQL**), `UsernameFixSweepJobTests.cs`

**Interfaces:**
- Produces: `UsernameFixSweepJob.RunAsync(Guid licenseId, Guid wrongId, CancellationToken ct) : Task` — izleyiciyi temizler, T'nin güncel asıl kaydını zincirle çözer, kendi işleminde (InMemory'ye güvenli desen) `RepointReferencesAsync(licenseId, T, asıl)` ve kayıt; T kopya değilse hiçbir şey yapmaz. Servis commit'ten sonra bir kez hemen çağırır, `IBackgroundJobClient.Schedule<UsernameFixSweepJob>(…, TimeSpan.FromMinutes(5))` ile bir kez daha zamanlar. İkisinin hatası günlüğe yazılır, 200'ü bozmaz (`ShippingStepTrigger.cs:27-52` deseni).
- `ApplyTransactionAsync`: yeniden denemede izleyici temizlenir, asıl kayıt `CustomerIdResolver` ile yeniden çözülür, delta yeni asıl kayda uygulanır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Bakiye_satiri_varken_yarisan_Bakiye_Ekle_R_ye_yazilir() { /* yeniden çözme: R bakiyesi = T + R + ekleme */ }
[Fact] public async Task Bakiye_satiri_yokken_kopyaya_kalan_para_supurmeyle_R_ye_gecer() { }
[Fact] public async Task Supurme_iki_kez_kosunca_sonuc_degismez() { }
[Fact] public async Task Supurme_R_baska_kayda_birlesmisse_guncel_asil_kayda_tasir() { }
[Fact] public async Task Kopya_olmayan_Id_icin_supurme_hicbir_sey_yazmaz() { }
[Fact] public async Task Basarili_duzeltme_5_dakika_sonrasina_bir_is_zamanlar() { }
```

- [ ] **Step 2: Doğrula** — Run: `S(UsernameFixLateWrites|UsernameFixSweepJob)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `S(UsernameFixLateWrites|UsernameFixSweepJob|UsernameFixApply|CustomerBalanceConcurrency|PanelCustomerBalanceController)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "fix(bakiye): birleşmeyle yarışan yazım asıl kayda düşer; geç yazım süpürmesi"`

---

### Görev 9: İtişte takma ad yedeği, geriye dönük bağ ve `GroupId`

**Files:**
- Modify: `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs` (`:402-442`, `:511-518`, `:651`, `:694-729`, `:881-886`)
- Test (anahtar kapalı): `LT/Controllers/Licenses/WpfCustomersAliasPushTests.cs`, `WpfCustomersAliasPushRelationalTests.cs` (**SQL**)

**Interfaces:**
- Consumes: `UsernameAliasReader.FindActiveAsync`, `OfTargetsAsync([licenseId], …, includeRemoved: true)`, `UsernameFixPhone.Same`; Görev 5'in kilit kümesi (takma ad hedefi R `Modified` olduğu için kendiliğinden girer).
- Produces (davranış, spec §9 #1, #2 ve §11):
  - Anahtarda asıl kayıt yok + etkin takma ad + `Same(item.Phone, hit.TargetPhone)` → satır kopya yolundan R'ye katılır ve yönlendirme döner; değilse `AddCanonical`. Takma ad okuması parti başına tek sorgu, yalnız eşleşmeyen anahtarlarla.
  - `GroupId` ve damgası, alan birleştirmeden önce boşaltılır: (a) satır takma adla R'ye geldiyse, (b) satır kopya Id'siyle geldiyse **ve** kopyanın anahtarı asıl kaydın (kaldırılmış dahil) bir takma adıysa. Ölçüt anahtar eşitsizliği **değildir**: "@ ikizi" birleşmelerinde kopyanın anahtarı da asıldan farklıdır ve onların bugünkü davranışı değişmez.
  - Bekleyen bağ: anahtarda asıl kayıt varsa olağan eşleşme; yoksa etkin takma adın hedefi R (bu partide R itilmişse) ve yalnız `PhoneProves` ile.
    - *Görev 20 ile değişti:* R, anahtarda asıl kayıt olsa da (KVKK ile silinmiş ya da aynı partide itilmiş dahil) yedek adaydır. Bağın anahtarının canlı asıl kaydı bağı `PhoneProves` ile kanıtlıyorsa bağ R'ye kurulmaz (olağan eşleşmenin alanı, eşitlikte olağan aday kazanır); yoksa bağ yalnız R'ye karşı `PhoneProves` ile kurulur (spec §9 #2, S5 kural 5). İtiş yedeği (ilk madde) dar kalır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Telefonu_esit_yeni_satir_R_ye_kopya_olur_ve_yonlendirilir() { }
[Theory] /* telefon boş, telefon farklı, R'nin telefonu boş */ public async Task Kanitsiz_eski_yazim_yeni_asil_kayit_acar(string scenario) { }
[Fact] public async Task Kaldirdan_sonra_telefon_esit_olsa_da_yeni_asil_kayit() { }
[Fact] public async Task Kopya_Idsiyle_gelen_satir_takma_ada_bakmadan_R_ye_birlesir() { }
[Fact] public async Task R_S_ye_birlestiyse_satir_S_ye_gider() { /* S'nin telefonu eşitse; Review Focus 5 */ }
[Fact] public async Task Takma_ad_ve_T_itisinde_GroupId_yok_sayilir() { /* daha yeni damgalı null ve başka grup → R.GroupId değişmez; Phone birimi yine işlenir */ }
[Fact] public async Task At_ikizi_kopyasinin_GroupId_davranisi_degismez() { }
[Fact] public async Task Takma_adla_bekleyen_bag_yalniz_dogrulanmis_esit_telefonla_baglanir() { }
[Fact] public async Task Eski_yazimda_asil_kayit_varken_bekleyen_bag_ona_baglanir() { }
// SQL
[Theory] /* telefon R'ninkine eşit → R'ye kopya, yönlendirme | farklı → yeni asıl kayıt */
public async Task Kilitte_beklerken_T_kopya_olunca_itis_takma_ad_kuraliyla_yeniden_uygulanir(bool samePhone) { /* yeni Id + eski yazım; test T'yi Exclusive tutarken T'yi R'ye birleştirir, takma adı yazar, kilidi bırakır */ }
[Fact] public async Task Indekse_carpan_ekleme_taze_okumayla_o_asil_kayda_katilir() { /* telefonu farklı satır; kanca itişin ilk kaydından önce eski yazımla başka bir asıl kayıt açar → 200, ona kopya, R'ye değil */ }
```

- [ ] **Step 2: Doğrula** — Run: `T(WpfCustomersAliasPush)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(WpfCustomersAliasPush|LicensesWpfCustomersSyncController)`, `S(WpfCustomersAliasPushRelational|CustomerIdentityMergeJobAtTwins|CustomerSyncLockRelational|WpfCustomerSyncRetry|WpfCustomerProjectionPurgeConcurrency|WpfCustomerProjectionConcurrencyHandling|PaymentSubmitConcurrency|ShopperIdentityTakeover)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(senkron): telefonu tutan eski yazım gerçek hesaba katılır, grup numarası yok sayılır"`

---

### Görev 10: Shopper kaydı, katılması ve OTP sonrası bağ

**Files:**
- Modify: `LS/Controllers/Shopper/ShopperAuthController.cs` (`:253-310` kayıt, `:772-796` `ResolvePendingLinksAsync`), `LS/Controllers/Shopper/ShopperBroadcastersController.cs` (`:107-175` `Join`)
- Test: `LT/Controllers/Shopper/ShopperUsernameAliasTests.cs` (anahtar kapalı); mevcut `ShopperAuthRegisterTests`, `ShopperBroadcastersJoinTests`, `ShopperIdentityTakeoverTests` yeşil

**Interfaces:**
- Consumes: `UsernameAliasReader.FindActiveAsync` (Görev 1), `WpfCustomerLinkMatcher.FindProven`.
- Produces (davranış, spec §9 #3–5): `candidates.Count == 0` ise etkin takma adın hedefi R aday listesine eklenir; `FindProven` karar verir. R aday olduğu için geçici satır açılmaz ve kanıt yoksa bağ beklemede kalır (bugünkü "aday var, kanıt yok" kuralı). OTP yolu silinmiş R'yi aday almaz. Üç yolda da anahtarda asıl kayıt varsa takma ada hiç bakılmaz.
  - *Görev 20 ile değişti:* üç yolda da (parola sıfırlaması dahil) takma ad her zaman sorulur; hedefi R olağan adayların ardına eklenir (listede yoksa), anahtarda asıl kayıt (KVKK ile silinmiş dahil) olsa da. `FindProven` ilk kanıtlananı döndüğü için eşitlikte olağan aday kazanır. Geçici satır koşulu olağan aday sayısından (yedek eklenmeden önce) ve takma ad isabetinden okunur; OTP yolu silinmiş R'yi yine aday almaz (spec §9 #3–5, S5 kural 5).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Eski_yazimla_kayit_gecici_satir_acmaz_bag_beklemede_kalir() { /* CreatedByShopper satır sayısı 0, link.WpfCustomerId null */ }
[Fact] public async Task OTP_sonrasi_telefon_R_yi_kanitlarsa_bag_R_ye_kurulur_siparisler_gorunur() { /* GET siparişlerim → R'nin siparişi */ }
[Fact] public async Task OTP_sonrasi_telefon_farkliysa_beklemede_kalir() { }
[Fact] public async Task Dogrulanmis_shopper_eski_yazimla_katilinca_R_ye_baglanir() { }
[Fact] public async Task Eski_yazimda_asil_kayit_varken_olagan_eslesme_kosar() { /* R telefonu tutsa da bağ öbür kayda ya da beklemeye */ }
// Görev 20 ile değişti: öbür kayıt bağı kanıtlamazsa takma ad yedeği R'yi dener; R'yi kanıtlayan bağ beklemeye değil R'ye kurulur.
[Fact] public async Task Kaldirdan_sonra_eski_yazimla_kayit_bugunku_gibi_gecici_satir_acar() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(ShopperUsernameAlias)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(ShopperUsernameAlias|ShopperAuth|ShopperBroadcasters|ShopperIdentityTakeover)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(shopper): eski yazım telefon kanıtıyla gerçek hesaba bağlanır"`

---

### Görev 11: Form akışı yeniden yazımı ve alınışta liste ya da çakışma

**Files:**
- Modify: `LS/UF/UsernameFixForms.cs`, `LS/Controllers/IntakeFormController.cs` (`:91-101`), `LS/Services/IntakeForm/IntakeFormService.cs` (`SaveSubmissionAsync` `:159`)
- Test (anahtar kapalı): `LT/Services/CustomerSync/UsernameFix/UsernameFixFormsTests.cs`, `UsernameFixFormsRelationalTests.cs` (**SQL**), `LT/Controllers/IntakeFormControllerTests.cs`

**Interfaces:**
- Consumes: Görev 1 tabloları, Görev 4 `UsernameFixForms.FieldOf`.
- Produces:
  - `FormNameRewrite(string Platform, string WrongIdentityKey, string RealUsername)`.
  - `UsernameFixForms.RewritesAsync(IReadOnlyCollection<Guid> submissionIds, CancellationToken ct) : Task<ILookup<Guid, FormNameRewrite>>` — `CustomerUsernameFixSubmissions` → `CustomerUsernameFixRecords`; anahtar `WrongCustomerId` satırından, ad `RealCustomerId`'nin güncel asıl kaydından. Takma ad satırına bakmaz (Kaldır'dan bağımsız), telefon karşılaştırmaz, R silinmişse de çalışır (`Username` kalır).
  - `FormNames(string Username, string? YouTubeUsername, string? InstagramUsername, string? FacebookUsername, string? TikTokUsername, string? YouTubeChannelId)`.
  - `static UsernameFixForms.NamesOf(IntakeFormSubmission submission, IEnumerable<FormNameRewrite> rewrites) : FormNames` — yalnız `FieldOf` anahtarı `WrongIdentityKey`'e eşit platform alanı değişir; eski `Username` aynı anahtarı taşıyorsa o da; tutmayan yeniden yazımda gönderimin kendi adları. YouTube: R kanal kimlikliyse (`UC` + 22 karakter) `YouTubeChannelId = RealUsername`, `YouTubeUsername = null`; değilse `YouTubeChannelId = null`, `YouTubeUsername = RealUsername`. Varlık değişmez; denetleyici `SubmissionBody`'nin altı ad alanını bundan kurar.
  - `UsernameFixForms.OnSubmissionAsync(IntakeFormSubmission submission, Guid tenantCustomerId, CancellationToken ct) : Task` — `SaveSubmissionAsync`'in `SaveChangesAsync`'inden önce, aynı kayıtta. Kiracının her lisansı için `FindActiveAsync` bir kez; platform alanı eşleşen her takma ad için: telefon R'ninkine eşit → düzeltme kaydının (`WrongCustomerId = SourceCustomerId`) listesine satır; dolu ve farklı (R'ninki boşsa da farklı) → `ConflictSeenAt = SubmittedAt`, `ConflictSubmissionId`; boş → hiçbiri.
  - `SaveSubmissionAsync` formun yapılandırmasını (`CustomerId`) artık her gönderimde okur; bugün yalnız `if (smsConsent)` içinde okuyor. Yapılandırma yoksa takma ad adımı atlanır; SMS kolunun istisnası değişmez.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Listedeki_form_akista_R_nin_adiyla_doner_kayitli_satir_degismez() { }
[Fact] public async Task Iki_platformlu_formda_yalniz_yanlis_alan_degisir() { /* instagram T, tiktok "@baska" → tiktok aynı; Username tiktok'unkiyse aynı */ }  // Review Focus 3
[Theory] /* R kanal kimlikli, R @handle'lı */ public void YouTube_alani_R_nin_kimligine_gore_yazilir(string realKind) { }          // Review Focus 3
[Fact] public async Task R_nin_telefonuyla_gelen_yeni_form_listeye_girer_R_nin_telefonu_degisse_de_yazilir() { /* smsConsent: false */ }
[Fact] public async Task Farkli_telefonlu_form_yazilmaz_takma_ada_zaman_ve_Id_islenir() { /* kişisel veri kolonu yok; ayrı müşteri akışta T'nin yazımıyla */ }
[Fact] public async Task Bos_telefonlu_form_ne_listeye_ne_isarete_girer() { }
[Fact] public async Task Kaldirdan_sonra_listedeki_form_yazilir_yeni_form_yazilmaz_ve_isaretlenmez() { }
[Fact] public async Task R_silindikten_sonra_listedeki_form_R_nin_adiyla_doner() { }
[Fact] public async Task R_S_ye_birlesince_form_S_nin_adiyla_doner() { }                       // Review Focus 5
[Fact] public async Task Akis_okumasi_hicbir_sey_yazmaz() { /* ConflictSeenAt null kalır, kayıt sayıları aynı */ }
// SQL
[Fact] public async Task Akis_ve_alinis_sorgulari_SQLe_cevrilir_sayfa_basina_sabit_sorgu() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFixForms)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(UsernameFixForms|IntakeForm|IysConsentWiring)`, `S(UsernameFixFormsRelational)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(form): düzeltilmiş yazımın formları gerçek adla iner, başka telefon işaretlenir"`

---

### Görev 12: KVKK 3b kanıtı ve anahtar onarımı

**Files:**
- Modify: `LS/Services/Shoppers/ShopperPurgeService.cs` (`:422`, `:519-536`), `LS/Services/CustomerSync/IdentityKeyRepairJob.cs` (`:148-177`)
- Test: `LT/Services/Shoppers/ShopperPurgeUsernameAliasTests.cs`, `LT/Services/CustomerSync/IdentityKeyRepairJobTests.cs` (**SQL**)

**Interfaces:**
- Consumes: Görev 1 tabloları, `BankTextNormalizer.UsernameKey`.
- Produces:
  - 3b: silinen R'ye (kopya zinciriyle) çözülen her düzeltme kaydı için ek işaret `username={UsernameKey(T.Username)}`, yalnız `PaymentMatch.CreatedAt < kayıt.At` olan eşleşmelerde. **Alan `CreatedAt`'tir** (spec §20'nin sorusu): yeniden değerlendirilen eski havale yeni işareti R'nin adıyla yazar, onu bugünkü arama bulur. T ile R'nin `UsernameKey`'i eşitse (yalnız `_`/`.` farkı, en sık durum; anahtar bu karakterleri atar) ek arama yapılmaz, bugünkü arama zaten kapsar.
  - **Aynı anahtar başka kişideyse ek koşul:** lisansta silme kümesi dışında o `UsernameKey`'i taşıyan bir kayıt varsa (asıl, kopya ya da silinmiş; `IgnoreQueryFilters`; kolonu yok, `Username`'den bellekte hesaplanır) satırın `UpdatedAt`'i de `kayıt.At`'ten önce olmalı. Neden: `CreatedAt` bir kez yazılır, ama kararsız eski satır düzeltmeden sonra yeniden hesaplanıp o kişinin işaretini alabilir ve her hesap `UpdatedAt`'i ilerletir (`PaymentMatcher.cs:316-323`, `:505-511`). Bu olmadan R'nin silinmesi başkasının kanıtını ve hareket metnini geri dönüşsüz boşaltırdı (S5 kural 6). Koşul yalnız ek işaretedir; önerilen ya da karar verilen müşterisi silinen satır bugünkü gibi bulunur.
  - Geçici kopya sınırının `own` kümesi (`:929-952`) **değişmez**: bağlantının yazdığı adı zaten içerir ve `CreatedByShopper` T düzeltilemez. Test bunu sabitler.
  - `IdentityKeyRepairJob`: aynı geçişte takma adların `IdentityKey`'i `IdentityKeyOf(Username)` ile karşılaştırılır, farklıysa CAS ile yazılır; takma ad indeksine çarpan satır (`CustomerUsernameAliasIndex.IsViolation(SqlException)`) atlanır, `CollidedLicenses`'a **eklenmez** (birleştirme işi takma adı çözmez). Onarılan ve atlanan takma adlar kendi sayaçlarıyla günlüğe yazılır; `RunAsync`'in dönüşüne (`Fixed`) girmez.
  - İki sınıfın kurucusu değişmez: `ShopperPurgeService` ve `IdentityKeyRepairJob` elle de kuruluyor (`LS/Tools/MergeCustomerIdentities.cs:99`, testler); tablolar `_db`'den okunur.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Duzeltmeden_onceki_eslesme_T_nin_isaretiyle_bosaltilir() { /* UsernameKey'leri farklı çift: "ornekhesap" ↔ "ornekhesap1"; önerisiz "conflict:username=ornekhesap,iban-memory" satırı, onu yalnız işaret bulur */ }
[Fact] public async Task Duzeltmeden_sonraki_ayni_isaretli_eslesme_kalir() { }
[Theory] /* öneri T2 | önerisiz conflict satırı */
public async Task Yeniden_hesaplanip_T2_nin_isaretini_alan_eski_satir_kalir(string kind) { /* düzeltme → eski yazımla T2 açılır → eski havale yeniden değerlendirilir → R silinir: kanıt ve hareket metni durur */ }
[Fact] public async Task Baska_sahip_yokken_duzeltmeden_sonra_guncellenen_eski_satir_bosaltilir() { }
[Fact] public async Task Kaldirdan_sonra_da_kanit_kapsanir() { }
[Fact] public async Task Silmeden_sonra_takma_ad_kayit_ve_liste_durur() { }
[Fact] public async Task Baska_shopperin_gecici_kopyasi_kumeye_girmez() { }
// IdentityKeyRepairJobTests (SQL)
[Fact] public async Task Bozuk_takma_ad_anahtari_onarilir_T_nin_anahtari_ve_adi_degismez() { /* RunAsync dönüşü takma adı saymaz */ }
[Fact] public async Task Takma_ad_cakismasi_atlanir_birlestirme_kosmaz() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(ShopperPurgeUsernameAlias)`, `S(IdentityKeyRepairJob)`. Expected: yeni testler FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(ShopperPurge)`, `S(IdentityKeyRepairJob|ShopperPurgeServiceConcurrency)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(kvkk): silme eski yazımın düzeltme öncesi kanıtını kapsar; anahtar onarımı takma adı da düzeltir"`

---

### Görev 13: Kart alanı `usernameFix` ve Kaldır ucu

**Files:**
- Modify: `LS/Controllers/Panel/PanelCustomersController.cs` (`CustomerSummaryDto`'nun sonuna alan; `Get`'in iki `Ok(...)`'u; `MemberNames`'e `CreatedByShopper`), `LS/Controllers/Panel/PanelUsernameFixController.cs`, `LS/UF/UsernameFixModels.cs`, `LS/UF/UsernameFixService.cs`, `LT/Auth/PanelEndpointInventoryTests.cs`, `LT/Controllers/Panel/PanelCustomerAccessTests.cs` (**SQL**; `CardFields` `:30-35` kartın alanlarını birebir sayar, sonuna `"usernameFix"`)
- Test: `LT/Controllers/Panel/PanelCustomerUsernameFixCardTests.cs`, `PanelUsernameFixControllerTests.cs`

**Interfaces:**
- Consumes: `UsernameAliasReader.OfTargetsAsync([licenseId], …, includeRemoved: false)` (Görev 1), `CustomerUsernameFixOptions`, `AuditEvents.CustomerUsernameAliasRemoved` ve `UsernameFixActor` (Görev 7).
- Produces:
  - `UsernameFixCardDto(bool FixEnabled, IReadOnlyList<string> WrongCandidateIds, IReadOnlyList<UsernameAliasDto> Aliases)`, `UsernameAliasDto(Guid AliasId, string Platform, string Handle, DateTimeOffset CreatedAt, DateTimeOffset? ConflictSeenAt, string TargetCustomerId, string? TargetHandle)`; kartta `UsernameFixCardDto? UsernameFix = null`. Yalnız anahtar kapalı **ve** etkin takma ad yokken null. **Spec §15'e ek:** son iki alan takma adın güncel hedefidir; gruplu kartın başlığı temsil satırını gösterir, Kaldır onayı ise bağlı olduğu hesabı söylemelidir. `TargetHandle` kullanıcı adı boş hedefte `null` olur (`CustomerIdentity.HandleOrPurged`); hedef KVKK ile silinmişse `TargetHandle` da `Handle` (eski yazım) da `CustomerIdentity.PurgedText` gelir (23.12, uygulamadan: silinmiş kişinin adının hiçbir biçimi karta taşınmaz).
  - `WrongCandidateIds`: kişinin canlı, asıl, `CreatedByShopper` olmayan üyeleri ("N" hex); anahtar kapalıyken boş. Kişi üyeleri zaten okunuyor; tek ek sorgu takma adlardır.
  - `UsernameFixService.RemoveAliasAsync(UsernameFixActor actor, string customerId, Guid aliasId, CancellationToken ct) : Task<UsernameAliasRemoval>` (`Removed` → 204, `NotFound` → 404, `Busy` → 409 `busy`: yazımın anahtar kilidi doldu; bütün dal düzeltmesi W7A). Bütün iş buradadır; denetleyici yalnız çağırır (takma ad tablosunu yalnız `UF/` okur, Görev 1 kural testi).
  - `DELETE {customerId}/username-aliases/{aliasId}` → 204: `RemovedAt`, `RemovedByOperatorId`, denetim satırı aynı kayıtta. Kaldırılmışsa yine 204, ikinci denetim satırı yok. Takma adın güncel hedefi rotadaki kişinin üyesi değilse, başka kiracıysa 404. Anahtardan bağımsız. `{customerId}` kopya ya da grup üyesi olabilir.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Anahtar_acik_kartta_adaylar_ve_takma_ad_doner() { /* silinmiş ve CreatedByShopper üye adaylarda yok */ }
[Fact] public async Task Anahtar_kapali_takma_ad_varken_fixEnabled_false_adaylar_bos_aliases_dolu() { /* conflictSeenAt dahil */ }
[Fact] public async Task Anahtar_kapali_ve_takma_ad_yokken_alan_null() { }
[Fact] public async Task Siparissiz_kartta_da_alan_gelir() { /* Get'in ikinci Ok dalı */ }
[Fact] public async Task Gruplu_kartta_temsil_baska_uyeyken_takma_ad_R_yi_gosterir() { /* targetCustomerId ve targetHandle R'nin; kart başlığı X'in */ }
[Fact] public async Task R_S_ye_birlesince_takma_ad_S_nin_kartinda_ve_Kaldir_calisir() { }     // Review Focus 5
[Fact] public async Task Kaldir_204_tekrar_204_tek_denetim_satiri() { /* Details'ta tanıtıcı yok */ }
[Fact] public async Task Kaldir_baska_kisinin_takma_adinda_404() { }
[Fact] public async Task Kaldir_anahtar_kapaliyken_calisir_kutusuz_elemana_403() { }
[Fact] public async Task Kaldirdan_sonra_birlesme_yerinde_ayni_duzeltme_yeniden_yapilabilir() { /* alias-exists artık yok: yeni bir T aynı yazımla uygun */ }
```

- [ ] **Step 2: Doğrula** — Run: `T(PanelCustomerUsernameFixCard|PanelUsernameFixController)`. Expected: FAIL.
- [ ] **Step 3: Uygula** — envanter `new("DELETE", "api/panel/customers/{customerId}/username-aliases/{aliasId}", "PanelUsernameFixController.RemoveAlias", "customers")`, `:253` sayısı **123** (gerekçe metniyle).
- [ ] **Step 4: Koş** — Run: `T(PanelCustomerUsernameFixCard|PanelUsernameFixController|PanelCustomersController|PanelEndpointInventory|PersonScopeConvention|UsernameAliasConvention)`, `S(PanelCustomerAccess|PanelCustomersControllerRelational)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel): kartta eski yazım bilgisi ve Kaldır ucu"`

---

### Görev 14: Kimlik kuralı — liste, kart, genel arama

**Files:**
- Create: `LS/UF/UsernameIdentityRule.cs`
- Modify: `LS/Controllers/Panel/PanelCustomersController.cs` (`:407-447` liste, `:607-616` ve `:726` kart), `LS/Controllers/Panel/PanelSearchController.cs` (`:105-122` müşteri isabetleri), `LS/Program.cs` (`AddScoped<UsernameIdentityRule>()`)
- Test (anahtar kapalı): `LT/Controllers/Panel/PanelUsernameIdentityTests.cs`, `PanelUsernameIdentityRelationalTests.cs` (**SQL**)

**Interfaces:**
- Consumes: `UsernameAliasReader.OfTargetsAsync(licenseIds, …, includeRemoved: true)`, `PanelCustomersController.ResolveDisplayName`.
- Produces: `UsernameIdentityRule(LicenseDbContext db, UsernameAliasReader aliases)`; `LoadAsync(IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<string> customerKeys, CancellationToken ct) : Task<UsernameIdentityMap>`; `UsernameIdentityMap.Resolve(string customerKey, string platform, string username, string? displayName) : (string Platform, string Username, string? DisplayName)`. (platform, `IdentityKeyOf(username)`) kişinin asıl kaydına hedeflenen bir takma ada eşitse asıl kaydın platformu, `Username`'i ve `ResolveDisplayName(FullName, DisplayName)` adı döner (liste, kart ve aramada aynı ad). Asıl kayıt KVKK ile silinmişse (hedefin platformu, `CustomerIdentity.PurgedText`, null) döner; ne saklı kullanıcı adı ne siparişteki eski yazım taşınır. Eşleşme yoksa verilen değerler aynen döner. Sayfa başına tek takma ad sorgusu (kiracının bütün lisansları birlikte); hiç takma ad yoksa projeksiyon okunmaz. Genel aramada yalnız müşteri isabetleri; sipariş isabeti tarihî adını korur.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Theory] /* liste, kart, genel arama */ public async Task T_nin_daha_yeni_siparisi_R_nin_kimligini_degistirmez(string screen) { /* Username "ornek_hesap", handle "@ornek_hesap", görünen ad R'nin FullName'i; siparişteki adlar farklı */ }
[Fact] public async Task Kaldirilmis_takma_adda_da_kural_surer() { }
[Fact] public async Task Takma_adi_olmayan_kiside_en_yeni_siparisin_adi_gorunur() { }
[Fact] public async Task Eski_yazimli_baska_musteri_kendi_adiyla_gorunur() { }
// SQL
[Fact] public async Task Iki_lisansli_kiracida_liste_sayfasi_takma_adi_tek_sorguda_okur() { /* ReadQueryHook sayımı */ }
```

- [ ] **Step 2: Doğrula** — Run: `T(PanelUsernameIdentityTests)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(PanelUsernameIdentityTests|PanelCustomersController|PanelSearchController)`, `S(PanelUsernameIdentityRelational|PanelCustomersControllerRelational|PanelCustomerAccess)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "fix(panel): taşınan sipariş müşterinin görünen adını belirlemez"`

---

### Görev 15: Aday arama ucu

**Files:**
- Create: `LS/UF/UsernameFixCandidateReader.cs`
- Modify: `LS/Controllers/Panel/PanelUsernameFixController.cs`, `LS/UF/UsernameFixModels.cs`, `LS/Program.cs` (`AddScoped<UsernameFixCandidateReader>()`), `LT/Auth/PanelEndpointInventoryTests.cs`
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixCandidateTests.cs`, `UsernameFixCandidateRelationalTests.cs` (**SQL**)

**Interfaces:**
- Consumes: Görev 4 `UsernameFixSubjectReader.ReadWrongAsync`, `PiiMasker.PhoneLast2`.
- Produces: `UsernameFixCandidateReader(LicenseDbContext db, UsernameFixSubjectReader subjects)`; `SearchAsync(Guid tenantCustomerId, Guid wrongId, string? q, CancellationToken ct) : Task<UsernameFixCandidatesDto?>` (null → 404). `GET {wrongId}/username-fix/candidates?q=` → `{ items: [{ customerId, platform, handle, displayName, orderCount, lastOrderAt, phoneMasked, sameGroup }] }`. `q` kırpılır, baştaki `@` atılır; boşsa yalnız T'nin aynı platformdaki grup üyeleri; 1 karakterse boş liste; en çok 20. Eşleşme: Username, DisplayName, FullName **düz metin içerir** (`string.Contains`; joker yorumlanmaz) ya da `Services/Auth/PhoneNormalizer.TryNormalize` sonucu `Phone`'a tam eşit (`ReturnQueries.cs:98-105` deseni). Kapsam: aynı lisans ve platform, asıl, silinmemiş, `CreatedByShopper` değil, T değil. Sıra: `sameGroup` önce, sonra son sipariş yeniden eskiye, sonra Id. Sayılar asıl kayıt + kopyaları üzerinden. T kopya ya da silinmişse boş liste.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Theory] /* başka lisans, başka platform, kopya, silinmiş, CreatedByShopper, T'nin kendisi */ public async Task Kapsam_disi_satir_donmez(string kind) { }
[Fact] public async Task Bos_arama_yalniz_grup_uyelerini_doner() { }
[Fact] public async Task Telefon_her_yazimda_tam_eslesir_ve_son_iki_hane_gorunur() { }
[Fact] public async Task Siparis_sayisi_kopyalarin_siparislerini_icerir() { }
[Fact] public async Task Anahtar_kapaliyken_404_kutusuz_elemana_403_kutuluya_200_ve_no_store() { }
// SQL — Review Focus 1
[Theory] /* "ornek_h" → yalnız ornek_hesap; "ornek.h" → yalnız ornek.hesap2; "%" → boş; "@ornek_h" = "ornek_h"; "ORNEK_H" = "ornek_h"; "İlik" "ilik"i bulur */
public async Task Ozel_karakter_joker_degildir_harf_farki_onemsizdir(string q, string[] expected) { }
[Fact] public async Task Yirmi_sonuc_siniri_ve_sira() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFixCandidateTests)`. Expected: FAIL.
- [ ] **Step 3: Uygula** — Türkçe `İ` için ada ek olarak `IdentityKey` üzerinde `IdentityKeyOf(q)` içerir koşulu. Envanter `new("GET", "api/panel/customers/{wrongId}/username-fix/candidates", "PanelUsernameFixController.Candidates", "customers")`, `:253` sayısı **124** (gerekçe metniyle).
- [ ] **Step 4: Koş** — Run: `T(UsernameFixCandidate|PanelEndpointInventory|PersonScopeConvention)`, `S(UsernameFixCandidateRelational)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel): gerçek hesap araması"`

---

### Görev 16: Panel — ağaç, "eski yazım" satırı, uyarı ve Kaldır

**Files** (panel):
- Create: `src/components/customer/UsernameAliasRows.tsx`, `src/api/usernameFix.ts`
- Modify: `src/api/queries.ts` (`CustomerSummary`'nin sonuna alan), `src/api/offBroadcastSales.ts` (`customerPath` `:220` dışa açılır), `src/screens/CustomerDetailScreen.tsx` (`label.secondary` satırının altı)
- Test: `src/components/customer/UsernameAliasRows.test.tsx`, `src/screens/CustomerDetailScreen.test.tsx`

**Interfaces:**
- Consumes: Görev 13'ün kart alanı ve `DELETE` ucu; `customerPath`, `assertSectionOpen`, `problemMessage`, `accountText`, `pushBackHandler`.
- Produces:
  - `UsernameAlias = { aliasId: string; platform: string; handle: string; createdAt: string; conflictSeenAt: string | null; targetCustomerId: string; targetHandle: string | null }`, `UsernameFixCard = { fixEnabled: boolean; wrongCandidateIds: string[]; aliases: UsernameAlias[] }`, `CustomerSummary.usernameFix?: UsernameFixCard | null`. Biçimi bozuk alan `null` sayılır, kart yine açılır.
  - `deleteUsernameAlias(customerId: string, aliasId: string): Promise<void>`.
  - `<UsernameAliasRows customerId aliases />`; `aliases` doluysa `fixEnabled`'dan bağımsız çizilir. Kaldır onayındaki hesap satırın `targetHandle`'ıdır, kart başlığı değil.
- Metinler birebir: `eski yazım: @ornekhesap`, düğme `Kaldır`; uyarı `Eski yazımla (@ornekhesap) başka biri kayıt oldu · 23.12.2026`; onay `Bundan sonra eski yazımla gelen yeni kayıtlar @ornek_hesap hesabına bağlanmaz. Bu hesaba daha önce bağlanmış eski yazımlı formlar bu hesapta kalır.`, düğmeler `Vazgeç`, `Kaldır`.

- [ ] **Step 1: Ağacı denetle** — `<PANEL>` 22.12'de açıldı. Beklenen: `git -C <ağaç> status --short` boş (`package-lock.json` da değişmemiş), dal `fix/yazim-hatasi-duzelt`, `git -C <ağaç> rev-parse HEAD fix/birlesik-musteri-grup` iki eş sha, kökte `node_modules` var. Tutmayan bir şey varsa ağacı ya da dalı silme, dur ve söyle. Yalnız ağaç hiç yoksa: `git -C <panel deposu> worktree add <ağaç> -b fix/yazim-hatasi-duzelt fix/birlesik-musteri-grup`, sonra ağacın kökünde `npm ci`.
- [ ] **Step 2: Başarısız testleri yaz**

```tsx
it("fixEnabled false iken de eski yazım satırı ve Kaldır çizilir")
it("çakışma uyarısı yalnız conflictSeenAt doluyken, birebir metinle")
it("Kaldır onayı iki cümleyi içerir, varsayılan odak Vazgeç'tedir")
it("gruplu kartta temsil başka üyeyken onay metni takma adın kendi hedefini söyler") // başlık @ornek_x, metin @ornek_hesap
it("Kaldır 204'te kartı yeniler; hata metni pencerede kalır")
it("usernameFix alanı yoksa ya da null ise hiçbir şey çizilmez")
it("customers izni kapanınca DELETE gitmez")
```

- [ ] **Step 3: Doğrula** — Run: `npx vitest run src/components/customer/UsernameAliasRows.test.tsx`. Expected: FAIL.
- [ ] **Step 4: Uygula**
- [ ] **Step 5: Koş** — Run: `npm run typecheck && npx vitest run src/components/customer/UsernameAliasRows.test.tsx src/screens/CustomerDetailScreen.test.tsx`. Expected: PASS.
- [ ] **Step 6: Commit** — `git commit -m "feat(müşteri): kartta eski yazım satırı, uyarı ve Kaldır"`

---

### Görev 17: Panel — giriş, hesap araması ve önizleme

**Files** (panel):
- Create: `src/components/customer/UsernameFixSheet.tsx`, `src/components/customer/UsernameFixPreview.tsx`
- Modify: `src/api/usernameFix.ts`, `src/screens/CustomerDetailScreen.tsx` ("Bağlı hesaplar" listesi `:69-82`; kartın en altı)
- Test: `src/api/usernameFix.test.ts`, `src/components/customer/UsernameFixSheet.test.tsx`, `src/components/customer/UsernameFixPreview.test.tsx`, `src/screens/CustomerDetailScreen.test.tsx`

**Interfaces:**
- Consumes: Görev 4 ve 15'in yanıtları; `rejectUnexpectedView`, `useDebounced`, `formatTl`, sayfa düzeni `CancelOrdersSheet.tsx:414-428`.
- Produces:
  - `useUsernameFixCandidates(wrongId: string, q: string)` — anahtar `["username-fix-candidates", generation, revision, wrongId, q]`; `q` boş ya da ≥ 2 karakter.
  - `useUsernameFixPreview(wrongId: string, realId: string | null)` — anahtar `["username-fix-preview", generation, revision, wrongId, realId]`, `staleTime: 0`.
  - Tipler `UsernameFixPreviewData` ve sütun nesnesi `UsernameFixSide`: Görev 4'ün `UsernameFixPreviewDto` ve `UsernameFixSideDto`'su alan alan (`UsernameFixPreview` yalnız bileşenin adıdır). Biçim uymazsa `rejectUnexpectedView`.
  - `usernameFixReasonText(code: string, aliasOwner?: string | null): string` — spec §6 tablosunun metinleri; bilinmeyen kod "Bu düzeltme yapılamıyor. Müşteri kartını yenileyip tekrar dene."; `alias-exists` hesap bilinmiyorsa "Bu yazım zaten başka bir hesaba bağlı. Önce o hesabın kartından eski yazımı Kaldır, sonra tekrar dene.".
  - `<UsernameFixSheet wrong={{ customerId, platform, handle }} onClose />`, adımlar `search → preview → choices → confirm` (son ikisi Görev 18).
- Girişler yalnız `fixEnabled`, hesap `wrongCandidateIds` içinde ve `can(access, "customers")` iken: tek hesaplı kartta en altta düz metin bağlantı "Yanlış yazılmış adı düzelt"; gruplu kartta hesabın yanında "Yanlış yazım mı?".
- Önizleme metinleri spec §15 Adım 2 ve §6'dan birebir: yön uyarısı (kırmızı), sohbet notu (sarı), "Taşınacaklar: …" (yalnız sıfırdan büyükler; "4 sipariş, 1 kargo dosyası, 1 bakiye (120,00 ₺), 2 bakiye hareketi, 1 uygulama bağı"), açık dosya cümlesi yalnız iki tarafın da açık dosyası varsa ve sayı `openShipmentFilesAfter`'dan, "@ornek_yt hesabı da bu kişiye katılır.", "Düzeltmeden sonra ana hesap: @ornek_hesap" (`representativeAfter.handle`), kaybolacak not, `otherPhoneForms` cümlesi. Ret varsa kırmızı kutuda nedenler ve yalnız [Kapat].
- Önizleme isteği hata dönerse yalnız metin ve [Kapat]: 409 `different-license` → "Hesaplar farklı lisanslarda."; 409 `already-merged-elsewhere` → `canonicalId` seçilen hesapsa "Bu düzeltme zaten yapılmış." ve o kartı açan "Müşteri kartını aç" düğmesi, değilse "Bu hesap zaten başka bir hesaba birleştirilmiş."; 404 → "Hesap bulunamadı. Müşteri kartını yenileyip tekrar dene.".

- [ ] **Step 1: Başarısız testleri yaz**

```tsx
// CustomerDetailScreen
it("bağlantı yalnız fixEnabled + wrongCandidateIds + customers izniyle görünür") // üç koşulun her biri tek tek kapatılır
it("gruplu kartta yalnız uygun hesabın yanında Yanlış yazım mı? çıkar ve o hesap T olur")
// UsernameFixSheet
it("açılışta grup üyeleri üstte listelenir, arama 2 karakterden önce istek atmaz")
it("satırda tanıtıcı, ad, sipariş sayısı, son tarih ve maskeli telefon ya da 'tel yok' yazar")
// UsernameFixPreview
it("iki sütunda hesap başına sipariş (canlı / toplam), dosya (toplam / açık) ve etiket sayısı görünür, boş alan —")
it("yön uyarısı kırmızı kutuda iki sayıyla çıkar ve ilerleme düğmesi etkin kalır")
it("sohbet notu ve iki açık dosya cümlesi birebir")
it("tek taraf açık dosyalıysa dosya cümlesi yok")
it.each(["R", "gruptaki üçüncü hesap"])("ana hesap satırı representativeAfter'ın tanıtıcısını yazar: %s")
it.each(["different-license", "already-merged-elsewhere: başka hesap", "404"])("önizleme %s dönünce yalnız metni ve Kapat çizilir")
it("düzeltme aynı hesaba zaten yapılmışsa o hesabın kartını açan düğme çizilir")
it.each([...onbirKod])("ret %s Türkçe metniyle, yalnız Kapat düğmesiyle çizilir")
it("biçimi uymayan yanıtta önizleme ve ilerleme düğmesi çizilmez")
```

- [ ] **Step 2: Doğrula** — Run: `npx vitest run src/api/usernameFix.test.ts src/components/customer`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `npm run typecheck && npx vitest run src/api/usernameFix.test.ts src/components/customer src/screens/CustomerDetailScreen.test.tsx`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): yanlış yazım için hesap araması ve önizleme"`

---

### Görev 18: Panel — çakışma seçimi, onay ve gönderim

**Files** (panel):
- Create: `src/api/usernameFixIntent.ts`
- Modify: `src/api/usernameFix.ts`, `src/components/customer/UsernameFixSheet.tsx`
- Test: `src/api/usernameFixIntent.test.ts`, `src/components/customer/UsernameFixSheet.submit.test.tsx`

**Interfaces:**
- Consumes: Görev 7'nin isteği ve hataları; `newRequestId` (`src/api/stockEntryIntent`), `saleIntent.ts` deseni ve metinleri (`unknownSaleResult`, `saleRequestIdError`).
- Produces:
  - `UsernameFixChoice = "wrong" | "real"`; `UsernameFixRequest = { requestId: string; into: string; wrongVersion: string; realVersion: string; choices: { fullName?: UsernameFixChoice; address?: UsernameFixChoice; email?: UsernameFixChoice; tckn?: UsernameFixChoice } }`; `postUsernameFix(wrongId: string, body: UsernameFixRequest): Promise<{ requestId: string; canonicalId: string; aliasId: string | null }>` (biçimi uymayan 200 → `rejectUnexpectedView`).
  - `UsernameFixIntent = Readonly<{ request: UsernameFixRequest; pending: boolean; outcome?: "busy" | "uncertain" }>`; `useUsernameFixIntent(generation: number, wrongId: string): UsernameFixIntent | undefined`.
  - `getOrCreateUsernameFixIntent(generation: number, wrongId: string, draft: Omit<UsernameFixRequest, "requestId">): UsernameFixRequest | null | undefined` — dönüş anlamları `getOrCreateSaleIntent` ile aynı (`null` → `saleRequestIdError` metni).
  - `settleUsernameFixIntent(generation: number, wrongId: string, request: UsernameFixRequest, error: unknown): void` — aşağıdaki tablonun "Niyet" sütunu.
- Davranış: seçim adımı yalnız `conflicts` doluysa çizilir, `preselect` işaretlidir, telefon satırı yoktur; adreste iki metin eşitse "adres satırları farklı" yazar; "Otomatik: …" satırı `automatic`'ten. Onay metni spec §15 Adım 4'ten birebir; yalnız başlık cümlesi (`kartın başlığı "… · @…" olur`) `representativeAfter`'dan kurulur (ad `displayName`, null ise seçilen ad soyad) ve `titleChanges` false iken yazılmaz. Varsayılan odak Vazgeç. Gönderimden hemen önce `assertSectionOpen("customers")`. Başarıda `["customer"]`, `["customers"]`, `["search"]`, `["sales-actions"]`, `["customer-balance"]`, `["shipments"]` geçersizlenir, sonra `navigate("/musteriler/" + canonicalId, { replace: true })`.
- Cevaplar. Sunucu tekrarı (T, R) çiftinden tanır (Görev 7, 1. adım): yeni `requestId` ikinci bir düzeltme açamaz, kesin rette niyeti silmek güvenlidir. `saleIntent.ts`'ten farklar: kesin ret `rejected` bırakmaz, niyeti siler (ayrı bırakma işlevi yok); `busy` niyeti tutar; kapı `orders` değil `customers`'tır.

| Cevap | Niyet | Ekran |
|---|---|---|
| 200 | silinir | R'nin kartı |
| 409 `busy` | durur (`busy`) | "Bu müşteri şu an eşitleniyor, birkaç saniye sonra tekrar dene."; "Tekrar dene" aynı `requestId` ve gövdeyle |
| ağ hatası, 408, 5xx, biçimi uymayan 200 | durur (`uncertain`) | `unknownSaleResult` metni; "Tekrar dene" aynı `requestId` ve gövdeyle |
| 409 `stale` | silinir | "Bilgi değişti; önizlemeyi yenile."; önizleme yeniden okunur, seçimler sıfırlanır |
| 409 `not-eligible` | silinir | `reasons` metinleri |
| 409 `already-merged-elsewhere`, `different-license`; 404 | silinir | Görev 17'nin önizleme metinleri |
| 400, 403, öbür 4xx | silinir | "Bu düzeltme yapılamıyor. Müşteri kartını yenileyip tekrar dene." (403'te erişim ayrıca yeniden okunur, bölüm kapandıysa ekran örtülür) |

- Pencere duran bir niyetle açılırsa arama yerine yalnız o niyetin metni, "Tekrar dene" (istek yoldayken kapalı) ve "Kapat" çizilir; aynı T için ikinci bir hedef seçilemez.

- [ ] **Step 1: Başarısız testleri yaz**

```tsx
it("çakışma yoksa seçim adımı atlanır; varsa ad soyadda formunki önceden seçili")
it("hiçbir durumda telefon seçimi çizilmez")
it("onay metni dört maddeyi içerir, sonuncusu S5 cümlesidir; siparişsiz T'de taşınma maddesi yok")
it.each(["R", "gruptaki üçüncü hesap"])("onaydaki kart başlığı representativeAfter'dan gelir: %s")
it("displayName null iken başlıkta seçilen ad soyad yazar; titleChanges false iken başlık cümlesi yok")
it("çift dokunuşta tek istek gider")                                   // Review Focus 4
it.each(["ağ hatası", "408", "500", "busy"])("%s sonrası Tekrar dene aynı requestId ve gövdeyi gönderir") // Review Focus 4
it("duran niyetle yeniden açılan pencere aramayı değil Tekrar dene'yi gösterir")
it("stale'de önizleme yeniden okunur, seçimler sıfırlanır, sonraki istek yeni requestId ve sürümle gider")
it.each(["not-eligible", "already-merged-elsewhere", "different-license", "404", "400"])("%s metnini yazar ve niyeti siler")
it("başarıda R'nin kartına replace ile gider ve altı sorgu ailesi geçersizlenir")
it("customers izni gönderimden önce kapanırsa istek gitmez")
```

- [ ] **Step 2: Doğrula** — Run: `npx vitest run src/api/usernameFixIntent.test.ts src/components/customer/UsernameFixSheet.submit.test.tsx`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `npm run typecheck && npx vitest run src/api src/components/customer src/screens/CustomerDetailScreen.test.tsx`, sonra ağacın kökünde `npm run lint`. Expected: PASS, lint hatasız.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): çakışma seçimi, onay ve güvenli yeniden deneme"`

---

### Görev 19: S6 gerileme testleri ve anahtar varsayımı denetimi

Üretim kodu yazılmaz; bir test düşerse düzeltme bu görevde yapılır ve commit gövdesinde söylenir.

**Files:**
- Create: `LT/Services/CustomerSync/UsernameFix/UsernameFixRegressionRelationalTests.cs` (**SQL**)
- Modify (yalnız yorum; satırlar Görev 1 ve 12'den sonra kaymıştır, adla bulunur): `LS/Data/LicenseDbContext.cs` (`WpfCustomerProjection`'ın `CustomerIdentityIndex.Name` indeksinin ve varsayılan sorgu süzgecinin yorumu), `LS/Services/CustomerSync/CustomerIdentityIndex.cs` (`Filter` özeti), `LS/Services/Shoppers/ShopperPurgeService.cs` (`SearchCustomersAsync` özeti)
- Test: `OrderDeck.Tests/Storage/CustomerRedirectDifferentKeyTests.cs` (WPF, yerel SQLite)

**Interfaces:**
- Consumes: Görev 7–14'ün bütün davranışı.
- Denetim: "kopyanın anahtarı asılla aynıdır" varsayımı dört yerde okunur (yukarıdaki üçü + WPF `CustomerSyncRepository.cs:494-503` `ReadHolders`). Beklenen sonuç: davranış değişmez, yorumlar "yazım düzeltmede ve '@' ikizinde farklı olabilir" diye düzelir. WPF'te davranış bozuksa masaüstü sürümü gerekir: **dur ve sahibe söyle** (spec bunu öngörmüyor). Sonuç: T19W'de gerekti (055); sahibe söylendi, sürüm 0.9.16 (spec §4, §17).

- [ ] **Step 1: Testleri yaz**

```csharp
[Fact] public async Task Paket_T_de_siparisleri_R_de_iade_ekrani_degisim_notu_ve_bildirim_bulur() { }
[Fact] public async Task Paket_T_de_alacak_hareketi_R_de_bakiye_R_de_gorunur() { }
[Fact] public async Task Iki_acik_dosya_birlesmez_sonraki_shipment_decision_ikisini_kapatir() { }
[Fact] public async Task Yayin_disi_siparisler_tasinir_satis_hesabi_R_olur() { }
[Fact] public async Task Stok_hareketleri_ne_artar_ne_degisir() { /* StockMovements satır ve toplam anlık görüntüsü eşit */ }
[Fact] public async Task Duzeltmeden_sonra_T_Idsiyle_gelen_siparis_dosya_ve_oturum_R_ye_yazilir() { }
[Fact] public async Task Eski_yazimla_telefonsuz_sohbet_itisi_ayri_asil_kayit_acar_temsil_satiri_olmaz() { }
[Fact] public async Task Kaldir_kapsami_uctan_uca() { /* listedeki form R'ye; yeni form ayrı müşteri, işaretsiz; R silinince 3b kanıtı kapsar */ }
[Fact] public async Task Siparislerim_R_nin_ve_tasinan_siparisleri_birlikte_gosterir() { }
// WPF
[Fact] public void Farkli_anahtarli_yonlendirme_etiket_dosya_ve_cekilisi_R_ye_tasir_T_yi_siler() { /* ApplyFeedRedirect(T→R), T "ornekhesap", R "ornek_hesap" */ }
[Theory] /* yerel T'nin grubu: formId | yeni damgalı null */
public void Yerel_T_nin_yeni_damgali_adi_ve_grubu_R_nin_taze_damgasini_gecemez(string wrongGroup) { /* R kendi grubunda, damgası T'ninkinden yeni → R'nin adı ve GroupId'si aynı */ } // Review Focus 2
```

- [ ] **Step 2: Koş** — Run: `S(UsernameFixRegression)`; WPF (Git Bash): `cd <ROOT> && dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --nologo --filter "FullyQualifiedName~CustomerRedirectDifferentKey"`. Expected: PASS.
- [ ] **Step 3: Yorumları düzelt, commit** — `git commit -m "test(müşteri): taşınan sipariş, dosya, iade ve stok gerilemeleri"`

---

### Görev 20: Uçtan uca doğrulama ve teslim

**Files:** yok (tohum betiği depoya girmez).

- [ ] **Step 1: Tam takımlar** — Expected: hepsi PASS.
  - Sunucu, `S` biçimi: `--filter` yok, başında `$env:ORDERDECK_TEST_SHARD='<parça>'`. Tek koşu aracın 10 dakikasını aşar, parça parça gider (sıfırdan sayar): `relational:0/4` … `relational:3/4`, `inmemory:0/2`, `inmemory:1/2`. Yine aşan parça ikiye bölünür (`0/4` yerine `0/8` ve `4/8`). Değişken oturumda kalır; sonda `Remove-Item Env:ORDERDECK_TEST_SHARD`.
  - WPF (Git Bash): `cd <ROOT> && dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --nologo`.
  - Panel ağacının kökünde CI'ın sırasıyla: `npm run lint && npm run typecheck && npm test && npm run build --workspace=@orderdeck/panel`.
- [ ] **Step 2: Yerel ortam** — Docker'da **boş** SQL Server, yerel sunucu (`CustomerUsernameFix__Enabled=true`), panel geliştirme sunucusu. Yalnız sentetik tohum; prod verisi ya da kopyası **asla** (KVKK). Tohum spec §18'deki gibi: iki T/R çifti (ikincisinde T siparişli ve iki taraf açık dosyalı), eski yazımla farklı telefonlu form, eski yazımla sohbet hesabı, T'de bakiye, bekleyen Shopper bağı.
- [ ] **Step 3: Ekranı sahibe göster** — bu ortamdan gerçek ekran görüntüleri: arama, önizleme (yön uyarılı ve retli), seçim, onay, kart satırı; tek soru. Metin değişirse panel dalında düzeltilir, Görev 18 Step 4 yeniden koşulur, commit `fix(müşteri): yazım düzeltme metinleri`.
- [ ] **Step 4: Üç masaüstü örneği** — uygulama çıktısı üç klasöre kopyalanır; her kopyanın `OrderDeck.App.runtimeconfig.json` dosyasında `configProperties` altına kendi boş kök klasörü `OrderDeck.DocumentsRootOverride` (`OrderDeck.Core/AppPaths.cs:18`), ortamda `ORDERDECK_LICENSE_BASE_URL` yerel sunucu, `ORDERDECK_TRIAL_PROGRAMDATA_PATH` ve `ORDERDECK_TRIAL_REGISTRY_SUBKEY` örneğe özel. Her örnek açılınca veritabanının kendi klasöründe oluştuğu görülmeden devam edilmez: makinenin gerçek `Documents/OrderDeck` klasörüne ve prod sunucuya dokunulmaz.
- [ ] **Step 5: Senaryolar** — panelden düzelt; siparişli T'de önizleme sayıları, yön uyarısı ve iki açık dosya metni; üç örnekte etiketler R'ye geçer; tek kargo kararı iki dosyayı kapatır; çevrimdışı örnek geri gelince yakınsar ve T'nin Id'siyle yazdığı etiket R'ye düşer; boş klasörle yeni bilgisayar formu oynatır, T doğmaz; eski yazımla sohbet satışı ayrı müşteri olur; farklı telefonlu form uyarı çıkarır; Shopper OTP sonrası siparişleri görür; Kaldır; anahtar kapatılınca bağlantı kaybolur, eski yazım satırı kalır.
- [ ] **Step 6: PR'lar (push ve PR sahibin sözüyle)** — sunucu ve panel ayrı, **DRAFT**, tabanları `fix/birlesik-musteri-grup`. Gövdede: göç eklemelidir, yük ölçümü sayıları (Görev 5), okuyucu tablosu (Görev 3), anahtar varsayılan kapalı.
- [ ] **Step 7: Taban değişimi (#603 ve panelin eşi birleşince, her depoda ayrı)** — iki depo da squash birleştirir. `<yeni>`: sunucuda `master`, panelde **`main`**. Rebase ve zorla push yok; taban birleştirmeyle alınır.
  1. `git fetch origin`, sonra `git merge origin/<yeni>` (taban işin içeriği `<yeni>`'de tek squash commit olarak durur; çakışma çıkarsa elle çözülür, yerel taban dalı bundan önce silinmez). Step 1 yeniden koşulur.
  2. Sahibin sözüyle önce PR'ın tabanı `<yeni>` yapılır, sonra düz `git push`: CI yalnız bu tabanlı PR'a gelen push'ta koşar.
  3. Beklenen: PR'ın dosya farkında yalnız bu işin dosyaları var (commit listesinde taban işin eski commit'leri görünebilir; squash birleştirmede içerik doğrudur), CI son uçta yeşil.
- [ ] **Step 8: Deploy (sahip zamanı söyleyince, yayın dışında; birleştirme iki depoda da deploy'u başlatır)** — (1) sunucu, anahtar kapalı: göç uygulandı, üç tablo boş, itişler 200, kart `usernameFix` null. (2) Panel. (3) Anahtar: ÖNCE her lisansta masaüstlerinin 055'i taşıyan sürümde (0.9.16+) olduğu denetlenir (anahtar geneldir, lisans başına değil: bütün lisanslar denetlenir): (a) Admin → Müşteriler → müşteri → lisansın "Detay"ı → Aktivasyonlar bölümünde "Tümünü gör + yönet" (Sürüm ve Durum sütunları o sayfada): Durum'u Aktif olan her cihazın Sürüm'ü 0.9.16 ya da üstü (sürüm her lisans doğrulamasında güncellenir); (b) `sales-sync off-broadcast status --license <id>` son 14 günde görülmüş ve bilgisayarı iptal edilmemiş kopyaları sürümleriyle listeler, iptal edilenleri yalnız sayar; listede 0.9.16'dan eski kopya yok (satırlardaki "güncel"/"ESKİ" hükmü, "eski, boş ya da bozuk sürümlü" sayısı ve "Açılış koşulları tutuyor." / "Açılış koşulu tutmuyor: …" satırı `OffBroadcast:MinClientVersion`'a göredir, bu kararı VERMEZ: her kopyanın `sürüm=` değerine bakılır; `sürüm=boş` ya da ayrıştırılamayan sürüm eski sayılır). `sales-sync status` bütün kopyaları basar ama iptal edilmiş bilgisayarı ayırmaz, bu karar için tek başına yetmez. Şüphe kalırsa anahtar açılmaz (w8: sunucu kapısı yok, kural bu denetimle korunur). Sonra VPS `.env`'inde `CustomerUsernameFix__Enabled=true`, `docker compose up -d license-server`; değer ancak kapsayıcı yeniden oluşunca geçer, sunucu kısa süre kapanır.
- [ ] **Step 9: Sahibin son kabulü ve gerçek etki** — sahip asıl müşteride önce önizlemeyi denetler, sonra uygular. Salt okunur sorguyla: T'nin `MergedIntoId`'si R; takma ad, düzeltme kaydı, gönderim listesi ve denetim satırı var; T'nin siparişi varsa `Orders.CustomerId` R; 5 dakika sonra T'de bakiye ve referans yok. **Geri dönüş:** anahtar `false` yapılır ve Step 8'in komutuyla kapsayıcı yeniden oluşturulur; yapılmış birleştirme geri alınamaz, var olan takma adlar Kaldır ile durdurulur.
