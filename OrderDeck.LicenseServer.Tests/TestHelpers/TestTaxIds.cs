namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Testler için rastgele vergi/kimlik numarası, telefon ve ad yerine harf
/// dizisi üretir. Repo public: kimlik şekilli sabit değer test koduna yazılmaz
/// (<see cref="TestPhone"/> ile aynı gerekçe).
/// </summary>
internal static class TestTaxIds
{
    /// <summary>10 haneli, kontrol basamağı tutan rastgele VKN. Kontrol basamağı
    /// üretim kodundan bağımsız, ağırlık tablosuyla hesaplanır.</summary>
    public static string NewVkn()
    {
        int[] weights = [512, 256, 128, 64, 32, 16, 8, 4, 2];
        var nine = TestPhone.Digits(9);
        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            var t = (nine[i] - '0' + 9 - i) % 10;
            var v = t * weights[i] % 9;
            if (t != 0 && v == 0) v = 9;
            sum += v;
        }
        return nine + (char)('0' + (10 - sum % 10) % 10);
    }

    public static string NewTckn() => TestTckn.NewValid();

    public static string NewMersis() => TestPhone.Digits(16);

    /// <summary>10 haneli ulusal cep numarası ("5" ile başlar).</summary>
    public static string NewMobileNational() => TestPhone.NewNational();

    /// <summary>Ad yerine kullanılacak, yalnız a–z harflerinden rastgele dizi.</summary>
    public static string NewLetters(int n)
        => string.Concat(Enumerable.Range(0, n).Select(_ => (char)('a' + Random.Shared.Next(26))));
}
