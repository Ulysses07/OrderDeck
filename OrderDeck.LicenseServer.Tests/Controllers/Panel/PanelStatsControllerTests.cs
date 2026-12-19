using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sales;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class PanelStatsControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public PanelStatsControllerTests(ApiFactory f) => _factory = f;

    private async Task<(HttpClient client, Guid licenseId)> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-STAT-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return (client, license.Id);
    }

    private static Order MakeOrder(Guid licenseId, decimal price, DateTimeOffset addedAt,
        bool printed = true, bool cancelled = false, bool shippingFee = false, bool tentative = false)
    {
        return new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId,
            CustomerId = "test-cust", Platform = "instagram",
            Username = "@test", DisplayName = "Test",
            MessageText = "x", Price = price,
            AddedAt = addedAt,
            PrintedAt = printed ? addedAt : null,
            CancelledAt = cancelled ? addedAt : null,
            IsShippingFee = shippingFee,
            IsTentativeBackup = tentative,
            UpdatedAt = addedAt
        };
    }

    /// <summary>
    /// "Today TR" penceresinde kalmasını garantileyen <c>count</c> farklı
    /// timestamp döner — şu an'dan eşit aralıklarla geriye, ama TR günbaşından
    /// önceye sarkmadan. Server "today" filtresi [TR-00:00, TR-now] aralığı;
    /// önceki tests <c>trNow.AddHours(-N)</c> kullanıyordu, gece 00-04 TR'de
    /// dün'e kayıp CI/lokal'i flaky yapıyordu. <c>count</c> kaç sipariş eklenecekse
    /// o kadar.
    /// </summary>
    private static List<DateTimeOffset> TodayTimestamps(int count)
    {
        var trNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3));
        var todayStart = new DateTimeOffset(
            trNow.Year, trNow.Month, trNow.Day, 0, 0, 0, trNow.Offset);

        // Adım DAKİKA cinsinden hesaplanmamalı. `Math.Max(1, ...)` yüzünden
        // gün başına yakın koşuda adım 1 dakikaya sabitleniyor ve `count`
        // damga penceresi taşırıyordu: TR 00:06'da 10 damga 10 dakika geriye
        // yayılıp son dördü düne düşüyor, "today" filtresi onları saymıyordu.
        // (2026-08-12 CI: cancelRate 0.2 yerine 0 geldi.)
        //
        // Pencerenin kesrini kullanınca taşma tanım gereği imkânsız: en uzak
        // damga count/(count+1) × pencere kadar geride, yani hep gün içinde.
        var available = trNow - todayStart - TimeSpan.FromSeconds(1); // skew payı
        if (available < TimeSpan.Zero) available = TimeSpan.Zero;
        var step = available / (count + 1);

        return Enumerable.Range(1, count)
            .Select(i => trNow - step * i)
            .ToList();
    }

    [Fact]
    public async Task Stats_today_revenue_orderCount_correct()
    {
        var (client, licenseId) = await SeedAsync();
        var todayTs = TodayTimestamps(3);
        var trYesterday = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3)).AddDays(-2);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeOrder(licenseId, 100m, todayTs[0].UtcDateTime),
                MakeOrder(licenseId, 250m, todayTs[1].UtcDateTime),
                MakeOrder(licenseId, 150m, todayTs[2].UtcDateTime),
                MakeOrder(licenseId, 999m, trYesterday.UtcDateTime));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/stats?range=today");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);

        doc.RootElement.GetProperty("revenue").GetDecimal().Should().Be(500m);
        doc.RootElement.GetProperty("orderCount").GetInt32().Should().Be(3);
        doc.RootElement.GetProperty("range").GetString().Should().Be("today");
    }

    [Fact]
    public async Task Stats_activeStream_null_when_no_live_session()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.GetAsync("/api/panel/stats?range=today");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var activeId = doc.RootElement.GetProperty("activeStreamId");
        activeId.ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Stats_cross_tenant_returns_zero()
    {
        var (clientA, licenseA) = await SeedAsync();
        var (clientB, _) = await SeedAsync();
        var todayTs = TodayTimestamps(1);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(MakeOrder(licenseA, 500m, todayTs[0].UtcDateTime));
            await db.SaveChangesAsync();
        }

        var resp = await clientB.GetAsync("/api/panel/stats?range=today");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        doc.RootElement.GetProperty("revenue").GetDecimal().Should().Be(0m);
        doc.RootElement.GetProperty("orderCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Stats_today_excludes_cancelled_and_shipping_fees()
    {
        var (client, licenseId) = await SeedAsync();
        var todayTs = TodayTimestamps(4);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                MakeOrder(licenseId, 100m, todayTs[0].UtcDateTime),
                MakeOrder(licenseId, 500m, todayTs[1].UtcDateTime, cancelled: true),
                MakeOrder(licenseId, 50m,  todayTs[2].UtcDateTime, shippingFee: true),
                MakeOrder(licenseId, 999m, todayTs[3].UtcDateTime, tentative: true));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/stats?range=today");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);

        doc.RootElement.GetProperty("revenue").GetDecimal().Should().Be(100m);
        doc.RootElement.GetProperty("orderCount").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("averageOrderValue").GetDecimal().Should().Be(100m);
    }

    [Fact]
    public async Task Stats_cancelRate_calculation()
    {
        var (client, licenseId) = await SeedAsync();
        var todayTs = TodayTimestamps(10); // 8 normal + 2 cancelled, all today TR
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            for (int i = 0; i < 8; i++)
                db.Orders.Add(MakeOrder(licenseId, 100m, todayTs[i].UtcDateTime));
            for (int i = 0; i < 2; i++)
                db.Orders.Add(MakeOrder(licenseId, 100m, todayTs[8 + i].UtcDateTime, cancelled: true));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/stats?range=today");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);

        doc.RootElement.GetProperty("cancelRate").GetDecimal().Should().Be(0.2m);
    }

    [Fact]
    public async Task Stats_month_includes_orders_since_first_of_month()
    {
        var (client, licenseId) = await SeedAsync();
        var trNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            // Sunucu "month"u [ayın başı 00:00 TR, şimdi) aralığıyla sayar. Sabit
            // "ayın 1'i 12:00" ayın ilk 12 saatinde geleceğe düşüyor, sayılmıyordu
            // (2026-12-01 CI, TR 00:12: revenue 100 yerine 0). Ay başıyla şimdinin
            // ortası her saatte aralığın içindedir (TodayTimestamps'teki pencere kesri).
            var monthStartTr = new DateTimeOffset(trNow.Year, trNow.Month, 1, 0, 0, 0, trNow.Offset);
            var inMonthTr = monthStartTr + (trNow - monthStartTr) / 2;
            db.Orders.Add(MakeOrder(licenseId, 100m, inMonthTr.UtcDateTime));
            var prevMonth = monthStartTr.AddMonths(-1).AddHours(12);
            db.Orders.Add(MakeOrder(licenseId, 999m, prevMonth.UtcDateTime));
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/stats?range=month");
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);

        doc.RootElement.GetProperty("revenue").GetDecimal().Should().Be(100m);
        doc.RootElement.GetProperty("range").GetString().Should().Be("month");
    }

    /// <summary>
    /// D14 · Ciro tarih aralığıdır: günün yayın dışı oturumundaki basılmış satış sayılır, basılmamışı sayılmaz. Yayın
    /// dışı gün canlı yayın değildir (<c>EndedAt</c> gün sonu, gelecekte): sahipte bile <c>activeStreamId</c> boş kalır.
    /// </summary>
    [Fact]
    public async Task HizliIstatistik_YayinDisiBasilmisSatisCiroda()
    {
        var (client, licenseId) = await SeedAsync();
        var todayTs = TodayTimestamps(2);
        var day = OffBroadcastCalendar.DayOf(DateTimeOffset.UtcNow);
        var (start, end) = OffBroadcastCalendar.Window(day);
        var sessionId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.StreamSessions.Add(new StreamSession
            {
                Id = sessionId, LicenseId = licenseId, Title = OffBroadcastCalendar.Title(day),
                StartedAt = start, EndedAt = end, ReleasedAt = start, Platforms = "",
                OffBroadcastDay = day, UpdatedAt = start,
            });
            var printed = MakeOrder(licenseId, 250m, todayTs[0].UtcDateTime);
            var unprinted = MakeOrder(licenseId, 400m, todayTs[1].UtcDateTime, printed: false);
            printed.SessionId = sessionId;
            unprinted.SessionId = sessionId;
            db.Orders.AddRange(printed, unprinted);
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/stats?range=today");
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = System.Text.Json.JsonDocument.Parse(body);

        doc.RootElement.GetProperty("revenue").GetDecimal().Should().Be(250m);
        doc.RootElement.GetProperty("orderCount").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("activeStreamId").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        doc.RootElement.GetProperty("activeStreamTitle").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }
}
