using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>
/// İptalin kargo kararı (iade planı 2026-12-16 G14). Yalnız iade kuralı açılmış lisansta
/// (<see cref="License.StockCancellationEnabledAt"/> dolu) verilir; damga boşken sınıf boş kalır ve stok tabanının
/// kuralı (her iptal +1) sürer. Karar, yazıcının kabul ettiği birleşik durumdan çıkar ve aynı yazımda
/// <see cref="StockLedgerReconciler"/>'a gider: kargodan önce hedef 0 (+1), Shipped iken ve karar beklerken −1.
///
/// <para><b>Kanıt.</b> Bağlı dosya bulunduysa yalnız <see cref="ShipmentStatus.Shipped"/> kargodan sonradır; Pending, Held
/// ve RecipientPays kargodan öncedir. Kargo kimliği var ama aynı lisansın dosyası yoksa kargo beklenir. Bağsız siparişte
/// bağsızlık ancak kaynak kopyayla (<see cref="Order.OriginReplicaId"/>, M22; panelden doğan siparişin kopyası
/// <see cref="Guid.Empty"/>'dir ve o da bilinen bağdır) ya da yetkili bir bağ birimiyle bilinir. Eksik v1 alanı ve yok
/// sayılmış v2 alanı kanıt değildir.</para>
///
/// <para><b>Sabitlik.</b> Verilmiş karar sonradan değişmez (sonradan Shipped olan dosya kargo öncesi kararı bozmaz). Kural
/// açılmadan kabul edilmiş sınıfsız iptal boş kalır: geçmiş toplu düzeltilmez. Yalnız bekleyen karar
/// (<see cref="StockCancellation.AwaitingLink"/>, <see cref="StockCancellation.AwaitingShipment"/>) yeni kanıtla çözülür.
/// Geri alma kararı temizler, yeniden iptal güncel kanıtla sınıflanır.</para>
/// </summary>
public static class StockCancellationPolicy
{
    /// <summary>Kabul edilmiş birleşik siparişin kargo kararı.</summary>
    /// <param name="current">Yazımdan sonraki birleşik sipariş; mevcut kararı <see cref="Order.StockCancellation"/>.</param>
    /// <param name="wasCancelled">Sipariş bu kabulden önce de iptal edilmişti (ilk iptal değil).</param>
    /// <param name="linkKnown">Bu kabulde kaynak kopya dışında bir kanıt bağın bilindiğini gösterdi (kabul edilmiş v2 bağ
    /// birimi).</param>
    /// <param name="status">Bağlı dosyanın aynı lisanstaki durumu; dosya yoksa ya da bağ yoksa boş. İlk iptalde önceki
    /// Shipped bağı aynı istekte silinse de çağıran onu verir.</param>
    public static StockCancellation? Decide(Order current, bool wasCancelled, bool linkKnown, ShipmentStatus? status)
    {
        // İptal yok ya da geri alındı: karar temizlenir.
        if (current.CancelledAt is null) return null;

        // Verilmiş karar ve kural öncesi sınıfsız iptal sabittir. Yalnız bekleyen karar yeniden değerlendirilir.
        if (wasCancelled && !IsAwaiting(current.StockCancellation)) return current.StockCancellation;

        if (status is { } found)
            return found == ShipmentStatus.Shipped ? StockCancellation.AfterShipment : StockCancellation.BeforeShipment;

        if (current.ShipmentId is not null) return StockCancellation.AwaitingShipment;

        return linkKnown || current.OriginReplicaId is not null
            ? StockCancellation.BeforeShipment
            : StockCancellation.AwaitingLink;
    }

    private static bool IsAwaiting(StockCancellation? decision) =>
        decision is StockCancellation.AwaitingLink or StockCancellation.AwaitingShipment;

    /// <summary>Yazıcının kabul ettiği bir sipariş ve kararın kanıtı.</summary>
    /// <param name="Order">İzlenen, birleşik sipariş; karar ona yazılır.</param>
    /// <param name="WasCancelled">Kabulden önceki iptal (eklemede false).</param>
    /// <param name="PreviousLink">Kabulden önceki kargo bağı (eklemede boş).</param>
    /// <param name="LinkKnown">Bkz. <see cref="Decide"/>.</param>
    internal sealed record Evidence(Order Order, bool WasCancelled, Guid? PreviousLink = null, bool LinkKnown = false);

    /// <summary>
    /// Kabul edilen siparişlerin kararını yazar; kaydetmez. Damga boşsa hiçbir şeye dokunmaz. Dosya durumları kip ne olursa
    /// olsun aynı lisanstan okunur, önce izlenen nesneden (komutun değiştirdiği son durum).
    /// </summary>
    /// <returns>Kararı değişen siparişler (defter farkı bunlar için hesaplanmalı).</returns>
    internal static async Task<IReadOnlyList<Order>> ApplyAsync(
        LicenseDbContext db, Guid licenseId, IReadOnlyCollection<Evidence> accepted, CancellationToken ct)
    {
        // İptalsiz ve kararsız satırlarda yapılacak bir şey yok: olağan satış trafiği lisansı okumaz.
        if (accepted.All(e => e.Order.CancelledAt is null && e.Order.StockCancellation is null)) return [];
        var enabledAt = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.StockCancellationEnabledAt)
            .SingleOrDefaultAsync(ct);
        if (enabledAt is null) return [];

        var rows = accepted.Where(e => e.Order.LicenseId == licenseId).DistinctBy(e => e.Order.Id).ToList();
        var deciding = rows
            .Where(e => e.Order.CancelledAt is not null && (!e.WasCancelled || IsAwaiting(e.Order.StockCancellation)))
            .ToList();
        var statuses = await StatusesAsync(db, licenseId,
            deciding.SelectMany(e => new[] { e.Order.ShipmentId, e.WasCancelled ? null : e.PreviousLink }), ct);

        var changed = new List<Order>();
        foreach (var (order, wasCancelled, previousLink, linkKnown) in rows)
        {
            ShipmentStatus? status = null;
            // İlk iptalde önceki Shipped bağı aynı istekte silinse de ürün kargodadır.
            if (!wasCancelled && previousLink is { } previous
                && statuses.TryGetValue(previous, out var before) && before == ShipmentStatus.Shipped)
                status = ShipmentStatus.Shipped;
            else if (order.ShipmentId is { } link && statuses.TryGetValue(link, out var linked))
                status = linked;

            var decision = Decide(order, wasCancelled, linkKnown, status);
            if (decision == order.StockCancellation) continue;
            order.StockCancellation = decision;
            changed.Add(order);
        }
        return changed;
    }

    /// <summary>
    /// Kabul edilen kargo dosyalarına bağlı, kargo kararı bekleyen iptalleri çözer (iade planı 2026-12-16 G16): dosya
    /// geç geldi, karar dosyanın <b>ilk</b> durumundan verilir. Yeni dosyada kabul edilen durum (ilk gelişte Shipped,
    /// pencerenin geçici Pending nesnesine üstün gelir), var olan dosyada bu istekten önceki durum. Shipped ise
    /// <see cref="StockCancellation.AfterShipment"/> (ürün kolideydi), değilse
    /// <see cref="StockCancellation.BeforeShipment"/>. Bekleyen satırlar lisans ve verilen dosyalarla sınırlı tek
    /// sorguyla, izlenerek okunur; bekleyen karar yalnız iade kuralı açık lisansta yazıldığından damga ayrıca okunmaz.
    /// Kaydetmez, sürüm ilerletmez: bağ kuralı, sürüm ve defter farkı çağıranın aynı yazımındadır.
    /// </summary>
    /// <param name="firstStates">Bu istekte kabul edilen dosyalar ve ilk durumları; reddedilen, yok sayılan ya da başka
    /// lisansın dosyası girmez.</param>
    /// <returns>Kararı değişen siparişler, Id sırasıyla.</returns>
    internal static async Task<IReadOnlyList<Order>> ResolveAwaitingAsync(
        LicenseDbContext db, Guid licenseId, IReadOnlyDictionary<Guid, ShipmentStatus> firstStates,
        CancellationToken ct)
    {
        if (firstStates.Count == 0) return [];
        var ids = firstStates.Keys.ToList();
        var waiting = await db.Orders
            .Where(o => o.LicenseId == licenseId
                        && o.ShipmentId != null && ids.Contains(o.ShipmentId.Value)
                        && o.CancelledAt != null
                        && (o.StockCancellation == StockCancellation.AwaitingLink
                            || o.StockCancellation == StockCancellation.AwaitingShipment))
            .ToListAsync(ct);

        var resolved = new List<Order>();
        foreach (var order in waiting.OrderBy(o => o.Id))
        {
            // İzlenen siparişin bellekteki bağı esastır (çağıran bağ kuralından önce çağırır; yine de korunur).
            if (order.ShipmentId is not { } link || !firstStates.TryGetValue(link, out var first)) continue;
            var decision = Decide(order, wasCancelled: true, linkKnown: false, first);
            if (decision == order.StockCancellation) continue;
            order.StockCancellation = decision;
            resolved.Add(order);
        }
        return resolved;
    }

    private static async Task<Dictionary<Guid, ShipmentStatus>> StatusesAsync(
        LicenseDbContext db, Guid licenseId, IEnumerable<Guid?> ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, ShipmentStatus>();
        var missing = new List<Guid>();
        foreach (var id in ids.OfType<Guid>().Distinct())
        {
            if (db.Shipments.Local.FindEntry(id)?.Entity is { } tracked)
            {
                if (tracked.LicenseId == licenseId) result[id] = tracked.Status;
            }
            else
                missing.Add(id);
        }
        if (missing.Count == 0) return result;

        var stored = await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && missing.Contains(s.Id))
            .Select(s => new { s.Id, s.Status })
            .ToListAsync(ct);
        foreach (var row in stored) result[row.Id] = row.Status;
        return result;
    }
}
