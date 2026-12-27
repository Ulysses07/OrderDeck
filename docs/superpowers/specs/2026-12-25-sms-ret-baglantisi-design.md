# Kampanya SMS'inde ret bağlantısı — tasarım

Tarih: 2026-12-25. Durum: **Onaylandı** (Burak, 25.12.2026: "Evet, başla").
Dal `feat/iys-sms-ret-baglantisi` (origin/master `69dad8f2` üstünden).
Uygulama planı: `docs/superpowers/plans/2026-12-25-sms-ret-baglantisi.md`;
plandan tek sapma §6.2'de işaretli.

## 1. Neden

Kayıt formunu doldurmuş ama müşteri uygulaması hesabı olmayan kişi bugün
SMS iznini OrderDeck üzerinden geri çekemiyor. Toplu SMS henüz gerçek bir
kampanyada kullanılmadı; ilk kampanya bugünkü hâliyle şu açıkla çıkar:
kampanya SMS'inde ret yolu yok, oysa yönetmelik ret imkânını her ticari
iletide istiyor (m.9/4).

## 2. Bugünkü durum (origin/master `69dad8f2`'de doğrulandı)

- RET'i yalnız müşteri uygulaması yazıyor:
  `ShopperMeController.RevokeSmsConsentAsync` (profil kutusu, hesap silme),
  kişinin bağlı olduğu tüm markalara `IysConsentCollector.RecordAsync(consented: false)`.
- Kayıt formu onayı yalnız "evet"te yazar (`IntakeFormService.cs` 205–226).
  İşaretsiz kutu 6563'e göre sessizliktir, geri çekme değildir. **Bu kural
  korunur.**
- Kitle `LicensesSmsCampaignsController.SendablePhones`: yayıncının
  markasında `Status == Onay && LastVerifiedStatus == Onay`.
  `SmsCampaignSendJob` kapıyı her alıcıda yeniden uygular,
  `NetgsmTenantSmsSender` her alıcıya **ayrı istek** atar (`iysfilter=11`).
  Kişiye özel bir satır eklemek gönderim yolunu değiştirmez.
- Kampanya metni olduğu gibi gider (`campaign.MessageBody`), sonuna hiçbir
  şey eklenmez.
- Segment sayısını yalnız sunucu hesaplar (`SmsSegmentCalculator`). WPF
  önizlemesi sunucunun sayısını gösterir, karakter sayacı yalnız bilgi
  (`BulkSmsViewModel`).
- Benzer yapı: e-posta abonelikten çıkma (`Pages/Public/Unsubscribe`). GET
  onay formunu gösterir, işlem POST'ta yapılır. Jetonu durumsuz HMAC, yaklaşık
  78 karakter: SMS için çok uzun.

## 3. Yasal çerçeve

Kaynak: Ticari İletişim ve Ticari Elektronik İletiler Hakkında Yönetmelik,
Lexpera konsolide metni (Sürüm 3, son değişiklik RG 28.08.2020/31227).
**mevzuat.gov.tr ve resmigazete.gov.tr 25.12'de bu makineden açılmadı**
(bağlantı sıfırlandı). Metin oradan bir kez teyit edilmeli.

- **m.9/1:** Alıcı istediği zaman, gerekçe göstermeden reddedebilir. Ret,
  bildirimin yapıldığı kanaldaki onayı geçersiz kılar.
- **m.9/3:** Hizmet sağlayıcı, "kendisi tarafından sağlanan ya da İYS
  tarafından sunulan müşteri hizmetleri numarası, kısa mesaj numarası veya
  yalnızca ret bildirimine özgülenmiş bir URL adresi gibi erişilebilir
  iletişim adresine" iletide yer verir. "Ticari elektronik ileti
  hangi iletişim kanalıyla gönderildiyse ret bildirimi de kolay ve ücretsiz bir
  şekilde olmak üzere aynı iletişim kanalıyla sağlanır."
- **m.9/4:** Ret imkânı gönderilen her iletide yer alır.
- **m.9/6:** Hizmet sağlayıcıya gelen ret 3 iş günü içinde İYS'ye bildirilir.
- **m.9/7:** Alıcı İYS üzerinden de reddedebilir.
- **m.10/1:** Ret ulaştıktan sonra en geç 3 iş günü içinde gönderim durur.
- **m.13/2:** İletiyle ilgili kayıtlar 3 yıl saklanır.

**Açık nokta, "aynı iletişim kanalı":** 9/3 bağlantıyı geçerli adres türü
olarak açıkça sayıyor. İkinci cümle katı okunursa SMS ile gelen iletide ret
SMS ile de yapılabilmeli. SMS ile ret için hazır yol İYS'nin 3338 kısa
numarası. Bunu yalnız İYS'de "ViA" paketi olan markalar kullanabiliyor,
biçimi "RET <marka kısa adı>" (kaynak: Netmera geliştirici rehberi; İYS'nin
kendi belgesinden doğrulanmadı). Bu ret doğrudan İYS'ye düşer, OrderDeck
görmez.

**Kapsam dışı ama aynı metinde:** m.8/3, SMS içeriğinde tacir için MERSİS
numarası, esnaf için ad-soyad ile TCKN ya da VKN ister. m.8/6, niteliği
anlaşılmayan iletinin başında "kampanya/tanıtım" gibi bir ibare ister. Bugün
ikisi de yayıncının yazdığı metne kalmış. Ayrı bir iş.

## 4. Hedefler

- Kampanya SMS'i alan kişi tek dokunuş ve tek düğmeyle o yayıncının
  SMS'lerini durdurabilsin. Giriş, kod, kişisel bilgi istenmez.
- Ret OrderDeck'in kendi onay tablosuna anında düşsün (sonraki kampanya o
  kişiyi seçmesin) ve mevcut push işiyle 3 iş günü içinde İYS'ye gitsin.
- Ret satırını sunucu eklesin. Yayıncı satırı silemez, unutamaz.

**Hedef dışı:** yayıncının masaüstünden ret girmesi (ayrı oturum,
`fix/iys-masaustu-sms-ret`); hiç kampanya almamış kişinin ret yolu (İYS'den
yapar ya da yayıncıya söyler); m.8 zorunlulukları; SMS ile ret (3338); WPF
arayüzü.

**Başarısızlık sayılır (teknik olarak çalışsa bile):**
- GET ret yazarsa. Bağlantı önizlemeleri ve tarayıcı ön yüklemesi GET'i
  kendiliğinden tetikler.
- Ret başka bir yayıncının markasına dokunursa (Model A).
- Satır, GSM-7 bir mesajı Türkçe kodlamaya (UCS-2) çevirirse.
- Kodu olmayan bir alıcıya ticari SMS giderse.
- Önizleme gerçekte gidecek SMS sayısından az gösterirse.

## 5. Yaklaşımlar

1. **Kişiye özel ret bağlantısı (önerilen).** Sunucu her ticari SMS'in
   sonuna sabit, yalnız ASCII karakterli bir satır ekler; satırda alıcıya özel
   kısa bir kod var. Sayfadaki düğme (POST) o kampanyanın yayıncısına RET
   yazar. *Artı:* OrderDeck'in her mesajda zorlayabildiği tek yol; ret anında
   yerel tabloda; ispat mevcut olay tablosunda. *Eksi:* mesaja 35 karakter
   ekler; "aynı kanal" okuması; yeni, herkese açık bir uç.
2. **İYS 3338 ile SMS'le ret.** Satır "RET <kısa ad> yazıp 3338'e gönder"
   olur. *Artı:* kanal SMS, sayfa yok. *Eksi:* her yayıncının kendi İYS ViA
   paketine ve marka kısa adına bağlı; OrderDeck bunu ne doğrulayabilir ne
   zorlayabilir. Ret İYS'ye gider, OrderDeck görmez: önizleme şişer, ayrıca
   "İYS'deki reddi geri okuma" işi gerekir. Kişi kodu elle yazar.
3. **Genel ret sayfası ve telefonla doğrulama.** Kişi numarasını girer, SMS
   koduyla doğrular. *Artı:* kampanya almamış kişi de kullanır. *Eksi:* her
   ret bir doğrulama SMS'i (merkezî hesap öder); "kolay" değil; numara girilen
   açık form kötüye kullanılabilir; m.9/4'ü tek başına karşılamaz, iletiye
   yine bir şey konmalı.

**Öneri: 1.** OrderDeck'in uygulayabildiği tek tek-tip yol, ve 9/3 bağlantıyı
açıkça sayıyor. 2 ileride yayıncı ayarı olarak 1'in yanına eklenebilir; 1 onu
engellemez.

## 6. Tasarım (yaklaşım 1)

### 6.1 SMS satırı

- Giden metin = kampanya metni + `\n` + ret satırı. Satırı **tek bir yer**
  kurar. Gönderim işi, önizleme ve kampanya açılışı aynı yeri kullanır.
- Önerilen satır: `Ret: orderdeckapp.com/ret/Ab3dE9xK` (34 karakter, satır
  sonuyla 35).
- Satırda yalnız GSM-7 temel alfabe karakterleri var (Türkçe harf yok): GSM-7
  bir metni GSM-7 bırakır, kodlamayı hiçbir zaman değiştirmez.
- Taban adres `App:PublicBaseUrl` ayarından gelir (e-posta bağlantılarıyla
  aynı; prod `https://orderdeckapp.com`), şemasız yazılır.
- Maliyet, hesaplayıcının bugünkü kuralıyla:
  - GSM-7 metin (160/153): 125 karaktere kadar 1 SMS kalır, 126–160 arası
    1'den 2'ye çıkar.
  - Türkçe karakterli metin (70/67): 35 karaktere kadar 1 SMS kalır;
    120 karakterlik bir metin 2 SMS'ten 3'e çıkar.
- Önizleme ve `SegmentsPerMessage` satır dahil hesaplanır (aynı uzunlukta
  örnek kodla). Eski WPF sürümleri de doğru sayıyı görür, çünkü sayı sunucudan
  gelir.
- `MaxMessageLength` (2000) kampanya metnine uygulanmaya devam eder.
- Operatörler ticari SMS'in sonuna B001/B002/B003 gibi bir kod ekliyor
  (kaynak: haberler; BTK metni okunamadı). Kod boşluksuz yapışırsa bağlantı
  `…/ret/Ab3dE9xKB001` olur. Bu yüzden kod **sabit 8 karakter** ve sunucu yol
  parçasının yalnız ilk 8 karakterini okur, kalanını yok sayar. Eklenen kodun
  faturaya girip girmediği bilinmiyor; bu her ticari SMS için bugün de geçerli,
  hesaplayıcı burada değişmiyor.

### 6.2 Kod

- `SmsCampaignRecipient`'a iki sütun: `OptOutCode` (8 karakter, base62,
  kriptografik rastgele; boş olabilir, doluysa tekil) ve `OptedOutAt` (ilk
  ret zamanı). Yalnız ekleme yapan göç.
- E-postadaki gibi imzalı durumsuz jeton yerine satırda saklanan rastgele kod
  kullanılır: imza tek başına 43 karakter ekler. Kod tahmin edilemez
  (62⁸ ≈ 2,2×10¹⁴), sunucu onu satırdan doğrular.
- Kodu gönderim işi, alıcıyı talep ederken üretir; kod talep yazımıyla,
  gönderimden önce diske iner. **Kural: kodu diskte olmayan alıcıya ticari SMS
  gitmez.** (Uygulamada değişti: ilk taslak kodu kampanya açılırken üretip
  eski satırları işe bırakıyordu; üreten tek yer olsun diye yalnız iş üretir.)
- Kodun süresi dolmaz; satır yaşadıkça geçerlidir. Satırı bugün yalnız
  `IysDepartureRetentionJob` Faz 3 siliyor: yayıncının ayrılışından 3 yıl
  sonra (m.13 süresi), kampanyasıyla birlikte. Kampanya silinirse alıcı
  satırı da gider (FK cascade).

### 6.3 Sayfa

- `GET /ret/{kod}` hiçbir şey yazmaz. Kod geçerliyse gönderici başlığını ve
  tek bir düğme gösterir. Kişinin numarası sayfada görünmez.
- Başlık, kampanya açılırken doğrulanmış hesaptan `SmsCampaign.SenderHeader`
  sütununa kopyalanır (yalnız ekleme). Canlı `NetgsmAccount.Header`
  okunmaz: yayıncı başlığı değiştirebilir, hesap satırı da ayrılıştan 30 gün
  sonra silinir, oysa kod 3 yıl yaşar. Sütunu boş eski kampanyada sayfa
  "gönderici" der.
- `POST /ret/{kod}` (antiforgery'li form) RET yazar ve sonuç sayfasını
  gösterir.
- Ret bu bağlantıyla verilmişse (`OptedOutAt` dolu) ve o yayıncıda şu an açık
  onay yoksa "zaten geri çekilmiş" der, yeni olay yazmaz. Kişi sonra formdan
  yeniden onay verdiyse eski bağlantı yine ret verir (Codex incelemesi, #618).
- Kod bilinmiyor ya da satır silinmişse "bağlantı geçerli değil" der ve İYS
  yolunu gösterir (iys.org.tr, m.9/7). İki durum aynı yanıtı verir.
- Sayfa dışarıdan kaynak yüklemez; `noindex` ve `no-referrer` taşır.
- Önerilen metin (Burak düzeltir):
  - Soru: "{Başlık} kampanya SMS'lerini almak istemiyorsanız aşağıdaki
    düğmeye basın." Düğme: "SMS almak istemiyorum".
  - Sonuç: "Tamam. {Başlık} size artık kampanya SMS'i göndermeyecek.
    İsteğiniz en geç 3 iş günü içinde İleti Yönetim Sistemi'ne (İYS) de
    işlenecek."
  - Alt not: "Bu sayfa yalnız SMS reddi içindir. {Başlık} SMS'lerini
    OrderDeck altyapısıyla gönderir."

### 6.4 RET yazımı

- Tek `SaveChanges` içinde:
  `RecordAsync(campaign.LicenseId, recipient.Phone, consented: false,
  occurredAt: now, sourceTable: "SmsCampaignRecipient",
  sourceId: recipient.Id, ip, userAgent)` ve `recipient.OptedOutAt = now`.
- Collector'ın kuralları olduğu gibi işler: yalnız o lisansın markası
  (Model A); satır `Status=Ret`, `PushState=Pending`,
  `PushDeadline = şimdi + 3 iş günü`; push işi İYS'ye bildirir. Kapı
  `Status`'a baktığı için sonraki gönderimler hemen durur.
- Müşteri uygulamasındaki `Shopper.SmsConsent`'e dokunulmaz: o bayrak tüm
  markalar için, bu ret tek marka için.
- Kişi sonra formu yeniden "evet"le doldurursa daha yeni olan ONAY reddi
  geçer (mevcut sıra kuralı). 6563 buna izin veriyor.

### 6.5 Yönlendirme ve günlük

- Caddy, `orderdeckapp.com` bloğu: `handle /ret/*` uygulamaya iletilir. Lisans
  host'unda yol zaten uygulamaya gidiyor.
- URL'deki kod bir sırdır: iki host'ta da `/ret/*` erişim günlüğüne yazılmaz
  (`@secret_urls` / `log_skip`, #610'daki `/unsubscribe` kalıbı). Uygulamanın
  kendi günlüğü istek yolunu basıyorsa kod orada da maskelenir.
- Telefon şemasız bağlantıya `http://` ekler; o istek Caddy'nin otomatik
  https yönlendirme sunucusuna düşer ve route'lardaki `log_skip`'e uğramaz
  ama aynı günlüğe yazar (caddy:2-alpine'da denendi). Bu yüzden iki host'un
  günlük kodlayıcısı `/ret/` yolunu da maskeler (`/ret/-`); `log_skip` ikinci
  kat. İz aktarımı açılırsa `/ret` istekleri hiç izlenmez.
- `http://` ile ilk istek şifresiz gider; bunu yalnız satıra `https://`
  yazmak kapatır (8 karakter daha). Kapatılmadı: zarar en çok bir kişinin bir
  yayıncıdaki izninin kapanması.
- #610 aynı Caddyfile bloğunu değiştiriyor. O önce birleşirse bu iş onun
  üstüne alınır.

### 6.6 Kötüye kullanım

- IP başına hız sınırı (yeni `sms-ret` politikası, mevcut kalıpla).
- Kodu tahmin eden biri en fazla tek bir kişinin tek bir yayıncıdaki iznini
  kapatabilir: güvenli yön. Kişi formla yeniden onay verebilir. Sayfa numara
  göstermediği için bilgi sızmaz.

## 7. Burak'ın kararları ve önerilen varsayılanlar

| Karar | Önerim | Neden |
|---|---|---|
| Alan adı ve uzunluk | `orderdeckapp.com/ret/` + 8 karakter (satır 35) | Yeni alan adı gerekmez. Tanınmayan kısa bir alan adı SMS'te oltalama gibi görünür. Ayrı kısa alan adı yaklaşık 14 karakter kazandırır. |
| Satır metni | `Ret: …` | Anlaşılır en kısa etiket. |
| Sayfa metni | 6.3'teki metin | — |
| İspat alanları | telefon, marka, lisans, zaman, kaynak (`SmsCampaignRecipient` + satır kimliği, yani hangi kampanya), IP ve tarayıcı | Diğer kaynaklarla aynı; toplu kötüye kullanımı ayırt etmeye yarar. IP kişisel veri: gizlilik metnine bir cümle girmeli (#613 ya da sonrası). |
| Jeton süresi | Dolmaz (satır yaşadıkça) | Ret hakkı süresiz (m.9/1); eski SMS'teki bağlantı da çalışmalı; yön güvenli. |

## 8. Bilinen sınırlar

- Kampanya almamış kişinin OrderDeck'te yolu yok: İYS'den reddeder ya da
  yayıncıya söyler (masaüstü işi).
- Gönderim işi onayları koşunun başında okur. Aynı yayıncının o sırada süren
  başka bir kampanyası kişiye bir SMS daha gönderebilir. Bu m.10/1'in 3 iş
  günü içinde kalır; değiştirilmiyor.
- Yayıncının doğrulanmış hesabı yoksa (ayrıldı ya da hesap kapandı) ret
  `no-brand` olayı olarak yazılır ve İYS'ye itilemez; hesap yeniden
  doğrulanırsa oynatılır. Kişinin İYS'deki onayı bu arada ONAY kalır. Sonuç
  sayfası bu durumda İYS sözü vermez, kişiyi reddi İYS'den de vermeye
  yönlendirir (iys.org.tr).
- Lisansın markası gönderimden sonra değiştiyse ret yeni markaya yazılır.
  `RecordAsync` markayı lisanstan çözer; bütün diğer çağıranlarla aynı.
- Kişi doğrudan İYS'den reddederse yerel tablo bunu hâlâ görmez (bugünkü
  açık). Netgsm `iysfilter=11` gönderimde eler.

## 8a. Yayına alma

- Bu projede bugüne kadar hiçbir SMS bağlantı taşımadı. BTK'nın 1 Nisan
  2026'da yürürlüğe giren SMS kararı haberlerde "yurt dışı kaynaklı bağlantılı
  SMS engeli" diye anlatılıyor; karar metni (btk.gov.tr) okunamadı, yurt içi
  ticari SMS'e etkisi doğrulanmadı.
- Bu yüzden ilk gerçek kampanyadan önce: Burak'ın kendi markasından, üç
  operatörde (Turkcell, Vodafone, Türk Telekom) birer test numarasına tek
  alıcılı kampanya. Bakılacaklar: bağlantı bütün ve dokunulabilir geliyor mu,
  sonuna ek yapışıyor mu, sayfa açılıyor mu, ret push ve doğrulama işinden
  geçip İYS'de RET görünüyor mu.
- Birleştirme ve yayın Burak'ta; Paz/Pzt/Çar/Per 20:00–01:00 arası yok.

## 9. Testler (PR bunlarla, kırmızı başlar)

1. Satırda yalnız GSM-7 temel karakterler var; GSM-7 bir metne eklenince
   kodlama değişmez; satır uzunluğu sabit.
2. Önizleme ve kampanya açılışındaki segment satır dahil (130 karakterlik
   GSM-7 metin → 2).
3. Gönderim: Netgsm'e giden metin = gövde + `\n` + o alıcının satırı; kod
   gönderimden önce diskte; her alıcının kodu farklı; kodu olmayan eski satıra
   gönderimden önce kod üretilir.
4. GET hiçbir şey yazmaz (olay yok, satır değişmez).
5. POST: `LocalRevoke` olayı (`SourceTable`, `SourceId`, IP, tarayıcı);
   `IysConsent` Ret + Pending + 3 iş günü; `OptedOutAt` dolar; ikinci POST
   yeni olay yazmaz.
6. Bilinmeyen kod hiçbir şey yazmaz ve silinmiş kodla aynı sayfayı verir.
7. Aynı telefonun başka yayıncıdaki satırına dokunulmaz.
8. Ret sonrası `SendablePhones` numarayı seçmez; numara daha önce açılmış
   bir kampanyada `pending` duruyorsa, o kampanyanın **sonraki koşusunda**
   kapı `skipped` yazar. Aynı koşunun ortasında yeniden okuma istenmiyor
   (§8).
11. Bağlantının sonuna yapışan ek (`…/ret/<kod>B001`) aynı kodu bulur.
12. Sayfa başlığı `SenderHeader`'dan gelir, hesap satırı silinmiş olsa da.
9. Hız sınırı çalışır.
10. Caddy: `/ret/*` ana alan adında uygulamaya gider, iki host'ta da günlüğe
    yazılmaz.

Telefonlar `TestPhone.NewE164()` ile üretilir; gerçek numara, ad ya da kimlik
bilgisi yazılmaz.

## 10. Uygulayana kalanlar

- Kod alfabesi ve üretimi; tekil indekse çarpan kodun yeniden üretilmesi.
  InMemory tekilliği uygulamaz, bu yol ilişkisel testle sınanır. SQL
  Server'ın varsayılan karşılaştırması harf duyarsız: base62 kodun sütunu
  harf duyarlı (ikili) karşılaştırma ister, yoksa arama ve tekillik büyük-küçük
  harfi aynı sayar.
- Hız sınırı sayıları.
- Sayfa düzeni (Razor, `IntakeForm`'un ana alan adındaki kalıbıyla).
- Kodun uygulama günlüğünde maskelenmesi.
