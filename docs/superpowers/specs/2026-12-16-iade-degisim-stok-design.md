# İade, değişim ve iptalde stok — tasarım

Tarih: 2026-12-16 · Sahip: Burak · Durum: sahip onayı bekliyor

İlgili: [Stok sistemi tasarımı](2026-08-07-stok-sistemi-design.md). 16.12 stok incelemesinde SATIS-01 (yedek onayı), SATIS-02/DEFTER-04 (bekleyen kargo ve sayım) ve SATIS-07 (her iptal +1) bulguları çıktı. Bu belge onların iade ve iptal kısmını çözer.

> **Revizyon 16.12 akşam — sahip kararları (bu notla çelişen yerlerde bu not geçerlidir):**
> - **Değişim v1 = iade + not.** Ekran yeni satış açmaz. Dönen ürün iade gibi işlenir (stok +1, bakiye; örnek 1000 − 150 = 850). İstenen beden ya da renk "bekleyen değişim" notu olarak kaydedilir; not stok defterine hareket yazmaz, panelde varyant başına "ayrılmış: N" olarak yalnız gösterilir. Sahip yeni bedeni bir sonraki yayında normal satış olarak yazar (1000 + kargo eşiğe göre) ve notu panelden "Gönderildi" ya da "İptal" ile kapatır. Ekranın satışı kendisi açması sonraki sürüme kaldı (§3.3'teki "değişim = iade + yeni sipariş" tablosu bu sürümde uygulanmaz).
> - **Hasarlı:** Ekran ayrıca "Para iade edilsin mi?" sorar. Evet → "Hata bizden mi?" cevabına göre normal iade tutarı; Hayır → bakiye yazılmaz, yalnız fire.
> - **Kargodan sonra iptal edilmiş satır döndüğünde** fiziksel dönüş işlenir, otomatik alacak 0 ₺ (iptal borcu zaten düşürdü); ekran bunu açıkça söyler.
> - **Ödenmiş ve kargolanmış siparişin iptali** engellenmez; eleman "ürün dönerse İade geldi ekranından işleyin" diye uyarılır.
> - Değişim mesajı: "İadeniz alındı. Bakiyeniz {tutar} ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek."

## 1. Amaç

Stok; iptal, iade ve değişimde kimse elle düzeltme yapmadan doğru kalmalı. Bugün stok tıklamaları izliyor: kargoya verilmiş bir siparişin iptali de stoğa +1 yazıyor. Paket kaybolursa ya da ürün hasarlı dönerse stok yanlış kalıyor. Hangi durumda ne yapılacağını elemana bırakmak karışıklık yaratıyor (sahibin sözü: "elemanlara bırakırsak karışabilir").

**İlke:** Stok, ürünün fiziksel hareketini izler. Ürün raftan çıkınca düşer, rafa geri dönünce artar.

**Başarı ölçütü:** Eleman yalnız elindeki paketi işler. Stok, bakiye ve müşteri mesajı kendiliğinden doğru olur. Eleman bir adımı unutsa da stok yanlış artmaz; en kötü durumda eksik görünür ve sayımda ortaya çıkar.

## 2. Kapsam

**Kapsamda:**
- Kargodan önce ve sonra iptalin stok kuralı.
- Panelde "İade geldi" ekranı: iade, değişim, hasarlı.
- İade tutarının bakiyeye yazılması ve kargo ücretinin düşülmesi.
- Değişimde yeni siparişin oluşması.
- Müşteriye WhatsApp bildirimi.
- Yedek onayında stok hatası (SATIS-01).

**Kapsam dışı:**
- Para iadesini müşteriye göndermek (havale çıkışı). Bugünkü gibi elle yapılır: sahip parayı gönderir, bakiye kartından düşer.
- Kargo firmasıyla iade kodu ya da takip entegrasyonu.
- Stok incelemesinin diğer bulguları (kova karışması, eksensiz ürün barkodu, tekrar gönderim koruması vb.). Bunlar ayrı bir düzeltme planında ele alınır.

**İstenmeyen sonuç:** Elemanın her pakette birden fazla ekranda iş yapması ya da stoğu elle sayımla düzeltmek zorunda kalması.

## 3. Kurallar (sahip kararları, 16.12)

### 3.1 İptal

| Durum | Stok |
|---|---|
| Kargoya verilmeden iptal (ödemedi, vazgeçti) | Hemen geri gelir (+1). Bugünkü gibi. |
| Kargoya verildikten sonra iptal | Artmaz. Ürün kargoda ya da müşteride. Stok yalnız iade işlenince artar. |
| İptalin geri alınması | Bugünkü gibi yeniden düşer. |

"Kargoya verildi" şu demektir: siparişin bağlı olduğu kargo dosyası `Shipped` durumunda (`Domain/Shipment.cs`, `ShipmentStatus.Shipped`).

### 3.2 İade geldi ekranı (panel)

İadeler kargonun çıktığı yere geri gelir. Ürünün etiketi çoğu zaman üstünde durmaz. Bu yüzden ürün barkodla değil, **müşteriden** bulunur.

1. Eleman panelde **İade geldi** ekranını açar ve müşteriyi adından ya da telefonundan arar.
2. Ekran o müşterinin kargolanmış ve henüz iade işlenmemiş siparişlerini listeler: fotoğraf, ürün kodu, beden, kargo tarihi, fiyat. Etiket duruyorsa barkod okutmak ilgili satırı işaretler.
3. Eleman paketten çıkan ürünleri işaretler ve her biri için seçer:
   - **İade:** Stok +1.
   - **Değişim:** Stok +1. Yeni beden ya da renk seçilir; seçilen varyant −1 ve yeni sipariş olarak kargo listesine girer.
   - **Hasarlı:** Stok artmaz, "fire" hareketi yazılır.
4. Tek soru sorulur: **"Hata bizden mi?"** (yanlış beden ya da ürün gitti, ürün kusurlu).
5. Kaydet'e basılınca sistem stoğu, bakiyeyi, değişim siparişini ve müşteri mesajını kendisi işler.

Etiketsiz durumda okutma zorunlu değildir; işaretlemek yeterlidir.

### 3.3 Para

> **20.12 sahip kararı** — G08’deki ödeme kanıtı kuralının ve ona dayanan eski açıklamaların yerini bu karar alır. G23’e uygun kargolanmış satırın iade matrahı, varsa düzeltme sonrası güncel sipariş fiyatıdır (`Order.Price`). İptalli satırda matrah 0 ₺’dir. Ödeme kaydı aranmaz. Liste ve kayıt aynı kuralı kullanır. Kayıtta sipariş kilit altında yeniden okunur, sürüm değişmişse 409 döner.

Örnekte ürün 1000 ₺, kargo 150 ₺ (kargo ücreti lisansın kargo ayarından gelir, eleman değiştirebilir).

**İade:**

| Hata bizden mi? | Bakiyeye yazılan |
|---|---|
| Hayır | Ürünlerin toplamı − 1 kargo (1000 − 150 = **850**) |
| Evet | Ürünlerin toplamı (**1000**) |

Bakiye yazımı mevcut işlemlerle aynı türdedir: "kargo düşülmüş iade" (`refund-net`) ve "tam iade" (`refund-full`) (`PanelCustomerBalanceController.cs`). Müşteri parasını isterse sahip gönderir ve bakiye kartından düşer; isterse bakiyeyle alışveriş yapar. Bu kısım bugünkü gibidir.

**Değişim = iade + yeni sipariş.** Ayrı bir para hesabı yoktur:

| | Hata müşteride | Hata bizde |
|---|---|---|
| Dönen ürün (iade gibi) | +1000 − 150 = **+850** | **+1000** |
| Yeni ürün siparişi + gönderim kargosu | −1000 − 150 = **−1150** | −1000, kargo **ücretsiz** |
| Sonuç | Müşteri **300 ₺** öder (iki kargo) | **0** |

Yeni ürünün fiyatı farklıysa fark kendiliğinden yeni siparişin tutarına girer. Hata bizdeyse ne dönüş ne de yeni gönderim kargosu alınır.

### 3.4 Müşteri mesajı

Kaydet'ten sonra müşteriye WhatsApp mesajı gider, örneğin:
- "İadeniz alındı, bakiyeniz 850 ₺."
- "Değişiminiz yola çıkıyor, 300 ₺ ödemeniz var."

Bunun için Meta onaylı bir şablon gerekir. Ayrıca gerçek WhatsApp hattının sisteme bağlanması gerekir; bugün bağlı değil. Hat bağlanana kadar ekran mesaj metnini hazır gösterir ve sahip kopyalayıp kendisi gönderir.

### 3.5 İade siparişi iptal etmez

Bugün iadeler OrderDeck'te hiç işlenmiyor (sahip, 16.12). Kural:
- İade edilen sipariş **"satıldı" olarak kalır.** İade ekranı yalnız stoğa ve bakiyeye yazar.
- Siparişin iptali yalnız ödenmemiş ya da kargoya verilmemiş siparişler içindir.

Gerekçe: Müşteri ödemişse ve sipariş ayrıca iptal edilirse, borcu da düşer. Üstüne bakiye de yazılınca iade iki kez yapılmış olur. Kargodan sonra yapılmış bir iptal (§3.1) stoğu artırmaz ve iade ekranının listesinde görünmeye devam eder.

### 3.6 Yedek

Yedek onaylanınca stok düşer. Yedek açılırken asıl siparişin ürün ve varyant bağı kopyalanır, hem yerelde hem sunucuda (SATIS-01). Asıl siparişin iptali kargodan önce olduğu için +1 verir. Sonuç: net −1.

## 4. Yaklaşımlar

1. **Panelde, sunucu işler (seçilen).** İade ekranı panelde olur; stok, bakiye, değişim siparişi ve mesaj sunucuda tek işlemde yazılır. Değişim siparişi mevcut satış senkronuyla masaüstüne iner. Eleman telefondan ya da depodaki herhangi bir bilgisayardan çalışır; yayın bilgisayarı kapalı olsa da olur. Stok, sayım ve bakiye kartı zaten panelde.
2. **Masaüstünde (yayın bilgisayarı).** Değişim siparişini yazmak orada daha kolay olurdu. Ama depo işini yayın bilgisayarına bağlar ve yayın sırasında çakışır. **Elendi.**
3. **İptal ekranına seçenek eklemek** ("stoğa geri koy" kutusu). Karar yine elemanın tıklamasına kalır ve fiziksel olayla bağı yoktur. Sahibin karışıklık kaygısını çözmez. **Elendi.**

Sahip 16.12'de 1'i seçti ("panelden daha mantıklı").

## 5. Kısıtlar

- Stok defteri yalnız ekleme yapar; hiçbir hareket silinmez (`Domain/StockMovement.cs`). Fire ve iade yeni hareket türleri ya da gerekçeleri olarak yazılır.
- Stok etkisi sipariş başına mutabakatla hesaplanır (`StockLedgerReconciler.Desired`). Yeni kural (kargodan sonra iptal −1 kalır, iade işlenince 0, hasarlı −1 ve fire) bu fonksiyona girer. Tekrar gelen istek çift hareket üretmemelidir.
- Satış senkronu (Mod On) açık lisanslarda değişim siparişi sunucuda yazılır ve masaüstüne iner; sunucu tarafında sipariş yazan komut örneği mevcuttur (`AddBackupCommandHandler.cs`). Mod Off lisanslarda değişim siparişinin nasıl oluşacağı uygulayıcı kararıdır (bkz. §6).
- Stok elemanı rolü bu ekranı kullanacağı için operatör oturumunun 15 dakikada kapanması (inceleme YH-05) bu işten önce ya da bu işle birlikte düzelmelidir.
- Depo PUBLIC: testlerde gerçek ad, telefon ya da kimlik bilgisi yazılmaz.
- Yayın penceresinde merge ve deploy yapılmaz.

## 6. Uygulayıcıya bırakılanlar

- Siparişte iade durumunun tutulma biçimi (alanlar, göç) ve mutabakat fonksiyonunun yeni hali.
- Bir siparişin birden çok kez iade edilmesini engelleyen denetim. Aynı paketin iki kez işlenmesinde ikinci kayıt reddedilir.
- Mod Off lisansta değişim: masaüstüne bildirim mi, yoksa ekranın değişimi kapatıp yalnız iadeye izin vermesi mi. Hangisi seçilirse sahibe söylenir.
- Müşteri araması: mevcut panel müşteri aramasının yeniden kullanımı.
- Eski iptaller: bu kuraldan önce kargodan sonra iptal edilmiş siparişler yeniden hesaplanmaz. Stok kullanımı henüz başlamadığı için geçmişe dönük düzeltme gerekmez.
- WhatsApp şablon metni, sahibin onayına sunulur.
