using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>Her satış etiketi bir adet. Sipariş ve kargo ayrıntıları sorgudan dışarı çıkmaz.</summary>
internal sealed class UnshippedSalesQuery(LicenseDbContext db)
{
    internal sealed record Totals(Guid? ProductVariantId, int UnshippedCount, int UnknownShipmentCount);

    public Task<List<Totals>> GetAsync(Guid licenseId, Guid productId, CancellationToken ct)
    {
        var sales =
            from o in db.Orders
            where o.LicenseId == licenseId && o.ProductId == productId
                && o.CancelledAt == null && !o.IsShippingFee && !o.IsTentativeBackup
            join s in db.Shipments
                on new { o.LicenseId, o.ShipmentId } equals new { s.LicenseId, ShipmentId = (Guid?)s.Id }
                into matches
            from shipment in matches.DefaultIfEmpty()
            select new
            {
                o.ProductVariantId,
                // Kaynak kopya yalnız boş bağı açıklar. V1 satışına sonradan V2 bağı gelebilir.
                Status = o.ShipmentId == null && o.OriginReplicaId != null
                    ? ShipmentStatus.Pending
                    : (ShipmentStatus?)shipment.Status
            };

        return sales.GroupBy(s => s.ProductVariantId)
            .Select(g => new Totals(g.Key,
                g.Count(s => s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held
                    || s.Status == ShipmentStatus.RecipientPays),
                g.Count(s => s.Status == null)))
            .ToListAsync(ct);
    }
}
