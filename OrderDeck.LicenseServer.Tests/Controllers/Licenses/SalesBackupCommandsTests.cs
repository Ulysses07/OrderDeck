using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// <c>confirm-backup</c> — spec 2026-10-13 §4.6, §7.2, K6, DM7 (InMemory): geçici yedeğin onayı, yeni fiyatla onay,
/// geçici olmayan siparişte etkisizlik ve retler (görünürlük, kargoya verilmiş dosyada fiyat, yük).
/// </summary>
public sealed class SalesBackupCommandsTests : IClassFixture<SalesSyncConfiguredApiFactory>
{
    private readonly SalesSyncConfiguredApiFactory _factory;

    public SalesBackupCommandsTests(SalesSyncConfiguredApiFactory factory) => _factory = factory;

    [Fact]
    public async Task AddBackup_UrunsuzAsil_DefterHazirliginaGirmez()
    {
        await using var factory = new StockReadProbeFactory();
        var kit = await Kit.CreateAsync(factory);
        var parent = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released));
        var id = Guid.NewGuid();
        var response = await kit.SendAsync(kit.AddBackup(Guid.NewGuid(), id, parent.Id, Kit.BackupCustomer.New(), null));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        factory.LedgerRead.Should().BeFalse();
        (await kit.MovementsAsync(id)).Should().BeEmpty();
        factory.LedgerRead.Should().BeTrue("hareket sorgusu defteri okur");
    }

    [Fact]
    public async Task AddBackup_Iptal_ConfirmBackup_AyniVaryantNetEksiBir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (product, variant) = await kit.SeedVariantAsync();
        var parent = await kit.SeedOrderAsync(session, o => (o.ProductId, o.ProductVariantId) = (product, variant));
        await kit.SeedSaleMovementAsync(parent);
        (await kit.MovementsAsync(parent.Id)).Should().ContainSingle().Which.Quantity.Should().Be(-1);

        var id = Guid.NewGuid();
        var add = await kit.SendAsync(kit.AddBackup(Guid.NewGuid(), id, parent.Id, Kit.BackupCustomer.New(),
            messageText: null, price: 120m, code: "B2"));
        add.StatusCode.Should().Be(HttpStatusCode.OK, await add.Content.ReadAsStringAsync());
        var backup = await kit.OrderAsync(id);
        backup.IsTentativeBackup.Should().BeTrue();
        (await kit.MovementsAsync(id)).Should().BeEmpty();

        var cancel = await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "İptal", parent));
        cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        (await kit.MovementsAsync(parent.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);

        var confirm = kit.ConfirmBackup(Guid.NewGuid(), backup);
        for (var i = 0; i < 2; i++)
        {
            var response = await kit.SendAsync(confirm);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var movements = (await kit.MovementsAsync(parent.Id)).Concat(await kit.MovementsAsync(id)).ToList();
            movements.Sum(m => m.Quantity).Should().Be(-1);
            movements.Should().HaveCount(3).And.OnlyContain(m => m.ProductId == product && m.ProductVariantId == variant);
            movements.Single(m => m.OrderId == id).Quantity.Should().Be(-1);
        }
        backup.ProductId.Should().Be(product);
        backup.ProductVariantId.Should().Be(variant);
    }

    /// <summary>
    /// <c>confirm-backup</c> (§4.6, <c>ConfirmBackup</c> aynası): geçici yedek onaylanır, <c>BackupSetAt</c> sunucu saati,
    /// sürüm bir artar; fiyat verilmediyse fiyat ve <c>PriceSetAt</c> değişmez. Onaylanan yedek artık satıştır: ürünü
    /// biliniyorsa defter satışı düşer.
    /// </summary>
    [Fact]
    public async Task ConfirmBackup_gecici_yedegi_onaylar_damgalar_defteri_yazar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var productId = await kit.SeedProductAsync();
        var backup = await kit.SeedOrderAsync(session, o =>
        {
            o.IsTentativeBackup = true;
            o.IsBackupPromoted = true;
            o.ProductId = productId;
        });
        (await kit.MovementsAsync(backup.Id)).Should().BeEmpty("ön koşul: geçici yedek defterde yok");
        var before = DateTimeOffset.UtcNow;

        var resp = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), backup));

        var after = DateTimeOffset.UtcNow;
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await Kit.ReadAsync(resp)).Status.Should().Be("applied");
        var saved = await kit.OrderAsync(backup.Id);
        saved.IsTentativeBackup.Should().BeFalse();
        saved.BackupSetAt.Should().NotBeNull().And.BeOnOrAfter(before).And.BeOnOrBefore(after);
        saved.Price.Should().Be(100m);
        saved.PriceSetAt.Should().BeNull("fiyat değişmedi");
        saved.SyncVersion.Should().Be(2);
        (await kit.MovementsAsync(backup.Id)).Select(m => (m.Quantity, m.Reason))
            .Should().Equal((-1, StockMovementReason.Sale));
    }

    /// <summary>
    /// Yeni fiyatla onay: <c>Price</c> ve <c>PriceSetAt</c> (onayla aynı an); <c>PriceCorrectedAt</c> ve
    /// <c>PaidPrice</c> yazılmaz. Bağlı türetilmiş açık dosya (olağan değil) onaylanan yedeği tutara katar (K7, DM7).
    /// Aynı fiyat verilirse fiyat birimi değişmez.
    /// </summary>
    [Fact]
    public async Task ConfirmBackup_yeni_fiyatla_fiyat_damgasi_ve_dosya_turetmesi()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = Guid.NewGuid().ToString("N");
        var open = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 100m, derived: true, version: 1);
        await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.ShipmentId = open.Id; });
        var backup = await kit.SeedOrderAsync(session, o =>
        {
            o.IsTentativeBackup = true;
            o.CustomerId = customer;
            o.ShipmentId = open.Id;
        });
        var samePrice = await kit.SeedOrderAsync(session, o => o.IsTentativeBackup = true);

        var resp = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), backup, 80m));
        var same = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), samePrice, 100m));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var saved = await kit.OrderAsync(backup.Id);
        saved.Should().BeEquivalentTo(new
        {
            IsTentativeBackup = false, Price = 80m, PriceCorrectedAt = (DateTimeOffset?)null,
            PaidPrice = (decimal?)null, SyncVersion = 2,
        });
        saved.PriceSetAt.Should().NotBeNull().And.Be(saved.BackupSetAt);
        (await kit.ShipmentAsync(open.Id)).Should().BeEquivalentTo(new { CumulativeAmount = 180m, Version = 2 });

        same.StatusCode.Should().Be(HttpStatusCode.OK, await same.Content.ReadAsStringAsync());
        var unchangedPrice = await kit.OrderAsync(samePrice.Id);
        unchangedPrice.IsTentativeBackup.Should().BeFalse();
        unchangedPrice.BackupSetAt.Should().NotBeNull();
        unchangedPrice.PriceSetAt.Should().BeNull("aynı fiyat fiyat birimine dokunmaz");
    }

    /// <summary>Geçici yedek olmayan sipariş: etkisiz — durum <c>unchanged</c>, damga yok, sürüm ilerlemez; fiyat
    /// verilse de yazılmaz.</summary>
    [Fact]
    public async Task ConfirmBackup_gecici_olmayan_sipariste_etkisiz()
    {
        var kit = await Kit.CreateAsync(_factory);
        var order = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released));

        var resp = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), order, 80m));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var body = await Kit.ReadAsync(resp);
        body.Status.Should().Be("unchanged");
        Guids(body.Result, "skipped").Should().Equal(order.Id);
        (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new
        {
            Price = 100m, SyncVersion = 1, BackupSetAt = (DateTimeOffset?)null, PriceSetAt = (DateTimeOffset?)null,
        });
        (await kit.LogsAsync()).Should().ContainSingle().Which.Status.Should().Be("unchanged");
    }

    /// <summary>
    /// Ret: devredilmemiş yayın 409 <c>session-live</c>; kargoya verilmiş dosyaya bağlı yedeğin fiyatı değişmez (K6) — 409
    /// <c>shipment-shipped</c>, hiçbir şey yazılmaz (fiyatsız onay geçer); eksi fiyat ve yedeği kapsamayan
    /// <c>expected</c> 400.
    /// </summary>
    [Fact]
    public async Task ConfirmBackup_retleri()
    {
        var kit = await Kit.CreateAsync(_factory);
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Live), o => o.IsTentativeBackup = true);
        var customer = Guid.NewGuid().ToString("N");
        var shipped = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 100m, derived: true, version: 3);
        var inShipped = await kit.SeedOrderAsync(released, o =>
        {
            o.IsTentativeBackup = true;
            o.CustomerId = customer;
            o.ShipmentId = shipped.Id;
        });
        var other = await kit.SeedOrderAsync(released, o => o.IsTentativeBackup = true);

        var liveResp = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), live));
        var shippedResp = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), inShipped, 80m));
        var negative = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), other, -1m));
        var notCovering = await kit.SendAsync(kit.Body(
            Guid.NewGuid(), "confirm-backup", new { backupOrderId = other.Id }, [(inShipped.Id, 1)]));

        liveResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Kit.ProblemAsync(liveResp)).GetProperty("title").GetString().Should().Be("session-live");
        shippedResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await Kit.ProblemAsync(shippedResp);
        problem.GetProperty("title").GetString().Should().Be("shipment-shipped");
        problem.GetProperty("shipmentId").GetGuid().Should().Be(shipped.Id);
        problem.GetProperty("current").EnumerateArray().Should().ContainSingle();
        foreach (var resp in new[] { negative, notCovering })
        {
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Kit.ProblemAsync(resp)).GetProperty("title").GetString().Should().Be("invalid-payload");
        }
        foreach (var order in new[] { live, inShipped, other })
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new
            {
                IsTentativeBackup = true, Price = 100m, SyncVersion = 1, BackupSetAt = (DateTimeOffset?)null,
            });
        (await kit.LogsAsync()).Should().BeEmpty();

        var withoutPrice = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), inShipped));
        withoutPrice.StatusCode.Should().Be(HttpStatusCode.OK, await withoutPrice.Content.ReadAsStringAsync());
        (await kit.OrderAsync(inShipped.Id)).IsTentativeBackup.Should().BeFalse();
        (await kit.ShipmentAsync(shipped.Id)).Should().BeEquivalentTo(new { CumulativeAmount = 100m, Version = 3 },
            "Shipped dosyanın tutarı donmuştur");
    }

    [Fact]
    public async Task AddBackup_GecersizAsilVeyaVaryant_OnaydaUrunDuzeyineDusmez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (product, variant) = await kit.SeedVariantAsync();
        var otherProduct = await kit.SeedProductAsync();
        var parents = new[]
        {
            await kit.SeedOrderAsync(session, o => { o.ProductId = product; o.IsShippingFee = true; }),
            await kit.SeedOrderAsync(session, o => { o.ProductId = product; o.IsBackupPromoted = true; }),
            await kit.SeedOrderAsync(session, o => (o.ProductId, o.ProductVariantId) = (otherProduct, variant)),
        };
        foreach (var parent in parents)
        {
            var id = Guid.NewGuid();
            var add = await kit.SendAsync(kit.AddBackup(Guid.NewGuid(), id, parent.Id, Kit.BackupCustomer.New(), null));
            add.StatusCode.Should().Be(HttpStatusCode.OK, await add.Content.ReadAsStringAsync());
            var backup = await kit.OrderAsync(id);
            backup.ProductId.Should().BeNull();
            backup.ProductVariantId.Should().BeNull();
            var confirm = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), backup));
            confirm.StatusCode.Should().Be(HttpStatusCode.OK, await confirm.Content.ReadAsStringAsync());
            (await kit.MovementsAsync(id)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task KomutKapsami_YalnizEklenenAslinKesinYedeginiBaglar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (product, variant) = await kit.SeedVariantAsync();
        var existing = await kit.SeedOrderAsync(session, o => o.ProductId = product);
        var inserted = new Order
        {
            Id = Guid.NewGuid(), LicenseId = kit.LicenseId, SessionId = session, AddedAt = Kit.StartedAt,
            ProductId = product, ProductVariantId = variant, CustomerId = Guid.NewGuid().ToString("N"),
        };
        Task<Order> SeedBackup(Guid id) => kit.SeedOrderAsync(session, o =>
        {
            o.IsBackupPromoted = true;
            o.ParentOrderId = id;
        });
        var backup = await SeedBackup(inserted.Id);
        var untouched = await SeedBackup(existing.Id);

        using var scope = _factory.Services.CreateScope();
        var handler = new InsertParent(inserted, existing.Id);
        var service = ActivatorUtilities.CreateInstance<SalesCommandService>(
            scope.ServiceProvider, new List<ISalesCommandHandler> { handler });
        var request = new SalesCommandRequest(Guid.NewGuid(), handler.Kind,
            JsonSerializer.SerializeToElement(handler.CanonicalPayload), [], kit.ReplicaId, 2, 1);
        var result = await service.ExecuteAsync(kit.LicenseId, request, Kit.WpfUserAgent, default);
        result.Should().BeOfType<SalesCommandSucceeded>().Which.Response.Orders
            .Should().ContainSingle().Which.Id.Should().Be(inserted.Id);
        var linked = await kit.OrderAsync(backup.Id);
        linked.ProductId.Should().Be(product);
        linked.ProductVariantId.Should().Be(variant);
        linked.SyncVersion.Should().Be(backup.SyncVersion + 1);
        linked.UpdatedAt.Should().BeAfter(backup.UpdatedAt);
        foreach (var order in new[] { inserted, backup })
            (await kit.MovementsAsync(order.Id)).Should().ContainSingle().Which.Quantity.Should().Be(-1);
        (await kit.OrderAsync(untouched.Id)).ProductId.Should().BeNull();
        (await kit.MovementsAsync(untouched.Id)).Should().BeEmpty();
    }

    // Bugünkü işleyiciler asıl eklemiyor. Yalnız bu servis örneğinde kapsamın ekleme yolunu sür.
    private sealed class InsertParent(Order order, Guid existingId) : ISalesCommandHandler, ISalesCommand
    {
        public string Kind => AddBackupCommandHandler.KindName;
        public object CanonicalPayload => new { order.Id };
        public IReadOnlyList<Guid> OrderIds => [order.Id];

        public bool TryParse(JsonElement payload, IReadOnlyList<SalesCommandExpected> expected,
            [NotNullWhen(true)] out ISalesCommand? command, [NotNullWhen(false)] out string? error)
        {
            command = this;
            error = null;
            return true;
        }

        public async Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct)
        {
            await scope.LoadOrdersAsync([existingId], ct);
            scope.AddOrder(order);
            return new SalesCommandOutcome(OrderIds, []);
        }
    }

    private static List<Guid> Guids(JsonElement result, string property) =>
        result.GetProperty(property).EnumerateArray().Select(e => e.GetGuid()).ToList();
}
