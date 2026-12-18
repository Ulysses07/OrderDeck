using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının bağlama yazımı ve geri alınan adımın bağının okuması: koşucunun (<see cref="PaymentShipmentStepRunner"/>) ve
/// <c>decide</c>'ın (<see cref="ShippingStepDecisionService"/>) ortak yardımcısı (banka havalesi spec'i 2026-10-10 §4.6.4, §4.6.5; S3d
/// planı Görev 6, 11, Karar 9, 14, 15). İkisi aynı kuralla bağlar ve aynı kuralla <c>NothingToBind</c>'den önce geri alınan adımın bağını
/// bekler: ayrı yazılan kural (dosyanın kaynağı, satırın bağı, ödenen fiyat, devredilecek bağ) ayrışırdı. Koşucudan davranış
/// değişmeden taşındı. <c>Shortage</c> izleyicisi de (<see cref="ShortageTracker"/>; kontrolcü kararı 11) aynı eşitliği lisans
/// genelinde okur (<see cref="RevertingBondsAsync"/>: devir bekleyen bağ) ve yeniden sormanın ücret tavanı koşucunun Karar 14 devrinin
/// aday yüklemini paylaşır (<see cref="BondTargetRows"/>, <see cref="IsBondTarget"/>). Kaydetmez: kapsamın izleyicisine yazar, çağıranın
/// kaydı kaydeder.
/// </summary>
internal static class ShippingStepBinding
{
    /// <summary>
    /// Satırların siparişlerini müşterinin en yeni türetilmiş açık dosyasına bağlar, yoksa dosyayı yeni bir Guid'le açar
    /// (<see cref="ShipmentBindCore.BindAsync"/>; Karar 9: Id her denemede yenidir, <c>ProposedShipmentId</c> yalnız son önerilen Id'nin
    /// izidir). Açılacak dosyanın kaynağı <see cref="SalesModeDisable"/>'ın kuralıyla (§4.6.4). Satır siparişin bağını aynen taşır
    /// (<c>BoundShipmentId</c>/<c>BoundSetAt</c>); fiyatı onaydan sonra düzeltilmiş ve <c>PaidPrice</c>'ı boş siparişe onay fiyatı
    /// ödendiği fiyat olarak yazılır, <c>PriceSetAt</c> bağ anı (Karar 15).
    /// </summary>
    /// <param name="db">Kapsamın bağlamı (kopya satırları okunur).</param>
    /// <param name="scope">Çağıranın kapsamı: dosyalar ve siparişler onun izlediği varlıklardır.</param>
    /// <param name="step">İzlenen adım (<c>ProposedShipmentId</c> yazılır).</param>
    /// <param name="customer">Asıl müşteri (çözülmüş).</param>
    /// <param name="open">Müşterinin izlenen açık dosyaları, en yenisi başta; açılan dosya başına eklenir.</param>
    /// <param name="lines">Bağlanacak satırlar ve kapsamın izlediği bağsız siparişleri; boş olamaz.</param>
    /// <param name="sessions">Siparişlerin yayınları (açılacak dosyanın kaynağı için).</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Siparişlerin bağlandığı dosya.</returns>
    public static async Task<Shipment> BindAsync(LicenseDbContext db, SalesCommandScope scope, PaymentShipmentStep step,
        string customer, List<Shipment> open, IReadOnlyList<(PaymentShipmentStepOrder Row, Order Order)> lines,
        IReadOnlyDictionary<Guid, StreamSession> sessions, CancellationToken ct)
    {
        var proposed = Guid.NewGuid();
        var bound = lines.Select(l => l.Order).ToList();
        var origin = await OriginAsync(db, scope.LicenseId, proposed, bound, sessions, ct);
        var target = await ShipmentBindCore.BindAsync(scope, customer, open, bound, proposed, origin, ct);
        step.ProposedShipmentId = proposed;
        foreach (var (row, order) in lines)
        {
            row.BoundShipmentId = order.ShipmentId;
            row.BoundSetAt = order.ShipmentSetAt;
            if (order.Price == row.PriceAtApproval || order.PaidPrice is not null) continue;
            order.PaidPrice = row.PriceAtApproval;
            order.PriceSetAt = scope.Now;
            scope.MarkChanged(order, OrderUnit.Shipment, OrderUnit.Price);
        }

        return target;
    }

    /// <summary>
    /// Düşen siparişin bağını geri alınan bir adım mı kurdu (koşucunun sınıf özeti, "Aynı müşteride önce <c>Reverting</c>" ve "Yeni
    /// hâl" a; <c>decide</c>'ın sınıf özeti, "Seçimsiz neden"): düşenlerden bağı olan (<c>ShipmentId</c> ve <c>ShipmentSetAt</c> dolu)
    /// bir siparişin bugünkü bağı, lisansın <c>Reverting</c> hâlindeki bir adımının aynı siparişli, <c>Excluded</c> olmayan satırının
    /// bağına (<c>BoundShipmentId</c>, <c>BoundSetAt</c>) eşitse o adımın Id'si (birden çoksa en küçüğü), değilse boş. O bağ geri alınan
    /// adımın koşusunda kapsayan canlı adıma devredilir (Karar 14): <c>NothingToBind</c> yazılsaydı devirle bağ taşıyan boş kart
    /// sorulurdu. Çağıran aynı kilit ve işlemde, <c>NothingToBind</c>'i yazmadan önce çağırır. <c>decide</c> onu daha geniş koşulla,
    /// kapanmış dosya kuralından ve Belirsiz'den önce çağırır (kalan yoksa ve dosya yoksa ya da kapanmışsa; kontrolcü kararı 10): devir
    /// adıma açık dosyada bağ verebilir, kararın dosyası değişir. Koşucudan davranış değişmeden taşındı. Lisans geneli eşi
    /// <see cref="RevertingBondsAsync"/>'tır (izleyicinin devir bekleyen bağı). İzlemesiz okur.
    /// </summary>
    /// <param name="db">Bağlam.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="dropped">Düşen satırların siparişleri (bulunmayan sipariş boş).</param>
    /// <param name="ct">İptal.</param>
    public static async Task<Guid?> RevertingBondOwnerAsync(LicenseDbContext db, Guid licenseId, IEnumerable<Order?> dropped,
        CancellationToken ct)
    {
        var bound = dropped
            .OfType<Order>()
            .Where(o => o.ShipmentId is not null && o.ShipmentSetAt is not null)
            .ToList();
        if (bound.Count == 0) return null;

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
    /// Devir bekleyen bağlar (<see cref="ShortageTracker"/>, "Devir bekleyen bağ"; S3d kontrolcü kararı 11), satırın adımı ve siparişi:
    /// lisansın <c>Reverting</c> adımlarının ve <paramref name="revertingSoon"/>'un (bu kayıtta <c>Reverting</c> yazılacak, veritabanında
    /// henüz canlı adımlar: yeniden sorma) <c>Excluded</c> olmayan, bağ alanları dolu satırlarından siparişin bugünkü bağı satırınkine
    /// eşit ve siparişi iptal edilmemiş olanlar (<see cref="RevertingBondOwnerAsync"/>'ın eşitliği, lisans geneli; Karar 14'ün hedefi
    /// hesaplanmaz). <paramref name="closedSince"/> verilirse o andan sonra <c>Closed</c> olan adımların <c>Excluded</c> olmayan, bağ
    /// alanları dolu satırları da katılır (kontrolcü kararı 11 eki (i)): onlarda bağ eşitliği ve iptal aranmaz, çünkü koşu bağı çözmüş,
    /// devretmiş ya da kargolanmış dosyada bırakmış olabilir (<c>Closed</c>'u yalnız koşucunun geri alma koşusu yazar). Sorgular: önce
    /// adımlar (LicenseId, State) indeksiyle (<paramref name="revertingSoon"/> durum sorgusuna girmez, Id'leri zaten bilinir), sonra
    /// satırlar adım Id'siyle, siparişler yalnız eşitlik gereken satır varsa; Id listeleri <see cref="ShippingStepCandidates.LoadChunk"/>'lık
    /// parçalarla (SQL Server'ın 2100 parametre sınırı). Kapanmış adım eki lisansın bütün kapanmış adımlarını indeks aralığında tarar:
    /// <c>Closed</c> yalnız geri alınan onaydan doğar (insan eylemi), aralık küçüktür. İzlemesiz okur.
    /// </summary>
    /// <param name="db">Bağlam.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="revertingSoon">Bu kayıtta <c>Reverting</c> yazılacak adımlar (yeniden sorma); kalkma yollarında boş.</param>
    /// <param name="closedSince">Son görüntüde ön görüntünün anı (kapanmış adım eki); ön görüntüde boş.</param>
    /// <param name="ct">İptal.</param>
    public static async Task<IReadOnlyList<(Guid StepId, Guid OrderId)>> RevertingBondsAsync(LicenseDbContext db, Guid licenseId,
        IReadOnlyCollection<Guid> revertingSoon, DateTimeOffset? closedSince, CancellationToken ct)
    {
        var query = db.PaymentShipmentSteps.AsNoTracking().Where(s => s.LicenseId == licenseId);
        query = closedSince is { } since
            ? query.Where(s => s.State == PaymentShipmentStepState.Reverting
                               || (s.State == PaymentShipmentStepState.Closed && s.StateChangedAt >= since))
            : query.Where(s => s.State == PaymentShipmentStepState.Reverting);
        var found = await query.Select(s => new { s.Id, s.State }).ToListAsync(ct);
        var bonding = found.Where(s => s.State == PaymentShipmentStepState.Reverting).Select(s => s.Id).Concat(revertingSoon).ToHashSet();
        var closed = found.Where(s => s.State == PaymentShipmentStepState.Closed && !bonding.Contains(s.Id)).Select(s => s.Id).ToList();
        if (bonding.Count == 0 && closed.Count == 0) return [];

        var rows = new List<(Guid StepId, Guid OrderId, Guid? BoundShipmentId, DateTimeOffset? BoundSetAt)>();
        foreach (var chunk in bonding.Concat(closed).Chunk(ShippingStepCandidates.LoadChunk))
            rows.AddRange((await db.PaymentShipmentStepOrders.AsNoTracking()
                    .Where(o => o.LicenseId == licenseId && chunk.Contains(o.StepId) && !o.Excluded
                                && o.BoundShipmentId != null && o.BoundSetAt != null)
                    .Select(o => new { o.StepId, o.OrderId, o.BoundShipmentId, o.BoundSetAt })
                    .ToListAsync(ct))
                .Select(o => (o.StepId, o.OrderId, o.BoundShipmentId, o.BoundSetAt)));
        var bonds = rows.Where(r => bonding.Contains(r.StepId)).ToList();
        var closedBonds = rows.Where(r => !bonding.Contains(r.StepId)).Select(r => (r.StepId, r.OrderId)).ToList();
        if (bonds.Count == 0) return closedBonds;

        var orders = new Dictionary<Guid, (Guid? ShipmentId, DateTimeOffset? ShipmentSetAt, bool Cancelled)>();
        foreach (var chunk in bonds.Select(r => r.OrderId).Distinct().Chunk(ShippingStepCandidates.LoadChunk))
            foreach (var order in await db.Orders.AsNoTracking()
                         .Where(o => o.LicenseId == licenseId && chunk.Contains(o.Id))
                         .Select(o => new { o.Id, o.ShipmentId, o.ShipmentSetAt, o.CancelledAt })
                         .ToListAsync(ct))
                orders[order.Id] = (order.ShipmentId, order.ShipmentSetAt, order.CancelledAt is not null);
        return bonds
            .Where(r => orders.TryGetValue(r.OrderId, out var order) && !order.Cancelled
                        && order.ShipmentId == r.BoundShipmentId && order.ShipmentSetAt == r.BoundSetAt)
            .Select(r => (r.StepId, r.OrderId))
            .Concat(closedBonds)
            .ToList();
    }

    /// <summary>
    /// Karar 14'ün aday satırları, sorgunun yarısı (koşucunun bağ devri, <see cref="PaymentShipmentStepRunner"/> "Geri alma" 3; yeniden
    /// sormanın ücret tavanı, <see cref="ShortageTracker"/> "Yeniden sorma"; S3d kontrolcü kararı 11: tek yüklem, iki yer ayrı yazsaydı
    /// ayrışırdı): verilen siparişleri taşıyan, verilen adımların dışındaki canlı (<c>Reverting</c>/<c>Closed</c> olmayan) bir adımın
    /// <c>Excluded</c> olmayan satırı; ödeme süzgeci yok. Bellekteki yarısı <see cref="IsBondTarget"/>. Listeler sorguya dizi olarak girer.
    /// </summary>
    /// <param name="rows">Satırların sorgusu (izlenen ya da izlemesiz; koşucu adımı da yükler).</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="orderIds">Siparişler.</param>
    /// <param name="exceptSteps">Aday olmayan adımlar (geri alınan adım ya da adımlar).</param>
    public static IQueryable<PaymentShipmentStepOrder> BondTargetRows(IQueryable<PaymentShipmentStepOrder> rows, Guid licenseId,
        IEnumerable<Guid> orderIds, IEnumerable<Guid> exceptSteps)
    {
        var orders = orderIds.ToArray();
        var except = exceptSteps.ToArray();
        return rows.Where(o => o.LicenseId == licenseId && orders.Contains(o.OrderId) && !except.Contains(o.StepId) && !o.Excluded
                               && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed);
    }

    /// <summary>Karar 14'ün adayı, bellekteki yarısı (<see cref="BondTargetRows"/>): satır siparişin bugünkü bağını taşımıyor (bağ alanları
    /// boş ya da bayat; §4.6.5'in eşitliği, okuyucunun <c>SetBy</c>'ı).</summary>
    /// <param name="boundShipmentId">Satırın <c>BoundShipmentId</c>'si.</param>
    /// <param name="boundSetAt">Satırın <c>BoundSetAt</c>'i.</param>
    /// <param name="order">Satırın siparişi (bugünkü bağıyla).</param>
    public static bool IsBondTarget(Guid? boundShipmentId, DateTimeOffset? boundSetAt, Order order) =>
        boundShipmentId is null || boundShipmentId != order.ShipmentId || boundSetAt is null || boundSetAt != order.ShipmentSetAt;

    /// <summary>Yeniden denenebilir hata (Karar 9): karar servisinin kuralı (jeton, 2601/2627/547, 1205) ve <c>ship</c> kilidinin zaman
    /// aşımı (<c>stale</c>); önerilen dosya Id'si eşzamanlı alınmışsa (<c>content-conflict</c>) yeni Id'yle yeniden denenir.</summary>
    public static bool IsRetryable(Exception ex) =>
        BankPaymentDecisionService.IsRetryable(ex)
        || ex is SalesCommandRejection { Code: SalesCommandRejection.CodeStale or SalesCommandRejection.CodeContentConflict };

    /// <summary>Açılacak dosyanın kaynağı (§4.6.4): <see cref="SalesModeDisable"/>'ın kuralı, bağlanacak siparişlerle (yayının sahibi,
    /// yoksa siparişin kaynağı; zincir en yeniye; payı büyük olan; panelin payı en sonda). Bağlanabilir siparişin kaynağı ve yayını
    /// doludur. Kaynak planın <c>NewOriginReplicaId</c>'sidir, sonucu (<c>Outcome</c>) değil: yalnız sunucuda doğan satış bağlanırken
    /// sonuç <c>NoKnownOwner</c> olsa da kaynak panelinkidir (<see cref="SalesCommandService.PanelReplicaId"/>, plan 2026-12-18 D07).</summary>
    private static async Task<Guid> OriginAsync(LicenseDbContext db, Guid licenseId, Guid proposed, IReadOnlyList<Order> orders,
        IReadOnlyDictionary<Guid, StreamSession> sessions, CancellationToken ct)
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
}
