using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>Kalanı yeniden okumanın üç değerli sonucu (<see cref="ShortageTracker.LiftIfSettledAsync"/>; S3d kontrolcü kararı 6).</summary>
public enum ShortageLift
{
    /// <summary>Açık: kalkma ölçütü iki okumada da tutmuyor (ya da adım <c>Shortage</c> sorusu ya da ona verilmiş saklı karar taşımıyor):
    /// hiçbir şey yazılmadı, saklı karar uygulanır.</summary>
    NotSettled,

    /// <summary>Kapandı: adım kalktı ya da <c>Shortage</c>'a verilmiş saklı kararı düştü.</summary>
    Lifted,

    /// <summary>Belirsiz: düz ve öngörülü okuma ayrışıyor, sonuç kardeş adımların bağlanmasına bağlı: hiçbir şey yazılmadı.</summary>
    Undetermined,
}

/// <summary>
/// <see cref="ShortageTracker.LiftIfSettledAsync"/>'in sonucu: üç değer ve ödemenin bekleyen bağları (koşucunun ertelemesinin logu
/// için; yoksa 0).
/// </summary>
/// <param name="Outcome">Sonuç.</param>
/// <param name="PendingSteps">Bekleyen bağı olan adım sayısı.</param>
/// <param name="PendingRows">Bekleyen bağ (satır) sayısı.</param>
public readonly record struct ShortageLiftResult(ShortageLift Outcome, int PendingSteps = 0, int PendingRows = 0);

/// <summary>
/// <c>Shortage</c> kargo sorusu isteğin kalanını izler (banka havalesi spec'i 2026-10-10 §4.6.1-3 son paragrafı, §18.10; S3d planı
/// Görev 9, Karar 19, 20; Görev 6 karşı denetiminin sözleşmeleri). İzlemeseydi 500 + 80 ödeyen müşterinin ilk adımı kartta "kargo
/// eksik" diye kalır, "Alıcı öder" denince ödenmiş kargo bir daha istenirdi. Kaydetmez: izleyiciye yazar, çağıranın kaydı (karar
/// servisinin tek SaveChanges'i, 5 dakikalık işin küçük kaydı, koşucunun denemesi) kaydeder; adım jetonla
/// (<see cref="PaymentShipmentStep.Version"/>) yazılır.
///
/// <para><b>Kişi ve birimler.</b> Kişi adımın müşteri satırının asıl kaydının kişisidir (okuyucunun kuralı,
/// <see cref="PaymentExpectationReader.ReadAsync"/>; GUID'siz yerel müşteride kişi yoktur, kalan bilinmez). Adımın seçtiği birimler
/// ödemenin canlı (<c>Reverting</c>/<c>Closed</c> olmayan) adımlarının bütün satırlarındaki kayıtların birimleridir (S3d Karar 1:
/// <c>Shortage</c> yalnız seçimi baştan sona kira + <c>session:</c> olan onayda doğar ve kalanı 0'ın üstündeki her birimin donmuş
/// satırı vardır). Kayıt okumanın tahsis görüntüsündeyse (<see cref="PersonExpectations.Allocation"/>) birimi oradandır; değilse
/// (aynı kapsamın daha yeni isteği onu "en yeni"den düşürdü, kayıt vazgeçildi) kişinin kaydıysa ve kapsamı okumanın bir kişi×kapsam
/// birimiyse o birimdir (birim kişi×kapsamdır: kalanı kapsamın en yeni isteğinin etkin tutarından ve kapsamın bütün tahsislerinden).
/// Birimin kalanı "Evet"in birimiyle aynı temsilciden (<see cref="PaymentAllocationWriter.ConfirmUnits"/>: seçilen satırların en
/// yenisi; yalnız kapsamdan bulunan birimde kapsamın en yeni satırı). Bir kayıt hiçbir birime bağlanamazsa (okuyucunun 20 kapsam ve süre
/// sınırının dışında, Birleştir/Ayır kapsamının okunmayan kaydı, başka kişinin kaydı) birim bilinmiyor sayılır: soru kalkmaz
/// (temkinli), saklı karar uygulanır; yeniden sormada o kayıt hiçbir birimi seçmiş sayılmaz (kalanı bilinmeyen birimde büyüme
/// görülmez).</para>
///
/// <para><b>Kalkma (Karar 19).</b> Ödemenin seçtiği her birimin kalanı 0 ya da altında. Yerleri: tahsis ("Evet" ve bayrak açıkken
/// dekont onayının tahsisi; <see cref="LiftOnAllocationAsync"/>, aynı SaveChanges: kalan adımın kişisinin jetondan sonraki okumasının
/// birim kalanına bu yazımın kaydedilmemiş tahsisi eklenerek; çağıranın ödeme öncesi okuması yalnız aday ödemeleri seçer), 5 dakikalık
/// iş (<see cref="LiftSettledAsync"/>: kümenin değişmesi, iptal ve fiyat indirimi; ödeme başına bir okuma, bekleyen bağ varsa öngörülü
/// okuma da) ve <c>decide</c> (Karar 20,
/// Görev 11; <see cref="LiftIfSettledAsync"/>). Kalkınca öbür nedenler yeniden bakılır: alıcı-öder sorusu tutarsa
/// (<see cref="PaymentShipmentSteps.RecipientPaysQuestionAsync"/>, lisansın bugünkü ayarıyla) adım <c>RecipientPays</c> ile sorulur:
/// bağsızsa <c>NeedsDecision</c>, bağlıysa yalnız dosyası açıkken <c>BoundNeedsDecision</c> ((d)'nin dosya koşulu). Yoksa bağlı adım
/// koşucunun (d) kuralıyla (<see cref="PaymentShipmentStepRules.AsksThreshold"/>; adımın dosyası açık, havuz müşteri satırının
/// <c>Pending</c>/<c>Held</c> dosyaları, ayar ve havuz kilitsiz okunur, yalnız soru doğurur) <c>Bound</c> ya da
/// <c>BoundNeedsDecision(Threshold)</c>; bağsız adım <c>Waiting</c>, sıradaki deneme ve hâl anı kaldırmanın anı (tetik çağıranındır).
/// Üç yerde de yalnız Kapandı'da kalkar: ödemenin bekleyen bağı varsa ölçüt ve kalkınca alıcı-öder cevabı öngörülü okumada da tutmalı
/// ("Kardeş adımlar").
/// "Bağlı" adım hâlidir: <c>Bound</c>/<c>BoundNeedsDecision</c> (kalan ödemesiyle bağlı, satırları bağsız adım dahil). Koşucu
/// <c>Bound</c> adımı işlemez, eşik burada sorulmazsa kaybolurdu; bağlı adımı <c>Waiting</c>'e döndürmek ise uygulanmış kararı saklı
/// sanıp yeniden uygulatırdı (Karar 13). Bağlı adımın sorusu dosyasınındır: kapanmış (alıcı ödemeli ya da kargolanmış) dosyaya karar
/// uygulanamaz, alıcı-öder orada sorulmaz (geri almanın yeniden sorması yalnız kargolanmış dosyayı atlar: alıcı ödemeli dosyalı adım da
/// buraya gelir). Soru açıkken dosya sonradan kapanırsa (kargolandı ya da masaüstünde "Alıcı öder") 5 dakikalık işin kapanış kuralı
/// onu da kaldırır, adım <c>Bound</c> olur (kontrolcü kararı 5; <see cref="PaymentShipmentStepJob"/>, "Kapanmış dosyada karar
/// sorusu").</para>
///
/// <para><b>Saklı karar da düşer (Karar 19; Görev 6 karşı denetiminin F1'i).</b> <c>Waiting</c>/<c>SessionLive</c> adımda saklanmış
/// karar <c>Shortage</c>'a verilmişse (adımın son <c>ShipmentDecided</c> olayının <c>ReasonCode</c>'u <c>Shortage</c>: kart kararı
/// yanıtladığı nedeni enum adıyla yazar) koşucu onu her uygulamadan önce kalanı yeniden okutur (<see cref="LiftIfSettledAsync"/>):
/// kalan 0 ya da altındaysa karar boşalır, hâli koşucu kurar ("kalkınca" dalı, <see cref="AsksRecipientPaysAsync"/> ve (d)). Okunmayan
/// birimde ve başka nedene verilmiş kararda karar uygulanır. Bekleyen sayılmayan bu adımı tahsis ve iş taramaz: karar yalnız
/// uygulanırken etkilidir. Okuma denemenin bellekteki bağlarını bindirmeyle görür (kontrolcü kararı 4;
/// <see cref="ExpectationStepOverlay"/>): koşucunun (c) yolunda deneme adımın satırlarını bu okumadan önce bağlar ama kaydetmez
/// (Karar 17 a: <c>Collect</c> kayıttan önce kalır); okuyucu adımın veritabanındaki satırları yerine bellektekileri okur, bağlı satırın
/// onay fiyatı etkin tutara girer (Karar 8e). Bindirmesiz okuma onaydan önce indirilip sonra yeniden artan fiyatta kalanı yüksek okur,
/// karar uygulanır, müşteri ödediği kargoyu kapıda bir daha öderdi. "Kalkınca" dalının alıcı-öder sorusu da aynı bindirmeyle okunur.
/// Tahsis, iş ve yeniden sorma düz okumada bindirmesiz okur: orada kaydedilmemiş bağ yoktur (öngörülü okumanın bindirmesi yalnız bekleyen
/// bağları taşır). Sonuç kardeş adımların bağlanmasına bağlıysa (Belirsiz) karar ne düşer ne uygulanır, koşucu onu erteler ("Kardeş
/// adımlar").</para>
///
/// <para><b>Yeniden sorma (Karar 19; §4.6.5).</b> Onayın geri alınması ya da tek tahsisin geri alınması
/// (<see cref="ReaskOnReversalAsync"/>; geri alınan tahsisler izlenmiş, kaydedilmemiştir: okuyucu "önce"yi görür, kalan = önceki +
/// geri alınan) bir birimin kalanını büyütüp 0'ın üstünde bırakınca (−100 → −20 eksik değildir) o birimi seçmiş, başka ödemenin,
/// dosyası kargolanmamış canlı adımı <c>Shortage</c> ile sorulur: bağlıysa <c>BoundNeedsDecision</c>, değilse <c>NeedsDecision</c>
/// (saklı karar düşer, sıradaki deneme ve deneme sayısı sıfırlanır). <c>OrderSetUnknown</c>/<c>OrdersChanged</c>/<c>NothingToBind</c>
/// bekleyen adım korunur (sipariş sorusu <c>Shortage</c>'tan önce gelir; <c>NothingToBind</c>'in donmuş kümesi zaten düşmüştür);
/// <c>RecipientPays</c> ve <c>Threshold</c>'un yerine geçer. Jeton koşulsuz + 1 (zaten <c>Shortage</c> soran adımda da: işin bayat
/// okumayla kaldırması jetonda düşer); olay yalnız hâl ya da neden değişince. Kişi geri alınan tahsisin kaydının üyelerinin asıl
/// kayıtlarının kişisidir; aday adımlar o kişinin kayıtlarından bulunur. İptalin geri alınması soru doğurmaz. Kalan düz okumada 0'ın
/// üstüne çıkmadıysa adımın ödemesinin öngörülü okumasına da bakılır: iki okumadan birinde 0'ın üstündeyse sorulur ("Kardeş
/// adımlar"; bekleyen bağlar ödeme kümesi bulunmadan, bütün kişi okumalarından ÖNCE lisans genelinden okunur ve ödeme başına seçilir:
/// "Okuma sırası").</para>
///
/// <para><b>Kardeş adımlar (kontrolcü kararı 6; Karar 19'a ve kontrolcü kararı 4'e ek).</b> Ödeme birden çok müşteri satırına
/// bölündüğünde (aynı kişinin iki asıl kaydı, örnek IG ve TT; doğum adımları müşteri satırına göre böler) her satırın ayrı adımı vardır;
/// etkin tutarın onay fiyatı kuralı (Karar 8e: yalnız bağlı ve canlı adım satırının onay fiyatı) kardeş adımın henüz bağlanmamış
/// satırını görmez. Fiyat istekle onay arasında inip onaydan sonra geri döndüyse tek okuma adımların işlenme sırasına bağlı karar
/// verirdi. İlke: izleyicinin her kararı aynı ödemenin kardeş adımlarının bağlanma sırasından bağımsızdır (Karar 23'ün "saklı kararı devir
/// bekleyen kalmayınca bir kez uygular"ının kardeş adımlara uzantısı). <i>Bekleyen bağ</i>: ödemenin (aynı lisans ve ödeme) hâli
/// <c>Waiting</c> ya da seçimsiz <c>NeedsDecision</c> (<see cref="PaymentShipmentStepRules.IsSelective"/> yanlış) olan bir adımının
/// <c>Excluded</c> olmayan, bağ alanları boş satırı; siparişi süzgeçten (<see cref="ShippingOrderFilter.Classify"/>; koşucunun satır
/// sınıfıyla aynı girdiler, <see cref="ShippingOrderInputs"/>: sipariş ve yayınlar izlemesiz, siparişin müşterisi asıl kayda çözülür,
/// beklenen küme adımın müşteri satırının asıl kaydı, adım anahtarı biçiminde) o adımın müşteri satırı için bağlanabilir ya da devirde
/// gelmeli. İzlenen adım dahildir, satırları bellekten, öbürlerininki izlemesiz veritabanından (koşucuda izlenen adımın bağsız satırı
/// yalnız düşmüş satırdır; <c>decide</c> bağlamadan önce okursa kendi satırları da öngörülür; iş ve tahsiste bağsız soran adımın
/// satırları da veritabanından öngörülür: <c>Shortage</c> seçimsizdir). (i) <c>Bound</c>,
/// <c>BoundNeedsDecision</c>, <c>Reverting</c> ve <c>Closed</c> adımın satırı bekleyen değildir: bağlıysa veritabanından zaten okunur,
/// geri alınan ve kapanan adım canlı değildir. (ii) Seçimli <c>NeedsDecision</c> bekleyen değildir: operatörün seçtiği satırın onay
/// fiyatı <c>decide</c> anındaki fiyattır (Karar 23), etkin tutara bağsız satır gibi girer; bugünkü onay fiyatıyla öngörmek yanlış
/// olurdu. (iii) Düşmüş sınıflar (iptal, başka bağ, yedek, bilinmeyen kaynak, başka müşteri, bulunmayan) bekleyen değildir: kardeş onları
/// bağlamaz; böylece ertelenen adımlar birbirini sonsuza dek bekletmez (erteleyen adım bağlanabilirini zaten bağlamış ve kaydetmiştir).
/// (iv) Bağ alanları dolu satır (devirle gelen bağ dahil) onay fiyatı kuralına zaten girer: öngörülü okumada da aynıdır. <i>İki
/// okuma</i>: düz okuma bugünkü okumadır (izlenen adımın bindirmesiyle); öngörülü okuma onun bindirmesine bekleyen bağları ekler: bekleyen
/// satır kendi onay fiyatıyla, canlı ve yer tutucu bağla bağlı sayılır (<see cref="SiblingRow"/>'un yer tutucusu: yalnız "bağlı"
/// sınaması için, bayraklar değişmez). Bekleyen bağ sorgusu düz okumadan önce yapılır (yeniden sormada lisans geneli, kişi
/// okumalarından önce; "Okuma sırası"). Bekleyen bağ yoksa okuyucu bir kez okunur (bugünkü yol); ek sorgu bekleyen bağ sorgusudur
/// (yeniden sormada geri alma başına tek bir lisans geneli sorgu), aday satır varsa süzgecin girdileri de (sipariş, yayın, asıl kayıt)
/// okunur.
/// <i>Sonuç</i> üç değerlidir (<see cref="ShortageLift"/>): Kapandı, iki okumada da kalkma ölçütü tutar ve kalkınca alıcı-öder sorusunun
/// cevabı (lisansın bugünkü ayarıyla) iki okumada aynıdır; Açık, ikisinde de tutmaz; Belirsiz, ayrışır. <i>Çağıranlar</i>: koşucunun saklı
/// kararı Kapandı'da düşer, Açık'ta uygulanır, Belirsiz'de ertelenir (<see cref="PaymentShipmentStepRunner"/>: bu denemenin bağları
/// kaydedilir, adım <c>Waiting</c> kalır, karar aynı, sıradaki deneme dört dakika sonra); 5 dakikalık iş, tahsis (bu yazımın farkı iki
/// okumaya da eklenir) ve <c>decide</c> yalnız Kapandı'da kaldırır, Belirsiz'de hiçbir şey yazmaz (soru kalır; kardeş bağlanınca sonraki
/// tık ya da koşucu karar verir; bekleyen satır bağsız soran adımın kendisininse, tek adımlı ödemede de, soru operatör kartı çözene ya
/// da iki okuma aynı sonucu verene dek kalır: bilinen bekleme (1)'in tek adımlı karşılığı); yeniden sorma iki okumadan birinde
/// birimin kalanı 0'ın üstündeyse sorar (kaldırma yalnız Kapandı'da olduğu için sormak hiçbir sonucu kilitlemez; sormamak ücretsiz istek
/// yönünde soruyu kaybettirirdi, yeniden soran başka yol yok). Bedeli indirim yönünde fazladan sorudur: düz okuma anında bağsız olan
/// bekleyen kardeş, düz okumada kalan 0'ın üstünde, öngörülü okumada 0 ya da altındaysa yarıştan bağımsız soru doğurur (yalnız düz
/// okumadan sonra bağlanan kardeşte değil); iş soruyu Kapandı'da kaldırır, tek bedeli bağsız adımın saklı kararının düşmesidir
/// (Karar 19).
/// Döngü kardeş bağlanınca biter: bekleyen kalmaz, iki okuma aynı olur (kardeş bağlayamadıkça sürer: (5)). <i>Bilinen bekleme</i>: (1)
/// kardeş seçimsiz bir <c>NeedsDecision</c> kartıysa ve indirim sonucu değiştiriyorsa saklı karar operatör o kartı çözene dek bekler
/// (kardeş listede görünür); (2) erteleme penceresinde dosya kargolanır ya da "Alıcı öder" yapılırsa saklı karar koşucunun kapanmış
/// dosya kuralıyla düşer (yalnız Belirsiz'de; <c>decide</c> Belirsiz'de kararı yalnız koşucunun bağlayacağı kalan varken saklar,
/// kalansız adımda yazımsız 409 <c>sibling-pending</c> döner: kontrolcü kararı 10); (3) kardeşin devredilmemiş yayında satırı varsa
/// yayın devredilene dek bekler; (4) kargo listesinin borcu (<see cref="ShippingStepReader"/>, <c>debt</c>) düz okumadır, bilgi
/// içindir; (5) bağlanabilir satırı olan
/// <c>Waiting</c> kardeş bağlayamıyorsa (kalıcı hatayla düşüyor, <c>RetryExhausted</c>: listede ve günlük uyarıda görünür; ya da satış
/// senkronu kapalı, <c>ModeOff</c>: iş ve tahsis modu okumaz) saklı karar da kaldırma da kardeş bağlanana dek bekler (Belirsiz'de
/// koşucu erteler, iş ve tahsis kaldırmaz). <i>Bilinen boşluklar</i> (kontrolcü kararı bekliyor; E incelemesi): bekleyen bağ devirle
/// gelecek bağı görmez: kardeş satırının siparişi lisansın geri alınan (<c>Reverting</c>) bir adımının bağındaysa satır başka bağ (iii)
/// sayılır, kardeş <c>Bound</c>/<c>BoundNeedsDecision</c> ise (i) gereği zaten bekleyen değildir; oysa geri alınan adım koşunca bağ
/// Karar 14'le kapsayan en eski canlı, bağsız satıra (çoğunlukla bu satıra) geçer, onay fiyatı (iv) gereği etkin tutara girer.
/// Koşucunun ön geçişi yalnız izlenen adımın müşteri satırının geri alınan adımlarını koşturur: sonuç geri alınan adımın karardan önce
/// mi sonra mı koştuğuna bağlı kalır.</para>
///
/// <para><b>Okuma sırası (Karar 19: "Version koşulsuz + 1 (işin bayat okumayla kaldırması jetonda düşer)").</b> Kaldırma kararının
/// kalanı (bekleyen bağ sorgusu ve öngörülü okuma dahil) her yolda adım izlenerek yüklendikten (jeton) SONRA okunur: 5 dakikalık iş
/// adımları yükleyip okur, koşucu adımı kilit
/// altında okuduktan sonra okutur, tahsis aday ödemenin adımının kişisini yeniden okur. RCSI'da her deyim kendi başındaki commit'leri
/// görür: jetondan önce commit eden geri alma okumada görünür, sonrakini jeton düşürür (yeniden sorma jetonu koşulsuz artırır). Karar
/// kilidi paylaşımlıdır, iki yazarı sıralamaz: tahsis "Evet"in ödeme öncesi okumasıyla karar verseydi, o okumayla adımın yüklenmesi
/// arasında commit eden başka birimin geri alınması kaçar, adım yeni jetonla yüklendiği için kayıt geçer, koşucu ödenmemiş birimin
/// siparişlerini bağlardı (yeniden soran yol kalmazdı). Bekleyen bağ sorgusu da düz okumadan ÖNCE yapılır (kontrolcü kararı 6; E
/// incelemesi); bu aralığı jeton korumaz: kardeşin commit'i izlenen adımın jetonuna dokunmaz. Canlı bir ödemede kardeş satırı yalnız
/// bağsızdan bağlıya gider (bağın çözülmesi ödemenin geri alınmasıdır, izlenen adımın jetonunu da artırır): sorgudan sonra bağlanan
/// kardeş düz okumada bağlı, öngörülü okumada yer tutucuyla aynı onay fiyatıyla görünür (iki okuma aynı), düz okumadan sonra bağlanan
/// Belirsiz'e düşer (koşucu erteler, öbür yollar yazmaz). Sorgu düz okumadan sonra olsaydı arada commit eden kardeş düz okumada bağsız,
/// sorguda bağlı görünür, bekleyen bağ yok sayılır, karar bayat düz okumadan verilirdi (indirim yönünde saklı karar uygulanır, ücretsiz
/// istek yönünde soru kalkardı). Yeniden sormada ödeme kümesi kişi okumasından çıktığı için sorgu ödeme kümesinden bağımsızdır: lisansın
/// <c>Waiting</c>/<c>NeedsDecision</c> adımlarından tek sorgu olarak kişi okumalarından önce koşar (<see cref="PendingByPaymentAsync"/>;
/// kontrolcü kararı 9), sonucu ödeme başına seçilir. Ön sorguda satırı olmayan ödemenin bekleyen bağı yoktur, çünkü bağlı adım
/// <c>Waiting</c>'e dönmez (Karar 13) ve sonradan doğan adımın onay fiyatı bugünkü fiyattır. Sıra burada da kararı kardeş adımların
/// bağlanma sırasına göre bağımsız kılar: ön sorgudan önce bağlanan kardeş düz okumada gerçek bağla, ön sorgu ile düz okuma arasında
/// bağlanan düz okumada gerçek bağla ve öngörülü okumada yer tutucuyla aynı onay fiyatıyla, düz okumadan sonra bağlanan öngörülü okumada
/// görünür (iki okumadan birinde büyüyen sorar). Sormama kararında yazım olmadığı için onu jeton değil sıra korur; sorulan adımın jetonu
/// bayatsa kayıt düşer, geri alma baştan koşar. <i>Kalıntılar</i> (kontrolcü kararı 6'nın iki okuma modelinin; kalkma yollarında da
/// aynı, kod değişmez): (1) ön sorgudan sonra düşen bekleyen satır ("Elle gir" başka dosyaya bağlar, iptal) öngörülü okumada bağlı
/// sayılır; ücret eşiği yüzünden kalan tekdüze değildir, satırların bir kısmı bağlı, bir kısmı düşmüş ara durum iki uçtan büyük olabilir:
/// soru kaçabilir; (2) ön sorgu ile düz okuma arasında bağlanabilir hâle gelen satır (iptalin geri alınması, "Elle gir" bağının
/// çözülmesi, birleşme) bekleyen sayılmamıştır, kardeş onu düz okumadan sonra bağlarsa onay fiyatını iki okuma da görmeyebilir; (3)
/// bağlı adımın bağsız satırı seçimsiz <c>decide</c> ile sonradan bağlanabilir (onay fiyatı korunur), bağlı adım bekleyen sayılmaz
/// ((i)): düz okumadan sonraki bağın onay fiyatını iki okuma da görmeyebilir.</para>
///
/// <para><b>Adımın dosyası</b> işin ve koşucunun tek kuralıdır (<see cref="PaymentShipmentSteps.StepFilesAsync"/>: kendi bağları,
/// yoksa kümenin bugünkü dosyaları, yoksa satırların kayıtlı bağı; <c>ProposedShipmentId</c> asla): açık olanların en yenisi, açık yoksa
/// en yenisi. Kalan ödemesinin kendi bağı olmayan adımında bu kümenin dosyasıdır.</para>
///
/// <para><b>Olay ve kalan.</b> Hâl değişiminin olayı <c>ShipmentStepChanged</c> (<see cref="PaymentShipmentSteps.StepChangedEvent"/>:
/// koşucunun aktörü, yalnız kod), <c>cause</c> kaldırmada <see cref="SettledCause"/>, yeniden sormada <see cref="ReopenedCause"/>.
/// Kalan ayrı hesaplanmaz: okuyucunun birim satırının etkin tutarı ve parası gelmiş tahsisleri, bu yazımın tahsis farkı eklenerek
/// <see cref="PaymentExpectationMath.Remaining"/> ile (ödemesiz türler S5'te).</para>
/// </summary>
public sealed class ShortageTracker(LicenseDbContext db, PaymentExpectationReader expectations, CustomerIdResolver customerIds)
{
    /// <summary><c>ShipmentStepChanged</c>'in nedeni: kalan kapandı, <c>Shortage</c> sorusu kalktı.</summary>
    public const string SettledCause = "shortage-settled";

    /// <summary><c>ShipmentStepChanged</c>'in nedeni: geri alma kalanı büyüttü, adım <c>Shortage</c> ile yeniden soruldu.</summary>
    public const string ReopenedCause = "shortage-reopened";

    /// <summary>
    /// Tahsiste kalkma (sınıf özeti, "Kalkma"): lisansın başka ödemelerinin bekleyen <c>Shortage</c> adımlarından birimleri bu yazımın
    /// tahsis aldığı birimlerden birini içeren ve bütün birimlerinin kalanı bu yazımla 0'a ya da altına inenler kalkar. Adımlar izlenerek
    /// yüklenir (jeton bu okumadandır), izleyiciye yazılır. Kalan jetondan SONRA okunur (sınıf özeti, "Okuma sırası"): aday ödeme başına
    /// önce ödemenin bekleyen bağları, sonra adımın kişisi yeniden okunur, bu yazımın kaydedilmemiş tahsisi eklenir. Ödemenin bekleyen bağı
    /// varsa öngörülü okuma da (aynı farkla) yapılır, yalnız Kapandı'da kalkar ("Kardeş adımlar").
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="person">Ödeyen kişinin ödeme öncesi okuması (tahsis yazılmadan, adımlar yüklenmeden önce): yalnız aday ödemeleri
    /// seçer (bu yazımın tahsis aldığı bir birimi seçmiş olanlar; birim üyeliği). Kalkma kararı ona dayanmaz: kalanı bayat olabilir.</param>
    /// <param name="lines">Bu yazımın tahsis satırları (<see cref="PaymentExpectationMath.AllocateConfirm"/>,
    /// <see cref="PaymentExpectationMath.AllocateReceipt"/>).</param>
    /// <param name="payingPaymentId">Tahsisi yazan ödeme: kendi adımları taranmaz.</param>
    /// <param name="now">Yazımın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns><c>Waiting</c>'e dönen adımlar: çağıran commit'ten sonra kuyruklar.</returns>
    public async Task<IReadOnlyList<Guid>> LiftOnAllocationAsync(Guid licenseId, PersonExpectations person,
        IReadOnlyList<AllocationLine> lines, Guid payingPaymentId, DateTimeOffset now, CancellationToken ct)
    {
        if (lines.Count == 0) return [];
        var asking = await db.PaymentShipmentSteps
            .Where(s => s.LicenseId == licenseId && s.PaymentId != payingPaymentId
                        && (s.State == PaymentShipmentStepState.NeedsDecision || s.State == PaymentShipmentStepState.BoundNeedsDecision)
                        && s.Reason == PaymentShipmentStepReason.Shortage)
            .ToListAsync(ct);
        if (asking.Count == 0) return [];

        // Adaylar çağıranın okumasıyla seçilir (yalnız birim üyeliği, kalana bakılmaz): birimine dokunulmayan ödemede kişi yeniden
        // okunmaz.
        var map = await UnitMapAsync(db, customerIds, licenseId, person, ct);
        var added = AddedOf(lines, map);
        if (added.Count == 0) return [];

        var records = await RecordsOfPaymentsAsync(licenseId, asking.Select(s => s.PaymentId).Distinct().ToList(), ct);
        var waiting = new List<Guid>();
        foreach (var payment in asking.GroupBy(s => s.PaymentId))
        {
            if (!UnitsOf(person, map, records[payment.Key]).Units.Any(u => added.ContainsKey(u.Key))) continue;

            // Karar jetondan sonraki okumayla (Okuma sırası): ödeme öncesi okuma adımdan önceydi; aradaki geri alma başka birimin kalanını
            // büyütüp adımın jetonunu artırdıysa adım yeni jetonla yüklendi, bayat kalanla verilen karar kayıtta düşmezdi. Bekleyen bağlar
            // düz okumadan ÖNCE (Okuma sırası): arada bağlanan kardeş düz okumada bağsız, sorguda bağlı görünüp yok sayılmasın.
            var steps = payment.ToList();
            if (await RootOfAsync(steps[0], ct) is not { } root) continue;
            var pending = await PendingAsync(licenseId, payment.Key, tracked: null, ct);
            var fresh = await ReadingAsync(steps[0], root, overlay: null, records[payment.Key], now, ct);
            var delta = AddedOf(lines, fresh.Map);
            if (!fresh.Units.Units.Any(u => delta.ContainsKey(u.Key))) continue;
            // Yalnız Kapandı'da kalkar (sınıf özeti, "Kardeş adımlar"): bu yazımın farkı iki okumaya da eklenir.
            if ((await JudgeAsync(steps[0], fresh, pending, delta, now, ct)).Outcome != ShortageLift.Lifted) continue;
            await LiftAsync(steps, fresh.Person, fresh.Units, now, ct);
            waiting.AddRange(steps.Where(s => s.State == PaymentShipmentStepState.Waiting).Select(s => s.Id));
        }

        return waiting;
    }

    /// <summary>
    /// Geri almada yeniden sorma (sınıf özeti, "Yeniden sorma"): geri alınan tahsislerin birimlerinden kalanı 0'ın üstüne çıkanları seçmiş
    /// başka ödemelerin canlı adımları <c>Shortage</c> ile sorulur; kalan düz okumada büyümediyse ödemenin öngörülü okumasına da bakılır
    /// (sınıf özeti, "Kardeş adımlar"; düz okuma kişi başına, ödeme kümesi bulunmadan önce yapılır; bekleyen bağlar kişi okumalarından
    /// ÖNCE lisans genelinden okunur, ödeme başına seçilir: <see cref="PendingByPaymentAsync"/>, "Okuma sırası"). Adımlar izlenerek
    /// yüklenir, izleyiciye yazılır.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="reversed">Geri alınan tahsisler: izlenmiş, <c>ReversedAt</c>'leri yazılmış, kaydedilmemiş (okuyucu "önce"yi
    /// görür).</param>
    /// <param name="revertedPaymentId">Geri alınan onayın ya da tahsisin ödemesi: kendi adımları sorulmaz.</param>
    /// <param name="now">Geri almanın anı.</param>
    /// <param name="ct">İptal.</param>
    public async Task ReaskOnReversalAsync(Guid licenseId, IReadOnlyList<PaymentExpectationAllocation> reversed,
        Guid revertedPaymentId, DateTimeOffset now, CancellationToken ct)
    {
        var paid = reversed.Where(a => a.Kind is PaymentAllocationKind.Payment or PaymentAllocationKind.OffBank).ToList();
        if (paid.Count == 0) return;

        // Bekleyen bağlar bütün kişi okumalarından ÖNCE, lisans genelinden (sınıf özeti, "Okuma sırası"; kontrolcü kararı 9): ödeme kümesi
        // kişi okumasından çıkar, ön okuma ondan bağımsızdır, sonucu ödeme başına seçilir. Düz okumadan sonra okunsaydı arada bağlanan
        // kardeş düz okumada bağsız, sorguda bağlı görünür, yok sayılırdı: ücretsiz istek yönünde soru kaçardı.
        var pending = await PendingByPaymentAsync(licenseId, ct);
        foreach (var (root, person) in await PersonsOfRecordsAsync(licenseId, paid.Select(a => a.ExpectationId).Distinct().ToList(), now,
                     ct))
        {
            var map = await UnitMapAsync(db, customerIds, licenseId, person, ct);
            var removed = paid
                .Where(a => map.ContainsKey(a.ExpectationId))
                .GroupBy(a => map[a.ExpectationId], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => -g.Sum(a => a.Amount), StringComparer.Ordinal);
            if (removed.Count == 0) continue;

            var unitRecords = map.Where(kv => removed.ContainsKey(kv.Value)).Select(kv => kv.Key).ToList();
            var paymentIds = await db.PaymentShipmentStepOrders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && o.RecordId != null && unitRecords.Contains(o.RecordId.Value)
                            && o.Step.PaymentId != revertedPaymentId
                            && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
                .Select(o => o.Step.PaymentId)
                .Distinct()
                .ToListAsync(ct);
            if (paymentIds.Count == 0) continue;

            var records = await RecordsOfPaymentsAsync(licenseId, paymentIds, ct);
            var steps = await db.PaymentShipmentSteps
                .Where(s => s.LicenseId == licenseId && paymentIds.Contains(s.PaymentId)
                            && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
                .ToListAsync(ct);
            foreach (var payment in steps.GroupBy(s => s.PaymentId))
            {
                // İki okumadan birinde büyüyen birim sorar (sınıf özeti, "Kardeş adımlar"): öngörülü okuma yalnız düz okuma sormuyorsa ve
                // ödemenin ön okumada bekleyen bağı varsa (yoksa ek okuma yok).
                var plain = new Reading(root, person, map, records[payment.Key], UnitsOf(person, map, records[payment.Key]));
                var bindings = pending.GetValueOrDefault(payment.Key) ?? PendingBindings.None;
                if (!Grows(plain, removed)
                    && !(bindings.Overlay is { } overlay && Grows(await ForwardAsync(plain, licenseId, overlay, now, ct), removed)))
                    continue;
                foreach (var step in payment) await ReaskAsync(step, now, ct);
            }
        }
    }

    /// <summary>
    /// Adımın kalanını yeniden okur (sınıf özeti; <c>decide</c> ve koşucunun saklı karar uygulaması; 5 dakikalık iş ödeme başına
    /// <see cref="LiftSettledAsync"/> ile). Bekleyen <c>Shortage</c> adımında kalan kapandıysa adım kalkar ("Kalkma"; olay yazılır).
    /// <c>Waiting</c> adımda yalnız <c>Shortage</c>'a verilmiş saklı kararı boşaltır, hâli koşucu kurar ("Saklı karar da düşer"). Öbür
    /// adımlarda hiçbir şey yapmaz. Okuma her çağrıda adımın bellekteki satırlarını bindirir (<see cref="OverlayOfAsync"/>; kontrolcü
    /// kararı 4): koşucunun denemesi satırları bu okumadan önce bellekte bağlar, kaydetmez (Karar 17 a); kaydedilmemiş değişiklik yoksa
    /// okuma veritabanınınkiyle aynıdır. Ödemenin bekleyen bağları düz okumadan önce okunur ("Okuma sırası"); varsa öngörülü okuma da
    /// yapılır; yalnız Kapandı'da yazar, Belirsiz'de hiçbir şey yazmaz ("Kardeş adımlar"; kontrolcü kararı 6). İzlenen adıma yazar.
    /// </summary>
    /// <param name="tracked">İzlenen adım.</param>
    /// <param name="now">Okumanın ve yazımın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns><see cref="ShortageLift.Lifted"/>: kalan kapandı, adım kalktı ya da saklı kararı düştü;
    /// <see cref="ShortageLift.Undetermined"/>: sonuç kardeş adımların bağlanmasına bağlı (bekleyen bağların sayılarıyla);
    /// <see cref="ShortageLift.NotSettled"/>: kalan kapanmadı ya da adım bu yolun değil.</returns>
    public async Task<ShortageLiftResult> LiftIfSettledAsync(PaymentShipmentStep tracked, DateTimeOffset now, CancellationToken ct)
    {
        if (tracked.State != PaymentShipmentStepState.Waiting)
            return IsAskingShortage(tracked)
                ? (await LiftSettledCoreAsync([tracked], tracked, now, ct)).Result
                : new(ShortageLift.NotSettled);
        if (tracked.Decision is null || !await DecidedForShortageAsync(tracked, ct)) return new(ShortageLift.NotSettled);

        // Bindirme (satırları yükler; bekleyen bağ sorgusu izlenen adımın satırlarını bellekten okur), sonra bekleyen bağlar düz
        // okumadan ÖNCE (sınıf özeti, "Okuma sırası").
        var overlay = await OverlayOfAsync(tracked, ct);
        if (await RootOfAsync(tracked, ct) is not { } root) return new(ShortageLift.NotSettled);
        var pending = await PendingAsync(tracked.LicenseId, tracked.PaymentId, tracked, ct);
        var plain = await ReadingAsync(tracked, root, overlay, records: null, now, ct);
        var result = await JudgeAsync(tracked, plain, pending, delta: null, now, ct);
        if (result.Outcome == ShortageLift.Lifted) tracked.Decision = null;
        return result;
    }

    /// <summary>
    /// Bir ödemenin bekleyen <c>Shortage</c> adımlarını kaldırmayı dener (sınıf özeti, "Kalkma"; 5 dakikalık iş): ödemenin bekleyen
    /// bağları, sonra okuyucu ilk adımın kişisi için okunur ("Okuma sırası"; bekleyen bağ varsa öngörülü okuma da), ödemenin birimlerinin
    /// hepsinin kalanı Kapandı ise hepsi kalkar ("Kardeş adımlar"). Bekleyen <c>Shortage</c> olmayan adım atlanır. İzlenen adımlara
    /// yazar.
    /// </summary>
    /// <param name="tracked">İzlenen adımlar, hepsi aynı ödemenin.</param>
    /// <param name="now">Okumanın ve yazımın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Kalkan adımlar.</returns>
    /// <exception cref="ArgumentException">Adımlar farklı ödemelerin.</exception>
    public async Task<IReadOnlyList<Guid>> LiftSettledAsync(IReadOnlyList<PaymentShipmentStep> tracked, DateTimeOffset now,
        CancellationToken ct) =>
        (await LiftSettledCoreAsync(tracked, overlaid: null, now, ct)).Lifted;

    /// <summary><see cref="LiftSettledAsync"/>'in gövdesi; düz okuma verilen adımın bindirmesiyle (<see cref="LiftIfSettledAsync"/>'in
    /// izlenen adımı; 5 dakikalık işte boş: orada kaydedilmemiş bağ yok), bekleyen bağlar ondan ÖNCE ("Okuma sırası"). Yalnız Kapandı'da
    /// kaldırır.</summary>
    private async Task<(IReadOnlyList<Guid> Lifted, ShortageLiftResult Result)> LiftSettledCoreAsync(
        IReadOnlyList<PaymentShipmentStep> tracked, PaymentShipmentStep? overlaid, DateTimeOffset now, CancellationToken ct)
    {
        var asking = tracked.Where(IsAskingShortage).ToList();
        if (asking.Count == 0) return ([], new(ShortageLift.NotSettled));
        var first = asking[0];
        if (asking.Any(s => s.LicenseId != first.LicenseId || s.PaymentId != first.PaymentId))
            throw new ArgumentException("Kaldırılacak adımlar tek ödemenin olmalı.", nameof(tracked));

        var overlay = overlaid is null ? null : await OverlayOfAsync(overlaid, ct);
        if (await RootOfAsync(first, ct) is not { } root) return ([], new(ShortageLift.NotSettled));
        var pending = await PendingAsync(first.LicenseId, first.PaymentId, overlaid, ct);
        var plain = await ReadingAsync(first, root, overlay, records: null, now, ct);
        var result = await JudgeAsync(first, plain, pending, delta: null, now, ct);
        if (result.Outcome != ShortageLift.Lifted) return ([], result);

        await LiftAsync(asking, plain.Person, plain.Units, now, ct);
        return (asking.Select(s => s.Id).ToList(), result);
    }

    /// <summary>
    /// Kalkan <c>Shortage</c>'tan sonra alıcı-öder sorusu tutuyor mu (sınıf özeti, "Kalkma"; koşucu saklı kararı düşürdükten sonra
    /// "kalkınca" dalında sorar): adımın kişisi ve ödemenin birimleriyle, lisansın bugünkü ayarıyla. Kişi yoksa hayır. Dosyaya bakmaz:
    /// bağlı adımda sorunun yalnız açık dosyada sorulması çağıranındır (koşucunun verdiği dosya açıktır). Okuma
    /// <see cref="LiftIfSettledAsync"/> gibi adımın bellekteki satırlarını bindirir (kontrolcü kararı 4): sonuç bağa bağlıdır, çünkü
    /// istekte ücret istenmemiş kayıtta ücret etkin tutarın sayılan toplamından doğar (Karar 6: doğup ödenen ücret "istenip ödenmiş"
    /// sayılır) ve denemenin bellekte bağladığı satırın onay fiyatı o toplamı eşiğin altına indirebilir. Düz okumadır: "kalkınca" dalına
    /// yalnız Kapandı'dan girilir, Kapandı'da cevap iki okumada aynıdır (sınıf özeti, "Kardeş adımlar"). Yazmaz.
    /// </summary>
    /// <param name="step">İzlenen adım.</param>
    /// <param name="now">Okumanın anı.</param>
    /// <param name="ct">İptal.</param>
    public async Task<bool> AsksRecipientPaysAsync(PaymentShipmentStep step, DateTimeOffset now, CancellationToken ct)
    {
        var overlay = await OverlayOfAsync(step, ct);
        if (await RootOfAsync(step, ct) is not { } root) return false;
        var reading = await ReadingAsync(step, root, overlay, records: null, now, ct);
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, step.LicenseId, ct);
        return await RecipientPaysAsync(step.LicenseId, reading, settings, ct);
    }

    /// <summary>Kalkan adımların yeni hâli (sınıf özeti, "Kalkma"): alıcı-öder sorusu (bağlı adımda yalnız dosyası açıkken), yoksa
    /// bağlı adımda (d), bağsız adımda <c>Waiting</c>; hâl anı, jeton + 1, olay.</summary>
    private async Task LiftAsync(IReadOnlyList<PaymentShipmentStep> steps, PersonExpectations person, PaymentUnits units,
        DateTimeOffset now, CancellationToken ct)
    {
        var licenseId = steps[0].LicenseId;
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, licenseId, ct);
        var recipientPays = await PaymentShipmentSteps.RecipientPaysQuestionAsync(db, licenseId, person, units.Units, settings, ct);
        foreach (var step in steps)
        {
            var (fromState, fromReason) = (step.State, step.Reason);
            var bound = step.State == PaymentShipmentStepState.BoundNeedsDecision;
            // Bağlı adımın sorusu dosyasınındır: kapanmış (alıcı ödemeli ya da kargolanmış) dosyaya karar uygulanamaz; alıcı-öder de
            // (d) gibi yalnız açık dosyada sorulur.
            var file = bound ? await StepFileAsync(step, ct) : null;
            var fileOpen = file is not null && IsOpen(file);
            if (recipientPays && (!bound || fileOpen))
            {
                step.State = bound ? PaymentShipmentStepState.BoundNeedsDecision : PaymentShipmentStepState.NeedsDecision;
                step.Reason = PaymentShipmentStepReason.RecipientPays;
                step.NextAttemptAt = null;
            }
            else if (bound)
            {
                var asks = PaymentShipmentStepRules.AsksThreshold(step.Decision, fileOpen, await PoolAsync(step, file, ct), settings);
                step.State = asks ? PaymentShipmentStepState.BoundNeedsDecision : PaymentShipmentStepState.Bound;
                step.Reason = asks ? PaymentShipmentStepReason.Threshold : null;
                step.NextAttemptAt = null;
            }
            else
            {
                step.State = PaymentShipmentStepState.Waiting;
                step.Reason = null;
                step.NextAttemptAt = now;
                step.Attempts = 0;
            }

            step.StateChangedAt = now;
            step.Version++;
            db.BankDecisionEvents.Add(PaymentShipmentSteps.StepChangedEvent(step, fromState, fromReason, SettledCause, now));
        }
    }

    /// <summary>Bir adımın yeniden sorulması (sınıf özeti, "Yeniden sorma"): korunan sipariş soruları ve kargolanmış dosya atlanır;
    /// jeton koşulsuz + 1, hâl ya da neden değiştiyse hâl anı ve olay.</summary>
    private async Task ReaskAsync(PaymentShipmentStep step, DateTimeOffset now, CancellationToken ct)
    {
        if (step.State is PaymentShipmentStepState.NeedsDecision or PaymentShipmentStepState.BoundNeedsDecision
            && step.Reason is PaymentShipmentStepReason.OrderSetUnknown or PaymentShipmentStepReason.OrdersChanged
                or PaymentShipmentStepReason.NothingToBind)
            return;
        if (await StepFileAsync(step, ct) is { Status: ShipmentStatus.Shipped }) return;

        var (fromState, fromReason) = (step.State, step.Reason);
        var bound = step.State is PaymentShipmentStepState.Bound or PaymentShipmentStepState.BoundNeedsDecision;
        step.State = bound ? PaymentShipmentStepState.BoundNeedsDecision : PaymentShipmentStepState.NeedsDecision;
        step.Reason = PaymentShipmentStepReason.Shortage;
        step.NextAttemptAt = null;
        if (!bound)
        {
            step.Decision = null;
            step.Attempts = 0;
        }

        step.Version++;
        if (step.State == fromState && step.Reason == fromReason) return;
        step.StateChangedAt = now;
        db.BankDecisionEvents.Add(PaymentShipmentSteps.StepChangedEvent(step, fromState, fromReason, ReopenedCause, now));
    }

    /// <summary>Adımın kişisinin asıl kaydı (sınıf özeti, "Kişi ve birimler"): müşteri satırının asıl kaydı; GUID'siz yerel müşteride
    /// boş (kişi yok, kalan bilinmez: okuma da bekleyen bağ sorgusu da yapılmaz).</summary>
    private async Task<Guid?> RootOfAsync(PaymentShipmentStep step, CancellationToken ct)
    {
        var canonical = (await customerIds.CanonicalHexOfAsync(step.LicenseId, [step.CustomerKey], ct))[step.CustomerKey];
        return PaymentPersonKey.TryParseGuid(canonical, out var root) ? root : null;
    }

    /// <summary>Adımın kişisinin düz okuması ve ödemenin birimleri (sınıf özeti, "Kişi ve birimler"): asıl kaydın
    /// (<see cref="RootOfAsync"/>) kişisi, bindirme verilirse okuyucuya geçer (<see cref="OverlayOfAsync"/>); kayıtların birim
    /// haritası; ödemenin kayıtları (verilmezse okunur) ve birimleri.</summary>
    private async Task<Reading> ReadingAsync(PaymentShipmentStep step, Guid root, ExpectationStepOverlay? overlay,
        IReadOnlyList<Guid>? records, DateTimeOffset now, CancellationToken ct)
    {
        var person = await expectations.ReadAsync(step.LicenseId, root, 0m, now, ct, overlay);
        var map = await UnitMapAsync(db, customerIds, step.LicenseId, person, ct);
        records ??= (await RecordsOfPaymentsAsync(step.LicenseId, [step.PaymentId], ct))[step.PaymentId];
        return new Reading(root, person, map, records, UnitsOf(person, map, records));
    }

    /// <summary>
    /// Kalkma kararı (sınıf özeti, "Kardeş adımlar"): düz okuma ve ondan ÖNCE okunmuş bekleyen bağlar verilir (sınıf özeti, "Okuma
    /// sırası"); ödemenin bekleyen bağı yoksa karar yalnız düz okumadan verilir (bugünkü yol: okuyucu bir kez okunur; ek sorgular
    /// <see cref="PendingAsync"/>'inkilerdir), varsa öngörülü okuma da yapılır. Kapandı: iki okumada da kalkma ölçütü tutar ve
    /// kalkınca alıcı-öder sorusunun cevabı (lisansın bugünkü ayarıyla) iki okumada aynı; Açık: ikisinde de tutmaz; Belirsiz: ayrışır.
    /// Yazmaz.
    /// </summary>
    /// <param name="first">Ödemenin adımı (lisansı).</param>
    /// <param name="plain">Düz okuma (izlenen adımın bindirmesiyle).</param>
    /// <param name="pending">Ödemenin bekleyen bağları (<see cref="PendingAsync"/>), düz okumadan önce okunmuş.</param>
    /// <param name="delta">Bu yazımın tahsis farkı, birim başına (tahsiste); iki okumaya da eklenir.</param>
    /// <param name="now">Okumanın anı.</param>
    /// <param name="ct">İptal.</param>
    private async Task<ShortageLiftResult> JudgeAsync(PaymentShipmentStep first, Reading plain, PendingBindings pending,
        IReadOnlyDictionary<string, decimal>? delta, DateTimeOffset now, CancellationToken ct)
    {
        var settled = Settled(plain.Person, plain.Units, delta);
        if (pending.Overlay is null) return new(settled ? ShortageLift.Lifted : ShortageLift.NotSettled);

        var forward = await ForwardAsync(plain, first.LicenseId, pending.Overlay, now, ct);
        ShortageLift outcome;
        if (Settled(forward.Person, forward.Units, delta) != settled) outcome = ShortageLift.Undetermined;
        else if (!settled) outcome = ShortageLift.NotSettled;
        else
        {
            var settings = await LicenseShippingSettingsStore.ReadAsync(db, first.LicenseId, ct);
            outcome = await RecipientPaysAsync(first.LicenseId, plain, settings, ct)
                      == await RecipientPaysAsync(first.LicenseId, forward, settings, ct)
                ? ShortageLift.Lifted
                : ShortageLift.Undetermined;
        }

        return new(outcome, pending.Steps, pending.Rows);
    }

    /// <summary>Öngörülü okuma (sınıf özeti, "Kardeş adımlar"): düz okumanın kişisi verilen bindirmeyle yeniden okunur. Birim haritası ve
    /// ödemenin kayıtları düz okumanınkidir: iki okuma yalnız adım satırlarında ayrışır, okunan kayıtlar, kapsamlar ve birim anahtarları
    /// adım satırına bakmaz; birimler (kalanlarıyla) bu okumadan.</summary>
    private async Task<Reading> ForwardAsync(Reading plain, Guid licenseId, ExpectationStepOverlay overlay, DateTimeOffset now,
        CancellationToken ct)
    {
        var person = await expectations.ReadAsync(licenseId, plain.Root, 0m, now, ct, overlay);
        return plain with { Person = person, Units = UnitsOf(person, plain.Map, plain.Records) };
    }

    /// <summary>
    /// Ödemenin bekleyen bağları ve öngörülü okumanın bindirmesi (sınıf özeti, "Kardeş adımlar"). Aday: ödemenin hâli <c>Waiting</c> ya
    /// da seçimsiz <c>NeedsDecision</c> olan bir adımının <c>Excluded</c> olmayan, bağ alanları boş satırı. Siparişi süzgeçten
    /// (<see cref="PendingRowsAsync"/>: <see cref="ShippingOrderFilter.Classify"/>, koşucunun satır sınıfıyla aynı girdiler) o adımın
    /// müşteri satırı için <see cref="ShippingOrderVerdict.Bindable"/> ya da <see cref="ShippingOrderVerdict.Live"/> gelen aday bekleyen
    /// bağdır. İzlenen adımın satırları bellekten (çağıran önce yükler: <see cref="OverlayOfAsync"/>), öbürlerininki tek sorguyla
    /// izlemesiz veritabanından; aday yoksa başka sorgu yok, varsa süzgecin girdileri (sipariş, yayın, asıl kayıt) okunur. Bindirme
    /// (<see cref="BindingsOf"/>) izlenen adımı (varsa) ve bekleyen bağı olan adımları bütün satırlarıyla taşır; bekleyen satır yer tutucu
    /// bağla bağlı ve canlı. Kalkma yolları onu düz okumadan önce çağırır (sınıf özeti, "Okuma sırası"); yeniden sorma onun lisans geneli
    /// eşini (<see cref="PendingByPaymentAsync"/>) kişi okumalarından önce çağırır.
    /// </summary>
    private async Task<PendingBindings> PendingAsync(Guid licenseId, Guid paymentId, PaymentShipmentStep? tracked, CancellationToken ct)
    {
        var trackedId = tracked?.Id ?? Guid.Empty;
        var rows = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && o.Step.PaymentId == paymentId && o.StepId != trackedId
                        && (o.Step.State == PaymentShipmentStepState.Waiting || o.Step.State == PaymentShipmentStepState.NeedsDecision))
            .Select(o => new SiblingRow(o.StepId, o.Step.State, o.Step.Reason, o.Step.CustomerKey, o.OrderId, o.RecordId,
                o.PriceAtApproval, o.Excluded, o.BoundShipmentId, o.BoundSetAt))
            .ToListAsync(ct);
        if (tracked is not null)
            rows.AddRange(tracked.Orders.Select(o => new SiblingRow(tracked.Id, tracked.State, tracked.Reason, tracked.CustomerKey,
                o.OrderId, o.RecordId, o.PriceAtApproval, o.Excluded, o.BoundShipmentId, o.BoundSetAt)));

        return BindingsOf(rows, await PendingRowsAsync(licenseId, rows.Where(r => r.Candidate).ToList(), ct), tracked);
    }

    /// <summary>
    /// Yeniden sormanın ön okuması (sınıf özeti, "Okuma sırası"; kontrolcü kararı 9): lisansın bekleyen bağları, ödeme başına. Lisansın
    /// <c>Waiting</c>/<c>NeedsDecision</c> adımlarının satırları ödemeleriyle tek izlemesiz deyimle okunur; tanım
    /// <see cref="PendingAsync"/>'inkidir (kontrolcü kararı 6: aynı lisans ve ödeme; adım <c>Waiting</c> ya da seçimsiz
    /// <c>NeedsDecision</c>; satır <c>Excluded</c> değil, bağ alanları boş; süzgeçte bağlanabilir ya da devirde). Süzgeç bütün adaylar için
    /// bir kez koşar (<see cref="PendingRowsAsync"/>), bindirme ödeme başına yalnız o ödemenin adımlarından kurulur
    /// (<see cref="BindingsOf"/>; izlenen adım yok). Neden lisans geneli: yeniden sormada ödeme kümesi kişi okumasından (birim haritası,
    /// okuyucunun tahsis görüntüsü) çıkar; ödeme başına sorgu ancak kişi okumasından sonra koşabilirdi, arada bağlanan kardeşi düz okumada
    /// bağsız, sorguda bağlı görüp yok sayardı. Ön okumada satırı olmayan ödeme bekleyensizdir: o anda <c>Waiting</c> ya da seçimsiz
    /// <c>NeedsDecision</c> adımı yoktu; bağlı adım bu hâllere dönmez (Karar 13, 19; <c>NeedsDecision(NothingToBind)</c>'e geçiş seçimli
    /// nedendir); sonradan doğan adımın (yeni "Evet", seçimli <c>decide</c>) onay fiyatı doğduğu anın fiyatıdır, bağlanması etkin tutarı
    /// değiştirmez. Kalkma yolları da örtük olarak aynı özelliğe dayanır. Bekleyen bağ yoksa sonuç boştur. Hacim lisansın açık
    /// <c>Waiting</c>/<c>NeedsDecision</c> adımlarıyla sınırlıdır (canlı yayında <c>SessionLive</c> adımlarıyla onlarca ile yüzlerce
    /// satır); yalnız iki insan eyleminde (tek tahsisin ve onayın geri alınması), geri alma başına bir kez koşar.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, PendingBindings>> PendingByPaymentAsync(Guid licenseId, CancellationToken ct)
    {
        // Satır deyimi liste parametresi taşımaz (lisans ve hâl): lisansın açık adımları ne kadar çok olursa olsun SQL Server'ın 2100
        // parametre sınırına çarpmaz; süzgecin girdileri parçalı okunur (PendingRowsAsync). Adayla sınırlanmaz: bindirme bekleyen adımın
        // bütün satırlarını taşır (bağlı ve Excluded satırlar dahil), çünkü okuyucuda adımın veritabanındaki satırlarının tamamının
        // yerine geçer; düşen satırın onay fiyatı öngörülü okumada kaybolurdu.
        var rows = (await db.PaymentShipmentStepOrders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId
                            && (o.Step.State == PaymentShipmentStepState.Waiting || o.Step.State == PaymentShipmentStepState.NeedsDecision))
                .Select(o => new
                {
                    o.Step.PaymentId,
                    Row = new SiblingRow(o.StepId, o.Step.State, o.Step.Reason, o.Step.CustomerKey, o.OrderId, o.RecordId,
                        o.PriceAtApproval, o.Excluded, o.BoundShipmentId, o.BoundSetAt),
                })
                .ToListAsync(ct))
            .ToLookup(r => r.PaymentId, r => r.Row);
        var pending = await PendingRowsAsync(licenseId, rows.SelectMany(g => g).Where(r => r.Candidate).ToList(), ct);
        if (pending.Count == 0) return new Dictionary<Guid, PendingBindings>();

        return rows
            .Select(g => (Payment: g.Key, Bindings: BindingsOf(g.ToList(), pending, tracked: null)))
            .Where(x => x.Bindings.Overlay is not null)
            .ToDictionary(x => x.Payment, x => x.Bindings);
    }

    /// <summary>
    /// Bekleyen satırlar (sınıf özeti, "Kardeş adımlar"; <see cref="PendingAsync"/> ve <see cref="PendingByPaymentAsync"/>'in ortak
    /// süzgeci): adaylardan siparişi süzgeçten (<see cref="ShippingOrderFilter.Classify"/>; koşucunun satır sınıfıyla aynı girdiler,
    /// <see cref="ShippingOrderInputs"/>) kendi adımının müşteri satırı için <see cref="ShippingOrderVerdict.Bindable"/> ya da
    /// <see cref="ShippingOrderVerdict.Live"/> gelenler. Aday yoksa sorgu yok; varsa süzgecin girdileri (sipariş, yayın, asıl kayıt)
    /// izlemesiz okunur.
    /// </summary>
    private async Task<IReadOnlySet<SiblingRow>> PendingRowsAsync(Guid licenseId, IReadOnlyList<SiblingRow> candidates,
        CancellationToken ct)
    {
        if (candidates.Count == 0) return new HashSet<SiblingRow>();

        // Süzgecin girdileri koşucununkiyle aynı: sipariş izlemesiz, yayınlar lisanstan, siparişin müşterisi ve adımın müşteri satırı
        // asıl kayda tek çözümle; beklenen küme adımın müşteri satırının asıl kaydı, adım anahtarı biçiminde. Listeler
        // ShippingStepCandidates.LoadChunk'lık parçalarla okunur (SQL Server'ın 2100 parametre sınırı): yeniden sormanın lisans geneli ön
        // okumasında aday sayısı sınırsızdır; CustomerIdResolver parçalamaz, burada parçalanır. Satır deyimine JOIN yerine parça seçildi:
        // kalkma yollarının tek ödemelik listesi tek parçadır, deyimleri ve sıraları değişmez, sipariş varlığı süzgece olduğu gibi gider.
        // Satır ile sipariş deyimleri arasında bağlanan kardeş süzgeçte başka bağ görünür; ikisi de düz okumadan önce olduğu için düz okuma
        // onu gerçek bağla okur (zararsız).
        var orders = new Dictionary<Guid, Order>();
        foreach (var orderIds in candidates.Select(r => r.OrderId).Distinct().Chunk(ShippingStepCandidates.LoadChunk))
            foreach (var order in await db.Orders.AsNoTracking()
                         .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id))
                         .ToListAsync(ct))
                orders[order.Id] = order;
        var sessions = new Dictionary<Guid, StreamSession>();
        foreach (var chunk in orders.Values.Where(o => o.SessionId is not null).DistinctBy(o => o.SessionId)
                     .Chunk(ShippingStepCandidates.LoadChunk))
            foreach (var (id, session) in await ShippingOrderInputs.SessionsAsync(db, licenseId, chunk, ct))
                sessions[id] = session;
        var canonical = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in orders.Values.Select(o => o.CustomerId).Concat(candidates.Select(r => r.CustomerKey)).Distinct()
                     .Chunk(ShippingStepCandidates.LoadChunk))
            foreach (var (hex, root) in await customerIds.CanonicalHexOfAsync(licenseId, chunk, ct))
                canonical[hex] = root;
        return candidates
            .Where(r =>
            {
                var order = orders.GetValueOrDefault(r.OrderId);
                var session = order?.SessionId is { } sessionId ? sessions.GetValueOrDefault(sessionId) : null;
                var customers = new HashSet<string>(StringComparer.Ordinal) { ShippingOrderInputs.KeyOf(canonical[r.CustomerKey]) };
                return ShippingOrderFilter.Classify(order, session, order is null ? null : canonical.GetValueOrDefault(order.CustomerId),
                    customers) is ShippingOrderVerdict.Bindable or ShippingOrderVerdict.Live;
            })
            .ToHashSet();
    }

    /// <summary>Bir adım kümesinin bekleyen bağları ve öngörülü okumanın bindirmesi (sınıf özeti, "Kardeş adımlar"; <see cref="PendingAsync"/>
    /// ve <see cref="PendingByPaymentAsync"/>'in ortağı): verilen satırlardan bekleyen olanların adımları ve izlenen adım (varsa) verilen
    /// bütün satırlarıyla bindirilir; bekleyen satır yer tutucu bağla bağlı ve canlı, öbürü olduğu gibi. Bekleyen satır yoksa boş.</summary>
    private static PendingBindings BindingsOf(IReadOnlyList<SiblingRow> rows, IReadOnlySet<SiblingRow> pending,
        PaymentShipmentStep? tracked)
    {
        var own = rows.Where(pending.Contains).ToList();
        if (own.Count == 0) return PendingBindings.None;

        var pendingSteps = own.Select(r => r.StepId).ToHashSet();
        var overlaid = pendingSteps.ToHashSet();
        if (tracked is not null) overlaid.Add(tracked.Id);
        return new PendingBindings(
            new ExpectationStepOverlay(overlaid.ToList(),
                rows.Where(r => overlaid.Contains(r.StepId)).Select(r => r.ToOverlay(pending.Contains(r))).ToList()),
            pendingSteps.Count, own.Count);
    }

    /// <summary>Kalkınca alıcı-öder sorusu tutuyor mu (sınıf özeti, "Kalkma"): okumanın kişisi ve birimleriyle, verilen ayarla
    /// (<see cref="PaymentShipmentSteps.RecipientPaysQuestionAsync"/>).</summary>
    private Task<bool> RecipientPaysAsync(Guid licenseId, Reading reading, LicenseShippingSettingsStore.Snapshot settings,
        CancellationToken ct) =>
        PaymentShipmentSteps.RecipientPaysQuestionAsync(db, licenseId, reading.Person, reading.Units.Units, settings, ct);

    /// <summary>Yeniden sorma ölçütü (sınıf özeti, "Yeniden sorma"): okumanın birimlerinden geri alınanın farkıyla kalanı 0'ın üstüne
    /// çıkan var.</summary>
    private static bool Grows(Reading reading, IReadOnlyDictionary<string, decimal> removed) =>
        reading.Units.Units.Any(u => removed.TryGetValue(u.Key, out var delta) && RemainingAfter(reading.Person, u, delta) is > 0m);

    /// <summary>
    /// İzlenen adımın bindirmesi (sınıf özeti, "Saklı karar da düşer"; kontrolcü kararı 4): bellekteki bütün satırları bugünkü
    /// hâlleriyle (sipariş, kayıt, onay fiyatı, bağ), canlılık adımın bugünkü hâlinden (<c>Reverting</c>/<c>Closed</c> değil).
    /// Satırlar yüklenmemişse önce yüklenir: eksik bindirme adımın veritabanındaki satırlarını okumadan düşürürdü. Kaydedilmemiş
    /// değişiklik yoksa okuma veritabanınınkiyle aynıdır.
    /// </summary>
    private async Task<ExpectationStepOverlay> OverlayOfAsync(PaymentShipmentStep tracked, CancellationToken ct)
    {
        var rows = db.Entry(tracked).Collection(s => s.Orders);
        if (!rows.IsLoaded) await rows.LoadAsync(ct);
        var live = tracked.State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed);
        return new ExpectationStepOverlay(tracked.Id, tracked.Orders
            .Select(o => new ExpectationStepOrder(o.OrderId, o.RecordId, o.PriceAtApproval, o.BoundShipmentId, o.BoundSetAt, live))
            .ToList());
    }

    /// <summary>Kayıtların kişileri (sınıf özeti, "Yeniden sorma"): kayıtların üyelerinin asıl kayıtları, kişi başına bir okuma (okunan
    /// asıl kayıtla: öngörülü okuma onu yeniden okur).</summary>
    private async Task<IReadOnlyList<(Guid Root, PersonExpectations Person)>> PersonsOfRecordsAsync(Guid licenseId,
        IReadOnlyList<Guid> recordIds, DateTimeOffset now, CancellationToken ct)
    {
        var members = await db.PaymentRequestMembers.AsNoTracking()
            .Where(m => m.LicenseId == licenseId && recordIds.Contains(m.RecordId))
            .Select(m => m.WpfCustomerId)
            .Distinct()
            .ToListAsync(ct);
        var ids = members
            .Select(m => PaymentPersonKey.TryParseGuid(m, out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToList();
        var persons = new List<(Guid Root, PersonExpectations Person)>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in (await customerIds.CanonicalOfAsync(licenseId, ids, ct)).Values.Distinct())
            if (keys.Add((await expectations.PersonOfAsync(licenseId, root, ct)).PersonKey))
                persons.Add((root, await expectations.ReadAsync(licenseId, root, 0m, now, ct)));
        return persons;
    }

    /// <summary>
    /// Kaydın birimi (sınıf özeti, "Kişi ve birimler"): okumanın tahsis görüntüsündeki kayıtlar kendi birimleriyle; kişinin öbür kayıtları
    /// (her hâlde) kapsamı okumanın bir kişi×kapsam birimiyse o birimle. Kargo listesinin borcu (<see cref="ShippingStepReader"/>,
    /// <c>debt</c>) onayın seçimini aynı kuralla birimlere bağlar: liste ile izleyici aynı birimi ve kalanı okur. İzlemesiz okur.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, string>> UnitMapAsync(LicenseDbContext db, CustomerIdResolver customerIds,
        Guid licenseId, PersonExpectations person, CancellationToken ct)
    {
        var map = person.Allocation.ToDictionary(r => r.RecordId, r => r.UnitKey);
        var units = person.Allocation.Select(r => r.UnitKey).ToHashSet(StringComparer.Ordinal);
        var others = (await PaymentExpectationReader.MemberRecordIdsAsync(db, new PaymentPersonResolver(db, customerIds), licenseId,
                person.Person.Members, ct))
            .Where(id => !map.ContainsKey(id))
            .ToList();
        if (others.Count == 0) return map;

        var scopes = await db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && others.Contains(r.Id))
            .Select(r => new { r.Id, r.ScopeKey })
            .ToListAsync(ct);
        foreach (var record in scopes)
        {
            var scope = PaymentExpectationReader.ScopeOf(record.ScopeKey);
            if (units.Contains(scope)) map[record.Id] = scope;
        }

        return map;
    }

    /// <summary>Ödemelerin canlı adımlarının satırlarındaki kayıtlar (sınıf özeti, "Kişi ve birimler"), ödeme başına. İzlemesiz
    /// okur.</summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> RecordsOfPaymentsAsync(Guid licenseId,
        IReadOnlyList<Guid> paymentIds, CancellationToken ct)
    {
        var rows = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && o.RecordId != null && paymentIds.Contains(o.Step.PaymentId)
                        && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
            .Select(o => new { o.Step.PaymentId, RecordId = o.RecordId!.Value })
            .ToListAsync(ct);
        var byPayment = rows.ToLookup(r => r.PaymentId, r => r.RecordId);
        return paymentIds.Distinct().ToDictionary(id => id, id => (IReadOnlyList<Guid>)byPayment[id].Distinct().ToList());
    }

    /// <summary>
    /// Ödemenin seçtiği birimler (sınıf özeti, "Kişi ve birimler"): kayıtların (burada ödemenin adımlarının satırlarındaki kayıtlar,
    /// kargo listesinin borcunda onayın seçimi) birimleri, "Evet"in birim kuralıyla (<see cref="PaymentAllocationWriter.ConfirmUnits"/>;
    /// yalnız kapsamdan bulunan birimin temsilcisi kapsamın en yeni satırı). Bir kayıt birime bağlanamadıysa, kayıt yoksa ya da birim
    /// <c>session:</c> değilse eksiktir (kalan bilinmez).
    /// </summary>
    internal static PaymentUnits UnitsOf(PersonExpectations person, IReadOnlyDictionary<Guid, string> map, IReadOnlyList<Guid> records)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var complete = records.Count > 0;
        foreach (var id in records)
            if (map.TryGetValue(id, out var key)) keys.Add(key);
            else complete = false;

        var direct = person.Allocation.Where(r => records.Contains(r.RecordId)).ToList();
        var chosen = direct.Select(r => r.RecordId).ToHashSet();
        foreach (var key in keys.Where(k => direct.All(r => r.UnitKey != k)))
            chosen.Add(person.Allocation.Where(r => r.UnitKey == key).OrderBy(r => r.RequestedAt).ThenBy(r => r.RecordId).Last().RecordId);
        var units = PaymentAllocationWriter.ConfirmUnits(person, chosen);
        return new PaymentUnits(units, complete && units.Count == keys.Count);
    }

    /// <summary>
    /// Seçimin güncel borcu ve etkin ücreti (Görev 10'un borç kuralı, S3d Karar 5, 22; <c>decide</c>'ın olayı, Görev 11): onayda seçilen
    /// kayıtlar adımın kişisinin okumasında (bindirmesiz) birimlerine bu sınıfın kuralıyla bağlanır (<see cref="UnitMapAsync"/>,
    /// <see cref="UnitsOf"/>); borç <see cref="DebtOf"/>, ücret birim temsilcilerinin etkin tutarındaki ücretlerin toplamı
    /// (<see cref="RecordAmounts.Fee"/>). Kargo listesinin <c>debt</c>'iyle aynı değerdir: liste kişi başına okumayı önbelleğe alır, karar
    /// tek adım için okur. Seçim boşsa, kişi yoksa (GUID'siz yerel müşteri) ya da borç bilinmiyorsa ikisi de boş. Yazmaz.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="canonicalCustomer">Adımın müşteri satırının asıl kaydı (<c>CanonicalHexOfAsync</c>).</param>
    /// <param name="selection">Onayda seçilen kayıtlar (<see cref="PaymentShipmentSteps.SelectionOfAsync"/>).</param>
    /// <param name="now">Okumanın anı.</param>
    /// <param name="ct">İptal.</param>
    internal async Task<(decimal? Debt, decimal? Fee)> SelectionDebtAsync(Guid licenseId, string canonicalCustomer,
        IReadOnlyList<Guid> selection, DateTimeOffset now, CancellationToken ct)
    {
        if (selection.Count == 0 || !PaymentPersonKey.TryParseGuid(canonicalCustomer, out var root)) return (null, null);
        var read = await expectations.ReadAsync(licenseId, root, 0m, now, ct);
        var units = UnitsOf(read, await UnitMapAsync(db, customerIds, licenseId, read, ct), selection);
        return DebtOf(units) is { } debt ? (debt, units.Units.Sum(u => read.Facts[u.Representative].Amounts.Fee)) : (null, null);
    }

    /// <summary>Birimlerin güncel borcu (Karar 5; kargo listesinin <c>debt</c>'i ve <c>decide</c>'ın olayı aynı kuralı okur): birimler
    /// eksiksiz ve her kalan biliniyorsa <see cref="PaymentExpectationMath.CurrentDebt"/>, değilse boş.</summary>
    internal static decimal? DebtOf(PaymentUnits units) =>
        units.Complete && units.Units.All(u => u.Remaining is not null)
            ? PaymentExpectationMath.CurrentDebt(units.Units.Select(u => u.Remaining))
            : null;

    /// <summary>Kalkma ölçütü (sınıf özeti, "Kalkma"): birimler eksiksiz ve her birimin kalanı (bu yazımın farkıyla) 0 ya da
    /// altında.</summary>
    private static bool Settled(PersonExpectations person, PaymentUnits units, IReadOnlyDictionary<string, decimal>? delta) =>
        units.Complete && units.Units.All(u => RemainingAfter(person, u, delta?.GetValueOrDefault(u.Key) ?? 0m) is <= 0m);

    /// <summary>Bu yazımın tahsis farkı, okumanın birimleri başına (sınıf özeti, "Olay ve kalan"): birime bağlanamayan satır
    /// sayılmaz.</summary>
    private static Dictionary<string, decimal> AddedOf(IReadOnlyList<AllocationLine> lines, IReadOnlyDictionary<Guid, string> map) =>
        lines
            .Where(l => map.ContainsKey(l.RecordId))
            .GroupBy(l => map[l.RecordId], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Amount), StringComparer.Ordinal);

    /// <summary>Birimin kalanı, parası gelmiş tahsislerine <paramref name="paidDelta"/> eklenerek (sınıf özeti, "Olay ve kalan"):
    /// temsilcinin etkin tutarı ve birimin parası gelmiş tahsisleriyle <see cref="PaymentExpectationMath.Remaining"/>. Etkin tutar
    /// bilinmiyorsa boş.</summary>
    private static decimal? RemainingAfter(PersonExpectations person, AllocationUnit unit, decimal paidDelta)
    {
        var row = person.Allocation.First(r => r.RecordId == unit.Representative);
        return PaymentExpectationMath.Remaining(row.Effective,
        [
            new ExpectationAllocation(row.RecordId, PaymentAllocationKind.Payment, row.Paid + paidDelta, DateTimeOffset.MinValue, null),
        ]);
    }

    /// <summary>Adımın son kart kararı <c>Shortage</c>'a mı verildi (sınıf özeti, "Saklı karar da düşer"): en yeni
    /// <c>ShipmentDecided</c> olayının <c>ReasonCode</c>'u nedenin enum adı. İzlemesiz okur.</summary>
    private async Task<bool> DecidedForShortageAsync(PaymentShipmentStep step, CancellationToken ct)
    {
        var (licenseId, paymentId, stepId) = (step.LicenseId, step.PaymentId, step.Id);
        var answered = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.PaymentId == paymentId && e.StepId == stepId
                        && e.Action == BankDecisionActions.ShipmentDecided)
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Select(e => e.ReasonCode)
            .FirstOrDefaultAsync(ct);
        return string.Equals(answered, nameof(PaymentShipmentStepReason.Shortage), StringComparison.Ordinal);
    }

    /// <summary>Adımın dosyası (sınıf özeti, "Adımın dosyası"): tek kuralın dosyalarından açık olanların en yenisi, açık yoksa en yenisi;
    /// bilinmiyorsa boş. İzlemesiz okur.</summary>
    private async Task<Shipment?> StepFileAsync(PaymentShipmentStep step, CancellationToken ct)
    {
        var ids = (await PaymentShipmentSteps.StepFilesAsync(db, new[] { step.Id }, ct))[step.Id].ToList();
        if (ids.Count == 0) return null;
        var licenseId = step.LicenseId;
        var files = await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && ids.Contains(s.Id))
            .ToListAsync(ct);
        return PaymentShipmentSteps.StepFile(files);
    }

    /// <summary>Müşteri satırının havuzu (koşucunun (d)'si): adımın müşterisinin asıl kaydının açık dosyaları ve açıksa adımın dosyası,
    /// tutarlarının toplamı. Kilitsiz, izlemesiz okur.</summary>
    private async Task<decimal> PoolAsync(PaymentShipmentStep step, Shipment? file, CancellationToken ct)
    {
        var licenseId = step.LicenseId;
        var customer = (await customerIds.CanonicalHexOfAsync(licenseId, [step.CustomerKey], ct))[step.CustomerKey];
        var open = await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && s.CustomerId == customer
                        && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
            .ToListAsync(ct);
        return (file is not null && IsOpen(file) ? open.Append(file) : open).DistinctBy(s => s.Id).Sum(s => s.CumulativeAmount);
    }

    private static bool IsAskingShortage(PaymentShipmentStep step) =>
        step.State is PaymentShipmentStepState.NeedsDecision or PaymentShipmentStepState.BoundNeedsDecision
        && step.Reason == PaymentShipmentStepReason.Shortage;

    private static bool IsOpen(Shipment shipment) => shipment.Status is ShipmentStatus.Pending or ShipmentStatus.Held;

    /// <summary>Ödemenin seçtiği birimler ve hepsinin okumada bulunup bulunmadığı (sınıf özeti, "Kişi ve birimler").</summary>
    internal sealed record PaymentUnits(IReadOnlyList<AllocationUnit> Units, bool Complete);

    /// <summary>Bir okuma (sınıf özeti, "Kişi ve birimler", "Kardeş adımlar"): kişinin asıl kaydı, okuması, kayıtların birim haritası,
    /// ödemenin kayıtları ve birimleri.</summary>
    private sealed record Reading(
        Guid Root, PersonExpectations Person, IReadOnlyDictionary<Guid, string> Map, IReadOnlyList<Guid> Records, PaymentUnits Units);

    /// <summary>Ödemenin bekleyen bağları (<see cref="BindingsOf"/>; kalkma yollarında <see cref="PendingAsync"/>, yeniden sormada ödeme
    /// başına <see cref="PendingByPaymentAsync"/>): öngörülü okumanın bindirmesi (bekleyen bağ yoksa boş), bekleyen bağı olan adım ve
    /// satır sayısı.</summary>
    private sealed record PendingBindings(ExpectationStepOverlay? Overlay, int Steps, int Rows)
    {
        public static readonly PendingBindings None = new(null, 0, 0);
    }

    /// <summary>Bekleyen bağ okumasının satırı (<see cref="PendingAsync"/>; yeniden sormanın lisans geneli ön okumasında
    /// <see cref="PendingByPaymentAsync"/>, ödemesi satırın yanında): adımın hâli, nedeni ve müşteri satırı; satırın alanları.</summary>
    private sealed record SiblingRow(
        Guid StepId, PaymentShipmentStepState State, PaymentShipmentStepReason? Reason, string CustomerKey, Guid OrderId, Guid? RecordId,
        decimal PriceAtApproval, bool Excluded, Guid? BoundShipmentId, DateTimeOffset? BoundSetAt)
    {
        /// <summary>
        /// Öngörülü okumada bekleyen satırın yer tutucu bağı (sınıf özeti, "Kardeş adımlar"): yalnız okuyucunun "bağlı" sınamasını
        /// (<see cref="PaymentExpectationMath.Evaluate"/>'in onay fiyatı kuralı, Karar 8e) geçmek içindir. Boş Id'li dosya yoktur ve
        /// bekleyen satırın siparişi veritabanında bağsızdır (süzgeç yalnız bağsız siparişi bağlanabilir ya da devirde sayar):
        /// okuyucunun <c>SetBy</c> eşitliği siparişin veritabanındaki bağına bakar, eşleşmez; bayraklar (6. kol, "bağlı sayılır") düz
        /// okumadaki gibi kalır. İki okuma arasında sipariş bağlansa da yer tutucu (boş Id, en küçük an) gerçek bir bağa eşit olamaz.
        /// </summary>
        private static readonly (Guid Shipment, DateTimeOffset SetAt) Placeholder = (Guid.Empty, DateTimeOffset.MinValue);

        /// <summary>Aday (sınıf özeti, "Kardeş adımlar"): adım <c>Waiting</c> ya da seçimsiz <c>NeedsDecision</c>; satır
        /// <c>Excluded</c> değil, bağ alanları boş.</summary>
        public bool Candidate =>
            (State == PaymentShipmentStepState.Waiting
             || (State == PaymentShipmentStepState.NeedsDecision && !PaymentShipmentStepRules.IsSelective(State, Reason)))
            && !Excluded && (BoundShipmentId is null || BoundSetAt is null);

        /// <summary>Bindirmenin satırı: bekleyen satır yer tutucu bağla ve canlı (kendi onay fiyatıyla), öbürü olduğu gibi (canlılık
        /// adımın hâlinden).</summary>
        public ExpectationStepOrder ToOverlay(bool pending) => pending
            ? new(OrderId, RecordId, PriceAtApproval, Placeholder.Shipment, Placeholder.SetAt, StepLive: true)
            : new(OrderId, RecordId, PriceAtApproval, BoundShipmentId, BoundSetAt,
                StepLive: State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed));
    }
}
