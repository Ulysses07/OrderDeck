using OrderDeck.LicenseServer.Domain;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Ürün barkodu satırlarının bellek içi kuralları: hangi satır canlı, hangi hedef
/// eksik, yeni satır nasıl kurulur, bir satıcı değerinin numarası hangisi.
///
/// <para><b>Neden tek yer:</b> panel DTO'su, masaüstü çekmesi, arama ve iade aynı
/// "canlı satır" süzgecini kullanır. Süzgeç bir yüzeye kopyalansaydı kural
/// değiştiği gün yüzeyler ayrışırdı: panelde görünen numara masaüstünde "katalogda
/// yok" derdi.</para>
///
/// <para><b>Neden bellekte:</b> hedef anahtarının iki sütunu (<c>SellerAxisName</c>,
/// <c>SellerAxisValueNorm</c>) BIN2 ve SQL'de hiçbir sütunla karşılaştırılmaz;
/// karşılaştırma burada, ordinal yapılır. Ad eşitliği C# <c>==</c> (ordinal):
/// "Renk" ile "renk" farklı eksen adıdır, sunucunun eksen kimliği kuralıyla
/// aynı.</para>
/// </summary>
public static class ProductBarcodeRules
{
    /// <summary>
    /// Ürünün satıcı ekseninin ham adı; satıcı ekseni yoksa <c>""</c>. Satıcı ekseni
    /// <see cref="Product.SellerAxisOf"/>'un tanımıyla ölçülür.
    /// </summary>
    public static string SellerAxisNameOf(string? axis1Name, AxisRole? axis1Role, string? axis2Name, AxisRole? axis2Role) =>
        Product.SellerAxisOf(axis1Name, axis1Role, axis2Name, axis2Role) switch
        {
            1 => axis1Name!,
            2 => axis2Name!,
            _ => string.Empty,
        };

    /// <summary>Ürünün satıcı ekseninin ham adı; satıcı ekseni yoksa <c>""</c>.</summary>
    public static string SellerAxisNameOf(Product product) =>
        SellerAxisNameOf(product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role);

    /// <summary>
    /// Canlı satırlar. Satıcı ekseni yoksa <c>SellerAxisName</c>'i <c>""</c> olan satır.
    /// Satıcı ekseni varsa adı ürünün bugünkü satıcı ekseni adına ordinal eşit olan ve
    /// normu bir varyantın (etkin ya da pasif) satıcı değerinin normuna eşit olan
    /// satırlar. Uyuyan (başka eksen adı) ve yetim (değeri hiçbir varyantta yok)
    /// satırlar düşer. Sıra <c>SellerAxisValueNorm</c>'a göre ordinal, <c>""</c> önce.
    /// </summary>
    public static IReadOnlyList<ProductTargetBarcode> Live(
        string? axis1Name, AxisRole? axis1Role, string? axis2Name, AxisRole? axis2Role,
        IEnumerable<(string? Axis1Value, string? Axis2Value)> variants, IEnumerable<ProductTargetBarcode> rows)
    {
        var sellerAxis = Product.SellerAxisOf(axis1Name, axis1Role, axis2Name, axis2Role);
        IEnumerable<ProductTargetBarcode> live;
        if (sellerAxis == 0)
        {
            live = rows.Where(r => r.SellerAxisName.Length == 0);
        }
        else
        {
            var name = SellerAxisNameOf(axis1Name, axis1Role, axis2Name, axis2Role);
            var values = variants
                .Select(v => SearchNormalizer.Normalize(sellerAxis == 1 ? v.Axis1Value : v.Axis2Value))
                .ToHashSet(StringComparer.Ordinal);
            live = rows.Where(r => r.SellerAxisName == name && values.Contains(r.SellerAxisValueNorm));
        }

        return live.OrderBy(r => r.SellerAxisValueNorm, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Canlı satırlar (kural yukarıdaki aşırı yüklemede), ürünün eksenleri ve
    /// varyantlarıyla. <see cref="Product.Variants"/> yüklü olmalı;
    /// yüklü değilse satıcı eksenli üründe hiçbir satır canlı sayılmaz.
    /// </summary>
    public static IReadOnlyList<ProductTargetBarcode> Live(Product product, IEnumerable<ProductTargetBarcode> rows) =>
        Live(product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role,
            product.Variants.Select(v => (v.Axis1Value, v.Axis2Value)), rows);

    /// <summary>
    /// Canlı listede <paramref name="sellerAxisValue"/>'nun hedefinin numarası:
    /// normu <c>SearchNormalizer.Normalize(sellerAxisValue)</c>'ya eşit ilk satır;
    /// yoksa <c>null</c>. Satıcı ekseni yoksa <c>null</c> değer <c>""</c> hedefini bulur.
    /// </summary>
    public static string? BarcodeOf(IReadOnlyList<ProductTargetBarcode> live, string? sellerAxisValue)
    {
        var norm = SearchNormalizer.Normalize(sellerAxisValue);
        foreach (var row in live)
        {
            if (row.SellerAxisValueNorm == norm) return row.Barcode;
        }

        return null;
    }

    /// <summary>
    /// Satırı olmayan hedefler. Satıcı ekseni yoksa: <c>""</c> satırı yoksa
    /// <c>[null]</c>, varsa boş. Satıcı ekseni varsa <paramref name="sellerValues"/>
    /// sırasıyla: boş normlar atlanır, aynı norm ilk yazımıyla bir kez gelir, ürünün
    /// bugünkü satıcı ekseni adıyla <c>(ad, norm)</c> satırı olanlar düşer. Başka bir
    /// eksen adı altındaki uyuyan satır hedefi karşılamaz. Dönen değer ham yazımdır.
    /// </summary>
    public static IReadOnlyList<string?> MissingTargets(
        Product product, IEnumerable<string?> sellerValues, IEnumerable<ProductTargetBarcode> rows)
    {
        if (product.SellerAxis == 0)
        {
            if (rows.Any(r => r.SellerAxisName.Length == 0)) return [];
            return [null];
        }

        var name = SellerAxisNameOf(product);
        var existing = rows
            .Where(r => r.SellerAxisName == name)
            .Select(r => r.SellerAxisValueNorm)
            .ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var missing = new List<string?>();
        foreach (var value in sellerValues)
        {
            var norm = SearchNormalizer.Normalize(value);
            if (norm.Length == 0 || !seen.Add(norm) || existing.Contains(norm)) continue;
            missing.Add(value);
        }

        return missing;
    }

    /// <summary>
    /// Yeni hedef satırı. Lisans ve ürün karttan, ad ürünün bugünkü satıcı ekseni adı
    /// (<see cref="SellerAxisNameOf(Product)"/>), değer ham; satıcı ekseni yoksa değer
    /// <c>null</c>. <c>SellerAxisValueNorm</c> burada YAZILMAZ: türetilmiş sütun,
    /// <c>LicenseDbContext.SyncDerivedColumns</c> kayıtta dolduruyor.
    /// </summary>
    public static ProductTargetBarcode NewRow(Product product, string? sellerAxisValue, string barcode, DateTimeOffset now) =>
        new()
        {
            LicenseId = product.LicenseId,
            ProductId = product.Id,
            SellerAxisName = SellerAxisNameOf(product),
            SellerAxisValue = product.SellerAxis == 0 ? null : sellerAxisValue,
            Barcode = barcode,
            CreatedAt = now,
        };
}
