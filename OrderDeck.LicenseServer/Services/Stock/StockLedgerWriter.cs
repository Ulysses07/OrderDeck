using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>
/// Yazıcıya giren tek sipariş: mutabakat durumu + iş zamanları.
///
/// İki zaman taşınır çünkü hareketin <c>OccurredAt</c>'i deltanın işaretine
/// bağlıdır: düşüm satış anında, telafi iptal anında olmuştur. Tek zaman
/// taşısaydık 1 Ağustos'ta satılıp 5 Ağustos'ta iptal edilen siparişin telafisi
/// 1 Ağustos'a yazılır ve aradaki her geçmişe dönük rapor yanlış çıkardı.
/// </summary>
/// <param name="State">Siparişin mutabakata giren güncel hâli.</param>
/// <param name="SoldAt">Satış anı — siparişin <c>AddedAt</c>'i.</param>
/// <param name="CancelledAt">
/// İptal anı; sipariş iptal değilse null. Null olduğu hâlde pozitif delta
/// üretilebilir (varyant yeniden bağlama) — o durumda olay <b>şimdi</b> olur.
/// </param>
/// <param name="ReturnedAt">
/// Fiziksel dönüşü kaydeden paketin anı (iade planı 2026-12-16 G12). Yeni dönüşte paket yazımı doldurur; dönüş
/// (<see cref="StockMovementReason.Return"/>) ve fire (<see cref="StockMovementReason.Waste"/>) hareketlerinin
/// <c>OccurredAt</c>'i budur. Boşsa (senkron yolları) olay <b>şimdi</b> olur.
/// </param>
/// <param name="OperatorId">
/// Paketi kaydeden eleman; dönüş ve fire hareketlerinin <c>CreatedByOperatorId</c>'si. Sahipte ve senkronda boş.
/// </param>
public sealed record LedgerOrderInput(
    LedgerOrderState State,
    DateTimeOffset SoldAt,
    DateTimeOffset? CancelledAt,
    DateTimeOffset? ReturnedAt = null,
    Guid? OperatorId = null);

/// <summary>
/// Yazıcının bu çağrıda bir siparişe eklediği tek hareket: miktar ve gerekçe. Önceki hareketler girmez; hasarlı
/// dönüşün 0 firesi de girer. İade paketinin stok özeti (G28) bundan hesaplanır.
/// </summary>
public sealed record LedgerWrite(Guid OrderId, int Quantity, StockMovementReason Reason);

/// <summary>
/// <see cref="StockLedgerReconciler"/>'ı veritabanına bağlar: mevcut hareketleri
/// okur, katalog kimliklerini doğrular, farkları hareket satırlarına çevirir.
///
/// <b>SaveChanges ÇAĞIRMAZ.</b> Çağıran (sipariş senkron ucu) siparişleri ve
/// hareketleri tek <c>SaveChanges</c>'te yazar — böylece "sipariş kaydedildi ama
/// hareket kaydedilmedi" diye bir ara durum oluşmaz.
/// </summary>
public sealed class StockLedgerWriter
{
    private readonly LicenseDbContext _db;
    private readonly ILogger<StockLedgerWriter> _log;

    public StockLedgerWriter(LicenseDbContext db, ILogger<StockLedgerWriter> log)
    {
        _db = db;
        _log = log;
    }

    public async Task<IReadOnlyList<LedgerWrite>> ApplyAsync(
        Guid licenseId,
        IReadOnlyList<LedgerOrderInput> orders,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (orders.Count == 0) return [];

        var batch = await PrepareAsync(licenseId, orders.Select(o => o.State.OrderId),
            orders.Select(o => o.State.ProductId), ct);
        return await ApplyAsync(batch, orders, now, ct);
    }

    internal sealed record ExistingRow(Guid OrderId, Guid ProductId, Guid? ProductVariantId, int Quantity,
        StockMovementReason Reason);
    internal sealed record Batch(Guid LicenseId, IReadOnlyList<ExistingRow> ExistingRows);

    // Asıllar çözüldü, henüz katalog okunmadı. Geçmiş bağları da aynı kilit sırasına kat.
    internal async Task<Batch> PrepareAsync(Guid licenseId, IEnumerable<Guid> ids,
        IEnumerable<Guid?> productIds, CancellationToken ct)
    {
        var orderIds = ids.Distinct().ToList();

        // Önceki ürün bağı da gerekebilir. Mutabakatın iki tarafı aynı ürünün
        // eksenlerini kullanmalı, yoksa tekrarda yapay bir iade ve satış çıkar.
        List<ExistingRow> existingRows = orderIds.Count == 0 ? [] : await _db.StockMovements
            .Where(m => m.LicenseId == licenseId
                        && m.OrderId != null
                        && orderIds.Contains(m.OrderId!.Value))
            .Select(m => new ExistingRow(m.OrderId!.Value, m.ProductId, m.ProductVariantId, m.Quantity, m.Reason))
            .ToListAsync(ct);

        await new ProductStructureLock(_db).AcquireForSalesAsync(licenseId,
            productIds.OfType<Guid>().Concat(existingRows.Select(r => r.ProductId)), ct);
        return new Batch(licenseId, existingRows);
    }

    /// <returns>Yalnız bu çağrının eklediği hareketler (bkz. <see cref="LedgerWrite"/>).</returns>
    internal async Task<IReadOnlyList<LedgerWrite>> ApplyAsync(Batch batch, IReadOnlyList<LedgerOrderInput> orders,
        DateTimeOffset now, CancellationToken ct)
    {
        if (orders.Count == 0) return [];
        var (licenseId, existingRows) = batch;

        // Katalog kimliklerini doğrula. StockMovement GERÇEK FK taşıyor; var
        // olmayan bir id yazmaya kalkarsak tüm paket 500 olur.
        var productIds = orders
            .Select(o => o.State.ProductId).Where(id => id.HasValue).Select(id => id!.Value)
            .Concat(existingRows.Select(r => r.ProductId))
            .Distinct().ToList();
        var knownProducts = productIds.Count == 0
            ? new Dictionary<Guid, StockKeyPolicy>()
            : await StockKeyPolicy.ForProducts(_db.Products
                    .Where(p => p.LicenseId == licenseId && productIds.Contains(p.Id)))
                .ToDictionaryAsync(p => p.ProductId, ct);

        var variantIds = orders
            .Select(o => o.State.ProductVariantId).Where(id => id.HasValue).Select(id => id!.Value)
            .Distinct().ToList();
        var knownVariants = variantIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await _db.ProductVariants
                .Where(v => v.LicenseId == licenseId && variantIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.ProductId, ct);

        var existingByOrder = existingRows
            .GroupBy(r => r.OrderId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyDictionary<StockKey, int>)g
                    .GroupBy(r => StockKeyPolicy.CanonicalKey(r.ProductId, r.ProductVariantId,
                        knownProducts.GetValueOrDefault(r.ProductId)?.Axisless == true))
                    .ToDictionary(x => x.Key, x => x.Sum(r => r.Quantity)));

        // Hasarlı dönüşün firesi miktara bakılmadan tanınır: 0 fire de dönüşü kaydetmiştir ve
        // toplamda görünmez. Okuma lisans ve sipariş süzgeçli; başka lisansın firesi girmez.
        var wasted = existingRows
            .Where(r => r.Reason == StockMovementReason.Waste)
            .Select(r => r.OrderId)
            .ToHashSet();

        var written = new List<LedgerWrite>();

        // Sipariş bazında TEKİLLEŞTİR. existingByOrder veritabanından bir kez
        // okunur ve döngü içinde tazelenmez (SaveChanges'i çağıran biz değiliz),
        // yani aynı id ikinci turda yine eski toplamı görüp AYNI farkı bir daha
        // yazardı: zaten −1 duran sipariş pakette iki kez iptal gelirse bakiye 0
        // yerine +1 olurdu. Uç dışa açık bir HTTP API; invaryantın sahibi yazıcı.
        // Son giriş kazanır: payload sırası istemcinin niyet sırasıdır.
        foreach (var input in orders.GroupBy(o => o.State.OrderId).Select(g => g.Last()))
        {
            // Fire bilgisi çağırandan değil geçmişten gelir.
            var state = Sanitize(input.State with { HasWaste = wasted.Contains(input.State.OrderId) },
                licenseId, knownProducts, knownVariants);

            var existing = existingByOrder.TryGetValue(state.OrderId, out var e)
                ? e
                : new Dictionary<StockKey, int>();

            foreach (var delta in StockLedgerReconciler.Reconcile(state, existing))
            {
                // Mutabakatın açık gerekçesi (Return, Waste) önce gelir. Yoksa işaret
                // belirler: eksiye giden düşüm satıştır, artıya dönen iptal telafisidir.
                var reason = delta.Reason ?? (delta.QuantityDelta < 0
                    ? StockMovementReason.Sale
                    : StockMovementReason.CancelReturn);
                // Dönüş ve fire paketin anında olmuştur ve paketi kaydedenindir.
                var returned = reason is StockMovementReason.Return or StockMovementReason.Waste;
                _db.StockMovements.Add(new StockMovement
                {
                    Id = Guid.NewGuid(),
                    LicenseId = licenseId,
                    ProductId = delta.Key.ProductId,
                    ProductVariantId = delta.Key.ProductVariantId,
                    Quantity = delta.QuantityDelta,
                    Reason = reason,
                    OrderId = state.OrderId,
                    // İş zamanı da işarete bağlı: düşüm satış anında olmuştur.
                    // Telafi ise iptal anında — iptal yoksa (varyant yeniden
                    // bağlama: A'dan B'ye taşınan sipariş A için +1 üretir) olay
                    // tam da şimdi oluyor, o yüzden now'a düşülür. Dönüş ve fire
                    // paket anındadır; kayıt anı (CreatedAt) her zaman bu yazımdır.
                    OccurredAt = returned
                        ? input.ReturnedAt ?? now
                        : delta.QuantityDelta < 0
                            ? input.SoldAt
                            : input.CancelledAt ?? now,
                    CreatedAt = now,
                    CreatedByOperatorId = returned ? input.OperatorId : null,
                });
                written.Add(new LedgerWrite(state.OrderId, delta.QuantityDelta, reason));
            }
        }

        return written;
    }

    /// <summary>
    /// Katalogda bulunmayan kimlikleri eler. Bilinmeyen ürün → hiç hareket
    /// (satış yine geçerli, kart "tanımlı değil" der). Bilinmeyen ya da başka
    /// ürüne ait varyant → ürün seviyesine düşülür; spec zaten ürün seviyesi
    /// düşümü meşru sayıyor, burada varyant tahmin etmektense atfetmemeyi
    /// seçiyoruz.
    /// </summary>
    private LedgerOrderState Sanitize(
        LedgerOrderState state,
        Guid licenseId,
        Dictionary<Guid, StockKeyPolicy> knownProducts,
        Dictionary<Guid, Guid> knownVariants)
    {
        if (state.ProductId is null) return state;

        if (!knownProducts.TryGetValue(state.ProductId.Value, out var product))
        {
            _log.LogWarning(
                "Stok hareketi atlandı: bilinmeyen ürün {ProductId} (license={LicenseId}, order={OrderId})",
                state.ProductId, licenseId, state.OrderId);
            return state with { ProductId = null, ProductVariantId = null };
        }

        if (state.ProductVariantId is null) return state;

        if (!knownVariants.TryGetValue(state.ProductVariantId.Value, out var owner)
            || owner != state.ProductId.Value)
        {
            _log.LogWarning(
                "Varyant çözülemedi, ürün seviyesine düşülüyor: {VariantId} (license={LicenseId}, order={OrderId})",
                state.ProductVariantId, licenseId, state.OrderId);
            return state with { ProductVariantId = null };
        }

        // Yalnız mutabakat girdisi değişir. Siparişin katalog bağı korunur.
        return state with { ProductVariantId = product.KeyFor(state.ProductVariantId).ProductVariantId };
    }
}
