using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace OrderDeck.Core.Customers;

/// <summary>
/// İki hesabın adresinin aynı olup olmadığının tek kuralı (spec 2026-12-21 §9.1, §9.2). Birleştirme onayının adres
/// uyarısı ve kargo ekranlarının kırmızı adres satırı bunu kullanır. Yazım farkı (harf, fazla boşluk) farklı adres
/// sayılmaz; anlam farkı (kısaltma, sıra) ayırt edilmez.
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
