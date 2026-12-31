using FluentAssertions;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Panel müşteri listesinin bellekteki kişi eşlemesi (<see cref="PersonIndex"/>, spec 2026-12-21 §6 "Panel müşteri
/// listesi", §8): kişi anahtarı (LicenseId, GroupId); kopya anahtarı asıl kaydın kişisine düşer; temsil satırı
/// <see cref="PersonRepresentativeRule"/>; anahtar kapalıyken her asıl kayıt kendi kişisidir.
/// </summary>
public sealed class PersonIndexTests
{
    private static string N(Guid id) => id.ToString("N");

    private static string NewGroup() => $"g-{Guid.NewGuid():N}";

    private static PersonIndexRow Row(Guid licenseId, Guid id, string? groupId, string? phone = null, bool purged = false)
        => new(id, licenseId, groupId, purged ? DateTimeOffset.UtcNow.AddMinutes(-30) : null, phone);

    [Fact]
    public void Kopya_anahtari_asil_uyenin_kisisine_duser()
    {
        var license = Guid.NewGuid();
        var group = NewGroup();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var copy = Guid.NewGuid();
        var copyOfCopy = Guid.NewGuid();
        var index = PersonIndex.Build(
            [Row(license, a, group, TestPhone.NewE164()), Row(license, b, group)],
            new Dictionary<Guid, Guid> { [copy] = b, [copyOfCopy] = copy },
            enabled: true);

        var person = index.KeyOf(license, N(a));
        index.KeyOf(license, N(b)).Should().Be(person);
        index.KeyOf(license, N(copy)).Should().Be(person);
        index.KeyOf(license, N(copyOfCopy)).Should().Be(person);
        index.KeyOf(license, N(copy).ToUpperInvariant()).Should().Be(person, "büyük harfli \"N\" hex aynı üyedir");
        index.RepresentativeOf(person).Should().Be(N(a), "telefonlu canlı üye temsil satırıdır");
        index.MemberCountOf(person).Should().Be(2);
    }

    [Fact]
    public void Iki_lisansta_ayni_GroupId_iki_ayri_kisidir()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var group = NewGroup();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var index = PersonIndex.Build([Row(first, a, group), Row(second, b, group)],
            new Dictionary<Guid, Guid>(), enabled: true);

        index.KeyOf(first, N(a)).Should().NotBe(index.KeyOf(second, N(b)));
        index.MemberCountOf(index.KeyOf(first, N(a))).Should().Be(1);
        index.RepresentativeOf(index.KeyOf(second, N(b))).Should().Be(N(b));
    }

    [Fact]
    public void Anahtar_kapaliyken_her_satir_kendi_kisisidir()
    {
        var license = Guid.NewGuid();
        var group = NewGroup();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var copy = Guid.NewGuid();
        var index = PersonIndex.Build([Row(license, a, group, TestPhone.NewE164()), Row(license, b, group)],
            new Dictionary<Guid, Guid> { [copy] = b }, enabled: false);

        index.KeyOf(license, N(a)).Should().NotBe(index.KeyOf(license, N(b)));
        index.KeyOf(license, N(copy)).Should().Be(index.KeyOf(license, N(b)), "kopya bugünkü gibi asıl kayda çözülür");
        index.RepresentativeOf(index.KeyOf(license, N(b))).Should().Be(N(b));
        index.MemberCountOf(index.KeyOf(license, N(b))).Should().Be(1);
    }

    [Fact]
    public void Sonda_bosluklu_GroupId_ayri_kisidir_ve_GUID_siz_anahtar_kendi_kisisidir()
    {
        var license = Guid.NewGuid();
        var group = NewGroup();
        var a = Guid.NewGuid();
        var spaced = Guid.NewGuid();
        var index = PersonIndex.Build([Row(license, a, group), Row(license, spaced, group + " ")],
            new Dictionary<Guid, Guid>(), enabled: true);

        index.KeyOf(license, N(a)).Should().NotBe(index.KeyOf(license, N(spaced)));
        var local = index.KeyOf(license, "yerel-musteri");
        index.RepresentativeOf(local).Should().Be("yerel-musteri");
        index.MemberCountOf(local).Should().Be(1);
    }

    [Fact]
    public void Silinmis_uye_temsil_satiri_olmaz_ama_uye_sayilir()
    {
        var license = Guid.NewGuid();
        var group = NewGroup();
        var live = Guid.NewGuid();
        var purged = Guid.NewGuid();
        var index = PersonIndex.Build(
            [Row(license, live, group), Row(license, purged, group, TestPhone.NewE164(), purged: true)],
            new Dictionary<Guid, Guid>(), enabled: true);

        var person = index.KeyOf(license, N(purged));
        index.RepresentativeOf(person).Should().Be(N(live));
        index.MemberCountOf(person).Should().Be(2);
        index.MembersOf(person).Should().Equal(live, purged);
    }
}
