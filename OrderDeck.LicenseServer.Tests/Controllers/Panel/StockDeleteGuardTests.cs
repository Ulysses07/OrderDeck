using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class StockDeleteGuardTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public StockDeleteGuardTests(ApiFactory factory) => _factory = factory;

    private sealed record Seed(HttpClient Client, Guid ProductId, Guid VariantId);

    /// <param name="withMovement">Varyanta bağlı bir stok hareketi yazılsın mı.</param>
    /// <param name="axisless">
    /// <c>true</c> ise kart eksensiz kurulur ve varyant, <c>BuildAutoVariant</c>
    /// ile aynı şekli alır: eksen değerleri boş, varyant kodu ürün kodunun aynısı.
    /// Eksen ekleme senaryosunun tam olarak bu şekle ihtiyacı var — değerli
    /// varyantta <c>axis-in-use</c> zaten devreye girer, stok kapısı hiç sınanmaz.
    /// </param>
    private async Task<Seed> SeedAsync(bool withMovement, bool axisless = false)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-GARD-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);

        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = license.Id,
            Code = "A1", Name = "Tişört", DefaultPrice = 100m,
            Axis1Name = axisless ? null : "Beden",
            Axis1Role = axisless ? null : AxisRole.Viewer,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Products.Add(product);

        var variant = new ProductVariant
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, ProductId = product.Id,
            Axis1Value = axisless ? null : "M",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.ProductVariants.Add(variant);

        if (withMovement)
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = license.Id,
                ProductId = product.Id, ProductVariantId = variant.Id,
                Quantity = 5, Reason = StockMovementReason.Entry,
                OccurredAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow
            });
        }

        await db.SaveChangesAsync();
        return new Seed(client, product.Id, variant.Id);
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
    }

    [Fact]
    public async Task Product_with_movements_cannot_be_deleted()
    {
        var s = await SeedAsync(withMovement: true);

        var resp = await s.Client.DeleteAsync($"/api/panel/products/{s.ProductId}");

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("product-has-stock-movements");
    }

    [Fact]
    public async Task Variant_with_movements_cannot_be_deleted()
    {
        var s = await SeedAsync(withMovement: true);

        var resp = await s.Client.DeleteAsync(
            $"/api/panel/products/{s.ProductId}/variants/{s.VariantId}");

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("variant-has-stock-movements");
    }

    [Fact]
    public async Task Eksensiz_IlkOtomatikGiris_VaryantSilinemez()
    {
        var s = await SeedAsync(withMovement: false, axisless: true);
        var entry = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 1 });
        entry.StatusCode.Should().Be(HttpStatusCode.Created);
        (await entry.Content.ReadFromJsonAsync<PanelStockController.StockBalanceDto>())!
            .ProductVariantId.Should().BeNull();

        var delete = await s.Client.DeleteAsync($"/api/panel/products/{s.ProductId}/variants/{s.VariantId}");

        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(delete)).Should().Be("variant-has-stock-movements");
    }

    [Fact]
    public async Task Eksensiz_IlkOtomatikSatis_VaryantSilinemez_V2YedekNetEksiBir()
    {
        var kit = await SalesCommandTestKit.CreateAsync(_factory, SalesSyncMode.Off);
        var session = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var created = await kit.Client.PostAsJsonAsync("/api/panel/products",
            new { name = "Çanta", defaultPrice = 100m });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = (await created.Content.ReadFromJsonAsync<PanelProductsController.ProductDto>())!;
        var variantId = product.Variants.Single().Id;
        var parent = OrderSyncV2Tests.NewItem(session) with { ProductId = product.Id, ProductVariantId = variantId };
        var backup = OrderSyncV2Tests.NewItem(session) with
        {
            IsBackupPromoted = true, IsTentativeBackup = true, ParentOrderId = parent.Id
        };

        async Task PushAsync(OrderSyncV2Tests.Item item)
        {
            using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
                new { orders = new[] { item }, catalogAware = true, replicaId = kit.OwnerReplicaId,
                    protocol = 2, seenMode = 0, format = 2 });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            result[0].GetProperty("status").GetString().Should().Be("applied");
        }

        // Asıldan önce gelen açık yedek, ürün bağını ancak onay sırasında alır.
        await PushAsync(backup);
        await PushAsync(parent);
        var open = await kit.OrderAsync(backup.Id);
        open.ProductId.Should().BeNull();
        open.ProductVariantId.Should().BeNull();
        (await kit.MovementsAsync(parent.Id)).Should().ContainSingle().Which.ProductVariantId.Should().BeNull();

        var delete = await kit.Client.DeleteAsync($"/api/panel/products/{product.Id}/variants/{variantId}");
        await PushAsync(parent with { CancelledAt = SalesCommandTestKit.StartedAt.AddHours(1) });
        await PushAsync(backup with { IsTentativeBackup = false });

        var confirmed = await kit.OrderAsync(backup.Id);
        var sales = await kit.MovementsAsync(parent.Id);
        var backups = await kit.MovementsAsync(backup.Id);
        using var assertions = new AssertionScope();
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        confirmed.IsTentativeBackup.Should().BeFalse();
        confirmed.ProductId.Should().Be(product.Id);
        confirmed.ProductVariantId.Should().Be(variantId);
        sales.Select(m => m.Quantity).Should().BeEquivalentTo(new[] { -1, 1 });
        backups.Should().ContainSingle(m => m.ProductId == product.Id && m.ProductVariantId == null && m.Quantity == -1);
        sales.Concat(backups).Sum(m => m.Quantity).Should().Be(-1);
    }

    [Fact]
    public async Task Eksenli_GenelHareket_HareketsizVaryantinSilinmesiniEngellemez()
    {
        var s = await SeedAsync(withMovement: false);
        (await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = (Guid?)null, quantity = 1 }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var delete = await s.Client.DeleteAsync($"/api/panel/products/{s.ProductId}/variants/{s.VariantId}");

        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Product_without_movements_is_still_deletable()
    {
        var s = await SeedAsync(withMovement: false);

        var resp = await s.Client.DeleteAsync($"/api/panel/products/{s.ProductId}");

        resp.StatusCode.Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.OK);
    }

    /// <summary>
    /// Eksensiz karta eksen eklemek, otomatik varyantı SİLİP yerine değerli
    /// varyantlar açmak demek. O varyantın defteri varsa silme Restrict FK'sına
    /// çarpar (InMemory'de zorlanmaz, SQL Server'da 500) — kapı 409'la önce
    /// kapanmalı.
    /// </summary>
    private static Task<HttpResponseMessage> PutAddAxisAsync(Seed s)
        => s.Client.PutAsJsonAsync($"/api/panel/products/{s.ProductId}", new
        {
            name = "Tişört",
            code = "A1",
            categoryId = (Guid?)null,
            defaultPrice = 100m,
            cost = (decimal?)null,
            shelfLocation = (string?)null,
            axis1Name = "Beden",
            axis1Role = 2,
            axis2Name = (string?)null,
            axis2Role = (int?)null,
        });

    [Fact]
    public async Task Axisless_product_with_movements_cannot_gain_an_axis()
    {
        var s = await SeedAsync(withMovement: true, axisless: true);

        var resp = await PutAddAxisAsync(s);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("axis-in-use-stock");
    }

    [Fact]
    public async Task Eksensiz_GenelHareket_EksenEklemeyiEngeller()
    {
        var s = await SeedAsync(withMovement: false, axisless: true);
        (await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = (Guid?)null, quantity = 5 }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var resp = await PutAddAxisAsync(s);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("axis-in-use-stock");
    }

    [Fact]
    public async Task Axisless_product_without_movements_can_still_gain_an_axis()
    {
        var s = await SeedAsync(withMovement: false, axisless: true);

        var resp = await PutAddAxisAsync(s);

        resp.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);
    }
}
