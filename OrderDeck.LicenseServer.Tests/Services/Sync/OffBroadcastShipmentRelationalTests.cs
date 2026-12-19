using System.Data.Common;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.LicenseServer.Tools;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// D07 (plan 2026-12-18, tasarım §6 "Panel satışının kargo bağı" ve "Mod Off"), gerçek SQL Server'da: sunucuda doğan
/// yayın dışı satışın kaynak kopyası panelinkidir (<see cref="SalesCommandService.PanelReplicaId"/> = <see cref="Guid.Empty"/>,
/// M22). Kaynak dolu olduğu için satış masaüstünün <c>attach-shipment</c> adayıdır, stok sayımında bekleyen sayılır, banka
/// süzgecinde bağlanabilirdir ve koşucu yalnız ona dosya açabilir. Acil kapatma (<c>sales-sync disable</c>) panel payını
/// gerçek bilgisayarın önüne koymaz, yalnız panel satışı olan dosyayı yeniden yazmaz ve iptal edilmemiş yayın dışı satış
/// varken açık kabul bayrağı olmadan uygulanmaz: o satırların hiçbir masaüstünde yerel kopyası yoktur.
///
/// <para>Satış panel girişinden (<see cref="SalesCommandService.ExecutePanelAsync"/>) gönderilir; komutun anı
/// fabrikanın sabit saatidir. Lisans On, açılış damgası dolu, yayın dışı alt sürümü ayarlı (D05 kapısı açık).</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OffBroadcastShipmentRelationalTests : IAsyncLifetime
{
    private const string OffBroadcastMin = "0.9.20";

    /// <summary>İstanbul'da 18.12 12:30.</summary>
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 30, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private string _connection = null!;
    private OffBroadcastFactory _factory = null!;
    private Kit _kit = null!;

    public OffBroadcastShipmentRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connection = await _sql.CreateDatabaseAsync();
        _factory = new OffBroadcastFactory(_connection);
        _kit = await Kit.CreateAsync(_factory);
        await EnableOffBroadcastAsync(_kit);
    }

    public Task DisposeAsync()
    {
        _kit.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Panelden yazılan satış masaüstünün kargo havuzuna girer. Bağdan önce stok sayımı (<c>UnshippedSalesQuery</c>,
    /// <see cref="CountSnapshot"/> üzerinden) satırı bekleyen sayar, bağı bilinmeyen saymaz; banka süzgeci
    /// <see cref="ShippingOrderVerdict.Bindable"/> der. Masaüstü kopyasının <c>attach-shipment</c> komutu satışı müşterinin
    /// yayın satışıyla birlikte bağlar; dosyanın tutarı satış fiyatını içerir.
    /// </summary>
    [Fact]
    public async Task PanelSatisi_AttachAdayi_HavuzaGirer()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync(_kit);
        var hex = customer.ToString("N");
        var product = await _kit.SeedProductAsync();
        var broadcast = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var pcSale = await _kit.SeedOrderAsync(broadcast, o =>
        {
            o.CustomerId = hex;
            o.Price = 100m;
        });
        var saleId = Guid.NewGuid();

        Succeeded(await SellAsync(_kit, customer, Line(saleId, product, 349.90m)));

        var sale = await _kit.OrderAsync(saleId);
        sale.Should().BeEquivalentTo(new
        {
            CustomerId = hex,
            OriginReplicaId = (Guid?)SalesCommandService.PanelReplicaId,
            ShipmentId = (Guid?)null,
        });
        var session = await _kit.SessionAsync(sale.SessionId!.Value);
        session.OffBroadcastDay.Should().NotBeNull();

        var image = await _kit.ReadDbAsync(db => new CountSnapshot(db).ReadAsync(_kit.LicenseId, product, default));
        image!.GeneralSales.Should().Be(new CountSnapshot.SalesCounts(UnshippedCount: 1, UnknownShipmentCount: 0),
            "bağsız ama kaynağı dolu satış kargo bekliyor sayılır");
        ShippingOrderFilter.Classify(sale, session, hex, new HashSet<string>(StringComparer.Ordinal) { hex })
            .Should().Be(ShippingOrderVerdict.Bindable);

        var proposed = Guid.NewGuid();
        var response = await _kit.SendAsync(_kit.AttachShipment(Guid.NewGuid(), hex, proposed, [pcSale, sale]));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await Kit.ReadAsync(response)).Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        (await _kit.OrderAsync(saleId)).ShipmentId.Should().Be(proposed);
        (await _kit.OrderAsync(pcSale.Id)).ShipmentId.Should().Be(proposed);
        (await _kit.ShipmentAsync(proposed)).CumulativeAmount.Should().Be(100m + 349.90m,
            "dosyanın tutarı panel satışının fiyatını içerir");
    }

    /// <summary>
    /// <c>disable</c> planı panel payını tutarından bağımsız en sona koyar. 100 TL bilgisayar satışı (yayının sahibi PC-A) ve
    /// 500 TL panel satışı aynı dosyadaysa dosyanın yeni kaynağı PC-A'dır. Yalnız panel satışı olan dosyanın sahibi
    /// bilinmez: PC-B'nin açtığı dosya PC-B'de kalır, <see cref="Guid.Empty"/>'ye yeniden yazılmaz.
    /// </summary>
    [Fact]
    public async Task Disable_SunucuKaynakliPayPcyiEzmez()
    {
        await AssertSqlServerAsync();
        var (pcA, pcB) = (_kit.OwnerReplicaId, _kit.ReplicaId);
        var product = await _kit.SeedProductAsync();
        var broadcast = await _kit.SeedSessionAsync(Kit.Phase.Released);

        var mixedCustomer = await SeedCustomerAsync(_kit);
        var pcSale = await _kit.SeedOrderAsync(broadcast, o =>
        {
            o.CustomerId = mixedCustomer.ToString("N");
            o.Price = 100m;
        });
        var mixedPanelSale = Guid.NewGuid();
        Succeeded(await SellAsync(_kit, mixedCustomer, Line(mixedPanelSale, product, 500m)));
        var mixed = await AddShipmentAsync(_kit, mixedCustomer, pcB, 600m, pcSale.Id, mixedPanelSale);

        var panelCustomer = await SeedCustomerAsync(_kit);
        var panelSale = Guid.NewGuid();
        Succeeded(await SellAsync(_kit, panelCustomer, Line(panelSale, product, 500m)));
        var panelOnly = await AddShipmentAsync(_kit, panelCustomer, pcB, 500m, panelSale);
        var panelOnlyBefore = await _kit.ShipmentAsync(panelOnly);

        var (exit, output, error) = await DisableAsync(_kit.LicenseId, apply: true, accept: true);

        exit.Should().Be(0, error);
        output.Should().Contain("Sahibi yeniden yazılacak dosya: 1").And.Contain($"{mixed}: {pcB} → {pcA}");
        output.Should().Contain("Bağlı siparişlerinin sahibi bilinmeyen, değişmeyecek: 1").And.Contain(panelOnly.ToString());
        (await _kit.ShipmentAsync(mixed)).OriginReplicaId.Should().Be(pcA,
            "500 TL panel payı 100 TL bilgisayar payının önüne geçmez");
        (await _kit.ShipmentAsync(panelOnly)).Should().BeEquivalentTo(panelOnlyBefore, o => o.Excluding(s => s.License),
            "yalnız panel satışı olan dosyanın sahibi bilinmez, yeniden yazılmaz (ChangeSeq dahil)");
    }

    /// <summary>
    /// F2: masaüstünden eklenen yayın dışı satışın kaynağı o masaüstüdür (PC-B), ama Mod Off'ta onda da yerel kopyası
    /// yoktur (akıştan inmiş satır silinir). <c>disable</c> planı yayın dışı oturumdaki satışı panel payı gibi sayar
    /// (<see cref="Disable_SunucuKaynakliPayPcyiEzmez"/>'in kuralı): 500 TL masaüstü yayın dışı satışı ve 100 TL bilgisayar
    /// satışı (yayının sahibi PC-A) aynı dosyadaysa dosyanın yeni kaynağı PC-A'dır. Yalnız masaüstü yayın dışı satışı olan
    /// dosyanın sahibi bilinmez: PC-A'nın açtığı dosya PC-B'ye yeniden yazılmaz.
    /// </summary>
    [Fact]
    public async Task Disable_MasaustuYayinDisiSatisiPayAlmaz()
    {
        await AssertSqlServerAsync();
        var (pcA, pcB) = (_kit.OwnerReplicaId, _kit.ReplicaId);
        var product = await _kit.SeedProductAsync();
        var broadcast = await _kit.SeedSessionAsync(Kit.Phase.Released);

        var mixedCustomer = await SeedCustomerAsync(_kit);
        var pcSale = await _kit.SeedOrderAsync(broadcast, o =>
        {
            o.CustomerId = mixedCustomer.ToString("N");
            o.Price = 100m;
        });
        var mixedDesktopSale = Guid.NewGuid();
        await SellFromDesktopAsync(_kit, mixedCustomer, Line(mixedDesktopSale, product, 500m));
        (await _kit.OrderAsync(mixedDesktopSale)).OriginReplicaId.Should().Be(pcB,
            "ön koşul: satışın kaynağı onu ekleyen masaüstü");
        var mixed = await AddShipmentAsync(_kit, mixedCustomer, pcB, 600m, pcSale.Id, mixedDesktopSale);

        var desktopCustomer = await SeedCustomerAsync(_kit);
        var desktopSale = Guid.NewGuid();
        await SellFromDesktopAsync(_kit, desktopCustomer, Line(desktopSale, product, 500m));
        var desktopOnly = await AddShipmentAsync(_kit, desktopCustomer, pcA, 500m, desktopSale);
        var desktopOnlyBefore = await _kit.ShipmentAsync(desktopOnly);

        var (exit, output, error) = await DisableAsync(_kit.LicenseId, apply: true, accept: true);

        exit.Should().Be(0, error);
        output.Should().Contain("Sahibi yeniden yazılacak dosya: 1").And.Contain($"{mixed}: {pcB} → {pcA}");
        output.Should().Contain("Bağlı siparişlerinin sahibi bilinmeyen, değişmeyecek: 1").And.Contain(desktopOnly.ToString());
        (await _kit.ShipmentAsync(mixed)).OriginReplicaId.Should().Be(pcA,
            "500 TL masaüstü yayın dışı payı 100 TL bilgisayar payının önüne geçmez");
        (await _kit.ShipmentAsync(desktopOnly)).Should().BeEquivalentTo(desktopOnlyBefore,
            o => o.Excluding(s => s.License),
            "yalnız masaüstü yayın dışı satışı olan dosyanın sahibi bilinmez, o masaüstüne yeniden yazılmaz");
    }

    /// <summary>
    /// Banka koşucusunun kargo adımı yalnız panel satışını bağlarken dosyayı açar: kaynağı panelinki
    /// (<see cref="Guid.Empty"/>), <see cref="InvalidOperationException"/> yok, adım <c>Bound</c>.
    /// </summary>
    [Fact]
    public async Task BankaKosucusu_YalnizPanelSatisi_DosyaAcar()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync(_kit);
        var hex = customer.ToString("N");
        var product = await _kit.SeedProductAsync();
        var saleId = Guid.NewGuid();
        Succeeded(await SellAsync(_kit, customer, Line(saleId, product, 250m)));
        var payment = await RunnerSeed.PaymentAsync(_kit, 250m);
        var stepId = await RunnerSeed.StepAsync(_kit, payment, hex, [new RunnerSeed.Row(saleId, 250m)]);

        StepRunOutcome outcome;
        using (var scope = _factory.Services.CreateScope())
            outcome = await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, default);

        outcome.Should().Be(StepRunOutcome.Bound);
        var step = await RunnerSeed.LoadStepAsync(_kit, stepId);
        var file = await _kit.ShipmentAsync(step.ProposedShipmentId!.Value);
        file.Should().BeEquivalentTo(new
        {
            CustomerId = hex,
            Status = ShipmentStatus.Pending,
            CumulativeAmount = 250m,
            OriginReplicaId = (Guid?)SalesCommandService.PanelReplicaId,
        });
        (await _kit.OrderAsync(saleId)).ShipmentId.Should().Be(file.Id);
    }

    /// <summary>
    /// İptal edilmemiş iki yayın dışı satış (biri basılmamış) varken: kuru koşu iki sayıyı ve "masaüstlerinden silinecek"
    /// uyarısını basar, hiçbir şey yazmaz. Bayraksız <c>--apply</c> 1 döner; mod On, dosyalar ve siparişler (bütün tablolar)
    /// aynı. Lisansın planın yeniden yazacağı açık bir dosyası var (PC-B'nin açtığı dosyada yayının sahibi PC-A'nın
    /// satışı): kuru koşu onu basar, reddedilen <c>--apply</c> kaynağına ve sürümüne dokunmaz, bayraklı <c>--apply</c>
    /// bugünkü gibi uygular ve onu PC-A'ya yazar. Yayın dışı satışları hepsi iptal edilmiş lisansta ve yalnız yayın
    /// satışı olan lisansta bayrak gerekmez; başka lisansın yayın dışı satışı sayılmaz. Çıktıda müşteri, ad ve metin yok.
    /// </summary>
    [Fact]
    public async Task Disable_YayinDisiSatirVarken_BayraksizUygulanmaz()
    {
        await AssertSqlServerAsync();
        var secrets = new List<string>();
        var customer = await SeedCustomerAsync(_kit, secrets);
        var product = await _kit.SeedProductAsync();
        var (printed, unprinted, cancelled) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Succeeded(await SellAsync(_kit, customer,
            Line(printed, product, 120m), Line(unprinted, product, 80m), Line(cancelled, product, 60m)));
        await _kit.WithDbAsync(async db =>
        {
            (await db.Orders.SingleAsync(o => o.Id == printed)).PrintedAt = T0.AddMinutes(5);
            var gone = await db.Orders.SingleAsync(o => o.Id == cancelled);
            gone.CancelledAt = T0.AddMinutes(6);
            gone.CancelReason = "customer";
        });
        var broadcast = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var pcOrder = await _kit.SeedOrderAsync(broadcast, o => o.PrintedAt = null);
        var (pcA, pcB) = (_kit.OwnerReplicaId, _kit.ReplicaId);
        var rewritable = await AddShipmentAsync(
            _kit, Guid.ParseExact(pcOrder.CustomerId, "N"), pcB, pcOrder.Price, pcOrder.Id);
        var rewritableBefore = await _kit.ShipmentAsync(rewritable);
        secrets.Add((await _kit.OrderAsync(printed)).MessageText);
        var before = await TableFingerprintsAsync();

        var dry = await DisableAsync(_kit.LicenseId, apply: false, accept: false);

        dry.Exit.Should().Be(0, dry.Error);
        dry.Output.Should().Contain("KURU ÇALIŞTIRMA")
            .And.Contain("Yayın dışı satış (iptal edilmemiş): 2; basılmamış: 1")
            .And.Contain("masaüstlerinden silinecek")
            .And.Contain("--accept-off-broadcast-loss");
        dry.Output.Should().Contain("Sahibi yeniden yazılacak dosya: 1").And.Contain($"{rewritable}: {pcB} → {pcA}",
            "ön koşul: plan bu dosyayı yeniden yazar");
        (await TableFingerprintsAsync()).Should().Equal(before, "kuru koşu hiçbir şey yazmaz");

        var refused = await DisableAsync(_kit.LicenseId, apply: true, accept: false);

        refused.Exit.Should().Be(1);
        refused.Output.Should().Contain("Yayın dışı satış (iptal edilmemiş): 2; basılmamış: 1")
            .And.Contain("masaüstlerinden silinecek").And.NotContain("UYGULANDI");
        refused.Error.Should().Contain("--accept-off-broadcast-loss").And.Contain("hiçbir şey yazılmadı");
        (await ModeAsync(_kit.LicenseId)).Should().Be(SalesSyncMode.On);
        (await TableFingerprintsAsync()).Should().Equal(before, "mod, dosyalar ve siparişler değişmez");
        (await _kit.ShipmentAsync(rewritable)).Should().BeEquivalentTo(rewritableBefore, o => o.Excluding(s => s.License),
            "reddedilen --apply dosyanın kaynağını ve sürümünü yeniden yazmaz");

        var applied = await DisableAsync(_kit.LicenseId, apply: true, accept: true);

        applied.Exit.Should().Be(0, applied.Error);
        applied.Error.Should().BeEmpty();
        applied.Output.Should().Contain("Yayın dışı satış (iptal edilmemiş): 2; basılmamış: 1")
            .And.Contain("UYGULANDI: mod Off");
        (await ModeAsync(_kit.LicenseId)).Should().Be(SalesSyncMode.Off);
        (await _kit.ShipmentAsync(rewritable)).Should().BeEquivalentTo(
            new { OriginReplicaId = (Guid?)pcA, Version = rewritableBefore.Version + 1 },
            "bayraklı --apply planı uygular");

        var allCancelled = await _kit.SecondLicenseAsync();
        await EnableOffBroadcastAsync(allCancelled);
        var other = await SeedCustomerAsync(allCancelled, secrets);
        var otherProduct = await allCancelled.SeedProductAsync();
        var otherSale = Guid.NewGuid();
        Succeeded(await SellAsync(allCancelled, other, Line(otherSale, otherProduct, 50m)));
        await allCancelled.WithDbAsync(async db =>
        {
            var gone = await db.Orders.SingleAsync(o => o.Id == otherSale);
            gone.CancelledAt = T0.AddMinutes(7);
            gone.CancelReason = "customer";
        });
        var broadcastOnly = await _kit.SecondLicenseAsync();
        await broadcastOnly.SeedOrderAsync(await broadcastOnly.SeedSessionAsync(Kit.Phase.Released), o => o.PrintedAt = null);

        var runs = new List<(int Exit, string Output, string Error)> { dry, refused, applied };
        foreach (var licenseId in new[] { allCancelled.LicenseId, broadcastOnly.LicenseId })
        {
            var run = await DisableAsync(licenseId, apply: true, accept: false);
            run.Exit.Should().Be(0, run.Error);
            run.Output.Should().Contain("Yayın dışı satış (iptal edilmemiş): 0; basılmamış: 0")
                .And.NotContain("masaüstlerinden silinecek").And.Contain("UYGULANDI: mod Off");
            (await ModeAsync(licenseId)).Should().Be(SalesSyncMode.Off);
            runs.Add(run);
        }

        foreach (var run in runs)
        foreach (var secret in secrets)
            (run.Output + run.Error).Should().NotContain(secret, "çıktıda müşteri, ad ve metin yok");
    }

    /// <summary>
    /// Yayın dışı satış sayımı işlemden önce okunur. Sayım sıfır döndükten sonra, mod yazımından önce panelden bir satış
    /// kaydedilir. Bayraksız <c>--apply</c> koşullu UPDATE'ten sonra, lisans satırı kilitliyken, aynı işlemde yeniden
    /// sayar: satışı bulur, işlemi geri alır ve 1 döner; mod On kalır, satış yerindedir. Ardından bayraklı
    /// <c>--apply</c> uygular.
    /// </summary>
    [Fact]
    public async Task Disable_SayimdanSonraKaydedilenSatis_BayraksizUygulanmaz()
    {
        await AssertSqlServerAsync();
        var customer = await SeedCustomerAsync(_kit);
        var product = await _kit.SeedProductAsync();
        var late = Guid.NewGuid();
        var afterCount = new AfterOffBroadcastCount(async () =>
            Succeeded(await SellAsync(_kit, customer, Line(late, product, 90m))));

        var refused = await DisableAsync(_kit.LicenseId, apply: true, accept: false, afterCount);

        afterCount.Fired.Should().BeTrue("ön koşul: satış sayımdan sonra, mod yazımından önce kaydedildi");
        refused.Output.Should().Contain("Yayın dışı satış (iptal edilmemiş): 0; basılmamış: 0", "sayım satıştan önce okundu");
        refused.Exit.Should().Be(1, refused.Output);
        refused.Output.Should().NotContain("UYGULANDI");
        refused.Error.Should().Contain("--accept-off-broadcast-loss").And.Contain("hiçbir şey yazılmadı");
        (await ModeAsync(_kit.LicenseId)).Should().Be(SalesSyncMode.On, "işlem mod yazımı dahil geri alındı");
        (await _kit.OrderAsync(late)).CancelledAt.Should().BeNull("satış yerinde");

        var applied = await DisableAsync(_kit.LicenseId, apply: true, accept: true);

        applied.Exit.Should().Be(0, applied.Error);
        applied.Output.Should().Contain("Yayın dışı satış (iptal edilmemiş): 1; basılmamış: 1")
            .And.Contain("UYGULANDI: mod Off");
        (await ModeAsync(_kit.LicenseId)).Should().Be(SalesSyncMode.Off);
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private async Task AssertSqlServerAsync() =>
        (await _kit.ReadDbAsync(db => Task.FromResult(db.Database.IsSqlServer()))).Should().BeTrue();

    /// <summary>Lisansın açılış damgası (D05 kapısı).</summary>
    private static Task EnableOffBroadcastAsync(Kit kit) =>
        kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).OffBroadcastSalesEnabledAt = T0.AddDays(-1));

    /// <summary>Asıl müşteri kaydı; kişisel alanlar üretilir ve <paramref name="secrets"/>'e eklenir.</summary>
    private static async Task<Guid> SeedCustomerAsync(Kit kit, List<string>? secrets = null)
    {
        var projection = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = kit.LicenseId, Platform = "instagram",
            Username = $"u-{Guid.NewGuid():N}", DisplayName = $"ad-{Guid.NewGuid():N}", UpdatedAt = T0,
        };
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(projection);
            return Task.CompletedTask;
        });
        secrets?.AddRange([projection.Id.ToString("N"), projection.Id.ToString(), projection.Username, projection.DisplayName!]);
        return projection.Id;
    }

    /// <summary>Satışı panel girişinden, kendi DI kapsamında gönderir.</summary>
    private async Task<SalesCommandReply> SellAsync(Kit kit, Guid customerId, params object[] items)
    {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesCommandService>();
        var payload = new { customerId = customerId.ToString("N"), items };
        return await service.ExecutePanelAsync(
            kit.LicenseId, Guid.NewGuid(), AddSaleCommandHandler.KindName,
            JsonSerializer.SerializeToElement(payload, WebJson), null, default);
    }

    /// <summary>Satışı masaüstü girişinden (<c>POST sales/commands</c>, yayın dışı alt sürümünü karşılayan istemci)
    /// gönderir; kopya kitinki (PC-B).</summary>
    private static async Task SellFromDesktopAsync(Kit kit, Guid customerId, params object[] items)
    {
        var payload = new { customerId = customerId.ToString("N"), items };
        var response = await kit.SendAsync(
            kit.Body(Guid.NewGuid(), AddSaleCommandHandler.KindName, payload, []), $"OrderDeck-WPF/{OffBroadcastMin}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static object Line(Guid newOrderId, Guid productId, decimal price) =>
        new { newOrderId, productId, productVariantId = (Guid?)null, price, zeroPriceConfirmed = false };

    private static void Succeeded(SalesCommandReply reply) =>
        reply.Should().BeOfType<SalesCommandSucceeded>(
            reply is SalesCommandFailed f ? $"{f.StatusCode} {f.Code}: {f.Detail}" : "");

    /// <summary>Müşterinin Pending dosyası; verilen siparişler ona bağlanır (tohum, komutsuz).</summary>
    private static async Task<Guid> AddShipmentAsync(
        Kit kit, Guid customer, Guid origin, decimal amount, params Guid[] orders)
    {
        var shipment = new Shipment
        {
            Id = Guid.NewGuid(),
            LicenseId = kit.LicenseId,
            CustomerId = customer.ToString("N"),
            Status = ShipmentStatus.Pending,
            CumulativeAmount = amount,
            CreatedAt = T0.AddMinutes(30),
            UpdatedAt = T0.AddMinutes(30),
            Version = 2,
            AmountDerivedAt = T0.AddMinutes(30),
            OriginReplicaId = origin,
        };
        await kit.WithDbAsync(async db =>
        {
            db.Shipments.Add(shipment);
            foreach (var order in await db.Orders.Where(o => orders.Contains(o.Id)).ToListAsync())
            {
                order.ShipmentId = shipment.Id;
                order.ShipmentSetAt = T0.AddMinutes(30);
            }
        });
        return shipment.Id;
    }

    /// <param name="interceptor">Verilirse komut bu kesiciyi taşıyan kendi bağlamıyla koşar.</param>
    private async Task<(int Exit, string Output, string Error)> DisableAsync(
        Guid licenseId, bool apply, bool accept, IInterceptor? interceptor = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await using var own = interceptor is null
            ? null
            : new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
                .UseSqlServer(_connection).AddInterceptors(interceptor).Options);
        var db = own ?? scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await SalesSync.RunAsync(db, new SalesSync.DisableArgs(licenseId, apply, accept), output, error, default);
        return (exit, output.ToString(), error.ToString());
    }

    private Task<SalesSyncMode> ModeAsync(Guid licenseId) =>
        _kit.ReadDbAsync(db => db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId).Select(l => l.SalesSyncMode).SingleAsync());

    /// <summary>
    /// Veritabanındaki her kullanıcı tablosunun satır sayısı ve satır sağlama toplamı (<c>SalesSyncDisableRelationalTests</c>
    /// ile aynı). rowversion kolonları da toplama girer: bir UPDATE değeri aynı yazsa bile toplam değişir.
    /// </summary>
    private async Task<Dictionary<string, (long Rows, int Checksum)>> TableFingerprintsAsync()
    {
        await using var conn = new SqlConnection(_connection);
        await conn.OpenAsync();
        var tables = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sys.tables WHERE is_ms_shipped = 0 ORDER BY name";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }

        var result = new Dictionary<string, (long, int)>();
        foreach (var table in tables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT_BIG(*), ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM(*)), 0) FROM [{table}]";
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            result[table] = (reader.GetInt64(0), reader.GetInt32(1));
        }
        return result;
    }

    /// <summary>
    /// <c>disable</c>'ın yayın dışı satış sayımının okuyucusu kapanırken (sayı okundu, mod yazımının işlemi henüz
    /// açılmadı) verilen işi bir kez çalıştırır.
    /// </summary>
    private sealed class AfterOffBroadcastCount(Func<Task> action) : DbCommandInterceptor
    {
        private int _fired;

        public bool Fired => _fired == 1;

        public override InterceptionResult DataReaderClosing(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (IsDue(command)) action().GetAwaiter().GetResult();
            return result;
        }

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (IsDue(command)) await action();
            return result;
        }

        private bool IsDue(DbCommand command) =>
            command.CommandText.Contains("COUNT(*)", StringComparison.Ordinal)
            && command.CommandText.Contains("[OffBroadcastDay] IS NOT NULL", StringComparison.Ordinal)
            && Interlocked.Exchange(ref _fired, 1) == 0;
    }

    /// <summary>Sabit saat (<c>BankFeedWatchdogJobTests</c> deseni); yalnız komut servisine verilir.</summary>
    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>Gerçek SQL Server; satış senkronu ve yayın dışı satış alt sürümleri dolu; komut servisi sabit saatle.</summary>
    private sealed class OffBroadcastFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["OffBroadcast:MinClientVersion"] = OffBroadcastMin,
        };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<SalesCommandService>();
                services.AddScoped(sp =>
                    ActivatorUtilities.CreateInstance<SalesCommandService>(sp, (TimeProvider)new FixedClock(T0)));
            });
        }
    }
}
