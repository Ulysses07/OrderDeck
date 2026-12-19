using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;
using LinkItem = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesBackfillTests.LinkItem;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// İptal anında kargo bağının bilinirliği (iade planı 2026-12-16 G14), gerçek SQL Server'da. İade kuralı açılmış
/// lisansta (<see cref="License.StockCancellationEnabledAt"/> dolu) yazıcı kabul ettiği birleşik durumdan iptalin
/// kargo kararını verir ve defterin farkını aynı yazımda yazar: kargodan önce +1, Shipped iken ve karar beklerken artış
/// yok. Eksik v1 alanı bağsızlık kanıtı değildir; bekleyen karar sonradan gelen bağ, kaynak kopya ya da dosyayla bir kez
/// çözülür. Damga boşken stok tabanının davranışı sürer. Satırlar Mod Off lisansta, oturumsuz gelir (kargo bağını v2 ve
/// geri doldurma yazar); test verisi koşumda üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class StockCancellationRelationalTests(SqlServerContainerFixture sql) : IAsyncLifetime
{
    private static readonly DateTimeOffset SoldAt = Kit.StartedAt.AddMinutes(10);
    private static readonly DateTimeOffset CancelledAt = Kit.StartedAt.AddHours(1);

    private CancellationFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new CancellationFactory(await sql.CreateDatabaseAsync());
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>
    /// Katalog bilen v1 iptali kaynak kopyası ve bağı olmayan siparişte bekler (<see cref="StockCancellation.AwaitingLink"/>):
    /// +1 yazılmaz, tekrarda da. Aynı siparişe geri doldurmayla kargolanmış dosyanın bağı gelince karar
    /// <see cref="StockCancellation.AfterShipment"/> olur, net −1 kalır; iki turda hareket sayısı sabittir. Damgası boş
    /// lisansta aynı v1 iptali bugünkü gibi hemen +1 yazar ve sınıf boş kalır.
    /// </summary>
    [Fact]
    public async Task V1_Aware_Iptal_ShippedBackfill_IkiTekrar()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var product = await SeedStockAsync(kit, 5);
        var sold = Sold(product);
        await PushV1Async(kit, sold);
        (await BalanceAsync(kit, product)).Should().Be(4, "ön koşul: satış düştü");

        var cancelled = sold with { CancelledAt = CancelledAt, CancelReason = "customer" };
        for (var round = 0; round < 2; round++)
        {
            await PushV1Async(kit, cancelled);
            var waiting = await kit.OrderAsync(sold.Id);
            waiting.StockCancellation.Should().Be(StockCancellation.AwaitingLink, "eksik v1 alanı bağsızlık kanıtı değil");
            waiting.OriginReplicaId.Should().BeNull();
            (await BalanceAsync(kit, product)).Should().Be(4, "kargo bağı bilinmeden +1 yazılmaz");
            (await kit.MovementsAsync(sold.Id)).Should().ContainSingle();
        }

        var replica = Guid.NewGuid();
        var shipment = await kit.SeedShipmentAsync(sold.CustomerId, ShipmentStatus.Shipped, sold.Price, derived: true);
        for (var round = 0; round < 2; round++)
        {
            var before = await kit.OrderAsync(sold.Id);
            var result = await BackfillAsync(kit, replica, [cancelled], [new LinkItem(shipment.Id, [sold.Id])]);
            var linked = await kit.OrderAsync(sold.Id);
            linked.ShipmentId.Should().Be(shipment.Id);
            linked.OriginReplicaId.Should().Be(replica);
            linked.StockCancellation.Should().Be(StockCancellation.AfterShipment);
            linked.SyncVersion.Should().Be(round == 0 ? before.SyncVersion + 1 : before.SyncVersion);
            result.Orders.Single().Version.Should().Be(linked.SyncVersion);
            (await BalanceAsync(kit, product)).Should().Be(4, "ürün müşteride: fiziksel dönüşe dek net −1");
            (await kit.MovementsAsync(sold.Id)).Should().ContainSingle("iki turda hareket sayısı sabit");
        }

        // Damga boşken stok tabanı: v1 iptali hemen +1.
        var legacy = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        var legacyProduct = await SeedStockAsync(legacy, 5);
        var legacySold = Sold(legacyProduct);
        await PushV1Async(legacy, legacySold);
        await PushV1Async(legacy, legacySold with { CancelledAt = CancelledAt, CancelReason = "customer" });
        (await legacy.OrderAsync(legacySold.Id)).StockCancellation.Should().BeNull();
        (await BalanceAsync(legacy, legacyProduct)).Should().Be(5);
        (await legacy.MovementsAsync(legacySold.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
    }

    /// <summary>
    /// v2 eklemesi kaynak kopyayı yazar: gerçekten bağsız satışın ve açık (Pending) dosyadaki satışın iptali kargodan
    /// öncedir, +1 hemen yazılır ve net 0 olur; tekrarda hareket sayısı değişmez. İlk gelişinde iptalli bağsız v2 eklemesi
    /// boş defterden hareketsiz kalır.
    /// </summary>
    [Fact]
    public async Task V2_BilinenBagsiz_HemenSifir()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var product = await SeedStockAsync(kit, 5);
        var replica = Guid.NewGuid();
        var loose = Sold(product);
        var open = await kit.SeedShipmentAsync(loose.CustomerId, ShipmentStatus.Pending, 100m, derived: false);
        var linked = Sold(product) with { CustomerId = loose.CustomerId, ShipmentId = open.Id };
        await PushV2Async(kit, replica, loose, linked);
        (await BalanceAsync(kit, product)).Should().Be(3, "ön koşul: iki satış düştü");
        (await kit.OrderAsync(linked.Id)).ShipmentId.Should().Be(open.Id, "ön koşul: mod Off'ta v2 bağı yazar");

        for (var round = 0; round < 2; round++)
        {
            await PushV2Async(kit, replica,
                loose with { CancelledAt = CancelledAt, CancelReason = "customer" },
                linked with { CancelledAt = CancelledAt, CancelReason = "customer" });
            foreach (var id in new[] { loose.Id, linked.Id })
            {
                (await kit.OrderAsync(id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
                (await kit.MovementsAsync(id)).Select(m => (m.Quantity, m.Reason)).Should()
                    .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
            }
            (await BalanceAsync(kit, product)).Should().Be(5);
        }

        var fresh = Sold(product) with { CancelledAt = CancelledAt, CancelReason = "customer" };
        await PushV2Async(kit, replica, fresh);
        (await kit.OrderAsync(fresh.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await kit.MovementsAsync(fresh.Id)).Should().BeEmpty();
        (await BalanceAsync(kit, product)).Should().Be(5);
    }

    /// <summary>
    /// Önce iptal (açık dosya, +1), sonra dosya Shipped: verilmiş karar sabittir; push ve geri doldurma tekrarında net 0
    /// kalır. Geri alma yalnız daha önce +1 yazılmışsa satışı yeniden düşer: kargo sonrası iptalin geri alınması hareket
    /// yazmaz. İade kuralından önce kabul edilmiş sınıfsız eski iptalin toplamı ve hareketleri değişmez.
    /// </summary>
    [Fact]
    public async Task OnceIptal_SonraShipped_TekrarSifir()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var product = await SeedStockAsync(kit, 5);
        var replica = Guid.NewGuid();

        // Kural açılmadan iptal edilmiş eski satış: −1 ve +1, sınıf boş.
        var old = Sold(product);
        await PushV1Async(kit, old);
        var oldCancelled = old with { CancelledAt = CancelledAt, CancelReason = "customer" };
        await PushV1Async(kit, oldCancelled);
        (await kit.MovementsAsync(old.Id)).Should().HaveCount(2, "ön koşul: eski kural +1 yazdı");
        await EnableAsync(kit);

        var customer = Guid.NewGuid().ToString("N");
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 100m, derived: false);
        var first = Sold(product) with { CustomerId = customer, ShipmentId = file.Id };
        await PushV2Async(kit, replica, first);
        var firstCancelled = first with { CancelledAt = CancelledAt, CancelReason = "customer" };
        await PushV2Async(kit, replica, firstCancelled);
        (await kit.OrderAsync(first.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await BalanceAsync(kit, product)).Should().Be(5);

        await kit.WithDbAsync(async db =>
        {
            var shipment = await db.Shipments.SingleAsync(s => s.Id == file.Id);
            shipment.Status = ShipmentStatus.Shipped;
            shipment.ShippedAt = CancelledAt.AddHours(1);
        });
        for (var round = 0; round < 2; round++)
        {
            await PushV2Async(kit, replica, firstCancelled);
            await PushV1Async(kit, oldCancelled);
            await BackfillAsync(kit, replica, [firstCancelled, oldCancelled], []);
            (await kit.OrderAsync(first.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment,
                "sonradan Shipped olan dosya verilmiş kararı değiştirmez");
            (await kit.OrderAsync(old.Id)).StockCancellation.Should().BeNull("eski iptal toplu düzeltilmez");
            (await kit.MovementsAsync(first.Id)).Should().HaveCount(2);
            (await kit.MovementsAsync(old.Id)).Should().HaveCount(2);
            (await BalanceAsync(kit, product)).Should().Be(5);
        }

        // Kargodan sonra iptal: artış yok; geri alma da hareket yazmaz.
        var late = Sold(product) with { CustomerId = customer, ShipmentId = file.Id };
        await PushV2Async(kit, replica, late);
        await PushV2Async(kit, replica, late with { CancelledAt = CancelledAt, CancelReason = "customer" });
        (await kit.OrderAsync(late.Id)).StockCancellation.Should().Be(StockCancellation.AfterShipment);
        (await BalanceAsync(kit, product)).Should().Be(4);
        await PushV2Async(kit, replica, late);
        (await kit.OrderAsync(late.Id)).StockCancellation.Should().BeNull("geri alma kararı temizler");
        (await kit.MovementsAsync(late.Id)).Should().ContainSingle("+1 yazılmamıştı, geri alma düşmez");

        // Kargodan önceki iptalin geri alınması +1'i geri sarar.
        await PushV2Async(kit, replica, first);
        (await kit.OrderAsync(first.Id)).StockCancellation.Should().BeNull();
        (await kit.MovementsAsync(first.Id)).Select(m => m.Quantity).Should().Equal(-1, 1, -1);
        (await BalanceAsync(kit, product)).Should().Be(3);
    }

    /// <summary>
    /// v1 iptali bağ bilinmediği için bekler (net −1). Katalog bilen geri doldurma siparişin kopyasını yazınca
    /// bağsızlık ilk kez doğrulanır: ekleme olmadan tek +1 (<see cref="StockMovementReason.CancelReturn"/>), sürüm bir
    /// kez ilerler ve yanıta son sürüm girer. Tekrarda hareket sayısı ve sürüm sabittir.
    /// </summary>
    [Fact]
    public async Task AwaitingLink_BagsizBackfill_TekFark()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var product = await SeedStockAsync(kit, 5);
        var sold = Sold(product);
        await PushV1Async(kit, sold);
        var cancelled = sold with { CancelledAt = CancelledAt, CancelReason = "customer" };
        await PushV1Async(kit, cancelled);
        var waiting = await kit.OrderAsync(sold.Id);
        waiting.StockCancellation.Should().Be(StockCancellation.AwaitingLink);
        (await BalanceAsync(kit, product)).Should().Be(4);

        var replica = Guid.NewGuid();
        var first = await BackfillAsync(kit, replica, [cancelled], []);
        first.Orders.Single().Should().BeEquivalentTo(new { sold.Id, Status = "filled", Version = waiting.SyncVersion + 1 });
        var resolved = await kit.OrderAsync(sold.Id);
        resolved.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        resolved.OriginReplicaId.Should().Be(replica);
        resolved.SyncVersion.Should().Be(waiting.SyncVersion + 1);
        (await kit.MovementsAsync(sold.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
        (await BalanceAsync(kit, product)).Should().Be(5);

        var again = await BackfillAsync(kit, replica, [cancelled], []);
        again.Orders.Single().Should().BeEquivalentTo(new { sold.Id, Status = "unchanged", Version = resolved.SyncVersion });
        (await kit.OrderAsync(sold.Id)).SyncVersion.Should().Be(resolved.SyncVersion);
        (await kit.MovementsAsync(sold.Id)).Should().HaveCount(2);
        (await BalanceAsync(kit, product)).Should().Be(5);
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static Item Sold(Guid product) =>
        OrderSyncV2Tests.NewItem(null) with { ProductId = product, AddedAt = SoldAt, PrintedAt = SoldAt.AddMinutes(1) };

    /// <summary>Lisansın iade kuralını açar (G38'in tek yazımının yerine).</summary>
    private static Task EnableAsync(Kit kit) => kit.WithDbAsync(async db =>
        (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
            DateTimeOffset.UtcNow.AddMinutes(-1));

    /// <summary>Katalogda bir ürün ve mal kabulüyle <paramref name="quantity"/> adet stok.</summary>
    private static async Task<Guid> SeedStockAsync(Kit kit, int quantity)
    {
        var product = await kit.SeedProductAsync();
        await kit.WithDbAsync(db =>
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(),
                LicenseId = kit.LicenseId,
                ProductId = product,
                Quantity = quantity,
                Reason = StockMovementReason.Entry,
                OccurredAt = Kit.StartedAt,
                CreatedAt = Kit.StartedAt,
            });
            return Task.CompletedTask;
        });
        return product;
    }

    private static Task<int> BalanceAsync(Kit kit, Guid product) => kit.ReadDbAsync(db => db.StockMovements
        .Where(m => m.LicenseId == kit.LicenseId && m.ProductId == product).SumAsync(m => m.Quantity));

    /// <summary>Kopya kimliği göndermeyen, katalog bilen güncel v1 istemci (iade kuralının sürüm kapısı, G15).</summary>
    private static async Task PushV1Async(Kit kit, params Item[] orders)
    {
        using var response = await kit.SendToAsync(
            $"/api/v1/licenses/{kit.LicenseId}/orders/sync", new { orders, catalogAware = true });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task PushV2Async(Kit kit, Guid replica, params Item[] orders)
    {
        using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
            new { orders, catalogAware = true, replicaId = replica, protocol = 2, seenMode = 0, format = 2 });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var rows = await response.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>();
        rows!.Should().OnlyContain(r => r.Status == "applied");
    }

    private static async Task<SalesBackfillTests.BackfillResult> BackfillAsync(
        Kit kit, Guid replica, Item[] orders, LinkItem[] links)
    {
        using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/sales/backfill",
            SalesBackfillTests.Body(replica, [], orders, links, catalogAware: true));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<SalesBackfillTests.BackfillResult>())!;
    }

    private sealed class CancellationFactory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            [OrderReturnsConfiguredApiFactory.ConfigKey] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };
    }
}
