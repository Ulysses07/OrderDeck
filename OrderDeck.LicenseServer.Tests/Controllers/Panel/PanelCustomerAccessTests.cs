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
/// Y13: genel arama ve müşteri kartı <c>customers</c> ister; içlerindeki bağlı veriler yalnız kendi bölümü de açıksa
/// döner. Aramada <c>Orders</c> <c>orders</c>, <c>Payments</c> <c>payments</c> ister; kapalıysa boş dizi. Kartta son
/// siparişler ve aktif kargolar <c>orders</c> ister; kapalıysa boş dizi, kargo sayacı null — müşterinin kendi özeti
/// (sipariş sayısı, ciro, tarihler, bakiye bağı) kalır. Kapsam stok öncesiyle (X) aynıdır: hesabın bütün lisansları,
/// bakiye ve müşteri kimliği kaydın kendi lisansında. Aynı isimli yabancı hesabın satırı hiçbir yanıtta görünmez ve
/// hiçbir yazma ona dokunmaz. Projeksiyonların SQL çevirisi InMemory'de kanıtlanamaz: gerçek SQL Server.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelCustomerAccessTests(SqlServerContainerFixture sql)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly string[] CardFields =
    [
        "customerId", "displayName", "username", "platform", "orderCount", "totalRevenue", "activeShipmentCount",
        "firstOrderAt", "lastOrderAt", "recentOrders", "activeShipments", "wpfCustomerProjectionId", "handle",
        "identities", "usernameFix",
    ];

    private sealed record Member(Guid Id, HttpClient Client);
    private sealed record OperatorBody(Guid Id);
    private sealed record LoginBody(string Token);

    /// <summary>
    /// L1 ilk lisans (eleman buna bağlanır), L2 sonraki. Aranan müşteri (<see cref="Canonical"/>), kopyası, siparişleri,
    /// kargosu ve dekontu L2'de; siparişsiz kayıtlı müşteri (<see cref="L1Customer"/>) L1'de. Yabancı hesapta aynı
    /// kullanıcı adı, sipariş metni ve ödeyen adı var.
    /// </summary>
    private sealed record Shop(
        HttpClient Owner, Guid CustomerId, Guid L1, Guid L2, string Term,
        Guid Canonical, Guid Copy, Guid L1Customer, Guid PaymentId, Guid[] OrderIds,
        HttpClient ForeignOwner, Guid ForeignLicense, Guid ForeignCustomer);

    private sealed class Factory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
    }

    /// <summary>
    /// Üç gruba eşleşen arama. Yalnız <c>customers</c> açık eleman yalnız müşteri satırını alır, sipariş ve dekont
    /// dizileri boştur. Ek yetkiler tek tek açıldıkça kendi grupları gelir, kapanınca yeniden boş dizi olur. Yalnız
    /// <c>payments</c>, yalnız <c>orders</c> veya ikisi genel aramaya 403 alır. Sahip üç grubu alır. Yabancı hesabın
    /// aynı isimli satırları hiçbir grupta yoktur.
    /// </summary>
    [Fact]
    public async Task Arama_MusteriTekBasina_DekontVeSiparisYok()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var search = $"/api/panel/search?q={Uri.EscapeDataString(shop.Term)}";

        var member = await InviteAsync(factory, shop.Owner, PanelSection.Customers);
        await ExpectBoundToAsync(factory, shop.L1, member.Id);

        var onlyCustomers = await GetJsonAsync(member.Client, search);
        ExpectCustomerHit(onlyCustomers, shop);
        onlyCustomers.GetProperty("orders").GetArrayLength().Should().Be(0, "orders kapalı");
        onlyCustomers.GetProperty("payments").GetArrayLength().Should().Be(0, "payments kapalı");

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Customers,
            PanelSection.Customers | PanelSection.Orders);
        var withOrders = await GetJsonAsync(member.Client, search);
        ExpectCustomerHit(withOrders, shop);
        ExpectOrderHits(withOrders, shop);
        withOrders.GetProperty("payments").GetArrayLength().Should().Be(0, "payments kapalı");

        var three = PanelSection.Customers | PanelSection.Orders | PanelSection.Payments;
        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Customers | PanelSection.Orders, three);
        var all = await GetJsonAsync(member.Client, search);
        ExpectCustomerHit(all, shop);
        ExpectOrderHits(all, shop);
        ExpectPaymentHit(all, shop);

        await SetPermissionsAsync(shop.Owner, member.Id, three, PanelSection.Customers | PanelSection.Payments);
        var withPayments = await GetJsonAsync(member.Client, search);
        ExpectCustomerHit(withPayments, shop);
        withPayments.GetProperty("orders").GetArrayLength().Should().Be(0, "orders kapandı");
        ExpectPaymentHit(withPayments, shop);

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Customers | PanelSection.Payments,
            PanelSection.Customers);
        var closed = await GetJsonAsync(member.Client, search);
        ExpectCustomerHit(closed, shop);
        closed.GetProperty("orders").GetArrayLength().Should().Be(0);
        closed.GetProperty("payments").GetArrayLength().Should().Be(0);

        // Sahip üç grubu alır; yabancı hesabın aynı isimli satırları yine yok.
        var owner = await GetJsonAsync(shop.Owner, search);
        ExpectCustomerHit(owner, shop);
        ExpectOrderHits(owner, shop);
        ExpectPaymentHit(owner, shop);

        // Müşteri bölümü olmayan eleman genel aramayı açamaz.
        foreach (var sections in new[]
                 { PanelSection.Payments, PanelSection.Orders, PanelSection.Payments | PanelSection.Orders })
        {
            var other = await InviteAsync(factory, shop.Owner, sections);
            await ExpectForbiddenAsync(await other.Client.GetAsync(search));
        }

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Customers, PanelSection.Orders);
        await ExpectForbiddenAsync(await member.Client.GetAsync(search));
    }

    /// <summary>
    /// Müşteri kartı: <c>orders</c> kapalıyken son siparişler ve aktif kargolar boş, kargo sayacı null; sipariş sayısı,
    /// ciro, tarihler ve bakiye bağı kalır. Sipariş açılınca X'teki tam kart döner. Kopya Id'si asıl kayda çözülür.
    /// Yabancı hesabın aynı isimli müşterisi eleman ve sahip için 404. Müşteri bölümü olmayan eleman kartı açamaz.
    /// </summary>
    [Fact]
    public async Task Kart_SiparisKapali_MusteriOzetiKalir()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var card = $"/api/panel/customers/{shop.Canonical:N}";

        var member = await InviteAsync(factory, shop.Owner, PanelSection.Customers);
        await ExpectBoundToAsync(factory, shop.L1, member.Id);

        foreach (var path in new[] { card, $"/api/panel/customers/{shop.Copy:N}" })
        {
            using var resp = await member.Client.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            var body = JsonSerializer.Deserialize<JsonElement>(raw, Web);
            FieldsOf(body).Should().BeEquivalentTo(CardFields);
            body.GetProperty("customerId").GetString().Should().Be(shop.Canonical.ToString("N"), "kopya asıl kayda çözülür");
            body.GetProperty("orderCount").GetInt32().Should().Be(1, "müşterinin kendi özeti kalır");
            body.GetProperty("totalRevenue").GetDecimal().Should().Be(100m);
            body.GetProperty("wpfCustomerProjectionId").GetGuid().Should().Be(shop.Canonical);
            body.GetProperty("recentOrders").GetArrayLength().Should().Be(0, "orders kapalı");
            body.GetProperty("activeShipments").GetArrayLength().Should().Be(0, "orders kapalı");
            body.GetProperty("activeShipmentCount").ValueKind.Should().Be(JsonValueKind.Null, "kapalı sayaç sıfır değil");
            raw.Should().NotContain(shop.Term + " kolye", "sipariş metni karta girmez");
        }

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Customers,
            PanelSection.Customers | PanelSection.Orders);
        ExpectFullCard(await GetJsonAsync(member.Client, card), shop);
        ExpectFullCard(await GetJsonAsync(shop.Owner, card), shop);

        // Yabancı hesabın aynı isimli müşterisi: eleman ve sahip için 404.
        foreach (var client in new[] { member.Client, shop.Owner })
        {
            using var foreign = await client.GetAsync($"/api/panel/customers/{shop.ForeignCustomer:N}");
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        var ordersOnly = await InviteAsync(factory, shop.Owner, PanelSection.Orders);
        await ExpectForbiddenAsync(await ordersOnly.Client.GetAsync(card));
    }

    /// <summary>
    /// L1'e bağlı eleman L2'deki müşteriyi X'teki gibi bulur: liste imleci hesabın iki lisansını sırayla verir, bakiye
    /// okuma ve yazmaları kopya Id'siyle de asıl kaydın kendi lisansında (L2) çalışır. Aynı isimli yabancı hesabın
    /// müşterisinde ve hareketinde okuma ve dört yazma 404; yabancı lisansta yan etki sıfır.
    /// </summary>
    [Fact]
    public async Task Musteri_L2KaydiImlecVeBakiye_YabanciHesapEtkisiz()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var member = await InviteAsync(factory, shop.Owner, PanelSection.Customers);
        await ExpectBoundToAsync(factory, shop.L1, member.Id);

        // Liste imleci: L2'nin siparişli müşterisi, sonra L1'in siparişsiz müşterisi; yabancı yok.
        var first = await GetJsonAsync(member.Client, "/api/panel/customers?limit=1");
        first.GetProperty("customers").EnumerateArray().Select(c => c.GetProperty("id").GetString())
            .Should().Equal(shop.Canonical.ToString("N"));
        var cursor = first.GetProperty("nextCursor").GetString();
        cursor.Should().NotBeNullOrEmpty();
        var second = await GetJsonAsync(member.Client,
            $"/api/panel/customers?limit=1&cursor={Uri.EscapeDataString(cursor!)}");
        second.GetProperty("customers").EnumerateArray().Select(c => c.GetProperty("id").GetString())
            .Should().Equal(shop.L1Customer.ToString("N"));
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);

        // Bakiye: kopya Id'siyle okuma ve yazma asıl kaydın L2 satırına.
        var balancePath = $"/api/panel/customers/{shop.Copy}/balance";
        var initial = await GetJsonAsync(member.Client, balancePath);
        initial.GetProperty("balance").GetProperty("licenseId").GetGuid().Should().Be(shop.L2);

        await ExpectOkAsync(await member.Client.PostAsJsonAsync($"{balancePath}/refund-full",
            new { amount = 300m, reason = "Hatalı ürün" }));
        await ExpectOkAsync(await member.Client.PostAsJsonAsync($"{balancePath}/refund-net",
            new { originalAmount = 200m, shippingDeducted = 50m, reason = "İade" }));
        await ExpectOkAsync(await member.Client.PostAsJsonAsync(
            $"/api/panel/customers/{shop.Canonical}/balance/manual-adjustment",
            new { amount = 25m, reason = "Elle düzeltme" }));

        var details = await GetJsonAsync(member.Client, balancePath);
        details.GetProperty("balance").GetProperty("balance").GetDecimal().Should().Be(475m);
        var refund = details.GetProperty("transactions").EnumerateArray()
            .Single(t => t.GetProperty("kind").GetString() == "refund-full").GetProperty("id").GetGuid();
        await ExpectOkAsync(await member.Client.PostAsync($"{balancePath}/transactions/{refund}/reverse", null));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.CustomerBalances.SingleAsync(b => b.WpfCustomerId == shop.Canonical))
                .Should().Match<CustomerBalance>(b => b.LicenseId == shop.L2 && b.Balance == 175m);
            (await db.CustomerBalances.AnyAsync(b => b.WpfCustomerId == shop.Copy)).Should().BeFalse();
            var ours = await db.CustomerBalanceTransactions.Where(t => t.WpfCustomerId == shop.Canonical).ToListAsync();
            ours.Should().HaveCount(4).And.OnlyContain(t => t.LicenseId == shop.L2 && t.CreatedByCustomerId == shop.CustomerId);
        }

        // Yabancı hesap: kendi sahibi bir hareket açar; bizim elemanımızın okuma ve yazmaları 404, etkisi sıfır.
        await ExpectOkAsync(await shop.ForeignOwner.PostAsJsonAsync(
            $"/api/panel/customers/{shop.ForeignCustomer}/balance/refund-full", new { amount = 80m, reason = "x" }));
        Guid foreignTx;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            foreignTx = await db.CustomerBalanceTransactions
                .Where(t => t.LicenseId == shop.ForeignLicense).Select(t => t.Id).SingleAsync();
        }

        var foreignPath = $"/api/panel/customers/{shop.ForeignCustomer}/balance";
        foreach (var client in new[] { member.Client, shop.Owner })
        {
            await ExpectNotFoundAsync(await client.GetAsync(foreignPath));
            await ExpectNotFoundAsync(await client.PostAsJsonAsync($"{foreignPath}/refund-full",
                new { amount = 10m, reason = "x" }));
            await ExpectNotFoundAsync(await client.PostAsJsonAsync($"{foreignPath}/refund-net",
                new { originalAmount = 10m, shippingDeducted = 1m, reason = "x" }));
            await ExpectNotFoundAsync(await client.PostAsJsonAsync($"{foreignPath}/manual-adjustment",
                new { amount = -10m, reason = "x" }));
            await ExpectNotFoundAsync(await client.PostAsync($"{foreignPath}/transactions/{foreignTx}/reverse", null));
            await ExpectNotFoundAsync(await client.PostAsync($"{balancePath}/transactions/{foreignTx}/reverse", null));
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.CustomerBalanceTransactions.CountAsync(t => t.LicenseId == shop.ForeignLicense)).Should().Be(1);
            (await db.CustomerBalances.SingleAsync(b => b.LicenseId == shop.ForeignLicense)).Balance.Should().Be(80m);
            (await db.CustomerBalanceTransactions.CountAsync(t => t.WpfCustomerId == shop.Canonical)).Should().Be(4);
        }

        // Müşteri bölümü kapanınca bakiye okuması da kapanır.
        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Customers, PanelSection.Orders);
        await ExpectForbiddenAsync(await member.Client.GetAsync(balancePath));
    }

    // ---- kurulum ----

    private static async Task<Shop> OpenShopAsync(ApiFactory factory)
    {
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();

        var term = $"zq{Guid.NewGuid():N}"[..10];
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var l1 = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-2));
        var l2 = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        var (canonical, copy, paymentId, orderIds) = await SeedCustomerAsync(factory, l2, term);
        var l1Customer = await AddProjectionAsync(factory, l1, $"@ilk{Guid.NewGuid():N}"[..12]);

        var (foreignOwner, foreignAccount, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignLicense = await AddLicenseAsync(factory, foreignAccount, DateTimeOffset.UtcNow.AddDays(-3));
        var (foreignCustomer, _, _, _) = await SeedCustomerAsync(factory, foreignLicense, term);

        return new Shop(owner, customerId, l1, l2, term, canonical, copy, l1Customer, paymentId, orderIds,
            foreignOwner, foreignLicense, foreignCustomer);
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

    private static async Task<Guid> AddProjectionAsync(
        ApiFactory factory, Guid licenseId, string username, Guid? mergedInto = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var id = Guid.NewGuid();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = id, LicenseId = licenseId, Platform = "instagram", Username = username,
            MergedIntoId = mergedInto, UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Aranan müşteri: asıl kayıt + kopyası, biri basılmış (100) biri iptal iki sipariş (metin aranan sözcüğü taşır),
    /// bekleyen kargo ve ödeyen adı aranan sözcüğü taşıyan bekleyen dekont.
    /// </summary>
    private static async Task<(Guid Canonical, Guid Copy, Guid PaymentId, Guid[] OrderIds)> SeedCustomerAsync(
        ApiFactory factory, Guid licenseId, string term)
    {
        var canonical = await AddProjectionAsync(factory, licenseId, $"@{term}");
        var copy = await AddProjectionAsync(factory, licenseId, $"@k{Guid.NewGuid():N}"[..12], canonical);
        var hex = canonical.ToString("N");
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var now = DateTimeOffset.UtcNow;

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var orders = new[]
        {
            NewOrder(licenseId, hex, term, 100m, at, printed: true),
            NewOrder(licenseId, hex, term, 50m, at.AddSeconds(1), cancelled: true),
        };
        db.Orders.AddRange(orders);
        db.Shipments.Add(new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = hex, Status = ShipmentStatus.Held,
            CumulativeAmount = 100m, CreatedAt = now, HeldAt = now, UpdatedAt = now,
        });
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, PayerName = $"{term} ödeyen", Amount = 100m, PaidAt = now,
            ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Pending, CreatedAt = now, UpdatedAt = now,
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return (canonical, copy, payment.Id, orders.Select(o => o.Id).ToArray());
    }

    private static Order NewOrder(
        Guid licenseId, string customerId, string term, decimal price, DateTimeOffset at,
        bool printed = false, bool cancelled = false) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customerId,
        Platform = "instagram", Username = $"@{term}", DisplayName = "İzleyici", MessageText = $"{term} kolye",
        Price = price, AddedAt = at, PrintedAt = printed ? at : null, CancelledAt = cancelled ? at : null,
        UpdatedAt = at,
    };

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

    private static void ExpectCustomerHit(JsonElement result, Shop shop)
    {
        var hit = result.GetProperty("customers").EnumerateArray().Should().ContainSingle(
            "aynı isimli yabancı müşteri gelmez").Subject;
        hit.GetProperty("customerId").GetString().Should().Be(shop.Canonical.ToString("N"));
        hit.GetProperty("username").GetString().Should().Be($"@{shop.Term}");
    }

    private static void ExpectOrderHits(JsonElement result, Shop shop)
        => result.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetGuid())
            .Should().BeEquivalentTo(shop.OrderIds, "yalnız hesabın siparişleri; yabancı aynı metinli sipariş yok");

    private static void ExpectPaymentHit(JsonElement result, Shop shop)
        => result.GetProperty("payments").EnumerateArray().Select(p => p.GetProperty("id").GetGuid())
            .Should().Equal(shop.PaymentId);

    private static void ExpectFullCard(JsonElement body, Shop shop)
    {
        FieldsOf(body).Should().BeEquivalentTo(CardFields);
        body.GetProperty("orderCount").GetInt32().Should().Be(1);
        body.GetProperty("totalRevenue").GetDecimal().Should().Be(100m);
        body.GetProperty("recentOrders").EnumerateArray().Select(o => o.GetProperty("id").GetGuid())
            .Should().BeEquivalentTo(shop.OrderIds);
        body.GetProperty("activeShipments").GetArrayLength().Should().Be(1);
        body.GetProperty("activeShipmentCount").GetInt32().Should().Be(1);
        body.GetProperty("wpfCustomerProjectionId").GetGuid().Should().Be(shop.Canonical);
    }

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

    private static async Task ExpectOkAsync(HttpResponseMessage resp)
    {
        using (resp)
            resp.StatusCode.Should().Be(HttpStatusCode.OK,
                $"{resp.RequestMessage?.RequestUri}: {await resp.Content.ReadAsStringAsync()}");
    }

    private static async Task ExpectNotFoundAsync(HttpResponseMessage resp)
    {
        using (resp)
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound,
                $"{resp.RequestMessage?.RequestUri}: {await resp.Content.ReadAsStringAsync()}");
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
