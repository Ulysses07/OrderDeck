# Yanlış yazılmış adı düzelt (gerçek birleştirme) — Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Panelde operatör, kullanıcı adı yanlış yazılmış müşteri satırını (T) gerçek hesabın (R) kopyası yapsın; form verisi, siparişler, kargo dosyaları, para ve Shopper bağı R'ye geçsin, yanlış yazım elle yazılan yollardan yeniden doğmasın.

**Architecture:** Var olan birleştirme çekirdeği (`CustomerIdentityMergeJob`) `CustomerMergeCore`'a çıkar; yeni `Services/CustomerSync/UsernameFix/` klasörü önizleme, uygulama, takma ad okuma ve form kurallarını taşır; `PanelUsernameFixController` dört ucu açar. Eşzamanlılığı müşteri başına `sp_getapplock` (düzeltmede özel, senkron itişinde paylaşımlı) ve `MergedIntoId` belirteci korur. Kalıcı takma ad ve düzeltme kaydı form akışını, itişi, Shopper'ı ve KVKK silmesini telefon kanıtıyla yönlendirir.

**Tech Stack:** .NET 10 (ASP.NET Core, EF Core 10, SQL Server, Hangfire), xUnit + FluentAssertions, Testcontainers; panel React 18 + TypeScript 5 + TanStack Query + Zustand + Vitest.

**Spec:** `docs/superpowers/specs/2026-12-22-yazim-hatasi-duzelt-design.md` (bu dalda, sahip onayı 22.12). Kararın kaynağı spec'tir; bu plan ona "spec §x" diye gönderir. Satır numaraları `0ad161dc`'ye göredir.

## Global Constraints

- **Kısaltmalar:** T = yazım hatalı satır, R = gerçek satır. `LS/` = `OrderDeck.LicenseServer/`, `LT/` = `OrderDeck.LicenseServer.Tests/`, `UF/` = `Services/CustomerSync/UsernameFix/`. Panel yolları `apps/panel/` altındadır.
- **Dallar.** Sunucu: `fix/yazim-hatasi-duzelt`, ağaç `C:/Users/burak/source/repos/LiveDeck/.claude/worktrees/yazim-duzelt`, tabanı `fix/birlesik-musteri-grup` (PR #603). Panel: **yeni** ağaç `C:/Users/burak/source/repos/OrderDeck-Mobile/.claude/worktrees/yazim-duzelt`, **yeni** dal `fix/yazim-hatasi-duzelt`, tabanı panelin `fix/birlesik-musteri-grup` dalı (Görev 16 açar). `grup-okuma` ağaçlarına yazılmaz. `git stash` yok. Push ve PR sahibin sözüyle.
- **Kapatma anahtarı** `CustomerUsernameFix:Enabled` (ortam `CustomerUsernameFix__Enabled`), `IOptionsMonitor` ile her istekte okunur, **varsayılan `false`**. Yalnız aday arama, önizleme ve uygulamayı 404 yapar. Takma ad bakışı, kart alanı, Kaldır ve kimlik kuralı anahtardan bağımsızdır (spec §9).
- **Uçlar** (`api/panel/customers`, `[Authorize(AuthenticationSchemes = "Bearer-Customer")]`, her metotta tek `[PanelAccess(PanelSection.Customers)]`, okumada `Cache-Control: no-store`): `GET {wrongId}/username-fix/candidates?q=`, `GET {wrongId}/username-fix?into={realId}`, `POST {wrongId}/username-fixes`, `DELETE {customerId}/username-aliases/{aliasId}`. Gövde ve alan adları Görev 4, 7, 13, 15'te; hepsi spec §16'dan birebir.
- **Hata başlıkları** (ProblemDetails `title`): 400 `invalid-request`; 403 `section-closed`; 404; 409 `busy`, `stale`, `not-eligible` (+ `reasons`), `different-license`, `already-merged-elsewhere`. `reasons` kodları: `same-account`, `different-platform`, `real-not-canonical`, `wrong-purged`, `real-purged`, `wrong-shopper-created`, `real-shopper-created`, `phones-differ`, `alias-exists`, `open-payment-request`, `person-key-change-open-request`. Sipariş ve kargo dosyası için ret kodu yoktur (S6).
- **Telefon.** "Eşit" her yerde `UsernameFixPhone.Same` (spec §6), R'nin güncel telefonuna karşı; R'ninki boşsa hiçbir telefon eşit değildir. Shopper yollarında yalnız `WpfCustomerLinkMatcher.PhoneProves`. Operatöre telefon seçtirilmez.
- **Takma ada bakabilecek dosyalar** yalnız spec §9 tablosundakilerdir. Sohbet yolları ve `InstagramLiveCommentJob` bakmaz (S5); kural testi Görev 1'de.
- **T'nin `Username` ve `IdentityKey`'i hiçbir yerde yeniden yazılmaz.** Siparişin `Username`/`DisplayName`'i de. `GroupId` yalnız izlenen varlıkla yazılır (`GroupIdWriteConventionTests`).
- Müşteri sorguları `LS/UF/` altında durur; `PersonScopeConventionTests` izin listesine girdi eklenmez.
- **Kişisel veri.** Telefon, e-posta, TCKN son 2 karakter; adres yalnız il/ilçe. Günlük ve denetimde yalnız Id ve sayı. Depo herkese açıktır: örnek adlar `@ornekhesap`, `@ornek_hesap`; testte telefon `TestPhone.NewE164()`, TCKN `TestTckn`, kimlik bilgisi `$"{prefix}-{Guid.NewGuid():N}"`; değişken adında password/secret/token yok.
- **Göç yalnız genişletir.** Yeni tablo ve indeks; var olan kolona dokunmaz, geri doldurma yok. Desen: `LS/Data/Migrations/20261219015617_OrderReturns.cs` (Türkçe özet, "genişletme", `Down` elle çalıştırılmaz) + `.Designer.cs` + `LicenseDbContextModelSnapshot.cs`.
- **Test komutları.** Bütün `dotnet` işleri makinede tek kilitten geçer; çıkış 75 / `DOTNET_LOCK_BUSY` ise aynı komut yeniden koşulur. Aşağıdaki iki kısaltma görevlerde kullanılır (birden çok ad `|FullyQualifiedName~Y` ile):
  - `T(X)`: `cd C:/Users/burak/source/repos/LiveDeck/.claude/worktrees/yazim-duzelt && bash C:/Users/burak/AppData/Local/Temp/claude/622b45be23683743/63d54caa-5d33-4ad5-8e7f-ec1fa286947b/scratchpad/dnrun.sh yazim -- dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo --filter "FullyQualifiedName~X"`
  - `S(X)` **(gerçek SQL, Docker açık olmalı)**: PowerShell'den `$env:DOCKER_HOST='npipe://./pipe/dockerDesktopLinuxEngine'; Set-Location C:/Users/burak/source/repos/LiveDeck/.claude/worktrees/yazim-duzelt; bash C:/Users/burak/AppData/Local/Temp/claude/622b45be23683743/63d54caa-5d33-4ad5-8e7f-ec1fa286947b/scratchpad/dnrun.sh yazim-sql -- dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --nologo --filter "FullyQualifiedName~X"`. Önce `docker info` yanıt vermeli; vermiyorsa koşma, söyle. `S` sınıfları `[Collection(SqlServerCollection.Name)]`, `[Trait("Category", "Testcontainers")]` taşır, `SqlServerContainerFixture.CreateDatabaseAsync()` + `RelationalApiFactory` kullanır (desen `LT/Controllers/Licenses/WpfCustomerIdentityRaceTests.cs`). Dosya adı `*RelationalTests`.
  - Panel: `npm run typecheck` ve `npx vitest run <dosya>`, yeni panel ağacının `apps/panel` klasöründe.
- **Yayın.** Merge, deploy ve anahtarın açılması yayın sırasında yapılmaz; zamanı sahip söyler. Sıra: #603 → sunucu (anahtar kapalı) → panel → anahtar (Görev 20). Masaüstü sürümü gerekmez.
- Commit mesajı Türkçe, emir kipinde; sona CLAUDE.md'deki `Co-Authored-By` satırı.

## Review Focus

1. **Arama kutusuna `_`, `.`, `%`, baştaki `@` ya da büyük/Türkçe `İ` yazılması.** Alt çizgi bu işin konusudur ve SQL `LIKE`'ta jokerdir. Beklenen: `ornek_h` yalnız `@ornek_hesap`'ı bulur, `@ornekhesap2`'yi bulmaz; `@` önemsiz. Test: Görev 15.
2. **Bir formda iki platform, yalnız biri yanlış yazılmış; YouTube'da kanal kimliği.** Beklenen: yalnız T'nin platformunun alanı R'nin adıyla değişir, öbür alan ve başka adlı eski `Username` aynen kalır; R kanal kimlikliyse `YouTubeChannelId` yazılır. Test: Görev 11.
3. **Çift dokunma ya da aynı anda iki eş `POST`.** Beklenen: tek düzeltme kaydı, iki yanıt da aynı 200 gövdesi, bakiye iki kez eklenmez. Test: Görev 7 (sunucu), Görev 18 (panel).
4. **Önizleme açıkken R silinir ya da başka hesaba birleşir.** Beklenen: 409 `stale` ya da `not-eligible`, hiçbir satır değişmez. Test: Görev 7.
5. **R sonradan S'ye birleşir.** Beklenen: takma ad, form akışı, kart satırı ve Kaldır S'yi izler; T'nin zinciri tek adımdır. Test: Görev 9, 11, 13.

## Dosya haritası

**Sunucu, yeni:** `LS/Domain/CustomerUsernameAlias.cs`, `CustomerUsernameFixRecord.cs`, `CustomerUsernameFixSubmission.cs`; `LS/Services/CustomerSync/CustomerMergeCore.cs`; `LS/UF/` altında `CustomerUsernameFixOptions`, `CustomerUsernameAliasIndex`, `UsernameFixPhone`, `UsernameFixReasons`, `UsernameAliasReader`, `UsernameFixOpenRequests`, `UsernameFixSubject`, `UsernameFixPreviewService`, `UsernameFixModels`, `UsernameFixFieldRules`, `UsernameFixGroupRule`, `UsernameFixService`, `UsernameFixLinks`, `UsernameFixForms`, `UsernameFixSweepJob`, `UsernameFixCandidateReader`, `UsernameIdentityRule`; `LS/Controllers/Panel/PanelUsernameFixController.cs`.

**Sunucu, değişen:** `LS/Data/LicenseDbContext.cs`, `LS/Program.cs`, `deploy/docker-compose.yml`, `LS/Services/CustomerSync/{CustomerIdentityMergeJob,CustomerSyncFields,IdentityKeyRepairJob}.cs`, `LS/Services/Sync/Commands/SalesCommandLock.cs`, `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs`, `LS/Controllers/Panel/{PanelCustomersController,PanelSearchController,PanelCustomerBalanceController}.cs`, `LS/Controllers/Shopper/{ShopperAuthController,ShopperBroadcastersController}.cs`, `LS/Controllers/IntakeFormController.cs`, `LS/Services/IntakeForm/IntakeFormService.cs`, `LS/Services/Shoppers/ShopperPurgeService.cs`, `LS/Services/Bank/Expectations/PaymentExpectationReader.cs`, `LS/Services/Observability/PiiMasker.cs`, `LS/Services/Audit/AuditEvents.cs`.

**Panel, yeni:** `src/api/usernameFix.ts`, `src/api/usernameFixIntent.ts`, `src/components/customer/{UsernameFixSheet,UsernameFixPreview,UsernameAliasRows}.tsx`. **Değişen:** `src/api/queries.ts`, `src/api/offBroadcastSales.ts`, `src/screens/CustomerDetailScreen.tsx`.

## Görev sırası ve paralellik

| Görev | Spec §19 | Saat | Bekler | Paylaşılan dosya |
|---|---|---|---|---|
| 1 Tablolar, göç, takma ad okuyucu | 5, 10 | 3 | — | `Program.cs` |
| 2 Birleştirme çekirdeği | 1 | 4 | — | — |
| 3 Ödeme isteği ve banka kararı okuyucuları | 2, 10 | 2,5 | — | — |
| 4 Önizleme ucu | 2 | 9,5 | 1, 3 | yeni denetleyici |
| 5 İtişte müşteri kilidi | 4 | 7 | 1 | `LicensesWpfCustomersSyncController.cs` |
| 6 Alan ve grup kuralları | 3 | 4,5 | 2, 4 | — |
| 7 Uygulama ucu | 3, 4, 10 | 11,5 | 4, 5, 6 | yeni denetleyici |
| 8 Geç yazımlar | 4, 10 | 2,5 | 7 | — |
| 9 İtişte takma ad | 5, 6, 10 | 5 | 1, 5 | `LicensesWpfCustomersSyncController.cs` |
| 10 Shopper yolları | 5, 10 | 3,5 | 1 | — |
| 11 Form akışı ve alınışı | 5, 10 | 4 | 1, 4 | `UsernameFixForms.cs` |
| 12 KVKK ve anahtar onarımı | 5, 10 | 2,5 | 1 | — |
| 13 Kart alanı ve Kaldır | 5, 8, 10 | 2,5 | 1, 4, 7 | yeni denetleyici, `PanelCustomersController.cs` |
| 14 Kimlik kuralı | 12 | 2 | 1, 13 | `PanelCustomersController.cs` |
| 15 Aday arama | 7 | 2,5 | 4 | yeni denetleyici |
| 16 Panel: eski yazım satırı | 8, 9 | 2 | sözleşme (13) | panel |
| 17 Panel: arama ve önizleme | 7, 9 | 6 | 16, sözleşme (4, 15) | panel |
| 18 Panel: seçim, onay, gönderim | 9 | 4 | 17, sözleşme (7) | panel |
| 19 S6 gerileme testleri | 10 | 3 | 7–14 | — |
| 20 Uçtan uca ve teslim | 11 | 4,5 | hepsi | — |
| **Toplam** | | **86** | | |

- **Panel (16–18) sunucuyla paralel gider:** sözleşme bu planda sabittir, ayrı depo ve ağaçtır, `dotnet` kilidini kullanmaz. Son denetim Görev 20'de gerçek sunucuyla.
- **Sunucuda birbirini beklemeyen kollar:** {1, 2, 3} birlikte başlayabilir; 1'den sonra {5}, {10}, {12} ayrı dosyalardadır. Aynı ağaçta çalışırlar: dosyalar paralel yazılabilir, derleme ve test tek kilitten sırayla koşar. Tek uygulayıcıda sıra 1 → 20.
- Aynı dosyaya yazanlar sırayla: 5 → 9; 13 → 14; 4 → 7 → 13 → 15; `UsernameFixForms.cs`'te 4 → 7 → 11.

---

### Görev 1: Tablolar, göç, seçenekler ve takma ad okuyucu

**Files:**
- Create: `LS/Domain/CustomerUsernameAlias.cs`, `LS/Domain/CustomerUsernameFixRecord.cs`, `LS/Domain/CustomerUsernameFixSubmission.cs`
- Create: `LS/UF/CustomerUsernameFixOptions.cs`, `LS/UF/CustomerUsernameAliasIndex.cs`, `LS/UF/UsernameFixPhone.cs`, `LS/UF/UsernameAliasReader.cs`
- Create: `LS/Data/Migrations/<zaman>_CustomerUsernameFix.cs` (+ `.Designer.cs`)
- Modify: `LS/Data/LicenseDbContext.cs` (üç `DbSet`, eşleme; `:1024` yanına `b.Property(c => c.MergedIntoId).IsConcurrencyToken()`), `LS/Data/Migrations/LicenseDbContextModelSnapshot.cs`, `LS/Program.cs` (`:197-202` yanı), `deploy/docker-compose.yml` (`environment` bloğu, `OrderReturns__MinClientVersion` yanına)
- Test: `LT/Data/CustomerUsernameFixMigrationTests.cs` (**SQL**; desen `OrderReturnsMigrationTests.cs`), `LT/Services/CustomerSync/UsernameFix/UsernameFixPhoneTests.cs`, `UsernameAliasReaderTests.cs`, `UsernameAliasConventionTests.cs`, `CustomerUsernameFixOptionsTests.cs`

**Interfaces:**
- Produces:
  - `CustomerUsernameAlias { Guid Id; Guid LicenseId; string Platform; string IdentityKey; string Username; Guid SourceCustomerId; Guid TargetCustomerId; DateTimeOffset CreatedAt; Guid CreatedByCustomerId; Guid? CreatedByOperatorId; DateTimeOffset? RemovedAt; Guid? RemovedByOperatorId; DateTimeOffset? ConflictSeenAt; Guid? ConflictSubmissionId; }` → tablo `CustomerUsernameAliases`. `Platform` 32, `Username` ve `IdentityKey` 128; `IdentityKey` harmanı `Latin1_General_100_BIN2` (projeksiyonla aynı, `LicenseDbContext.cs:1008`).
  - `CustomerUsernameFixRecord { Guid Id; Guid LicenseId; Guid WrongCustomerId; Guid RealCustomerId; Guid ActorCustomerId; Guid? ActorOperatorId; DateTimeOffset At; int Orders, Shipments, Links, BalanceTransactions, Balances, IbanMemories, PaymentMatches, WaConversations, Payments; }` → `CustomerUsernameFixRecords` (sayı adları `RepointCounts` ile aynı).
  - `CustomerUsernameFixSubmission { Guid FixRecordId; Guid IntakeFormSubmissionId; }` → `CustomerUsernameFixSubmissions`, birincil anahtar ikisi birlikte.
  - Yabancı anahtar: ilk iki tablo → `Licenses` (Cascade); alt tablo → `CustomerUsernameFixRecords` (Cascade). Projeksiyona ve `IntakeFormSubmissions`'a yabancı anahtar **yok** (silinen gönderim listeyi kilitlemesin, ikinci cascade yolu doğmasın).
  - İndeksler: tekil `UX_CustomerUsernameAliases_Identity (LicenseId, Platform, IdentityKey)` süzgeç `[RemovedAt] IS NULL`; `(LicenseId, TargetCustomerId)`; `(LicenseId, RealCustomerId)`; `(LicenseId, WrongCustomerId)`; `(IntakeFormSubmissionId)`.
  - `CustomerUsernameAliasIndex.Name`, `.Filter`, `.IsViolation(DbUpdateException)` (desen `CustomerIdentityIndex.cs`).
  - `CustomerUsernameFixOptions { public const string Section = "CustomerUsernameFix"; public bool Enabled { get; set; } }`.
  - `UsernameFixPhone.KeyOf(string? phone) : string?` — `Services/IntakeForm/PhoneNormalizer.NormalizeTr`; null ise yalnız rakamlar, baştaki "90" ya da "0" atılmış; rakam yoksa null. `Same(string? a, string? b) : bool` — iki anahtar da dolu ve ordinal eşit.
  - `UsernameAliasHit(Guid AliasId, Guid SourceCustomerId, Guid TargetCustomerId, string? TargetPhone)`; `TargetCustomerId` ve `TargetPhone` zincirle çözülmüş **güncel** asıl kayıttandır.
  - `UsernameAliasReader.FindActiveAsync(Guid licenseId, IReadOnlyCollection<(string Platform, string IdentityKey)> keys, CancellationToken ct) : Task<IReadOnlyDictionary<(string Platform, string IdentityKey), UsernameAliasHit>>` (yalnız `RemovedAt IS NULL`); `OfTargetsAsync(Guid licenseId, IReadOnlyCollection<Guid> canonicalIds, bool includeRemoved, CancellationToken ct) : Task<ILookup<Guid, CustomerUsernameAlias>>` (anahtar = güncel asıl kayıt; hedef satırla tek sorguda birleşir, hedef kopyaysa `MergedIntoId`'si sayılır, kopyalar düz olduğu için tek adım yeter).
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
- [ ] **Step 4: Göçü üret** — Run: `bash C:/Users/burak/AppData/Local/Temp/claude/622b45be23683743/63d54caa-5d33-4ad5-8e7f-ec1fa286947b/scratchpad/dnrun.sh yazim-ef -- dotnet ef migrations add CustomerUsernameFix --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations`. `Up` yalnız üç `CreateTable` ve indeksleri içerir (belirteç şemaya yansımaz); başka fark varsa dur.
- [ ] **Step 5: Koş** — Run: `T(UsernameFix)`, sonra `S(CustomerUsernameFixMigrationTests)`. Expected: PASS. Belirtecin yan etkisi için `S(CustomerIdentityMergeJob|FullyQualifiedName~WpfCustomerIdentityRace)`. Expected: PASS.
- [ ] **Step 6: Commit** — `git commit -m "feat(müşteri): takma ad ve düzeltme kaydı tabloları, okuyucu ve kapatma anahtarı"`

---

### Görev 2: Birleştirme çekirdeği `ApplyMergeAsync`

**Files:**
- Create: `LS/Services/CustomerSync/CustomerMergeCore.cs`
- Modify: `LS/Services/CustomerSync/CustomerIdentityMergeJob.cs` (`:482-524` çekirdeğe taşınır), `LS/Services/CustomerSync/CustomerSyncFields.cs`, `LS/Program.cs`
- Test: `LT/Services/CustomerSync/CustomerMergeCoreRelationalTests.cs` (**SQL**), `LT/Services/CustomerSync/CustomerSyncFieldsWithoutTests.cs`; mevcut `CustomerIdentityMergeJobTests`, `CustomerIdentityMergeJobAtTwinsTests` değişmeden yeşil

**Interfaces:**
- Consumes: `CustomerIdentityMerger.RepointReferencesAsync(Guid licenseId, Guid fromId, Guid toId, CancellationToken ct) : Task<RepointCounts>`, `CustomerFieldMerge.Apply`.
- Produces:
  - `[Flags] enum CustomerFieldUnits { None = 0, DisplayName = 1, FullName = 2, GroupId = 4, Address = 8, Phone = 16, Email = 32, Tckn = 64, Blacklist = 128, Notes = 256 }`
  - `CustomerSyncFields.Without(CustomerFieldUnits units) : CustomerSyncFields` — seçilen birimin değeri **ve** damgası boşalır; `Apply` öyle birimi hiç yazmaz.
  - `sealed record CustomerMergeOptions(CustomerFieldUnits Exclude = CustomerFieldUnits.None, bool SaveCanonicalFirst = false, Func<WpfCustomerProjection, CancellationToken, Task>? BeforeRetire = null)`
  - `CustomerMergeCore.ApplyMergeAsync(Guid licenseId, WpfCustomerProjection canonical, IReadOnlyList<WpfCustomerProjection> copies, CustomerMergeOptions options, CancellationToken ct) : Task<RepointCounts>` — çağıranın açık işleminde. Kopya başına sıra: alan birleştirme → `BeforeRetire(copy)` → (`SaveCanonicalFirst` ise `SaveChangesAsync`) → `ScrubPersonal` → `MergedIntoId = canonical.Id` → kopyanın kopyalarını düzleştir → `RepointReferencesAsync`. Dönen sayı kopyaların toplamıdır.
- İş (`MergeGroupAsync`) varsayılan seçeneklerle çağırır; geçici bağ yüklemesi (`:501-505`) `BeforeRetire` ile verilir; purge yayılımı, `UnionGroupsAsync`, yeniden kanıt ve kayıt işte kalır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Theory] /* her CustomerFieldUnits değeri */ public void Without_birimin_degerini_ve_damgasini_bosaltir_otekileri_birakir(CustomerFieldUnits unit) { }
[Fact] public async Task Cikarilan_birim_daha_yeni_damgayla_da_asil_kayda_yazilmaz() { /* T.DisplayName yeni damgalı, Exclude DisplayName → R.DisplayName değişmez, R.WhatsAppConsent T'den gelir */ }
[Fact] public async Task Kopyanin_eski_kopyalari_asil_kayda_duzlesir() { /* C.MergedIntoId=T → birleşme → C.MergedIntoId == R */ }
[Fact] public async Task SaveCanonicalFirst_ile_kopyanin_ChangeSeqi_asildan_buyuktur() { /* gerçek rowversion: T.ChangeSeq > R.ChangeSeq */ }
[Fact] public async Task Siparis_ve_dosyalar_tasinir_SyncVersion_degismez() { /* RepointCounts.Orders==2, Shipments==1; SyncVersion ilk değerinde */ }
```

- [ ] **Step 2: Doğrula** — Run: `S(CustomerMergeCore|FullyQualifiedName~CustomerSyncFieldsWithout)`. Expected: derleme FAIL.
- [ ] **Step 3: Uygula** — bloğu taşı, işi çekirdeğe bağla.
- [ ] **Step 4: Koş** — Run: `S(CustomerMergeCore|FullyQualifiedName~CustomerSyncFieldsWithout|FullyQualifiedName~CustomerIdentityMerge)`. Expected: PASS, iş testlerinde değişiklik yok.
- [ ] **Step 5: Commit** — `git commit -m "refactor(müşteri): birleştirme çekirdeğini ApplyMergeAsync olarak ayır"`

---

### Görev 3: Ödeme isteği ve banka kararı okuyucuları, açık istek sorusu

**Files:**
- Create: `LS/UF/UsernameFixOpenRequests.cs`
- Modify: `LS/Services/Bank/Expectations/PaymentExpectationReader.cs` (`PersonExpectations`'ın sonuna `bool AnyOpen`; `:447` civarı ve `NoRequests`), `LS/Program.cs`; kopyayı çözmeyen okuyucu çıkarsa o dosya
- Test: `LT/Services/CustomerSync/UsernameFix/MergedCopyReadersRelationalTests.cs` (**SQL**), `UsernameFixOpenRequestsRelationalTests.cs` (**SQL**); tohum `LT/Controllers/Licenses/PaymentRequestTestKit.cs` (`MergeAsync`, `GroupAsync`)

**Interfaces:**
- Produces:
  - `PersonExpectations.AnyOpen : bool` = okumanın `open` kümesi (`Open && !Expired`) boş değil.
  - `UsernameFixOpenRequests.HasOpenAsync(Guid licenseId, Guid canonicalCustomerId, DateTimeOffset now, CancellationToken ct) : Task<bool>` = `ReadAsync(licenseId, id, 0m, now, ct)` sonucunda `LiveLease || AnyOpen`. **Açık istek tanımı budur:** canlı kira ya da kalanı olan (veya bilinmeyen), siparişleri kargoya bağlanmamış, süresi geçmemiş istek.
- Okuyucu listesi (plan yazılırken kodla okundu; Step 1'in testleri kanıtlar). Spec §6'daki doğrulanmış okuyuculara ek:

| Okuyucu | Kopyayı nasıl çözer |
|---|---|
| `PaymentExpectationReader.cs:472` (`ReadOrderProofAsync`), `:766` (`MemberRecordIdsAsync`) | arama kümesi `WithCopiesAsync` ile |
| `PaymentExpectationReader.cs:788` (spec listesinde yok), `:851` | ayrıntı üyeleri `CanonicalHexOfAsync` ile |
| `PaymentAllocationWriter.cs:132-140` | `CanonicalOfAsync`, sonra kişi okuması |
| `Shipping/ShortageTracker.cs:1177-1190` | `CanonicalOfAsync` |
| `PaymentRequestLeaseService.cs:488` (`RelatedAsync`) | üyeler kopyalarıyla verilir |
| `PaymentRequestLeaseService.cs:438` | kaydın kendi üyelerini döner, kişi aramaz |
| `PaymentRequestRecordService.cs:232` | `CanonicalMembersAsync` + `WithCopiesAsync` |

- [ ] **Step 1: Testleri yaz** — her satır için: T'ye yazılmış kayıt, `T.MergedIntoId = R`, sonra okuma R ile.

```csharp
[Fact] public async Task Beklenti_okumasi_T_ye_yazilmis_istegi_R_den_bulur() { /* ReadAsync(R).Rows tek satır, RecordId == kayıt */ }
[Fact] public async Task Siparis_kaniti_T_uyeli_kayitla_calisir() { }
[Fact] public async Task Tahsis_yazicisinin_kapsam_kumesi_T_nin_kaydini_icerir() { /* ScopeRecordsAsync([kayıt]) jetonu döner */ }
[Fact] public async Task Begin_ayni_kapsamda_T_nin_kaydini_zaten_istendi_sayar() { /* R ile begin → already-requested */ }
[Fact] public async Task Liste_ucu_R_uyesiyle_T_nin_kaydini_doner() { }
[Fact] public async Task Banka_karari_olayi_T_Idsiyle_kalir_KVKK_kumesi_R_uzerinden_bulur() { }
[Fact] public async Task Acik_istek_canli_kirada_ve_kalanli_istekte_true_kapanmista_ve_suresi_gecende_false() { }
```

- [ ] **Step 2: Koş** — Run: `S(MergedCopyReaders|FullyQualifiedName~UsernameFixOpenRequests)`. Expected: `UsernameFixOpenRequests` yokken derleme FAIL; o eklendikten sonra okuyucu testleri PASS beklenir. Düşen okuyucu gerçek bulgudur: aynı görevde `WithCopiesAsync`/`CanonicalOfAsync` ile düzeltilir ve tabloya "düzeltildi" yazılır.
- [ ] **Step 3: Uygula** — `AnyOpen` ve `UsernameFixOpenRequests`.
- [ ] **Step 4: Koş** — aynı filtre + `|FullyQualifiedName~PaymentExpectationReader`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "test(ödeme isteği): kopyaya yazılmış kayıt asıl kişiden bulunur; açık istek sorusu"`

---

### Görev 4: Önizleme servisi ve `GET username-fix`

**Files:**
- Create: `LS/UF/UsernameFixReasons.cs`, `LS/UF/UsernameFixModels.cs`, `LS/UF/UsernameFixSubject.cs`, `LS/UF/UsernameFixForms.cs`, `LS/UF/UsernameFixGroupRule.cs` (yalnız `TargetOf`), `LS/UF/UsernameFixPreviewService.cs`, `LS/Controllers/Panel/PanelUsernameFixController.cs`
- Modify: `LS/Services/Observability/PiiMasker.cs`, `LS/Program.cs`, `LT/Auth/PanelEndpointInventoryTests.cs` (`:81-82` yanı)
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixPreviewTests.cs`, `UsernameFixPhoneRuleTests.cs`, `UsernameFixPreviewRelationalTests.cs` (**SQL**), `UsernameFixTestKit.cs` (tohum), `LT/Controllers/Panel/PanelUsernameFixControllerTests.cs`, `LT/Services/Observability/PiiMaskerTests.cs`

**Interfaces:**
- Consumes: Görev 1, Görev 3 `HasOpenAsync`; `PersonMembership.GroupMembersAsync`, `PersonRepresentativeRule.Pick`, `CustomerIdentity.HandleOf`, `CustomerIdResolver.CopiesOfAsync`.
- Produces:
  - `UsernameFixReasons`: Global Constraints'teki on bir kodun sabitleri + `DifferentLicense`, `AlreadyMergedElsewhere`, `Busy`, `Stale`, `NotEligible`, `InvalidRequest`.
  - `UsernameFixSubject(Guid LicenseId, WpfCustomerProjection Wrong, WpfCustomerProjection Real, IReadOnlyList<WpfCustomerProjection> WrongPerson, IReadOnlyList<WpfCustomerProjection> RealPerson)`; kişiler canlı asıl üyelerdir.
  - `UsernameFixSubjectReader.ReadAsync(Guid tenantCustomerId, Guid wrongId, Guid realId, bool hold, CancellationToken ct) : Task<UsernameFixSubjectResult>` (`NotFound` | `DifferentLicense` | `Found(subject)`). Ham okur (`IgnoreQueryFilters`); `LocateForTenantAsync` kullanılmaz.
  - `UsernameFixSubjectReader.ReasonsAsync(UsernameFixSubject s, bool hold, DateTimeOffset now, CancellationToken ct) : Task<IReadOnlyList<string>>` — spec §6 tablosu, tablo sırasıyla, bulunanların hepsi. `same-account` tek başına döner. `person-key-change-open-request` Görev 6'nın hedef kuralını kullanır: `UsernameFixGroupRule.TargetOf` bu görevde yazılır (aşağıda).
  - `UsernameFixGroupRule.TargetOf(UsernameFixSubject s) : (string? Target, IReadOnlyList<WpfCustomerProjection> Moving)` — spec §8'in üç durumu; `Moving` = grubu değişecek canlı üyeler (R dahil, T hariç).
  - `UsernameFixForms.FieldOf(IntakeFormSubmission s, string platform) : string?` — `instagram|facebook|tiktok` alanı; `youtube`'da `YouTubeChannelId` doluysa o, değilse `YouTubeUsername` (masaüstü formu bu sırayla uygular, `IntakeFormSyncService.cs:419-422`). Eşleşme bellekte: `WpfCustomerProjection.IdentityKeyOf(FieldOf(...)) == anahtar`.
  - `UsernameFixForms.MatchingAsync(Guid licenseId, string platform, string identityKey, CancellationToken ct) : Task<List<IntakeFormSubmission>>` (lisansın kiracısının formları; SQL yalnız `Id`, `Phone`, platform alanlarını ve `Username`'i daraltır).
  - `PiiMasker.PhoneLast2(string?)`, `TcknLast2(string?)` → `"*** ** 12"`; `EmailLast2(string?)` → yerel bölümün son 2 karakteri, ör. `"***42@***.com"`; boşsa null, 3 karakterden kısaysa tamamı yıldız.
  - `GET {wrongId}/username-fix?into=` yanıtı `UsernameFixPreviewDto`; alanlar spec §16-2 ile birebir. Sabitlenen değerler: `conflicts[].unit` ∈ `fullName|address|email|tckn`, `preselect` ∈ `wrong|real`; `automatic[].unit` ∈ `whatsAppConsent|smsConsent|recipientPays|blacklist`, `result` ∈ `yes|no`, yalnız iki taraf farklıyken; adres çakışmasının değeri `"İlçe / İl"`; `wrongVersion`/`realVersion` = `ChangeSeq`'in 8 baytlık büyük uçlu hâli, base64; `titleChanges`, `lostNotes` `bool`; Id'ler "N" hex.
  - Çakışma ve ön seçim: `fullName` → `wrong`; `address` → R'nin damgası daha yeniyse `real`, yoksa `wrong`; `email`, `tckn` → damgası yeni olan, eşitse `real`. TCKN `TcknProtector.Unprotect` sonrası karşılaştırılır (aynı değerin şifreleri farklıdır).
  - Sayımlar satırın kendisi + kopyaları üzerinden. `liveOrderCount`: `CancelledAt == null && !IsShippingFee && !IsTentativeBackup` (**basılmamış da sayılır**; spec §20 önerisi). `directionWarning = wrong.live > real.live`. `wrongHasChatOrders`: T'nin siparişinin oturumunda `OffBroadcastDay == null` (oturumsuz sipariş saymaz). `openShipmentFilesAfter` = iki tarafın açık (Pending/Held) dosya toplamı. `otherPhoneForms`: `MatchingAsync` sonucundan telefonu dolu ve ne T'ninkine ne R'ninkine eşit olanlar.
  - `representativeAfter`: hedef gruptaki canlı üyeler eksi T, `PersonRepresentativeRule.Pick`; `CustomerPersonScope:Enabled` kapalıysa R. Burada R'nin telefonu birleşme sonrası değeriyle (T'den gelirse o) girer.
  - T kopyaysa (hedef ne olursa olsun) önizleme 409 `already-merged-elsewhere`; `different-license` 409; anahtar kapalı, GUID değil, başka kiracı, projeksiyonsuz → 404. Ret varken gövde yine tam döner, `eligible = false`.
  - **Spec §16'ya iki ekleme** (ekran metinleri bunlarsız yazılamaz): `aliasOwner: { customerId, handle } | null` (`alias-exists` metnindeki "@… hesabına", spec §6) ve `Side.returnBatchCount`, `Side.pendingExchangeCount` (iki sütundaki iade paketi ve değişim notu satırları, spec §15).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// PanelUsernameFixControllerTests
[Fact] public async Task Anahtar_kapaliyken_404() { }
[Fact] public async Task Baska_kiracinin_ve_projeksiyonsuz_Id_404() { }
[Fact] public async Task Farkli_lisans_409_different_license() { }
[Fact] public async Task Kopya_T_409_already_merged_elsewhere() { }
[Fact] public async Task Kutusuz_eleman_403_kutulu_eleman_200_ve_no_store() { }
// UsernameFixPreviewTests
[Theory] /* same-account, different-platform, real-not-canonical, wrong-purged, real-purged, wrong-shopper-created, real-shopper-created, alias-exists, open-payment-request, person-key-change-open-request */
public async Task Her_ret_kodu_tek_basina_doner(string code) { /* eligible false, reasons == [code] */ }
[Fact] public async Task Siparisli_dosyali_bakiyeli_iadeli_T_uygundur() { /* eligible true; moves.orders/shipments/balance/returnBatches/pendingExchanges doğru */ }
[Fact] public async Task Kaldirilmis_takma_ad_engellemez() { }
[Fact] public async Task Acik_istek_ayni_grupta_izinli_kapanmis_istek_ve_banka_karari_hep_izinli() { }
[Fact] public async Task Yon_uyarisi_yalniz_canli_siparis_coksa() { /* T 3 canlı + 2 iptal + 1 kargo ücreti + 1 yedek, R 3 → false; T 4, R 3 → true ve eligible true */ }
[Fact] public async Task Sohbet_notu_yalniz_yayin_ici_siparisle() { }
[Fact] public async Task Iki_acik_dosyada_openShipmentFilesAfter_2_ve_acik_etiket_sayisi() { }
[Fact] public async Task Cakisma_yalniz_iki_dolu_ve_farkli_birimde_telefon_hic_yok() { }
[Fact] public async Task On_secimler_fullName_wrong_adres_ve_email_damgaya_gore() { }
[Fact] public async Task Ayni_TCKN_farkli_sifrede_cakisma_degildir() { /* TestTckn, iki ayrı Protect */ }
[Fact] public async Task Otomatik_sonuclar_ve_kara_liste_VEYA() { }
[Fact] public async Task Temsil_satiri_kisi_kipinde_telefonlu_X_satir_kipinde_R() { }
[Fact] public async Task Grup_degisenler_ve_kaybolacak_not_listelenir() { }
[Fact] public async Task Farkli_telefonlu_form_sayisi() { }
[Fact] public async Task Yanitta_tam_telefon_eposta_TCKN_ve_adres_satiri_gecmez() { /* ham gövde metninde aranır */ }
// UsernameFixPhoneRuleTests — spec §18 S3 (a), (b), (c), (c2), (d), (e), (f); silinmiş üye ve kopya sayılmaz
[Theory] public async Task Telefon_kurali(string scenario, bool rejected) { }
// UsernameFixPreviewRelationalTests (SQL)
[Fact] public async Task Butun_onizleme_sorgulari_SQLe_cevrilir_ve_sayilar_dogrudur() { /* kopyalı, gruplu, siparişli, dosyalı, istekli tohum */ }
[Fact] public async Task Surum_belirteci_ChangeSeqin_base64udur_ve_yazimda_degisir() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFix|FullyQualifiedName~PiiMasker)`. Expected: FAIL (uç yok).
- [ ] **Step 3: Uygula** — önce `Subject` + `Reasons` + `TargetOf`, sonra sayımlar ve DTO, sonra denetleyici ve envanter satırı `new("GET", "api/panel/customers/{wrongId}/username-fix", "PanelUsernameFixController.Preview", "customers")`.
- [ ] **Step 4: Koş** — Run: `T(UsernameFix|FullyQualifiedName~PiiMasker|FullyQualifiedName~PanelEndpointInventory|FullyQualifiedName~PersonScopeConvention|FullyQualifiedName~PanelControllerConvention)`, `S(UsernameFixPreviewRelational)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel): yazım düzeltme önizlemesi, ön koşullar ve maskeleme"`

---

### Görev 5: Senkron itişinde paylaşımlı müşteri kilidi ve `MergedIntoId` yarışı

**Files:**
- Modify: `LS/Services/Sync/Commands/SalesCommandLock.cs`, `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs` (`:287-323` deneme döngüsü, `:753-759` işlem), `LS/Program.cs`
- Create: `LS/UF/CustomerSyncLockPolicy.cs`
- Test: `LT/Controllers/Licenses/CustomerSyncLockRelationalTests.cs` (**SQL**), `LT/Controllers/Licenses/CustomerSyncLockLoadRelationalTests.cs` (**SQL**, elle), mevcut `LicensesWpfCustomersSyncControllerTests`, `WpfCustomerIdentityRaceTests` yeşil

**Interfaces:**
- Consumes: Görev 1'in belirteci.
- Produces:
  - `SalesCommandLock.CustomerResource(Guid licenseId, Guid customerId) : string` = `customer-sync:{licenseId:N}:{customerId:N}`.
  - `SalesCommandLock.AcquireCustomersAsync(LicenseDbContext db, Guid licenseId, IReadOnlyCollection<Guid> customerIds, TimeSpan timeout, CancellationToken ct, string lockMode) : Task` — tekil, "N" hex ordinal sıralı; tek komut gönderiminde sıralı `sp_getapplock` döngüsü, `timeout` **bütün küme için tek süredir** (her çağrıya kalan süre verilir); ilk negatif kod `SalesCommandRejection`. İlişkisel değilse hiçbir şey yapmaz; açık işlem yoksa atar (`AcquireAsync` ile aynı).
  - `CustomerSyncLockPolicy(bool Enabled = true)`, singleton; yalnız yük ölçümü `false` ile koşar.
- **İtişin biçimi** (spec §10 "Kilit, yazılacak satırlar okunmadan önce tutulmalıdır"):
  1. `ApplyBatchAsync` bugünkü gibi kilitsiz koşar; izleyicide `Modified` durumdaki asıl kayıtların Id'leri toplanır.
  2. Küme boşsa bugünkü yol, kilit ve işlem yok (yalnız ekleyen parti).
  3. Doluysa işlem açılır, küme `SharedMode` ve `DefaultTimeout` (5 sn) ile kilitlenir, `ChangeTracker.Clear()`, `ApplyBatchAsync` yeniden koşar.
  4. İkinci geçişin değiştirdiği asıl kayıt kilitli kümede değilse geri al; var olan deneme döngüsü (`MaxAttempts`) genişlemiş kümeyle yeniden dener, bitince `SyncConflict()`.
  5. `SalesCommandRejection` → `SyncConflict()`. Kanıt kesme (`SaveWithUnboundPaymentsAsync`) aynı işlemi kullanır, ikincisini açmaz.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Kaynak_adi_ve_sirasi_sabittir() { /* küçük harf N hex; ters sırayla verilen iki Id aynı sırayla alınır (sys.dm_tran_locks) */ }
[Fact] public async Task Guncelleyen_itis_ozel_kilidi_bekler_ekleyen_itis_beklemez() { /* test R'yi Exclusive tutar: R'yi güncelleyen itiş AppLockWaiterProbe'da görünür; yalnız yeni müşteri ekleyen itiş hemen 200 */ }
[Fact] public async Task Baska_satiri_guncelleyen_itis_beklemez() { }
[Fact] public async Task Iki_itis_ayni_satirda_birbirini_beklemez() { /* biri Shared tutulurken öbürü 200 */ }
[Fact] public async Task Kilit_beklerken_degisen_R_ezilmez() { /* itiş kilitte beklerken R.FullName taze damgayla yazılır → itişin eski damgalı FullName'i onu değiştirmez */ }
[Fact] public async Task Kilit_zaman_asiminda_bugunku_cakisma_yaniti() { /* SyncConflict gövdesi birebir, satır yazılmadı */ }
[Fact] public async Task T_yi_asil_diye_yuklemis_itis_kopya_yoluna_doner() { /* RaceInterceptor.BeforeSave'de T.MergedIntoId = R → yanıt 200, redirect T→R; T'nin Phone'u boş kalır, veri R'de */ }
```

- [ ] **Step 2: Doğrula** — Run: `S(CustomerSyncLock)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `S(CustomerSyncLockRelational|FullyQualifiedName~WpfCustomerIdentityRace|FullyQualifiedName~PurgedMemberFollow)`, `T(LicensesWpfCustomersSyncController)`. Expected: PASS.
- [ ] **Step 5: Yükü ölç** — `CustomerSyncLockLoadRelationalTests`: 500 satırlık güncelleme partisi, ısınma + 10 koşu, politika açık ve kapalı dönüşümlü; ortancaları `ITestOutputHelper`'a yazar. Makine gürültüsü CI'yı düşürmesin diye `ORDERDECK_RUN_LOAD=1` yokken hiçbir şey koşmadan döner. Run: `$env:ORDERDECK_RUN_LOAD='1'` ile `S(CustomerSyncLockLoad)`. **Kabul: ortanca artış ≤ 250 ms ve ≤ %20.** Aşılırsa dur, sayıları sahibe götür. Sayılar commit gövdesine ve PR'a yazılır.
- [ ] **Step 6: Commit** — `git commit -m "feat(senkron): güncellenen müşteri satırlarına paylaşımlı kilit; birleşme yarışında kopya yoluna dön"`

---

### Görev 6: Alan ve grup kuralları

**Files:**
- Create: `LS/UF/UsernameFixFieldRules.cs`
- Modify: `LS/UF/UsernameFixGroupRule.cs`
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixFieldRulesTests.cs`, `UsernameFixGroupRuleTests.cs`

**Interfaces:**
- Consumes: Görev 2 `CustomerFieldUnits`; Görev 4 `UsernameFixSubject`, `TargetOf`; `CustomerGroupUnion.StampAt/LoadGroupRowsAsync/MoveToGroup/PropagateBlacklist`.
- Produces:
  - `UsernameFixChoices(string? FullName, string? Address, string? Email, string? Tckn)`, değerler `wrong|real`.
  - `UsernameFixFieldRules.ExcludedUnits` = `CustomerFieldUnits`'in dokuz üyesinin hepsi. `Apply`'a kalan: alıcı öder, WhatsApp, SMS (damga kuralı).
  - `UsernameFixFieldRules.MissingChoices(WpfCustomerProjection wrong, WpfCustomerProjection real, UsernameFixChoices choices) : IReadOnlyList<string>` — çakışan birimlerden seçimi olmayan ya da değeri `wrong|real` olmayanlar.
  - `UsernameFixFieldRules.Write(WpfCustomerProjection wrong, WpfCustomerProjection real, UsernameFixChoices choices, DateTimeOffset now) : void` — spec §7 tablosu. Sonuç iki taraftan birinin değerinden farklıysa birim `StampAt(now, max(iki damga))` ile damgalanır; iki taraf da aynıysa damga değişmez. Bu, R'de kalan `DisplayName` ve `Notes` için de geçerlidir: damga tazelenmezse masaüstünün `RekeyCore`'u yerel T'nin daha yeni damgalı değerini R'ye yazıp geri gönderir. TCKN şifreli değeriyle kopyalanır. Kara liste VEYA; sebep ve tarih listede olan taraftan, ikisi de listedeyse R'ninki.
  - `UsernameFixGroupRule.WriteAsync(UsernameFixSubject s, DateTimeOffset now, CancellationToken ct) : Task` — hedef varsa R ve `Moving` üyeleri `MoveToGroup` ile, sonra hedef grubun satırlarında (T hariç) `PropagateBlacklist`; hedef yoksa `R.GroupId = null`, `R.GroupIdChangedAt = StampAt(now, max(R, T))`. `UnionGroupsAsync` çağrılmaz.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// Alanlar — spec §7 tablosu, satır başına bir test
[Fact] public void DisplayName_ve_notlar_R_de_kalir_T_farkliysa_taze_damgalanir() { }
[Theory] /* FullName, Phone, Email, Tckn, Address */ public void Biri_bossa_dolu_olan_yazilir(string unit) { }
[Theory] /* choice × unit */ public void Secilen_deger_iki_damgadan_yeni_damgayla_yazilir(string unit, string choice) { }
[Fact] public void Gelecek_damgali_bilgisayar_gecilir() { /* T damgası now+2 gün → sonuç damgası onun 1 ms sonrası */ }
[Fact] public void Adres_ilce_il_tek_birimdir() { }
[Fact] public void Kara_liste_VEYA_T_nin_daha_yeni_listede_degili_R_yi_cikarmaz() { }
[Fact] public void Izinler_ve_alici_oder_Write_tarafindan_yazilmaz() { }
[Fact] public void Eksik_ya_da_gecersiz_secim_birimi_bildirir() { }
// Grup — spec §8
[Fact] public async Task Durum1_R_nin_grubu_kalir_T_nin_oteki_uyeleri_tasinir() { }
[Fact] public async Task Durum2_R_T_nin_grubuna_girer() { }
[Fact] public async Task Durum3_grup_yok_ama_damga_taze() { /* T.GroupId = formId, tek üye → R.GroupId null, GroupIdChangedAt > T.GroupIdChangedAt */ }
[Fact] public async Task Silinmis_uye_hedef_olusturmaz_ve_tasinmaz() { }
[Fact] public async Task Kara_liste_yeni_grup_boyunca_yayilir() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFixFieldRules|FullyQualifiedName~UsernameFixGroupRule)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre + `|FullyQualifiedName~GroupIdWriteConvention`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): yazım düzeltmenin alan ve grup kuralları"`

---

### Görev 7: Uygulama ucu `POST username-fixes`

**Files:**
- Create: `LS/UF/UsernameFixService.cs`, `LS/UF/UsernameFixLinks.cs`
- Modify: `LS/Controllers/Panel/PanelUsernameFixController.cs`, `LS/UF/UsernameFixForms.cs`, `LS/Services/Audit/AuditEvents.cs`, `LS/Program.cs`, `LT/Auth/PanelEndpointInventoryTests.cs`
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixApplyTests.cs`, `UsernameFixApplyRelationalTests.cs` (**SQL**), `UsernameFixRaceRelationalTests.cs` (**SQL**), `LT/Controllers/Panel/PanelUsernameFixControllerTests.cs`

**Interfaces:**
- Consumes: Görev 2 `ApplyMergeAsync`, Görev 4 `UsernameFixSubjectReader`, Görev 5 `AcquireCustomersAsync`, Görev 6 kuralları; `SalesCommandLock.AcquireShipmentsAsync`, `ShopperCustomerResolver.TryRederivePaymentsAsync`, `CustomerIdentityMerger.UnbindPaymentsAsync/ClearUnboundPaymentsAsync`, `IAuditService.LogCustomerEventAsync`.
- Produces:
  - `UsernameFixRequest(Guid? RequestId, string? Into, string? WrongVersion, string? RealVersion, UsernameFixChoices? Choices)` → 200 `UsernameFixResult(Guid RequestId, string CanonicalId, Guid? AliasId)` (`AliasId` yalnız T bu uçtan önce, takma adsız R'ye kopya olmuşsa boş).
  - `UsernameFixService.ApplyAsync(UsernameFixActor actor, Guid wrongId, UsernameFixRequest request, CancellationToken ct) : Task<UsernameFixOutcome>`; `UsernameFixActor(Guid CustomerId, string Email, Guid? OperatorId, string? Ip)`.
  - `UsernameFixLinks.ReproveAsync(Guid licenseId, WpfCustomerProjection real, string aliasKey, CancellationToken ct) : Task<IReadOnlyList<Guid>>` — taşınan her bağ `PhoneProves` ile R'ye karşı yeniden kanıtlanır (tutmayan beklemeye düşer, ödemesi kesilir); R'nin anahtarıyla ve takma adla bekleyen bağlar tutarsa bağlanır (takma adla yalnız o anahtarda asıl kayıt yokken). Bağlanan Shopper Id'leri döner; commit'ten sonra `TryRederivePaymentsAsync`.
  - `AuditEvents.CustomerUsernameFix = "customer.username-fix"`, `CustomerUsernameAliasRemoved = "customer.username-alias-removed"`. `Details` = `{ wrongId, realId, operatorId, sayılar }`.
- **Sıra** (tek işlem, spec §10):
  1. Tekrar denetimi (kilitsiz): `(WrongCustomerId = T, RealCustomerId = R)` düzeltme kaydı varsa ya da `T.MergedIntoId == R` ise 200; `canonicalId` zincirin güncel ucu, `aliasId` T'nin takma adı (kaldırılmış da olsa), `requestId` istekteki. T başka hedefe kopyaysa 409 `already-merged-elsewhere`.
  2. Özne okunur; kilit kümesi = T ∪ R ∪ `WrongPerson` ∪ `RealPerson` ∪ `Moving`. `AcquireCustomersAsync(..., 2 sn, ExclusiveMode)`, sonra `AcquireShipmentsAsync([T, R])`. İki kilidin de zaman aşımı → 409 `busy`.
  3. İzleyici temizlenir; özne `hold: true` ile yeniden okunur; 1. adım yinelenir (ikinci eş istek burada 200 alır). Küme değiştiyse ya da `wrongVersion`/`realVersion` tutmuyorsa `stale`. Ardından `ReasonsAsync(hold: true)` boş değilse `not-eligible` + `reasons`.
  4. Eksik seçim → 400 `invalid-request`.
  5. Alan ve grup kuralları R'ye yazılır (Görev 6), sonra `ApplyMergeAsync(Exclude: ExcludedUnits, SaveCanonicalFirst: true)`: R önce, T sonra.
  6. `UsernameFixLinks`, takma ad, düzeltme kaydı, gönderim listesi (`MatchingAsync`'ten telefonu boş ya da T'ninkine ya da R'ninkine eşit olanlar; karşılaştırma scrub'dan **önceki** telefonlarla), farklı telefonlu en yeni gönderim için `ConflictSeenAt = SubmittedAt` + `ConflictSubmissionId`, denetim satırı; commit.
  7. `DbUpdateConcurrencyException` ve kilitlenme kurbanı (1205) → 409 `stale`; `CustomerUsernameAliasIndex.IsViolation` → 409 `not-eligible` + `["alias-exists"]`. Üçünde de hiçbir şey yazılmaz.
- Gövde denetimi: `requestId` boş, `into` GUID değil, sürümler 8 baytlık base64 değil → 400 `invalid-request`.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// UsernameFixApplyTests
[Fact] public async Task Duzeltme_T_yi_kopya_yapar_form_verisi_R_ye_gecer() { /* T.MergedIntoId==R; T kişisel alanları boş, Username duruyor; R.Phone==T'ninki */ }
[Fact] public async Task Siparis_dosya_bakiye_baglar_R_de_siparis_Username_i_ayni_kalir() { }
[Fact] public async Task Takma_ad_kayit_liste_ve_denetim_ayni_istekte_yazilir() { /* denetim Details'ında tanıtıcı ve telefon yok; sahipte operatorId null, elemanda dolu */ }
[Fact] public async Task Gonderim_listesi_bos_T_ve_R_telefonlulari_alir_farkliyi_cakisma_isaretler() { }
[Fact] public async Task Ters_yon_uyarisi_uygulamayi_engellemez() { }
[Fact] public async Task Eksik_secim_ve_bozuk_govde_400_invalid_request() { }
[Fact] public async Task Ayni_istek_ikinci_kez_ayni_sonucu_doner_bakiye_iki_kez_eklenmez() { }
[Fact] public async Task Tasinan_bag_R_yi_kanitlamazsa_beklemeye_duser() { }
[Fact] public async Task R_nin_adiyla_bekleyen_dogrulanmis_shopper_baglanir_ve_odemesi_turetilir() { }
[Fact] public async Task Anahtar_kapaliyken_404_ve_hicbir_sey_yazilmaz() { }
// UsernameFixApplyRelationalTests (SQL)
[Fact] public async Task T_nin_ChangeSeqi_R_ninkinden_buyuk() { }
[Fact] public async Task Tasinan_siparis_ve_dosyalar_satis_akisina_R_Idsiyle_yeniden_girer() { }
[Fact] public async Task Hata_ortada_dusunce_hicbir_sey_yazilmaz() { /* SaveHookInterceptor 2. kayıtta atar */ }
// UsernameFixRaceRelationalTests (SQL)
[Fact] public async Task Iki_es_POST_ayni_anda_ikisi_de_200_tek_kayit() { }                      // Review Focus 3
[Fact] public async Task Ayni_T_iki_farkli_hedef_biri_kazanir_oburu_already_merged_elsewhere() { }
[Fact] public async Task Farkli_T_ayni_yazim_biri_kazanir_oburu_alias_exists_500_degil() { }
[Fact] public async Task Onizlemeden_sonra_silinen_ya_da_birlesen_R_stale_ve_yazim_yok() { }       // Review Focus 4
[Fact] public async Task Bayat_surum_stale() { }
[Fact] public async Task Musteri_kilidi_dolunca_busy() { /* test T'yi Shared tutar → 2 sn sonra busy */ }
[Fact] public async Task Kargo_kilidi_dolunca_busy() { }
[Fact] public async Task R_yi_onceden_okuyan_itis_secilen_birimi_ezmez() { }
[Fact] public async Task Tasinan_uyeyi_guncelleyen_itis_bekler_grubu_ezmez() { }
[Fact] public async Task Uyenin_telefonu_degisince_stale_ya_da_phones_differ() { }
[Fact] public async Task T_nin_siparisine_yazan_orders_sync_ile_stale_yarim_yazim_yok() { }
[Fact] public async Task T_nin_dosyasina_yazan_shipments_sync_ile_stale() { }
[Theory] /* attach-shipment, cancel-unshipped, iade kaydı */ public async Task Kisi_komutu_yarisinda_para_ve_siparis_kopyada_kalmaz(string command) { }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFixApplyTests)`. Expected: FAIL (uç yok).
- [ ] **Step 3: Uygula** — servis ve uç; envanter `new("POST", "api/panel/customers/{wrongId}/username-fixes", "PanelUsernameFixController.Apply", "customers")`.
- [ ] **Step 4: Koş** — Run: `T(UsernameFix|FullyQualifiedName~PanelEndpointInventory|FullyQualifiedName~GroupIdWriteConvention|FullyQualifiedName~PersonScopeConvention)`, `S(UsernameFixApplyRelational|FullyQualifiedName~UsernameFixRace)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel): yanlış yazılmış adı gerçek hesaba birleştir"`

---

### Görev 8: Geç yazımlar — bakiye yeniden çözme ve süpürme

**Files:**
- Create: `LS/UF/UsernameFixSweepJob.cs`
- Modify: `LS/Controllers/Panel/PanelCustomerBalanceController.cs` (`ApplyTransactionAsync` `:659-722`), `LS/UF/UsernameFixService.cs` (commit sonrası), `LS/Program.cs`
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixLateWritesRelationalTests.cs` (**SQL**), `UsernameFixSweepJobTests.cs`

**Interfaces:**
- Produces: `UsernameFixSweepJob.RunAsync(Guid licenseId, Guid wrongId, CancellationToken ct) : Task` — T'nin güncel asıl kaydını zincirle çözer, kendi işleminde `RepointReferencesAsync(licenseId, T, asıl)`; T kopya değilse hiçbir şey yapmaz. Servis commit'ten sonra bir kez hemen çağırır, `IBackgroundJobClient.Schedule<UsernameFixSweepJob>(…, TimeSpan.FromMinutes(5))` ile bir kez daha zamanlar. İkisinin hatası günlüğe yazılır, 200'ü bozmaz (`ShippingStepTrigger.cs:27-52` deseni).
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

- [ ] **Step 2: Doğrula** — Run: `S(UsernameFixLateWrites|FullyQualifiedName~UsernameFixSweepJob)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre + `|FullyQualifiedName~CustomerBalanceConcurrency|FullyQualifiedName~PanelCustomerBalanceController`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "fix(bakiye): birleşmeyle yarışan yazım asıl kayda düşer; geç yazım süpürmesi"`

---

### Görev 9: İtişte takma ad yedeği, geriye dönük bağ ve `GroupId`

**Files:**
- Modify: `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs` (`:402-442`, `:511-518`, `:651`, `:694-729`, `:881-886`)
- Test: `LT/Controllers/Licenses/WpfCustomersAliasPushTests.cs`, `WpfCustomersAliasPushRelationalTests.cs` (**SQL**)

**Interfaces:**
- Consumes: `UsernameAliasReader.FindActiveAsync`, `OfTargetsAsync(includeRemoved: true)`, `UsernameFixPhone.Same`; Görev 5'in kilit kümesi (takma ad hedefi R `Modified` olduğu için kendiliğinden girer).
- Produces (davranış, spec §9 #1, #2 ve §11):
  - Anahtarda asıl kayıt yok + etkin takma ad + `Same(item.Phone, hit.TargetPhone)` → satır kopya yolundan R'ye katılır ve yönlendirme döner; değilse `AddCanonical`. Takma ad okuması parti başına tek sorgu, yalnız eşleşmeyen anahtarlarla.
  - `GroupId` ve damgası, alan birleştirmeden önce boşaltılır: (a) satır takma adla R'ye geldiyse, (b) satır kopya Id'siyle geldiyse **ve** kopyanın anahtarı asıl kaydın (kaldırılmış dahil) bir takma adıysa. Ölçüt anahtar eşitsizliği **değildir**: "@ ikizi" birleşmelerinde kopyanın anahtarı da asıldan farklıdır ve onların bugünkü davranışı değişmez.
  - Bekleyen bağ: anahtarda asıl kayıt varsa olağan eşleşme; yoksa etkin takma adın hedefi R (bu partide R itilmişse) ve yalnız `PhoneProves` ile.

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
[Fact] public async Task T_ekleme_yarisinda_indekse_carpan_itis_takma_ad_kuraliyla_yeniden_dener() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(WpfCustomersAliasPush)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(WpfCustomersAliasPush|FullyQualifiedName~LicensesWpfCustomersSyncController)`, `S(WpfCustomersAliasPushRelational|FullyQualifiedName~CustomerIdentityMergeJobAtTwins|FullyQualifiedName~CustomerSyncLockRelational)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(senkron): telefonu tutan eski yazım gerçek hesaba katılır, grup numarası yok sayılır"`

---

### Görev 10: Shopper kaydı, katılması ve OTP sonrası bağ

**Files:**
- Modify: `LS/Controllers/Shopper/ShopperAuthController.cs` (`:253-310` kayıt, `:772-796` `ResolvePendingLinksAsync`), `LS/Controllers/Shopper/ShopperBroadcastersController.cs` (`:107-175` `Join`)
- Test: `LT/Controllers/Shopper/ShopperUsernameAliasTests.cs`; mevcut `ShopperAuthRegisterTests`, `ShopperBroadcastersJoinTests` yeşil

**Interfaces:**
- Consumes: `UsernameAliasReader.FindActiveAsync` (Görev 1), `WpfCustomerLinkMatcher.FindProven`.
- Produces (davranış, spec §9 #3–5): `candidates.Count == 0` ise etkin takma adın hedefi R aday listesine eklenir; `FindProven` karar verir. R aday olduğu için geçici satır açılmaz ve kanıt yoksa bağ beklemede kalır (bugünkü "aday var, kanıt yok" kuralı). OTP yolu silinmiş R'yi aday almaz. Üç yolda da anahtarda asıl kayıt varsa takma ada hiç bakılmaz.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Eski_yazimla_kayit_gecici_satir_acmaz_bag_beklemede_kalir() { /* CreatedByShopper satır sayısı 0, link.WpfCustomerId null */ }
[Fact] public async Task OTP_sonrasi_telefon_R_yi_kanitlarsa_bag_R_ye_kurulur_siparisler_gorunur() { /* GET siparişlerim → R'nin siparişi */ }
[Fact] public async Task OTP_sonrasi_telefon_farkliysa_beklemede_kalir() { }
[Fact] public async Task Dogrulanmis_shopper_eski_yazimla_katilinca_R_ye_baglanir() { }
[Fact] public async Task Eski_yazimda_asil_kayit_varken_olagan_eslesme_kosar() { /* R telefonu tutsa da bağ öbür kayda ya da beklemeye */ }
[Fact] public async Task Kaldirdan_sonra_eski_yazimla_kayit_bugunku_gibi_gecici_satir_acar() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(ShopperUsernameAlias)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(ShopperUsernameAlias|FullyQualifiedName~ShopperAuth|FullyQualifiedName~ShopperBroadcasters)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(shopper): eski yazım telefon kanıtıyla gerçek hesaba bağlanır"`

---

### Görev 11: Form akışı yeniden yazımı ve alınışta liste ya da çakışma

**Files:**
- Modify: `LS/UF/UsernameFixForms.cs`, `LS/Controllers/IntakeFormController.cs` (`:91-101`), `LS/Services/IntakeForm/IntakeFormService.cs` (`SaveSubmissionAsync` `:159`)
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixFormsTests.cs`, `UsernameFixFormsRelationalTests.cs` (**SQL**), `LT/Controllers/IntakeFormControllerTests.cs`

**Interfaces:**
- Consumes: Görev 1 tabloları, Görev 4 `UsernameFixForms.FieldOf`.
- Produces:
  - `FormNameRewrite(string Platform, string WrongIdentityKey, string RealUsername)`.
  - `UsernameFixForms.RewritesAsync(IReadOnlyCollection<Guid> submissionIds, CancellationToken ct) : Task<ILookup<Guid, FormNameRewrite>>` — `CustomerUsernameFixSubmissions` → `CustomerUsernameFixRecords`; anahtar `WrongCustomerId` satırından, ad `RealCustomerId`'nin güncel asıl kaydından. Takma ad satırına bakmaz (Kaldır'dan bağımsız), telefon karşılaştırmaz, R silinmişse de çalışır (`Username` kalır).
  - `UsernameFixForms.Apply(SubmissionBody body, IEnumerable<FormNameRewrite> rewrites) : SubmissionBody` — yalnız `FieldOf` anahtarı `WrongIdentityKey`'e eşit platform alanı değişir; eski `Username` aynı anahtarı taşıyorsa o da. YouTube: R kanal kimlikliyse (`UC` + 22 karakter) `YouTubeChannelId = RealUsername`, `YouTubeUsername = null`; değilse `YouTubeChannelId = null`, `YouTubeUsername = RealUsername`. Varlık değişmez, yalnız yanıt.
  - `UsernameFixForms.OnSubmissionAsync(IntakeFormSubmission submission, Guid tenantCustomerId, CancellationToken ct) : Task` — `SaveSubmissionAsync`'in `SaveChangesAsync`'inden önce, aynı kayıtta. Kiracının lisanslarındaki etkin takma adlardan platform alanı eşleşen her biri için: telefon R'ninkine eşit → düzeltme kaydının listesine satır; dolu ve farklı (R'ninki boşsa da farklı) → `ConflictSeenAt = SubmittedAt`, `ConflictSubmissionId`; boş → hiçbiri.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Listedeki_form_akista_R_nin_adiyla_doner_kayitli_satir_degismez() { }
[Fact] public async Task Iki_platformlu_formda_yalniz_yanlis_alan_degisir() { /* instagram T, tiktok "@baska" → tiktok aynı; Username tiktok'unkiyse aynı */ }  // Review Focus 2
[Theory] /* R kanal kimlikli, R @handle'lı */ public void YouTube_alani_R_nin_kimligine_gore_yazilir(string realKind) { }          // Review Focus 2
[Fact] public async Task R_nin_telefonuyla_gelen_yeni_form_listeye_girer_R_nin_telefonu_degisse_de_yazilir() { }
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
- [ ] **Step 4: Koş** — Run: `T(UsernameFixForms|FullyQualifiedName~IntakeForm)`, `S(UsernameFixFormsRelational)`. Expected: PASS.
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
  - Geçici kopya sınırının `own` kümesi (`:929-952`) **değişmez**: bağlantının yazdığı adı zaten içerir ve `CreatedByShopper` T düzeltilemez. Test bunu sabitler.
  - `IdentityKeyRepairJob`: aynı geçişte takma adların `IdentityKey`'i `IdentityKeyOf(Username)` ile karşılaştırılır, farklıysa CAS ile yazılır; takma ad indeksine çarpan satır (2601/2627) atlanır ve sayılır, `CollidedLicenses`'a **eklenmez** (birleştirme işi takma adı çözmez).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Duzeltmeden_onceki_eslesme_T_nin_isaretiyle_bosaltilir() { /* UsernameKey'leri farklı çift: "ornekhesap" ↔ "ornekhesap1" */ }
[Fact] public async Task Duzeltmeden_sonraki_ayni_isaretli_eslesme_kalir() { }
[Fact] public async Task Kaldirdan_sonra_da_kanit_kapsanir() { }
[Fact] public async Task Silmeden_sonra_takma_ad_kayit_ve_liste_durur() { }
[Fact] public async Task Baska_shopperin_gecici_kopyasi_kumeye_girmez() { }
// IdentityKeyRepairJobTests (SQL)
[Fact] public async Task Bozuk_takma_ad_anahtari_onarilir_T_nin_anahtari_ve_adi_degismez() { }
[Fact] public async Task Takma_ad_cakismasi_atlanir_birlestirme_kosmaz() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(ShopperPurgeUsernameAlias)`, `S(IdentityKeyRepairJob)`. Expected: yeni testler FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtreler + `T(ShopperPurge)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(kvkk): silme eski yazımın düzeltme öncesi kanıtını kapsar; anahtar onarımı takma adı da düzeltir"`

---

### Görev 13: Kart alanı `usernameFix` ve Kaldır ucu

**Files:**
- Modify: `LS/Controllers/Panel/PanelCustomersController.cs` (`CustomerSummaryDto`'nun sonuna alan; `Get`'in iki `Ok(...)`'u; `MemberNames`'e `CreatedByShopper`), `LS/Controllers/Panel/PanelUsernameFixController.cs`, `LS/UF/UsernameFixModels.cs`, `LT/Auth/PanelEndpointInventoryTests.cs`
- Test: `LT/Controllers/Panel/PanelCustomerUsernameFixCardTests.cs`, `PanelUsernameFixControllerTests.cs`

**Interfaces:**
- Consumes: `UsernameAliasReader.OfTargetsAsync` (Görev 1), `CustomerUsernameFixOptions`, `AuditEvents.CustomerUsernameAliasRemoved` (Görev 7).
- Produces:
  - `UsernameFixCardDto(bool FixEnabled, IReadOnlyList<string> WrongCandidateIds, IReadOnlyList<UsernameAliasDto> Aliases)`, `UsernameAliasDto(Guid AliasId, string Platform, string Handle, DateTimeOffset CreatedAt, DateTimeOffset? ConflictSeenAt)`; kartta `UsernameFixCardDto? UsernameFix = null`. Yalnız anahtar kapalı **ve** etkin takma ad yokken null.
  - `WrongCandidateIds`: kişinin canlı, asıl, `CreatedByShopper` olmayan üyeleri ("N" hex); anahtar kapalıyken boş. Kişi üyeleri zaten okunuyor; tek ek sorgu takma adlardır.
  - `DELETE {customerId}/username-aliases/{aliasId}` → 204: `RemovedAt`, `RemovedByOperatorId`, denetim satırı aynı kayıtta. Kaldırılmışsa yine 204, ikinci denetim satırı yok. Takma adın güncel hedefi rotadaki kişinin üyesi değilse, başka kiracıysa 404. Anahtardan bağımsız. `{customerId}` kopya ya da grup üyesi olabilir.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Anahtar_acik_kartta_adaylar_ve_takma_ad_doner() { /* silinmiş ve CreatedByShopper üye adaylarda yok */ }
[Fact] public async Task Anahtar_kapali_takma_ad_varken_fixEnabled_false_adaylar_bos_aliases_dolu() { /* conflictSeenAt dahil */ }
[Fact] public async Task Anahtar_kapali_ve_takma_ad_yokken_alan_null() { }
[Fact] public async Task Siparissiz_kartta_da_alan_gelir() { /* Get'in ikinci Ok dalı */ }
[Fact] public async Task R_S_ye_birlesince_takma_ad_S_nin_kartinda_ve_Kaldir_calisir() { }     // Review Focus 5
[Fact] public async Task Kaldir_204_tekrar_204_tek_denetim_satiri() { /* Details'ta tanıtıcı yok */ }
[Fact] public async Task Kaldir_baska_kisinin_takma_adinda_404() { }
[Fact] public async Task Kaldir_anahtar_kapaliyken_calisir_kutusuz_elemana_403() { }
[Fact] public async Task Kaldirdan_sonra_birlesme_yerinde_ayni_duzeltme_yeniden_yapilabilir() { /* alias-exists artık yok: yeni bir T aynı yazımla uygun */ }
```

- [ ] **Step 2: Doğrula** — Run: `T(PanelCustomerUsernameFixCard|FullyQualifiedName~PanelUsernameFixController)`. Expected: FAIL.
- [ ] **Step 3: Uygula** — envanter `new("DELETE", "api/panel/customers/{customerId}/username-aliases/{aliasId}", "PanelUsernameFixController.RemoveAlias", "customers")`.
- [ ] **Step 4: Koş** — aynı filtre + `|FullyQualifiedName~PanelCustomersController|FullyQualifiedName~PanelEndpointInventory|FullyQualifiedName~PersonScopeConvention`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel): kartta eski yazım bilgisi ve Kaldır ucu"`

---

### Görev 14: Kimlik kuralı — liste, kart, genel arama

**Files:**
- Create: `LS/UF/UsernameIdentityRule.cs`
- Modify: `LS/Controllers/Panel/PanelCustomersController.cs` (`:407-447` liste, `:607-616` ve `:726` kart), `LS/Controllers/Panel/PanelSearchController.cs` (`:105-122` müşteri isabetleri)
- Test: `LT/Controllers/Panel/PanelUsernameIdentityTests.cs`, `PanelUsernameIdentityRelationalTests.cs` (**SQL**)

**Interfaces:**
- Consumes: `UsernameAliasReader.OfTargetsAsync(includeRemoved: true)`.
- Produces: `UsernameIdentityRule.LoadAsync(IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<string> customerKeys, CancellationToken ct) : Task<UsernameIdentityMap>`; `UsernameIdentityMap.Resolve(string customerKey, string platform, string username, string? displayName) : (string Platform, string Username, string? DisplayName)`. (platform, `IdentityKeyOf(username)`) kişinin asıl kaydına hedeflenen bir takma ada eşitse asıl kaydın projeksiyonu, değilse verilen değerler aynen. Sayfa başına tek takma ad sorgusu; hiç takma ad yoksa projeksiyon okunmaz. Genel aramada yalnız müşteri isabetleri; sipariş isabeti tarihî adını korur.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Theory] /* liste, kart, genel arama */ public async Task T_nin_daha_yeni_siparisi_R_nin_kimligini_degistirmez(string screen) { /* Username "ornek_hesap", handle "@ornek_hesap" */ }
[Fact] public async Task Kaldirilmis_takma_adda_da_kural_surer() { }
[Fact] public async Task Takma_adi_olmayan_kiside_en_yeni_siparisin_adi_gorunur() { }
[Fact] public async Task Eski_yazimli_baska_musteri_kendi_adiyla_gorunur() { }
// SQL
[Fact] public async Task Liste_sayfasi_takma_adi_tek_sorguda_okur() { /* ReadQueryHook sayımı */ }
```

- [ ] **Step 2: Doğrula** — Run: `T(PanelUsernameIdentityTests)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `T(PanelUsernameIdentityTests|FullyQualifiedName~PanelCustomersController|FullyQualifiedName~PanelSearchController)`, `S(PanelUsernameIdentityRelational)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "fix(panel): taşınan sipariş müşterinin görünen adını belirlemez"`

---

### Görev 15: Aday arama ucu

**Files:**
- Create: `LS/UF/UsernameFixCandidateReader.cs`
- Modify: `LS/Controllers/Panel/PanelUsernameFixController.cs`, `LT/Auth/PanelEndpointInventoryTests.cs`
- Test: `LT/Services/CustomerSync/UsernameFix/UsernameFixCandidateTests.cs`, `UsernameFixCandidateRelationalTests.cs` (**SQL**)

**Interfaces:**
- Consumes: Görev 4 `UsernameFixSubjectReader`, `PiiMasker.PhoneLast2`.
- Produces: `GET {wrongId}/username-fix/candidates?q=` → `{ items: [{ customerId, platform, handle, displayName, orderCount, lastOrderAt, phoneMasked, sameGroup }] }`. `q` kırpılır, baştaki `@` atılır; boşsa yalnız T'nin aynı platformdaki grup üyeleri; 1 karakterse boş liste; en çok 20. Eşleşme: Username, DisplayName, FullName **düz metin içerir** (`string.Contains`; joker yorumlanmaz) ya da `Services/Auth/PhoneNormalizer.TryNormalize` sonucu `Phone`'a tam eşit (`ReturnQueries.cs:98-105` deseni). Kapsam: aynı lisans ve platform, asıl, silinmemiş, `CreatedByShopper` değil, T değil. Sıra: `sameGroup` önce, sonra son sipariş yeniden eskiye, sonra Id. Sayılar asıl kayıt + kopyaları üzerinden. T kopya ya da silinmişse boş liste.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Theory] /* başka lisans, başka platform, kopya, silinmiş, CreatedByShopper, T'nin kendisi */ public async Task Kapsam_disi_satir_donmez(string kind) { }
[Fact] public async Task Bos_arama_yalniz_grup_uyelerini_doner() { }
[Fact] public async Task Telefon_her_yazimda_tam_eslesir_ve_son_iki_hane_gorunur() { }
[Fact] public async Task Siparis_sayisi_kopyalarin_siparislerini_icerir() { }
[Fact] public async Task Anahtar_kapaliyken_404_kutusuz_elemana_403() { }
// SQL — Review Focus 1
[Theory] /* "ornek_h" → yalnız ornek_hesap; "ornek.h" → yalnız ornek.hesap2; "%" → boş; "@ornek_h" = "ornek_h"; "ORNEK_H" = "ornek_h"; "İnci" "inci"yi bulur */
public async Task Ozel_karakter_joker_degildir_harf_farki_onemsizdir(string q, string[] expected) { }
[Fact] public async Task Yirmi_sonuc_siniri_ve_sira() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(UsernameFixCandidateTests)`. Expected: FAIL.
- [ ] **Step 3: Uygula** — Türkçe `İ` için ada ek olarak `IdentityKey` üzerinde `IdentityKeyOf(q)` içerir koşulu. Envanter `new("GET", "api/panel/customers/{wrongId}/username-fix/candidates", "PanelUsernameFixController.Candidates", "customers")`.
- [ ] **Step 4: Koş** — Run: `T(UsernameFixCandidate|FullyQualifiedName~PanelEndpointInventory)`, `S(UsernameFixCandidateRelational)`. Expected: PASS.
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
  - `UsernameAlias = { aliasId: string; platform: string; handle: string; createdAt: string; conflictSeenAt: string | null }`, `UsernameFixCard = { fixEnabled: boolean; wrongCandidateIds: string[]; aliases: UsernameAlias[] }`, `CustomerSummary.usernameFix?: UsernameFixCard | null`. Biçimi bozuk alan `null` sayılır, kart yine açılır.
  - `deleteUsernameAlias(customerId: string, aliasId: string): Promise<void>`.
  - `<UsernameAliasRows customerId aliases targetHandle />`; `aliases` doluysa `fixEnabled`'dan bağımsız çizilir.
- Metinler birebir: `eski yazım: @ornekhesap`, düğme `Kaldır`; uyarı `Eski yazımla (@ornekhesap) başka biri kayıt oldu · 23.12.2026`; onay `Bundan sonra eski yazımla gelen yeni kayıtlar @ornek_hesap hesabına bağlanmaz. Bu hesaba daha önce bağlanmış eski yazımlı formlar bu hesapta kalır.`, düğmeler `Vazgeç`, `Kaldır`.

- [ ] **Step 1: Ağacı aç** — `git -C C:/Users/burak/source/repos/OrderDeck-Mobile worktree add C:/Users/burak/source/repos/OrderDeck-Mobile/.claude/worktrees/yazim-duzelt -b fix/yazim-hatasi-duzelt fix/birlesik-musteri-grup`, sonra ağacın kökünde `npm ci` (kilit dosyası kökte; `package-lock.json` değişmemeli).
- [ ] **Step 2: Başarısız testleri yaz**

```tsx
it("fixEnabled false iken de eski yazım satırı ve Kaldır çizilir")
it("çakışma uyarısı yalnız conflictSeenAt doluyken, birebir metinle")
it("Kaldır onayı iki cümleyi içerir, varsayılan odak Vazgeç'tedir")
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
  - `UsernameFixPreview` tipi: Görev 4'ün DTO'su alan alan. Biçim uymazsa `rejectUnexpectedView`.
  - `usernameFixReasonText(code: string, aliasOwner?: string | null): string` — spec §6 tablosunun metinleri; bilinmeyen kod "Bu düzeltme yapılamıyor. Müşteri kartını yenileyip tekrar dene."; `alias-exists` hesap bilinmiyorsa "Bu yazım zaten başka bir hesaba bağlı. Önce o hesabın kartından eski yazımı Kaldır, sonra tekrar dene.".
  - `<UsernameFixSheet wrong={{ customerId, platform, handle }} onClose />`, adımlar `search → preview → choices → confirm` (son ikisi Görev 18).
- Girişler yalnız `fixEnabled`, hesap `wrongCandidateIds` içinde ve `can(access, "customers")` iken: tek hesaplı kartta en altta düz metin bağlantı "Yanlış yazılmış adı düzelt"; gruplu kartta hesabın yanında "Yanlış yazım mı?".
- Önizleme metinleri spec §15 Adım 2 ve §6'dan birebir: yön uyarısı (kırmızı), sohbet notu (sarı), "Taşınacaklar: …" (yalnız sıfırdan büyükler; "4 sipariş, 1 kargo dosyası, 1 bakiye (120,00 ₺), 2 bakiye hareketi, 1 uygulama bağı"), açık dosya cümlesi yalnız iki tarafın da açık dosyası varsa ve sayı `openShipmentFilesAfter`'dan, "@ornek_yt hesabı da bu kişiye katılır.", kaybolacak not, `otherPhoneForms` cümlesi. Ret varsa kırmızı kutuda nedenler ve yalnız [Kapat].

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
- Consumes: Görev 7'nin isteği ve hataları; `newRequestId` (`src/api/stockEntryIntent`), `saleIntent.ts` deseni.
- Produces:
  - `UsernameFixRequest = { requestId: string; into: string; wrongVersion: string; realVersion: string; choices: { fullName?: Side; address?: Side; email?: Side; tckn?: Side } }`, `Side = "wrong" | "real"`; `postUsernameFix(wrongId, body): Promise<{ requestId: string; canonicalId: string; aliasId: string | null }>`.
  - `getOrCreateUsernameFixIntent(generation: number, wrongId: string, draft: Omit<UsernameFixRequest, "requestId">): UsernameFixRequest | null | undefined` ve `settleUsernameFixIntent(...)`, `discardUsernameFixIntent(...)`; dönüş anlamları `getOrCreateSaleIntent` ile aynı.
- Davranış: seçim adımı yalnız `conflicts` doluysa çizilir, `preselect` işaretlidir, telefon satırı yoktur; adreste iki metin eşitse "adres satırları farklı" yazar; "Otomatik: …" satırı `automatic`'ten. Onay metni spec §15 Adım 4'ten birebir; varsayılan odak Vazgeç. Gönderimden hemen önce `assertSectionOpen("customers")`. Başarıda `["customer"]`, `["customers"]`, `["search"]`, `["sales-actions"]`, `["customer-balance"]`, `["shipments"]` geçersizlenir, sonra `navigate("/musteriler/" + canonicalId, { replace: true })`.
- Hatalar: `busy` → "Bu müşteri şu an eşitleniyor, birkaç saniye sonra tekrar dene.", aynı gövdeyle yeniden dene; `stale` → "Bilgi değişti; önizlemeyi yenile.", niyet bırakılır, önizleme yeniden okunur ve seçimler sıfırlanır; `not-eligible` → `reasons` metinleri; `already-merged-elsewhere`, `different-license` → spec §6 metni; ağ hatası → niyet belirsiz kalır, "Tekrar dene" aynı `requestId`'yi gönderir.

- [ ] **Step 1: Başarısız testleri yaz**

```tsx
it("çakışma yoksa seçim adımı atlanır; varsa ad soyadda formunki önceden seçili")
it("hiçbir durumda telefon seçimi çizilmez")
it("onay metni dört maddeyi ve S5 cümlesini içerir; siparişsiz T'de taşınma maddesi yok")
it("çift dokunuşta tek istek gider")                                   // Review Focus 3
it("kayıp cevaptan sonra yeniden deneme aynı requestId ve gövdeyle gider") // Review Focus 3
it("busy'de metin çıkar ve yeniden deneme etkindir")
it("stale'de önizleme yeniden okunur, eski sürümle istek gitmez")
it("başarıda R'nin kartına replace ile gider ve altı sorgu ailesi geçersizlenir")
it("customers izni gönderimden önce kapanırsa istek gitmez")
```

- [ ] **Step 2: Doğrula** — Run: `npx vitest run src/api/usernameFixIntent.test.ts src/components/customer/UsernameFixSheet.submit.test.tsx`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `npm run typecheck && npx vitest run src/api src/components/customer src/screens/CustomerDetailScreen.test.tsx`. Expected: PASS.
- [ ] **Step 5: Ekranı sahibe göster** — geliştirme sunucusu, sentetik veri; arama, önizleme (yön uyarılı ve retli), seçim, onay ve kart satırı gerçek ekran görüntüsüyle, tek soru. Metin düzeltmesi isterse aynı görevde.
- [ ] **Step 6: Commit** — `git commit -m "feat(müşteri): çakışma seçimi, onay ve güvenli yeniden deneme"`

---

### Görev 19: S6 gerileme testleri ve anahtar varsayımı denetimi

Üretim kodu yazılmaz; bir test düşerse düzeltme bu görevde yapılır ve commit gövdesinde söylenir.

**Files:**
- Create: `LT/Services/CustomerSync/UsernameFix/UsernameFixRegressionRelationalTests.cs` (**SQL**)
- Modify (yalnız yorum): `LS/Data/LicenseDbContext.cs` (`:1029-1031`, `:1044-1046`), `LS/Services/CustomerSync/CustomerIdentityIndex.cs` (`:18-21`), `LS/Services/Shoppers/ShopperPurgeService.cs` (`:909-915`)
- Test: `OrderDeck.Tests/Storage/CustomerRedirectDifferentKeyTests.cs` (WPF, yerel SQLite)

**Interfaces:**
- Consumes: Görev 7–14'ün bütün davranışı.
- Denetim: "kopyanın anahtarı asılla aynıdır" varsayımı dört yerde okunur (yukarıdaki üçü + WPF `CustomerSyncRepository.cs:494-503` `ReadHolders`). Beklenen sonuç: davranış değişmez, yorumlar "yazım düzeltmede ve '@' ikizinde farklı olabilir" diye düzelir. WPF'te davranış bozuksa masaüstü sürümü gerekir: **dur ve sahibe söyle** (spec bunu öngörmüyor).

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
[Fact] public void Yerel_T_nin_yeni_damgali_adi_ve_grubu_R_nin_taze_damgasini_gecemez() { }
```

- [ ] **Step 2: Koş** — Run: `S(UsernameFixRegression)`; WPF: aynı sarmalayıcıyla `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --nologo --filter "FullyQualifiedName~CustomerRedirectDifferentKey"`. Expected: PASS.
- [ ] **Step 3: Yorumları düzelt, commit** — `git commit -m "test(müşteri): taşınan sipariş, dosya, iade ve stok gerilemeleri"`

---

### Görev 20: Uçtan uca doğrulama ve teslim

**Files:** yok (tohum betiği depoya girmez).

- [ ] **Step 1: Tam takımlar** — `S` biçimiyle süzgeçsiz sunucu takımı; `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj`; panelde `npm run build && npm test`. Expected: PASS.
- [ ] **Step 2: Yerel ortam** — Docker'da **boş** SQL Server, yerel sunucu (`CustomerUsernameFix__Enabled=true`), panel geliştirme sunucusu. Yalnız sentetik tohum; prod verisi ya da kopyası **asla** (KVKK). Tohum spec §18'deki gibi: iki T/R çifti (ikincisinde T siparişli ve iki taraf açık dosyalı), eski yazımla farklı telefonlu form, eski yazımla sohbet hesabı, T'de bakiye, bekleyen Shopper bağı.
- [ ] **Step 3: Üç masaüstü örneği** — uygulama çıktısı üç klasöre kopyalanır; her kopyanın `OrderDeck.App.runtimeconfig.json` dosyasında `configProperties` altına kendi boş kök klasörü `OrderDeck.DocumentsRootOverride` (`OrderDeck.Core/AppPaths.cs:18`), ortamda `ORDERDECK_LICENSE_BASE_URL` yerel sunucu, `ORDERDECK_TRIAL_PROGRAMDATA_PATH` ve `ORDERDECK_TRIAL_REGISTRY_SUBKEY` örneğe özel. Her örnek açılınca veritabanının kendi klasöründe oluştuğu görülmeden devam edilmez: makinenin gerçek `Documents/OrderDeck` klasörüne ve prod sunucuya dokunulmaz.
- [ ] **Step 4: Senaryolar** — panelden düzelt; siparişli T'de önizleme sayıları, yön uyarısı ve iki açık dosya metni; üç örnekte etiketler R'ye geçer; tek kargo kararı iki dosyayı kapatır; çevrimdışı örnek geri gelince yakınsar ve T'nin Id'siyle yazdığı etiket R'ye düşer; boş klasörle yeni bilgisayar formu oynatır, T doğmaz; eski yazımla sohbet satışı ayrı müşteri olur; farklı telefonlu form uyarı çıkarır; Shopper OTP sonrası siparişleri görür; Kaldır; anahtar kapatılınca bağlantı kaybolur, eski yazım satırı kalır.
- [ ] **Step 5: PR'lar (push ve PR sahibin sözüyle)** — sunucu ve panel ayrı, **DRAFT**; #603 (ve panelin eşi) birleşince taban `master`'a çevrilir. Gövdede: göç eklemelidir, yük ölçümü sayıları (Görev 5), okuyucu tablosu (Görev 3), anahtar varsayılan kapalı.
- [ ] **Step 6: Deploy (sahip zamanı söyleyince, yayın dışında)** — (1) sunucu, anahtar kapalı: göç uygulandı, üç tablo boş, itişler 200, kart `usernameFix` null. (2) Panel. (3) Anahtar: VPS `.env`'inde `CustomerUsernameFix__Enabled=true`.
- [ ] **Step 7: Sahibin son kabulü ve gerçek etki** — sahip asıl müşteride önce önizlemeyi denetler, sonra uygular. Salt okunur sorguyla: T'nin `MergedIntoId`'si R; takma ad, düzeltme kaydı, gönderim listesi ve denetim satırı var; T'nin siparişi varsa `Orders.CustomerId` R; 5 dakika sonra T'de bakiye ve referans yok. **Geri dönüş:** anahtar kapatılır; yapılmış birleştirme geri alınamaz, var olan takma adlar Kaldır ile durdurulur.
