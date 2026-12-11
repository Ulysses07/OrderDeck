using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Bank.Expectations;

/// <summary>Bir kaydın okumada hesaplanan tutarları (<see cref="PaymentExpectationMath.Evaluate"/>).</summary>
/// <param name="Effective">Etkin tutar: kaydın borcu, tahsisler düşülmeden. Hesaplanamayan kayıtta istenen tutar; o da
/// bilinmiyorsa boş.</param>
/// <param name="Fee">Etkin tutarın içindeki kargo ücreti (hesaplanamayan kayıtta istekte istenen ücret, bilinmiyorsa 0).</param>
/// <param name="H1">Değişmemiş küme.</param>
/// <param name="H2">Kurala uyarak küçülen kümenin koşulları tutuyor; H1'den bağımsız hesaplanır (değişmemiş kümede de
/// tutabilir).</param>
/// <param name="CurrentNet">Güncel net tutar: güncel kümenin güncel fiyatları + ücret − istekte bakiyeden düşülen. Hesaplanamayan
/// kayıtta boş.</param>
public sealed record RecordAmounts(decimal? Effective, decimal Fee, bool H1, bool H2, decimal? CurrentNet);

/// <summary>Tahsis kuralının bir satırı (<see cref="PaymentExpectationMath.AllocateConfirm"/>,
/// <see cref="PaymentExpectationMath.AllocateReceipt"/>): birimin temsilcisine yazılacak tutar. Birim başına en çok bir satır,
/// tutar 0'dan büyük.</summary>
/// <param name="RecordId">Kayıt (<see cref="AllocationUnit.Representative"/>): tahsisin <c>ExpectationId</c>'si.</param>
/// <param name="Amount">Tutar.</param>
public sealed record AllocationLine(Guid RecordId, decimal Amount);

/// <summary>
/// Beklentinin saf çekirdeği (banka havalesi spec'i 2026-10-10 §2.1, §4.2, §4.6.1-2, §18.10; S3a planı Karar 8-9, S3b planı
/// Karar 8-9): kaydın etkin tutarı, kalanı, sipariş kümesinin H1/H2 hâli, seçimin güncel borcu, <c>OrderSetReliable</c> ve tahsis
/// kuralı (havalenin ve dekont onayının hangi birime ne kadar yazacağı). Veritabanı okumaz, yazmaz; girdisi okuyucunun anlık
/// görüntüsüdür (<see cref="ExpectationRecord"/>, <see cref="AllocationUnit"/>). Tutarlar <c>decimal</c>, eşitlik tam: tolerans ve
/// yuvarlama yok.
/// <para><b>Etkin tutar her okumada hesaplanır, hiçbir yere yazılmaz (§4.6.1-2, §18.10).</b> Küçülme bir tahsis satırı olarak
/// saklansaydı her "Evet"te yeniden yazılır, iptal geri alınınca ya da ödemeden sonra ücret doğunca bayatlar, başka kayda
/// (<c>Unconfirmed</c> kayıt, Birleştir/Ayır) yazılınca iki kez düşülürdü. Kalan <c>NetAmount</c>'tan hesaplansaydı iptal edilen
/// siparişin payı hayalet kalan olurdu: kayıt 14 gün açık görünür, sonraki "Evet"te seçili gelirdi. Kalan, güncel borç, liste ve
/// varsayılan seçim, tahsis ve fazla, §5-5 eşitliği ve dekont onayının tahsisi aynı değeri görür.</para>
/// <para><b>Tahsis yazan kod ayrı hesap kurmaz (§4.2, S3b planı Karar 8-9).</b> Birimin kalanı <see cref="Remaining"/>'dendir,
/// küçülme payı <c>NetAmount</c> eksi parası gelmiş tahsislerdir; hangi birime ne kadar yazılacağını yalnız
/// <see cref="AllocateConfirm"/> ("Evet") ve <see cref="AllocateReceipt"/> (dekont onayı) söyler. Yazıcı birimleri okuyucunun
/// görüntüsünden kurar ve satırları yazar, tutarı kendisi hesaplamaz: iki hesap ayrışsaydı liste ile tahsis farklı kalan
/// görürdü.</para>
/// <para>Kargo adımının doğum nedeni (§4.6.1-3) S3d'de bu çekirdekten kuruldu (S3a planı Karar 9, S3d planı Karar 5;
/// <c>PaymentShipmentSteps.BirthAsync</c>): H1/H2 okuyucunun kayıt tutarlarından (<see cref="RecordAmounts"/>), güncel borç
/// <see cref="CurrentDebt"/>'ten; <see cref="OrderSetReliable"/> yalnız <c>Confirmed</c> olayının değeri için çağrılır, neden
/// onun son satırına bağlanmadı (<c>PaymentShipmentStepRules.BirthReason</c>).</para>
/// </summary>
public static class PaymentExpectationMath
{
    /// <summary>İstenen tutar: <c>NetAmount ?? TotalBeforeBalance</c> (net tutarı boş <c>Unconfirmed</c> kirada bakiyeden önceki
    /// tutar, §2.1).</summary>
    public static decimal? Requested(ExpectationRecord r) => r.NetAmount ?? r.TotalBeforeBalance;

    /// <summary>
    /// Kaydın etkin tutarı, ücreti, H1/H2'si ve güncel net tutarı (§4.6.1-2, Karar 8).
    /// <list type="bullet">
    ///   <item><b>Etkin tutar</b> = Σ istekteki siparişler (iptal edilen 0; öbürü güncel fiyatının, <c>PriceAtRequest</c>'in ve
    ///   bağlı ve canlı adım siparişindeki <c>PriceAtApproval</c>'ın en küçüğü) + ücret − istekte bakiyeden düşülen
    ///   (<c>TBB − istenen</c>); en çok istenen tutar, tabanlanmaz (siparişi sonradan iptal edilen istekte bakiyeden düşülen eksi
    ///   kalan olarak görünür). İptal edilmeden kişiden çıkan sipariş de sayılır, <c>InPerson</c>'a bakılmaz: üyelik değişimi
    ///   borcu değiştirmez. Fiyat artışı borcu açmaz (etiketin <c>PaidPrice</c> kuralı gibi); hiçbir şey değişmediyse etkin tutar
    ///   <c>NetAmount</c>'tur.</item>
    ///   <item><b>Ücret</b> istekteki değerlerdendir; bugünkü ayara ve kişinin bugünkü alıcı-öder bayrağına bakılmaz (her okumada
    ///   hesaplandığı için sonraki bir ayar kaydı doğmuş ve ödenmiş ücreti siler ya da hiç istenmemiş ücret yazardı). Ücret
    ///   istemiş istekte (<c>TBB &gt; PT</c>) istekteki ücret <c>TBB − PT</c>; ücretsiz istekte etkin tutarın sayılan toplamından
    ///   <see cref="ShippingRules.FeeToRequest"/> ile istekteki eşik, ücret ve alıcı-öder değeriyle doğar: yarım ya da boş ayar
    ///   kapalıdır (<c>begin</c>'in kuralı), boş alıcı-öder ücret doğurmaz. En az bir sipariş varken hepsi iptal edildiyse ücret
    ///   yoktur.</item>
    ///   <item><b>H1</b> (değişmemiş küme): güncel küme (istekteki siparişlerden kişide kalan ve toplama giren) istekteki kümenin
    ///   tamamı ve her güncel fiyat <c>PriceAtRequest</c>'e eşit. İstekten sonra eklenen sipariş kümeyi değiştirmez.</item>
    ///   <item><b>H2</b> (kurala uyarak küçülen küme): düşen her sipariş iptal edilmiş (üyelik değişimi küçülme sayılmaz), kalan her
    ///   güncel fiyat <c>PriceAtRequest</c>'ten büyük değil ve güncel net tutar <c>NetAmount ?? istenen</c>'i (yani istenen
    ///   tutarı) aşmıyor. Son koşul, ucuz bir siparişin iptaliyle eşiğin altına düşüp ücreti doğan kümeyi ayırır (950 + 60
    ///   ücretsizken 60 iptal edilince 950 + 80).</item>
    ///   <item><b>Hesaplanamayan kayıt</b> (Karar 8b): siparişsiz, boş <c>PriceAtRequest</c>, sunucuda bulunmayan sipariş ya da boş
    ///   PT/TBB (kirasız kayıt, S3a öncesi kira, geri alma penceresi). Etkin tutar istenen tutardır, H1/H2 yok, güncel net boş.
    ///   "Hepsi iptal" kolu boş kümede doğru çıkacağı için siparişsiz kayıt da buradadır.</item>
    /// </list>
    /// </summary>
    /// <param name="r">Kayıt.</param>
    /// <param name="orders">Siparişlerin güncel hâli, Id'ye göre; kayıttaki siparişlerden eksik olan "bulunmayan sipariş"tir.</param>
    /// <param name="steps">Kişi×kapsamın adım siparişleri. Kaydın siparişine <c>OrderId</c> ile eşlenir (adım siparişinin
    /// <c>RecordId</c>'si boş ya da başka kayıt olsa da, Karar 8e); yalnız bağlı (<c>BoundShipmentId</c> ve <c>BoundSetAt</c>
    /// dolu) ve canlı adımınki sayılır: donmuş ama bağlanmamış satır ve geri alınmış onayın adımı borcu düşürmez.</param>
    public static RecordAmounts Evaluate(
        ExpectationRecord r, IReadOnlyDictionary<Guid, ExpectationOrder> orders, IReadOnlyList<ExpectationStepOrder> steps)
    {
        var requested = Requested(r);
        var unknown = new RecordAmounts(requested, RequestedFee(r), H1: false, H2: false, CurrentNet: null);
        if (requested is not { } asked || r.ProductTotal is null || r.TotalBeforeBalance is not { } beforeBalance
            || r.Orders.Count == 0)
            return unknown;

        var lines = new List<(Guid OrderId, ExpectationOrder Order, decimal AtRequest)>(r.Orders.Count);
        foreach (var line in r.Orders)
        {
            if (line.PriceAtRequest is not { } atRequest || !orders.TryGetValue(line.OrderId, out var order)) return unknown;
            lines.Add((line.OrderId, order, atRequest));
        }

        var approvalPrices = ApprovalPrices(steps);
        decimal counted = 0m, currentPrices = 0m;
        bool anyUncancelled = false, unchanged = true, droppedAllCancelled = true, noneAboveRequest = true;
        foreach (var (orderId, order, atRequest) in lines)
        {
            var cancelled = order.CancelledAt is not null;
            if (!cancelled)
            {
                anyUncancelled = true;
                var price = Math.Min(order.Price, atRequest);
                counted += approvalPrices.TryGetValue(orderId, out var atApproval) ? Math.Min(price, atApproval) : price;
            }

            if (order.InPerson && order.Contributes)
            {
                currentPrices += order.Price;
                unchanged &= order.Price == atRequest;
                noneAboveRequest &= order.Price <= atRequest;
            }
            else
            {
                unchanged = false;
                droppedAllCancelled &= cancelled;
            }
        }

        var requestedFee = RequestedFee(r);
        var fee = !anyUncancelled ? 0m
            : requestedFee > 0m ? requestedFee
            : ShippingRules.FeeToRequest(
                r.ShippingThresholdAtRequest, r.ShippingFeeAtRequest, counted, r.RecipientPaysAtRequest ?? true);
        var fromBalance = beforeBalance - asked;
        var effective = Math.Min(asked, counted + fee - fromBalance);
        var currentNet = currentPrices + fee - fromBalance;
        var h2 = droppedAllCancelled && noneAboveRequest && currentNet <= asked;
        return new RecordAmounts(effective, fee, unchanged, h2, currentNet);
    }

    /// <summary>
    /// Kalan (§2.1, §18.10): etkin tutar eksi geri alınmamış tahsisler. Parası gelmiş tahsisler (<c>Payment</c>, <c>OffBank</c>)
    /// kalanı eksiye indirebilir (fazla ödenmiş görünür); ödemesiz kapanış (<c>Waived</c>, <c>Cancelled</c>) kalanı en çok 0'a
    /// indirir, yoksa "Kalanı sil"den sonra iptal edilen sipariş fazla ödememiş müşteriyi fazla ödenmiş gösterirdi. Taban = etkin −
    /// parası gelmiş; taban ≤ 0 ise kalan tabandır, değilse <c>max(0, taban − ödemesiz)</c>. Etkin tutar boşsa boş. Hangi
    /// tahsislerin düşüleceğini çağıran seçer: kişi×kapsam düzeyinde kapsamın kayıtlarınınki, Birleştir/Ayır kapsamında yalnız
    /// kaydınki (§2.1, §2.2).
    /// </summary>
    public static decimal? Remaining(decimal? effective, IEnumerable<ExpectationAllocation> allocations)
    {
        if (effective is not { } owed) return null;

        decimal paid = 0m, closedWithoutPayment = 0m;
        foreach (var allocation in allocations)
        {
            if (allocation.ReversedAt is not null) continue;
            switch (allocation.Kind)
            {
                case PaymentAllocationKind.Payment:
                case PaymentAllocationKind.OffBank:
                    paid += allocation.Amount;
                    break;
                case PaymentAllocationKind.Waived:
                case PaymentAllocationKind.Cancelled:
                    closedWithoutPayment += allocation.Amount;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(allocations), allocation.Kind, "Bilinmeyen tahsis türü.");
            }
        }

        var floor = owed - paid;
        return floor <= 0m ? floor : Math.Max(0m, floor - closedWithoutPayment);
    }

    /// <summary>Güncel borç (§4.6.1-2): seçilen kişi×kapsamların kalanlarının toplamı; kalanı 0 ya da altında olan ve boş kalan 0
    /// sayılır.</summary>
    public static decimal CurrentDebt(IEnumerable<decimal?> remainings) => remainings.Sum(r => r is > 0m ? r.Value : 0m);

    /// <summary>
    /// Seçimin sipariş kümesi kargoya kart açılmadan, kendiliğinden bağlanabilir mi (§2.6'nın ölçüm değeri, S3a planı Karar 9):
    /// seçim boş değil; her kayıt kira (<c>Lease</c>), <c>session:</c> kapsamlı, etkin hâli <c>Delivered</c> ya da
    /// <c>Unconfirmed</c>; her kayıtta H1 ya da H2; H1'siz (yalnız kurala uyarak küçülmüş) kayıt varsa ödeme seçimin güncel
    /// borcundan büyük değil (Karar 9, cevap 2; §2.6'nın "eşit" lafzından ayrılır, metni docs işinde). Eksik ödemede küme
    /// istekten bilinir: adım <c>Shortage</c>'la sorulur, sipariş seçme kartı açılmaz (§4.6.1-2/3); değişmemiş kümede (H1) de
    /// küçülmüşte de <c>true</c>'dur. Küçülmüş kümede fazla ödemede neden <c>OrdersChanged</c>'dır, kart açılır (§4.6.1-2):
    /// <c>false</c>. Tek tanım burasıdır; değerlendirme olayı buradan çağırır, kargo adımının doğumu da (<c>Confirmed</c>
    /// olayının değeri) S3d'de buraya bağlandı.
    /// </summary>
    /// <param name="selection">Varsayılan seçimin kayıtları ve tutarları.</param>
    /// <param name="payment">Havalenin tutarı.</param>
    /// <param name="currentDebt">Seçimin güncel borcu (<see cref="CurrentDebt"/>).</param>
    public static bool OrderSetReliable(
        IReadOnlyList<(ExpectationRecord Record, RecordAmounts Amounts)> selection, decimal payment, decimal currentDebt)
    {
        if (selection.Count == 0) return false;

        var anyShrunk = false;
        foreach (var (record, amounts) in selection)
        {
            if (record.Kind != PaymentRequestKind.Lease
                || !record.ScopeKey.StartsWith(PaymentRequestRules.SessionScopePrefix, StringComparison.Ordinal)
                || record.State is not (PaymentRequestState.Delivered or PaymentRequestState.Unconfirmed))
                return false;
            if (amounts.H1) continue;
            if (!amounts.H2) return false;
            anyShrunk = true;
        }

        return !anyShrunk || payment <= currentDebt;
    }

    /// <summary>
    /// Havalenin ("Evet") tahsisi (§4.2, §2.2; S3b planı Karar 8). Birimler istek anı (eşitlikte temsilcinin Id'si) sırasıyla, en
    /// eskiden. <b>Faz 1:</b> kalanı 0'dan büyük birimlere kalanlarına dek; sonuncusu kısmen kapanabilir (eksik ödeme).
    /// <b>Faz 2:</b> havale seçilen kalanları aşıyorsa artan, aynı sırayla küçülmüş birimlere (<see cref="AllocationUnit.Shrunk"/>)
    /// parası gelmiş tahsisleri <c>NetAmount</c>'a varana dek yazılır (<c>NetAmount − Paid</c>, faz 1'in yazdığı dahil), kalanı 0
    /// ya da altında olsa da; kalan eksiye iner ("X ₺ fazla ödenmiş görünüyor", §2.1). Yoksa iptalden sonra istenen tutarı ödeyen
    /// müşterinin parasının bir kısmı kayda bağlanmaz, iptal geri alınınca tam ödenmiş istek yeniden açılırdı. Bundan da artan
    /// yazılmaz (fazla, S5). Kalanı 0 ya da altındaki küçülmemiş birim tahsis almaz (seçimi yalnız bağsız siparişlerini kargo adımına
    /// verir), kalanı bilinmeyen birim de almaz. Kalan birimin tahsislerinden hesaplandığı için küçülme ikinci ödemede bir daha
    /// düşmez (§18.10).
    /// </summary>
    /// <param name="units">Seçilen birimler (yalnız <c>session:</c>; birimi kuran süzer).</param>
    /// <param name="amount">Havalenin tutarı.</param>
    /// <returns>Birim başına temsilciye tek satır, birimlerin sırasıyla; tahsis yoksa boş.</returns>
    public static IReadOnlyList<AllocationLine> AllocateConfirm(IReadOnlyList<AllocationUnit> units, decimal amount)
    {
        var ordered = InOrder(units);
        var taken = new decimal[ordered.Count];
        var left = amount;

        for (var i = 0; i < ordered.Count && left > 0m; i++)
        {
            if (ordered[i].Remaining is not { } remaining || remaining <= 0m) continue;
            taken[i] = Math.Min(remaining, left);
            left -= taken[i];
        }

        for (var i = 0; i < ordered.Count && left > 0m; i++)
        {
            var share = Math.Min(ShrinkShare(ordered[i], taken[i]), left);
            taken[i] += share;
            left -= share;
        }

        return ordered
            .Select((unit, i) => (unit.Representative, Amount: taken[i]))
            .Where(x => x.Amount > 0m)
            .Select(x => new AllocationLine(x.Representative, x.Amount))
            .ToList();
    }

    /// <summary>
    /// Dekont onayının tahsisi (§4.2 son paragrafı; S3b planı Karar 9). İlk tutan kural:
    /// <list type="number">
    ///   <item>Kalanı tutara eşit tek birim: hepsi ona.</item>
    ///   <item>Tutar tek bir küçülmüş birimin [kalan, <c>NetAmount − Paid</c>] aralığında (iki uç dahil): hepsi ona, kalanı eksiye
    ///   iner. Kalanı 0 ya da altındaki küçülmüş birim de adaydır.</item>
    ///   <item>Tutar açıkların (kalanı 0'dan büyük birimler) toplamı ile o toplama küçülmüş birimlerin küçülme paylarının eklendiği
    ///   toplam arasında (iki uç dahil): hepsi, <see cref="AllocateConfirm"/>'ün iki fazıyla (açıklar kalanlarına dek, artan aynı
    ///   sırayla küçülmüşlere).</item>
    ///   <item>Tek açık birim var ve tutar onun kalanından küçük: kısmen ona.</item>
    ///   <item>Yoksa kural tahsis üretmez (null): beklenti açık kalır, müşteride "beklentiye bağlanmamış onaylı ödeme" oluşur
    ///   (§5-6).</item>
    /// </list>
    /// Tam eşitliğe aralıktan önce bakılır: aynı adımda bakılsaydı biri küçülmüş iki açık istekte öbürüne tam eşit dekont iki
    /// eşleşme bulur, hiç tahsis edilmezdi. Bir adımda birden çok eşleşme belirsizliktir, sonraki adıma geçilmez (sahip kararı
    /// §16-9'un ilkesi): güçlü kanıt (tam eşitlik ya da tek aralık) belirsizken daha zayıf kurala düşmek parayı tahminle bir
    /// isteğe yazardı. Tutar açıkların toplamına tam eşit olsa da geçilmez: toplam, aralığı tutan küçülmüş birimlerden birinin
    /// küçülmeden önceki kalanına da denk gelebilir (160'tan 80'e küçülmüş iki birim, 160'lık dekont: ikisi mi, biri mi
    /// ödendi bilinmez). Kalanı 0 ya da altındaki küçülmemiş birim ve kalanı bilinmeyen birim hiçbir adımda sayılmaz. Tutar 0 ya da
    /// altındaysa (gönderimde tutarı okunamayan dekont 0 yazılır) kural tahsis üretmez: aralık ya da kısmi kural 0'lık satır
    /// yazardı.
    /// </summary>
    /// <param name="units">Aday birimler; birimi kuran seçer (S3b planı Karar 9).</param>
    /// <param name="amount">Dekontun tutarı.</param>
    /// <returns>Birim başına temsilciye tek satır; kural tahsis üretemezse null.</returns>
    public static IReadOnlyList<AllocationLine>? AllocateReceipt(IReadOnlyList<AllocationUnit> units, decimal amount)
    {
        if (amount <= 0m) return null;

        var known = InOrder(units).Where(u => u.Remaining is not null).ToList();
        var open = known.Where(u => u.Remaining > 0m).ToList();

        var equal = open.Where(u => u.Remaining == amount).ToList();
        if (equal.Count > 1) return null;
        if (equal is [var single]) return [new AllocationLine(single.Representative, amount)];

        var inRange = known
            .Where(u => u is { Shrunk: true, NetAmount: { } net } && u.Remaining <= amount && amount <= net - u.Paid)
            .ToList();
        if (inRange.Count > 1) return null;
        if (inRange is [var shrunk]) return [new AllocationLine(shrunk.Representative, amount)];

        var openSum = open.Sum(u => u.Remaining.GetValueOrDefault());
        var widest = openSum + known.Sum(u => ShrinkShare(u, Math.Max(u.Remaining.GetValueOrDefault(), 0m)));
        if (openSum <= amount && amount <= widest) return AllocateConfirm(known, amount);

        if (open is [var only] && amount < only.Remaining) return [new AllocationLine(only.Representative, amount)];

        return null;
    }

    /// <summary>İstekte istenen ücret: <c>TBB − PT</c>, ikisi de dolu ve TBB büyükse; yoksa 0. Kargo izleyicisinin ücret tavanı da bunu
    /// okur (istekte ücret istenmişse ücret sayılandan doğmaz).</summary>
    internal static decimal RequestedFee(ExpectationRecord r) =>
        r is { ProductTotal: { } productTotal, TotalBeforeBalance: { } beforeBalance } && beforeBalance > productTotal
            ? beforeBalance - productTotal
            : 0m;

    /// <summary>Sipariş başına bağlı (<c>BoundShipmentId</c> ve <c>BoundSetAt</c> dolu) ve canlı adım siparişlerinin en küçük
    /// <c>PriceAtApproval</c>'ı (Karar 8e).</summary>
    private static Dictionary<Guid, decimal> ApprovalPrices(IReadOnlyList<ExpectationStepOrder> steps)
    {
        var prices = new Dictionary<Guid, decimal>();
        foreach (var step in steps)
        {
            if (!step.StepLive || step.BoundShipmentId is null || step.BoundSetAt is null) continue;
            prices[step.OrderId] = prices.TryGetValue(step.OrderId, out var other)
                ? Math.Min(other, step.PriceAtApproval)
                : step.PriceAtApproval;
        }

        return prices;
    }

    /// <summary>Tahsis kuralının sırası: istek anı, eşitlikte temsilcinin Id'si (en eskiden; okuyucunun sırası).</summary>
    private static List<AllocationUnit> InOrder(IReadOnlyList<AllocationUnit> units) =>
        units.OrderBy(u => u.RequestedAt).ThenBy(u => u.Representative).ToList();

    /// <summary>Küçülme payı (S3b planı Karar 8): küçülmüş birimin, bu tahsiste ona yazılan <paramref name="taken"/>'dan sonra
    /// parası gelmiş tahsisleri <c>NetAmount</c>'a varana dek alabileceği, en az 0. Küçülmemiş ya da kalanı bilinmeyen birimde
    /// 0.</summary>
    private static decimal ShrinkShare(AllocationUnit unit, decimal taken) =>
        unit is { Shrunk: true, Remaining: not null, NetAmount: { } net } ? Math.Max(0m, net - unit.Paid - taken) : 0m;
}
