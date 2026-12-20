using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Tools;

/// <summary>
/// <c>sales-sync adopt-orders --license &lt;guid&gt; --orders &lt;guid,…&gt; --replica &lt;guid&gt; [--apply]</c> — spec
/// 2026-10-13 §4.10, §4.6 (<c>attach-shipment</c> adayları), M22, §15-44.
///
/// <para><b>Ne için.</b> Kargo bağı bilinmeyen sipariş (<c>OriginReplicaId</c> boş: hiçbir Ws geri doldurmasının
/// üstlenmediği satır — Ws'ye hiç güncellenmemiş ya da emekli PC'nin geçmişi) mod On'da <c>attach-shipment</c> adayı
/// olmaz: sunucuda bağı yok ama kargolanmış olabilir. Burak siparişin gerçekten gönderilmediğini doğruladıktan sonra
/// onu verilen kopyaya benimsetir; sipariş o andan sonra aday olur.</para>
///
/// <para><b>Argümanlar.</b> <c>--orders</c> virgülle ayrılmış GUID listesi; boş öğe, GUID olmayan öğe ya da tekrarlar
/// ayıklandıktan sonra <see cref="MaxAdoptOrders"/>'tan fazla sipariş kullanım hatasıdır. Tekrarlar ilk görüldükleri
/// sırada bir kez kalır. <c>--replica</c> bu lisansın bir <c>WpfReplicas</c> satırı olmalı; değilse (başka lisansın
/// kopyası dahil) 2.</para>
///
/// <para><b>Kuru koşu</b> (varsayılan) hiçbir şey yazmaz; siparişleri üç kümeye ayırıp sayı ve Id'leriyle basar:
/// benimsenecek (bu lisansta, <c>OriginReplicaId</c> boş), kargo bağı zaten bilinen (dokunulmaz) ve bu lisansta
/// bulunamayan (hiç yok ya da başka lisansın).</para>
///
/// <para><b><c>--apply</c></b> tek işlemde koşullu bir UPDATE'tir: <c>LicenseId</c> ∧ Id benimsenecek kümede ∧
/// <c>OriginReplicaId IS NULL</c> → <c>OriginReplicaId</c> = kopya. Birimlere, <c>SyncVersion</c>'a (telde
/// <c>Version</c>; istemcinin beklenen sürümü) ve <c>UpdatedAt</c>'e dokunmaz; <c>ChangeSeq</c> (rowversion) ilerler,
/// akış siparişi yeniden taşır. Koşul bir geri doldurmanın araya girdiğini yakalar: güncellenen satır sayısı kuru
/// kısımda okunan küme kadar değilse işlem geri alınır, hiçbir şey yazılmaz ve 1 döner — yeniden çalıştırınca güncel
/// kümeyle koşar. İki kipte de çalışır (mod Off'ta aday kuralı uygulanmaz ama değer mod açılınca geçerlidir).</para>
///
/// <para><b>Bekleyen iptal</b> (iade planı 2026-12-16 G14). İade kuralı açılmış lisansta kargo bağını bekleyen iptalin
/// (<c>AwaitingLink</c>, kaynak ve bağ boş) benimsenmesi bağsızlığın doğrulamasıdır: aynı işlemde karar kargodan önceye
/// döner, sürüm bir kez artar, <c>UpdatedAt</c> tazelenir ve stok defterine tek +1 yazılır. Kuru koşu bu siparişleri
/// sayar. Ürün kilidi alınamazsa ya da satır okunduktan sonra değişirse seçimin tamamı geri alınır, 1 döner. Damga boşsa
/// ya da karar çözülmüyorsa yukarıdaki olağan atama geçerlidir.</para>
///
/// <para><b>Kilit sırası</b> (iade planı G17): işlem açılır açılmaz lisansın iade kaynağı (paylaşımlı), damga ondan sonra
/// okunur; bekleyen iptallerin asıl müşterilerinin kargo kilitleri, seçimin kilit altında yeniden okunması, ürün yapısı
/// (paylaşımlı, defter hazırlığı) ve kargo kararı kilitleri (özel) hiçbir yazımdan önce. Sayım sürerken kargo kararı kilidi
/// alınamaz: hiçbir şey yazılmaz, 1 döner.</para>
/// </summary>
public static partial class SalesSync
{
    /// <summary><c>--orders</c>'ın tavanı (tekrarlar ayıklandıktan sonra); komutların <c>expected</c> tavanıyla aynı.</summary>
    public const int MaxAdoptOrders = 500;

    /// <summary><c>adopt-orders</c>'ın ayrıştırılmış argümanları. Eşitlik sipariş listesini içerikle (sırasıyla)
    /// karşılaştırır.</summary>
    /// <param name="Orders">Tekrarsız, ilk görülme sırasında.</param>
    /// <param name="Apply">false = kuru koşu.</param>
    public sealed record AdoptOrdersArgs(Guid License, IReadOnlyList<Guid> Orders, Guid Replica, bool Apply)
        : SalesSyncArgs
    {
        public bool Equals(AdoptOrdersArgs? other) =>
            other is not null && License == other.License && Replica == other.Replica && Apply == other.Apply
            && Orders.SequenceEqual(other.Orders);

        public override int GetHashCode() => HashCode.Combine(License, Replica, Apply, Orders.Count);
    }

    /// <summary><c>adopt-orders</c>'ın gövdesi: argümanlar ayrıştırılmış, bağlantı nesnesi kurulmuş. Testler gerçek SQL
    /// Server'a buradan girer.</summary>
    public static async Task<int> RunAsync(
        LicenseDbContext db, AdoptOrdersArgs args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var license = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == args.License)
            .Select(l => new { l.SalesSyncMode, l.StockCancellationEnabledAt })
            .SingleOrDefaultAsync(ct);
        if (license is null)
        {
            error.WriteLine($"Lisans bulunamadı: {args.License}. Hiçbir şey yazılmadı.");
            return 2;
        }
        if (!await db.WpfReplicas.AsNoTracking()
                .AnyAsync(r => r.LicenseId == args.License && r.ReplicaId == args.Replica, ct))
        {
            error.WriteLine($"Kopya bu lisansta yok: {args.Replica}. Hiçbir şey yazılmadı.");
            return 2;
        }

        var ids = args.Orders.ToList();
        var found = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == args.License && ids.Contains(o.Id))
            .Select(o => new
            {
                o.Id,
                o.OriginReplicaId,
                AwaitingLink = o.CancelledAt != null && o.ShipmentId == null
                    && o.StockCancellation == StockCancellation.AwaitingLink,
            })
            .ToListAsync(ct);
        var adoptable = found.Where(o => o.OriginReplicaId is null).Select(o => o.Id).ToList();
        // İade kuralı açık lisansta benimseme, kargo bağını bekleyen iptalin bağsızlığını doğrular (G14).
        var resolvable = license.StockCancellationEnabledAt is null
            ? 0
            : found.Count(o => o.OriginReplicaId is null && o.AwaitingLink);
        var known = found.Where(o => o.OriginReplicaId is not null).Select(o => o.Id).ToList();
        var missing = ids.Except(found.Select(o => o.Id)).ToList();

        output.WriteLine(
            $"{(args.Apply ? "UYGULAMA" : "KURU ÇALIŞTIRMA")} — sales-sync adopt-orders — lisans {args.License} — "
            + $"kopya {args.Replica} — {Time(now)}");
        output.WriteLine($"Mod: {license.SalesSyncMode}");
        output.WriteLine($"Verilen sipariş: {ids.Count}");
        output.WriteLine($"Kargo bağı bilinmeyen (OriginReplicaId boş), benimsenecek: {adoptable.Count}");
        WriteIds(output, adoptable);
        output.WriteLine($"Bunlardan kargo kararı bekleyen iptal (kargodan önce sayılır, ürünü stoka döner): {resolvable}");
        output.WriteLine($"Kargo bağı zaten bilinen, dokunulmayacak: {known.Count}");
        WriteIds(output, known);
        output.WriteLine($"Bu lisansta bulunamayan: {missing.Count}");
        WriteIds(output, missing);

        if (!args.Apply)
        {
            output.WriteLine("Kuru çalıştırma: hiçbir şey yazılmadı. Yazmak için --apply ekle.");
            return 0;
        }
        if (adoptable.Count == 0)
        {
            output.WriteLine("Benimsenecek sipariş yok: hiçbir şey yazılmadı.");
            return 0;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        int updated;
        try
        {
            updated = await ApplyAdoptionAsync(db, args.License, adoptable, args.Replica, ct);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException
            or SalesCommandRejection { Code: SalesCommandRejection.CodeStale })
        {
            // Bekleyen iptalin defter farkı yazılamadı (ürün kilidi ya da sürüm): seçimin tamamı geri alınır.
            await transaction.RollbackAsync(ct);
            error.WriteLine(
                "Kargo kararı bekleyen iptallerin stok farkı yazılamadı (ürün değişiyor ya da sipariş bu arada "
                + "değişti); hiçbir şey yazılmadı. Komutu yeniden çalıştır.");
            return 1;
        }
        if (updated != adoptable.Count)
        {
            await transaction.RollbackAsync(ct);
            error.WriteLine(
                $"Siparişler bu arada değişti: benimsenecek {adoptable.Count} siparişten yalnız {updated} hâlâ "
                + "boştu; hiçbir şey yazılmadı. Komutu yeniden çalıştır.");
            return 1;
        }
        await transaction.CommitAsync(ct);

        output.WriteLine($"UYGULANDI: {updated} sipariş benimsendi, OriginReplicaId = {args.Replica}");
        return 0;
    }

    /// <summary>
    /// <c>--apply</c>'ın yazımı, çağıranın işleminde (iade planı 2026-12-16 G14). İade kuralı açılmış lisansta kaynak
    /// kopyası ve kargo bağı hâlâ boş, kargo bağını bekleyen iptal (<see cref="StockCancellation.AwaitingLink"/>) için
    /// benimseme bağsızlığın doğrulamasıdır: kaynakla birlikte karar <see cref="StockCancellationPolicy.Decide"/> ile
    /// yazılır, sürüm bir kez ilerler, <c>UpdatedAt</c> tazelenir ve defterin farkı (+1) aynı işlemde eklenir. Öbür
    /// siparişlerde yalnız <c>OriginReplicaId</c> yazılır (sürüm ve birimler değişmez, <c>ChangeSeq</c> ilerler). Her
    /// yazım koşulludur: okunandan sonra değişen satır sayılmaz.
    /// </summary>
    /// <returns>Yazılan sipariş sayısı; seçim kadar değilse çağıran geri alır.</returns>
    private static async Task<int> ApplyAdoptionAsync(
        LicenseDbContext db, Guid licenseId, IReadOnlyList<Guid> adoptable, Guid replica, CancellationToken ct)
    {
        // G17: ilk kilit lisansın iade kaynağı; damga onun altında okunur, açılış araya giremez.
        await SalesCommandLock.AcquireOrderReturnsSharedAsync(db, licenseId, ct);
        var enabledAt = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.StockCancellationEnabledAt)
            .SingleAsync(ct);
        var candidates = db.Orders.Where(o => o.LicenseId == licenseId && adoptable.Contains(o.Id)
            && o.OriginReplicaId == null);
        if (enabledAt is null)
            return await candidates.ExecuteUpdateAsync(u => u.SetProperty(o => o.OriginReplicaId, (Guid?)replica), ct);

        // İlk okumada normal görünen satış da kilit alınana kadar iptal edilebilir.
        var customers = await candidates.AsNoTracking().Select(o => o.CustomerId).Distinct().ToListAsync(ct);
        await StockCancellationPolicy.LockCustomersAsync(db, licenseId, customers, Array.Empty<Guid>(), ct);
        var selection = await candidates.AsNoTracking().ToListAsync(ct);
        if (selection.Any(o => !customers.Contains(o.CustomerId))) throw new DbUpdateConcurrencyException();
        var resolving = selection
            .Where(o => o.ShipmentId == null && o.CancelledAt != null
                && o.StockCancellation == StockCancellation.AwaitingLink)
            .Select(o => (Order: o, Decision: StockCancellationPolicy.Decide(
                o, wasCancelled: true, linkKnown: true, status: null)))
            .Where(x => x.Decision != x.Order.StockCancellation)
            .ToList();

        // Defter farkı: ürün kilitleri ve geçmiş hareketler tek hazırlıkta, katalog doğrulaması aynı partiyle; kargo
        // kararı kilitleri (özel) yapı kilitlerinden sonra. Hepsi hiçbir yazımdan önce.
        StockLedgerWriter? ledger = null;
        StockLedgerWriter.Batch? batch = null;
        if (resolving.Count > 0)
        {
            ledger = new StockLedgerWriter(db, NullLogger<StockLedgerWriter>.Instance);
            batch = await ledger.PrepareAsync(licenseId,
                resolving.Select(x => x.Order.Id), resolving.Select(x => x.Order.ProductId), ct);
            await StockCancellationPolicy.LockAwaitingProductsAsync(
                db, licenseId, resolving.Select(x => x.Order.ProductId).OfType<Guid>(), ct);
        }

        var updated = 0;
        foreach (var group in selection.Where(o => o.StockCancellation != StockCancellation.AwaitingLink)
                     .GroupBy(o => o.SyncVersion))
        {
            var ids = group.Select(o => o.Id).ToList();
            var version = group.Key;
            updated += await db.Orders.Where(o => o.LicenseId == licenseId && ids.Contains(o.Id)
                    && o.OriginReplicaId == null && o.SyncVersion == version
                    && o.StockCancellation != StockCancellation.AwaitingLink)
                .ExecuteUpdateAsync(u => u.SetProperty(o => o.OriginReplicaId, (Guid?)replica), ct);
        }
        if (resolving.Count == 0) return updated;

        var now = DateTimeOffset.UtcNow;
        var inputs = new List<LedgerOrderInput>(resolving.Count);
        foreach (var (order, decision) in resolving)
        {
            // Okunan sürüm, boş kaynak, boş bağ ve bekleyen karar hâlâ geçerliyse yazılır.
            var version = order.SyncVersion;
            var written = await db.Orders
                .Where(o => o.LicenseId == licenseId && o.Id == order.Id && o.SyncVersion == version
                    && o.OriginReplicaId == null && o.ShipmentId == null && o.CancelledAt != null
                    && o.StockCancellation == StockCancellation.AwaitingLink)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(o => o.OriginReplicaId, (Guid?)replica)
                    .SetProperty(o => o.StockCancellation, decision)
                    .SetProperty(o => o.SyncVersion, version + 1)
                    .SetProperty(o => o.UpdatedAt, now), ct);
            updated += written;
            if (written == 0) continue;
            order.OriginReplicaId = replica;
            order.StockCancellation = decision;
            inputs.Add(new LedgerOrderInput(
                new LedgerOrderState(order.Id, order.ProductId, order.ProductVariantId, order.IsShippingFee,
                    IsCancelled: true, order.IsTentativeBackup, decision, order.ReturnedAs),
                order.AddedAt, order.CancelledAt));
        }

        if (inputs.Count > 0)
        {
            await ledger!.ApplyAsync(batch!, inputs, DateTimeOffset.UtcNow, ct);
            await db.SaveChangesAsync(ct);
        }
        return updated;
    }

    /// <summary><c>adopt-orders</c>: <c>--license</c>, <c>--orders</c> ve <c>--replica</c> zorunlu; <c>--apply</c>
    /// isteğe bağlı. Sipariş listesi için bkz. sınıf dokümanı.</summary>
    private static bool TryParseAdoptOrders(string[] args, int start, [NotNullWhen(true)] out SalesSyncArgs? parsed)
    {
        parsed = null;
        if (!TryReadOptions(args, start, ["--license", "--orders", "--replica"], ["--apply"], out var values,
                out var flags)
            || !TryGuidOption(values, "--license", out var license)
            || !TryGuidOption(values, "--replica", out var replica)
            || !values.TryGetValue("--orders", out var list))
            return false;

        var orders = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var item in list.Split(','))
        {
            if (!Guid.TryParse(item, out var id)) return false;
            if (seen.Add(id)) orders.Add(id);
        }
        if (orders.Count > MaxAdoptOrders) return false;

        parsed = new AdoptOrdersArgs(license, orders, replica, flags.Contains("--apply"));
        return true;
    }
}
