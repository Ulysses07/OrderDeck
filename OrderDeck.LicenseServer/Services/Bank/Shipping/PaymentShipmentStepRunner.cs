using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>Bir koşunun sonucu (<see cref="PaymentShipmentStepRunner.RunAsync"/>).</summary>
public enum StepRunOutcome
{
    /// <summary>Adım yok ya da koşucunun işleyeceği hâlde değil (ya da kilit altında yeniden okununca hâli değişmiş): hiçbir şey
    /// yazılmadı.</summary>
    Skipped,

    /// <summary>Satış senkronu kapalı (ya da aynı asıl müşterinin geri alınan adımı bu koşuda mod Off'u gördü): adım <c>ModeOff</c>
    /// ile bekler (bekleyen sayılır, koşu sayılmaz), sıradaki deneme <see cref="PaymentShipmentStepRunner.RetryDelay"/> sonra.</summary>
    ModeOff,

    /// <summary>Adım <c>Waiting</c> kaldı, üç anlamda. (1) Devredilmemiş yayının siparişi kaldı: devredilenler bağlandı, neden
    /// <c>SessionLive</c>, saklı karar bekler, deneme sayısı 0, sıradaki deneme <see cref="PaymentShipmentStepRunner.LiveDelay"/>
    /// sonra. (2) Düşen bir siparişin bağını ön geçişten sonra geri alınan (<c>Reverting</c>) bir adım kurmuştu (sınıf özeti, "Aynı
    /// müşteride önce <c>Reverting</c>"): bağlama yok; neden, saklı karar ve deneme sayısı değişmedi (koşu sayılmaz), sıradaki deneme
    /// <see cref="PaymentShipmentStepRunner.RetryDelay"/> sonra. (3) <c>Shortage</c>'a verilmiş saklı kararın sonucu aynı ödemenin kardeş
    /// adımlarının bağlanmasına bağlı (kontrolcü kararı 6; <see cref="ShortageLift.Undetermined"/>): bu denemenin bağları kaydedildi,
    /// karar ertelendi (uygulanmadı, düşmedi), neden boş, deneme sayısı 0 (erteleme sayılmaz), sıradaki deneme
    /// <see cref="PaymentShipmentStepRunner.RetryDelay"/> sonra.</summary>
    Waiting,

    /// <summary>Adım <c>Bound</c>.</summary>
    Bound,

    /// <summary>Adım karar bekliyor: <c>NeedsDecision</c> (<c>NothingToBind</c>) ya da <c>BoundNeedsDecision</c>
    /// (<c>OrdersChanged</c>, <c>Threshold</c>).</summary>
    NeedsDecision,

    /// <summary>Geri alınan onayın adımı kapandı: bağı çözüldü, devredildi ya da kargolanmış dosyada kaldı; kararı dokunulmamış
    /// dosyada geri çevrildi.</summary>
    Closed,

    /// <summary>Denemelerin hepsi yeniden denenebilir hatayla düştü ya da aynı asıl müşterinin geri alınan adımı bu koşuda bitmedi
    /// (mod Off dışında; adım bağlamadı, kontrolcü kararı 2): deneme sayısı arttı, neden değişmedi, sıradaki deneme
    /// <see cref="PaymentShipmentStepRunner.RetryDelay"/> sonra.</summary>
    Retried,

    /// <summary>Deneme sınırı aşıldı (geri alınan adım bitmediği için ertelenen adımın sayımı dahil): adım <c>RetryExhausted</c> ile
    /// bekler (bekleyen sayılır), saatte bir denenir.</summary>
    Exhausted,
}

/// <summary>
/// Onaylanan ödemenin kargo adımını bağlayan, geri alınan onayın adımını çözen koşucu (banka havalesi spec'i 2026-10-10 §4.6.1-3/4/5/6/7,
/// §4.6.4, §4.6.5, §4.6.6; S3d planı Görev 6, 8, 9, Karar 7-17, 19, 21 b; soru 8 = 2). Adım "Evet"in SaveChanges'inde doğar, geri almanın
/// SaveChanges'inde <c>Reverting</c> olur; bağı commit'ten sonra, komut hattının dışında koşucu kurar ve çözer: kimlik ve sürüm kapısı
/// panelden ve otomatik onaydan geçilemez, günlüğe sahte kopya yazılırdı. Çağıranı iş ve commit sonrası tetiktir (Hangfire'ın DI
/// kapsamında); istek içinde koşmaz, yanıt <c>ship</c> kilidinin beklemesine bağlanmaz (Karar 7). Soruların bayrağına, banka anahtarına
/// ve bağlantı durumuna bakmaz: onaylanmış ya da geri alınmış ödemenin adımı her durumda biter. <c>Waiting</c> ve <c>Reverting</c> adımı
/// işler, öbür hâller atlanır.
///
/// <para><b>Aynı müşteride önce <c>Reverting</c> (§4.6.1-4).</b> Bir <c>Waiting</c> adımın denemelerinden ve işleminden önce aynı asıl
/// müşterinin <c>Reverting</c> adımları veritabanından okunur (tetik yalnız yeni adımı verse, vadeleri gelmemiş olsa da; müşteri
/// anahtarı asıl kayda tek çözümle) ve her biri kendi koşusuyla, ayrı işlemlerde önce koşar: eski adımın bağı kapsayan yeni adıma
/// geçer. Biri bitmezse (<c>ModeOff</c>, deneme düşmesi, kalıcı hata) <c>Waiting</c> adım o koşuda bağlamaz; yoksa eski bağ yeni
/// adımın siparişini düşürür (<c>BoundElsewhere</c>; kalan ödemesi <c>Reverting</c> adımın bağını saymaz), adım
/// <c>NothingToBind</c>'e düşer, sonra devirle bağ ona geçip boş kart sordururdu. Mod Off'ta nedeni <c>ModeOff</c> olur, sıradaki
/// denemesi <see cref="RetryDelay"/> sonra, jeton + 1, koşusu sayılmaz (§4.6.1-7: adım <c>ModeOff</c> ile listede kalır; geri alınan
/// adım aynı lisansın modunu okudu, kendi denemesi de aynısını yazardı). Öbür bitmeyen sonuçlarda (<see cref="StepRunOutcome.Closed"/>
/// ve <see cref="StepRunOutcome.Skipped"/> dışındaki her sonuç: deneme düşmesi) ertelenen adımın koşusu deneme sınırının kuralıyla
/// sayılır (<see cref="RecordFailureAsync"/>: deneme sayısı + 1, sıradaki deneme <see cref="RetryDelay"/> sonra, neden değişmez;
/// <see cref="ExhaustAfter"/>'ta <c>RetryExhausted</c>, sıradaki deneme <see cref="ExhaustedDelay"/> sonra; sonuç onunkidir:
/// <see cref="StepRunOutcome.Retried"/> ya da <see cref="StepRunOutcome.Exhausted"/>). Geri alınan adım kalıcı hatayla düşerse
/// ertelenen adım da aynı kuralla sayılır (<see cref="CountPermanentFailureAsync"/>: kendi yazımı düşerse yalnız uyarı logu), sonra
/// özgün istisna aynen yeniden fırlar (kontrolcü kararı 2, Karar 9'a ek). Sayılmasaydı geri alınan adım sürekli düşerken ertelenen adım
/// nedensiz <c>Waiting</c> kalır, hiç bekleyen sayılmaz, ne listede ne günlük uyarıda görünürdü; ön geçiş eşiği aşmış geri alınan adımı
/// da her 4 dakikada yeniden koştururdu, sayım onu saatte bire indirir. Bilinen ve kabul edilen: aynı tıkta geri alınan adım hem kendi
/// girişiyle hem ön geçişle koşarsa onun sayacı tıkta iki artabilir (≈ 30 dakikada <c>RetryExhausted</c>; görünürlük öne çekilir,
/// zararsız). Ön geçişin okuması kilitten ve işlemden öncedir; banka yolu ise adımı <c>ship</c> kilidi almadan <c>Reverting</c> yapar
/// (<see cref="PaymentShipmentSteps.Revert"/>): ön geçişten sonra, (a)'nın kalan ödemesi okumasından önce commit eden geri alma aynı
/// boş kartı doğururdu. Kilit altındaki tamamlayıcı (a)'dadır (Görev 8 karşı denetiminin bulgu 1'i): kalan ödemesi tutmazsa,
/// <c>NothingToBind</c> yazılmadan önce, düşenlerden bağı olan bir siparişin bugünkü bağı lisansın <c>Reverting</c> bir adımının aynı
/// siparişli, <c>Excluded</c> olmayan satırının bağına (<c>BoundShipmentId</c>, <c>BoundSetAt</c>) eşitse adım <c>Waiting</c> kalır:
/// neden, saklı karar ve deneme sayısı değişmez, sıradaki deneme <see cref="RetryDelay"/> sonra, jeton + 1; olay yazılmaz (log: adımın
/// ve geri alınan adımın Id'si), sonuç <see cref="StepRunOutcome.Waiting"/>. Yeter, çünkü <c>Closed</c>'u yalnız aynı kilidi alan
/// koşucu yazar: geri alınan adım kapanınca bağ devredilir, sonraki deneme kendi bağını görür. Sayılmaz: geri alınan adım henüz
/// koşmadı; sonraki denemenin ön geçişi onu koşar, bitmezse yukarıdaki kural sayar (kontrolcü kararı 2).</para>
///
/// <para><b>Bir deneme (tek işlem).</b> Adım izlemesiz okunur; işlem açılır, mod kilitli okunur (<see cref="ReadCommittedLock"/>:
/// uçuştaki <c>disable</c>'ın commit'ini bekler; işlemin başında, yazımdan önce). Mod Off ise adım <c>ModeOff</c> ile bekler
/// (§4.6.1-7). Müşteri asıl kayda çözülür (<see cref="CustomerIdResolver"/>), kapsam kurulur (kopya <see cref="Guid.Empty"/>, sunucu
/// anı), <c>ship</c> kilidi alınır (<see cref="SalesCommandLock.ShipmentResource"/>: ad tek yerde normalleştirilir, iki kargo komutu ve
/// <c>decide</c> aynı müşteride aynı kilidi alır; Karar 11), adım satırlarıyla izlenerek yeniden okunur ve müşteri bir daha çözülür
/// (birleştirici siparişin <c>SyncVersion</c>'ını artırmaz, jeton birleştirmeyi göstermez). Dosyalar siparişlerden ÖNCE yüklenir
/// (jeton sırası): müşterinin açık dosyaları ve adımın kurduğu bağların dosyaları; sonra satırların siparişleri ve yayınları.
/// Siparişler tek süzgeçten geçer (<see cref="ShippingOrderFilter.Classify"/>; Karar 10): müşteri asıl kayda çözülür, kopya Id'li
/// donmuş sipariş düşmez; adımın bağı siparişinkine eşit satır "adımın bağı"dır, kartta seçilmeyen (<c>Excluded</c>) satır atlanır.
/// Bağlanabilenler <see cref="ShipmentBindCore.BindAsync"/>'le en yeni türetilmiş açık dosyaya bağlanır; yoksa dosya her denemede
/// yeni bir Guid'le açılır (<c>ProposedShipmentId</c> yalnız son önerilen Id'nin izidir, yeniden kullanılmaz: kapanan dosyanın Id'siyle
/// <c>ShipmentContentConflict</c> doğmasın; Karar 9), kaynağı <see cref="SalesModeDisable"/>'ın kuralıyla (yayının sahibi, yoksa
/// siparişin kaynağı; zincir en yeniye). Satır siparişin bağını aynen taşır (<c>BoundShipmentId</c>/<c>BoundSetAt</c>); fiyatı onaydan
/// sonra düzeltilmiş ve <c>PaidPrice</c>'ı boş siparişe onay fiyatı ödendiği fiyat olarak yazılır, <c>PriceSetAt</c> bağ anı
/// (Karar 15). Dosya türetmesi K7'nin ortak kuralıdır (<c>RederiveAffectedAsync</c>; Karar 12); defter çağrılmaz.
/// <c>WpfReplicas</c> ve <c>SalesCommandLogs</c> satırı yazılmaz (§4.6.6-4).</para>
///
/// <para><b>Yeni hâl (§4.6.1-5/6).</b> Devredilmemiş yayının siparişi kaldıysa adım <c>Waiting</c>/<c>SessionLive</c>, sıradaki deneme
/// <see cref="LiveDelay"/> sonra (iş 5 dakikada bir koşar ve vadeyi başında okur; Karar 8); saklı karar bekler. Değilse sırayla:
/// (a) adımın hiçbir bağı yok ve hepsi düştü: kalan ödemesi ise <c>Bound</c>; değilse düşen bir siparişin bağını <c>Reverting</c>
/// bir adım kurduysa bekler (ön geçişten sonra commit eden geri alma: "Aynı müşteride önce <c>Reverting</c>"; neden, saklı karar ve
/// deneme sayısı aynı, sıradaki deneme <see cref="RetryDelay"/> sonra, olay yok); yoksa <c>NeedsDecision(NothingToBind)</c> (sessiz
/// kapanış yeni ödemenin siparişini bağsız bırakırdı; adımın dosyası yok, saklı karar düşer, operatör seçimli kartla yeniden karar
/// verir). Kalan ödemesi: düşenlerin hepsi başka canlı adımın kurduğu bağla bağlı (okuyucunun <c>SetBy</c> eşitliği), o satırın kaydı bu
/// satırınkiyle aynı normalleştirilmiş kapsamda ve bu ödemenin o kapsamın bir kaydına geri alınmamış tahsisi var. Bağlama yapılmaz;
/// saklı karar (c)'nin kuralıyla kümenin bağlı olduğu açık dosyaların en yenisine uygulanır (§4.6.2: "karar kümenin bağlı olduğu
/// dosyaya uygulanır"; Karar 23'ün seçimsiz <c>decide</c>'ı da öyle yapar): aynı kümede iki adımın saklı kararı işleme sırasından
/// bağımsız aynı dosya hâlini bırakır. Kümenin açık dosyası kalmadıysa (kargolanmış ya da alıcı ödemeli) karar düşer: kapanmış dosya
/// saklı kararla yeniden açılmaz, <c>Bound</c> adımda kalan karar uygulanmış okunurdu (Karar 13). Kalan ödemesiyle <c>Bound</c>
/// sonucunda da (b) sorulur (kontrolcü kararı; Görev 6 karşı denetiminin minor'u). (b) Onaydan sonra iptal edilip
/// düşen sipariş (Karar 21 b): <c>BoundNeedsDecision(OrdersChanged)</c> yalnız satırının biriminin kalanı 0'ın altındayken (ödenmiş
/// ürün iptal edildi), kart satırında (<c>RecordId</c> boş) ve kalan bilinmezken; "sonra" = <c>CancelSetAt</c> adımın son kart
/// kararının (<c>ShipmentDecided</c>) anından, yoksa adımın doğuşundan sonra, damgasız iptal sonra sayılır. Kalan "adım bağlandıktan
/// sonra" (§4.6.1-5) okunur: bu koşunun bağları kaydedildikten sonra, aynı işlemde; okuyucu onları ve onay fiyatlarını görür (bağsız
/// satırın onay fiyatı sayılmaz, kayıttan önceki okuma kalanı büyük gösterip soruyu kaçırırdı). Soru doğarsa hâl ikinci küçük kayıtla
/// yazılır (jeton bir kez artar), eşiğin yerine geçer (bekleyen neden önce sorulur, §4.6.1-6). Saklı karar yine uygulanır. (c) Saklı
/// karar (<c>normal</c> dışı) adımın açık dosyasına (bu koşunun bağı, yoksa adımın kurduğu bağların açık dosyalarının en yenisi)
/// <see cref="ShipmentDecisionCore.ApplyAsync"/>'le uygulanır. Adımın açık dosyası kalmadıysa (masaüstü bu arada kargoladı ya da
/// alıcı ödemeli yaptı) karar (a)'daki gibi düşer: kapanmış dosya saklı kararla yeniden açılmaz, masaüstünün sonraki kararı ezilmez;
/// bağlanacak sipariş kalsaydı da karar kapanmış dosyaya değil, bağla birlikte yeni dosyaya inerdi. Çekirdek koştuysa
/// <c>ShipmentDecisionApplied {decision, effects}</c> yazılır: etkiler
/// kapsamın izlediği dosyalardan, SaveChanges'ten önce (<see cref="ShipmentDecisionEffects.Collect"/>; bu koşunun bağı dahil;
/// Karar 17 a). Koşucu <c>ShipmentDecided</c> yazmaz. Saklı kararın her uygulanışı ((a) ve (c)) önce kalanı yeniden okur
/// (<see cref="ShortageTracker.LiftIfSettledAsync"/>; Karar 19): karar <c>Shortage</c>'a verilmiş (adımın son <c>ShipmentDecided</c>
/// olayının <c>ReasonCode</c>'u) ve birimlerin kalanı 0 ya da altındaysa (tahsis ya da iptalle) karar uygulanmadan düşer ve adım
/// "kalkınca" dalıyla biter: alıcı-öder sorusu tutarsa <c>BoundNeedsDecision(RecipientPays)</c>, yoksa (d), kalan ödemesinde kümenin
/// dosyasıyla; okunmayan birimde ve başka nedene verilmiş kararda karar uygulanır. Okuma ilk kayıttan öncedir (Collect kayıttan önce
/// kalır), ama bu denemenin bellekteki bağlarını ve onay fiyatlarını bindirmeyle görür (kontrolcü kararı 4, Karar 19'a ek): okuyucu
/// adımın veritabanındaki satırları yerine bellektekileri okur, kalan kaydın yazacağı bağlarla okunur; "kalkınca" dalının alıcı-öder
/// sorusu da öyle (<see cref="ShortageTracker"/>, "Saklı karar da düşer"). Kararın sonucu aynı ödemenin kardeş adımlarının
/// bağlanmasından bağımsızdır (kontrolcü kararı 6; <see cref="ShortageTracker"/>, "Kardeş adımlar"): kardeşin bekleyen bağıyla
/// öngörülü okuma düz okumadan ayrışırsa (Belirsiz) karar ertelenir: bu denemenin bağları kaydedilir (bağ olduysa
/// <c>ShipmentBound</c>), adım <c>Waiting</c> kalır, karar aynı, neden boş, deneme sayısı 0, sıradaki deneme <see cref="RetryDelay"/>
/// sonra, jeton + 1, hâl anı değişmez; <c>ShipmentDecisionApplied</c> yazılmaz, (b) bu koşuda sorulmaz (bağlı hâl doğurur, uygulanmamış
/// kararı uygulanmış gösterirdi: Karar 13; sonraki deneme sorar); erteleme sayılmaz, log yalnız adımın Id'sini, bekleyen bağların
/// sayılarını ve sıradaki denemeyi yazar; sonuç <see cref="StepRunOutcome.Waiting"/>. Döngü kardeş bağlanınca biter: bekleyen kalmaz,
/// iki okuma aynı olur (bağlayamayan kardeşte, kalıcı hata ya da mod Off, karar onu bekler: <see cref="ShortageTracker"/>, "Kardeş
/// adımlar", bilinen bekleme 5). Bekleyen bağlar düz okumadan önce okunur: karar sırasında commit eden kardeş bayat okumaya bırakılmaz
/// (<see cref="ShortageTracker"/>, "Okuma sırası"). (d) Eşik:
/// karar yok ya da <c>normal</c>, dosya açık, havuz (müşteri satırının
/// <c>Pending</c>/<c>Held</c> dosyaları) lisansın bugünkü eşiğinde ⇒ <c>BoundNeedsDecision(Threshold)</c>
/// (<see cref="PaymentShipmentStepRules.AsksThreshold"/>; ayar kilitsiz okunur). (e) <c>Bound</c>. Başarılı koşuda deneme sayısı 0.
/// Bağlanan, devir bekleyen ve nedenine göre düşen sayıları <c>ShipmentBound</c> olayına yazılır (bir şey bağlandıysa ya da adım
/// beklemekten çıktıysa).</para>
///
/// <para><b>Geri alma (<c>Reverting</c>; §4.6.5, Karar 13-17).</b> Aynı deneme iskeleti (mod, müşteri, kilit, adımın ve müşterinin
/// yeniden okunması, açık ve bağ dosyaları); mod Off'ta adım <c>Reverting</c>/<c>ModeOff</c> ile bekler (bekleyen sayılır), kararın
/// geri çevrilmesi de. Sonra: (1) adımın kargo kararı kaydı olaylarından okunur (<see cref="PaymentShipmentSteps.ShippingRecordsAsync"/>;
/// kilitten ve adımın yeniden okunmasından sonra, izlemesiz) ve kayıtlı dosyalar bağdan bağımsız, siparişlerden ÖNCE izlenerek yüklenir
/// (jeton sırası; kalan ödemesinde karar başka adımın dosyasına uygulanmış olabilir). (2) Karar, satırların bağ işinden ÖNCE geri
/// çevrilir (Karar 17 c; soru 8 = 2): dosya başına <see cref="ShipmentDecisionEffects.Plan"/> (adımın etkileri yeniden eskiye); ölçüt
/// <c>Status</c> + <c>CommandedAt</c>, kararın bıraktığı hâldeki kargolanmamış dosya en eski çözülen etkinin <c>before</c>'una döner:
/// <c>Status</c>, <c>HeldAt</c> ve <c>CommandedAt</c> önceki değerine yazılır (boşsa geri çevirmenin anı: damga düşmez, açılış
/// penceresinin damgalı dosyayı atlama kuralı korunur); dosya değişmiş bildirilir (sürüm artar, akıştan iner). <c>CommandedAt</c>'i
/// yalnız iki kargo çekirdeği basar: sonradan verilen her insan kararı ve başkasının her yeni bağı kararı durdurur, fiyat, iptal ve
/// PC'lerin çekmesi durdurmaz. <c>HeldAt</c> ölçüt değildir: mod Off push'u WPF'in saniyelik değerini her gönderimde geri yazar,
/// dokunulmamış dosya dokunulmuş sayılırdı. Müşterisi kilidin asıl kaydına çözülmeyen ya da bulunmayan dosya hâlsizdir: karar kalır.
/// Dosya kuralı bağdan bağımsızdır: hiç bağlanmamış adımın (seçimsiz <c>decide</c>, kalan ödemesi) kararı da, kapsayan adıma devredilen
/// bağın dosyası da döner. Durumu bir etkiyle değişmiş dosyalar <c>ShipmentDecisionReverted {files[{id, outcome, status}]}</c>'a
/// yazılır (<c>restored</c>, <c>kept</c>, <c>shipped</c>). (3) <c>Excluded</c> olmayan her satır: bağı adımın değilse (satırın bağı
/// siparişinkine eşit değil: "Elle gir", başka PC, başka adım) dokunulmaz; dosya kargolanmışsa bağ kalır
/// (<c>ShipmentKeptShipped</c>, Karar 16); değilse siparişi kapsayan canlı başka adım varsa bağ ona geçer (Karar 14:
/// <c>Excluded</c> olmayan ve bağsız satır, <c>CreatedAt</c> en eski, eşitlikte Id; hedef satıra siparişin bağı yazılır, hedefin
/// jetonu + 1, hâli değişmez; <c>ShipmentBondMoved</c>); yoksa çözülür (<c>ShipmentId</c> boş, <c>ShipmentSetAt</c> sunucu saati;
/// <c>ShipmentUnbound</c>). Çözülen siparişin <c>PaidPrice</c>'ı yalnız bağın zinciri yazdıysa silinir, <c>PriceSetAt</c> çözme anı
/// (Karar 15): damga bağ anı (<c>PriceSetAt == BoundSetAt</c>) ve <c>PaidPrice</c> bu satırın ya da aynı bağı (sipariş,
/// <c>BoundShipmentId</c>, <c>BoundSetAt</c>) taşıyan başka bir adım satırının (hâl süzgeci yok) onay fiyatı. Devredilen bağ
/// çözülünce ilk adımın yazdığı ödenen fiyat da silinir (kontrolcü kararı 3, Karar 15'e ek): devrin kaynak satırı bağ alanlarını
/// korur, son halkanın onay fiyatı ilk adımınkinden farklı olabilir. (4) Saklı karar ve devri bekleyen seçim düşer, adım
/// <c>Closed</c> (satır silinmez); eski dosya K7 ile türetilir. Eşik yeniden sorulmaz (Karar 17 e).
/// Durumu değişen dosya varsa commit'ten sonra <c>ShipmentStatusChanged</c>.</para>
///
/// <para><b>Commit.</b> Son SaveChanges'ten sonra, commit'ten önce müşteri bir kez daha çözülür: değiştiyse işlem geri alınır, izleyici
/// temizlenir (<see cref="ShipmentDecisionEffects.Collect"/>'in özgün değerleri de) ve deneme baştan kurulur. Birleştirici <c>ship</c>
/// kilidi almaz: okumayla kayıt arasında bitmiş bir birleştirme dosyayı kopyada, siparişi asılda bırakırdı. Dosyanın durumu
/// değiştiyse commit'ten sonra <c>ShipmentStatusChanged</c> etiket kuralı uygulanır (komut hattıyla eşlik; hata yutulur).</para>
///
/// <para><b>Deneme sınırı (Karar 9).</b> Koşu başına en çok <see cref="AttemptsPerRun"/> deneme; jeton, 1205, 2601/2627 ve kilit zaman
/// aşımı yeniden denenir (izleyici temizlenir, baştan). Hepsi düşerse ayrı küçük yazımda adım jetonuyla deneme sayısı + 1, sıradaki
/// deneme <see cref="RetryDelay"/> sonra; sayı <see cref="ExhaustAfter"/>'a varınca neden <c>RetryExhausted</c> (bekleyen sayılır),
/// sıradaki deneme <see cref="ExhaustedDelay"/> sonra. Kalıcı (yeniden denenemeyen, iptal olmayan) hata da koşuyu sayar (kontrolcü
/// kararı, Karar 9'a ek): deneme kesilir, aynı küçük yazım yapılır (12'de <c>RetryExhausted</c>), sonra özgün istisna aynen yeniden
/// fırlar (işin adım yalıtımı onu loglar, Hangfire koşuyu <c>Failed</c> gösterir); küçük yazım da düşerse uyarı logu, özgün istisna yine
/// fırlar. Böylece kalıcı hatayla düşen adım da ≈ bir saatte bekleyen sayılır, listede ve günlük uyarıda görünür; geri alınan adımın
/// ardında ertelenen <c>Waiting</c> adım da mod Off dışında aynı kuralla sayılır ("Aynı müşteride önce <c>Reverting</c>"; kontrolcü
/// kararı 2). <c>Waiting</c> ve <c>Reverting</c> için geçerlidir. Adım sessizce kapanmaz, listede görünür (§4.6.6-6).</para>
///
/// <para>Bağlam kapsamla paylaşılır: her deneme izleyiciyi temizleyerek başlar (aynı kapsamda sırayla koşan adımların izlenen
/// satırları birbirine karışmasın); çağıranın bekleyen değişikliği olmamalı. Log yalnız sayı ve Id yazar.</para>
/// </summary>
public sealed class PaymentShipmentStepRunner(
    LicenseDbContext db,
    ShipmentAmountDeriver shipmentAmounts,
    SessionReleaser releaser,
    CustomerIdResolver customerIds,
    PaymentExpectationReader expectations,
    ShortageTracker shortages,
    LabelRuleApplier labels,
    ILogger<PaymentShipmentStepRunner> log)
{
    /// <summary>Koşu başına deneme sayısı.</summary>
    public const int AttemptsPerRun = 3;

    /// <summary>Bu kadar düşen koşudan sonra neden <c>RetryExhausted</c> (≈ bir saat).</summary>
    public const int ExhaustAfter = 12;

    /// <summary>Düşen koşudan ve mod Off'tan sonra sıradaki deneme.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(4);

    /// <summary>Deneme sınırı aşılınca sıradaki deneme (saatte bir).</summary>
    public static readonly TimeSpan ExhaustedDelay = TimeSpan.FromHours(1);

    /// <summary>Devredilmemiş yayını bekleyen adımın sıradaki denemesi: iş 5 dakikada bir koşar ve vadeyi başında okur; +5 dk her
    /// seferinde bir tık kaçırırdı (Karar 8).</summary>
    public static readonly TimeSpan LiveDelay = TimeSpan.FromMinutes(4);

    /// <summary>Olayların <c>DetailsJson</c>'ı (karar servisinin biçimi).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Adımı bir kez koşturur (sınıf özeti): <c>Waiting</c> adımdan önce aynı asıl müşterinin <c>Reverting</c> adımları kendi
    /// koşularıyla ("Aynı müşteride önce <c>Reverting</c>"; biri bitmezse bu adım bağlamaz: mod Off'ta <c>ModeOff</c> ile bekler,
    /// sayılmaz, <see cref="StepRunOutcome.ModeOff"/>; değilse koşusu deneme sınırının kuralıyla sayılır,
    /// <see cref="StepRunOutcome.Retried"/> ya da <see cref="StepRunOutcome.Exhausted"/>; geri alınan adımın kalıcı hatasında da
    /// sayılır ve özgün istisna yeniden fırlar); sonra en çok <see cref="AttemptsPerRun"/> deneme ve deneme sınırı yazımı. Kalıcı hata
    /// koşuyu sayar ve yeniden fırlar.
    /// </summary>
    /// <param name="stepId">Adım.</param>
    /// <param name="ct">İptal.</param>
    public async Task<StepRunOutcome> RunAsync(Guid stepId, CancellationToken ct)
    {
        var head = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.Id == stepId)
            .Select(s => new { s.LicenseId, s.State, s.CustomerKey })
            .SingleOrDefaultAsync(ct);
        if (head is { State: PaymentShipmentStepState.Waiting })
            foreach (var reverting in await RevertingOfSameCustomerAsync(head.LicenseId, head.CustomerKey, ct))
            {
                StepRunOutcome outcome;
                try
                {
                    outcome = await RunOneAsync(reverting, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Kontrolcü kararı 2 (c): ertelenen adım da sayılır (kendi yazımı düşerse yalnız uyarı), özgün istisna aynen fırlar.
                    log.LogWarning(
                        "Kargo adımı {StepId}: aynı müşterinin geri alınan adımı {RevertingStepId} kalıcı hatayla düştü ({Error}); bu adım bu koşuda bağlanmaz, koşusu sayılır",
                        stepId, reverting, ex.GetType().Name);
                    await CountPermanentFailureAsync(stepId, ex, ct, behind: reverting);
                    throw;
                }

                if (outcome is StepRunOutcome.Closed or StepRunOutcome.Skipped) continue;
                if (outcome == StepRunOutcome.ModeOff) return await WaitModeOffBehindRevertingAsync(stepId, reverting, ct);

                // Kontrolcü kararı 2 (b): öbür bitmeyen sonuçta (deneme düşmesi) ertelenen adımın koşusu deneme sınırının kuralıyla
                // sayılır; sonuç onunkidir (Retried ya da Exhausted).
                db.ChangeTracker.Clear();
                return await RecordFailureAsync(stepId, failure: null, ct, behind: reverting);
            }

        return await RunOneAsync(stepId, ct);
    }

    /// <summary>Adımın kendi koşusu (sınıf özeti, "Bir deneme", "Deneme sınırı"): en çok <see cref="AttemptsPerRun"/> deneme; hepsi
    /// yeniden denenebilir hatayla düşerse deneme sınırı yazımı. Kalıcı hata denemeyi keser, koşuyu sayar (kontrolcü kararı, Karar 9'a
    /// ek) ve özgün istisna aynen yeniden fırlar.</summary>
    private async Task<StepRunOutcome> RunOneAsync(Guid stepId, CancellationToken ct)
    {
        Exception? failure = null;
        for (var attempt = 1; attempt <= AttemptsPerRun; attempt++)
        {
            db.ChangeTracker.Clear();
            Run? run;
            try
            {
                run = await AttemptAsync(stepId, ct);
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                failure = ex;
                log.LogInformation(
                    "Kargo adımı {StepId}: deneme {Attempt} eşzamanlı yazıma çarptı ({Error}, sql={SqlNumber})",
                    stepId, attempt, ex.GetType().Name, BankPaymentDecisionService.SqlNumberOf(ex));
                continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await CountPermanentFailureAsync(stepId, ex, ct);
                throw;
            }

            if (run is not null)
            {
                await AfterCommitAsync(stepId, run, ct);
                return run.Outcome;
            }

            log.LogInformation(
                "Kargo adımı {StepId}: müşteri kayıttan sonra başka asıl kayda çözüldü (birleştirme), deneme {Attempt} geri alındı",
                stepId, attempt);
        }

        db.ChangeTracker.Clear();
        return await RecordFailureAsync(stepId, failure, ct);
    }

    /// <summary>
    /// Kalıcı hata koşuyu sayar (sınıf özeti, "Deneme sınırı"; kontrolcü kararı, Karar 9'a ek): izleyici temizlenir, deneme sınırı
    /// yazımı (<see cref="RecordFailureAsync"/>: deneme sayısı + 1, 12'de <c>RetryExhausted</c>). O yazım da düşerse (bağlantı yok,
    /// jeton) yalnız uyarı logu: kaydın hatası özgün istisnayı örtmez, çağıran onu yine fırlatır.
    /// </summary>
    /// <param name="stepId">Sayılan adım.</param>
    /// <param name="failure">Kalıcı hata (sayılan adımın kendi koşusunun ya da <paramref name="behind"/>'ınki).</param>
    /// <param name="ct">İptal.</param>
    /// <param name="behind">Doluysa hata aynı müşterinin bu geri alınan adımınındır, sayılan adım onun ardında ertelendi (sınıf özeti,
    /// "Aynı müşteride önce <c>Reverting</c>"; kontrolcü kararı 2).</param>
    private async Task CountPermanentFailureAsync(Guid stepId, Exception failure, CancellationToken ct, Guid? behind = null)
    {
        db.ChangeTracker.Clear();
        try
        {
            await RecordFailureAsync(stepId, failure, ct, behind);
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            log.LogWarning(
                "Kargo adımı {StepId}: kalıcı hatadan ({Error}) sonra deneme sayısı yazılamadı ({RecordError}, sql={SqlNumber}); özgün hata yine fırlar",
                stepId, failure.GetType().Name, ex.GetType().Name, BankPaymentDecisionService.SqlNumberOf(ex));
        }
    }

    /// <summary>
    /// Aynı asıl müşterinin geri alınan adımları (sınıf özeti, "Aynı müşteride önce <c>Reverting</c>"): lisansın <c>Reverting</c>
    /// adımları, vadesine bakılmadan, doğuş sırasıyla (eşitlikte Id); müşteri anahtarları asıl kayda tek çözümle. İzlemesiz okur.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> RevertingOfSameCustomerAsync(Guid licenseId, string customerKey, CancellationToken ct)
    {
        var reverting = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && s.State == PaymentShipmentStepState.Reverting)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .Select(s => new { s.Id, s.CustomerKey })
            .ToListAsync(ct);
        if (reverting.Count == 0) return [];

        var canonical = await customerIds.CanonicalHexOfAsync(licenseId,
            reverting.Select(s => s.CustomerKey).Append(customerKey), ct);
        var customer = ShippingOrderInputs.KeyOf(canonical[customerKey]);
        return reverting
            .Where(s => string.Equals(ShippingOrderInputs.KeyOf(canonical[s.CustomerKey]), customer, StringComparison.Ordinal))
            .Select(s => s.Id)
            .ToList();
    }

    /// <summary>
    /// Aynı müşterinin geri alınan adımı mod Off'u gördü (sınıf özeti, "Aynı müşteride önce <c>Reverting</c>"; aynı lisansın modu):
    /// <c>Waiting</c> adım bu koşuda bağlamaz, neden <c>ModeOff</c>, sıradaki denemesi <see cref="RetryDelay"/> sonra; ayrı küçük
    /// yazımda, adımın jetonuyla (+ 1); koşusu sayılmaz (§4.6.1-7: adım <c>ModeOff</c> ile listede kalır; kendi denemesi de aynısını
    /// yazardı). Sonuç <see cref="StepRunOutcome.ModeOff"/>. Öbür bitmeyen sonuçlarda ertelenen adım sayılır
    /// (<see cref="RecordFailureAsync"/>, kontrolcü kararı 2). Adım artık <c>Waiting</c> değilse ya da yazım düşerse (eşzamanlı yazım,
    /// bağlantı) hiçbir şey yazılmaz, log; sonraki koşu taze okur. Hata çağırana çıkmaz.
    /// </summary>
    private async Task<StepRunOutcome> WaitModeOffBehindRevertingAsync(Guid stepId, Guid revertingId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        try
        {
            var step = await db.PaymentShipmentSteps.SingleOrDefaultAsync(s => s.Id == stepId, ct);
            if (step is not { State: PaymentShipmentStepState.Waiting }) return StepRunOutcome.Skipped;

            step.Reason = PaymentShipmentStepReason.ModeOff;
            step.NextAttemptAt = DateTimeOffset.UtcNow + RetryDelay;
            step.Version++;
            await db.SaveChangesAsync(ct);
            log.LogInformation(
                "Kargo adımı {StepId}: aynı müşterinin geri alınan adımı {RevertingStepId} mod Off'ta bitmedi; bu koşuda bağlanmaz, sıradaki deneme {NextAttemptAt:O}",
                stepId, revertingId, step.NextAttemptAt);
            return StepRunOutcome.ModeOff;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(
                "Kargo adımı {StepId}: geri alınan adımın ardında bekleme yazılamadı ({Error}, sql={SqlNumber}); sonraki koşu taze okur",
                stepId, ex.GetType().Name, BankPaymentDecisionService.SqlNumberOf(ex));
            return StepRunOutcome.Skipped;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>Bir deneme, tek işlemde (sınıf özeti, "Bir deneme"). Müşteri kayıttan sonra başka asıl kayda çözüldüyse boş: işlem
    /// geri alınır, deneme baştan.</summary>
    private async Task<Run?> AttemptAsync(Guid stepId, CancellationToken ct)
    {
        var head = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.Id == stepId)
            .Select(s => new { s.LicenseId, s.State, s.CustomerKey })
            .SingleOrDefaultAsync(ct);
        if (head is null || head.State is not (PaymentShipmentStepState.Waiting or PaymentShipmentStepState.Reverting))
            return new Run(StepRunOutcome.Skipped, head?.LicenseId ?? Guid.Empty);

        var licenseId = head.LicenseId;
        var now = DateTimeOffset.UtcNow;
        await using IDbContextTransaction? transaction =
            db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var mode = await db.Licenses.WithReadCommittedLock().AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => (SalesSyncMode?)l.SalesSyncMode)
            .SingleOrDefaultAsync(ct);
        if (mode != SalesSyncMode.On)
            return await WaitModeOffAsync(stepId, licenseId, now, transaction, ct);

        var customer = await CanonicalAsync(licenseId, head.CustomerKey, ct);
        var scope = new SalesCommandScope(db, shipmentAmounts, releaser, licenseId, Guid.Empty, now, []);
        await scope.AcquireLockAsync(SalesCommandLock.ShipmentResource(licenseId, customer), ct);

        var step = await db.PaymentShipmentSteps.Include(s => s.Orders).SingleOrDefaultAsync(s => s.Id == stepId, ct);
        if (step is null || step.State != head.State) return new Run(StepRunOutcome.Skipped, licenseId);
        if (await CanonicalAsync(licenseId, step.CustomerKey, ct) != customer) return null;

        // Dosyalar siparişlerden ÖNCE (jeton sırası, ShipmentAmountDeriver): müşterinin açık dosyaları ve adımın kurduğu bağların
        // dosyaları (bu koşuda bağlanacak bir şey kalmasa da saklı kararın ve eşiğin dosyası onlardandır). Geri alınan adımın kayıtlı
        // dosyaları da siparişlerden önce (RevertAsync).
        var open = (await scope.LoadOpenShipmentsAsync(customer, null, ct)).ToList();
        var bondFiles = await scope.LoadShipmentsAsync(
            step.Orders.Where(o => o.BoundShipmentId is not null).Select(o => o.BoundShipmentId!.Value), ct);
        if (step.State == PaymentShipmentStepState.Reverting)
            return await RevertAsync(scope, step, customer, bondFiles, transaction, now, ct);

        var rows = step.Orders.Where(o => !o.Excluded).OrderBy(o => o.OrderId).ToList();
        var orders = await scope.TryLoadOrdersAsync(rows.Select(r => r.OrderId).ToList(), ct);
        var sessions = await ShippingOrderInputs.SessionsAsync(db, licenseId, orders.Values, ct);
        var canonical = orders.Count == 0
            ? new Dictionary<string, string>()
            : await customerIds.CanonicalHexOfAsync(licenseId, orders.Values.Select(o => o.CustomerId), ct);
        var lines = Sort(rows, orders, sessions, canonical, ShippingOrderInputs.KeyOf(customer));

        Shipment? target = null;
        if (lines.Bindable.Count > 0)
        {
            var proposed = Guid.NewGuid();
            var bound = lines.Bindable.Select(l => l.Order!).ToList();
            var origin = await OriginAsync(licenseId, proposed, bound, sessions, ct);
            target = await ShipmentBindCore.BindAsync(scope, customer, open, bound, proposed, origin, ct);
            step.ProposedShipmentId = proposed;
            foreach (var line in lines.Bindable)
            {
                var order = line.Order!;
                line.Row.BoundShipmentId = order.ShipmentId;
                line.Row.BoundSetAt = order.ShipmentSetAt;
                if (order.Price == line.Row.PriceAtApproval || order.PaidPrice is not null) continue;
                order.PaidPrice = line.Row.PriceAtApproval;
                order.PriceSetAt = scope.Now;
                scope.MarkChanged(order, OrderUnit.Shipment, OrderUnit.Price);
            }
        }

        PaymentShipmentStepState state;
        PaymentShipmentStepReason? reason = null;
        DateTimeOffset? next = null;
        string? statusChanged = null;
        var cancelled = false;
        ShortageLiftResult? deferred = null;
        if (lines.Live > 0)
        {
            state = PaymentShipmentStepState.Waiting;
            reason = PaymentShipmentStepReason.SessionLive;
            next = now + LiveDelay;
        }
        else if (target is null && lines.Own.Count == 0)
        {
            if (await SettledByOtherStepAsync(step, lines.Dropped, ct))
            {
                // Kalan ödemesi: bağlama yok, saklı karar kümenin bağlı olduğu açık dosyaya (§4.6.2). Açık dosyası kalmamış kümede düşer:
                // kapanmış dosya saklı kararla yeniden açılmaz, Bound adımda kalsa uygulanmış karar okunurdu (Karar 13).
                state = PaymentShipmentStepState.Bound;
                // (b) Kalan ödemesiyle Bound sonucunda da (kontrolcü kararı): onaydan sonra iptal edilip düşen sipariş varsa, kayıttan sonra.
                cancelled = lines.Dropped.Any(l => l.Verdict == ShippingOrderVerdict.Cancelled);
                if (SettledFile(lines.Dropped, open) is { } file)
                {
                    var stored = await ApplyStoredDecisionAsync(scope, step, customer, file, now, ct);
                    statusChanged = stored.StatusChanged;
                    // Shortage'a verilmiş saklı karar kalan kapandığı için düştü (Karar 19): "kalkınca" dalı, kümenin dosyasıyla.
                    if (stored.Lifted) (state, reason) = await AfterShortageLiftAsync(step, file, open, now, ct);
                    // Sonuç kardeş adımların bağlanmasına bağlı (kontrolcü kararı 6): erteleme, (b) bu koşuda sorulmaz.
                    else if (stored.Deferred is { } waitFor)
                        (state, next, cancelled, deferred) = (PaymentShipmentStepState.Waiting, now + RetryDelay, false, waitFor);
                }
                else
                    step.Decision = null;
            }
            else if (await RevertingBondOwnerAsync(step, lines.Dropped, ct) is { } reverting)
            {
                // Ön geçişten sonra commit eden geri alma (sınıf özeti, "Aynı müşteride önce Reverting"): bağ geri alınan adımın
                // koşusunda devredilir; NothingToBind yazılsaydı devirle bu adıma geçip boş kart sordururdu. Adım bekler.
                return await WaitBehindRevertingAsync(step, reverting, lines.Dropped.Count, transaction, now, ct);
            }
            else
            {
                // Adımın dosyası yok: saklı karar uygulanamaz, düşer; operatör seçimli kartla yeniden karar verir.
                state = PaymentShipmentStepState.NeedsDecision;
                reason = PaymentShipmentStepReason.NothingToBind;
                step.Decision = null;
            }
        }
        else
        {
            state = PaymentShipmentStepState.Bound;
            // (b) bu koşunun bağları kaydedildikten sonra okunur (aşağıda): iptal edilip düşen sipariş varsa.
            cancelled = lines.Dropped.Any(l => l.Verdict == ShippingOrderVerdict.Cancelled);

            // (c) Saklı kararın dosyası: bu koşunun bağı, yoksa adımın kurduğu bağların açık dosyası. Açık dosyası kalmamış adımda (a)'daki
            // gibi düşer: kapanmış dosya saklı kararla yeniden açılmaz, Bound adımda kalsa uygulanmış karar okunurdu (Karar 13).
            var file = target ?? NewestOwnFile(lines.Own, bondFiles);
            if (file is not null)
            {
                var stored = await ApplyStoredDecisionAsync(scope, step, customer, file, now, ct);
                statusChanged = stored.StatusChanged;
                // Shortage'a verilmiş saklı karar kalan kapandığı için düştü (Karar 19): "kalkınca" dalı, önce öbür nedenler, sonra (d).
                if (stored.Lifted)
                    (state, reason) = await AfterShortageLiftAsync(step, file, open, now, ct);
                // Sonuç kardeş adımların bağlanmasına bağlı (kontrolcü kararı 6): bu denemenin bağları kaydedilir, adım Waiting kalır,
                // karar aynı; (b) bu koşuda sorulmaz (bağlı hâl doğurur, uygulanmamış kararı uygulanmış gösterirdi: Karar 13).
                else if (stored.Deferred is { } waitFor)
                    (state, next, cancelled, deferred) = (PaymentShipmentStepState.Waiting, now + RetryDelay, false, waitFor);
                else if (await AsksThresholdAsync(step, file, open, ct))
                    (state, reason) = (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold);
            }
            else
                step.Decision = null;
        }

        await scope.RederiveAffectedAsync(ct);
        if (target is not null || state != PaymentShipmentStepState.Waiting)
            AddEvent(step, BankDecisionActions.ShipmentBound, now,
                new BoundDetails(target?.Id, lines.Bindable.Count, lines.Live, DroppedCounts(lines.Dropped)));

        if (state != step.State) step.StateChangedAt = now;
        step.State = state;
        step.Reason = reason;
        step.NextAttemptAt = next;
        step.Attempts = 0;
        step.Version++;
        await db.SaveChangesAsync(ct);

        // (b) "adım bağlandıktan sonra" (§4.6.1-5): okuyucu aynı işlemde bu koşunun bağlarını ve onay fiyatlarını görür. Soru eşiğin
        // yerine geçer; hâl ikinci kayıtla yazılır, jeton bu işlemde bir kez artar (StateChangedAt bekleyişten çıkışta yazıldı).
        if (cancelled && await CancelAfterApprovalAsksAsync(step, customer, lines.Dropped, now, ct))
        {
            state = PaymentShipmentStepState.BoundNeedsDecision;
            reason = PaymentShipmentStepReason.OrdersChanged;
            step.State = state;
            step.Reason = reason;
            await db.SaveChangesAsync(ct);
        }

        if (await CanonicalAsync(licenseId, step.CustomerKey, ct) != customer) return null;
        if (transaction is not null) await transaction.CommitAsync(ct);
        if (deferred is { } wait)
            log.LogInformation(
                "Kargo adımı {StepId}: Shortage'a verilmiş saklı karar ertelendi, sonuç kardeş adımların bağına bağlı ({PendingSteps} adımın {PendingRows} satırı bağlanmayı bekliyor); sıradaki deneme {NextAttemptAt:O}",
                step.Id, wait.PendingSteps, wait.PendingRows, step.NextAttemptAt);
        return new Run(OutcomeOf(state), licenseId, statusChanged, lines.Bindable.Count, lines.Live, lines.Dropped.Count);
    }

    /// <summary>Mod Off (§4.6.1-7): adım <c>ModeOff</c> ile bekler (<c>Waiting</c> ya da <c>Reverting</c>; geri alınan adımın kararının
    /// geri çevrilmesi de bekler), sıradaki deneme <see cref="RetryDelay"/> sonra (5 dakikalık iş onu her tıkta yeniden seçmez), jeton
    /// + 1.</summary>
    private async Task<Run> WaitModeOffAsync(
        Guid stepId, Guid licenseId, DateTimeOffset now, IDbContextTransaction? transaction, CancellationToken ct)
    {
        var step = await db.PaymentShipmentSteps.SingleOrDefaultAsync(s => s.Id == stepId, ct);
        if (step is null || step.State is not (PaymentShipmentStepState.Waiting or PaymentShipmentStepState.Reverting))
            return new Run(StepRunOutcome.Skipped, licenseId);

        step.Reason = PaymentShipmentStepReason.ModeOff;
        step.NextAttemptAt = now + RetryDelay;
        step.Version++;
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new Run(StepRunOutcome.ModeOff, licenseId);
    }

    /// <summary>
    /// Ön geçişten sonra geri alınan adımın ardında bekleme (sınıf özeti, "Aynı müşteride önce <c>Reverting</c>" ve "Yeni hâl" a;
    /// Görev 8 karşı denetiminin bulgu 1'i): adım <c>Waiting</c> kalır; neden, saklı karar ve deneme sayısı değişmez (koşu sayılmaz),
    /// sıradaki deneme <see cref="RetryDelay"/> sonra, jeton + 1. Olay yazılmaz; log yalnız adımın ve geri alınan adımın Id'sini
    /// yazar. Aynı kilit ve işlemde kaydeder, commit eder; bağ yazılmadığı için kayıttan sonraki müşteri çözümü gerekmez (sınıf özeti,
    /// "Commit": o denetim bağın dosyasıyla siparişini aynı asıl kayıtta tutar). Sonuç <see cref="StepRunOutcome.Waiting"/>.
    /// </summary>
    /// <param name="step">İzlenen adım (kilit altında yeniden okunmuş).</param>
    /// <param name="revertingId">Düşen siparişin bağını kurmuş geri alınan adım (<see cref="RevertingBondOwnerAsync"/>).</param>
    /// <param name="dropped">Düşen satır sayısı (commit sonrası log).</param>
    /// <param name="transaction">Denemenin işlemi (InMemory'de boş).</param>
    /// <param name="now">Denemenin anı.</param>
    /// <param name="ct">İptal.</param>
    private async Task<Run> WaitBehindRevertingAsync(PaymentShipmentStep step, Guid revertingId, int dropped,
        IDbContextTransaction? transaction, DateTimeOffset now, CancellationToken ct)
    {
        step.NextAttemptAt = now + RetryDelay;
        step.Version++;
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        log.LogInformation(
            "Kargo adımı {StepId}: düşen siparişin bağı geri alınan adım {RevertingStepId}'nin (ön geçişten sonra Reverting oldu); NothingToBind yazılmadı, adım bekler, sıradaki deneme {NextAttemptAt:O}",
            step.Id, revertingId, step.NextAttemptAt);
        return new Run(StepRunOutcome.Waiting, step.LicenseId, Dropped: dropped);
    }

    /// <summary>
    /// Geri alınan onayın adımı (sınıf özeti, "Geri alma"): kayıt, kayıtlı dosyalar (siparişlerden önce), kararın geri çevrilmesi
    /// (satırlardan önce), satırların bağı (kargolanmışta kalır, kapsayan adıma geçer ya da çözülür; çözülen siparişin
    /// <c>PaidPrice</c>'ı yalnız bağın zinciri yazdıysa silinir, Karar 15; devredilen bağda ilk adımın yazdığı da, kontrolcü kararı 3,
    /// Karar 15'e ek: <see cref="PaidByBondChainAsync"/>), adım <c>Closed</c>, K7, olaylar, tek kayıt; müşteri kayıttan sonra yeniden
    /// çözülür (değiştiyse boş: işlem geri alınır, deneme baştan), commit.
    /// </summary>
    private async Task<Run?> RevertAsync(SalesCommandScope scope, PaymentShipmentStep step, string customer,
        IReadOnlyDictionary<Guid, Shipment> bondFiles, IDbContextTransaction? transaction, DateTimeOffset now, CancellationToken ct)
    {
        var licenseId = step.LicenseId;
        var record = (await PaymentShipmentSteps.ShippingRecordsAsync(db, licenseId, step.PaymentId, [step.Id], log, ct))[step.Id];
        var recorded = await scope.LoadShipmentsAsync(record.EffectsNewestFirst.Select(e => e.ShipmentId), ct);
        var rows = step.Orders.Where(o => !o.Excluded).OrderBy(o => o.OrderId).ToList();
        var orders = await scope.TryLoadOrdersAsync(rows.Select(r => r.OrderId).ToList(), ct);

        // (Karar 17 c) Karar satırların bağ işinden ÖNCE: dosya kuralı bağdan bağımsızdır.
        var undo = await UndoDecisionAsync(scope, step, customer, record, recorded, now, ct);

        var own = rows.Where(r => orders.TryGetValue(r.OrderId, out var o) && SetByStep(r, o)).ToList();
        var shipped = own
            .Where(r => bondFiles.GetValueOrDefault(r.BoundShipmentId!.Value) is { Status: ShipmentStatus.Shipped })
            .Select(r => r.OrderId)
            .ToHashSet();
        var targets = await BondTargetsAsync(step, own.Where(r => !shipped.Contains(r.OrderId)).ToList(), orders, ct);
        var paidByChain = await PaidByBondChainAsync(step,
            own.Where(r => !shipped.Contains(r.OrderId) && !targets.ContainsKey(r.OrderId)).ToList(), orders, ct);
        var kept = new Dictionary<Guid, int>();
        var moved = new Dictionary<(Guid File, Guid Step), int>();
        var unbound = new Dictionary<Guid, int>();
        var movedTo = new HashSet<Guid>();
        foreach (var row in own)
        {
            var order = orders[row.OrderId];
            var file = order.ShipmentId!.Value;
            if (shipped.Contains(row.OrderId))
            {
                // Karar 16: kargolanmış dosyada bağ kalır; isteğin kalanı açık görünür (okuyucu Closed adımın bağını saymaz).
                kept[file] = kept.GetValueOrDefault(file) + 1;
                continue;
            }

            if (targets.TryGetValue(row.OrderId, out var target))
            {
                // Karar 14: bağ kapsayan en eski canlı adıma geçer; sipariş ve dosya değişmez, hedefin hâli değişmez.
                target.BoundShipmentId = order.ShipmentId;
                target.BoundSetAt = order.ShipmentSetAt;
                if (movedTo.Add(target.StepId)) target.Step.Version++;
                moved[(file, target.StepId)] = moved.GetValueOrDefault((file, target.StepId)) + 1;
                continue;
            }

            // Çözme (§4.6.5, Karar 15): damga silinmez, sunucu saatiyle ilerler; PaidPrice yalnız bağın zinciri yazdıysa silinir
            // (kontrolcü kararı 3, Karar 15'e ek: devredilen bağda ilk adımın yazdığı da; PaidByBondChainAsync).
            order.ShipmentId = null;
            order.ShipmentSetAt = scope.Now;
            scope.MarkChanged(order, OrderUnit.Shipment);
            if (paidByChain.Contains(row.OrderId))
            {
                order.PaidPrice = null;
                order.PriceSetAt = scope.Now;
                scope.MarkChanged(order, OrderUnit.Price);
            }
            unbound[file] = unbound.GetValueOrDefault(file) + 1;
        }

        // Saklı karar ve devri bekleyen seçim düşer (satır silinmez); eşik yeniden sorulmaz (Karar 17 e).
        step.Decision = null;
        step.State = PaymentShipmentStepState.Closed;
        step.Reason = null;
        step.NextAttemptAt = null;
        step.Attempts = 0;
        step.StateChangedAt = now;
        step.Version++;
        await scope.RederiveAffectedAsync(ct);
        if (undo.Files.Count > 0)
            AddEvent(step, BankDecisionActions.ShipmentDecisionReverted, now, new RevertedDetails(undo.Files));
        foreach (var (file, count) in kept)
            AddEvent(step, BankDecisionActions.ShipmentKeptShipped, now, new FileOrdersDetails(file, count));
        foreach (var ((file, to), count) in moved)
            AddEvent(step, BankDecisionActions.ShipmentBondMoved, now, new MovedDetails(file, to, count));
        foreach (var (file, count) in unbound)
            AddEvent(step, BankDecisionActions.ShipmentUnbound, now, new FileOrdersDetails(file, count));
        await db.SaveChangesAsync(ct);

        if (await CanonicalAsync(licenseId, step.CustomerKey, ct) != customer) return null;
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new Run(StepRunOutcome.Closed, licenseId, undo.StatusChanged ? customer : null,
            Unbound: unbound.Values.Sum(), Moved: moved.Values.Sum(), Kept: kept.Values.Sum(), Restored: undo.Restored);
    }

    /// <summary>
    /// Kararın geri çevrilmesi (Karar 17 c; sınıf özeti, "Geri alma" 2): adımın etkileri dosya başına (ilk görülme sırasıyla)
    /// <see cref="ShipmentDecisionEffects.Plan"/>'a verilir. Bulunmayan ya da müşterisi kilidin asıl kaydına çözülmeyen dosya (tek
    /// <see cref="CustomerIdResolver.CanonicalHexOfAsync"/>) hâlsizdir. Yazılacak hâl dosyaya konur (<c>Status</c>, <c>HeldAt</c>,
    /// <c>CommandedAt</c>), dosya değişmiş bildirilir. Sonuçlu dosyalar olayın girdisidir (durum kodu yazımdan sonraki hâl; bulunmayan
    /// dosyada boş).
    /// </summary>
    private async Task<DecisionUndoSummary> UndoDecisionAsync(SalesCommandScope scope, PaymentShipmentStep step, string customer,
        StepShippingRecord record, IReadOnlyDictionary<Guid, Shipment> recorded, DateTimeOffset now, CancellationToken ct)
    {
        if (record.EffectsNewestFirst.Count == 0) return new DecisionUndoSummary([], false, 0);

        var canonical = recorded.Count == 0
            ? new Dictionary<string, string>()
            : await customerIds.CanonicalHexOfAsync(step.LicenseId, recorded.Values.Select(s => s.CustomerId), ct);
        var lockCustomer = ShippingOrderInputs.KeyOf(customer);
        var files = new List<RevertedFile>();
        var statusChanged = false;
        var restored = 0;
        foreach (var byFile in record.EffectsNewestFirst.GroupBy(e => e.ShipmentId))
        {
            var file = recorded.GetValueOrDefault(byFile.Key);
            var current = file is not null
                          && string.Equals(ShippingOrderInputs.KeyOf(canonical[file.CustomerId]), lockCustomer, StringComparison.Ordinal)
                ? new ShipmentFileState(file.Status, file.HeldAt, file.CommandedAt)
                : null;
            var plan = ShipmentDecisionEffects.Plan(byFile.Key, current, byFile.ToList(), now);
            if (plan.Write is { } write && file is not null)
            {
                statusChanged |= file.Status != write.Status;
                file.Status = write.Status;
                file.HeldAt = write.HeldAt;
                file.CommandedAt = write.CommandedAt;
                scope.MarkShipmentChanged(file);
            }

            if (plan.Outcome is not { } outcome) continue;
            if (outcome == DecisionUndoOutcome.Restored) restored++;
            files.Add(new RevertedFile(byFile.Key, outcome.ToString().ToLowerInvariant(),
                file is null ? null : ShipmentDecisionEffects.StatusCode(file.Status)));
        }

        return new DecisionUndoSummary(files, statusChanged, restored);
    }

    /// <summary>
    /// Bağ devrinin hedefleri (Karar 14; sınıf özeti, "Geri alma" 3), sipariş başına: aynı siparişi <c>Excluded</c> olmayan ve bağsız
    /// (bağ alanları siparişin bugünkü bağı değil: boş ya da bayat) satırında taşıyan canlı (<c>Reverting</c>/<c>Closed</c> değil) başka
    /// adımların satırlarından adımın <c>CreatedAt</c>'i en eski, eşitlikte Id. Satırlar adımlarıyla birlikte izlenerek okunur: devir
    /// hedef satıra yazar ve hedefin jetonunu artırır. Aynı sipariş aynı müşteri satırıdır: kilit aynı.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, PaymentShipmentStepOrder>> BondTargetsAsync(PaymentShipmentStep step,
        IReadOnlyList<PaymentShipmentStepOrder> movable, IReadOnlyDictionary<Guid, Order> orders, CancellationToken ct)
    {
        if (movable.Count == 0) return new Dictionary<Guid, PaymentShipmentStepOrder>();

        var licenseId = step.LicenseId;
        var stepId = step.Id;
        var orderIds = movable.Select(r => r.OrderId).ToList();
        var candidates = await db.PaymentShipmentStepOrders
            .Include(o => o.Step)
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.OrderId) && o.StepId != stepId && !o.Excluded
                        && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
            .ToListAsync(ct);
        return candidates
            .Where(o => !SetByStep(o, orders[o.OrderId]))
            .GroupBy(o => o.OrderId)
            .ToDictionary(g => g.Key, g => g.OrderBy(o => o.Step.CreatedAt).ThenBy(o => o.StepId).First());
    }

    /// <summary>
    /// Çözülecek satırlardan <c>PaidPrice</c>'ı bağın zincirinin yazdığı siparişler (sınıf özeti, "Geri alma" 3; Karar 15, kontrolcü
    /// kararı 3, Karar 15'e ek; Görev 8 karşı denetiminin bulgu 2'si): siparişin fiyat damgası satırın bağ anı
    /// (<c>PriceSetAt == BoundSetAt</c>: fiyat birimini bağı kuran koşu bastı) ve <c>PaidPrice</c> ya bu satırın onay fiyatı ya da aynı
    /// bağı (aynı sipariş, <c>BoundShipmentId</c> ve <c>BoundSetAt</c>) taşıyan başka bir adım satırının onay fiyatı. Devir bağı satırdan
    /// satıra aynen yazar ve kaynak satır bağ alanlarını korur (Karar 14): zincirin her satırı bağı kuran satırın bağ alanlarını taşır,
    /// ödenen fiyatı o satırın koşusu kendi onay fiyatıyla yazdı; zincirin son halkasının onay fiyatı ondan farklı olabilir (onay 100,
    /// bağda fiyat 120 ⇒ <c>PaidPrice</c> 100; bağ onay fiyatı 120 olan adıma geçer). Hâl süzgeci yok: bağı kuran adım geri alınmış,
    /// çoğunlukla <c>Closed</c>'dur. <c>Excluded</c> satır da sayılır: zincir yalnız bağ alanlarıyla tanımlanır. Kartta seçilmeyen satır
    /// bağlanmaz ve devir almaz (bağı olmaz); aynı bağ alanlarını ancak zincirdeyken taşımış olabilir, o zaman onay fiyatı aynı
    /// kanıttır. Süzgeç yalnız kanıt düşürürdü (bayat <c>PaidPrice</c> kalırdı), yanlış eşleşmeyi önlemezdi: damga koşulu yazımı bağ
    /// anına zaten bağlar. Damgası bağ anı olmayan (push'la değişmiş, sonradan damgalanmış, önceden dolu) ya da boş <c>PaidPrice</c>
    /// sayılmaz. Zincir yalnız kendi onay fiyatı tutmayan satırlar için okunur: tek toplu sorgu (yoksa sorgu yok), izlemesiz, aynı işlem
    /// ve <c>ship</c> kilidi altında (zincirin bağ alanlarını yazan bağlama ve devir aynı müşterinin kilidini alır).
    /// </summary>
    /// <param name="step">Geri alınan adım.</param>
    /// <param name="unbinding">Çözülecek satırlar: adımın bağı, dosyası kargolanmamış, devir hedefi yok.</param>
    /// <param name="orders">Satırların siparişleri (izlenen, çözmeden önceki hâl).</param>
    /// <param name="ct">İptal.</param>
    private async Task<IReadOnlySet<Guid>> PaidByBondChainAsync(PaymentShipmentStep step,
        IReadOnlyList<PaymentShipmentStepOrder> unbinding, IReadOnlyDictionary<Guid, Order> orders, CancellationToken ct)
    {
        var stamped = unbinding
            .Where(r => orders[r.OrderId] is { PaidPrice: not null } order && order.PriceSetAt == r.BoundSetAt)
            .ToList();
        var paid = stamped.Where(r => orders[r.OrderId].PaidPrice == r.PriceAtApproval).Select(r => r.OrderId).ToHashSet();
        var chained = stamped.Where(r => !paid.Contains(r.OrderId)).ToList();
        if (chained.Count == 0) return paid;

        var licenseId = step.LicenseId;
        var stepId = step.Id;
        var orderIds = chained.Select(r => r.OrderId).ToList();
        var chain = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.OrderId) && o.StepId != stepId
                        && o.BoundShipmentId != null && o.BoundSetAt != null)
            .Select(o => new { o.OrderId, o.BoundShipmentId, o.BoundSetAt, o.PriceAtApproval })
            .ToListAsync(ct);
        foreach (var row in chained)
            if (chain.Any(c => c.OrderId == row.OrderId && c.BoundShipmentId == row.BoundShipmentId && c.BoundSetAt == row.BoundSetAt
                               && c.PriceAtApproval == orders[row.OrderId].PaidPrice))
                paid.Add(row.OrderId);
        return paid;
    }

    /// <summary>Deneme sınırı (sınıf özeti, "Deneme sınırı"): ayrı küçük yazımda, adım jetonuyla; <c>Waiting</c> ya da
    /// <c>Reverting</c> adımda (geri alınan adım da <c>RetryExhausted</c> ile bekleyen sayılır). Sayma kuralının tek yeri: geri alınan
    /// adımın ardında ertelenen adım da bununla sayılır (<paramref name="behind"/>; kontrolcü kararı 2), yalnız <c>Waiting</c>'se.
    /// Yazımın yeniden denenebilir hatası yutulur (sayı yazılmaz, <see cref="StepRunOutcome.Retried"/>), kalıcı hatası çağırana
    /// çıkar.</summary>
    /// <param name="stepId">Sayılan adım.</param>
    /// <param name="failure">Son hata; boş: müşteri her denemede kayıttan sonra başka asıl kayda çözüldü (birleştirme) ya da
    /// <paramref name="behind"/> deneme düşmesiyle bitmedi.</param>
    /// <param name="ct">İptal.</param>
    /// <param name="behind">Doluysa adım aynı müşterinin bu geri alınan adımı bitmediği için ertelendi (sınıf özeti, "Aynı müşteride
    /// önce <c>Reverting</c>"): adım artık <c>Waiting</c> değilse sayılmaz.</param>
    private async Task<StepRunOutcome> RecordFailureAsync(Guid stepId, Exception? failure, CancellationToken ct, Guid? behind = null)
    {
        var now = DateTimeOffset.UtcNow;
        var step = await db.PaymentShipmentSteps.SingleOrDefaultAsync(s => s.Id == stepId, ct);
        if (step is null || step.State is not (PaymentShipmentStepState.Waiting or PaymentShipmentStepState.Reverting)
            || (behind is not null && step.State != PaymentShipmentStepState.Waiting))
            return StepRunOutcome.Skipped;

        step.Attempts++;
        step.Version++;
        var exhausted = step.Attempts >= ExhaustAfter;
        if (exhausted) step.Reason = PaymentShipmentStepReason.RetryExhausted;
        step.NextAttemptAt = now + (exhausted ? ExhaustedDelay : RetryDelay);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
        {
            // Adıma bu arada başka bir yazım (geri alma, başka bir koşu) dokundu: sayaç bu koşuda yazılmaz, sıradaki koşu taze okur.
            log.LogWarning(
                "Kargo adımı {StepId}: deneme sayısı yazılamadı, eşzamanlı yazım (sql={SqlNumber})",
                stepId, BankPaymentDecisionService.SqlNumberOf(ex));
            return StepRunOutcome.Retried;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        if (behind is { } reverting)
            log.LogWarning(
                "Kargo adımı {StepId}: aynı müşterinin geri alınan adımı {RevertingStepId} bitmedi ({Error}, sql={SqlNumber}); bağlamadı, {Runs}. koşu sayıldı, sıradaki deneme {NextAttemptAt:O}{Exhausted}",
                stepId, reverting, failure?.GetType().Name ?? "deneme düşmesi",
                failure is null ? null : BankPaymentDecisionService.SqlNumberOf(failure), step.Attempts, step.NextAttemptAt,
                exhausted ? ", RetryExhausted" : "");
        else
            log.LogWarning(
                "Kargo adımı {StepId}: {Runs}. koşu da düştü ({Error}, sql={SqlNumber}), sıradaki deneme {NextAttemptAt:O}{Exhausted}",
                stepId, step.Attempts, failure?.GetType().Name ?? "birleştirme",
                failure is null ? null : BankPaymentDecisionService.SqlNumberOf(failure), step.NextAttemptAt,
                exhausted ? ", RetryExhausted" : "");
        return exhausted ? StepRunOutcome.Exhausted : StepRunOutcome.Retried;
    }

    /// <summary>Commit'ten sonra: durumu değişen dosyanın müşterisine etiket kuralı (hata yutulur) ve log.</summary>
    private async Task AfterCommitAsync(Guid stepId, Run run, CancellationToken ct)
    {
        if (run.StatusChangedCustomer is { } customer)
            await labels.TryApplyAndSaveByWpfCustomersAsync(run.LicenseId, WaLabelEvent.ShipmentStatusChanged, [customer], ct);
        if (run.Outcome == StepRunOutcome.Skipped) return;

        if (run.Outcome == StepRunOutcome.Closed)
            log.LogInformation(
                "Kargo adımı {StepId}: Closed — {Unbound} bağ çözüldü, {Moved} bağ devredildi, {Kept} bağ kargolanmış dosyada kaldı, {Restored} dosyada karar geri çevrildi (license={LicenseId})",
                stepId, run.Unbound, run.Moved, run.Kept, run.Restored, run.LicenseId);
        else
            log.LogInformation(
                "Kargo adımı {StepId}: {Outcome} — {Bound} sipariş bağlandı, {Live} devir bekliyor, {Dropped} düştü (license={LicenseId})",
                stepId, run.Outcome, run.Bound, run.Live, run.Dropped, run.LicenseId);
    }

    /// <summary>Satırların sınıfı (sınıf özeti, "Bir deneme"): adımın bağı, bağlanabilir, devir bekleyen sayısı ve düşenler.</summary>
    private static Lines Sort(
        IReadOnlyList<PaymentShipmentStepOrder> rows,
        IReadOnlyDictionary<Guid, Order> orders,
        IReadOnlyDictionary<Guid, StreamSession> sessions,
        IReadOnlyDictionary<string, string> canonical,
        string customerKey)
    {
        var customers = new HashSet<string>(StringComparer.Ordinal) { customerKey };
        var own = new List<Line>();
        var bindable = new List<Line>();
        var dropped = new List<Line>();
        var live = 0;
        foreach (var row in rows)
        {
            var order = orders.GetValueOrDefault(row.OrderId);
            if (order is not null && SetByStep(row, order))
            {
                own.Add(new Line(row, order, null));
                continue;
            }

            var session = order?.SessionId is { } sessionId ? sessions.GetValueOrDefault(sessionId) : null;
            var verdict = ShippingOrderFilter.Classify(
                order, session, order is null ? null : canonical.GetValueOrDefault(order.CustomerId), customers);
            switch (verdict)
            {
                case ShippingOrderVerdict.Bindable:
                    bindable.Add(new Line(row, order, verdict));
                    break;
                case ShippingOrderVerdict.Live:
                    live++;
                    break;
                default:
                    dropped.Add(new Line(row, order, verdict));
                    break;
            }
        }

        return new Lines(own, bindable, live, dropped);
    }

    /// <summary>Satırın bağı siparişin bugünkü bağı mı: adımın kurduğu bağ (§4.6.5'in eşitliği, okuyucunun <c>SetBy</c>'ı).</summary>
    private static bool SetByStep(PaymentShipmentStepOrder row, Order order) =>
        row.BoundShipmentId is not null && row.BoundShipmentId == order.ShipmentId
        && row.BoundSetAt is not null && row.BoundSetAt == order.ShipmentSetAt;

    /// <summary>Adımın kurduğu bağların açık dosyalarının en yenisi (bu koşuda bağlanan yoksa saklı kararın ve eşiğin dosyası).
    /// Kargolanmış ya da alıcı ödemeli dosya hedef olmaz (<see cref="SettledFile"/>'ın kuralı): masaüstünün kapattığı dosyayı saklı
    /// karar yeniden açmaz.</summary>
    private static Shipment? NewestOwnFile(IEnumerable<Line> own, IReadOnlyDictionary<Guid, Shipment> files) =>
        SalesCommandScope.NewestFirst(own
                .Select(l => files.GetValueOrDefault(l.Order!.ShipmentId!.Value))
                .OfType<Shipment>()
                .Where(IsOpen)
                .DistinctBy(s => s.Id))
            .FirstOrDefault();

    /// <summary>Kalan ödemesinde kümenin bağlı olduğu dosya (sınıf özeti, "Yeni hâl" a): düşenlerin siparişlerinin bağlı olduğu açık
    /// dosyaların en yenisi. Açık dosyalar siparişlerden önce izlenerek yüklendi (jeton sırası); kargolanmış ya da alıcı ödemeli dosya
    /// hedef olmaz. Düşenlerin hepsinin bağı var (<see cref="SettledByOtherStepAsync"/>).</summary>
    private static Shipment? SettledFile(IEnumerable<Line> dropped, IEnumerable<Shipment> open)
    {
        var files = dropped.Select(l => l.Order!.ShipmentId!.Value).ToHashSet();
        return SalesCommandScope.NewestFirst(open.Where(s => files.Contains(s.Id))).FirstOrDefault();
    }

    /// <summary>
    /// Saklı kararı açık dosyaya uygular (sınıf özeti, "Yeni hâl" c): kararsız adımda yazım yok. Her uygulamadan önce kalan yeniden
    /// okunur (<see cref="ShortageTracker.LiftIfSettledAsync"/>; Karar 19, Görev 6 karşı denetiminin F1'i: (a)'nın kalan ödemesi de
    /// (c) de buradan geçer): karar <c>Shortage</c>'a verilmiş ve birimlerin kalanı 0 ya da altındaysa karar düşer, uygulanmaz; sonuç
    /// <see cref="StoredDecision.Lifted"/>, "kalkınca" dalını çağıran kurar (<see cref="AfterShortageLiftAsync"/>). Okuma bu koşunun
    /// ilk kaydından önce yapılır (Karar 17 a: <see cref="ShipmentDecisionEffects.Collect"/> kayıttan önce kalır), ama izleyici adımın
    /// bellekteki satırlarını bindirir (kontrolcü kararı 4): okuyucu bu koşunun henüz kaydedilmemiş bağlarını ve onay fiyatlarını görür.
    /// Bindirmesiz okuma onaydan önce indirilip sonra yeniden artan fiyatta kalanı yüksek okur, karar uygulanır, müşteri ödediği kargoyu
    /// kapıda bir daha öderdi (Karar 19'un önlediği sonuç). Sonuç aynı ödemenin kardeş adımlarının bağlanmasına bağlıysa
    /// (<see cref="ShortageLift.Undetermined"/>; kontrolcü kararı 6) karar ne uygulanır ne düşer: sonuç <see cref="StoredDecision.Deferred"/>,
    /// ertelemeyi çağıran kurar (sınıf özeti, "Yeni hâl"). <c>normal</c>'de çekirdek koşmaz. Dosyayı çağıran seçer, yalnız açık olanı
    /// (<see cref="SettledFile"/>, <see cref="NewestOwnFile"/>); açık dosyası kalmamış adımda kararı çağıran düşürür. Açık olmayan
    /// dosyada yazmamak savunmadır:
    /// kapanmış dosya yeniden açılmaz, çekirdeğin hedefi kargolanmamış olmalı. Çekirdek koşunca
    /// <c>ShipmentDecisionApplied {decision, effects}</c>: etkiler kapsamın izlediği dosyalardan, SaveChanges'ten önce (Karar 17 a). Bir
    /// dosyanın durumu değiştiyse müşteriyi döner (commit sonrası etiket kuralı).
    /// </summary>
    private async Task<StoredDecision> ApplyStoredDecisionAsync(
        SalesCommandScope scope, PaymentShipmentStep step, string customer, Shipment file, DateTimeOffset now, CancellationToken ct)
    {
        if (step.Decision is not { } decision) return default;
        var check = await shortages.LiftIfSettledAsync(step, now, ct);
        if (check.Outcome == ShortageLift.Lifted) return new StoredDecision(null, Lifted: true);
        if (check.Outcome == ShortageLift.Undetermined) return new StoredDecision(null, Lifted: false, Deferred: check);
        if (decision == PaymentShipmentStepDecision.Normal || !IsOpen(file)) return default;

        var wire = PaymentShipmentStepRules.Wire(decision);
        var applied = await ShipmentDecisionCore.ApplyAsync(scope, customer, file, wire, ct);
        AddEvent(step, BankDecisionActions.ShipmentDecisionApplied, now, new AppliedDetails(
            wire, ShipmentDecisionEffects.ToDetails(ShipmentDecisionEffects.Collect(db, scope.TrackedShipments.Values))));
        return new StoredDecision(applied.StatusChanged ? customer : null, Lifted: false);
    }

    /// <summary>
    /// Kalkan <c>Shortage</c>'ın "kalkınca" dalı (Karar 19; sınıf özeti, "Yeni hâl"): saklı karar düştükten sonra öbür nedenler yeniden
    /// bakılır, alıcı-öder sorusu tutarsa <c>BoundNeedsDecision(RecipientPays)</c> (<see cref="ShortageTracker.AsksRecipientPaysAsync"/>;
    /// bu denemenin bellekteki bağlarıyla, kontrolcü kararı 4);
    /// yoksa (d) eşik, verilen dosyayla (kalan ödemesinde kümenin dosyası, <see cref="SettledFile"/>; değilse adımın dosyası). Dosya iki
    /// çağıranda da açıktır (<see cref="SettledFile"/> ve <see cref="NewestOwnFile"/> yalnız açık dosyayı, bu koşunun bağı açık dosyayı
    /// verir; karar düştüğü için yazılmadı): alıcı-öder sorusu izleyicinin kuralındaki gibi yalnız açık dosyada sorulur
    /// (<see cref="ShortageTracker"/>, "Kalkma").
    /// </summary>
    private async Task<(PaymentShipmentStepState State, PaymentShipmentStepReason? Reason)> AfterShortageLiftAsync(
        PaymentShipmentStep step, Shipment file, IEnumerable<Shipment> open, DateTimeOffset now, CancellationToken ct)
    {
        if (await shortages.AsksRecipientPaysAsync(step, now, ct))
            return (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.RecipientPays);
        return await AsksThresholdAsync(step, file, open, ct)
            ? (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold)
            : (PaymentShipmentStepState.Bound, null);
    }

    /// <summary>(d) Eşik (sınıf özeti, "Yeni hâl"; <see cref="PaymentShipmentStepRules.AsksThreshold"/>): karar yok ya da <c>normal</c>,
    /// dosya açık, havuz (müşteri satırının açık dosyaları ve dosya) lisansın bugünkü eşiğinde. Ayar kilitsiz okunur.</summary>
    private async Task<bool> AsksThresholdAsync(PaymentShipmentStep step, Shipment file, IEnumerable<Shipment> open, CancellationToken ct)
    {
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, step.LicenseId, ct);
        var pool = open.Append(file).DistinctBy(s => s.Id).Where(IsOpen).Sum(s => s.CumulativeAmount);
        return PaymentShipmentStepRules.AsksThreshold(step.Decision, IsOpen(file), pool, settings);
    }

    /// <summary>
    /// Kalan ödemesi (§4.6.1-5; sınıf özeti, "Yeni hâl" a): düşenlerin hepsi başka canlı adımın kurduğu bağla bağlı, o adımın satırının
    /// kaydı bu satırınkiyle aynı normalleştirilmiş kapsamda ve bu ödemenin o kapsamın bir kaydına geri alınmamış tahsisi var. Satırı
    /// kayıtsız (kart satırı) ya da siparişi bağsız olan düşen istisnayı bozar; düşen yoksa istisna yok. İzlemesiz okur.
    /// </summary>
    private async Task<bool> SettledByOtherStepAsync(PaymentShipmentStep step, IReadOnlyList<Line> dropped, CancellationToken ct)
    {
        if (dropped.Count == 0
            || dropped.Any(l => l.Row.RecordId is null || l.Order is not { ShipmentId: not null, ShipmentSetAt: not null }))
            return false;

        var licenseId = step.LicenseId;
        var stepId = step.Id;
        var paymentId = step.PaymentId;
        var orderIds = dropped.Select(l => l.Row.OrderId).ToList();
        var others = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.OrderId) && o.StepId != stepId
                        && o.RecordId != null && o.BoundShipmentId != null && o.BoundSetAt != null
                        && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
            .Select(o => new { o.OrderId, RecordId = o.RecordId!.Value, o.BoundShipmentId, o.BoundSetAt })
            .ToListAsync(ct);
        if (others.Count == 0) return false;

        var allocated = await db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && a.PaymentId == paymentId && a.ReversedAt == null)
            .Select(a => a.ExpectationId)
            .Distinct()
            .ToListAsync(ct);
        var recordIds = dropped.Select(l => l.Row.RecordId!.Value)
            .Concat(others.Select(o => o.RecordId))
            .Concat(allocated)
            .Distinct()
            .ToList();
        var scopes = (await db.PaymentRequestRecords.AsNoTracking()
                .Where(r => r.LicenseId == licenseId && recordIds.Contains(r.Id))
                .Select(r => new { r.Id, r.ScopeKey })
                .ToListAsync(ct))
            .ToDictionary(r => r.Id, r => PaymentExpectationReader.ScopeOf(r.ScopeKey));
        var paidScopes = allocated.Where(scopes.ContainsKey).Select(id => scopes[id]).ToHashSet(StringComparer.Ordinal);

        return dropped.All(l =>
            scopes.TryGetValue(l.Row.RecordId!.Value, out var scope)
            && paidScopes.Contains(scope)
            && others.Any(o => o.OrderId == l.Row.OrderId
                               && o.BoundShipmentId == l.Order!.ShipmentId
                               && o.BoundSetAt == l.Order.ShipmentSetAt
                               && scopes.TryGetValue(o.RecordId, out var otherScope)
                               && string.Equals(otherScope, scope, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Düşen siparişin bağını geri alınan bir adım mı kurdu (sınıf özeti, "Aynı müşteride önce <c>Reverting</c>" ve "Yeni hâl" a):
    /// düşenlerden bağı olan (<c>ShipmentId</c> ve <c>ShipmentSetAt</c> dolu) bir siparişin bugünkü bağı, lisansın <c>Reverting</c>
    /// hâlindeki bir adımının aynı siparişli, <c>Excluded</c> olmayan satırının bağına (<c>BoundShipmentId</c>, <c>BoundSetAt</c>)
    /// eşitse o adımın Id'si (birden çoksa en küçüğü), değilse boş. Kalan ödemesi tutmadıktan sonra, aynı kilit ve işlemde çağrılır;
    /// izlemesiz okur.
    /// </summary>
    private async Task<Guid?> RevertingBondOwnerAsync(PaymentShipmentStep step, IReadOnlyList<Line> dropped, CancellationToken ct)
    {
        var bound = dropped
            .Select(l => l.Order)
            .OfType<Order>()
            .Where(o => o.ShipmentId is not null && o.ShipmentSetAt is not null)
            .ToList();
        if (bound.Count == 0) return null;

        var licenseId = step.LicenseId;
        var orderIds = bound.Select(o => o.Id).ToList();
        var rows = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.OrderId) && !o.Excluded
                        && o.BoundShipmentId != null && o.BoundSetAt != null
                        && o.Step.State == PaymentShipmentStepState.Reverting)
            .Select(o => new { o.StepId, o.OrderId, o.BoundShipmentId, o.BoundSetAt })
            .ToListAsync(ct);
        return rows
            .Where(r => bound.Any(o => o.Id == r.OrderId && o.ShipmentId == r.BoundShipmentId && o.ShipmentSetAt == r.BoundSetAt))
            .OrderBy(r => r.StepId)
            .Select(r => (Guid?)r.StepId)
            .FirstOrDefault();
    }

    /// <summary>
    /// Onaydan sonraki iptal soruyu doğurur mu (Karar 21 b; sınıf özeti, "Yeni hâl" b): düşen iptallerden "sonra" olan (damgasız ya da
    /// adımın son kart kararından, yoksa doğuşundan sonra) bir satır kart satırıysa ya da biriminin kalanı bilinmiyor veya 0'ın
    /// altındaysa. Kalan, adımın müşterisinin kişisinin okumasından (izlemesiz, kilitsiz); çağıran bu koşunun bağlarını kaydettikten
    /// sonra, aynı işlemde çağırır: okuyucu onları ve onay fiyatlarını görür. GUID'siz yerel müşteride kişi yoktur, kalan bilinmez.
    /// </summary>
    private async Task<bool> CancelAfterApprovalAsksAsync(
        PaymentShipmentStep step, string customer, IReadOnlyList<Line> dropped, DateTimeOffset now, CancellationToken ct)
    {
        var cancelled = dropped.Where(l => l.Verdict == ShippingOrderVerdict.Cancelled).ToList();
        if (cancelled.Count == 0) return false;

        var licenseId = step.LicenseId;
        var stepId = step.Id;
        var paymentId = step.PaymentId;
        var lastCard = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.PaymentId == paymentId && e.StepId == stepId
                        && e.Action == BankDecisionActions.ShipmentDecided)
            .MaxAsync(e => (DateTimeOffset?)e.CreatedAt, ct);
        var cutoff = lastCard ?? step.CreatedAt;
        var after = cancelled.Where(l => l.Order!.CancelSetAt is not { } at || at > cutoff).ToList();
        if (after.Count == 0) return false;
        if (after.Any(l => l.Row.RecordId is null) || !PaymentPersonKey.TryParseGuid(customer, out var person)) return true;

        var read = await expectations.ReadAsync(licenseId, person, 0m, now, ct);
        return after.Any(l => read.Allocation.FirstOrDefault(r => r.RecordId == l.Row.RecordId) is not { Remaining: >= 0m });
    }

    /// <summary>Açılacak dosyanın kaynağı (§4.6.4): <see cref="SalesModeDisable"/>'ın kuralı, bağlanacak siparişlerle (yayının sahibi,
    /// yoksa siparişin kaynağı; zincir en yeniye; payı büyük olan). Bağlanabilir siparişin kaynağı ve yayını doludur.</summary>
    private async Task<Guid> OriginAsync(
        Guid licenseId, Guid proposed, IReadOnlyList<Order> orders, IReadOnlyDictionary<Guid, StreamSession> sessions,
        CancellationToken ct)
    {
        // Makine adı ve parmak izi okunmaz.
        var replicas = await db.WpfReplicas.AsNoTracking()
            .Where(r => r.LicenseId == licenseId)
            .Select(r => new SalesModeDisable.ReplicaLink(r.ReplicaId, r.PreviousReplicaId, r.LastSeenAt))
            .ToListAsync(ct);
        var linked = orders
            .Select(o => new SalesModeDisable.LinkedOrder(o.Id, proposed, sessions[o.SessionId!.Value].OwnerReplicaId,
                o.OriginReplicaId, o.Price, o.CancelledAt is not null, o.IsTentativeBackup))
            .ToList();
        return SalesModeDisable.Build([new Shipment { Id = proposed }], linked, replicas).Shipments[0].NewOriginReplicaId
               ?? throw new InvalidOperationException("Bağlanabilir siparişlerin kaynağı bilinir; açılacak dosyanın kaynağı bulunamadı.");
    }

    private async Task<string> CanonicalAsync(Guid licenseId, string customerKey, CancellationToken ct) =>
        (await customerIds.CanonicalHexOfAsync(licenseId, [customerKey], ct))[customerKey];

    /// <summary>Kargo adımının olayı (Karar 27): adım ve ödeme dolu, hareket ve müşteri boş, koşucunun aktörü; ayrıntı yalnız Id, sayı,
    /// kod ve an.</summary>
    private void AddEvent(PaymentShipmentStep step, string action, DateTimeOffset now, object details) =>
        db.BankDecisionEvents.Add(new BankDecisionEvent
        {
            Id = Guid.NewGuid(),
            LicenseId = step.LicenseId,
            CreatedAt = now,
            PaymentId = step.PaymentId,
            StepId = step.Id,
            ActorKind = BankDecisionActorKind.System,
            Surface = BankDecisionSurface.Runner,
            Action = action,
            RuleVersion = BankAutoApproveRule.Version,
            DetailsJson = JsonSerializer.Serialize(details, details.GetType(), DetailsJsonOptions),
        });

    /// <summary>Düşen sayıları nedenine göre, nedenin küçük harf koduyla (sıra nedenlerin sırası).</summary>
    private static IReadOnlyDictionary<string, int> DroppedCounts(IEnumerable<Line> dropped) =>
        dropped
            .GroupBy(l => l.Verdict!.Value)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key.ToString().ToLowerInvariant(), g => g.Count(), StringComparer.Ordinal);

    private static bool IsOpen(Shipment shipment) => shipment.Status is ShipmentStatus.Pending or ShipmentStatus.Held;

    private static StepRunOutcome OutcomeOf(PaymentShipmentStepState state) => state switch
    {
        PaymentShipmentStepState.Waiting => StepRunOutcome.Waiting,
        PaymentShipmentStepState.Bound => StepRunOutcome.Bound,
        PaymentShipmentStepState.Closed => StepRunOutcome.Closed,
        _ => StepRunOutcome.NeedsDecision,
    };

    /// <summary>Yeniden denenebilir hata (Karar 9): karar servisinin kuralı (jeton, 2601/2627/547, 1205) ve <c>ship</c> kilidinin zaman
    /// aşımı (<c>stale</c>); önerilen dosya Id'si eşzamanlı alınmışsa (<c>content-conflict</c>) yeni Id'yle yeniden denenir.</summary>
    private static bool IsRetryable(Exception ex) =>
        BankPaymentDecisionService.IsRetryable(ex)
        || ex is SalesCommandRejection { Code: SalesCommandRejection.CodeStale or SalesCommandRejection.CodeContentConflict };

    /// <summary>Bir koşunun sonucu, commit sonrası işi ve logu için.</summary>
    /// <param name="StatusChangedCustomer">Saklı kararla ya da kararın geri çevrilmesiyle bir dosyanın durumu değiştiyse müşteri
    /// (etiket kuralı).</param>
    /// <param name="Unbound">Geri almada çözülen bağ sayısı.</param>
    /// <param name="Moved">Geri almada kapsayan adıma devredilen bağ sayısı.</param>
    /// <param name="Kept">Geri almada kargolanmış dosyada kalan bağ sayısı.</param>
    /// <param name="Restored">Geri almada kararın geri çevrildiği (önceki hâline dönen) dosya sayısı.</param>
    private sealed record Run(
        StepRunOutcome Outcome, Guid LicenseId, string? StatusChangedCustomer = null, int Bound = 0, int Live = 0, int Dropped = 0,
        int Unbound = 0, int Moved = 0, int Kept = 0, int Restored = 0);

    /// <summary>Saklı karar uygulamasının sonucu (<see cref="ApplyStoredDecisionAsync"/>).</summary>
    /// <param name="StatusChanged">Bir dosyanın durumu değiştiyse müşteri (etiket kuralı).</param>
    /// <param name="Lifted">Karar <c>Shortage</c>'a verilmişti ve kalan kapandığı için uygulanmadan düştü (Karar 19): çağıran "kalkınca"
    /// dalını kurar.</param>
    /// <param name="Deferred">Karar <c>Shortage</c>'a verilmişti ve sonuç aynı ödemenin kardeş adımlarının bağlanmasına bağlı (kontrolcü
    /// kararı 6: <see cref="ShortageLift.Undetermined"/>): karar uygulanmadı ve düşmedi, çağıran ertelemeyi kurar; bekleyen bağların
    /// sayıları log içindir. Öbür sonuçlarda boş.</param>
    private readonly record struct StoredDecision(string? StatusChanged, bool Lifted, ShortageLiftResult? Deferred = null);

    /// <summary>Kararın geri çevrilmesinin sonucu (<see cref="UndoDecisionAsync"/>): olayın dosyaları, bir dosyanın durumu değişti mi
    /// (etiket) ve dönen dosya sayısı.</summary>
    private sealed record DecisionUndoSummary(IReadOnlyList<RevertedFile> Files, bool StatusChanged, int Restored);

    /// <summary><c>ShipmentDecisionReverted</c> olayının <c>DetailsJson</c>'ı (Karar 17 d): durumu bir etkiyle değişmiş dosyalar.</summary>
    private sealed record RevertedDetails(IReadOnlyList<RevertedFile> Files);

    /// <summary><see cref="RevertedDetails"/>'in dosyası: Id, sonuç (<c>restored</c>, <c>kept</c>, <c>shipped</c>) ve geri
    /// çevirmeden sonraki durum (küçük harf kod; bulunmayan dosyada boş).</summary>
    private sealed record RevertedFile(Guid Id, string Outcome, string? Status);

    /// <summary><c>ShipmentUnbound</c> ve <c>ShipmentKeptShipped</c> olaylarının <c>DetailsJson</c>'ı: bağın dosyası ve sipariş
    /// sayısı.</summary>
    private sealed record FileOrdersDetails(Guid ShipmentId, int Orders);

    /// <summary><c>ShipmentBondMoved</c> olayının <c>DetailsJson</c>'ı (Karar 14): devredilen bağın dosyası, hedef adım ve sipariş
    /// sayısı.</summary>
    private sealed record MovedDetails(Guid ShipmentId, Guid ToStepId, int Orders);

    /// <summary>Bir satır, siparişi (bulunmadıysa boş) ve süzgecin sınıfı (adımın bağında boş).</summary>
    private sealed record Line(PaymentShipmentStepOrder Row, Order? Order, ShippingOrderVerdict? Verdict);

    /// <summary>Satırların sınıfı: adımın bağı, bağlanabilir, devir bekleyen sayısı ve düşenler.</summary>
    private sealed record Lines(IReadOnlyList<Line> Own, IReadOnlyList<Line> Bindable, int Live, IReadOnlyList<Line> Dropped);

    /// <summary><c>ShipmentBound</c> olayının <c>DetailsJson</c>'ı: bu koşuda bağlanan dosya (yoksa boş), bağlanan ve devir bekleyen
    /// sayıları, düşenler nedenine göre (küçük harf kod → sayı).</summary>
    private sealed record BoundDetails(Guid? ShipmentId, int Bound, int Live, IReadOnlyDictionary<string, int> Dropped);

    /// <summary><c>ShipmentDecisionApplied</c> olayının <c>DetailsJson</c>'ı (Karar 17 a): uygulanan karar (kebab) ve dosyalardaki
    /// etkiler (<see cref="ShipmentDecisionEffects.ToDetails"/>).</summary>
    private sealed record AppliedDetails(string Decision, IReadOnlyList<ShipmentDecisionEffects.EffectDetails> Effects);
}
