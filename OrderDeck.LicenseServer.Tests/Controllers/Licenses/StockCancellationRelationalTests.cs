using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.Shared.Sales;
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

    private const string OldAgent = "OrderDeck-WPF/0.9.10";

    private CancellationFactory _factory = null!;
    private string _connection = null!;

    public async Task InitializeAsync()
    {
        _connection = await sql.CreateDatabaseAsync();
        _factory = new CancellationFactory(_connection);
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public Task ModOnAcilisi_EskiKuyruk_SirasiBelirsizIptalinBagiVeKarariKorunur() =>
        BelirsizIptalAsync(_factory);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task ModOnAcilisi_MevcutHeld_GeriAlSevkEtYenidenIptal(bool sameSecond, bool legacy) =>
        AcilistaYenidenIptalAsync(_factory, sameSecond, legacy);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NormalGeriAlma_TekrardaFiyatVeIptalKararlariAyridir(bool priceCommand) =>
        MakbuzFiyatiAsync(_factory, priceCommand);

    [Fact]
    public Task DamgaliIptal_KayipGeriAlmaOnayi_SevkOncesiIptalStoguGeriVerir() =>
        DamgaliIptalTekrariAsync(_factory, normalFirst: true, beforeShipment: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DamgaliIptal_AraGeriAlmaTekrari_IlkOnayiDondurur(bool normalFirst) =>
        DamgaliIptalTekrariAsync(_factory, normalFirst);

    internal static async Task MakbuzFiyatiAsync(ApiFactory factory, bool priceCommand)
    {
        const string agent = "OrderDeck-WPF/0.9.16";
        var kit = await Kit.CreateAsync(factory);
        await EnableAsync(kit);
        var owner = kit.OwnerReplicaId;
        await kit.SeedReplicaAsync(owner, DateTimeOffset.UtcNow.AddDays(-2));
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var sale = Sold(await SeedStockAsync(kit, 5)) with { SessionId = session, Price = 1000m };
        var file = await kit.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Held, sale.Price, derived: true, createdAt: SoldAt);
        sale = sale with { ShipmentId = file.Id };
        async Task<OrderSyncV2Tests.V2Result> SendAsync(Item item)
        {
            using var response = await SendV2Async(kit, owner, agent, item);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!.Single();
        }
        await SendAsync(sale);
        if (!priceCommand)
            await SendAsync(sale with { CancelledAt = CancelledAt, CancelReason = "customer", CancelledBeforeShipment = true });
        var before = await kit.OrderAsync(sale.Id);
        var command = priceCommand
            ? kit.SetCodePrice(Guid.NewGuid(), session, null, 800m, [before], [sale.Id])
            : kit.Uncancel(Guid.NewGuid(), before);
        using var result = await kit.SendAsync(command, agent);
        result.StatusCode.Should().Be(HttpStatusCode.OK, await result.Content.ReadAsStringAsync());

        var undo = sale with { BaseVersion = before.SyncVersion, UndoOperationId = Guid.NewGuid() };
        var lost = await SendAsync(undo);
        var retry = await SendAsync(undo with { ReplayUndo = !priceCommand });
        retry.Version.Should().Be(lost.Version);
        retry.CancelAccepted.Should().Be(priceCommand);
        retry.UndoReceiptOnly.Should().Be(priceCommand);
        if (priceCommand)
        {
            retry.IgnoredUnits.Should().Equal("price");
            retry.Current!.Price.Should().Be(800m);
        }
        else
        {
            retry.Current!.CancelledAt.Should().BeNull();
            var edit = await SendAsync(undo with { UndoOperationId = Guid.NewGuid(), Price = 800m,
                PaidPrice = 1000m, PriceCorrectedAt = DateTimeOffset.UtcNow });
            edit.Status.Should().Be("applied");
            edit.CancelAccepted.Should().BeFalse("fiyat kabul edilse de damgalı iptal birimi yazılamaz");
        }

        var held = await kit.ShipmentAsync(file.Id);
        using var ship = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", held.Version), agent);
        ship.StatusCode.Should().Be(HttpStatusCode.OK, await ship.Content.ReadAsStringAsync());
        var saved = await kit.OrderAsync(sale.Id);
        saved.CancelledAt.Should().BeNull();
        (await kit.ShipmentAsync(file.Id)).CumulativeAmount.Should().Be(800m);
        ReturnPricing.EligibleAmount(saved).Should().Be(800m);
    }

    internal static async Task DamgaliIptalTekrariAsync(ApiFactory factory, bool normalFirst, bool beforeShipment = false)
    {
        const string agent = "OrderDeck-WPF/0.9.16";
        var kit = await Kit.CreateAsync(factory);
        await EnableAsync(kit);
        var owner = kit.OwnerReplicaId;
        await kit.SeedReplicaAsync(owner, DateTimeOffset.UtcNow.AddDays(-2));
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var product = await SeedStockAsync(kit, 5);
        var sale = Sold(product) with { SessionId = session, Price = 1000m };
        var file = await kit.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Held, sale.Price, derived: true, createdAt: SoldAt);
        sale = sale with { ShipmentId = file.Id };
        async Task<OrderSyncV2Tests.V2Result> SendAsync(Item item, Guid replica)
        {
            using var response = await SendV2Async(kit, replica, agent, item);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!.Single();
        }
        await SendAsync(sale, owner);
        using var cancel = await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "customer", await kit.OrderAsync(sale.Id)), agent);
        cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        var before = await kit.OrderAsync(sale.Id);
        before.CancelSetAt.Should().NotBeNull();
        (await BalanceAsync(kit, product)).Should().Be(5);
        await kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
            license.SalesSyncMode = SalesSyncMode.Off;
            license.SalesSyncModeChangedAt = DateTimeOffset.UtcNow;
        });

        var undo = sale with { BaseVersion = before.SyncVersion, ReplayUndo = true, UndoOperationId = Guid.NewGuid() };
        var lost = await SendAsync(undo with { ReplayUndo = !normalFirst }, owner);
        lost.CancelAccepted.Should().BeTrue();
        if (normalFirst)
        {
            var retry = await SendAsync(undo with { ReplayUndo = false, Price = 800m }, owner);
            retry.UndoReceiptOnly.Should().BeTrue();
            retry.Version.Should().Be(lost.Version);
            (await kit.OrderAsync(sale.Id)).Price.Should().Be(1000m);
        }
        var repeated = await SendAsync(undo, owner);
        repeated.CancelAccepted.Should().BeTrue("damgalı geri alma aynı işlemin tekrarı");
        repeated.Version.Should().Be(lost.Version);
        (await kit.OrderAsync(sale.Id)).SyncVersion.Should().Be(lost.Version!.Value);
        if (beforeShipment)
        {
            var remaining = sale with { Id = Guid.NewGuid(), ProductId = null, Price = 100m };
            (await SendAsync(remaining, owner)).Status.Should().Be("applied");
            var cancelAgain = sale with { BaseVersion = repeated.Version, CancelledAt = DateTimeOffset.UtcNow,
                CancelReason = "customer", CancelledBeforeShipment = true };
            (await SendAsync(cancelAgain, owner)).CancelAccepted.Should().BeTrue();
            (await kit.OrderAsync(sale.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
            (await BalanceAsync(kit, product)).Should().Be(5);
            await kit.WithDbAsync(async db =>
            {
                var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
                license.SalesSyncMode = SalesSyncMode.On;
                license.SalesSyncModeChangedAt = DateTimeOffset.UtcNow;
            });
            using var shipping = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/shipments/sync", new
            {
                shipments = new[] { new { file.Id, sale.CustomerId, status = "shipped", cumulativeAmount = remaining.Price,
                    createdAt = SoldAt, heldAt = SoldAt, shippedAt = DateTimeOffset.UtcNow } },
                replicaId = owner, protocol = 2, seenMode = 0,
            }, agent);
            shipping.StatusCode.Should().Be(HttpStatusCode.OK, await shipping.Content.ReadAsStringAsync());
            (await kit.OrderAsync(sale.Id)).ShipmentId.Should().BeNull();
            (await kit.OrderAsync(remaining.Id)).ShipmentId.Should().Be(file.Id);
            (await kit.ShipmentAsync(file.Id)).CumulativeAmount.Should().Be(remaining.Price);
            (await BalanceAsync(kit, product)).Should().Be(5);
            (await kit.MovementsAsync(sale.Id)).Should().HaveCount(4);
            return;
        }
        var shippedAt = DateTimeOffset.UtcNow;
        using var ship = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/shipments/sync", new
        {
            shipments = new[] { new { file.Id, sale.CustomerId, status = "shipped", cumulativeAmount = sale.Price,
                createdAt = SoldAt, heldAt = SoldAt, shippedAt } },
            replicaId = owner, protocol = 2, seenMode = 0,
        }, agent);
        ship.StatusCode.Should().Be(HttpStatusCode.OK, await ship.Content.ReadAsStringAsync());
        var last = sale with { BaseVersion = repeated.Version, CancelledAt = shippedAt.AddSeconds(1),
            CancelReason = "customer", CancelledAfterShipment = true };
        (await SendAsync(last, owner)).Status.Should().Be("applied");
        var saved = await kit.OrderAsync(sale.Id);
        saved.StockCancellation.Should().Be(StockCancellation.AfterShipment);
        ReturnPricing.EligibleAmount(saved).Should().Be(0m);
        (await BalanceAsync(kit, product)).Should().Be(4);
        (await kit.MovementsAsync(sale.Id)).Should().HaveCount(3);

        // Aynı kimlik başka kopyaya yetki vermez. Yeni bir komut da eski yanıtın sürümünü değiştiremez.
        (await SendAsync(undo, kit.ReplicaId)).CancelAccepted.Should().BeFalse();
        await kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
            license.SalesSyncMode = SalesSyncMode.On;
            license.SalesSyncModeChangedAt = DateTimeOffset.UtcNow;
        });
        using var other = await kit.SendAsync(kit.Uncancel(Guid.NewGuid(), await kit.OrderAsync(sale.Id)), agent);
        other.StatusCode.Should().Be(HttpStatusCode.OK, await other.Content.ReadAsStringAsync());
        var active = await kit.OrderAsync(sale.Id);
        var late = await SendAsync(undo, owner);
        late.CancelAccepted.Should().BeTrue();
        late.Version.Should().Be(lost.Version);
        (await kit.OrderAsync(sale.Id)).SyncVersion.Should().Be(active.SyncVersion);
        (await SendAsync(last with { BaseVersion = late.Version }, owner)).CancelAccepted.Should().BeFalse();
        ReturnPricing.EligibleAmount(await kit.OrderAsync(sale.Id)).Should().Be(1000m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AraGeriAlma_DigerKopyaninGeriAlmasiYazilamaz(bool priceChanged) =>
        BayatGeriAlmaAsync(_factory, priceChanged);

    internal static async Task BayatGeriAlmaAsync(ApiFactory factory, bool priceChanged)
    {
        const string agent = "OrderDeck-WPF/0.9.16";
        var kit = await Kit.CreateAsync(factory);
        await EnableAsync(kit);
        await kit.SeedReplicaAsync(kit.OwnerReplicaId, DateTimeOffset.UtcNow.AddDays(-2));
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var product = await SeedStockAsync(kit, 5);
        var sale = Sold(product) with { SessionId = session, Price = 1000m };
        var file = await kit.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Held, 0m, derived: true);
        sale = sale with { ShipmentId = file.Id };
        foreach (var item in new[] { sale, sale with { CancelledAt = CancelledAt, CancelReason = "customer" } })
        {
            using var response = await SendV2Async(kit, kit.OwnerReplicaId, agent, item);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            (await response.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!.Single().Status.Should().Be("applied");
        }
        var first = await kit.OrderAsync(sale.Id);

        // İkinci kopya iptali geri alıp dosyayı sevk etti. Sahibi hâlâ açılış penceresinde.
        using var undo = await kit.SendAsync(kit.Uncancel(Guid.NewGuid(), first), agent);
        undo.StatusCode.Should().Be(HttpStatusCode.OK, await undo.Content.ReadAsStringAsync());
        var held = await kit.ShipmentAsync(file.Id);
        using var ship = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", held.Version), agent);
        ship.StatusCode.Should().Be(HttpStatusCode.OK, await ship.Content.ReadAsStringAsync());
        var active = await kit.OrderAsync(sale.Id);
        active.CancelSetAt.Should().NotBeNull();
        active.SyncVersion.Should().BeGreaterThan(first.SyncVersion);

        using var normal = await SendV2Async(kit, kit.OwnerReplicaId, agent, sale with { BaseVersion = first.SyncVersion });
        normal.StatusCode.Should().Be(HttpStatusCode.OK, await normal.Content.ReadAsStringAsync());
        var late = (await normal.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!.Single();
        late.Status.Should().Be("applied");
        late.CancelAccepted.Should().BeFalse("uçuşta yerel revizyon değişirse yeni sürüm iptale aktarılamaz");
        late.Version.Should().Be(active.SyncVersion + 1);

        var replay = sale with { ReplayUndo = true, BaseVersion = first.SyncVersion, Price = priceChanged ? 800m : 1000m };
        using var reply = await SendV2Async(kit, kit.OwnerReplicaId, agent, replay);
        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        var row = (await reply.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!.Single();
        row.Status.Should().Be(priceChanged ? "rejected" : "applied");
        row.IgnoredUnits.Should().Equal(priceChanged ? new[] { "price" } : Array.Empty<string>());
        row.CancelAccepted.Should().BeFalse("iki boş iptal değeri damgalı birimi yazma hakkı vermez");
        row.Current.Should().NotBeNull();
        row.Current!.CancelledAt.Should().BeNull();
        row.Current.Version.Should().Be(row.Version!.Value);
        var saved = await kit.OrderAsync(sale.Id);
        ReturnPricing.EligibleAmount(saved).Should().Be(1000m);
        (await BalanceAsync(kit, product)).Should().Be(4);

        using var fresh = await SendV2Async(kit, kit.OwnerReplicaId, agent, replay with { BaseVersion = saved.SyncVersion });
        fresh.StatusCode.Should().Be(HttpStatusCode.OK, await fresh.Content.ReadAsStringAsync());
        (await fresh.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!.Single().CancelAccepted.Should().BeTrue();
    }

    internal static async Task BelirsizIptalAsync(ApiFactory factory)
    {
        var kit = await Kit.CreateAsync(factory, SalesSyncMode.On);
        await EnableAsync(kit);
        var replica = kit.ReplicaId;
        await kit.SeedReplicaAsync(replica, DateTimeOffset.UtcNow.AddDays(-2));
        var product = await SeedStockAsync(kit, 5);
        var sale = Sold(product);
        var file = await kit.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Held, sale.Price,
            derived: true, createdAt: SoldAt);
        sale = sale with { ShipmentId = file.Id };
        var other = sale with { Id = Guid.NewGuid() };
        await PushV2Async(kit, replica, sale, other);
        var uncertain = sale with { CancelledAt = CancelledAt, CancelReason = "customer" };
        var before = other with { CancelledAt = CancelledAt, CancelReason = "customer", CancelledBeforeShipment = true };
        await PushV2Async(kit, replica, uncertain, before);
        for (var round = 0; round < 2; round++)
        {
            using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/shipments/sync", new
            {
                shipments = new[] { new { file.Id, sale.CustomerId, status = "shipped", cumulativeAmount = 0m,
                    createdAt = SoldAt, heldAt = SoldAt, shippedAt = CancelledAt, unorderedCancellationIds = new[] { sale.Id } } },
                replicaId = replica, protocol = 2, seenMode = 0,
            });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }
        (await kit.OrderAsync(other.Id)).ShipmentId.Should().BeNull("sevk öncesi iptal kesin");
        var saved = await kit.OrderAsync(sale.Id);
        saved.ShipmentId.Should().Be(file.Id);
        saved.ShipmentSetAt.Should().BeNull();
        await PushV2Async(kit, replica, uncertain);
        (await kit.OrderAsync(sale.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment,
            "aynı iptalin tekrarı yeni iptali kanıtlamaz");
        (await kit.ShipmentAsync(file.Id)).CumulativeAmount.Should().Be(0m);
        (await BalanceAsync(kit, product)).Should().Be(5);
        (await kit.MovementsAsync(sale.Id)).Should().HaveCount(2);
    }

    internal static async Task AcilistaYenidenIptalAsync(ApiFactory factory, bool sameSecond, bool legacy)
    {
        var kit = await Kit.CreateAsync(factory, SalesSyncMode.Off);
        if (!legacy) await EnableAsync(kit);
        var replica = kit.ReplicaId;
        await kit.SeedReplicaAsync(replica, DateTimeOffset.UtcNow.AddDays(-2));
        var product = await SeedStockAsync(kit, 5);
        var sale = Sold(product);
        var file = await kit.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Held, sale.Price,
            derived: false, createdAt: SoldAt);
        sale = sale with { ShipmentId = file.Id };
        await PushV2Async(kit, replica, sale);
        (await BalanceAsync(kit, product)).Should().Be(4);
        var first = sale with { CancelledAt = CancelledAt, CancelReason = "customer", CancelledBeforeShipment = !legacy };
        await PushV2Async(kit, replica, first);
        var initial = await kit.OrderAsync(sale.Id);
        if (legacy) initial.StockCancellation.Should().BeNull("0.9.15 ilk iptali stok kuralı açılmadan gönderdi");
        else initial.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await BalanceAsync(kit, product)).Should().Be(5);

        // Kopya çevrimdışıyken mod açıldı ve mevcut Held dosyasının tutarı bağlardan türetildi.
        await kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
            license.SalesSyncMode = SalesSyncMode.On;
            license.SalesSyncModeChangedAt = DateTimeOffset.UtcNow;
            if (legacy) license.StockCancellationEnabledAt = license.SalesSyncModeChangedAt;
            var held = await db.Shipments.SingleAsync(s => s.Id == file.Id);
            held.AmountDerivedAt = license.SalesSyncModeChangedAt;
            held.CumulativeAmount = 0m;
        });

        // Masaüstünün üç gönderimini de yanıt kaybında olduğu gibi tekrarla.
        var shippedAt = sameSecond ? CancelledAt : CancelledAt.AddSeconds(1);
        var undo = sale with { BaseVersion = initial.SyncVersion, ReplayUndo = true };
        await PushV2Async(kit, replica, undo);
        await PushV2Async(kit, replica, undo);
        var active = await kit.OrderAsync(sale.Id);
        active.CancelledAt.Should().BeNull();
        active.StockCancellation.Should().BeNull();
        (await BalanceAsync(kit, product)).Should().Be(4);

        for (var round = 0; round < 2; round++)
        {
            using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/shipments/sync", new
            {
                shipments = new[] { new { file.Id, sale.CustomerId, status = "shipped", cumulativeAmount = 0m,
                    createdAt = SoldAt, heldAt = SoldAt, shippedAt } },
                replicaId = replica, protocol = 2, seenMode = 0,
            });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }
        var shipped = await kit.ShipmentAsync(file.Id);
        shipped.Status.Should().Be(ShipmentStatus.Shipped);
        shipped.CumulativeAmount.Should().Be(sale.Price);
        var last = sale with
        {
            BaseVersion = active.SyncVersion, CancelledAfterShipment = !legacy, CancelReason = "customer",
            CancelledAt = sameSecond ? shippedAt : shippedAt.AddSeconds(1),
        };
        await PushV2Async(kit, replica, last);
        await PushV2Async(kit, replica, last);
        var saved = await kit.OrderAsync(sale.Id);
        saved.ShipmentId.Should().Be(file.Id);
        saved.ShipmentSetAt.Should().BeNull();
        saved.CancelledAt.Should().Be(last.CancelledAt);
        saved.StockCancellation.Should().Be(StockCancellation.AfterShipment);
        ReturnEligibility.Allows(saved, shipped).Should().BeTrue();
        (await BalanceAsync(kit, product)).Should().Be(4);
        (await kit.MovementsAsync(sale.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn), (-1, StockMovementReason.Sale));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IkiEsitlemeArasinda_GeriAlSevkEtYenidenIptal(bool sameSecond) =>
        YenidenIptalAsync(_factory, sameSecond);

    internal static async Task YenidenIptalAsync(ApiFactory factory, bool sameSecond)
    {
        var kit = await Kit.CreateAsync(factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var product = await SeedStockAsync(kit, 5);
        var replica = Guid.NewGuid();
        var sale = Sold(product);
        var file = await kit.SeedShipmentAsync(sale.CustomerId, ShipmentStatus.Held, sale.Price,
            derived: false, createdAt: SoldAt);
        sale = sale with { ShipmentId = file.Id };
        await PushV2Async(kit, replica, sale);
        var first = sale with { CancelledAt = CancelledAt, CancelReason = "customer" };
        await PushV2Async(kit, replica, first);
        (await kit.OrderAsync(sale.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await BalanceAsync(kit, product)).Should().Be(5);

        using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/shipments/sync", new
        {
            shipments = new[]
            {
                new
                {
                    file.Id, sale.CustomerId, status = "shipped", cumulativeAmount = sale.Price,
                    createdAt = SoldAt, heldAt = SoldAt, shippedAt = CancelledAt,
                },
            },
            replicaId = replica, protocol = 2, seenMode = 0,
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var shipped = await kit.ShipmentAsync(file.Id);
        shipped.Status.Should().Be(ShipmentStatus.Shipped);
        await PushV2Async(kit, replica, first);
        (await kit.OrderAsync(sale.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment,
            "aynı iptalin işaretsiz tekrarı ilk kararı korur");
        (await BalanceAsync(kit, product)).Should().Be(5);

        // Geri alma sunucuya ayrı ulaşmadı. Yalnız ikinci iptal geliyor.
        var last = first with
        {
            CancelledAt = sameSecond ? CancelledAt : CancelledAt.AddSeconds(1),
            CancelledAfterShipment = sameSecond,
        };
        await PushV2Async(kit, replica, last);
        await PushV2Async(kit, replica, last);
        var saved = await kit.OrderAsync(sale.Id);
        saved.CancelledAt.Should().Be(last.CancelledAt);
        saved.StockCancellation.Should().Be(StockCancellation.AfterShipment);
        ReturnEligibility.Allows(saved, shipped).Should().BeTrue();
        (await BalanceAsync(kit, product)).Should().Be(4);
        (await kit.MovementsAsync(sale.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn), (-1, StockMovementReason.Sale));
    }

    [Fact]
    public Task IlkShipped_SevkOncesiKanitliIptal() => IlkShippedAsync(_factory, true);

    internal static async Task IlkShippedAsync(ApiFactory factory, bool proof, bool conflicting = false)
    {
        var kit = await Kit.CreateAsync(factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var product = await SeedStockAsync(kit, 5);
        var replica = Guid.NewGuid();
        var file = Guid.NewGuid();
        var a = Sold(product);
        var b = Sold(product) with { CustomerId = a.CustomerId };
        await PushV2Async(kit, replica, a, b);
        (await BalanceAsync(kit, product)).Should().Be(3);

        // Dosya henüz sunucuda yok. İki iptal ve sevk aynı saniyede.
        var first = a with
        {
            ShipmentId = file, CancelledAt = CancelledAt, CancelReason = "customer", CancelledBeforeShipment = proof,
        };
        await PushV2Async(kit, replica, first);
        using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/shipments/sync", new
        {
            shipments = new[]
            {
                new
                {
                    id = file, customerId = a.CustomerId, status = "shipped", cumulativeAmount = b.Price,
                    createdAt = SoldAt, heldAt = SoldAt, shippedAt = CancelledAt,
                },
            },
            replicaId = replica, protocol = 2, seenMode = 0,
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await PushV2Async(kit, replica, first, b with
        {
            ShipmentId = file, CancelledAt = CancelledAt, CancelReason = "customer",
            CancelledBeforeShipment = conflicting, // Sunucunun gördüğü sevk önceliklidir.
        });

        var shipment = await kit.ShipmentAsync(file);
        var before = await kit.OrderAsync(a.Id);
        var after = await kit.OrderAsync(b.Id);
        before.StockCancellation.Should().Be(proof ? StockCancellation.BeforeShipment : StockCancellation.AfterShipment);
        after.StockCancellation.Should().Be(StockCancellation.AfterShipment);
        ReturnEligibility.Allows(before, shipment).Should().Be(!proof);
        ReturnEligibility.Allows(after, shipment).Should().BeTrue();
        (await BalanceAsync(kit, product)).Should().Be(proof ? 4 : 3);
    }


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
    /// İlk iptal ve bağın silinmesi aynı v2 isteğinde (Mod Off): kanıt önceki bağdır. Önceki dosya Shipped ise ürün
    /// kargodadır: karar <see cref="StockCancellation.AfterShipment"/>, +1 yazılmaz. Önceki dosya Pending ise
    /// <see cref="StockCancellation.BeforeShipment"/> ve tek +1. Yalnız açık dosyanın bağı silinir.
    /// </summary>
    [Fact]
    public async Task IlkIptalVeBagSilme_AyniIstek_OncekiBagKanit()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var product = await SeedStockAsync(kit, 5);
        var replica = Guid.NewGuid();
        var customer = Guid.NewGuid().ToString("N");
        var shipped = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 100m, derived: false);
        var pending = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 100m, derived: false);
        await kit.SeedProjectionAsync(Guid.Parse(customer));
        var inShipped = Sold(product) with { CustomerId = customer, ShipmentId = shipped.Id };
        var inPending = Sold(product) with { CustomerId = customer, ShipmentId = pending.Id };
        await PushV2Async(kit, replica, inShipped, inPending);
        (await BalanceAsync(kit, product)).Should().Be(3, "ön koşul: iki satış düştü");

        using var response = await SendV2Async(kit, replica, Kit.WpfUserAgent,
            inShipped with { CancelledAt = CancelledAt, CancelReason = "customer", ShipmentId = null },
            inPending with { CancelledAt = CancelledAt, CancelReason = "customer", ShipmentId = null });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var replies = await response.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>();
        replies!.Single(r => r.Id == inPending.Id).Status.Should().Be("applied");
        var rejected = replies!.Single(r => r.Id == inShipped.Id);
        rejected.Status.Should().Be("rejected");
        rejected.IgnoredUnits.Should().Equal("shipment");
        rejected.Current!.ShipmentId.Should().Be(shipped.Id);

        var afterShipment = await kit.OrderAsync(inShipped.Id);
        afterShipment.ShipmentId.Should().Be(shipped.Id, "fiziksel iade için önceki Shipped bağı korunur");
        afterShipment.StockCancellation.Should().Be(StockCancellation.AfterShipment);
        (await kit.MovementsAsync(inShipped.Id)).Select(m => m.Quantity).Should().Equal(-1);
        var beforeShipment = await kit.OrderAsync(inPending.Id);
        beforeShipment.ShipmentId.Should().BeNull("ön koşul: bağ aynı istekte silindi");
        beforeShipment.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await kit.MovementsAsync(inPending.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
        (await BalanceAsync(kit, product)).Should().Be(4);

        await PushV2Async(kit, replica, inShipped with { BaseVersion = afterShipment.SyncVersion });
        var restored = await kit.OrderAsync(inShipped.Id);
        restored.CancelledAt.Should().BeNull();
        await PushV2Async(kit, replica, inShipped with
        {
            BaseVersion = restored.SyncVersion, CancelledAt = CancelledAt, CancelReason = "customer",
        });
        var again = await kit.OrderAsync(inShipped.Id);
        again.StockCancellation.Should().Be(StockCancellation.AfterShipment);
        (await kit.MovementsAsync(inShipped.Id)).Select(m => m.Quantity).Should().Equal(-1);

        var request = new
        {
            batchId = Guid.NewGuid(), customerId = Guid.Parse(customer), ourFault = true, settingsVersion = 0,
            lines = new[] { new { orderId = inShipped.Id, version = again.SyncVersion, kind = "Refund" } },
        };
        using var returned = await kit.Client.PostAsJsonAsync("/api/panel/returns", request);
        returned.StatusCode.Should().Be(HttpStatusCode.OK, await returned.Content.ReadAsStringAsync());
        using var replay = await kit.Client.PostAsJsonAsync("/api/panel/returns", request);
        replay.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await kit.MovementsAsync(inShipped.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.Return));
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

    /// <summary>
    /// İptal ile iade kuralının açılışı aynı lisans kaynağında sıralanır (G17): yazıcı SQL işlemini açar açmaz
    /// <c>order-returns</c> kilidini paylaşımlı alır, damgayı ondan sonra okur ve kilidi commit'e dek tutar. (1) İptal boş
    /// damgayı okuduktan sonra, müşteri kilidinden önce durur: aynı lisansın etkinleştirme kilidi (özel) alınamaz, başka
    /// lisansınki alınır; iptal eski kuralla (+1, sınıfsız) kesinleşince kilit serbesttir. (2) Ters sıra: etkinleştirme kilidi
    /// tutup damgayı yazar, commit etmez. Başka lisansın iptali ilerler; eski sürümlü iptal kilitte bekler, eski (boş) değeri
    /// okuyamaz: commit'ten sonra damgayı görür ve 409 <c>client-update-required</c> alır, hiçbir şey yazılmaz. Güncel
    /// istemcinin aynı iptali kargodan sonradır, +1 yok.
    /// </summary>
    [Fact]
    public async Task Iptal_DamgaOkundu_EtkinlestirmeBekler()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var product = await SeedStockAsync(kit, 5);
        var replica = Guid.NewGuid();
        var customer = Guid.NewGuid().ToString("N");
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 100m, derived: false);
        var first = Sold(product) with { CustomerId = customer, ShipmentId = file.Id };
        var second = Sold(product) with { CustomerId = customer, ShipmentId = file.Id };
        await PushV2Async(kit, replica, first, second);
        (await BalanceAsync(kit, product)).Should().Be(3, "ön koşul: iki satış düştü");
        var other = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        var otherProduct = await SeedStockAsync(other, 5);
        var otherSold = Sold(otherProduct);
        await PushV2Async(other, replica, otherSold);

        // (1) İptal boş damgayı okudu, henüz kesinleşmedi.
        (int Same, int Other)? probe = null;
        _factory.StampRead.Arm(async () =>
            probe = (await TryActivationLockAsync(kit.LicenseId), await TryActivationLockAsync(other.LicenseId)));
        await PushV2Async(kit, replica, first with { CancelledAt = CancelledAt, CancelReason = "customer" });
        probe.Should().NotBeNull("kanca damga okunduktan sonra koşmalı");
        probe!.Value.Same.Should().Be(-1, "iptal kesinleşmeden aynı lisansın damgası yazılamaz");
        probe.Value.Other.Should().BeGreaterThanOrEqualTo(0, "başka lisansın açılışı ilerler");
        (await kit.OrderAsync(first.Id)).StockCancellation.Should().BeNull("damga boşken okunan eski kural");
        (await kit.MovementsAsync(first.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
        (await TryActivationLockAsync(kit.LicenseId)).Should().BeGreaterThanOrEqualTo(0, "iptal bitince kilit serbest");

        // (2) Açılış damgayı yazdı, commit etmedi.
        await using var activation = new SqlConnection(_connection);
        await activation.OpenAsync();
        await using var transaction = (SqlTransaction)await activation.BeginTransactionAsync();
        (await ActivationLockAsync(activation, transaction, kit.LicenseId, timeoutMs: 0))
            .Should().BeGreaterThanOrEqualTo(0, "ön koşul: açılış kilidi aldı");
        await using (var stamp = activation.CreateCommand())
        {
            stamp.Transaction = transaction;
            stamp.CommandText = "UPDATE Licenses SET StockCancellationEnabledAt = SYSDATETIMEOFFSET() WHERE Id = @id";
            stamp.Parameters.AddWithValue("@id", kit.LicenseId);
            (await stamp.ExecuteNonQueryAsync()).Should().Be(1);
        }
        await PushV2Async(other, replica, otherSold with { CancelledAt = CancelledAt, CancelReason = "customer" })
            .WaitAsync(TimeSpan.FromSeconds(30));
        var stale = Task.Run(() => SendV2Async(kit, replica, OldAgent,
            second with { CancelledAt = CancelledAt, CancelReason = "customer" }));
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connection, TimeSpan.FromSeconds(10), default);
        await transaction.CommitAsync();

        using (var refused = await stale)
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
            (await Kit.ProblemAsync(refused)).GetProperty("title").GetString().Should().Be("client-update-required",
                "açılıştan sonra eski sürüm yazamaz; iptal eski (boş) damgayı okumadı");
        }
        (await kit.OrderAsync(second.Id)).CancelledAt.Should().BeNull("ret hiçbir şey yazmaz");
        (await kit.MovementsAsync(second.Id)).Should().ContainSingle();

        await PushV2Async(kit, replica, second with { CancelledAt = CancelledAt, CancelReason = "customer" });
        (await kit.OrderAsync(second.Id)).StockCancellation.Should().Be(StockCancellation.AfterShipment);
        (await kit.MovementsAsync(second.Id)).Should().ContainSingle("kargodan sonra +1 yok");
        (await BalanceAsync(kit, product)).Should().Be(4);
        waited.Should().BeTrue("eski sürümlü iptal açılışın kilidinde bekler");
    }

    /// <summary>
    /// Kargo kararı bekleyen iptal (G17) sayımı durdurur: katalog bilen satış 5 → 4; iptal kargo kimliği dolu ama dosya eksikken
    /// <see cref="StockCancellation.AwaitingShipment"/>, bağı bilinmeyen v1'de <see cref="StockCancellation.AwaitingLink"/>.
    /// İptalden sonra alınan yeni görüntünün sürümüyle tekil ve tam sayım 409 <c>stock-count-stale</c>, fark yok, bakiye 4.
    /// Kanıt gelince (ilk Pending dosyası, bağsızlığı doğrulayan geri doldurma) tek +1 ve bakiye 5; bekleme dönemindeki
    /// görüntü reddedilir, güncel görüntüyle 5 kabul edilir, kanıtın tekrarı sabittir. Sayımın kısa okuması ile commit'i
    /// arasına bekleme başlangıcı giremez: iptal kargo kararı kilidinde 409 <c>sync-conflict</c> alır; ters sırada bekleme
    /// başlatan iptal kayıttayken sayım 409 <c>stock-count-conflict</c> alır.
    /// </summary>
    [Fact]
    public async Task KargoKarariBekleyenIptal_GuncelSayimiDurdurur()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var replica = Guid.NewGuid();
        var customer = Guid.NewGuid().ToString("N");
        var shipmentId = Guid.NewGuid();
        var (shipProduct, shipVariant) = await SeedVariantStockAsync(kit, 5);
        var (linkProduct, linkVariant) = await SeedVariantStockAsync(kit, 5);
        var shipSold = Sold(shipProduct) with
        {
            ProductVariantId = shipVariant, CustomerId = customer, ShipmentId = shipmentId,
        };
        var linkSold = Sold(linkProduct) with { ProductVariantId = linkVariant };
        await PushV2Async(kit, replica, shipSold);
        await PushV1Async(kit, linkSold);
        (await BalanceAsync(kit, shipProduct)).Should().Be(4, "ön koşul: satış düştü");
        (await BalanceAsync(kit, linkProduct)).Should().Be(4);

        var shipCancelled = shipSold with { CancelledAt = CancelledAt, CancelReason = "customer" };
        var linkCancelled = linkSold with { CancelledAt = CancelledAt, CancelReason = "customer" };
        await PushV2Async(kit, replica, shipCancelled);
        await PushV1Async(kit, linkCancelled);
        (await kit.OrderAsync(shipSold.Id)).StockCancellation.Should().Be(StockCancellation.AwaitingShipment);
        (await kit.OrderAsync(linkSold.Id)).StockCancellation.Should().Be(StockCancellation.AwaitingLink);

        var waitingVersions = new Dictionary<Guid, string>();
        foreach (var (product, variant) in new[] { (shipProduct, shipVariant), (linkProduct, linkVariant) })
        {
            var version = waitingVersions[product] = await CountVersionAsync(kit, product);
            await ShouldBeCountStaleAsync(await CountAsync(kit, product, variant, 5, version));
            await ShouldBeCountStaleAsync(await FullCountAsync(kit, product, variant, 5, version));
            (await BalanceAsync(kit, product)).Should().Be(4, "beklerken güncel sürümle de sayım kesinleşmez");
            (await AdjustmentsAsync(kit, product)).Should().Be(0);
        }

        // Kanıt: ilk Pending dosyası ve bağsızlığı doğrulayan geri doldurma; tekrar sabit.
        for (var round = 0; round < 2; round++)
        {
            await ShipmentsSyncAsync(kit, replica, shipmentId, customer);
            await BackfillAsync(kit, replica, [linkCancelled], []);
            foreach (var (id, product) in new[] { (shipSold.Id, shipProduct), (linkSold.Id, linkProduct) })
            {
                (await kit.OrderAsync(id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
                (await kit.MovementsAsync(id)).Select(m => (m.Quantity, m.Reason)).Should()
                    .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
                (await BalanceAsync(kit, product)).Should().Be(5);
            }
        }

        foreach (var (product, variant) in new[] { (shipProduct, shipVariant), (linkProduct, linkVariant) })
        {
            await ShouldBeCountStaleAsync(await CountAsync(kit, product, variant, 5, waitingVersions[product]));
            await ShouldBeCountStaleAsync(await FullCountAsync(kit, product, variant, 5, waitingVersions[product]));
            var fresh = await CountVersionAsync(kit, product);
            fresh.Should().NotBe(waitingVersions[product], "bekleme bitince sürüm değişir");
            (await CountAsync(kit, product, variant, 5, fresh)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await FullCountAsync(kit, product, variant, 5, fresh)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await BalanceAsync(kit, product)).Should().Be(5);
            (await AdjustmentsAsync(kit, product)).Should().Be(0);
        }

        // Sayım kısa okumasını bitirdi, farkı yazmak üzere: bekleme başlatan iptal kargo kararı kilidinde düşer.
        var (raceProduct, raceVariant) = await SeedVariantStockAsync(kit, 5);
        var raceSold = Sold(raceProduct) with { ProductVariantId = raceVariant };
        await PushV1Async(kit, raceSold);
        var raceCancelled = raceSold with { CancelledAt = CancelledAt, CancelReason = "customer" };
        HttpResponseMessage? blocked = null;
        _factory.Saves.Arm(db => db.ChangeTracker.Entries<StockMovement>()
                .Any(e => e.State == EntityState.Added && e.Entity.Reason == StockMovementReason.CountAdjustment),
            async () => blocked = await SendV1Async(kit, raceCancelled));
        (await CountAsync(kit, raceProduct, raceVariant, 5, await CountVersionAsync(kit, raceProduct)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        blocked.Should().NotBeNull("kanca iptali sayımın kaydından önce koşturmalı");
        blocked!.StatusCode.Should().Be(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(blocked)).GetProperty("title").GetString().Should().Be("sync-conflict");
        (await kit.OrderAsync(raceSold.Id)).CancelledAt.Should().BeNull("düşen iptal hiçbir şey yazmaz");
        (await BalanceAsync(kit, raceProduct)).Should().Be(5);

        // Ters sıra: iptal bekleme kararını kaydederken sayım kargo kararı kilidini alamaz.
        HttpResponseMessage? refused = null;
        var raceVersion = await CountVersionAsync(kit, raceProduct);
        _factory.Saves.Arm(db => db.ChangeTracker.Entries<Order>().Any(e =>
                e.State == EntityState.Modified && e.Entity.StockCancellation == StockCancellation.AwaitingLink),
            async () => refused = await CountAsync(kit, raceProduct, raceVariant, 7, raceVersion));
        await PushV1Async(kit, raceCancelled);
        refused.Should().NotBeNull("kanca sayımı iptalin kaydından önce koşturmalı");
        refused!.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(refused)).GetProperty("title").GetString().Should().Be("stock-count-conflict");
        (await kit.OrderAsync(raceSold.Id)).StockCancellation.Should().Be(StockCancellation.AwaitingLink);
        (await BalanceAsync(kit, raceProduct)).Should().Be(5, "sayım farkı yazılmadı, bekleyen iptal +1 yazmaz");
        (await AdjustmentsAsync(kit, raceProduct)).Should().Be(1, "yalnız ilk sayımın farkı");
    }

    /// <summary>
    /// İade planı G20: kopya kimliği eksik güncel masaüstü (G15'i geçen sürüm, <c>CatalogAware=true</c>) iadeden sonra
    /// yerel iptali v1 ile gönderir. Liste biçimi aynı kalır; yalnız iade korumasıyla (G19) reddedilen satır
    /// <c>rejected</c>, <c>["cancel"]</c>, <c>order-returned</c> ve sürümlü güncel sunucu satırını taşır, sıradan satırda
    /// bu dört alan hiç yazılmaz. Sunucuda iptal alanları boş, satış katkısı 1000 ₺, defter neti 0 ve alacak tek kalır;
    /// yeniden gönderim ikinci alacak, hareket ya da toplam farkı üretmez.
    /// </summary>
    [Fact]
    public async Task V1_IadeKoruma_EskiListe_GuncelSatir()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var product = await SeedStockAsync(kit, 5);
        var customer = Guid.NewGuid();
        await kit.SeedProjectionAsync(customer);
        var shipped = await kit.SeedShipmentAsync(customer.ToString("N"), ShipmentStatus.Shipped, 1000m, derived: true);
        var sold = Sold(product) with { CustomerId = customer.ToString("N"), Price = 1000m };
        await PushV1Async(kit, sold);
        (await BalanceAsync(kit, product)).Should().Be(4, "ön koşul: satış düştü");

        // G10 kayıtlarıyla iade: kargolanmış 1000 ₺ satış döndü, 150 ₺ kesintiyle tek +850 ₺ alacak.
        var batchId = Guid.NewGuid();
        var creditId = Guid.NewGuid();
        var returnedAt = SoldAt.AddDays(3);
        await kit.WithDbAsync(async db =>
        {
            var order = await db.Orders.SingleAsync(o => o.LicenseId == kit.LicenseId && o.Id == sold.Id);
            order.ShipmentId = shipped.Id;
            order.ReturnBatchId = batchId;
            order.ReturnedAs = ReturnKind.Refund;
            order.ReturnEligibleAmount = 1000m;
            db.CustomerBalances.Add(new CustomerBalance
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, WpfCustomerId = customer, Balance = 850m,
                UpdatedAt = returnedAt,
            });
            db.CustomerBalanceTransactions.Add(new CustomerBalanceTransaction
            {
                Id = creditId, LicenseId = kit.LicenseId, WpfCustomerId = customer, Amount = 850m,
                Kind = "refund-net", OriginalAmount = 1000m, ShippingDeducted = 150m,
                CreatedByCustomerId = kit.CustomerId, CreatedAt = returnedAt,
            });
            db.ReturnBatches.Add(new ReturnBatch
            {
                LicenseId = kit.LicenseId, Id = batchId, WpfCustomerId = customer, CreatedAt = returnedAt,
                Original = 1000m, ReturnFee = 150m, Credit = 850m, StockDelta = 1, CreditTransactionId = creditId,
            });
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ProductId = product, Quantity = 1,
                Reason = StockMovementReason.Return, OrderId = sold.Id, OccurredAt = returnedAt, CreatedAt = returnedAt,
            });
        });
        (await BalanceAsync(kit, product)).Should().Be(5, "ön koşul: dönen ürün stokta");

        // Masaüstü iadeyi bilmez: yerelde iptal etti; aynı pakette sıradan bir yeni satış.
        var locallyCancelled = sold with { CancelledAt = returnedAt.AddHours(1), CancelReason = "vazgeçti" };
        var ordinary = Sold(product);
        string[] legacyNames =
        [
            "id", "sessionId", "customerId", "platform", "username", "displayName", "messageText", "code", "price",
            "addedAt", "printedAt", "cancelledAt", "cancelReason", "isShippingFee", "isBackupPromoted",
            "isTentativeBackup", "productId", "productVariantId", "updatedAt",
        ];

        for (var round = 0; round < 2; round++)
        {
            using var response = await SendV1Async(kit, locallyCancelled, ordinary);
            var raw = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            var saved = await kit.OrderAsync(sold.Id);

            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.ValueKind.Should().Be(JsonValueKind.Array, "v1 yanıtı liste olarak kalır");
            var rows = doc.RootElement.EnumerateArray().ToDictionary(r => r.GetProperty("id").GetGuid());
            rows.Should().HaveCount(2);

            var plain = rows[ordinary.Id];
            plain.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(legacyNames,
                "sıradan v1 satırında yeni alanlar yazılmaz");

            var guarded = rows[sold.Id];
            guarded.EnumerateObject().Select(p => p.Name).Should()
                .BeEquivalentTo(legacyNames.Concat(["status", "ignoredUnits", "reason", "current"]));
            guarded.GetProperty("status").GetString().Should().Be("rejected");
            guarded.GetProperty("ignoredUnits").EnumerateArray().Select(u => u.GetString()).Should().Equal("cancel");
            guarded.GetProperty("reason").GetString().Should().Be("order-returned");
            guarded.GetProperty("cancelledAt").ValueKind.Should().Be(JsonValueKind.Null);
            var current = guarded.GetProperty("current").Deserialize<SalesOrderItem>(JsonWeb)!;
            current.Id.Should().Be(sold.Id);
            current.Version.Should().Be(saved.SyncVersion, "güncel satır kaydedilmiş sürümü taşır");
            current.CustomerId.Should().Be(customer.ToString("N"));
            current.Price.Should().Be(1000m);
            current.CancelledAt.Should().BeNull();
            current.CancelReason.Should().BeNull();
            current.PrintedAt.Should().Be(saved.PrintedAt);
            current.ShipmentId.Should().Be(shipped.Id);
            current.ProductId.Should().Be(product);

            saved.CancelledAt.Should().BeNull("iade edilmiş satışın iptali yazılmaz");
            saved.CancelReason.Should().BeNull();
            saved.StockCancellation.Should().BeNull();
            saved.ReturnBatchId.Should().Be(batchId);
            LabelRules.Contribution(saved.ToLabelFacts()).Should().Be((1, 1000m), "satış katkısı 1000 ₺ kalır");
            (await kit.MovementsAsync(sold.Id)).Select(m => m.Quantity).Should().BeEquivalentTo([-1, 1],
                "defter neti 0; tekrar hareket yazmaz");
            (await kit.MovementsAsync(ordinary.Id)).Select(m => m.Quantity).Should().Equal(-1);
            (await BalanceAsync(kit, product)).Should().Be(4);
            var credits = await kit.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking()
                .Where(t => t.LicenseId == kit.LicenseId && t.WpfCustomerId == customer).ToListAsync());
            credits.Should().ContainSingle().Which.Amount.Should().Be(850m, "alacak tek kalır");
            (await kit.ReadDbAsync(db => db.CustomerBalances.AsNoTracking()
                    .SingleAsync(b => b.LicenseId == kit.LicenseId && b.WpfCustomerId == customer)))
                .Balance.Should().Be(850m);
        }
    }

    private static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Ayrı bağlantıda aynı lisansın açılış kilidini (özel) kısa sürede dener ve bırakır; <c>sp_getapplock</c> sonucu.</summary>
    private async Task<int> TryActivationLockAsync(Guid licenseId)
    {
        await using var connection = new SqlConnection(_connection);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var code = await ActivationLockAsync(connection, transaction, licenseId, timeoutMs: 300);
        await transaction.RollbackAsync();
        return code;
    }

    private static async Task<int> ActivationLockAsync(
        SqlConnection connection, SqlTransaction transaction, Guid licenseId, int timeoutMs)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = @timeout;
            SELECT @result;
            """;
        command.Parameters.AddWithValue("@resource", SalesCommandLock.OrderReturnsResource(licenseId));
        command.Parameters.AddWithValue("@timeout", timeoutMs);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Eksenli ürün, tek varyantı ve varyanta mal kabulüyle <paramref name="quantity"/> adet.</summary>
    private static async Task<(Guid Product, Guid Variant)> SeedVariantStockAsync(Kit kit, int quantity)
    {
        var (product, variant) = await kit.SeedVariantAsync();
        await kit.WithDbAsync(db =>
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ProductId = product, ProductVariantId = variant,
                Quantity = quantity, Reason = StockMovementReason.Entry, OccurredAt = Kit.StartedAt,
                CreatedAt = Kit.StartedAt,
            });
            return Task.CompletedTask;
        });
        return (product, variant);
    }

    private static async Task<string> CountVersionAsync(Kit kit, Guid product)
    {
        using var response = await kit.Client.GetAsync($"/api/panel/stock/count-context?productId={product}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetString()!;
    }

    private static Task<HttpResponseMessage> CountAsync(Kit kit, Guid product, Guid variant, int counted, string version) =>
        kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = product, productVariantId = variant, countedQuantity = counted, expectedVersion = version,
        });

    private static Task<HttpResponseMessage> FullCountAsync(Kit kit, Guid product, Guid variant, int counted, string version) =>
        kit.Client.PostAsJsonAsync("/api/panel/stock/full-counts", new
        {
            productId = product,
            lines = new[] { new { productVariantId = variant, countedQuantity = counted } },
            expectedVersion = version,
        });

    private static async Task ShouldBeCountStaleAsync(HttpResponseMessage response)
    {
        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
            (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be("stock-count-stale");
        }
    }

    private static Task<int> AdjustmentsAsync(Kit kit, Guid product) => kit.ReadDbAsync(db => db.StockMovements
        .CountAsync(m => m.LicenseId == kit.LicenseId && m.ProductId == product
            && m.Reason == StockMovementReason.CountAdjustment));

    /// <summary>Mod Off'ta kopyanın ilk Pending dosyası (G16'nın kabulü).</summary>
    private static async Task ShipmentsSyncAsync(Kit kit, Guid replica, Guid shipmentId, string customer)
    {
        using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/shipments/sync", new
        {
            shipments = new[]
            {
                new
                {
                    id = shipmentId, customerId = customer, status = "pending", cumulativeAmount = 100m,
                    createdAt = CancelledAt.AddMinutes(5), heldAt = (DateTimeOffset?)null, shippedAt = (DateTimeOffset?)null,
                },
            },
            replicaId = replica, protocol = 2, seenMode = 0,
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> SendV1Async(Kit kit, params Item[] orders) =>
        kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync", new { orders, catalogAware = true });

    private static Task<HttpResponseMessage> SendV2Async(Kit kit, Guid replica, string userAgent, params Item[] orders) =>
        kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
            new { orders, catalogAware = true, replicaId = replica, protocol = 2, seenMode = 0, format = 2 }, userAgent);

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
        /// <summary>Damga okumasından hemen sonra bir kez koşan kanca (G17).</summary>
        public StampReadHook StampRead { get; } = new();

        /// <summary>Koşulu tutan kayıttan hemen önce bir kez koşan kanca (G17).</summary>
        public PredicateSaveHook Saves { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            [OrderReturnsConfiguredApiFactory.ConfigKey] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(StampRead, Saves);
    }

    /// <summary>Lisansın iade damgasını okuyan ilk sorgu yürüdükten hemen sonra gövdeyi bir kez koşturur; yeniden girmez.</summary>
    private sealed class StampReadHook : DbCommandInterceptor
    {
        private Func<Task>? _after;
        private int _running;

        public void Arm(Func<Task> after) => Volatile.Write(ref _after, after);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[StockCancellationEnabledAt]", StringComparison.Ordinal)
                && command.CommandText.Contains("FROM [Licenses]", StringComparison.Ordinal)
                && Volatile.Read(ref _after) is not null
                && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                try
                {
                    if (Interlocked.Exchange(ref _after, null) is { } after) await after();
                }
                finally
                {
                    Volatile.Write(ref _running, 0);
                }
            }
            return result;
        }
    }

    /// <summary>Koşulu tutan ilk kaydın hemen öncesinde gövdeyi bir kez koşturur; yeniden girmez.</summary>
    private sealed class PredicateSaveHook : SaveChangesInterceptor
    {
        private Func<DbContext, bool>? _when;
        private Func<Task>? _before;
        private int _running;

        public void Arm(Func<DbContext, bool> when, Func<Task> before)
        {
            _when = when;
            Volatile.Write(ref _before, before);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _before) is not null && _when is { } when && when(eventData.Context!)
                && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                try
                {
                    if (Interlocked.Exchange(ref _before, null) is { } before) await before();
                }
                finally
                {
                    Volatile.Write(ref _running, 0);
                }
            }
            return result;
        }
    }
}
