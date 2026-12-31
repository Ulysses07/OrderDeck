namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Yeni kartın numaraları, istek başına tek ayırmadan (§6.1.8). Barkod işi ürün barkodunu buraya ekler.
/// Eski kayıt ve düzenleme yolu da (<c>PanelProductsController.SaveProductAsync</c>, eksensiz kartın otomatik
/// satırı) bunu çağırır: genişletme o çağrıda bugün olduğu gibi tek numara ayırmalı, eski uçlar bayt bayt aynı kalsın.
/// </summary>
public sealed record NewProductNumbers(IReadOnlyList<string> VariantBarcodes)
{
    /// <summary>
    /// <paramref name="variantCount"/> satırın (bedenler ya da bedensiz kartın tek otomatik
    /// satırı) numaralarını <b>tek</b> <see cref="BarcodeAllocator.AllocateAsync"/> çağrısıyla
    /// ayırır. İkinci bir ayırma aynı istekte kaydedilmemiş numaraları görmez ve sayaç
    /// satırı olmayan lisansta ikinci bir <c>BarcodeCounter</c> izlemeye kalkardı.
    /// Kaydetmez: sayaç, satırlar ve kart çağıranın aynı <c>SaveChanges</c>'inde yazılır.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="variantCount"/> 1'den küçük.</exception>
    public static async Task<NewProductNumbers> AllocateAsync(
        BarcodeAllocator barcodes, Guid licenseId, int variantCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(variantCount, 1);

        var variantBarcodes = await barcodes.AllocateAsync(licenseId, variantCount, ct);
        return new NewProductNumbers(variantBarcodes);
    }
}
