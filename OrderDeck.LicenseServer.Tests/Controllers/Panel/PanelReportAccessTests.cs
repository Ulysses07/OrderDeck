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
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y12: siparişler ve raporlar aynı iki yayın okumasını (<c>GET /api/panel/sessions</c>,
/// <c>GET /api/panel/sessions/{id}/orders</c>) paylaşır; istenen görünüm <c>view</c> ile söylenir ve sunucu tam o
/// görünümün iznini arar. Rapor görünümü sipariş, oturum ve müşteri kimliği taşımaz; sipariş görünümü müşteri
/// kimliğini yalnız <c>customers</c> da açıkken taşır. İstatistik kapalı bölümün sayacını hesaplamaz, null döner.
/// Kapsam stok öncesiyle (X) aynıdır: hesabın bütün lisansları, alt kayıtlar yayının kendi lisansında. Yeni
/// projeksiyonların SQL çevirisi InMemory'de kanıtlanamaz: gerçek SQL Server.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelReportAccessTests(SqlServerContainerFixture sql)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly string[] ReportSessionFields =
        ["id", "title", "startedAt", "endedAt", "orderCount", "totalAmount"];

    /// <summary>Sipariş görünümü ve görünümsüz istek: rapor alanları, platform ve yayın dışı günü (D14; yayında null).</summary>
    private static readonly string[] OrderSessionFields = [.. ReportSessionFields, "platforms", "offBroadcastDay"];

    /// <summary><c>handle</c>: gösterilecek tanıtıcı (ortak sözleşme 2026-12-19), üç sipariş satırında da sonda.</summary>
    private static readonly string[] CommonOrderFields =
    [
        "addedAt", "displayName", "username", "code", "messageText", "price", "cancelledAt", "isShippingFee",
        "isTentativeBackup", "printedAt", "handle",
    ];

    private static readonly string[] ReportOrderFields = [.. CommonOrderFields, "platform"];

    private static readonly string[] OrderViewFields = [.. CommonOrderFields, "id", "isBackupPromoted", "cancelReason"];

    private static readonly string[] OrderViewWithCustomerFields = [.. OrderViewFields, "customerId"];

    private static readonly string[] FullOrderFields =
    [
        "id", "sessionId", "customerId", "platform", "username", "displayName", "messageText", "code", "price",
        "addedAt", "printedAt", "cancelledAt", "cancelReason", "isShippingFee", "isBackupPromoted",
        "isTentativeBackup", "handle",
    ];

    private sealed record Member(Guid Id, HttpClient Client);
    private sealed record OperatorBody(Guid Id);
    private sealed record LoginBody(string Token);

    /// <summary>L1 ilk lisans (eleman buna bağlanır), L2 sonraki; yayın, sipariş, kargo ve dekont L2'de.</summary>
    private sealed record Shop(HttpClient Owner, Guid CustomerId, Guid L1, Guid L2, Guid SessionId, Guid ActiveSessionId);

    private sealed class Factory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
    }

    /// <summary>
    /// Aynı yayını <c>orders</c>, <c>reports</c>, ikisi, hiçbiri ve sahip okur; ham anahtarlar paylaşılan okuma 4–5
    /// ile birebir aynıdır. Rapor tek başına dosya (CSV) için yeterlidir. L1'e bağlı eleman L2'deki yayını, kargoyu
    /// ve istatistiği X ile aynı kapsamda alır; yabancı hesabın yayını ve bizim yayın kimliğimizi taşıyan yabancı
    /// siparişi görünmez. Kapalı ödeme ve sipariş sayaçları null döner.
    /// </summary>
    [Fact]
    public async Task Yayin_OzetCsvSiparis_AyriAlanKumeleri()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var foreignSession = await SeedForeignAccountAsync(factory, shop.SessionId);

        var orders = await InviteAsync(factory, shop.Owner, PanelSection.Orders);
        var reports = await InviteAsync(factory, shop.Owner, PanelSection.Reports);
        var both = await InviteAsync(factory, shop.Owner, PanelSection.Orders | PanelSection.Reports);
        var none = await InviteAsync(factory, shop.Owner, PanelSection.None);
        await ExpectBoundToAsync(factory, shop.L1, orders.Id, reports.Id, both.Id, none.Id);

        var sessionOrders = $"/api/panel/sessions/{shop.SessionId}/orders";

        // Yayın özeti: rapor görünümü platformsuz, sipariş görünümü platformlu.
        foreach (var member in new[] { reports, both })
        {
            var list = await GetJsonAsync(member.Client, "/api/panel/sessions?view=reports");
            list.GetArrayLength().Should().Be(2, "yalnız hesabın iki yayını; yabancı yayın yok");
            foreach (var row in list.EnumerateArray()) FieldsOf(row).Should().BeEquivalentTo(ReportSessionFields);
            var own = Single(list, shop.SessionId);
            own.GetProperty("orderCount").GetInt32().Should().Be(1);
            own.GetProperty("totalAmount").GetDecimal().Should().Be(100m);
        }

        foreach (var member in new[] { orders, both })
        {
            var list = await GetJsonAsync(member.Client, "/api/panel/sessions?view=orders");
            list.GetArrayLength().Should().Be(2);
            foreach (var row in list.EnumerateArray()) FieldsOf(row).Should().BeEquivalentTo(OrderSessionFields);
            Single(list, shop.SessionId).GetProperty("platforms").GetString().Should().Be("instagram,tiktok");
        }

        // Sipariş ayrıntısı: sipariş görünümü kimlik ve iptal gerekçesiyle, müşteri kimliği olmadan.
        foreach (var member in new[] { orders, both })
        {
            var rows = await GetJsonAsync(member.Client, $"{sessionOrders}?view=orders");
            rows.GetArrayLength().Should().Be(4, "yabancı lisanstaki aynı yayın kimlikli sipariş sayılmaz");
            foreach (var row in rows.EnumerateArray()) FieldsOf(row).Should().BeEquivalentTo(OrderViewFields);
            rows.EnumerateArray().Select(r => r.GetProperty("cancelReason").GetString())
                .Should().Contain("vazgeçti");
            rows.EnumerateArray().Select(r => r.GetProperty("price").GetDecimal()).Should().NotContain(9999m);
        }

        // Rapor tek başına CSV'nin bütün sütunlarını alır; sipariş, oturum, müşteri kimliği ve gerekçe yok.
        foreach (var member in new[] { reports, both })
        {
            using var resp = await member.Client.GetAsync($"{sessionOrders}?view=reports");
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            (resp.Headers.CacheControl?.NoStore ?? false).Should().BeTrue("görünüm yanıtı saklanmaz");
            var rows = JsonSerializer.Deserialize<JsonElement>(raw, Web);
            rows.GetArrayLength().Should().Be(4);
            foreach (var row in rows.EnumerateArray()) FieldsOf(row).Should().BeEquivalentTo(ReportOrderFields);
            rows.EnumerateArray().Select(r => r.GetProperty("platform").GetString()).Should().Contain("instagram");
            foreach (var hidden in new[] { "id", "sessionId", "customerId", "cancelReason", "isBackupPromoted" })
                raw.Should().NotContain($"\"{hidden}\"");
        }

        // Kapalı görünüm 403; hiçbir bölümü açık olmayan eleman iki okumada da 403.
        await ExpectForbiddenAsync(await orders.Client.GetAsync("/api/panel/sessions?view=reports"));
        await ExpectForbiddenAsync(await orders.Client.GetAsync($"{sessionOrders}?view=reports"));
        await ExpectForbiddenAsync(await reports.Client.GetAsync("/api/panel/sessions?view=orders"));
        await ExpectForbiddenAsync(await reports.Client.GetAsync($"{sessionOrders}?view=orders"));
        foreach (var view in new[] { "orders", "reports" })
        {
            await ExpectForbiddenAsync(await none.Client.GetAsync($"/api/panel/sessions?view={view}"));
            await ExpectForbiddenAsync(await none.Client.GetAsync($"{sessionOrders}?view={view}"));
        }

        // Yabancı hesabın yayını: eleman ve sahip için 404.
        foreach (var member in new[] { orders, reports })
        {
            var view = member == orders ? "orders" : "reports";
            using var foreign = await member.Client.GetAsync($"/api/panel/sessions/{foreignSession}/orders?view={view}");
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var ownerForeign = await shop.Owner.GetAsync($"/api/panel/sessions/{foreignSession}/orders"))
            ownerForeign.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Sahip: view yoksa mevcut tam yanıt, varsa istenen görünüm.
        var ownerSessions = await GetJsonAsync(shop.Owner, "/api/panel/sessions");
        foreach (var row in ownerSessions.EnumerateArray()) FieldsOf(row).Should().BeEquivalentTo(OrderSessionFields);
        var ownerOrders = await GetJsonAsync(shop.Owner, sessionOrders);
        foreach (var row in ownerOrders.EnumerateArray()) FieldsOf(row).Should().BeEquivalentTo(FullOrderFields);
        foreach (var row in (await GetJsonAsync(shop.Owner, $"{sessionOrders}?view=reports")).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(ReportOrderFields);
        foreach (var row in (await GetJsonAsync(shop.Owner, "/api/panel/sessions?view=reports")).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(ReportSessionFields);

        // Kargo: yalnız orders; L2'deki dosya L1'e bağlı elemana X'teki gibi gelir.
        // Müşteri bölümü kapalı: müşteri detayına giden kimlik (customerId) yazılmaz; sahipte dolu.
        foreach (var member in new[] { orders, both })
        {
            var shipments = await GetJsonAsync(member.Client, "/api/panel/shipments?status=held");
            shipments.EnumerateArray().Select(s => s.GetProperty("licenseId").GetGuid()).Should().Equal(shop.L2);
            shipments.EnumerateArray().Select(s => s.TryGetProperty("customerId", out _))
                .Should().Equal(false);
        }
        (await GetJsonAsync(shop.Owner, "/api/panel/shipments?status=held")).EnumerateArray()
            .Select(s => s.GetProperty("customerId").GetString()).Should().Equal("c1");

        await ExpectForbiddenAsync(await reports.Client.GetAsync("/api/panel/shipments"));
        await ExpectForbiddenAsync(await none.Client.GetAsync("/api/panel/shipments"));

        // İstatistik: rapor ister; kapalı bölümün sayacı null, açık olanınki X'teki değer.
        await ExpectForbiddenAsync(await orders.Client.GetAsync("/api/panel/stats?range=month"));
        await ExpectForbiddenAsync(await orders.Client.GetAsync("/api/panel/payments"));
        await ExpectForbiddenAsync(await none.Client.GetAsync("/api/panel/stats?range=month"));

        var onlyReports = await GetJsonAsync(reports.Client, "/api/panel/stats?range=month");
        onlyReports.GetProperty("revenue").GetDecimal().Should().Be(100m, "L2'deki satış hesap kapsamında sayılır");
        onlyReports.GetProperty("orderCount").GetInt32().Should().Be(1);
        onlyReports.GetProperty("pendingPaymentCount").ValueKind.Should().Be(JsonValueKind.Null);
        onlyReports.GetProperty("pendingShipmentCount").ValueKind.Should().Be(JsonValueKind.Null);
        onlyReports.GetProperty("activeStreamId").ValueKind.Should().Be(JsonValueKind.Null);

        var withOrders = await GetJsonAsync(both.Client, "/api/panel/stats?range=month");
        withOrders.GetProperty("revenue").GetDecimal().Should().Be(100m);
        withOrders.GetProperty("pendingPaymentCount").ValueKind.Should().Be(JsonValueKind.Null, "ödeme kapalı");
        withOrders.GetProperty("pendingShipmentCount").GetInt32().Should().Be(1);
        withOrders.GetProperty("activeStreamId").GetGuid().Should().Be(shop.ActiveSessionId);

        await SetPermissionsAsync(shop.Owner, reports.Id, PanelSection.Reports, PanelSection.Reports | PanelSection.Payments);
        var withPayments = await GetJsonAsync(reports.Client, "/api/panel/stats?range=month");
        withPayments.GetProperty("pendingPaymentCount").GetInt32().Should().Be(1);
        withPayments.GetProperty("pendingShipmentCount").ValueKind.Should().Be(JsonValueKind.Null);
        withPayments.GetProperty("activeStreamId").ValueKind.Should().Be(JsonValueKind.Null);

        var owner = await GetJsonAsync(shop.Owner, "/api/panel/stats?range=month");
        owner.GetProperty("revenue").GetDecimal().Should().Be(100m);
        owner.GetProperty("pendingPaymentCount").GetInt32().Should().Be(1);
        owner.GetProperty("pendingShipmentCount").GetInt32().Should().Be(1);
        owner.GetProperty("activeStreamId").GetGuid().Should().Be(shop.ActiveSessionId);
    }

    /// <summary>
    /// Yalnız <c>customers</c> kalkınca sipariş ayrıntısı ve CSV verisi aynı oturumla okunmaya devam eder; ikisinde de
    /// <c>customerId</c> yoktur. Müşteri açıkken yalnız sipariş görünümü kimliği taşır. Yalnız sipariş ve yalnız
    /// raporla da kendi okumaları çalışır. Boş istatistikte de kapalı sayaç null kalır.
    /// </summary>
    [Fact]
    public async Task MusterilerKapali_SiparisVeCsvBirbirindenBagimsiz()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var sessionOrders = $"/api/panel/sessions/{shop.SessionId}/orders";

        var three = PanelSection.Orders | PanelSection.Reports | PanelSection.Customers;
        var member = await InviteAsync(factory, shop.Owner, three);

        var withCustomer = await GetJsonAsync(member.Client, $"{sessionOrders}?view=orders");
        foreach (var row in withCustomer.EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(OrderViewWithCustomerFields);
        withCustomer.EnumerateArray().Select(r => r.GetProperty("customerId").GetString()).Should().Contain("c1");
        foreach (var row in (await GetJsonAsync(member.Client, $"{sessionOrders}?view=reports")).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(ReportOrderFields, "rapor müşteri açıkken de kimlik taşımaz");
        // Kargo dosyası da müşteri açıkken kimliği taşır.
        (await GetJsonAsync(member.Client, "/api/panel/shipments")).EnumerateArray()
            .Select(s => s.GetProperty("customerId").GetString()).Should().Equal("c1");

        await SetPermissionsAsync(shop.Owner, member.Id, three, PanelSection.Orders | PanelSection.Reports);
        // Aynı jetonla sonraki istekte kimlik yok; dosya ve tutar yine okunur.
        using (var shipmentsResp = await member.Client.GetAsync("/api/panel/shipments"))
        {
            var raw = await shipmentsResp.Content.ReadAsStringAsync();
            shipmentsResp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            raw.Should().NotContain("\"customerId\"").And.NotContain("\"c1\"");
            JsonSerializer.Deserialize<JsonElement>(raw, Web).GetArrayLength().Should().Be(1);
        }
        foreach (var view in new[] { "orders", "reports" })
        {
            using var resp = await member.Client.GetAsync($"{sessionOrders}?view={view}");
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            raw.Should().NotContain("\"customerId\"");
            JsonSerializer.Deserialize<JsonElement>(raw, Web).GetArrayLength().Should().Be(4);
        }

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Orders | PanelSection.Reports, PanelSection.Orders);
        foreach (var row in (await GetJsonAsync(member.Client, $"{sessionOrders}?view=orders")).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(OrderViewFields);
        (await GetJsonAsync(member.Client, "/api/panel/sessions?view=orders")).GetArrayLength().Should().Be(2);

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Orders, PanelSection.Reports);
        foreach (var row in (await GetJsonAsync(member.Client, $"{sessionOrders}?view=reports")).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(ReportOrderFields);
        (await GetJsonAsync(member.Client, "/api/panel/sessions?view=reports")).GetArrayLength().Should().Be(2);

        // Hiç kaydı olmayan hesap: kapalı sayaç yine null, sahipte sıfır.
        var (emptyOwner, emptyCustomer, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        await AddLicenseAsync(factory, emptyCustomer, DateTimeOffset.UtcNow.AddDays(-1));
        var lone = await InviteAsync(factory, emptyOwner, PanelSection.Reports);
        var empty = await GetJsonAsync(lone.Client, "/api/panel/stats?range=today");
        empty.GetProperty("orderCount").GetInt32().Should().Be(0);
        empty.GetProperty("pendingPaymentCount").ValueKind.Should().Be(JsonValueKind.Null);
        empty.GetProperty("pendingShipmentCount").ValueKind.Should().Be(JsonValueKind.Null);
        var emptyAsOwner = await GetJsonAsync(emptyOwner, "/api/panel/stats?range=today");
        emptyAsOwner.GetProperty("pendingPaymentCount").GetInt32().Should().Be(0);
        emptyAsOwner.GetProperty("pendingShipmentCount").GetInt32().Should().Be(0);
    }

    /// <summary>
    /// Sipariş görünümünde <c>platforms</c> her satırda metindir (boş platformlu yayında da). Sipariş izni kalkınca
    /// iki GET'te sipariş görünümü 403, rapor görünümü 200; rapor izni kalkınca tersi. Eksik, geçersiz veya tekrarlı
    /// <c>view</c> 400. Sahip ve kutucukları açılmamış lisansın elemanı <c>view</c> olmadan mevcut yanıtı alır.
    /// </summary>
    [Fact]
    public async Task SiparisGorunumu_KapanincaPlatformsKaybolmaz()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        string[] paths = ["/api/panel/sessions", $"/api/panel/sessions/{shop.SessionId}/orders"];

        var both = PanelSection.Orders | PanelSection.Reports;
        var member = await InviteAsync(factory, shop.Owner, both);

        var list = await GetJsonAsync(member.Client, "/api/panel/sessions?view=orders");
        list.GetArrayLength().Should().Be(2);
        foreach (var row in list.EnumerateArray())
            row.GetProperty("platforms").ValueKind.Should().Be(JsonValueKind.String);
        Single(list, shop.ActiveSessionId).GetProperty("platforms").GetString().Should().BeEmpty();

        await SetPermissionsAsync(shop.Owner, member.Id, both, PanelSection.Reports);
        foreach (var path in paths)
        {
            await ExpectForbiddenAsync(await member.Client.GetAsync($"{path}?view=orders"));
            (await GetJsonAsync(member.Client, $"{path}?view=reports")).ValueKind.Should().Be(JsonValueKind.Array);
        }

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Reports, PanelSection.Orders);
        foreach (var path in paths)
        {
            await ExpectForbiddenAsync(await member.Client.GetAsync($"{path}?view=reports"));
            (await GetJsonAsync(member.Client, $"{path}?view=orders")).ValueKind.Should().Be(JsonValueKind.Array);
        }

        // Eksik, geçersiz veya tekrarlı görünüm: izinli uçta 400, hiçbir gövde dönmez.
        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Orders, both);
        string[] badQueries =
            ["", "?view=", "?view=catalog", "?view=Orders", "?view=orders,reports", "?view=all",
             "?view=orders&view=orders", "?view=orders&view=reports", "?view=returns"];
        foreach (var path in paths)
        foreach (var query in badQueries)
        {
            using var resp = await member.Client.GetAsync(path + query);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, path + query);
            (await TitleAsync(resp)).Should().Be(PanelAccess.InvalidViewTitle, path + query);
        }

        // Sahip: view yoksa mevcut tam yanıt; bozuk view 400.
        foreach (var row in (await GetJsonAsync(shop.Owner, paths[1])).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(FullOrderFields);
        using (var ownerBad = await shop.Owner.GetAsync($"{paths[0]}?view=orders&view=reports"))
            ownerBad.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Kutucukları açılmamış lisansın elemanı (eski panel, başlıksız): view olmadan mevcut yanıt sürer.
        var (_, legacyCustomer, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var legacyLicense = await AddLicenseAsync(factory, legacyCustomer, DateTimeOffset.UtcNow.AddDays(-1));
        var legacySession = await SeedSessionAsync(factory, legacyLicense, "instagram", ended: true);
        using var legacy = await SeedLegacyOperatorAsync(factory, legacyLicense, PanelSection.All);
        foreach (var row in (await GetJsonAsync(legacy, "/api/panel/sessions")).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(OrderSessionFields);
        foreach (var row in (await GetJsonAsync(legacy, $"/api/panel/sessions/{legacySession}/orders")).EnumerateArray())
            FieldsOf(row).Should().BeEquivalentTo(FullOrderFields);
    }

    // ---- kurulum ----

    private static async Task<Shop> OpenShopAsync(ApiFactory factory)
    {
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var l1 = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-2));
        var l2 = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        var sessionId = await SeedSessionAsync(factory, l2, "instagram,tiktok", ended: true);
        var activeId = await SeedSessionAsync(factory, l2, "", ended: false, withOrders: false);

        using var scope2 = factory.Services.CreateScope();
        var db = scope2.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(), LicenseId = l2, PayerName = "Ödeyen", Amount = 100m, PaidAt = now,
            ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Pending, CreatedAt = now, UpdatedAt = now,
        });
        db.Shipments.Add(new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = l2, CustomerId = "c1", Status = ShipmentStatus.Held,
            CumulativeAmount = 100m, CreatedAt = now, HeldAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();

        return new Shop(owner, customerId, l1, l2, sessionId, activeId);
    }

    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset issuedAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = issuedAt, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>
    /// Ayın içinde kalan yayın: geçerli bir satış (100), iptal edilmiş (gerekçeli), kargo ücreti ve onaysız yedek.
    /// Tarih ay başıyla şimdinin ortası: "month" aralığı her saatte onu içerir.
    /// </summary>
    private static async Task<Guid> SeedSessionAsync(
        ApiFactory factory, Guid licenseId, string platforms, bool ended, bool withOrders = true)
    {
        var trNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3));
        var monthStart = new DateTimeOffset(trNow.Year, trNow.Month, 1, 0, 0, 0, trNow.Offset);
        var at = (monthStart + (trNow - monthStart) / 2).ToUniversalTime();
        var now = DateTimeOffset.UtcNow;
        var sessionId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.StreamSessions.Add(new StreamSession
        {
            Id = sessionId, LicenseId = licenseId, Title = "Yayın", StartedAt = at,
            EndedAt = ended ? at.AddMinutes(30) : null, Platforms = platforms, UpdatedAt = now,
        });
        if (withOrders)
        {
            db.Orders.AddRange(
                NewOrder(licenseId, sessionId, "c1", 100m, at, printed: true),
                NewOrder(licenseId, sessionId, "c2", 50m, at.AddSeconds(1), cancelReason: "vazgeçti"),
                NewOrder(licenseId, sessionId, "c1", 30m, at.AddSeconds(2), shippingFee: true),
                NewOrder(licenseId, sessionId, "c3", 70m, at.AddSeconds(3), tentative: true));
        }

        await db.SaveChangesAsync();
        return sessionId;
    }

    private static Order NewOrder(
        Guid licenseId, Guid sessionId, string customerId, decimal price, DateTimeOffset at,
        bool printed = false, string? cancelReason = null, bool shippingFee = false, bool tentative = false) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, SessionId = sessionId, CustomerId = customerId,
        Platform = "instagram", Username = "@izleyici", DisplayName = "İzleyici", MessageText = "x",
        Code = "K1", Price = price, AddedAt = at, PrintedAt = printed ? at : null,
        CancelledAt = cancelReason is null ? null : at, CancelReason = cancelReason,
        IsShippingFee = shippingFee, IsTentativeBackup = tentative, UpdatedAt = at,
    };

    /// <summary>
    /// Yabancı hesap: kendi yayını ve (kirli veri senaryosu) bizim yayın kimliğimizi taşıyan bir siparişi var.
    /// </summary>
    private static async Task<Guid> SeedForeignAccountAsync(ApiFactory factory, Guid ourSessionId)
    {
        var (_, strangerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignLicense = await AddLicenseAsync(factory, strangerId, DateTimeOffset.UtcNow.AddDays(-3));
        var foreignSession = await SeedSessionAsync(factory, foreignLicense, "tiktok", ended: true);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Orders.Add(NewOrder(foreignLicense, ourSessionId, "cx", 9999m, DateTimeOffset.UtcNow, printed: true));
        await db.SaveChangesAsync();
        return foreignSession;
    }

    private static async Task ExpectBoundToAsync(ApiFactory factory, Guid licenseId, params Guid[] operatorIds)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var bound = await db.OperatorUsers.Where(o => operatorIds.Contains(o.Id)).Select(o => o.LicenseId).ToListAsync();
        bound.Should().HaveCount(operatorIds.Length).And.OnlyContain(id => id == licenseId);
    }

    /// <summary>Davetle açık seçim: lisansın kutucukları açılır, eleman güncel panel başlığıyla giriş yapar.</summary>
    private static async Task<Member> InviteAsync(ApiFactory factory, HttpClient owner, PanelSection sections)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var invite = await owner.PostAsJsonAsync("/api/panel/operators",
            new { email, name = "Ekip", password, role = OperatorRoles.Staff, permissions = PanelSections.Keys(sections) });
        var raw = await invite.Content.ReadAsStringAsync();
        invite.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        var id = JsonSerializer.Deserialize<OperatorBody>(raw, Web)!.Id;

        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Member(id, client);
    }

    /// <summary>Göçte maskesi yazılmış ama lisansı henüz açılmamış eleman; eski panel gibi başlıksız giriş yapar.</summary>
    private static async Task<HttpClient> SeedLegacyOperatorAsync(ApiFactory factory, Guid licenseId, PanelSection mask)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = "Ekip",
                PasswordHash = hasher.Hash(password), Role = OperatorRoles.Staff, SectionMask = (int)mask,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            (await db.Licenses.Where(l => l.Id == licenseId).Select(l => l.OperatorSectionsEnabledAt).SingleAsync())
                .Should().BeNull();
        }

        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task SetPermissionsAsync(
        HttpClient owner, Guid operatorId, PanelSection expected, PanelSection permissions)
    {
        using var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{operatorId}/permissions", new
        {
            permissions = PanelSections.Keys(permissions),
            expectedPermissions = PanelSections.Keys(expected),
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    // ---- yanıt ----

    private static JsonElement Single(JsonElement rows, Guid id)
        => rows.EnumerateArray().Should().ContainSingle(r => r.GetProperty("id").GetGuid() == id).Subject;

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var resp = await client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {raw}");
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    private static IEnumerable<string> FieldsOf(JsonElement element)
        => element.EnumerateObject().Select(p => p.Name).ToList();

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    private static async Task ExpectForbiddenAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{resp.RequestMessage?.RequestUri}: {raw}");
            (await TitleAsync(resp)).Should().Be(PanelAccessFilter.SectionForbiddenTitle);
        }
    }
}
