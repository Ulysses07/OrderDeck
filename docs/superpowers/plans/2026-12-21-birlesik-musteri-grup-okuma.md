# Birleşik müşteri: bağlı hesaplar her ekranda tek kişi — Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `GroupId` ile bağlı müşteri satırları etiket, sipariş, kargo, iade ve bakiye okuyan her ekranda (WPF, sunucu, panel) tek kişi görünsün; veri taşınmasın, "Ayır" tam geri alma kalsın.

**Architecture:** Kişinin tanımı bugünkü iki kaynakta kalır: WPF'te `PaymentPersonSql.ReadMembers` (`CustomerRepository.GetPerson`), sunucuda `PersonMembership` + `CustomerIdResolver` üstüne kurulan yeni `PersonScopeReader`. Okuma yolları üye kümesiyle (`CustomerId IN …`) okur; kargo dosyası satırda kalır, havuz ve karar kişinindir. İki kural testi (WPF ve sunucu kaynak taraması) tek satırlık okumanın geri gelmesini engeller.

**Tech Stack:** .NET 10 (WPF, ASP.NET Core, EF Core 10, Dapper/SQLite), xUnit + FluentAssertions, Testcontainers SQL Server; panel React 18 + TypeScript 5 + TanStack Query + Vitest.

**Spec:** `docs/superpowers/specs/2026-12-21-birlesik-musteri-grup-okuma-design.md` (bu dalda). Teşhis: `C:/Users/burak/codex-pm/birlesen-musteri/teshis.md`. Satır numaraları `master` `615312ca`'ya (panel `9539cef`) göredir.

## Global Constraints

- Dallar: sunucu + WPF `fix/birlesik-musteri-grup` (`C:/Users/burak/source/repos/LiveDeck/.claude/worktrees/grup-okuma`), panel `fix/birlesik-musteri-grup` (`C:/Users/burak/source/repos/OrderDeck-Mobile/.claude/worktrees/grup-okuma`, `apps/panel`).
- Veri taşınmaz: hiçbir görev `Label.CustomerId`, `Orders.CustomerId`, `Shipment.CustomerId`, `GroupId` ya da `MergedIntoId` yazmaz. Göç yok.
- Sunucu yanıtlarına eklenen her alan isteğe bağlıdır ve kaydın **sonuna** eklenir (`identities`, `memberCount`, `personFiles`, `saleCustomerId`, `poolMode`, satırların `handle`'ı). Panel ve 0.9.15 yokluklarında bugünkü gibi çizer.
- Kill switch ve sürüm kapısı (spec §8): `CustomerPersonScope:Enabled` (varsayılan `true`; kapalıyken her yol bugünkü satır + kopya kümesi) ve `CustomerPersonScope:DesktopMinClientVersion` (varsayılan `"0.9.16"`). Masaüstü komut yolları (`attach-shipment`, `shipment-decision`, Elle gir aday ucu) kişi kapsamını yalnız istemcinin `User-Agent` sürümü bunu karşılıyorsa uygular; bilinmeyen sürüm satır kapsamıdır. Panel yolları yalnız `Enabled`'a bakar. Masaüstünde bayrak yok.
- Tür kuralı (spec §8, §10): WPF depolarının kişi metotları `PaymentPerson` + `PersonSet` alır, sunucunun kişi yüklemeleri `PersonScope` alır; ham Id listesi alan kişi metodu yazılmaz. `new PaymentPerson(` üretimde yalnız `CustomerRepository.cs`'te, `new PersonScope(` yalnız `PersonScope.cs`'te, `PoolScope.Rows(` yalnız `Services/Bank/**` altında.
- Kilit kuralı (spec §7.1): kişi kilitleri tek çağrıda sıralı alınır: `ActionMembers` ∪ {açılan anahtarın ya da hedef dosya sahibinin asıl kaydı}. Kilit altında `ReadAsync(hold: true)`; `MemberKey` ya da `ScopeKey` değiştiyse `stale`. Kilitten sonraki bütün yüklemeler kilit altında okunan kapsamla yapılır.
- Boş dosya kuralı (spec §7.1): bir üyeye dosya yalnız bağlanacak etiketi/siparişi varsa açılır; kişide hiç açık dosya ve bağlanacak etiket yoksa açılan satırın dosyası (bugünkü davranış). Etiketi 0 olan açık dosya dökümlere ve "N açık dosya" sayımına girmez. WPF ve sunucu aynı kuralı uygular.
- Hesap metni WPF'te `CustomerIdentityText.PlatformLabel(platform) + " " + AtHandle` kuralı (`OrderDeck.App/Formatting/CustomerIdentityText.cs:33-49`; YouTube'da kanal kimliği basılmaz, #596). Core ham alanları (`Platform`, `Username`, `DisplayName`, `FullName`) taşır, metni App kurar (`CustomerIdentityText.AccountText`, Görev 11). Sunucuda `CustomerIdentity.HandleOf` (`PanelCustomersController.HandleOf` deseni). Silinmiş hesap "(silinmiş hesap)". Ham `"@" + Username` yazılmaz.
- Para yazımı temsil satırına taşınmaz: iade alacağı, değişim notları ve paket çapası siparişin sahibi üyeye; bakiye anahtarı bugünkü gibi (spec §6, §7.3).
- Kişi eşitliği yalnız `CustomerGroup` / `PersonMembership` kuralıyla: ham `GroupId`, ordinal; SQL'de BIN2 ile daraltma, kesin eşitlik bellekte. SQL içinde `Trim` ya da C# yardımcısı yok. Id listeleri `List<string>.Contains` / `List<Guid>.Contains`; 1000'i aşan liste parçalanır (`ReturnQueries.LoadChunk` deseni).
- "N" hex müşteri anahtarlarının bellekteki karşılaştırması `StringComparer.OrdinalIgnoreCase` (SQL'in varsayılan harmanı harf duyarsız; kilit adı küçük harfe çevrilir, `SalesCommandLock.ShipmentResource`).
- Silinmiş (KVKK) üyeden ad, telefon, adres hiçbir yere taşınmaz. Silinmiş üyenin satırı "(silinmiş hesap)" diye gösterilir.
- Kargo bağlama, Elle gir, iade, iptal ve satış hesabı `ActionMembers` ile çalışır: gruplu kişide canlı üyeler, tek üyeli kişide üyenin kendisi (silinmiş olsa da).
- Testte literal kimlik bilgisi ya da telefon yok: telefon `TestPhone.NewE164()`, Id `Guid.NewGuid().ToString("N")` (CLAUDE.md). Kişisel veri günlüğe yazılmaz; üye sayısı 20'yi aşan kişi yalnız sayıyla günlüğe yazılır.
- Docker açık olmalı (`SqlServerContainerFixture`); kapalıysa LocalDB (`reference_localdb_sql_testleri`).
- Ekran metinleri spec'ten birebir:
  - Birleştirme onayı başlığı **"Müşterileri birleştir"**; metin "Bu hesaplar tek kişi sayılacak. Siparişleri, kargoları, iadeleri ve bakiyesi her ekranda birlikte görünecek."; telefon uyarısı "Dikkat: iki farklı telefon var. Bunlar farklı kişiler olabilir."; adres uyarısı "Dikkat: iki farklı adres var. Kargo yanlış adrese gidebilir."; kara liste bilgisi "Hesaplardan biri kara listede. Birleştirince hepsi kara listeye girer, Ayır bunu geri almaz."; alt metin "Yanlışsa Müşteriler listesindeki Ayır düğmesiyle geri alabilirsin."; düğmeler [Birleştir] [Vazgeç].
  - Döküm (eşik çekmecesi, Dekont Ekle çekmecesi, Elle gir ve banka seçim listesi): "Bu kolide {n} hesabın etiketi var: {Platform @hesap} {adet} · {Platform @hesap} {adet}." (noktayla biter).
  - Eşitlenmemiş üye: "Kişinin bazı hesapları sunucuda henüz eşitlenmedi. Etiketlerin bir kısmı bağlanmadı; eşitleme bitince yeniden dene."
  - Karışık hesaplı iade: "Bu pakette birden çok hesabın siparişi var. Her hesabın ürünlerini ayrı paket olarak kaydet."
  - Bakiye bilgisi: "Diğer hesaplardaki bakiye: {Platform @hesap} {tutar}".
  - Kart açık kargo uyarısı: "Bu kişinin {n} açık kargo dosyası var ({Platform @a}: {adet} etiket, …). Bir sonraki kargo kararı hepsine birden uygulanır."
  - Panel kargo kartı: "Aynı kişinin {n} dosyası birlikte kargolanır: @a {adet} · @b {adet}."
  - Satış çekmecesi: "Satış {Platform @hesap} hesabına yazılır."
- Yayın penceresi (20:00–01:00, yayın günleri) içinde merge, deploy, sürüm yok. Sürüm zamanını sahip söyler. Sıra: ön ölçüm → sunucu deploy → panel deploy → masaüstü 0.9.16.
- Commit mesajı Türkçe, emir kipinde; sona CLAUDE.md'deki `Co-Authored-By` satırı.
- Sahibe sorular (spec "Sahibe sorular") cevaplanmadan değişmeyen davranış: Görev 13'ün bakiye adımı (Step 4) ve Görev 5'in `WpfCustomerProjectionId` değişikliği (A2), Görev 20 (A5). A2 cevaplanana kadar `WpfCustomerProjectionId` bugünkü gibi açılan kaydın asıl kaydıdır. Not: panel listesi kişi başına tek satır döndüğü ve satırın Id'si temsil satırı olduğu için listeden açılan panel kartında anahtar zaten temsil satırıdır; bu A2'de söylenir. Satır kipinde "Diğer hesaplardaki bakiye" her yerde **bakiyesi gösterilen satır dışındaki bütün üyeler** demektir (temsil satırı dışındakiler değil); böylece anahtar hangi satır olursa olsun kişinin bütün bakiyesi görünür. A4 karışık hesaplı iade paketinin reddini sorar (Görev 4 varsayımla yürür). Diğer görevler spec'in bugünkü varsayımıyla yürür. A1 "yalnız elle birleştirilenler" diye cevaplanırsa bu plan durur: kaynak işareti için ayrı görev (şema + senkron alanı + göç) eklenir.

## Review Focus

1. **Harf ve boşluk farklı anahtarlar:** büyük harfli "N" hex `Orders.CustomerId` ya da sonda boşluklu `GroupId` (" g" ≠ "g"). Beklenen: büyük harfli anahtar doğru üyenin dosyasına bağlanır; boşluklu grup ayrı kişidir. Test: Görev 1 ve Görev 2.
2. **Kopya Id'li sipariş gruplu kişide:** siparişin `CustomerId`'si bir üyenin `MergedIntoId` kopyası. Beklenen: sipariş o üyenin (asıl kaydın) dosyasına bağlanır, kopya anahtarlı yeni dosya açılmaz. Test: Görev 2.
3. **GUID'siz yerel müşteri mod On'da Elle gir:** anahtar GUID değil. Beklenen: tek üyeli kapsam, `stale` döngüsü yok. Test: Görev 2 (sunucu) ve Görev 12 (WPF aday kümesi).
4. **Bütün üyeleri silinmiş grup:** beklenen: açılan satır tek eylem üyesidir, çökme ya da boş havuz yok; bugünkü davranış. Test: Görev 1 ve Görev 9.
5. **Kişi kapsamlı karardan sonra Ayır:** iki üyenin açık dosyası birlikte Beklet'e alındı, sonra Ayır. Beklenen: A'nın sonraki kararı B'nin dosyasına dokunmaz. Test: Görev 11.
6. **Olayın kendisi: A'dan (0 etiket) kargo.** Beklenen: A'ya boş dosya açılmaz; B'nin dosyası açılır; kart "2 açık dosya" demez. Test: Görev 2, 11, 13.
7. **Eski masaüstü yeni sunucuda:** 0.9.15 `User-Agent`'ı ile `attach-shipment`/`shipment-decision`. Beklenen: bugünkü satır kapsamı. Test: Görev 2, 3.
8. **Kart B'den açıldı (satır kipi):** beklenen: ana tutar B'nin bakiyesi, "Diğer hesaplardaki bakiye" A'yı listeler, B'yi listelemez. Test: Görev 13, 18.

---

### Görev 0: Ön ölçüm (salt okunur, yalnız sayı)

**Files:** yok (sorgu SSH'ten salt okunur koşulur; sonuç sahibe yalnız sayı olarak raporlanır).

**Interfaces:**
- Produces: altı sayı — gruplu kişi sayısı; iki farklı telefonlu kişi; iki farklı adresli kişi; en büyük grubun üye sayısı; 3'ten büyük grup sayısı; 5'ten büyük grup sayısı. A1 ve Görev 20 (A5) bunu bekler.
- Normalleştirme §9.1'e yakındır (SQL'de birebir değil, sayım içindir): telefon yalnız rakamlar, son 10 hane (`0555…`, `+90555…`, `90 555…` aynı sayılır); adres Türkçe harmanla küçük harf, kırpılmış, art arda boşluklar teklenmiş.

- [ ] **Step 1: Sorguyu yaz**

```sql
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
WITH p AS (
  SELECT LicenseId, GroupId,
         REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Phone,''),' ',''),'+',''),'-',''),'(',''),')',''),'.','') AS Digits,
         LTRIM(RTRIM(LOWER(CONCAT(Address, ' ', District, ' ', City) COLLATE Turkish_CI_AS))) AS A0
  FROM WpfCustomerProjections
  WHERE MergedIntoId IS NULL AND PurgedAt IS NULL
    AND GroupId IS NOT NULL AND LTRIM(RTRIM(GroupId)) <> ''
), m AS (
  SELECT LicenseId, GroupId,
         CASE WHEN LEN(Digits) >= 10 THEN RIGHT(Digits, 10) ELSE NULLIF(Digits, '') END AS Tel,
         -- art arda boşlukları tekle: ' ' → '<>', '><' → '', '<>' → ' '
         NULLIF(REPLACE(REPLACE(REPLACE(A0, ' ', '<>'), '><', ''), '<>', ' '), '') AS Addr
  FROM p
), k AS (
  SELECT LicenseId, GroupId COLLATE Latin1_General_BIN2 AS G,
         COUNT(*) AS Uye,
         COUNT(DISTINCT Tel) AS Telefonlar,
         COUNT(DISTINCT Addr) AS Adresler
  FROM m GROUP BY LicenseId, GroupId COLLATE Latin1_General_BIN2
  HAVING COUNT(*) > 1
)
SELECT
  COUNT(*) AS Kisi,
  SUM(CASE WHEN Telefonlar > 1 THEN 1 ELSE 0 END) AS IkiTelefon,
  SUM(CASE WHEN Adresler > 1 THEN 1 ELSE 0 END) AS IkiAdres,
  MAX(Uye) AS EnBuyukGrup,
  SUM(CASE WHEN Uye > 3 THEN 1 ELSE 0 END) AS UctenBuyuk,
  SUM(CASE WHEN Uye > 5 THEN 1 ELSE 0 END) AS BestenBuyuk
FROM k;
```

- [ ] **Step 2: Salt okunur koş ve yalnız altı sayıyı kaydet**

Run: VPS'te `orderdeck-sqlserver` kabında `sqlcmd` ile, salt okunur oturumda (`reference_orderdeck_vps_access`).
Expected: tek satır, altı tam sayı. Kişisel veri çıktısı yok. `BestenBuyuk > 0` ise A1 sorusuna eklenir.

---

### Görev 1: Sunucu `PersonScope` + temsil satırı aynası + kill switch

**Files:**
- Create: `OrderDeck.LicenseServer/Services/CustomerSync/PersonScope.cs` (kayıt, `PersonScopeReader`, `PersonRepresentativeRule`, `CustomerPersonScopeOptions`)
- Modify: `OrderDeck.LicenseServer/Services/CustomerSync/PersonMembership.cs` (`MemberRow`'a `Phone`)
- Modify: `OrderDeck.LicenseServer/Program.cs` (`builder.Services.Configure<CustomerPersonScopeOptions>(builder.Configuration.GetSection("CustomerPersonScope"))`, `AddScoped<PersonScopeReader>()`). Not: `Configure<T>(string)` diye bir aşırı yükleme yok; yazıldığı gibi derlenmez ve anahtar yapılandırmadan hiç okunmazdı.
- Modify: `OrderDeck.Tests/Customers/PaymentOwnerRuleVectors.json` (`"landline"` telefon sembolü + iki vektör), `OrderDeck.Tests/Customers/PaymentOwnerRuleTests.cs` (sembol eşlemesi)
- Modify: `OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj` (vektör dosyasının bağlantısı, `Link="Customers\PaymentOwnerRuleVectors.json"`)
- Test: `OrderDeck.LicenseServer.Tests/Services/CustomerSync/PersonScopeTests.cs`, `PersonScopeRelationalTests.cs`, `PersonRepresentativeVectorTests.cs`

**Interfaces:**
- Produces:
  - `PersonMembership.MemberRow(Guid Id, bool Purged, string? Phone = null)`; `GroupMembersAsync` `Phone`'u da seçer.
  - `public sealed class CustomerPersonScopeOptions { public bool Enabled { get; set; } = true; public string? DesktopMinClientVersion { get; set; } = "0.9.16"; public bool AllowsDesktop(string? userAgent); }` (`AllowsDesktop`: `Enabled` ve `ClientVersion.IsAtLeast(ClientVersion.FromUserAgent(userAgent), parsed min)`; sürüm ya da alt sınır ayrıştırılamazsa false — `LicensesCustomerBalanceApplyController.cs:1068-1071` deseni).
  - `public sealed record PersonScope(...)` — alanlar: `CanonicalKey`, `GroupId`, `Members` (`MemberRow` listesi), `ActionMembers`, `OrderKeys`, `ActionOrderKeys`, `Representative`, `MemberKey`, `ScopeKey`. Ek üyeler: `bool IsGrouped`; `string? MemberOf(string orderCustomerId)` (sipariş anahtarı → üyenin "N" hex'i, `OrdinalIgnoreCase`; kişide yoksa null). Bütün anahtarlar küçük harf "N" hex; GUID'siz anahtar ham. Yapıcı `internal`; `new PersonScope(` yalnız bu dosyada (Görev 8 tarar).
  - `public sealed class PersonScopeReader(LicenseDbContext db, CustomerIdResolver ids, IOptionsMonitor<CustomerPersonScopeOptions> options, ILogger<PersonScopeReader> log)`:
    - `Task<PersonScope> ReadAsync(Guid licenseId, string anyKey, CancellationToken ct, bool hold = false, string? desktopUserAgent = null)` — `desktopUserAgent` verilirse (masaüstü komut yolu) kişi kapsamı yalnız `AllowsDesktop(desktopUserAgent)` ise; değilse kapalı anahtardaki satır kapsamı.
    - `Task<IReadOnlyDictionary<Guid, Guid>> RepresentativesAsync(Guid licenseId, IReadOnlyCollection<Guid> canonicalIds, CancellationToken ct)` (asıl kayıt → kişinin temsil satırı; toplu, kayıt başına sorgu yok)
  - `public static class PersonRepresentativeRule`: `bool IsValidTrMobile(string? e164)` (Core `PhoneNormalizer.IsValidTr`'nin birebir kopyası, abone 5 ile başlar); `IReadOnlyList<PersonMembership.MemberRow> Order(IEnumerable<PersonMembership.MemberRow>)` (silinmemiş → geçerli cep → `Id.ToString("N")` ordinal); `Guid Pick(IEnumerable<PersonMembership.MemberRow>)`.
- Kurallar: GUID olmayan anahtar ve **sunucunun tanımadığı GUID** (projeksiyon yok) → tek üyeli kapsam (`CanonicalKey = OrderKeys[0] = ActionMembers[0] = Representative = anahtar`), istisna yok. Grupsuz → `ActionMembers = [asıl]` (silinmiş olsa da). Gruplu → `ActionMembers` canlılar; canlı yoksa `[asıl]`. Kapalı anahtarda ya da sürüm kapısında → `Members=[asıl]`, `OrderKeys = asıl ∪ kopyaları`, `Representative = asıl`. `MemberKey` = `ActionMembers` sıralı birleşimi (`|`); `ScopeKey` = `ActionOrderKeys` sıralı birleşimi (arada açılan kopyayı da yakalar). Üye sayısı > 20 ise `log.LogInformation("Büyük kişi: {Count} üye", n)`.

- [ ] **Step 1: Başarısız testleri yaz (InMemory, `PersonScopeTests`)**

```csharp
[Fact] public async Task Olay_fikstur_A_dan_da_B_den_de_ayni_kume()
{   // A: form satırı, telefon var, 0 sipariş. B: sohbet satırı, telefon yok. Aynı GroupId.
    var a = await Read(A); var b = await Read(B);
    a.OrderKeys.Should().BeEquivalentTo(b.OrderKeys);
    a.Representative.Should().Be(A.ToString("N"));   // telefonlu canlı üye
    a.ActionMembers.Should().BeEquivalentTo([A.ToString("N"), B.ToString("N")]);
}
[Fact] public async Task Kopya_Id_si_asil_kayda_cozulur_sonra_grup_genisler() { /* C.MergedIntoId = B; Read(C).OrderKeys ⊇ {A, B, C} */ }
[Fact] public async Task Sonda_bosluklu_GroupId_ayri_kisidir() { /* A "g", B "g " → Read(A).Members.Count == 1 */ }
[Fact] public async Task Guid_olmayan_anahtar_tek_uyeli_kapsamdir() { /* Read("yerel-…") → OrderKeys == ["yerel-…"], Representative aynı */ }
[Fact] public async Task Grupsuz_silinmis_musteri_kendi_eylem_uyesidir() { /* PurgedAt dolu, grupsuz → ActionMembers == [A] */ }
[Fact] public async Task Gruplu_kiside_silinmis_uye_eylem_disinda_tarihte_icindedir() { /* B silinmiş → ActionMembers == [A], OrderKeys ∋ B */ }
[Fact] public async Task Butun_uyeleri_silinmis_grupta_asil_kayit_tek_eylem_uyesidir() { /* ActionMembers == [opened] */ }
[Fact] public async Task Anahtar_kapaliyken_bugunku_satir_ve_kopya_kumesi() { /* Enabled=false → Members.Count == 1, Representative == opened */ }
[Fact] public async Task Sabit_hat_telefonu_temsil_onceligi_vermez() { /* A "+90212…" üretilmiş, B mobil TestPhone → Representative == B */ }
[Fact] public async Task Taninmayan_GUID_tek_uyeli_kapsamdir() { /* projeksiyonu olmayan Guid → OrderKeys == [anahtar], istisna yok */ }
[Fact] public async Task Eski_masaustu_surumu_satir_kapsami_alir() { /* desktopUserAgent "OrderDeck-WPF/0.9.15" → Members.Count == 1; "OrderDeck-WPF/0.9.16" → 2; "" → 1 (ClientVersion.cs:28 deseni) */ }
[Fact] public async Task ScopeKey_yeni_kopyayla_degisir_MemberKey_degismez() { }
[Fact] public void Yapilandirma_bolumu_bagli() { /* "CustomerPersonScope:Enabled=false" içeren IConfiguration ile kurulan DI → options.CurrentValue.Enabled == false */ }
```

- [ ] **Step 2: Vektör aynası testini yaz (`PersonRepresentativeVectorTests`)**

`PaymentOwnerRuleVectors.json`'u çıktı dizininden okur; yalnız bütün üyeleri GUID ("c" ile başlamayan) ve `platform`/`username` "ok" olan vektörleri koşar; sembolleri `valid → TestPhone.NewE164()`, `invalid → TestPhone.Digits(7)`, `landline → "+90212" + 7 rastgele hane`, `none → null` eşler; `PersonRepresentativeRule.Pick(...).ToString("N")` `owner` ile eşit. Vektöre iki yeni vaka ekle: `sabit_hat_telefonsuz_sayilir` (landline + none → küçük Id) ve `mobil_sabit_hatti_yener` (landline + valid → valid). WPF `PaymentOwnerRuleTests` aynı sembolü aynı biçimde eşler.

- [ ] **Step 3: Testlerin başarısız olduğunu doğrula**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~PersonScope|FullyQualifiedName~PersonRepresentative"`
Expected: FAIL, `PersonScopeReader` tanımlı değil.

- [ ] **Step 4: `PersonScope.cs`'i yaz, `MemberRow`'u genişlet, `Program.cs`'e kaydet**

Adımlar spec §8: `CanonicalHexOfAsync` → baş satırın `GroupId`'si (`WithHoldLock(hold)`) → `GroupMembersAsync(…, hold)` → `CopiesOfAsync(members)` → kopya→asıl eşlemesi için `CanonicalOfAsync(copies)`. `RepresentativesAsync`: kanonikleri tek sorguda `GroupId` ile oku, gruplu olanların üyelerini tek `GroupId IN` sorgusuyla oku (bellekte ordinal), `Pick`.

- [ ] **Step 5: Gerçek SQL Server çevirisini sına (`PersonScopeRelationalTests`, `[Collection(SqlServerCollection.Name)]`)**

```csharp
[Fact] public async Task ReadAsync_ve_RepresentativesAsync_gercek_SQL_de_cevrilir_ve_ayni_sonucu_verir() { /* Olay fikstürü + kopya; InMemory sonucuyla eşit */ }
[Fact] public async Task Bin_iki_yuz_uyeli_grup_parcalanarak_okunur() { /* 1200 üye; istisna yok, OrderKeys.Count == 1200 */ }
```

- [ ] **Step 6: Bütün testleri koş**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~PersonScope|FullyQualifiedName~PersonRepresentative|FullyQualifiedName~PersonMembership|FullyQualifiedName~PersonBalance"` ve `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~PaymentOwnerRule"`
Expected: PASS.

- [ ] **Step 7: Commit** — `git commit -m "feat(sunucu): kişi kapsamı (PersonScope) ve temsil satırı aynası"`

---

### Görev 2: Sunucu kargo bağlama ve Elle gir adayları kişi kapsamında

**Files:**
- Modify: `OrderDeck.LicenseServer/Services/Sync/Commands/SalesCommandScope.cs` (`AttachCandidates`, `LoadAttachCandidatesAsync`, `LoadOpenShipmentsAsync` için `PersonScope` alan aşırı yüklemeler; komutun `User-Agent`'ı için `ClientUserAgent`)
- Modify: `OrderDeck.LicenseServer/Services/Sync/Commands/AttachShipmentCommandHandler.cs`, `ShipmentBindCore.cs` (boş dosya kuralı)
- Modify: `OrderDeck.LicenseServer/Controllers/Licenses/LicensesSalesController.cs` (Elle gir aday ucu :300-362; komut ucunun `User-Agent`'ını kapsama taşıma — başlık bugün `_replicas.AcceptAsync`'e zaten gidiyor, `:928`; uygulayıcı komut yolunda `SalesCommandScope`'a nasıl ulaştığını okur)
- Test: `OrderDeck.LicenseServer.Tests/Controllers/Licenses/SalesCommandsRelationalTests.PersonShipments.cs`, `ManualShipmentCandidatesTests.cs` (yeni vakalar)

**Interfaces:**
- Consumes: `PersonScopeReader.ReadAsync`, `PersonScope.ActionMembers/ActionOrderKeys/MemberOf/MemberKey/ScopeKey` (Görev 1).
- Produces:
  - `internal static IQueryable<Order> SalesCommandScope.AttachCandidates(LicenseDbContext db, Guid licenseId, Guid replicaId, PersonScope person)` (süzgeç `person.ActionOrderKeys`); bugünkü tek anahtarlı sürüm yalnız sürüm kapısının satır kapsamı için kalır ve `PersonScope` üzerinden çağrılır.
  - `Task<IReadOnlyList<Order>> SalesCommandScope.LoadAttachCandidatesAsync(PersonScope person, CancellationToken ct)`
  - `Task<IReadOnlyList<Shipment>> SalesCommandScope.LoadOpenShipmentsAsync(PersonScope person, CancellationToken ct)`
  - `string? SalesCommandScope.ClientUserAgent` (masaüstü komutunun başlığı; yoksa "").
  - `attach-shipment` yük sözleşmesi değişmez. Yanıt bağlanan **bütün** dosyaları taşır (istemci yanıtın dosyalarını yerele yazar, `SalesCommandClient.cs:139`).
- Akış (handler): `ReadAsync(…, desktopUserAgent: scope.ClientUserAgent ?? "")` → `SalesCommandLock.AcquireShipmentsAsync(db, licenseId, person.ActionMembers ∪ {person.CanonicalKey})` (tek çağrı; açılan anahtar silinmiş üye ya da kopya olsa da kilitlenir) → `ReadAsync(hold: true, …)`; `MemberKey` ya da `ScopeKey` değiştiyse `SalesCommandRejection.Stale("Kişinin hesapları bu arada değişti.")` → **bundan sonra yalnız kilit altında okunan kapsam kullanılır** → açık dosyalar `LoadOpenShipmentsAsync(person)` (adaylardan ÖNCE, jeton sırası) → adaylar `LoadAttachCandidatesAsync(person)` → `expected`/alt küme denetimi bugünkü gibi kişi kümesinde → bağlanacaklar `person.MemberOf(o.CustomerId)` ile üyeye bölünür → yalnız siparişi olan her üye için `ShipmentBindCore.BindAsync(scope, member, openOfMember, ordersOfMember, proposedFor(member), replica, ct)`.
- Dosya Id'leri ve boş dosya kuralı: `proposedShipmentId` bu komutun açtığı ilk dosyaya verilir (açılan üyeye dosya açılıyorsa ona; değilse üye sırasındaki ilk yeni dosyaya); öbür yeni dosyalar `Guid.NewGuid()`. Hiçbir üyenin bağlanacak siparişi ve kişide hiç açık dosya yoksa açılan üyeye `proposedShipmentId` ile boş dosya açılır (bugünkü davranış); kişide açık dosya varsa boş dosya açılmaz. Yanıtın `ShipmentId`'si açılan üyenin dosyası; yoksa bu komutun bağladığı en yeni dosya; o da yoksa kişinin en yeni açık dosyası. `Pool` ve `PoolShipmentIds` kişinin bütün açık dosyalarıdır.
- Elle gir aday ucu: `ReadAsync(…, desktopUserAgent: Request.Headers.UserAgent.ToString())`; kanıt kümesi `AttachCandidates(…, person)`; tavan kişi kümesine uygulanır; `hasCustomer` "kişide canlı bir üye var" olur; `PersonOfAsync` + `WithCopiesAsync` yolu kaldırılır: ödeme kanıtı (`ReadOrderProofAsync`) `person.OrderKeys` ile, ön işaret (`CanSuggestManualShipmentAsync`) **`person.ActionOrderKeys`** ile (bugünkü `lookup` silinmiş üyeleri de içerir ve silinmiş üyenin açık siparişi varken ön işaret hep kapanırdı, `LicensesSalesController.cs:338-362`).

- [ ] **Step 1: Başarısız testleri yaz (gerçek SQL, `SalesCommandsRelationalTests.PersonShipments`)**

```csharp
[Fact] public async Task Attach_A_dan_gonderilince_B_nin_siparisleri_B_nin_dosyasina_baglanir()
{   // A: 0 sipariş; B: 3 bağsız sipariş; aynı GroupId. expected = B'nin 3 siparişi.
    result.Status.Should().Be(200);
    shipments.Should().ContainSingle(s => s.CustomerId == B.ToString("N")).Which.Id.Should().Be(proposed); // ilk yeni dosya önerilen Id'yi alır
    shipments.Should().NotContain(s => s.CustomerId == A.ToString("N"));                                   // A'ya boş dosya açılmaz
    orders.Should().OnlyContain(o => o.ShipmentId == proposed);
    result.ShipmentId.Should().Be(proposed);
    result.Pool.Should().Be(orders.Sum(o => o.Price));
}
[Fact] public async Task Kiside_hic_siparis_ve_dosya_yoksa_acilan_uyeye_bos_dosya_acilir() { /* bugünkü davranış */ }
[Fact] public async Task Kisi_kumesini_bilmeyen_016_istemci_stale_alir_ve_kisi_kumesini_gorur() { /* UA 0.9.16, expected=[] → 409 stale, candidates = B'nin 3 siparişi */ }
[Fact] public async Task Surum_0915_istemci_bugunku_satir_kapsamini_alir() { /* UA 0.9.15, A'dan attach → B'nin siparişleri aday değil; 200, bağlanan yok */ }
[Fact] public async Task Hedef_anahtari_silinmis_uye_olsa_da_kilitlenir() { /* açılan anahtar grubun silinmiş üyesi → kilit kaynakları ∋ ship:{o üye} */ }
[Fact] public async Task Kilit_altinda_yeni_kopya_acilirsa_stale() { /* ön okumadan sonra B'ye kopya eklenir → ScopeKey farklı → stale */ }
[Fact] public async Task Kopya_Id_li_siparis_asil_uyenin_dosyasina_baglanir() { /* sipariş CustomerId = B'nin kopyası C → dosya CustomerId == B */ }
[Fact] public async Task Buyuk_harfli_anahtarli_siparis_dogru_uyeye_baglanir() { /* Orders.CustomerId = B.ToString("N").ToUpperInvariant() */ }
[Fact] public async Task Silinmis_uyenin_siparisi_gruplu_kiside_baglanmaz() { /* B silinmiş → aday değil */ }
[Fact] public async Task Ayir_sonrasi_attach_yalniz_kendi_satirini_baglar() { /* GroupId=null sonra A'dan attach → B'ye dokunmaz */ }
[Fact] public async Task Anahtar_kapaliyken_bugunku_davranis() { /* Enabled=false → A'dan attach B'yi görmez */ }
```

`ManualShipmentCandidatesTests`'e: `Kisi_kumesi_aday_doner`, `Guid_olmayan_anahtar_tek_satirdir` (GUID'siz anahtarla 200, yalnız o anahtarın siparişleri), `Silinmis_uyenin_acik_siparisi_on_isareti_kapatmaz` (gruplu kişide silinmiş B'nin bağsız siparişi var, A'nın adayları tam → `canSuggest == true`), `Surum_0915_satir_adaylari_alir`.

- [ ] **Step 2: Başarısız olduğunu doğrula**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~PersonShipments|FullyQualifiedName~ManualShipmentCandidates"`
Expected: FAIL (B'nin siparişleri aday değil).

- [ ] **Step 3: Aşırı yüklemeleri, handler'ı ve aday ucunu uygula**

`AttachShipmentCommandHandler` ctor'u `PersonScopeReader`'ı da alır (DI kaydı `Program.cs`'teki handler kaydına göre güncellenir).

- [ ] **Step 4: Testleri ve mevcut kargo testlerini koş**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~SalesCommandsRelationalTests|FullyQualifiedName~ManualShipmentCandidates|FullyQualifiedName~ShippingStep"`
Expected: PASS.

- [ ] **Step 5: Commit** — `git commit -m "feat(sunucu): attach-shipment ve Elle gir adayları kişi kapsamında"`

---

### Görev 3: Sunucu kargo kararı kişi havuzunda; banka eşik sorusu kişi havuzundan

**Files:**
- Modify: `OrderDeck.LicenseServer/Services/Sync/Commands/ShipmentDecisionCore.cs` (`PoolScope`), `ShipmentDecisionCommandHandler.cs`
- Modify (karar çağrı imzası, davranış aynı): `Services/Bank/Shipping/PaymentShipmentStepRunner.cs:997`, `Services/Bank/Shipping/ShippingStepDecisionService.cs:653`
- Modify (eşik sorusu): `Services/Bank/Shipping/PaymentShipmentStepRunner.cs:1022-1028` (`AsksThresholdAsync`), `ShippingStepDecisionService.cs` içindeki eşik okumaları (:416, :505, :656 civarı; uygulayıcı her birinin eşik mi karar mı olduğunu okur)
- Test: `OrderDeck.LicenseServer.Tests/Controllers/Licenses/SalesCommandsRelationalTests.PersonShipments.cs` (karar vakaları), `Services/Bank/Shipping/ShipmentDecisionEffectsTests.cs` (satır kapsamı korunur), `Services/Bank/Shipping/PaymentShipmentStepRunnerTests.cs` (eşik)

**Interfaces:**
- Consumes: Görev 1, `SalesCommandScope.LoadOpenShipmentsAsync(PersonScope, ct)` (Görev 2).
- Produces:
  - `public sealed class PoolScope` — `static PoolScope Person(PersonScope person)` ve `static PoolScope Rows(string customer, string targetCustomer)` (banka satır yolu; bugünkü `LoadOpenShipmentsAsync(customer, target.CustomerId)` eşdeğeri). `Rows(` yalnız `Services/Bank/**`'te çağrılır (Görev 8 tarar).
  - `public static Task<Result> ShipmentDecisionCore.ApplyAsync(SalesCommandScope scope, PoolScope pool, Shipment target, string decision, CancellationToken ct)`. `Person` havuzu `person.ActionOrderKeys ∪ {target.CustomerId}`.
  - Handler: dosyanın müşterisi (`PeekShipmentCustomerAsync`) → `owner = CanonicalHexOfAsync(...)` → `ReadAsync(licenseId, owner, ct, desktopUserAgent: scope.ClientUserAgent ?? "")` → **tek çağrıda** `AcquireShipmentsAsync(person.ActionMembers ∪ {owner})` (bugün `owner` kilitleniyor, `ShipmentDecisionCommandHandler.cs:97-99`; hedef grubun silinmiş üyesinde ya da kopya anahtardaysa da kilit kalır) → `ReadAsync(hold: true, …)` + `MemberKey`/`ScopeKey` denetimi → hedef yükle/denetle → `ApplyAsync(scope, PoolScope.Person(person), …)`. `ShipmentStatusChangedCustomers` = kararın uygulandığı dosyaların asıl müşterileri.
  - Banka eşik sorusu: `AsksThresholdAsync` havuzu = adımın satırının açık dosyaları ∪ dosya ∪ **kişinin canlı üyelerinin açık dosyaları** (`PersonScopeReader.ReadAsync(licenseId, step customer)` + `LoadOpenShipmentsAsync(person)`; salt okuma, kilit eklenmez, `Enabled=false` iken bugünkü satır havuzu). Banka **kararı** `PoolScope.Rows` ile satırda kalır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Karar_kisinin_butun_canli_uyelerinin_acik_dosyalarina_uygulanir() { /* A'nın ve B'nin Pending dosyası; A'nın dosyasına Hold → ikisi Held; DecidedShipmentIds iki dosya */ }
[Fact] public async Task Silinmis_uyenin_dosyasi_havuza_girmez() { /* B silinmiş → B'nin dosyası Pending kalır */ }
[Fact] public async Task Silinmis_uyenin_dosyasina_karar_sahibinin_kilidini_alir() { /* hedef silinmiş B'nin dosyası → kilit kaynakları ∋ ship:{B} */ }
[Fact] public async Task Ayir_sonrasi_karar_yalniz_kendi_satirinin_dosyalarina() { /* Review Focus 5: GroupId=null → A'ya ShipNow, B'nin dosyası Held kalır */ }
[Fact] public async Task Surum_0915_karari_satir_kapsaminda() { /* UA 0.9.15 → yalnız hedefin satırının dosyaları */ }
```

`ShipmentDecisionEffectsTests`'e: `Banka_adimi_karari_satir_kapsaminda_kalir` (gruplu kişide banka kararı yalnız adımın satırının dosyalarını kapatır). `PaymentShipmentStepRunnerTests`'e: `Banka_esik_sorusu_kisi_havuzundan` (A'nın dosyası eşiğin altında, A+B üstünde → `Threshold` sorulur), `Anahtar_kapaliyken_banka_esigi_satir_havuzundan`.

- [ ] **Step 2: Başarısız olduğunu doğrula** — Run: aynı filtre + `FullyQualifiedName~ShipmentDecisionEffects|FullyQualifiedName~PaymentShipmentStepRunner`. Expected: FAIL (B'nin dosyası Pending kalıyor; banka eşiği sorulmuyor).

- [ ] **Step 3: Çekirdeği, handler'ı ve banka eşik okumasını uygula**

- [ ] **Step 4: Koş** — Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~SalesCommandsRelationalTests|FullyQualifiedName~ShipmentDecision|FullyQualifiedName~PaymentShipmentStep|FullyQualifiedName~ShippingStep"`. Expected: PASS.

- [ ] **Step 5: Commit** — `git commit -m "feat(sunucu): masaüstü kargo kararı kişi havuzunda; banka eşiği kişiden, kararı satırda"`

---

### Görev 4: Sunucu iade (arama, seçenekler, değişim notları, kayıt) kişi kapsamında

**Files:**
- Modify: `OrderDeck.LicenseServer/Services/Returns/ReturnQueries.cs` (`SearchCustomersAsync`, `OptionsAsync`, `PendingExchangesAsync`), `ReturnService.cs` (:183-300 `StageAsync`), `ReturnNotificationJob.cs` (:304-318 `RecipientAsync`)
- Modify: `OrderDeck.LicenseServer/Services/Returns/ReturnContracts.cs` (`ReturnCustomerDto`'ya sona `int? MemberCount = null`; seçenek siparişi kaydına sona `string? Handle = null`; ikisi de `WhenWritingNull`; `CodeMixedAccounts = "return-mixed-accounts"`)
- Test: `OrderDeck.LicenseServer.Tests/Services/Returns/ReturnPersonScopeTests.cs`, `ReturnServiceTests.cs`, `ReturnNotificationJobTests.cs` (yeni vakalar)

**Interfaces:**
- Consumes: Görev 1.
- Produces:
  - Arama: aday asıl kayıtlar `RepresentativesAsync` ile temsil satırına indirgenir; kişi başına tek satır, `CustomerId = Representative`, ad temsil satırından, `MemberCount` > 1 ise dolu. Canlı üyesi olmayan kişi dönmez (bugünkü silinmiş süzgecinin kişi hâli).
  - `OptionsAsync`: tek üyeli silinmiş kişi bugünkü gibi boş döner; değilse siparişler `scope.ActionOrderKeys`'ten (parçalı), `ReturnOptionsDto.CustomerId = Guid.Parse(scope.Representative)` (kişiyi tanıtır, çapa değildir). `ActionMembers.Count > 1` ise her siparişte `Handle` (sahibi üyenin `HandleOf`'u).
  - `PendingExchangesAsync(customerId)`: süzgeç `scope.OrderKeys` (Guid'e çevrilmiş).
  - Kayıt (spec §7.3):
    1. `request.CustomerId` kişiye çözülür (`ReadAsync`), sonra ön okuma (bugünkü `preview`).
    2. **Tek kilit çağrısı:** `StockCancellationPolicy.LockCustomersAsync(db, licenseId, preview müşterileri ∪ scope.ActionMembers ∪ {scope.CanonicalKey}, dosyalar, ct)`. İkinci bir `AcquireShipmentsAsync` çağrısı yok: aynı kilitleri iade ile bağlama ters sırayla alır, 5 sn sonra ikisi de `stale` olurdu (`StockCancellationPolicy.cs:242-252`).
    3. Kilit altında `ReadAsync(hold: true)`; `MemberKey`/`ScopeKey` eşit değilse `ReturnConflictException(CodeStale, "Müşteri kaydı bu arada değişti; yeniden deneyin.")`.
    4. Her satırın sahibi `owner = scope.MemberOf(order.CustomerId)` ve `owner ∈ ActionMembers`; değilse bugünkü "Sipariş bu müşterinin değil."
    5. Satırların sahipleri birden fazlaysa `ReturnConflictException(CodeMixedAccounts, "Bu pakette birden çok hesabın siparişi var. Her hesabın ürünlerini ayrı paket olarak kaydet.")` (A4 varsayımı).
    6. **Çapa = tek sahip** (`batch.WpfCustomerId = owner`); alacak (`ReturnBalanceWriter`), değişim notları ve paket buna yazılır. Bugünkü "asıl kayıt silinmemiş" denetimi çapaya uygulanır.
  - İade mesajı alıcısı: önce çapanın geçerli ve WhatsApp izinli telefonu; yoksa `PersonScopeReader.ReadAsync(batch.WpfCustomerId)`'nin canlı üyelerinden `PersonRepresentativeRule.Order` sırasıyla ilk geçerli ve izinli telefon. Silinmiş üyeden asla. `Recipient.CustomerId` telefonun alındığı üye.
- Yorumdaki "aynı kişi grubundaki ayrı müşteriler taranmaz" cümlesi (`ReturnQueries.cs:129`) kaldırılır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public async Task Telefonla_arama_kisiyi_tek_satir_temsil_Id_siyle_doner() { /* A'nın telefonuyla ara → tek satır, CustomerId == A (temsil), MemberCount == 2 */ }
[Fact] public async Task A_dan_acilan_secenekler_B_nin_kargolanmis_siparislerini_listeler() { /* Options(A).Orders.Count == B'nin 3 kargolanmış siparişi; CustomerId == A; her satırda Handle == "@b" */ }
[Fact] public async Task Kayit_B_nin_siparisini_B_ye_capalar() { /* Record(customerId: A, lines: B'nin siparişi) → batch.WpfCustomerId == B; alacak defteri satırı WpfCustomerId == B */ }
[Fact] public async Task Ayir_sonrasi_alacak_ve_paket_B_de_kalir() { /* Record sonra UnmergeGroup → B'nin bakiyesi alacak kadar, A'nın 0 */ }
[Fact] public async Task Iki_hesabin_siparisi_tek_pakette_reddedilir() { /* A'nın ve B'nin siparişi → CodeMixedAccounts, hiçbir şey yazılmaz */ }
[Fact] public async Task Kilit_altinda_uyelik_degisirse_stale() { /* ön okumadan sonra Ayır → CodeStale */ }
[Fact] public async Task Kilitler_tek_cagride_alinir() { /* kilit kaynakları sıralı ve ActionMembers ∪ önizleme müşterilerini içerir */ }
[Fact] public async Task Gruplu_kiside_silinmis_uyenin_siparisi_secenek_degil() { }
[Fact] public async Task Tek_uyeli_silinmis_musteri_bugunku_gibi_bos_doner() { }
// ReturnNotificationJobTests
[Fact] public async Task Capa_telefonsuzsa_kisinin_izinli_telefonuna_gider() { /* çapa B telefonsuz, A izinli → alıcı A */ }
[Fact] public async Task Silinmis_uyenin_telefonu_kullanilmaz() { }
```

- [ ] **Step 2: Başarısız olduğunu doğrula** — Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~Return"`. Expected: FAIL.
- [ ] **Step 3: Uygula** (gerçek SQL çevirisi için `ReturnPersonScopeTests`'in seçenek ve kayıt vakaları `[Collection(SqlServerCollection.Name)]` altında bir kez daha koşar).
- [ ] **Step 4: Koş** — aynı filtre. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(iade): arama ve seçenek kişi kapsamında; paket siparişin hesabına çapalanır"`

---

### Görev 5: Sunucu panel müşteri listesi ve kartı kişi kapsamında

**Files:**
- Create: `OrderDeck.LicenseServer/Services/CustomerSync/PersonIndex.cs` (bellekte kişi eşlemesi; saf)
- Modify: `OrderDeck.LicenseServer/Controllers/Panel/PanelCustomersController.cs` (liste :118-290, kart :447-610, DTO'lar :49-115)
- Modify: `OrderDeck.LicenseServer/Controllers/Panel/PanelCustomerBalanceController.cs` (`BalanceDetailsResponse`'a sona `bool? PoolMode = null`)
- Test: `OrderDeck.LicenseServer.Tests/Services/CustomerSync/PersonIndexTests.cs`, `Controllers/Panel/PanelCustomersControllerTests.cs`, `PanelCustomerBalanceControllerTests.cs`

**Interfaces:**
- Consumes: `PersonRepresentativeRule`, `CustomerPersonScopeOptions`, `PersonScopeReader.ReadAsync` (Görev 1).
- Produces:
  - `public sealed record PersonIndexRow(Guid Id, Guid LicenseId, string? GroupId, DateTimeOffset? PurgedAt, string? Phone)`
  - `public sealed class PersonIndex`: `static PersonIndex Build(IEnumerable<PersonIndexRow> rows, IReadOnlyDictionary<Guid, Guid> copyToTarget, bool enabled)`; `string KeyOf(Guid licenseId, string customerKey)` (gruplu: `"{lisans:N}|grp:{GroupId}"`, grupsuz/GUID'siz: `"{lisans:N}|id:{asıl}"`); `string RepresentativeOf(string personKey)`; `int MemberCountOf(string personKey)`.
  - `CustomerListItem`'a sona `int? MemberCount = null`.
  - `CustomerSummaryDto`'ya sona `IReadOnlyList<CustomerIdentityDto>? Identities = null`; `public sealed record CustomerIdentityDto(string CustomerId, string Platform, string? Handle, bool Purged)` (silinmiş üyede `Handle = null`).
- Liste: SQL `GroupBy(o => new { o.LicenseId, o.CustomerId })`; grup haritası için süzgeçsiz projeksiyon okuması (`Id, LicenseId, GroupId, PurgedAt, Phone`) + kopya eşlemesi (`IgnoreQueryFilters`, `MergedIntoId != null`, `Id → MergedIntoId`, zincir bellekte en çok 3 adım); toplamlar kişide toplanır **süzgeçlerden önce**; `Id = Representative`; ad temsil satırının projeksiyonundan (`ResolveDisplayName`), boşsa sahip sırasındaki ilk canlı üyeden; siparişsiz kayıtlı kişi, platform süzgeci açıkken, üyelerinden biri platforma uyuyorsa eklenir. İmleç biçimi değişmez (Id alanı temsil satırı; spec §13 uygulayıcı kararı).
- Kart: GUID'li Id → `LocateForTenantAsync` → `ReadAsync`; istatistik, ilk/son, son 20 ve aktif kargolar (`:561-566`) `scope.OrderKeys` ile (kopyalar dahil); yanıtın `CustomerId` alanı `scope.Representative`; `WpfCustomerProjectionId` A2 cevaplanana kadar açılan kaydın asıl kaydıdır (bugünkü). Not: listenin satır Id'si temsil satırı olduğu için listeden açılan kartta bu zaten temsil satırıdır (spec §6); A2 "temsil satırı" derse yalnız arama/yer imi gibi başka girişlerden açılan kart değişir (test `Kart_bakiye_anahtari_temsil_satiri` A2'den sonra eklenir). `Identities` üyelerden; `CustomerId` "N" hex, `Handle` `HandleOf` ile. GUID'siz Id bugünkü yolda kalır.
- Bakiye: `PoolMode` iki kipte de dolu (`true` havuz, `false` satır). `members[]` bugünkü gibi bütün üyeleri döner; "öbür bakiyeler" süzgeci panelin işidir (Görev 18).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// PersonIndexTests (saf)
[Fact] public void Kopya_anahtari_asil_uyenin_kisisine_duser() { }
[Fact] public void Iki_lisansta_ayni_GroupId_iki_ayri_kisidir() { }
[Fact] public void Anahtar_kapaliyken_her_satir_kendi_kisisidir() { }
// PanelCustomersControllerTests
[Fact] public async Task Liste_olay_fiksturunu_tek_satir_toplamla_doner() { /* tek satır, Id == A, OrderCount == 3, MemberCount == 2 */ }
[Fact] public async Task Min_siparis_suzgeci_kisi_toplamina_uygulanir() { /* A 1, B 2 sipariş; minOrders=3 → kişi listede */ }
[Fact] public async Task Platform_suzgeci_aciksa_grup_haritasi_yine_tamdir() { /* platforms=instagram, A youtube B instagram → tek satır, Id == temsil */ }
[Fact] public async Task Kart_B_den_ve_kopyadan_acilinca_ayni_kisi() { /* Get(B), Get(C kopya) → aynı OrderCount, CustomerId == A, Identities.Count == 2 */ }
[Fact] public async Task Kart_A_dan_acilinca_B_nin_aktif_kargolarini_gosterir() { /* B'nin Pending dosyası → Get(A).ActiveShipments.Count == 1, ActiveShipmentCount == 1 */ }
[Fact] public async Task Kart_bakiye_anahtari_acilan_kaydin_asil_kaydi() { /* A2 açıkken: Get(B).WpfCustomerProjectionId == B */ }
[Fact] public async Task Kart_silinmis_uyenin_tanitici_gostermez() { }
// PanelCustomerBalanceControllerTests
[Fact] public async Task Satir_kipinde_PoolMode_false_doner() { }
```

- [ ] **Step 2: Başarısız olduğunu doğrula** — Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~PersonIndex|FullyQualifiedName~PanelCustomers|FullyQualifiedName~PanelCustomerBalance"`. Expected: FAIL.
- [ ] **Step 3: Uygula** (listenin SQL'i gerçek SQL Server'da bir kez: `PanelCustomersControllerTests`'e `[Collection(SqlServerCollection.Name)]` altında `Liste_gercek_SQL_de_cevrilir`).
- [ ] **Step 4: Koş** — aynı filtre. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel-api): müşteri listesi ve kartı kişi kapsamında"`

---

### Görev 6: Sunucu yayın dışı satış eylemleri ve toplu iptal kişi kapsamında; `saleCustomerId`

**Files:**
- Create: `OrderDeck.LicenseServer/Services/CustomerSync/SaleAccountRule.cs`
- Modify: `OrderDeck.LicenseServer/Controllers/Panel/PanelOffBroadcastSalesController.cs` (`SalesActionsDto` sona `string? SaleCustomerId = null`; `SalesActions` :159-200)
- Modify: `OrderDeck.LicenseServer/Services/Sync/Commands/CancelUnshippedCommandHandler.cs` (:96-110)
- Test: `OrderDeck.LicenseServer.Tests/Services/CustomerSync/SaleAccountRuleTests.cs`, `Controllers/Panel/PanelOffBroadcastSalesControllerTests.cs`, `Services/Sync/CancelUnshippedRelationalTests.cs`

**Interfaces:**
- Consumes: Görev 1.
- Produces: `public static string SaleAccountRule.Pick(PersonScope scope, IReadOnlyDictionary<string, DateTimeOffset> lastOrderAtByMember, string openedMember)` — adaylar `scope.ActionMembers`; son siparişi (`AddedAt`) en yeni olan; eşitlikte `PersonRepresentativeRule.Order` sırası; hiç sipariş yoksa `openedMember` aday ise o, değilse `scope.Representative`. `lastOrderAtByMember` sipariş anahtarlarından `MemberOf` ile üyeye toplanır; **iptal edilmiş (`CancelledAt`), geçici yedek (`IsTentativeBackup`) ve kargo ücreti (`IsShippingFee`) siparişleri sayılmaz** (WPF aynasıyla aynı süzgeç, Görev 9).
- `sales-actions`: aday listesi `scope.ActionOrderKeys`; `SaleCustomerId` = `Pick`; `ActionMembers.Count > 1` ise her iptal satırında sona isteğe bağlı `Handle` (`HandleOf`). `off-broadcast-sales` sözleşmesi değişmez.
- `cancel-unshipped`: kişi kümesi `scope.ActionOrderKeys` (ham anahtar dahil, `OrdinalIgnoreCase`); kilit tek çağrıda `AcquireShipmentsAsync(scope.ActionMembers ∪ {scope.CanonicalKey})`; iptal siparişin kendi satırında kalır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public void Son_siparisi_en_yeni_uye_satis_hesabidir() { }
[Fact] public void Siparis_yoksa_acilan_uye_sonra_temsil() { }
[Fact] public void Silinmis_uye_satis_hesabi_olmaz() { }
[Fact] public void Iptal_yedek_ve_kargo_ucreti_son_siparis_sayilmaz() { /* A'nın en yeni siparişi iptal → B seçilir */ }
[Fact] public async Task Sales_actions_A_dan_B_nin_iptal_edilebilir_satirlarini_ve_saleCustomerId_B_yi_doner() { /* satırlarda Handle == "@b" */ }
[Fact] public async Task Toplu_iptal_A_dan_B_nin_satirini_iptal_eder() { /* CancelUnshippedRelationalTests; SelectionChanged değil */ }
```

- [ ] **Step 2: Başarısız olduğunu doğrula** — Run: `--filter "FullyQualifiedName~SaleAccountRule|FullyQualifiedName~PanelOffBroadcastSales|FullyQualifiedName~CancelUnshipped"`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre + `FullyQualifiedName~OffBroadcastEndToEnd`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(yayın-dışı): satış eylemleri kişi kapsamında, satış hesabı sunucudan"`

---

### Görev 7: Sunucu panel kargo dosyalarına `personFiles`

**Files:**
- Modify: `OrderDeck.LicenseServer/Controllers/Panel/PanelShipmentsController.cs` (`ShipmentDto` sona `IReadOnlyList<PersonFileDto>? PersonFiles = null`, `WhenWritingNull`)
- Test: `OrderDeck.LicenseServer.Tests/Controllers/Panel/PanelShipmentsControllerTests.cs`

**Interfaces:**
- Consumes: Görev 1.
- Produces: `public sealed record PersonFileDto(Guid ShipmentId, string? Handle, int LabelCount)`. Pending/Held dosyada, kişinin canlı üyelerinin **etiketi olan** açık dosyaları birden fazlaysa dolar (yoksa null). `LabelCount` = dosyaya bağlı, iptal edilmemiş, kargo ücreti olmayan sipariş sayısı; 0 olan dosya listeye girmez. `Handle` `HandleOf` ile. Sayfa başına sabit sayıda toplu sorgu (≤5), satır başına sorgu yok. `customerId` süzgeci (:98-102) değişmez; kural testinin izin listesine yalnız o **metot ve satır** girer, dosyanın tamamı değil (yeni `personFiles` kodu taranır).

- [ ] **Step 1: Başarısız test yaz** — `List_iki_hesapli_kisinin_dosyalarina_personFiles_ekler` (A'nın 1, B'nin 2 siparişli dosyası → her iki satırda `PersonFiles.Count == 2`, sayılar 1 ve 2); `Tek_dosyada_personFiles_yok`; `Bos_dosya_personFiles_e_girmez` (A'nın 0 siparişli açık dosyası + B'nin 2 → `PersonFiles` null).
- [ ] **Step 2: Doğrula** — Run: `--filter "FullyQualifiedName~PanelShipmentsController"`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel-api): kargo dosyasında kişinin öbür dosyaları"`

---

### Görev 8: Sunucu kural testi

**Files:**
- Create: `OrderDeck.LicenseServer.Tests/Services/CustomerSync/PersonScopeConventionTests.cs`

**Interfaces:**
- Consumes: Görev 2–7'nin bitmiş kodu.
- Produces: yok.
- Tarama kökleri: `Controllers/Panel`, `Services/Returns`, `Services/Sync/Commands`, `Controllers/Licenses/LicensesSalesController.cs`. Yorum satırları atılır. Tarama **deyim** düzeyindedir (spec §10):
  - Deyim: `(_db|db)\.(Orders|Shipments|ReturnBatches|PendingExchanges)\b`, `UnattachedOrders\(` ya da `\bordersQuery\b` ile başlayan ve ilk üst düzey `;`'e kadar süren metin. `CustomerBalances` bilerek dışarıda: bakiye defteri satır kalır (spec §6 "Satır kalanlar"), anahtarla tek satır okuması/yazması tasarımdır (`PanelCustomerBalanceController.cs:99,679`, `ReturnBalanceWriter.cs:104,179`); öbür üyelerin bakiyesi `members[]`'ten gelir.
  - Deyimde yasak: `\b(Wpf)?CustomerId\s*==\s*\w+`, `\w+\s*==\s*\w+\.(Wpf)?CustomerId\b`, `\.(Wpf)?CustomerId\.Equals\(`, `\[\s*\w+\s*\]\.Contains\(\s*\w+\.(Wpf)?CustomerId`.
  - Dosya genelinde yasak: `CopiesOfAsync\([^,]+,\s*\[\s*\w+\s*\]` (tek elemanlı kopya okuması), `new PersonScope\(` (`PersonScope.cs` dışı), `PoolScope\.Rows\(` (bu kökler `Services/Bank` dışında olduğu için her yerde).
  - İzin listesi **metot** düzeyinde (dosya + metot adı + gerekçe): `PanelShipmentsController.List` (`customerId` süzgeci, panel kullanmıyor), sürüm kapısının satır kapsamını kuran `SalesCommandScope.AttachCandidates` tek anahtarlı sürümü (yalnız `PersonScope` üzerinden çağrılır). `PersonScope.cs` taranmaz; `Services/Bank/**` taranmaz (banka satır yolu).
  - Kiracı süzgeçleri (`l.CustomerId == customerId`, `s.License.CustomerId == …`) `Licenses`/`License` deyimlerinde olduğu için işaretlenmez; `request.CustomerId == Guid.Empty` deyim değildir.
  - Kaynak kökü bulunamazsa test patlar (`GroupIdWriteConventionTests.ServerSourceRoot` deseni).

- [ ] **Step 1: Kalıp testlerini yaz** — `Kaliplar_tek_satir_okumayi_yakalar` (`_db.Orders.Where(o => o.CustomerId == customerId)`, `_db.Shipments.Where(s => customerId == s.CustomerId)`, `_db.Orders.Where(o => o.CustomerId.Equals(id))`, `_db.Orders.Where(o => new[] { id }.Contains(o.CustomerId))` ve `[id].Contains(o.CustomerId)`, `_db.ReturnBatches.Where(b => b.WpfCustomerId == canonical)`, `CopiesOfAsync(licenseId, [owner], ct)`); `Kaliplar_kiraci_suzgecini_yakalamaz` (`_db.Licenses.Where(l => l.Id == id && l.CustomerId == customerId)`, `request.CustomerId == Guid.Empty`); `Kaliplar_kisi_okumasini_yakalamaz` (`_db.Orders.Where(o => person.ActionOrderKeys.Contains(o.CustomerId))`).
- [ ] **Step 2: Tarama testini yaz** — `Kisi_kapsamli_yollarda_tek_satir_okuma_yok`: `offenders.Should().BeEmpty(...)`.
- [ ] **Step 3: Koş** — Run: `--filter "FullyQualifiedName~PersonScopeConvention"`. Expected: PASS (Görev 2–7 bittiyse). Kalıp testi FAIL verirse düzenli ifadeyi düzelt, izin listesini genişletme.
- [ ] **Step 4: Bilerek boz, doğrula** — `ReturnQueries.OptionsAsync`'te geçici olarak tek satır kalıbını geri koy; test FAIL vermeli; geri al. Aynısını `PanelShipmentsController`'ın `personFiles` koduna da yap (dosya izinli değil, yalnız `List`'in süzgeç satırı).
- [ ] **Step 5: Commit** — `git commit -m "test(sunucu): kişi kapsamı kural testi"`

---

### Görev 9: WPF Core kişi kümeleri ve satış hesabı kuralı

**Files:**
- Modify: `OrderDeck.Core/Customers/PaymentPerson.cs` (`ActionMemberIds`, `ServerMemberIds`, `IsGrouped`, `PersonSet`, `IdsOf`)
- Create: `OrderDeck.Core/Customers/SaleAccountRule.cs`
- Modify: `OrderDeck.Core/Storage/Repositories/CustomerRepository.cs` (`GetPerson`)
- Modify: `OrderDeck.Core/Storage/Repositories/LabelRepository.cs` (`GetLastAddedAtByCustomer`)
- Test: `OrderDeck.Tests/Customers/PaymentPersonScopeTests.cs`, `OrderDeck.Tests/Customers/SaleAccountRuleTests.cs`

**Interfaces:**
- Produces:
  - `public bool PaymentPerson.IsGrouped` (üye > 1)
  - `public IReadOnlyList<string> PaymentPerson.ActionMemberIds` — tek üyede `[LeasedId]`; gruplu: `!Purged` üyeler (sahip sırası); boşsa `[LeasedId]`.
  - `public IReadOnlyList<string> PaymentPerson.ServerMemberIds` — `LeasedId` GUID değilse `[LeasedId]`; değilse `ActionMemberIds` ∩ `PaymentOwnerRule.IsOwnerCandidate`; boşsa `[LeasedId]`.
  - `public enum PersonSet { History, Action, Server }`; `public IReadOnlyList<string> PaymentPerson.IdsOf(PersonSet set)` (`MemberIds` / `ActionMemberIds` / `ServerMemberIds`).
  - `public PaymentPerson CustomerRepository.GetPerson(string id, DbWrite? write = null)` — `GetPaymentPerson(id, write)` ile aynı okuma (`ReadPaymentPerson`). `new PaymentPerson(` üretimde yalnız burada kalır (Görev 17 tarar).
  - `public IReadOnlyDictionary<string, long> LabelRepository.GetLastAddedAtByCustomer(PaymentPerson person)` (`Action` kümesi; iptal, geçici yedek ve kargo ücreti hariç `MAX(AddedAt)`; sunucu aynası Görev 6 aynı süzgeçte).
  - `public static string SaleAccountRule.Pick(PaymentPerson person, IReadOnlyDictionary<string, long> lastLabelAtByMember, string? pendingSaleCustomerId = null)` — `pendingSaleCustomerId` kişinin `ActionMemberIds`'indeyse o (sonucu bilinmeyen satış önce gelir, spec §7.2); değilse adaylar `ActionMemberIds` ∩ `IsOwnerCandidate`; son etiketi en yeni; eşitlikte sahip sırası; etiket yoksa `LeasedId` aday ise o; değilse `OwnerId ?? LeasedId`. Görev 6'daki sunucu kuralıyla aynı vakalar (bekleyen satış vakası yalnız WPF'te).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public void Tek_uyeli_silinmis_kisi_kendi_eylem_uyesidir() { }
[Fact] public void Gruplu_kiside_silinmis_uye_eylem_disidir() { }
[Fact] public void Butun_uyeleri_silinmis_grupta_eylem_uyesi_acilan_satirdir() { }
[Fact] public void Gonderilemeyen_yerel_uye_sunucu_kumesinde_yok() { /* "c…" Id'li üye ServerMemberIds'te değil */ }
[Fact] public void Acilan_satir_GUID_degilse_sunucu_kumesi_tek_satir() { }
[Fact] public void Satis_hesabi_son_etiketi_en_yeni_gonderilebilir_uye() { }
[Fact] public void Etiket_yoksa_satis_hesabi_acilan_satir() { }
[Fact] public void Bekleyen_satisin_uyesi_son_etiketten_once_gelir() { /* pending = B, en yeni etiket A'da → B */ }
[Fact] public void Iptal_ve_yedek_etiket_son_etiket_sayilmaz() { }
```

- [ ] **Step 2: Doğrula** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~PaymentPersonScope|FullyQualifiedName~SaleAccountRule"`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre + `FullyQualifiedName~PaymentPerson`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(core): kişinin eylem ve sunucu üye kümeleri, satış hesabı kuralı"`

---

### Görev 10: WPF depoların kişi metotları

**Files:**
- Modify: `OrderDeck.Core/Storage/Repositories/LabelRepository.cs`, `ShipmentRepository.cs`, `GiveawayRepository.cs`
- Test: `OrderDeck.Tests/Storage/LabelRepositoryPersonTests.cs`, `ShipmentRepositoryTests.cs`, `GiveawayRepositoryTests.cs` (eski tek satır testleri kişi metotlarına taşınır)

**Interfaces:**
- Consumes: Görev 9 (`PaymentPerson.IdsOf`, `PersonSet`).
- Produces (hepsi `PaymentPerson person` + gerektiğinde `PersonSet set` alır, ham Id listesi almaz; içeride `person.IdsOf(set)`; SQL `CustomerId IN @memberIds`):
  - `IReadOnlyList<CustomerLabelRow> LabelRepository.GetByPerson(PaymentPerson person)` (`History`; `AddedAt DESC`)
  - `IReadOnlyList<CustomerLabelRow> LabelRepository.GetByPersonAndSession(PaymentPerson person, string sessionId)` (`History`; `AddedAt`)
  - `CustomerLabelRow`'a (`LabelRepository.cs:1419`, ayrı bir satır VM'i yok) sona `string CustomerId = ""`
  - `IReadOnlyList<Label> LabelRepository.GetUnattachedByPerson(PaymentPerson person, PersonSet set, DbWrite? write = null)` (`Action` ya da `Server`; bugünkü süzgeç, `AddedAt` sırası)
  - `IReadOnlyList<ShipmentAccountCount> LabelRepository.CountActiveByShipmentAndCustomer(IReadOnlyCollection<string> shipmentIds)` (dosya Id'leri alır, müşteri değil); `public sealed record ShipmentAccountCount(string ShipmentId, string CustomerId, string? Platform, string? Username, string? DisplayName, string? FullName, bool Purged, int LabelCount)`. `Customer` ile **LEFT JOIN**: müşteri satırı yerelde henüz yoksa (mod On'da akış müşteri çekişinden önde) etiket düşmez, hesap alanları null gelir ve hesap metni "(bilinmeyen hesap)" olur; sayılar havuzla toplanır. İptal ve kargo ücreti sayılmaz.
  - `IReadOnlyList<Shipment> ShipmentRepository.GetAllOpenByPerson(PaymentPerson person, DbWrite? write = null)` (`Action`; en yenisi başta)
  - `int ShipmentRepository.CountOpenByPerson(PaymentPerson person)` (`Action`; yalnız en az bir etkin etiketi olan açık dosyalar, spec §7.1)
  - `IReadOnlyList<CustomerGiveawayRow> GiveawayRepository.GetParticipationsByPerson(PaymentPerson person)` (`History`)
- Yeniden adlandırma: `ShipmentRepository.GetOpenByCustomer` → `GetOpenByCustomerForRow`; `LabelRepository.GetCustomerSessionLabelTotal` → `GetCustomerSessionLabelTotalForRow`.
- Silinir (çağıranı kalmayacak; Görev 11–13 sonrası): `GetUnattachedByCustomer`, `GetAllOpenByCustomer`, `CountOpenByCustomer`, `GetByCustomer`, `GetByCustomerAndSession`, `GetParticipationsByCustomer`. Silme Görev 13'ün son adımıdır; bu görev yalnız ekler ve yeniden adlandırır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public void GetByPerson_iki_uyenin_etiketlerini_CustomerId_ile_doner() { /* rows.Select(r => r.CustomerId).Distinct() == {A, B} */ }
[Fact] public void GetUnattachedByPerson_yalniz_bagsiz_iptalsiz_kesin_etiketler() { }
[Fact] public void CountActiveByShipmentAndCustomer_kargo_ucretini_ve_iptali_saymaz() { }
[Fact] public void CountActiveByShipmentAndCustomer_yerelde_olmayan_musterinin_etiketini_dusurmez() { }
[Fact] public void CountOpenByPerson_bos_dosyayi_saymaz() { }
[Fact] public void GetAllOpenByPerson_iki_uyenin_acik_dosyalarini_en_yenisi_basta_doner() { }
[Fact] public void GetParticipationsByPerson_iki_uyenin_cekilislerini_doner() { }
```

- [ ] **Step 2: Doğrula** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~LabelRepositoryPerson|FullyQualifiedName~ShipmentRepository|FullyQualifiedName~GiveawayRepository"`. Expected: FAIL.
- [ ] **Step 3: Uygula; yeniden adlandırılanların çağırıcılarını güncelle** (`PaymentMatcherService.cs:61`, `ShipmentService.GetOrCreateOpenShipment`).
- [ ] **Step 4: Koş** — aynı filtre + `dotnet build OrderDeck.App/OrderDeck.App.csproj`. Expected: PASS, derleme temiz.
- [ ] **Step 5: Commit** — `git commit -m "feat(core): etiket, kargo ve çekiliş depolarına kişi metotları"`

---

### Görev 11: WPF `ShipmentService` kişi kapsamında (mod Off)

**Files:**
- Modify: `OrderDeck.Core/Sales/ShipmentService.cs`, `OrderDeck.App/AppHost.cs:130-134`, `OrderDeck.App/Formatting/CustomerIdentityText.cs` (`AccountText`)
- Create: `OrderDeck.App/Formatting/AccountBreakdownText.cs` — `public static string? Of(IReadOnlyList<PoolAccount> accounts)`: `LabelCount > 0` olan hesap sayısı ≥ 2 ise "Bu kolide {n} hesabın etiketi var: {hesap} {adet} · {hesap} {adet}." (adete göre azalan, eşitlikte hesap metni ordinal; noktayla biter); değilse null. Seçim listesi için `(string Account, int Count)` çiftleri alan aşırı yüklemesi. Eşik, Dekont Ekle, Elle gir ve banka seçim listesi bunu kullanır (tek metin kurucusu).
- Modify: `ShipmentService`'i kuran testler (30 yer; `new ShipmentService(shipments, labels, shipping…)` → `customers` eklenir)
- Test: `OrderDeck.Tests/Sales/ShipmentServicePersonTests.cs`

**Interfaces:**
- Consumes: Görev 9 (`GetPerson`, `ActionMemberIds`), Görev 10.
- Produces:
  - ctor `ShipmentService(ShipmentRepository shipments, LabelRepository labels, CustomerRepository customers, IShippingSettingsProvider shipping, Func<long>? nowUnix = null)`
  - `public sealed record PoolAccount(string CustomerId, string? Platform, string? Username, string? DisplayName, string? FullName, bool Purged, int LabelCount)` (Core ham alanları taşır; metni App kurar: `CustomerIdentityText.AccountText(PoolAccount)` — `OrderDeck.App/Formatting/CustomerIdentityText.cs`'e eklenen, `AtHandle`'ın alanlı kuralını kullanan yardımcı; silinmişte "(silinmiş hesap)", müşteri satırı yoksa "(bilinmeyen hesap)")
  - `ShipmentDecisionContext`'e `public IReadOnlyList<PoolAccount> Accounts { get; init; } = [];`
  - `public IReadOnlyList<PoolAccount> ShipmentService.PoolAccounts(IReadOnlyCollection<string> shipmentIds)` (Görev 10'un sayımını müşteriye toplar; `LabelCount == 0` olan hesap dönmez; tek hesapta da döner, gösterim kararı ekranındır)
  - `public IReadOnlyList<PoolAccount> ShipmentService.PreviewAccounts(string customerId)` — Dekont Ekle çekmecesinin önizlemesi (Görev 14): kişinin `Action` üyelerinin bağsız etiketleri ∪ açık dosyalarındaki etiketler, hesaba göre; salt okuma.
  - `public ShipmentDecisionContext EvaluatePool(Shipment shipment, decimal pooled, IReadOnlyCollection<string>? poolShipmentIds = null)` — verilirse `Accounts` dolar.
- Davranış:
  - `AttachAndDecide(customerId, …)`: `person = _customers.GetPerson(customerId, write)`; `labels = GetUnattachedByPerson(person, PersonSet.Action, write)`; etiketler `Label.CustomerId`'ye göre üyeye bölünür; **yalnız etiketi olan üyeye** `GetOrCreateOpenShipment` (açılan satır dahil, spec §7.1 boş dosya kuralı) ve `AttachLabels`. Hiç etiket yoksa ve kişide açık dosya yoksa açılan satıra (`person.ActionMemberIds` içindeyse `LeasedId`, değilse `ActionMemberIds[0]`) `GetOrCreateOpenShipment` (bugünkü davranış). Yönerge kararı açılan satırın açık dosyasına, o yoksa kişinin en yeni açık dosyasına `ApplyDecision` (havuz kişinin).
  - `EvaluateAfterPayment(customerId)`: havuz `GetAllOpenByPerson(person)`; dönen dosya açılan satırın açık dosyası, yoksa havuzun en yenisi; `Accounts` dolu.
  - `ApplyDecision` iç gövdesi: "öbür dosyalar" `GetAllOpenByPerson(_customers.GetPerson(shipment.CustomerId, write), write)`.
  - Hepsi tek `DbWrite` içinde (üyelik + etiket okuması aynı işlemde).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public void A_dan_kargo_B_nin_etiketlerini_B_nin_dosyasina_baglar() { /* olay: A 0 etiket, B 3 etiket → B'nin yeni dosyası; A'ya dosya AÇILMAZ; CountOpenByPerson == 1 */ }
[Fact] public void Kiside_etiket_ve_dosya_yoksa_acilan_satira_bos_dosya_acilir() { /* bugünkü davranış */ }
[Fact] public void A_dan_Beklet_yonergesi_B_nin_dosyasina_uygulanir() { /* A'nın dosyası yok → kişinin en yeni açık dosyası Held */ }
[Fact] public void PreviewAccounts_bagsiz_ve_dosyadaki_etiketleri_hesaba_gore_sayar() { }
[Fact] public void Esik_kisinin_butun_acik_dosyalarinin_toplamindan() { /* PooledAmount == A + B */ }
[Fact] public void Karar_kisinin_butun_acik_dosyalarina_uygulanir() { }
[Fact] public void Accounts_iki_hesabi_etiket_sayisiyla_doner() { /* [(B, 3), (A, 1)]; YouTube kanal kimlikli üyede Account kanal kimliğini içermez */ }
[Fact] public void Accounts_bos_dosyanin_hesabini_listelemez() { /* A'nın eski boş Pending dosyası + B'nin 3 → Accounts == [(B, 3)] */ }
[Fact] public void Ayir_sonrasi_dosyalar_kendi_satirinda_ve_karar_bolunur() { /* Review Focus 5: Hold havuza → UnmergeGroup → A'ya ShipNow; B'nin dosyası Held */ }
[Fact] public void Gruplu_kiside_silinmis_uyenin_etiketi_baglanmaz() { }
[Fact] public void Grupsuz_silinmis_musterinin_etiketi_bugunku_gibi_baglanir() { }
```

- [ ] **Step 2: Doğrula** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~ShipmentServicePerson"`. Expected: FAIL.
- [ ] **Step 3: Uygula; test kurulumlarını ve `AppHost`'u güncelle**
- [ ] **Step 4: Koş** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~Shipment|FullyQualifiedName~Dekont|FullyQualifiedName~LocalShipmentEditor"`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(kargo): yerel kargo bağlama, eşik ve karar kişi kapsamında"`

---

### Görev 12: WPF Elle gir, dekont kargo adımı (mod On) ve banka kargo adımının seçim listesi; seçimde hesap

**Files:**
- Modify: `OrderDeck.App/Services/Sales/SalesEditRouter.cs` (:1345-1374 `GetManualShipmentCandidates`, :1670-1700 `DekontShipmentStepModeOnAsync`, :1710-1750 `CompleteShipmentStepAsync`, :1825-1835 `Replan`)
- Modify: `OrderDeck.App/ViewModels/DekontEkleViewModel.ManualShipment.cs` (:496 hesap, :505-511 ön işaret)
- Modify: `OrderDeck.App/ViewModels/ShipmentOrderSelectionViewModel.cs` (`ShipmentSelectionOrder`'a sona `string? Account = null`; satır ve grup başlığı dökümü)
- Modify: `OrderDeck.App/Views/Drawers/ShipmentOrderSelectionDrawer.xaml` (satırda hesap metni; başlıkta döküm)
- Modify (banka yolu): `OrderDeck.App/ViewModels/MainShellViewModel.BankShipping.cs:97-99` (`Account` doldurulur), `OrderDeck.Licensing/Api/...` içindeki banka aday DTO'su (sona `string? Handle = null`; uygulayıcı dosyayı `LicenseApiClient.BankShipping.cs`'ten izler), sunucuda `OrderDeck.LicenseServer/Controllers/Panel/ShippingStepDtos.cs:125-131` (`ShippingCandidateDto`'ya sona `string? Handle = null`, `WhenWritingNull`) ve `Services/Bank/Shipping/ShippingStepCandidates.cs:339` (satırın projeksiyonundan `HandleOf`; yalnız adaylar birden çok müşteri satırından geliyorsa doldurulur; tek toplu projeksiyon sorgusu)
- Test: `OrderDeck.Tests/Sync/SalesEditRouterTests.cs`, `OrderDeck.Tests/ViewModels/ShipmentOrderSelectionViewModelTests.cs` (yoksa oluştur), `DekontEkle` mevcut testleri, `OrderDeck.Tests/ViewModels/MainShellBankShippingTests.cs` (mevcut banka adımı testinin adıyla), sunucuda `OrderDeck.LicenseServer.Tests/Services/Bank/Shipping/ShippingStepDecideTests.cs` (aday `Handle`)

**Interfaces:**
- Consumes: Görev 9 (`GetPerson`, `PersonSet.Server`), Görev 10 (`GetUnattachedByPerson`), Görev 11 (`EvaluatePool(…, poolShipmentIds)`, `CustomerIdentityText.AccountText`, `AccountBreakdownText.Of`).
- Produces: `ShipmentSelectionOrder.Account` (Global Constraints'teki hesap metni; Elle gir yolunda yerel müşteriden, banka yolunda sunucunun `Handle`'ından — yoksa satırın `CustomerId`'sinin yerel müşterisinden); `ShipmentOrderSelectionViewModel.AccountBreakdown : string?` (yalnız ≥2 hesapta; "Bu kolide {n} hesabın etiketi var: … ." noktayla biter).
- Davranış:
  - Mod On aday kümesi `GetUnattachedByPerson(person, PersonSet.Server)`; dekont adımı aynı kümeyle `expected` kurar (yük sözleşmesi değişmez; `stale` + tek yeniden deneme yerinde).
  - Yeniden denemenin kümesi yerel kişi kümesinden küçükse (sunucu bir üyeyi henüz tanımıyor ya da gruba bağlamadı) adım, bağladığını bağlar ve Global Constraints'teki "eşitlenmedi" metnini uyarı olarak döner (bugün sessizce eksik bağlıyordu).
  - `anotherMemberHasOrders` kaldırılır. `Replan` ve `CompleteShipmentStepAsync` eşik bağlamına sunucunun `PoolShipmentIds`'ini geçer; `Accounts` yanıtın dosyaları yerele yazıldıktan sonra (`SalesCommandClient.cs:139`) o dosyalardaki yerel etiketlerden sayılır, böylece sunucunun ürettiği yeni dosya Id'leri de sayılır.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public void Elle_gir_adaylari_A_dan_acilinca_B_nin_etiketlerini_icerir() { }
[Fact] public void Elle_gir_mod_On_gonderilemeyen_yerel_uyenin_etiketini_gondermez() { /* Review Focus 3 */ }
[Fact] public async Task Dekont_adimi_kisi_kumesiyle_attach_gonderir() { /* sahte komut istemcisi: Expected == B'nin etiketleri */ }
[Fact] public async Task Yeniden_deneme_kumesi_kucukse_esitlenmedi_uyarisi() { /* stale candidates == [] , yerel 3 → uyarı metni birebir */ }
[Fact] public void Secim_listesi_iki_hesapta_dokum_gosterir() { /* AccountBreakdown == "Bu kolide 2 hesabın etiketi var: Instagram @b 3 · Instagram @a 1." */ }
[Fact] public void Banka_secim_listesi_olay_fiksturunde_hesap_dokumu_gosterir() { /* adaylar A'nın 1, B'nin 3 siparişi, Handle dolu → her satırda Account; AccountBreakdown "… 2 hesabın …" */ }
[Fact] public void Banka_adayinda_Handle_yoksa_yerel_musteriden_kurulur() { }
[Fact] public void On_isaret_baska_uyede_siparis_var_diye_kapanmaz() { }
```

Sunucu: `Adaylar_iki_satirdan_gelince_Handle_dolar`, `Tek_satirda_Handle_yok`.

- [ ] **Step 2: Doğrula** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~SalesEditRouter|FullyQualifiedName~ShipmentOrderSelection|FullyQualifiedName~DekontEkle|FullyQualifiedName~BankShipping"` ve `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~ShippingStepDecide"`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtreler. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(elle-gir): adaylar ve dekont kargo adımı kişi kapsamında; Elle gir ve banka seçiminde hesap dökümü"`

---

### Görev 13: WPF müşteri kartı kişi kapsamında

**Files:**
- Modify: `OrderDeck.App/ViewModels/CustomerDetailViewModel.cs` (:212-275 `Load`, :277-288 `ShowPerson`, :381-388 `TryGetProjectionId`, `ReloadBalanceAsync`, :458-488 `ReloadLabels`, :699-712 satış)
- Modify: `OrderDeck.App/ViewModels/OffBroadcastSaleViewModel.cs` (hesap metni)
- Modify: `ILabelEditor` ve `OrderDeck.App/Services/Sales/SalesEditRouter.cs` (`string? UnresolvedSaleCustomerOf(PaymentPerson person)`: `_unresolvedSales` anahtarları içinde kişinin üyesi olanı döner, `_unresolvedGate` altında; `:1248,1271,1288`). Kart `SalesEditRouter`'ı `ILabelEditor _editor` olarak tutuyor (`CustomerDetailViewModel.cs:65`); `LocalLabelEditor` null döner.
- Modify: `OrderDeck.App/Views/Drawers/CustomerDetailDrawer.xaml` (etiket satırında hesap sütunu, alan kaynağı notu, üye bakiyeleri), `OffBroadcastSaleDrawer.xaml`
- Modify: `OrderDeck.Licensing/Api/Models/CustomerBalanceDtos.cs:86` (`CustomerBalanceDetailsResponse`'a sona `bool? PoolMode = null`; 0.9.15 alanı bilmez, konumsal varsayılan bozulmaz)
- Modify: `OrderDeck.Core/Storage/Repositories/LabelRepository.cs` (`CustomerLabelRow`'a hesap alanları; Görev 10'daki silinecek satır metotları), `ShipmentRepository.cs`, `GiveawayRepository.cs` (silinecekler)
- Test: `OrderDeck.Tests/ViewModels/CustomerDetailViewModelPersonTests.cs`

**Interfaces:**
- Consumes: Görev 9, 10, 11 (`PoolAccounts`, `CustomerIdentityText.AccountText`).
- Produces:
  - `CustomerLabelRow` (`LabelRepository.cs:1419`; ayrı satır VM'i yok) sona `string? Platform = null, string? Username = null, string? DisplayName = null, string? FullName = null, bool Purged = false` (Görev 10'un `CustomerId`'sinin yanında; `GetByPerson*` `Customer` ile LEFT JOIN'le doldurur). XAML hesap sütunu `CustomerIdentityText.AccountText` karşılığı bir dönüştürücüyle ("Instagram @b" ya da "(silinmiş hesap)"); yalnız kişinin birden çok hesabı varsa görünür.
  - `CustomerDetailViewModel` alan kaynağı: `PhoneSource`, `AddressSource`, `EmailSource`, `FullNameSource` : `string?` ("(@hesap kaydından)"; değer açılan satırdansa null). **TCKN kişiye yayılmaz**: yalnız açılan satırın değeri (KVKK hassas alan, spec §6).
  - `internal static (string? Value, string? FromCustomerId) PersonFieldRule.Pick(PaymentPerson person, IReadOnlyList<Customer> members, Func<Customer, string?> field)` (`OrderDeck.App/ViewModels/PersonFieldRule.cs`): açılan satır silinmemiş ve değeri doluysa o; değilse sahip sırasıyla ilk canlı üyenin dolu değeri; silinmiş üyeden asla.
  - `OtherMemberBalances : string?` — yanıt `PoolMode == false` (ya da `PoolMode` yok ve `Members` dolu; eski sunucu) ve **bakiyesi gösterilen satır (`TryGetProjectionId`'nin döndürdüğü `projectionId`) dışında** sıfır olmayan üye bakiyesi varsa "Diğer hesaplardaki bakiye: Instagram @b 50,00 TL" (birden çoksa " · " ile). `members[].WpfCustomerId` Guid'dir; yerel üyeyle `ToString("N")` üzerinden eşlenir. Havuz kipinde null.
  - `OffBroadcastSaleViewModel.SaleAccountText` = "Satış {Platform @hesap} hesabına yazılır."
- Davranış:
  - Etiketler: `GetByPersonAndSession(person, active.Id)` / `GetByPerson(person)` (`History`: geçmiş okuması silinmiş üyeleri de sayar).
  - Başlık toplamları `card.Members.Sum(m => m.TotalLabelsPrinted)` ve `TotalAmount` (arama kartıyla aynı).
  - Çekilişler `GetParticipationsByPerson(person)` (`:258`).
  - Açık kargo uyarısı: `CountOpenByPerson(person)` > 1 ise spec metni (etiketi 0 olan dosya sayılmaz), hesap başına sayı `PoolAccounts(open ids)`'ten.
  - Kara liste gösterimi değişmez (spec §6: üyeler birleştirmede zaten aynı duruma getiriliyor).
  - **Bakiye anahtarı (A2 cevabını bekler, Step 4):** cevap gelene kadar `TryGetProjectionId` bugünkü gibi açılan GUID satırıdır.
  - Satış: `SaleAccountRule.Pick(person, _labels.GetLastAddedAtByCustomer(person), _editor.UnresolvedSaleCustomerOf(person))` hesabına `OffBroadcastSaleViewModel` açılır. Bekleyen satış varken hesap o üyedir; böylece `SalesEditRouter`'ın tek bekleyen satış koruması (`OffBroadcastSalePending`) kişi genelinde çalışır.
  - Son adım: çağıranı kalmayan satır metotları silinir (Görev 10 listesi).

- [ ] **Step 1: Başarısız testleri yaz (olay fikstürü: A form satırı telefonlu 0 etiket, B sohbet satırı telefonsuz 77 etiket)**

```csharp
[Fact] public void A_dan_acilan_kart_77_etiketi_gosterir() { vm.Load(A); vm.Labels.Should().HaveCount(77); }
[Fact] public void A_dan_ve_B_den_acilan_kart_ayni_toplamlari_gosterir() { }
[Fact] public void A_dan_acilan_kart_B_nin_cekilislerini_gosterir() { /* B'nin 2 çekiliş katılımı → Load(A).Giveaways.Count == 2 */ }
[Fact] public void Telefon_A_dan_gelir_B_den_acilinca_kaynak_notu_yazar() { /* Load(B): Phone == A.Phone, PhoneSource == "(@a kaydından)" */ }
[Fact] public void TCKN_baska_hesaptan_gosterilmez() { /* Load(B): A'da TCKN var, B'de yok → Tckn boş */ }
[Fact] public void Silinmis_uyenin_adresi_karta_tasinmaz() { }
[Fact] public void Silinmis_uyenin_etiketi_silinmis_hesap_diye_gorunur() { }
[Fact] public void Iki_acik_dosyada_hesap_dokumlu_uyari() { /* "Bu kişinin 2 açık kargo dosyası var (Instagram @b: 3 etiket, Instagram @a: 1 etiket). Bir sonraki kargo kararı hepsine birden uygulanır." */ }
[Fact] public void Olayda_A_nin_bos_dosyasi_uyari_dogurmaz() { /* A: 0 etiketli eski Pending dosya, B: 77 etiketli dosya → uyarı yok */ }
[Fact] public async Task B_den_acilan_kartta_diger_bakiye_A_yi_listeler_B_yi_listelemez() { /* satır kipi; anahtar B; members A 50, B 20 → OtherMemberBalances "… @a 50,00 TL", @b yok */ }
[Fact] public async Task A_dan_acilan_kartta_diger_bakiye_B_yi_listeler() { }
[Fact] public async Task Havuz_kipinde_diger_bakiye_yok() { }
[Fact] public void Satis_hesabi_son_etiketin_hesabi() { /* SaleAccountText == "Satış Instagram @b hesabına yazılır." */ }
[Fact] public async Task B_de_bekleyen_satis_varken_A_ya_etiket_inse_de_yeni_satis_acilmaz() { /* B'ye add-sale zaman aşımı → A'ya yeni etiket → kart yeniden açılır → satış: OffBroadcastSalePending, yeni niyet yok */ }
[Fact] public void Ayir_sonrasi_kart_tek_satira_doner() { }
```

- [ ] **Step 2: Doğrula** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~CustomerDetailViewModel"`. Expected: FAIL.
- [ ] **Step 3: Uygula (bakiye adımı hariç)**
- [ ] **Step 4: Bakiye adımı — yalnız A2 cevaplandıktan sonra.** Önce testi yaz: cevap "temsil satırı" ise `Bakiye_anahtari_temsil_satiri` (`Load(B)` → `TryGetProjectionId` == A), "açılan satır" ise değişiklik yok. FAIL gör, `TryGetProjectionId`'yi değiştir, PASS gör. A2 açıkken bu adım atlanır ve kart bugünkü anahtarı kullanır. `OtherMemberBalances` her iki durumda da anahtar satırı dışlar, ayrıca değişmez.
- [ ] **Step 5: Satır metotlarını sil, derle** — Run: `dotnet build OrderDeck.App/OrderDeck.App.csproj` ve `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj`. Expected: derleme temiz, PASS.
- [ ] **Step 6: Commit** — `git commit -m "feat(kart): müşteri kartı kişi kapsamında (etiket, toplam, çekiliş, kargo, bakiye bilgisi, satış)"`

---

### Görev 14: WPF eşik çekmecesi ve Dekont Ekle çekmecesi dökümü

**Files:**
- Modify: `OrderDeck.App/ViewModels/ShipmentThresholdDialogViewModel.cs` (`AccountBreakdown`), `OrderDeck.App/Views/Drawers/ShipmentThresholdDrawer.xaml`
- Modify: `OrderDeck.App/ViewModels/DekontEkleViewModel*.cs` (`AccountBreakdown`), `OrderDeck.App/Views/Drawers/DekontEkleDrawer.xaml` (müşteri alanının altında; `:25`'teki "Mod kapalı…" ipucunun yanında)
- Test: `OrderDeck.Tests/ViewModels/ShipmentThresholdDialogViewModelTests.cs`, `DekontEkle` mevcut test dosyası

**Interfaces:**
- Consumes: `ShipmentDecisionContext.Accounts`, `ShipmentService.PreviewAccounts`, `AccountBreakdownText.Of` (Görev 11).
- Produces:
  - `ShipmentThresholdDialogViewModel.AccountBreakdown` (banka kararı kurucusunda null).
  - `DekontEkleViewModel.AccountBreakdown` — müşteri seçilince ve kargo adımı açıkken `PreviewAccounts(customerId)`'den. Gerekçe (spec §9.2): mod Off'ta seçim listesi yok, Beklet/Alıcı öder yönergesi çekmece açmadan uygulanır, eşik dolmazsa eşik çekmecesi açılmaz; bu yollarda operatör dökümü Kaydet'ten önce görür.

- [ ] **Step 1: Başarısız test** — `Iki_hesapta_dokum_birebir_metin`: `"Bu kolide 2 hesabın etiketi var: Instagram @inci_ali_kartal 72 · Instagram @incialikartal 3."`; `Tek_hesapta_dokum_yok`; `Sifir_etiketli_hesap_dokume_girmez`; `Dekont_Ekle_mod_Off_Beklet_yonergesinde_dokum_gorunur` (olay fikstürü, yönerge Hold); `Dekont_Ekle_tek_hesapta_dokum_yok`.
- [ ] **Step 2: Doğrula** — Run: `--filter "FullyQualifiedName~ShipmentThresholdDialog|FullyQualifiedName~DekontEkle"`. Expected: FAIL.
- [ ] **Step 3: Uygula** (eşik metni "Bekleyen tüm etiketleri tek koliyle kargolansın mı?" satırının altında).
- [ ] **Step 4: Koş** — Expected: PASS.
- [ ] **Step 5: Ekranı sahibe gerçek görüntüyle göster** (yerel derleme, `-p:Version=<kurulu sürüm>`, ekran görüntüsü; tek soru). Görev 12'nin seçim listesi ve Dekont Ekle dökümü aynı görüntü turunda gösterilir.
- [ ] **Step 6: Commit** — `git commit -m "feat(kargo): eşik ve Dekont Ekle çekmecelerinde hesap dökümü"`

---

### Görev 15: Birleştirme onayı çekmecesi (§9.1)

**Files:**
- Create: `OrderDeck.App/ViewModels/MergeConfirmViewModel.cs`, `OrderDeck.App/Views/Drawers/MergeConfirmDrawer.xaml` (+ `.xaml.cs`)
- Modify: `OrderDeck.App/Services/IDialogService.cs`, `OrderDeck.App/Services/WpfDialogService.cs`, `OrderDeck.App/ViewModels/CustomerSearchViewModel.cs` (:259-271), test sahte diyalog servisleri
- Test: `OrderDeck.Tests/ViewModels/MergeConfirmViewModelTests.cs`, `CustomerSearchViewModelTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record MergeAccountColumn(string Account, string FullName, string Phone, string Address, int OrderCount, bool IsPurged)` (boş alan "—"; silinmişte hesap "(silinmiş hesap)", öbür alanlar "—")
  - `public sealed class MergeConfirmViewModel(IReadOnlyList<(Customer Customer, bool Purged)> accounts)`: `Columns`, `PhoneWarning : string?`, `AddressWarning : string?`, `BlacklistNotice : string?`, `bool DefaultIsCancel` (iki uyarıdan biri varsa true), `string Intro`, `string Footer`.
  - Telefon kuralı (spec §9.1): canlı hesapların dolu telefonlarının anahtarları ≥2 farklı değer. Anahtar `PhoneNormalizer.NormalizeTr(p)`; null ise (sabit hat, yabancı: `PhoneNormalizer.cs:15-33`) yalnız rakamlar, baştaki "90" ya da "0" atılarak. Adres kuralı: canlı hesaplarda `$"{Address} {District} {City}"` kırpılmış, `ToLower(tr-TR)`, boşlukları teklenmiş; dolu olanlar ≥2 farklı değer. Kara liste: herhangi bir hesap kara listede.
  - Sipariş sayısı satırı ve kara liste bilgisi sahibin kararında yok (karar ad, telefon, adres); uygulayıcı önerisidir, Step 5'teki gerçek görüntüyle sorulur, istenmezse çıkarılır.
  - `Task<bool> IDialogService.ConfirmMergeAsync(MergeConfirmViewModel vm)`; `WpfDialogService` başlığı "Müşterileri birleştir" ile `MergeConfirmDrawer`'ı açar.
  - `MergeSelected` async olur: seçilen kartların her biri için `GetPaymentPersonForCard(card.Primary.Id)`'den üyeler + silinmiş bayrağı → onay → `true` ise `MergeIntoGroup`.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
[Fact] public void Iki_farkli_telefonda_kirmizi_uyari_ve_varsayilan_vazgec() { }
[Fact] public void Ayni_telefonun_farkli_yazimi_uyari_vermez() { /* "0555…" ve "+90 555…" (TestPhone'dan türetilmiş) */ }
[Fact] public void Iki_farkli_sabit_hatta_kirmizi_uyari() { /* "+90212" + 7 rastgele hane, iki farklı → uyarı */ }
[Fact] public void Sabit_hat_ve_cep_farkli_sayilir() { }
[Fact] public void Ayni_sabit_hattin_farkli_yazimi_uyari_vermez() { /* "0212…" ve "+90 212…" */ }
[Fact] public void Harf_ve_bosluk_farkli_ayni_adres_uyari_vermez() { /* "Atatürk  Cad." vs "ATATÜRK CAD." */ }
[Fact] public void Tek_tarafta_adres_varsa_uyari_yok() { }
[Fact] public void Silinmis_hesabin_alanlari_gosterilmez() { }
[Fact] public void Kara_listedeki_hesap_bilgi_metni_cikarir() { }
[Fact] public async Task Vazgecilirse_MergeIntoGroup_cagrilmaz() { }
```

- [ ] **Step 2: Doğrula** — Run: `--filter "FullyQualifiedName~MergeConfirm|FullyQualifiedName~CustomerSearchViewModel"`. Expected: FAIL.
- [ ] **Step 3: Uygula** (metinler Global Constraints'ten birebir; sütunlar yan yana; kırmızı uyarı `Danger` stilinde, varsa varsayılan düğme Vazgeç).
- [ ] **Step 4: Koş** — Expected: PASS.
- [ ] **Step 5: Ekranı sahibe gerçek görüntüyle göster** (iki farklı telefonlu örnekle; tek soru: "bu ekran böyle mi?"). Görüntüde sipariş sayısı satırı ve kara liste bilgisi var; sahip istemezse ikisi çıkarılır ve testleri silinir.
- [ ] **Step 6: Commit** — `git commit -m "feat(müşteri): birleştirme onayı; farklı telefon ve adres uyarısı"`

---

### Görev 16: Basılan Etiketler araması

**Files:**
- Modify: `OrderDeck.Core/Storage/Repositories/CustomerRepository.cs` (`GetPersonSearchTerms`)
- Modify: `OrderDeck.App/ViewModels/PrintedLabelsViewModel.cs` (ctor :129-135, `Load`, `Matches` :246-252), `OrderDeck.App/ViewModels/MainShellViewModel.cs:1366`
- Test: `OrderDeck.Tests/ViewModels/PrintedLabelsViewModelTests.cs` (yoksa oluştur), `OrderDeck.Tests/Storage/CustomerRepositoryTests.cs`
- Kapsam dışı (denetimde çıkarıldı): `PeriodReport.cs:163-164`'ün `Trim` farkı. Sahibin listesinde yok, dönem raporu zaten kişi düzeyinde.

**Interfaces:**
- Produces:
  - `public sealed record PersonSearchTerms(IReadOnlyList<string> Texts, IReadOnlyList<string> Phones)`
  - `IReadOnlyDictionary<string, PersonSearchTerms> CustomerRepository.GetPersonSearchTerms(IReadOnlyCollection<string> customerIds)` — her etiket müşterisinin kişisindeki canlı üyelerin `Username`, `FullName`, `DisplayName`'i ve `NormalizeTr` telefonları; toplu (kişi başına sorgu yok).
  - `PrintedLabelsViewModel(LabelRepository labels, Func<string, IReadOnlyCollection<Label>, PaymentBadges>? paymentBadges = null, Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, PersonSearchTerms>>? personTerms = null)`; `Matches` ek olarak terimlerde `IndexOf(tr-TR, IgnoreCase)` ve sorgunun `NormalizeTr`'si telefonlardan birine eşitse.
  - `GetPersonSearchTerms` müşteri Id listesi alır ama etiket okumaz (yalnız `Customer`); Görev 17'nin yansıma kuralı yalnız etiket/kargo/çekiliş depolarını kapsar.

- [ ] **Step 1: Başarısız testleri yaz** — `Form_adiyla_arama_B_nin_etiketini_bulur` ("incialikartal" → B'nin satırı görünür), `Telefonla_arama_B_nin_etiketini_bulur`, `Silinmis_uyenin_adi_arama_terimi_degil`.
- [ ] **Step 2: Doğrula** — Run: `--filter "FullyQualifiedName~PrintedLabels|FullyQualifiedName~PersonSearchTerms"`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(basılan-etiketler): form adı ve telefonla arama"`

---

### Görev 17: WPF kural testi

**Files:**
- Create: `OrderDeck.Tests/Storage/PersonScopeConventionTests.cs`

**Interfaces:**
- Consumes: Görev 9–16'nın bitmiş kodu.
- Dört kural (spec §10):
  - (a) **Yansıma:** `LabelRepository`, `ShipmentRepository`, `GiveawayRepository`'nin adı `Get`/`Count`/`Find`/`Sum`/`Has` ile başlayan genel metotlarında `customerId` adlı `string` ya da `memberIds`/`customerIds` adlı string koleksiyonu parametresi olmaz; istisna adı `ForRow` ile bitenler ve izin listesi. Etiket Id listeleri (`ids`) müşteri değildir, kapsam dışı. Kişi metotları `PaymentPerson` alır (Görev 10).
  - (b) **`new PaymentPerson(`** üretim kodunda yalnız `CustomerRepository.cs`'te.
  - (c) **SQL ve LINQ taraması:** `OrderDeck.Core` ve `OrderDeck.App` altındaki `.cs` (bin/obj ve `Storage/Migrations` hariç). Kalıp: `CustomerId\s*=\s*@` ya da `CustomerId\s*=\s*"\s*\+\s*CustomerIdSql\.Resolve`, önceki 400 karakter içinde `\b(Label|Shipment|GiveawayParticipant)\b` geçen dize; ayrıca `Label`/`Shipment` koleksiyonu üzerinde `\.CustomerId\s*==` ya da `==\s*\w+\.CustomerId`. Her eşleşmenin metodu (geriye doğru ilk `(public|internal|private)[^;{=]*\s(\w+)\s*\(` bildirimi) `ForRow` ile bitmeli ya da izin listesinde olmalı.
  - (d) **`ForRow` çağrıları** (`\w+ForRow\s*\(`) yalnız izin listesindeki dosyalarda; erişim belirteciyle başlayan bildirim satırları taranmaz (yoksa `ShipmentRepository.cs` ve `LabelRepository.cs`'teki bildirimler takılırdı).
- İzin listesi (metot → gerekçe): `CustomerSyncRepository.MoveReferences` (yazma, satır kalır §6); `PaymentJobRepository.*` (ödeme işinin `CustomerId`'si, §6); `LabelRepository.GetPrintedTotal` ve `HasRemoteLabels` (ödeme isteği yolu, bugün de `person.MemberIds` ile çağrılır; ham liste alır, yansıma izni). `...ForRow` çağrı izinleri: `ShipmentService.cs` (`GetOpenByCustomerForRow`, üye başına bağlama §7.1), `PaymentMatcherService.cs` (`GetCustomerSessionLabelTotalForRow`, dekont kapsam dışı).
- Kaynak kökü bulunamazsa `InvalidOperationException`.

- [ ] **Step 1: Kalıp testlerini yaz** — `Kaliplar_tek_satir_SQL_ini_yakalar` (`"SELECT … FROM Label WHERE CustomerId=@customerId"`, `"FROM Shipment WHERE CustomerId = " + CustomerIdSql.Resolve("@customerId")`, `labels.Where(l => l.CustomerId == id)`), `Kaliplar_kisi_SQL_ini_yakalamaz` (`"FROM Label WHERE CustomerId IN @memberIds"`), `Bildirim_satiri_ForRow_cagrisi_sayilmaz` (`public Shipment? GetOpenByCustomerForRow(`).
- [ ] **Step 2: Tarama testlerini yaz** — `Depo_okuma_metotlari_ham_musteri_kimligi_almaz` (yansıma), `PaymentPerson_yalniz_depoda_kurulur`, `Tek_satir_SQL_yalniz_ForRow_ya_da_izinli_metotlarda`, `ForRow_cagrilari_yalniz_izinli_dosyalarda`.
- [ ] **Step 3: Koş** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~PersonScopeConvention"`. Expected: PASS.
- [ ] **Step 4: Bilerek boz, doğrula** — `CustomerDetailViewModel`'de geçici `GetOpenByCustomerForRow` çağrısı ekle → FAIL; geri al. `LabelRepository`'ye geçici `public IReadOnlyList<CustomerLabelRow> GetByMembers(IReadOnlyCollection<string> memberIds)` ekle → yansıma FAIL; geri al.
- [ ] **Step 5: Commit** — `git commit -m "test(wpf): kişi kapsamı kural testi"`

---

### Görev 18: Panel müşteri listesi ve kartı

**Files (panel ağacı, `apps/panel`):**
- Modify: `src/api/queries.ts` (`CustomerListItem.memberCount?`, `CustomerSummary.identities?`), `src/api/customerBalance.ts` (`poolMode?`)
- Modify: `src/screens/MusterilerScreen.tsx` (satırda "{n} hesap" rozeti), `src/screens/CustomerDetailScreen.tsx` (hesap listesi; `identities`'i bakiye kartına geçirir), `src/components/CustomerBalanceCard.tsx` (yeni isteğe bağlı `identities?: CustomerIdentity[]` prop'u; satır kipinde öbür üyelerin sıfır olmayan bakiyeleri)
- Test: `src/screens/CustomerDetailScreen.test.tsx`, `src/components/CustomerBalanceCard.test.tsx`, `src/screens/MusterilerScreen.test.tsx` (yoksa oluştur)

**Interfaces:**
- Consumes: Görev 5'in yanıt alanları.
- Produces: `export type CustomerIdentity = { customerId: string; platform: string; handle: string | null; purged: boolean }`; `CustomerSummary.identities?: CustomerIdentity[]`; `CustomerListItem.memberCount?: number`; bakiye yanıtında `poolMode?: boolean`. Silinmiş kimlik "(silinmiş hesap)" yazılır. Alanlar yoksa bugünkü çizim.
- "Diğer hesaplardaki bakiye": `poolMode === false` iken `members[]`'ten **bakiyesi gösterilen satır (`wpfCustomerProjectionId`) dışındaki** sıfır olmayan üyeler (temsil satırı dışındakiler değil; kart B'den açılınca A görünür, B görünmez). `members[].wpfCustomerId` tireli GUID, `identities[].customerId` ve `wpfCustomerProjectionId` farklı biçimde olabilir: üçü de `canonicalGuid` (`src/api/returns.ts`) ile normalize edilip eşlenir; eşleşmeyen üye "Bilinmeyen hesap" diye yazılır. `identities` yoksa satır çizilmez.

- [ ] **Step 1: Başarısız testleri yaz** — `kartta iki hesap listelenir ve silinmiş hesap adsız görünür`, `eski sunucu identities göndermezse liste çizilmez`, `listede memberCount 2 ise "2 hesap" rozeti`, `satır kipinde B'den açılan kartta A'nın bakiyesi görünür, B'ninki tekrar edilmez`, `tireli ve tiresiz GUID aynı üye sayılır`, `havuz kipinde bilgi satırı yok`.
- [ ] **Step 2: Doğrula** — Run: `npx vitest run src/screens/CustomerDetailScreen.test.tsx src/components/CustomerBalanceCard.test.tsx src/screens/MusterilerScreen.test.tsx`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel): müşteri kartında bağlı hesaplar ve üye bakiyeleri"`

---

### Görev 19: Panel satış çekmecesi, iade araması, kargo dosyası dökümü

**Files (panel ağacı):**
- Modify: `src/api/offBroadcastSales.ts` (`SalesActions.saleCustomerId?`; iptal satırlarına `handle?`; `pickSalesActions`), `src/api/saleIntent.ts` (niyet `saleCustomerId`'yi saklar), `src/components/customer/AddSaleSheet.tsx`, `src/components/customer/CancelOrdersSheet.tsx` (satırda hesap)
- Modify: `src/api/returns.ts` (`ReturnCustomerDto.memberCount?`, seçenek siparişine `handle?`), `src/screens/IadeGeldiScreen.tsx` (arama satırında "{n} hesap"; seçenek satırında hesap; `conflictMessage`'a `return-mixed-accounts` vakası — `:197-208`)
- Modify: `src/api/queries.ts` (`Shipment.personFiles?`), `src/components/ShipmentCustomer.tsx`
- Test: `src/components/customer/AddSaleSheet.test.tsx`, `src/api/saleIntent.test.ts`, `src/screens/IadeGeldiScreen.test.tsx`, `src/screens/BekleyenKargolarScreen.test.tsx`, `src/components/customer/CancelOrdersSheet.test.tsx`

**Interfaces:**
- Consumes: Görev 4, 6, 7.
- Produces: `postOffBroadcastSale` yolu `saleCustomerId ?? customerId`; niyet ilk gönderimdeki hesabı saklar, yeniden deneme aynı yola gider. Çekmecede "Satış {Platform @hesap} hesabına yazılır." (hesap adı `sales-actions`'ın döndüğü Id'nin kartın `identities`'indeki karşılığından, `canonicalGuid` ile eşlenir; bulunamazsa metin çizilmez). İptal ve iade seçenek satırlarında `handle` varsa hesap yazılır. `return-mixed-accounts` → "Bu pakette birden çok hesabın siparişi var. Her hesabın ürünlerini ayrı paket olarak kaydet." `export type PersonFile = { shipmentId: string; handle: string | null; labelCount: number }`; `Shipment.personFiles?: PersonFile[]`; `ShipmentCustomer` iki ve üstü dosyada "Aynı kişinin {n} dosyası birlikte kargolanır: @a {adet} · @b {adet}." yazar.

- [ ] **Step 1: Başarısız testleri yaz** — `satış saleCustomerId yoluna gönderilir`, `yeniden deneme ilk yolu kullanır`, `eski sunucu saleCustomerId göndermezse açılan Id'ye yazar`, `iade aramasında kişi tek satır ve hesap sayısı`, `iade seçeneklerinde handle varsa hesap görünür`, `karışık hesaplı paket reddi birebir metin`, `toplu iptalde handle varsa satırda hesap`, `iki dosyalı kişide döküm metni birebir`, `personFiles yoksa döküm yok`.
- [ ] **Step 2: Doğrula** — Run: `npx vitest run src/components/customer/AddSaleSheet.test.tsx src/api/saleIntent.test.ts src/screens/IadeGeldiScreen.test.tsx src/screens/BekleyenKargolarScreen.test.tsx src/components/customer/CancelOrdersSheet.test.tsx`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(panel): satış hesabı, kişi başına iade, satırlarda hesap ve kargo dosyası dökümü"`

---

### Görev 20: Kargo ekranlarında kırmızı adres satırı (A5'e bağlı, bayraklı)

**Files:** Görev 14 ve 19'un dosyaları; sunucuda `PersonFileDto`'ya `bool AddressDiffers`.

**Interfaces:**
- Consumes: Görev 0'ın sayıları, sahibin A5 cevabı.
- Produces: havuza katkı veren canlı üyelerin adresleri §9.1 kuralıyla farklıysa "Dikkat: hesapların adresleri farklı. Göndermeden önce adresi kontrol et."

- [ ] **Step 1: Sahibe sor** — Görev 0'ın sayılarıyla ve gerçek ekran görüntüsüyle, tek soru ("1 mi 2 mi"). "Hayır" ise görev kapanır.
- [ ] **Step 2: "Evet" ise testleri yaz** — `Adresleri_farkli_havuzda_kirmizi_satir` (WPF eşik VM), `adres farkı varsa panel kartında kırmızı satır` (Vitest), sunucuda `PersonFiles_adres_farkini_isaretler`.
- [ ] **Step 3: Uygula, koş, commit** — `git commit -m "feat(kargo): farklı adresli hesaplarda kırmızı uyarı"`

---

### Görev 21: Uçtan uca doğrulama ve teslim

**Files:** yok.

- [ ] **Step 1: Sunucu testleri** — Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj` (Docker açık). Expected: bütün testler PASS.
- [ ] **Step 2: WPF testleri ve derleme** — Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj` ve `dotnet build OrderDeck.App/OrderDeck.App.csproj`. Expected: PASS, uyarısız derleme.
- [ ] **Step 3: Panel** — Run: `npm run build && npm test` (`apps/panel`). Expected: PASS.
- [ ] **Step 4: Olay senaryosu yerelde** — yerel derleme gerçek veriyle (`reference_yerel_derleme_gercek_veriyle`): A ve B'yi birleştir (onay çekmecesi çıkar), A'nın kartı B'nin etiketlerini gösterir, Elle gir adayları B'nin siparişlerini içerir, A'dan kargo A'ya boş dosya açmaz, Dekont Ekle dökümü görünür, Ayır sonrası kart tek satıra döner.
- [ ] **Step 5: PR'ları aç** — sunucu+WPF ve panel ayrı PR; yayın kapılı oldukları için DRAFT kalır (`feedback_yayin_kapili_pr_draft_kalsin`). Deploy sırası Global Constraints'teki gibi; zamanı sahip söyler.
- [ ] **Step 6: Sunucu deploy'unun gerçek etkisini doğrula (deploy'dan sonra, yayın penceresi dışında)** — yapılandırmada `CustomerPersonScope:Enabled=true` ve `DesktopMinClientVersion=0.9.16` (varsayılanlar; `.env`/compose'ta ezilmediğini oku). Sürüm kapısını gerçek etkiden doğrula (`feedback_deploy_dogrulama_gercek_etki`): 0.9.15 bilgisayarın bir dekont kargo adımından sonra bağlanan siparişlerin yalnız açılan satırın olduğunu, gruplu bir kişide öbür üyenin dosyasının değişmediğini salt okunur sorguyla gör. Panel müşteri listesinde olay kişisinin tek satır olduğunu gör. Sorun olursa `CustomerPersonScope:Enabled=false` ile geri dön.
