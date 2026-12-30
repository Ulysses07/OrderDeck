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
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Satir[] rows = [new("M", "Mavi", a), new("M", "Kırmızı", b), new("S", null, c), new("M", "Mavi", d)];
        SizeOrder.Sort(rows, r => r.Bir, r => r.Iki, r => r.Id).Select(r => r.Id)
            .Should().Equal(new[] { c, b }.Concat(new[] { a, d }.Order()));
    }

    [Fact] public void Kultur_TrTrSirayiDegistirmez()
    {
        var onceki = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Sirala("Irmak", "ipek", "İnci", "ılık", "M", "S").Should().Equal("S", "M", "ılık", "İnci", "ipek", "Irmak");
        }
        finally { CultureInfo.CurrentCulture = onceki; }
    }
}
