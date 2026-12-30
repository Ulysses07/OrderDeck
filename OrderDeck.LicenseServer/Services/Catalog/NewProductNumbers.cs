namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Kartın numaraları, istek başına tek ayırmadan (§6.1.8): beden numaraları ve istenmişse
/// satıcı ekseni olmayan ürünün <c>''</c> hedefinin ürün barkodu (<see cref="ProductBarcode"/>;
/// istenmediyse <c>null</c>).
/// </summary>
public sealed record NewProductNumbers(IReadOnlyList<string> VariantBarcodes, string? ProductBarcode = null)
{
    // Tek ekran imzası: ürün barkodu yok (ProductBarcode null). Tek ekran ucu ürün barkodunu
    // aynı ayırmada alınca (barkod planı Görev 6) kalkar.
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

    /// <summary>
    /// <paramref name="variantCount"/> beden numarasını ve <paramref name="withProductBarcode"/>
    /// ise <c>''</c> hedefinin ürün barkodunu <b>tek</b> <see cref="BarcodeAllocator.AllocateAsync"/>
    /// çağrısıyla ayırır. Sıra: önce bedenler (istek sırası), ürün barkodu ayırmanın sonunda;
    /// böylece tek istekteki beden numaraları ürün barkodu yokkenki numaralarla aynı kalır.
    /// Kaydetmez: sayaç, satırlar ve kart çağıranın aynı <c>SaveChanges</c>'inde yazılır.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="variantCount"/> negatif ya da ayrılacak numara yok (0 beden, ürün barkodu istenmedi).
    /// </exception>
    public static async Task<NewProductNumbers> AllocateAsync(
        BarcodeAllocator barcodes, Guid licenseId, int variantCount, bool withProductBarcode, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(variantCount);
        var total = variantCount + (withProductBarcode ? 1 : 0);
        if (total == 0)
            throw new ArgumentOutOfRangeException(nameof(variantCount), variantCount,
                "Ayrılacak numara yok: beden sayısı 0 ve ürün barkodu istenmedi.");

        var all = await barcodes.AllocateAsync(licenseId, total, ct);
        return new NewProductNumbers(
            all.Take(variantCount).ToArray(),
            withProductBarcode ? all[variantCount] : null);
    }
}
