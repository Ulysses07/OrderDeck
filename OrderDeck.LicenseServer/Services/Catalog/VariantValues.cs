using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Beden (eksen) değerinin ortak kuralları: kırpma, normalleştirme ve istek içi tekrar
/// (§6.1.12). Toplu varyant ucundan çıkarıldı; yeni ürün ucu kuralı kopyalamaz, bunları
/// çağırır. Var olan satırlarla çakışma (<c>VariantValuesTakenAsync</c>) burada değil:
/// yeni bir kartta karşılaştırılacak kayıtlı satır yoktur.
/// </summary>
public static class VariantValues
{
    /// <summary>Boş ya da yalnız boşluk → <c>null</c>; yoksa <see cref="string.Trim()"/>.</summary>
    public static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Benzersizlik biçimi. Arama, benzersiz indeks ve canlı eşleştirmeyle ortak
    /// (<see cref="SearchNormalizer"/>): kopyası yazılsaydı tanımlar zamanla ayrışırdı.
    /// </summary>
    public static string Normalize(string? value) => SearchNormalizer.Normalize(value);

    /// <summary>
    /// İstek içindeki ilk tekrar çifti; tekrar yoksa <c>null</c>. Tarama önce küçük
    /// <c>i</c>, sonra küçük <c>j</c>: {A, B, B, A} için (0, 3) döner, (1, 2) değil.
    /// Anahtarlar normalleştirilmiş gelir; karşılaştırma sıralıdır (ordinal).
    /// </summary>
    public static (int First, int Second)? FirstDuplicate(
        IReadOnlyList<(string Axis1Norm, string Axis2Norm)> keys)
    {
        for (var i = 0; i < keys.Count; i++)
        for (var j = i + 1; j < keys.Count; j++)
            if (string.Equals(keys[i].Axis1Norm, keys[j].Axis1Norm, StringComparison.Ordinal)
                && string.Equals(keys[i].Axis2Norm, keys[j].Axis2Norm, StringComparison.Ordinal))
                return (i, j);

        return null;
    }
}
