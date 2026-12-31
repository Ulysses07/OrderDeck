namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Ürün fotoğrafının tür ve boyut kuralı, bugünkü başlık ve metinleriyle (§6.1.10,
/// §6.1.12). Galeri uçları ve kart doğmadan yükleme adresi aynı kuralı çağırır; metinler
/// kurulu panellerde görünüyor, değişmez.
/// </summary>
public static class ProductPhotoRules
{
    public const long MaxSizeBytes = 5 * 1024 * 1024;
    public const string UnsupportedTypeTitle = "unsupported-media-type", UnsupportedTypeDetail = "Yalnız JPEG, PNG ve WebP kabul ediliyor.";
    public const string TooLargeTitle = "file-too-large", TooLargeDetail = "Fotoğraf en çok 5 MB olabilir.";

    private static readonly string[] AllowedContentTypes =
        ["image/jpeg", "image/png", "image/webp"];

    /// <summary>Kırpılıp küçültülmüş tür izin listesinde mi: image/jpeg, image/png, image/webp.</summary>
    public static bool IsAllowedType(string? contentType)
        => contentType is not null
           && AllowedContentTypes.Contains(contentType.Trim().ToLowerInvariant());

    /// <summary>0 &lt; boyut ≤ <see cref="MaxSizeBytes"/>.</summary>
    public static bool IsAllowedSize(long sizeBytes)
        => sizeBytes > 0 && sizeBytes <= MaxSizeBytes;
}
