# Şirket adına fatura (kayıt formu, kart, Dönem Raporu) — Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Müşteri kayıt formunda şirket ya da şahıs işletmesi adına fatura bilgisini bir kez versin; bilgi müşteri kartında kendi damgalı bir blok olarak bütün bilgisayarlara yayılsın ve Dönem Raporu o kişinin satırını elle dokunmadan şirket faturası olarak yazsın.

**Architecture:** Sunucuda form, `IntakeForm:CompanyInvoiceEnabled` anahtarının arkasında "Fatura türü" bölümünü çizer, `VknValidator` ve `CompanyInvoiceRules` ile doğrular, bilgiyi `IntakeFormSubmission`'ın yeni nullable kolonlarına yazar (vergi no `TcknProtector` ile şifreli); form akışı onu çözülmüş verir. Bilgi müşteri satırında tek damgalı yeni bir senkron birimidir (fatura bloğu): sunucuda `WpfCustomerProjection` + `CustomerSyncFields`/`CustomerFieldMerge`, masaüstünde 056 göçü + `CustomerSyncState`/`CustomerUnitMerge` aynası; birleştirme, yazım düzeltme ve KVKK silmesi bloğu bugünkü birim zinciriyle taşır ya da temizler. Kart ve Dönem Raporu bloğu kişi düzeyinde tek kuralla (`InvoiceBlockRule`) okur.

**Tech Stack:** .NET 10 (ASP.NET Core Razor Pages, EF Core 10, SQL Server), WPF + SQLite (Dapper), ClosedXML, xUnit + FluentAssertions + AngleSharp + Moq, Testcontainers; `web/` Next.js (yalnız politika metni).

**Spec:** `docs/superpowers/specs/2026-12-23-sirket-adina-fatura-design.md` (sahip onayı 23.12, bağlayıcı; K1–K5 ve "Karar: Claude" maddeleri değişmez). Form davranışının ve ekran metinlerinin başvurusu çalışan prototip `artifacts/proto/index.html`'dir; `artifacts/` `.gitignore`'da olduğu için kod ağaçlarında yoktur: gereken metin, stil ve davranış aşağıda birebir. Prototipten bilinçli sapmalar (ileti metni, kart satırı) Görev 12 Step 5'te sahibe gösterilir. Plan spec'e "spec §x" diye gönderir. Satır numaraları `fix/yazim-hatasi-duzelt` `d351b530`'a göredir; dallar birleşince adla bulunur.

## Global Constraints

- **Kısaltmalar.** `LS/` = `OrderDeck.LicenseServer/`, `LT/` = `OrderDeck.LicenseServer.Tests/`, `CO/` = `OrderDeck.Core/`, `AP/` = `OrderDeck.App/`, `LI/` = `OrderDeck.Licensing/`, `WT/` = `OrderDeck.Tests/`. "Blok" = fatura bloğu.
- **Taban ve dallar.** Sahip 23.12'de "plan bitince uygulamaya başla" dedi. Bu yüzden iş, birleşmeleri beklemeden `fix/yazim-hatasi-duzelt`'in üstünde başlar; o dal birleşik müşteri grup okumayı (#603) içerir.
  - **Kollar.** Sunucu kolu: dal `feat/sirket-adina-fatura`, ağaç `<ROOT>` (`.claude/worktrees/sirket-fatura-kod`). Masaüstü kolu: dal `feat/sirket-adina-fatura-masaustu`, ağaç `<ROOT-M>` (`.claude/worktrees/sirket-fatura-masaustu`). İkisi de yazım düzeltme dalının aynı ucundan açılır; o ucun sha'sını yönetici verir.
  - **Yazım düzeltme ilerlerse.** Dal ilerledikçe yönetici yeni ucu dalga aralarında iki kola `git merge` ile alır.
  - **Kollar arası.** Masaüstü kolu, sunucu kolunun sözleşme commit'lerini (Görev 2 ve 4) `git merge` ile alır; işin sonunda sunucu dalına `git merge` ile girer.
  - **Master'a giriş sırası:** önce #603, sonra yazım düzeltme, en son bu iş.
  - **Ad doğrulaması.** Kodlamadan önce plandaki adlar yeniden doğrulanır (spec §11.1; Görev 1 ve 6'nın Step 0'ı).
  - **Git kuralları.** Rebase ve zorla push yok; çıplak `git stash` yok. Push ve PR sahibin sözüyle açılır, PR DRAFT kalır.
- **SQLite göç numarası.** 055 başka işindir (bekleyen yönlendirmeler; dolu sayılır). Bu işin göçü sıradaki boş numaradır, bugün `056_customer_invoice_block.sql`. `MigrationRunner` yalnız `SchemaVersion`'dan büyük numaraları koşar (`CO/Storage/MigrationRunner.cs`, `version <= currentVersion` atlanır): sonradan araya giren küçük numara hiçbir bilgisayarda bir daha koşmaz.
  - 055 tabanda, yazım düzeltme dalındadır. Bu iş master'a yazım düzeltmeden sonra girer ve masaüstü kodu bir masaüstü sürümüyle çıkar. Bu yüzden 055 her bilgisayarda 056'dan önce koşar.
  - Başlarken tabanda 055 yoksa ya da 056 doluysa dur, söyle.
  - Numara kaydıysa plandaki her "056" ve "56" o numara olur.
  - PR'dan önce Görev 12 Step 1'de yeniden denetlenir. Master'da 055 yokken bu PR birleştirilmez.
- **Erişim.** `LS/` ve `CO/`'da `InternalsVisibleTo` yok: LT/WT'nin gördüğü ya da public bir imzada geçen her tür ve üye `public` yazılır. `AP/` `OrderDeck.Tests`'e açık, orada `internal` yeter.
- **Kaynak düzenleme** yalnız Edit/Write araçlarıyla; PowerShell'in `Set-Content`/`Out-File`'ı ile dosya yazılmaz (PowerShell 5.1 Türkçe karakteri bozar).
- **Kapatma anahtarı** `IntakeForm:CompanyInvoiceEnabled` (ortam `IntakeForm__CompanyInvoiceEnabled`), `IntakeFormOptions` (`Section = "IntakeForm"`), `IOptionsMonitor` ile her GET ve POST'ta, **varsayılan `false`**. Kapalıyken bölüm çizilmez (TC Kimlik No alanı bugünkü yerinde, bugünkü hâliyle), gelen fatura değerleri düşer, kayıtta fatura kolonları boş (spec §7). Masaüstü anahtarı bilmez. Okunamayan değer (`true`/`false` dışı, ör. `evet`, `1`) kapalı sayılır ve formu düşürmez; başlangıçta bir kez uyarı yazılır (F1 incelemesi: form müşterinin tek kayıt yolu).
- **Sunucu kolonları** (yalnız nullable; `IntakeFormSubmissions` ve `WpfCustomerProjections`): `InvoiceTitle` (200), `InvoiceTaxNumberProtected` (`TcknProtector.ProtectedMaxLength` = 512; şifreli, asla kırpılmaz), `InvoiceTaxOffice` (100), `InvoiceEInvoiceDeclared` (bit), `InvoiceAddressSameAsShipping` (bit), `InvoiceCity` ve `InvoiceDistrict` (gönderimde 50, projeksiyonda 64 = `CustomerFieldMerge.CityMax`), `InvoiceAddress` (500); projeksiyona ayrıca `InvoiceChangedAt` (blok damgası). Tür ayrı kolon değildir: vergi nosunun uzunluğundan, 10 = şirket, 11 = şahıs şirketi.
- **Masaüstü kolonları** (`Customer`, göç 056): `InvoiceTitle`, `InvoiceTaxNumber` (düz, `Tckn` gibi), `InvoiceTaxOffice`, `InvoiceEInvoiceDeclared`, `InvoiceAddressSameAsShipping` (INTEGER), `InvoiceCity`, `InvoiceDistrict`, `InvoiceAddress`, `InvoiceChangedAt` (INTEGER, unix ms).
- **Tel alan adları** (form akışı, itiş, çekiş; adlar sunucu ve istemci tipinde birebir; kaydın SONUNA, varsayılanlı, yalnız sunucunun çekiş kaydı `WpfCustomerChangeItem`'da `ChangeSeq`'ten önce ve varsayılansız, Görev 4): `InvoiceTitle`, `InvoiceTaxNumber` (düz; sunucu şifreler ve çözer), `InvoiceTaxOffice`, `InvoiceEInvoiceDeclared`, `InvoiceAddressSameAsShipping`, `InvoiceCity`, `InvoiceDistrict`, `InvoiceAddress`; senkron kayıtlarında ayrıca `InvoiceChangedAt`.
- **Blok kuralı (her katmanda aynı).** Blok vergi nosu doluysa vardır; vergi nosu boş blok boştur (sekiz parça boş). Damgalı boş blok bir değerdir: kaldırılmış. Blok her yolda BÜTÜN yazılır ya da bütün doldurulur (form, birim kuralı, doldurma, yazım düzeltme, kaldırma); karışık blok yoktur ve "boş form alanı yazılmaz" kuralı bloğun parçalarına uygulanmaz. "Kargo adresiyle aynı" seçiliyken fatura il/ilçe/adresi boştur.
- **Form girdisi.** Fatura alanlarında `[Required]`/`[StringLength]` yok (gizli tarafın hatası gönderimi kilitlerdi, spec §4); bütün denetim `OnPostSubmitAsync`'te, yalnız anahtar açık + Kurumsal seçiliyken. Fatura türü `string`: `personal` | `company`; boş, yok ya da başka değer `personal`. Bool alanlar `CheckboxProperties` yansımasıyla `DropMalformedCheckboxes`'a kendiliğinden girer.
- **Ekran metinleri** (prototipten birebir):
  - Yer: "WhatsApp Numarası" alanından sonra, WhatsApp/SMS izinlerinden önce.
  - `fieldset` + `legend` "Fatura türü"; iki parçalı düğme görünümünde iki radyo: "Bireysel" (`personal`, varsayılan seçili) ve "Kurumsal" (`company`).
  - Bireysel tarafı bugünkü alandır, değişmez: "TC Kimlik No" + "(opsiyonel — fatura için)", yer tutucu "11 haneli", `maxlength=11`.
  - Kurumsal tarafı, sırayla: bilgi notu "ⓘ Şahıs şirketiyseniz vergi no yerine TC kimlik numaranızı yazın."; iki sütun "VKN/TCKN *" (yer tutucu "10 ya da 11 hane", `maxlength=11`, `inputmode=numeric`) | "Vergi Dairesi *" ("Örn. Kadıköy", `maxlength=100`); iki sütun "Firma Adı *" ("Vergi levhasındaki unvan", `maxlength=200`) | kutu "E-fatura mükellefiyim"; kutu "Fatura adresi kargo adresiyle aynı" (varsayılan işaretli); işaret kalkınca iki sütun "Fatura ili *" (ilk seçenek "Seçin") | "Fatura ilçesi *" ("Önce il seçin" / "Seçin"), altında "Fatura adresi *" (2 satırlık metin kutusu, "Mahalle, cadde, sokak, bina/daire no", `maxlength=500`).
- **İstemci ve sunucunun ortak iletileri** (birebir): "VKN/TCKN gerekli." · "VKN/TCKN yalnız rakam olmalı." · "VKN/TCKN şirkette 10 hane, şahıs şirketinde 11 haneli TC Kimlik No olmalı." (alanın etiketi ve öbür iletilerle aynı yazım; Görev 12 uçtan uca turunda hizalandı: önceki yazım "TC kimlik no") · "Vergi numarası geçersiz görünüyor. Vergi levhanızdaki numarayı kontrol edin." · "TC Kimlik No 0 ile başlayamaz." · "TC Kimlik No geçersiz. Kimliğindeki numarayı kontrol et." (prototipteki "Kimlikteki" aktarma farkı; Bireysel tarafın bugünkü iletisiyle aynı söz, büyük/küçük harf dahil; Görev 12 uçtan uca turunda hizalandı: önceki yazım "TC kimlik no") · "Vergi dairesi gerekli." · "Firma adı gerekli." · "Fatura ili seçin." · "Fatura ilçesi seçin." (yalnız il seçiliyken) · "Fatura adresi gerekli.". Özet bugünkü kalıp: "Şu alanlar hatalı: {etiketler}. Düzeltip tekrar dene." (etiketler VKN/TCKN, Vergi Dairesi, Firma Adı, Fatura ili, Fatura ilçesi, Fatura adresi). Bireysel TCKN iletileri bugünkü `TcknValidator` iletileridir.
- **Yalnız sunucunun iletileri** (tarayıcıda `maxlength` ve liste engeller): "Listeden bir il seçin." · "{il} iline ait bir ilçe seçin." (bugünkü kargo iletileri) · "En fazla 200 karakter" (Firma Adı) · "En fazla 100 karakter" (Vergi Dairesi) · "En fazla 500 karakter" (Fatura adresi).
- **Kişisel veri.** Vergi no TCKN gibi işlenir: sunucuda `TcknProtector` (ortak amaç; sınıf belgesindeki kolon listesi güncellenir), sessionStorage taslağına, WhatsApp taslağına ve günlüğe girmez; günlükte yalnız Id ve sayı. Unvan `FullName`/`DisplayName`'e yazılmaz (termal etiket, WhatsApp {ad} ve arama değişmez). Depo herkese açık: testte VKN `TestVkn` (yeni), TCKN `TestTckn`, telefon `TestPhone`, firma adı `"Örnek Tekstil Ltd. Şti."`, kimlik bilgisi `$"{prefix}-{Guid.NewGuid():N}"`; gerçek numara ya da düz kimlik bilgisi yok, 11111111111 yazılmaz (`new string('1', 11)` dahil; gerekirse `new EInvoiceSettings().DefaultTckn` okunur); 10 ve 11 haneli rakam dizisi `InlineData`'ya da düz yazılmaz: `TestVkn`/`TestTckn` (MemberData) ya da çalışma anında üretilir; değişken adında password/secret/token yok.
- **Göçler yalnız genişletir.** Sunucu: nullable `AddColumn`, geri doldurma ve varsayılan değer yok; desen `LS/Data/Migrations/20261219015617_OrderReturns.cs` (Türkçe özet, "genişletme", `Down` elle çalıştırılmaz) + `.Designer.cs` + `LicenseDbContextModelSnapshot.cs`. Masaüstü: `ALTER TABLE … ADD COLUMN`, göç damga uydurmaz, tetikleyicilerde yalnız yerleşik SQL (`od_*` uygulama fonksiyonu yok: önceki sürüm şema 56'da çalışmalı).
- **Araçlar.** `<SP>` = yerel betik klasörü (`ydt.sh`, `dnrun.sh`); mutlak yolu uygulayan ajana ayrıca verilir, herkese açık depoya yazılmaz. Her `dotnet build` ve `dotnet ef` `bash <SP>/dnrun.sh <etiket> -- <komut>` ile koşar (makine geneli kilit). Test kısaltmaları (`<ağaç>` görevin ağacı; her ad `FullyQualifiedName~` önekini alır; bir çağrıya birden çok filtre verilebilir, en çok 3'ü paralel koşar):
  - `T(A|B)`: `cd <ağaç> && bash <SP>/ydt.sh <etiket> srv '(FullyQualifiedName~A|FullyQualifiedName~B)&Category!=Testcontainers'` — InMemory, Docker istemez.
  - `S(A|B)` (**gerçek SQL**): `cd <ağaç> && bash <SP>/ydt.sh <etiket> srv 'FullyQualifiedName~A|FullyQualifiedName~B'`. Önce `docker info` yanıt vermeli; vermiyorsa koşma, dur ve söyle. Yeni SQL sınıfı `[Collection(SqlServerCollection.Name)]` + `[Trait("Category", "Testcontainers")]` taşır, `SqlServerContainerFixture.CreateDatabaseAsync()` kullanır (desen `LT/Data/IntakeKvkkAcknowledgementMigrationTests.cs`).
  - `W(A|B)`: `cd <ağaç> && bash <SP>/ydt.sh <etiket> wpf 'FullyQualifiedName~A|FullyQualifiedName~B'` — `WT/`.
  - Çıkış kodu: 0 yeşil; 1 test düştü ya da filtre hiçbir test bulmadı; 2 derleme hatası; 75 kilit meşgul, hiçbir şey koşmadı → aynı komutu yeniden koş. Günlükler `<SP>/ydt-logs/<etiket>/`.
- **Anahtarı açık testler** `LT/TestHelpers/CompanyInvoiceFactory.cs` (Görev 2; `ApiFactory.ExtraConfig`'e `["IntakeForm:CompanyInvoiceEnabled"] = "true"`) ile koşar; kapalı davranış düz `ApiFactory` ile.
- **Commit.** Görevlerdeki `git commit -m "…"` şunun kısaltmasıdır: `git add -- <görevin Files yolları>`, sonra `git commit -m "…" -m "Co-Authored-By: Claude Opus 4.6 <noreply@anthropic.com>" -- <aynı yollar>`. `git add -A` yok. Mesaj Türkçe, emir kipinde.
- **Yayın.** Merge, deploy, masaüstü sürümü ve anahtarın açılması yayın sırasında yapılmaz; zamanı sahip söyler. Sıra (spec §11): sunucu (anahtar kapalı; politika metni bu sürümde) → masaüstü sürümü, bütün bilgisayarlar güncellenir → anahtar açık. VPS'e erişim ve `.env` değişikliği sahibin sözüyle.
- **Kapsam dışı** (spec §4): Shopper, panel kartı, masaüstünde fatura bilgisi girme ya da düzeltme (yalnız "kaldır"), bankada unvan eşleşmesi, Fatura Profili / Alıcı Posta Kutusu / 46–52. sütunlar, GİB sorgusu, yayıncı başına aç/kapa, Dönem Raporu ekranının sütunları, form gönderimlerinin kişi bazında KVKK silmesi.

## Review Focus

1. **Şirket müşterisi yeni Kurumsal formla bloğunu değiştirir** (önce ayrı fatura adresi, şimdi "kargo adresiyle aynı"; ya da yeni unvan ve vergi dairesi). Beklenen: eski fatura il/ilçe/adresi ve eski parçalar her kimlik satırında ve sunucu birim kuralında tamamen yenisiyle değişir, karışık blok kalmaz. Test: Görev 7 (form yazımı), Görev 4 ve 8 (birim kuralı).
2. **"Fatura türü" alanı gelmez ya da tanınmayan değerle gelir** (anahtar açılmadan önce açılmış sekme, bot, elle istek: alan yok, `""`, `kurumsal`, `COMPANY`). Beklenen: Bireysel sayılır, kayıt bugünkü gibi açılır, TCKN bugünkü kuralla işlenir, fatura kolonları boş, hata yok; başka alan hatasıyla dönerse Bireysel işaretli çizilir. Test: Görev 2 (kayıt), Görev 3 (yeniden çizim).
3. **Bireysel gönderim başka bir alan hatasıyla geri döner ya da yeni kutulara bozuk değer gelir** ("on", "1", "evet", ""). Beklenen: sayfa çökmez; yeniden çizimde Bireysel seçili, Kurumsal tarafı boş ve "Fatura adresi kargo adresiyle aynı" işaretli (disabled kutunun gizli "false"u onu söndürmez); geçerli Kurumsal formda bozuk "aynı" değeri işaretsiz sayılır ve fatura adresi istenir. Test: Görev 3.
4. **Kaldırılan şirket faturası geri gelmez.** "Şirket faturasını kaldır"dan sonra tek seferlik yetişmenin eski formu ya da geç işleyen bilgisayarın eski tarihli formu bloğu geri getirmez; yalnız kaldırmadan sonra gönderilmiş yeni Kurumsal form getirir. Test: Görev 9 (yetişme), Görev 10 (form ve kaldırma), Görev 8 (iki bilgisayar: eski form kaldırmadan önce ve sonra).
5. **Sunucu vergi nosunu çözemez** (anahtar kaybı): akış o satırın bloğunu hiç göndermez (dokuz alan null, damga dahil). Beklenen: hiçbir bilgisayar (damgası eşit, eski ya da bloğu hiç olmayan) bloğunu silmez ya da damgalı boş yapmaz, kart ve Excel yerel bloğu göstermeye devam eder, o kişiye 11111111111 yazılmaz. Test: Görev 4 (akış), Görev 8 (iki bilgisayar).

## Dosya haritası

**Sunucu, yeni:** `LS/Services/IntakeForm/{VknValidator,IntakeFormOptions,CompanyInvoice}.cs`; `LS/Data/Migrations/<zaman>_IntakeCompanyInvoice.cs` ve `<zaman>_CustomerInvoiceBlock.cs` (+ `.Designer.cs`); `LT/TestHelpers/{TestVkn,CompanyInvoiceFactory}.cs`.

**Sunucu, değişen:** `LS/Pages/Public/IntakeForm.cshtml(.cs)`, `LS/Pages/Public/_GizlilikPolitikasi.cshtml`, `LS/Services/IntakeForm/{IntakeFormService,KvkkNotice}.cs`, `LS/Domain/{IntakeFormSubmission,WpfCustomerProjection}.cs`, `LS/Data/LicenseDbContext.cs`, `LS/Data/Migrations/LicenseDbContextModelSnapshot.cs`, `LS/Controllers/IntakeFormController.cs`, `LS/Controllers/Licenses/{LicensesWpfCustomersSyncController,LicensesWpfCustomersPullController}.cs`, `LS/Services/CustomerSync/{CustomerSyncFields,CustomerFieldMerge}.cs`, `LS/Services/CustomerSync/UsernameFix/UsernameFixFieldRules.cs`, `LS/Services/Privacy/TcknProtector.cs` (yalnız belge), `LS/Program.cs`, `deploy/{docker-compose.yml,README.md}`, `web/app/(tr)/gizlilik-politikasi/page.tsx`, `web/app/(en)/en/privacy-policy/page.tsx`.

**Paylaşılan sözleşme:** `LI/Api/Models/IntakeFormDtos.cs`, `LI/Api/Models/WpfCustomerSyncDtos.cs` (yalnız sunucu kolu değiştirir).

**Masaüstü, yeni:** `CO/Storage/Migrations/056_customer_invoice_block.sql`, `CO/Customers/InvoiceBlock.cs`, `AP/Formatting/InvoiceText.cs`, `AP/ViewModels/PeriodReportSheets.cs`, `WT/TestHelpers/TestVkn.cs`.

**Masaüstü, değişen:** `CO/Customers/{Customer,CustomerSyncState,CustomerUnitMerge}.cs`, `CO/Storage/Repositories/{CustomerRepository,CustomerSyncRepository,LabelRepository}.cs`, `CO/Sales/PeriodReport.cs`, `AP/Services/IntakeForm/{IntakeFormSyncService,IntakeFormSyncHostedService}.cs`, `AP/Services/Sync/{WpfCustomerProjectionSyncService,CustomerChangesPullService}.cs`, `AP/ViewModels/{CustomerDetailViewModel,PeriodReportViewModel}.cs`, `AP/Views/Drawers/CustomerDetailDrawer.xaml`.

**Sözleşmesi değişen mevcut testler:** `LT/Pages/Public/IntakeFormKvkkTests.cs` (sürüm ve üç özet, Görev 5), `LT/Services/CustomerSync/CustomerSyncFieldsWithoutTests.cs` (`Members`, `Full`; Görev 4), `WT/Licensing/LicenseApiClientTests.cs` (`ServerSyncItemFields`, `ServerChangeItemFields` ve iki tam dolu öğe testinin fikstürü; Görev 4), `WT/Sync/{ServerCustomerFieldMerge,FakeCustomerServer}.cs` (sunucu kâhini, Görev 8), `WT/Services/Sync/WpfCustomerProjectionSyncServiceTests.cs` (33 özellik → 42, Görev 8), `WT/Customers/CustomerUnitMergeTests.cs` (`WithoutScrubbedUnits_yedi_birimi_siler_kalanini_tasir` → sekiz birim, Görev 8), şema sürümünü iddia eden dokuz dosya (Görev 6). Öbür testler değişmeden yeşil kalır.

## Görev sırası ve paralellik

| Görev | Spec | Saat | Bekler | Kol | Paylaşılan dosya |
|---|---|---|---|---|---|
| 1 VKN doğrulayıcı ve test üreticisi | §6, §14 | 2 | — | sunucu | — |
| 2 Sunucu kaydı: anahtar, kurallar, kolonlar, form akışı | §6, §7 | 7,5 | 1 | sunucu | `IntakeForm.cshtml.cs`, `LicenseDbContext.cs` + snapshot, `Program.cs`, `deploy/*`, `LI/…/IntakeFormDtos.cs` |
| 3 Form görünümü ve istemci aynası | §6 | 6,5 | 2 | sunucu | `IntakeForm.cshtml`, `IntakeForm.cshtml.cs` |
| 4 Projeksiyon blok birimi | §7, §9 | 8,5 | 1, 2 (göç sırası) | sunucu | `LicenseDbContext.cs` + snapshot, `LI/…/WpfCustomerSyncDtos.cs`, `WT/Licensing/LicenseApiClientTests.cs` |
| 5 KVKK metni | §10 | 3,5 + sahip | 3 | sunucu | `IntakeForm.cshtml`, `IntakeFormKvkkTests.cs` |
| 6 Masaüstü şeması, model, kişi kuralı | §8 | 4,5 | — | masaüstü | `CustomerRepository.cs`, sürüm iddia eden dokuz test |
| 7 Form uygulaması | §8 | 5,5 | 2, 6 | masaüstü | `CustomerRepository.cs`, `IntakeFormSyncService.cs` |
| 8 Senkron aynası | §8, §9 | 8 | 4, 6, 7 | masaüstü | `CustomerSyncRepository.cs`, `CustomerChangesPullService.cs`, `WT/Sync/*` |
| 9 Tek seferlik yetişme | §8 | 5 | 7, 8 | masaüstü | `CustomerRepository.cs`, `IntakeFormSyncService.cs`, `CustomerChangesPullService.cs` |
| 10 Masaüstü kartı | §8 | 4,5 | 6, 7 | masaüstü | `CustomerRepository.cs`, `CustomerDetailViewModel.cs` |
| 11 Dönem Raporu | §8 | 6,5 | 6, 10 | masaüstü | `LabelRepository.cs`, `PeriodReport.cs`, `PeriodReportViewModel.cs` |
| 12 Açılış ve teslim | §11, §12 | 5 | hepsi | — | — |
| **Toplam** | | **67** | | | |

- **İki kol paralel yürür.** Sunucu kolu `<ROOT>`'ta 1 → 2 → 3 → 4 → 5 (5'in metin onayı 3 biter bitmez istenir, commit'i onaydan sonra). Masaüstü kolu `<ROOT-M>`'de 6 hemen başlar; 7'den önce Görev 2'nin, 8'den önce Görev 4'ün commit'i masaüstü dalına `git merge` ile alınır. Önerilen masaüstü sırası 6 → 7 → 10 → 11 → 8 → 9 (4 erken biterse 8, 7'den hemen sonra; 10 ve 11 de 8'den sonra gelebilir).
- **Aynı dosyaya yazanlar sırayla:** `IntakeForm.cshtml` 3 → 5; `IntakeForm.cshtml.cs` 2 → 3; `LicenseDbContext.cs` + snapshot 2 → 4 (4'ün göçü 2'nin commit'inden sonra üretilir); `CustomerRepository.cs` 6 → 7 → 10 → 9; `IntakeFormSyncService.cs` 7 → 9; `CustomerChangesPullService.cs` 8 → 9; `LI/` sözleşmeleri yalnız sunucu kolunda (2, 4).
- **`dotnet` işleri makine genelinde sırayla koşar** (`ydt.sh`/`dnrun.sh` kilidi; 75 dönerse aynı komut yeniden). Paralellik kod yazımındadır; iki kolun testleri kilitte sıraya girer.
- Tek PR (Görev 12): merge sunucuyu ve web politikasını yayına alır (anahtar kapalı); masaüstü kodu ancak bir masaüstü sürümüyle bilgisayarlara gider (spec §9: sunucu masaüstünden önce).

---

### Görev 1: VKN doğrulayıcı ve test üreticisi

**Files:**
- Create: `LS/Services/IntakeForm/VknValidator.cs`, `LT/TestHelpers/TestVkn.cs`
- Test: `LT/Services/IntakeForm/VknValidatorTests.cs`

**Interfaces:**
- Consumes: `TcknValidator.Validate` (11 hane).
- Produces (`public static class VknValidator`, `TcknValidator` kalıbında, namespace `OrderDeck.LicenseServer.Services.IntakeForm`):
  - `Normalize(string? raw) : string?` — dış boşluk kırpılır, boş → null; iç boşluk silinmez (prototipte "yalnız rakam" iletisi).
  - `Validate(string? taxNumber) : string?` — geçerliyse null. Sıra prototipin `taxNoError`'u: boş → `RequiredMessage`; ASCII rakam dışı karakter (`char.IsAsciiDigit`) → `DigitsMessage`; 10 hane → kontrol hanesi tutmazsa `VknInvalidMessage`; 11 hane → ilk hane 0 ise `SoleLeadingZeroMessage`, `TcknValidator.Validate` hata verirse `SoleInvalidMessage`; başka uzunluk → `LengthMessage`.
  - `IsWellFormed(string? taxNumber) : bool` — boş ya da (yalnız ASCII rakam ve uzunluk 10/11); kontrol hanesine bakmaz (senkron ucunun bozukluk ölçütü, Görev 4).
  - `public const string RequiredMessage, DigitsMessage, LengthMessage, VknInvalidMessage, SoleLeadingZeroMessage, SoleInvalidMessage` — Global Constraints'teki altı ortak ileti, bu sırayla.
  - `TestVkn` (`LT/TestHelpers/`; WPF kopyası Görev 6'da): `NewValid() : string` (ilk hane 0–9 rastgele), `StartingWithZero() : string`, `WithWrongCheckDigit() : string`, `FromFirstNine(int[] firstNine) : string`. Kontrol hanesini aşağıdaki algoritmayla hesaplar.
- Kontrol hanesi (prototipin `vknValid`'i, spec §6 "yaygın kullanılan algoritma"):

```csharp
// v: 10 ASCII rakam; soldan i = 0..8.
var sum = 0;
for (var i = 0; i < 9; i++)
{
    var t = (v[i] - '0' + 9 - i) % 10;
    var x = t * (1 << (9 - i)) % 9;
    if (t != 0 && x == 0) x = 9;
    sum += x;
}
return (10 - sum % 10) % 10 == v[9] - '0';
```

- [ ] **Step 0: Tabanı denetle** — `<ROOT>`, yazım düzeltme dalının yöneticinin verdiği ucundan açıldı: `git -C <ROOT> merge-base --is-ancestor <o uç> HEAD` başarılı döner. Planın dayandığı adlar adla bulunur: `IntakeFormModel.IntakeFormInput`, `SmsConsentAvailable`, `UsernameFixForms.NamesOf`, `SaveSubmissionAsync`'in `dataControllerVersion` parametresi, `CustomerFieldUnits`, `UsernameFixFieldRules.ExcludedUnits`. Tutmayan varsa dur, söyle.
- [ ] **Step 1: Algoritmayı depo dışında doğrula** (spec §14) — birden çok bağımsız kaynaktaki algoritmayı ve bilinen herkese açık birkaç VKN örneğini deponun dışındaki bir karalama betiğinde dene. Örnek numaralar depoya, commit mesajına, PR'a yazılmaz; commit gövdesine yalnız "N kaynak, M örnek, hepsi tuttu". Tutmayan örnek varsa dur, sahibe söyle.
- [ ] **Step 2: Başarısız testleri yaz**

```csharp
[Fact] public void Uretilen_gecerli_VKN_kabul_edilir() { /* 200 × TestVkn.NewValid() → Validate null */ }
[Fact] public void Sifirla_baslayan_gecerli_VKN_kabul_edilir() { /* StartingWithZero() → null, IsWellFormed true */ }
[Fact] public void Kontrol_hanesi_tutmayan_VKN_reddedilir() { /* WithWrongCheckDigit() → VknInvalidMessage */ }
[Theory] /* "", "   " → Required; "12345 6789", tam genişlik rakamlı 10 karakter → Digits; 9 ve 12 rakam (çalışma anında üretilir) → Length */
public void Bicim_iletileri(string input, string expected) { }
[Fact] public void On_bir_hane_TCKN_kuraliyla_denetlenir() { /* TestTckn.NewValid() → null; "0" + 10 rakam → SoleLeadingZero; son hanesi +1 TCKN → SoleInvalid */ }
[Fact] public void Kontrol_hanesinin_t_sifir_ve_dokuz_dallari() { /* FromFirstNine'da i. hane = i (t = 9, x = 9 dalı) ve i+1 (t = 0 dalı) → null; aynı desende son hane +1 → VknInvalid */ }
[Fact] public void Normalize_dis_boslugu_kirpar_bosu_null_yapar() { }
[Theory] /* MemberData: null, "", TestVkn.NewValid(), TestTckn.NewValid() → true; üretilmiş 9 ve 12 rakam, "12a4567890" → false */ public void IsWellFormed(string? input, bool expected) { }
[Fact] public void Iletiler_birebir() { /* altı sabit Global Constraints'teki metinlere eşit */ }
```

- [ ] **Step 3: Doğrula** — Run: `T(VknValidator)`. Expected: derleme FAIL (`VknValidator`, `TestVkn` yok).
- [ ] **Step 4: Uygula** — `VknValidator` ve `TestVkn`.
- [ ] **Step 5: Koş** — Run: `T(VknValidator|TcknValidator)`. Expected: PASS.
- [ ] **Step 6: Commit** — `git commit -m "feat(form): VKN/TCKN doğrulayıcı ve test üreticisi"`

---

### Görev 2: Sunucu kaydı — anahtar, kurallar, kolonlar, form akışı

**Files:**
- Create: `LS/Services/IntakeForm/IntakeFormOptions.cs`, `LS/Services/IntakeForm/CompanyInvoice.cs`, `LS/Data/Migrations/<zaman>_IntakeCompanyInvoice.cs` (+ `.Designer.cs`), `LT/TestHelpers/CompanyInvoiceFactory.cs`
- Modify: `LS/Pages/Public/IntakeForm.cshtml.cs` (kurucu `:34`, `IntakeFormInput` `:115-242`, `OnGetAsync` `:256`, `OnPostSubmitAsync`'te TCKN bloğu `:400-405` ve `SaveSubmissionAsync` çağrısı `:563-584`), `LS/Services/IntakeForm/IntakeFormService.cs` (`SaveSubmissionAsync` `:163-253`), `LS/Domain/IntakeFormSubmission.cs`, `LS/Data/LicenseDbContext.cs` (`mb.Entity<IntakeFormSubmission>` `:400-422`), `LS/Data/Migrations/LicenseDbContextModelSnapshot.cs`, `LS/Controllers/IntakeFormController.cs` (`SubmissionBody` `:44-48`, `GetSubmissions` `:113-121`), `LI/Api/Models/IntakeFormDtos.cs` (`IntakeFormSubmissionDto`), `LS/Program.cs` (`IntakeLoginOptions` kaydının yanı `:595`), `deploy/docker-compose.yml` (`CustomerUsernameFix__Enabled` satırının altı), `deploy/README.md` (`.env` örneğinde `CustomerUsernameFix__Enabled=` altı)
- Test: `LT/Services/IntakeForm/CompanyInvoiceRulesTests.cs`, `LT/Pages/Public/IntakeFormCompanyInvoiceSubmitTests.cs`, `LT/Services/IntakeForm/IntakeFormOptionsTests.cs`, `LT/Services/IntakeForm/IntakeFormServiceTests.cs` (ekleme), `LT/Controllers/IntakeFormControllerTests.cs` (ekleme), `LT/Data/IntakeCompanyInvoiceMigrationTests.cs` (**SQL**), `WT/Licensing/IntakeFormSubmissionDtoParityTests.cs`

**Interfaces:**
- Consumes: Görev 1 `VknValidator`; `TurkeyRegions.MatchCity/MatchDistrict`; `TcknProtector.Protect/Unprotect`.
- Produces:
  - `public sealed class IntakeFormOptions { public const string Section = "IntakeForm"; public bool CompanyInvoiceEnabled { get; set; } }`; `Program.cs`'te hoşgörülü bağlama: değer yalnız `bool.TryParse` tutarsa kullanılır, tutmazsa `false` ve başlangıçta bir uyarı (anahtar adıyla); `IOptionsMonitor`'un değişim izlemesi korunur. Compose satırı `      IntakeForm__CompanyInvoiceEnabled: "${IntakeForm__CompanyInvoiceEnabled:-false}"` (yorum `CustomerUsernameFix__Enabled`'ınki gibi: ne açar, varsayılan neden "false"); README'de `IntakeForm__CompanyInvoiceEnabled=` ve açıklaması (masaüstü sürümü bütün bilgisayarlara yayılmadan açılmaz; değişince `docker compose up -d license-server`).
  - `public sealed record CompanyInvoice(string Title, string TaxNumber, string TaxOffice, bool EInvoiceDeclared, bool AddressSameAsShipping, string? City, string? District, string? Address)`.
  - `public sealed record CompanyInvoiceResult(CompanyInvoice? Invoice, IReadOnlyList<KeyValuePair<string, string>> Errors)`; anahtarlar `IntakeFormInput` özellik adlarıdır (`InvoiceTaxNumber` …), sayfa önüne `Input.` ekler.
  - `public static class CompanyInvoiceRules`: `public static Evaluate(string? taxNumber, string? taxOffice, string? title, bool eInvoiceDeclared, bool sameAsShipping, string? city, string? district, string? address) : CompanyInvoiceResult` — hatalar varsa `Invoice` null, bütün hatalar birlikte. Kurallar: vergi no `VknValidator.Normalize` + `Validate`; daire ve unvan kırpılır, boşsa iletileri, sınırı aşarsa "En fazla 100/200 karakter"; `sameAsShipping` false ise il `MatchCity` (boş → "Fatura ili seçin.", yok → "Listeden bir il seçin."), il tutunca ilçe `MatchDistrict` (boş → "Fatura ilçesi seçin.", yok → "{il} iline ait bir ilçe seçin."), adres kırpılır (boş → "Fatura adresi gerekli.", > 500 → "En fazla 500 karakter"); `true` ise son üç null ve denetlenmez. Sabitler `public const string TaxOfficeRequiredMessage, TitleRequiredMessage, InvoiceCityRequiredMessage, InvoiceDistrictRequiredMessage, InvoiceAddressRequiredMessage` (Görev 3'ün testi okur).
  - `IntakeFormInput` sonuna (öznitelik yok): `string? InvoiceKind { get; set; } = "personal"`, `string? InvoiceTitle`, `string? InvoiceTaxNumber`, `string? InvoiceTaxOffice`, `bool InvoiceEInvoiceDeclared`, `bool InvoiceAddressSameAsShipping { get; set; } = true`, `string? InvoiceCity`, `string? InvoiceDistrict`, `string? InvoiceAddress`.
  - `IntakeFormModel`: kurucu `IOptionsMonitor<IntakeFormOptions>` alır; `public bool CompanyInvoiceAvailable { get; private set; }` GET'te ve POST'ta `Config` okunur okunmaz kurulur (`SmsConsentAvailable` deseni); `public const string InvoiceKindPersonal = "personal", InvoiceKindCompany = "company"`.
  - **POST kuralı** (TCKN bloğunun yerine): `company = CompanyInvoiceAvailable && Input.InvoiceKind == InvoiceKindCompany` (ordinal). Kurumsal: `Input.Tckn = null`, TCKN denetlenmez (kayıtlı TCKN'ye dokunulmaz, spec §6); `CompanyInvoiceRules.Evaluate` hataları `ModelState`'e `Input.` önekiyle (yeniden çizimde alanlar öbür alanlar gibi yazıldığı hâliyle görünür; F1 incelemesi etkisiz "normalize hâliyle geri yaz" satırını kaldırdı). Bireysel ya da anahtar kapalı: TCKN bugünkü gibi, fatura değerleri kayda gitmez. `_linkBuilder.Build` değişmez.
  - `SaveSubmissionAsync(..., int? dataControllerVersion = null, CompanyInvoice? invoice = null)` — null ise sekiz kolon null; doluysa `InvoiceTaxNumberProtected = _tckn.Protect(invoice.TaxNumber)`, öbürleri aynen (bool'lar `bool?` kolona).
  - `IntakeFormSubmission`'a sekiz özellik (adlar Global Constraints'te; bool'lar `bool?`); EF: `InvoiceTitle` 200, `InvoiceTaxNumberProtected` `TcknProtector.ProtectedMaxLength`, `InvoiceTaxOffice` 100, `InvoiceCity`/`InvoiceDistrict` 50, `InvoiceAddress` 500.
  - `SubmissionBody` ve `IntakeFormSubmissionDto` sonuna bu sırayla: `string? InvoiceTitle, string? InvoiceTaxNumber` (çözülmüş, `_tckn.Unprotect`), `string? InvoiceTaxOffice, bool? InvoiceEInvoiceDeclared, bool? InvoiceAddressSameAsShipping, string? InvoiceCity, string? InvoiceDistrict, string? InvoiceAddress`; istemcide hepsi `= null`. Vergi no bir kez çözülür; boşsa ya da çözülemezse sekiz alanın hepsi null gider (karışık blok yok; Görev 4'ün akış kuralıyla aynı, F1 incelemesi).
  - `CompanyInvoiceFactory : ApiFactory` — `ExtraConfig` `["IntakeForm:CompanyInvoiceEnabled"] = "true"`; `LogApiFactory` deseninde `public LogRecorderProvider Log` (alt sınır `LogLevel.Debug`, host süzgeci `AddFilter<LogRecorderProvider>(null, LogLevel.Debug)`).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// CompanyInvoiceRulesTests (saf)
[Theory] /* "", "12a4567890", 9 rakam, kontrol hanesi bozuk VKN, "0" + 10 rakam, bozuk 11 hane → VknValidator'ın iletisi, anahtar InvoiceTaxNumber */
public void Vergi_no_iletileri(string taxNumber, string message) { }
[Theory] /* daire "", "  ", 101 karakter; unvan "", 201 karakter */ public void Daire_ve_unvan_iletileri(string field, string value, string message) { }
[Theory] /* aynı = false: il "", "Atlantis"; il tamam + ilçe "", başka ilin ilçesi; adres "", 501 karakter */
public void Ayri_fatura_adresi_iletileri(string field, string value, string message) { }
[Fact] public void Il_bosken_yalniz_il_hatasi_doner() { }
[Fact] public void Gecerli_girdi_kirpilmis_ve_listedeki_yazimla_doner() { /* "  Örnek Tekstil Ltd. Şti.  "; "istanbul"/"kadıköy" → "İstanbul"/"Kadıköy" */ }
[Fact] public void Ayni_isaretliyken_fatura_adresi_null_ve_denetlenmez() { }
[Fact] public void Birden_cok_hata_birlikte_doner_ve_Invoice_null() { }
// IntakeFormCompanyInvoiceSubmitTests (CompanyInvoiceFactory)
[Fact] public async Task Kurumsal_gecerli_VKN_ile_kayit_acilir_vergi_no_sifreli() { /* InvoiceTitle ve InvoiceTaxOffice kırpılmış; InvoiceTaxNumberProtected "CfDJ8" ile başlar, Unprotect == VKN; InvoiceAddressSameAsShipping true, il/ilçe/adres null; TcknProtected null */ }
[Fact] public async Task Kurumsal_sahis_sirketi_on_bir_haneli_TCKN_ile_kabul_edilir() { }
[Fact] public async Task Kurumsal_secilince_TC_Kimlik_No_dusurulur_ve_denetlenmez() { /* Input.Tckn "abc" → kayıt açılır, TcknProtected null */ }
[Fact] public async Task Kurumsal_hatali_girdide_kayit_acilmaz() { /* bozuk kontrol haneli VKN → 200 sayfa, satır sayısı 0 */ }
[Fact] public async Task Bireysel_secilince_kurumsal_degerler_dusurulur_TCKN_bugunku_gibi() { }
[Theory] /* alan hiç yok, "", "kurumsal", "COMPANY" */
public async Task Fatura_turu_gelmez_ya_da_taninmazsa_bireysel_sayilir(string? kind) { /* kurumsal alanlar ve geçerli TCKN postalanır → satır açılır, TCKN şifreli kayıtta, sekiz fatura kolonu null, hata yok */ }   // Review Focus 2
[Fact] public async Task Kurumsal_gonderimin_WhatsApp_taslaginda_fatura_bilgisi_yok() { /* onay ekranındaki waLink metninde unvan, VKN ve daire geçmez */ }
[Fact] public async Task Kurumsal_gonderim_gunluge_fatura_bilgisi_yazmaz() { /* geçerli ve hatalı Kurumsal POST sonrası Log.Entries'in ileti ve istisna metninde unvan, VKN ve daire geçmez */ }
// düz ApiFactory (anahtar kapalı)
[Fact] public async Task Anahtar_kapaliyken_kurumsal_gonderim_bireysel_islenir_gecersiz_VKN_hata_vermez() { }
// IntakeFormOptionsTests (CustomerUsernameFixOptionsTests deseni)
[Fact] public void Varsayilan_kapali() { /* ayarsız false; UseSetting ile true */ }
[Fact] public void Compose_ortam_degiskeni_varsayilani_false() { }
// IntakeFormServiceTests
[Fact] public async Task SaveSubmissionAsync_kurumsal_blogu_sifreli_vergi_noyla_yazar() { }
[Fact] public async Task SaveSubmissionAsync_fatura_yoksa_sekiz_kolon_bos() { }
// IntakeFormControllerTests
[Fact] public async Task Get_form_submissions_fatura_alanlarini_vergi_nosu_cozulmus_doner() { }
[Fact] public async Task Get_form_submissions_faturasiz_gonderimde_alanlar_null() { }
// IntakeCompanyInvoiceMigrationTests (SQL; IntakeKvkkAcknowledgementMigrationTests deseni)
[Fact] public async Task Eski_kayitlar_bos_kalir_sekiz_kolon_nullable_eklenir() { /* uzunluklar 200/512/100/50/50/500, iki bit kolon nullable, eski satırda sekizi de NULL */ }
// WT IntakeFormSubmissionDtoParityTests
[Fact] public void Sunucu_govdesi_ve_istemci_tipi_ayni_alanlari_ayni_sirayla_tasir() { /* IntakeFormController.SubmissionBody ve IntakeFormSubmissionDto kurucu parametreleri: adlar ordinal ve sıra aynı, tipler Nullable.GetUnderlyingType ile aynı */ }
```

- [ ] **Step 2: Doğrula** — Run: `T(CompanyInvoiceRules|IntakeFormCompanyInvoiceSubmit|IntakeFormOptions)`. Expected: derleme FAIL.
- [ ] **Step 3: Uygula** — seçenekler, kurallar, girdi, POST kuralı, servis, varlık, eşleme, akış ve istemci DTO'su.
- [ ] **Step 4: Göçü üret** — Run (Git Bash): `cd <ROOT> && bash <SP>/dnrun.sh g2 -- dotnet ef migrations add IntakeCompanyInvoice --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations`. `Up` yalnız `IntakeFormSubmissions`'a sekiz nullable `AddColumn` içerir; başka fark varsa dur. Özet yorumu OrderReturns deseninde.
- [ ] **Step 5: Koş** — Run: `T(IntakeForm|CompanyInvoiceRules|VknValidator|UsernameFixForms|IysConsentWiring)`, `S(IntakeCompanyInvoiceMigration)`, `W(IntakeFormSubmissionDtoParity|LicenseApiClient)`. Expected: PASS.
- [ ] **Step 6: Commit** — `git commit -m "feat(form): şirket adına fatura bilgisini kayda al (anahtar kapalı)"`

---

### Görev 3: Form görünümü ve istemci aynası

**Files:**
- Modify: `LS/Pages/Public/IntakeForm.cshtml` (stil `:13-140`; TCKN alanı `:406-410` bölüme taşınır; betikte `tcknError` `:1018`, `fillDistricts` `:1055`, `DRAFT_FIELDS` `:1084`, gönderim kapısı `:1155-1264`), `LS/Pages/Public/IntakeForm.cshtml.cs` (yeniden çizim sıfırlaması)
- Test: `LT/Pages/Public/IntakeFormCompanyInvoicePageTests.cs`

**Interfaces:**
- Consumes: Görev 2 `CompanyInvoiceAvailable`, `InvoiceKindPersonal/Company`, `IntakeFormInput` fatura alanları, `CompanyInvoiceRules` ve `VknValidator` ileti sabitleri.
- Produces (görünüm):
  - Anahtar kapalı: bugünkü HTML, TCKN `.field`'ı bugünkü yerinde; bölümün stil kuralları da çizilmez (`linked-chip` stilinin koşullu `<style>` bloğu deseni), betik bölüm öğeleri yoksa bölüm kodunu atlar.
  - Açık: `fieldset.seg` > `legend.legend` + `.seg-row` içinde iki `label` > `input type="radio" asp-for="Input.InvoiceKind"` (`value="personal" id="kindPersonal"`, `value="company" id="kindCompany"`); `#personalPart` (bugünkü TCKN `.field`'ı); `#companyPart`: `p.info`, `.row2` [VKN | Vergi Dairesi], `.row2` [Firma Adı | `.chk-cell` > `label.check` E-fatura], `label.check` "aynı", `#invAddrPart` [`.row2` il `id="invCitySel"` | ilçe `id="invDistrictSel"`, sonra adres]. Fatura ilçesi seçimi kargo ilçesi gibi bütün ilçeleri `optgroup`'la çizer (JS kapalıyken de seçilebilsin).
  - Sunucunun çizdiği bölümde hiçbir girdi `required`, `disabled` ya da `hidden` taşımaz, bölüm kapları da `hidden` taşımaz: JS kapalıyken iki taraf görünür ve doldurulur, karar sunucunundur (spec §6). Her metin ve seçim girdisi `.field` > `.lbl` + girdi + `span.err asp-validation-for` yapısındadır (`showError`/`labelOf` bağı); bölüme `<button>` eklenmez.
  - Stil (koşullu `<style>` bloğunda; prototipin kuralları birebir, JS yedekleri ve `[hidden]` kuralları eklenmiş). Yedekler ayrı kuraldır: `:has`'ı tanımayan tarayıcı virgüllü listenin tamamını atar. `[hidden]` kuralları `.yt-confirm[hidden]` emsalidir: `.row2`/`.check`'in `display`'i `[hidden]`'ı ezmesin. Satır içi `style=`/`on*=` yok; öznitelikte at-işareti gerekirse `&#64;`.

```css
.legend { display:block; font-size:13.5px; font-weight:600; margin-bottom:6px; }
fieldset.seg { border:0; padding:0; margin:0 0 14px; min-width:0; }
.seg-row { display:grid; grid-template-columns:1fr 1fr; gap:8px; }
.seg-row label { position:relative; display:flex; align-items:center; justify-content:center; padding:11px 12px; font-size:15px; font-weight:600;
                 border:1.5px solid var(--od-line); border-radius:10px; background:var(--od-bg); color:var(--od-ink); cursor:pointer; }
.seg-row input { position:absolute; opacity:0; width:1px; height:1px; }
.seg-row label.is-on { border-color:var(--od-red); background:#fff; color:var(--od-red); }
.seg-row label:has(input:checked) { border-color:var(--od-red); background:#fff; color:var(--od-red); }
.seg-row label.is-focus { box-shadow:0 0 0 3px rgba(225,25,0,.18); }
.seg-row label:has(input:focus-visible) { box-shadow:0 0 0 3px rgba(225,25,0,.18); }
.info { font-size:13px; color:var(--od-ink); background:var(--od-bg); border-radius:10px; padding:9px 12px; margin:0 0 14px; }
.chk-cell { display:flex; align-items:flex-start; padding-top:30px; }
.chk-cell .check { margin:0; }
#personalPart[hidden], #companyPart[hidden], #invAddrPart[hidden] { display:none; }
```

- Produces (betik; mevcut IIFE içinde, prototipin `sync()` ve `taxNoError()`'u):
  - `syncInvoice()`: Kurumsal seçiliyse `#personalPart` gizli ve TCKN `disabled`; değilse (işaretli radyo yoksa da) `#companyPart` gizli ve içindeki her girdi `disabled`; `#invAddrPart` yalnız Kurumsal + "aynı" işaretsizken görünür ve etkin; seçili segment etiketinde `is-on`. Yüklemede (taslak geri yüklendikten sonra) ve iki radyonun ve "aynı" kutusunun `change`'inde koşar. İki radyonun `focus`/`blur`'ü etiketlerine `is-focus` koyar ve kaldırır; `focus` yalnız görünür odakta koyar (`r.matches(':focus-visible')`; tarayıcı tanımazsa hata yakalanır ve konur), yoksa dokunuşta da halka kalırdı (F2 incelemesi). Bölümün hemen ardındaki küçük satır içi betik (sayfanın öbür betikleri gibi özniteliksiz; sayfada nonce düzeneği yok, CSP Caddy'de `script-src 'self' 'unsafe-inline'`; F3 incelemesi) yalnız radyonun ve "aynı" kutusunun sunucu durumuna göre üç kabın `hidden`'ını atar ve iki radyonun ve "aynı" kutusunun `change`'ine yalnız bu üç `hidden`'ı güncelleyen dinleyici bağlar (asıl betik başlamadan düşerse de Kurumsal alanları açılır; `disabled`'a dokunmaz): ilk çizimde bölüm açılıp kapanmaz; asıl `syncInvoice` yine taslaktan sonra koşar, sunucu HTML'i `hidden`'sız kalır. Radyoyu görünmez yapan kural `@supports selector(:has(*))` içindedir: `:has`'sız ve JS kapalı tarayıcıda yerel radyo görünür kalır. Sayfa modelindeki fatura girdi listesi ve sıfırlaması tek kaynaktan (`IntakeFormInput`'un `Invoice` ile başlayan özellikleri) kurulur; yeni bir alan listeye girmeyi unutamaz.
  - Görev 12 uçtan uca turunda değişti (ilk çizim): gizlemeyi artık head kurar. head'in başındaki betik belge köküne `js` sınıfını koyar ve belge üzerinde, yakalama evresinde bir `change` dinleyicisi kurar (yükleme sürerken de türün radyosu ve "aynı" kutusu kökün özniteliklerini günceller); bölüm kökü `#invoiceSection` sunucunun çizdiği seçimi `data-kind`/`data-same` olarak taşır; head'deki `.js` kuralları seçilmeyen tarafı içerik ayrıştırılmadan gizler. Bölümün ardındaki betik ve `syncInvoice` iki özniteliği de günceller; JS kapalıyken iki taraf görünür kalır.
  - `fillDistrictsOf(select, city, keep)`: bugünkü `fillDistricts` iki seçim için genelleşir (`ILCE` haritası kargo listesinden bir kez kurulur); fatura ili değişince fatura ilçesi daralır ve iki hata kutusu temizlenir.
  - `vknValid(v)` (Görev 1'in algoritması), `taxNoError(v)` (Görev 1'in sırası; 11 hanede "TC Kimlik No" etiketli TCKN kuralı); iletiler Global Constraints'tekiler.
  - Gönderim kapısı: TCKN denetimi yalnız `!tckn.disabled` iken; Kurumsal'da VKN (kırpılır), vergi dairesi, firma adı; "aynı" işaretsizse fatura ili, il seçiliyse fatura ilçesi, fatura adresi. Hatalar bugünkü `bad`/`firstBad`/`formErr` akışına TCKN denetiminin hemen ardından girer. VKN'nin `blur`'ünde kırpma + ileti, bütün yeni girdilerin `input`/`change`'inde ileti temizliği.
  - Taslak: `DRAFT_FIELDS`'a `Input.InvoiceTitle`, `Input.InvoiceTaxOffice`, `Input.InvoiceCity`, `Input.InvoiceDistrict`, `Input.InvoiceAddress`; yeni `DRAFT_CHOICES = ['Input.InvoiceKind', 'Input.InvoiceEInvoiceDeclared', 'Input.InvoiceAddressSameAsShipping']` seçili radyonun değerini ve kutuların `checked`'ini aynı taslak nesnesinde saklar, varsa geri yükler (eleman yoksa atlar; fatura ilçesi kargo ilçesi gibi il geri yüklendikten sonra daraltılarak). `Input.InvoiceTaxNumber` ve `Input.Tckn` taslağa girmez (spec §6). Taslağı yazan tıklama dinleyicisinin yeri ve seçicisi değişmez: ilk `sessionStorage.setItem(DRAFT_KEY`'den önceki son `querySelectorAll('…')` literali `.link-start, .keep-draft` kalır (`IntakeFormKvkkTests.Politika_kutusundaki_baglantilar_taslagi_kaydeder_gonderim_taslagi_siler` onu betikten okur); seçimler `getElementsByName`/`querySelector` ile okunur, taslak yazımı önce tanımlanan bir fonksiyona taşınmaz.
- Produces (sayfa modeli): `!company` iken (Görev 2'nin POST kuralındaki değişken: alan yok, boş, tanınmayan değer, `personal` ve anahtar kapalı) dokuz fatura girdisi varsayılana döner (`InvoiceKind = personal`, metinler null, `InvoiceEInvoiceDeclared = false`, `InvoiceAddressSameAsShipping = true`) ve dokuzunun `ModelState` girdisi silinir: yeniden çizimde tag helper ne disabled kutunun gizli "false"unu ne tanınmayan türü geri bassın. Yeri: Görev 2'nin POST kuralının hemen ardı (bugünkü TCKN bloğu, `:400`), ilk `return Page()`'den önce (`:543` geçersiz ModelState, `:552` telefon).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// IntakeFormCompanyInvoicePageTests (CompanyInvoiceFactory; ilk test düz ApiFactory)
[Fact] public async Task Anahtar_kapaliyken_bolum_cizilmez_TC_alani_bugunku_gibi() { /* işaretleme yok: fieldset.seg, legend.legend, name="Input.InvoiceKind", #companyPart (ham metin araması değil: Görev 5'ten sonra politika kutusu "Fatura türü" geçirir); Input.Tckn tek, WhatsApp Numarası'ndan sonra */ }
[Fact] public async Task Bolum_birebir_metin_ve_sinirla_cizilir() { /* Global Constraints'teki legend, seçenekler, not, etiketler, yer tutucular, maxlength'ler; Bireysel ve "aynı" işaretli; TCKN #personalPart'ta; bölüm Input.Phone'dan sonra, Input.WhatsAppConsent'ten önce */ }
[Fact] public async Task Kosullu_alanlarda_required_disabled_hidden_yok() { /* #personalPart, #companyPart, #invAddrPart ve torunları (AngleSharp) */ }
[Fact] public async Task Her_fatura_girdisi_field_lbl_err_yapisinda_ve_bolumde_dugme_yok() { }
[Fact] public async Task Acik_bolumle_sayfa_csp_ile_uyumlu_ve_gizli_bolum_kurali_var() { /* IntakeFormKvkkTests.Sayfa_csp_ile_uyumlu_kalir'in regex'leri; stilde üç [hidden] kuralı; label.is-on ve label.is-focus kuralları :has'lı kurallardan ayrı */ }
[Fact] public async Task Istemci_aynasi_sunucunun_iletilerini_birebir_tasir() { /* betik \uXXXX çözülerek; VknValidator'ın altı ve CompanyInvoiceRules'ın beş sabiti betikte */ }
[Fact] public async Task Taslak_vergi_nosunu_icermez_secimleri_ve_fatura_adresini_icerir() { /* DRAFT_FIELDS ve DRAFT_CHOICES dizileri betikten okunur */ }
[Theory] /* kontrol hanesi bozuk VKN; daire ""; aynı=false + il "" */
public async Task Sunucu_iletisi_alanin_err_kutusunda_gorunur(string field, string value, string message) { }
[Fact] public async Task Kurumsal_hatali_gonderimde_secim_ve_degerler_korunur() { /* kindCompany checked, unvan değeri dolu */ }
[Fact] public async Task Bireysel_hatali_gonderimde_ayni_adres_isaretli_kurumsal_taraf_bos() { /* Bireysel + postalanan kurumsal değerler + yalnız gizli "false" + bozuk e-posta */ }   // Review Focus 3
[Theory] /* alan hiç yok, "", "kurumsal", "COMPANY"; hepsinde bozuk e-posta */
public async Task Taninmayan_turle_hatali_gonderimde_Bireysel_isaretli_cizilir(string? kind) { /* kindPersonal checked, kindCompany değil */ }   // Review Focus 2
[Theory] /* Input.InvoiceEInvoiceDeclared ve Input.InvoiceAddressSameAsShipping × "on", "1", "evet", "" */
public async Task Yeni_kutularda_bozuk_deger_sayfayi_cokertmez(string field, string value) { /* başka alan hatasıyla 200 */ }   // Review Focus 3
[Fact] public async Task Gecerli_kurumsal_formda_bozuk_ayni_adres_degeri_ayri_adres_ister() { /* "Fatura ili seçin.", satır yok */ }   // Review Focus 3
```

- [ ] **Step 2: Doğrula** — Run: `T(IntakeFormCompanyInvoicePage)`. Expected: FAIL.
- [ ] **Step 3: Uygula** — görünüm, stil, betik, sıfırlama.
- [ ] **Step 4: Koş** — Run: `T(IntakeForm|CompanyInvoiceRules)`. Expected: PASS (`IntakeFormKvkkTests`, `IntakeFormPageTests`, `IntakeFormMalformedCheckboxTests`, `IntakeFormUnlinkButtonTests` değişmeden yeşil; anahtar kapalı HTML'i değişmediği için KVKK özetleri aynı).
- [ ] **Step 5: Commit** — `git commit -m "feat(form): Fatura türü bölümü ve istemci aynası"`

---

### Görev 4: Projeksiyon blok birimi (sunucu senkronu)

**Files:**
- Create: `LS/Data/Migrations/<zaman>_CustomerInvoiceBlock.cs` (+ `.Designer.cs`), `WT/Licensing/WpfCustomerSyncDtoParityTests.cs`
- Modify: `LS/Domain/WpfCustomerProjection.cs` (alanlar `:80-126`, `ScrubPersonal` `:195`), `LS/Services/CustomerSync/CustomerSyncFields.cs` (enum `:11-25`, `From` `:78`, `StampedOnly` `:100`, `WithoutScrubbedUnits` `:125`, `Without` `:143`), `LS/Services/CustomerSync/CustomerFieldMerge.cs` (sabitler `:35`, `Apply` `:39-101`), `LS/Controllers/Licenses/LicensesWpfCustomersSyncController.cs` (`SyncItem` `:87-147`, `FieldsOf` `:1115`), `LS/Controllers/Licenses/LicensesWpfCustomersPullController.cs` (`WpfCustomerChangeItem` `:140-177`, eşleme `:248-266`), `LS/Services/CustomerSync/UsernameFix/UsernameFixFieldRules.cs` (`ExcludedUnits` `:33`, `Write` `:114`), `LS/Data/LicenseDbContext.cs` (`mb.Entity<WpfCustomerProjection>` `:996`), snapshot, `LS/Services/Privacy/TcknProtector.cs` (yalnız sınıf belgesindeki kolon listesi), `LI/Api/Models/WpfCustomerSyncDtos.cs`
- Test: `LT/Services/CustomerSync/{CustomerFieldMergeTests,CustomerSyncFieldsWithoutTests}.cs`, `LT/Domain/WpfCustomerProjectionTests.cs`, `LT/Controllers/Licenses/LicensesWpfCustomersSyncControllerTests.cs`, `LT/Controllers/Licenses/WpfCustomerChangesFeedTests.cs` (**SQL**), `LT/Services/CustomerSync/CustomerIdentityMergeJobTests.cs` (**SQL**), `LT/Services/CustomerSync/UsernameFix/UsernameFixFieldRulesTests.cs`, `LT/Data/CustomerInvoiceBlockMigrationTests.cs` (**SQL**), `WT/Licensing/LicenseApiClientTests.cs` (iki alan listesi, iki tam dolu öğe testi)

**Interfaces:**
- Consumes: Görev 1 `VknValidator.Normalize/IsWellFormed`; `UsernameFixFieldRules.FreshStamp`.
- Produces:
  - `WpfCustomerProjection`: `InvoiceTitle`, `InvoiceTaxNumberProtected`, `InvoiceTaxOffice` (`string?`), `InvoiceEInvoiceDeclared`, `InvoiceAddressSameAsShipping` (`bool?`), `InvoiceCity`, `InvoiceDistrict`, `InvoiceAddress` (`string?`), `InvoiceChangedAt` (`DateTimeOffset?`). `ScrubPersonal` sekiz değeri boşaltır, damgaya dokunmaz (bugünkü desen). EF sınırları Global Constraints'te.
  - `CustomerFieldUnits.Invoice = 512`; `CustomerSyncFields`'e projeksiyonla aynı adlı dokuz özellik; `From` eşler, `StampedOnly` damgasız bloğu boşaltır, `WithoutScrubbedUnits` değerleri ve damgayı boşaltır (ScrubPersonal ile AYNI liste, spec §9), `Without(Invoice)` değerleri ve damgayı boşaltır.
  - `CustomerFieldMerge`: `InvoiceTitleMax = 200`, `TaxOfficeMax = 100`; `Apply`'a tek `|` ile blok birimi: damgalı ve daha yeni → bütün yazılır (vergi nosu boşsa sekiz değer null; unvan, daire, il, ilçe, adres `Norm` ile sınıra; şifreli vergi no kırpılmaz); damgasız → yalnız damgasız ve vergi nosu boş hedefe, gelen vergi nosu doluysa bütün blok (`FillInvoiceBlock`; karışık blok yok); silinmiş hedefe hiçbir şey. `ApplyLegacy` değişmez (biçim 1 bloğu bilmez).
  - `SyncItem` sonuna dokuz parametre (`= null`); `ToFields(string? tcknProtected, string? invoiceTaxNumberProtected)` (düz vergi no alanlara asla girmez, TCKN gibi); `Stamps()`'a `InvoiceChangedAt`. `FieldsOf`: düz vergi no `VknValidator.Normalize`; `IsWellFormed` değilse `.Without(CustomerFieldUnits.Invoice)` (değer ve damga birlikte düşer: TCKN'nin 11 karakter kuralı, spec §9), değilse `_tckn.Protect`.
  - Sunucunun `WpfCustomerChangeItem`'ına dokuz parametre `ChangeSeq`'ten önce, varsayılansız: derleyici eşlemeyi ve `Redirect`'i zorlar (tel adla gider, istemci kaydının sırası değişmez). Eşlemede `_tckn.Unprotect(p.InvoiceTaxNumberProtected)`; şifreli değer dolu ama çözülemezse blok hiç gelmemiş gibi gider, dokuz alan null, damga dahil (Review Focus 5). TCKN'den farkı bilinçli: vergi nosuz damgalı blok kaldırmadır, damgası eski ya da bloksuz bilgisayar onu silme diye uygulardı. `Redirect` dokuzunu açıkça null verir.
  - İstemci `WpfCustomerSyncItem` ve `WpfCustomerChangeItem` sonuna aynı adlarla dokuz parametre (`= null`).
  - `UsernameFixFieldRules.ExcludedUnits` += `CustomerFieldUnits.Invoice` (belgede "on birim"). `Write` bloğu R'ye damga kuralıyla yazar (spec §9: seçim birimi değil): T damgalı ve (R damgasız ya da T daha yeni) → T'nin bloğu; değilse R damgalıysa R'ninki; ikisi de damgasızsa R doluysa R'ninki, değilse T'ninki. Sonuç iki taraftan birinin bloğundan farklıysa (vergi no `Unprotect` sonrası ordinal) sekiz değer + `InvoiceChangedAt = FreshStamp(now, R, T)`. Vergi no şifreli metniyle kopyalanır, yeniden şifrelenmez (TCKN gibi): çözülemeyen taraf karşılaştırmada farklı sayılabilir ama yazılan hep seçilen tarafın şifreli değeridir, boş değer yazılmaz. `ConflictsOf`, `UsernameFixChoices`, `MissingChoices`, önizleme ve panel değişmez.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// CustomerFieldMergeTests
[Fact] public void Fatura_blogu_tek_birimdir_damgali_yeni_blok_butun_yazilir() { /* hedefte ayrı fatura adresi; gelen "aynı" + il/ilçe/adres null → hedefte üçü null */ }   // Review Focus 1
[Fact] public void Vergi_nosu_bos_damgali_blok_kaldirmadir_sekiz_deger_bosalir() { }
[Fact] public void Damgasiz_blok_yalniz_damgasiz_bos_hedefi_butun_doldurur() { /* dolu ya da damgalı hedefe karışmaz */ }
[Fact] public void Esit_ve_eski_damgali_blok_bir_sey_yazmaz() { }
[Fact] public void Sifreli_vergi_no_kirpilmaz_metinler_sinirda_kirpilir() { }
[Fact] public void Silinmis_hedefe_blok_yazilmaz() { }
// CustomerSyncFieldsWithoutTests: Members[Invoice] = dokuz ad; Full() bloğu doldurur (teori Invoice'u da koşar)
[Fact] public void StampedOnly_damgasiz_blogu_bosaltir_damgaliyi_tutar() { /* sekiz değer; damgalıda dokuzu aynen */ }
// WpfCustomerProjectionTests
[Fact] public void ScrubPersonal_fatura_blogunu_bosaltir_damgayi_birakir() { }
[Fact] public void ScrubPersonal_ve_WithoutScrubbedUnits_ayni_degerleri_bosaltir() { /* yansıma: dolu projeksiyonda ScrubPersonal'ın boşalttığı değer adları == From(dolu).WithoutScrubbedUnits()'in boşalttıkları; sekiz fatura adı ikisinde de */ }
// LicensesWpfCustomersSyncControllerTests
[Fact] public async Task Senkronlanan_tam_blok_dokuz_kolonuyla_yazilir_vergi_nosu_sifreli() { /* ayrı fatura adresi, beyan işaretli; Unprotect == düz değer */ }
[Fact] public void ToFields_dokuz_fatura_alanini_tasir_duz_vergi_no_girmez() { /* yansıma: dolu SyncItem.ToFields(…, şifreli) → dokuz özelliğin hepsi dolu, vergi no şifreli olan */ }
[Theory] /* "12345", 12 rakam, "12a4567890" */
public async Task Bozuk_vergi_no_blogun_degerini_ve_damgasini_dusurur_mevcut_blok_kalir(string bad) { }
[Fact] public async Task Eski_istemci_fatura_alanlarini_gondermezse_blok_degismez() { /* biçim 2, öbür birimler daha yeni damgalı */ }
[Fact] public async Task Bicim_1_gonderimi_bloga_dokunmaz() { }
// WpfCustomerChangesFeedTests (SQL)
[Fact] public async Task Akis_tam_blogun_dokuz_alanini_vergi_nosu_duz_doner() { /* ayrı fatura adresi, beyan işaretli projeksiyon; yansımayla dokuz alanın hepsi dolu ve birebir */ }
[Fact] public async Task Kopya_yonlendirmesinde_fatura_alanlari_bos() { }
[Fact] public async Task Cozulemeyen_vergi_nolu_blok_hic_gitmez_dokuz_alan_null() { /* kolona "CfDJ8" + rastgele yük; öbür birimler aynı */ }   // Review Focus 5
// CustomerIdentityMergeJobTests (SQL)
[Fact] public async Task Kimlik_birlestirme_blogu_kopyadan_asil_kayda_tasir_silinmis_kopyanin_bos_blogu_silmez() { }
// UsernameFixFieldRulesTests
[Theory] /* T yeni | R yeni | T damgalı boş ve yeni | ikisi damgasız, R boş */
public void Fatura_blogu_damga_kuraliyla_tasinir_sonuc_farkliysa_taze_damgalanir(string scenario) { }
[Fact] public void Fatura_blogu_secim_birimi_degildir() { /* iki dolu, farklı blokta ConflictsOf ve MissingChoices fatura içermez */ }
[Fact] public void ExcludedUnits_fatura_birimini_icerir() { }
// CustomerInvoiceBlockMigrationTests (SQL)
[Fact] public async Task Dokuz_kolon_nullable_eklenir_mevcut_satirlar_bos_kalir() { }
// WT LicenseApiClientTests: ServerSyncItemFields ve ServerChangeItemFields'e dokuz ad (camelCase). GetWpfCustomerChangesAsync_degisiklik_satirinin_her_alani… her alanın null/false/0 olmadığını iddia eder: fikstürüne dokuz alan girer (iki bayrak true, invoiceChangedAt dolu, vergi no TestTckn.NewValid(); WT'de TestVkn Görev 6'da gelir). SyncWpfCustomersAsync_govde_tum_alanlar_dolu… öğesi de dokuzunu taşır (invoiceChangedAt dize, iki bayrak true).
// WT WpfCustomerSyncDtoParityTests
[Fact] public void Itis_kaydi_sunucunun_SyncItem_alanlariyla_ayni() { /* LicensesWpfCustomersSyncController.SyncItem ↔ WpfCustomerSyncItem kurucu parametre adları, büyük/küçük harf duyarsız küme */ }
[Fact] public void Akis_kaydi_sunucunun_WpfCustomerChangeItem_alanlariyla_ayni() { }
```

- [ ] **Step 2: Doğrula** — Run: `T(CustomerFieldMerge|CustomerSyncFieldsWithout|WpfCustomerProjectionTests|LicensesWpfCustomersSyncController|UsernameFixFieldRules)`. Expected: derleme FAIL.
- [ ] **Step 3: Uygula** — projeksiyon, alanlar, kural, iki uç, yazım düzeltme kuralı, istemci DTO'ları.
- [ ] **Step 4: Göçü üret** — Run (Git Bash, Görev 2'nin commit'inden sonra): `cd <ROOT> && bash <SP>/dnrun.sh g4 -- dotnet ef migrations add CustomerInvoiceBlock --project OrderDeck.LicenseServer --startup-project OrderDeck.LicenseServer --context LicenseDbContext --output-dir Data/Migrations`. `Up` yalnız `WpfCustomerProjections`'a dokuz nullable `AddColumn`; başka fark varsa dur.
- [ ] **Step 5: Koş** — Run: `T(CustomerFieldMerge|CustomerSyncFieldsWithout|WpfCustomerProjectionTests|LicensesWpfCustomersSyncController|UsernameFix|ShopperPurge)`, `S(WpfCustomerChangesFeed|CustomerIdentityMergeJob|CustomerMergeCore|CustomerInvoiceBlockMigration)`, `W(LicenseApiClient|WpfCustomerSyncDtoParity)`. Expected: PASS.
- [ ] **Step 6: Commit** — `git commit -m "feat(senkron): fatura bloğu müşteri projeksiyonunda tek damgalı birim"`

---

### Görev 5: KVKK aydınlatma paragrafı ve gizlilik politikası

**Files:**
- Modify: `LS/Pages/Public/IntakeForm.cshtml` (`p.kvkk` `:444-457`), `LS/Pages/Public/_GizlilikPolitikasi.cshtml` ("Yürürlük tarihi" `:20`, Bölüm 1.3 `:64-90`), `web/app/(tr)/gizlilik-politikasi/page.tsx` (`EFFECTIVE_DATE` `:17`, Bölüm 1.3 `:70-95`), `web/app/(en)/en/privacy-policy/page.tsx` (`TURKISH_EFFECTIVE_DATE` `:17`), `LS/Services/IntakeForm/KvkkNotice.cs` (`TextVersion`, sürüm geçmişi), `LT/Pages/Public/IntakeFormKvkkTests.cs` (`Metin_degisirse_surum_de_degismeli` sabitleri `:680-683`)
- Test: `LT/Pages/Public/IntakeFormKvkkTests.cs` (ekleme)

**Interfaces:**
- **Onaylanan cümleler** (sahip 24.12, gerçek form sayfasının ekran görüntüsüyle: "fatura cümleleri şimdi girsin, havale ayrı güncelleme olsun"; aşağıdaki biçim BİREBİR kullanılır, spec §10):
  - `p.kvkk`'ta "…yayıncı tarafından kullanılır." cümlesinden sonra: "Şirket adına fatura istersen verdiğin firma adı, VKN/TCKN, vergi dairesi ve fatura adresi, faturanın düzenlenmesi ve sana iletilmesi için Vergi Usul Kanunu'nun fatura hükümleri gereği işlenir ve yayıncının e-fatura entegratörüne ve Gelir İdaresi Başkanlığı'na aktarılır."
  - Politika 1.3 listesinde TCKN maddesinin altına (iki kopyada aynı): "Fatura türü olarak Kurumsal seçilirse fatura bilgileri: firma adı (unvan), vergi kimlik numarası ya da şahıs şirketinde T.C. Kimlik Numarası, vergi dairesi, alıcı işaretlerse e-fatura mükellefi olduğu beyanı ve kargo adresinden farklıysa fatura adresi"
  - 1.3'ün paragrafına, ilk cümleden sonra: "Fatura bilgileri, faturanın düzenlenmesi ve alıcıya iletilmesi amacıyla, Vergi Usul Kanunu'nun fatura hükümlerinden doğan hukuki yükümlülüğün yerine getirilmesi için işlenir ve yayıncının e-fatura entegratörüne ve Gelir İdaresi Başkanlığı'na aktarılır."
  - Onay kutusu eklenmez, kutunun etiketi değişmez (hukuki sebep açık rıza değil, spec §10).
  - Metin vazgeçmeyi silme diye anlatmaz: "Şirket faturasını kaldır" bilgiyi kartlardan ve projeksiyondan kaldırır, form kaydı saklama süresince kalır (spec §9; kişi bazında form silme kapsam dışı).
- `KvkkNotice.TextVersion` yeni değer `kvkk-YYYY-AA-GG` (yeni metnin yayın günü; o güne dek `KvkkNotice`'teki TASLAK kuralıyla yer tutucu tarih, yayın günü sahip söyleyince çekilir); eski değer yeniden kullanılmaz. Politikanın "Yürürlük tarihi" (`_GizlilikPolitikasi.cshtml`), Türkçe sayfanın `EFFECTIVE_DATE`'i ve İngilizce sayfanın `TURKISH_EFFECTIVE_DATE`'i aynı tarih; İngilizce sayfanın kendi `EFFECTIVE_DATE`'i (çevirinin tarihi) değişmez. Sürüm geçmişine bir satır: "fatura bilgileri (Bölüm 1.3) ve form paragrafında fatura cümlesi".
- Değişiklik bu ağaçta anahtardan bağımsızdır (paragraf ve politika her formda aynı; özet testi varsayılan formu okur).

- [x] **Step 1: Taslağı sahibe göster** — YAPILDI (24.12): sahip yukarıdaki cümleleri onayladı; havale eksiği bu güncellemeye GİRMEZ, ayrı bir KVKK güncellemesi olur (sahip kararı). Görüntü, kayıt formunun gerçek çıktısından (Görev 3 testinin döktüğü sayfa) yapıldı. Özgün adım: taslak cümleler Görev 3'ün commit'inden açılan geçici ağaçta yerleştirilir (`git -C <ROOT> worktree add <geçici> HEAD`; `<ROOT>`'ta Görev 4 sürer, çalışan sunucu oradaki derleme çıktısını kilitlemesin). Yerel sunucu: Docker'da boş SQL Server, sentetik tohum (lisans ve etkin form ayarı; yazım düzeltme planı Görev 20 Step 2'nin kalıbı, tohum betiği depoya girmez); `<geçici>`'de `bash <SP>/dnrun.sh g5b -- dotnet build OrderDeck.LicenseServer/OrderDeck.LicenseServer.csproj`, sonra kilit dışında `dotnet run --no-build --project OrderDeck.LicenseServer` (dnrun altında uzun süreç kilidi tutar, masaüstü kolunun her koşusu 75 döner). Formun aydınlatma paragrafının ve politika kutusunun gerçek ekran görüntüsünden sonra sunucu durur, `git -C <geçici> restore -- <üç dosya>` ve `git -C <ROOT> worktree remove <geçici>`. Aynı mesajda tek soru: "Metin böyle mi; havale ödemesi pilotunun bilinen metin eksiği de bu güncellemeye girsin mi?" (spec §10). Havale eksiğinin cümlelerini sahip verir ya da onaylar, plan uydurmaz; girerse aynı sürüm artışına girer. Onaysız sonraki adıma geçilmez.
- [ ] **Step 2: Başarısız testi yaz**

```csharp
[Fact] public async Task Aydinlatma_ve_politika_fatura_bilgilerini_amaci_sebebi_ve_alicilariyla_sayar() { /* kategori: p.kvkk'ta "VKN/TCKN", details.policy'de "vergi kimlik numarası"; ikisinde de "vergi dairesi", amaç "faturanın düzenlenmesi", sebep "Vergi Usul Kanunu", alıcılar "e-fatura entegratör" ve "Gelir İdaresi Başkanlığı"; KVKK onay kutusu hâlâ tek */ }
```

- [ ] **Step 3: Doğrula** — Run: `T(IntakeFormKvkk)`. Expected: yeni test FAIL.
- [ ] **Step 4: Uygula** — onaylanan cümleler üç yere (iki politika kopyası blok blok aynı), sürüm ve tarihler; `T(IntakeFormKvkk)` koşulur, `Metin_degisirse_surum_de_degismeli` yeni özetleri iletisinde verir; `ExpectedVersion` ve üç SHA256 sabiti güncellenir.
- [ ] **Step 5: Koş** — Run: `T(IntakeFormKvkk|PolicyEffectiveDateParity|IntakeForm)`; web (Git Bash): `cd <ROOT>/web && npm ci && npm run lint && npm run typecheck && npm run build`. Expected: PASS (`Formdaki_politika_kutusu_web_sayfasiyla_ayni_metni_gosterir` dahil).
- [ ] **Step 6: Commit** — `git commit -m "docs(kvkk): şirket adına fatura bilgileri aydınlatma ve politikaya eklendi"`
- [ ] **Step 7: #549 dalı (K4; commit zorunlu, push sahibin sözüyle)** — `gh pr view 549 --json headRefName` dalı doğrular (beklenen `docs/kvkk-metin-v2b`, yerel ağacı `<KVKK>` = `.claude/worktrees/kvkk-metin-v2b`). Onaylanan cümleler o dalın aynı dosyalarına girer; o dalın `TextVersion`'ı ve sürüm geçmişi kendi kuralıyla, `Metin_degisirse_surum_de_degismeli`'nin sürüm ve üç SHA256 sabiti güncellenir. Run (`<ağaç>` = `<KVKK>`): `T(IntakeFormKvkk|PolicyEffectiveDateParity)`. Expected: PASS. Commit o dalda: `docs(kvkk): şirket adına fatura cümleleri`; dal birleştirilmez.

---

### Görev 6: Masaüstü şeması (056), müşteri modeli ve kişi düzeyi blok kuralı

**Files:**
- Create: `CO/Storage/Migrations/056_customer_invoice_block.sql`, `CO/Customers/InvoiceBlock.cs`, `WT/TestHelpers/TestVkn.cs`
- Modify: `CO/Customers/Customer.cs` (sona iki parametre), `CO/Storage/Repositories/CustomerRepository.cs` (`Map` `:1042`, `Row` `:1058`); şema sürümünü iddia eden testler (055'in bıraktığı değer → 56): `WT/Services/RestoreServiceReplicaIdentityTests.cs`, `WT/Storage/{CustomerUnitStampsMigrationTests,FreshDatabaseMigrationTests,LegacyGroupIdMigrationTests,Migration045RehearsalTests,Migration049RehearsalTests,MigrationRunnerTests,PaymentJobMigrationTests,SalesSyncMigrationTests}.cs`
- Test: `WT/Storage/CustomerInvoiceBlockMigrationTests.cs`, `WT/Customers/InvoiceBlockRuleTests.cs`, `WT/Storage/CustomerRepositoryTests.cs` (ekleme)

**Interfaces:**
- Produces (`CO/Customers/InvoiceBlock.cs`):
  - `public sealed record InvoiceBlock(string Title, string TaxNumber, string TaxOffice, bool EInvoiceDeclared, bool AddressSameAsShipping, string? City, string? District, string? Address)`; `public bool IsSoleProprietor` (vergi no 11 hane); `public bool IsComplete` (unvan ve daire dolu; vergi no yalnız rakam ve 10/11 hane; `AddressSameAsShipping` ya da il + ilçe + adres dolu); `public static InvoiceBlock? FromColumns(string? title, string? taxNumber, string? taxOffice, bool? eInvoiceDeclared, bool? addressSameAsShipping, string? city, string? district, string? address)` — vergi nosu boşsa null; unvan, vergi no ve daire kırpılır (null → ""); il, ilçe, adres kırpılır, boşsa null; bayrak null → `false` / `true`.
  - **Yazar sözleşmesi** (F1 incelemesi): `public readonly record struct InvoiceColumns(string? Title, string? TaxNumber, string? TaxOffice, bool? EInvoiceDeclared, bool? AddressSameAsShipping, string? City, string? District, string? Address)` ve `public static InvoiceColumns InvoiceBlock.ColumnsOf(InvoiceBlock? block)`: blok null ya da vergi nosu boşsa sekizi null; değilse metinler kırpılmış, boş → null; iki bayrak dolu (0/1); `AddressSameAsShipping` ise il/ilçe/adres null. Masaüstünde bloğu kolonlara yazan her yol (Görev 7, 9, 10) değerleri buradan alır; böylece tetikleyicinin "değişti" ölçütü ile `FromColumns`'un okuması aynı bloğu görür. `FromColumns(ColumnsOf(b))` normalleştirilmiş `b`'ye eşittir.
  - `public sealed record InvoiceBlockCandidate(string CustomerId, string? GroupId, InvoiceBlock? Block, long? ChangedAt, string? FullName = null)` (`FullName` yalnız raporun şahıs şirketi adı için, Görev 11).
  - `public static class InvoiceBlockRule { public static InvoiceBlockCandidate? PickCandidate(IEnumerable<InvoiceBlockCandidate> candidates); public static InvoiceBlock? PickForPerson(IEnumerable<InvoiceBlockCandidate> candidates) }` — **kart ve raporun TEK kuralı** (spec §8): aday damgalı ya da bloğu dolu satırdır (damgasız boş aday değil); sıra: damgalılar önce, damga büyükten küçüğe, eşitlikte `CustomerId` ordinal; `PickCandidate` ilk adayı döner, `PickForPerson` = `PickCandidate(…)?.Block` (damgalı boşsa null: kaldırılmış). Sınıf belgesinde çağıranın sözleşmesi: silinmiş satır aday verilmez (boşaltılmış satırın kalan damgası kaldırma okunurdu).
  - `Customer` sonuna `InvoiceBlock? Invoice = null, long? InvoiceChangedAt = null`; `Row` dokuz kolonu okur, `Map` `FromColumns` ile kurar. `Display` ve `CustomerIdentity.NameOf` değişmez.
  - `TestVkn` (WPF): `NewValid()`, `StartingWithZero()` (Görev 1'in algoritması).
- Göç 056 (045'in kalıbı; 055 `Customer_stamp_ai` ya da `Customer_syncseq_au`'yu yeniden kurduysa onun son gövdesi taban alınır):
  1. `ALTER TABLE Customer ADD COLUMN` dokuz kolon (Global Constraints'teki adlar ve tipler).
  2. `DROP TRIGGER Customer_stamp_ai;` ve yeniden kur: 045'in gövdesi + `InvoiceChangedAt = COALESCE(new.InvoiceChangedAt, CASE WHEN NULLIF(TRIM(new.InvoiceTaxNumber), '') IS NOT NULL THEN <045'in şimdi-ms ifadesi> END)`.
  3. `CREATE TRIGGER Customer_stamp_invoice_au AFTER UPDATE OF InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared, InvoiceAddressSameAsShipping, InvoiceCity, InvoiceDistrict, InvoiceAddress ON Customer` — `WHEN` (altı metinden biri `NULLIF(TRIM(old.x), '') IS NOT NULLIF(TRIM(new.x), '')` ya da iki bayraktan biri, masaüstünün okuduğu doğruluk değeriyle (`CustomerRepository.Flag`: `value != 0`; NULL `FromColumns`'un varsayılanı): `(COALESCE(old.InvoiceEInvoiceDeclared, 0) <> 0) IS NOT (COALESCE(new.InvoiceEInvoiceDeclared, 0) <> 0)`, `(COALESCE(old.InvoiceAddressSameAsShipping, 1) <> 0) IS NOT (COALESCE(new.InvoiceAddressSameAsShipping, 1) <> 0)`; F1 ve F2 incelemesi: aynı okunan bloğa taze damga basılmasın, NULL → varsayılan da 1 → 2 de düzenleme değil) `AND (NULLIF(TRIM(old.InvoiceTaxNumber), '') IS NOT NULL OR NULLIF(TRIM(new.InvoiceTaxNumber), '') IS NOT NULL)` (vergi nosu iki yanda da boşsa blok boştur, boştan boşa geçiş düzenleme değil: damgalı boş kaldırma olarak yayılırdı) `AND new.InvoiceChangedAt IS old.InvoiceChangedAt AND NOT EXISTS (SELECT 1 FROM SyncApplyGuard)`; gövde `Customer_stamp_address_au`'nunki gibi `MAX(şimdi-ms, COALESCE(old.InvoiceChangedAt, 0) + 1)`.
  4. `DROP TRIGGER Customer_syncseq_au;` ve yeniden kur: 045'in `UPDATE OF` listesi + `InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared, InvoiceAddressSameAsShipping, InvoiceCity, InvoiceDistrict, InvoiceAddress, InvoiceChangedAt`; `WHEN` ve gövde aynı (yoksa yalnız bloğu değişen satır sunucuya hiç gitmez, spec §8).
  4a. **Geri dönüş KVKK savunması** (F2 incelemesi, yönetici kararı): önceki sürüm şema 56'da çalışır ve bloğu bilmez; onun KVKK silmesi bloğu silinen satırda bırakırdı. `CREATE TRIGGER Customer_purge_invoice_au AFTER UPDATE OF PurgedAt ON Customer WHEN new.PurgedAt IS NOT NULL AND (sekiz değer kolonundan biri NOT NULL)` → aynı satırın sekiz değer kolonunu NULL yapar (damgaya dokunmaz). Bu sürümün silme yolları bloğu aynı UPDATE'te zaten boşaltır, tetikleyici orada hiçbir şey yazmaz (SyncSeq bir kez ilerler). Kanıt: `v0.9.15` etiketindeki `PurgedAt` yazan SQL'ler birebir test içinde (Migration045RehearsalTests'teki `V098` deseni) şema 56'da dolu blokta koşulur → blok boş.
  5. `UPDATE _meta SET SchemaVersion = 56 WHERE Id = 1;`. Başlık yorumu: amaç, blok tek damga, mevcut satırlar damgalanmaz, yalnız yerleşik SQL; kilit altında damga basılmaz, güncellemede SyncSeq ilerlemez, eklemede numara yine verilir (045).

- [ ] **Step 0: Tabanı denetle** — `<ROOT-M>`, sunucu koluyla aynı yazım düzeltme ucundan açıldı; `ls CO/Storage/Migrations/` 055'i gösterir ve 056 boştur (Global Constraints'in göç numarası kuralı); 055'in `Customer` tetikleyicilerine dokunup dokunmadığı okunur. Adlar bulunur: `UpsertPersonFromIntake`, `IntakeApplyMode`, `CustomerSyncState.WithoutScrubbedUnits`, `PersonFieldRule`, `GetPaymentPersonForCard`. Tutmayan varsa dur, söyle.
- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// CustomerInvoiceBlockMigrationTests (UpTo(55) + veri + tam koşu; CustomerUnitStampsMigrationTests deseni)
[Fact] public void Goc_dokuz_kolonu_ekler_mevcut_satiri_damgalamaz() { /* InvoiceChangedAt NULL; SchemaVersion 56 */ }
[Fact] public void Vergi_nolu_eklenen_satirin_blogu_damgalanir_bos_blok_damgalanmaz() { }
[Fact] public void Yalniz_blok_degisince_blok_damgalanir_ve_SyncSeq_ilerler() { /* yalnız InvoiceTaxOffice UPDATE */ }
[Fact] public void Bosu_bosla_degistirmek_blogu_damgalamaz() { /* vergi no NULL iken: unvan NULL → '' ve NULL → 'x', InvoiceEInvoiceDeclared NULL → 0, InvoiceAddressSameAsShipping NULL → 1; InvoiceChangedAt NULL kalır */ }
[Fact] public void Acikca_yazilan_blok_damgasi_ezilmez() { }
[Fact] public void Kilit_altinda_blok_yazimi_damgalamaz_ve_SyncSeq_ilerletmez() { }
[Fact] public void Goc_yalniz_yerlesik_SQL_kullanir() { /* 056 metninde \bod_[a-z_]+\( yok */ }
// F1 incelemesiyle eklenenler: her parça Customer_syncseq_au listesinde (SET x = x: damga aynı, SyncSeq ilerler);
// ileri damgalı blokta düzenleme damgayı bir ilerletir; dolu blokta NULL bayrak → varsayılan değer damgalamaz
// InvoiceBlockRuleTests
[Fact] public void En_yeni_damgali_blok_butun_secilir() { /* alan alan karışmaz */ }
[Fact] public void Damgali_bos_blok_kaldirmadir_eski_dolu_bloga_dusmez() { }
[Fact] public void Damgasiz_dolu_blok_yalniz_damgali_aday_yokken_secilir() { }
[Fact] public void Damgasiz_bos_satir_aday_degildir() { }
[Fact] public void Esit_damgada_Id_sirasi_belirler() { }
[Theory] /* eksik unvan, eksik daire, 9 haneli no, ayrı adreste eksik ilçe → false; tam şirket (TestVkn), tam şahıs (TestTckn) → true */
public void IsComplete(string scenario, bool expected) { }
[Fact] public void FromColumns_vergi_nosu_bossa_null_bayraklar_varsayilanla() { }
// CustomerRepositoryTests
[Fact] public void GetById_fatura_blogunu_ve_damgasini_okur() { }
```

- [ ] **Step 2: Doğrula** — Run: `W(CustomerInvoiceBlockMigration|InvoiceBlockRule|CustomerRepositoryTests)`. Expected: derleme FAIL.
- [ ] **Step 3: Uygula** — göç, tip ve kural, model eşlemesi, sürüm iddiaları.
- [ ] **Step 4: Koş** — Run: `W(CustomerInvoiceBlockMigration|InvoiceBlockRule|CustomerRepositoryTests|CustomerUnitStampsMigration|FreshDatabaseMigration|MigrationRunner|Migration045Rehearsal|Migration049Rehearsal|LegacyGroupIdMigration|PaymentJobMigration|SalesSyncMigration|RestoreService|CustomerSyncSeq|CustomerSearchSql)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): fatura bloğu kolonları, tetikleyiciler ve kişi düzeyi kural (056)"`

---

### Görev 7: Form uygulaması (masaüstü)

**Files:**
- Modify: `CO/Storage/Repositories/CustomerRepository.cs` (`ScrubAssignments` `:46`, `UpsertPersonFromIntake` `:1262`, `FillPersonFromIntake` `:1469`, `IntakeFillSql` `:1539`, `IntakeUpdateSql` `:1584`, `IntakeInsertSql` `:1618`), `AP/Services/IntakeForm/IntakeFormSyncService.cs` (`ApplySubmission` `:406`)
- Test: `WT/Storage/CustomerIntakeInvoiceTests.cs`, `WT/Services/IntakeForm/IntakeFormSyncServiceTests.cs` (ekleme)

**Interfaces:**
- Consumes: Görev 2 `IntakeFormSubmissionDto` fatura alanları (masaüstü dalına `git merge` ile); Görev 6 kolonlar ve `InvoiceBlock`.
- Produces:
  - `UpsertPersonFromIntake(..., IntakeApplyMode mode = IntakeApplyMode.Stamped, InvoiceBlock? invoice = null)`; `FillPersonFromIntake`'e `InvoiceBlock? invoice`.
  - `internal static InvoiceBlock? IntakeFormSyncService.InvoiceOf(IntakeFormSubmissionDto sub)` — vergi nosu boşsa null; `InvoiceAddressSameAsShipping != false` ise il/ilçe/adres null (Görev 9 da kullanır).
  - `ScrubAssignments`'a sekiz blok kolonu `= NULL` (damga değil); `ScrubPersonalData`, `ScrubIfTombstonedSql`, `ScrubAsPurgedSql` birlikte kapsanır (spec §9).
- SQL kuralları (`@hasInvoice` = blok var; sekiz kolonun değerleri `InvoiceBlock.ColumnsOf(invoice)`'tan, Görev 6'nın yazar sözleşmesi):
  - `IntakeUpdateSql`: `@hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at)` iken sekiz kolon formun değeriyle, boş parçalar NULL olarak, bütün; `InvoiceChangedAt = @at`. Kapı `AND PurgedAt IS NULL` aynı.
  - `IntakeInsertSql`: sekiz kolon + `InvoiceChangedAt = @invoiceAt` (blok varsa `at`, yoksa null; doldurma kipinde hep null).
  - `IntakeFillSql`: `@hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL` iken sekiz kolon bütün; aynı koşul `WHERE`'in "en az bir birim doluyor" listesine girer (U14: yalnız boş ve damgasız blok).
  - Telefonla gruplama ve kara liste yayılımı değişmez: blok yalnız formdaki satırlara yazılır, öbür üyeleri kişi düzeyi okuma kapsar (spec §8).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// CustomerIntakeInvoiceTests (InMemorySqlite)
[Fact] public void Kurumsal_form_blogu_formdaki_butun_kimlik_satirlarina_formun_damgasiyla_yazar() { /* instagram + tiktok; InvoiceChangedAt == submittedAtMs; FullName ve DisplayName formun Ad Soyad'ı, unvan değil; satırların önceden kayıtlı Tckn ve TcknChangedAt'i aynı (Kurumsal formda TCKN yok, spec §6) */ }
[Fact] public void Vergi_nosu_olmayan_form_kayitli_bloga_dokunmaz() { /* önce Kurumsal, sonra daha yeni Bireysel form */ }
[Fact] public void Yeni_kurumsal_form_blogu_butun_degistirir_eski_fatura_adresi_kalmaz() { /* iki kimlik satırı; önce ayrı adres, sonra "aynı" → her satırda InvoiceCity/District/Address NULL, InvoiceAddressSameAsShipping 1 */ }   // Review Focus 1
[Fact] public void Eski_damgali_form_daha_yeni_blogu_ezmez() { }
[Fact] public void Doldurma_kipi_yalniz_bos_ve_damgasiz_blogu_doldurur_damga_yazmaz() { /* damgalı boş (kaldırılmış) satır dolmaz */ }
[Fact] public void Silinmis_satira_ve_mezar_tasli_yeni_satira_blok_yazilmaz() { }
[Theory] /* ScrubPersonalData | RecordPurge | CustomerSyncRepository.ApplyPurgedCanonical (ScrubAsPurgedSql) */
public void KVKK_bosaltmasi_fatura_blogunu_bosaltir(string path) { /* sekiz kolonun her biri ayrı NULL, InvoiceChangedAt kalır */ }
[Fact] public void Yalniz_blogu_yazilan_satir_gonderime_girer() { /* SyncSeq ilerler */ }
// IntakeFormSyncServiceTests
[Fact] public async Task Akistaki_fatura_alanlari_kisinin_satirlarina_blok_olarak_yazilir() { /* InvoiceTaxNumber null → blok yok; "aynı" iken gelen adres parçaları yok sayılır */ }
```

- [ ] **Step 2: Doğrula** — Run: `W(CustomerIntakeInvoice|IntakeFormSyncService)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: `W(CustomerIntakeInvoice|IntakeFormSyncService|CustomerStampedWriters|CustomerPurgeTombstone|KvkkScrubLabelText|CustomerRepositoryTests)`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): formdaki şirket faturası bilgisini kişinin satırlarına blok olarak yaz"`

---

### Görev 8: Senkron aynası (masaüstü)

**Files:**
- Modify: `CO/Customers/CustomerSyncState.cs`, `CO/Customers/CustomerUnitMerge.cs` (sabitler, `Apply`), `CO/Storage/Repositories/CustomerSyncRepository.cs` (`Columns` `:110`, `InsertFromServer` `:588`, `WriteFields` `:631`, `FieldParams` `:649`, `Row`/`ToState` `:664-722`), `AP/Services/Sync/WpfCustomerProjectionSyncService.cs` (`ToItem` `:287`), `AP/Services/Sync/CustomerChangesPullService.cs` (`ToServerCustomer` `:712`), `WT/Sync/ServerCustomerFieldMerge.cs`, `WT/Sync/FakeCustomerServer.cs`
- Test: `WT/Customers/CustomerUnitMergeTests.cs`, `WT/Storage/CustomerSyncRepositoryTests.cs`, `WT/Storage/KvkkScrubParityTests.cs` (yeni), `WT/Services/Sync/WpfCustomerProjectionSyncServiceTests.cs`, `WT/Services/Sync/CustomerChangesPullServiceTests.cs`, `WT/Sync/TwoPcConvergenceTests.cs`

**Interfaces:**
- Consumes: Görev 4 istemci DTO'ları ve sunucu birim kuralı (masaüstü dalına `git merge` ile); Görev 6 kolonlar; Görev 7 form yazımı.
- Produces:
  - `CustomerSyncState`: `InvoiceTitle`, `InvoiceTaxNumber` (düz), `InvoiceTaxOffice`, `InvoiceCity`, `InvoiceDistrict`, `InvoiceAddress` (`string?`), `InvoiceEInvoiceDeclared`, `InvoiceAddressSameAsShipping` (`bool?`), `InvoiceChangedAt` (`long?`); `StampedOnly` damgasız bloğu boşaltır; `WithoutScrubbedUnits` değerleri ve damgayı boşaltır; `WithoutShopperClaims` değişmez (blok Shopper beyanı değil).
  - `CustomerUnitMerge`: `InvoiceTitleMax = 200, TaxOfficeMax = 100` (yalnız eşit damga karşılaştırmasında); blok birimi Görev 4'ün sunucu kuralının birebir aynası (bütün yazım, vergi nosu boşsa sekiz null, bütün doldurma); `tieDiffers: tie && !IsBlank(f.InvoiceTaxNumber) && !<sekiz parça SameAsServer>` — eşit damgada vergi nosuz gelen blok yerel bloğu silmez (TCKN S13 aynası).
  - `CustomerSyncRepository`: dokuz kolon `Columns`, `Row`, `ToState`, `WriteFields`, `FieldParams` ve `InsertFromServer`'a; `RekeyCore` ve `Carried` listelerden kendiliğinden taşır.
  - `ToItem` dokuz alanı eşler (`InvoiceChangedAt` `Ms(...)`, vergi no düz); `ToServerCustomer` dokuz alanı eşler.
  - Sahte sunucu (bağımsız kâhin, istemci kodunu kullanmaz): `ServerSyncFields` + `ServerCustomerFieldMerge.Apply`'a aynı blok birimi; `FakeCustomerServer.Row`, gelen ve giden kayıtlar dokuz alanla; `InvoiceTaxNumberUnreadable` bayrağı (Görev 4'ün sunucu kuralı: akışta o satırın bloğu hiç gelmez, dokuz alan null). `TwoPcConvergenceTests` düzeneğine `FormWithInvoice(Guid formId, long submittedAtMs, InvoiceBlock? invoice, params (string Platform, string Username)[] identities)`; bugünkü `Form(...)` onu `invoice: null` ile çağırır (`params` son parametre olmak zorunda, isteğe bağlı parametre ardına eklenemez).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// CustomerUnitMergeTests
[Fact] public void Fatura_blogu_tek_birimdir_damgali_yeni_blok_butun_yazilir() { }   // Review Focus 1
[Fact] public void Damgasiz_blok_yalniz_bos_damgasiz_hedefi_butun_doldurur() { }
[Fact] public void Damgali_bos_blok_kaldirmadir() { }
[Fact] public void Esit_damgada_vergi_nosuz_gelen_blok_yerel_blogu_silmez() { }   // TCKN S13 aynası
[Fact] public void Esit_damgada_farkli_sunucu_blogu_yalniz_incomingWinsTie_iken_yazilir() { }
// WithoutScrubbedUnits_yedi_birimi_siler_kalanini_tasir → WithoutScrubbedUnits_sekiz_birimi_siler_kalanini_tasir: Dolu(T1) dokuz fatura alanını da doldurur; blok değerleri ve damgası boş
[Fact] public void StampedOnly_damgasiz_fatura_blogunu_bosaltir_damgaliyi_tutar() { }
// CustomerSyncRepositoryTests
[Fact] public void Akistan_inen_blok_yazilir_ve_gonderime_yankilanmaz() { }
[Fact] public void Yeniden_anahtarlama_kopyanin_blogunu_asil_satira_tasir() { }
[Fact] public void Silinmis_kopyanin_bos_blogu_asil_satiri_silmez() { }
// KvkkScrubParityTests (iki tarafın KVKK listesi; WT sunucu derlemesini görür)
[Fact] public void Iki_tarafin_KVKK_bosaltma_listesi_ayni() { /* dolu projeksiyon → ScrubPersonal → boşalan değer adları (TcknProtected → Tckn, InvoiceTaxNumberProtected → InvoiceTaxNumber); dolu Customer satırı → ScrubPersonalData → boşalan kolonlar (DisplayName "[Silindi]" boşalmış sayılır, AvatarUrl yalnız yerel, dışarıda); iki küme eşit, sekiz fatura adı ikisinde de */ }
// WpfCustomerProjectionSyncServiceTests
// SyncOnce_tam_dolu_satirin_33_ozelligi_eksiksiz_ve_dogru_eslenir → SyncOnce_tam_dolu_satirin_42_ozelligi_eksiksiz_ve_dogru_eslenir
// CustomerChangesPullServiceTests (çekiş yönünün aynası: ToServerCustomer ve InsertFromServer'ın ayrı kolon listesi derleyiciden kaçar)
[Theory] /* yerelde yok (InsertFromServer) | yerelde var (WriteFields) | kimlik sahibi yolu */
public async Task Akistaki_tam_fatura_blogu_her_yolda_dokuz_kolonuyla_iner(string path) { /* PullOnceAsync; sunucu satırında dokuz parça dolu (ayrı fatura adresi, beyan işaretli); dokuz kolon birebir geri okunur */ }
// TwoPcConvergenceTests
[Fact] public async Task Bir_bilgisayarin_formdan_yazdigi_blok_otekine_iner_kaldirma_da_yayilir() { /* kaldırma Görev 10'u beklemeden düz SQL'le: sekiz kolon NULL + açık, daha yeni InvoiceChangedAt */ }
[Theory] /* B eski Kurumsal formu A'nın kaldırmasını çekmeden önce | çektikten sonra uygular */
public async Task Kaldirma_eski_formu_iki_bilgisayarda_da_yener_yeni_form_geri_getirir(string order) { /* turlardan sonra iki bilgisayarda kişinin bloğu null (PickForPerson); kaldırmadan sonra gönderilmiş yeni form iki bilgisayarda da bloğu getirir */ }   // Review Focus 4
[Fact] public async Task Vergi_nosu_cozulemeyince_iki_bilgisayar_da_blogu_korur() { /* A eşit, B daha eski damgalı blokla: ikisi de bloğunu ve damgasını korur; bloğu olmayan satır damgalı boş olmaz */ }   // Review Focus 5
```

- [ ] **Step 2: Doğrula** — Run: `W(CustomerUnitMerge|CustomerSyncRepository|KvkkScrubParity|WpfCustomerProjectionSyncService|CustomerChangesPullService|TwoPcConvergence)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre + `|ServerCustomerRule|LicenseApiClient|WpfCustomerSyncDtoParity`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(senkron): fatura bloğunun masaüstü aynası"`

---

### Görev 9: Tek seferlik yetişme (eski sürümün geçtiği formlar ve akış)

**Files:**
- Modify: `AP/Services/IntakeForm/IntakeFormSyncService.cs` (yeni yöntem ve işaret sabitleri; desen `BackfillFullNamesOnceAsync` `:200-291`), `AP/Services/IntakeForm/IntakeFormSyncHostedService.cs` (`ExecuteAsync` `:43`), `CO/Storage/Repositories/CustomerRepository.cs` (yeni yöntem), `AP/Services/Sync/CustomerChangesPullService.cs` (`PullOnceCoreAsync` `:230`)
- Test: `WT/Services/IntakeForm/IntakeFormInvoiceBackfillTests.cs`, `WT/Storage/CustomerIntakeInvoiceTests.cs` (ekleme), `WT/Services/Sync/CustomerChangesPullServiceTests.cs` (ekleme)

**Interfaces:**
- Consumes: Görev 7 `InvoiceOf` ve blok SQL kuralları; Görev 8 akış eşlemesi.
- Produces:
  - `CustomerRepository.ApplyIntakeInvoiceBlock(IReadOnlyList<(string Platform, string Username)> identities, InvoiceBlock block, long submittedAtMs, IntakeApplyMode mode) : int` — yalnız var olan kimlik satırlarına: her kimlik `CustomerIdentity.IntakeHandleOf` ile normalize edilir, boşsa atlanır, sonra `FindExistingForIntake` (`BackfillTargets`'ın normalizasyonu, grup genişletmesi yok; satır açmaz, gruplamaz, kara liste yaymaz). Görev 7'nin blok kuralıyla: damgalı kipte `DbWrite` içinde "yerel damga daha eski ya da yok" ve `InvoiceChangedAt = submittedAtMs`; doldurma kipinde `SyncApplyScope` içinde yalnız boş ve damgasız bloğa, damgasız, dokunulan satır `CustomerSyncSeq.Bump`. İki kipin UPDATE'inde de `AND PurgedAt IS NULL` açıkça yazılır; belge yorumu `BackfillFullNameForIdentities` ve R10-D02'ye gönderir (yetişme bütün form kayıtlarını baştan okur, KVKK silmesini geri doldurmamalı). Dönen: yazılan satır sayısı.
  - `IntakeFormSyncService.BackfillInvoiceBlocksOnceAsync(CancellationToken ct = default) : Task<int>` — işaret `SyncCursor("intake-invoice-backfill")`, bitti = `Seq ≥ 1`. `BackfillFullNamesOnceAsync`'in kuralları birebir: lisans yoksa 0; `MustWaitForFeed`; `ReplayFor(...).ModeOf(SubmittedAt)`; tur başına `BackfillPagesPerTick` × `BackfillPageSize`; konum her sayfadan sonra işaret satırında; 429, iptal ve tur sınırında "bitti" yazılmaz; kimlik listesi oradaki gibi kurulur; yalnız `InvoiceOf(sub)` dolu formlar uygulanır. `intake-form-in` imlecine dokunmaz; oynatma işaretine `ReplayFor`'un bugünkü kararı dışında yazmaz.
  - Barındıran servis bunu başlangıçta ve her turda `BackfillFullNamesOnceAsync`'ten hemen sonra, kendi `try/catch`'inde çağırır.
  - `CustomerChangesPullService`: işaret `SyncCursor("customer-changes-invoice-rewind")` (Seq 1 = yapıldı). İşaret yoksa akış bir kez baştan alınır (damga kurallarıyla zararsız), sonra işaret yazılır ve bir kez bilgi günlüğü (kişi verisi yok). Nasıl yapıldığı aşağıdaki F3 ve F4 kararlarında; T9'un ilk sürümündeki "turda gönderimden önce imleci `seq: 0` yap" yolu F3 ile kalktı. **F3 incelemesi kararı (T9 K1, S2, S4):** geri sarma akış geçişinin içinde yapılır: işaret bekliyorsa o turun ilk sayfası kayıtlı imleçle istenir. `CursorReset` gelirse var olan yol koşar (gönderim de geri sarılır), sonra işaret yazılır. Gelmezse imleç 0 kaydedilir, işaret yazılır ve akış 0'dan istenir (bedeli o turda bir fazla istek). Böylece sunucu yedekten döndüyse ilk tur bunu yine görür. İmleç zaten 0'sa yazım ve bilgi satırı atlanır, yalnız işaret yazılır. Yerel imleç yazımının hatası turu düşürmez: günlüğe yazılır, işaret yazılmadığı için sonraki turda yeniden denenir. **F4 incelemesi kararı (F4D S1, K1, K2; F5 incelemesiyle güncel):** imleç 0 ve işaret TEK İŞLEMDE yazılır (F5D K4): ya ikisi birden yazılır ve tur 0'dan okur ya da hiçbiri yazılmaz ve tur kayıtlı imleçten sürer; "imleç 0, işaret yok" yarım durumu oluşmaz (F4'ün "imleç yazıldı, işaret düştü → tur yine 0'dan okur" kuralının yerini alır). İmleç zaten 0'sa ya da sunucu sıfırladıysa yalnız işaret yazılır; onun hatası turu düşürmez, akış o tur zaten baştan okunur ve günlük bunu ayrı iletiyle söyler (F5D K2). Geri sarma bekliyorken bir tur 0'dan okumadıysa (imleç ve işaret yazılamadı), tur `CaughtUp` bitse de izleyicinin "ilk tam yetişme" işareti o turda konmaz: U14 beklemesi (`MustWaitForFeed`, fatura yetişmesi ve form senkronu) geri sarılan akış okunana dek sürer; böylece başka bilgisayarın kaldırdığı blok eski formla geri yazılmaz (Review Focus 4). Geri sarma yazım hatasının yığın izi kendi serisinde bir kez yazılır (sınıfın N-2 kuralı); sonrakiler yalnız hata türüyle, seri işaret yazılınca kapanır. **Gönderim imleci (`customer-projection-out-v2`), akış hata kayıtları, form imleci ve oynatma işareti değişmez** (spec §8; `RequestFullResyncAsync`'ten farkı tam bu).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// IntakeFormInvoiceBackfillTests (IntakeFormSyncServiceTests'in sahte API düzeneğiyle)
[Fact] public async Task Eski_surumun_gectigi_formun_blogu_kimlik_satirlarina_yazilir_form_imleci_degismez() { /* satırlar bloksuz, intake-form-in formun ötesinde → blok, damga SubmittedAt */ }
[Fact] public async Task Bittikten_sonra_bir_daha_istek_atmaz() { }
[Fact] public async Task Hiz_sinirinda_kaldigi_yerden_surer_isaret_yazilmaz() { }
[Fact] public async Task Kaldirilmis_blogu_eski_formla_geri_getirmez() { /* satırda formdan daha yeni damgalı boş blok */ }   // Review Focus 4
[Fact] public async Task Yerelde_olmayan_kimlik_icin_satir_acmaz() { }
[Fact] public async Task Yetisme_gunluge_fatura_bilgisi_yazmaz() { /* CapturingLogger<IntakeFormSyncService>: tamamlanma ve 429 satırlarının Full metninde unvan, VKN ve daire geçmez */ }
// CustomerIntakeInvoiceTests
[Fact] public void ApplyIntakeInvoiceBlock_damgali_kipte_yeniyi_ezmez_doldurma_kipinde_damga_yazmaz() { /* "@ad" yazımlı kimlik de satırını bulur */ }
[Theory] /* damgalı | doldurma kipi × RecordPurge ile boşaltılmış mevcut satır | mezar taşlı kimlikle sonradan açılmış satır */
public void Yetisme_KVKK_ile_silinmis_satira_blok_yazmaz(string mode, string row) { /* sekiz kolon NULL, SyncSeq ilerlemez */ }
// CustomerChangesPullServiceTests
[Fact] public async Task Akis_fatura_icin_bir_kez_bastan_alinir_gonderim_imleci_degismez() { /* imleç N, işaret yok → ilk istek kayıtlı imleçle (after=N); sunucu sıfırlamadıysa imleç 0 ve ikinci istek after=0 (F3 kararı); customer-projection-out-v2 aynı; işaret 1; ikinci tur kaydedilen imleçten sürer */ }
[Fact] public async Task Taze_kurulumda_geri_sarma_yok_isaret_yazilir() { }
```

- [ ] **Step 2: Doğrula** — Run: `W(IntakeFormInvoiceBackfill|CustomerIntakeInvoice|CustomerChangesPullService)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre + `|IntakeFormSyncService|TwoPcConvergence`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): eski sürümün geçtiği formlar ve akış için bir kerelik fatura yetişmesi"`

---

### Görev 10: Masaüstü kartı — salt okunur blok ve "Şirket faturasını kaldır"

**Files:**
- Create: `AP/Formatting/InvoiceText.cs`
- Modify: `AP/ViewModels/CustomerDetailViewModel.cs` (`HasContactInfo` `:162`, `Load` `:236-305`; desen `ClearRecipientPaysAsync` `:373`), `AP/Views/Drawers/CustomerDetailDrawer.xaml` (İletişim sekmesi, "TC KİMLİK NO"nun altı `:310-315`), `CO/Storage/Repositories/CustomerRepository.cs` (desen `TryClearRecipientPaysForPerson` `:207`)
- Test: `WT/App/InvoiceTextTests.cs`, `WT/ViewModels/CustomerDetailInvoiceTests.cs`, `WT/Storage/CustomerStampedWritersTests.cs` (ekleme)

**Interfaces:**
- Consumes: Görev 6 `Customer.Invoice/InvoiceChangedAt`, `InvoiceBlockCandidate`, `InvoiceBlockRule.PickForPerson`; Görev 7 `UpsertPersonFromIntake(..., invoice)`.
- Produces:
  - `static class InvoiceText` (`AP/Formatting/`): `KindLabel(InvoiceBlock? b) : string` → "Bireysel" | "Kurumsal (şirket)" | "Kurumsal (şahıs şirketi)" (prototipin kart satırı); `CardLine(InvoiceBlock b) : string` → `{KindLabel} · {Title} · VKN/TCKN {TaxNumber} · {TaxOffice} Vergi Dairesi` + (beyan varsa) ` · e-Fatura mükellefi (beyan)` + ` · Fatura adresi: ` + (`kargo adresiyle aynı` | `{Address}, {District} / {City}`) (spec §8). Daire adı zaten "Vergi Dairesi" ile bitiyorsa (Türkçe, harf duyarsız) ek tekrarlanmaz.
  - Kart: `public string? InvoiceLine` = kişinin silinmemiş üyelerinden (`card.Person.Members[].Purged`) `PickForPerson`, sonra `CardLine`; `HasContactInfo` onu da sayar. XAML: `TextBlock "FATURA"` (`FieldLabel`) + `TextBox` (`ReadField`, `Mode=OneWay`, metin kaydırmalı) + düğme "Şirket faturasını kaldır" (yalnız `InvoiceLine` doluyken görünür) + ileti metni (`InvoiceMessage`). Elle düzenleme yok (spec §8). Prototipten bilinçli sapma (spec §8 biçimi): blok yoksa satır hiç yok ("Fatura: Bireysel" yazılmaz; formu hiç doldurmamış sohbet müşterisinde yanıltırdı), beyan yoksa "Hayır" yazılmaz; Görev 12 Step 5'te sahibe gösterilir.
  - `RemoveInvoiceCommand` (`CanExecute`: `InvoiceLine` dolu ve çekmece servisi var): kartı yeniden okur; canlı üyelerin (Id, `InvoiceChangedAt`) kümesi gösterilenden farklıysa onay açmadan `InvoiceMessage = "Bağlı hesaplar veya fatura bilgisi değişti. Bilgi görünüyorsa işlemi yeniden onaylayın."`; onay `MessageDrawer.ForConfirm`: başlık "Şirket faturasını kaldır", metin "Bu kişinin şirket adına fatura bilgisi bütün hesaplarından kaldırılsın mı? Bundan sonraki faturalar kişinin kendi bilgileriyle kesilir.", düğme "Kaldır"; sonra depo çağrısı ve kartın yeniden yüklenmesi. Banka kapsamı denetimi `ClearRecipientPaysAsync` gibi. Metinler Görev 12'de ekran görüntüsüyle sahibe gösterilir.
  - `CustomerRepository.TryClearInvoiceForPerson(string customerId, IReadOnlyCollection<(string Id, long? InvoiceChangedAt)> expected, long nowMs, Func<DbWrite, bool>? isScopeCurrent = null) : bool` — `DbWrite` içinde üyelik ve `Purged` `ReadPaymentPerson` ile okunur, aynı işlemde `SELECT Id, InvoiceChangedAt FROM Customer WHERE Id IN @ids AND PurgedAt IS NULL` (`PaymentPersonMember` değişmez: ödeme sahibi kuralına dokunulmaz); kapsam düşerse ya da canlı üyelerin (Id, `InvoiceChangedAt`) kümesi `expected`'e eşit değilse false; değilse bütün canlı üyelerde sekiz blok kolonu NULL ve `InvoiceChangedAt = MAX(@nowMs, COALESCE(InvoiceChangedAt, 0) + 1)` (açık damga: damga tetikleyicisi ezmez, SyncSeq ilerler, satır gönderilir), true.

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// InvoiceTextTests
[Fact] public void Sirket_satiri_birebir() { /* "Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Kadıköy Vergi Dairesi · Fatura adresi: kargo adresiyle aynı" */ }
[Fact] public void Sahis_sirketi_ayri_adres_ve_beyan_birebir() { }
[Fact] public void Vergi_Dairesi_ile_biten_daire_adi_tekrarlanmaz() { }
[Fact] public void KindLabel_uc_tur() { }
// CustomerDetailInvoiceTests (CustomerDetailViewModelPersonTests düzeneği; onay Moq IDrawerService)
[Fact] public void Kart_kisinin_baska_hesabindaki_blogu_gosterir() { /* blok instagram satırında, kart tiktok satırından */ }
[Theory] /* canlı üyede blok S1; silinmiş üyede değerler NULL ve InvoiceChangedAt S1 | S2 > S1 */
public void Silinmis_uyenin_kalan_damgasi_canli_blogu_gizlemez(string stamp) { /* kart bloğu gösterir, "Şirket faturasını kaldır" görünür */ }
[Fact] public void Blok_yoksa_satir_ve_kaldir_yok() { }
[Fact] public async Task Kaldir_onaylaninca_butun_canli_satirlar_damgali_bos_ve_gonderime_girer() { /* silinmiş üyeye dokunulmaz */ }
[Fact] public async Task Vazgecilince_hicbir_sey_yazilmaz() { }
[Fact] public async Task Uyeler_ya_da_blok_degistiyse_onay_acilmaz_ileti_gosterilir() { }
[Fact] public async Task Kaldirdan_sonra_eski_tarihli_form_blogu_geri_getirmez_yeni_form_getirir() { }   // Review Focus 4
// CustomerStampedWritersTests
[Fact] public void TryClearInvoiceForPerson_damgayi_ileri_alir_beklenen_kume_tutmazsa_yazmaz() { }
```

- [ ] **Step 2: Doğrula** — Run: `W(InvoiceText|CustomerDetailInvoice|CustomerStampedWriters)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — Run: aynı filtre + `|CustomerDetailViewModel`; derleme: `cd <ROOT-M> && bash <SP>/dnrun.sh g10 -- dotnet build OrderDeck.App/OrderDeck.App.csproj`. Expected: PASS, derleme hatasız.
- [ ] **Step 5: Commit** — `git commit -m "feat(müşteri): kartta şirket faturası satırı ve kaldırma"`

---

### Görev 11: Dönem Raporu

**Files:**
- Create: `AP/ViewModels/PeriodReportSheets.cs`
- Modify: `CO/Storage/Repositories/LabelRepository.cs` (`GetPeriodAccountRows` `:946`'nın yanı), `CO/Sales/PeriodReport.cs`, `AP/ViewModels/PeriodReportViewModel.cs` (`Load` `:79`, `ExportToExcel` `:107`; `WriteInvoiceSheet` `:166` ve `WriteDetailSheet` `:228` yeni dosyaya taşınır; `EInvoiceTemplate` `:309`)
- Test: `WT/Sales/PeriodReportBuilderTests.cs` (ekleme), `WT/Storage/LabelRepositoryPeriodTests.cs` (ekleme), `WT/App/PeriodReportSheetsTests.cs`

**Interfaces:**
- Consumes: Görev 6 `InvoiceBlock`, `InvoiceBlockCandidate`, `InvoiceBlockRule`; Görev 10 `InvoiceText.KindLabel`.
- Produces:
  - `LabelRepository.GetPeriodInvoiceCandidates(long fromUnix, long toUnix) : IReadOnlyList<InvoiceBlockCandidate>` — tek sorgu: `GetPeriodAccountRows`'un süzgeciyle (basılmış, iptalsiz, geçici yedek olmayan etiket) dönemde alışverişi olan satırlar; kişileri ham `GroupId` eşitliğiyle (`c.GroupId IN (dönem satırlarının boş olmayan GroupId'leri)`, SQL'de `TRIM` eşlemesi yok: `PaymentPersonSql`'in gerekçesi) ya da grupsuz satırın kendisi; kişilerin `PurgedAt IS NULL` BÜTÜN satırları, dönemde etiketi olmayanlar dahil (spec §8), blok kolonları, damgası ve `FullName`'iyle.
  - `PeriodReportBuilder.PersonKeyOf(string customerId, string? groupId) : string` (bugünkü kural, `public`); `public static InvoicesByPerson(IEnumerable<InvoiceBlockCandidate> candidates) : IReadOnlyDictionary<string, PersonInvoice>` (`PersonKeyOf` ile grupla, `PickCandidate`, bloğu null olanı at); `public sealed record PersonInvoice(InvoiceBlock Block, string? OwnerFullName)`: kazanan adayın kırpılmış `FullName`'i, yani bloğu yazan formun satırı (spec §6: faturadaki ad formun Ad Soyad'ı). Bilinçli sınır: kart `CustomerGroup`'u (ham GroupId), rapor bugünkü `PersonKeyOf`'u (`Trim`; #603 bu farka bilerek dokunmadı) kullanır; kenarında boşluk olan GroupId'de ayrışabilirler, hiçbir yazım yolu böyle değer üretmez (`Guid.ToString("N")`).
  - `Build(rows, IReadOnlyDictionary<string, PersonInvoice>? invoices = null)` ve `BuildInvoices(rows, invoices = null)`; `PeriodCustomerRow` ve `PeriodInvoiceRow` sonuna `InvoiceBlock? Invoice = null`. Ad: bugünkü kural (dönem satırlarından `PickerFor`), boşsa ve blok varsa `OwnerFullName` (spec §8 örneği: form Instagram'dan, alışveriş telefonla gruba düşmüş adsız TikTok hesabından). Uygunluk tek yüklemdir (`HasInvoiceInfo` ve `BuildInvoice`'ın erken dönüşü): blok yoksa ad dolu (bugünkü); şirket (10 hane) yalnız `IsComplete`, ad aranmaz (25 unvan, 26 boş; adsızsa `PeriodInvoiceRow.FullName` ""); şahıs şirketi (11 hane) `IsComplete` ve ad dolu. Uygun olmayan "Eksik"tir ve e-Fatura satırı üretmez (ne 11111111111'e ne eksik şirket faturasına düşer). Bloklu ve `AddressSameAsShipping` kişide kargo adresi iki yapıcıda da BÜTÜN alınır: üç parçadan en az birini taşıyan en son görülen (`LastSeenAt`) dönem satırının üç parçası (alan alan seçim farklı hesapların parçalarını şirket faturasında karıştırırdı). Bloğu olmayan kişide her şey bugünkü gibi.
  - `PeriodInvoiceRow`: `BuyerFirstName` (şirket: unvanın tamamı; şahıs şirketi ve bireysel: bugünkü `FirstName`), `BuyerLastName` (şirket: ""), `BuyerTaxIdCell(string defaultTckn) : (string Value, bool AsText)` (blokta vergi no, yoksa bugünkü TCKN ya da varsayılan; `AsText` = 0 ile başlıyor ya da sayıya çevrilemiyor), `BuyerCity`/`BuyerDistrict`/`BuyerStreet` (blokta `AddressSameAsShipping == false` ise fatura adresi, değilse kargo adresi), `BuyerTaxOffice` (blokta daire, yoksa ""). Şahıs şirketinde unvanın şablondaki yeri muhasebeciye sorulana dek yazılmaz (spec §8, §12).
  - `internal static class PeriodReportSheets`: `WriteInvoices(IXLWorksheet ws, IReadOnlyList<PeriodInvoiceRow> invoices, EInvoiceSheetOptions o)` (bugünkü `WriteInvoiceSheet`; 24'e `AsText` ise metin + `"@"` biçim, değilse sayı; 25, 26, 28, 29, 30, 35 yukarıdaki özelliklerden); `WriteDetail(IXLWorksheet ws, IReadOnlyList<PeriodCustomerRow> people, int invoiceCount, DateTime from, DateTime to)` (bugünkü sütunlar yerinde, sonuna "Fatura Türü" (`KindLabel`), "Firma Adı", "VKN/TCKN" (metin, `"@"`), "Vergi Dairesi", "e-Fatura Beyanı" ("Evet" / "Hayır", bireyselde boş)). `sealed record EInvoiceSheetOptions(string NumberPrefix, long? StartNumber, int NumberDigits, string DefaultTckn, string ItemName, decimal VatRate)`. `EInvoiceTemplate.BuyerTaxOffice = 35`; başlıklar değişmez.
  - VM: `Load` adayları da okur, `InvoicesByPerson`'ı iki yapıcıya verir; dışa aktarma iletisinde "Adı olmadığı için faturaya girmeyen kişi:" → "Bilgisi eksik olduğu için faturaya girmeyen kişi:" (Eksik artık eksik şirket bilgisini de sayar).

- [ ] **Step 1: Başarısız testleri yaz**

```csharp
// PeriodReportBuilderTests
[Fact] public void Sirket_satirinda_unvan_butun_soyad_bos_vergi_no_ve_daire() { }
[Fact] public void Sahis_sirketinde_ad_soyad_kisinin_ad_soyadindan_bolunur() { }
[Fact] public void Ayri_fatura_adresi_28_30a_gider_degilse_kargo_adresi() { }
[Fact] public void Sirket_satirina_varsayilan_TCKN_yazilmaz() { /* Tckn null; DefaultTckn = new EInvoiceSettings().DefaultTckn */ }
[Fact] public void Sifirla_baslayan_VKN_metin_hucre_isaretlenir() { }
[Fact] public void Blok_kisinin_butun_satirlarindan_en_yeni_damgaliyla_butun_secilir() { /* InvoicesByPerson; iki üyede farklı bloklar, alan karışmaz */ }
[Fact] public void Eksik_bloklu_kisi_Eksik_ve_faturaya_girmez() { }
[Fact] public void Blogu_olmayan_kiside_cikti_bugunku_gibi() { }
[Fact] public void Sirket_satiri_donem_satirinda_ad_yokken_de_uretilir() { /* dönem satırı tiktok, FullName null; blok aynı gruptaki instagram adayında → e-Fatura satırı var, BuyerFirstName unvan, BuyerLastName "", kişi "Tam" */ }
[Fact] public void Sahis_sirketinde_donem_satirinda_ad_yoksa_ad_blogun_satirindan_gelir() { /* aynı düzen, 11 hane, aday FullName "Örnek Sahip" → "Örnek" / "Sahip"; adayda da ad yoksa "Eksik", satır yok */ }
[Fact] public void Ayni_adresli_blokta_kargo_adresi_tek_hesaptan_butun_gelir() { /* en yeni hesapta yalnız Address, eskisinde üç parça → üçü de en yeni hesaptan */ }
[Fact] public void InvoicesByPerson_raporun_kisi_anahtarini_kullanir() { /* "g" ve " g" GroupId'li adaylar aynı rapor kişisi, en yeni damgalı blok */ }
// LabelRepositoryPeriodTests
[Fact] public void Fatura_adaylari_donemde_alisverisi_olmayan_grup_uyesini_okur() { /* form instagram'dan, alışveriş tiktok'tan; adayın FullName'i de okunur */ }
[Fact] public void Fatura_adaylari_silinmis_satiri_ve_baska_kisiyi_okumaz() { }
// PeriodReportSheetsTests (ClosedXML, bellekte)
[Fact] public void e_Fatura_sirket_satiri_dogru_sutunlarda() { /* 0'sız VKN 24'te sayı; 25 unvan; 26 boş; 28–30; 35 daire */ }
[Fact] public void Sifirla_baslayan_VKN_24te_metin_ve_sifir_korunur() { /* DataType Text, değer TestVkn.StartingWithZero() */ }
[Fact] public void Detay_bes_fatura_sutununu_sona_ekler() { }
[Fact] public void Sablon_basliklari_degismez() { /* 138 başlık; 35. sütun "Alıcı Vergi Dairesi" */ }
```

- [ ] **Step 2: Doğrula** — Run: `W(PeriodReportBuilder|LabelRepositoryPeriod|PeriodReportSheets)`. Expected: FAIL.
- [ ] **Step 3: Uygula**
- [ ] **Step 4: Koş** — aynı filtre; derleme: `cd <ROOT-M> && bash <SP>/dnrun.sh g11 -- dotnet build OrderDeck.App/OrderDeck.App.csproj`. Expected: PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat(rapor): Dönem Raporu şirket faturası satırları"`

---

### Görev 12: Açılış ve teslim

**Files:** yok (tohum betiği depoya girmez).

- [ ] **Step 1: Kolları birleştir, tabanı tazele** — `<ROOT>`'ta `git merge feat/sirket-adina-fatura-masaustu`. Yazım düzeltme master'a girmediyse onun dalının son ucu da `git merge` ile alınır. Sonra `git fetch origin && git merge origin/master`; çakışma elle çözülür, rebase yok. **Sıra notu (24.12, yönetici):** master birleştirmesi PR anına bırakılır ve yığının sırasıyla yapılır (#603'ün dalı → yazım düzeltme dalı → bu dal); yazım dalı master'ı almadan bu dal alırsa yazım dalına göre açılan PR'ın farkı master commit'leriyle kirlenir. 24.12'deki `git fetch`: master'da 054'ten sonra masaüstü göçü ve yeni EF göçü yok (yalnız #604 test düzeltmesi ve #605 iş akışı paketi). Ardından denetimler (iş ≈ 67 saat, master bu arada ilerler):
  - Bu PR'ın birleşmesinden önce `origin/master`'da 055 bulunur (yazım düzeltme birleşmiştir); yoksa PR DRAFT kalır.
  - `git ls-tree --name-only origin/master OrderDeck.Core/Storage/Migrations/` 056'yı göstermez; gösterirse bu işin göçü sıradaki boş numaraya taşınır (dosya adı, `SchemaVersion`, sürüm iddiaları, `UpTo(..)`) ve Görev 6 Step 4 yeniden koşulur.
  - `git grep -n "Be(5[5-9])" -- OrderDeck.Tests` çıktısında şema sürümü iddia eden her satır bu işin numarasını gösterir (master'dan gelen yeni test dahil).
  - Master'a yeni bir EF göçü girdiyse bu işin iki göçü ve snapshot değişikliği silinir, `dotnet ef migrations add` Görev 2 ve Görev 4 sırasıyla yeniden koşulur; snapshot ve `.Designer.cs` elle birleştirilmez.
- [ ] **Step 2: Tam takımlar** — her satır ayrı çağrı: tek koşu aracın 10 dakikasını aşar, arka planda bekleme yok. Expected: hepsi PASS; süreyi aşan parça ikiye bölünür (`0/8`, `4/8`; WPF'te filtre ikiye).
  - Sunucu (`<ROOT>`, önce `docker info`): `bash <SP>/ydt.sh g12s0 srv 'shard=relational:0/4'`; aynı biçimde `relational:1/4`, `relational:2/4`, `relational:3/4`, `inmemory:0/2`, `inmemory:1/2`, her biri kendi çağrısında. Yerelde InMemory parçasında EF `ManyServiceProvidersCreatedWarning` ile düşen sınıflar sınıf süzgeciyle yeniden koşulur; yeniden koşuda geçen bu değişikliğe bağlanmaz.
  - WPF dört çağrıda, sonuncusu kalanı alır: `W(OrderDeck.Tests.App.|OrderDeck.Tests.ViewModels.)`, `W(OrderDeck.Tests.Storage.|OrderDeck.Tests.Customers.|OrderDeck.Tests.Sales.)`, `W(OrderDeck.Tests.Services.|OrderDeck.Tests.Sync.)`, `bash <SP>/ydt.sh g12w4 wpf 'FullyQualifiedName!~OrderDeck.Tests.App.&FullyQualifiedName!~OrderDeck.Tests.ViewModels.&FullyQualifiedName!~OrderDeck.Tests.Storage.&FullyQualifiedName!~OrderDeck.Tests.Customers.&FullyQualifiedName!~OrderDeck.Tests.Sales.&FullyQualifiedName!~OrderDeck.Tests.Services.&FullyQualifiedName!~OrderDeck.Tests.Sync.'`.
  - `bash <SP>/dnrun.sh g12b -- dotnet build OrderDeck.App/OrderDeck.App.csproj`; `cd <ROOT>/web && npm ci && npm run lint && npm run typecheck && npm run build`.
- [ ] **Step 3: Yerel uçtan uca ortam** — Docker'da boş SQL Server, yerel sunucu (`IntakeForm__CompanyInvoiceEnabled=true`), iki masaüstü örneği (yalıtım tarifi yazım düzeltme planı Görev 20 Step 4: `OrderDeck.DocumentsRootOverride`, `ORDERDECK_LICENSE_BASE_URL`, `ORDERDECK_TRIAL_*`; gerçek `Documents/OrderDeck`'e ve prod'a dokunulmaz). Yalnız sentetik tohum (`TestVkn`/`TestTckn` üretimi); prod verisi ya da kopyası asla.
- [ ] **Step 4: Senaryolar** — Bireysel gönderim bugünkü gibi; Kurumsal şirket (0 ile başlayan üretilmiş VKN dahil), şahıs şirketi, ayrı fatura adresi; istemci aynası kontrol hanesi bozuk VKN'yi gönderim olmadan reddeder, geçerliyi geçirir; JS kapalı gönderimde iki taraf görünür ve seçili tür kazanır; kart satırı iki örnekte; kaldırma öbür örnekte de kalkar; Dönem Raporu Excel'i (24 metin/sayı, 25/26, 28–30, 35, Detay sütunları); bir örnek formu bölümü tanımayan eski sürümle geçer, yeni sürüme geçince yetişme bloğu getirir. Gerçek tarayıcıda istemci aynası (F2 incelemesi: CI betiği koşturmaz, metnine bakar): geçerli 10 haneli VKN ve 11 haneli TCKN ile Kurumsal gönderim; tür değiştirme ve "aynı" kutusunu kaldırma; OAuth gidiş-dönüşünde seçimlerin geri gelmesi; segment odağı klavyede halka gösterir, dokunuşta göstermez; yavaş bir telefonda bölüm ilk çizimde açılıp kapanmaz; `:has`'ı tanımayan tarayıcının görünümü (DevTools'ta `@supports selector(:has(*))` bloğunun kuralları kapatılarak): bölüm kullanılabilir kalır, yerel radyo `.is-on`'lu etiketin içinde görünür (F2S K6'nın kabul edilen sapması; F4S incelemesi).
- [ ] **Step 5: Sahibe göster** — gerçek ekran görüntüleri: form (Bireysel, Kurumsal, ayrı adres, hata), kart satırı ve kaldırma onayı, kaldırmanın iki iletisi (doğrulanamadı: "Fatura bilgisinin güncel durumu doğrulanamadı. Müşteri kartını yeniden açın."; banka kapsamı değişti, düğmenin altında), Excel'in 24–35. sütunları. Prototipten bilinçli sapmalar görüntülerin yanında yazılır: şahıs şirketi TCKN iletisinde "Kimliğindeki" (Global Constraints); kartta Bireysel satırı yok, beyan yoksa "Hayır" yok (Görev 10). Tek soru. Metin değişirse ilgili görevin dosyası düzeltilir ve o görevin Koş adımı yeniden.
- [ ] **Step 6: PR (push ve PR sahibin sözüyle)** — tek DRAFT PR, başlık `feat(form): şirket adına fatura`.
  - **Taban:** yazım düzeltme PR'ı henüz birleşmediyse PR'ın tabanı `fix/yazim-hatasi-duzelt` olur. O birleşince taban elle master'a çevrilir; yığılmış PR'da taban kendiliğinden master'a geçmez.
  - **Gövdede (F3 incelemesi T11 S4):** Görev 11'in Files listesi dışında değişenler: `CustomerRepository.cs` (`Flag` internal; `LabelRepository` kullanır, internal kalmalı), `OrderDeck.Core/Customers/InvoiceBlock.cs` (`InvoiceBlockCandidate`'e dört isteğe bağlı alan), `PeriodReportPage.xaml` (üç ekran metni), yeni `PeriodReportViewModelTests.cs`; arayüz eklemeleri `PersonInvoice.Owner*` ve `LabelRepository.GetPeriodReportSource`. Sahibe gösterilecek yeni ekran metinleri Step 5'te: "Yalnızca fatura bilgisi tam olanlar", "… fatura bilgisi tam / … eksik".
  - **Gövdede:** iki sunucu göçü genişletmedir; anahtar varsayılan kapalı; KVKK sürümü artar (açık sekmeler yeniden onaylar); masaüstü sürümü gerekir; açılış sırası; VKN algoritmasının depo dışı doğrulaması (Görev 1 Step 1); #549 dalı güncellendi (commit), push sahibin sözünü bekliyor (K4); KVKK sürümü ve yürürlük tarihi yer tutucu, merge'den önce Step 7.0 ile gerçek güne çekilir; kaldırma form kaydını silmez, yetişme form kayıtlarını her yeni kurulumda yeniden okur, kişi bazında form silme kapsam dışı (spec §9) ve ayrı iş olarak önerilir; sahibin muhasebecisine soracağı iki soru (spec §12: portal kayıtlı alıcıya bu Excel'den e-Fatura kesiyor mu, "Alıcı Posta Kutusu" sütunu gerekli mi; şahıs şirketinde unvan ve sahip adı şablonun hangi sütunlarına yazılır), cevaplar plana engel değil (Step 8).
- [ ] **Step 7: Açılış** (her adım sahip zamanı söyleyince, yayın dışında; önkoşul: #549 dalı güncellendi, commit'li, push sahibin sözünü bekliyor):
  0. **Merge'den önce, PR'da: KVKK tarihi** (T5B incelemesi S1/K2). Bu dalın master'a girmesi yayının kendisidir (web ve sunucu deploy'u master'a push'ta koşar); T5B'nin yazdığı `kvkk-2026-12-24` yer tutucudur. Sahibin söylediği merge günü şu yerlerin hepsine aynı tarih olarak yazılır: `KvkkNotice.TextVersion`; `IntakeFormKvkkTests`'teki `ExpectedVersion`; `_GizlilikPolitikasi.cshtml` "Yürürlük tarihi"; TR `page.tsx` `EFFECTIVE_DATE`; EN `page.tsx` `TURKISH_EFFECTIVE_DATE`; `KvkkNotice` sürüm geçmişi girdisi. `KvkkNotice`'teki "TASLAK: …" cümlesi silinir. Kutu ve politika kaynağı SHA256 sabitleri yeniden alınır (form özeti değişmez; `KvkkNotice.cs` özetlere girmez). Run: `T(IntakeFormKvkk|PolicyEffectiveDateParity|IntakeForm)` ve web `npm run build`. Merge 24.12'de olursa yalnız TASLAK cümlesi silinir. Ayrı havale KVKK güncellemesi bundan önce çıkarsa bu sürüm ondan sonraki yeni bir tarih alır, tarih geri gitmez.
  1. Merge → sunucu ve web deploy'u. Gerçek etki: iki göç uygulandı; form sayfasında bölüm yok (anahtar kapalı); form akışı yeni alanları null döner; formda yeni KVKK sürümü; web politika sayfasında yeni tarih.
  2. Masaüstü sürümü (numarayı ve zamanı sahip söyler); bütün bilgisayarlar güncellenir, sahip doğrular.
  3. Anahtar: VPS `.env`'de `IntakeForm__CompanyInvoiceEnabled=true`, sonra `docker compose up -d license-server` (sahip ya da sahibin sözüyle). Gerçek etki: form sayfasında "Fatura türü"; sahibin kendi denemesi (gerçek bir müşterinin verisi değil) salt okunur sorguyla satırda `InvoiceTaxNumberProtected` "CfDJ8" önekli; masaüstü kartında satır; Dönem Raporu Excel'inde 24, 25 ve 35.
- [ ] **Step 8: Muhasebeci cevapları** (spec §12) — yalnız `PeriodReportSheets`'i değiştirebilir (ör. "E-fatura mükellefiyim" beyanının bir sütuna yansıması, şahıs şirketi unvanının yeri); bloğun alanları değişmez, ayrı küçük iş.
- [ ] **Step 9: Geri dönüş** — anahtar `false` + `docker compose up -d license-server` bölümü kapatır, toplanan veri kalır; sunucu imajını geri almak şemayı bozmaz (göçler genişletme); eski masaüstü yeni kolonları ve alanları yok sayar, hiçbir şeyi ezmez. Geri alınmış durumun iki sınırı:
  - KVKK: eski sunucu imajında ya da şema 56'da koşan eski masaüstünde yapılan silme ve kopya boşaltması eski listeyle koşar, fatura kolonlarını dolu bırakır. Yeni sürüme dönünce tek seferlik temizlik (sahibin sözüyle): sunucuda `WpfCustomerProjections`'ta `PurgedAt IS NOT NULL OR MergedIntoId IS NOT NULL` satırlarda sekiz fatura kolonu NULL; geri alma yaşanmış her masaüstünde, uygulama kapalıyken, `Customer`'da `PurgedAt IS NOT NULL` satırlarda sekiz kolon NULL (damgalar kalır, `ScrubAssignments` gibi).
  - Kaldırma: sunucu geri alınmışken basılan "Şirket faturasını kaldır" eski sunucuda yok sayılır ama gönderim imleci ilerler; yeni imaja dönünce yeniden gönderilmez, öbür bilgisayarlara inmez. Geri alınmışken kaldırma kullanılmaz; kullanıldıysa yeni imaja dönünce o bilgisayarda destek eylemi "müşteri senkronunu baştan al" koşulur (`RequestFullResyncAsync`; gönderim imlecini geri sarar).
