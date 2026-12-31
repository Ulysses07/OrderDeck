# Toplu SMS m.8 zorunlu içerik — uygulama planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Her kampanya SMS'i başta `Kampanya: ` ibaresiyle ve gövdeden sonra yayıncının kimlik + iletişim satırıyla çıksın; kimliği eksik yayıncı kampanya açamasın.

**Architecture:** Yayıncının beyanı Netgsm hesabına bağlı yeni `SmsSenderIdentity` satırında durur. Kampanya açılırken ibare ve kimlik satırı kampanyaya kopyalanır. Giden metni tek giriş `CampaignSmsText` kurar ve ret satırını #618'in `SmsOptOutLinks`'ine bıraktırır. `ITenantSmsSender` yalnız bu girişin ürettiği `CommercialSmsText` tipini kabul eder.

**Tech Stack:** ASP.NET Core 10, EF Core 10 (SQL Server; testlerde InMemory), Hangfire, xUnit + FluentAssertions, WPF (CommunityToolkit.Mvvm).

**Spec:** `docs/superpowers/specs/2026-12-25-sms-kampanya-m8-icerik-design.md` (onaylı). Ret satırı: PR #618, `docs/superpowers/specs/2026-12-25-sms-ret-baglantisi-design.md`.

## Global Constraints

- Dal `feat/sms-kampanya-m8-icerik`, #618'in dalının (`feat/iys-sms-ret-baglantisi`) üstünde. #618 birleşince master'a yeniden tabanlanır.
- Giden metin tam olarak: `Kampanya: <gövde>` + `\n` + kimlik satırı + `\n` + `Ret: {adres}/ret/{kod}`. Ret satırı en sonda.
- İbare sabit `Kampanya` (`CampaignSmsText.NatureLabel`), ardından `": "`.
- Kimlik satırı: tacir `MERSIS:{16 rakam} Tel:{0 + 10 hane}`; esnaf `{sadeleşmiş ad} VKN:{10 hane} Tel:…` ya da `{sadeleşmiş ad} TCKN:{11 hane} Tel:…`.
- Sadeleştirme: ç→c, ğ→g, ı→i, İ→I, ş→s, Ğ→G, Ş→S, â→a, î→i, û→u, Â→A, Î→I, Û→U; Ç Ö Ü ö ü kalır. Eklenen her karakter GSM-7 temel alfabede; GSM-7 gövde GSM-7 kalır.
- Problem başlıkları: `sms-sender-identity-missing` (409), `netgsm-account-missing` (409), `invalid-sender-identity` (400), `owner-only` (403), `no-active-license` (400).
- Önizleme yeni alanları: `blocker` (`netgsm-account-missing` | `sms-sender-identity-missing` | null), `finalMessage` (string | null).
- Kopyası (`NatureLabel` ya da `SenderIdentityLine`) boş kampanya gönderilmez; iş onu duraklatır.
- Göç adı `SmsSenderIdentity`, `20261225133408_SmsOptOutLink`'in üstüne; yalnız ekleme (yeni tablo + üç boş olabilir sütun: `NatureLabel`, `SenderIdentityLine`, `SenderBrandCode` — üçüncüsü Görev 6'nın düzeltme turunda eklendi, kopya markaya bağlı).
- Repo PUBLIC: testlerde telefon `TestPhone.NewE164()`, VKN/TCKN/MERSİS/ad `TestTaxIds` ile üretilir. Gerçek ya da gerçek görünen numara, ad, kimlik bilgisi yazılmaz (doc yorumları dahil).
- Aynı anda tek `dotnet` süreci. Sunucu testleri hedefli filtreyle koşar (`--filter`); InMemory paketini tek süreçte bütün koşma. Gerçek SQL Server testleri Docker ister: Docker durumu belirsizse koşma, CI'ye bırak ve söyle.
- Commit mesajı Türkçe, emir kipi, sonu `Co-Authored-By: Claude Opus 4.6 <noreply@anthropic.com>`. Push, merge, deploy yok (push ve DRAFT PR yalnız Görev 9'da).

## Review Focus

1. Gövde Türkçe harfli olduğunda segment, eklenen satırlar dahil bütün metnin UCS-2 sayımıyla aynı olmalı (Görev 4: `Segment_giden_metinle_ayni` Türkçe gövdeleri de tarar).
2. Adında İ/ı/â gibi harf olan esnaf → sadeleşir; sadeleşemeyen harf (Arap harfi, emoji) → 400 (Görev 1: `Sadelesmeyen_harf_reddedilir`, `Ad_sadelesir`).
3. Telefon `0…`, `+90…`, boşluklu ya da çıplak 10 hane girilir; 0850 kabul, 6/7/9 ile başlayan ulusal numara red (Görev 1: `Telefon_bicimleri`).
4. Beyandan sonra Netgsm markası değişir → kimlik yok sayılır, kampanya açılmaz, panel `brand-changed` görür (Görev 2 ve 5: `Marka_degisince_yok_sayilir`, `Preview_marka_degisince_blocker`).
5. Bu işten önce açılmış (kopyasız) kampanya, hesap yeniden doğrulanınca devam ettirilir → yine duraklar, SMS gitmez (Görev 6: `Devam_ettirilen_kopyasiz_kampanya_yine_duraklar`).

---

### Task 1: Kimlik kuralları (saf işlevler)

**Files:**
- Create: `OrderDeck.LicenseServer/Domain/SmsSenderKind.cs`
- Create: `OrderDeck.LicenseServer/Services/Sms/SmsSenderIdentityRules.cs`
- Create: `OrderDeck.LicenseServer.Tests/TestHelpers/TestTaxIds.cs`
- Test: `OrderDeck.LicenseServer.Tests/Services/Sms/SmsSenderIdentityRulesTests.cs`

**Interfaces:**
- Produces:
  - `public enum SmsSenderKind { Tacir = 1, Esnaf = 2 }` (namespace `OrderDeck.LicenseServer.Domain`)
  - `public sealed record SenderIdentityInput(string? Kind, string? MersisNo, string? FullName, string? TaxNumber, string? ContactPhone);`
  - `public sealed record SenderIdentityValues(SmsSenderKind Kind, string? MersisNo, string? FullName, string? Vkn, string? Tckn, string ContactPhoneE164);`
  - `public static class SmsSenderIdentityRules` with `public const int FullNameMax = 50;`, `public static string? Validate(SenderIdentityInput input, out SenderIdentityValues? values)` (hata: Türkçe ileti; geçerli: null), `public static bool IsValidVkn(string vkn)`, `public static string FoldName(string name)`, `public static string SmsLine(SenderIdentityValues v)`, `public static string NationalPhone(string e164)`.
  - Test yardımcısı `internal static class TestTaxIds` with `NewVkn()`, `NewTckn()`, `NewMersis()`, `NewMobileNational()` (10 hane, 5 ile başlar), `NewLetters(int n)` (yalnız a–z, ad yerine).

- [ ] **Step 1: Write the failing tests** (`SmsSenderIdentityRulesTests`)

```csharp
[Fact] public void Vkn_kontrol_basamagi()
{
    for (var i = 0; i < 200; i++)
    {
        var vkn = TestTaxIds.NewVkn();
        SmsSenderIdentityRules.IsValidVkn(vkn).Should().BeTrue();
        var wrong = vkn[..9] + (char)('0' + (vkn[9] - '0' + 1) % 10);
        SmsSenderIdentityRules.IsValidVkn(wrong).Should().BeFalse();
    }
}
[Fact] public void Tacir_satiri()        // Validate(kind "tacir", mersis, phone "0"+N) → SmsLine == $"MERSIS:{mersis} Tel:0{N}"
[Fact] public void Esnaf_vkn_satiri()    // ad = NewLetters(5)+" "+NewLetters(7) → $"{ad} VKN:{vkn} Tel:0{N}"
[Fact] public void Esnaf_tckn_satiri()   // → $"{ad} TCKN:{tckn} Tel:0{N}"; values.Tckn == tckn, values.Vkn null
[Fact] public void Ad_sadelesir()        // FoldName("çğıİşŞĞâîûÂÎÛ") == "cgiIsSGaiuAIU"; FoldName("ÇÖÜöü") == "ÇÖÜöü"
[Fact] public void Sadelesmeyen_harf_reddedilir() // esnaf, ad = NewLetters(4)+"\u0628" → hata dolu, values null
[Theory] // her biri hata döner: tür boş; "tacir" + mersis yok; mersis 15 rakam; "esnaf" + ad yok;
         // ad 51 harf; vergi no 9 hane; 10 hane + yanlış kontrol basamağı; 11 hane + yanlış TCKN; telefon "+906"+9 hane
public void Gecersiz_girdiler(...)
[Fact] public void Telefon_bicimleri()   // N = NewMobileNational(): "0"+N, "+90"+N, N, "0 "+N[..3]+" "+N[3..] → ContactPhoneE164 == "+90"+N;
                                         // "0850"+7 rakam geçerli; NationalPhone("+90"+N) == "0"+N
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~SmsSenderIdentityRulesTests"`
Expected: FAIL (derleme hatası: `SmsSenderIdentityRules` yok).

- [ ] **Step 3: Implement**

- `Validate`: tür `"tacir"`/`"esnaf"` (büyük-küçük harf duyarsız). MERSİS: boşluklar atılır, tam 16 ASCII rakam (kontrol basamağı yayımlanmış değil). Ad: boşluklar teklenir (`DataControllerProfiles.Collapse` gibi), 2–`FullNameMax` karakter, her karakter harf, boşluk ya da `-`; `FoldName` sonrası `SmsSegmentCalculator.Calculate(..).Encoding == Gsm7` değilse hata. Vergi no: boşluklar atılır; 10 hane → `IsValidVkn`, 11 hane → `TcknValidator.Validate(..) is null`, başka uzunluk hata. Telefon: `Services.IntakeForm.PhoneNormalizer.NormalizeTr`, sonra `^\+90[2-58]\d{9}$`.
- `IsValidVkn` (GİB algoritması; d0..d9):

```csharp
var sum = 0;
for (var i = 0; i < 9; i++)
{
    var t = (d[i] + (9 - i)) % 10;
    var v = t * (1 << (9 - i)) % 9;
    if (t != 0 && v == 0) v = 9;
    sum += v;
}
return d[9] == (10 - sum % 10) % 10;
```

- `TestTaxIds.NewVkn`: 9 rastgele rakam + kontrol basamağı, ağırlık tablosu `{512, 256, 128, 64, 32, 16, 8, 4, 2}` ile ayrı yazılır. `NewTckn`: ilk hane 1–9, 10. ve 11. haneler `TcknValidator`'daki formülle. `NewMersis`: 16 rastgele rakam.

- [ ] **Step 4: Run tests to verify they pass** — aynı komut, Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.LicenseServer/Domain/SmsSenderKind.cs OrderDeck.LicenseServer/Services/Sms/SmsSenderIdentityRules.cs OrderDeck.LicenseServer.Tests/TestHelpers/TestTaxIds.cs OrderDeck.LicenseServer.Tests/Services/Sms/SmsSenderIdentityRulesTests.cs
git commit -m "feat(sms): gönderici kimliği kuralları (MERSİS, VKN, TCKN, telefon, ad sadeleştirme)"
```

### Task 2: Kimlik kaydı, kampanya kopya sütunları, göç ve servis

**Files:**
- Create: `OrderDeck.LicenseServer/Domain/SmsSenderIdentity.cs`
- Modify: `OrderDeck.LicenseServer/Domain/SmsCampaign.cs` (yeni iki sütun)
- Modify: `OrderDeck.LicenseServer/Data/LicenseDbContext.cs` (DbSet + yapılandırma)
- Create: göç `OrderDeck.LicenseServer/Data/Migrations/<zaman>_SmsSenderIdentity.cs` (+ Designer, snapshot)
- Create: `OrderDeck.LicenseServer/Services/Sms/SmsSenderIdentityService.cs`
- Modify: `OrderDeck.LicenseServer/Program.cs` (`AddScoped<SmsSenderIdentityService>()`)
- Create: `OrderDeck.LicenseServer.Tests/TestHelpers/SmsSenderIdentitySeed.cs`
- Test: `OrderDeck.LicenseServer.Tests/Services/Sms/SmsSenderIdentityServiceTests.cs`, `OrderDeck.LicenseServer.Tests/Services/Sms/SmsSenderIdentitySchemaTests.cs`

**Interfaces:**
- Consumes: Task 1'in `SenderIdentityValues`, `SmsSenderIdentityRules.SmsLine`.
- Produces:
  - `SmsSenderIdentity { Guid NetgsmAccountId (PK, FK → NetgsmAccount, cascade); NetgsmAccount NetgsmAccount; SmsSenderKind Kind; string? MersisNo (16); string? FullName (50); string? Vkn (10); string? TcknProtected (4000); string ContactPhone (E.164, 16); string BrandCode (16, beyan anındaki marka); DateTimeOffset UpdatedAt }`; `Kind` string olarak saklanır (`NetgsmAccount.Status` gibi); kontrol kısıtı `CK_SmsSenderIdentities_Kind`: tacirde `MersisNo` dolu, esnafta `FullName` dolu ve `Vkn`/`TcknProtected`'dan biri dolu.
  - `SmsCampaign.NatureLabel` (`string?`, 16) ve `SmsCampaign.SenderIdentityLine` (`string?`, 120).
  - `LicenseDbContext.SmsSenderIdentities`.
  - `public sealed record SenderIdentityView(string Status, string? Kind, string? MersisNo, string? FullName, string? TaxNumber, string? ContactPhone, string? SmsLine);` — `Status`: `"no-account"` | `"none"` | `"ok"` | `"brand-changed"`; `Kind` `"tacir"`/`"esnaf"`; `TaxNumber` VKN ya da çözülmüş TCKN; `ContactPhone` E.164.
  - `public sealed class SmsSenderIdentityService(LicenseDbContext db, TcknProtector tckn)` with `Task<SenderIdentityView> GetViewAsync(Guid licenseId, CancellationToken ct)`, `Task<string?> ResolveLineAsync(Guid licenseId, string brandCode, CancellationToken ct)` (null: satır yok ya da `BrandCode` farklı), `Task<SenderIdentityView?> UpsertAsync(Guid licenseId, SenderIdentityValues values, CancellationToken ct)` (null: lisansın Netgsm hesabı yok).
  - `internal static class SmsSenderIdentitySeed` with `Task<SenderIdentityValues> AddAsync(LicenseDbContext db, Guid netgsmAccountId, string brandCode)` (tacir, üretilmiş MERSİS ve telefon) ve `string NewLine()` (üretilmiş değerlerle `SmsLine` çıktısı).

- [ ] **Step 1: Write the failing tests**

`SmsSenderIdentityServiceTests` (ApiFactory scope, `SmsOptOutSeed.LicenseAsync` ile lisans + doğrulanmış hesap):
- `Kayit_ve_okuma_tacir`: Upsert → `GetViewAsync` Status `"ok"`, `SmsLine == SmsSenderIdentityRules.SmsLine(values)`; `ResolveLineAsync(licenseId, brandCode)` aynı satırı döner.
- `Tckn_sifreli_saklanir`: esnaf + TCKN → ham satırda `TcknProtected` TCKN'yi içermez, `Vkn` null; görünümde `TaxNumber == tckn`.
- `Marka_degisince_yok_sayilir`: Upsert, sonra hesabın `BrandCode`'u değişir → `ResolveLineAsync(licenseId, yeniMarka)` null, görünüm `"brand-changed"`.
- `Hesap_yoksa_null`: hesapsız lisansta Upsert null; görünüm `"no-account"`.
- `Hesap_satiri_degismez`: Upsert öncesi ve sonrası `NetgsmAccount.UpdatedAt` ve `Status` aynı.
- `Ikinci_kayit_ustune_yazar`: iki Upsert → tek satır, son değerler.

`SmsSenderIdentitySchemaTests` (model meta verisi, InMemory'de çalışır): yabancı anahtar asıl varlığı `NetgsmAccount`, `DeleteBehavior.Cascade`; `SmsCampaign.NatureLabel` uzunluğu 16, `SenderIdentityLine` 120; `CK_SmsSenderIdentities_Kind` kısıtı tanımlı.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~SmsSenderIdentityServiceTests|FullyQualifiedName~SmsSenderIdentitySchemaTests"`
Expected: FAIL (derleme hatası).

- [ ] **Step 3: Implement entity, configuration, service; then generate the migration**

Run: `dotnet ef migrations add SmsSenderIdentity --project OrderDeck.LicenseServer/OrderDeck.LicenseServer.csproj --output-dir Data/Migrations`
Göçün `Up`'ı yalnız `CreateTable("SmsSenderIdentities")` ve `SmsCampaigns`'e iki `AddColumn` içermeli; başka bir şey üretirse dur ve nedenini bul.

- [ ] **Step 4: Run tests to verify they pass** — aynı komut, Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.LicenseServer/Domain OrderDeck.LicenseServer/Data OrderDeck.LicenseServer/Services/Sms/SmsSenderIdentityService.cs OrderDeck.LicenseServer/Program.cs OrderDeck.LicenseServer.Tests/TestHelpers/SmsSenderIdentitySeed.cs OrderDeck.LicenseServer.Tests/Services/Sms/SmsSenderIdentityServiceTests.cs OrderDeck.LicenseServer.Tests/Services/Sms/SmsSenderIdentitySchemaTests.cs
git commit -m "feat(sms): gönderici kimliği kaydı ve kampanya kopya sütunları"
```

### Task 3: Panel ucu

**Files:**
- Create: `OrderDeck.LicenseServer/Controllers/Panel/PanelSmsSenderIdentityController.cs`
- Test: `OrderDeck.LicenseServer.Tests/Controllers/Panel/PanelSmsSenderIdentityControllerTests.cs`

**Interfaces:**
- Consumes: Task 1 `SmsSenderIdentityRules.Validate`, Task 2 `SmsSenderIdentityService`.
- Produces (panel sözleşmesi; OrderDeck-Mobile bunu kullanacak):
  - `GET /api/panel/netgsm/account/sender-identity` → 200 `SenderIdentityView` (camelCase JSON).
  - `PUT /api/panel/netgsm/account/sender-identity`, gövde `{ kind, mersisNo, fullName, taxNumber, contactPhone }` → 200 `SenderIdentityView`; doğrulama hatası 400 `invalid-sender-identity` (detail = Türkçe ileti); Netgsm hesabı yoksa 409 `netgsm-account-missing`.
  - İkisi de `[Authorize(AuthenticationSchemes = "Bearer-Customer")]`, `[PanelAccess(PanelAudience.OwnerOnly)]` ve `PanelNetgsmAccountController.OwnerOnly()` kalıbı (403 `owner-only`); lisans `PanelLicenseScope.ResolveAsync`, yoksa 400 `no-active-license`.

- [ ] **Step 1: Write the failing tests** (kalıp: `PanelNetgsmAccountControllerTests`'in `NewFactory`, `SeedTenantAsync`, `SeedAccountAsync`, `PanelOperatorHelper.StaffClientAsync`)
- `Put_gecerli_tacir_200_ve_sms_satirini_doner`: yanıt `status == "ok"`, `smsLine` `"MERSIS:"` ile başlar.
- `Put_gecersiz_400`: MERSİS 15 rakam → 400, başlık `invalid-sender-identity`, satır yazılmaz.
- `Put_hesap_yokken_409`: başlık `netgsm-account-missing`.
- `Staff_operatore_403`: GET ve PUT 403, başlık `owner-only`.
- `Get_marka_degisince_brand_changed`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~PanelSmsSenderIdentityControllerTests"`
Expected: FAIL (404: uç yok).

- [ ] **Step 3: Implement the controller** (Validate → Upsert → view; `SaveRequest(string? Kind, string? MersisNo, string? FullName, string? TaxNumber, string? ContactPhone)` → `SenderIdentityInput`).

- [ ] **Step 4: Run tests to verify they pass** — aynı komut, Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.LicenseServer/Controllers/Panel/PanelSmsSenderIdentityController.cs OrderDeck.LicenseServer.Tests/Controllers/Panel/PanelSmsSenderIdentityControllerTests.cs
git commit -m "feat(sms): panelde gönderici kimliği ucu (yalnız hesap sahibi)"
```

### Task 4: Tek giriş `CampaignSmsText`

**Files:**
- Create: `OrderDeck.LicenseServer/Services/Sms/CommercialSmsText.cs`
- Create: `OrderDeck.LicenseServer/Services/Sms/CampaignSmsText.cs`
- Modify: `OrderDeck.LicenseServer/Services/Sms/SmsOptOutLinks.cs` (`ComposePreview` ekle)
- Modify: `OrderDeck.LicenseServer/Program.cs` (`AddSingleton<CampaignSmsText>()`)
- Test: `OrderDeck.LicenseServer.Tests/Services/Sms/CampaignSmsTextTests.cs`

**Interfaces:**
- Consumes: #618 `SmsOptOutLinks.Compose(string body, string code)`, `SegmentsFor(string body)`, `NewCode()`; Task 2 `SmsCampaign.NatureLabel`, `SenderIdentityLine`.
- Produces:
  - `public sealed class CommercialSmsText { internal CommercialSmsText(string value); public string Value { get; } }` — yapıcı `internal`: sunucu dışında kimse üretemez.
  - `public string SmsOptOutLinks.ComposePreview(string body)` → `Compose(body, SampleCode)`.
  - `public sealed record CampaignSmsParts(string NatureLabel, string Body, string IdentityLine);`
  - `public sealed class CampaignSmsText(SmsOptOutLinks links)` with `public const string NatureLabel = "Kampanya";`, `public static CampaignSmsParts? PartsOf(SmsCampaign campaign)` (kopyalardan biri boşsa null), `public CommercialSmsText Compose(CampaignSmsParts parts, string optOutCode)`, `public string Preview(CampaignSmsParts parts)`, `public int SegmentsFor(CampaignSmsParts parts)`, `public int SegmentsWithoutIdentity(string body)`. Hepsi `links`'e gövde yerine `$"{NatureLabel}: {body}\n{identityLine}"` verir (kimliksiz sürümde yalnız `$"{NatureLabel}: {body}"`).

- [ ] **Step 1: Write the failing tests** (`new CampaignSmsText(new SmsOptOutLinks(config))`, `App:PublicBaseUrl = https://test.local`; kimlik satırı `SmsSenderIdentitySeed.NewLine()`)
- `Bicim_ibare_govde_kimlik_ret`: `Compose(parts, code).Value == $"Kampanya: {body}\n{line}\nRet: test.local/ret/{code}"`.
- `Gsm7_govde_gsm7_kalir`: ASCII gövde + esnaf satırı (`FoldName` çıktısı) → `SmsSegmentCalculator.Calculate(text).Encoding == Gsm7`.
- `Segment_giden_metinle_ayni`: 0–400 uzunlukta ASCII ve `"ş"` dolu gövdeler için `SegmentsFor(parts) == SmsSegmentCalculator.Segments(Compose(parts, SmsOptOutLinks.NewCode()).Value)`.
- `Preview_giden_metinle_ayni_uzunlukta`: `Preview(parts).Length == Compose(parts, code).Value.Length`.
- `PartsOf_kopya_bossa_null`: `SenderIdentityLine` ya da `NatureLabel` null/boş → null; ikisi doluysa parçalar kampanyadan.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~CampaignSmsTextTests"`
Expected: FAIL (derleme hatası).

- [ ] **Step 3: Implement** `CommercialSmsText`, `CampaignSmsText`, `ComposePreview`.

- [ ] **Step 4: Run tests to verify they pass** — aynı komut ve `--filter "FullyQualifiedName~SmsOptOutLinksTests"`, Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.LicenseServer/Services/Sms/CommercialSmsText.cs OrderDeck.LicenseServer/Services/Sms/CampaignSmsText.cs OrderDeck.LicenseServer/Services/Sms/SmsOptOutLinks.cs OrderDeck.LicenseServer/Program.cs OrderDeck.LicenseServer.Tests/Services/Sms/CampaignSmsTextTests.cs
git commit -m "feat(sms): kampanya SMS metnini kuran tek giriş"
```

### Task 5: Önizleme ve kampanya açılışı

**Files:**
- Modify: `OrderDeck.LicenseServer/Controllers/Licenses/LicensesSmsCampaignsController.cs`
- Modify: `OrderDeck.LicenseServer.Tests/Controllers/Licenses/SmsCampaignTests.cs`
- Modify: `OrderDeck.LicenseServer.Tests/Controllers/Licenses/SmsCampaignIdempotencyConcurrencyTests.cs`, `OrderDeck.LicenseServer.Tests/Controllers/Licenses/SmsCampaignPreviewRelationalTests.cs` (kimlik tohumla)

**Interfaces:**
- Consumes: Task 2 `SmsSenderIdentityService.ResolveLineAsync`, Task 4 `CampaignSmsText`.
- Produces: `PreviewResponse(int RecipientCount, int SegmentsPerMessage, int TotalCredits, int CreditsRemaining, bool Sufficient, string? Blocker, string? FinalMessage)`; `Create` kampanyaya `NatureLabel = CampaignSmsText.NatureLabel` ve `SenderIdentityLine = <çözülen satır>` yazar.

- [ ] **Step 1: Write the failing tests** (`SetupAsync`'e `bool withIdentity = true` eklenir; doğrulanmış hesaba `SmsSenderIdentitySeed.AddAsync`)
- `Preview_kimlik_yokken_blocker`: `withIdentity: false` → `sufficient == false`, `blocker == "sms-sender-identity-missing"`, `finalMessage == null`.
- `Preview_final_message_yaziciyla_ayni`: `finalMessage` `"Kampanya: Merhaba\n"` ile başlar, `segmentsPerMessage == text.SegmentsFor(parts)`.
- `Preview_marka_degisince_blocker`: kimlikten sonra hesabın markası değişir → `sms-sender-identity-missing`.
- `Create_kimlik_yokken_409_ve_satir_yazmaz`: 409 `sms-sender-identity-missing`; kampanya ve alıcı satırı yok.
- `Create_kopyalari_yazar`: `NatureLabel == "Kampanya"`, `SenderIdentityLine == ResolveLineAsync(..)` sonucu, `SegmentsPerMessage == text.SegmentsFor(parts)`.
- Mevcut `Preview_segment_ret_satirini_sayar`, `Preview_turkish_message_uses_ucs2_segments`, `Create_baslik_kopyalar_ve_segmenti_satirla_yazar` beklenen değerlerini yazıcıdan hesaplayacak şekilde güncelle; `Preview_without_verified_account_reports_insufficient` artık `blocker == "netgsm-account-missing"` de sınar.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~Controllers.Licenses.SmsCampaignTests"`
Expected: FAIL (yeni alanlar yok, 409 gelmiyor).

- [ ] **Step 3: Implement** — Preview: hesap yok → `netgsm-account-missing`; satır yok → `sms-sender-identity-missing`; ikisinde de `SegmentsWithoutIdentity(body)` ve `FinalMessage = null`. `Create`: hesap kapısından sonra, alıcı sorgusundan önce satırı çöz; yoksa 409 (detail: "SMS'te görünecek işletme bilgileri eksik. Panelde Netgsm kurulum ekranından girin.").

- [ ] **Step 4: Run tests to verify they pass** — aynı komut, Expected: PASS. Docker çalışıyorsa `--filter "FullyQualifiedName~SmsCampaignIdempotencyConcurrencyTests|FullyQualifiedName~SmsCampaignPreviewRelationalTests"` da; değilse CI'ye bırak ve raporda söyle.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.LicenseServer/Controllers/Licenses/LicensesSmsCampaignsController.cs OrderDeck.LicenseServer.Tests/Controllers/Licenses
git commit -m "feat(sms): kimliksiz kampanya açılmaz, önizleme gidecek metni gösterir"
```

### Task 6: Gönderim işi ve yapısal kilit

**Files:**
- Modify: `OrderDeck.LicenseServer/Services/Sms/ITenantSmsSender.cs`, `NetgsmTenantSmsSender.cs`, `LogTenantSmsSender.cs`
- Modify: `OrderDeck.LicenseServer/Services/Sms/SmsCampaignSendJob.cs`
- Modify: `OrderDeck.LicenseServer.Tests/TestHelpers/FakeTenantSmsSender.cs`, `OrderDeck.LicenseServer.Tests/TestHelpers/SmsOptOutSeed.cs`
- Modify (kampanyayı elle kuran ve gönderim işini koşan testler — kopya eklenir): `Services/Sms/SmsCampaignIysGateTests.cs`, `SmsCampaignPauseTests.cs`, `SmsCampaignPauseRaceRelationalTests.cs`, `SmsCampaignRecipientClaimTests.cs`, `SmsCampaignRecoveryJobTests.cs`, `SmsCampaignSendJobErrorClassTests.cs`, `NetgsmTenantSmsSenderTests.cs`, `SmsOptOutSendTests.cs`
- Test: `OrderDeck.LicenseServer.Tests/Services/Sms/SmsCampaignM8SendTests.cs`

**Interfaces:**
- Consumes: Task 4 `CampaignSmsText.PartsOf`, `Compose`, `CommercialSmsText`.
- Produces: `Task<string?> ITenantSmsSender.SendAsync(TenantSmsCredentials credentials, string toPhone, CommercialSmsText message, CancellationToken ct = default)`; `FakeTenantSmsSender.Message.Text` = `message.Value`; `SmsOptOutSeed.CampaignAsync(..., string? identityLine = null, bool snapshot = true)` kopyaları doldurur (`identityLine ?? SmsSenderIdentitySeed.NewLine()`).

- [ ] **Step 1: Write the failing tests** (`SmsCampaignM8SendTests`, `SmsOptOutSendTests` kalıbı)
- `Giden_metin_ibare_govde_kimlik_ret`: gönderilen metin `$"Kampanya: {body}\n{line}\nRet: test.local/ret/{kod}"` (`SmsOptOutSendTests.Giden_metin_govde_arti_alicinin_satiri` beklentisi de buna güncellenir).
- `Kopyasiz_kampanya_duraklar_ve_gondermez`: `snapshot: false` → `RunAsync` sonrası kampanya `"paused"`, alıcılar `"pending"`, `TenantSms.Sent` boş.
- `Kimlik_degisse_de_kopya_gider`: kampanya `identityLine: L1` ile; sonra `SmsSenderIdentityService.UpsertAsync` başka değerlerle → gönderilen metin `L1`'i içerir.
- `Devam_ettirilen_kopyasiz_kampanya_yine_duraklar`: kopyasız kampanya `"paused"`; `NetgsmAccountService.StageResumePausedCampaignsAsync(licenseId, ct)` + `SaveChangesAsync` → `"pending"`; `RunAsync` → yine `"paused"`, gönderim yok.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~SmsCampaignM8SendTests"`
Expected: FAIL.

- [ ] **Step 3: Implement** — arayüz ve üç gönderici `message.Value` kullanır. İş: `SmsOptOutLinks` yerine `CampaignSmsText` alır; kimlikler çözüldükten sonra, alıcılar okunmadan önce `CampaignSmsText.PartsOf(campaign)`; null ise uyarı günlüğü + `TryPauseCampaignAsync` + `return`. Gönderim `_text.Compose(parts, optOutCode)`. Elle kampanya kuran testlere `NatureLabel = CampaignSmsText.NatureLabel, SenderIdentityLine = SmsSenderIdentitySeed.NewLine()` eklenir; `NetgsmTenantSmsSenderTests` metni `CampaignSmsText` ile kurar.

- [ ] **Step 4: Run tests to verify they pass**

Run (sırayla, tek süreç): `--filter "FullyQualifiedName~Services.Sms"`, sonra `--filter "FullyQualifiedName~SmsCampaignTests|FullyQualifiedName~SmsOptOutPageTests"`.
Expected: PASS. Gerçek SQL Server testleri (`*Relational*`) Docker'a bağlı; durum belirsizse koşma, söyle.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.LicenseServer/Services/Sms OrderDeck.LicenseServer.Tests
git commit -m "feat(sms): gönderim işi metni tek girişten kurar; kopyasız kampanya duraklar"
```

### Task 7: Saklama işi (Faz 1)

**Files:**
- Modify: `OrderDeck.LicenseServer/Services/Iys/IysDepartureRetentionJob.cs`
- Test: `OrderDeck.LicenseServer.Tests/Services/Iys/IysDepartureRetentionJobTests.cs`

**Interfaces:**
- Consumes: Task 2 `SmsSenderIdentities`; `DataDestruction.Record(db, licenseId, target, action, rowCount, criterion, trigger, actor)`.
- Produces: Faz 1 hesabı silerken kimlik satırını da açıkça siler (InMemory kaskad yapmaz) ve aynı `SaveChanges`'te imha kaydı yazar: hedef `"SmsSenderIdentities"`, `DataDestruction.Actions.Deleted`, ölçüt sabiti `SenderIdentityCriterion = "ayrılış+30 gün, Netgsm hesabıyla birlikte"`, `DataDestruction.Triggers.Retention`, `DataDestruction.SystemActor`.

- [ ] **Step 1: Write the failing test** `Faz1_hesapla_kimlik_de_silinir_ve_imha_kaydi_yazilir`: 30 günü dolmuş `Disabled` hesap + kimlik → iş koşunca kimlik satırı yok, `DataDestructionRecords`'ta hedef `"SmsSenderIdentities"`, satır sayısı 1.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj --filter "FullyQualifiedName~IysDepartureRetentionJobTests"`
Expected: FAIL.

- [ ] **Step 3: Implement** (`_db.NetgsmAccounts.Remove(acc)`'den hemen önce).

- [ ] **Step 4: Run test to verify it passes** — aynı komut, Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.LicenseServer/Services/Iys/IysDepartureRetentionJob.cs OrderDeck.LicenseServer.Tests/Services/Iys/IysDepartureRetentionJobTests.cs
git commit -m "feat(sms): ayrılış temizliği gönderici kimliğini de siler"
```

### Task 8: WPF önizlemesi

**Files:**
- Modify: `OrderDeck.Licensing/Api/Models/SmsCampaignDtos.cs`
- Modify: `OrderDeck.App/ViewModels/BulkSmsViewModel.cs`
- Modify: `OrderDeck.App/Views/Pages/BulkSmsPage.xaml`
- Test: `OrderDeck.Tests/ViewModels/BulkSmsViewModelTests.cs`

**Interfaces:**
- Consumes: Task 5 önizleme alanları `blocker`, `finalMessage`.
- Produces: `SmsPreviewResponse(int RecipientCount, int SegmentsPerMessage, int TotalCredits, bool Sufficient, string? Blocker = null, string? FinalMessage = null)`; `BulkSmsViewModel.FinalMessage` (`string?`, mesaj değişince null).

- [ ] **Step 1: Write the failing tests**
- `Onizleme_final_message_gosterilir`: yanıtta `finalMessage` → `vm.FinalMessage` aynı.
- `Onizleme_kimlik_eksik_uyarisi`: `recipientCount > 0`, `sufficient: false`, `blocker: "sms-sender-identity-missing"` → `StatusMessage` "işletme bilgileri" içerir; `SendCommand.CanExecute` false.
- `Mesaj_degisince_final_message_temizlenir`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~BulkSmsViewModelTests"`
Expected: FAIL.

- [ ] **Step 3: Implement** — durum iletisi sırası: alıcı 0 → mevcut ileti; `Blocker == "sms-sender-identity-missing"` → "SMS'te görünecek işletme bilgileri eksik — panelde Netgsm kurulum ekranından girin. Gönderim o zamana dek kapalı."; `!Sufficient` → mevcut Netgsm iletisi; aksi hâlde sayılar. XAML: sayı satırının altında "Gidecek metin" etiketi ve `FinalMessage`'a bağlı salt okunur, sarmalı metin kutusu; `NullToCollapsedConverter` ile gizlenir.

- [ ] **Step 4: Run tests and build**

Run: `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~BulkSmsViewModelTests"`, sonra `dotnet build OrderDeck.App/OrderDeck.App.csproj`.
Expected: PASS, derleme 0 hata.

- [ ] **Step 5: Commit**

```bash
git add OrderDeck.Licensing/Api/Models/SmsCampaignDtos.cs OrderDeck.App/ViewModels/BulkSmsViewModel.cs OrderDeck.App/Views/Pages/BulkSmsPage.xaml OrderDeck.Tests/ViewModels/BulkSmsViewModelTests.cs
git commit -m "feat(wpf): toplu SMS önizlemesi gidecek metni gösterir"
```

### Task 9: Doğrulama, bağımsız inceleme, DRAFT PR

- [ ] **Step 1:** Sunucu testleri sırayla: `ORDERDECK_TEST_SHARD` ile InMemory parçaları (`inmemory:i/N`, N için `build-test.yml`'in `changes` işi). Docker yanıt veriyorsa ilişkisel parçalar da; yoksa CI'ye bırakılır.
- [ ] **Step 2:** `dotnet build OrderDeck.App/OrderDeck.App.csproj` ve `dotnet test OrderDeck.Tests/OrderDeck.Tests.csproj --filter "FullyQualifiedName~BulkSms"`.
- [ ] **Step 3:** Bütün dalın bağımsız incelemesi (yeni bir Claude inceleyici; spec ile karşılaştır, repo hijyeni dahil).
- [ ] **Step 4:** Push ve master'a karşı DRAFT PR. Gövde: #618'e bağlı olduğu (o birleşene dek diff onun commit'lerini de içerir, sonra yeniden tabanlanır), panel işinin OrderDeck-Mobile'da ayrıca yapılacağı, merge'ün Burak'ta olduğu.

## Bu planın dışında

- Panel arayüzü (OrderDeck-Mobile, `NetgsmKurulumScreen`): Görev 3'ün sözleşmesiyle ayrı bir oturumda.
- Resmî yönetmelik metninin mevzuat.gov.tr'den teyidi (Burak).
