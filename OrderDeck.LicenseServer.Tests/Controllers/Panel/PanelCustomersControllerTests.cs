using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public partial class PanelCustomersControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public PanelCustomersControllerTests(ApiFactory factory) => _factory = factory;

    private sealed record CustomerSummaryDto(
        string CustomerId,
        string? DisplayName,
        string Username,
        string Platform,
        int OrderCount,
        decimal TotalRevenue,
        int ActiveShipmentCount,
        DateTimeOffset? FirstOrderAt,
        DateTimeOffset? LastOrderAt,
        List<RecentOrderDto> RecentOrders,
        List<ShipmentDto> ActiveShipments);

    private sealed record RecentOrderDto(
        Guid Id, Guid? SessionId, string? SessionTitle,
        string MessageText, string? Code, decimal Price,
        DateTimeOffset AddedAt, DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt, bool IsShippingFee);

    private sealed record ShipmentDto(
        Guid Id, string Status, decimal CumulativeAmount,
        DateTimeOffset CreatedAt, DateTimeOffset? HeldAt);

    private async Task<(HttpClient client, Guid licenseId, string customerWpfId)> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var customerWpfId = Guid.NewGuid().ToString("N");
        Guid licenseId;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "LDK-CUST-" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);
        licenseId = license.Id;

        var session = new StreamSession
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            Title = "Test yayını",
            StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
            EndedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Platforms = "youtube",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.StreamSessions.Add(session);

        var now = DateTimeOffset.UtcNow;

        // 3 basılmış order, 1 iptal, 1 kargo ücreti
        db.Orders.AddRange(
            MkOrder(licenseId, session.Id, customerWpfId, "x #1", 100m, addedAt: now.AddMinutes(-10), printedAt: now.AddMinutes(-9)),
            MkOrder(licenseId, session.Id, customerWpfId, "x #2", 200m, addedAt: now.AddMinutes(-8), printedAt: now.AddMinutes(-7)),
            MkOrder(licenseId, session.Id, customerWpfId, "x #3", 150m, addedAt: now.AddMinutes(-6), printedAt: now.AddMinutes(-5)),
            MkOrder(licenseId, session.Id, customerWpfId, "iptal", 999m, addedAt: now.AddMinutes(-4), printedAt: now.AddMinutes(-3), cancelledAt: now.AddMinutes(-2), cancelReason: "iade"),
            MkOrder(licenseId, session.Id, customerWpfId, "kargo", 30m, addedAt: now.AddMinutes(-1), printedAt: now, isShippingFee: true)
        );

        db.Shipments.Add(new Shipment
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            CustomerId = customerWpfId,
            Status = ShipmentStatus.Held,
            CumulativeAmount = 450m,
            CreatedAt = now.AddDays(-1),
            HeldAt = now.AddHours(-2),
            UpdatedAt = now
        });

        await db.SaveChangesAsync();
        return (client, licenseId, customerWpfId);
    }

    private static Order MkOrder(
        Guid licenseId, Guid sessionId, string customerId,
        string text, decimal price,
        DateTimeOffset addedAt, DateTimeOffset? printedAt = null,
        DateTimeOffset? cancelledAt = null, string? cancelReason = null,
        bool isShippingFee = false, bool isTentative = false)
    {
        return new Order
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            SessionId = sessionId,
            CustomerId = customerId,
            Platform = "youtube",
            Username = "ali_veli",
            DisplayName = "Ali Veli",
            MessageText = text,
            Code = null,
            Price = price,
            AddedAt = addedAt,
            PrintedAt = printedAt,
            CancelledAt = cancelledAt,
            CancelReason = cancelReason,
            IsShippingFee = isShippingFee,
            IsBackupPromoted = false,
            IsTentativeBackup = isTentative,
            UpdatedAt = addedAt
        };
    }

    [Fact]
    public async Task Get_returns_customer_aggregate_with_orders_and_shipments()
    {
        var (client, _, customerWpfId) = await SeedAsync();

        var resp = await client.GetAsync($"/api/panel/customers/{customerWpfId}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadFromJsonAsync<CustomerSummaryDto>();
        body.Should().NotBeNull();
        body!.CustomerId.Should().Be(customerWpfId);
        body.DisplayName.Should().Be("Ali Veli");
        body.Username.Should().Be("ali_veli");
        body.Platform.Should().Be("youtube");

        // 3 basılmış real sale (iptal ve kargo dahil değil).
        body.OrderCount.Should().Be(3);
        body.TotalRevenue.Should().Be(450m);

        body.ActiveShipmentCount.Should().Be(1);
        body.ActiveShipments.Should().HaveCount(1);
        body.ActiveShipments[0].Status.Should().Be("held");
        body.ActiveShipments[0].CumulativeAmount.Should().Be(450m);

        // RecentOrders 5 satır içermeli (tüm satırlar — iptal/kargo dahil).
        body.RecentOrders.Should().HaveCount(5);

        // Siparişli müşteride iki tarih de dolu: ilki en eski, sonuncusu en yeni satır (iptal/kargo dahil).
        body.FirstOrderAt.Should().NotBeNull();
        body.LastOrderAt.Should().BeAfter(body.FirstOrderAt!.Value);
    }

    [Fact]
    public async Task Get_404_when_customer_has_no_orders_under_this_license()
    {
        var (client, _, _) = await SeedAsync();
        var resp = await client.GetAsync($"/api/panel/customers/{Guid.NewGuid():N}");
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Get_isolates_tenants_other_license_orders_invisible()
    {
        // İlk customer + müşteri seed
        var (client1, _, customer1WpfId) = await SeedAsync();

        // İkinci ayrı customer + ayrı license + aynı WPF customerId — diğer
        // tenant'ın görmemesi gerek.
        var (client2, customer2AuthId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Licenses.Add(new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-CUST2-" + Guid.NewGuid().ToString("N"),
                CustomerId = customer2AuthId,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            });
            await db.SaveChangesAsync();
        }

        // client1 görmeli
        (await client1.GetAsync($"/api/panel/customers/{customer1WpfId}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // client2 görememeli (kendi license'ında bu WPF customerId yok)
        (await client2.GetAsync($"/api/panel/customers/{customer1WpfId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<(HttpClient client, Guid licenseId)> SeedListAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-MUS-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return (client, license.Id);
    }

    private static Order MakeListOrder(Guid licenseId, string customerId, string platform,
        string username, string? displayName, decimal price,
        DateTimeOffset addedAt, bool printed = true, bool cancelled = false,
        bool isShippingFee = false, bool isTentativeBackup = false)
    {
        return new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId,
            CustomerId = customerId, Platform = platform,
            Username = username, DisplayName = displayName,
            MessageText = "test", Price = price,
            AddedAt = addedAt,
            PrintedAt = printed ? addedAt : null,
            CancelledAt = cancelled ? addedAt : null,
            IsShippingFee = isShippingFee,
            IsTentativeBackup = isTentativeBackup,
            UpdatedAt = addedAt
        };
    }

    [Fact]
    public async Task List_returns_empty_when_no_orders()
    {
        var (client, _) = await SeedListAsync();
        var resp = await client.GetAsync("/api/panel/customers");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("\"customers\":[]").And.Contain("\"nextCursor\":null");
    }

    [Fact]
    public async Task List_returns_customers_with_aggregate_counts()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "alice-ig", "instagram", "@alice", "Alice", 100m, now.AddDays(-1)),
                MakeListOrder(licenseId, "alice-ig", "instagram", "@alice", "Alice", 50m,  now.AddDays(-2)),
                MakeListOrder(licenseId, "bob-tt",   "tiktok",    "@bob",   "Bob",   200m, now.AddDays(-3)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(2);

        var first = customers[0];
        first.GetProperty("id").GetString().Should().Be("alice-ig");
        first.GetProperty("totalSpent").GetDecimal().Should().Be(150m);
        first.GetProperty("orderCount").GetInt32().Should().Be(2);
        first.GetProperty("isActive").GetBoolean().Should().BeTrue();

        var second = customers[1];
        second.GetProperty("id").GetString().Should().Be("bob-tt");
        second.GetProperty("orderCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task List_sort_by_lastOrder_desc_default()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "carol-ig", "instagram", "@carol", "Carol", 10m, now.AddDays(-5)),
                MakeListOrder(licenseId, "dave-ig",  "instagram", "@dave",  "Dave",  10m, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers[0].GetProperty("id").GetString().Should().Be("dave-ig");
    }

    [Fact]
    public async Task List_excludes_customers_with_only_cancelled_or_tentative_orders()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            // ghost: only cancelled orders → should NOT appear
            db.Orders.Add(MakeListOrder(licenseId, "ghost-ig", "instagram", "@g", "Ghost",
                100m, now.AddDays(-1), printed: true, cancelled: true));
            // tentative: only tentative-backup → should NOT appear
            db.Orders.Add(MakeListOrder(licenseId, "tent-ig", "instagram", "@t", "Tentative",
                100m, now.AddDays(-1), isTentativeBackup: true));
            // real: one real sale + one cancelled → should appear with OrderCount=1
            db.Orders.AddRange(
                MakeListOrder(licenseId, "real-ig", "instagram", "@r", "Real",
                    50m, now.AddDays(-2)),
                MakeListOrder(licenseId, "real-ig", "instagram", "@r", "Real",
                    999m, now.AddDays(-1), cancelled: true));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers");
        resp.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be("real-ig");
        customers[0].GetProperty("orderCount").GetInt32().Should().Be(1);
        customers[0].GetProperty("totalSpent").GetDecimal().Should().Be(50m);
    }

    [Fact]
    public async Task List_sort_by_totalSpent_desc()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "low-ig",  "instagram", "@low",  "Low",  100m, now.AddDays(-1)),
                MakeListOrder(licenseId, "high-ig", "instagram", "@high", "High", 999m, now.AddDays(-5)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers?sort=totalSpent");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers[0].GetProperty("id").GetString().Should().Be("high-ig");
        customers[1].GetProperty("id").GetString().Should().Be("low-ig");
    }

    [Fact]
    public async Task List_sort_by_orderCount_desc()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "frequent-ig", "instagram", "@f", "Frequent", 10m, now.AddDays(-5)),
                MakeListOrder(licenseId, "frequent-ig", "instagram", "@f", "Frequent", 10m, now.AddDays(-4)),
                MakeListOrder(licenseId, "frequent-ig", "instagram", "@f", "Frequent", 10m, now.AddDays(-3)),
                MakeListOrder(licenseId, "rare-ig",     "instagram", "@r", "Rare",     10m, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers?sort=orderCount");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers[0].GetProperty("id").GetString().Should().Be("frequent-ig");
        customers[0].GetProperty("orderCount").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task List_sort_by_name_asc()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "zoe-ig",   "instagram", "@zoe",   "Zoe",    10m, now.AddDays(-1)),
                MakeListOrder(licenseId, "anna-ig",  "instagram", "@anna",  "Anna",   10m, now.AddDays(-2)),
                MakeListOrder(licenseId, "mike-ig",  "instagram", "@mike",  "Mike",   10m, now.AddDays(-3)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers?sort=name");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers[0].GetProperty("displayName").GetString().Should().Be("Anna");
        customers[1].GetProperty("displayName").GetString().Should().Be("Mike");
        customers[2].GetProperty("displayName").GetString().Should().Be("Zoe");
    }

    [Fact]
    public async Task List_filter_active_within_30_days()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "active-ig",   "instagram", "@a", "Active",   10m, now.AddDays(-5)),
                MakeListOrder(licenseId, "inactive-ig", "instagram", "@i", "Inactive", 10m, now.AddDays(-60)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers?activeWithinDays=30");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be("active-ig");
        customers[0].GetProperty("isActive").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task List_filter_platform_multi()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "ig-cust", "instagram", "@i", "IG", 10m, now.AddDays(-1)),
                MakeListOrder(licenseId, "tt-cust", "tiktok",    "@t", "TT", 10m, now.AddDays(-2)),
                MakeListOrder(licenseId, "fb-cust", "facebook",  "@f", "FB", 10m, now.AddDays(-3)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers?platforms=instagram,tiktok");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(2);
        var ids = new[]
        {
            customers[0].GetProperty("id").GetString(),
            customers[1].GetProperty("id").GetString()
        };
        ids.Should().Contain("ig-cust").And.Contain("tt-cust");
        ids.Should().NotContain("fb-cust");
    }

    [Fact]
    public async Task List_filter_spent_range()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, "small-ig",  "instagram", "@s",  "S",  50m,    now.AddDays(-1)),
                MakeListOrder(licenseId, "medium-ig", "instagram", "@m",  "M",  500m,   now.AddDays(-2)),
                MakeListOrder(licenseId, "huge-ig",   "instagram", "@h",  "H",  50000m, now.AddDays(-3)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers?minSpent=100&maxSpent=1000");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be("medium-ig");
    }

    [Fact]
    public async Task List_filter_order_count_range()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            // single: 1 order, loyal: 5 orders
            db.Orders.Add(MakeListOrder(licenseId, "single-ig", "instagram", "@s", "Single", 10m, now.AddDays(-1)));
            for (int i = 0; i < 5; i++)
                db.Orders.Add(MakeListOrder(licenseId, "loyal-ig", "instagram", "@l", "Loyal", 10m, now.AddDays(-i - 2)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers?minOrders=2");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be("loyal-ig");
        customers[0].GetProperty("orderCount").GetInt32().Should().Be(5);
    }

    [Fact]
    public async Task List_pagination_composite_cursor()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;

        // 5 müşteri, her birinin lastOrder farklı tarih
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            for (int i = 0; i < 5; i++)
            {
                db.Orders.Add(MakeListOrder(
                    licenseId, $"cust-{i}-ig", "instagram", $"@c{i}", $"Customer {i}",
                    10m, now.AddDays(-i)));
            }
            await db.SaveChangesAsync();
        }

        // Page 1: limit=2 → ilk 2 (cust-0, cust-1)
        var resp1 = await client.GetAsync("/api/panel/customers?limit=2");
        resp1.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        var body1 = await resp1.Content.ReadAsStringAsync();
        using var doc1 = System.Text.Json.JsonDocument.Parse(body1);
        var page1 = doc1.RootElement.GetProperty("customers");
        page1.GetArrayLength().Should().Be(2);
        page1[0].GetProperty("id").GetString().Should().Be("cust-0-ig");
        page1[1].GetProperty("id").GetString().Should().Be("cust-1-ig");
        var cursor = doc1.RootElement.GetProperty("nextCursor").GetString();
        cursor.Should().NotBeNullOrEmpty();

        // Page 2: cursor ile → cust-2, cust-3
        var resp2 = await client.GetAsync($"/api/panel/customers?limit=2&cursor={Uri.EscapeDataString(cursor!)}");
        var body2 = await resp2.Content.ReadAsStringAsync();
        using var doc2 = System.Text.Json.JsonDocument.Parse(body2);
        var page2 = doc2.RootElement.GetProperty("customers");
        page2.GetArrayLength().Should().Be(2);
        page2[0].GetProperty("id").GetString().Should().Be("cust-2-ig");
        page2[1].GetProperty("id").GetString().Should().Be("cust-3-ig");

        // Page 1 ile page 2 arasında duplicate olmamalı
        var page1Ids = new[] { page1[0].GetProperty("id").GetString(), page1[1].GetProperty("id").GetString() };
        var page2Ids = new[] { page2[0].GetProperty("id").GetString(), page2[1].GetProperty("id").GetString() };
        page1Ids.Should().NotIntersectWith(page2Ids);
    }

    [Fact]
    public async Task List_cross_tenant_returns_empty()
    {
        var (clientA, licenseA) = await SeedListAsync();
        var (clientB, _) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;

        // Tenant A'nın müşterisi
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseA, "secret-cust", "instagram", "@s", "Secret", 100m, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        // Tenant B sorgular — A'nın müşterisini görmemeli
        var resp = await clientB.GetAsync("/api/panel/customers");
        resp.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        doc.RootElement.GetProperty("customers").GetArrayLength().Should().Be(0);
    }

    // ─── Siparişsiz kayıtlı shopper'lar (WpfCustomerProjection) ───────────────

    private async Task SeedProjectionAsync(Guid licenseId, Guid id, string? fullName,
        string username, string platform, DateTimeOffset? updatedAt = null, string? displayName = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = id,
            LicenseId = licenseId,
            Platform = platform,
            Username = username,
            FullName = fullName,
            DisplayName = displayName,
            Phone = TestPhone.NewE164(),
            Address = "Test addr",
            UpdatedAt = updatedAt ?? DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task List_includes_zero_order_registered_shopper()
    {
        var (client, licenseId) = await SeedListAsync();
        var pid = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, pid, "Yeni Musteri", "@yeni", "instagram");

        var resp = await client.GetAsync("/api/panel/customers");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        var c = customers[0];
        c.GetProperty("id").GetString().Should().Be(pid.ToString("N"));
        c.GetProperty("orderCount").GetInt32().Should().Be(0);
        c.GetProperty("totalSpent").GetDecimal().Should().Be(0m);
        c.GetProperty("displayName").GetString().Should().Be("Yeni Musteri");
        c.GetProperty("isActive").GetBoolean().Should().BeFalse();
    }

    /// <summary>
    /// R3-02 yedeği (masaüstü PR-3) kalkınca: form adı girilmemiş müşteride
    /// FullName boş kalır, platform takma adı ayrı DisplayName alanında gelir.
    /// Bu düşüş olmasa panel listesi @kullanıcı adını gösterirdi.
    /// </summary>
    [Fact]
    public async Task List_zero_order_blank_fullName_uses_displayName()
    {
        var (client, licenseId) = await SeedListAsync();
        var pid = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, pid, fullName: null, "@yenitakmaadli", "instagram",
            displayName: "YeniTakmaAd");

        var resp = await client.GetAsync("/api/panel/customers");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("displayName").GetString().Should().Be("YeniTakmaAd");
    }

    /// <summary>Yalnız boşluktan oluşan FullName da boş sayılmalı (null ile aynı davranış).</summary>
    [Fact]
    public async Task List_zero_order_whitespace_fullName_uses_displayName()
    {
        var (client, licenseId) = await SeedListAsync();
        var pid = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, pid, fullName: "   ", "@takmaadli2", "instagram",
            displayName: "TakmaAdIkincisi");

        var resp = await client.GetAsync("/api/panel/customers");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        doc.RootElement.GetProperty("customers")[0].GetProperty("displayName").GetString()
            .Should().Be("TakmaAdIkincisi");
    }

    /// <summary>FullName doluysa — DisplayName de ayrıca dolu olsa bile — gerçek ad kullanılır.</summary>
    [Fact]
    public async Task List_zero_order_keeps_fullName_when_displayName_also_present()
    {
        var (client, licenseId) = await SeedListAsync();
        var pid = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, pid, fullName: "Gercek Ad", "@takmaadli3", "instagram",
            displayName: "Baska Takma Ad");

        var resp = await client.GetAsync("/api/panel/customers");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        doc.RootElement.GetProperty("customers")[0].GetProperty("displayName").GetString()
            .Should().Be("Gercek Ad");
    }

    [Fact]
    public async Task List_zero_order_sorts_after_real_orders_on_lastOrder()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, "buyer-ig", "instagram", "@b", "Buyer", 100m, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }
        // Bugün kayıt olmuş ama hiç sipariş vermemiş → MinValue sentinel sayesinde
        // yine de dünkü sipariş veren müşteriden SONRA gelmeli.
        await SeedProjectionAsync(licenseId, Guid.NewGuid(), "Yeni", "@yeni", "instagram", updatedAt: now);

        var resp = await client.GetAsync("/api/panel/customers");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(2);
        customers[0].GetProperty("id").GetString().Should().Be("buyer-ig");
        customers[1].GetProperty("orderCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task List_activeWithinDays_excludes_zero_order()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, "active-ig", "instagram", "@a", "Active", 10m, now.AddDays(-2)));
            await db.SaveChangesAsync();
        }
        await SeedProjectionAsync(licenseId, Guid.NewGuid(), "Yeni", "@yeni", "instagram");

        var resp = await client.GetAsync("/api/panel/customers?activeWithinDays=30");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be("active-ig");
    }

    [Fact]
    public async Task List_minOrders_excludes_zero_order()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, "buyer-ig", "instagram", "@b", "Buyer", 10m, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }
        await SeedProjectionAsync(licenseId, Guid.NewGuid(), "Yeni", "@yeni", "instagram");

        var resp = await client.GetAsync("/api/panel/customers?minOrders=1");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        doc.RootElement.GetProperty("customers").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task List_name_sort_includes_zero_order_alphabetically()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, "mike-ig", "instagram", "@mike", "Mike", 10m, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }
        await SeedProjectionAsync(licenseId, Guid.NewGuid(), "Aaron", "@aaron", "instagram");

        var resp = await client.GetAsync("/api/panel/customers?sort=name");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(2);
        customers[0].GetProperty("displayName").GetString().Should().Be("Aaron");
        customers[1].GetProperty("displayName").GetString().Should().Be("Mike");
    }

    [Fact]
    public async Task List_dedup_projection_with_orders_not_duplicated()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;
        var pid = Guid.NewGuid();
        var custId = pid.ToString("N");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, custId, "instagram", "@buyer", "Buyer", 100m, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }
        // Aynı müşterinin projeksiyonu da var → çift görünmemeli.
        await SeedProjectionAsync(licenseId, pid, "Buyer", "@buyer", "instagram");

        var resp = await client.GetAsync("/api/panel/customers");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var customers = doc.RootElement.GetProperty("customers");
        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("orderCount").GetInt32().Should().Be(1);
    }

    /// <summary>Kopya satırı (MergedIntoId dolu, kişisel alanları boş) asıl kayda
    /// yönlendirmedir; A5b'de varsayılan sorgulardan gizli.</summary>
    private async Task SeedAliasAsync(Guid licenseId, Guid aliasId, Guid canonicalId,
        string username, string platform)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = aliasId,
            LicenseId = licenseId,
            Platform = platform,
            Username = username,
            MergedIntoId = canonicalId,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// A5b: kopya bir yönlendirmedir, müşteri değil — liste onu adı/telefonu boş
    /// ikinci bir "hayalet" müşteri olarak göstermemeli.
    /// </summary>
    [Fact]
    public async Task List_kopya_hayalet_musteri_olarak_gorunmez()
    {
        var (client, licenseId) = await SeedListAsync();
        var canonicalId = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, canonicalId, "Örnek Müşteri", "@ayse", "instagram");
        await SeedAliasAsync(licenseId, Guid.NewGuid(), canonicalId, "@Ayse", "instagram");

        var resp = await client.GetAsync("/api/panel/customers");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        doc.RootElement.GetProperty("customers").EnumerateArray()
            .Select(c => c.GetProperty("id").GetString())
            .Should().Equal(canonicalId.ToString("N"));
    }

    /// <summary>
    /// A5b: eski bir yer imi/sekme kopya Id'si taşıyabilir. Id önce asıl kayda
    /// çözülür (sıfır siparişli yol): kopyanın boş özeti değil, asıl kaydınki döner.
    /// </summary>
    [Fact]
    public async Task Get_kopya_Id_ile_siparissiz_asil_kaydin_ozetini_doner()
    {
        var (client, licenseId) = await SeedListAsync();
        var canonicalId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, canonicalId, "Yeni Musteri", "@yeni", "instagram");
        await SeedAliasAsync(licenseId, aliasId, canonicalId, "@Yeni", "instagram");

        var resp = await client.GetAsync($"/api/panel/customers/{aliasId:N}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("customerId").GetString().Should().Be(canonicalId.ToString("N"));
        root.GetProperty("displayName").GetString().Should().Be("Yeni Musteri");
        root.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(canonicalId.ToString());
    }

    /// <summary>
    /// A5b: çözüm en başta yapılır — asıl kaydın siparişleri varsa kopya Id'siyle
    /// gelen istek de onları görür (sıfır siparişli bir özet değil).
    /// </summary>
    [Fact]
    public async Task Get_kopya_Id_ile_asil_kaydin_siparislerini_doner()
    {
        var (client, licenseId) = await SeedListAsync();
        var canonicalId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, canonicalId, "Buyer", "@buyer", "instagram");
        await SeedAliasAsync(licenseId, aliasId, canonicalId, "@Buyer", "instagram");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, canonicalId.ToString("N"), "instagram", "@buyer", "Buyer",
                100m, DateTimeOffset.UtcNow.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync($"/api/panel/customers/{aliasId:N}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("customerId").GetString().Should().Be(canonicalId.ToString("N"));
        root.GetProperty("orderCount").GetInt32().Should().Be(1);
        root.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(canonicalId.ToString());
    }

    /// <summary>
    /// wpfCustomerProjectionId (bakiye uçlarının anahtarı) kullanıcı adı
    /// aramasına değil çözülmüş asıl kaydın Id'sine dayanır. Bölüm B'nin tekil
    /// indeksinden önce aynı platform + kullanıcı adında birden çok asıl kayıt
    /// olabilir; arama sipariş satırının kullanıcı adıyla BAŞKA bir kaydı
    /// seçerdi ve panel bakiyeyi yanlış kişinin kaydında açardı.
    /// </summary>
    [Fact]
    public async Task Get_projeksiyon_Idsi_kullanici_adi_aramasina_degil_cozulmus_asil_kayda_dayanir()
    {
        var (client, licenseId) = await SeedListAsync();
        var otherId = Guid.NewGuid();
        var canonicalId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        // Sipariş satırının kullanıcı adı birebir öteki kayıtta; asıl kaydınki
        // yalnız büyük/küçük harfte farklı (başka bilgisayarın yazımı).
        await SeedProjectionAsync(licenseId, otherId, "Öteki Kayıt", "@ikiz", "instagram");
        await SeedProjectionAsync(licenseId, canonicalId, "Asıl Kayıt", "@Ikiz", "instagram");
        await SeedAliasAsync(licenseId, aliasId, canonicalId, "@ikiz", "instagram");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, canonicalId.ToString("N"), "instagram", "@ikiz", "Asıl Kayıt",
                100m, DateTimeOffset.UtcNow.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync($"/api/panel/customers/{aliasId:N}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("customerId").GetString().Should().Be(canonicalId.ToString("N"));
        root.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(canonicalId.ToString());
    }

    /// <summary>Sipariş müşteri Id'si Guid değilse (eski veri) projeksiyon
    /// eskisi gibi platform + kullanıcı adıyla aranır.</summary>
    [Fact]
    public async Task Get_Guid_olmayan_musteri_Idsinde_kullanici_adi_aramasina_duser()
    {
        var (client, licenseId) = await SeedListAsync();
        var projectionId = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, projectionId, "Eski Kayıt", "@eski", "instagram");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, "eski-musteri", "instagram", "@eski", "Eski Kayıt",
                50m, DateTimeOffset.UtcNow.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/customers/eski-musteri");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(projectionId.ToString());
    }

    /// <summary>Id çözüldü ama o Id'nin projeksiyonu yok (müşteri senkronu
    /// siparişlerin gerisinde): null — kullanıcı adıyla başka bir kayda
    /// düşülmez, bakiye bu müşteri için açılmaz.</summary>
    [Fact]
    public async Task Get_cozulmus_Idnin_projeksiyonu_yoksa_null_doner()
    {
        var (client, licenseId) = await SeedListAsync();
        await SeedProjectionAsync(licenseId, Guid.NewGuid(), "Başka Bilgisayarın Kaydı", "@gecikmeli", "instagram");
        var customerHex = Guid.NewGuid().ToString("N");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeListOrder(licenseId, customerHex, "instagram", "@gecikmeli", "Gecikmeli",
                20m, DateTimeOffset.UtcNow.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync($"/api/panel/customers/{customerHex}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("wpfCustomerProjectionId").ValueKind
            .Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Get_zero_order_projection_returns_summary()
    {
        var (client, licenseId) = await SeedListAsync();
        var pid = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, pid, "Yeni Musteri", "@yeni", "instagram");

        var resp = await client.GetAsync($"/api/panel/customers/{pid:N}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var root = doc.RootElement;
        root.GetProperty("orderCount").GetInt32().Should().Be(0);
        root.GetProperty("totalRevenue").GetDecimal().Should().Be(0m);
        root.GetProperty("displayName").GetString().Should().Be("Yeni Musteri");
        root.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(pid.ToString());
        root.GetProperty("recentOrders").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// Siparişsiz kayıtlı müşterinin sipariş tarihi yoktur: ilk ve son sipariş null döner. Eskiden ikisi de
    /// projeksiyonun <c>UpdatedAt</c>'iydi (kaydın yazıldığı an, sipariş değil) ve panel hiç sipariş vermemiş
    /// müşteriye "İlk sipariş: 10 dk önce" yazıyordu.
    /// </summary>
    [Fact]
    public async Task Get_siparissiz_musteride_siparis_tarihleri_null()
    {
        var (client, licenseId) = await SeedListAsync();
        var pid = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, pid, fullName: null, $"@kayit{Guid.NewGuid():N}"[..16], "instagram");

        var resp = await client.GetAsync($"/api/panel/customers/{pid:N}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("firstOrderAt").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        doc.RootElement.GetProperty("lastOrderAt").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    /// <summary>Detay uçu da (liste gibi) FullName boşsa DisplayName'e düşmeli — R3-02 yedeği kalkınca.</summary>
    [Fact]
    public async Task Get_zero_order_blank_fullName_uses_displayName()
    {
        var (client, licenseId) = await SeedListAsync();
        var pid = Guid.NewGuid();
        await SeedProjectionAsync(licenseId, pid, fullName: null, "@detaytakmaad", "instagram",
            displayName: "DetayTakmaAd");

        var resp = await client.GetAsync($"/api/panel/customers/{pid:N}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        doc.RootElement.GetProperty("displayName").GetString().Should().Be("DetayTakmaAd");
    }

    // ─── Tanıtıcı (handle; ortak sözleşme 2026-12-19) ─────────────────────────
    //     YouTube kanal kimliği (UC…) saklanır ve username'de aynen döner; gösterilecek ad ayrı alandadır.

    /// <summary>Üretilmiş YouTube kanal kimliği: <c>UC</c> + 22 karakter.</summary>
    private static string NewChannelId() => "UC" + $"{Guid.NewGuid():N}"[..22];

    private static string NewHandle() => $"@kanal{Guid.NewGuid():N}"[..18];

    private const string HandleFormName = "Form Adi";

    private sealed record HandleCase(string CustomerId, string Username, string ExpectedHandle);

    /// <summary>
    /// Dokuz müşteri, sırayla: (0) siparişsiz, kanal kimlikli, form adı dolu (görünen ad form adına düşer; tanıtıcı takma
    /// ad); (1) siparişli, kanal kimlikli, asıl kaydı var (tanıtıcı asıl kaydın takma adı; sipariş satırınınki eski);
    /// (2) siparişli, kanal kimlikli, asıl kaydı yok (sipariş satırının takma adı; platform büyük harfle yazılmış);
    /// (3) siparişli, kanal kimlikli, hiçbir adı yok (son dört karakterli etiket); (4) başka platform (kullanıcı adı
    /// aynen, görünen adı okunmaz); (5) YouTube ama kullanıcı adı kanal kimliği değil (zaten handle, aynen);
    /// (6) siparişsiz, kanal kimlikli, görünen adı yok, form adı dolu (Ad Soyad basamağı); (7) siparişsiz, kanal kimlikli,
    /// KVKK ile silinmiş (adları boşaltılmış: yer tutucu; <c>username</c> bugünkü gibi aynen); (8) siparişli, kanal kimlikli,
    /// asıl kaydının görünen adı kimlik biçiminde (boş sayılır: sipariş satırının takma adı).
    /// </summary>
    private async Task<(HttpClient Client, List<HandleCase> Cases)> SeedHandleCasesAsync()
    {
        var (client, licenseId) = await SeedListAsync();
        var now = DateTimeOffset.UtcNow;

        var zeroId = Guid.NewGuid();
        var (zeroChannel, zeroHandle) = (NewChannelId(), NewHandle());
        await SeedProjectionAsync(licenseId, zeroId, HandleFormName, zeroChannel, "youtube", displayName: zeroHandle);

        var canonicalId = Guid.NewGuid();
        var (canonicalChannel, canonicalHandle) = (NewChannelId(), NewHandle());
        await SeedProjectionAsync(licenseId, canonicalId, fullName: null, canonicalChannel, "youtube",
            displayName: canonicalHandle);

        var snapshotId = Guid.NewGuid().ToString("N");
        var (snapshotChannel, snapshotHandle) = (NewChannelId(), NewHandle());
        var bareId = Guid.NewGuid().ToString("N");
        var bareChannel = NewChannelId();
        var instagramId = Guid.NewGuid().ToString("N");
        var instagramUsername = $"@alici{Guid.NewGuid():N}"[..16];
        var plainId = Guid.NewGuid().ToString("N");
        var plainUsername = $"@yt{Guid.NewGuid():N}"[..14];

        var namedId = Guid.NewGuid();
        var namedChannel = NewChannelId();
        await SeedProjectionAsync(licenseId, namedId, HandleFormName, namedChannel, "youtube");

        var purgedId = Guid.NewGuid();
        var purgedChannel = NewChannelId();
        await SeedProjectionAsync(licenseId, purgedId, HandleFormName, purgedChannel, "youtube", displayName: NewHandle());

        var shapedId = Guid.NewGuid();
        var (shapedChannel, shapedOrderHandle) = (NewChannelId(), NewHandle());
        await SeedProjectionAsync(licenseId, shapedId, fullName: null, shapedChannel, "youtube", displayName: $" {shapedChannel} ");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeListOrder(licenseId, canonicalId.ToString("N"), "youtube", canonicalChannel, NewHandle(), 10m, now.AddDays(-1)),
                MakeListOrder(licenseId, snapshotId, "YouTube", snapshotChannel, snapshotHandle, 10m, now.AddDays(-2)),
                MakeListOrder(licenseId, bareId, "youtube", bareChannel, null, 10m, now.AddDays(-3)),
                MakeListOrder(licenseId, instagramId, "instagram", instagramUsername, "Gorunen Ad", 10m, now.AddDays(-4)),
                MakeListOrder(licenseId, plainId, "youtube", plainUsername, HandleFormName, 10m, now.AddDays(-5)),
                MakeListOrder(licenseId, shapedId.ToString("N"), "youtube", shapedChannel, shapedOrderHandle, 10m, now.AddDays(-6)));
            (await db.WpfCustomerProjections.SingleAsync(c => c.Id == purgedId)).MarkPurged(now);
            await db.SaveChangesAsync();
        }

        return (client, new List<HandleCase>
        {
            new(zeroId.ToString("N"), zeroChannel, zeroHandle),
            new(canonicalId.ToString("N"), canonicalChannel, canonicalHandle),
            new(snapshotId, snapshotChannel, snapshotHandle),
            new(bareId, bareChannel, $"YouTube …{bareChannel[^4..]}"),
            new(instagramId, instagramUsername, instagramUsername),
            new(plainId, plainUsername, plainUsername),
            new(namedId.ToString("N"), namedChannel, HandleFormName),
            new(purgedId.ToString("N"), purgedChannel, $"YouTube …{purgedChannel[^4..]}"),
            new(shapedId.ToString("N"), shapedChannel, shapedOrderHandle),
        });
    }

    [Fact]
    public async Task List_handle_kanal_kimlikli_musteride_takma_ad_oburlerinde_kullanici_adi_username_aynen()
    {
        var (client, cases) = await SeedHandleCasesAsync();

        using var doc = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/panel/customers"));

        var customers = doc.RootElement.GetProperty("customers").EnumerateArray()
            .ToDictionary(c => c.GetProperty("id").GetString()!);
        customers.Should().HaveCount(cases.Count);
        for (var i = 0; i < cases.Count; i++)
        {
            var customer = customers[cases[i].CustomerId];
            customer.GetProperty("handle").GetString().Should().Be(cases[i].ExpectedHandle, "vaka {0}", i);
            customer.GetProperty("username").GetString().Should().Be(cases[i].Username, "kullanıcı adı kimliktir (vaka {0})", i);
        }
        customers[cases[0].CustomerId].GetProperty("displayName").GetString().Should().Be(HandleFormName,
            "görünen ad form adına düşer; panel handle'ı ondan türetemez");
    }

    [Fact]
    public async Task Get_handle_kanal_kimlikli_musteride_takma_ad_oburlerinde_kullanici_adi_username_aynen()
    {
        var (client, cases) = await SeedHandleCasesAsync();

        for (var i = 0; i < cases.Count; i++)
        {
            var resp = await client.GetAsync($"/api/panel/customers/{cases[i].CustomerId}");
            resp.StatusCode.Should().Be(HttpStatusCode.OK, "vaka {0}", i);
            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("handle").GetString().Should().Be(cases[i].ExpectedHandle, "vaka {0}", i);
            doc.RootElement.GetProperty("username").GetString().Should().Be(cases[i].Username, "vaka {0}", i);
        }
    }
}
