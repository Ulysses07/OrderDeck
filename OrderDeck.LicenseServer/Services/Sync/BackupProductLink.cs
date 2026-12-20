using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Services.Sync;

/// <summary>
/// K1'in dar istisnası. Ebeveyn kimliği yalnız v2'den veya komuttan gelir. Ürün bağı hiç
/// yazılmamış bir yedeğe yalnız aynı yayının asıl satışından, mutabakattan önce aktarılır.
/// </summary>
internal sealed class BackupProductLink(LicenseDbContext db)
{
    private static bool IsParent(Order order) =>
        order.SessionId is { } session && session != Guid.Empty && order.Id != Guid.Empty
        && !order.IsShippingFee && !order.IsBackupPromoted && !order.IsTentativeBackup
        && order.ParentOrderId is null && order.ProductId is not null;

    private static bool CanFill(Order order) =>
        order.SessionId is { } session && session != Guid.Empty
        && order.ParentOrderId is { } parent && parent != Guid.Empty && parent != order.Id
        && order.IsBackupPromoted && !order.IsShippingFee
        && order.ProductId is null && order.ProductVariantId is null;

    // add-backup aslı zaten yükledi. Burada yalnız siparişleri denetle, katalog doğrulaması
    // diğer adaylarla birlikte sıralı ürün kilitleri alındıktan sonra yapılır.
    internal bool CanFillFromTrackedParent(Order backup) =>
        CanFill(backup)
        && db.Orders.Local.FindEntry(backup.ParentOrderId!.Value)?.Entity is { } parent
        && parent.LicenseId == backup.LicenseId && parent.SessionId == backup.SessionId
        && IsParent(parent);

    private Task LockAsync(Guid licenseId, Guid sessionId, CancellationToken ct) =>
        SalesCommandLock.AcquireAsync(db, $"backup-link:{licenseId:N}:{sessionId:N}", SalesCommandLock.DefaultTimeout, ct);

    internal async Task<(IReadOnlyList<Order> Filled, StockLedgerWriter.Batch Batch)> PrepareAsync(
        StockLedgerWriter ledger, Guid licenseId, IReadOnlyCollection<Order> rows,
        IReadOnlyList<Order> candidates, IReadOnlyList<Order> insertedParents, CancellationToken ct)
    {
        var backups = candidates.Where(o => o.LicenseId == licenseId && CanFill(o)).ToDictionary(o => o.Id);
        var parents = insertedParents.Where(o => o.LicenseId == licenseId && IsParent(o)).ToDictionary(o => o.Id);

        // Ters sorgu, v1 yedeğinin bu birleşmede dolan ebeveynini henüz göremez.
        // Yalnız bu partide eklenen asla ilk kez bağlanan kesin yedeği de hesaba kat.
        if (parents.Count > 0)
        {
            foreach (var entry in db.ChangeTracker.Entries<Order>())
            {
                var backup = entry.Entity;
                if (entry.State == EntityState.Modified && backup.LicenseId == licenseId
                    && !backup.IsTentativeBackup && CanFill(backup)
                    && parents.TryGetValue(backup.ParentOrderId!.Value, out var parent)
                    && backup.SessionId == parent.SessionId && entry.Property(o => o.ParentOrderId).OriginalValue is null)
                    backups.TryAdd(backup.Id, backup);
            }
        }

        // Onay ve asıl aynı anda gelirse ikisi de ötekini yok sanabilir. İki yöndeki sorgulardan
        // önce bütün yayınları sabit sırayla kilitle. Kilitleri ortak yazımın commit'i bırakır.
        var sessions = backups.Values.Concat(parents.Values).Select(o => o.SessionId!.Value).Distinct().Order();
        foreach (var session in sessions)
            await LockAsync(licenseId, session, ct);

        // Geç gelen asıl iptalli olsa bile yedeğin ürününü kanıtlar. Geçmişi tarama, yalnız
        // bu işlemde eklenen asıllara işaret eden kesinleşmiş ve bağsız yedekleri yükle.
        var local = db.Orders.Local;
        foreach (var group in parents.Values.GroupBy(o => o.SessionId!.Value))
        {
            var sessionId = group.Key;
            var ids = group.Select(o => o.Id).ToList();
            // İzlenen sorgu, kilitten önce okunan eski nesneyi geri verebilir.
            var waiting = await db.Orders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && o.SessionId == sessionId
                    && o.ParentOrderId != null && ids.Contains(o.ParentOrderId.Value)
                    && o.IsBackupPromoted && !o.IsTentativeBackup && !o.IsShippingFee
                    && o.ProductId == null && o.ProductVariantId == null)
                .Select(o => new { o.Id, o.ParentOrderId, o.SyncVersion })
                .ToListAsync(ct);
            var unloaded = waiting.Where(w => local.FindEntry(w.Id) is null).Select(w => w.Id).ToList();
            if (unloaded.Count > 0)
                await db.Orders.Where(o => o.LicenseId == licenseId && o.SessionId == sessionId
                    && unloaded.Contains(o.Id)).LoadAsync(ct);

            foreach (var row in waiting)
            {
                // Push birleşik satırın sürümünü artırdı. Kilit sonrası sürümü ilk okunanla karşılaştır.
                var entry = local.FindEntry(row.Id);
                if (entry is null || entry.State == EntityState.Added
                    || entry.Property(o => o.SyncVersion).OriginalValue != row.SyncVersion
                    || entry.Property(o => o.ParentOrderId).OriginalValue != row.ParentOrderId
                    || entry.Entity.ParentOrderId != row.ParentOrderId || entry.Entity.SessionId != sessionId
                    || entry.Entity.LicenseId != licenseId || entry.Entity.IsTentativeBackup || !CanFill(entry.Entity))
                    throw SalesCommandRejection.Stale("Yedek sipariş değişti. Güncel satırlarla yeniden deneyin.");
                backups.TryAdd(row.Id, entry.Entity);
            }
        }

        // Parti içinde eklenen ya da birleştirilen asıllar izleniyor. Kalanları tek sorguda oku.
        var missing = new List<Guid>();
        foreach (var id in backups.Values.Select(o => o.ParentOrderId!.Value).Distinct())
        {
            if (parents.ContainsKey(id)) continue;
            if (local.FindEntry(id) is { } entry)
                parents[id] = entry.Entity;
            else
                missing.Add(id);
        }
        if (missing.Count > 0)
        {
            var stored = await db.Orders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && missing.Contains(o.Id)).ToListAsync(ct);
            foreach (var parent in stored) parents[parent.Id] = parent;
        }

        var matches = new List<Order>();
        foreach (var group in backups.Values.GroupBy(o => o.ParentOrderId!.Value))
        {
            if (parents.TryGetValue(group.Key, out var parent) && parent.LicenseId == licenseId
                && IsParent(parent) && group.Any(o => o.SessionId == parent.SessionId))
                matches.Add(parent);
        }
        // Ebeveyn doğrulaması ilk katalog okumasıdır. Aynı partideki ürünler ve
        // sonradan bağlanabilecek yedekler için kilitleri bundan önce birlikte al.
        var batch = await ledger.PrepareAsync(licenseId,
            rows.Concat(backups.Values).Select(o => o.Id),
            rows.Concat(matches).Select(o => o.ProductId), ct);
        var valid = await ValidParentsAsync(licenseId, matches, ct);
        var filled = new List<Order>();
        foreach (var backup in backups.Values)
        {
            if (!valid.TryGetValue(backup.ParentOrderId!.Value, out var parent)
                || parent.SessionId != backup.SessionId) continue;
            backup.ProductId = parent.ProductId;
            backup.ProductVariantId = parent.ProductVariantId;
            filled.Add(backup);
        }
        return (filled, batch);
    }

    // Siparişte katalog FK'si yok. Yabancı veya hatalı varyantta ürün düzeyine düşmek de yanlış bağ kurar.
    private async Task<Dictionary<Guid, Order>> ValidParentsAsync(
        Guid licenseId, IReadOnlyList<Order> parents, CancellationToken ct)
    {
        if (parents.Count == 0) return [];
        var productIds = parents.Select(o => o.ProductId!.Value).Distinct().ToList();
        var products = await db.Products.Where(p => p.LicenseId == licenseId && productIds.Contains(p.Id))
            .Select(p => p.Id).ToHashSetAsync(ct);
        var variantIds = parents.Where(o => o.ProductVariantId.HasValue)
            .Select(o => o.ProductVariantId!.Value).Distinct().ToList();
        var variants = variantIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await db.ProductVariants.Where(v => v.LicenseId == licenseId && variantIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.ProductId, ct);

        return parents.Where(o => products.Contains(o.ProductId!.Value)
                && (o.ProductVariantId is not { } id || (variants.TryGetValue(id, out var owner) && owner == o.ProductId)))
            .ToDictionary(o => o.Id);
    }

    // Push ve komut kendi satırlarının sürümünü zaten işledi. Dışarıdan yüklenen yedek
    // akışa girmeli, fakat isteğin yanıtına veya bildirim listesine eklenmemeli.
    internal static void StampAdditional(IReadOnlyList<Order> filled, IEnumerable<Guid> processed)
    {
        if (filled.Count == 0) return;
        var seen = processed.ToHashSet();
        var now = DateTimeOffset.UtcNow;
        foreach (var backup in filled)
        {
            if (seen.Contains(backup.Id)) continue;
            backup.UpdatedAt = now;
            backup.SyncVersion++;
        }
    }

    // Birleşik siparişin iptal sınıfı ve fiziksel dönüşü de mutabakata girer (iade planı G12). Yeni dönüşte paket
    // anını ve aktörü paket yazımı aynı girdiye ekler (LedgerOrderInput.ReturnedAt, OperatorId).
    internal static List<LedgerOrderInput> LedgerRows(IEnumerable<Order> rows, IReadOnlyList<Order> filled) =>
        rows.Concat(filled).DistinctBy(o => o.Id).Select(o => new LedgerOrderInput(
            new LedgerOrderState(o.Id, o.ProductId, o.ProductVariantId, o.IsShippingFee,
                o.CancelledAt is not null, o.IsTentativeBackup, o.StockCancellation, o.ReturnedAs),
            o.AddedAt, o.CancelledAt)).ToList();
}
