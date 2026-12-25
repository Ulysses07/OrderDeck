# Kampanya SMS'inde ret bağlantısı — uygulama planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Her ticari kampanya SMS'ine sunucunun eklediği kişiye özel ret bağlantısı; bağlantının sayfasındaki düğme o kampanyanın yayıncısına İYS RET'i yazar.

**Architecture:** Satırı tek bir sınıf (`SmsOptOutLinks`) kurar; önizleme, kampanya açılışı ve gönderim işi onu kullanır. Kod gönderim işinde, alıcı talep edilirken atanır ve talep yazımıyla diske iner. Herkese açık Razor sayfası `/ret/{code}` GET'te yalnız gösterir, POST'ta mevcut `IysConsentCollector.RecordAsync` ile RET yazar.

**Spec'ten tek sapma:** spec §6.2 kodu "kampanya açılırken" üretip eski satırları işe bırakıyordu. Plan kodu **yalnız** gönderim işinde, talep anında üretir: üreten tek yer olur, "eski satır" diye ayrı bir dal kalmaz. Değişmez kural aynı: kodu diskte olmayan alıcıya SMS gitmez.

**Tech Stack:** ASP.NET Core 10 Razor Pages, EF Core 10 (SQL Server; testlerde InMemory + Testcontainers), Hangfire, Caddy.

**Spec:** `docs/superpowers/specs/2026-12-25-sms-ret-baglantisi-design.md` (Burak onayı 25.12.2026, "Evet, başla").

## Global Constraints

- Satır tam olarak `Ret: {host}/ret/{code}`; giden metin `body + "\n" + satır`. `{host}` = `App:PublicBaseUrl`'den şema ve sondaki `/` atılmış hâli (prod `orderdeckapp.com`, testte `test.local`).
- Kod sabit 8 karakter, alfabe `0-9A-Za-z` (base62), `RandomNumberGenerator.GetString` ile.
- Satırda yalnız GSM-7 temel alfabe karakteri olur; GSM-7 metni UCS-2'ye çevirmez.
- Sunucu yol parçasının yalnız ilk 8 karakterini kod sayar, kalanını yok sayar (operatör eki `B001` vb.).
- GET hiçbir şey yazmaz. RET yalnız POST'ta: `RecordAsync(campaign.LicenseId, recipient.Phone, consented: false, occurredAt: now, sourceTable: "SmsCampaignRecipient", sourceId: recipient.Id, ip, userAgent)` + `recipient.OptedOutAt = now`, tek `SaveChanges`.
- Kodu diskte olmayan alıcıya ticari SMS gitmez.
- Kod hiçbir günlüğe yazılmaz. Uygulama istek yolunu basmıyor (`Logging:LogLevel:Microsoft.AspNetCore = Warning`); yeni kod da kodu loglamaz.
- Kayıt formu kuralı değişmez: işaretsiz kutu RET yazmaz.
- Sayfa metinleri spec §6.3'teki gibi (aşağıda Task 5'te birebir).
- Testlerde telefon `TestPhone.NewE164()`, kimlik bilgisi `$"{prefix}-{Guid.NewGuid():N}"`; gerçek numara/ad yok.
- Commit'ler `Co-Authored-By: Claude Opus 4.6 <noreply@anthropic.com>` ile biter.
- Göç adı `SmsOptOutLink`, yalnız ekleme.

## Review Focus

1. Operatör eki bağlantıya yapışır (`…/ret/<kod>B001`): aynı alıcı bulunmalı. → Task 2 `TryParseCode` + Task 5 GET testi.
2. Kişi düğmeye iki kez basar ya da sayfayı yeniler: ikinci olay yazılmamalı. → Task 5.
3. Yayıncının doğrulanmış hesabı yok: ret yazılır ama sayfa İYS sözü vermez, İYS'ye yönlendirir. → Task 5.
4. SQL Server'ın harf duyarsız karşılaştırması `abcdefgh` ile `ABCDEFGH`'yi aynı sayar. → Task 1 ilişkisel test.
5. Kodsuz eski alıcı satırları (mevcut testlerin 10 yeri böyle tohumluyor): gönderim sürer, kod atanır. → Task 4.

---

### Task 0: Kırmızı testler ve derleme iskeleti

Bütün yeni testler (Task 1–6'da adı ve iddiası verilen) tek commit'te yazılır. Derlensin diye en az iskelet: `SmsOptOutLinks` üyeleri `throw new NotImplementedException()`, varlıklara düz özellikler (`SmsCampaignRecipient.OptOutCode`, `SmsCampaignRecipient.OptedOutAt`, `SmsCampaign.SenderHeader`). Sayfa yok (404 ile kırmızı), göç yok.

- [ ] Testleri ve iskeleti yaz.
- [ ] `dotnet build OrderDeck.LicenseServer.Tests/OrderDeck.LicenseServer.Tests.csproj` → derleme temiz.
- [ ] Yeni testleri süz ve koş (`--filter "FullyQualifiedName~SmsOptOut"`) → hepsi kırmızı, başka bir test kırılmadı.
- [ ] Commit: `test(iys): kampanya SMS ret bağlantısı testleri (kırmızı)`.

### Task 1: Şema

**Files:**
- Modify: `OrderDeck.LicenseServer/Domain/SmsCampaignRecipient.cs`, `Domain/SmsCampaign.cs`, `Data/LicenseDbContext.cs`
- Create: `Data/Migrations/<zaman>_SmsOptOutLink.cs` (+ Designer, snapshot) — `dotnet ef migrations add SmsOptOutLink --project OrderDeck.LicenseServer --output-dir Data/Migrations`
- Test: `OrderDeck.LicenseServer.Tests/Services/Sms/SmsOptOutSchemaTests.cs` (model), `SmsOptOutCodeRelationalTests.cs` (`SqlServerContainerFixture`)

**Interfaces — Produces:**
- `SmsCampaignRecipient.OptOutCode : string?` — `HasMaxLength(8)`, `UseCollation("Latin1_General_100_BIN2")`, tekil indeks `HasFilter("[OptOutCode] IS NOT NULL")`.
- `SmsCampaignRecipient.OptedOutAt : DateTimeOffset?`
- `SmsCampaign.SenderHeader : string?` — `HasMaxLength(11)` (`NetgsmAccount.Header` ile aynı).

- [ ] Model testi `Kod_sutunu_harf_duyarli_tekil_ve_8_karakter`: `OptOutCode` için `GetMaxLength()==8`, `GetCollation()=="Latin1_General_100_BIN2"`, indeks `IsUnique` ve `GetFilter()=="[OptOutCode] IS NOT NULL"`; `SenderHeader` `GetMaxLength()==11`.
- [ ] İlişkisel test `Buyuk_kucuk_harf_farkli_kodlar_ayri_satir`: aynı kampanyada `abcdefgh` ve `ABCDEFGH` kodlu iki alıcı kaydedilir (çakışma yok); `Where(r => r.OptOutCode == "abcdefgh")` tam bir satır döner. İkinci test `Ayni_kod_ikinci_kez_yazilamaz`: aynı kod → `DbUpdateException`.
- [ ] Varlık özellikleri + yapılandırma + göç. Göç yalnız `AddColumn` + `CreateIndex` içermeli.
- [ ] Model testi yeşil; ilişkisel testler Docker/LocalDB'de yeşil (Docker kapalıysa durumu not et, CI koşar).
- [ ] Commit: `feat(iys): ret kodu, ret zamanı ve gönderici başlığı sütunları`.

### Task 2: `SmsOptOutLinks`

**Files:**
- Create: `OrderDeck.LicenseServer/Services/Sms/SmsOptOutLinks.cs`; kayıt `Program.cs` (`AddSingleton<SmsOptOutLinks>()`)
- Test: `OrderDeck.LicenseServer.Tests/Services/Sms/SmsOptOutLinksTests.cs` (birim; yapılandırma `new ConfigurationBuilder().AddInMemoryCollection(...)` ile)

**Interfaces — Produces:**
- `public sealed class SmsOptOutLinks(IConfiguration config)`
- `public const int CodeLength = 8;`
- `public string Host { get; }`
- `public static string NewCode()`
- `public static bool TryParseCode(string? pathSegment, out string code)` — ilk 8 karakter, hepsi alfabede değilse ya da 8'den kısaysa `false`.
- `public string Line(string code)` → `$"Ret: {Host}/ret/{code}"`
- `public string Compose(string body, string code)` → `body + "\n" + Line(code)`
- `public int SegmentsFor(string body)` → `SmsSegmentCalculator.Segments(Compose(body, new string('A', CodeLength)))`

- [ ] Testler (host `https://orderdeckapp.com/` ile):
  - `Satir_prod_adresiyle_34_karakter`: `Line("Ab3dE9xK") == "Ret: orderdeckapp.com/ret/Ab3dE9xK"` ve `.Length == 34`.
  - `Satir_GSM7_metni_GSM7_birakir`: `SmsSegmentCalculator.Calculate(Compose(new string('a', 100), NewCode())).Encoding == Gsm7`.
  - `Yeni_kod_8_karakter_base62_ve_tekrarsiz`: 1000 kodun hepsi `^[0-9A-Za-z]{8}$`, hepsi farklı.
  - `Yapisik_ek_yok_sayilir`: `TryParseCode("Ab3dE9xKB001", out c)` → `true`, `c == "Ab3dE9xK"`.
  - `Kisa_ya_da_alfabe_disi_kod_reddedilir`: `"Ab3dE9x"`, `"Ab3dE9x!"`, `null`, `""` → `false`.
  - `Segment_sinirlari`: GSM-7 125 karakter → 1, 126 → 2; `ş` içeren 35 → 1, 36 → 2, 120 → 3.
- [ ] Uygula; testler yeşil.
- [ ] Commit: `feat(iys): ret satırını kuran tek sınıf`.

### Task 3: Önizleme ve kampanya açılışı

**Files:**
- Modify: `OrderDeck.LicenseServer/Controllers/Licenses/LicensesSmsCampaignsController.cs`
- Test: `OrderDeck.LicenseServer.Tests/Controllers/Licenses/SmsCampaignTests.cs` (mevcut `SetupAsync` ile)

**Interfaces — Consumes:** `SmsOptOutLinks.SegmentsFor`. Doğrulanmış hesap sorgusu markayla birlikte `Header`'ı da döndürür.

- [ ] `Preview_segment_ret_satirini_sayar`: 140 karakterlik `a` metni → `SegmentsPerMessage == 2` (satırsız 1), `TotalCredits == alıcı × 2`.
- [ ] `Create_baslik_kopyalar_ve_segmenti_satirla_yazar`: 140 karakter → `campaign.SegmentsPerMessage == 2`, `campaign.SenderHeader == "ORDERDECK"` (SetupAsync'in başlığı).
- [ ] `Preview` ve `Create` segmenti `SegmentsFor` ile hesaplar; `Create` başlığı `SenderHeader`'a yazar. Kod burada üretilmez.
- [ ] Yeni ve mevcut `SmsCampaignTests` yeşil.
- [ ] Commit: `feat(iys): önizleme ve kampanya ret satırını sayar`.

### Task 4: Gönderim işi

**Files:**
- Modify: `OrderDeck.LicenseServer/Services/Sms/SmsCampaignSendJob.cs`
- Test: `OrderDeck.LicenseServer.Tests/Services/Sms/SmsOptOutSendTests.cs` (`SmsCampaignIysGateTests`'in tohumlama kalıbı)

**Interfaces — Consumes:** `SmsOptOutLinks.NewCode`, `SmsOptOutLinks.Compose`.

- [ ] `Giden_metin_govde_artı_alicinin_satiri`: gönderilen `Text == body + "\nRet: test.local/ret/" + kod`; kod diskteki `OptOutCode`.
- [ ] `Her_alicinin_kodu_farkli`: 3 alıcı → 3 farklı kod, her mesaj kendi koduyla biter.
- [ ] `Kod_gonderimden_once_diskte`: `TenantSms.OnSent` içinde yeni kapsamla diskten okunan `OptOutCode` mesajdaki kodla aynı.
- [ ] `Mevcut_kod_korunur`: `OptOutCode` tohumlu alıcı o kodla gider.
- [ ] Uygula: talep (`recipient.Status = "sending"`) satırında `recipient.OptOutCode ??= SmsOptOutLinks.NewCode()`; gönderimde `_links.Compose(campaign.MessageBody, recipient.OptOutCode)`. Tekil indeks çakışmasında ayrı döngü yok: koşu düşer, alıcı `pending` kalır, kurtarma yeni kodla dener (spec'te belgeli).
- [ ] Yeni testler + `SmsCampaign*` testleri yeşil.
- [ ] Commit: `feat(iys): kampanya SMS'ine kişiye özel ret satırı`.

### Task 5: Ret sayfası

**Files:**
- Create: `OrderDeck.LicenseServer/Pages/Public/SmsOptOut.cshtml` (`@page "/ret/{code}"`, `Layout = null`, satır içi stil, dış kaynak yok, `<meta name="robots" content="noindex">`), `SmsOptOut.cshtml.cs`
- Modify: `Program.cs` — `sms-ret` politikası: IP başına sabit pencere, dakikada 30, GET ve POST.
- Test: `OrderDeck.LicenseServer.Tests/Pages/Public/SmsOptOutPageTests.cs`

**Interfaces — Consumes:** `SmsOptOutLinks.TryParseCode`, `IysConsentCollector.RecordAsync`, `NetgsmAccountService.GetBrandCodeAsync`.
**Produces:** `[EnableRateLimiting("sms-ret")] public sealed class SmsOptOutModel : PageModel` — yanıt başlığı `Referrer-Policy: no-referrer`, `X-Robots-Tag: noindex`.

Sayfa metinleri (birebir; `{B}` = `SenderHeader`, boşsa `gönderici`):
- Soru: `{B} kampanya SMS'lerini almak istemiyorsanız aşağıdaki düğmeye basın.` Düğme: `SMS almak istemiyorum`
- Sonuç (marka çözüldü): `Tamam. {B} size artık kampanya SMS'i göndermeyecek. İsteğiniz en geç 3 iş günü içinde İleti Yönetim Sistemi'ne (İYS) de işlenecek.`
- Sonuç (marka yok): `Tamam. İsteğiniz kaydedildi. SMS izninizi İleti Yönetim Sistemi'nden (iys.org.tr) de geri çekmenizi öneririz.`
- Zaten: `Bu numara için SMS izni zaten geri çekilmiş.`
- Geçersiz: `Bu bağlantı geçerli değil. SMS izninizi İleti Yönetim Sistemi'nden (iys.org.tr) geri çekebilirsiniz.`
- Alt not: `Bu sayfa yalnız SMS reddi içindir. {B} SMS'lerini OrderDeck altyapısıyla gönderir.`

- [ ] `Get_gecerli_kod_baslik_ve_dugme_gosterir_hicbir_sey_yazmaz`: 200; `SenderHeader` hesabın `Header`'ından farklı tohumlanır ve sayfa kampanyanınkini gösterir; düğme metni var; telefon yok; `SourceId == recipient.Id` olay yok; `OptedOutAt` null.
- [ ] `Get_yapisik_ekli_kod_ayni_sayfayi_verir`: `/ret/{kod}B001` → aynı başlık.
- [ ] `Post_RET_yazar`: olay `LocalRevoke`, `SourceTable == "SmsCampaignRecipient"`, `SourceId == recipient.Id`, `ProofUserAgent` dolu; `IysConsent` `Status == Ret`, `PushState == Pending`, `PushDeadline > now`; `OptedOutAt` dolu; sonuç metni (marka çözüldü).
- [ ] `Ikinci_post_yeni_olay_yazmaz`: olay sayısı 1 kalır; "zaten" metni.
- [ ] `Bilinmeyen_kod_hicbir_sey_yazmaz`: GET ve POST → 200, geçersiz metni; olay tablosu değişmez.
- [ ] `Baska_yayincinin_onayi_degismez`: aynı telefon başka lisansın markasında ONAY → POST sonrası hâlâ ONAY.
- [ ] `Markasiz_lisans_IYS_sozu_vermez`: doğrulanmış hesabı olmayan lisans → olay `ErrorCode == "no-brand"`; sayfada `iys.org.tr` var, `3 iş günü` yok.
- [ ] `Baslik_yoksa_gonderici_der`: `SenderHeader == null` → `gönderici`.
- [ ] `Ret_sonrasi_bekleyen_kampanya_alicisi_atlanir`: A kampanyasının alıcısı POST ile ret verir; aynı numaranın `pending` olduğu B kampanyası koşunca alıcı `skipped`, `Error == "iys-consent-not-onay"`, gönderim yok.
- [ ] `Sayfa_sms_ret_politikasindan_gecer`: `OnRateLimitPartition` sondalı fabrika GET ve POST'ta `sms-ret` görür (`RateLimiterIdentityTests` kalıbı).
- [ ] `Yanit_noindex_ve_no_referrer_tasir`.
- [ ] Uygula; testler yeşil.
- [ ] Commit: `feat(iys): SMS ret sayfası`.

### Task 6: Caddy

**Files:**
- Modify: `deploy/Caddyfile` — `orderdeckapp.com` bloğuna `/r/*` handle'ının yanına `handle /ret/* { reverse_proxy license-server:8080 }` ve `@sms_optout path /ret/*` + `log_skip @sms_optout`; `license.orderdeckapp.com` bloğunda `@secret_urls` listesine `/ret/*`. Yorum: kod URL'de bir sır.
- Test: `OrderDeck.LicenseServer.Tests/Deploy/CaddyfileSmsOptOutTests.cs` (metin düzeyi; `OperatorScopeParityTests.FindRepoFile`)

- [ ] `Ana_alan_adi_ret_yolunu_sunucuya_iletir`: `orderdeckapp.com {` bloğunda `handle /ret/*` ve içinde `reverse_proxy license-server:8080`.
- [ ] `Ret_yolu_iki_hostta_da_gunluk_disi`: ana blokta `/ret/*` için `log_skip`; lisans bloğunda `@secret_urls` satırı `/ret/*` içerir.
- [ ] Uygula; testler yeşil.
- [ ] Commit: `fix(caddy): ret bağlantısını ana alan adında sunucuya ilet, günlüğe yazma`.

### Task 7: Doğrulama ve PR

- [ ] `dotnet build` (sunucu + test) temiz; sunucu testleri InMemory parçaları yerelde, ilişkiseller Docker/LocalDB ile (yoksa CI).
- [ ] Bağımsız inceleme (tek, en yetenekli model) tüm dal üzerinde.
- [ ] Push + **DRAFT** PR: `feat(iys): kampanya SMS'ine ret bağlantısı`. Gövdede: spec bağlantısı, m.9/3 açık noktası, yayına alma adımı (üç operatörde deneme), #610 ile Caddyfile çakışması, birleştirme Burak'ta.
