using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.PersonBalanceTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Sunucunun satış hesabı kuralı (<see cref="SaleAccountRule"/>, spec 2026-12-21 §7.2; plan Görev 6) — InMemory. Adaylar
/// kişinin eylem üyelerinin canlı olanları; son siparişi (<c>AddedAt</c>) en yeni olan seçilir, eşitlikte temsil kuralı
/// sırası; hiç sipariş yoksa açılan üye (aday ise), o da değilse temsil satırı. Silinmiş üye satış hesabı olmaz (A3'ün
/// sınırı). İptal edilmiş, geçici yedek ve kargo ücreti siparişleri son sipariş sayılmaz; kopya anahtarlı sipariş asıl
/// kaydına toplanır.
/// </summary>
public sealed class SaleAccountRuleTests : IClassFixture<ApiFactory>
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    private readonly ApiFactory _factory;

    public SaleAccountRuleTests(ApiFactory factory) => _factory = factory;

    private static string N(Guid id) => id.ToString("N");

    private static async Task<Guid> SeedAsync(Kit kit, string? groupId, string? phone = null, bool purged = false,
        Guid? mergedInto = null)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await kit.Sales.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = kit.LicenseId, Platform = "instagram", Username = $"p{Guid.NewGuid():N}",
                GroupId = groupId, Phone = phone, UpdatedAt = now, MergedIntoId = mergedInto,
                PurgedAt = purged ? now.AddMinutes(-30) : null,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static Task<Order> OrderAsync(Kit kit, string customerId, DateTimeOffset at, Action<Order>? shape = null) =>
        kit.Sales.SeedOrderAsync(null, o =>
        {
            o.CustomerId = customerId;
            o.AddedAt = at;
            shape?.Invoke(o);
        });

    /// <summary>Kişi kapsamı (panel yolu: yalnız anahtar) ve üye başına son sipariş anı; sonra kural.</summary>
    private async Task<(PersonScope Scope, string Picked)> PickAsync(Kit kit, string opened)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var person = await scope.ServiceProvider.GetRequiredService<PersonScopeReader>()
            .ReadAsync(kit.LicenseId, opened, default);
        var last = await SaleAccountRule.LastOrderAtByMemberAsync(db, kit.LicenseId, person, default);
        return (person, SaleAccountRule.Pick(person, last, person.CanonicalKey));
    }

    [Fact]
    public async Task Son_siparisi_en_yeni_uye_satis_hesabidir()
    {
        // A temsil satırı (telefonlu), B son siparişi en yeni hesap; kişi hangi üyeden açılırsa açılsın B.
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g, TestPhone.NewE164());
        var b = await SeedAsync(kit, g);
        await OrderAsync(kit, N(a), T0);
        await OrderAsync(kit, N(b), T0.AddHours(1));

        var (fromA, pickedFromA) = await PickAsync(kit, N(a));
        fromA.Representative.Should().Be(N(a), "ön koşul: temsil satırı A");
        pickedFromA.Should().Be(N(b));
        (await PickAsync(kit, N(b))).Picked.Should().Be(N(b));

        // Eşitlikte temsil kuralı sırası: A önce gelir.
        await OrderAsync(kit, N(a), T0.AddHours(1));
        (await PickAsync(kit, N(b))).Picked.Should().Be(N(a), "eşit anda temsil kuralı sırası");
    }

    [Fact]
    public async Task Siparis_yoksa_acilan_uye_sonra_temsil()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g, TestPhone.NewE164());
        var b = await SeedAsync(kit, g);
        var gone = await SeedAsync(kit, g, purged: true);

        (await PickAsync(kit, N(b))).Picked.Should().Be(N(b), "sipariş yok: açılan canlı üye");
        (await PickAsync(kit, N(a))).Picked.Should().Be(N(a));
        (await PickAsync(kit, N(gone))).Picked.Should().Be(N(a), "açılan üye silinmiş: temsil satırı");
    }

    [Fact]
    public async Task Silinmis_uye_satis_hesabi_olmaz()
    {
        // B silinmiş ve son siparişi en yeni; A canlı, eski siparişli. Satış A'ya.
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g);
        var b = await SeedAsync(kit, g, TestPhone.NewE164(), purged: true);
        await OrderAsync(kit, N(a), T0);
        await OrderAsync(kit, N(b), T0.AddDays(1));

        var (person, picked) = await PickAsync(kit, N(b));
        person.ActionMembers.Should().Contain(N(b), "ön koşul: A3, silinmiş üye eylem kümesinde");
        picked.Should().Be(N(a));
    }

    [Fact]
    public async Task Iptal_yedek_ve_kargo_ucreti_son_siparis_sayilmaz()
    {
        // A'nın en yeni siparişleri iptal, geçici yedek ve kargo ücreti; B'nin (kopya anahtarlı) siparişi daha eski ama
        // sayılır. Satış B'ye.
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g, TestPhone.NewE164());
        var b = await SeedAsync(kit, g);
        var bCopy = await SeedAsync(kit, null, mergedInto: b);
        await OrderAsync(kit, N(a), T0);
        await OrderAsync(kit, N(bCopy), T0.AddHours(1));
        await OrderAsync(kit, N(a), T0.AddHours(2), o => o.CancelledAt = T0.AddHours(3));
        await OrderAsync(kit, N(a), T0.AddHours(4), o => o.IsTentativeBackup = true);
        await OrderAsync(kit, N(a), T0.AddHours(5), o => o.IsShippingFee = true);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var person = await scope.ServiceProvider.GetRequiredService<PersonScopeReader>()
            .ReadAsync(kit.LicenseId, N(a), default);
        var last = await SaleAccountRule.LastOrderAtByMemberAsync(db, kit.LicenseId, person, default);

        last.Should().BeEquivalentTo(new Dictionary<string, DateTimeOffset>
        {
            [N(a)] = T0,
            [N(b)] = T0.AddHours(1),
        }, "kopya anahtarı asıl kaydına toplanır; iptal, yedek ve kargo ücreti sayılmaz");
        SaleAccountRule.Pick(person, last, N(a)).Should().Be(N(b));
    }
}
