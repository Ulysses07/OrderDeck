using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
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
        var requests = await RequestsAsync(licenseId, candidates, steps, ct, hold);
        var files = await ValidFilesAsync(licenseId, candidates, ct, hold);
        var approved = await ApprovedPaymentsAsync(licenseId,
            steps.Select(s => s.PaymentId)
                .Concat(requests.Allocations.Where(a => a.PaymentId is not null).Select(a => a.PaymentId!.Value)),
            ct, hold);

        var cards = await CardPaymentsAsync(licenseId, steps, approved, ct, hold);
        var stepsByOrder = steps.ToLookup(s => s.OrderId);
        var linesByOrder = requests.Lines.ToLookup(l => l.OrderId);
        foreach (var order in candidates)
        {
            var lines = linesByOrder[order.Id].ToList();
            if (Proof(order, stepsByOrder[order.Id].ToList(), lines, requests, files.Contains(order.Id), approved, cards)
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
        bool validFile, IReadOnlyDictionary<Guid, decimal> approved,
        IReadOnlyDictionary<(Guid Payment, Guid Order), decimal?> cards)
    {
        var live = steps
            .Where(s => s.Live && approved.ContainsKey(s.PaymentId)
                        && s.BoundShipmentId is { } bound && bound == order.ShipmentId
                        && s.BoundSetAt is { } boundAt && boundAt == order.ShipmentSetAt)
            .ToList();
        PaymentProof? bank = null;
        if (validFile && live.Count > 0)
        {
            var ceiling = live.Min(s => s.PriceAtApproval);
            var paid = 0m;
            var paidEarlier = false;
            foreach (var step in live)
            {
                if (cards.TryGetValue((step.PaymentId, order.Id), out var card))
                {
                    if (card is null) paidEarlier = true;
                    else paid = Math.Max(paid, card.Value);
                }
                else if (step.RecordId is { } id && requests.Records.TryGetValue(id, out var record)
                         && lines.Any(l => l.RecordId == record.Id))
                    paid = Math.Max(paid, RequestPayment(order, step, record, requests, approved));
            }
            bank = new PaymentProof(Math.Min(ceiling, paid), live.Min(s => s.CreatedAt), FromRequest: null,
                live.Select(s => s.PaymentId).ToHashSet(), ceiling);
            if (!paidEarlier || paid > 0m) return bank;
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
                balance.StartedAt, FromRequest: balance.Id, bank?.OwnPayments ?? NoPayments);
        if (bank is not null) return bank;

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
                        && requests.Scope[x.Record.Id].Count() == 1)
            .OrderBy(x => x.Record!.StartedAt)
            .ThenBy(x => x.Record!.Id);
        foreach (var (line, record) in later)
        {
            // Aynı fiyattaki hatırlatmanın tahsisi ana hesapta zaten kullanıldı.
            if (line.PriceAtRequest is not { } atRequest || atRequest <= verified || atRequest <= proof.BankPrice) continue;

            var productPaid = ProductPayment(record!, requests, approved, proof.OwnPayments);
            if (productPaid <= 0m) continue;

            verified += Math.Min(atRequest - verified, productPaid);
        }

        return verified - proof.Paid;
    }

    // Kümülatif isteğin de RecordId'si olabilir. Kartın saydığı ve bu havalenin
    // tahsislerinin karşılamadığı ürünler, kart ücreti düşülmüş kalanı paylaşır.
    private async Task<Dictionary<(Guid Payment, Guid Order), decimal?>> CardPaymentsAsync(
        Guid licenseId, List<StepRow> steps, IReadOnlyDictionary<Guid, decimal> approved,
        CancellationToken ct, bool hold)
    {
        var result = new Dictionary<(Guid Payment, Guid Order), decimal?>();
        var live = steps.Where(s => s.Live && approved.ContainsKey(s.PaymentId)).ToLookup(s => s.PaymentId);
        foreach (var chunk in live.Select(g => g.Key).Chunk(LoadChunk))
        {
            // Kart başka müşterinin ürünlerini kardeş adıma taşıyabilir. Asıl adımda satır kalması gerekmez.
            var heads = await db.PaymentShipmentSteps.WithHoldLock(hold).AsNoTracking()
                .Where(s => s.LicenseId == licenseId && chunk.Contains(s.PaymentId)
                            && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
                .Select(s => new { s.Id, s.PaymentId, s.LastRequestId, s.ReturnCardJson }).ToListAsync(ct);
            var byPayment = heads.ToLookup(s => s.PaymentId);
            var history = (await (from e in db.BankDecisionEvents.WithHoldLock(hold).AsNoTracking()
                                  join s in db.PaymentShipmentSteps.WithHoldLock(hold).AsNoTracking()
                                      on e.StepId equals s.Id
                                  where e.LicenseId == licenseId && s.LicenseId == licenseId && e.PaymentId == s.PaymentId
                                        && s.ReturnCardJson == null && chunk.Contains(s.PaymentId)
                                        && e.Action == BankDecisionActions.ShipmentDecided
                                  orderby e.CreatedAt descending, e.Id descending
                                  select new { s.Id, e.DetailsJson }).ToListAsync(ct))
                .ToLookup(e => e.Id, e => e.DetailsJson);
            if (heads.All(s => s.ReturnCardJson is null && !history.Contains(s.Id))
                && chunk.All(payment => live[payment].All(s => s.RecordId is not null)))
                continue;

            var allocations = db.PaymentExpectationAllocations.WithHoldLock(hold).AsNoTracking()
                .Where(a => a.LicenseId == licenseId && a.PaymentId != null && chunk.Contains(a.PaymentId.Value)
                            && a.ReversedAt == null && a.Kind == PaymentAllocationKind.Payment);
            var allocated = await allocations.GroupBy(a => a.PaymentId!.Value)
                .Select(g => new { Payment = g.Key, Amount = g.Sum(a => a.Amount) })
                .ToDictionaryAsync(a => a.Payment, a => a.Amount, ct);
            var covered = (await (from a in allocations
                                  join line in db.PaymentRequestRecordOrders.WithHoldLock(hold).AsNoTracking()
                                      on a.ExpectationId equals line.RecordId
                                  where line.LicenseId == licenseId
                                  select new { Payment = a.PaymentId!.Value, Order = line.OrderId }).ToListAsync(ct))
                .Select(x => (x.Payment, x.Order)).ToHashSet();
            foreach (var payment in chunk)
            {
                var selected = live[payment].DistinctBy(s => s.OrderId).ToDictionary(s => s.OrderId);
                var available = approved[payment] - allocated.GetValueOrDefault(payment);
                var counted = new HashSet<Guid>();
                foreach (var step in byPayment[payment])
                {
                    var card = ShipmentCardEvidence.Read(step.ReturnCardJson, history[step.Id]);
                    if (card is null) continue;
                    var before = counted.Count;
                    foreach (var line in card.Orders)
                    {
                        if (!selected.ContainsKey(line.Id)) continue;
                        if (!line.Counted) result[(payment, line.Id)] = null; // Önceki ödemenin kanıtına bak.
                        else if (!covered.Contains((payment, line.Id))) counted.Add(line.Id);
                    }
                    if (counted.Count > before) available -= card.Fee;
                }

                // Karar verilmemiş eski doğrudan bağda tek ürün bilinir. Kaybolmuş kartın ücreti varsayılmaz.
                if (selected.Count == 1 && selected.Values.Single().RecordId is null
                    && byPayment[payment].All(s => s.LastRequestId is null && s.ReturnCardJson is null && !history.Contains(s.Id)))
                    counted.Add(selected.Keys.Single());
                var enough = available > 0m && (counted.Count == 1 || available >= counted.Sum(id => selected[id].PriceAtApproval));
                foreach (var id in counted)
                    result[(payment, id)] = enough ? Math.Min(available, selected[id].PriceAtApproval) : 0m;
            }
        }
        return result;
    }

    // Banka, aynı kişinin aynı kapsamındaki hatırlatmaları tek tahsilat birimi sayar.
    // Eski kesin isteğin hâlâ katkı veren bir ürünü son kümede yoksa her kayıt kendi birimidir.
    private static decimal RequestPayment(Order order, StepRow step, RequestRow record,
        Requests requests, IReadOnlyDictionary<Guid, decimal> approved)
    {
        var frozen = requests.Frozen[step.PaymentId];
        bool Kept(RequestLine line) => frozen.ContainsKey(line.OrderId)
            || line.CancelledAt is null || line.CancelledAt >= step.CreatedAt;

        var unit = requests.Records.Values
            .Where(r => r.Id == record.Id || r.ScopeKey == record.ScopeKey
                        && requests.People[r.Id].Contains(requests.Owners[order.Id])
                        && requests.People[record.Id].Contains(requests.Owners[order.Id]))
            .OrderBy(r => r.StartedAt).ThenBy(r => r.Id).ToList();
        var delivered = unit.Where(r => r.State == PaymentRequestState.Delivered).ToList();
        if (delivered.Count > 1)
        {
            var newestIds = requests.Scope[delivered[^1].Id].Select(l => l.OrderId).ToHashSet();
            if (delivered.Any(r => requests.Scope[r.Id].Any(l => l.Contributes && !newestIds.Contains(l.OrderId))))
                unit = [record];
        }

        // Sonraki hatırlatma aynı borcu kapatır. Gerçek fiyat artışını yalnız VerifiedIncrease doğrular.
        var payments = unit.Where(r => r.Id == record.Id || r.StartedAt <= step.CreatedAt
                || !requests.Scope[r.Id].Any(l => l.OrderId == order.Id && l.PriceAtRequest > step.PriceAtApproval))
            .Select(r => r.Id).ToHashSet();

        // En yeni kesin istek yalnız birleştirme/ayırma denetimi içindir. Onayda seçilen
        // temsilci Unconfirmed da olabilir. Sonraki iptal, onayın donmuş borcunu küçültmez.
        var selected = requests.Scope[record.Id]
            .Where(l => step.OrderSetReliable ? frozen.ContainsKey(l.OrderId) : Kept(l)).ToList();
        decimal Price(RequestLine line) => frozen.TryGetValue(line.OrderId, out var sale)
            ? Math.Min(sale.PriceAtApproval, line.PriceAtRequest ?? sale.PriceAtApproval)
            : line.PriceAtRequest ?? 0m;
        if (selected.Any(l => l.PriceAtRequest is null && !frozen.ContainsKey(l.OrderId))) return 0m;
        var total = selected.Sum(Price);
        var amount = ProductPayment(record, requests, approved, NoPayments, payments, total);
        if (selected.Count == 1) return amount;
        return amount >= total && selected.FirstOrDefault(l => l.OrderId == order.Id) is { } own ? Price(own) : 0m;
    }

    private static decimal ProductPayment(RequestRow record, Requests requests,
        IReadOnlyDictionary<Guid, decimal> approved, IReadOnlySet<Guid> alreadyCounted,
        IReadOnlySet<Guid>? unit = null, decimal? productTotal = null)
    {
        var allocations = requests.Allocations.Where(a => unit?.Contains(a.ExpectationId)
            ?? (a.ExpectationId == record.Id)).ToList();
        var money = allocations.Where(a => a.Kind == PaymentAllocationKind.OffBank).Sum(a => a.Amount);
        foreach (var group in allocations.Where(a => a.Kind == PaymentAllocationKind.Payment).GroupBy(a => a.PaymentId))
            if (group.Key is { } id && !alreadyCounted.Contains(id) && approved.TryGetValue(id, out var received))
                money += Math.Min(received, group.Sum(a => a.Amount));

        if (record.State == PaymentRequestState.Delivered) money += record.AppliedAmount ?? 0m;
        var fee = record is { TotalBeforeBalance: { } before, ProductTotal: { } total }
            ? Math.Max(0m, before - total) : 0m;
        if (fee == 0m && productTotal is { } products)
            fee = ShippingRules.FeeToRequest(record.Threshold, record.ShippingFee, products,
                record.RecipientPays ?? true);
        return Math.Max(0m, money - fee);
    }

    /// <summary>Siparişlerin dışlanmamış adım satırları, adımın hâli ve ödemesiyle. İzlemesiz.</summary>
    private async Task<List<StepRow>> StepRowsAsync(Guid licenseId, List<Guid> orderIds, CancellationToken ct, bool hold)
    {
        var rows = new List<StepRow>();
        var steps = db.PaymentShipmentSteps.WithHoldLock(hold).AsNoTracking().Where(s => s.LicenseId == licenseId);
        var lines = db.PaymentShipmentStepOrders.WithHoldLock(hold).AsNoTracking().Where(r => r.LicenseId == licenseId);
        var linked = from line in lines join step in steps on line.StepId equals step.Id select new { line, step };
        var confirmations = db.BankDecisionEvents.WithHoldLock(hold).AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.Action == BankDecisionActions.Confirmed);
        foreach (var chunk in orderIds.Chunk(LoadChunk))
        {
            // Karar aynı ödemeden birden fazla adım açabilir. İade tek satır bile olsa
            // tahsilatın karşıladığı bütün ürünlere bak.
            var payments = linked.Where(r => chunk.Contains(r.line.OrderId) && !r.line.Excluded)
                .Select(r => r.step.PaymentId);
            rows.AddRange(await linked.Where(r => !r.line.Excluded && payments.Contains(r.step.PaymentId))
                .Select(r => new StepRow(r.line.OrderId, r.step.PaymentId, r.step.State, r.step.CreatedAt,
                    r.line.PriceAtApproval, r.line.BoundShipmentId, r.line.BoundSetAt, r.line.RecordId, r.step.Id,
                    r.line.RecordId != null && confirmations.Where(e => e.PaymentId == r.step.PaymentId)
                        .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                        .Select(e => e.OrderSetReliable).FirstOrDefault() == true))
                .ToListAsync(ct));
        }
        return rows.DistinctBy(s => (s.StepId, s.OrderId)).ToList();
    }

    /// <summary>Siparişleri kapsayan istekler: satırları, kayıtları, kapsadıkları farklı sipariş sayısı ve geri alınmamış
    /// tahsilat tahsisleri (<c>Payment</c>, <c>OffBank</c>). İzlemesiz.</summary>
    private async Task<Requests> RequestsAsync(
        Guid licenseId, List<Order> orders, List<StepRow> steps, CancellationToken ct, bool hold)
    {
        var orderIds = orders.Select(o => o.Id).ToHashSet();
        var recordIds = new HashSet<Guid>();
        var orderLines = db.PaymentRequestRecordOrders.WithHoldLock(hold).AsNoTracking()
            .Where(o => o.LicenseId == licenseId);
        foreach (var chunk in orderIds.Chunk(LoadChunk))
            recordIds.UnionWith(await orderLines.Where(o => chunk.Contains(o.OrderId))
                .Select(o => o.RecordId).Distinct().ToListAsync(ct));

        await ExpandRequestsAsync(licenseId, orders, steps, recordIds, ct, hold);
        var records = new Dictionary<Guid, RequestRow>();
        var scope = new List<RequestLine>();
        var members = new List<(Guid Record, string Member)>();
        var allocations = new List<AllocationRow>();
        foreach (var chunk in recordIds.Chunk(LoadChunk))
        {
            foreach (var record in await db.PaymentRequestRecords.WithHoldLock(hold).AsNoTracking()
                         .Where(r => r.LicenseId == licenseId && chunk.Contains(r.Id))
                         .Select(r => new RequestRow(r.Id, r.ScopeKey, r.State, r.ProductTotal, r.TotalBeforeBalance,
                             r.AppliedAmount, r.FullyFromBalance, r.StartedAt, r.FinishedAt, r.ShippingThresholdAtRequest,
                             r.ShippingFeeAtRequest, r.RecipientPaysAtRequest, r.OwnerWpfCustomerId))
                         .ToListAsync(ct))
                records[record.Id] = record with { ScopeKey = PaymentExpectationReader.ScopeOf(record.ScopeKey) };

            scope.AddRange(await orderLines.Where(o => chunk.Contains(o.RecordId))
                .Select(o => new RequestLine(o.RecordId, o.OrderId, o.PriceAtRequest, null)).ToListAsync(ct));
            if (steps.Count > 0 && recordIds.Count > 1)
                members.AddRange((await db.PaymentRequestMembers.WithHoldLock(hold).AsNoTracking()
                    .Where(m => m.LicenseId == licenseId && chunk.Contains(m.RecordId))
                    .Select(m => new { m.RecordId, m.WpfCustomerId }).ToListAsync(ct))
                    .Select(m => (m.RecordId, m.WpfCustomerId)));
            allocations.AddRange(await db.PaymentExpectationAllocations.WithHoldLock(hold).AsNoTracking()
                .Where(a => a.LicenseId == licenseId && chunk.Contains(a.ExpectationId) && a.ReversedAt == null
                            && (a.Kind == PaymentAllocationKind.Payment || a.Kind == PaymentAllocationKind.OffBank))
                .Select(a => new AllocationRow(a.ExpectationId, a.Kind, a.Amount, a.PaymentId))
                .ToListAsync(ct));
        }

        var facts = new Dictionary<Guid, (DateTimeOffset? CancelledAt, bool Contributes)>();
        if (steps.Count > 0)
            foreach (var chunk in scope.Select(l => l.OrderId).Distinct().Chunk(LoadChunk))
                foreach (var row in await db.Orders.WithHoldLock(hold).AsNoTracking()
                             .Where(o => o.LicenseId == licenseId && chunk.Contains(o.Id))
                             .Select(o => new Order
                             {
                                 Id = o.Id, Price = o.Price, Code = o.Code, PrintedAt = o.PrintedAt,
                                 CancelledAt = o.CancelledAt, CancelSetAt = o.CancelSetAt,
                                 IsTentativeBackup = o.IsTentativeBackup, IsShippingFee = o.IsShippingFee,
                             }).ToListAsync(ct))
                    facts[row.Id] = (row.CancelledAt is null ? null : row.CancelSetAt ?? row.CancelledAt,
                        PaymentRequestRules.Contributes(row));

        var lines = scope.Where(l => records.ContainsKey(l.RecordId))
            .Select(l => facts.TryGetValue(l.OrderId, out var fact)
                ? l with { CancelledAt = fact.CancelledAt, Contributes = fact.Contributes } : l).ToList();
        var owners = new Dictionary<Guid, string>();
        var people = new List<(Guid Record, string Person)>();
        if (steps.Count > 0 && records.Count > 1)
        {
            // Birleştirme eski isteklerin kişi anahtarını değiştirmez. Banka okuyucusu gibi
            // bugünkü asıl kayıt ve grup üzerinden üye kesişimini kullan.
            var known = members.Select(m => m.Record).ToHashSet();
            members.AddRange(records.Values.Where(r => !known.Contains(r.Id)).Select(r => (r.Id, r.Owner)));
            var persons = await PersonsAsync(licenseId,
                members.Select(m => m.Member).Concat(orders.Select(o => o.CustomerId)), ct, hold);
            foreach (var order in orders) owners[order.Id] = persons[order.CustomerId];
            people.AddRange(members.Select(m => (m.Record, persons[m.Member])));
        }
        var frozen = steps.Where(s => s.Live).GroupBy(s => s.PaymentId)
            .ToDictionary(g => g.Key, g => g.DistinctBy(s => s.OrderId).ToDictionary(s => s.OrderId));
        return new Requests(lines, records, lines.ToLookup(l => l.RecordId), allocations, frozen, owners,
            people.ToLookup(m => m.Record, m => m.Person));
    }

    // İadede yalnız yeni ürün seçilmiş olsa bile aynı kişinin bu kapsamda daha önce
    // yaptığı ödemeler de birime aittir. Üyeler, kopyalar ve kapsam banka okuyucusuyla aynıdır.
    private async Task ExpandRequestsAsync(Guid licenseId, List<Order> orders, List<StepRow> steps,
        HashSet<Guid> recordIds, CancellationToken ct, bool hold)
    {
        var anchors = steps.Where(s => s.Live && s.RecordId is { } id && recordIds.Contains(id))
            .Select(s => s.RecordId!.Value).Distinct().ToList();
        if (anchors.Count == 0) return;

        var canonical = await customerIds.CanonicalHexOfAsync(licenseId, orders.Select(o => o.CustomerId), ct);
        var members = canonical.Values.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<Guid>();
        foreach (var owner in canonical.Values)
        {
            if (!PaymentPersonKey.TryParseGuid(owner, out var id) || seen.Contains(id)) continue;
            var person = await PaymentExpectationReader.ReadPersonAsync(db, licenseId, id, ct);
            seen.UnionWith(person.Members);
        }
        members.UnionWith(seen.Select(id => id.ToString("N")));
        var lookup = await new PaymentPersonResolver(db, customerIds).WithCopiesAsync(licenseId, members.ToList(), ct);
        var peers = db.PaymentRequestMembers.WithHoldLock(hold).AsNoTracking()
            .Where(m => m.LicenseId == licenseId && lookup.Contains(m.WpfCustomerId));
        var history = db.PaymentRequestRecords.WithHoldLock(hold).AsNoTracking().Where(r => r.LicenseId == licenseId);
        var related = PaymentExpectationReader.ProofScopes(db, history.Where(r => anchors.Contains(r.Id)))
            .Select(x => x.Key);
        var candidates = PaymentExpectationReader.ProofScopes(db, history
            .Where(r => lookup.Contains(r.OwnerWpfCustomerId) || peers.Any(m => m.RecordId == r.Id)));
        recordIds.UnionWith(await candidates.Where(x => related.Contains(x.Key)).Select(x => x.Record.Id).ToListAsync(ct));
    }

    private async Task<Dictionary<string, string>> PersonsAsync(
        Guid licenseId, IEnumerable<string> customers, CancellationToken ct, bool hold)
    {
        var ids = customers.Distinct(StringComparer.Ordinal).ToList();
        var canonical = await customerIds.CanonicalHexOfAsync(licenseId, ids, ct);
        var groups = new Dictionary<Guid, string?>();
        foreach (var chunk in canonical.Values.Where(c => PaymentPersonKey.TryParseGuid(c, out _))
                     .Select(Guid.Parse).Distinct().Chunk(LoadChunk))
            foreach (var row in await db.WpfCustomerProjections.WithHoldLock(hold).AsNoTracking()
                         .Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id))
                         .Select(p => new { p.Id, p.GroupId }).ToListAsync(ct))
                groups[row.Id] = row.GroupId;
        return ids.ToDictionary(id => id, id => PaymentPersonKey.TryParseGuid(canonical[id], out var owner)
            ? PaymentPersonKey.ForCanonical(owner, groups.GetValueOrDefault(owner))
            : PaymentPersonKey.ForRaw(canonical[id]), StringComparer.Ordinal);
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
    private sealed record PaymentProof(decimal Paid, DateTimeOffset? Since, Guid? FromRequest,
        IReadOnlySet<Guid> OwnPayments, decimal? BankPrice = null);

    private sealed record StepRow(
        Guid OrderId, Guid PaymentId, PaymentShipmentStepState State, DateTimeOffset CreatedAt, decimal PriceAtApproval,
        Guid? BoundShipmentId, DateTimeOffset? BoundSetAt, Guid? RecordId, Guid StepId, bool OrderSetReliable)
    {
        public bool Live => State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed);
    }

    private sealed record RequestLine(Guid RecordId, Guid OrderId, decimal? PriceAtRequest,
        DateTimeOffset? CancelledAt, bool Contributes = false);

    private sealed record RequestRow(
        Guid Id, string ScopeKey, PaymentRequestState State, decimal? ProductTotal, decimal? TotalBeforeBalance,
        decimal? AppliedAmount, bool? FullyFromBalance, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
        decimal? Threshold, decimal? ShippingFee, bool? RecipientPays, string Owner);

    private sealed record AllocationRow(Guid ExpectationId, PaymentAllocationKind Kind, decimal Amount, Guid? PaymentId);

    private sealed record Requests(
        List<RequestLine> Lines, IReadOnlyDictionary<Guid, RequestRow> Records, ILookup<Guid, RequestLine> Scope,
        List<AllocationRow> Allocations, IReadOnlyDictionary<Guid, Dictionary<Guid, StepRow>> Frozen,
        IReadOnlyDictionary<Guid, string> Owners, ILookup<Guid, string> People);
}
