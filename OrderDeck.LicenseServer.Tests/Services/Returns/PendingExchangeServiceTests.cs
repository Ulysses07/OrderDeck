using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;
using static OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// G25: bekleyen değişim notu (iade planı 2026-12-16 G25, "Değişim notu ve stok gösterimi"). Not yalnız istenen
/// varyantın kaydıdır: stok hareketi üretmez, satış notu aramaz, not satış aramaz. Sahip notu "Gönderildi" ya da "İptal"
/// ile bir kez kapatır. Örnekte aynı müşterinin aynı ürününden iki siparişi (M) iade edilir, ikisi için de L istenir;
/// hedefte panelin mal kabulüyle 5 adet vardır. Olağan satış gerçek <c>orders/sync</c> ucundan yazılır, bakiye panelin
/// stok ucundan okunur.
///
/// <para>Neden gerçek SQL Server: kapatma koşullu güncellemedir (<see cref="PendingExchange.Status"/> jetonu); iki
/// kararın ayrı bağlantılarda yarışı InMemory'de görünmez. Sıralı yarış <see cref="RaceSaveHook"/> ile kurulur (kaydın
/// hemen öncesinde rakip karar kesinleşir), ayrıca iki karar gerçekten aynı anda da gönderilir. Kişisel veri yok:
/// müşteri ve operatör kimlikleri üretilir.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PendingExchangeServiceTests : IAsyncLifetime
{
    private const string TargetSize = "L";
    private const string Color = "Lacivert";

    private readonly SqlServerContainerFixture _sql;
    private RaceRelationalApiFactory _factory = null!;

    public PendingExchangeServiceTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() =>
        _factory = new RaceRelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task NotKapat_IkiKarar_TekSonuc()
    {
        var s = await SeedAsync();
        var notes = await OpenNotesAsync(s);
        var opened = await NotesAsync(s);
        var moves = await MovementCountAsync(s);
        var (first, second) = (notes[0], notes[1]);
        var owner = (Guid?)null;
        var staff = Guid.NewGuid();

        // Sıralı yarış: "Gönderildi" kaydından hemen önce "İptal" ayrı bağlantıdan kesinleşir. İlk kesinleşen geçer,
        // kaybeden güncel kararı okur: istediğinden farklıdır, yani çatışma.
        PendingExchangeStatus? rival = null;
        _factory.Hook.Once(async () => rival = await CloseAsync(s, first, PendingExchangeStatus.Cancelled, staff));
        var lost = await CloseAsync(s, first, PendingExchangeStatus.Dispatched, owner);
        rival.Should().Be(PendingExchangeStatus.Cancelled);
        lost.Should().Be(PendingExchangeStatus.Cancelled, "kaybeden kararı yazmaz, kazananı okur");
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "kaybedenin koşullu güncellemesi açık notu bulamadı");

        var closed = await NoteAsync(s, first);
        closed.Should().BeEquivalentTo(
            Opened(opened, first), o => o.Excluding(n => n.Status).Excluding(n => n.ClosedAt)
                .Excluding(n => n.ClosedByOperatorId));
        closed.Status.Should().Be(PendingExchangeStatus.Cancelled);
        closed.ClosedAt.Should().NotBeNull();
        closed.ClosedByOperatorId.Should().Be(staff);

        // Aynı karar tekrarı etkisiz: ilk zaman ve kapatan korunur. Farklı karar çatışmadır, yazmaz; not yeniden açılmaz.
        (await CloseAsync(s, first, PendingExchangeStatus.Cancelled, owner)).Should().Be(PendingExchangeStatus.Cancelled);
        (await NoteAsync(s, first)).Should().BeEquivalentTo(closed);
        (await CloseAsync(s, first, PendingExchangeStatus.Dispatched, staff)).Should().Be(PendingExchangeStatus.Cancelled);
        (await NoteAsync(s, first)).Should().BeEquivalentTo(closed);
        var reopen = () => CloseAsync(s, first, PendingExchangeStatus.Open, owner);
        (await reopen.Should().ThrowAsync<InvalidReturnException>()).Which.Code
            .Should().Be(PendingExchangeService.CodeInvalidStatus);
        (await NoteAsync(s, first)).Should().BeEquivalentTo(closed);

        // Başka lisansın notu bulunmaz; yazım yok.
        var other = await s.Kit.SecondLicenseAsync(SalesSyncMode.Off);
        var foreign = () => CloseAsync(other.LicenseId, second, PendingExchangeStatus.Dispatched, owner);
        await foreign.Should().ThrowAsync<KeyNotFoundException>();

        // Diğer not açık kalır; satışsız iptalde hedef 5, kapatma hareket yazmaz.
        (await NoteAsync(s, second)).Should().BeEquivalentTo(Opened(opened, second));
        (await BalanceAsync(s)).Should().Be(5);
        (await ReservedAsync(s)).Should().Be(1, "yalnız açık not sayılır");
        (await MovementCountAsync(s)).Should().Be(moves);

        // Gerçek eşzamanlılık: iki karar ayrı bağlantılardan aynı anda. Biri geçer, öbürü kazananı okur.
        var t = await SeedAsync();
        var pair = await OpenNotesAsync(t);
        var dispatcher = Guid.NewGuid();
        var canceller = Guid.NewGuid();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = Task.Run(async () =>
        {
            await start.Task;
            return await CloseAsync(t, pair[0], PendingExchangeStatus.Dispatched, dispatcher);
        });
        var cancel = Task.Run(async () =>
        {
            await start.Task;
            return await CloseAsync(t, pair[0], PendingExchangeStatus.Cancelled, canceller);
        });
        start.SetResult();
        var results = await Task.WhenAll(dispatch, cancel);

        results.Distinct().Should().ContainSingle("iki çağrı da tek son kararı görür");
        var decided = await NoteAsync(t, pair[0]);
        decided.Status.Should().Be(results[0]);
        decided.ClosedByOperatorId.Should().Be(
            decided.Status == PendingExchangeStatus.Dispatched ? dispatcher : canceller, "kararı yalnız kazanan yazar");
        (await NoteAsync(t, pair[1])).Status.Should().Be(PendingExchangeStatus.Open);
        (await BalanceAsync(t)).Should().Be(5);
    }

    [Fact]
    public async Task SatisYazildi_NotAcikKalir()
    {
        var s = await SeedAsync();
        var moves = await MovementCountAsync(s);
        (await ReservedAsync(s)).Should().Be(0);

        // İki ayrı kaynaktan aynı müşteri ve varyanta iki açık not; not hareket üretmez, hedef 5 kalır.
        var notes = await OpenNotesAsync(s);
        var opened = await NotesAsync(s);
        opened.Should().HaveCount(2);
        opened.Select(n => n.SourceOrderId).Should().BeEquivalentTo(s.Sources);
        opened.Should().OnlyContain(n =>
            n.Status == PendingExchangeStatus.Open
            && n.WpfCustomerId == s.Customer
            && n.ProductId == s.Product
            && n.ProductVariantId == s.Target
            && n.Size == TargetSize
            && n.Color == Color
            && n.ClosedAt == null
            && n.ClosedByOperatorId == null);
        opened.Select(n => n.BatchId).Distinct().Should().ContainSingle();
        (await MovementCountAsync(s)).Should().Be(moves, "not stok hareketi yazmaz");
        (await BalanceAsync(s)).Should().Be(5);
        (await ReservedAsync(s)).Should().Be(2, "panelde ayrılmış: 2, miktardan düşülmez");

        // Sahip yeni bedeni olağan satış olarak yazar: hedef 4, iki not açık ve aynı. Tekrar etkisiz.
        var sale = NewItem(s.Session) with
        {
            ProductId = s.Product, ProductVariantId = s.Target, CustomerId = s.Customer.ToString("N"), Price = 1000m,
        };
        await SyncAsync(s, sale);
        (await BalanceAsync(s)).Should().Be(4);
        (await NotesAsync(s)).Should().BeEquivalentTo(opened, "satış notu aramaz");
        (await ReservedAsync(s)).Should().Be(2);
        await SyncAsync(s, sale);
        (await BalanceAsync(s)).Should().Be(4);
        (await NotesAsync(s)).Should().BeEquivalentTo(opened);
        var afterSale = await MovementCountAsync(s);
        afterSale.Should().Be(moves + 1);

        // "Gönderildi": yalnız seçilen not kapanır; defter değişmez.
        var staff = Guid.NewGuid();
        (await CloseAsync(s, notes[0], PendingExchangeStatus.Dispatched, staff))
            .Should().Be(PendingExchangeStatus.Dispatched);
        var dispatched = await NoteAsync(s, notes[0]);
        dispatched.Status.Should().Be(PendingExchangeStatus.Dispatched);
        dispatched.ClosedAt.Should().NotBeNull();
        dispatched.ClosedByOperatorId.Should().Be(staff);
        (await NoteAsync(s, notes[1])).Should().BeEquivalentTo(Opened(opened, notes[1]));
        (await BalanceAsync(s)).Should().Be(4);
        (await ReservedAsync(s)).Should().Be(1);
        (await MovementCountAsync(s)).Should().Be(afterSale, "kapatma satış aramaz, hareket yazmaz");

        // Satışın iptali notlara dokunmaz.
        var beforeCancel = await NotesAsync(s);
        await SyncAsync(s, sale with { CancelledAt = sale.AddedAt.AddHours(1), CancelReason = "vazgeçti" });
        (await NotesAsync(s)).Should().BeEquivalentTo(beforeCancel);

        // Hedef sonradan pasife alınır: eski not yine kapanır, kayıt anındaki beden ve renk korunur.
        await s.Kit.WithDbAsync(async db =>
            (await db.ProductVariants.SingleAsync(v => v.LicenseId == s.Kit.LicenseId && v.Id == s.Target))
                .IsActive = false);
        (await CloseAsync(s, notes[1], PendingExchangeStatus.Cancelled, null))
            .Should().Be(PendingExchangeStatus.Cancelled);
        var cancelled = await NoteAsync(s, notes[1]);
        cancelled.Status.Should().Be(PendingExchangeStatus.Cancelled);
        cancelled.ClosedAt.Should().NotBeNull();
        cancelled.ClosedByOperatorId.Should().BeNull("sahip kapattı");
        cancelled.Size.Should().Be(TargetSize);
        cancelled.Color.Should().Be(Color);
        (await NoteAsync(s, notes[0])).Should().BeEquivalentTo(dispatched);
        (await ReservedAsync(s)).Should().Be(0, "iki karar da açık sayıdan düşer");
    }

    [Fact]
    public async Task Olustur_YalnizPaketIsleminde_AyniLisansVeUrunde()
    {
        var s = await SeedAsync();
        var other = await s.Kit.SecondLicenseAsync(SalesSyncMode.Off);
        var (_, foreignVariant) = await other.SeedVariantAsync();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var service = ActivatorUtilities.CreateInstance<PendingExchangeService>(scope.ServiceProvider);
        var batch = NewBatch(s);
        var source = await db.Orders.AsTracking()
            .SingleAsync(o => o.LicenseId == s.Kit.LicenseId && o.Id == s.Sources[0]);
        var target = await VariantAsync(db, s.Kit.LicenseId, s.Target);
        var own = await VariantAsync(db, s.Kit.LicenseId, s.Source);
        var foreign = await VariantAsync(db, other.LicenseId, foreignVariant);

        // Paketin işlemi yoksa not hazırlanmaz.
        var outside = () => service.Create(batch, source, target);
        outside.Should().Throw<InvalidOperationException>();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            // Başka lisansın varyantı ve siparişin kendi varyantı hedef olamaz.
            var cross = () => service.Create(batch, source, foreign);
            cross.Should().Throw<ArgumentException>();
            var same = () => service.Create(batch, source, own);
            same.Should().Throw<ArgumentException>();
        }

        db.ChangeTracker.Entries<PendingExchange>().Should().BeEmpty();
        db.ChangeTracker.Entries<StockMovement>().Should().BeEmpty();
        (await NotesAsync(s)).Should().BeEmpty();
    }

    // ── Yardımcılar ──────────────────────────────────────────────────────────

    private sealed record Setup(
        Kit Kit, Guid Session, Guid Customer, Guid Product, Guid Source, Guid Target, Guid[] Sources);

    /// <summary>
    /// Lisans (Mod Off), "Beden" (izleyici) ve "Renk" (satıcı) eksenli ürün, M ve L varyantları, devredilmiş yayın,
    /// müşterinin kargolanmış dosyasına bağlı iki M siparişi ve panelin mal kabulüyle L'de 5 adet.
    /// </summary>
    private async Task<Setup> SeedAsync()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var (product, source) = await kit.SeedVariantAsync();
        var target = Guid.NewGuid();
        await kit.WithDbAsync(async db =>
        {
            var row = await db.Products.SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == product);
            row.Axis2Name = "Renk";
            row.Axis2Role = AxisRole.Seller;
            (await db.ProductVariants.SingleAsync(v => v.LicenseId == kit.LicenseId && v.Id == source))
                .Axis2Value = Color;
            db.ProductVariants.Add(new ProductVariant
            {
                Id = target, LicenseId = kit.LicenseId, ProductId = product, Axis1Value = TargetSize,
                Axis2Value = Color, Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt,
                UpdatedAt = Kit.StartedAt,
            });
        });

        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = Guid.NewGuid();
        var shipped = await kit.SeedShipmentAsync(customer.ToString("N"), ShipmentStatus.Shipped, 2000m, false);
        var orders = await kit.SeedOrdersAsync(session, 2, o =>
        {
            o.CustomerId = customer.ToString("N");
            o.ProductId = product;
            o.ProductVariantId = source;
            o.ShipmentId = shipped.Id;
            o.Price = 1000m;
        });

        using (var entry = await kit.Client.PostAsJsonAsync("/api/panel/stock/entries",
                   new { productId = product, productVariantId = target, quantity = 5, note = (string?)null }))
            entry.IsSuccessStatusCode.Should().BeTrue(await entry.Content.ReadAsStringAsync());

        var setup = new Setup(kit, session, customer, product, source, target, orders.Select(o => o.Id).ToArray());
        (await BalanceAsync(setup)).Should().Be(5);
        return setup;
    }

    private static ReturnBatch NewBatch(Setup s) => new()
    {
        LicenseId = s.Kit.LicenseId,
        Id = Guid.NewGuid(),
        WpfCustomerId = s.Customer,
        CreatedAt = DateTimeOffset.UtcNow,
        OurFault = false,
        ShippingFee = 150m,
        Original = 2000m,
        ReturnFee = 150m,
        Credit = 1850m,
    };

    /// <summary>
    /// G28'in tek SQL işlemi: işlem açılır, paket izleyiciye eklenir, hedef ve kaynaklar okunur, her kaynak için
    /// <see cref="PendingExchangeService.Create"/>, tek kayıt ve commit. Create kaydetmez, hareket ve sipariş yazmaz.
    /// </summary>
    private async Task<Guid[]> OpenNotesAsync(Setup s)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue("koşullu kapatma ve yarış gerçek SQL Server ister");
        var service = ActivatorUtilities.CreateInstance<PendingExchangeService>(scope.ServiceProvider);
        var batch = NewBatch(s);

        await using var tx = await db.Database.BeginTransactionAsync();
        db.ReturnBatches.Add(batch);
        var target = await VariantAsync(db, s.Kit.LicenseId, s.Target);
        var sources = await db.Orders.AsTracking()
            .Where(o => o.LicenseId == s.Kit.LicenseId && s.Sources.Contains(o.Id))
            .ToListAsync();
        var notes = sources.Select(source => service.Create(batch, source, target)).ToList();

        notes.Should().OnlyContain(n => n.Status == PendingExchangeStatus.Open && n.CreatedAt == batch.CreatedAt
                                        && n.BatchId == batch.Id && n.LicenseId == batch.LicenseId);
        db.ChangeTracker.Entries<PendingExchange>().Should().HaveCount(2)
            .And.OnlyContain(e => e.State == EntityState.Added, "not çağıranın işlemine eklenir, kaydedilmez");
        db.ChangeTracker.Entries<StockMovement>().Should().BeEmpty("not stok hareketi hazırlamaz");
        db.ChangeTracker.Entries<Order>().Should().OnlyContain(e => e.State == EntityState.Unchanged);

        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return notes.Select(n => n.Id).ToArray();
    }

    private static Task<ProductVariant> VariantAsync(LicenseDbContext db, Guid licenseId, Guid id) =>
        db.ProductVariants.AsTracking().Include(v => v.Product)
            .SingleAsync(v => v.LicenseId == licenseId && v.Id == id);

    /// <summary>Elle kapatma kendi kapsamında, yani ayrı bağlantıda.</summary>
    private Task<PendingExchangeStatus> CloseAsync(
        Setup s, Guid id, PendingExchangeStatus status, Guid? operatorId) =>
        CloseAsync(s.Kit.LicenseId, id, status, operatorId);

    private async Task<PendingExchangeStatus> CloseAsync(
        Guid licenseId, Guid id, PendingExchangeStatus status, Guid? operatorId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var service = ActivatorUtilities.CreateInstance<PendingExchangeService>(scope.ServiceProvider);
        return await service.CloseAsync(licenseId, id, status, operatorId, CancellationToken.None);
    }

    /// <summary>Olağan satış: katalog bilen istemcinin v1 <c>orders/sync</c> gönderimi.</summary>
    private static async Task SyncAsync(Setup s, Item sale)
    {
        using var response = await s.Kit.SendToAsync(
            $"/api/v1/licenses/{s.Kit.LicenseId}/orders/sync", new { orders = new[] { sale }, catalogAware = true });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private sealed record BalanceRow(Guid ProductId, Guid? ProductVariantId, int Quantity, int? ReservedCount);

    /// <summary>Hedef varyantın panelde görünen bakiyesi.</summary>
    private static async Task<int> BalanceAsync(Setup s)
    {
        var rows = await s.Kit.Client.GetFromJsonAsync<List<BalanceRow>>(
            $"/api/panel/stock/balances?productId={s.Product}");
        return rows!.Where(r => r.ProductVariantId == s.Target).Sum(r => r.Quantity);
    }

    /// <summary>Hedef varyantın panelde sahibe görünen açık not sayısı (G26); satır veya alan yoksa null.</summary>
    private static async Task<int?> ReservedAsync(Setup s)
    {
        var rows = await s.Kit.Client.GetFromJsonAsync<List<BalanceRow>>(
            $"/api/panel/stock/balances?productId={s.Product}");
        return rows!.SingleOrDefault(r => r.ProductVariantId == s.Target)?.ReservedCount;
    }

    private static Task<int> MovementCountAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.StockMovements.CountAsync(m => m.LicenseId == s.Kit.LicenseId));

    private static Task<List<PendingExchange>> NotesAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.PendingExchanges.AsNoTracking()
            .Where(p => p.LicenseId == s.Kit.LicenseId)
            .OrderBy(p => p.SourceOrderId)
            .ToListAsync());

    private static async Task<PendingExchange> NoteAsync(Setup s, Guid id) =>
        (await NotesAsync(s)).Single(n => n.Id == id);

    private static PendingExchange Opened(IEnumerable<PendingExchange> opened, Guid id) =>
        opened.Single(n => n.Id == id);
}
