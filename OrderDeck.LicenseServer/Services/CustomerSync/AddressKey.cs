using System.Globalization;
using System.Text.RegularExpressions;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// İki hesabın adresinin aynı olup olmadığının sunucudaki kuralı (birleşik müşteri spec 2026-12-21 §9.2, A5): masaüstündeki
/// <c>OrderDeck.Core.Customers.AddressKey</c>'in aynası (§9.1). Panel kargo dosyası kartının kırmızı adres satırı
/// (<c>personAddressDiffers</c>) bunu kullanır. Yazım farkı (harf, fazla boşluk) farklı adres sayılmaz; anlam farkı
/// (kısaltma, sıra) ayırt edilmez. İki kopya aynı vakalarla sınanır (<c>AddressKeyTests</c>).
/// </summary>
public static class AddressKey
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    /// <summary>"adres ilçe il" kırpılmış, <c>tr-TR</c> küçük harf, boşlukları teklenmiş; üçü de boşsa null.</summary>
    public static string? Of(string? address, string? district, string? city)
    {
        var joined = Spaces.Replace($"{address} {district} {city}", " ").Trim();
        return joined.Length == 0 ? null : joined.ToLower(Turkish);
    }

    /// <summary>Dolu anahtarlardan en az iki farklı değer varsa true; boş (null) anahtar karşılaştırmaya girmez.</summary>
    public static bool Differ(IEnumerable<string?> keys)
        => keys.Where(k => k is not null).Distinct(StringComparer.Ordinal).Skip(1).Any();
}
