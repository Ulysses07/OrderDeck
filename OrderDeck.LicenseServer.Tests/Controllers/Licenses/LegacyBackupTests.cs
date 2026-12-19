using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;
using static OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>Aynı HTTP sözleşmesi InMemory ve SQL Server'da. Yarış ve geri alma yalnız SQL Server'da sınanır.</summary>
public abstract class LegacyBackupCases
{
    protected abstract Task<Kit> CreateAsync(SalesSyncMode mode = SalesSyncMode.Off);

    private protected static async Task<(Item Parent, Item Backup)> PairAsync(Kit kit)
    {
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (product, variant) = await kit.SeedVariantAsync();
        var parent = NewItem(session) with { ProductId = product, ProductVariantId = variant };
        return (parent, NewItem(session) with
        {
            IsBackupPromoted = true, IsTentativeBackup = true, ParentOrderId = parent.Id,
        });
    }

    private protected static Task<HttpResponseMessage> PostAsync(
        Kit kit, bool backfill, Item[] orders, bool catalogAware = true, int seenMode = 0) =>
        backfill
            ? kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/sales/backfill",
                SalesBackfillTests.Body(kit.OwnerReplicaId, [], orders, [], catalogAware, seenMode))
            : kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
                new { orders, catalogAware, replicaId = kit.OwnerReplicaId, protocol = 2, seenMode, format = 2 });

    private protected static async Task<Order> SaveV1BackupAsync(Kit kit, Item backup)
    {
        using var response = await kit.Client.PostAsJsonAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
            new { orders = new[] { backup }, catalogAware = true });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var saved = await kit.OrderAsync(backup.Id);
        saved.ParentOrderId.Should().BeNull();
        saved.ProductId.Should().BeNull();
        saved.ProductVariantId.Should().BeNull();
        saved.IsTentativeBackup.Should().Be(backup.IsTentativeBackup);
        return saved;
    }

    private protected static async Task SendAsync(Kit kit, bool backfill, params Item[] orders)
    {
        using var response = await PostAsync(kit, backfill, orders);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var rows = (backfill ? result.GetProperty("orders") : result).EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("id").GetGuid()).Should().Equal(orders.Select(o => o.Id));
        rows.Should().OnlyContain(r => r.GetProperty("status").GetString() != "rejected");
    }

    private protected static async Task CheckLinkAsync(Kit kit, Item parent, Item backup)
    {
        var saved = await kit.OrderAsync(backup.Id);
        saved.ParentOrderId.Should().Be(parent.Id);
        saved.ProductId.Should().Be(parent.ProductId);
        saved.ProductVariantId.Should().Be(parent.ProductVariantId);
    }

    private protected static async Task CheckConflictAndRetryAsync(
        Kit kit, bool backfill, Item parent, Item open, Order before, HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be("sync-conflict");
        (await kit.OrdersWithIdAsync(parent.Id)).Should().BeEmpty();
        var confirmed = await kit.OrderAsync(open.Id);
        confirmed.ParentOrderId.Should().Be(parent.Id);
        confirmed.IsTentativeBackup.Should().BeFalse();
        confirmed.ProductId.Should().BeNull();
        confirmed.SyncVersion.Should().Be(before.SyncVersion + 1);
        await CheckLedgerAsync(kit, parent, open, [], []);

        await SendAsync(kit, backfill, parent, open);
        await CheckLinkAsync(kit, parent, open);
        (await kit.OrderAsync(open.Id)).SyncVersion.Should().Be(confirmed.SyncVersion + 1);
        await CheckLedgerAsync(kit, parent, open, [-1], [-1]);
    }

    private protected static async Task CheckLedgerAsync(Kit kit, Item parent, Item backup, int[] sales, int[] backups)
    {
        var movements = await kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == kit.LicenseId).ToListAsync());
        movements.Sum(m => m.Quantity).Should().Be(sales.Sum() + backups.Sum());
        movements.Should().HaveCount(sales.Length + backups.Length);
        movements.Where(m => m.OrderId == parent.Id).Select(m => m.Quantity).Should().BeEquivalentTo(sales);
        movements.Where(m => m.OrderId == backup.Id).Select(m => m.Quantity).Should().BeEquivalentTo(backups);
        foreach (var m in movements)
        {
            m.ProductId.Should().Be(parent.ProductId!.Value);
            m.ProductVariantId.Should().Be(parent.ProductVariantId);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task EskiYedek_V2Push_Iptal_Onay_AyniVaryant(bool backfill, bool backupFirst, bool separate)
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        if (separate)
        {
            await SendAsync(kit, backfill, backup);
            await CheckLedgerAsync(kit, parent, backup, [], []);
            await SendAsync(kit, backfill, parent);
            (await kit.OrderAsync(backup.Id)).SyncVersion.Should().Be(0, "ters sorgu açık adayı yazmaz");
        }
        else
        {
            await SendAsync(kit, backfill, backupFirst ? [backup, parent] : [parent, backup]);
            await CheckLinkAsync(kit, parent, backup);
        }
        await CheckLedgerAsync(kit, parent, backup, [-1], []);
        var cancelled = parent with { CancelledAt = Kit.StartedAt.AddHours(1) };
        if (!separate)
        {
            await SendAsync(kit, false, cancelled);
            await CheckLedgerAsync(kit, parent, backup, [-1, 1], []);
        }
        // Ayrı partilerde aday → asıl → onay. Üçüncü partiden sonra iki satış vardır.
        int[] sales = separate ? [-1] : [-1, 1];
        var confirmed = backup with { IsTentativeBackup = false };
        await SendAsync(kit, false, confirmed);
        await CheckLedgerAsync(kit, parent, backup, sales, [-1]);
        await CheckLinkAsync(kit, parent, backup);
        (await kit.OrderAsync(backup.Id)).SyncVersion.Should().Be(1);
        await SendAsync(kit, false, confirmed);
        await CheckLedgerAsync(kit, parent, backup, sales, [-1]);
        if (separate) await SendAsync(kit, false, cancelled);
        await CheckLedgerAsync(kit, parent, backup, [-1, 1], [-1]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AcikEskiYedek_IlkOnay_KayitliAsildanBaglanir(bool command, bool cancel)
    {
        var kit = await CreateAsync(command ? SalesSyncMode.On : SalesSyncMode.Off);
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, false, parent);
        var open = await kit.SeedOrderAsync(parent.SessionId, o =>
        {
            o.Id = backup.Id;
            o.ParentOrderId = parent.Id;
            o.IsBackupPromoted = o.IsTentativeBackup = true;
        });
        if (cancel)
        {
            if (command)
                (await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "İptal", await kit.OrderAsync(parent.Id))))
                    .StatusCode.Should().Be(HttpStatusCode.OK);
            else
                await SendAsync(kit, false, parent with { CancelledAt = Kit.StartedAt.AddHours(1) });
        }
        int[] sales = cancel ? [-1, 1] : [-1];
        await CheckLedgerAsync(kit, parent, backup, sales, []);
        var confirm = kit.ConfirmBackup(Guid.NewGuid(), open);
        for (var i = 0; i < 2; i++)
        {
            if (command)
            {
                var response = await kit.SendAsync(confirm);
                response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                (await Kit.ReadAsync(response)).Orders.Should().ContainSingle().Which.Id.Should().Be(open.Id);
            }
            else
                await SendAsync(kit, false, backup with { IsTentativeBackup = false, ParentOrderId = null });
            await CheckLedgerAsync(kit, parent, backup, sales, [-1]);
            await CheckLinkAsync(kit, parent, backup);
            (await kit.OrderAsync(open.Id)).SyncVersion.Should().Be(open.SyncVersion + (command ? 1 : i + 1));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task AsilSonraGelir_KesinYedekBirKezDuser(bool backfill, bool confirmedAtInsert, bool cancelled)
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        var confirmed = backup with { IsTentativeBackup = false };
        var other = confirmed with { Id = Guid.NewGuid(), SessionId = await kit.SeedSessionAsync(Kit.Phase.Released) };
        await SendAsync(kit, backfill, confirmedAtInsert ? confirmed : backup, other);
        if (!confirmedAtInsert) await SendAsync(kit, false, confirmed);
        var before = await kit.OrderAsync(backup.Id);
        before.ProductId.Should().BeNull();
        await CheckLedgerAsync(kit, parent, backup, [], []);

        var cancelledParent = parent with { CancelledAt = Kit.StartedAt.AddHours(1) };
        await SendAsync(kit, backfill, cancelled ? cancelledParent : parent);
        var linked = await kit.OrderAsync(backup.Id);
        await CheckLedgerAsync(kit, parent, backup, cancelled ? [] : [-1], [-1]);
        int[] sales = cancelled ? [] : [-1, 1];
        if (!cancelled) await SendAsync(kit, false, cancelledParent);
        await CheckLedgerAsync(kit, parent, backup, sales, [-1]);
        await CheckLinkAsync(kit, parent, backup);
        linked.SyncVersion.Should().Be(before.SyncVersion + 1);
        linked.UpdatedAt.Should().BeAfter(before.UpdatedAt);
        (await kit.MovementsAsync(backup.Id)).Single().OccurredAt.Should().Be(backup.AddedAt);
        var untouched = await kit.OrderAsync(other.Id);
        untouched.ProductId.Should().BeNull();
        untouched.SyncVersion.Should().Be(0);

        await SendAsync(kit, true, cancelledParent, confirmed);
        (await kit.OrderAsync(backup.Id)).SyncVersion.Should().Be(linked.SyncVersion);
        await SendAsync(kit, false, cancelledParent, confirmed);
        await CheckLedgerAsync(kit, parent, backup, sales, [-1]);
    }

    /// <summary>
    /// İade kuralı açıkken (iade planı G14) asıl siparişin iptali kargo kararına uyar, yedek onayı S02'nin kuralıyla
    /// düşer. Kargodan önce iptal edilen asıl +1 alır, yedek −1: net −1. Kargolanmış dosyadaki asıl iptali artış yazmaz,
    /// ayrı onaylanan yedek de düşer: fiziksel dönüşe dek net −2. Tekrarda hareket sayısı sabit.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task YeniKural_AsilIptaliVeYedekOnayi_KargoyaGoreNet(bool shipped, bool backfill)
    {
        var kit = await CreateAsync();
        await kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt = DateTimeOffset.UtcNow);
        var (parent, backup) = await PairAsync(kit);
        var file = await kit.SeedShipmentAsync(
            parent.CustomerId, shipped ? ShipmentStatus.Shipped : ShipmentStatus.Pending, parent.Price, derived: false);
        var linked = parent with { ShipmentId = file.Id };
        await SendAsync(kit, backfill, linked, backup);
        await CheckLedgerAsync(kit, parent, backup, [-1], []);

        var cancelled = linked with { CancelledAt = Kit.StartedAt.AddHours(1) };
        await SendAsync(kit, false, cancelled);
        (await kit.OrderAsync(parent.Id)).StockCancellation.Should()
            .Be(shipped ? StockCancellation.AfterShipment : StockCancellation.BeforeShipment);
        int[] sales = shipped ? [-1] : [-1, 1];
        await CheckLedgerAsync(kit, parent, backup, sales, []);

        var confirmed = backup with { IsTentativeBackup = false };
        await SendAsync(kit, false, confirmed);
        await CheckLinkAsync(kit, parent, backup);
        await CheckLedgerAsync(kit, parent, backup, sales, [-1]);
        await SendAsync(kit, backfill, cancelled, confirmed);
        await SendAsync(kit, false, cancelled, confirmed);
        await CheckLedgerAsync(kit, parent, backup, sales, [-1]);
    }

    [Fact]
    public async Task GeriDoldurma_AcikV1AdayinBosEbeveyniVeUrunuTekSurumdeDolar()
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, true, parent);
        var v1 = await kit.Client.PostAsJsonAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
            new { orders = new[] { backup }, catalogAware = true });
        v1.StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.OrderAsync(backup.Id)).ParentOrderId.Should().BeNull();

        await SendAsync(kit, true, backup);
        await CheckLinkAsync(kit, parent, backup);
        await SendAsync(kit, true, backup);
        (await kit.OrderAsync(backup.Id)).SyncVersion.Should().Be(1);
        await CheckLedgerAsync(kit, parent, backup, [-1], []);
        await SendAsync(kit, false, backup with { IsTentativeBackup = false });
        await CheckLedgerAsync(kit, parent, backup, [-1], [-1]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task KesinV1Yedegi_EbeveynVeAsilAyniPartide_IkiSatisBirKezYazilir(bool backfill, bool backupFirst)
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        var confirmed = backup with { IsTentativeBackup = false };
        var before = await SaveV1BackupAsync(kit, confirmed);
        var existing = await kit.SeedOrderAsync(parent.SessionId, o => o.ProductId = parent.ProductId);
        var other = confirmed with { Id = Guid.NewGuid(), ParentOrderId = existing.Id };
        await SaveV1BackupAsync(kit, other);
        await CheckLedgerAsync(kit, parent, confirmed, [], []);

        Item[] batch = backupFirst ? [confirmed, parent, other] : [parent, confirmed, other];
        await SendAsync(kit, backfill, batch);
        var saved = await kit.OrderAsync(confirmed.Id);
        saved.ParentOrderId.Should().Be(parent.Id);
        saved.SyncVersion.Should().Be(before.SyncVersion + 1);
        saved.UpdatedAt.Should().BeAfter(before.UpdatedAt);
        (await kit.OrderAsync(other.Id)).ProductId.Should().BeNull("bu asıl daha önce kaydedilmişti");
        await CheckLedgerAsync(kit, parent, confirmed, [-1], [-1]);
        await CheckLinkAsync(kit, parent, confirmed);

        await SendAsync(kit, backfill, batch);
        await CheckLedgerAsync(kit, parent, confirmed, [-1], [-1]);
        var cancelled = parent with { CancelledAt = Kit.StartedAt.AddHours(1) };
        await SendAsync(kit, false, cancelled);
        await CheckLedgerAsync(kit, parent, confirmed, [-1, 1], [-1]);
        await SendAsync(kit, backfill, cancelled, confirmed);
        await CheckLedgerAsync(kit, parent, confirmed, [-1, 1], [-1]);
    }
}

public sealed class LegacyBackupTests(SalesSyncConfiguredApiFactory factory)
    : LegacyBackupCases, IClassFixture<SalesSyncConfiguredApiFactory>
{
    protected override Task<Kit> CreateAsync(SalesSyncMode mode = SalesSyncMode.Off) => Kit.CreateAsync(factory, mode);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TersSorgu_EskiIzlenenV1Yedegi_CakismaVeTekrar(bool backfill)
    {
        // İzleyicide eski satır varken depoda yeni sürüm var. Kilit bekleyişi SQL testinde sınanır.
        using var stale = new StaleBackupFactory();
        var kit = await Kit.CreateAsync(stale, SalesSyncMode.Off);
        var (parent, backup) = await PairAsync(kit);
        var open = backup with { ParentOrderId = null };
        var before = await SaveV1BackupAsync(kit, open);
        using var scope = stale.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var fresh = await db.Orders.SingleAsync(o => o.Id == backup.Id);
        stale.OnRead = order =>
        {
            order.Id.Should().Be(backup.Id);
            order.ParentOrderId.Should().BeNull();
            fresh.ParentOrderId = parent.Id;
            fresh.IsTentativeBackup = false;
            fresh.SyncVersion++;
            db.SaveChanges();
        };

        var response = await PostAsync(kit, backfill, [parent, open]);
        stale.OnRead.Should().BeNull();
        stale.SaveAttempted.Should().BeFalse();
        await CheckConflictAndRetryAsync(kit, backfill, parent, open, before, response);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TersSorgu_YalnizSurumVeyaEbeveynDegisirse_YazmadanCakisma(bool versionOnly)
    {
        using var stale = new StaleBackupFactory();
        var kit = await Kit.CreateAsync(stale, SalesSyncMode.Off);
        var (parent, backup) = await PairAsync(kit);
        var confirmed = backup with
        {
            IsTentativeBackup = false, ParentOrderId = versionOnly ? parent.Id : null,
        };
        await SendAsync(kit, false, confirmed);
        using var scope = stale.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var fresh = await db.Orders.SingleAsync(o => o.Id == backup.Id);
        stale.OnRead = _ =>
        {
            if (versionOnly) fresh.SyncVersion++;
            else fresh.ParentOrderId = parent.Id;
            db.SaveChanges();
        };

        using var response = await PostAsync(kit, true, [parent, confirmed]);
        stale.OnRead.Should().BeNull();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        stale.SaveAttempted.Should().BeFalse();
        (await kit.OrdersWithIdAsync(parent.Id)).Should().BeEmpty();
        await CheckLedgerAsync(kit, parent, confirmed, [], []);
    }

    private sealed class StaleBackupFactory : ApiFactory, IMaterializationInterceptor
    {
        public Action<Order>? OnRead;
        public bool SaveAttempted { get; private set; }

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(this);

        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (entity is Order order && Interlocked.Exchange(ref OnRead, null) is { } onRead)
            {
                data.Context.SavingChanges += (_, _) => SaveAttempted = true;
                onRead(order);
            }
            return entity;
        }
    }

    [Fact]
    public async Task GecersizEbeveyn_Ve_BagsizV1_TahminleStokDusurmez()
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        var other = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        // Oturum ve ürün bile tutsa asıl başka lisansınsa güvenilmez.
        var foreign = await other.SeedOrderAsync(parent.SessionId, o => o.ProductId = parent.ProductId);
        var foreignProduct = await other.SeedProductAsync();
        var wrongProduct = await kit.SeedProductAsync();
        var otherSession = await kit.SeedSessionAsync(Kit.Phase.Released);
        Item Parent() => parent with { Id = Guid.NewGuid() };
        var noSession = Parent() with { SessionId = null };
        var invalid = new[]
        {
            Parent() with { IsShippingFee = true },
            Parent() with { IsBackupPromoted = true },
            Parent() with { IsTentativeBackup = true },
            Parent() with { SessionId = otherSession },
            noSession,
            Parent() with { ProductId = null, ProductVariantId = null },
            Parent() with { ProductId = foreignProduct, ProductVariantId = null },
            Parent() with { ProductId = wrongProduct },
            Parent() with { ProductVariantId = Guid.NewGuid() },
        };
        await SendAsync(kit, false, [parent, .. invalid]);
        Item Confirmed(Guid id) => backup with
        {
            Id = Guid.NewGuid(), ParentOrderId = id, IsTentativeBackup = false,
        };
        var self = Confirmed(parent.Id);
        Item[] backups =
        [
            .. invalid.Select(p => Confirmed(p.Id)), Confirmed(foreign.Id), Confirmed(Guid.NewGuid()),
            self with { ParentOrderId = self.Id }, Confirmed(parent.Id) with { SessionId = null },
            Confirmed(noSession.Id) with { SessionId = null },
            Confirmed(parent.Id) with { IsBackupPromoted = false },
        ];
        await SendAsync(kit, false, backups);
        var v1 = Confirmed(parent.Id) with { CustomerId = parent.CustomerId };
        var response = await kit.Client.PostAsJsonAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
            new { orders = new[] { v1 }, catalogAware = true });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.OrderAsync(v1.Id)).ParentOrderId.Should().BeNull();
        foreach (var item in backups.Append(v1))
        {
            var saved = await kit.OrderAsync(item.Id);
            saved.ProductId.Should().BeNull();
            saved.ProductVariantId.Should().BeNull();
            (await kit.MovementsAsync(item.Id)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task KesinYedek_AsillaAyniPartideTekrarGelirseTekSurumVeTekHareket()
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        var confirmed = backup with { IsTentativeBackup = false };
        await SendAsync(kit, false, confirmed);
        await SendAsync(kit, false, confirmed, parent);
        await CheckLinkAsync(kit, parent, backup);
        (await kit.OrderAsync(backup.Id)).SyncVersion.Should().Be(1);
        await CheckLedgerAsync(kit, parent, backup, [-1], [-1]);
    }

    [Fact]
    public async Task DoluVeyaCelikiskiliBagKorunur_UrunDuzeyindeVaryantTahminEdilmez()
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        var product = await kit.SeedProductAsync();
        var productOnly = parent with { Id = Guid.NewGuid(), ProductId = product, ProductVariantId = null };
        var filled = backup with { Id = Guid.NewGuid(), ProductId = product };
        var partial = backup with { Id = Guid.NewGuid(), ProductVariantId = parent.ProductVariantId };
        var open = backup with { ParentOrderId = productOnly.Id };
        await SendAsync(kit, false, filled, partial, open);
        await SendAsync(kit, true, parent, productOnly);
        await SendAsync(kit, false,
            filled with { IsTentativeBackup = false, ProductId = parent.ProductId },
            partial with { IsTentativeBackup = false },
            open with { IsTentativeBackup = false, ParentOrderId = parent.Id });
        var saved = await kit.OrderAsync(filled.Id);
        saved.ProductId.Should().Be(product);
        saved.ProductVariantId.Should().BeNull();
        (await kit.OrderAsync(partial.Id)).ProductId.Should().BeNull();
        (await kit.OrderAsync(partial.Id)).ProductVariantId.Should().Be(partial.ProductVariantId);
        (await kit.MovementsAsync(partial.Id)).Should().BeEmpty();
        await CheckLinkAsync(kit, productOnly, open);
        var movement = (await kit.MovementsAsync(open.Id)).Should().ContainSingle().Subject;
        movement.Quantity.Should().Be(-1);
        movement.ProductId.Should().Be(product);
        movement.ProductVariantId.Should().BeNull();
    }

    [Fact]
    public async Task ReddedilenVeyaDegismeyenOnay_BagTamamlamaz()
    {
        var kit = await CreateAsync(SalesSyncMode.On);
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, false, parent);
        var open = await kit.SeedOrderAsync(parent.SessionId, o =>
        {
            o.Id = backup.Id;
            o.IsBackupPromoted = o.IsTentativeBackup = true;
            o.ParentOrderId = parent.Id;
        });
        var stale = await kit.SendAsync(kit.Body(Guid.NewGuid(), "confirm-backup",
            new { backupOrderId = open.Id }, [(open.Id, 0)]));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await kit.OrderAsync(open.Id)).SyncVersion.Should().Be(open.SyncVersion);
        var push = await PostAsync(kit, false, [backup with { IsTentativeBackup = false }], seenMode: 1);
        push.StatusCode.Should().Be(HttpStatusCode.OK);
        (await push.Content.ReadFromJsonAsync<V2Result[]>())!.Single().Status.Should().Be("rejected");
        var saved = await kit.OrderAsync(open.Id);
        saved.IsTentativeBackup.Should().BeTrue();
        saved.ProductId.Should().BeNull();

        var confirmed = await kit.SeedOrderAsync(parent.SessionId, o =>
        {
            o.IsBackupPromoted = true;
            o.ParentOrderId = parent.Id;
        });
        var unchanged = await kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), confirmed));
        (await Kit.ReadAsync(unchanged)).Status.Should().Be("unchanged");
        (await kit.OrderAsync(confirmed.Id)).SyncVersion.Should().Be(confirmed.SyncVersion);
        (await kit.OrderAsync(confirmed.Id)).ProductId.Should().BeNull();
        await CheckLedgerAsync(kit, parent, backup, [-1], []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KatalogBilmeyenIstek_GecGelenAsildaDeftereDokunmaz(bool backfill)
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, false, backup with { IsTentativeBackup = false });
        var response = await PostAsync(kit, backfill, [parent], catalogAware: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await CheckLedgerAsync(kit, parent, backup, [], []);
    }
}
