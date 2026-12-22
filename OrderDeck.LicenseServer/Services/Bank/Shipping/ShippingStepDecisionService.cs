using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Controllers.Panel;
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

/// <summary>Kartta seçilen sipariş (<see cref="ShippingDecideInput.Orders"/>): Id ve jeton (<c>SyncVersion</c>; canlı siparişte
/// okunmaz).</summary>
public sealed record ShippingOrderToken(Guid Id, int Version);

/// <summary>Kararın girdisi (<see cref="ShippingStepDecisionService.DecideAsync"/>).</summary>
/// <param name="Decision">Karar.</param>
/// <param name="StepVersion">Adımın jetonu.</param>
/// <param name="ShipmentVersion">Seçimsiz nedende adımın dosyası varsa zorunlu; seçimli nedende okunmaz.</param>
/// <param name="RequestId">İstek kimliği (boş olamaz).</param>
/// <param name="Orders">Seçimli nedende zorunlu (boş liste geçerli), seçimsiz nedende boş olmalı (yok).</param>
/// <param name="UserAgent">İstemcinin <c>User-Agent</c>'ı: yalnız yanıtın <c>Pool</c>'unun kapsamı
/// (<see cref="PersonThresholdPool.ShowsPerson"/>); kararı değiştirmez. Null: satır kapsamı.</param>
public sealed record ShippingDecideInput(
    PaymentShipmentStepDecision Decision, int StepVersion, int? ShipmentVersion, Guid RequestId, IReadOnlyList<ShippingOrderToken>? Orders,
    string? UserAgent = null);

/// <summary>Kararın sonucunun türü (<see cref="ShippingStepDecisionService.DecideAsync"/>): uç onu HTTP yanıtına çevirir.</summary>
public enum ShippingDecideKind
{
    /// <summary>Karar yazıldı ya da aynı <c>requestId</c>'nin ilk yanıtı (200).</summary>
    Ok,

    /// <summary>Adım bu lisansta yok (404).</summary>
    NotFound,

    /// <summary>Adım karar beklemiyor, jeton ya da dosyanın sürümü tutmuyor, seçim aday kümesinin alt kümesi değil, kalan kapandı
    /// (Karar 20), küme boşaldı (<c>NothingToBind</c>), seçimsiz nedende kalan yokken (dosya yok ya da kapanmış) kümenin bir
    /// siparişinin bağı geri alınan adımın (devir bekleniyor, yazım yok; Belirsiz kartta da: kontrolcü kararı 10) ya da iki denemede de
    /// eşzamanlı yazım (409 <c>stale</c>). Bu devir beklemesine düşmeyen <c>Shortage</c> okumasının devir bekleyen bağı (okumanın bir
    /// siparişi, kümenin dışında da, geri alınan adımın bağında; kontrolcü kararı 11) stale değildir, Belirsiz'dir: karar saklanır ya da
    /// <see cref="SiblingPending"/>.</summary>
    Stale,

    /// <summary>Satış senkronu kapalı (409 <c>mode-off</c>).</summary>
    ModeOff,

    /// <summary>Seçimli nedende <c>orderIds</c> yok, yinelenen ya da boş Id, aday tavanı aşımı (400 <c>invalid-request</c>).</summary>
    InvalidRequest,

    /// <summary>Nedene uymayan karar (400 <c>invalid-decision</c>).</summary>
    InvalidDecision,

    /// <summary>Seçimsiz nedende <c>orderIds</c> (400 <c>orders-not-allowed</c>).</summary>
    OrdersNotAllowed,

    /// <summary><c>Shortage</c> kararının sonucu aynı ödemenin kardeş adımlarının bağlanmasına ya da okumanın bir siparişinin geri alınan
    /// adımın koşusundaki bağ devrine bağlı (Belirsiz; kontrolcü kararı 6, 11) ve karar saklanamıyor: adım bağlı
    /// (<c>BoundNeedsDecision(Shortage)</c>: bağlı adım saklı karar tutmaz) ya da bağsız adımın kalanı (bağlanabilir ya da yayın devri
    /// bekleyen satırı) yok (saklanan karar koşucuda düşebilirdi; kontrolcü kararı 6 inceltmesi, 10; Karar 22'nin kod listesinden bilinçli
    /// sapma, devirde de): 409 <c>sibling-pending</c>, yazım yok. Metin "henüz bağlanmadı" der; devirde bağ vardır ama devredilmektedir
    /// (B-W1 notu).</summary>
    SiblingPending,
}

/// <summary>Kararın sonucu; <paramref name="Result"/> yalnız <see cref="ShippingDecideKind.Ok"/>'ta dolu.</summary>
public sealed record ShippingDecideReply(ShippingDecideKind Kind, ShippingDecideResultDto? Result);

/// <summary>
/// Masaüstünün kargo kararı ve sipariş seçimi (banka havalesi spec'i 2026-10-10 §4.6.2 "Karar" ve "Sipariş seçimi", §6 <c>decide</c>;
/// S3d planı Görev 11, Karar 13, 17 a/d, 18, 20-23). Kümeyi bağlar ve kararı aynı işlemde uygular; komut hattının dışında, koşucunun
/// çekirdekleriyle (<see cref="ShipmentBindCore"/>, <see cref="ShipmentDecisionCore"/>; bağlama <see cref="ShippingStepBinding"/>'te
/// koşucuyla ortak). Soruların bayrağına ve bağlantı durumuna bakmaz (§2.7: üç hâlde açık).
///
/// <para><b>Sıra.</b> Ön denetim izlemesiz ve yalnız erken çıkıştır: adım (lisansın değilse <see cref="ShippingDecideKind.NotFound"/>),
/// aynı <c>requestId</c>'nin <c>ShipmentDecided</c> olayı (bu adımın) ⇒ 200 ve ilk yanıt (önce adım, sonra olay; S3a Karar 6), mod
/// (Off ⇒ <see cref="ShippingDecideKind.ModeOff"/>), hâl <c>NeedsDecision</c>/<c>BoundNeedsDecision</c> ve jeton (değilse
/// <see cref="ShippingDecideKind.Stale"/>: <c>Waiting</c> adımı koşucu zaten bağlayacak, <c>Reverting</c>'te geri alınmış ödemenin
/// siparişi bağlanırdı), geçerlilik (aşağıda). Sonra tek işlem: mod kilitli okunur (<see cref="ReadCommittedLock"/>, yazımdan önce;
/// Off ⇒ yazım yok), müşteri asıl kayda çözülür, yalnız adımın kendi müşteri satırının <c>ship</c> kilidi alınır
/// (<see cref="SalesCommandLock.ShipmentResource"/>; koşucu ve <c>attach-shipment</c>'la aynı sıra), adım satırlarıyla izlenerek yeniden
/// okunur: aynı isteğin olayı ⇒ 200 ve ilk yanıt; hâl ya da jeton tutmazsa <see cref="ShippingDecideKind.Stale"/>, yazım yok ("Evet",
/// iş ve geri alma <c>ship</c> kilidi almaz: jetonun asıl değeri bu okumadandır); müşteri yeniden çözülür. Kendi yazımından sonraki
/// okumalar düz RCSI'dır, kilitli okuma yazımdan sonra çağrılmaz (1205).</para>
///
/// <para><b>Geçerlilik (§4.6.2).</b> <see cref="PaymentShipmentStepRules.AllowedDecisions"/>: eşikte <c>ship-now</c> ve <c>hold</c>,
/// seçimli nedende boş seçimde yalnız <c>normal</c>, öbür nedenlerde <c>normal</c>, <c>hold</c>, <c>recipient-pays</c>; seçimsiz
/// nedende boş seçim anlamsızdır (kontrolcü notu xi). Seçimli nedende (<see cref="PaymentShipmentStepRules.IsSelective"/>)
/// <c>orderIds</c> zorunlu (boş liste geçerli), seçimsiz nedende gelirse <see cref="ShippingDecideKind.OrdersNotAllowed"/>;
/// yinelenen ya da boş Id ve <see cref="SalesCommandService.MaxSetOrders"/>'ı aşan liste <see cref="ShippingDecideKind.InvalidRequest"/>.
/// Sunucuda "hepsi" parametresi yoktur.</para>
///
/// <para><b><c>Shortage</c> kalanı yeniden okunur (Karar 20; kontrolcü kararı 6 inceltmesi, 10).</b> Kilit altında, yazımdan önce
/// <see cref="ShortageTracker.LiftIfSettledAsync"/> izlenen adımla (adımın bağsız satırları da öngörülür). Kapandı: izleyici adımı
/// kaldırdı, yazım commit edilir, kalkan bağsız adım tetiğe girer, yanıt <see cref="ShippingDecideKind.Stale"/>, <c>LastRequestId</c> ve
/// <c>ShipmentDecided</c> yazılmaz (ekrandaki eski karar uygulanmaz). Açık: aşağıdaki gibi. Belirsiz (bekleyen bağ, kardeşin ya da
/// adımın kendi bağsız satırının, sonucu değiştirir; ya da okumanın bir siparişi geri alınan adımın bağında ve kalan kesin Açık değil:
/// sonuç bağ devrine bağlı, kontrolcü kararı 11; izleyici hiçbir şey yazmadı): akış dosya adımından, devir beklemesinden (yanıt
/// <see cref="ShippingDecideKind.Stale"/>) ve kapanmış dosya kuralından geçer ("Seçimsiz neden"); yazım noktasında bağsız
/// <c>NeedsDecision(Shortage)</c>'ın kararı, kümenin kalanı (bağlanabilir ya da yayın devri bekleyen satırı) varsa uygulanmaz ve
/// kaldırılmaz, saklanır (adım <c>Waiting</c>; donmuş kümede devredilmemiş yayının siparişi varsa Karar 23'ün canlı kuralıyla neden
/// <c>SessionLive</c>, sıradaki deneme kararın anı + <see cref="PaymentShipmentStepRunner.LiveDelay"/>: koşucuda da canlı önce gelir;
/// yoksa neden boş, sıradaki deneme kararın anı; koşucu bağlayıp kontrolcü kararı 6'nın ertelemesiyle olgu üzerinden karar verir).
/// Bağlı <c>BoundNeedsDecision(Shortage)</c> ve kalansız bağsız adım ise <see cref="ShippingDecideKind.SiblingPending"/> (409
/// <c>sibling-pending</c>): yazım, olay ve <c>LastRequestId</c> yok. Bağlı adım saklı karar tutmaz (Karar 13: uygulamak sıraya bağlı
/// sonuç verirdi). Kalansız bağsız adımda saklama bir şey kazandırmaz (kontrolcü kararı 10): koşucunun (a) ve (c) yolları (kalan ödemesi,
/// saklı kararın dosyası; <see cref="PaymentShipmentStepRunner"/>, "Yeni hâl") <c>decide</c>'ın dosya yolunun alt kümesini uygular,
/// kardeş bağlandıktan sonra yeniden denenen karar dosya yolundan verilir; saklanan karar ise kümenin açık dosyası yoksa (kalansız alıcı
/// ödemeli dosya) ya da kalan ödemesi tutmazsa (açık dosyada başka adımın bağı ve onaydan sonraki iptal: adım <c>NothingToBind</c>'e
/// düşer) koşucuda düşerdi. Düşenlerden biri geri alınan adımın bağındaysa koşucu kararı tutar (<c>WaitBehindRevertingAsync</c>),
/// devirden sonra açık dosyada uygular: istisna orada da zararsızdır, 409 yeniden denenir. Kalansız adım bekleyen bağ üretmez (satırları
/// öngörülü okumanın bindirmesinde bugünkü değerleriyle vardır, yalnız bekleyen değildir): iki kart birbirini bekletemez, ilerleme
/// kardeşin bağlanmasına bağlıdır (takılan kardeş: <see cref="ShortageTracker"/>, "Kardeş adımlar", bilinen bekleme 5). Bu, Karar 22'nin
/// kod listesinden bilinçli sapmadır (kontrolcü kararı 6 inceltmesi, 10); B-W1 <c>sibling-pending</c>'i bağlı ve bağsız kartta tanımalı
/// (bugün istemci yok).</para>
///
/// <para><b>Seçimli neden (§4.6.2 "Sipariş seçimi"; Karar 23).</b> Dosya yolu yoktur: donmuş kümenin başka adımca (ya da devirle bu
/// adıma geçmiş bağla) bağlı ya da kargolanmış olması erken çıkış değildir, <c>shipmentVersion</c> okunmaz. Dosyalar siparişlerden önce
/// yüklenir (jeton sırası), sonra aday kümesi aynı koddan, kilit altında (<see cref="ShippingStepCandidates.LoadAsync"/>; H4): seçim
/// onun alt kümesi olmalı, devredilmiş yayının siparişinde sürüm (<c>SyncVersion</c>) tutmalı (canlıda bakılmaz), <c>blocked</c> seçilemez;
/// değilse ya da aday sayısı tavanı aşıyorsa <see cref="ShippingDecideKind.Stale"/>. Yazım: kendi satırının seçilenleri adımın
/// satırlarına (yoksa eklenir), onay fiyatı decide anındaki fiyat, var olan donmuş satırınki de (Ç11); adımın kendi bağını taşıyan
/// satırın (<c>SetBy</c> eşitliği) onay fiyatı korunur (kontrolcü notu vii: geri almanın <c>PaidPrice</c> zinciri onu okur; adaylar
/// bağsız olduğu için bu yolda doğmaz, bekçidir); yeni satırın <c>RecordId</c>'si onayda seçilen kayıtlardan (Karar 1) siparişi içeren
/// en yenisi, yoksa boş. Aday olup seçilmeyen donmuş satır <c>Excluded</c> (silinmez); aday olmayan donmuş satır ve adımın bağladığı satır
/// olduğu gibi kalır. Kişinin başka müşteri satırının seçilenleri o satırın bu ödemeye ait yeni adımına saklanan kararla yazılır
/// (<c>Waiting</c>, sıradaki deneme kararın anı, canlı siparişi varsa <c>SessionLive</c> ve <see cref="PaymentShipmentStepRunner.LiveDelay"/>;
/// tekil indeks eşzamanlı ikinci kararda 2601 verir: yeniden denemede o satır <c>blocked</c>'dır, 409 <c>stale</c>); koşucu onu o
/// satırın kilidiyle bağlar. Kendi satırının bağlanacaklarından biri canlıysa hiçbir şey bağlanmaz: karar ve seçim saklanır
/// (<c>Waiting</c>/<c>SessionLive</c>). Değilse seçilenler bağlanır, karar seçimin bağlandığı dosyaya uygulanır, adım <c>Bound</c>; boş
/// seçimde (ya da yalnız başka satırdan seçimde) bağlama yok, adım <c>Bound</c> (Karar 13).</para>
///
/// <para><b>Seçimsiz neden (Karar 23; kontrolcü kararı 7, 10).</b> Donmuş küme koşucunun süzgecinden geçer
/// (<see cref="ShippingOrderFilter.Classify"/>; aynı girdiler, <see cref="ShippingOrderInputs"/>). <i>Kalan</i>: adımca bağlı olmayan,
/// bağlanabilir ya da yayın devri bekleyen (devredilmemiş yayının) satır; Karar 23'ün "devir bekleyen"i yayın devridir. Karar 14'ün bağ
/// devri (siparişin bugünkü bağı geri alınan adımın satırında) kalan değildir: <c>decide</c> onu bağlayamaz, hedef dosyası yoktur.
/// <i>Dosya yolu</i>: kümenin bir kısmı bir adımın bağıyla bağlıysa (adımın kendi bağı ya da başka canlı adımın satırının bağı
/// siparişinkine eşit) karar adımın dosyasına verilir. Dosya listenin <c>shipment</c>'ıyla tek kuraldır (Karar 22;
/// <see cref="PaymentShipmentSteps.StepFilesAsync"/> ve <see cref="PaymentShipmentSteps.StepFile"/>: kurduğu bağların dosyaları, yoksa
/// kümenin bugünkü dosyaları; açık olanların en yenisi, yoksa en yenisi): masaüstü sürümü listeden alır, ayrı seçim ayrışınca kart her
/// denemede 409 <c>stale</c> alır, listede takılı kalırdı. <c>shipmentVersion</c> zorunlu ve eşit, değilse
/// <see cref="ShippingDecideKind.Stale"/>. <i>Devir beklemesi</i> (Karar 14; kontrolcü kararı 10): sürüm denetiminden sonra, kapanmış
/// dosya kuralından ve Belirsiz'den önce (Belirsiz kartta da yanıt <c>stale</c>); kalan yoksa, dosya yoksa ya da kapanmışsa ve kümenin
/// bir siparişinin bugünkü bağı <c>Reverting</c> bir adımın <c>Excluded</c> olmayan satırının bağıysa (koşucunun kilit altındaki
/// tamamlayıcısıyla ortak kural, <see cref="ShippingStepBinding.RevertingBondOwnerAsync"/>) bağ o adımın koşusunda kapsayan canlı adıma
/// (çoğunlukla bu adıma) devredilir, adım açık dosyada bağ alabilir, kararın dosyası değişir: karar devirden sonra dosya yolundan
/// verilir (Karar 14: <c>NeedsDecision</c> hedefi seçimsiz nedende dosya yolundan karar verir), yanıt
/// <see cref="ShippingDecideKind.Stale"/>, yazım, olay ve <c>LastRequestId</c> yok. Beklenmeseydi dosyasız kartta <c>NothingToBind</c>
/// yazılır, kart seçimli olur, devredilen bağın dosyasına seçimsiz karar verilemezdi; kapanmış dosyalı kartta kapanmış dosya kuralı
/// işler (alıcı ödemeli dosyaya karar uygulanır, kargolanmışta adım <c>Bound</c>, 200 <c>shipped</c>), sonuç geri alınan adımın
/// karardan önce mi sonra mı koştuğuna bağlı kalırdı. Kalan varken ya da dosya açıkken beklenmez: karar
/// kalanın dosyasına ya da açık dosyaya iner, U12 açık devir dosyasını da kapsar (<c>Shortage</c>'ın devir bağımlılığını izleyicinin
/// Belirsiz'i taşır: <see cref="ShortageTracker"/>, "Devir bekleyen bağ"; kontrolcü kararı 11). Takılan geri alınan adım kartı bilinen
/// bekleme 5 gibi bekletir (görünürlük geri alınan adımın <c>RetryExhausted</c>'ı). Koşucunun ön geçişi <c>decide</c>'da yoktur (istek
/// içinde koşucu koşmaz, Karar 7); geri
/// almanın commit sonrası tetiği adımı saniyeler içinde koşturur. Kalan pencere koşucununkiyle aynıdır: bu denetimden sonra commit eden
/// geri alma beklemeyi kaçırır (dosyasız kart <c>NothingToBind</c> ve devirle seçimli karta varır, Karar 14'ün seçimli hedefi;
/// kapanmış dosyalı kartta kapanmış dosya kuralı işler). <i>Kapanmış dosya</i> (§4.6.2; kontrolcü kararı 7, 10): dosya açık değilse
/// (kargolanmış ya da alıcı ödemeli) ve kalan varsa karar ona yazılmaz: Karar 23'ün kalanı bağlanır, karar ve eşik bağla birlikte
/// kalanın dosyasına (bağın hedefi) iner, U12 oradan yayılır, yanıtın dosyası listedekinden farklıdır; canlı kalanda karar saklanır,
/// koşucu devirde aynı hedef kuralıyla uygular (Karar 23'ün canlı parantezi). Koşucunun (c)'si kapanmış dosyaya saklı karar yazmaz,
/// işin kapanış kuralı alıcı ödemeli dosyayı da kapalı sayar: karar kapanmış dosyaya inseydi masaüstünün "Alıcı öder"i ezilir, karar
/// kalana ulaşmaz, eşik sorulmaz, sonuç dosyanın türüne, en yeni kapalı dosyanın yaşına ve kararın yayın devrinden önce mi sonra mı
/// verildiğine bağlı kalırdı. Erken çıkılsaydı adım <c>Bound</c> olur, koşucu da iş de <c>Bound</c> adımı işlemez: ödenmiş kalan hiçbir
/// listede görünmeden bağsız kalırdı (§4.6.6-6). Kalansız kargolanmış dosyada adım <c>Bound</c>, 200 <c>shipped</c> (kontrolcü notu v:
/// koşucunun kapanmış dosya kuralıyla hizalı, adımın kararı yazılmaz, yanıtın kararı boş: uygulanmamış karar uygulanmış okunmaz ve
/// masaüstü bayrağı kurmaz). Kalansız alıcı ödemeli dosyaya karar uygulanır (insan kararı: operatör dosyayı ve sürümünü listede gördü,
/// ikinci dosya doğmaz; koşucunun saklı kararı orada düşer, bilinçli fark); bağlı kartın <c>Threshold</c>, <c>Shortage</c> ya da
/// <c>RecipientPays</c> sorusunda sonuç 5 dakikalık işin zamanlamasına bağlıdır: iş önce koşarsa adım <c>Bound</c> olur, karar
/// uygulanmaz (kontrolcü kararı 5: iş alıcı ödemeli dosyayı kapalı sayar), <c>decide</c> önce gelirse karar alıcı ödemeli dosyaya
/// uygulanır. Belgeli iki bağımlılık: (yaş) adımın dosyalarından hiçbiri açık değilse liste ve <c>decide</c> en yenisini seçer; kalansız
/// kümede kargolanmış ve alıcı ödemeli dosya birlikteyse sonuç (200 <c>shipped</c> ya da alıcı ödemeli dosyaya karar) en yeni dosyanın
/// türüne bağlıdır. (sıra) Adımın kendi bağı kapanmış dosyadayken kalanı <c>decide</c>'dan önce "Elle gir" ya da başka bir adım alırsa
/// küme kalansızdır, karar listenin dosyasına iner (alıcı ödemeli dosya <c>Held</c> olur, kargolanmışta 200 <c>shipped</c>); alınmazsa
/// kalanın dosyasına (Görev 11 M2 kabulü: operatör listede gördüğü dosyaya karar verir; kendi bağı olan adımın dosyaları yalnız kendi
/// bağlarınınkidir). Kural kilit altında yüklenmiş, sürümü listeyle denetlenmiş dosyanın durumuna bakar: durumu değiştiren yazarlar
/// (<c>shipment-decision</c>, koşucunun geri çevirmesi) aynı <c>ship</c> kilidini alır; mod On'daki açılış penceresi gönderimi damgasız
/// dosyanın <c>Status</c>'unu bu kilidi almadan yazar, sürüm jetonuyla zararsızdır. <i>Sonra</i>: bağlanacaklardan biri canlıysa karar
/// saklanır (<c>Waiting</c>/<c>SessionLive</c>). Bağlanabilir ve adımca bağlı hiçbir sipariş kalmadıysa (geri alınan adımın bağı
/// yukarıda beklendi; iptal, "Elle gir", silinme) karar uygulanmaz, adım <c>NeedsDecision(NothingToBind)</c>, kararı düşer, yazım commit
/// edilir, <see cref="ShippingDecideKind.Stale"/>, <c>LastRequestId</c> ve olay yok. Bağlanabilir ya da adımca bağlı sipariş varsa
/// bağlanabilir kalan bağlanır (hepsi bağlıysa bağlama yok), karar dosya yolunun dosyasına (yoksa ya da dosya kapanmışken kalan varsa
/// bağın hedefine) uygulanır, adım <c>Bound</c>.</para>
///
/// <para><b>Karar ve eşik.</b> <c>normal</c> çekirdeği çağırmaz (<c>Held</c> dosya <c>Held</c> kalır, §4.6.6-5); öbürleri
/// <see cref="ShipmentDecisionCore.ApplyAsync"/>'le (U12: hedef açıksa müşterinin öbür açık dosyaları da). Eşik yalnız <c>normal</c>
/// kararda, bağlamadan sonra sorulur (<see cref="PaymentShipmentStepRules.AsksThreshold"/>; yeni bağ olmasa da: koşucunun iptal sorusu
/// eşiğin üstüne yazar, kontrolcü notu iii): havuz eşikteyse <c>BoundNeedsDecision(Threshold)</c>. <c>Threshold</c> kararı aynı işlemde
/// müşteri satırının öbür <c>Threshold</c> adımlarını <c>Bound</c> yapar (jeton + 1; eşik havuz başınadır). Her başarılı karar adımın
/// <c>Decision</c>'ını izlenen satıra yazar (Karar 13: <c>Waiting</c>'te saklı, bağlı hâlde uygulanmış; kalansız kargolanmış dosya
/// hariç).</para>
///
/// <para><b>Olay (Karar 17 a/d, 18, 21 a, 27).</b> <c>ShipmentDecided</c>: adım ve ödeme dolu, hareket ve müşteri boş, aktör uçtan
/// (<see cref="BankActor"/>), <c>ReasonCode</c> yanıtlanan nedenin enum adı (koşucunun saklı <c>Shortage</c> kararı kuralı onu okur),
/// <c>RequestId</c>. <c>DetailsJson</c> (Web, yalnız Id, tutar, kod ve an): <c>decision</c> (kebab), <c>reason</c> (yanıtlanan, küçük
/// harf), <c>payment</c>; seçimsiz kararda <c>debt</c> ve <c>fee</c> seçimin güncel borcu ve etkin ücreti (Görev 10'un birim kuralı,
/// <see cref="ShortageTracker.SelectionDebtAsync"/>), <c>shortBy</c> borç sıfırdan büyükse borç (soru 7 = 1: S5 <c>Waived</c>'ı
/// buradan kurar), <c>difference</c> boş (fark yalnız kart kararında doğar); kart kararında <c>debt</c> seçilen kümenin borcu (farka
/// giren ürünler + bugünkü ayarla <c>FeeToRequest</c>; ücret satırı ve <c>paidRequest</c> hariç, sayılan ürün yoksa ücret yok),
/// <c>fee</c> o ücret, <c>shortBy</c> borç ödemeden büyükse farkı, <c>difference</c> ham fark (ödeme − borç), <c>shownDifference</c>
/// ödeme düzeyinde (ödeme − bu ödemenin geri alınmamış tahsisleri − ödemenin canlı adımlarının en yeni kart kararlarının, tahsis
/// kayıtlarında olmayan sayılan siparişlerinin kart başına borcu; yalnız kart kararında yazılır, Onaylananlar onu okur); <c>orders</c>
/// (kartta seçilenler decide fiyatıyla ya da donmuş küme onay fiyatıyla, farka girip girmediği); <c>stored</c>, <c>shipped</c>;
/// <c>effects</c> kapsamın değiştirdiği dosyaların önce/sonra hâli (<see cref="ShipmentDecisionEffects.Collect"/>, ilk kayıttan önce;
/// saklanan ve değişmeyen kararda boş); <c>recipientPaysFlagBefore</c> yalnız uygulanan ya da saklanan <c>recipient-pays</c>'te, kişinin
/// alıcı-öder bayrağının yazımdan önceki değeri (Karar 6'nın okuması; 200 <c>shipped</c>'de yazılmaz: masaüstü bayrağı kurmaz);
/// <c>response</c> müşteri anahtarsız yanıt (aynı <c>requestId</c>'nin ilk yanıtı buradan; müşteri satırı adımın asıl kaydından). Soru
/// 7 = 1'in S3d hâli: <c>Shortage</c>'ın <c>hold</c>'u da <c>recipient-pays</c>'i de tahsis ve kapanış yazmaz, kalan açık kalır
/// (Karar 18). "Kart kararı" yalnız gösterilen farkın okumasında daraltılır (<c>shownDifference</c> taşıyan olay); koşucunun Karar 21
/// (b) sınırı her <c>ShipmentDecided</c>'ı sayar, seçimsiz kararın olayı da o sınırı ilerletir (daraltılmadı). Bağlama ayrıca
/// <c>ShipmentBound</c> yazmaz: bağın izi bu olayın <c>effects</c>'i ve satırların bağ alanlarıdır.</para>
///
/// <para><b>Commit.</b> Kayıttan sonra, commit'ten önce müşteri bir kez daha çözülür: değiştiyse işlem geri alınır, izleyici temizlenir
/// (<see cref="ShipmentDecisionEffects.Collect"/>'in özgün değerleri de), deneme baştan. Commit'ten sonra dosyanın durumu değiştiyse
/// <c>ShipmentStatusChanged</c> etiket kuralı (komut hattıyla eşlik; hata yutulur), saklanan karar ve yeni adımlar için tetik
/// (<see cref="ShippingStepTrigger"/>). Çakışmada (jeton, 1205, yeni adım tekilinde 2601, kilit zaman aşımı, önerilen dosya Id'si) bir
/// kez baştan, ikincide <see cref="ShippingDecideKind.Stale"/>. Bağlam istekle paylaşılır: her deneme izleyiciyi temizleyerek başlar.
/// Log yalnız sayı ve Id yazar.</para>
/// </summary>
public sealed class ShippingStepDecisionService(
    LicenseDbContext db,
    ShipmentAmountDeriver shipmentAmounts,
    SessionReleaser releaser,
    CustomerIdResolver customerIds,
    ShippingStepCandidates candidates,
    ShortageTracker shortages,
    LabelRuleApplier labels,
    ShippingStepTrigger trigger,
    PersonThresholdPool thresholdPool,
    ILogger<ShippingStepDecisionService> log)
{
    /// <summary>Çakışmada deneme sayısı: bir kez baştan.</summary>
    private const int Attempts = 2;

    /// <summary>Olayın <c>DetailsJson</c>'ı (karar servisinin biçimi).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Masaüstünün kararı (sınıf özeti).</summary>
    /// <param name="licenseId">Banka lisansı (panel lisansı).</param>
    /// <param name="stepId">Adım.</param>
    /// <param name="input">Karar, jetonlar, istek kimliği ve seçim.</param>
    /// <param name="actor">Çağıran (<see cref="BankActor.From"/>).</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    public async Task<ShippingDecideReply> DecideAsync(Guid licenseId, Guid stepId, ShippingDecideInput input, BankActor actor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(actor);

        // Ön denetim (izlemesiz, yalnız erken çıkış): önce adım, sonra aynı isteğin olayı (S3a Karar 6), mod, hâl ve jeton, geçerlilik.
        var head = await db.PaymentShipmentSteps.AsNoTracking()
            .SingleOrDefaultAsync(s => s.LicenseId == licenseId && s.Id == stepId, ct);
        if (head is null) return Reply(ShippingDecideKind.NotFound);
        if (await ReplayAsync(head, input.RequestId, ct) is { } replay) return replay;
        if (await ModeAsync(licenseId, locked: false, ct) != SalesSyncMode.On) return Reply(ShippingDecideKind.ModeOff);
        if (!Asking(head) || head.Version != input.StepVersion) return Reply(ShippingDecideKind.Stale);
        if (Invalid(head, input) is { } invalid) return Reply(invalid);

        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            db.ChangeTracker.Clear();
            Outcome? outcome;
            try
            {
                outcome = await AttemptAsync(licenseId, head.CustomerKey, stepId, input, actor, ct);
            }
            catch (Exception ex) when (ShippingStepBinding.IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                log.LogInformation("Kargo kararı {StepId}: deneme {Attempt} eşzamanlı yazıma çarptı ({Error}, sql={SqlNumber})",
                    stepId, attempt, ex.GetType().Name, BankPaymentDecisionService.SqlNumberOf(ex));
                continue;
            }
            catch
            {
                // Düşen deneme izleyicide iz bırakmaz: isteğin sonraki kaydı onu yeniden denemesin.
                db.ChangeTracker.Clear();
                throw;
            }

            if (outcome is null)
            {
                log.LogInformation(
                    "Kargo kararı {StepId}: müşteri kayıttan sonra başka asıl kayda çözüldü (birleştirme), deneme {Attempt} geri alındı",
                    stepId, attempt);
                continue;
            }

            await AfterCommitAsync(licenseId, outcome, ct);
            return outcome.Reply;
        }

        db.ChangeTracker.Clear();
        return Reply(ShippingDecideKind.Stale);
    }

    /// <summary>Bir deneme, tek işlemde (sınıf özeti, "Sıra"). Müşteri kayıttan sonra başka asıl kayda çözüldüyse boş: işlem geri alınır,
    /// deneme baştan.</summary>
    private async Task<Outcome?> AttemptAsync(Guid licenseId, string customerKey, Guid stepId, ShippingDecideInput input,
        BankActor actor, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using IDbContextTransaction? transaction =
            db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        if (await ModeAsync(licenseId, locked: true, ct) != SalesSyncMode.On) return Done(ShippingDecideKind.ModeOff);
        var customer = await CanonicalAsync(licenseId, customerKey, ct);
        var scope = new SalesCommandScope(db, shipmentAmounts, releaser, licenseId, Guid.Empty, now, []);
        await scope.AcquireLockAsync(SalesCommandLock.ShipmentResource(licenseId, customer), ct);

        var step = await db.PaymentShipmentSteps.Include(s => s.Orders)
            .SingleOrDefaultAsync(s => s.LicenseId == licenseId && s.Id == stepId, ct);
        if (step is null) return Done(ShippingDecideKind.NotFound);
        if (await ReplayAsync(step, input.RequestId, ct) is { } replay) return new Outcome(replay);
        if (step.LastRequestId == input.RequestId)
        {
            // Olay ve LastRequestId aynı kayıtta yazılır: olaysız LastRequestId tutarsızlıktır, ilk yanıt kurulamaz.
            log.LogWarning("Kargo kararı {StepId}: LastRequestId tutuyor ama isteğin olayı yok; 409 stale", stepId);
            return Done(ShippingDecideKind.Stale);
        }

        if (!Asking(step) || step.Version != input.StepVersion) return Done(ShippingDecideKind.Stale);
        if (await CanonicalAsync(licenseId, step.CustomerKey, ct) != customer) return null;
        var answered = step.Reason;

        // Shortage kalanı yeniden okunur (Karar 20; kontrolcü kararı 6 inceltmesi): izlenen adımla, yazımdan önce.
        var lift = ShortageLift.NotSettled;
        if (answered == PaymentShipmentStepReason.Shortage)
        {
            lift = (await shortages.LiftIfSettledAsync(step, now, ct)).Outcome;
            if (lift == ShortageLift.Lifted)
            {
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                log.LogInformation("Kargo kararı {StepId}: Shortage'ın kalanı kapandı, adım kalktı ({State}); karar uygulanmadı, 409 stale",
                    stepId, step.State);
                return new Outcome(Reply(ShippingDecideKind.Stale),
                    step.State == PaymentShipmentStepState.Waiting ? [step.Id] : []);
            }
        }

        // Ücret girdisi ve kişinin alıcı-öder bayrağı yazımdan önce (Karar 6'nın okuması; aday ucunun girdisi, Ç16).
        var shipping = await ShippingOfAsync(licenseId, customer, ct);
        var write = PaymentShipmentStepRules.IsSelective(step.State, step.Reason)
            ? await SelectiveAsync(scope, step, customer, input, now, ct)
            : await UnselectiveAsync(scope, step, customer, input, lift, now, ct);
        if (write.Kind != ShippingDecideKind.Ok)
        {
            if (write.Commit)
            {
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
            }

            return Done(write.Kind);
        }

        await scope.RederiveAffectedAsync(ct);
        var effects = ShipmentDecisionEffects.Collect(db, scope.TrackedShipments.Values);
        decimal? shippedPool = null;
        if (input.Decision == PaymentShipmentStepDecision.ShipNow)
        {
            // Kargoya geçişte tutar donar. Yalnız bu yazımda kargoya geçen dosyalar toplanır.
            foreach (var effect in effects.Where(e => e.ChangesStatus && e.After.Status == ShipmentStatus.Shipped))
                shippedPool = (shippedPool ?? 0m) + scope.TrackedShipments[effect.ShipmentId].CumulativeAmount;
        }

        var payment = await db.Payments.AsNoTracking().Where(p => p.Id == step.PaymentId).Select(p => p.Amount).SingleAsync(ct);
        var amounts = write.Card
            ? await CardAmountsAsync(step, payment, write.Orders, shipping, ct)
            : await UnselectiveAmountsAsync(step, customer, now, ct);

        step.State = write.State;
        step.Reason = write.Reason;
        step.NextAttemptAt = write.Next;
        step.Attempts = 0;
        if (!write.Shipped) step.Decision = input.Decision;
        step.LastRequestId = input.RequestId;
        step.StateChangedAt = now;
        step.Version++;

        var wire = PaymentShipmentStepRules.Wire(input.Decision);
        // Gösterilen havuz (listenin pool'uyla tek kural): kişi kapsamındaki istemcide eşik sorusunun kişi havuzu, karardan sonra;
        // satır kapsamında bugünkü satır havuzu. Karar yine yalnız satırdadır.
        // Kapsam yalnız ayar ve UA'dan çıkar: satır kapsamında kişi okuması yapılmaz.
        var pool = thresholdPool.ShowsPerson(input.UserAgent)
            ? await thresholdPool.SumAsync(licenseId, customer, write.File is null ? write.Open : write.Open.Append(write.File), ct)
            : PoolOf(write.Open, write.File);
        var response = new DecidedResponse(Lower(step.State), step.Reason is { } reason ? Lower(reason) : null, step.Version,
            write.Stored, write.Shipped, write.File?.Id, write.File?.Version, pool,
            write.Shipped ? null : wire, amounts.Difference, shippedPool);
        var flagBefore = input.Decision == PaymentShipmentStepDecision.RecipientPays && !write.Shipped
            ? shipping.RecipientPays
            : (bool?)null;
        db.BankDecisionEvents.Add(DecidedEvent(step, actor, answered, input.RequestId, now, new DecidedDetails(wire,
            answered is { } code ? Lower(code) : null, payment, amounts.Debt, amounts.Fee, amounts.ShortBy, amounts.Difference,
            amounts.Shown, write.Orders, write.Stored, write.Shipped, ShipmentDecisionEffects.ToDetails(effects), flagBefore, response)));
        await db.SaveChangesAsync(ct);

        if (await CanonicalAsync(licenseId, step.CustomerKey, ct) != customer) return null;
        if (transaction is not null) await transaction.CommitAsync(ct);
        log.LogInformation(
            "Kargo kararı {StepId}: {Decision} — {State}, saklı {Stored}, kargolanmış {Shipped}, {Created} yeni adım (license={LicenseId})",
            stepId, wire, step.State, write.Stored, write.Shipped, write.Created.Count, licenseId);
        var enqueue = write.Created.Select(s => s.Id).Concat(write.Stored ? [step.Id] : []).ToList();
        return new Outcome(new ShippingDecideReply(ShippingDecideKind.Ok, response.ToDto(ShippingOrderInputs.KeyOf(customer))), enqueue,
            write.StatusChanged ? customer : null);
    }

    /// <summary>
    /// Seçimli neden (sınıf özeti, "Seçimli neden"): dosyalar, kilit altında aday kümesi ve doğrulama, satırlar, başka satırın yeni
    /// adımları; canlı seçimde saklama, değilse bağlama ve karar.
    /// </summary>
    private async Task<Write> SelectiveAsync(SalesCommandScope scope, PaymentShipmentStep step, string customer,
        ShippingDecideInput input, DateTimeOffset now, CancellationToken ct)
    {
        var licenseId = step.LicenseId;
        // Dosyalar siparişlerden ÖNCE (jeton sırası): müşterinin açık dosyaları; adaylar sonra, aynı kapsamla izlenerek.
        var open = (await scope.LoadOpenShipmentsAsync(customer, null, ct)).ToList();
        var set = await candidates.LoadAsync(scope, step, ct);
        if (set.TooMany) return new Write(ShippingDecideKind.Stale);
        var byId = set.Orders.ToDictionary(c => c.Order.Id);
        var chosen = new List<ShippingCandidate>();
        foreach (var token in input.Orders!)
        {
            if (!byId.TryGetValue(token.Id, out var candidate) || candidate.Blocked
                                                               || (!candidate.Live && candidate.Order.SyncVersion != token.Version))
                return new Write(ShippingDecideKind.Stale);
            chosen.Add(candidate);
        }

        var ownKey = ShippingOrderInputs.KeyOf(customer);
        var rowOf = chosen.Count == 0
            ? new Dictionary<string, string>()
            : await customerIds.CanonicalHexOfAsync(licenseId, chosen.Select(c => c.Order.CustomerId), ct);
        var own = chosen.Where(c => ShippingOrderInputs.KeyOf(rowOf[c.Order.CustomerId]) == ownKey).ToList();
        var others = chosen.Where(c => !own.Contains(c))
            .GroupBy(c => ShippingOrderInputs.KeyOf(rowOf[c.Order.CustomerId]), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        var recordOf = await RecordOfAsync(licenseId, step.PaymentId, chosen.Select(c => c.Order.Id).ToList(), ct);

        // Karar 23: aday olup seçilmeyen donmuş satır Excluded; kendi satırının seçilenleri decide fiyatıyla (yoksa eklenir).
        var chosenIds = chosen.Select(c => c.Order.Id).ToHashSet();
        foreach (var row in step.Orders.Where(r => byId.ContainsKey(r.OrderId) && !chosenIds.Contains(r.OrderId))) row.Excluded = true;
        var lines = new List<(PaymentShipmentStepOrder Row, Order Order)>();
        foreach (var candidate in own)
        {
            var order = candidate.Order;
            var row = step.Orders.FirstOrDefault(r => r.OrderId == order.Id);
            if (row is null)
            {
                row = new PaymentShipmentStepOrder
                {
                    StepId = step.Id, OrderId = order.Id, LicenseId = licenseId,
                    RecordId = recordOf.TryGetValue(order.Id, out var record) ? record : null, PriceAtApproval = order.Price,
                };
                step.Orders.Add(row);
            }
            else
            {
                row.Excluded = false;
                // Kontrolcü notu vii: adımın kendi bağını taşıyan satırın onay fiyatı korunur (geri almanın PaidPrice zinciri).
                if (!SetByStep(row, order)) row.PriceAtApproval = order.Price;
            }

            lines.Add((row, order));
        }

        var created = others.Select(g => NewSibling(step, g.Key, g.ToList(), input.Decision, recordOf, now)).ToList();
        db.PaymentShipmentSteps.AddRange(created);

        var orders = chosen.Select(c => new DecidedOrder(c.Order.Id, c.Order.Price, !c.Order.IsShippingFee && !c.PaidRequest)).ToList();
        if (own.Any(c => c.Live))
            return Stored(open, PaymentShipmentStepReason.SessionLive, now + PaymentShipmentStepRunner.LiveDelay, orders) with
            {
                Created = created, Card = true,
            };
        if (lines.Count == 0)
            return new Write(ShippingDecideKind.Ok)
            {
                State = PaymentShipmentStepState.Bound, Open = open, Orders = orders, Created = created, Card = true,
            };

        var sessions = await ShippingOrderInputs.SessionsAsync(db, licenseId, lines.Select(l => l.Order), ct);
        var target = await ShippingStepBinding.BindAsync(db, scope, step, customer, open, lines, sessions, ct);
        var (state, reason, statusChanged) = await DecideOnAsync(scope, step, customer, input.Decision, target, open, ct);
        return new Write(ShippingDecideKind.Ok)
        {
            State = state, Reason = reason, Open = open, File = target, StatusChanged = statusChanged, Orders = orders, Created = created,
            Card = true,
        };
    }

    /// <summary>
    /// Seçimsiz neden (sınıf özeti, "Seçimsiz neden"): dosyalar, donmuş kümenin süzgeci, dosya yolu, geri alınan adımın bağı (devir
    /// beklenir), kapanmış dosya, Belirsiz'in iki kolu, saklama, <c>NothingToBind</c>, bağlama ve karar.
    /// </summary>
    private async Task<Write> UnselectiveAsync(SalesCommandScope scope, PaymentShipmentStep step, string customer,
        ShippingDecideInput input, ShortageLift lift, DateTimeOffset now, CancellationToken ct)
    {
        var licenseId = step.LicenseId;
        var rows = step.Orders.Where(o => !o.Excluded).OrderBy(o => o.OrderId).ToList();
        var rowIds = rows.Select(r => r.OrderId).ToList();

        // Dosyalar siparişlerden ÖNCE (jeton sırası): müşterinin açık dosyaları, satırların kayıtlı bağları ve siparişlerin bugünkü
        // dosyaları (bağ ship kilidi altında değişmez: bugünkü bağın ön okuması güvenlidir).
        var open = (await scope.LoadOpenShipmentsAsync(customer, null, ct)).ToList();
        var current = rowIds.Count == 0
            ? []
            : await db.Orders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && rowIds.Contains(o.Id) && o.ShipmentId != null)
                .Select(o => o.ShipmentId!.Value)
                .Distinct()
                .ToListAsync(ct);
        var files = await scope.LoadShipmentsAsync(
            rows.Where(r => r.BoundShipmentId is not null).Select(r => r.BoundShipmentId!.Value).Concat(current), ct);
        var orders = await scope.TryLoadOrdersAsync(rowIds, ct);
        var sessions = await ShippingOrderInputs.SessionsAsync(db, licenseId, orders.Values, ct);
        var canonical = orders.Count == 0
            ? new Dictionary<string, string>()
            : await customerIds.CanonicalHexOfAsync(licenseId, orders.Values.Select(o => o.CustomerId), ct);
        var expected = new HashSet<string>(StringComparer.Ordinal) { ShippingOrderInputs.KeyOf(customer) };

        var stepBound = new List<Order>();
        var bindable = new List<(PaymentShipmentStepOrder Row, Order Order)>();
        var elsewhere = new List<Order>();
        var live = 0;
        foreach (var row in rows)
        {
            var order = orders.GetValueOrDefault(row.OrderId);
            if (order is not null && SetByStep(row, order))
            {
                stepBound.Add(order);
                continue;
            }

            var session = order?.SessionId is { } sessionId ? sessions.GetValueOrDefault(sessionId) : null;
            switch (ShippingOrderFilter.Classify(order, session, order is null ? null : canonical.GetValueOrDefault(order.CustomerId),
                        expected))
            {
                case ShippingOrderVerdict.Bindable:
                    bindable.Add((row, order!));
                    break;
                case ShippingOrderVerdict.Live:
                    live++;
                    break;
                case ShippingOrderVerdict.BoundElsewhere:
                    elsewhere.Add(order!);
                    break;
            }
        }

        stepBound.AddRange(await BoundByOtherStepsAsync(step, elsewhere, ct));
        var decided = rows
            .Select(r => new DecidedOrder(r.OrderId, r.PriceAtApproval, orders.GetValueOrDefault(r.OrderId) is not { IsShippingFee: true }))
            .ToList();
        // Kalan (kontrolcü kararı 7, 10): bağlanabilir ya da yayın devri bekleyen (Live), adımca bağlı olmayan satır. Karar 14'ün bağ
        // devri (geri alınan adımın satırındaki bağ) kalan değildir: decide onu bağlayamaz, hedef dosyası da yoktur (aşağıda beklenir).
        var hasRemainder = bindable.Count > 0 || live > 0;

        // Dosya yolu (Karar 23): kümenin bir kısmı bir adımın bağıyla bağlıysa karar adımın dosyasına; dosya listenin shipment'ıyla
        // tek kuraldır (StepFilesAsync, StepFile; Karar 22): masaüstü sürümü listeden alır. shipmentVersion zorunlu ve eşit.
        Shipment? file = null;
        if (stepBound.Count > 0)
        {
            var ids = (await PaymentShipmentSteps.StepFilesAsync(db, [step.Id], ct))[step.Id];
            file = PaymentShipmentSteps.StepFile(ids.Select(id => files.GetValueOrDefault(id)).OfType<Shipment>());
            if (file is null || input.ShipmentVersion != file.Version) return new Write(ShippingDecideKind.Stale);
        }

        // Devir beklemesi (Karar 14; kontrolcü kararı 10): kalan yok, dosya yok ya da kapanmış ve kümenin bir siparişinin bugünkü bağı
        // geri alınan adımın Excluded olmayan satırının bağı (koşucunun kilit altındaki tamamlayıcısıyla ortak kural): bağ o adımın
        // koşusunda kapsayan canlı adıma (çoğunlukla bu adıma) devredilir; adım açık dosyada bağ alabilir, kararın dosyası değişir. Karar
        // devirden sonra dosya yolundan verilir; NothingToBind yazılsaydı kart seçimli olur, devredilen bağın dosyasına seçimsiz karar
        // verilemezdi. Kapanmış dosya kuralından ve Belirsiz'den önce (Belirsiz kartta da yanıt stale). Yazım, olay ve LastRequestId yok.
        // Kalan varken ya da dosya açıkken beklenmez: karar kalanın dosyasına ya da açık dosyaya iner, U12 açık devir dosyasını da kapsar.
        if (!hasRemainder && (file is null || !IsOpen(file))
            && await ShippingStepBinding.RevertingBondOwnerAsync(db, licenseId, rows.Select(r => orders.GetValueOrDefault(r.OrderId)), ct)
                is { } reverting)
        {
            log.LogInformation(
                "Kargo kararı {StepId}: kalan yok, dosya yok ya da kapanmış; kümenin bir siparişinin bağı geri alınan adım {RevertingStepId}'nin, devir bekleniyor, 409 stale",
                step.Id, reverting);
            return new Write(ShippingDecideKind.Stale);
        }

        // Kapanmış dosya (§4.6.2; kontrolcü kararı 7, 10): kargolanmış ya da alıcı ödemeli dosyaya kalan varken karar yazılmaz; Karar
        // 23'ün kalanı bağlanır, karar ve eşik bağla birlikte kalanın dosyasına iner (koşucunun (c)'si ve işin kapanış kuralı da alıcı
        // ödemeli dosyayı kapalı sayar; canlı kalanda karar saklanır, koşucu devirde aynı hedef kuralıyla uygular: Karar 23'ün canlı
        // parantezi). Erken çıkılsaydı Bound adımı koşucu da iş de işlemez, ödenmiş kalan hiçbir listede görünmeden bağsız kalırdı
        // (§4.6.6-6). Kalansız kargolanmış dosyada adım Bound, 200 shipped (kontrolcü notu v); kalansız alıcı ödemeli dosya kalır, karar
        // ona uygulanır (insan kararı).
        if (file is not null && !IsOpen(file))
        {
            if (hasRemainder) file = null;
            else if (file.Status == ShipmentStatus.Shipped)
                return new Write(ShippingDecideKind.Ok)
                {
                    State = PaymentShipmentStepState.Bound, Shipped = true, Open = open, File = file, Orders = decided,
                };
        }

        // Belirsiz (kontrolcü kararı 6 inceltmesi, 10; kardeşin bekleyen bağı ya da okumanın devir bekleyen bağı, kontrolcü kararı 11):
        // bağlı adım ve kalansız adım 409 sibling-pending, yazımsız (bağlı adım saklı karar tutmaz; saklama yalnız koşucunun bağlayacağı
        // kalan varken işe yarar, kalansız saklanan karar koşucuda kaybolabilirdi). Bağsız adım kalan varken kararı saklar (canlı sipariş
        // varsa Karar 23'ün canlı kuralıyla SessionLive ve LiveDelay, koşucuda da canlı önce gelir; yoksa neden boş, şimdi).
        if (lift == ShortageLift.Undetermined)
        {
            if (step.State == PaymentShipmentStepState.BoundNeedsDecision || !hasRemainder)
                return new Write(ShippingDecideKind.SiblingPending);
            return live > 0
                ? Stored(open, PaymentShipmentStepReason.SessionLive, now + PaymentShipmentStepRunner.LiveDelay, decided)
                : Stored(open, null, now, decided);
        }

        if (live > 0) return Stored(open, PaymentShipmentStepReason.SessionLive, now + PaymentShipmentStepRunner.LiveDelay, decided);
        if (bindable.Count == 0 && stepBound.Count == 0)
        {
            // Karar 23: bağlanabilir ve adımca bağlı sipariş kalmadı (geri alınan adımın bağı yukarıda beklendi); karar uygulanmaz,
            // operatör seçimli kartla karar verir.
            if (step.State != PaymentShipmentStepState.NeedsDecision || step.Reason != PaymentShipmentStepReason.NothingToBind)
                step.StateChangedAt = now;
            step.State = PaymentShipmentStepState.NeedsDecision;
            step.Reason = PaymentShipmentStepReason.NothingToBind;
            step.Decision = null;
            step.NextAttemptAt = null;
            step.Version++;
            log.LogInformation("Kargo kararı {StepId}: kümede bağlanabilir ve adımca bağlı sipariş yok, NothingToBind; 409 stale", step.Id);
            return new Write(ShippingDecideKind.Stale) { Commit = true };
        }

        var target = bindable.Count > 0
            ? await ShippingStepBinding.BindAsync(db, scope, step, customer, open, bindable, sessions, ct)
            : null;
        // Dosya yolunun dosyası; yoksa (ya da dosya kapanmışken kalan bağlandı) bağın hedefi.
        var decisionFile = file ?? target!;
        if (step.Reason == PaymentShipmentStepReason.Threshold) await CloseThresholdSiblingsAsync(step, customer, now, ct);
        var (state, reason, statusChanged) = await DecideOnAsync(scope, step, customer, input.Decision, decisionFile, open, ct);
        return new Write(ShippingDecideKind.Ok)
        {
            State = state, Reason = reason, Open = open, File = decisionFile, StatusChanged = statusChanged, Orders = decided,
        };
    }

    /// <summary>
    /// Kararı dosyaya uygular ve eşiği sorar (sınıf özeti, "Karar ve eşik"): <c>normal</c> dışında çekirdek, satır havuzunda
    /// (<see cref="PoolScope.Rows"/>; birleşik müşteri spec'i 2026-12-21 §7.1); eşik yalnız <c>normal</c>'de, havuz kişinin
    /// (<see cref="PersonThresholdPool"/>: müşteri satırının açık dosyaları ve dosya ∪ kişinin eylem üyelerinin açık dosyaları) ve
    /// lisansın bugünkü ayarı kilitsiz okunur. Yeni hâl, neden ve bir dosyanın durumu değişti mi.
    /// </summary>
    private async Task<(PaymentShipmentStepState State, PaymentShipmentStepReason? Reason, bool StatusChanged)> DecideOnAsync(
        SalesCommandScope scope, PaymentShipmentStep step, string customer, PaymentShipmentStepDecision decision, Shipment file,
        IReadOnlyList<Shipment> open, CancellationToken ct)
    {
        var statusChanged = decision != PaymentShipmentStepDecision.Normal
                            && (await ShipmentDecisionCore.ApplyAsync(scope, PoolScope.Rows(customer, file.CustomerId), file,
                                PaymentShipmentStepRules.Wire(decision), ct))
                            .StatusChanged;
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, step.LicenseId, ct);
        var pool = decision == PaymentShipmentStepDecision.Normal && IsOpen(file)
            ? await thresholdPool.SumAsync(step.LicenseId, customer, open.Append(file), ct)
            : PoolOf(open, file);
        return PaymentShipmentStepRules.AsksThreshold(decision, IsOpen(file), pool, settings)
            ? (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold, statusChanged)
            : (PaymentShipmentStepState.Bound, null, statusChanged);
    }

    /// <summary>Eşik havuz başınadır (§4.6.2): müşteri satırının (asıl kaydın) öbür <c>BoundNeedsDecision(Threshold)</c> adımları
    /// <c>Bound</c>, jeton + 1, hâl anı. Adımlar izlenerek okunur; müşteri anahtarları asıl kayda tek çözümle.</summary>
    private async Task CloseThresholdSiblingsAsync(PaymentShipmentStep step, string customer, DateTimeOffset now, CancellationToken ct)
    {
        var (licenseId, stepId) = (step.LicenseId, step.Id);
        var others = await db.PaymentShipmentSteps
            .Where(s => s.LicenseId == licenseId && s.Id != stepId && s.State == PaymentShipmentStepState.BoundNeedsDecision
                        && s.Reason == PaymentShipmentStepReason.Threshold)
            .ToListAsync(ct);
        if (others.Count == 0) return;
        var canonical = await customerIds.CanonicalHexOfAsync(licenseId, others.Select(s => s.CustomerKey), ct);
        var key = ShippingOrderInputs.KeyOf(customer);
        foreach (var other in others.Where(s => ShippingOrderInputs.KeyOf(canonical[s.CustomerKey]) == key))
        {
            other.State = PaymentShipmentStepState.Bound;
            other.Reason = null;
            other.NextAttemptAt = null;
            other.StateChangedAt = now;
            other.Version++;
        }
    }

    /// <summary>
    /// Başka canlı adımın bağıyla bağlı siparişler (sınıf özeti, "Seçimsiz neden"; Karar 23): satırın bağı (<c>BoundShipmentId</c>,
    /// <c>BoundSetAt</c>) siparişin bugünkü bağına eşit, adım <c>Reverting</c>/<c>Closed</c> değil (okuyucunun ve kalan ödemesinin
    /// kuralı). "Elle gir"in ya da kapanmış adımın bağı sayılmaz. Dosya yolunun tetiğidir; dosyanın kendisi tek kuraldan
    /// (<see cref="PaymentShipmentSteps.StepFile"/>). İzlemesiz okur.
    /// </summary>
    private async Task<IReadOnlyList<Order>> BoundByOtherStepsAsync(PaymentShipmentStep step, IReadOnlyList<Order> elsewhere,
        CancellationToken ct)
    {
        if (elsewhere.Count == 0) return [];
        var (licenseId, stepId) = (step.LicenseId, step.Id);
        var ids = elsewhere.Select(o => o.Id).ToList();
        var bonds = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && ids.Contains(o.OrderId) && o.StepId != stepId
                        && o.BoundShipmentId != null && o.BoundSetAt != null
                        && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
            .Select(o => new { o.OrderId, o.BoundShipmentId, o.BoundSetAt })
            .ToListAsync(ct);
        return elsewhere
            .Where(order => bonds.Any(b => b.OrderId == order.Id && b.BoundShipmentId == order.ShipmentId
                                           && b.BoundSetAt == order.ShipmentSetAt))
            .ToList();
    }

    /// <summary>Satırların <c>RecordId</c>'si (Karar 23): onayda seçilen kayıtlardan (ödemenin en yeni <c>Confirmed</c> olayı; Karar 1)
    /// siparişi içeren en yenisi (istek anı, eşitlikte Id); içeren yoksa sözlükte yok. İzlemesiz okur.</summary>
    private async Task<IReadOnlyDictionary<Guid, Guid>> RecordOfAsync(Guid licenseId, Guid paymentId, IReadOnlyList<Guid> orderIds,
        CancellationToken ct)
    {
        if (orderIds.Count == 0) return new Dictionary<Guid, Guid>();
        var selection = (await PaymentShipmentSteps.SelectionOfAsync(db, licenseId, paymentId, ct)).Distinct().ToList();
        if (selection.Count == 0) return new Dictionary<Guid, Guid>();
        var lines = await db.PaymentRequestRecordOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && selection.Contains(o.RecordId) && orderIds.Contains(o.OrderId))
            .Select(o => new { o.OrderId, o.RecordId })
            .ToListAsync(ct);
        if (lines.Count == 0) return new Dictionary<Guid, Guid>();
        var recordIds = lines.Select(l => l.RecordId).Distinct().ToList();
        var startedAt = await db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && recordIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.StartedAt, ct);
        return lines
            .Where(l => startedAt.ContainsKey(l.RecordId))
            .GroupBy(l => l.OrderId)
            .ToDictionary(g => g.Key,
                g => g.OrderByDescending(l => startedAt[l.RecordId]).ThenByDescending(l => l.RecordId).First().RecordId);
    }

    /// <summary>Kişinin başka müşteri satırının seçilenleri için o satırın bu ödemeye ait yeni adımı (sınıf özeti, "Seçimli neden"):
    /// <c>Waiting</c>, saklanan karar, sıradaki deneme kararın anı (canlı siparişi varsa <c>SessionLive</c> ve
    /// <see cref="PaymentShipmentStepRunner.LiveDelay"/>), satırlar decide fiyatıyla.</summary>
    private static PaymentShipmentStep NewSibling(PaymentShipmentStep step, string customerKey, IReadOnlyList<ShippingCandidate> chosen,
        PaymentShipmentStepDecision decision, IReadOnlyDictionary<Guid, Guid> recordOf, DateTimeOffset now)
    {
        var live = chosen.Any(c => c.Live);
        var sibling = new PaymentShipmentStep
        {
            Id = Guid.NewGuid(), PaymentId = step.PaymentId, LicenseId = step.LicenseId, CustomerKey = customerKey,
            State = PaymentShipmentStepState.Waiting, Reason = live ? PaymentShipmentStepReason.SessionLive : null, Decision = decision,
            NextAttemptAt = live ? now + PaymentShipmentStepRunner.LiveDelay : now, Attempts = 0, CreatedAt = now, StateChangedAt = now,
        };
        sibling.Orders = chosen
            .OrderBy(c => c.Order.Id)
            .Select(c => new PaymentShipmentStepOrder
            {
                StepId = sibling.Id, OrderId = c.Order.Id, LicenseId = step.LicenseId,
                RecordId = recordOf.TryGetValue(c.Order.Id, out var record) ? record : null, PriceAtApproval = c.Order.Price,
            })
            .ToList();
        return sibling;
    }

    /// <summary>Kart kararının tutarları (sınıf özeti, "Olay"; Karar 21 a): seçilen kümenin borcu ve ücreti, eksik, ham fark ve ödeme
    /// düzeyindeki gösterilen fark.</summary>
    private async Task<Amounts> CardAmountsAsync(PaymentShipmentStep step, decimal payment, IReadOnlyList<DecidedOrder> orders,
        ShippingRulesDto shipping, CancellationToken ct)
    {
        var (debt, fee) = DebtOf(orders.Where(o => o.Counted).ToList(), shipping);
        return new Amounts(debt, fee, debt > payment ? debt - payment : null, payment - debt,
            await ShownDifferenceAsync(step, payment, orders, shipping, ct));
    }

    /// <summary>Seçimsiz kararın tutarları (sınıf özeti, "Olay"): seçimin güncel borcu ve etkin ücreti Görev 10'un birim kuralıyla
    /// (<see cref="ShortageTracker.SelectionDebtAsync"/>), eksik borç sıfırdan büyükse borç; fark yok.</summary>
    private async Task<Amounts> UnselectiveAmountsAsync(PaymentShipmentStep step, string customer, DateTimeOffset now,
        CancellationToken ct)
    {
        var selection = await PaymentShipmentSteps.SelectionOfAsync(db, step.LicenseId, step.PaymentId, ct);
        var (debt, fee) = await shortages.SelectionDebtAsync(step.LicenseId, customer, selection, now, ct);
        return new Amounts(debt, fee, debt is > 0m ? debt : null, null, null);
    }

    /// <summary>
    /// Gösterilen fark, ödeme düzeyinde (Karar 21 a): ödeme − bu ödemenin geri alınmamış tahsisleri − ödemenin canlı adımlarında (bu
    /// adımda bu kararın, öbürlerinde en yeni kart kararının, <c>shownDifference</c> taşıyan <c>ShipmentDecided</c>'ın) seçilip bu
    /// tahsislerin kayıtlarında olmayan sayılan siparişlerin kart başına borcu. İzlemesiz okur.
    /// </summary>
    private async Task<decimal> ShownDifferenceAsync(PaymentShipmentStep step, decimal payment, IReadOnlyList<DecidedOrder> orders,
        ShippingRulesDto shipping, CancellationToken ct)
    {
        var (licenseId, paymentId, stepId) = (step.LicenseId, step.PaymentId, step.Id);
        var allocations = await db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && a.PaymentId == paymentId && a.ReversedAt == null)
            .Select(a => new { a.ExpectationId, a.Amount })
            .ToListAsync(ct);
        var records = allocations.Select(a => a.ExpectationId).Distinct().ToList();
        var covered = records.Count == 0
            ? new HashSet<Guid>()
            : (await db.PaymentRequestRecordOrders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && records.Contains(o.RecordId))
                .Select(o => o.OrderId)
                .ToListAsync(ct)).ToHashSet();

        var cards = new List<IReadOnlyList<DecidedOrder>> { orders };
        var others = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && s.PaymentId == paymentId && s.Id != stepId
                        && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
            .Select(s => s.Id)
            .ToListAsync(ct);
        if (others.Count > 0)
        {
            var decided = await db.BankDecisionEvents.AsNoTracking()
                .Where(e => e.LicenseId == licenseId && e.PaymentId == paymentId && e.StepId != null && others.Contains(e.StepId.Value)
                            && e.Action == BankDecisionActions.ShipmentDecided)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .Select(e => new { StepId = e.StepId!.Value, e.DetailsJson })
                .ToListAsync(ct);
            foreach (var group in decided.GroupBy(e => e.StepId))
                if (group.Select(e => CardOf(e.DetailsJson)).FirstOrDefault(c => c is not null) is { } card)
                    cards.Add(card);
        }

        return payment - allocations.Sum(a => a.Amount)
                       - cards.Sum(card => DebtOf(card.Where(o => o.Counted && !covered.Contains(o.Id)).ToList(), shipping).Debt);
    }

    /// <summary>Kart kararı olayının seçimi: <c>shownDifference</c> taşıyorsa <c>orders</c>, değilse (seçimsiz karar) boş.</summary>
    private static IReadOnlyList<DecidedOrder>? CardOf(string? detailsJson) =>
        detailsJson is not null && JsonSerializer.Deserialize<CardProbe>(detailsJson, DetailsJsonOptions) is { ShownDifference: not null } probe
            ? probe.Orders ?? []
            : null;

    /// <summary>Bir kümenin borcu ve istenecek ücreti (§4.6.2 "Fark"): sayılan ürünlerin toplamı + bugünkü ayarla
    /// <see cref="ShippingRules.FeeToRequest"/> (kişinin alıcı-öder bayrağıyla); sayılan ürün yoksa ikisi de 0.</summary>
    private static (decimal Debt, decimal Fee) DebtOf(IReadOnlyList<DecidedOrder> counted, ShippingRulesDto shipping)
    {
        if (counted.Count == 0) return (0m, 0m);
        var product = counted.Sum(o => o.Price);
        var fee = ShippingRules.FeeToRequest(shipping.Threshold, shipping.Fee, product, shipping.RecipientPays);
        return (product + fee, fee);
    }

    /// <summary>Lisansın bugünkü kargo ayarı ve kişinin alıcı-öder bayrağı (aday ucunun ücret girdisi, Ç16; Karar 6'nın okuması:
    /// kişinin herhangi bir asıl kaydı). GUID'siz yerel müşteride kişi yok: bayrak kapalı.</summary>
    private async Task<ShippingRulesDto> ShippingOfAsync(Guid licenseId, string customer, CancellationToken ct)
    {
        IReadOnlyCollection<Guid> members = PaymentPersonKey.TryParseGuid(customer, out var root)
            ? (await PaymentExpectationReader.ReadPersonAsync(db, licenseId, root, ct)).Members
            : [];
        return await candidates.ShippingOfAsync(licenseId, members, ct);
    }

    /// <summary>Aynı <c>requestId</c>'nin ilk yanıtı (sınıf özeti, "Sıra"): adımın bu istekle yazılmış <c>ShipmentDecided</c>'ının
    /// <c>response</c>'u, müşteri satırı adımın asıl kaydından; olay yoksa boş. İzlemesiz okur.</summary>
    private async Task<ShippingDecideReply?> ReplayAsync(PaymentShipmentStep step, Guid requestId, CancellationToken ct)
    {
        var (licenseId, stepId) = (step.LicenseId, step.Id);
        var details = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.RequestId == requestId && e.StepId == stepId
                        && e.Action == BankDecisionActions.ShipmentDecided)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .Select(e => e.DetailsJson)
            .FirstOrDefaultAsync(ct);
        if (details is null) return null;
        var recorded = JsonSerializer.Deserialize<ReplayProbe>(details, DetailsJsonOptions)?.Response
                       ?? throw new InvalidOperationException("Kargo kararının olayında ilk yanıt yok.");
        var customer = await CanonicalAsync(licenseId, step.CustomerKey, ct);
        return new ShippingDecideReply(ShippingDecideKind.Ok, recorded.ToDto(ShippingOrderInputs.KeyOf(customer)));
    }

    /// <summary>Commit'ten sonra (sınıf özeti, "Commit"): durumu değişen dosyanın müşterisine etiket kuralı (hata yutulur), saklanan
    /// karar ve yeni adımlar için tetik (kuyruğa alınamazsa log; 5 dakikalık iş telafi eder).</summary>
    private async Task AfterCommitAsync(Guid licenseId, Outcome outcome, CancellationToken ct)
    {
        if (outcome.StatusChangedCustomer is { } customer)
            await labels.TryApplyAndSaveByWpfCustomersAsync(licenseId, WaLabelEvent.ShipmentStatusChanged, [customer], ct);
        if (outcome.Enqueue is { Count: > 0 } ids) trigger.Enqueue(ids);
    }

    /// <summary>Satış senkronunun modu; <paramref name="locked"/> ise işlemin başında, yazımdan önce kilitli okuma
    /// (<see cref="ReadCommittedLock"/>: uçuştaki <c>disable</c>'ın commit'ini bekler).</summary>
    private Task<SalesSyncMode?> ModeAsync(Guid licenseId, bool locked, CancellationToken ct) =>
        (locked ? db.Licenses.WithReadCommittedLock() : db.Licenses).AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => (SalesSyncMode?)l.SalesSyncMode)
            .SingleOrDefaultAsync(ct);

    /// <summary>Geçerlilik (sınıf özeti, "Geçerlilik"): nedene uymayan karar, seçimli nedende eksik ya da seçimsiz nedende gelen
    /// <c>orderIds</c>, yinelenen ya da boş Id ve tavan; geçerliyse boş.</summary>
    private static ShippingDecideKind? Invalid(PaymentShipmentStep step, ShippingDecideInput input)
    {
        var selective = PaymentShipmentStepRules.IsSelective(step.State, step.Reason);
        var allowed = PaymentShipmentStepRules.AllowedDecisions(step.Reason, emptySelection: selective && input.Orders is { Count: 0 });
        if (!allowed.Contains(input.Decision)) return ShippingDecideKind.InvalidDecision;
        if (selective && input.Orders is null) return ShippingDecideKind.InvalidRequest;
        if (!selective && input.Orders is not null) return ShippingDecideKind.OrdersNotAllowed;
        if (input.Orders is { } orders
            && (orders.Count > SalesCommandService.MaxSetOrders || orders.Any(o => o.Id == Guid.Empty)
                                                                || orders.Select(o => o.Id).Distinct().Count() != orders.Count))
            return ShippingDecideKind.InvalidRequest;
        return null;
    }

    private async Task<string> CanonicalAsync(Guid licenseId, string customerKey, CancellationToken ct) =>
        (await customerIds.CanonicalHexOfAsync(licenseId, [customerKey], ct))[customerKey];

    /// <summary><c>ShipmentDecided</c> olayı (Karar 27): adım ve ödeme dolu, hareket ve müşteri boş, aktör uçtan, yanıtlanan neden enum
    /// adıyla, istek kimliği.</summary>
    private static BankDecisionEvent DecidedEvent(PaymentShipmentStep step, BankActor actor, PaymentShipmentStepReason? answered,
        Guid requestId, DateTimeOffset now, DecidedDetails details) => new()
    {
        Id = Guid.NewGuid(),
        LicenseId = step.LicenseId,
        CreatedAt = now,
        PaymentId = step.PaymentId,
        StepId = step.Id,
        ActorKind = actor.Kind,
        OperatorId = actor.OperatorId,
        Surface = actor.Surface,
        Action = BankDecisionActions.ShipmentDecided,
        ReasonCode = answered?.ToString(),
        RequestId = requestId,
        RuleVersion = BankAutoApproveRule.Version,
        DetailsJson = JsonSerializer.Serialize(details, DetailsJsonOptions),
    };

    /// <summary>Saklanan karar (koşucu uygulayacak): <c>Waiting</c>, verilen neden ve sıradaki deneme.</summary>
    private static Write Stored(IReadOnlyList<Shipment> open, PaymentShipmentStepReason? reason, DateTimeOffset next,
        IReadOnlyList<DecidedOrder> orders) =>
        new(ShippingDecideKind.Ok) { State = PaymentShipmentStepState.Waiting, Reason = reason, Next = next, Stored = true, Open = open, Orders = orders };

    /// <summary>Müşteri satırının havuzu: açık (<c>Pending</c>/<c>Held</c>) dosyalarının ve açıksa dosyanın tutarı.</summary>
    private static decimal PoolOf(IEnumerable<Shipment> open, Shipment? file) =>
        (file is null ? open : open.Append(file)).DistinctBy(s => s.Id).Where(IsOpen).Sum(s => s.CumulativeAmount);

    /// <summary>Satırın bağı siparişin bugünkü bağı mı: adımın kurduğu bağ (§4.6.5'in eşitliği, okuyucunun <c>SetBy</c>'ı).</summary>
    private static bool SetByStep(PaymentShipmentStepOrder row, Order order) =>
        row.BoundShipmentId is not null && row.BoundShipmentId == order.ShipmentId
        && row.BoundSetAt is not null && row.BoundSetAt == order.ShipmentSetAt;

    private static bool Asking(PaymentShipmentStep step) =>
        step.State is PaymentShipmentStepState.NeedsDecision or PaymentShipmentStepState.BoundNeedsDecision;

    private static bool IsOpen(Shipment shipment) => shipment.Status is ShipmentStatus.Pending or ShipmentStatus.Held;

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static ShippingDecideReply Reply(ShippingDecideKind kind) => new(kind, null);

    private static Outcome Done(ShippingDecideKind kind) => new(Reply(kind));

    /// <summary>Bir denemenin sonucu: yanıt, commit sonrası tetiğe girecek adımlar ve durumu değişen dosyanın müşterisi (etiket).</summary>
    private sealed record Outcome(ShippingDecideReply Reply, IReadOnlyCollection<Guid>? Enqueue = null, string? StatusChangedCustomer = null);

    /// <summary>Yazımın sonucu: erken çıkışta tür (ve yazım commit edilecek mi), başarıda adımın yeni hâli, saklama, kargolanmış dosya,
    /// havuzun açık dosyaları, kararın dosyası, durum değişimi, olayın siparişleri, yeni adımlar ve kart kararı mı.</summary>
    private sealed record Write(ShippingDecideKind Kind)
    {
        public bool Commit { get; init; }
        public PaymentShipmentStepState State { get; init; }
        public PaymentShipmentStepReason? Reason { get; init; }
        public DateTimeOffset? Next { get; init; }
        public bool Stored { get; init; }
        public bool Shipped { get; init; }
        public IReadOnlyList<Shipment> Open { get; init; } = [];
        public Shipment? File { get; init; }
        public bool StatusChanged { get; init; }
        public IReadOnlyList<DecidedOrder> Orders { get; init; } = [];
        public IReadOnlyList<PaymentShipmentStep> Created { get; init; } = [];
        public bool Card { get; init; }
    }

    /// <summary>Olayın tutarları (sınıf özeti, "Olay").</summary>
    private sealed record Amounts(decimal? Debt, decimal? Fee, decimal? ShortBy, decimal? Difference, decimal? Shown);

    /// <summary>Olayın siparişi: Id, fiyat (kartta decide anındaki, seçimsizde onay fiyatı) ve farka girip girmediği (ücret satırı ve
    /// <c>paidRequest</c> girmez).</summary>
    private sealed record DecidedOrder(Guid Id, decimal Price, bool Counted);

    /// <summary><c>ShipmentDecided</c> olayının <c>DetailsJson</c>'ı (sınıf özeti, "Olay"): <c>shownDifference</c> yalnız kart kararında,
    /// <c>recipientPaysFlagBefore</c> yalnız uygulanan ya da saklanan <c>recipient-pays</c>'te yazılır; müşteri anahtarı yok.</summary>
    private sealed record DecidedDetails(
        string Decision,
        string? Reason,
        decimal Payment,
        decimal? Debt,
        decimal? Fee,
        decimal? ShortBy,
        decimal? Difference,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ShownDifference,
        IReadOnlyList<DecidedOrder> Orders,
        bool Stored,
        bool Shipped,
        IReadOnlyList<ShipmentDecisionEffects.EffectDetails> Effects,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? RecipientPaysFlagBefore,
        DecidedResponse Response);

    /// <summary>Müşteri anahtarsız yanıt (olayın <c>response</c>'u): aynı <c>requestId</c>'nin ilk yanıtı buradan kurulur.</summary>
    private sealed record DecidedResponse(string State, string? Reason, int StepVersion, bool Stored, bool Shipped, Guid? ShipmentId,
        int? ShipmentVersion, decimal? Pool, string? Decision, decimal? Difference,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ShippedPool = null)
    {
        public ShippingDecideResultDto ToDto(string customerKey) =>
            new(State, Reason, StepVersion, Stored, Shipped, ShipmentId, ShipmentVersion, Pool, customerKey, Decision, Difference, ShippedPool);
    }

    /// <summary>Kart kararı olayından yalnız gösterilen fark ve seçim; öbür anahtarlar okunmaz.</summary>
    private sealed record CardProbe(decimal? ShownDifference, IReadOnlyList<DecidedOrder>? Orders);

    /// <summary>Olaydan yalnız ilk yanıt; öbür anahtarlar okunmaz.</summary>
    private sealed record ReplayProbe(DecidedResponse? Response);
}
