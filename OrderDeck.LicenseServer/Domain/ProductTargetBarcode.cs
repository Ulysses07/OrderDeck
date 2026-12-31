namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Bir hedefin ürün barkodu. Hedef = ürün + satıcı ekseni değeri; ürünün satıcı
/// ekseni yoksa ürünün tamamı. Numara beden barkoduyla aynı sayaçtan gelir.
///
/// <para><b>Neden satırlar silinmiyor:</b> numara hiç değişmez ve ikinci kez
/// verilmez. Eksen ya da ad değişse, beden silinse de satır durur; yalnız ürün
/// silme (FK cascade) satırları götürür.</para>
///
/// <para><b>Neden eksen adı anahtarda:</b> satır doğduğu satıcı ekseni adına
/// bağlıdır. Aynı değer yeni bir eksen adı altında yeni numara alır, eski satır
/// uyur. Anahtarın iki metin sütunu BIN2: SQL'in varsayılan harf duyarsız
/// harmanlaması "Renk" ile "renk"i aynı anahtar sayar ve uyuyan satır yeni satırı
/// kalıcı 409'la engellerdi.</para>
/// </summary>
public sealed class ProductTargetBarcode
{
    public const string BarcodeIndex = "IX_ProductTargetBarcodes_LicenseId_Barcode";
    public const string TargetIndex = "IX_ProductTargetBarcodes_ProductId_SellerAxisName_SellerAxisValueNorm";

    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Kiracı ayracı. <b>Bilerek yalnız skaler</b>: <c>License</c> gezinme
    /// özelliği ve ilişkisi YOK. İlişki kurulsaydı SQL Server iki cascade yolu
    /// görürdü (License→Product→TargetBarcode ve License→TargetBarcode) ve göç
    /// "multiple cascade paths" hatasıyla düşerdi. <c>ProductBroadcastCode</c>
    /// aynı kalıpta.
    /// </summary>
    public Guid LicenseId { get; set; }

    public Guid ProductId { get; set; }
    public Product Product { get; set; } = null!;

    /// <summary>
    /// Satır doğarken ürünün satıcı ekseninin adı, ham; satıcı ekseni yoksa
    /// <c>""</c> (NULL değil). Sonradan değişmez.
    /// </summary>
    public string SellerAxisName { get; set; } = string.Empty;

    /// <summary>Varyantlardaki ham yazım; satıcı ekseni yoksa <c>null</c>.</summary>
    public string? SellerAxisValue { get; set; }

    /// <summary>
    /// <c>SearchNormalizer.Normalize(SellerAxisValue)</c>; satıcı ekseni yoksa
    /// <c>""</c>. Türetilmiş, elle YAZILMAZ: <c>LicenseDbContext.SyncDerivedColumns</c>
    /// dolduruyor.
    /// </summary>
    public string SellerAxisValueNorm { get; set; } = string.Empty;

    public string Barcode { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}
