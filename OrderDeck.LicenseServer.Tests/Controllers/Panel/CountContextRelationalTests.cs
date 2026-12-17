using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;
using static OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

// Aynı satışları iki sağlayıcıda da gerçek orders/sync üzerinden gönder.
public abstract class CountContextCases
{
    protected abstract ApiFactory Factory { get; }

    private sealed record Row(Guid? ProductVariantId, int Quantity, int UnshippedCount, int UnknownShipmentCount);
    private sealed record Image(Guid ProductId, string Version, int UnshippedCount, int UnknownShipmentCount, Row[] Rows);

    private static async Task<Image> ReadAsync(Kit kit, Guid productId)
    {
        using var response = await kit.Client.GetAsync($"/api/panel/stock/count-context?productId={productId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var image = (await response.Content.ReadFromJsonAsync<Image>())!;
        image.ProductId.Should().Be(productId);
        image.Version.Should().NotBeNullOrEmpty();
        return image;
    }

    private static async Task SyncAsync(Kit kit, bool v2, params Item[] orders)
    {
        object body = v2
            ? new { orders, catalogAware = true, format = 2, replicaId = kit.OwnerReplicaId, protocol = 2, seenMode = 0 }
            : new { orders, catalogAware = true };
        using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync", body);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        if (v2)
        {
            var results = await response.Content.ReadFromJsonAsync<V2Result[]>();
            results.Should().HaveCount(orders.Length).And.OnlyContain(r => r.Status == "applied");
        }
    }

    private sealed record Sales(Kit Kit, Guid Product, Guid Medium, Guid Large, Guid Pending, Item Missing);

    private async Task<Sales> SeedSalesAsync()
    {
        var kit = await Kit.CreateAsync(Factory, SalesSyncMode.Off);
        var (product, medium) = await kit.SeedVariantAsync();
        var large = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = large, LicenseId = kit.LicenseId, ProductId = product, Axis1Value = "L",
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt
            });
            return Task.CompletedTask;
        });
        var other = await Kit.CreateAsync(Factory, SalesSyncMode.Off);
        var (_, foreignVariant) = await other.SeedVariantAsync();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var pending = await kit.SeedShipmentAsync(Guid.NewGuid().ToString("N"), ShipmentStatus.Pending, 200m, false);
        var shipped = await kit.SeedShipmentAsync(Guid.NewGuid().ToString("N"), ShipmentStatus.Shipped, 100m, false);

        Item Sale(Guid variant, Shipment? shipment = null)
        {
            var item = NewItem(session);
            return item with
            {
                ProductId = product, ProductVariantId = variant, ShipmentId = shipment?.Id,
                CustomerId = shipment?.CustomerId ?? item.CustomerId
            };
        }

        var cancelled = Sale(medium) with { CancelledAt = Kit.StartedAt.AddHours(1) };
        var backup = NewItem(session) with { IsBackupPromoted = true, ParentOrderId = cancelled.Id };
        var missing = Sale(medium) with { ShipmentId = Guid.NewGuid() };
        await SyncAsync(kit, true,
            Sale(medium), Sale(foreignVariant), Sale(medium, pending), Sale(large, pending),
            cancelled, backup, missing, Sale(large, shipped),
            Sale(large) with { IsBackupPromoted = true, IsTentativeBackup = true },
            Sale(medium) with { IsShippingFee = true }, NewItem(session));
        (await kit.OrderAsync(backup.Id)).ProductVariantId.Should().Be(medium);
        var legacy = Sale(large, shipped);
        await SyncAsync(kit, false, legacy);
        (await kit.OrderAsync(legacy.Id)).ShipmentId.Should().BeNull();
        // Siparişte katalog FK'si yok. Başka lisans aynı ürün kimliğini taşısa da görünmemeli.
        await SyncAsync(other, true, NewItem(null) with { ProductId = product, ProductVariantId = medium });
        return new Sales(kit, product, medium, large, pending.Id, missing);
    }

    [Fact]
    public async Task KargoBilgisi_V1VeV2_AyriSayilir()
    {
        var s = await SeedSalesAsync();
        var image = await ReadAsync(s.Kit, s.Product);
        image.UnshippedCount.Should().Be(5);
        image.UnknownShipmentCount.Should().Be(2);
        image.Rows.Should().BeEquivalentTo(new[]
        {
            new Row(null, -1, 1, 0), new Row(s.Medium, -4, 3, 1), new Row(s.Large, -3, 1, 1)
        });
        foreach (var status in new[] { ShipmentStatus.Held, ShipmentStatus.RecipientPays })
        {
            await SetStatusAsync(s.Kit, s.Pending, status);
            (await ReadAsync(s.Kit, s.Product)).Should().BeEquivalentTo(image);
        }
    }

    private static Task SetStatusAsync(Kit kit, Guid id, ShipmentStatus status) =>
        kit.WithDbAsync(async db =>
        {
            var shipment = await db.Shipments.SingleAsync(s => s.Id == id && s.LicenseId == kit.LicenseId);
            shipment.Status = status;
            shipment.UpdatedAt = DateTimeOffset.UtcNow;
            shipment.Version++;
            if (status == ShipmentStatus.Shipped) shipment.ShippedAt = shipment.UpdatedAt;
        });

    private static Task<List<StockMovement>> LedgerAsync(Kit kit, Guid productId) =>
        kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == kit.LicenseId && m.ProductId == productId).ToListAsync());

    private static async Task AssertStaleAsync(Kit kit, Image before)
    {
        var lines = before.Rows.Where(r => r.ProductVariantId.HasValue)
            .Select(r => new { r.ProductVariantId, countedQuantity = 10 }).ToArray();
        var moves = await LedgerAsync(kit, before.ProductId);
        using var single = await kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            before.ProductId, lines[0].ProductVariantId, countedQuantity = 10, expectedVersion = before.Version
        });
        using var full = await kit.Client.PostAsJsonAsync("/api/panel/stock/full-counts",
            new { before.ProductId, lines, expectedVersion = before.Version });
        foreach (var response in new[] { single, full })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        }
        (await LedgerAsync(kit, before.ProductId)).Select(m => m.Id).Should().BeEquivalentTo(moves.Select(m => m.Id));
    }

    [Fact]
    public async Task KargoDegisti_BakiyeAyni_SayimBayat()
    {
        var s = await SeedSalesAsync();
        var before = await ReadAsync(s.Kit, s.Product);
        before.UnshippedCount.Should().Be(5);
        before.UnknownShipmentCount.Should().Be(2);
        await SetStatusAsync(s.Kit, s.Pending, ShipmentStatus.Shipped);
        var after = await ReadAsync(s.Kit, s.Product);
        after.Rows.Select(r => r.Quantity).Should().Equal(before.Rows.Select(r => r.Quantity));
        after.UnshippedCount.Should().Be(3);
        after.UnknownShipmentCount.Should().Be(2);
        after.Version.Should().NotBe(before.Version);
        await AssertStaleAsync(s.Kit, before);

        // Geç gelen kargo, siparişe veya deftere dokunmadan yalnız bilinmeyen sayısını değiştirir.
        await s.Kit.WithDbAsync(db =>
        {
            db.Shipments.Add(new Shipment
            {
                Id = s.Missing.ShipmentId!.Value, LicenseId = s.Kit.LicenseId, CustomerId = s.Missing.CustomerId,
                Status = ShipmentStatus.Shipped, CreatedAt = Kit.StartedAt, ShippedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            return Task.CompletedTask;
        });
        var resolved = await ReadAsync(s.Kit, s.Product);
        resolved.UnshippedCount.Should().Be(3);
        resolved.UnknownShipmentCount.Should().Be(1);
        resolved.Version.Should().NotBe(after.Version);
        await AssertStaleAsync(s.Kit, after);
    }

    [Fact]
    public async Task V1SipariseV2Kargo_BagDurumuOncelikli()
    {
        var kit = await Kit.CreateAsync(Factory, SalesSyncMode.Off);
        var (product, variant) = await kit.SeedVariantAsync();
        var sale = NewItem(null) with { ProductId = product, ProductVariantId = variant };
        await SyncAsync(kit, false, sale);

        async Task<Image> CheckAsync(int unknown, int waiting)
        {
            (await kit.OrderAsync(sale.Id)).OriginReplicaId.Should().BeNull();
            var image = await ReadAsync(kit, product);
            image.UnknownShipmentCount.Should().Be(unknown);
            image.UnshippedCount.Should().Be(waiting);
            image.Rows.Should().Contain(new Row(variant, -1, waiting, unknown));
            return image;
        }

        var legacy = await CheckAsync(1, 0);
        var shipment = await kit.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Pending, 100m, false);
        await SyncAsync(kit, true, sale with { ShipmentId = shipment.Id });
        var pending = await CheckAsync(0, 1);
        pending.Version.Should().NotBe(legacy.Version);
        await AssertStaleAsync(kit, legacy);
        await SetStatusAsync(kit, shipment.Id, ShipmentStatus.Shipped);
        var shipped = await CheckAsync(0, 0);
        shipped.Version.Should().NotBe(pending.Version).And.NotBe(legacy.Version);
        await AssertStaleAsync(kit, pending);

        var other = await Kit.CreateAsync(Factory, SalesSyncMode.Off);
        var foreign = await other.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Shipped, 100m, false);
        foreach (var id in new[] { foreign.Id, Guid.NewGuid() })
        {
            await SyncAsync(kit, true, sale with { ShipmentId = id });
            (await kit.OrderAsync(sale.Id)).ShipmentId.Should().Be(id);
            await CheckAsync(1, 0);
        }
        (await LedgerAsync(kit, product)).Should().ContainSingle(m => m.Quantity == -1);
    }

    [Fact]
    public async Task IkiKargoAdedi_HedeftenDusulmez_BakiyeGeriDonseDeEskiSurumReddedilir()
    {
        var kit = await Kit.CreateAsync(Factory, SalesSyncMode.Off);
        var (product, variant) = await kit.SeedVariantAsync();
        (await kit.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = product, productVariantId = variant, quantity = 12 })).EnsureSuccessStatusCode();
        foreach (var v2 in new[] { false, true })
            await SyncAsync(kit, v2, NewItem(null) with { ProductId = product, ProductVariantId = variant });
        var before = await ReadAsync(kit, product);
        before.Rows.Should().Contain(new Row(variant, 10, 1, 1));

        Task<HttpResponseMessage> FullAsync(Image image) =>
            kit.Client.PostAsJsonAsync("/api/panel/stock/full-counts", new
            {
                image.ProductId, expectedVersion = image.Version,
                lines = new[] { new { productVariantId = variant, countedQuantity = 8 } }
            });
        (await FullAsync(before)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await FullAsync(before)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var eight = await ReadAsync(kit, product);
        eight.Rows.Should().Contain(new Row(variant, 8, 1, 1));
        (await FullAsync(eight)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = product, productVariantId = variant, countedQuantity = 10, expectedVersion = eight.Version
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var restored = await ReadAsync(kit, product);
        restored.Rows.Should().Equal(before.Rows);
        restored.Version.Should().NotBe(before.Version);
        await AssertStaleAsync(kit, before);
        (await LedgerAsync(kit, product)).Where(m => m.Reason == StockMovementReason.CountAdjustment)
            .Select(m => m.Quantity).Should().BeEquivalentTo(new[] { -2, 2 });
    }

    [Fact]
    public async Task SerbestSayim_OnVeDuzeltme()
    {
        var kit = await Kit.CreateAsync(Factory, SalesSyncMode.Off);
        var product = await kit.SeedProductAsync();
        var automatic = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = automatic, LicenseId = kit.LicenseId, ProductId = product,
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt
            });
            return Task.CompletedTask;
        });
        async Task EnterAsync(Guid productId, int quantity) =>
            (await kit.Client.PostAsJsonAsync("/api/panel/stock/entries", new { productId, quantity }))
                .StatusCode.Should().Be(HttpStatusCode.Created);
        Task<HttpResponseMessage> CountAsync(Image image) =>
            kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new
            {
                image.ProductId, countedQuantity = 10, expectedVersion = image.Version, note = "Giriş düzeltmesi"
            });

        await EnterAsync(product, 15);
        await SyncAsync(kit, true, Enumerable.Range(0, 5).Select(i => NewItem(null) with
        {
            ProductId = product, ProductVariantId = i == 0 ? automatic : null
        }).ToArray());
        var image = await ReadAsync(kit, product);
        image.Rows.Should().Equal(new Row(null, 10, 5, 0));
        image.UnshippedCount.Should().Be(5);
        (await CountAsync(image)).StatusCode.Should().Be(HttpStatusCode.OK);
        var ledger = await LedgerAsync(kit, product);
        ledger.Should().HaveCount(6).And.NotContain(m => m.Reason == StockMovementReason.CountAdjustment);
        ledger.Sum(m => m.Quantity).Should().Be(10);

        var other = await kit.SeedProductAsync();
        await EnterAsync(other, 100);
        var initial = await ReadAsync(kit, other);
        (await CountAsync(initial)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await CountAsync(initial)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CountAsync(await ReadAsync(kit, other))).StatusCode.Should().Be(HttpStatusCode.OK);
        var corrected = await LedgerAsync(kit, other);
        corrected.Should().HaveCount(2).And.ContainSingle(m => m.Reason == StockMovementReason.CountAdjustment
            && m.Quantity == -90 && m.Note == "Giriş düzeltmesi");
        corrected.Sum(m => m.Quantity).Should().Be(10);
    }
}

public sealed class CountContextTests(ApiFactory factory) : CountContextCases, IClassFixture<ApiFactory>
{
    protected override ApiFactory Factory => factory;
}

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CountContextRelationalTests(SqlServerContainerFixture sql) : CountContextCases, IAsyncLifetime
{
    private RelationalApiFactory _factory = null!;
    protected override ApiFactory Factory => _factory;

    public async Task InitializeAsync()
    {
        _factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();
}
