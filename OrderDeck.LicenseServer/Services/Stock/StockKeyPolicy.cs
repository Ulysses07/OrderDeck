using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>
/// Eksensiz üründe eski otomatik varyant ile ürün geneli aynı stoğu temsil eder.
/// Yalnız hesap anahtarını birleştirir, defterdeki ve siparişteki bağı korur.
/// </summary>
public sealed record StockKeyPolicy(Guid ProductId, bool Axisless)
{
    // Tek aktif varyantı olan bir ürün de eksenli olabilir.
    internal static IQueryable<StockKeyPolicy> ForProducts(IQueryable<Product> products)
        => products.Select(p => new StockKeyPolicy(
            p.Id, p.Axis1Name == null && p.Axis2Name == null));

    public static StockKey CanonicalKey(Guid productId, Guid? variantId, bool axisless)
        => new(productId, axisless ? null : variantId);

    public StockKey KeyFor(Guid? variantId) => CanonicalKey(ProductId, variantId, Axisless);

    public static IReadOnlyList<StockBalance> Fold(
        IReadOnlyList<StockBalance> rows, IReadOnlySet<Guid> axislessProductIds)
    {
        if (axislessProductIds.Count == 0) return rows;

        return rows
            .GroupBy(b => CanonicalKey(b.ProductId, b.ProductVariantId, axislessProductIds.Contains(b.ProductId)))
            .Select(g => new StockBalance(g.Key.ProductId, g.Key.ProductVariantId, g.Sum(b => b.Quantity)))
            .ToList();
    }
}
