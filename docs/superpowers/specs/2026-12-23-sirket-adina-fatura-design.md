# Şirket adına fatura: kayıt formunda ticari fatura bölümü (tasarım)

Tarih: 2026-12-23. Durum: ONAYLANDI (sahip, 23.12: "tamamdır bu iyi"; çalışan prototip üzerinden). Form davranışının başvurusu: prototip `artifacts/proto/index.html` (depoya girmez).

## 1. Amaç ve neden

Bazı müşteriler alışverişin faturasını bir şirket ya da şahıs işletmesi adına istiyor. Bugün bunun OrderDeck içinde yolu yok: kayıt formu yalnız kişisel bilgi ve isteğe bağlı TC kimlik no topluyor; masaüstündeki Dönem Raporu Excel'i (entegratör portalına yüklenen 138 sütunlu şablon) şirket bilgisini hiç yazmıyor. Yayıncı şirkete fatura gerektiğinde Excel'i elle düzeltiyor (vergi no, unvan, vergi dairesi, gerekirse adres).

Bu işle müşteri formda şirket bilgisini bir kez verir; bilgi müşteri kartına yazılır, bütün bilgisayarlara yayılır ve Dönem Raporu o kişinin satırını şirket faturası olarak doğru yazar. Başarı ölçütü: şirket adına fatura isteyen müşterinin satırı Excel'de elle dokunmadan yüklenebilir.

Ekrandaki ad "Şirket adına fatura"dır. "Ticari fatura" ifadesi bilerek kullanılmaz: e-Fatura'da TİCARİFATURA, alıcının 8 gün içinde kabul ya da red verdiği ayrı bir senaryodur. Bu iş o senaryoya dokunmaz; Excel'in "Fatura Profili" sütunu bugünkü değerinde kalır.

## 2. Bugünkü durum (kodla, origin/master 689025cf)

- **Form** (`OrderDeck.LicenseServer/Pages/Public/IntakeForm.cshtml` + `.cshtml.cs`): iki bölüm. "Kullanıcı adların" ve "İletişim & teslimat": Ad Soyad, E-posta, İl, İlçe, Kargo Adresi, WhatsApp numarası, "TC Kimlik No (opsiyonel — fatura için)", WhatsApp ve SMS izinleri, veri sorumlusu bloğu, KVKK paragrafı, politika kutusu, zorunlu "okudum" kutusu. Şirket alanı yok. TCKN `TcknValidator` ile doğrulanır, `TcknProtector` (Data Protection) ile şifreli saklanır, sessionStorage taslağına ve WhatsApp taslağına girmez. Koşullu bölüm emsali SMS izni: görünürlük ve sunucunun kabulü aynı kuraldan gelir, kapalıysa gelen değer sunucuda düşürülür.
- **Kayıt ve akış:** `IntakeFormService.SaveSubmissionAsync` → `IntakeFormSubmission`. Masaüstü `GET /api/v1/me/form-submissions`'tan (`IntakeFormController.GetSubmissions`, gövde `SubmissionBody`; istemci tipi `OrderDeck.Licensing/Api/Models/IntakeFormDtos.cs` `IntakeFormSubmissionDto`) imleçle çeker. Sürüm kapısı yok; eski masaüstü bilmediği alanı sessizce atar ve imleci ilerletir.
- **Masaüstü:** `IntakeFormSyncService.ApplySubmission` → `CustomerRepository.UpsertPersonFromIntake`; formdaki her platform satırına aynı değerler yazılır, damga formun `SubmittedAt`'idir, boş form alanı yazılmaz. Kart (`CustomerDetailDrawer`, İletişim sekmesi) ad, telefon, e-posta, adres ve TCKN'yi salt okunur gösterir. Son SQLite göçü 054; yeni göç 055 olur.
- **Dönem Raporu** (`PeriodReportViewModel.WriteInvoiceSheet`, `EInvoiceTemplate`, `OrderDeck.Core/Sales/PeriodReport.cs`): birim kişi × gün. Alıcı sütunları: 24 "Alıcı VKN/TCKN" ← TCKN, boşsa `AppSettings.EInvoice.DefaultTckn` (11111111111), sayıya çevrilebiliyorsa SAYI olarak; 25 "Alıcı Ünvan/Adı" ve 26 "Alıcı Soyadı" ← Ad Soyad'ın son boşluktan bölünmüşü; 28 Şehir, 29 İlçe, 30 Sokak ← kargo adresi; 33 E-posta; 35 "Alıcı Vergi Dairesi" ve 36 "Alıcı Posta Kutusu" boş. Kimlik alanları alan alan, o gün alışveriş yapan hesaplardan en son görülen dolu değerle seçilir.
- **Çok bilgisayar senkronu:** sunucuda `WpfCustomerProjection` 12 birim, her birimin kendi damgası (adres bloğu tek damga; `RecipientPaysActive` ayrı damga). Kurallar `CustomerSyncFields` ve `CustomerFieldMerge.Apply`'da; KVKK silmesinde `ScrubPersonal` ile `WithoutScrubbedUnits` birlikte güncellenen liste çifti. Masaüstünde aynası `CustomerUnitMerge`, `CustomerSyncState`, `ScrubAssignments` ve 045 göçünün tetikleyicileri.
- **Panel ve Shopper:** panel kartı kişisel alan göstermiyor; Shopper uygulamasında girilen bilgi yayıncının müşteri kaydına ulaşmıyor.

## 3. Sahip kararları (23.12)

- K1: Kayıt formuna ayrı bir şirket faturası bölümü eklenir.
- K2: Bölümde "Fatura adresi kargo adresiyle aynı" kutusu olur; işareti kaldırılırsa ayrı il, ilçe ve adres sorulur.
- K3: Bölüm sade tutulur ("vergi numarası ve unvan yetmiyor mu?"): işletme türü ve işletme sahibinin adı ayrıca sorulmaz. Vergi dairesi kanun gereği üçüncü alan olarak kalır (Claude'un önerisi). Karşılaştırma: Trendyol'un kurumsal faturası da firma adı, VKN, vergi dairesi ve bir adres kaydı ister (ek olarak "e-fatura mükellefiyim" kutusu; burada sorulmaz, bölüm 12).
- K4: Gizlilik metni cümleleri bugünkü canlı metne eklenir; aynı cümleler avukat onayı bekleyen yeni metin taslağına (PR #549) da konur. Özellik avukatı beklemez.
- K5: Düzen Trendyol'un "Adres ekle" ekranındaki gibi olur (sahip ekran görüntüsüyle gösterdi): "Fatura türü" için iki parçalı seçim [Bireysel | Kurumsal]; Kurumsal'da tek bir "VKN/TCKN" alanı (şahıs şirketi TC kimlik nosunu yazar), "Vergi Dairesi", "Firma Adı" ve "E-fatura mükellefiyim" kutusu. K3'teki sadelik korunur (işletme türü ve sahip adı sorulmaz); e-fatura kutusu K3'teki "sorulmaz" kararının yerine geçer.

## 4. Hedefler, hedef dışı, ters hedefler

**Hedefler**
- Müşteri formda şirket ya da şahıs işletmesi adına fatura bilgisini verebilir.
- Bilgi masaüstündeki müşteri kartında görünür ve bütün bilgisayarlara yayılır.
- Dönem Raporu bu kişilerin satırını doğru yazar; elle düzeltme gerekmez.

**Hedef dışı**
- Shopper uygulaması (verisi bugün yayıncıya hiç ulaşmıyor), panel müşteri kartı, masaüstünde fatura bilgisini elle girme ya da düzeltme (masaüstünde yalnız "kaldır" vardır, bölüm 8).
- Şirket unvanıyla gelen havalenin bankada eşleşmesi (bugün ad katmanı unvanda eşleşmez; ilk elle eşlemeden sonra IBAN hafızası öğrenir).
- e-Fatura posta kutusu etiketi, Fatura Profili değişikliği, internet satışı sütunları (46–52), GİB mükellef sorgusu ("E-fatura mükellefiyim" müşterinin beyanı olarak saklanır ve gösterilir; Excel'deki kullanımı muhasebecinin cevabına bağlı, bölüm 12).
- Yayıncı başına bölümü açıp kapama; tek bir genel anahtar yeter (bugün formu aktif kullanan tek yayıncı var).

**Ters hedefler (teknik olarak çalışsa da başarısızlık sayılır)**
- Bölüm herkese zorunlu ya da varsayılan açık olursa: nihai tüketiciden vergi bilgisi istemek KVKK ölçülülük ilkesine aykırı.
- Formun gönderilememesi: gizli bölümde kalan zorunlu alan gönderimi sessizce kilitler (03.09 kesintisinin belirtisi). Bölüm kapalıyken içindeki alanlar hiçbir koşulda gönderimi engellememeli.
- Şirket satırına 11111111111 yazılması, vergi nosunun baştaki sıfırı kaybetmesi ya da unvanın ad/soyad diye bölünmesi.
- Eski sürümlü bir masaüstünün fatura bilgisini sessizce kaybetmesi ya da silmesi.

## 5. Değerlendirilen yaklaşımlar

- **A. Ayrı fatura bloğu birimi (seçilen).** Bilgi form kaydında saklanır, masaüstüne akışla iner ve müşteri satırında kendi damgalı tek bir blok birimi olarak durur; sunucu projeksiyonunda da aynı blok vardır. Birleştirme, yazım düzeltmesi ve KVKK silmesi bugünkü birim kurallarıyla bloğu kendiliğinden taşır ya da temizler. Ayrı birim olduğu için eski masaüstü bloğu göndermez ve ezemez (`RecipientPaysActive` emsali).
- **B. Yalnız form kaydında tut, masaüstü formdan okusun.** Daha az iş, ama blok kişinin birleştirilmiş kopyalarında, yazım düzeltmesinde ve KVKK silmesinde ayrı bir yoldan izlenmek zorunda kalır; ileride masaüstünde düzenleme eklemek bütün senkronu yeniden ister. Elendi.
- **C. Var olan alanları kullan** (VKN'yi TCKN alanına, unvanı Ad Soyad'a). TCKN doğrulaması 11 hane ister, 11111111111 kuralı bozulur; Ad Soyad termal etikette ve WhatsApp mesajında kullanılıyor. Elendi.

Seçim: A (yaklaşım seçimini sahip bize bıraktı; gerekçe: bugünkü alanlarla aynı kurallara uyan tek yol).

## 6. Form

Seçim, "WhatsApp Numarası" alanından sonra, WhatsApp/SMS izinlerinden önce gelir (Trendyol'da da fatura türü adresin hemen altındadır).

```
Fatura türü     [ Bireysel ]  [ Kurumsal ]          (varsayılan: Bireysel)

  Bireysel seçiliyken:
  TC Kimlik No (opsiyonel — fatura için)  [ 11 haneli ]      ← bugünkü alan, yeri değişir

  Kurumsal seçiliyken:
  ⓘ Şahıs şirketiyseniz vergi no yerine TC kimlik numaranızı yazın.
  VKN/TCKN *   [ 10 ya da 11 hane ]      Vergi Dairesi * [            ]
  Firma Adı *  [                   ]     [ ] E-fatura mükellefiyim
  [x] Fatura adresi kargo adresiyle aynı
      (işareti kaldırılınca)  Fatura ili *  [▼]  Fatura ilçesi *  [▼]
                              Fatura adresi * [                    ]
```

Kurallar:
- "Fatura türü" iki radyo düğmesidir, iki parçalı düğme görünümünde (`fieldset` + `legend`, klavyeyle seçilebilir); varsayılan Bireysel. Seçilmeyen tarafın girdileri `disabled`'dır ve koşullu alanlarda HTML `required` kullanılmaz (tarayıcı gizli zorunlu alanla gönderimi durdurmaz); zorunluluğu istemci aynası ve sunucu denetler. JavaScript kapalıyken iki taraf da görünür kalabilir; karar sunucunundur (seçili türün alanları geçerli sayılır, öbürü düşürülür).
- Bireysel: bugünkü isteğe bağlı TC Kimlik No alanı (aynı ad, aynı doğrulama, aynı şifreleme) bu tarafa taşınır; davranışı değişmez. Kurumsal seçiliyken bu alan gönderilmez ve kişinin kayıtlı TCKN'sine dokunulmaz (boş alan dokunmaz kuralı).
- Kurumsal'da üç alan zorunlu: Firma Adı (unvan, en çok 200), VKN/TCKN, Vergi Dairesi (en çok 100, serbest metin). Vergi dairesi kanunen faturada bulunmalı (VUK 230/3: mükellef alıcının vergi dairesi ve numarası); onu bırakmak faturayı eksik yapar. "E-fatura mükellefiyim" isteğe bağlı kutudur; müşterinin beyanı olarak saklanır.
- İşletme türü ayrıca sorulmaz; VKN/TCKN'nin uzunluğundan anlaşılır (K3, K5): **10 hane** = şirket (VKN, kontrol hanesi doğrulanır); **11 hane** = şahıs işletmesi (sahibinin TC kimlik nosu, bugünkü `TcknValidator`). Başka uzunlukta ileti: "VKN/TCKN şirkette 10 hane, şahıs şirketinde 11 haneli TC Kimlik No olmalı."
- Şahıs işletmesinde faturadaki ad soyad formun "Ad Soyad" alanıdır (formu işletme sahibinin doldurduğu varsayılır; ayrı bir sahip adı sorulmaz). Başkası doldurduysa fatura yanlış adla çıkabilir; kabul (bölüm 14).
- **Fatura adresi:** "kargo adresiyle aynı" varsayılan işaretli. İşareti kaldırılırsa il ve ilçe bugünkü `TurkeyRegions` listesinden, adres en çok 500; üçü zorunlu.
- E-posta ayrıca sorulmaz; e-Arşiv'in elektronik iletimi formdaki e-postayla yapılır.
- VKN kontrol hanesi algoritması GİB'in yayımladığı bir belgede bulunamadı; yaygın kullanılan algoritma uygulanır (kurucu birden çok bağımsız kaynaktan doğrular). Kontrolün tutması numaranın gerçek olduğunu göstermez; sorumluluk satıcıdadır.
- Sunucu tek otoritedir; istemci aynası aynı kuralları ve aynı Türkçe iletileri gösterir. Hız sınırı (IP başına saatte 5 gönderim) hatalı denemeleri de saydığı için istemci aynası şarttır.
- Bireysel seçiliyse sunucu Kurumsal taraftan gelen her değeri düşürür (SMS izni emsali). Bireysel seçimi "değişiklik yok" demektir, "şirket faturasından vazgeçtim" DEĞİL: yalnız kargo adresini güncellemek için formu yeniden dolduran şirket müşterisinin kayıtlı bilgisi silinmez (bugünkü TCKN kuralıyla aynı: boş alan dokunmaz). Vazgeçme masaüstündeki kaldır düğmesiyledir (bölüm 8). (Karar: Claude, inceleme sonrası.)
- VKN/TCKN taslağa (sessionStorage) girmez; firma adı, vergi dairesi, e-fatura kutusu, seçilen fatura türü ve fatura adresi girer. Hiçbir fatura alanı WhatsApp taslağına ya da günlüğe girmez.
- Razor tuzakları: öznitelikte at-işareti `&#64;`; satır içi stil ve olay özniteliği yok (CSP testi); `[hidden]` kullanılırsa bölüme özel `display:none` kuralı; yeni düğmeler `type=button`.

## 7. Sunucu

- `IntakeFormSubmission`'a yalnız nullable kolonlar (genişlet; eski imaja geri dönüşte yok sayılır): `InvoiceTitle`, `InvoiceTaxNumberProtected` (TCKN ile aynı koruma, 512, şifreli metin asla kırpılmaz), `InvoiceTaxOffice`, `InvoiceEInvoiceDeclared` (bit, "E-fatura mükellefiyim" beyanı), `InvoiceAddressSameAsShipping`, `InvoiceCity`, `InvoiceDistrict`, `InvoiceAddress`. Vergi no boşsa (Bireysel seçili, anahtar kapalı ya da bu özellikten önceki form) gönderimde şirket bilgisi yoktur; tür vergi nosunun uzunluğundan türetilir, ayrı kolon yok.
- Akış (`SubmissionBody` ve `IntakeFormSubmissionDto`) yeni alanları sona ekler; vergi no çözülmüş gider (bugün TCKN gibi). İki tipin alan adları bir eşlik testiyle bağlanır.
- Kapatma anahtarı `IntakeForm:CompanyInvoiceEnabled`, varsayılan `false`. Kapalıyken bölüm çizilmez, gelen değerler düşürülür ve fatura kolonları boş kalır (masaüstü hiçbir şey yapmaz).
- Projeksiyona yeni blok birimi (bölüm 9).

## 8. Masaüstü

- Göç 055: `Customer`'a blok kolonları + tek blok damgası (`InvoiceChangedAt`); 045'in tetikleyicileri yeni kolonları da kapsayacak biçimde yeniden kurulur (`Customer_syncseq_au`'nun kolon listesi dahil; yoksa yalnız bloğu değişen satır sunucuya gitmez). Tetikleyicilerde yalnız yerleşik SQL.
- Form uygulaması: gönderimde vergi no doluysa blok kişinin formdaki bütün satırlarına bütün olarak yazılır (damga formun `SubmittedAt`'i); boşsa bloğa dokunulmaz. Taze bilgisayardaki doldurma (U14) yalnız boş ve damgasız bloğu doldurur.
- Kaldırma: kartta "Şirket faturasını kaldır" düğmesi (onay sorulur). Kişinin bütün canlı satırlarında bloğu damgalı boş yapar ve senkronla bütün bilgisayarlara yayılır. Müşteri şirket faturasından vazgeçtiğini yayıncıya söyler, yayıncı bu düğmeye basar. Masaüstündeki tek fatura bilgisi düzenlemesi budur.
- Kişi düzeyi okuma (kart ve rapor için TEK kural; "grup her yerde tek kişi" kararıyla uyumlu): blok, kişinin (GroupId) bütün silinmemiş satırları arasında damgası en yeni olandan, BÜTÜN olarak okunur. Damgalı boş blok da bir değerdir (kaldırılmış). Böylece formu Instagram'la doldurup telefonla aynı gruba düşmüş TikTok hesabından alışveriş yapan müşterinin faturası da şirkete kesilir. Rapor bunun için dönemin satırlarıyla sınırlı kalmayan, grubun bütün satırlarını okuyan bir sorgu kullanır.
- Tek seferlik yetişme: yeni sürümün ilk açılışında, eski sürümün geçtiği formların ve müşteri değişikliklerinin fatura bloğu bir kez yeniden alınır (yöntem kurucunun; `BackfillFullNamesOnceAsync` emsali). Gönderim imleci sıfırlanmamalı.
- Kart (İletişim sekmesi): blok salt okunur görünür, bugünkü TCKN gibi tam: "Fatura: Kurumsal · Örnek Tekstil Ltd. Şti. · VKN/TCKN … · … Vergi Dairesi · e-Fatura mükellefi (beyan) · Fatura adresi: … / kargo adresiyle aynı".
- Dönem Raporu, bloğu dolu kişide:
  - Blok yukarıdaki kişi düzeyi kuralıyla seçilir (alan alan değil).
  - 24 ← vergi no. Baştaki sıfırı yoksa bugünkü TCKN gibi sayı; 0 ile başlıyorsa metin hücre (sıfır korunur). 11111111111 yer tutucusu şirket satırına hiçbir zaman yazılmaz.
  - Şirket (10 hane): 25 ← unvanın tamamı, 26 boş. Şahıs işletmesi (11 hane): 25/26 ← kişinin Ad Soyad'ı (son boşluktan bölünür, bugünkü kişi kuralı); unvanın şablondaki yeri sahibin muhasebecisinden öğrenilir (bölüm 12), o zamana dek unvan kartta ve Detay sayfasında görünür.
  - 35 ← vergi dairesi.
  - 28–30 ← fatura adresi ayrıysa fatura adresi, değilse kargo adresi.
  - Detay sayfasına Fatura türü, Firma adı, VKN/TCKN, Vergi dairesi, e-Fatura beyanı sütunları; zorunlu blok alanı eksikse satır "Eksik".
- Bloğu boş kişide her şey bugünkü gibi kalır.

## 9. Çok bilgisayar, birleştirme, yazım düzeltme, KVKK silmesi

- Blok, projeksiyonda kendi damgalı tek birimdir (`CustomerSyncFields`, `CustomerFieldMerge.Apply`, itiş ve çekiş DTO'ları, masaüstü aynası `CustomerUnitMerge` birebir aynı). Vergi no sunucuda TCKN gibi şifreli; bozuk ya da sınırı aşan değerde değer ve damga birlikte düşer.
- Eski masaüstü bloğu göndermez (değer ve damga yok) ve hiçbir şeyi ezmez. Sunucu masaüstünden önce çıkar.
- Kimlik birleştirme ve kopya yönlendirme bloğu bugünkü birim zinciriyle taşır.
- Yazım düzeltme (`UsernameFixFieldRules`): blok seçim birimi DEĞİLDİR; damga kuralı uygulanır (en yeni damgalı blok kalır), önizlemede listelenmez, panel değişmez. T'nin bloğu `ExcludedUnits` + `Write` yoluyla R'ye taşınır.
- KVKK silmesi: blok `ScrubPersonal` ve `WithoutScrubbedUnits` listelerine birlikte girer; masaüstünde `ScrubAssignments`. (Form gönderimlerinin kişi bazında silinmemesi bugünkü bir eksiktir, bu işin kapsamı dışında.)

## 10. KVKK ve gizlilik politikası

- Şahıs işletmesinin bilgileri kişisel veridir (vergi nosu TC kimlik nosudur); tüzel kişinin bilgileri değildir ama bölüm tümüyle kişisel veri gibi işlenir.
- Aydınlatma paragrafı ve gizlilik politikasının iki kopyası (`_GizlilikPolitikasi.cshtml` ve `web/app/(tr)/gizlilik-politikasi/page.tsx`; İngilizce sayfanın tarih eşliği) yeni veri kategorisini, amacı (faturanın düzenlenmesi ve alıcıya iletilmesi), hukuki sebebi (kanuni yükümlülük: VUK fatura hükümleri) ve aktarılanları (yayıncının e-fatura entegratörü, GİB) yazar. `KvkkNotice.TextVersion` artar.
- Onay kutusu eklenmez: hukuki sebep açık rıza değildir, aydınlatmada yalnız "okudum" beyanı alınır (bugünkü kutu yeter).
- Metin değişikliği yayına çıktığında açık sekmeler yeniden onay ister; bu yüzden yayın penceresi dışında çıkar. Politika metni yayından önce sahibe gösterilir.
- Avukat onayı bekleyen yeni metin taslağı (PR #549, birleştirilmeyecek) aynı dosyaları ve sürümü baştan yazıyor. Karar K4: cümleler bugünkü canlı metne eklenir (yeni `TextVersion`), aynı cümleler #549'un dalına da eklenir (o dal birleştirilmez, yalnız güncellenir). Canlı metnin bilinen bir eksiği (havale ödemesi pilotunun veri işlemesi) sahibe soruldu (24.12): bu güncellemeye girmez, ayrı bir KVKK güncellemesi olur. Fatura cümleleri sahibin onayladığı biçimle girer (plan Görev 5).

## 11. Açılış sırası

1. Bu iş, yazım düzeltme ve birleşik müşteri grup işleri ana dala girdikten sonra başlar (aynı dosyalara dokunuyorlar). Plan şimdi, o dalların bugünkü hâline göre yazılır; dallar birleşince kodlamadan önce plandaki adlar ve satırlar yeniden doğrulanır. (Karar: Claude.)
2. Sunucu çıkar; anahtar kapalı. Politika güncellemesi bu sürümle çıkar.
3. Masaüstü sürümü çıkar; bütün bilgisayarlar güncellenir.
4. Anahtar açılır (yayın penceresi dışında).

## 12. Sahibin muhasebecisine sorulacaklar (sahip)

- Excel'in yüklendiği portal, e-Fatura'ya kayıtlı bir şirkete bu Excel'den otomatik e-Fatura kesiyor mu, "Alıcı Posta Kutusu" sütunu gerekiyor mu? (Kayıtlı alıcıya e-Arşiv kesilemez.)
- Şahıs işletmesine faturada unvan ve sahibin adı şablonun hangi sütunlarına yazılıyor?
Cevaplar yalnız Excel çıktısını (bölüm 8) değiştirebilir; bloğun alanlarını değiştirmez. Formdaki "E-fatura mükellefiyim" müşterinin beyanıdır (K5): kartta ve Detay sayfasında gösterilir; asıl kayıt durumu GİB listesinden vergi nosuyla okunur. Portal kayıtlı alıcıyı kendisi ayırmıyorsa beyan Excel'de bir sütunu (ör. Fatura Profili ya da Alıcı Posta Kutusu) belirlemek için kullanılabilir; bu, cevaba göre plana eklenir. Cevaplar plana engel değildir. (Karar: Claude.)

## 13. Kurucuya kalanlar

- Kolon ve alan adları, göç adları, tetikleyicilerin yeniden kurulma biçimi, tek seferlik yetişmenin yöntemi.
- VKN kontrol hanesi algoritmasının doğrulanması ve test için geçerli numara üreticisi (depoda düz numara yazılmaz; üretilir).
- Form içindeki iletilerin tam metni (sahibe çizimle gösterilir).

## 14. Açık riskler

- Kontrol hanesi algoritması resmi bir yayına dayanmıyor; yanlışsa geçerli bir vergi nosu reddedilir. Kurucu algoritmayı birden çok bağımsız kaynakla ve bilinen herkese açık örneklerle (depoya yazılmadan) doğrular.
- Ortak şirket telefonu kullanan farklı kişiler bugünkü telefonla gruplama kuralıyla tek kişiye düşebilir; faturaları tek satırda birleşir. Bugün de var; şirket alıcılarında olasılığı artar. Kabul.
- Blok kişinin bütün faturalarına uygulanır; tek bir alışveriş için kişisel fatura isteyen müşteride yayıncı bloğu kaldırır ya da o satırı Excel'de elle düzeltir. Masaüstünde düzenleme hedef dışı. Kabul.
- Şahıs işletmesinde faturadaki ad, formu dolduran kişinin Ad Soyad'ıdır; formu işletme sahibi yerine bir çalışan doldurduysa fatura sahibin TC'siyle ama çalışanın adıyla çıkar. Seyrek; yayıncı Excel'de düzeltir. Kabul (sahibin sadelik isteği, 23.12).
- Dönem Raporu müşteri bilgisini aktarım anında okur; geçmiş bir dönemin yeniden aktarımı sonradan girilen bloğu kullanır. Bugünkü alanlarda da böyle. Kabul.
