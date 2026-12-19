using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Sales;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.LicenseServer.Tools;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// R01 (plan 2026-12-18, tasarım §6): yayın dışı satışın uçtan uca provası, gerçek SQL Server'da, her senaryoda ayrı
/// veritabanı. Panel tarafı gerçek uçlardır (<c>orders</c> ve <c>customers</c> açık bir eleman, güncel panel başlığı):
/// "Ürün ekle", kartın satış işlemleri okuması, toplu iptal ve müşteri kartı. Masaüstü tarafı bir kopyanın
/// <c>sales/changes</c> akışı ve <c>sales/commands</c> komutlarıdır (<c>mark-printed</c>, <c>attach-shipment</c>,
/// <c>shipment-decision</c>); beklenen sürümler akıştan okunur. Acil kapatma <c>sales-sync disable</c> aracıdır.
/// Komutların anı gerçek saattir: satış tek istekte yazıldığı için gün, isteğin öncesi ya da sonrasıdır.
/// Lisans On, eleman kutucukları açık, yayın dışı satış açık (damga dolu, alt sürüm ayarlı). Kişisel alanlar üretilir.
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OffBroadcastEndToEndRelationalTests(SqlServerContainerFixture sql)
{
    private const string OffBroadcastMin = "0.9.20";
    private const string Reason = "musteri-vazgecti";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Eleman panelden iki ürünü tek istekte satar. Akış günün yayın dışı oturumunu (sahipsiz, devredilmiş, gün
    /// penceresiyle) ve iki satırı (panel kaynaklı, basılmamış, bağsız) taşır; her ürün stoktan bir düşer; basılmamış satış
    /// müşteri toplamına girmez. Masaüstü kopyası akıştaki sürümlerle iki etiketi basar (<c>mark-printed</c>): satışlar
    /// müşteri toplamına girer. Aynı kopya ikisini müşterinin dosyasına bağlar (<c>attach-shipment</c>): dosyanın tutarı
    /// iki fiyatın toplamıdır. Kart iki satırı iptal edilebilir listeler; eleman birini okunan sürümüyle iptal eder: o ürünün
    /// stoğu bir artar, dosyanın tutarı ve müşteri toplamı düşer, akış iptali ve dosyanın yeni tutarını masaüstüne taşır.
    /// Masaüstü dosyayı kargoya verince (<c>ship-now</c>) kalan satır kartın listesinden düşer; onu kargodan önce okunan
    /// sürümle iptal etmek 409 <c>selection-changed</c> alır ve hiçbir şey yazmaz.
    /// </summary>
    [Fact]
    public async Task PanelSatisi_UctanUca_StokKargoAkisIptal()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        await AssertSqlServerAsync(kit);
        await OpenLicenseAsync(kit);
        var customer = Guid.NewGuid();
        await kit.SeedProjectionAsync(customer);
        var hex = customer.ToString("N");
        var mug = await kit.SeedProductAsync();
        var shirt = await kit.SeedProductAsync();
        using var staff = await StaffClientAsync(factory, kit.LicenseId);
        var cursor = await FeedHorizonAsync(kit);

        // Panel: kart "Ürün ekle"yi açık görür; eleman iki ürünü tek istekte satar.
        var opened = await SalesActionsAsync(staff, customer);
        opened.GetProperty("modeOn").GetBoolean().Should().BeTrue();
        opened.GetProperty("offBroadcastReady").GetBoolean().Should().BeTrue("ön koşul: yayın dışı satış açık");
        opened.GetProperty("orders").GetArrayLength().Should().Be(0);

        var (mugSale, shirtSale) = (Guid.NewGuid(), Guid.NewGuid());
        var before = DateTimeOffset.UtcNow;
        var sold = await PostOkAsync(staff, SalePath(customer), new
        {
            requestId = Guid.NewGuid(),
            lines = new[] { Line(mugSale, mug, 120m), Line(shirtSale, shirt, 349.90m) },
        });
        var after = DateTimeOffset.UtcNow;
        var sessionId = sold.GetProperty("sessionId").GetGuid();
        sold.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetGuid()).Should()
            .Equal(mugSale, shirtSale);

        // Masaüstü: akış günün oturumunu ve iki satırı taşır.
        var page = await ChangesAsync(kit, cursor);
        var session = page.Items.Where(i => i.Kind == SalesChangeItem.KindSession).Select(i => i.Session!)
            .Should().ContainSingle().Subject;
        session.Id.Should().Be(sessionId);
        session.OffBroadcastDay.Should().NotBeNull("akış oturumun yayın dışı gününü taşır");
        var day = session.OffBroadcastDay!.Value;
        new[] { OffBroadcastCalendar.DayOf(before), OffBroadcastCalendar.DayOf(after) }.Should()
            .Contain(day, "gün sunucunun komutu uyguladığı andan");
        session.Should().BeEquivalentTo(new
        {
            Title = OffBroadcastCalendar.Title(day),
            StartedAt = OffBroadcastCalendar.Window(day).Start,
            EndedAt = (DateTimeOffset?)OffBroadcastCalendar.Window(day).End,
            OwnerReplicaId = (Guid?)null,
            OwnerMachineName = (string?)null,
        });
        session.ReleasedAt.Should().NotBeNull("oturum açıldığı anda devredilmiş");
        var fed = OrdersOf(page);
        fed.Select(o => o.Id).Should().BeEquivalentTo([mugSale, shirtSale]);
        fed.Should().OnlyContain(o => o.SessionId == sessionId && o.CustomerId == hex
                                      && o.OriginReplicaId == SalesCommandService.PanelReplicaId
                                      && o.SessionReleasedAt != null && o.PrintedAt == null && o.ShipmentId == null
                                      && o.CancelledAt == null);
        (await StockAsync(kit, mug)).Should().Be(-1);
        (await StockAsync(kit, shirt)).Should().Be(-1);
        (await CardTotalAsync(staff, customer)).Should().Be((0, 0m), "basılmamış satış müşteri toplamına girmez");

        // Masaüstü: iki etiketi basar; satışlar müşteri toplamına girer.
        var printed = await kit.SendAsync(kit.Body(Guid.NewGuid(), "mark-printed",
            new
            {
                batchId = Guid.NewGuid().ToString("N"),
                items = fed.Select((o, i) => new { orderId = o.Id, seq = i + 1 }).ToArray(),
            },
            fed.Select(o => (o.Id, o.Version))));
        printed.StatusCode.Should().Be(HttpStatusCode.OK, await printed.Content.ReadAsStringAsync());
        page = await ChangesAsync(kit, page.NextAfterSeq);
        fed = OrdersOf(page);
        fed.Select(o => o.Id).Should().BeEquivalentTo([mugSale, shirtSale]);
        fed.Should().OnlyContain(o => o.PrintedAt != null);
        (await CardTotalAsync(staff, customer)).Should().Be((2, 469.90m), "basılan satış müşteri toplamına girer");

        // Masaüstü: ikisini müşterinin dosyasına bağlar (aday kümesi akıştan, güncel sürümlerle).
        var proposed = Guid.NewGuid();
        var attached = await kit.SendAsync(kit.Body(Guid.NewGuid(), "attach-shipment",
            new { customerId = hex, proposedShipmentId = proposed }, fed.Select(o => (o.Id, o.Version))));
        attached.StatusCode.Should().Be(HttpStatusCode.OK, await attached.Content.ReadAsStringAsync());
        (await Kit.ReadAsync(attached)).Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        (await kit.ShipmentAsync(proposed)).Should().BeEquivalentTo(new
        {
            CustomerId = hex, Status = ShipmentStatus.Pending, CumulativeAmount = 469.90m,
        });
        page = await ChangesAsync(kit, page.NextAfterSeq);
        OrdersOf(page).Should().HaveCount(2).And.OnlyContain(o => o.ShipmentId == proposed);

        // Panel: kart iki satırı listeler; eleman birini okunan sürümüyle iptal eder.
        var listed = OrdersOf(await SalesActionsAsync(staff, customer));
        listed.Keys.Should().BeEquivalentTo([mugSale, shirtSale]);
        foreach (var row in listed.Values)
        {
            row.GetProperty("offBroadcast").GetBoolean().Should().BeTrue();
            row.GetProperty("printed").GetBoolean().Should().BeTrue();
            row.GetProperty("shipmentStatus").GetString().Should().Be("pending");
            row.GetProperty("sessionTitle").GetString().Should().Be(OffBroadcastCalendar.Title(day));
        }
        var versions = listed.ToDictionary(r => r.Key, r => r.Value.GetProperty("version").GetInt32());
        var fileVersion = (await kit.ShipmentAsync(proposed)).Version;

        var cancelled = await PostOkAsync(staff, CancelPath(customer), CancelBody((mugSale, versions[mugSale])));
        cancelled.GetProperty("cancelled").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(mugSale);

        var gone = await kit.OrderAsync(mugSale);
        gone.CancelledAt.Should().NotBeNull();
        gone.CancelReason.Should().Be(Reason);
        gone.ShipmentId.Should().Be(proposed, "kargo bağı iptalle kalır");
        (await StockAsync(kit, mug)).Should().Be(0, "iptal stoğa bir geri yazar");
        (await StockAsync(kit, shirt)).Should().Be(-1);
        var file = await kit.ShipmentAsync(proposed);
        file.CumulativeAmount.Should().Be(349.90m, "dosyanın tutarı iptal kadar düşer");
        file.Version.Should().BeGreaterThan(fileVersion);
        (await CardTotalAsync(staff, customer)).Should().Be((1, 349.90m), "iptal edilen satış müşteri toplamından çıkar");
        page = await ChangesAsync(kit, page.NextAfterSeq);
        OrdersOf(page).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = mugSale, CancelReason = Reason, ShipmentId = (Guid?)proposed,
        });
        var fedFile = page.Items.Where(i => i.Kind == SalesChangeItem.KindShipment).Select(i => i.Shipment!)
            .Should().ContainSingle().Subject;
        fedFile.Should().BeEquivalentTo(new { Id = proposed, CumulativeAmount = 349.90m, file.Version });

        // Masaüstü: dosyayı kargoya verir (akıştaki sürümle).
        var shipped = await kit.SendAsync(kit.ShipmentDecision(
            Guid.NewGuid(), proposed, ShipmentDecisionCommandHandler.ShipNow, fedFile.Version));
        shipped.StatusCode.Should().Be(HttpStatusCode.OK, await shipped.Content.ReadAsStringAsync());
        (await kit.ShipmentAsync(proposed)).Status.Should().Be(ShipmentStatus.Shipped);

        // Panel: kalan satır kartın listesinden düşer; kargodan önce okunan sürümle iptali 409 alır, hiçbir şey yazmaz.
        OrdersOf(await SalesActionsAsync(staff, customer)).Should().BeEmpty("kargoya çıkmış satır iptal edilemez");
        var kept = await kit.OrderAsync(shirtSale);
        var (status, raw) = await PostAsync(staff, CancelPath(customer), CancelBody((shirtSale, versions[shirtSale])));
        status.Should().Be(HttpStatusCode.Conflict, raw);
        TitleOf(raw).Should().Be(SalesCommandRejection.CodeSelectionChanged, raw);
        (await kit.OrderAsync(shirtSale)).Should().BeEquivalentTo(kept, o => o.Excluding(x => x.License)
            .Excluding(x => x.Session), "ret hiçbir şey yazmaz");
        (await StockAsync(kit, shirt)).Should().Be(-1);
        (await CardTotalAsync(staff, customer)).Should().Be((1, 349.90m));
    }

    /// <summary>
    /// Panel satışı varken <c>sales-sync disable</c>'ın kuru koşusu iptal edilmemiş ve basılmamış yayın dışı satış
    /// sayısını ve masaüstlerinden silineceği uyarısını basar; bayraksız <c>--apply</c> 1 döner, mod On kalır, satış
    /// yerindedir. Eleman satırı kartın listesinden okunan sürümüyle iptal edince bayraksız <c>--apply</c> uygulanır:
    /// sayılar sıfır, uyarı yok, mod Off.
    /// </summary>
    [Fact]
    public async Task Disable_UctanUca_YayinDisiUyarisi()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        await AssertSqlServerAsync(kit);
        await OpenLicenseAsync(kit);
        var customer = Guid.NewGuid();
        await kit.SeedProjectionAsync(customer);
        var product = await kit.SeedProductAsync();
        using var staff = await StaffClientAsync(factory, kit.LicenseId);
        var saleId = Guid.NewGuid();
        await PostOkAsync(staff, SalePath(customer),
            new { requestId = Guid.NewGuid(), lines = new[] { Line(saleId, product, 210m) } });

        var dry = await DisableAsync(factory, kit.LicenseId, apply: false);

        dry.Exit.Should().Be(0, dry.Error);
        dry.Output.Should().Contain("KURU ÇALIŞTIRMA")
            .And.Contain("Yayın dışı satış (iptal edilmemiş): 1; basılmamış: 1")
            .And.Contain("masaüstlerinden silinecek")
            .And.Contain("--accept-off-broadcast-loss");

        var refused = await DisableAsync(factory, kit.LicenseId, apply: true);

        refused.Exit.Should().Be(1, refused.Output);
        refused.Output.Should().Contain("Yayın dışı satış (iptal edilmemiş): 1; basılmamış: 1")
            .And.NotContain("UYGULANDI");
        refused.Error.Should().Contain("--accept-off-broadcast-loss").And.Contain("hiçbir şey yazılmadı");
        (await ModeAsync(kit)).Should().Be(SalesSyncMode.On, "bayraksız --apply modu değiştirmez");
        (await kit.OrderAsync(saleId)).CancelledAt.Should().BeNull("satış yerinde");

        // Panel: satır kartın listesinden okunan sürümüyle iptal edilir.
        var row = OrdersOf(await SalesActionsAsync(staff, customer)).Should().ContainSingle().Subject;
        row.Key.Should().Be(saleId);
        var cancelled = await PostOkAsync(staff, CancelPath(customer),
            CancelBody((saleId, row.Value.GetProperty("version").GetInt32())));
        cancelled.GetProperty("cancelled").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(saleId);
        (await StockAsync(kit, product)).Should().Be(0);

        var applied = await DisableAsync(factory, kit.LicenseId, apply: true);

        applied.Exit.Should().Be(0, applied.Error);
        applied.Error.Should().BeEmpty();
        applied.Output.Should().Contain("Yayın dışı satış (iptal edilmemiş): 0; basılmamış: 0")
            .And.NotContain("masaüstlerinden silinecek")
            .And.Contain("UYGULANDI: mod Off");
        (await ModeAsync(kit)).Should().Be(SalesSyncMode.Off);
    }

    // ── kurulum ───────────────────────────────────────────────────────────────

    /// <summary>Gerçek SQL Server; panel eşiği, masaüstü komut ucunun ve yayın dışı satışın alt sürümleri dolu.</summary>
    private sealed class Factory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["OffBroadcast:MinClientVersion"] = OffBroadcastMin,
        };
    }

    private static async Task AssertSqlServerAsync(Kit kit) =>
        (await kit.ReadDbAsync(db => Task.FromResult(db.Database.IsSqlServer()))).Should().BeTrue();

    /// <summary>Eleman kutucukları açık, yayın dışı satış açık (D05 kapısının damgası).</summary>
    private static Task OpenLicenseAsync(Kit kit) =>
        kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
            var now = DateTimeOffset.UtcNow;
            license.OperatorSectionsEnabledAt = now;
            license.OffBroadcastSalesEnabledAt = now.AddDays(-1);
        });

    /// <summary>Yalnız <c>orders</c> ve <c>customers</c> açık eleman; güncel panel başlığıyla giriş yapar.</summary>
    private static async Task<HttpClient> StaffClientAsync(ApiFactory factory, Guid licenseId)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var girisDegeri = $"pw-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(girisDegeri), Role = OperatorRoles.Staff,
                SectionMask = (int)(PanelSection.Orders | PanelSection.Customers), CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = girisDegeri });
        var raw = await login.Content.ReadAsStringAsync();
        login.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var token = JsonSerializer.Deserialize<JsonElement>(raw, Web).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // ── panel ─────────────────────────────────────────────────────────────────

    private static string SalePath(Guid customerId) => $"/api/panel/customers/{customerId:N}/off-broadcast-sales";

    private static string CancelPath(Guid customerId) => $"/api/panel/customers/{customerId:N}/order-cancellations";

    /// <summary>Panelin satış satırı (<c>AddSaleLineRequest</c>): eksensiz ürün.</summary>
    private static object Line(Guid newOrderId, Guid productId, decimal price) =>
        new { newOrderId, productId, productVariantId = (Guid?)null, price, zeroPriceConfirmed = false };

    /// <summary>Panelin toplu iptal gövdesi (<c>CancelOrdersRequest</c>): satırlar okunan sürümleriyle.</summary>
    private static object CancelBody(params (Guid OrderId, int Version)[] lines) => new
    {
        requestId = Guid.NewGuid(),
        lines = lines.Select(l => new { orderId = l.OrderId, version = l.Version }).ToArray(),
        reason = Reason,
    };

    private static async Task<(HttpStatusCode Status, string Raw)> PostAsync(HttpClient client, string path, object body)
    {
        using var resp = await client.PostAsJsonAsync(path, body, Web);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> PostOkAsync(HttpClient client, string path, object body)
    {
        var (status, raw) = await PostAsync(client, path, body);
        status.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    private static async Task<JsonElement> GetOkAsync(HttpClient client, string path)
    {
        using var resp = await client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    /// <summary>Kartın satış işlemleri okuması (<c>sales-actions</c>).</summary>
    private static Task<JsonElement> SalesActionsAsync(HttpClient client, Guid customerId) =>
        GetOkAsync(client, $"/api/panel/customers/{customerId:N}/sales-actions");

    /// <summary><c>sales-actions</c>'ın iptal edilebilir satırları, kimlikle.</summary>
    private static Dictionary<Guid, JsonElement> OrdersOf(JsonElement actions) =>
        actions.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid());

    /// <summary>Müşteri kartının toplamı: basılmış, iptal edilmemiş satış sayısı ve tutarı.</summary>
    private static async Task<(int Count, decimal Amount)> CardTotalAsync(HttpClient client, Guid customerId)
    {
        var card = await GetOkAsync(client, $"/api/panel/customers/{customerId:N}");
        return (card.GetProperty("orderCount").GetInt32(), card.GetProperty("totalRevenue").GetDecimal());
    }

    private static string? TitleOf(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    // ── masaüstü ──────────────────────────────────────────────────────────────

    /// <summary>Akışın şimdiki ufku: boş sayfaya kadar okunur, son imleç döner.</summary>
    private static async Task<long> FeedHorizonAsync(Kit kit)
    {
        var cursor = 0L;
        while (true)
        {
            var page = await ChangesAsync(kit, cursor);
            if (page.Items.Count == 0) return cursor;
            cursor = page.NextAfterSeq;
        }
    }

    /// <summary>Masaüstünün akış isteği (<c>sales/changes</c>), verilen imleçten.</summary>
    private static async Task<SalesChangesPage> ChangesAsync(Kit kit, long afterSeq)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/licenses/{kit.LicenseId}/sales/changes?afterSeq={afterSeq}&take=500");
        request.Headers.UserAgent.ParseAdd(Kit.WpfUserAgent);
        using var response = await kit.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<SalesChangesPage>())!;
    }

    private static List<SalesOrderItem> OrdersOf(SalesChangesPage page) =>
        page.Items.Where(i => i.Kind == SalesChangeItem.KindOrder).Select(i => i.Order!).ToList();

    // ── veritabanı ve araç ────────────────────────────────────────────────────

    /// <summary>Ürünün stok defterindeki hareketlerin toplamı.</summary>
    private static Task<int> StockAsync(Kit kit, Guid productId) =>
        kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == kit.LicenseId && m.ProductId == productId)
            .SumAsync(m => m.Quantity));

    private static Task<SalesSyncMode> ModeAsync(Kit kit) =>
        kit.ReadDbAsync(db => db.Licenses.AsNoTracking()
            .Where(l => l.Id == kit.LicenseId).Select(l => l.SalesSyncMode).SingleAsync());

    /// <summary><c>sales-sync disable</c>, açık kabul bayrağı olmadan.</summary>
    private static async Task<(int Exit, string Output, string Error)> DisableAsync(
        ApiFactory factory, Guid licenseId, bool apply)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await SalesSync.RunAsync(
            db, new SalesSync.DisableArgs(licenseId, apply, AcceptOffBroadcastLoss: false), output, error, default);
        return (exit, output.ToString(), error.ToString());
    }
}
