using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage.Repositories;

namespace OrderDeck.Core.Catalog;

/// <summary>
/// Tek ürünün gösterilecek bakiyeleri: <c>sunucu bakiyesi − yerel bekleyen</c>.
///
/// <para>Neden ayrı bir tür ve düz sözlük değil: anahtarın null olabilmesi
/// (varyantsız satış) <c>Dictionary&lt;string?, int&gt;</c> ile ifade
/// edilemiyor — .NET sözlüğü null anahtar kabul etmez.</para>
/// </summary>
public sealed class ProductStockSnapshot
{
    private readonly IReadOnlyDictionary<string, int> _byVariant;

    internal string ProductId { get; }
    internal IReadOnlyList<CatalogStockBalance> Replica { get; }

    internal ProductStockSnapshot(string productId, IReadOnlyList<CatalogStockBalance> replica,
        IReadOnlyDictionary<string, int> byVariant, int productLevel)
    {
        ProductId = productId;
        Replica = replica;
        _byVariant = byVariant;
        ProductLevel = productLevel;
    }

    /// <summary>Varyanta bağlanmamış (ürün düzeyindeki) bakiye.</summary>
    public int ProductLevel { get; }

    /// <summary>Bekleyen satışlar düşüldükten sonra ürün geneli ve tüm varyantların toplamı.</summary>
    public int Total => ProductLevel + _byVariant.Values.Sum();

    /// <summary>
    /// Varyantın bakiyesi. Bilinmeyen varyant <b>0</b> döner, istisna değil:
    /// sunucu sıfır bakiyeli anahtar için hiç satır göndermiyor, "yok" ile
    /// "sıfır" bu modelde aynı şey.
    /// </summary>
    public int For(string? variantId)
        => variantId is null
            ? ProductLevel
            : _byVariant.TryGetValue(variantId, out var q) ? q : 0;
}

/// <summary>
/// Ürün kartının bakiye kaynağı. Replikadan iletim onayını veya uygun
/// stok turunu bekleyen etiketleri düşer.
///
/// <para>Normal okumada her iki kaynak da her çağrıda, tek görüntüden yeniden okunur.
/// Bekleme yalnız uygun turun son sayfasında, o sayfanın bakiyeleriyle aynı işlemde
/// kapanır (S23).</para>
/// </summary>
public sealed class StockBalanceProvider
{
    private readonly StockBalanceRepository _balances;
    private readonly LabelRepository _labels;

    public StockBalanceProvider(StockBalanceRepository balances, LabelRepository labels)
    {
        _balances = balances;
        _labels = labels;
    }

    /// <summary>
    /// Yerel düşüm veya stok replikası değiştiğinde işlem tamamlandıktan sonra
    /// tetiklenir. Arka plandan gelen olaylarda aboneler dispatcher'a geçer.
    /// </summary>
    public event EventHandler? BalancesChanged;

    public void RaiseBalancesChanged() => BalancesChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Her anahtar için son mutlak replika − bekleyen etiketler, ikisi aynı SQLite
    /// okumasından (S23). Sıfır ve eksi de sayıdır.</summary>
    public ProductStockSnapshot ForProduct(string productId)
    {
        var (replica, pending) = _balances.ReadCard(productId);
        return Build(productId, replica, pending);
    }

    /// <summary>Replika okunamadığında açık kartın son ham bakiyesine güncel düşümleri uygular.
    /// Kart bu sayıyı uyarıyla gösterir. Önceki net sayıdan tekrar düşülmez.</summary>
    public ProductStockSnapshot RefreshPending(ProductStockSnapshot previous) =>
        Build(previous.ProductId, previous.Replica, _labels.GetPendingStockDeltas(previous.ProductId));

    private static ProductStockSnapshot Build(
        string productId, IReadOnlyList<CatalogStockBalance> server, IReadOnlyList<PendingStockDelta> pending)
    {
        var byVariant = new Dictionary<string, int>(StringComparer.Ordinal);
        var productLevel = 0;

        foreach (var b in server)
        {
            if (b.ProductVariantId is null) productLevel += b.Quantity;
            else byVariant[b.ProductVariantId] = b.Quantity;
        }

        foreach (var p in pending)
        {
            if (p.ProductVariantId is null) productLevel -= p.PendingCount;
            else byVariant[p.ProductVariantId] =
                (byVariant.TryGetValue(p.ProductVariantId, out var q) ? q : 0) - p.PendingCount;
        }

        return new ProductStockSnapshot(productId, server, byVariant, productLevel);
    }
}
