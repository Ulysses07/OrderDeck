using FluentAssertions;
using OrderDeck.LicenseServer.Services.CustomerSync;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Sunucunun adres anahtarı (spec 2026-12-21 §9.2, A5; plan Görev 20): masaüstündeki <c>OrderDeck.Core.Customers.AddressKey</c>
/// kuralının aynası (adres + ilçe + il kırpılır, <c>tr-TR</c> küçük harf, boşluklar teklenir; ≥2 farklı dolu değer).
/// Vakalar Core'un <c>AddressKeyTests</c>'iyle aynıdır.
/// </summary>
public sealed class AddressKeyTests
{
    [Fact]
    public void AddressKey_sunucu_aynasi_Core_ile_ayni_vakalari_verir()
    {
        // tr-TR harf ve boşluk farkı yok sayılır.
        AddressKey.Of("  İSTİKLAL  Cad. No 5", "BEYOĞLU", "İSTANBUL ")
            .Should().Be(AddressKey.Of("istiklal cad. no 5", "beyoğlu", "istanbul"));
        AddressKey.Of("  İSTİKLAL  Cad. No 5", "BEYOĞLU", "İSTANBUL ").Should().Be("istiklal cad. no 5 beyoğlu istanbul");

        // Boş adres null.
        AddressKey.Of(null, null, null).Should().BeNull();
        AddressKey.Of("  ", "", " \t ").Should().BeNull();

        // İlçe ve il anahtara girer.
        AddressKey.Of("Atatürk Cad. 1", "Kadıköy", "İstanbul")
            .Should().NotBe(AddressKey.Of("Atatürk Cad. 1", "Çankaya", "Ankara"));

        // Differ: iki farklı dolu anahtarda true; boş anahtar sayılmaz; aynılarda false.
        AddressKey.Differ(new[] { AddressKey.Of("A Sok. 1", null, "İzmir"), AddressKey.Of("B Sok. 2", null, "İzmir") })
            .Should().BeTrue();
        AddressKey.Differ(new[] { AddressKey.Of("A Sok. 1", null, "İzmir"), null, AddressKey.Of(null, null, null) })
            .Should().BeFalse("yalnız bir hesabın adresi dolu");
        AddressKey.Differ(new[] { AddressKey.Of("A  Sok. 1", null, "İZMİR"), AddressKey.Of("a sok. 1", null, "izmir") })
            .Should().BeFalse();
    }
}
