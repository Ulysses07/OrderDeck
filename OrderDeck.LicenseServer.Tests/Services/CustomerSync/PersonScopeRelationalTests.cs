using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.PersonBalanceTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// <see cref="PersonScopeReader"/> gerçek SQL Server'da (spec 2026-12-21 §8): <c>List.Contains</c> parametreli
/// koleksiyona çevrilir, <c>GroupId</c> BIN2 harmanında SQL'de daraltılır ve kesin eşitlik bellekte ordinal kurulur
/// (sondaki boşluk '=' ile yutulur, bellekte ayrılır), <c>hold</c> okuması <c>HOLDLOCK</c> ipucuyla birleşir, 1000'i
/// aşan Id listeleri parçalanır. Aynı fikstür InMemory'de de kurulur, iki sonuç eşit olmalı. Canlı yayın sırasında
/// ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PersonScopeRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;

    public PersonScopeRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() => _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static string N(Guid id) => id.ToString("N");

    /// <summary>Olay fikstürünün Id'leri: iki fabrikada aynı Id'lerle kurulur ki sonuçlar doğrudan karşılaştırılsın.</summary>
    private sealed record Fixture(string Group, string Phone, Guid A, Guid B, Guid Copy, Guid Purged, Guid Spaced, Guid Other)
    {
        public static Fixture New() => new(Kit.NewGroup(), TestPhone.NewE164(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    }

    private static WpfCustomerProjection Row(Kit kit, Guid id, string? groupId, string? phone = null,
        bool purged = false, Guid? mergedInto = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new WpfCustomerProjection
        {
            Id = id, LicenseId = kit.LicenseId, Platform = "youtube", Username = $"p{Guid.NewGuid():N}",
            GroupId = groupId, Phone = phone, UpdatedAt = now, MergedIntoId = mergedInto,
            PurgedAt = purged ? now.AddMinutes(-30) : null,
        };
    }

    /// <summary>A: form satırı, telefonlu. B: sohbet satırı, telefonsuz. Kopya → B. Silinmiş üye aynı grupta.
    /// Sondaki boşlukla ayrılan numara başka kişidir. Başka bir grupsuz kayıt.</summary>
    private static Task SeedAsync(Kit kit, Fixture f) => kit.Sales.WithDbAsync(db =>
    {
        db.WpfCustomerProjections.AddRange(
            Row(kit, f.A, f.Group, f.Phone),
            Row(kit, f.B, f.Group),
            Row(kit, f.Copy, f.Group, mergedInto: f.B),
            Row(kit, f.Purged, f.Group, purged: true),
            Row(kit, f.Spaced, f.Group + " "),
            Row(kit, f.Other, null));
        return Task.CompletedTask;
    });

    private sealed record Observed(
        string CanonicalKey, IReadOnlyList<string> OrderKeys, IReadOnlyList<string> ActionMembers,
        IReadOnlyList<string> ActionOrderKeys, string Representative, string MemberKey, string ScopeKey,
        IReadOnlyList<Guid> MemberIds, string? MemberOfCopy);

    private static Observed Observe(PersonScope s, Fixture f) => new(
        s.CanonicalKey, s.OrderKeys.Order(StringComparer.Ordinal).ToList(),
        s.ActionMembers.Order(StringComparer.Ordinal).ToList(), s.ActionOrderKeys.Order(StringComparer.Ordinal).ToList(),
        s.Representative, s.MemberKey, s.ScopeKey, s.Members.Select(m => m.Id).Order().ToList(), s.MemberOf(N(f.Copy)));

    private static async Task<(List<Observed> Scopes, IReadOnlyDictionary<Guid, Guid> Representatives)> RunAsync(
        ApiFactory factory, Kit kit, Fixture f)
    {
        using var scope = factory.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<PersonScopeReader>();
        var scopes = new List<Observed>();
        foreach (var key in new[] { N(f.A), N(f.B), N(f.Copy), N(f.Purged), N(f.Spaced), N(f.Other) })
        {
            scopes.Add(Observe(await reader.ReadAsync(kit.LicenseId, key, default), f));
            scopes.Add(Observe(await reader.ReadAsync(kit.LicenseId, key, default, hold: true), f));
        }
        var reps = await reader.RepresentativesAsync(kit.LicenseId, [f.A, f.B, f.Purged, f.Spaced, f.Other], default);
        return (scopes, reps);
    }

    [Fact]
    public async Task ReadAsync_ve_RepresentativesAsync_gercek_SQL_de_cevrilir_ve_ayni_sonucu_verir()
    {
        var f = Fixture.New();
        var sqlKit = await Kit.CreateAsync(_factory);
        await SeedAsync(sqlKit, f);
        using var memory = new ApiFactory();
        var memoryKit = await Kit.CreateAsync(memory);
        await SeedAsync(memoryKit, f);

        var sql = await RunAsync(_factory, sqlKit, f);
        var inMemory = await RunAsync(memory, memoryKit, f);

        sql.Scopes.Should().BeEquivalentTo(inMemory.Scopes, o => o.WithStrictOrdering());
        sql.Representatives.Should().BeEquivalentTo(inMemory.Representatives);

        var fromA = sql.Scopes[0];
        fromA.OrderKeys.Should().BeEquivalentTo([N(f.A), N(f.B), N(f.Copy), N(f.Purged)]);
        fromA.OrderKeys.Should().NotContain(N(f.Spaced), "sondaki boşluk SQL'de yutulur, bellekte ordinal ayrılır");
        fromA.Representative.Should().Be(N(f.A));
        fromA.MemberOfCopy.Should().Be(N(f.B));
        sql.Representatives[f.Purged].Should().Be(f.A);
        sql.Representatives[f.Spaced].Should().Be(f.Spaced);
        sql.Representatives[f.Other].Should().Be(f.Other);
    }

    [Fact]
    public async Task Bin_iki_yuz_uyeli_grup_parcalanarak_okunur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var g = Kit.NewGroup();
        var ids = Enumerable.Range(0, 1200).Select(_ => Guid.NewGuid()).ToList();
        await kit.Sales.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.AddRange(ids.Select(id => Row(kit, id, g)));
            return Task.CompletedTask;
        });

        using var scope = _factory.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<PersonScopeReader>();
        var person = await reader.ReadAsync(kit.LicenseId, N(ids[700]), default, hold: true);
        var reps = await reader.RepresentativesAsync(kit.LicenseId, ids, default);

        person.OrderKeys.Should().HaveCount(1200);
        person.ActionMembers.Should().HaveCount(1200);
        var expected = ids.Select(N).Order(StringComparer.Ordinal).First();
        person.Representative.Should().Be(expected, "telefonsuz canlı üyelerde küçük Id");
        reps.Should().HaveCount(1200);
        reps.Values.Distinct().Should().Equal(Guid.ParseExact(expected, "N"));
    }
}
