using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının bağlama yazımı: koşucunun (<see cref="PaymentShipmentStepRunner"/>) ve <c>decide</c>'ın
/// (<see cref="ShippingStepDecisionService"/>) ortak yardımcısı (banka havalesi spec'i 2026-10-10 §4.6.4; S3d planı Görev 6, 11, Karar 9,
/// 15). İkisi aynı kuralla bağlar: ayrı yazılan bağlama kuralı (dosyanın kaynağı, satırın bağı, ödenen fiyat) ayrışırdı. Koşucudan
/// davranış değişmeden taşındı. Kaydetmez: kapsamın izleyicisine yazar, çağıranın kaydı kaydeder.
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

    /// <summary>Yeniden denenebilir hata (Karar 9): karar servisinin kuralı (jeton, 2601/2627/547, 1205) ve <c>ship</c> kilidinin zaman
    /// aşımı (<c>stale</c>); önerilen dosya Id'si eşzamanlı alınmışsa (<c>content-conflict</c>) yeni Id'yle yeniden denenir.</summary>
    public static bool IsRetryable(Exception ex) =>
        BankPaymentDecisionService.IsRetryable(ex)
        || ex is SalesCommandRejection { Code: SalesCommandRejection.CodeStale or SalesCommandRejection.CodeContentConflict };

    /// <summary>Açılacak dosyanın kaynağı (§4.6.4): <see cref="SalesModeDisable"/>'ın kuralı, bağlanacak siparişlerle (yayının sahibi,
    /// yoksa siparişin kaynağı; zincir en yeniye; payı büyük olan). Bağlanabilir siparişin kaynağı ve yayını doludur.</summary>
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
