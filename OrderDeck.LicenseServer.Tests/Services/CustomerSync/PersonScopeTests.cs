using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.PersonBalanceTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Sunucu kişi kapsamı (<see cref="PersonScopeReader"/>, spec 2026-12-21 §8) — InMemory. Kişi: açılan anahtarın asıl
/// kaydı ve aynı <c>GroupId</c>'yi ordinal taşıyan bütün asıl kayıtlar (silinmişler dahil); sipariş anahtarları
/// bunlar ve kopyaları. Temsil satırı masaüstü kuralının aynası (canlı → geçerli cep → küçük Id). Kill switch ve
/// masaüstü sürüm kapısı kapalıyken bugünkü satır + kopya kümesi. Gerçek SQL çevirisi
/// <see cref="PersonScopeRelationalTests"/>'te.
/// </summary>
public sealed class PersonScopeTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public PersonScopeTests(ApiFactory factory) => _factory = factory;

    // ── Kurulum ───────────────────────────────────────────────────────────────

    private static string N(Guid id) => id.ToString("N");

    /// <summary>İki Id, "N" metnine göre ordinal küçükten büyüğe: sıralamanın Id basamağı sonucu tek başına
    /// açıklamasın diye testler beklenen satırı büyük Id'ye koyar.</summary>
    private static (Guid Small, Guid Large) TwoIds()
    {
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        return string.CompareOrdinal(N(x), N(y)) < 0 ? (x, y) : (y, x);
    }

    private static async Task<Guid> SeedAsync(Kit kit, string? groupId, string? phone = null, bool purged = false,
        Guid? id = null, Guid? mergedInto = null)
    {
        var rowId = id ?? Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await kit.Sales.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = rowId, LicenseId = kit.LicenseId, Platform = "youtube", Username = $"p{Guid.NewGuid():N}",
                GroupId = groupId, Phone = phone, UpdatedAt = now, MergedIntoId = mergedInto,
                PurgedAt = purged ? now.AddMinutes(-30) : null,
            });
            return Task.CompletedTask;
        });
        return rowId;
    }

    private async Task<PersonScope> ReadAsync(Kit kit, string key, string? desktopUserAgent = null)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PersonScopeReader>()
            .ReadAsync(kit.LicenseId, key, default, desktopUserAgent: desktopUserAgent);
    }

    private async Task<PersonScope> ReadWithAsync(Kit kit, string key, CustomerPersonScopeOptions options,
        string? desktopUserAgent = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var reader = new PersonScopeReader(db, new CustomerIdResolver(db), new FixedOptionsMonitor(options),
            NullLogger<PersonScopeReader>.Instance);
        return await reader.ReadAsync(kit.LicenseId, key, default, desktopUserAgent: desktopUserAgent);
    }

    private async Task<IReadOnlyDictionary<Guid, Guid>> RepresentativesAsync(Kit kit, IReadOnlyCollection<Guid> ids,
        CustomerPersonScopeOptions? options = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var reader = options is null
            ? scope.ServiceProvider.GetRequiredService<PersonScopeReader>()
            : new PersonScopeReader(db, new CustomerIdResolver(db), new FixedOptionsMonitor(options),
                NullLogger<PersonScopeReader>.Instance);
        return await reader.RepresentativesAsync(kit.LicenseId, ids, default);
    }

    private sealed class FixedOptionsMonitor(CustomerPersonScopeOptions value) : IOptionsMonitor<CustomerPersonScopeOptions>
    {
        public CustomerPersonScopeOptions CurrentValue => value;
        public CustomerPersonScopeOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<CustomerPersonScopeOptions, string?> listener) => null;
    }

    private sealed class ScopeOffApiFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["CustomerPersonScope:Enabled"] = "false",
            ["CustomerPersonScope:DesktopMinClientVersion"] = "0.9.20",
        };
    }

    // ── Kişi kümesi ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Olay_fikstur_A_dan_da_B_den_de_ayni_kume()
    {
        // A: form satırı, telefon var, 0 sipariş. B: sohbet satırı, telefon yok. Aynı GroupId. A büyük Id: temsil
        // satırını telefon seçer, Id değil.
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var (small, large) = TwoIds();
        var a = await SeedAsync(kit, g, TestPhone.NewE164(), id: large);
        var b = await SeedAsync(kit, g, id: small);

        var fromA = await ReadAsync(kit, N(a));
        var fromB = await ReadAsync(kit, N(b));

        fromA.OrderKeys.Should().BeEquivalentTo(fromB.OrderKeys);
        fromA.OrderKeys.Should().BeEquivalentTo([N(a), N(b)]);
        fromA.Representative.Should().Be(N(a), "telefonlu canlı üye");
        fromB.Representative.Should().Be(N(a), "kişi hangi satırdan açılırsa açılsın aynı temsil satırı");
        fromA.ActionMembers.Should().BeEquivalentTo([N(a), N(b)]);
        fromA.ActionOrderKeys.Should().BeEquivalentTo(fromA.OrderKeys, "A3: eylem kümesi bütün üyeler");
        fromA.MemberKey.Should().Be(fromB.MemberKey);
        fromA.ScopeKey.Should().Be(fromB.ScopeKey);
        fromA.CanonicalKey.Should().Be(N(a));
        fromB.CanonicalKey.Should().Be(N(b));
        fromA.GroupId.Should().Be(g);
        fromA.IsGrouped.Should().BeTrue();
        fromA.RepresentativeHasProjection.Should().BeTrue();
        fromA.Members.Select(m => m.Id).Should().BeEquivalentTo([a, b]);
        fromA.Members.Single(m => m.Id == a).Phone.Should().NotBeNull("temsil kuralı telefonu üye satırından okur");
    }

    [Fact]
    public async Task Buyuk_harfli_anahtar_kucuk_harfli_kumeye_ve_dogru_uyeye_cozulur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g, TestPhone.NewE164());
        var b = await SeedAsync(kit, g);

        var scope = await ReadAsync(kit, N(b).ToUpperInvariant());

        scope.CanonicalKey.Should().Be(N(b), "bütün anahtarlar küçük harf \"N\" hex");
        scope.OrderKeys.Should().BeEquivalentTo([N(a), N(b)]);
        scope.MemberOf(N(a).ToUpperInvariant()).Should().Be(N(a), "sipariş anahtarı harf duyarsız eşlenir");
        scope.MemberOf(N(b)).Should().Be(N(b));
        scope.MemberOf(N(Guid.NewGuid())).Should().BeNull("kişide olmayan anahtar");
    }

    [Fact]
    public async Task Kopya_Id_si_asil_kayda_cozulur_sonra_grup_genisler()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g);
        var b = await SeedAsync(kit, g);
        var c = await SeedAsync(kit, g, mergedInto: b);

        var scope = await ReadAsync(kit, N(c));

        scope.CanonicalKey.Should().Be(N(b), "kopya asıl kayda çözülür");
        scope.OrderKeys.Should().Contain([N(a), N(b), N(c)]);
        scope.ActionOrderKeys.Should().Contain(N(c));
        scope.ActionMembers.Should().BeEquivalentTo([N(a), N(b)], "kopya üye değildir, yalnız sipariş anahtarıdır");
        scope.MemberOf(N(c)).Should().Be(N(b), "kopya anahtarlı sipariş asıl kaydın dosyasına bağlanır");
    }

    [Fact]
    public async Task Sonda_bosluklu_GroupId_ayri_kisidir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g);
        var b = await SeedAsync(kit, g + " ");

        (await ReadAsync(kit, N(a))).Members.Should().ContainSingle().Which.Id.Should().Be(a);
        (await ReadAsync(kit, N(b))).Members.Should().ContainSingle().Which.Id.Should().Be(b);
    }

    [Fact]
    public async Task Guid_olmayan_anahtar_tek_uyeli_kapsamdir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var key = $"yerel-{Guid.NewGuid():N}";

        var scope = await ReadAsync(kit, key);

        scope.CanonicalKey.Should().Be(key);
        scope.OrderKeys.Should().Equal(key);
        scope.ActionOrderKeys.Should().Equal(key);
        scope.ActionMembers.Should().Equal(key);
        scope.Representative.Should().Be(key);
        scope.RepresentativeHasProjection.Should().BeFalse();
        scope.IsGrouped.Should().BeFalse();
        scope.MemberOf(key).Should().Be(key);
    }

    [Fact]
    public async Task Grupsuz_silinmis_musteri_kendi_eylem_uyesidir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var a = await SeedAsync(kit, null, purged: true);

        var scope = await ReadAsync(kit, N(a));

        scope.ActionMembers.Should().Equal(N(a));
        scope.Representative.Should().Be(N(a));
        scope.Members.Should().ContainSingle().Which.Purged.Should().BeTrue();
        scope.IsGrouped.Should().BeFalse();
    }

    [Fact]
    public async Task Gruplu_kiside_silinmis_uye_eylem_kumesindedir_temsil_canli_uyedir()
    {
        // A3: B silinmiş (telefonlu, küçük Id), A canlı telefonsuz (büyük Id) — temsil satırını silinmişlik seçer.
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var (small, large) = TwoIds();
        var a = await SeedAsync(kit, g, id: large);
        var b = await SeedAsync(kit, g, TestPhone.NewE164(), purged: true, id: small);

        var scope = await ReadAsync(kit, N(a));

        scope.ActionMembers.Should().Contain([N(a), N(b)]);
        scope.ActionOrderKeys.Should().Contain(N(b));
        scope.Representative.Should().Be(N(a));
        scope.Members.Single(m => m.Id == b).Purged.Should().BeTrue();
        (await ReadAsync(kit, N(b))).Representative.Should().Be(N(a), "silinmiş üyeden açılan kişi de canlı temsil satırına");
    }

    [Fact]
    public async Task Butun_uyeleri_silinmis_grupta_eylem_kumesi_butun_uyelerdir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var (small, large) = TwoIds();
        var a = await SeedAsync(kit, g, purged: true, id: large);
        var b = await SeedAsync(kit, g, purged: true, id: small);

        var scope = await ReadAsync(kit, N(a));

        scope.ActionMembers.Should().BeEquivalentTo([N(a), N(b)]);
        scope.Representative.Should().Be(N(b), "canlı üye yoksa silinmişlerden sıranın ilki (küçük Id)");
        scope.RepresentativeHasProjection.Should().BeTrue();
    }

    [Fact]
    public async Task Anahtar_kapaliyken_bugunku_satir_ve_kopya_kumesi()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var (small, large) = TwoIds();
        var opened = await SeedAsync(kit, g, id: large);
        var other = await SeedAsync(kit, g, TestPhone.NewE164(), id: small);
        var copy = await SeedAsync(kit, null, mergedInto: opened);
        var off = new CustomerPersonScopeOptions { Enabled = false };

        var scope = await ReadWithAsync(kit, N(opened), off);

        scope.Members.Should().ContainSingle().Which.Id.Should().Be(opened);
        scope.Representative.Should().Be(N(opened));
        scope.ActionMembers.Should().Equal(N(opened));
        scope.OrderKeys.Should().BeEquivalentTo([N(opened), N(copy)], "satır + kopya kümesi");
        scope.OrderKeys.Should().NotContain(N(other));
        scope.IsGrouped.Should().BeFalse();
        scope.IsRowScope.Should().BeTrue("anahtar kapalı: satır kapsamı");
        (await ReadWithAsync(kit, N(opened), off, "OrderDeck-WPF/0.9.16")).Members.Should()
            .ContainSingle("anahtar kapalıyken masaüstü sürümü de kişi kapsamı açmaz");
        (await RepresentativesAsync(kit, [opened, other], off)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid> { [opened] = opened, [other] = other }, "kapalıyken her kayıt kendi temsilcisi");
    }

    [Fact]
    public async Task Sabit_hat_telefonu_temsil_onceligi_vermez()
    {
        // A sabit hat (küçük Id), B mobil (büyük Id): kayıt formunun normalizer'ı sabit hattı geçerli sayardı.
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var (small, large) = TwoIds();
        var a = await SeedAsync(kit, g, "+90212" + TestPhone.Digits(7), id: small);
        var b = await SeedAsync(kit, g, TestPhone.NewE164(), id: large);

        (await ReadAsync(kit, N(a))).Representative.Should().Be(N(b));
    }

    [Fact]
    public async Task Taninmayan_GUID_tek_uyeli_kapsamdir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var key = N(Guid.NewGuid());

        var scope = await ReadAsync(kit, key);

        scope.OrderKeys.Should().Equal(key);
        scope.ActionMembers.Should().Equal(key);
        scope.Representative.Should().Be(key);
        scope.CanonicalKey.Should().Be(key);
        scope.RepresentativeHasProjection.Should().BeFalse();
        scope.IsGrouped.Should().BeFalse();
    }

    [Fact]
    public async Task Eski_masaustu_surumu_satir_kapsami_alir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g);
        await SeedAsync(kit, g);

        (await ReadAsync(kit, N(a), "OrderDeck-WPF/0.9.15")).Members.Should().HaveCount(1);
        (await ReadAsync(kit, N(a), "OrderDeck-WPF/0.9.16")).Members.Should().HaveCount(2);
        (await ReadAsync(kit, N(a), "")).Members.Should().HaveCount(1, "sürüm bilinmiyor: satır kapsamı");
        (await ReadAsync(kit, N(a), "Mozilla/5.0")).Members.Should().HaveCount(1, "masaüstü olmayan UA");
        (await ReadAsync(kit, N(a))).Members.Should().HaveCount(2, "panel yolu yalnız Enabled'a bakar");
        (await ReadAsync(kit, N(a), "OrderDeck-WPF/0.9.15")).IsRowScope.Should().BeTrue();
        (await ReadAsync(kit, N(a), "OrderDeck-WPF/0.9.16")).IsRowScope.Should().BeFalse();
        var single = await SeedAsync(kit, null);
        (await ReadAsync(kit, N(single), "OrderDeck-WPF/0.9.15")).IsRowScope.Should().BeTrue("grupsuz kişide de kapı ayırt edilir");
        (await ReadAsync(kit, N(single), "OrderDeck-WPF/0.9.16")).IsRowScope.Should().BeFalse();
    }

    [Fact]
    public async Task ScopeKey_yeni_kopyayla_degisir_MemberKey_degismez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var a = await SeedAsync(kit, g);
        await SeedAsync(kit, g);

        var before = await ReadAsync(kit, N(a));
        var copy = await SeedAsync(kit, null, mergedInto: a);
        var after = await ReadAsync(kit, N(a));

        after.MemberKey.Should().Be(before.MemberKey);
        after.ScopeKey.Should().NotBe(before.ScopeKey, "arada açılan kopya kilit altındaki yeniden okumada yakalanır");
        after.OrderKeys.Should().Contain(N(copy));
    }

    [Fact]
    public async Task RepresentativesAsync_kisi_basina_temsil_satirini_toplu_dondurur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g1 = Kit.NewGroup();
        var (small, large) = TwoIds();
        var a = await SeedAsync(kit, g1, id: small);
        var b = await SeedAsync(kit, g1, TestPhone.NewE164(), id: large);
        var alone = await SeedAsync(kit, null);
        var g2 = Kit.NewGroup();
        var (small2, large2) = TwoIds();
        var purged = await SeedAsync(kit, g2, TestPhone.NewE164(), purged: true, id: small2);
        var live = await SeedAsync(kit, g2, id: large2);
        var unknown = Guid.NewGuid();

        var map = await RepresentativesAsync(kit, [a, b, alone, purged, unknown]);

        map[a].Should().Be(b, "telefonlu üye");
        map[b].Should().Be(b);
        map[alone].Should().Be(alone, "grupsuz kayıt kendi temsilcisi");
        map[purged].Should().Be(live, "canlı üye silinmişten önce");
        map[unknown].Should().Be(unknown, "tanınmayan kayıt kendisine eşlenir");
        map.Should().NotContainKey(live, "yalnız istenen kayıtlar");
    }

    [Fact]
    public void Yapilandirma_bolumu_bagli()
    {
        var defaults = _factory.Services.GetRequiredService<IOptionsMonitor<CustomerPersonScopeOptions>>().CurrentValue;
        defaults.Enabled.Should().BeTrue();
        defaults.DesktopMinClientVersion.Should().Be("0.9.16");

        using var off = new ScopeOffApiFactory();
        var options = off.Services.GetRequiredService<IOptionsMonitor<CustomerPersonScopeOptions>>().CurrentValue;
        options.Enabled.Should().BeFalse();
        options.DesktopMinClientVersion.Should().Be("0.9.20");
        using var scope = off.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<PersonScopeReader>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(true, "0.9.16", "OrderDeck-WPF/0.9.16", true)]
    [InlineData(true, "0.9.16", "OrderDeck-WPF/0.9.17", true)]
    [InlineData(true, "0.9.16", "OrderDeck-WPF/0.9.15", false)]
    [InlineData(true, "0.9.16", "OrderDeck-WPF/0.9.16-rc1", false)]
    [InlineData(true, "0.9.16", null, false)]
    [InlineData(true, "", "OrderDeck-WPF/0.9.16", false)]
    [InlineData(true, "bozuk", "OrderDeck-WPF/0.9.16", false)]
    [InlineData(false, "0.9.16", "OrderDeck-WPF/0.9.16", false)]
    public void Masaustu_kapisi_Enabled_ve_alt_surumu_ister(bool enabled, string min, string? userAgent, bool expected) =>
        new CustomerPersonScopeOptions { Enabled = enabled, DesktopMinClientVersion = min }
            .AllowsDesktop(userAgent).Should().Be(expected);
}
