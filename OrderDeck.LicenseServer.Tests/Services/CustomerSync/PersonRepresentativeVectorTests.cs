using System.Text.Json;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Sunucunun temsil satırı aynası (<see cref="PersonRepresentativeRule"/>) masaüstünün ödeme sahibi kuralıyla
/// (<c>PaymentOwnerRule</c>) aynı vektörleri koşar (spec 2026-12-21 §5): iki taraf senkron yakınsadıktan sonra aynı
/// kişiye aynı satırı seçmeli. Dosya <c>OrderDeck.Tests/Customers/PaymentOwnerRuleVectors.json</c>'dan bağlanır.
///
/// <para>Yalnız bütün üyeleri GUID ("c" ile başlamayan) ve gönderilebilir (platform/username "ok") vektörler koşar:
/// sunucudaki her satır GUID'dir ve gönderilebilir, öbürleri sunucuda hiç oluşmaz. Telefon sembolleri masaüstü
/// testindeki eşlemeyle aynıdır.</para>
/// </summary>
public sealed class PersonRepresentativeVectorTests
{
    private sealed record VectorMember(string Id, string Phone, bool Purged, string Platform, string Username);
    private sealed record Vector(string Name, IReadOnlyList<VectorMember> Members, string? Owner);

    private static IReadOnlyList<Vector> AllVectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Customers", "PaymentOwnerRuleVectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("vectors").EnumerateArray().Select(v => new Vector(
            v.GetProperty("name").GetString()!,
            v.GetProperty("members").EnumerateArray().Select(m => new VectorMember(
                m.GetProperty("id").GetString()!,
                m.GetProperty("phone").GetString()!,
                m.TryGetProperty("purged", out var p) && p.GetBoolean(),
                m.TryGetProperty("platform", out var pl) ? pl.GetString()! : "ok",
                m.TryGetProperty("username", out var un) ? un.GetString()! : "ok")).ToList(),
            v.GetProperty("owner").ValueKind == JsonValueKind.Null ? null : v.GetProperty("owner").GetString()))
            .ToList();
    }

    private static IReadOnlyList<Vector> ServerVectors() => AllVectors()
        .Where(v => v.Members.All(m => !m.Id.StartsWith('c') && m.Platform == "ok" && m.Username == "ok"))
        .ToList();

    public static IEnumerable<object[]> VectorNames() => ServerVectors().Select(v => new object[] { v.Name });

    private static string? PhoneOf(string kind) => kind switch
    {
        "valid" => TestPhone.NewE164(),
        "invalid" => TestPhone.Digits(7),
        "landline" => "+90212" + TestPhone.Digits(7),
        "none" => null,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "bilinmeyen telefon türü"),
    };

    private static IEnumerable<IReadOnlyList<T>> Permutations<T>(IReadOnlyList<T> items)
    {
        if (items.Count <= 1) { yield return items; yield break; }
        for (var i = 0; i < items.Count; i++)
        {
            var rest = items.Where((_, j) => j != i).ToList();
            foreach (var p in Permutations(rest))
                yield return new[] { items[i] }.Concat(p).ToList();
        }
    }

    [Theory]
    [MemberData(nameof(VectorNames))]
    public void Vektor_her_siralamada_masaustuyle_ayni_temsil_satirini_secer(string name)
    {
        var vector = ServerVectors().Single(v => v.Name == name);
        var members = vector.Members
            .Select(m => new PersonMembership.MemberRow(Guid.ParseExact(m.Id, "N"), m.Purged, PhoneOf(m.Phone)))
            .ToList();

        foreach (var order in Permutations(members))
            PersonRepresentativeRule.Pick(order).ToString("N").Should().Be(vector.Owner, $"vektör {name}");
    }

    [Fact]
    public void Sunucuya_uyan_vektorler_bos_degil_ve_sabit_hat_vakalarini_icerir()
    {
        var names = ServerVectors().Select(v => v.Name).ToList();

        names.Should().Contain(["sabit_hat_telefonsuz_sayilir", "mobil_sabit_hatti_yener", "silinmis_uye_sona_duser"]);
        names.Should().NotContain("guid_olmayan_id_hic_secilmez", "GUID'siz üye sunucuda yoktur");
        names.Should().NotContain("gonderilemeyen_guid_uye_sahip_olmaz", "gönderilemeyen satır sunucuda yoktur");
    }

    [Theory]
    [InlineData("landline", false)]
    [InlineData("invalid", false)]
    [InlineData("valid", true)]
    [InlineData("none", false)]
    public void Cep_kurali_masaustu_kuralinin_kopyasidir_abone_5_ile_baslar(string kind, bool expected) =>
        PersonRepresentativeRule.IsValidTrMobile(PhoneOf(kind)).Should().Be(expected);
}
