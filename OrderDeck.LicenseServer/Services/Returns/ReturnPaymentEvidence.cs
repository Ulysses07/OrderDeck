using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// Bir siparişin ödeme kanıtı (iade planı 2026-12-16 G08). <paramref name="EligibleAmount"/> G07'nin satır matrahıdır.
/// Kanıt yoksa <paramref name="Paid"/> yanlış ve tutar 0'dır. İptal edilmiş siparişte kanıt olsa da tutar 0'dır: iptal borcu
/// zaten düşürdü.
/// </summary>
public sealed record ReturnPayment(bool Paid, decimal EligibleAmount)
{
    /// <summary>Kanıt yok.</summary>
    public static readonly ReturnPayment None = new(false, 0m);
}

/// <summary>
/// İade alacağının matrahını siparişin kanıtlanmış ödemesinden çözer (iade planı 2026-12-16 G08, "Ödeme kanıtı"). Saf okuyucudur:
/// yazmaz, izlemez. G23 listede, G28 kayıtta kilit altında aynı sonucu okur. Sipariş satırları çağırandan gelir, yeniden okunmaz.
///
/// <para><b>Kanıt sırası.</b> Güncel fiyat, <see cref="Order.PaidPrice"/>, salt istek, kargo tarihi ve karttaki serbest tutarlı
/// hareket tek başına tahsilat değildir. Sırayla:</para>
/// <list type="number">
///   <item><b>Banka onayı.</b> Siparişin dışlanmamış <see cref="PaymentShipmentStepOrder"/> satırı canlı adımda
///   (<c>Reverting</c> ya da <c>Closed</c> değil), bağı ve damgası siparişin bugünkü bağıyla aynı, ödemesi <c>Approved</c> ve
///   sipariş aynı lisans ve müşterinin geçerli dosyasında. Onay fiyatı üst sınırdır. Eksik tahsilat
///   yalnız tek ürünlü kapsamda ürüne bağlanabilir.</item>
///   <item><b>Bakiye.</b> Bir kapsamda (<see cref="PaymentRequestRecord.ScopeKey"/>) siparişi
///   <see cref="PaymentRequestRecordOrder.OrderId"/> ile kapsayan son kesin (<see cref="PaymentRequestState.Delivered"/>)
///   isteğin tamamı bakiyeden karşılanmış (<c>FullyFromBalance</c>). Masaüstünün ölçütüyle aynı, kapsam başına: öbür
///   kapsamın sonraki isteği bunu düşürmez. Ödenen tutar ilk <c>PaidPrice</c>, yoksa istekteki fiyat, o da yoksa fiyat.</item>
///   <item><b>Eski dekont akışı.</b> Ürün bazında adım satırı hiç yoksa mevcut sistemin ödeme saydığı kargo bağı: sipariş aynı
///   lisans ve müşterinin geçerli dosyasında. Ödenen tutar <c>PaidPrice ?? Price</c>. Geri alınmış ya da reddedilmiş onayın
///   satırı varsa bu yol onu canlandırmaz. Plan gereği ("ürün bazında başka kayıt yoksa") her dışlanmamış adım satırı bu
///   yolu kapatır; siparişi bağlamamış onaylı ödemenin satırı da (ör. başka yoldan bağlı siparişi atlayan koşucu, kargolanmış
///   dosyada geri almadan sonra yeniden onay). O sipariş ödenmiş olsa da kanıtsız döner: bilerek temkinli, eksik alacağı
///   sahip kart geçmişiyle karşılaştırarak düzeltir (G34).</item>
/// </list>
/// <para>İki yoldaki ödenen tutar <see cref="LabelRules.PaidPriceOnCorrection"/> kuralıyla çözülür: ödenmiş etiketin ilk
/// düzeltmede saklanan fiyatı, saklanmamışsa düzeltmeden önceki fiyat. Geçerli dosya: siparişin <c>ShipmentId</c>'si aynı
/// lisanstaki bir dosya ve iki müşteri Id'si aynı asıl kayda çözülür (<see cref="CustomerIdResolver.CanonicalHexOfAsync"/>;
/// birleşmiş kopyanın siparişi asılın dosyasında olabilir).</para>
///
/// <para><b>Sonradan doğrulanan fark.</b> Ödenen tutar yalnız kanıttan sonra başlamış, <b>yalnız bu siparişi</b> kapsayan ve
/// istekteki fiyatı doğrulanmış tutarın üstünde olan isteklerle artar. Her istek bir kez sayılır: geri alınmamış
/// <c>Payment</c> (onaylı ödeme) ve <c>OffBank</c> tahsisleri ile kesin istekte bakiyeden düşülen. İstekte istenen kargo ücreti
/// önce düşer; yalnız ücreti karşılayan para fark doğrulamaz. Banka yolunun kendi ödemesi farka ikinci kez girmez. Artış
/// istekteki fiyatla sınırlıdır. <c>Waived</c> ve <c>Cancelled</c> tahsilat değildir. Çok ürünlü istekteki belirsiz fark
/// satırlara dağıtılmaz, ürünle eşlenemeyen fark eklenmez, karttaki elle iade siparişe bağlanmaz. Fiyat düşüşü ödenen tutarı
/// azaltmaz: düzeltilmiş fiyat farkın geri ödendiğini kanıtlamaz (bilinen elle iade için uyarı ekrandadır, G34).</para>
///
/// <para>Kargo ücreti satırı ve geçici yedek ürün tutarı taşımaz: kanıtsız döner. Başka lisansın siparişi de öyle. Önceki
/// fiziksel iade bağı bu okumanın değil, G23 uygunluğunun konusudur.</para>
/// </summary>
public sealed class ReturnPaymentEvidence(LicenseDbContext db, CustomerIdResolver customerIds)
{
    /// <summary>Tek sorguya giren en çok Id (SQL Server'ın 2100 parametre sınırının altında).</summary>
    private const int LoadChunk = 1000;

    private static readonly IReadOnlySet<Guid> NoPayments = new HashSet<Guid>();

    /// <summary>Siparişlerin ödeme kanıtı, sipariş Id'sine göre. Her girdi siparişi sonuçta bulunur.</summary>
    /// <param name="licenseId">Lisans: bütün kanıtlar bu lisanstan okunur.</param>
    /// <param name="orders">Siparişler (çağıranın okuduğu hâl).</param>
    /// <param name="ct">İptal.</param>
    /// <param name="hold">Kayıt sonunda okunan kanıtları işlem bitene kadar koru.</param>
    public async Task<IReadOnlyDictionary<Guid, ReturnPayment>> ReadAsync(
        Guid licenseId, IReadOnlyList<Order> orders, CancellationToken ct, bool hold = false)
    {
        ArgumentNullException.ThrowIfNull(orders);
        var result = new Dictionary<Guid, ReturnPayment>();
        var candidates = new List<Order>();
        foreach (var order in orders)
        {
            ArgumentNullException.ThrowIfNull(order, nameof(orders));
            if (!result.TryAdd(order.Id, ReturnPayment.None)) continue;
            if (order.LicenseId == licenseId && !order.IsShippingFee && !order.IsTentativeBackup) candidates.Add(order);
        }

        if (candidates.Count == 0) return result;

        var ids = candidates.Select(o => o.Id).ToList();
        var steps = await StepRowsAsync(licenseId, ids, ct, hold);
        var requests = await RequestsAsync(licenseId, ids, ct, hold);
        var files = await ValidFilesAsync(licenseId, candidates, ct, hold);
        var approved = await ApprovedPaymentsAsync(licenseId,
            steps.Select(s => s.PaymentId)
                .Concat(requests.Allocations.Where(a => a.PaymentId is not null).Select(a => a.PaymentId!.Value)),
            ct, hold);

        var stepsByOrder = steps.ToLookup(s => s.OrderId);
        var linesByOrder = requests.Lines.ToLookup(l => l.OrderId);
        foreach (var order in candidates)
        {
            var lines = linesByOrder[order.Id].ToList();
            if (Proof(order, stepsByOrder[order.Id].ToList(), lines, requests, files.Contains(order.Id), approved)
                is not { } proof)
                continue;

            var paid = proof.Paid + VerifiedIncrease(proof, lines, requests, approved);
            result[order.Id] = new ReturnPayment(true, order.CancelledAt is null ? paid : 0m);
        }

        return result;
    }

    /// <summary>Siparişin ödeme kanıtı ve ödenen tutarı (sınıf özeti, "Kanıt sırası"); kanıt yoksa null.</summary>
    private static PaymentProof? Proof(
        Order order, List<StepRow> steps, List<RequestLine> lines, Requests requests,
        bool validFile, IReadOnlyDictionary<Guid, decimal> approved)
    {
        var live = steps
            .Where(s => s.State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed)
                        && approved.ContainsKey(s.PaymentId)
                        && s.BoundShipmentId is { } bound && bound == order.ShipmentId
                        && s.BoundSetAt is { } boundAt && boundAt == order.ShipmentSetAt)
            .ToList();
        if (validFile && live.Count > 0)
        {
            var ceiling = live.Min(s => s.PriceAtApproval);
            var paid = 0m;
            foreach (var step in live)
            {
                if (step.RecordId is not { } id)
                {
                    // Eski adımlarda talep yok. Aynı tahsilatı birden çok ürüne dağıtma.
                    if (step.SingleOrder) paid = Math.Max(paid, approved[step.PaymentId]);
                    continue;
                }
                if (!requests.Records.TryGetValue(id, out var record) || !lines.Any(l => l.RecordId == id))
                    continue;

                var amount = ProductPayment(record, requests, approved, NoPayments);
                if (requests.ScopeSizes.GetValueOrDefault(id) == 1)
                    paid = Math.Max(paid, amount);
                else if (record.ProductTotal is > 0m && amount >= record.ProductTotal &&
                         lines.First(l => l.RecordId == id).PriceAtRequest is { } price)
                    paid = Math.Max(paid, price);
            }
            return new PaymentProof(Math.Min(ceiling, paid), live.Min(s => s.CreatedAt), FromRequest: null,
                live.Select(s => s.PaymentId).ToHashSet());
        }

        // Kapsam başına (masaüstünün CorrectedPaymentRequests ölçütü): bir kapsamın siparişi kapsayan son kesin isteği
        // tamamen bakiyeden karşılandıysa ödendi; öbür kapsamın sonraki isteği bunu düşürmez. Birden çok kapsam uyarsa
        // en son istek kanıttır.
        var last = Newest(lines
                .Select(l => (Line: l, Record: requests.Records.GetValueOrDefault(l.RecordId)))
                .Where(x => x.Record is { State: PaymentRequestState.Delivered })
                .GroupBy(x => x.Record!.ScopeKey, StringComparer.Ordinal)
                .Select(scope => Newest(scope).First())
                .Where(x => x.Record!.FullyFromBalance == true))
            .FirstOrDefault();
        if (last.Record is { } balance)
            return new PaymentProof(
                LabelRules.PaidPriceOnCorrection(order.PaidPrice, last.Line.PriceAtRequest ?? order.Price,
                    linkedToShipment: false, paidFromBalance: true)!.Value,
                balance.StartedAt, FromRequest: balance.Id, NoPayments);

        if (validFile && steps.Count == 0)
            return new PaymentProof(
                LabelRules.PaidPriceOnCorrection(order.PaidPrice, order.Price, linkedToShipment: true, paidFromBalance: false)!
                    .Value,
                order.ShipmentSetAt, FromRequest: null, NoPayments);

        return null;
    }

    /// <summary>İstekleri en yeniden eskiye sıralar: bitiş (yoksa başlangıç) anı, başlangıç anı, Id.</summary>
    private static IOrderedEnumerable<(RequestLine Line, RequestRow? Record)> Newest(
        IEnumerable<(RequestLine Line, RequestRow? Record)> requests) =>
        requests
            .OrderByDescending(x => x.Record!.FinishedAt ?? x.Record!.StartedAt)
            .ThenByDescending(x => x.Record!.StartedAt)
            .ThenByDescending(x => x.Record!.Id);

    /// <summary>Kanıttan sonra doğrulanan, henüz ödenen tutara girmemiş fark (sınıf özeti, "Sonradan doğrulanan fark").</summary>
    private static decimal VerifiedIncrease(
        PaymentProof proof, List<RequestLine> lines, Requests requests, IReadOnlyDictionary<Guid, decimal> approved)
    {
        // Bağ anı bilinmeyen eski dekont bağında "sonra" tanımsızdır: fark doğrulanmaz.
        if (proof.Since is not { } since) return 0m;

        var verified = proof.Paid;
        var later = lines
            .Select(l => (Line: l, Record: requests.Records.GetValueOrDefault(l.RecordId)))
            .Where(x => x.Record is not null
                        && (x.Record.Id == proof.FromRequest || x.Record.StartedAt > since)
                        && requests.ScopeSizes.GetValueOrDefault(x.Record.Id) == 1)
            .OrderBy(x => x.Record!.StartedAt)
            .ThenBy(x => x.Record!.Id);
        foreach (var (line, record) in later)
        {
            if (line.PriceAtRequest is not { } atRequest || atRequest <= verified) continue;

            var productPaid = ProductPayment(record!, requests, approved, proof.OwnPayments);
            if (productPaid <= 0m) continue;

            verified += Math.Min(atRequest - verified, productPaid);
        }

        return verified - proof.Paid;
    }

    private static decimal ProductPayment(RequestRow record, Requests requests,
        IReadOnlyDictionary<Guid, decimal> approved, IReadOnlySet<Guid> alreadyCounted)
    {
        var allocations = requests.Allocations.Where(a => a.ExpectationId == record.Id).ToList();
        var money = allocations.Where(a => a.Kind == PaymentAllocationKind.OffBank).Sum(a => a.Amount);
        foreach (var group in allocations.Where(a => a.Kind == PaymentAllocationKind.Payment).GroupBy(a => a.PaymentId))
            if (group.Key is { } id && !alreadyCounted.Contains(id) && approved.TryGetValue(id, out var received))
                money += Math.Min(received, group.Sum(a => a.Amount));

        if (record.State == PaymentRequestState.Delivered) money += record.AppliedAmount ?? 0m;
        var fee = record is { TotalBeforeBalance: { } before, ProductTotal: { } total }
            ? Math.Max(0m, before - total) : 0m;
        return Math.Max(0m, money - fee);
    }

    /// <summary>Siparişlerin dışlanmamış adım satırları, adımın hâli ve ödemesiyle. İzlemesiz.</summary>
    private async Task<List<StepRow>> StepRowsAsync(Guid licenseId, List<Guid> orderIds, CancellationToken ct, bool hold)
    {
        var rows = new List<StepRow>();
        var steps = db.PaymentShipmentSteps.WithHoldLock(hold).AsNoTracking().Where(s => s.LicenseId == licenseId);
        var lines = db.PaymentShipmentStepOrders.WithHoldLock(hold).AsNoTracking().Where(r => r.LicenseId == licenseId);
        var linked = from line in lines join step in steps on line.StepId equals step.Id select new { line, step };
        foreach (var chunk in orderIds.Chunk(LoadChunk))
            rows.AddRange(await linked
                .Where(r => chunk.Contains(r.line.OrderId) && !r.line.Excluded)
                .Select(r => new StepRow(r.line.OrderId, r.step.PaymentId, r.step.State, r.step.CreatedAt,
                    r.line.PriceAtApproval, r.line.BoundShipmentId, r.line.BoundSetAt, r.line.RecordId,
                    r.line.RecordId == null && !linked.Any(other => other.step.PaymentId == r.step.PaymentId
                        && other.line.OrderId != r.line.OrderId)))
                .ToListAsync(ct));
        return rows;
    }

    /// <summary>Siparişleri kapsayan istekler: satırları, kayıtları, kapsadıkları farklı sipariş sayısı ve geri alınmamış
    /// tahsilat tahsisleri (<c>Payment</c>, <c>OffBank</c>). İzlemesiz.</summary>
    private async Task<Requests> RequestsAsync(Guid licenseId, List<Guid> orderIds, CancellationToken ct, bool hold)
    {
        var lines = new List<RequestLine>();
        foreach (var chunk in orderIds.Chunk(LoadChunk))
            lines.AddRange(await db.PaymentRequestRecordOrders.WithHoldLock(hold).AsNoTracking()
                .Where(o => o.LicenseId == licenseId && chunk.Contains(o.OrderId))
                .Select(o => new RequestLine(o.RecordId, o.OrderId, o.PriceAtRequest))
                .ToListAsync(ct));

        var recordIds = lines.Select(l => l.RecordId).Distinct().ToList();
        var records = new Dictionary<Guid, RequestRow>();
        var scope = new List<(Guid RecordId, Guid OrderId)>();
        var allocations = new List<AllocationRow>();
        foreach (var chunk in recordIds.Chunk(LoadChunk))
        {
            foreach (var record in await db.PaymentRequestRecords.WithHoldLock(hold).AsNoTracking()
                         .Where(r => r.LicenseId == licenseId && chunk.Contains(r.Id))
                         .Select(r => new RequestRow(r.Id, r.ScopeKey, r.State, r.ProductTotal, r.TotalBeforeBalance,
                             r.AppliedAmount, r.FullyFromBalance, r.StartedAt, r.FinishedAt))
                         .ToListAsync(ct))
                records[record.Id] = record;

            scope.AddRange((await db.PaymentRequestRecordOrders.WithHoldLock(hold).AsNoTracking()
                    .Where(o => chunk.Contains(o.RecordId))
                    .Select(o => new { o.RecordId, o.OrderId })
                    .ToListAsync(ct))
                .Select(o => (o.RecordId, o.OrderId)));

            allocations.AddRange(await db.PaymentExpectationAllocations.WithHoldLock(hold).AsNoTracking()
                .Where(a => a.LicenseId == licenseId && chunk.Contains(a.ExpectationId) && a.ReversedAt == null
                            && (a.Kind == PaymentAllocationKind.Payment || a.Kind == PaymentAllocationKind.OffBank))
                .Select(a => new AllocationRow(a.ExpectationId, a.Kind, a.Amount, a.PaymentId))
                .ToListAsync(ct));
        }

        var sizes = scope
            .GroupBy(s => s.RecordId)
            .ToDictionary(g => g.Key, g => g.Select(s => s.OrderId).Distinct().Count());
        return new Requests(lines.Where(l => records.ContainsKey(l.RecordId)).ToList(), records, sizes, allocations);
    }

    /// <summary>Aynı lisansta var olan ve müşterisi siparişin müşterisiyle aynı asıl kayda çözülen dosyaya bağlı siparişler.</summary>
    private async Task<HashSet<Guid>> ValidFilesAsync(Guid licenseId, List<Order> orders, CancellationToken ct, bool hold)
    {
        var linked = orders.Where(o => o.ShipmentId is not null && o.CustomerId.Length > 0).ToList();
        if (linked.Count == 0) return [];

        var shipments = new Dictionary<Guid, string>();
        foreach (var chunk in linked.Select(o => o.ShipmentId!.Value).Distinct().Chunk(LoadChunk))
            foreach (var shipment in await db.Shipments.WithHoldLock(hold).AsNoTracking()
                         .Where(s => s.LicenseId == licenseId && chunk.Contains(s.Id))
                         .Select(s => new { s.Id, s.CustomerId })
                         .ToListAsync(ct))
                shipments[shipment.Id] = shipment.CustomerId;
        if (shipments.Count == 0) return [];

        var canonical = await customerIds.CanonicalHexOfAsync(licenseId,
            linked.Select(o => o.CustomerId).Concat(shipments.Values.Where(c => c.Length > 0)), ct);
        return linked
            .Where(o => shipments.TryGetValue(o.ShipmentId!.Value, out var owner) && owner.Length > 0
                        && string.Equals(ShippingOrderInputs.KeyOf(canonical[o.CustomerId]),
                            ShippingOrderInputs.KeyOf(canonical[owner]), StringComparison.Ordinal))
            .Select(o => o.Id)
            .ToHashSet();
    }

    /// <summary>Verilen ödemelerden bu lisansta <c>Approved</c> olanlar.</summary>
    private async Task<Dictionary<Guid, decimal>> ApprovedPaymentsAsync(Guid licenseId, IEnumerable<Guid> paymentIds, CancellationToken ct, bool hold)
    {
        var approved = new Dictionary<Guid, decimal>();
        foreach (var chunk in paymentIds.Distinct().Chunk(LoadChunk))
            foreach (var payment in await db.Payments.WithHoldLock(hold).AsNoTracking()
                .Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id) && p.Status == PaymentStatus.Approved)
                .Select(p => new { p.Id, p.Amount })
                .ToListAsync(ct))
                approved[payment.Id] = payment.Amount;
        return approved;
    }

    /// <param name="Paid">Kanıtın ödenen tutarı.</param>
    /// <param name="Since">Kanıtın anı; fark yalnız bundan sonra başlayan isteklerden doğrulanır. Boşsa fark doğrulanmaz.</param>
    /// <param name="FromRequest">Bakiye kanıtının isteği: kendi bakiye düşümü farkı doğrulayabilir.</param>
    /// <param name="OwnPayments">Banka kanıtının ödemeleri: farka ikinci kez girmez.</param>
    private sealed record PaymentProof(decimal Paid, DateTimeOffset? Since, Guid? FromRequest, IReadOnlySet<Guid> OwnPayments);

    private sealed record StepRow(
        Guid OrderId, Guid PaymentId, PaymentShipmentStepState State, DateTimeOffset CreatedAt, decimal PriceAtApproval,
        Guid? BoundShipmentId, DateTimeOffset? BoundSetAt, Guid? RecordId, bool SingleOrder);

    private sealed record RequestLine(Guid RecordId, Guid OrderId, decimal? PriceAtRequest);

    private sealed record RequestRow(
        Guid Id, string ScopeKey, PaymentRequestState State, decimal? ProductTotal, decimal? TotalBeforeBalance,
        decimal? AppliedAmount, bool? FullyFromBalance, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt);

    private sealed record AllocationRow(Guid ExpectationId, PaymentAllocationKind Kind, decimal Amount, Guid? PaymentId);

    private sealed record Requests(
        List<RequestLine> Lines, IReadOnlyDictionary<Guid, RequestRow> Records, IReadOnlyDictionary<Guid, int> ScopeSizes,
        List<AllocationRow> Allocations);
}
