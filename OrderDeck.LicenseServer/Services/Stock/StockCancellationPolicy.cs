using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.Commands;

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
    /// <param name="wasCancelled">Aynı iptal daha önce kabul edilmişti. Geri alıp yeniden iptal etmede false.</param>
    /// <param name="linkKnown">Bu kabulde kaynak kopya dışında bir kanıt bağın bilindiğini gösterdi (kabul edilmiş v2 bağ
    /// birimi).</param>
    /// <param name="status">Bağlı dosyanın aynı lisanstaki durumu; dosya yoksa ya da bağ yoksa boş. İlk iptalde önceki
    /// Shipped bağı aynı istekte silinse de çağıran onu verir.</param>
    /// <param name="cancelledBeforeShipment">Masaüstünde aynı dosya için kaydedilmiş sevk öncesi iptal kanıtı.</param>
    public static StockCancellation? Decide(Order current, bool wasCancelled, bool linkKnown, ShipmentStatus? status,
        bool cancelledBeforeShipment = false)
    {
        // İptal yok ya da geri alındı: karar temizlenir.
        if (current.CancelledAt is null) return null;

        // Verilmiş karar ve kural öncesi sınıfsız iptal sabittir. Yalnız bekleyen karar yeniden değerlendirilir.
        if (wasCancelled && !IsAwaiting(current.StockCancellation)) return current.StockCancellation;

        if (status is { } found)
            return found == ShipmentStatus.Shipped ? StockCancellation.AfterShipment : StockCancellation.BeforeShipment;

        // Dosya sunucuya ilk kez Shipped gelebilir. Kesin yerel sıra yoksa ilk durumu bekle.
        if (current.ShipmentId is not null)
            return cancelledBeforeShipment ? StockCancellation.BeforeShipment : StockCancellation.AwaitingShipment;

        return linkKnown || current.OriginReplicaId is not null
            ? StockCancellation.BeforeShipment
            : StockCancellation.AwaitingLink;
    }

    private static bool IsAwaiting(StockCancellation? decision) =>
        decision is StockCancellation.AwaitingLink or StockCancellation.AwaitingShipment;

    /// <summary>Yazıcının kabul ettiği bir sipariş ve kararın kanıtı.</summary>
    /// <param name="Order">İzlenen, birleşik sipariş; karar ona yazılır.</param>
    /// <param name="WasCancelled">Aynı iptalin tekrarı (eklemede ve yeniden iptalde false).</param>
    /// <param name="PreviousLink">Kabulden önceki kargo bağı (eklemede boş).</param>
    /// <param name="LinkKnown">Bkz. <see cref="Decide"/>.</param>
    /// <param name="CancelledBeforeShipment">Bkz. <see cref="Decide"/>.</param>
    internal sealed record Evidence(Order Order, bool WasCancelled, Guid? PreviousLink = null,
        bool LinkKnown = false, bool CancelledBeforeShipment = false);

    /// <summary>
    /// Kabul edilen siparişlerin kararını yazar; kaydetmez. Damga boşsa hiçbir şeye dokunmaz. Dosya durumları kip ne olursa
    /// olsun aynı lisanstan okunur: bu yazımın eklediği ya da değiştirdiği dosya izlenen nesnesinden (komutun son durumu),
    /// öbürü veritabanından.
    ///
    /// <para><b>Sıra</b> (iade planı G17). Damga, çağıranın ilk kilidi olan lisans kaynağının
    /// (<see cref="SalesCommandLock.OrderReturnsResource"/>) altında okunur. Kararı verilecek iptal varsa durum okunmadan
    /// önce siparişlerin ve bağlı dosyaların asıl müşterilerinin <c>ship</c> kilitleri ordinal sırayla alınır: kargoya veren
    /// üç yol (<c>shipment-decision</c>, kargo adımının koşucusu, <c>decide</c>) aynı kilidi tutar. Önce kargolanırsa iptal
    /// Shipped'i görür; önce iptal kesinleşirse kargoya veren iptali görür. Kilit altında asıl müşteri eşlemesi ve dosyaların
    /// müşterisi yeniden okunur; küme değiştiyse 409 <c>stale</c> (yeniden denenir).</para>
    /// </summary>
    /// <returns>Kararı değişen siparişler (defter farkı bunlar için hesaplanmalı).</returns>
    internal static async Task<IReadOnlyList<Order>> ApplyAsync(
        LicenseDbContext db, Guid licenseId, IReadOnlyCollection<Evidence> accepted, CancellationToken ct)
    {
        // Yalnız v2 eşitlemesinde kabul edilen bağ birimini denetle. Sevk komutu türetilmiş
        // dosyadaki iptalli bağı kendisi çözer ve aynı işlemde dosyayı Shipped yapar.
        static Guid? ReplacedByPush(Evidence e) =>
            e.LinkKnown && e.PreviousLink != e.Order.ShipmentId ? e.PreviousLink : null;

        if (accepted.All(e => e.Order.CancelledAt is null && e.Order.StockCancellation is null && ReplacedByPush(e) is null))
            return [];
        var enabledAt = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.StockCancellationEnabledAt)
            .SingleOrDefaultAsync(ct);
        if (enabledAt is null) return [];

        var rows = accepted.Where(e => e.Order.LicenseId == licenseId).DistinctBy(e => e.Order.Id).ToList();
        var deciding = rows
            .Where(e => e.Order.CancelledAt is not null && (!e.WasCancelled || IsAwaiting(e.Order.StockCancellation))
                || ReplacedByPush(e) is not null)
            .ToList();
        var links = deciding
            .SelectMany(e => new[] { e.Order.ShipmentId, e.PreviousLink })
            .OfType<Guid>()
            .Distinct()
            .ToList();
        if (deciding.Count > 0)
            await LockCustomersAsync(db, licenseId, deciding.Select(e => e.Order.CustomerId), links, ct);
        // Normal benimseme SyncVersion artırmaz. İlk okumayla müşteri kilidi arasında dolan
        // kaynağı izlemesiz oku. İzlenen siparişin diğer, henüz yazılmamış birimlerine dokunma.
        var unknown = deciding.Where(e => !e.LinkKnown && e.Order.CancelledAt is not null
                && e.Order.ShipmentId is null && e.Order.OriginReplicaId is null)
            .Select(e => e.Order.Id).ToList();
        var adopted = unknown.Count == 0 ? new HashSet<Guid>() : await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && unknown.Contains(o.Id) && o.OriginReplicaId != null)
            .Select(o => o.Id).ToHashSetAsync(ct);
        var statuses = await StatusesAsync(db, licenseId, links.Cast<Guid?>(), ct);

        var changed = new List<Order>();
        foreach (var evidence in rows)
        {
            var order = evidence.Order;
            ShipmentStatus? status = null;
            // Geri alma tekrarlanırsa iptal kararı artık boştur. Sevk kanıtı yine korunur.
            if (ReplacedByPush(evidence) is { } previous
                && statuses.TryGetValue(previous, out var before) && before == ShipmentStatus.Shipped)
            {
                // İptal, tekrar gönderimi veya geri alma fiziksel iadenin bağını silemez.
                order.ShipmentId = previous;
                status = ShipmentStatus.Shipped;
            }
            else if (order.ShipmentId is { } link && statuses.TryGetValue(link, out var linked))
                status = linked;

            var decision = Decide(order, evidence.WasCancelled, evidence.LinkKnown || adopted.Contains(order.Id),
                status, evidence.CancelledBeforeShipment);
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

    /// <summary>
    /// Kargo kararının kilitleri (iade planı G17), kayıttan önce: ürün bağı doğrulanmış bir iptal bu yazımda kargo kararı
    /// beklemeye girdiyse, bekleme durumları arasında geçtiyse ya da beklemeden çıktıysa (karar, iptal, ürün bağı, ücret ya da
    /// geçici yedek değişikliğiyle) o ürünün kargo kararı kilidi özel alınır
    /// (<see cref="ProductStructureLock.AcquireShipmentDecisionAsync"/>). Ürünler tekil ve GUID sırasıyla; bekleme süresi
    /// sıfır. Değişiklikler izleyiciden okunur (eklenen ve değişen siparişler, özgün ve güncel değerleriyle). Çağıran yapı
    /// kilitlerinden (<c>StockLedgerWriter.PrepareAsync</c>) sonra, kaydetmeden hemen önce çağırır. Olağan satış ve iade kilit
    /// almaz.
    /// </summary>
    /// <exception cref="SalesCommandRejection">Ürünün sayımı sürüyor: 409 <c>stale</c>, çağıran işlemi geri alır.</exception>
    internal static async Task LockAwaitingChangesAsync(LicenseDbContext db, Guid licenseId, CancellationToken ct)
    {
        if (!db.Database.IsSqlServer()) return;
        var products = new HashSet<Guid>();
        foreach (var entry in db.ChangeTracker.Entries<Order>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
            var order = entry.Entity;
            if (order.LicenseId != licenseId) continue;

            var after = Awaits(order.ProductId, order.CancelledAt, order.IsShippingFee, order.IsTentativeBackup,
                order.StockCancellation);
            var added = entry.State == EntityState.Added;
            var productBefore = added ? null : entry.Property(o => o.ProductId).OriginalValue;
            var decisionBefore = added ? null : entry.Property(o => o.StockCancellation).OriginalValue;
            var before = !added && Awaits(productBefore, entry.Property(o => o.CancelledAt).OriginalValue,
                entry.Property(o => o.IsShippingFee).OriginalValue, entry.Property(o => o.IsTentativeBackup).OriginalValue,
                decisionBefore);
            if (!before && !after) continue;
            if (before && after && productBefore == order.ProductId && decisionBefore == order.StockCancellation) continue;
            if (before && productBefore is { } previous) products.Add(previous);
            if (after && order.ProductId is { } current) products.Add(current);
        }
        await LockAwaitingProductsAsync(db, licenseId, products, ct);
    }

    /// <summary>Verilen ürünlerin kargo kararı kilitlerini özel alır (<see cref="LockAwaitingChangesAsync"/>); değişikliği
    /// izleyiciden geçmeyen yazıcı (<c>adopt-orders</c>) ürünleri kendisi verir.</summary>
    internal static async Task LockAwaitingProductsAsync(
        LicenseDbContext db, Guid licenseId, IEnumerable<Guid> productIds, CancellationToken ct)
    {
        var locks = new ProductStructureLock(db);
        foreach (var id in productIds.Distinct().Order())
            if (!await locks.AcquireShipmentDecisionAsync(licenseId, id, ProductLockMode.Exclusive, ct))
                throw SalesCommandRejection.Stale(
                    "Bu ürünün sayımı sürüyor; kargo kararı bekleyen iptal yazılamadı. Güncel satırlarla yeniden deneyin.");
    }

    /// <summary>Sayımın kargo kararı bekleyen iptal kümesine girer mi (<see cref="CountSnapshot"/> ile aynı süzgeç).</summary>
    private static bool Awaits(Guid? productId, DateTimeOffset? cancelledAt, bool isShippingFee, bool isTentativeBackup,
        StockCancellation? decision) =>
        productId is not null && cancelledAt is not null && !isShippingFee && !isTentativeBackup && IsAwaiting(decision);

    /// <summary>
    /// Müşteri kargo kilitleri (G17, <see cref="ApplyAsync"/>): siparişlerin ve dosyaların asıl müşterileri ön okumayla
    /// belirlenir, <see cref="SalesCommandLock.AcquireShipmentsAsync"/> ile alınır, kilit altında yeniden çözülür. Kilit
    /// alınmamış bir müşteri çıkarsa (birleştirme arada koştu) 409 <c>stale</c>. InMemory'de kilit yoktur.
    /// </summary>
    internal static async Task LockCustomersAsync(LicenseDbContext db, Guid licenseId, IEnumerable<string> customers,
        IReadOnlyCollection<Guid> shipmentIds, CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return;
        var raw = customers.ToList();
        var locked = await CustomerKeysAsync(db, licenseId, raw, shipmentIds, ct);
        await SalesCommandLock.AcquireShipmentsAsync(db, licenseId, locked, ct);
        var current = await CustomerKeysAsync(db, licenseId, raw, shipmentIds, ct);
        if (!current.IsSubsetOf(locked))
            throw SalesCommandRejection.Stale("Müşteri kaydı bu arada değişti; güncel satırlarla yeniden deneyin.");
    }

    /// <summary>
    /// <c>shipments/sync</c>'in kargo kilitleri (G17): iade kuralı açık lisansta, dosyalar okunmadan önce gönderimin ve var
    /// olan dosyaların asıl müşterileri. Damga lisans kaynağının altında (kapı aldı) yeniden okunur; boşsa kilit yok.
    /// </summary>
    internal static async Task LockShipmentCustomersAsync(LicenseDbContext db, Guid licenseId,
        IEnumerable<string> customers, IReadOnlyCollection<Guid> shipmentIds, CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return;
        var enabledAt = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.StockCancellationEnabledAt)
            .SingleOrDefaultAsync(ct);
        if (enabledAt is null) return;
        await LockCustomersAsync(db, licenseId, customers, shipmentIds, ct);
    }

    private static async Task<HashSet<string>> CustomerKeysAsync(LicenseDbContext db, Guid licenseId,
        IReadOnlyCollection<string> customers, IReadOnlyCollection<Guid> shipmentIds, CancellationToken ct)
    {
        var raw = customers.ToList();
        if (shipmentIds.Count > 0)
        {
            var ids = shipmentIds.ToList();
            raw.AddRange(await db.Shipments.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && ids.Contains(s.Id))
                .Select(s => s.CustomerId)
                .ToListAsync(ct));
            raw.AddRange(db.Shipments.Local
                .Where(s => s.LicenseId == licenseId && ids.Contains(s.Id))
                .Select(s => s.CustomerId));
        }
        raw = raw.Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.Ordinal).ToList();
        if (raw.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        var canonical = await new CustomerIdResolver(db).CanonicalHexOfAsync(licenseId, raw, ct);
        return raw.Select(c => canonical.GetValueOrDefault(c, c)).ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<Dictionary<Guid, ShipmentStatus>> StatusesAsync(
        LicenseDbContext db, Guid licenseId, IEnumerable<Guid?> ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, ShipmentStatus>();
        var missing = new List<Guid>();
        foreach (var id in ids.OfType<Guid>().Distinct())
        {
            // Bu yazımın eklediği ya da değiştirdiği dosya bellekteki son durumuyla; değişmemiş izlenen nesne kilitten önce
            // okunmuş olabilir (G17), durumu veritabanından.
            if (db.Shipments.Local.FindEntry(id) is { State: EntityState.Added or EntityState.Modified } entry)
            {
                if (entry.Entity.LicenseId == licenseId) result[id] = entry.Entity.Status;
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
