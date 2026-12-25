using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Customers;

public sealed class CustomerIdentityTests
{
    [Theory]
    [InlineData("  Ornek.MUSTERI ", "ornek.musteri")]
    [InlineData("İREM", "irem")]     // sunucudaki Replace('İ','i') ile aynı
    [InlineData("ırem", "ırem")]     // noktasız ı KORUNUR — sunucu IdentityKeyOf ı→i yapmaz
    [InlineData("ŞEYMA", "şeyma")]
    public void KeyOf_sunucudaki_IdentityKeyOf_ile_ayni_sonucu_verir(string username, string expected)
        => CustomerIdentity.KeyOf(username).Should().Be(expected);

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]       // boş anahtar platformun bütün boş adlı satırlarını tek kişi sayardı
    [InlineData(" Ayse ", "ayse")]
    public void KeyOrNull_bos_anahtari_NULL_yapar(string? username, string? expected)
        => CustomerIdentity.KeyOrNull(username).Should().Be(expected);

    [Fact]
    public void SQL_fonksiyonu_ayni_anahtari_uretir()
    {
        using var db = new InMemorySqlite();
        using var c = db.Open();
        c.ExecuteScalar<string>("SELECT od_identity_key('  İrem.K ')")
            .Should().Be(CustomerIdentity.KeyOf("  İrem.K "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SQL_fonksiyonu_bos_adda_KeyOrNull_gibi_NULL_doner(string? username)
    {
        // Savunma derinliği: "SET IdentityKey = od_identity_key(Username)" biçimli bir onarım
        // boş adlı satırlara '' yazıp onları tek kişi saymasın.
        using var db = new InMemorySqlite();
        using var c = db.Open();
        c.ExecuteScalar<string?>("SELECT od_identity_key(@username)", new { username })
            .Should().BeNull();
    }

    // ── Emekli yerel ad (göç 055, bütün dal düzeltmesi madde 30; W7D inceleme S3, K2, K3) ──

    [Theory]
    [InlineData("ornekhesap")]
    [InlineData("@ornek_hesap")]
    public void Emekli_ad_ozgun_ada_geri_doner_tekrari_zararsiz(string username)
    {
        var id = Guid.NewGuid().ToString("N");

        var retired = CustomerIdentity.RetiredUsernameOf(username, id);

        retired.Should().Be(username + "#" + id);
        CustomerIdentity.RetiredUsernameOf(retired, id).Should().Be(retired, "tekrarı zararsız");
        CustomerIdentity.UnretiredUsernameOf(retired, id).Should().Be(username);
    }

    [Fact]
    public void Emekli_ad_sunucu_sinirina_sigar_vekil_ciftini_bolmez_kirpilan_onek_geri_doner()
    {
        var id = Guid.NewGuid().ToString("N");
        var name = new string('a', 94) + "\uD83D\uDE00" + new string('b', 30);   // 94-95. birimler bir vekil çifti

        var retired = CustomerIdentity.RetiredUsernameOf(name, id);

        retired.Length.Should().BeLessThanOrEqualTo(ServerCustomerRule.MaxUsernameLength);
        retired.Should().Be(new string('a', 94) + "#" + id, "kesim çiftin önünden");
        CustomerIdentity.RetiredUsernameOf(retired, id).Should().Be(retired);
        CustomerIdentity.UnretiredUsernameOf(retired, id).Should().Be(new string('a', 94), "kırpılmış önek döner");
    }

    [Theory]
    [InlineData("ornekhesap", null)]
    [InlineData("ornekhesap", "")]
    [InlineData("ornekhesap#c2", "c1")]
    [InlineData("ornekhesapc1", "c1")]
    [InlineData(null, "c1")]
    public void Emekli_olmayan_ad_aynen_kalir(string? username, string? id)
        => CustomerIdentity.UnretiredUsernameOf(username, id).Should().Be(username);
}
