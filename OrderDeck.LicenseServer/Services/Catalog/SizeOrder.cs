using System.Globalization;
using System.Text.RegularExpressions;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Beden sırasının <b>tek</b> kuralı: küçükten büyüğe. Bir kartın bedenleri her ekranda aynı sırada durmalı; kural tek
/// yerde yazılı ki bir ekranda değişip öbüründe eskimesin.
/// <list type="number">
/// <item>Harf bedenleri merdivenle: XXXS, XXS, XS, S, M, L, XL, XXL, XXXL, 4XL, 5XL, 6XL. Eşdeğer yazımlar (2XS = XXS,
/// 2XL = XXL, 3XL = XXXL …) aynı basamakta. Türkçe sözlü bedenler aynı sınıfta, kendi merdiveniyle ve harflerden sonra:
/// Küçük, Orta, Büyük.</item>
/// <item>Sayılar değerine göre: 4, 6, 10, 12; ondalık (38,5) değerine, aralık (36-38 ya da 36/38) ilk sayısına göre.</item>
/// <item>Geri kalan her şey (Standart, Tek Ebat, renk adları; <c>null</c> ve boş değer de) yalnız normalize yazıyla.</item>
/// </list>
/// Önce sınıf (harf, sayı, diğer), sonra sınıf içi basamak ya da değer; eşitlikte normalize yazının ordinal sırası.
///
/// Normalize yazı <see cref="SearchNormalizer.Normalize"/>: <c>Axis1ValueNorm</c>/<c>Axis2ValueNorm</c> kolonlarını
/// dolduran fonksiyonun ta kendisi, yani "Kırmızı" ile "kirmizi" aynı yere düşer. Kültürden bağımsız: büyük harf
/// invariant, sayı <see cref="CultureInfo.InvariantCulture"/> ile okunur, yazı ordinal karşılaştırılır; sunucunun kültürü
/// tr-TR olsa da sıra değişmez. Yalnız bellekte (LINQ-to-Objects) kullanılır: SQL'e çevrilseydi sıra veritabanının
/// collation'ına bağlanırdı.
/// </summary>
public static partial class SizeOrder
{
    private const int LetterClass = 0;
    private const int NumberClass = 1;
    private const int OtherClass = 2;

    // Anahtar normalize yazının boşluksuz hâli: "3 XL" de 3XL'dir. Türkçe sözlü bedenler 20'den başlar; karışık kartta
    // harf merdiveninin arasına girmez, ondan sonra gelir.
    private static readonly Dictionary<string, int> LetterSteps = new(StringComparer.Ordinal)
    {
        ["XXXS"] = 0, ["3XS"] = 0,
        ["XXS"] = 1, ["2XS"] = 1,
        ["XS"] = 2,
        ["S"] = 3,
        ["M"] = 4,
        ["L"] = 5,
        ["XL"] = 6,
        ["XXL"] = 7, ["2XL"] = 7,
        ["XXXL"] = 8, ["3XL"] = 8,
        ["XXXXL"] = 9, ["4XL"] = 9,
        ["XXXXXL"] = 10, ["5XL"] = 10,
        ["XXXXXXL"] = 11, ["6XL"] = 11,
        ["KUCUK"] = 20,
        ["ORTA"] = 21,
        ["BUYUK"] = 22,
    };

    /// <summary>Tek eksen değerinin sırası (bkz. sınıf dokümanı).</summary>
    public static IComparer<string?> Values { get; } = Comparer<string?>.Create(Compare);

    /// <summary>
    /// 1. eksen, sonra 2. eksen (ikisi de <see cref="Values"/>), sonra kimlik: toplam sıra. Normalize yazıları aynı iki
    /// satır da her okumada aynı sırada gelir.
    /// </summary>
    public static IOrderedEnumerable<T> Sort<T>(
        IEnumerable<T> source, Func<T, string?> axis1, Func<T, string?> axis2, Func<T, Guid> id)
        => source.OrderBy(axis1, Values).ThenBy(axis2, Values).ThenBy(id);

    // Sayı ya da aralık; normalize yazının kendisinde aranır, aralık ayırıcısının çevresinde boşluk olabilir
    // ("36 - 38"). Sıra ilk sayının değeri.
    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?)(?:\s*[-/]\s*\d+(?:[.,]\d+)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberOrRange();

    private static int Compare(string? x, string? y)
    {
        var a = KeyOf(x);
        var b = KeyOf(y);
        var result = a.Class.CompareTo(b.Class);
        if (result == 0) result = a.Rank.CompareTo(b.Rank);
        return result != 0 ? result : string.CompareOrdinal(a.Normalized, b.Normalized);
    }

    private static (int Class, decimal Rank, string Normalized) KeyOf(string? value)
    {
        var n = SearchNormalizer.Normalize(value);
        if (LetterSteps.TryGetValue(n.Replace(" ", string.Empty), out var step))
            return (LetterClass, step, n);

        // decimal'e sığmayan sayı (ya da ASCII olmayan rakam) okunamaz: "diğer" sınıfında kalır.
        var match = NumberOrRange().Match(n);
        if (match.Success
            && decimal.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number))
            return (NumberClass, number, n);

        return (OtherClass, 0m, n);
    }
}
