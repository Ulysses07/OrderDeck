using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.LicenseServer.Tools;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// D06 (plan 2026-12-18, tasarım §6): <c>add-sale</c> satışı günün yayın dışı oturumuna yazar ve stoktan düşer, gerçek
/// SQL Server'da. Sıra: günün oturumu bulunur ya da açılır (D03) → sipariş kimlikleri denetlenir → müşteri gün kilidi
/// altında asıl kayda çözülür ve projeksiyonu okunur → ürünlerin yapı kilitleri sıralı ve <c>Shared</c> alınır → katalog
/// ilk kez kilit altında okunur → siparişler eklenir; defteri servis yazar. Gün kilidi, ürün kilidi, eşzamanlı tekrar ve geri alma
/// InMemory'de kanıtlanamaz.
///
/// <para>Satış panel girişinden (<see cref="SalesCommandService.ExecutePanelAsync"/>) gönderilir: kopya
/// <see cref="Guid.Empty"/>, panel ucu D13'te gelir. Her çağrı kendi DI kapsamında, kendi bağlamı ve işlemiyle koşar;
/// komutun anı fabrikanın sabit saatidir. Lisans On, açılış damgası dolu, yayın dışı alt sürümü ayarlı (D05 kapısı açık).</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class AddSaleRelationalTests : IAsyncLifetime
{
    private const string OffBroadcastMin = "0.9.20";

    /// <summary>İstanbul'da 18.12 12:30.</summary>
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 30, 0, TimeSpan.Zero);

    private static readonly DateOnly Day = new(2026, 12, 18);

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private string _connection = null!;
    private AddSaleFactory _factory = null!;
    private Kit _kit = null!;

    public AddSaleRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connection = await _sql.CreateDatabaseAsync();
        _factory = new AddSaleFactory(_connection);
        _kit = await Kit.CreateAsync(_factory);
        await _kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId)).OffBroadcastSalesEnabledAt = T0.AddDays(-1));
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _kit.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Eksenli üründen bir varyant ve eksensiz bir ürün tek komutta satılır. İki sipariş günün oturumundadır: kod ürünün
    /// SK kodu, metin ürün adı ve varsa eksen değeri, fiyat istenen, an komutun anı, devir anı oturumunki, kaynak kopya
    /// panelinki (<see cref="Guid.Empty"/>, M22). Eksenli satırda varyant dolu; eksensiz satırda, istemci ürünün eski
    /// otomatik varyantını gönderse de boş (S09). Müşteri kopyanın kimliğiyle gelir; sipariş asıl kayda ve onun
    /// projeksiyonundaki adlara yazılır. Her ürün için tek −1 satış hareketi, anı siparişin anı.
    /// </summary>
    [Fact]
    public async Task IkiUrun_GununOturumunaYazilir_StokIkiDuser()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var (axisProduct, variant) = await _kit.SeedVariantAsync();
        var plain = await _kit.SeedProductAsync();
        var autoVariant = await SeedAutoVariantAsync(plain);
        var axisRow = await ProductAsync(axisProduct);
        var plainRow = await ProductAsync(plain);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var response = Succeeded(await SellAsync(Guid.NewGuid(), Payload(customer.Copy,
            Line(first, axisProduct, variant, 249.90m),
            Line(second, plain, autoVariant, 0m, zeroPriceConfirmed: true))));

        response.Orders.Select(o => o.Id).Should().Equal(first, second);
        var session = await OffBroadcastSessionAsync(Day);
        session.ReleasedAt.Should().Be(T0);
        response.Sessions.Select(s => s.Id).Should().Equal(session.Id);

        var common = new
        {
            LicenseId = _kit.LicenseId,
            SessionId = (Guid?)session.Id,
            CustomerId = customer.Canonical.Id.ToString("N"),
            customer.Canonical.Platform,
            customer.Canonical.Username,
            customer.Canonical.DisplayName,
            AddedAt = T0,
            SessionReleasedAt = session.ReleasedAt,
            OriginReplicaId = (Guid?)Guid.Empty,
            PrintedAt = (DateTimeOffset?)null,
            CancelledAt = (DateTimeOffset?)null,
            ShipmentId = (Guid?)null,
            ParentOrderId = (Guid?)null,
            IsShippingFee = false,
            IsBackupPromoted = false,
            IsTentativeBackup = false,
        };
        var axisOrder = await _kit.OrderAsync(first);
        axisOrder.Should().BeEquivalentTo(common);
        axisOrder.Should().BeEquivalentTo(new
        {
            Code = axisRow.Code,
            MessageText = $"{axisRow.Name} — M",
            Price = 249.90m,
            ProductId = (Guid?)axisProduct,
            ProductVariantId = (Guid?)variant,
        });
        var plainOrder = await _kit.OrderAsync(second);
        plainOrder.Should().BeEquivalentTo(common);
        plainOrder.Should().BeEquivalentTo(new
        {
            Code = plainRow.Code,
            MessageText = plainRow.Name,
            Price = 0m,
            ProductId = (Guid?)plain,
            ProductVariantId = (Guid?)null,
        });

        foreach (var (order, productId, variantId) in new[]
                 {
                     (axisOrder, axisProduct, (Guid?)variant),
                     (plainOrder, plain, (Guid?)null),
                 })
        {
            var movement = (await _kit.MovementsAsync(order.Id)).Should().ContainSingle(order.MessageText).Subject;
            movement.Should().BeEquivalentTo(new
            {
                LicenseId = _kit.LicenseId,
                ProductId = productId,
                ProductVariantId = variantId,
                Quantity = -1,
                Reason = StockMovementReason.Sale,
                OccurredAt = order.AddedAt,
            });
        }
        (await FootprintAsync()).Should().Be(new Footprint(2, 1, 1, 2));
    }

    /// <summary>
    /// Panelden yazılan satış masaüstüne iner (M22, §6 "Panel satışının kargo bağı"): <c>GET sales/changes</c> günün
    /// oturumunu (devredilmiş, sahipsiz) ve iki siparişi verir; yan listede oturum ve asıl kaydın müşteri taslağı vardır.
    /// </summary>
    [Fact]
    public async Task PanelSatisi_AkistaOturumuylaGelir()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var (axisProduct, variant) = await _kit.SeedVariantAsync();
        var plain = await _kit.SeedProductAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Succeeded(await SellAsync(Guid.NewGuid(), Payload(customer.Copy,
            Line(first, axisProduct, variant, 120m), Line(second, plain, null, 80m))));
        var session = await OffBroadcastSessionAsync(Day);

        var page = await ChangesAsync();

        var sessionItem = page.Items.Where(i => i.Kind == SalesChangeItem.KindSession).Should().ContainSingle()
            .Subject.Session!;
        sessionItem.Id.Should().Be(session.Id);
        sessionItem.ReleasedAt.Should().Be(T0);
        sessionItem.OwnerReplicaId.Should().BeNull();
        var orders = page.Items.Where(i => i.Kind == SalesChangeItem.KindOrder).Select(i => i.Order!).ToList();
        orders.Select(o => o.Id).Should().BeEquivalentTo([first, second]);
        orders.Should().OnlyContain(o => o.SessionId == session.Id && o.SessionReleasedAt == T0
                                         && o.OriginReplicaId == Guid.Empty
                                         && o.CustomerId == customer.Canonical.Id.ToString("N"));
        page.SideSessions.Select(s => s.Id).Should().Equal(session.Id);
        page.CustomerDrafts.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = customer.Canonical.Id.ToString("N"),
            customer.Canonical.Platform,
            customer.Canonical.Username,
            customer.Canonical.DisplayName,
            PurgedAt = (DateTimeOffset?)null,
        });
    }

    /// <summary>
    /// Çift dokunuş ya da yanıt kaybı: aynı kimlik ve içerikle iki istek AYNI ANDA. İkisi de günlüğü boş bulur; gün
    /// kilidi ikinciyi birincinin commit'ine kadar bekletir (kanca, bekleyen kilit SQL Server'da görülene kadar birinciyi
    /// kaydetmenin eşiğinde tutar). İkinci, kimliklerin alındığını görüp reddedilir; servis geri almadan sonra günlüğü
    /// yeniden okur ve birincinin sonucunu oynatır. İki 200, aynı sonuç, tek satış: sipariş ve hareket sayısı satış
    /// satırları kadar. Aynı kimlik farklı fiyatla 409 <c>content-conflict</c> alır, hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task AyniIstekKimligi_EsZamanliIkiIstek_TekSatis()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var product = await _kit.SeedProductAsync();
        var commandId = Guid.NewGuid();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        object Sale(decimal price) =>
            Payload(customer.Copy, Line(first, product, null, price), Line(second, product, null, price));
        var sawWaiter = false;
        _factory.Hook.Arm(async () => sawWaiter = await WaitForLockWaiterAsync());

        var replies = await Task.WhenAll(SellAsync(commandId, Sale(150m)), SellAsync(commandId, Sale(150m)));

        sawWaiter.Should().BeTrue("ikinci istek günün kilidinde birincinin commit'ini beklemeli");
        var responses = replies.Select(Succeeded).ToList();
        responses[1].Status.Should().Be(responses[0].Status);
        responses[1].Result.GetRawText().Should().Be(responses[0].Result.GetRawText());
        responses[1].Orders.Select(o => (o.Id, o.Version, o.SessionId)).Should()
            .Equal(responses[0].Orders.Select(o => (o.Id, o.Version, o.SessionId)));
        responses[0].Orders.Select(o => o.Id).Should().Equal(first, second);
        (await FootprintAsync()).Should().Be(new Footprint(2, 1, 1, 2), "tek satış: iki adet, iki −1");

        var conflict = await SellAsync(commandId, Sale(160m));
        Failed(conflict, SalesCommandService.CodeContentConflict);
        (await FootprintAsync()).Should().Be(new Footprint(2, 1, 1, 2));
        (await _kit.OrderAsync(first)).Price.Should().Be(150m);
    }

    /// <summary>
    /// Yanıtı kaybolan istek gece yarısından sonra tekrarlanır: günlükteki ilk sonucu alır, siparişleri dünkü oturumda
    /// kalır ve yeni günün oturumu AÇILMAZ (ikinci satış yok). Aynı anda gelen YENİ istek ise yeni günün oturumuna yazar.
    /// </summary>
    [Fact]
    public async Task Tekrar_GeceYarisindanSonra_IlkGunuDoner()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var product = await _kit.SeedProductAsync();
        var commandId = Guid.NewGuid();
        var sale = Payload(customer.Copy, Line(Guid.NewGuid(), product, null, 150m));

        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 18, 20, 59, 59, TimeSpan.Zero);
        var first = Succeeded(await SellAsync(commandId, sale));
        var yesterday = await OffBroadcastSessionAsync(Day);

        _factory.Clock.UtcNow = new DateTimeOffset(2026, 12, 18, 21, 0, 1, TimeSpan.Zero);
        var again = Succeeded(await SellAsync(commandId, sale));

        again.Result.GetRawText().Should().Be(first.Result.GetRawText());
        again.Orders.Should().OnlyContain(o => o.SessionId == yesterday.Id);
        again.Sessions.Select(s => s.Id).Should().Equal(yesterday.Id);
        (await FootprintAsync()).Should().Be(new Footprint(1, 1, 1, 1), "tekrar yeni gün açmaz, ikinci satış yazmaz");

        var fresh = Succeeded(await SellAsync(Guid.NewGuid(), Payload(customer.Copy,
            Line(Guid.NewGuid(), product, null, 150m))));
        var today = await OffBroadcastSessionAsync(Day.AddDays(1));
        fresh.Orders.Should().OnlyContain(o => o.SessionId == today.Id);
        (await FootprintAsync()).Should().Be(new Footprint(2, 2, 2, 2));
    }

    /// <summary>
    /// Katalog ilk kez ürün kilidi altında doğrulanır. Arşivli ürün, pasif varyant, başka ürünün varyantı, eksenli üründe
    /// eksik varyant ve ikinci lisansın ürünü 409 <c>product-unavailable</c> alır; geçerli bir satırla birlikte gelse de
    /// sıfır yazım (oturum dahil). Ürünün yapı kilidini başka işlem <c>Exclusive</c> tutarken istek beklemeden 409
    /// <c>stale</c> alır ve hiçbir satır kalmaz; kilit bırakılınca aynı satış yazılır.
    /// </summary>
    [Fact]
    public async Task Katalog_KilitAltindaDogrulanir()
    {
        await AssertSqlServerAsync();
        var customer = (await SeedCustomerAsync()).Copy;
        var valid = await _kit.SeedProductAsync();
        var archived = await _kit.SeedProductAsync();
        await _kit.WithDbAsync(async db =>
        {
            var row = await db.Products.SingleAsync(p => p.Id == archived);
            row.IsArchived = true;
            row.ArchivedAt = T0.AddDays(-2);
        });
        var (inactiveProduct, inactiveVariant) = await _kit.SeedVariantAsync();
        await _kit.WithDbAsync(async db =>
            (await db.ProductVariants.SingleAsync(v => v.Id == inactiveVariant)).IsActive = false);
        var (axisProduct, _) = await _kit.SeedVariantAsync();
        var (_, otherVariant) = await _kit.SeedVariantAsync();
        var foreign = await (await _kit.SecondLicenseAsync()).SeedProductAsync();

        foreach (var (because, productId, variantId) in new (string, Guid, Guid?)[]
                 {
                     ("arşivli ürün", archived, null),
                     ("pasif varyant", inactiveProduct, inactiveVariant),
                     ("başka ürünün varyantı", axisProduct, otherVariant),
                     ("eksenli üründe eksik varyant", axisProduct, null),
                     ("ikinci lisansın ürünü", foreign, null),
                 })
        {
            var reply = await SellAsync(Guid.NewGuid(), Payload(customer,
                Line(Guid.NewGuid(), valid, null, 100m), Line(Guid.NewGuid(), productId, variantId, 100m)));
            var failed = Failed(reply, SalesCommandRejection.CodeProductUnavailable, because);
            failed.Extensions["productIds"].Should().BeAssignableTo<IEnumerable<Guid>>(because)
                .Which.Should().Equal([productId], because);
            (await FootprintAsync()).Should().Be(Footprint.Empty, because);
        }

        using (var holder = _factory.Services.CreateScope())
        {
            var db = holder.ServiceProvider.GetRequiredService<LicenseDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            (await new ProductStructureLock(db).AcquireAsync(_kit.LicenseId, valid, ProductLockMode.Exclusive, default))
                .Should().BeTrue("ön koşul: yapı kilidi başka işlemde");

            var busy = await SellAsync(Guid.NewGuid(), Payload(customer, Line(Guid.NewGuid(), valid, null, 100m)));

            Failed(busy, SalesCommandRejection.CodeStale);
            (await FootprintAsync()).Should().Be(Footprint.Empty, "oturum dahil hiçbir satır kalmaz");
            await transaction.RollbackAsync();
        }

        Succeeded(await SellAsync(Guid.NewGuid(), Payload(customer, Line(Guid.NewGuid(), valid, null, 100m))));
        (await FootprintAsync()).Should().Be(new Footprint(1, 1, 1, 1));
    }

    /// <summary>
    /// Müşteri satılabilir bir asıl kayıt olmalı: projeksiyonu KVKK ile silinmiş (doğrudan ya da kopyası üzerinden),
    /// projeksiyonu olmayan ya da başka lisansta bulunan müşteri 409 <c>customer-unavailable</c> alır; oturum dahil
    /// hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task Musteri_SilinmisVeyaEslesmemis()
    {
        await AssertSqlServerAsync();
        var product = await _kit.SeedProductAsync();
        var purged = Guid.NewGuid();
        await _kit.SeedProjectionAsync(purged, purged: true);
        var copyOfPurged = Guid.NewGuid();
        await _kit.SeedProjectionAsync(copyOfPurged, mergedInto: purged);
        var foreign = Guid.NewGuid();
        await (await _kit.SecondLicenseAsync()).SeedProjectionAsync(foreign);

        foreach (var (because, customerId) in new[]
                 {
                     ("projeksiyonu silinmiş", purged),
                     ("kopyanın asıl kaydı silinmiş", copyOfPurged),
                     ("projeksiyonu yok", Guid.NewGuid()),
                     ("başka lisansın müşterisi", foreign),
                 })
        {
            var reply = await SellAsync(Guid.NewGuid(), Payload(customerId, Line(Guid.NewGuid(), product, null, 100m)));
            Failed(reply, SalesCommandRejection.CodeCustomerUnavailable, because);
            (await FootprintAsync()).Should().Be(Footprint.Empty, because);
        }
    }

    /// <summary>
    /// Panel incelemesi (18.12): panel, tekrarın <c>product-unavailable</c> ya da <c>customer-unavailable</c> retinde
    /// niyeti bırakır. İlk istek kaydetmenin eşiğindeyken (günün kilidini tutuyor, commit etmedi) ürün arşivlenir ve aynı
    /// istek tekrarlanır: tekrar günlüğü boş bulur ve gün kilidinde bekler. İlk istek commit edince tekrar retle karşılaşır
    /// ama servis geri almadan sonra günlüğü yeniden okur ve ilk sonucu döner; ikinci satış yazılmaz.
    /// <para>Tekrarın buradaki reddi katalog retti değil, katalogdan önceki sipariş kimliği denetiminin
    /// <c>content-conflict</c>'idir: ilk isteğin siparişleri commit edilmiştir. Aynı gün katalog retti bu yoldan hiç
    /// gelmez; sınanan, arada arşivlenen ürünün tekrarı ilk sonuçtan ayırmamasıdır.</para>
    /// </summary>
    [Fact]
    public async Task Tekrar_IlkIstekSurerken_KatalogRettiIlkSonucuDoner()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var product = await _kit.SeedProductAsync();
        var commandId = Guid.NewGuid();
        var sale = Payload(customer.Copy, Line(Guid.NewGuid(), product, null, 150m));
        Task<SalesCommandReply>? retry = null;
        var sawWaiter = false;
        _factory.Hook.Arm(async () =>
        {
            await _kit.WithDbAsync(async db =>
            {
                var row = await db.Products.SingleAsync(p => p.Id == product);
                row.IsArchived = true;
                row.ArchivedAt = T0;
            });
            retry = SellAsync(commandId, sale);
            sawWaiter = await WaitForLockWaiterAsync();
        });

        var first = Succeeded(await SellAsync(commandId, sale));

        retry.Should().NotBeNull("kanca ilk isteğin kaydetmesinde tekrarı başlatır");
        var second = Succeeded(await retry!);
        sawWaiter.Should().BeTrue("tekrar günlüğü boş bulup günün kilidinde beklemeli");
        second.Result.GetRawText().Should().Be(first.Result.GetRawText());
        second.Orders.Select(o => (o.Id, o.Version, o.SessionId)).Should()
            .Equal(first.Orders.Select(o => (o.Id, o.Version, o.SessionId)));
        (await ProductAsync(product)).IsArchived.Should().BeTrue("ön koşul: ürün arada arşivlendi");
        (await FootprintAsync()).Should().Be(new Footprint(1, 1, 1, 1), "ikinci satış yazılmaz");
    }

    /// <summary>
    /// Müşteri denetimi gün kilidi altındadır. İlk istek kaydetmenin eşiğindeyken müşterinin asıl kaydı KVKK ile silinir
    /// ve aynı istek tekrarlanır: tekrar günlüğü boş bulur ve müşteriye bakmadan ÖNCE gün kilidinde bekler. Kilitten önce
    /// bakılsaydı ilk istek commit etmeden 409 <c>customer-unavailable</c> alırdı; panel bu retle niyeti bırakır, oysa
    /// ilk satış yazılır. İlk istek commit edince tekrar reddedilir, servis günlüğü yeniden okur ve ilk sonucu döner;
    /// ikinci satış yazılmaz.
    /// </summary>
    [Fact]
    public async Task Tekrar_IlkIstekSurerken_MusteriSilindiIlkSonucuDoner()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var product = await _kit.SeedProductAsync();
        var commandId = Guid.NewGuid();
        var sale = Payload(customer.Copy, Line(Guid.NewGuid(), product, null, 150m));
        Task<SalesCommandReply>? retry = null;
        var sawWaiter = false;
        _factory.Hook.Arm(async () =>
        {
            await _kit.WithDbAsync(async db =>
                (await db.WpfCustomerProjections.IgnoreQueryFilters()
                    .SingleAsync(p => p.Id == customer.Canonical.Id)).PurgedAt = T0);
            retry = SellAsync(commandId, sale);
            sawWaiter = await WaitForLockWaiterAsync();
        });

        var first = Succeeded(await SellAsync(commandId, sale));

        retry.Should().NotBeNull("kanca ilk isteğin kaydetmesinde tekrarı başlatır");
        var second = Succeeded(await retry!);
        sawWaiter.Should().BeTrue("tekrar müşteriye bakmadan önce günün kilidinde beklemeli");
        second.Result.GetRawText().Should().Be(first.Result.GetRawText());
        second.Orders.Select(o => (o.Id, o.Version, o.SessionId)).Should()
            .Equal(first.Orders.Select(o => (o.Id, o.Version, o.SessionId)));
        (await FootprintAsync()).Should().Be(new Footprint(1, 1, 1, 1), "ikinci satış yazılmaz");

        var purged = await _kit.ReadDbAsync(db => db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == customer.Canonical.Id).Select(p => p.PurgedAt).SingleAsync());
        purged.Should().NotBeNull("ön koşul: müşteri arada silindi");
        Failed(await SellAsync(Guid.NewGuid(), Payload(customer.Copy, Line(Guid.NewGuid(), product, null, 150m))),
            SalesCommandRejection.CodeCustomerUnavailable, "silinmiş müşteriye yeni satış yazılmaz");
        (await FootprintAsync()).Should().Be(new Footprint(1, 1, 1, 1));
    }

    /// <summary>
    /// İade kuralı açık lisansta (<see cref="License.StockCancellationEnabledAt"/> dolu) panel girişi. Masaüstü sürüm
    /// kapısı (iade planı G15) panelin komut girişinden geçmez: <c>User-Agent</c>'sız <c>add-sale</c> ve
    /// <c>cancel-unshipped</c> 409 <c>client-update-required</c> almaz (alt sınır bu fabrikada tanımsız; kapı uygulansaydı
    /// kapalı-hata reddederdi). Panelden doğan satırın kaynak kopyası <see cref="Guid.Empty"/>'dir ve bağsızlığı
    /// bilinir: iptali <see cref="StockCancellation.BeforeShipment"/>, tek +1 iade hareketi (G14). Aynı kişinin kaynak
    /// kopyası bilinmeyen (v1) bağsız satırı aynı iptalde <see cref="StockCancellation.AwaitingLink"/> olur, +1 yazılmaz.
    /// </summary>
    [Fact]
    public async Task IadeKuraliAcik_PanelGirisiKapilanmaz_PanelSatiriKargodanOnceIptal()
    {
        await AssertSqlServerAsync();
        await _kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId)).StockCancellationEnabledAt = T0.AddDays(-1));
        var customer = await SeedCustomerAsync();
        var product = await _kit.SeedProductAsync();
        var sold = Guid.NewGuid();

        Succeeded(await SellAsync(Guid.NewGuid(), Payload(customer.Copy, Line(sold, product, null, 150m))));

        var session = await OffBroadcastSessionAsync(Day);
        var legacyProduct = await _kit.SeedProductAsync();
        var legacy = await _kit.SeedOrderAsync(session.Id, o =>
        {
            o.CustomerId = customer.Canonical.Id.ToString("N");
            o.ProductId = legacyProduct;
            o.OriginReplicaId = null;
        });
        await _kit.SeedSaleMovementAsync(legacy);
        var panelOrder = await _kit.OrderAsync(sold);
        panelOrder.OriginReplicaId.Should().Be(Guid.Empty, "ön koşul: panelden doğan satır");

        Succeeded(await CancelUnshippedAsync(customer.Canonical.Id, [panelOrder, legacy]));

        var cancelled = await _kit.OrderAsync(sold);
        cancelled.CancelledAt.Should().Be(T0);
        cancelled.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await _kit.MovementsAsync(sold)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));

        var awaiting = await _kit.OrderAsync(legacy.Id);
        awaiting.CancelledAt.Should().Be(T0);
        awaiting.StockCancellation.Should().Be(StockCancellation.AwaitingLink, "v1 kaynaklı bağsızlık kanıt değildir");
        (await _kit.MovementsAsync(legacy.Id)).Select(m => m.Quantity).Should().Equal(-1);
    }

    // ── F1: satış ile acil kapatma (sales-sync disable) ──────────────────────
    //
    // Girişin mod okuması işlemden önce ve kilidi bırakarak yapılır. Satış günün kilidinden sonra lisansın modunu
    // paylaşımlı kilitle, işlem sonuna kadar tutarak yeniden okur: Off ise 409 mode-off, hiçbir şey yazılmaz. disable'ın
    // mod yazımı uçuştaki satışın commit'ini bekler ve yeniden sayımı onu görür (RCSI'da satır sürümlü okuma görmezdi).

    /// <summary>
    /// Satış girişin mod kapısını geçmiş, günün kilidinde bekliyor; bu arada <c>disable --apply</c> modu Off yazıp commit
    /// eder (sayılacak satış yok). Kilit açılınca satış modu kilit altında yeniden okur, Off görür: 409 <c>mode-off</c>,
    /// sipariş, günün oturumu, günlük ve stok hareketi yazılmaz (D07'nin bayraksız yasakladığı hâl doğmaz).
    /// </summary>
    [Fact]
    public async Task Disable_GununKilidindeBekleyenSatis_ModOffGorur()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var product = await _kit.SeedProductAsync();
        await using var holder = new SqlConnection(_connection);
        await holder.OpenAsync();
        await using var held = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var take = holder.CreateCommand())
        {
            take.Transaction = held;
            take.CommandText = """
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 0;
                SELECT @result;
                """;
            take.Parameters.AddWithValue("@resource", SalesCommandLock.OffBroadcastResource(_kit.LicenseId, Day));
            ((int)(await take.ExecuteScalarAsync())!).Should().Be(0, "ön koşul: günün kilidi testte");
        }

        var selling = SellAsync(Guid.NewGuid(), Payload(customer.Copy, Line(Guid.NewGuid(), product, null, 90m)));
        (await WaitForLockWaiterAsync()).Should().BeTrue("ön koşul: satış modu On okudu, günün kilidinde bekliyor");
        var run = await DisableAsync();
        run.Exit.Should().Be(0, run.Output + run.Error);
        (await ModeAsync()).Should().Be(SalesSyncMode.Off, "ön koşul: mod satıştan önce Off yazıldı");
        await held.CommitAsync();

        Failed(await selling, SalesCommandService.CodeModeOff, "Mod Off'tan sonra yayın dışı satış yazılmaz");
        (await FootprintAsync()).Should().Be(Footprint.Empty);
    }

    /// <summary>
    /// Satış modu On okudu, işlemi açık, kaydetmenin eşiğinde (kanca); bu arada <c>disable --apply</c> koşar. disable'ın
    /// mod yazımı satışın paylaşımlı kilidinde bekler (SQL Server'da görülür), satış commit olur, yeniden sayım onu bulur:
    /// disable geri alınır, 1 döner; mod On, satış yerinde.
    /// </summary>
    [Fact]
    public async Task Disable_UcustakiSatisinCommitiniBekler()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync();
        var product = await _kit.SeedProductAsync();
        var sale = Guid.NewGuid();
        Task<(int Exit, string Output, string Error)>? disable = null;
        var sawWaiter = false;
        _factory.Hook.Arm(async context =>
        {
            var blocker = ((SqlConnection)context.Database.GetDbConnection()).ServerProcessId;
            disable = Task.Run(DisableAsync);
            sawWaiter = await BlockedRequestProbe.WaitsOnAsync(_connection, blocker, disable, SalesCommandLock.DefaultTimeout);
        });

        var reply = await SellAsync(Guid.NewGuid(), Payload(customer.Copy, Line(sale, product, null, 90m)));
        var run = await disable!;

        sawWaiter.Should().BeTrue("disable'ın mod yazımı uçuştaki satışın commit'ini beklemeli");
        Succeeded(reply);
        run.Exit.Should().Be(1, run.Output + run.Error);
        run.Error.Should().Contain("Sayımdan sonra yayın dışı satış kaydedildi");
        (await ModeAsync()).Should().Be(SalesSyncMode.On, "disable mod yazımı dahil geri alındı");
        (await _kit.OrderAsync(sale)).CancelledAt.Should().BeNull("satış yerinde");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Bayraksız <c>sales-sync disable --apply</c>, kendi DI kapsamında.</summary>
    private async Task<(int Exit, string Output, string Error)> DisableAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await SalesSync.RunAsync(db, new SalesSync.DisableArgs(_kit.LicenseId, Apply: true,
            AcceptOffBroadcastLoss: false), output, error, default);
        return (exit, output.ToString(), error.ToString());
    }

    private Task<SalesSyncMode> ModeAsync() =>
        _kit.ReadDbAsync(db => db.Licenses.AsNoTracking()
            .Where(l => l.Id == _kit.LicenseId).Select(l => l.SalesSyncMode).SingleAsync());

    private async Task AssertSqlServerAsync() =>
        (await _kit.ReadDbAsync(db => Task.FromResult(db.Database.IsSqlServer()))).Should().BeTrue();

    /// <summary>Satışı panel girişinden, kendi DI kapsamında gönderir.</summary>
    private async Task<SalesCommandReply> SellAsync(Guid commandId, object payload)
    {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesCommandService>();
        return await service.ExecutePanelAsync(
            _kit.LicenseId, commandId, AddSaleCommandHandler.KindName,
            JsonSerializer.SerializeToElement(payload, WebJson), null, default);
    }

    /// <summary>Kişinin satırlarını panelin toplu iptaliyle, kendi DI kapsamında iptal eder; beklenen sürümler
    /// satırlardan.</summary>
    private async Task<SalesCommandReply> CancelUnshippedAsync(Guid customerId, IReadOnlyList<Order> orders)
    {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesCommandService>();
        var payload = new
        {
            customerId = customerId.ToString("N"), items = orders.Select(o => o.Id).ToArray(), reason = "customer",
        };
        return await service.ExecutePanelAsync(
            _kit.LicenseId, Guid.NewGuid(), CancelUnshippedCommandHandler.KindName,
            JsonSerializer.SerializeToElement(payload, WebJson),
            orders.Select(o => new SalesCommandExpectedDto(o.Id, o.SyncVersion)).ToList(), default);
    }

    /// <summary>Panelin gönderdiği biçim: müşterinin ham kimliği (küçük harf "N") ve satırlar.</summary>
    private static object Payload(Guid customerId, params object[] items) =>
        new { customerId = customerId.ToString("N"), items };

    private static object Line(
        Guid newOrderId, Guid productId, Guid? productVariantId, decimal price, bool zeroPriceConfirmed = false) =>
        new { newOrderId, productId, productVariantId, price, zeroPriceConfirmed };

    private static SalesCommandResponse Succeeded(SalesCommandReply reply) =>
        reply.Should().BeOfType<SalesCommandSucceeded>(
            reply is SalesCommandFailed f ? $"{f.StatusCode} {f.Code}: {f.Detail}" : "").Subject.Response;

    private static SalesCommandFailed Failed(SalesCommandReply reply, string code, string because = "")
    {
        var failed = reply.Should().BeOfType<SalesCommandFailed>(because).Subject;
        failed.StatusCode.Should().Be(StatusCodes.Status409Conflict, because);
        failed.Code.Should().Be(code, because);
        return failed;
    }

    /// <summary>Asıl kayıt ve ona birleştirilmiş bir kopya; kişisel alanlar üretilir.</summary>
    private async Task<(WpfCustomerProjection Canonical, Guid Copy)> SeedCustomerAsync()
    {
        var canonical = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, Platform = "instagram",
            Username = $"u-{Guid.NewGuid():N}", DisplayName = $"ad-{Guid.NewGuid():N}", UpdatedAt = T0,
        };
        var copy = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, Platform = "youtube",
            Username = $"k-{Guid.NewGuid():N}", DisplayName = $"kopya-{Guid.NewGuid():N}", UpdatedAt = T0,
            MergedIntoId = canonical.Id,
        };
        await _kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.AddRange(canonical, copy);
            return Task.CompletedTask;
        });
        return (canonical, copy.Id);
    }

    /// <summary>Eksensiz ürünün eski otomatik varyantı (eksen değerleri boş).</summary>
    private async Task<Guid> SeedAutoVariantAsync(Guid productId)
    {
        var id = Guid.NewGuid();
        await _kit.WithDbAsync(db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = id, LicenseId = _kit.LicenseId, ProductId = productId,
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = T0, UpdatedAt = T0,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private Task<Product> ProductAsync(Guid id) =>
        _kit.ReadDbAsync(db => db.Products.AsNoTracking().SingleAsync(p => p.Id == id));

    private Task<StreamSession> OffBroadcastSessionAsync(DateOnly day) =>
        _kit.ReadDbAsync(db => db.StreamSessions.AsNoTracking()
            .SingleAsync(s => s.LicenseId == _kit.LicenseId && s.OffBroadcastDay == day));

    /// <summary>Lisansın yazım izi: siparişler, yayın dışı oturumlar, komut günlüğü, stok hareketleri.</summary>
    private sealed record Footprint(int Orders, int OffBroadcastSessions, int Logs, int Movements)
    {
        public static readonly Footprint Empty = new(0, 0, 0, 0);
    }

    private Task<Footprint> FootprintAsync()
    {
        var licenseId = _kit.LicenseId;
        return _kit.ReadDbAsync(async db => new Footprint(
            await db.Orders.CountAsync(o => o.LicenseId == licenseId),
            await db.StreamSessions.CountAsync(s => s.LicenseId == licenseId && s.OffBroadcastDay != null),
            await db.SalesCommandLogs.CountAsync(c => c.LicenseId == licenseId),
            await db.StockMovements.CountAsync(m => m.LicenseId == licenseId)));
    }

    private async Task<SalesChangesPage> ChangesAsync()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/licenses/{_kit.LicenseId}/sales/changes?afterSeq=0&take=500");
        request.Headers.UserAgent.ParseAdd(Kit.WpfUserAgent);
        var response = await _kit.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<SalesChangesPage>())!;
    }

    /// <summary>Bu veritabanında bir uygulama kilidinde bekleyen istek görülene kadar (en çok gün kilidinin bekleme
    /// sınırı) bekler.</summary>
    private Task<bool> WaitForLockWaiterAsync() =>
        AppLockWaiterProbe.WaitForWaiterAsync(_connection, SalesCommandLock.DefaultTimeout, default);

    /// <summary>Sabit saat (<c>BankFeedWatchdogJobTests</c> deseni); yalnız komut servisine verilir.</summary>
    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    /// <summary>
    /// Komut günlüğü satırını kaydeden İLK <c>SaveChanges</c>'i, verilen iş bitene dek kaydetmenin eşiğinde tutar
    /// (işlem açık, kilitler tutuluyor, satırlar yazılmadı). Sonraki ve günlüksüz kaydetmeler beklemeden geçer.
    /// </summary>
    private sealed class FirstCommandSaveHook : SaveChangesInterceptor
    {
        private Func<DbContext, Task>? _onFirst;
        private int _fired;

        public void Arm(Func<Task> onFirst) => Arm(_ => onFirst());

        /// <summary>İş, kaydeden bağlamı alır (ör. bağlantısının oturum kimliği).</summary>
        public void Arm(Func<DbContext, Task> onFirst)
        {
            _fired = 0;
            _onFirst = onFirst;
        }

        public void Disarm() => _onFirst = null;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_onFirst is { } onFirst
                && eventData.Context!.ChangeTracker.Entries<SalesCommandLog>().Any(e => e.State == EntityState.Added)
                && Interlocked.Exchange(ref _fired, 1) == 0)
                await onFirst(eventData.Context!);
            return result;
        }
    }

    /// <summary>
    /// Gerçek SQL Server; satış senkronu ve yayın dışı satış alt sürümleri dolu; komut servisi sabit saatle; bütün
    /// bağlamlarda <see cref="FirstCommandSaveHook"/>.
    /// </summary>
    private sealed class AddSaleFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public FixedClock Clock { get; } = new(T0);

        public FirstCommandSaveHook Hook { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["OffBroadcast:MinClientVersion"] = OffBroadcastMin,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<SalesCommandService>();
                services.AddScoped(sp => ActivatorUtilities.CreateInstance<SalesCommandService>(sp, (TimeProvider)Clock));
            });
        }
    }
}
