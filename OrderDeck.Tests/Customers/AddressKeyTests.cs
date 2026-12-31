using FluentAssertions;
using OrderDeck.Core.Customers;
using Xunit;

namespace OrderDeck.Tests.Customers;

/// <summary>
/// Adres anahtarı (spec 2026-12-21 §9.1): adres + ilçe + il kırpılır, <c>tr-TR</c> küçük harfe çevrilir, boşluklar
/// teklenir; boşsa null. Birleştirme onayının adres uyarısı ve kargo ekranının kırmızı adres satırı (Görev 20) aynı
/// kuralı kullanır.
/// </summary>
public sealed class AddressKeyTests
{
    [Fact]
    public void AddressKey_tr_TR_harf_ve_bosluk_farkini_yok_sayar()
    {
        AddressKey.Of("  İSTİKLAL  Cad. No 5", "BEYOĞLU", "İSTANBUL ")
            .Should().Be(AddressKey.Of("istiklal cad. no 5", "beyoğlu", "istanbul"));
    }

    [Fact]
    public void AddressKey_bos_adres_null()
    {
        AddressKey.Of(null, null, null).Should().BeNull();
        AddressKey.Of("  ", "", " \t ").Should().BeNull();
    }

    [Fact]
    public void AddressKey_ilce_ve_il_anahtara_girer()
    {
        AddressKey.Of("Atatürk Cad. 1", "Kadıköy", "İstanbul")
            .Should().NotBe(AddressKey.Of("Atatürk Cad. 1", "Çankaya", "Ankara"));
    }

    [Fact]
    public void Differ_iki_farkli_dolu_anahtarda_true()
    {
        AddressKey.Differ(new[] { AddressKey.Of("A Sok. 1", null, "İzmir"), AddressKey.Of("B Sok. 2", null, "İzmir") })
            .Should().BeTrue();
    }

    [Fact]
    public void Differ_bos_anahtarlari_saymaz()
    {
        AddressKey.Differ(new[] { AddressKey.Of("A Sok. 1", null, "İzmir"), null, AddressKey.Of(null, null, null) })
            .Should().BeFalse("yalnız bir hesabın adresi dolu");
    }

    [Fact]
    public void Differ_ayni_anahtarlarda_false()
    {
        AddressKey.Differ(new[] { AddressKey.Of("A  Sok. 1", null, "İZMİR"), AddressKey.Of("a sok. 1", null, "izmir") })
            .Should().BeFalse();
    }
}
