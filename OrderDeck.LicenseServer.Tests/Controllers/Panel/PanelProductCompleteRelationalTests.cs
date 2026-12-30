using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Licenses;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Controllers.Panel.PanelProductCompleteTests;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Tek ekran kayıt ucunun gerçek SQL Server'daki (RCSI açık) iddiaları: istek başına tek barkod ayırması, işlemin
/// içinde yazılan Giriş hareketlerinin masaüstü stok çekmesinde görünmesi. InMemory işlem, kilit ve benzersiz indeks
/// uygulamaz; bunlar burada kanıtlanır. Her sınıf örneği kendi veritabanını açar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelProductCompleteRelationalTests(SqlServerContainerFixture sql) : IAsyncLifetime
{
    private CompleteFactory _factory = null!;
    private Shop _shop = null!;

    public async Task InitializeAsync()
    {
        _factory = new CompleteFactory(await sql.CreateDatabaseAsync());
        using (var scope = _factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        _shop = await OpenShopAsync(_factory);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task YeniLisans_DortBeden_TekAyirma()
    {
        var productId = Guid.NewGuid();
        var resp = await _shop.Owner.PostAsJsonAsync(Complete, Bedenli(productId, ("S", 3), ("M", 5), ("L", 4), ("XL", 2)));
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.BarcodeCounters.AsNoTracking().SingleAsync(c => c.LicenseId == _shop.LicenseId)).Next.Should().Be(5);
        (await db.ProductVariants.AsNoTracking().Where(v => v.ProductId == productId).Select(v => v.Barcode).ToListAsync())
            .Should().BeEquivalentTo(Enumerable.Range(1, 4).Select(n => BarcodeAllocator.Format(n)));
    }

    [Fact]
    public async Task GirisSatirlari_MasaustuCekmesindeGorunur()
    {
        var (sized, plain) = (Guid.NewGuid(), Guid.NewGuid());
        var created = await (await _shop.Owner.PostAsJsonAsync(Complete, Bedenli(sized, ("S", 3), ("M", 0), ("L", 4)))).Content.ReadFromJsonAsync<JsonElement>(Web);
        (await _shop.Owner.PostAsJsonAsync(Complete, Bedensiz(plain, 6))).StatusCode.Should().Be(HttpStatusCode.Created);
        var ids = created.GetProperty("variants").EnumerateArray().ToDictionary(v => v.GetProperty("axis1Value").GetString()!, v => v.GetProperty("id").GetGuid());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var pull = new LicensesWpfStockPullController(db, new StockBalanceService(db), new Saat(DateTimeOffset.UtcNow.AddMinutes(2)))
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(TenantClaims.PrincipalType, "customer"), new Claim(TenantClaims.TenantCustomerId, _shop.CustomerId.ToString())])) } },
        };
        var page = (LicensesWpfStockPullController.StockBalancePullResponse)((OkObjectResult)await pull.BalancesSince(_shop.LicenseId, DateTimeOffset.UnixEpoch, Guid.Empty)).Value!;
        page.Balances.Should().BeEquivalentTo(new LicensesWpfStockPullController.StockBalancePullItem[] { new(sized, ids["S"], 3), new(sized, ids["L"], 4), new(plain, null, 6) });
    }

    /// <summary>Kayıt ucunun gerçek SQL fabrikası; sonraki görevler komut kapısını buraya ekler.</summary>
    private sealed class CompleteFactory(string connection) : RelationalApiFactory(connection);

    /// <summary>Sabit saat: stok çekmesinin 60 saniyelik kararlılık ufku testte beklenmeden geçilir.</summary>
    private sealed class Saat(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
