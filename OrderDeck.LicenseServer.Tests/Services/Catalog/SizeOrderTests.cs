using System.Globalization;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.Catalog;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

public class SizeOrderTests
{
    private sealed record Satir(string? Bir, string? Iki, Guid Id);
    private static string[] Sirala(params string[] values) => values.Order(SizeOrder.Values).ToArray();

    [Fact] public void HarfMerdiveni_KucuktenBuyuge() =>
        Sirala("XL", "S", "XXS", "M", "3XL", "L", "XS", "XXL", "4XL", "XXXS", "5XL", "6XL")
            .Should().Equal("XXXS", "XXS", "XS", "S", "M", "L", "XL", "XXL", "3XL", "4XL", "5XL", "6XL");

    [Fact] public void EsdegerYazimlar_AyniBasamaktaNormalizeYaziSirasiyla() =>
        Sirala("XXL", "2XL", "XL", "XXXL", "3XL", "2XS", "XXS")
            .Should().Equal("2XS", "XXS", "XL", "2XL", "XXL", "3XL", "XXXL");

    [Fact] public void Sayilar_DegerineAralikIlkSayiyaOndalikDegerine() =>
        Sirala("40", "38,5", "4", "36-38", "10", "38", "6", "12", "36")
            .Should().Equal("4", "6", "10", "12", "36", "36-38", "38", "38,5", "40");

    [Fact] public void TurkceSozluBedenler_HarfMerdivenindenSonra() =>
        Sirala("Büyük", "S", "küçük", "Orta", "XL").Should().Equal("S", "XL", "küçük", "Orta", "Büyük");

    [Fact] public void Siniflar_HarfSonraSayiSonraDiger() =>
        Sirala("Standart", "10", "M", "Tek Ebat", "4", "S").Should().Equal("S", "M", "4", "10", "Standart", "Tek Ebat");

    [Fact] public void Digerleri_NormalizeYaziOrdinal()
    {
        Sirala("Şarap", "Zeytin", "Çivit", "Kırmızı", "Koyu Mavi").Should().Equal("Çivit", "Kırmızı", "Koyu Mavi", "Şarap", "Zeytin");
        Sirala("Turuncu", "siyah", "Kırmızı").Should().Equal("Kırmızı", "siyah", "Turuncu");
    }

    [Fact] public void ToplamSira_BirinciSonraIkinciEksenSonraKimlik()
    {
        // Kimlikler artan sırada (g[0] < g[1] < g[2] < g[3]) ve satırlara karışık verilir: kimlik ya da 2. eksen
        // kuralı düşerse sonuç her koşumda değişir (OrderBy kararlı olduğu için rastgele kimlik bunu yalnız bazen yakalardı).
        var g = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        Satir[] rows = [new("M", "Mavi", g[2]), new("M", "Kırmızı", g[3]), new("S", null, g[0]), new("M", "Mavi", g[1])];
        SizeOrder.Sort(rows, r => r.Bir, r => r.Iki, r => r.Id).Select(r => r.Id)
            .Should().Equal(g[0], g[3], g[1], g[2]);
    }

    [Fact] public void IkinciEksen_DeBedenKuraliyla()
    {
        // Eski Renk × Beden kartında bedenler 2. eksende: düz ordinal (ya da kültürlü) sıra 10, 4, S, XL verirdi.
        Satir[] rows = [new("Mavi", "XL", Guid.NewGuid()), new("Mavi", "S", Guid.NewGuid()), new("Mavi", "10", Guid.NewGuid()), new("Mavi", "4", Guid.NewGuid())];
        SizeOrder.Sort(rows, r => r.Bir, r => r.Iki, r => r.Id).Select(r => r.Iki).Should().Equal("S", "XL", "4", "10");
    }

    [Fact] public void BosDegerler_DigerSinifinBasinda_BosluklarYokSayilir()
    {
        // null, boş ve yalnız boşluk normalize hâlde aynı (""): "diğer" sınıfının başında, kendi aralarında giriş sırasıyla.
        Sirala("S", null!, "", "  ", "Kırmızı", "10").Should().Equal("S", "10", null!, "", "  ", "Kırmızı");
        // Harf anahtarı boşluksuz: "3 XL" 3XL basamağında; aralık ayırıcısının çevresinde boşluk olabilir.
        Sirala("4XL", "3 XL", "XXL").Should().Equal("XXL", "3 XL", "4XL");
        Sirala("40", "36 - 38", "38", "36").Should().Equal("36", "36 - 38", "38", "40");
    }

    [Fact] public void Kultur_TrTrSirayiDegistirmez()
    {
        var onceki = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Sirala("Irmak", "ipek", "İnci", "ılık", "M", "S").Should().Equal("S", "M", "ılık", "İnci", "ipek", "Irmak");
            // tr-TR'de ondalık ayırıcı virgül: sayı kültürle okunsaydı "38.5" ve "38,5" "diğer" sınıfına düşerdi.
            // Değerleri eşit, eşitlikte normalize yazı ordinal (',' < '.').
            Sirala("40", "38.5", "4", "38,5", "M").Should().Equal("M", "4", "38,5", "38.5", "40");
        }
        finally { CultureInfo.CurrentCulture = onceki; }
    }
}
