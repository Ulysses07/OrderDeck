using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Ön işaretin girdisi: bir aday sipariş (<see cref="ShippingPreMark.Compute"/>).
/// </summary>
/// <param name="Id">Sipariş.</param>
/// <param name="StreamId">Yayını.</param>
/// <param name="StreamStartedAt">Yayının başlangıcı (<c>StreamSession.StartedAt</c>): önek sırasının ilk anahtarı.</param>
/// <param name="AddedAt">Siparişin yayına eklendiği an (yayının tek sahibinin saati): önek sırasının ikinci anahtarı.</param>
/// <param name="Price">Bugünkü fiyat.</param>
/// <param name="IsShippingFee">Kargo ücreti satırı.</param>
/// <param name="PaidRequest">Ödenmiş istekteki sipariş (onayda seçilen kayıtlarda olmayan, onu içeren en yeni kaydı kapanmış).</param>
/// <param name="Blocked">Kişinin başka satırının bu ödemeye ait açık adımı var.</param>
public sealed record PreMarkOrder(
    Guid Id,
    Guid StreamId,
    DateTimeOffset StreamStartedAt,
    DateTimeOffset AddedAt,
    decimal Price,
    bool IsShippingFee,
    bool PaidRequest,
    bool Blocked);

/// <summary>Ön işaret ve işaretsiz bilgi (<see cref="ShippingPreMark.Compute"/>; tel <see cref="ShippingCandidatesDto"/>'nun aynı adlı
/// alanları).</summary>
public sealed record PreMarkResult(
    ShippingPreMarkDto? PreMarked,
    decimal? ShortBy,
    ShippingPrefixDto? OldestPrefix,
    ShippingLastStreamDto? LastStream);

/// <summary>
/// Sipariş seçme kartının ön işareti, yeterliliği ve işaretsiz bilgisi (banka havalesi spec'i 2026-10-10 §4.6.2 "Ön işaret yalnız
/// kimliği bilinen adaya konur", "Tutar yalnız yeterliliği gösterir", "İşaretsiz bilgi", "Önek sırası"; S3d planı Görev 10, Karar 22),
/// saf: veritabanı ve saat okumaz. Girdiyi aday ucu kurar (<see cref="ShippingStepCandidates"/>): güncel aday kümesi, onayda seçilen
/// kayıtların siparişleri, ödeme ve ücret girdisi.
///
/// <para><b>Sıra (önek sırası).</b> Yayının başlangıcı, yayın içinde <c>AddedAt</c>, eşitlikte Id (<see cref="Guid.CompareTo(Guid)"/>):
/// açık zaman sütunları; işaretli Id'ler de bu sıradadır.</para>
///
/// <para><b>Toplama girenler (<see cref="Counted"/>).</b> Kargo ücreti satırı ve <c>paidRequest</c> toplamlara, farka ve (b)'nin tek
/// yayın hesabına girmez: ücret <c>ShippingRules.FeeToRequest</c> ile hesaplanır, satırın kendisi de sayılsaydı iki kez sayılırdı;
/// <c>paidRequest</c> bu ödemeye sayılmaz. <c>blocked</c> satır toplama girer (kişinin bağsız siparişidir) ama işaret almaz.</para>
///
/// <para><b>Ön işaret.</b> (a) Onayda seçilen kayıtların siparişlerinin güncel aday kümesiyle kesişimi (kayıt kirasız,
/// <c>cumulative</c> ya da değişmiş olsa da kimlik istekten gelir); kesişim boş değilse yalnız (a) bakılır, işaretlenecek küme
/// kesişimin <c>blocked</c> olmayanlarıdır (hepsi <c>blocked</c> ise işaret yok: kimlik isteğindir, öbür satırın adımına aittir).
/// (a) boşsa (b): toplama giren adayların hepsi tek bir yayındaysa o yayının <c>paidRequest</c> ve <c>blocked</c> olmayan adayları,
/// ücret satırı dahil (ön işaret kuralı ona da uygulanır; başka yayındaki ücret satırı tek yayını bozmaz, işaret de almaz). Başka hâlde
/// hiçbir satır işaretli gelmez.</para>
///
/// <para><b>Yeterlilik.</b> Tutar işaret doğurmaz, yalnız geri çeker: seçilen kayıtların hepsi <c>session:</c> kapsamlıysa (a)
/// koşulsuz işaretlenir (§16-5); <c>cumulative</c> ya da <c>legacy</c> kayıt varsa (a) ve her zaman (b), ödeme işaretlenecek kümenin
/// borcundan (toplama giren ürünlerin toplamı + <c>FeeToRequest</c>) küçükse işaretlenmez, <c>shortBy</c> = borç − ödeme ("Ödeme
/// işaretlenecek siparişlerden X ₺ az").</para>
///
/// <para><b>İşaretsiz bilgi</b> (satır işaretlemez): en eskiden önek, tutarı ücretle (<c>FeeToRequest</c>) tam karşılayan ilk önek
/// (yoksa boş); son yayın, toplama giren adayların en yeni yayınının (başlangıç, eşitlikte Id) ürün toplamı, ücreti ve farkı (ödeme −
/// borç).</para>
/// </summary>
public static class ShippingPreMark
{
    /// <summary>Ön işaretin türü: onayda seçilen isteğin kümesi ((a)).</summary>
    public const string RequestKind = "request";

    /// <summary>Ön işaretin türü: bağsızların hepsi tek yayında ((b); tasarımın <c>singleStream</c>'i, S3a'nın kebab tel kuralı).</summary>
    public const string SingleStreamKind = "single-stream";

    /// <summary>
    /// Ön işaret, yeterlilik ve işaretsiz bilgi (sınıf özeti).
    /// </summary>
    /// <param name="orders">Güncel aday kümesi (sıra önemsiz).</param>
    /// <param name="requestOrders">Onayda seçilen kayıtların siparişleri (<c>RecordOrders</c>); aday olmayanlar kesişimde düşer.</param>
    /// <param name="requestAllSession">Seçilen kayıtların hepsi <c>session:</c> kapsamlı: (a) koşulsuz işaretlenir.</param>
    /// <param name="payment">Ödemenin tutarı.</param>
    /// <param name="shipping">Ücret girdisi: lisansın bugünkü ayarı ve kişinin alıcı-öder bayrağı.</param>
    public static PreMarkResult Compute(IReadOnlyList<PreMarkOrder> orders, IReadOnlySet<Guid> requestOrders, bool requestAllSession,
        decimal payment, ShippingRulesDto shipping)
    {
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(requestOrders);
        ArgumentNullException.ThrowIfNull(shipping);
        var sorted = Sorted(orders);
        var counted = Counted(sorted).ToList();

        var (preMarked, shortBy) = PreMark(sorted, counted, requestOrders, requestAllSession, payment, shipping);
        return new PreMarkResult(preMarked, shortBy, OldestPrefix(counted, payment, shipping), LastStream(counted, payment, shipping));
    }

    /// <summary>Toplamlara, farka ve (b)'nin tek yayın hesabına giren adaylar (sınıf özeti, "Toplama girenler"): kargo ücreti satırı ve
    /// <c>paidRequest</c> hariç, verilen sırayla. Aday ucunun yayın toplamları da bunu okur.</summary>
    public static IEnumerable<PreMarkOrder> Counted(IEnumerable<PreMarkOrder> orders) =>
        orders.Where(o => !o.IsShippingFee && !o.PaidRequest);

    /// <summary>Önek sırası (sınıf özeti, "Sıra"): yayının başlangıcı, <c>AddedAt</c>, Id.</summary>
    internal static List<PreMarkOrder> Sorted(IEnumerable<PreMarkOrder> orders) =>
        orders.OrderBy(o => o.StreamStartedAt).ThenBy(o => o.AddedAt).ThenBy(o => o.Id).ToList();

    /// <summary>(a), yoksa (b), yeterlilikle (sınıf özeti, "Ön işaret", "Yeterlilik").</summary>
    private static (ShippingPreMarkDto? PreMarked, decimal? ShortBy) PreMark(IReadOnlyList<PreMarkOrder> sorted,
        IReadOnlyList<PreMarkOrder> counted, IReadOnlySet<Guid> requestOrders, bool requestAllSession, decimal payment,
        ShippingRulesDto shipping)
    {
        var request = sorted.Where(o => requestOrders.Contains(o.Id) && !o.PaidRequest).ToList();
        if (request.Count > 0)
        {
            var marked = request.Where(o => !o.Blocked).ToList();
            if (marked.Count == 0) return (null, null);
            return requestAllSession ? (Mark(RequestKind, marked), null) : Sufficient(RequestKind, marked, payment, shipping);
        }

        var streams = counted.Select(o => o.StreamId).Distinct().ToList();
        if (streams.Count != 1) return (null, null);
        var single = sorted.Where(o => o.StreamId == streams[0] && !o.PaidRequest && !o.Blocked).ToList();
        return single.Count == 0 ? (null, null) : Sufficient(SingleStreamKind, single, payment, shipping);
    }

    /// <summary>Yeterlilik (sınıf özeti): ödeme işaretlenecek kümenin borcundan küçükse işaret yok, <c>shortBy</c> farktır.</summary>
    private static (ShippingPreMarkDto? PreMarked, decimal? ShortBy) Sufficient(string kind, IReadOnlyList<PreMarkOrder> marked,
        decimal payment, ShippingRulesDto shipping)
    {
        var debt = DebtOf(Counted(marked).Sum(o => o.Price), shipping);
        return payment < debt ? (null, debt - payment) : (Mark(kind, marked), null);
    }

    /// <summary>En eskiden önek (sınıf özeti, "İşaretsiz bilgi"): tutarı ücretle tam karşılayan ilk önek; yoksa boş.</summary>
    private static ShippingPrefixDto? OldestPrefix(IReadOnlyList<PreMarkOrder> counted, decimal payment, ShippingRulesDto shipping)
    {
        var total = 0m;
        for (var i = 0; i < counted.Count; i++)
        {
            total += counted[i].Price;
            var fee = FeeOf(total, shipping);
            if (total + fee == payment) return new ShippingPrefixDto(i + 1, total, fee);
        }

        return null;
    }

    /// <summary>Son yayın (sınıf özeti, "İşaretsiz bilgi"): toplama giren adayların en yeni yayını; yoksa boş.</summary>
    private static ShippingLastStreamDto? LastStream(IReadOnlyList<PreMarkOrder> counted, decimal payment, ShippingRulesDto shipping)
    {
        if (counted.Count == 0) return null;
        var newest = counted.OrderByDescending(o => o.StreamStartedAt).ThenByDescending(o => o.StreamId).First().StreamId;
        var total = counted.Where(o => o.StreamId == newest).Sum(o => o.Price);
        var fee = FeeOf(total, shipping);
        return new ShippingLastStreamDto(newest, total, fee, payment - total - fee);
    }

    /// <summary>Kümenin borcu: ürün toplamı + istenecek ücret (<see cref="ShippingRules.FeeToRequest"/>).</summary>
    private static decimal DebtOf(decimal productTotal, ShippingRulesDto shipping) => productTotal + FeeOf(productTotal, shipping);

    private static decimal FeeOf(decimal productTotal, ShippingRulesDto shipping) =>
        ShippingRules.FeeToRequest(shipping.Threshold, shipping.Fee, productTotal, shipping.RecipientPays);

    private static ShippingPreMarkDto Mark(string kind, IEnumerable<PreMarkOrder> marked) =>
        new(kind, marked.Select(o => o.Id).ToList());
}
