using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Takma ad okuyucusu (spec 2026-12-22 §9): <see cref="UsernameAliasReader.FindActiveAsync"/> yalnız kaldırılmamış takma
/// adları döner, hedefi kopya zinciriyle güncel asıl kayda ve onun telefonuna çözer; <see cref="UsernameAliasReader.OfTargetsAsync"/>
/// takma adları güncel asıl kayda göre gruplar, kaldırılmışları istenirse katar, verilen lisansların dışına çıkmaz. Okuyucu
/// uygulamanın DI'ından alınır. InMemory yeterli: yalnız okuma; SQL çevirisi göç testinde.
/// </summary>
public sealed class UsernameAliasReaderTests : IClassFixture<ApiFactory>
{
    private const string Platform = "instagram";

    private readonly ApiFactory _factory;

    public UsernameAliasReaderTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Kaldirilmis_takma_ad_FindActive_ile_donmez_OfTargets_ile_doner()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var licenseId = await LicenseAsync(db);
        var real = await RowAsync(db, licenseId, "ornek_hesap", TestPhone.NewE164());
        var removedWrong = await RowAsync(db, licenseId, "ornekhesap", mergedInto: real.Id);
        var activeWrong = await RowAsync(db, licenseId, "ornekhesap2", mergedInto: real.Id);
        var removed = await AliasAsync(db, removedWrong, real.Id, removedAt: DateTimeOffset.UtcNow);
        var active = await AliasAsync(db, activeWrong, real.Id);
        var reader = Reader(scope);

        var hits = await reader.FindActiveAsync(licenseId, [Key(removedWrong), Key(activeWrong)], default);

        hits.Should().ContainSingle();
        hits.Should().NotContainKey(Key(removedWrong), "Kaldır yeni kaynakların bağlanmasını durdurur");
        hits[Key(activeWrong)].Should().Be(new UsernameAliasHit(active.Id, activeWrong.Id, real.Id, real.Phone));

        var withRemoved = await reader.OfTargetsAsync([licenseId], [real.Id], includeRemoved: true, default);
        withRemoved[real.Id].Select(a => a.Id).Should().BeEquivalentTo([removed.Id, active.Id]);
        var activeOnly = await reader.OfTargetsAsync([licenseId], [real.Id], includeRemoved: false, default);
        activeOnly[real.Id].Select(a => a.Id).Should().Equal(active.Id);
    }

    [Fact]
    public async Task Hedef_baska_kayda_birlesince_guncel_asil_kayit_ve_telefonu_doner()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var licenseId = await LicenseAsync(db);
        var current = await RowAsync(db, licenseId, "ornek_hesap", TestPhone.NewE164());
        // R sonradan S'ye birleşti; takma adın hedefi hâlâ R. R'nin telefonu bilerek dolu ve farklı: okunan telefon
        // R'ninki değil, güncel asıl kaydınki (S) olmalı.
        var real = await RowAsync(db, licenseId, "ornek_hesap", TestPhone.NewE164(), mergedInto: current.Id);
        var wrong = await RowAsync(db, licenseId, "ornekhesap", mergedInto: current.Id);
        var alias = await AliasAsync(db, wrong, real.Id);
        var reader = Reader(scope);

        var hits = await reader.FindActiveAsync(licenseId, [Key(wrong)], default);

        hits[Key(wrong)].Should().Be(new UsernameAliasHit(alias.Id, wrong.Id, current.Id, current.Phone));
        hits[Key(wrong)].TargetPhone.Should().NotBe(real.Phone);

        var byCurrent = await reader.OfTargetsAsync([licenseId], [current.Id, real.Id], includeRemoved: false, default);
        byCurrent[current.Id].Select(a => a.Id).Should().Equal(alias.Id);
        byCurrent[real.Id].Should().BeEmpty("anahtar güncel asıl kayıttır, takma adın yazılı hedefi değil");
    }

    [Fact]
    public async Task Baska_lisansin_takma_adi_donmez()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var first = await LicenseAsync(db);
        var second = await LicenseAsync(db);
        // İki lisansta aynı yazım: platform ve kimlik anahtarı aynı, kişiler ayrı.
        var firstReal = await RowAsync(db, first, "ornek_hesap", TestPhone.NewE164());
        var firstWrong = await RowAsync(db, first, "ornekhesap", mergedInto: firstReal.Id);
        var secondReal = await RowAsync(db, second, "ornek_hesap", TestPhone.NewE164());
        var secondWrong = await RowAsync(db, second, "ornekhesap", mergedInto: secondReal.Id);
        var firstAlias = await AliasAsync(db, firstWrong, firstReal.Id);
        var secondAlias = await AliasAsync(db, secondWrong, secondReal.Id);
        var reader = Reader(scope);
        Key(firstWrong).Should().Be(Key(secondWrong));

        var hits = await reader.FindActiveAsync(first, [Key(firstWrong)], default);
        hits.Should().ContainSingle().Which.Value.Should()
            .Be(new UsernameAliasHit(firstAlias.Id, firstWrong.Id, firstReal.Id, firstReal.Phone));

        var onlyFirst = await reader.OfTargetsAsync(
            [first], [firstReal.Id, secondReal.Id], includeRemoved: true, default);
        onlyFirst[firstReal.Id].Select(a => a.Id).Should().Equal(firstAlias.Id);
        onlyFirst[secondReal.Id].Should().BeEmpty("öbür lisans istenmedi");

        // Bütün lisanslar tek çağrıda: her takma ad kendi lisansının asıl kaydına.
        var both = await reader.OfTargetsAsync(
            [first, second], [firstReal.Id, secondReal.Id], includeRemoved: true, default);
        both[firstReal.Id].Select(a => a.Id).Should().Equal(firstAlias.Id);
        both[secondReal.Id].Select(a => a.Id).Should().Equal(secondAlias.Id);
    }

    [Fact]
    public void Takma_adin_anahtari_kullanici_adindan_turetilir()
    {
        // Anahtar yazanın dikkatine kalmaz: Username yazımı onu projeksiyonun kuralıyla türetir (boş ya da T'nin satırından
        // kopyalanmış eski bir anahtar yazılamaz).
        const string username = "  Ornek_Hesap ";
        var alias = new CustomerUsernameAlias { Username = username };

        alias.IdentityKey.Should().Be(WpfCustomerProjection.IdentityKeyOf(username)).And.Be("ornek_hesap");
        alias.Username.Should().Be(username, "ham ad kartta eski yazım olarak gösterilir");
    }

    private static LicenseDbContext Db(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

    private static UsernameAliasReader Reader(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<UsernameAliasReader>();

    private static (string Platform, string IdentityKey) Key(WpfCustomerProjection row) => (row.Platform, row.IdentityKey);

    /// <summary>Lisans; kiracı satırı gerekmez (InMemory yabancı anahtar denetlemez).</summary>
    private static async Task<Guid> LicenseAsync(LicenseDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = Guid.NewGuid(), LicenseKey = $"uf-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static async Task<WpfCustomerProjection> RowAsync(
        LicenseDbContext db, Guid licenseId, string username, string? phone = null, Guid? mergedInto = null)
    {
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = Platform, Username = username, Phone = phone,
            MergedIntoId = mergedInto, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static async Task<CustomerUsernameAlias> AliasAsync(
        LicenseDbContext db, WpfCustomerProjection wrong, Guid targetId, DateTimeOffset? removedAt = null)
    {
        // Anahtar Username'den türer; aramalar onu projeksiyonun anahtarıyla bulur.
        var alias = new CustomerUsernameAlias
        {
            Id = Guid.NewGuid(), LicenseId = wrong.LicenseId, Platform = wrong.Platform, Username = wrong.Username,
            SourceCustomerId = wrong.Id, TargetCustomerId = targetId, CreatedAt = DateTimeOffset.UtcNow,
            CreatedByCustomerId = Guid.NewGuid(), RemovedAt = removedAt,
        };
        db.CustomerUsernameAliases.Add(alias);
        await db.SaveChangesAsync();
        return alias;
    }
}
