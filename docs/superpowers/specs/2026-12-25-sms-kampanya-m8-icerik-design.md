# Toplu SMS'te zorunlu içerik (m.8/3, m.8/5, m.8/6) — tasarım

Tarih: 2026-12-25. Durum: **ONAYLANDI (Burak, 25.12.2026).** 27.12 eki,
uygulama sırasında yapıldı ve Burak'ın onayını bekliyor: kampanya kopyası markaya
bağlandı (§6.2, `SenderBrandCode`) ve yapısal kilidin sınırı açık yazıldı (§6.2).
Plan: `docs/superpowers/plans/2026-12-25-sms-kampanya-m8-icerik.md`. Dal
`docs/sms-kampanya-m8-icerik` (origin/master `69dad8f2` üstünden). Bağlantılı iş:
kampanya SMS'inde ret bağlantısı, uygulandı, DRAFT PR #618
(`feat/iys-sms-ret-baglantisi`). Bu tasarım onun üstüne kurulur.

## 1. Neden

Toplu SMS kampanyası yayıncının yazdığı metni olduğu gibi gönderiyor.
Yönetmeliğin 8. maddesi her ticari SMS'te yayıncının kimliğini, bir iletişim
bilgisini ve gerekiyorsa başta bir nitelik ibaresini istiyor. Bugün hiçbiri
istenmiyor, hiçbiri eklenmiyor. Toplu SMS henüz gerçek bir kampanyada
kullanılmadı; açık ilk kampanyadan önce kapanmalı.

## 2. Bugünkü durum (origin/master `69dad8f2`'de doğrulandı)

- `LicensesSmsCampaignsController.Create` metni `SmsCampaign.MessageBody`'ye
  yazar. `SmsCampaignSendJob` her alıcıya `campaign.MessageBody`'yi olduğu gibi
  `ITenantSmsSender.SendAsync`'e verir (`SmsCampaignSendJob.cs:355`).
- Ticari SMS'in tek yolu bu. Merkezî `NetgsmSmsSender` `SmsKind.Commercial`'ı
  reddediyor (`NetgsmSmsSender.cs:51`).
- MERSİS, VKN ya da yayıncı TCKN'si hiçbir yerde saklanmıyor. `NetgsmAccount`:
  abone no, şifre, başlık, marka. `DataControllerProfile`: ad/unvan, adres,
  KVKK e-postası, KEP. Hazır doğrulayıcı `TcknValidator`; VKN doğrulayıcı yok.
- Segment sayısını yalnız sunucu hesaplar (`SmsSegmentCalculator`; önizleme ve
  kampanya açılışı). Eski WPF gönder düğmesini `Sufficient`'a bağlıyor;
  `false` iken "panelden Netgsm bilgilerini girip doğrulayın" yazıyor
  (`BulkSmsViewModel.cs:163`, `:178`).
- Netgsm kaydı (`PanelNetgsmAccountController.SaveAsync`) her kayıtta satırı
  önce `Failed` yapıp İYS'ye yeniden doğrulatır. Satırın `UpdatedAt`'i
  eşzamanlılık jetonu; gönderim işi de onu okuyor.
- #618 (DRAFT): ret satırını tek kuran yer `SmsOptOutLinks`. `Compose(gövde,
  kod)` = gövde + `\n` + `Ret: {adres}/ret/{kod}`; `SegmentsFor(gövde)` segmenti
  satır dahil sayar. Gönderim işi `Compose`'u, önizleme ve kampanya açılışı
  `SegmentsFor`'u çağırıyor. Kampanya `SenderHeader`'ı kopyalıyor; göç
  `20261225133408_SmsOptOutLink`.

## 3. Kural

Kaynak: Ticari İletişim ve Ticari Elektronik İletiler Hakkında Yönetmelik,
Lexpera konsolide metni (Sürüm 3, son değişiklik RG 28.08.2020/31227), 25.12'de
Chrome'da okundu. mevzuat.gov.tr bu makineden açılmıyor; metin oradan bir kez
teyit edilmeli.

- **m.8/3:** SMS içeriğinde tacir için MERSİS numarası; esnaf için adı ve soyadı
  ile T.C. veya vergi kimlik numarası. Marka ya da işletme adı eklenebilir.
- **m.8/5:** İletide, iletişim aracının türüne göre hizmet sağlayıcının telefon,
  faks, kısa mesaj numarası ya da e-posta gibi erişilebilir iletişim
  bilgilerinden en az biri bulunur. **Görevde yoktu, metin okununca çıktı.**
  Ret bağlantısı bunu karşılamaz: m.9/3 o adresi "yalnızca ret bildirimine
  özgülenmiş" sayıyor.
- **m.8/6:** Nitelik içerikten açık biçimde anlaşılamıyorsa "tanıtım, kampanya
  ve bilgilendirme gibi" bir ibare; SMS'te iletinin başlangıcında.
- **m.8/7–8:** İndirim ve hediye açıkça belirtilir; promosyon şartları URL ya da
  müşteri hizmetleri numarasıyla sunulur. İçeriğe bağlı, sunucu zorlayamaz.
  m.11/3'e göre aracı, kullanıcının içeriğini denetlemekle yükümlü değil.
- **m.11/2:** Aracı hizmet sağlayıcı, hizmet sağlayıcının yükümlülüklerini
  yerine getirmesi için teknik imkân tanır.
- "Tacir" ve "esnaf" yönetmelikte tanımlanmıyor (TTK ve 5362'ye kalıyor).

## 4. Hedefler

- Hiçbir kampanya SMS'i kimlik, iletişim bilgisi ve ibare olmadan çıkamasın.
  Eski WPF, bu işten önce açılmış kampanya ve ileride yazılacak yeni bir
  ticari yol da buna dahil.
- Yayıncı bilgiyi bir kez girer, her kampanyaya sunucu ekler.
- Önizleme gidecek metni ve SMS sayısını doğru gösterir.

**Hedef dışı:** m.8/7–8; numaranın gerçekten yayıncıya ait olduğunu doğrulamak
(MERSİS sorgulayan açık bir uç yok, yalnız biçim ve kontrol basamağı
denetlenir); WhatsApp ve e-posta kanalları; hesaplayıcı ve Netgsm `encoding`
ayarı.

**Başarısızlık sayılır (teknik olarak çalışsa bile):**
- Eklenen metin GSM-7 bir mesajı Türkçe kodlamaya (UCS-2) çevirirse.
- Önizleme, aynı bilgilerle gerçekte gidecek SMS sayısından az gösterirse.
- Kimliği düzeltmek Netgsm hesabının doğrulamasını bozar ya da gönderimi
  kapatırsa.
- Kampanya sürerken kimlik değişince kalan alıcılara başka metin giderse.

## 5. Yaklaşımlar

1. **Sunucu ekler (önerilen).** Yayıncı kimliğini ve iletişim telefonunu panelde
   bir kez girer. Sunucu kampanya açılırken bunları kampanyaya kopyalar ve giden
   her SMS'i başta ibare, sonda kimlik satırıyla kurar. Bilgi yoksa kampanya
   açılmaz. *Artı:* yayıncı unutamaz, silemez; metni tek yer kurar; ispat
   kampanya satırında kalır. *Eksi:* her SMS'e 50 karakter; yeni bir kayıt ve
   panel bölümü.
2. **Gönderimde denetle.** Sunucu metinde MERSİS/VKN deseni ve baştaki ibareyi
   arar, yoksa kampanyayı reddeder. *Eksi:* numaranın yayıncınınki olduğunu
   bilmek için onu yine saklamak gerekir, o zaman eklemek daha iyi. Yayıncı her
   kampanyada aynı 50 karakteri elle yazar. Desen kandırılabilir. Eski WPF
   reddin nedenini göstermez.
3. **Yalnız bilgilendir.** WPF'e uyarı metni. *Eksi:* hiçbir şey zorlanmaz,
   m.11/2'nin "teknik imkân"ını karşılamaz, ilk kampanya büyük olasılıkla
   aykırı çıkar.

İstemcide hazır şablon doldurmak da düşünüldü: düzenlenebilir ve eski WPF'te
yok, yani 3'ün bir biçimi.

**Öneri: 1.** Kuralı ihlal edilemez kılan tek yaklaşım bu.

## 6. Tasarım

### 6.1 Giden metin

```
Kampanya: <yayıncının metni>
MERSIS:0XXXXXXXXXXXXXXX Tel:0XXXXXXXXXX
Ret: orderdeckapp.com/ret/Ab3dE9xK
```

Üçüncü satır #618'in ret satırı. Esnafta ikinci satır
`Ad Soyad VKN:XXXXXXXXXX Tel:0XXXXXXXXXX` olur (TCKN seçilmişse `TCKN:` ve 11
hane).

- İbare her mesajda ve sabit: `Kampanya: ` (10 karakter). Sunucu nitelik
  "içerikten açıkça anlaşılıyor mu" diye karar veremez.
- Eklenen her karakter GSM-7 temel alfabeden. "MERSIS" İ'siz yazılır. Ad
  soyadda GSM-7 dışındaki harfler sadeleşir: ç→c, ğ→g, ı→i, İ→I, ş→s, Ğ→G,
  Ş→S, â→a, î→i, û→u (Ç, Ö, Ü, ö, ü olduğu gibi kalır). Eklenen hiçbir şey
  kodlamayı değiştirmez.
- Sıra: ibare başta (m.8/6), kimlik satırı gövdeden sonra, ret satırı en sonda.
  Ret satırı en sonda kalmalı: operatörün eklediği B00x kodu bağlantıya
  yapışıyor ve ret tasarımı bunu kodun ilk 8 karakterini okuyarak çözüyor.

### 6.2 Tek yazıcı (#618'in üstüne)

- Tek giriş `CampaignSmsText` (`Services/Sms`). İbareyi, gövdeyi ve kimlik
  satırını kurar, `SmsOptOutLinks`'e gövde yerine
  `Kampanya: <gövde>\n<kimlik satırı>` verir. Böylece ret satırı yapı gereği en
  sonda kalır ve segment, `SmsOptOutLinks`'in aynı uzunluktaki örnek koduyla,
  giden metnin aynısından sayılır.
- Gönderim işi, önizleme ve kampanya açılışı `SmsOptOutLinks` yerine yalnız
  `CampaignSmsText`'i çağırır. `SmsOptOutLinks` ret satırının ve kodun sahibi
  olarak kalır.
- Yapısal kilit: `ITenantSmsSender.SendAsync` düz `string` yerine yalnız
  `CampaignSmsText`'in ürettiği `CommercialSmsText` tipini alır. Yapıcısı
  `internal`: sunucu dışından kimse üretemez, sunucu içinde tek üretici
  `CampaignSmsText.Compose`. İleride ticari SMS gönderen yeni bir yol yazıcıyı
  atlamak isterse yapıcıyı bilerek çağırmak zorunda kalır.
- Kampanya açılırken kopya: `SmsCampaign.NatureLabel`,
  `SmsCampaign.SenderIdentityLine` ve `SmsCampaign.SenderBrandCode` (kimlik
  satırının çözüldüğü marka), #618'in `SenderHeader`'ının yanına. Yalnız ekleme
  yapan yeni bir göç, `20261225133408_SmsOptOutLink`'in üstüne. Gönderim işi
  yalnız kopyayı okur. Kimlik sonradan değişse de kampanya önizlenen metinle
  biter.
- Kopya markaya bağlı: hesabın o anki markası `SenderBrandCode`'dan farklıysa
  (ya da kopyada marka yoksa) kampanya gönderilmez, iş onu duraklatır. §6.3'teki
  "marka değişirse kimlik yok sayılır" kuralının açık kampanyadaki karşılığı;
  yoksa A markasıyla açılıp B markasına geçen hesaptan A'nın MERSİS'i B'nin
  başlığıyla giderdi.
- Kopya m.13/2 kaydının parçası: gövde, kopya ve alıcının ret kodu giden metnin
  tamamını verir. Kampanya satırıyla yaşar, onunla silinir
  (`IysDepartureRetentionJob` Faz 3).
- Kopyası boş kampanya (bu işten önce açılmış olan) gönderilmez; iş onu
  duraklatır.

### 6.3 Kimlik kaydı

Yeni tablo `SmsSenderIdentity`. Netgsm hesabı başına bir satır, hesaba cascade
bağlı (tek yabancı anahtar). Kapsam İYS markasının sahibi.

- Hesapla birlikte silinir: ayrılıştan 30 gün sonra `IysDepartureRetentionJob`
  Faz 1 hesabı silerken (silme sayısı imha kaydına yazılır), KVKK silmesinde
  lisans → hesap zinciriyle (`AdminCustomersController.Purge` lisansları
  siliyor). Amaç bitince kişisel veri kalmaz.
- Satır, beyanın yapıldığı `BrandCode`'u taşır. Hesabın markası değişirse kimlik
  yok sayılır ve panel yeniden onay ister: yeni marka başka bir hizmet
  sağlayıcının olabilir. Netgsm kaydı (`SaveAsync`) kimliğe dokunmaz.
- Netgsm hesabı yoksa kimlik kaydedilemez.

| Alan | Kural |
|---|---|
| `Kind` | `Tacir` ya da `Esnaf` |
| `MersisNo` | Tacirde zorunlu: 16 rakam. MERSİS'in kontrol basamağı yayımlanmış değil, yalnız uzunluk ve rakam denetlenir. |
| `FullName` | Esnafta zorunlu: en fazla 50 karakter, harf, boşluk ve kısa çizgi. Sadeleşmiş hâli GSM-7 temel alfabede kalmalı. |
| `TaxNumber` | Esnafta zorunlu: 10 haneli VKN (GİB kontrol basamağı) ya da 11 haneli TCKN (`TcknValidator`). TCKN ise müşteri TCKN'leri gibi `TcknProtector` ile şifreli saklanır. Kampanya kopyası düz metindir: değer zaten her SMS'te yayımlanıyor ve kopya m.13/2 kaydı. |
| `ContactPhone` | Zorunlu. TR sabit, mobil ya da 0850 numarası; E.164 saklanır, SMS'te başında 0 ile yazılır. |
| `UpdatedAt` | Son beyanın zamanı. |

- Neden `NetgsmAccount`'a sütun değil: o satırın her yazımı `UpdatedAt`
  jetonunu ilerletiyor ve Netgsm formunun her kaydı hesabı önce `Failed` yapıp
  İYS'ye yeniden doğrulatıyor. Kimlik düzeltmek gönderimi kapatmamalı.
- Numaranın yayıncıya ait olduğu doğrulanmaz. Beyan yayıncınındır, hukuki
  sorumluluk hizmet sağlayıcıdadır.

### 6.4 Uçlar

- Panel: `GET` ve `PUT /api/panel/netgsm/account/sender-identity`, yalnız hesap
  sahibi (Netgsm ucuyla aynı kural). `PUT` doğrular, yazar ve SMS'e eklenecek
  satırı döner. Netgsm hesap satırına dokunmaz; hesap yoksa 409.
- `Preview`: `Sufficient` = doğrulanmış hesap **ve** kimlik var. Yeni alanlar:
  `Blocker` (`netgsm-account-missing`, `sms-sender-identity-missing` ya da boş)
  ve `FinalMessage` (yazıcının örnek kodlu çıktısı). `SegmentsPerMessage` bu
  metinden hesaplanır.
- `Create`: kimlik yoksa 409 `sms-sender-identity-missing`, hiçbir satır
  yazılmaz. `SegmentsPerMessage` kopyalardan kurulan metinden hesaplanır.
- Eski WPF değişmeden doğru davranır: `Sufficient` false iken gönder düğmesi
  kapalı ve "panelden Netgsm bilgilerini girin" diyor. Bilgi tam orada
  giriliyor.

### 6.5 Arayüz

- Panel (OrderDeck-Mobile, `NetgsmKurulumScreen`): "SMS'te görünecek işletme
  bilgileri" bölümü. Tür seçimi: "Şirket ya da ticaret siciline kayıtlı
  (MERSİS numarası var)" ve "Esnaf (MERSİS numarası yok)". Altında SMS'e
  eklenecek satırın canlı örneği. Esnafta not: "Bu numara her SMS'te görünür.
  Vergi kimlik numaranız varsa onu yazın."
- WPF (sonraki sürüm; ilk kampanyanın önkoşulu değil): önizlemede
  `FinalMessage`'ı salt okunur göster, `Blocker`'a göre doğru uyarıyı ver.

## 7. Maliyet

Hesap `SmsSegmentCalculator`'ın bugünkü kuralıyla (GSM-7: 160, çok parçada
153; Türkçe harfli: 70, çok parçada 67). Eklenen karakterler: ibare 10, kimlik
satırı 24 (tacir), telefon 16, toplam **50**. Ret satırıyla **85**. Esnafta kimlik
satırı 16 + ad uzunluğu (VKN) ya da 18 + ad uzunluğu (TCKN); 11 harflik bir
adla 27.

Tek SMS'e sığan en uzun gövde (tacir):

| Metin | Bugün (master) | Ret satırıyla (#618) | Ret + m.8 |
|---|---|---|---|
| Türkçe harfsiz (GSM-7) | 160 | 125 | 75 |
| Türkçe harfli | 70 | 35 | sığmaz |

İki SMS'e sığan en uzun gövde:

| Metin | Bugün (master) | Ret satırıyla (#618) | Ret + m.8 |
|---|---|---|---|
| Türkçe harfsiz (GSM-7) | 306 | 271 | 221 |
| Türkçe harfli | 134 | 99 | 49 |

Örnekler, #618'e göre: 100 karakterlik Türkçe harfsiz metin 1 SMS'ten 2'ye, 65
karakterlik Türkçe metin 2'den 3'e, 120 karakterlik Türkçe metin 3'ten 4'e
çıkar. En büyük çarpan yine gövdedeki Türkçe harf; eklenen satırlar kodlamayı
değiştirmez.

## 8. Kararlar (önerilen varsayılanlar; Burak 25.12'de onayladı)

| Karar | Önerim | Neden |
|---|---|---|
| Yaklaşım | 1: sunucu ekler, bilgisi eksik kampanya açılmaz | İhlal edilemez tek yol. |
| m.8/5 iletişim bilgisi | Dahil, telefon | Görevde yoktu. Olmazsa ilk kampanya yine m.8'e aykırı. Telefon SMS kanalına en uygun ve en kısa olanı. |
| İbare | Her mesajda sabit `Kampanya: ` | En kısa Türkçe harfsiz ibare. Yayıncı metne kendi "Kampanya"sını yazarsa önizlemede çift görünür, kendisi siler. Seçim gerekirse ileride `Bilgilendirme` eklenir. |
| Esnafta numara | VKN ya da TCKN, ekranda VKN önerilir | Yönetmelik ikisini de sayıyor; TCKN her SMS'te görünecek. |
| Ad soyad yazımı | Türkçe harfler sadeleşir (ş→s) | Sadeleşmezse adında Türkçe harf olan esnafın Türkçe harfsiz her mesajı Türkçe kodlamaya geçer; tek SMS'e sığan metin 160'tan 70'e iner. |
| Giriş yeri | Panel, Netgsm kurulum ekranı, yalnız hesap sahibi | Eski WPF'in uyarısı zaten oraya yönlendiriyor. |
| Kimliğin ömrü | Netgsm hesabıyla birlikte; marka değişirse yeniden onay | Amaç bitince kişisel veri kalmasın; yeni marka başka bir şirketin olabilir. |
| Önizleme ile Gönder arasında kimlik değişirse | Kabul edilir | Alıcı sayısı için bugün de böyle. Korumak iki API sözleşmesini değiştirir, eski WPF yine korumasız kalır. |

## 9. Testler (PR bunlarla, kırmızı başlar)

1. Yazıcı: çıktı = `Kampanya: ` + gövde + `\n` + kimlik satırı + `\n` + ret
   satırı; ret satırı en sonda. Eklenen her karakter GSM-7 temel alfabede;
   GSM-7 gövde GSM-7 kalır. #618'in giden metin ve segment testleri yeni
   yazıcıya göre güncellenir; `SmsOptOutLinksTests` olduğu gibi kalır.
2. Sadeleştirme: Türkçe harfli ad GSM-7'ye iner; sadeleşmeyen karakter (emoji
   gibi) kayıtta reddedilir.
3. Doğrulama: MERSİS 16 rakam; VKN ve TCKN kontrol basamağı; telefon; türe göre
   zorunlu alanlar.
4. Kimliksiz `Create` 409 döner ve kampanya ya da alıcı satırı yazmaz.
5. `Preview`: kimlik yokken `Sufficient` false ve `Blocker` dolu;
   `SegmentsPerMessage` ve `FinalMessage` yazıcının çıktısından.
6. `Create` kopyayı yazar. Sonradan kimlik değişince açık kampanyanın giden
   metni değişmez.
7. Gönderim işi: Netgsm'e giden metin yazıcının çıktısı; kopyası boş ya da
   markası hesabınkinden farklı kampanya duraklar ve SMS göndermez.
8. Panel ucu: operatöre 403; geçersiz girdi 400; yazım `NetgsmAccount.UpdatedAt`'i
   değiştirmez.
9. Saklama işi hesabı silince kimlik de silinir; marka değişince kimlik yok
   sayılır ve kampanya açılmaz; hesap yokken kimlik kaydı 409 döner.

Testlerde telefon `TestPhone.NewE164()` ile, VKN, TCKN, MERSİS ve ad test
yardımcısıyla üretilir. Gerçek ya da gerçek görünen numara ve ad yazılmaz.

## 10. Yayına alma

- Uygulama #618 birleştikten sonra güncel master'dan başlar. Daha önce
  başlanırsa dal #618'in dalından açılır ve #618 birleşince master'a yeniden
  tabanlanır (yığılmış PR tuzağı: zincirdeki PR master'a kendiliğinden girmez).
- Sunucu ve panel aynı gün çıkar: kapı açıldığında panelde giriş yeri olmalı.
  WPF önizlemesi sonraki sürümle gelir. Toplu SMS kullanılmadığı için kapı
  bugün kimseyi durdurmaz.
- İlk gerçek kampanyadan önceki üç operatör denemesi (ret tasarımı §8a) bu
  satırlara da bakar: satırlar bütün geliyor mu, B00x kodu nereye yapışıyor.
- Birleştirme ve yayın Burak'ta; Paz/Pzt/Çar/Per 20:00–01:00 arası yok.

## 11. Bilinen sınırlar

- Numaranın yayıncıya ait olduğu doğrulanmıyor (§6.3).
- Önizleme ile Gönder arasında hesap sahibi kimliği değiştirirse kampanya yeni
  kimlikle ve önizlenenden farklı SMS sayısıyla açılır. Bugün alıcı sayısındaki
  kayma da böyle; kampanya açılışı gerçek sayıyı döner.
- Kopyası boş ya da markası hesabınkinden farklı kampanya duraklar ve öyle
  kalır: panelde hesap sorunundan ayırt edilmez, iptal düğmesi yok, her hesap
  doğrulamasında yeniden sıraya girip yine durur. Yayından önce prod'da bekleyen
  ya da duraklatılmış kampanya olup olmadığına salt okunur bakılmalı.
- m.8/7–8 yayıncıda. WPF'e ileride tek satırlık bir hatırlatma konabilir.
- WhatsApp pazarlama şablonları da m.8/2 kapsamında olabilir (başlıkta ya da
  içerikte MERSİS ve unvan). Bu tasarım yalnız SMS'i kapsıyor.

## 12. Uygulayana kalanlar

- Sınıf, tablo ve sütun adları.
- VKN kontrol basamağı (GİB algoritması); testler için geçerli VKN, TCKN ve
  MERSİS üreten yardımcılar.
- Telefon doğrulayıcı: mevcut `PhoneNormalizer` yalnız hane sayısına bakıyor;
  sabit hat, mobil ve 0850 önekleri eklenmeli.
- Panel bölümünün düzeni.
