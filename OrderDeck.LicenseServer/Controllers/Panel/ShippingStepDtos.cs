using System.Text.Json.Serialization;

namespace OrderDeck.LicenseServer.Controllers.Panel;

// Kargo adımı listesinin, sipariş seçme kartının aday ucunun ve kararın teli (banka havalesi spec'i 2026-10-10 §6, §4.6.2, §4.6.3; S3d
// planı Görev 10, 11, Karar 22). Alan adları camelCase; hâl ve neden küçük harf (ToString().ToLowerInvariant()), karar ve ön işaretin
// türü kebab (S3a'nın tel kuralı: normal, hold, ship-now, recipient-pays; request, single-stream). Müşteri ve sipariş satırının Id'si
// projeksiyon Id'sinin hex'idir ("N"; GUID'siz yerel müşteri ham). Ad (FullName), görünen ad ve mesaj metni ayrı alan olarak hiçbir
// uçta dönmez; müşterinin tanıtıcısı (telde username) listenin müşterisinde, aday ucunda yalnız adaylar kişinin birden çok müşteri
// satırından geliyorsa siparişin handle'ında (birleşik müşteri spec'i 2026-12-21 §9.2), kararda hiç dönmez. Tanıtıcı
// gösterim içindir (CustomerHandle.For; ortak sözleşme 2026-12-19): YouTube kanal kimliğiyle kayıtlı müşteride kanal kimliği yerine
// görünen adı (@handle), o boşsa ad soyadı taşır; öbür müşterilerde kullanıcı adının kendisidir. Yani görünen ad ve ad soyad yalnız
// bu yoldan, yalnız kanal kimlikli müşteride tele çıkar (bilinçli: sahip kanal kimliğinden kimin ödediğini anlayamıyordu).
// Okuyucular ve karar Services/Bank/Shipping'dedir (ShippingStepReader, ShippingStepCandidates, ShippingPreMark,
// ShippingStepDecisionService).

/// <summary>Bekleyen kargo adımlarının listesi (<c>GET /api/panel/bank-transfers/shipping-steps?state=pending</c>):
/// <c>StateChangedAt</c> sırasıyla, en çok 200, sayfasız.</summary>
public sealed record ShippingStepListDto(IReadOnlyList<ShippingStepItemDto> Items);

/// <summary>
/// Bekleyen bir kargo adımı (§6'nın beş alanı ve B-W1 çekmecelerinin girdileri; Karar 22).
/// </summary>
/// <param name="Id">Adım: <c>candidates</c> ve <c>decide</c>'ın <c>{stepId}</c>'si.</param>
/// <param name="Version">Adımın jetonu: <c>decide</c>'ın <c>stepVersion</c>'ı.</param>
/// <param name="State">Hâl, küçük harf (<c>needsdecision</c>, <c>boundneedsdecision</c>, <c>waiting</c>, <c>reverting</c>).</param>
/// <param name="Reason">Neden, küçük harf (<c>shortage</c>, <c>recipientpays</c>, <c>ordersetunknown</c>, <c>orderschanged</c>,
/// <c>nothingtobind</c>, <c>threshold</c>, <c>modeoff</c>, <c>retryexhausted</c>).</param>
/// <param name="Decision">Adımın kararı, kebab (Karar 13): <c>Waiting</c>'te saklanan, <c>Bound</c>/<c>BoundNeedsDecision</c>'da
/// uygulanmış karar; onaydan sonraki iptalin sorusunda (<c>BoundNeedsDecision(OrdersChanged)</c>) uygulanmış karar olduğu gibi
/// gelir, kartın ön seçimi değildir. Kararı düşmüş adımda (<c>NothingToBind</c>) boş.</param>
/// <param name="PaymentId">Onaylanan ödeme (banka satırı ya da dekont).</param>
/// <param name="Amount">Ödemenin tutarı.</param>
/// <param name="Customer">Adımın müşteri satırı (asıl kaydı): Onaylananlar'daki gibi Id, tanıtıcı (<see cref="BankCustomerRef.Username"/>:
/// gösterilen handle) ve platform; silinmişse tanıtıcı boş, bulunamazsa tanıtıcı ve platform boş.</param>
/// <param name="Shipment">Adımın dosyası (koşucunun ve 5 dakikalık işin tek kuralı): kurduğu bağların, yoksa kümesinin bugünkü, yoksa
/// satırlarının kayıtlı dosyalarından açık olanların en yenisi, açık yoksa en yenisi; bilinmiyorsa boş. Doluysa seçimsiz nedende
/// <c>decide</c> onun sürümünü ister (<c>shipmentVersion</c>), seçimli nedende yalnız bilgidir (Karar 23).</param>
/// <param name="OrderCount">Adımın sipariş satırları (kartta seçilmeyen, <c>Excluded</c>, hariç).</param>
/// <param name="Live">Adımın bir siparişi devredilmemiş yayında (tek süzgecin <c>Live</c>'ı; Karar 10): karar saklanır, bağ devirde
/// kurulur.</param>
/// <param name="Selectable">Seçimli neden (<c>NeedsDecision</c> ∧ <c>OrderSetUnknown</c>/<c>OrdersChanged</c>/<c>NothingToBind</c>):
/// kart <c>candidates</c>'i açar, <c>decide</c> <c>orderIds</c> ister.</param>
/// <param name="AllowedDecisions">Geçerli kararlar, kebab (§4.6.2 "Geçerlilik"): eşikte <c>ship-now</c>, <c>hold</c>; öbür nedenlerde
/// <c>normal</c>, <c>hold</c>, <c>recipient-pays</c> (seçimli nedende boş seçimin tek kararı <c>normal</c>'dir, kart uygular);
/// <c>Waiting</c> ve <c>Reverting</c> adımda boş (<c>decide</c> 409 <c>stale</c>).</param>
/// <param name="Debt">Seçimin okuma anındaki güncel borcu (Karar 5'in hesabı: onayda seçilen kayıtların birim kalanları, ödemenin kendi
/// tahsisi düşülmüş; 500 + 80'e 500 ⇒ 80). Seçimli nedende, boş seçimde, GUID'siz yerel müşteride (kişi yok), hiçbir birime
/// bağlanamayan seçili kayıtta (okunmayan birim), <c>session:</c> olmayan birimde (<c>cumulative</c>/<c>legacy</c>) ve kalanı
/// bilinmeyen birimde boş: borç bilinmiyor (kural <c>ShippingStepReader</c> özetinin "Kartın girdileri"nde).</param>
/// <param name="Pool">Gösterilen havuz: açık (<c>Pending</c>/<c>Held</c>) dosyaların tutarı, adımın açık dosyası dahil. Kişi
/// kapsamındaki istemcide (anahtar açık, masaüstü 0.9.16+) koşucunun eşik kuralının girdisidir: müşteri satırının ve kişinin eylem
/// üyelerinin açık dosyaları (birleşik müşteri spec'i 2026-12-21 §7.1, <c>PersonThresholdPool</c>). Satır kapsamında (eski ya da
/// sürümsüz istemci, panel, kapalı anahtar) yalnız müşteri satırının açık dosyaları; eşik orada da kişi havuzundan sorulur.</param>
/// <param name="StateChangedAt">Hâlin son değiştiği an (sıra anahtarı).</param>
public sealed record ShippingStepItemDto(
    Guid Id,
    int Version,
    string State,
    string? Reason,
    string? Decision,
    Guid PaymentId,
    decimal Amount,
    BankCustomerRef Customer,
    ShippingStepShipmentDto? Shipment,
    int OrderCount,
    bool Live,
    bool Selectable,
    IReadOnlyList<string> AllowedDecisions,
    decimal? Debt,
    decimal? Pool,
    DateTimeOffset StateChangedAt);

/// <summary>Adımın dosyası: Id, sürüm (<c>shipmentVersion</c>), durum (küçük harf: <c>pending</c>, <c>held</c>,
/// <c>recipientpays</c>, <c>shipped</c>) ve tutar (<c>CumulativeAmount</c>).</summary>
public sealed record ShippingStepShipmentDto(Guid Id, int Version, string Status, decimal Amount);

/// <summary>
/// Sipariş seçme kartının adayları (<c>GET …/shipping-steps/{stepId}/candidates</c>; §6, §4.6.2 "Sipariş seçimi"): yalnız seçimli
/// nedenli <c>NeedsDecision</c> adımda.
/// </summary>
/// <param name="StepVersion">Adımın jetonu (<c>decide</c>'ın <c>stepVersion</c>'ı).</param>
/// <param name="Reason">Adımın nedeni, küçük harf.</param>
/// <param name="Payment">Ödemenin tutarı.</param>
/// <param name="Shipping">Farkın ve yeterliliğin ücret girdisi: lisansın bugünkü kargo ayarı ve kişinin alıcı-öder bayrağı (Ç16;
/// <c>decide</c>'ın farkı aynısıyla).</param>
/// <param name="Streams">Adayların yayınları, en yenisi önce.</param>
/// <param name="Orders">Adaylar, önek sırasıyla (yayının başlangıcı, <c>AddedAt</c>, Id).</param>
/// <param name="PreMarked">Ön işaret (yalnız kimliği bilinen adaya); yoksa boş.</param>
/// <param name="ShortBy">Yeterlilik yüzünden işaret konmadıysa ödemenin işaretlenecek kümenin borcundan ne kadar az olduğu; yoksa
/// boş.</param>
/// <param name="OldestPrefix">İşaretsiz bilgi: tutarı ücretle tam karşılayan en eski önek; yoksa boş.</param>
/// <param name="LastStream">İşaretsiz bilgi: en yeni yayının bağsızları; toplama giren aday yoksa boş.</param>
public sealed record ShippingCandidatesDto(
    int StepVersion,
    string Reason,
    decimal Payment,
    ShippingRulesDto Shipping,
    IReadOnlyList<ShippingStreamDto> Streams,
    IReadOnlyList<ShippingCandidateDto> Orders,
    ShippingPreMarkDto? PreMarked,
    decimal? ShortBy,
    ShippingPrefixDto? OldestPrefix,
    ShippingLastStreamDto? LastStream);

/// <summary>Adayların bir yayını.</summary>
/// <param name="Live">Yayın devredilmemiş (canlı ya da devrediliyor; yayını açan PC'nin kendi yayını da: Karar 10): siparişinin bağı
/// devirde kurulur.</param>
/// <param name="OrderCount">Yayının toplama giren adayları (ücret satırı ve <c>paidRequest</c> hariç).</param>
/// <param name="Total">Onların fiyat toplamı.</param>
public sealed record ShippingStreamDto(Guid Id, DateTimeOffset StartedAt, bool Live, int OrderCount, decimal Total);

/// <summary>Bir aday sipariş (§6 <c>candidates</c>).</summary>
/// <param name="Version">Siparişin jetonu (<c>SyncVersion</c>): <c>decide</c>'ın <c>orderIds[].version</c>'ı (canlı siparişte
/// bakılmaz).</param>
/// <param name="CustomerId">Siparişin müşteri satırı: müşterisinin asıl kaydı, adım anahtarı biçiminde (kopya Id'li sipariş asıl kaydın
/// satırıyla).</param>
/// <param name="Platform">Siparişin platformu (kişinin IG ve TT satırı ayırt edilsin).</param>
/// <param name="StreamId">Yayını (<see cref="ShippingStreamDto.Id"/>).</param>
/// <param name="IsShippingFee">Kargo ücreti satırı: seçilebilir, toplama ve farka girmez.</param>
/// <param name="InRequest">Onayda seçilen kayıtların (ödemenin en yeni <c>Confirmed</c> olayı; Karar 1) siparişi.</param>
/// <param name="UnallocatedRequest">Siparişi içeren en yeni kayıt açık ve bu ödeme onun birimine tahsis yazmamış: bağlanırsa istek açık
/// görünür.</param>
/// <param name="PaidRequest">Onayda seçilen kayıtlarda olmayan ve onu içeren en yeni kaydı kapanmış sipariş (Karar 24): ayrı grupta,
/// işaretsiz ve toplamsız.</param>
/// <param name="Blocked">Kişinin başka müşteri satırının bu ödemeye ait açık adımı var: seçilemez.</param>
/// <param name="Live">Yayını devredilmemiş: sürümü istenmez, bağ devirde.</param>
/// <param name="Handle">Siparişin müşteri satırının tanıtıcısı (birleşik müşteri spec'i 2026-12-21 §9.2;
/// <see cref="OrderDeck.LicenseServer.Services.CustomerSync.CustomerIdentity.HandleOrPurged"/>): yalnız adaylar birden çok müşteri
/// satırından geliyorsa dolu, silinmiş üyede "(silinmiş hesap)". Boşsa telde yok; masaüstü hesabı yerel müşteriden kurar.</param>
public sealed record ShippingCandidateDto(
    Guid Id,
    int Version,
    string CustomerId,
    string Platform,
    string? Code,
    decimal Price,
    Guid StreamId,
    bool IsShippingFee,
    bool InRequest,
    bool UnallocatedRequest,
    bool PaidRequest,
    bool Blocked,
    bool Live,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Handle = null);

/// <summary>Ön işaret (§4.6.2): tür, kebab (<c>request</c>: onayda seçilen isteğin kümesi; <c>single-stream</c>: bağsızların hepsi tek
/// yayında), ve işaretli siparişler, önek sırasıyla.</summary>
public sealed record ShippingPreMarkDto(string Kind, IReadOnlyList<Guid> OrderIds);

/// <summary>Kargo ücreti girdisi: lisansın bugünkü eşiği ve ücreti (ikisi de dolu ve pozitif değilse ücret istenmez) ve kişinin alıcı-öder
/// bayrağı.</summary>
public sealed record ShippingRulesDto(decimal? Threshold, decimal? Fee, bool RecipientPays);

/// <summary>En eskiden önek: sipariş sayısı, ürün toplamı ve istenecek ücret (toplamları ödemeye eşit).</summary>
public sealed record ShippingPrefixDto(int OrderCount, decimal ProductTotal, decimal Fee);

/// <summary>Son yayın: yayın, ürün toplamı, istenecek ücret ve fark (ödeme − ürün toplamı − ücret).</summary>
public sealed record ShippingLastStreamDto(Guid StreamId, decimal ProductTotal, decimal Fee, decimal Difference);

/// <summary>
/// Masaüstünün kargo kararı (<c>POST …/shipping-steps/{stepId}/decide</c>; §4.6.2, §6; S3d planı Görev 11, Karar 22). Sunucuda "hepsi"
/// anlamı taşıyan alan yok: bilinmeyen alan (ör. <c>all</c>) yok sayılır, seçim yalnız <see cref="OrderIds"/>'tir.
/// </summary>
/// <param name="Decision">Karar, kebab: <c>normal</c>, <c>hold</c>, <c>ship-now</c>, <c>recipient-pays</c>.</param>
/// <param name="StepVersion">Adımın jetonu (listenin <c>version</c>'ı ya da aday ucunun <c>stepVersion</c>'ı).</param>
/// <param name="ShipmentVersion">Seçimsiz nedende adımın dosyası varsa zorunlu, dosyanın sürümü (listenin <c>shipment.version</c>'ı);
/// seçimli nedende okunmaz.</param>
/// <param name="RequestId">İstek kimliği: aynı kimlik 200 ve ilk yanıtı alır.</param>
/// <param name="OrderIds">Seçimli nedende zorunlu (boş liste geçerli: boş seçim); seçimsiz nedende gelirse 400
/// <c>orders-not-allowed</c>.</param>
public sealed record ShippingDecideRequest(
    string? Decision,
    int? StepVersion,
    int? ShipmentVersion,
    Guid? RequestId,
    IReadOnlyList<ShippingOrderTokenDto>? OrderIds);

/// <summary>Seçilen sipariş: Id ve jeton (aday ucunun <c>version</c>'ı, <c>SyncVersion</c>; canlı siparişte okunmaz).</summary>
public sealed record ShippingOrderTokenDto(Guid? Id, int? Version);

/// <summary>
/// Kararın yanıtı (200; aynı <c>requestId</c>'de ilk yanıt): WPF'in yapışkan alıcı-öder bayrağı ve "kazandın" mesajı için
/// müşteri satırı, uygulanan karar ve kargoya verilen dosyaların toplamı (§4.6.2; Karar 22).
/// </summary>
/// <param name="State">Adımın yeni hâli, küçük harf (<c>bound</c>, <c>boundneedsdecision</c>, <c>waiting</c>).</param>
/// <param name="Reason">Yeni neden, küçük harf (<c>threshold</c>, <c>sessionlive</c>); yoksa boş.</param>
/// <param name="StepVersion">Adımın yeni jetonu.</param>
/// <param name="Stored">Karar adımda saklandı (bağlama yok, koşucu uygulayacak): seçilen ya da bağlanacak bir sipariş devredilmemiş
/// yayında ya da <c>Shortage</c>'ın sonucu aynı ödemenin kardeş adımlarının bağlanmasına bağlı.</param>
/// <param name="Shipped">Adımın dosyası zaten kargolanmış ve kümenin bağlanacak kalanı yok: karar yazılmadı, adım <c>Bound</c>. Kalan
/// varsa karar bağla birlikte kalanın dosyasına iner, alan false.</param>
/// <param name="ShipmentId">Kararın uygulandığı (ya da kargolanmış bulunan) dosya; saklanan kararda ve boş seçimde boş.</param>
/// <param name="ShipmentVersion">O dosyanın karardan sonraki sürümü.</param>
/// <param name="Pool">Gösterilen havuzun karardan sonraki tutarı, listenin <see cref="ShippingStepItemDto.Pool"/>'uyla aynı kapsamla:
/// kişi kapsamındaki istemcide kişinin (satırın ve eylem üyelerinin) açık (<c>Pending</c>/<c>Held</c>) dosyaları, satır kapsamında
/// müşteri satırının açık dosyaları. Karar yalnız satıra uygulanır.</param>
/// <param name="CustomerKey">Adımın müşteri satırı (asıl kaydı, adım anahtarı biçiminde).</param>
/// <param name="Decision">Uygulanan (ya da saklanan) karar, kebab; dosya kargolanmışsa boş (masaüstü bayrağı kurmaz).</param>
/// <param name="Difference">Kart kararının ham farkı (ödeme − seçilen kümenin borcu: ürün toplamı + istenecek ücret); seçimsiz
/// kararda boş.</param>
/// <param name="ShippedPool">Bu istekle <c>ship-now</c> kararında kargoya geçen dosyaların kesinleşen toplamı. Tutar doğrulanamadığında
/// (eski olay yanıtı dahil) alan yoktur.</param>
public sealed record ShippingDecideResultDto(
    string State,
    string? Reason,
    int StepVersion,
    bool Stored,
    bool Shipped,
    Guid? ShipmentId,
    int? ShipmentVersion,
    decimal? Pool,
    string CustomerKey,
    string? Decision,
    decimal? Difference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ShippedPool = null);
