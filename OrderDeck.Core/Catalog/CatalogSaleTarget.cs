using System.Data;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Shared.Text;

namespace OrderDeck.Core.Catalog;

/// <summary>Kartın satış kararı için okuduğu hedef ve o anda geçerli katalog nesilleri.</summary>
public sealed class CatalogSaleTarget
{
    public static CatalogSaleTarget Empty { get; } = new();
    public string RawCode { get; } = "";
    public BroadcastCodeResolution? Resolution { get; }

    /// <summary>
    /// Barkod tanındı ama hedefinin yayın kodu yok: kart açılmaz, "yayın kodu
    /// yok" der (tasarım 2026-12-28-urun-barkodu §5.8). Yalnız iç kurucudan
    /// dolar; çözüm varken, metin hiç tanınmadığında ve pasif beden barkodunda
    /// <c>null</c>.
    /// </summary>
    public UncodedTarget? Uncoded { get; }
    public string? Code => Resolution?.Code ?? (RawCode.Length == 0 ? null : RawCode);
    private readonly IReadOnlyDictionary<string, long> _generations = new Dictionary<string, long>();
    private readonly List<string> _binding = [];
    private readonly string? _optionsKey;

    private CatalogSaleTarget() { }

    internal CatalogSaleTarget(string rawCode, BroadcastCodeResolution? resolution, bool byBarcode, IDbTransaction tx,
        UncodedTarget? uncoded = null)
    {
        RawCode = rawCode;
        Resolution = resolution;
        Uncoded = uncoded;
        _binding.Add("code:" + SearchNormalizer.Normalize(rawCode));
        if (byBarcode) _binding.Add("barcode:" + rawCode);
        if (resolution is not null)
        {
            var scope = CatalogReplicaRepository.SaleScope(resolution.Product.Id, resolution.SellerAxisValue);
            _optionsKey = "options:" + scope;
            _binding.Add("product:" + resolution.Product.Id);
            if (byBarcode) _binding.Add("codes:" + scope);
        }
        var keys = new List<string>(_binding);
        if (resolution is not null)
        {
            if (byBarcode) keys.Add("code:" + SearchNormalizer.Normalize(resolution.Code));
            keys.Add(_optionsKey!);
            keys.AddRange(resolution.Variants.Select(v => "variant:" + v.Id));
        }
        _generations = CatalogReplicaRepository.Generations(tx, keys);
    }

    public bool SameProduct(CatalogSaleTarget now) =>
        string.Equals(Code, now.Code, StringComparison.OrdinalIgnoreCase)
        && Resolution?.Product.Id == now.Resolution?.Product.Id
        && Resolution?.Product.Axis1Role == now.Resolution?.Product.Axis1Role
        && Resolution?.Product.Axis2Role == now.Resolution?.Product.Axis2Role
        && BroadcastCodeResolver.Same(Resolution?.SellerAxisValue, now.Resolution?.SellerAxisValue)
        && Resolution?.ResolveVariantId(null) == now.Resolution?.ResolveVariantId(null);

    // Fiyat yayın koduna aittir. Aynı ürün barkodla da açılsa aynı kodun
    // bağını ve o ürünün satış seçeneklerini karşılaştır.
    public bool SamePriceTarget(CatalogSaleTarget now, bool includeCatalogPrice = true)
    {
        if (!SameProduct(now)) return false;
        if (Code is not null && !SameGeneration(now, "code:" + SearchNormalizer.Normalize(Code))) return false;
        return Resolution is null || (SameGeneration(now, _optionsKey!)
            && (!includeCatalogPrice || SameGeneration(now, "product:" + Resolution.Product.Id)));
    }

    private bool SameGeneration(CatalogSaleTarget now, string key) =>
        _generations.GetValueOrDefault(key) == now._generations.GetValueOrDefault(key);

    public bool Matches(CatalogSaleTarget now, IEnumerable<string> selected, bool allOptions)
    {
        if (!SameProduct(now) || !_binding.All(key => SameGeneration(now, key))) return false;
        if (Resolution is null) return true;
        if (allOptions && !SameGeneration(now, _optionsKey!)) return false;
        if (!Resolution.HasViewerAxis)
            return Resolution.ResolveVariantId(null) is not { } id || SameGeneration(now, "variant:" + id);
        return selected.All(value => Resolution.ResolveVariantId(value) is { } variant
            && variant == now.Resolution!.ResolveVariantId(value) && SameGeneration(now, "variant:" + variant));
    }

    internal AxisMatchResult? Match(string? comment) => comment is not null && Resolution is { HasViewerAxis: true }
        ? AxisValueMatcher.Match(comment, Code, Resolution.ViewerAxisValues)
        : null;
}

/// <summary>Sorunun açıldığı andaki yorum ve çözüm. Seçicide elle işaretlenenler ayrıca doğrulanır.</summary>
public sealed class CatalogSaleApproval(string sessionId, CatalogSaleTarget target, string? comment = null,
    Func<bool>? isPriceCurrent = null, Func<CatalogSaleTarget>? currentInput = null)
{
    public string SessionId { get; } = sessionId;
    public CatalogSaleTarget Target { get; } = target;
    internal CatalogSaleTarget CurrentInput => currentInput?.Invoke() ?? Target;
    public AxisMatchResult? Match { get; } = target.Match(comment);

    public bool Matches(CatalogSaleTarget now, IEnumerable<string> selected, bool allOptions)
    {
        if (isPriceCurrent?.Invoke() == false) return false;
        var current = now.Match(comment);
        // Yalnız kod yazılmışsa seçim tamamen elle yapılır. Aksi halde arada
        // eklenip silinen bir seçenek bile yorumu başka varyanta çevirmiş olabilir.
        if (Match is { NeedsPicker: true } && AxisValueMatcher.CommentTokens(comment, Target.Code).Count > 0)
            allOptions = true;
        return Match?.Kind == current?.Kind
            && (Match is null || Match.Values.SequenceEqual(current!.Values))
            && Target.Matches(now, Match is null ? selected : selected.Concat(Match.Values), allOptions);
    }
}
