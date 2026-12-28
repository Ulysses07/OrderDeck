using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;

namespace OrderDeck.LicenseServer.Tests.Auth;

public partial class StockStaffScopeTests
{
    [Theory]
    [InlineData(OperatorRoles.Staff)]
    [InlineData(OperatorRoles.Stock)]
    public async Task WpfStok_IkiLisans_YalnizSahip(string role)
    {
        var (owner, login, a, b) = await SeedTwoLicensesAsync(role);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var entries = await db.StockMovements.Where(m => m.ProductId == a || m.ProductId == b)
            .ToDictionaryAsync(m => m.ProductId);
        // WPF son 60 saniyeyi okumaz. İki test girişini de ufkun gerisine al.
        foreach (var entry in entries.Values)
            entry.CreatedAt = entry.OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        await db.SaveChangesAsync();
        entries[a].LicenseId.Should().NotBe(entries[b].LicenseId);

        static string Url(Guid licenseId) => $"/api/v1/licenses/{licenseId}/stock/balances/since";

        async Task AssertOwnerAsync(StockMovement entry, int quantity)
        {
            using var response = await owner.GetAsync(Url(entry.LicenseId));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var page = await response.Content.ReadFromJsonAsync<JsonElement>();
            page.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                "balances", "cursorCreatedAt", "cursorId", "hasMore");
            page.GetProperty("cursorCreatedAt").GetDateTimeOffset().Should().Be(entry.CreatedAt);
            page.GetProperty("cursorId").GetGuid().Should().Be(entry.Id);
            page.GetProperty("hasMore").GetBoolean().Should().BeFalse();
            var row = page.GetProperty("balances").EnumerateArray().Single();
            row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                "productId", "productVariantId", "quantity");
            row.GetProperty("productId").GetGuid().Should().Be(entry.ProductId);
            row.GetProperty("productVariantId").ValueKind.Should().Be(JsonValueKind.Null);
            row.GetProperty("quantity").GetInt32().Should().Be(quantity);
        }

        await AssertOwnerAsync(entries[a], 7);
        await AssertOwnerAsync(entries[b], 3);
        var other = await SalesCommandTestKit.CreateAsync(_factory);
        (await owner.GetAsync(Url(other.LicenseId))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        async Task AssertForbiddenAsync(HttpClient client, string session)
        {
            await AssertOnlyProductAsync(client, b, 3);
            foreach (var productId in new[] { a, b })
            {
                using var response = await client.GetAsync(Url(entries[productId].LicenseId));
                response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
                    "{0} ({1}) WPF üzerinden {2} lisansının stoklarını okuyamaz", role, session, productId == a ? "A" : "B");
            }
        }

        using var checks = new AssertionScope();
        using var before = WithAccess(login.Token);
        await AssertForbiddenAsync(before, "giriş");
        if (role == OperatorRoles.Staff)
        {
            using var legacy = WithModifiedClaims(login.Token, p => p.Remove(TenantClaims.OperatorRole));
            await AssertForbiddenAsync(legacy, "rolsüz");
        }
        using var after = WithAccess((await RefreshAsync(login)).Token);
        await AssertForbiddenAsync(after, "yenileme");
    }

    private sealed record DesktopRequest(
        string Method, string Path, HttpStatusCode OwnerStatus, object? Body = null, Guid? LicenseId = null);

    // Aynı cihazla etkinleştir, doğrula, canlılığı bildir ve yuvayı boşalt.
    private static readonly (string Path, HttpStatusCode OwnerStatus)[] LicenseKeyActions =
    [
        ("activate", HttpStatusCode.Created),
        ("validate", HttpStatusCode.OK),
        ("heartbeat", HttpStatusCode.OK),
        ("deactivate", HttpStatusCode.NoContent),
    ];

    [Fact]
    public async Task LisansAnahtarliUclar_OperatoruModelBaglamadanOnceReddeder()
    {
        using var owner = await SeedOwnerAsync();
        var login = await LoginOperatorAsync(owner, OperatorRoles.Staff);
        using var staff = WithAccess(login.Token);
        using var legacy = WithModifiedClaims(login.Token, p => p.Remove(TenantClaims.OperatorRole));
        using var stock = await OperatorClientAsync(owner, OperatorRoles.Stock);
        using var anonymous = _factory.CreateClient();

        using var checks = new AssertionScope();
        foreach (var (path, _) in LicenseKeyActions)
        {
            async Task CheckAsync(HttpClient client, string role, HttpStatusCode expected)
            {
                // Bozuk JSON yalnız yetkili istemcide gövde doğrulamasına ulaşmalı.
                using var invalid = new StringContent("{", null, "application/json");
                using var response = await client.PostAsync($"/api/v1/licenses/{path}", invalid);
                response.StatusCode.Should().Be(expected, "POST {0} ({1})", path, role);
            }

            await CheckAsync(owner, OperatorRoles.Owner, HttpStatusCode.BadRequest);
            await CheckAsync(anonymous, "oturumsuz", HttpStatusCode.Unauthorized);
            await CheckAsync(staff, OperatorRoles.Staff, HttpStatusCode.Forbidden);
            await CheckAsync(stock, OperatorRoles.Stock, HttpStatusCode.Forbidden);
            await CheckAsync(legacy, "rolsüz", HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task MasaustuUclari_OperatoreKapali()
    {
        var kit = await SalesCommandTestKit.CreateAsync(_factory, SalesSyncMode.Off);
        using var owner = kit.Client;
        var login = await LoginOperatorAsync(owner, OperatorRoles.Staff);
        using var staff = WithAccess(login.Token);
        using var legacy = WithModifiedClaims(login.Token, p => p.Remove(TenantClaims.OperatorRole));
        using var stock = await OperatorClientAsync(owner, OperatorRoles.Stock);
        using var anonymous = _factory.CreateClient();
        // Y08: dokuz bölümü açık eleman ve rolsüz eski jeton da masaüstü uçlarına giremez.
        (await kit.ReadDbAsync(db => db.OperatorUsers.Where(o => o.Id == login.OperatorId).Select(o => o.SectionMask)
            .SingleAsync())).Should().Be((int)PanelSection.All);
        var replicaId = kit.ReplicaId;
        // İki değişiklik akışı MIN_ACTIVE_ROWVERSION() kullanır. InMemory'de
        // sahibin bilinmeyen lisans için SQL'e varmadan aldığı 404'ü sına.
        var missingLicense = Guid.NewGuid();

        // Sahipte mevcut sonucu sabitle. Boş paketler eşitlemeye, eksik alanlar
        // doğrulamaya ulaşır. Operatör her ikisinden de önce reddedilmeli.
        DesktopRequest[] requests =
        [
            new("GET", "catalog/products", HttpStatusCode.OK),
            new("GET", "catalog/categories", HttpStatusCode.OK),
            new("GET", "customer-balance/preview", HttpStatusCode.OK),
            new("GET", "customer-balance/scope", HttpStatusCode.BadRequest),
            new("GET", "customer-balance/transactions/{transactionId:guid}", HttpStatusCode.NotFound),
            new("POST", "customer-balance/apply", HttpStatusCode.BadRequest),
            new("POST", "customer-balance/transactions/{transactionId:guid}/reverse", HttpStatusCode.NotFound),
            new("POST", "orders/sync", HttpStatusCode.OK, new { orders = Array.Empty<object>() }),
            new("POST", "payment-account", HttpStatusCode.NoContent),
            new("GET", "payment-requests", HttpStatusCode.BadRequest),
            new("POST", "payment-requests/begin", HttpStatusCode.BadRequest),
            new("POST", "payment-requests/{recordId:guid}/finish", HttpStatusCode.BadRequest),
            new("POST", "payment-requests/backfill", HttpStatusCode.BadRequest),
            new("GET", "payments/since", HttpStatusCode.OK),
            new("POST", "payments/sync", HttpStatusCode.OK, new { payments = Array.Empty<object>() }),
            new("POST", "sales/hello", HttpStatusCode.NoContent, new { replicaId, protocol = 2, seenMode = 0, featureLevel = 1 }),
            new("GET", "sales/state", HttpStatusCode.OK),
            new("GET", "sales/changes", HttpStatusCode.NotFound, LicenseId: missingLicense),
            new("POST", "sales/backfill", HttpStatusCode.OK, new { replicaId, protocol = 2, seenMode = 0 }),
            new("POST", "sales/commands", HttpStatusCode.Conflict, kit.Reprint(Guid.NewGuid(), [Guid.NewGuid()])),
            new("POST", "sales/manual-shipment-candidates", HttpStatusCode.BadRequest),
            new("POST", "sessions/sync", HttpStatusCode.OK, new { sessions = Array.Empty<object>() }),
            new("GET", "shipments/since", HttpStatusCode.OK),
            new("POST", "shipments/sync", HttpStatusCode.OK, new { shipments = Array.Empty<object>() }),
            new("GET", "shipping-settings", HttpStatusCode.OK),
            new("PUT", "shipping-settings", HttpStatusCode.BadRequest),
            new("GET", "sms/balance", HttpStatusCode.OK),
            new("GET", "sms-campaigns", HttpStatusCode.OK),
            new("GET", "sms-campaigns/{campaignId:guid}", HttpStatusCode.NotFound),
            new("POST", "sms-campaigns", HttpStatusCode.BadRequest),
            new("POST", "sms-campaigns/preview", HttpStatusCode.BadRequest),
            new("POST", "sms-revocations", HttpStatusCode.BadRequest),
            new("POST", "sms-revocations/status", HttpStatusCode.BadRequest),
            new("GET", "stock/balances/since", HttpStatusCode.OK),
            new("GET", "whatsapp/approved-templates", HttpStatusCode.ServiceUnavailable),
            new("POST", "whatsapp/send", HttpStatusCode.BadRequest),
            new("GET", "whatsapp-templates", HttpStatusCode.NoContent),
            new("PUT", "whatsapp-templates", HttpStatusCode.BadRequest),
            new("GET", "wpf-customers/since", HttpStatusCode.OK),
            new("GET", "wpf-customers/changes", HttpStatusCode.NotFound, LicenseId: missingLicense),
            new("POST", "wpf-customers/sync", HttpStatusCode.OK, new { customers = Array.Empty<object>() }),
        ];

        // Lisans rotada, gövdede veya sorguda taşınabilir. Kayıtlı tüm
        // yöntem ve rotaları karşılaştır ki yeni bir uç sessizce geçmesin.
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Where(e => Regex.IsMatch(e.RoutePattern.RawText ?? "", "^/?api/v1/licenses(/|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();
        var actual = endpoints.SelectMany(e => e.Metadata.GetRequiredMetadata<IHttpMethodMetadata>()
            .HttpMethods.Select(method => $"{method} {e.RoutePattern.RawText}"));
        var expected = requests.Select(r => $"{r.Method} api/v1/licenses/{{licenseId:guid}}/{r.Path}")
            .Concat(LicenseKeyActions.Select(a => $"POST api/v1/licenses/{a.Path}"));
        actual.Should().BeEquivalentTo(expected);
        var actions = endpoints.Select(e => e.Metadata.GetRequiredMetadata<ControllerActionDescriptor>().MethodInfo);
        actions.Should().NotContain(method => method.IsDefined(typeof(PanelAccessAttribute), true),
            "masaüstü uçlarının hiçbiri panel kuralıyla operatöre açılmaz");

        using var checks = new AssertionScope();
        var licenseKey = await kit.ReadDbAsync(db => db.Licenses.Where(l => l.Id == kit.LicenseId)
            .Select(l => l.LicenseKey).SingleAsync());
        var device = new { licenseKey, hardwareFingerprint = Guid.NewGuid().ToString("N") };
        foreach (var (path, ownerStatus) in LicenseKeyActions)
        {
            async Task CheckAsync(HttpClient client, string role, HttpStatusCode status)
            {
                using var response = await client.PostAsJsonAsync($"/api/v1/licenses/{path}", device);
                response.StatusCode.Should().Be(status, "POST {0} ({1})", path, role);
                if (status == HttpStatusCode.OK)
                {
                    var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                    body.GetProperty("status").GetString().Should().Be("active");
                }
            }

            await CheckAsync(anonymous, "yalnız lisans anahtarı", HttpStatusCode.Unauthorized);
            await CheckAsync(staff, OperatorRoles.Staff, HttpStatusCode.Forbidden);
            await CheckAsync(stock, OperatorRoles.Stock, HttpStatusCode.Forbidden);
            await CheckAsync(legacy, "rolsüz", HttpStatusCode.Forbidden);
            await CheckAsync(owner, OperatorRoles.Owner, ownerStatus);
        }

        foreach (var test in requests)
        {
            var path = Regex.Replace(test.Path, @"\{\w+:guid\}", _ => Guid.NewGuid().ToString());
            async Task CheckAsync(HttpClient client, string role, Guid licenseId, HttpStatusCode expected)
            {
                var url = $"/api/v1/licenses/{licenseId}/{path}";
                using var request = new HttpRequestMessage(new HttpMethod(test.Method), url);
                if (request.Method != HttpMethod.Get)
                    request.Content = JsonContent.Create(test.Body ?? new { });
                using var result = await client.SendAsync(request);
                result.StatusCode.Should().Be(expected, "{0} {1} ({2})", test.Method, test.Path, role);
            }

            await CheckAsync(owner, OperatorRoles.Owner, test.LicenseId ?? kit.LicenseId, test.OwnerStatus);
            await CheckAsync(staff, OperatorRoles.Staff, kit.LicenseId, HttpStatusCode.Forbidden);
            await CheckAsync(stock, OperatorRoles.Stock, kit.LicenseId, HttpStatusCode.Forbidden);
            await CheckAsync(legacy, "rolsüz", kit.LicenseId, HttpStatusCode.Forbidden);
            if (test.LicenseId is { } other)
            {
                await CheckAsync(staff, OperatorRoles.Staff, other, HttpStatusCode.Forbidden);
                await CheckAsync(stock, OperatorRoles.Stock, other, HttpStatusCode.Forbidden);
                await CheckAsync(legacy, "rolsüz", other, HttpStatusCode.Forbidden);
            }
        }
    }
}
