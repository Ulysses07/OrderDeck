using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Ret kodunun gerçek SQL Server'daki davranışı. InMemory ne tekil indeksi
/// ne de karşılaştırma kuralını uygular; ikisi de ancak burada görünür.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class SmsOptOutCodeRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;

    public SmsOptOutCodeRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
        => _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Buyuk_kucuk_harf_farkli_kodlar_ayri_satir()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);

        var lower = "a" + SmsOptOutSeed.NewCode()[1..].ToLowerInvariant();
        var upper = lower.ToUpperInvariant();
        await SmsOptOutSeed.CampaignAsync(db, license,
            [(TestPhone.NewE164(), lower), (TestPhone.NewE164(), upper)]);

        var found = await db.SmsCampaignRecipients.AsNoTracking()
            .Where(r => r.OptOutCode == lower)
            .ToListAsync();
        found.Should().ContainSingle("harf duyarsız karşılaştırma iki satırı birden döndürürdü")
            .Which.OptOutCode.Should().Be(lower);
    }

    [Fact]
    public async Task Ayni_kod_ikinci_kez_yazilamaz()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var code = SmsOptOutSeed.NewCode();
        await SmsOptOutSeed.CampaignAsync(db, license, TestPhone.NewE164(), code: code);

        var act = () => SmsOptOutSeed.CampaignAsync(db, license, TestPhone.NewE164(), code: code);

        await act.Should().ThrowAsync<DbUpdateException>(
            "aynı kod iki alıcıya giderse biri ötekinin iznini kapatabilir");
    }
}
