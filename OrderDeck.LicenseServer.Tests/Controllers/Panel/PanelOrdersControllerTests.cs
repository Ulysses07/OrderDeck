using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sales;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Mobile Panel "Siparişler" ekranı integration tests.
/// </summary>
public class PanelOrdersControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public PanelOrdersControllerTests(ApiFactory factory) => _factory = factory;

    private sealed record SessionSummaryDto(Guid Id, string? Title,
        DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string Platforms,
        int OrderCount, decimal TotalAmount);

    private sealed record OrderDto(Guid Id, Guid? SessionId, string CustomerId,
        string Platform, string Username, string? DisplayName,
        string MessageText, string? Code, decimal Price,
        DateTimeOffset AddedAt, DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt, string? CancelReason,
        bool IsShippingFee, bool IsBackupPromoted, bool IsTentativeBackup);

    private async Task<(HttpClient client, Guid licenseId, Guid sessionId)> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        Guid licenseId;
        Guid sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var license = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-PANEL-ORD-" + Guid.NewGuid().ToString("N"),
                CustomerId = customerId,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = now,
                ExpiresAt = now.AddDays(30)
            };
            db.Licenses.Add(license);

            db.StreamSessions.Add(new StreamSession
            {
                Id = sessionId, LicenseId = license.Id,
                Title = "Test Yayın", StartedAt = now.AddHours(-3),
                EndedAt = now.AddHours(-1), Platforms = "instagram",
                UpdatedAt = now
            });

            // 3 order, biri cancelled, biri shipping fee
            db.Orders.AddRange(
                new Order { Id = Guid.NewGuid(), LicenseId = license.Id,
                    SessionId = sessionId, CustomerId = "c1",
                    Platform = "instagram", Username = "@a",
                    MessageText = "ürün 1", Price = 100m,
                    AddedAt = now.AddHours(-2), UpdatedAt = now },
                new Order { Id = Guid.NewGuid(), LicenseId = license.Id,
                    SessionId = sessionId, CustomerId = "c2",
                    Platform = "instagram", Username = "@b",
                    MessageText = "ürün 2", Price = 200m,
                    AddedAt = now.AddHours(-2).AddMinutes(1), UpdatedAt = now },
                new Order { Id = Guid.NewGuid(), LicenseId = license.Id,
                    SessionId = sessionId, CustomerId = "c3",
                    Platform = "instagram", Username = "@c",
                    MessageText = "ürün 3 iptal", Price = 50m,
                    AddedAt = now.AddHours(-2).AddMinutes(2),
                    CancelledAt = now.AddHours(-1), CancelReason = "iade",
                    UpdatedAt = now },
                new Order { Id = Guid.NewGuid(), LicenseId = license.Id,
                    SessionId = sessionId, CustomerId = "c1",
                    Platform = "instagram", Username = "@a",
                    MessageText = "kargo", Price = 150m,
                    AddedAt = now.AddHours(-2).AddMinutes(3),
                    IsShippingFee = true, UpdatedAt = now });

            await db.SaveChangesAsync();
            licenseId = license.Id;
        }
        return (client, licenseId, sessionId);
    }

    [Fact]
    public async Task ListSessions_returns_summary_excluding_cancelled_and_shipping_fee()
    {
        var (client, _, sessionId) = await SeedAsync();
        var resp = await client.GetAsync("/api/panel/sessions");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<List<SessionSummaryDto>>();
        body.Should().HaveCount(1);
        var s = body![0];
        s.Id.Should().Be(sessionId);
        // 4 order: 1 cancelled (50), 1 shipping fee (150), 2 valid (100, 200)
        s.OrderCount.Should().Be(2);
        s.TotalAmount.Should().Be(300m);
    }

    [Fact]
    public async Task ListOrdersBySession_returns_all_including_cancelled_and_shipping()
    {
        // Client tarafı badge ile filtreleyebilir; server hepsini döner audit/transparency için.
        var (client, _, sessionId) = await SeedAsync();
        var resp = await client.GetAsync($"/api/panel/sessions/{sessionId}/orders");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<List<OrderDto>>();
        body.Should().HaveCount(4);
        body!.Should().Contain(o => o.CancelledAt != null);
        body.Should().Contain(o => o.IsShippingFee);
    }

    /// <summary>
    /// Üç sipariş satırı da (görünümsüz, <c>view=orders</c>, <c>view=reports</c>) gösterilecek tanıtıcıyı verir
    /// (<c>handle</c>; ortak sözleşme 2026-12-19): YouTube kanal kimliğiyle (<c>UC…</c>) kayıtlı siparişte takma ad
    /// (<c>@</c> eklenmez), takma adı boşsa <c>YouTube …XXXX</c>; başka platformda kullanıcı adının kendisi.
    /// <c>username</c> saklanan kimlik olarak aynen kalır. Sipariş görünümü platform taşımaz: panel kuralı kendisi
    /// uygulayamaz, tanıtıcı sunucudan gelir.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("?view=orders")]
    [InlineData("?view=reports")]
    public async Task ListOrdersBySession_handle_kanal_kimlikli_sipariste_takma_ad_oburlerinde_kullanici_adi(string view)
    {
        var (client, licenseId, sessionId) = await SeedAsync();
        var channelId = "UC" + $"{Guid.NewGuid():N}"[..22];
        var bareChannelId = "UC" + $"{Guid.NewGuid():N}"[..22];
        var handle = $"@kanal{Guid.NewGuid():N}"[..18];
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.AddRange(
                new Order { Id = Guid.NewGuid(), LicenseId = licenseId, SessionId = sessionId,
                    CustomerId = Guid.NewGuid().ToString("N"), Platform = "youtube", Username = channelId, DisplayName = handle,
                    MessageText = "kanal takma adli", Price = 10m, AddedAt = now.AddMinutes(-20), UpdatedAt = now },
                new Order { Id = Guid.NewGuid(), LicenseId = licenseId, SessionId = sessionId,
                    CustomerId = Guid.NewGuid().ToString("N"), Platform = "YouTube", Username = bareChannelId, DisplayName = null,
                    MessageText = "kanal adsiz", Price = 10m, AddedAt = now.AddMinutes(-19), UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync($"/api/panel/sessions/{sessionId}/orders{view}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var rows = doc.RootElement.EnumerateArray()
            .ToDictionary(r => r.GetProperty("messageText").GetString()!);
        rows.Should().HaveCount(6);
        (string? Handle, string? Username) Of(string text) =>
            (rows[text].GetProperty("handle").GetString(), rows[text].GetProperty("username").GetString());
        Of("kanal takma adli").Should().Be((handle, channelId));
        Of("kanal adsiz").Should().Be(($"YouTube …{bareChannelId[^4..]}", bareChannelId));
        Of("ürün 1").Should().Be(("@a", "@a"));
        Of("ürün 2").Should().Be(("@b", "@b"));
        rows["kanal takma adli"].TryGetProperty("platform", out _).Should().Be(view != "?view=orders",
            "sipariş görünümü platform taşımaz; öbür ikisi taşır");
    }

    [Fact]
    public async Task ListOrdersBySession_returns_404_for_unknown_session()
    {
        var (client, _, _) = await SeedAsync();
        var resp = await client.GetAsync($"/api/panel/sessions/{Guid.NewGuid()}/orders");
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListSessions_tenant_isolation_strangers_hidden()
    {
        var (client, _, _) = await SeedAsync();

        // Başka tenant için session + order ekle
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var stranger = new Customer
            {
                Id = Guid.NewGuid(),
                Email = $"stranger-{Guid.NewGuid():N}@example.com",
                EmailConfirmedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow
            };
            var foreignLicense = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "FOREIGN-" + Guid.NewGuid().ToString("N"),
                CustomerId = stranger.Id, SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            };
            db.Customers.Add(stranger);
            db.Licenses.Add(foreignLicense);
            db.StreamSessions.Add(new StreamSession
            {
                Id = Guid.NewGuid(), LicenseId = foreignLicense.Id,
                Title = "Stranger yayını", StartedAt = DateTimeOffset.UtcNow,
                Platforms = "tiktok", UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/sessions");
        var body = await resp.Content.ReadFromJsonAsync<List<SessionSummaryDto>>();
        body.Should().HaveCount(1); // sadece kendi yayını
        body![0].Title.Should().Be("Test Yayın");
    }

    /// <summary>
    /// F01 (2026-09-09 denetimi) okuma tarafı: başka lisansa ait bir sipariş
    /// bizim SessionId'mizi taşısa bile (fix öncesi kirletilmiş veri
    /// senaryosu) aggregate ve listede GÖRÜNMEMELİ — sipariş sorguları artık
    /// LicenseId ile daraltılıyor.
    /// </summary>
    [Fact]
    public async Task Orders_with_foreign_license_but_own_sessionId_are_excluded()
    {
        var (client, _, sessionId) = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var stranger = new Customer
            {
                Id = Guid.NewGuid(),
                Email = $"stranger-{Guid.NewGuid():N}@example.com",
                EmailConfirmedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow
            };
            var foreignLicense = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "FOREIGN-" + Guid.NewGuid().ToString("N"),
                CustomerId = stranger.Id, SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            };
            db.Customers.Add(stranger);
            db.Licenses.Add(foreignLicense);
            // Yabancı lisans + BİZİM session id — FK yalnız oturumun varlığına
            // bakar, lisans eşleşmesine değil; bu satır DB'ye yazılabilir.
            db.Orders.Add(new Order
            {
                Id = Guid.NewGuid(), LicenseId = foreignLicense.Id,
                SessionId = sessionId, CustomerId = "cx",
                Platform = "instagram", Username = "@mallory",
                MessageText = "sızıntı", Price = 9999m,
                AddedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var summary = await (await client.GetAsync("/api/panel/sessions"))
            .Content.ReadFromJsonAsync<List<SessionSummaryDto>>();
        summary![0].OrderCount.Should().Be(2);
        summary[0].TotalAmount.Should().Be(300m);

        var orders = await (await client.GetAsync($"/api/panel/sessions/{sessionId}/orders"))
            .Content.ReadFromJsonAsync<List<OrderDto>>();
        orders.Should().HaveCount(4);
        orders!.Should().NotContain(o => o.Price == 9999m);
    }

    /// <summary>
    /// D14 · Yayın listesinde yayın dışı günler. <c>kind</c> yoksa ya da <c>broadcast</c> ise yalnız yayınlar gelir;
    /// süzgeç sıralı pencereden (<c>Take</c>) önce uygulanır, yeni yayın dışı günler pencereyi doldurmaz. <c>kind=all</c>
    /// günleri <c>offBroadcastDay</c> (<c>yyyy-MM-dd</c>) ile verir, yayında alan boştur. Rapor görünümü her zaman yalnız
    /// yayındır. Süzgeçli sıralı pencerenin SQL çevirisi InMemory'de kanıtlanamaz: gerçek SQL Server, ayrı veritabanı.
    /// </summary>
    [Collection(SqlServerCollection.Name)]
    [Trait("Category", "Testcontainers")]
    public sealed class Sql(SqlServerContainerFixture sql)
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        private static readonly string[] ReportSessionFields =
            ["id", "title", "startedAt", "endedAt", "orderCount", "totalAmount"];

        /// <summary>
        /// Üç yayından daha yeni 40 yayın dışı gün varken <c>take=5</c> ve <c>kind</c> yokken üç yayın gelir, gün gelmez.
        /// <c>kind=all</c> en yeni günleri gün değeriyle verir; <c>view=reports</c> <c>kind=all</c> ile de yalnız yayın
        /// verir. Yayın dışı günün sipariş ayrıntısı açılır. Bilinmeyen <c>kind</c> 400.
        /// </summary>
        [Fact]
        public async Task Oturumlar_VarsayilanYalnizYayin_PencereDolmaz()
        {
            await using var factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
            using (var scope = factory.Services.CreateScope())
                scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
            var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);

            var now = DateTimeOffset.UtcNow;
            var today = OffBroadcastCalendar.DayOf(now);
            var licenseId = Guid.NewGuid();
            // En yenisi önce: üç yayın, hepsi yayın dışı günlerin en eskisinden de eski.
            var broadcasts = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
            // En yenisi önce: bugün ve önceki 39 gün.
            var days = Enumerable.Range(0, 40).Select(i => today.AddDays(-i)).ToList();
            var dayIds = days.Select(_ => Guid.NewGuid()).ToList();
            var saleId = Guid.NewGuid();

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
                db.Licenses.Add(new License
                {
                    Id = licenseId, CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
                    ActivationSlots = 1, IssuedAt = now.AddDays(-90), ExpiresAt = now.AddDays(30),
                });
                for (var i = 0; i < broadcasts.Length; i++)
                {
                    var started = now.AddDays(-60 - i);
                    db.StreamSessions.Add(new StreamSession
                    {
                        Id = broadcasts[i], LicenseId = licenseId, Title = $"Yayın {i + 1}", StartedAt = started,
                        EndedAt = started.AddHours(2), ReleasedAt = started.AddHours(2), Platforms = "instagram",
                        UpdatedAt = now,
                    });
                }
                for (var i = 0; i < days.Count; i++)
                {
                    var (start, end) = OffBroadcastCalendar.Window(days[i]);
                    db.StreamSessions.Add(new StreamSession
                    {
                        Id = dayIds[i], LicenseId = licenseId, Title = OffBroadcastCalendar.Title(days[i]),
                        StartedAt = start, EndedAt = end, ReleasedAt = start, Platforms = "",
                        OffBroadcastDay = days[i], UpdatedAt = now,
                    });
                }
                db.Orders.Add(new Order
                {
                    Id = saleId, LicenseId = licenseId, SessionId = dayIds[0], CustomerId = $"{Guid.NewGuid():N}",
                    Platform = "instagram", Username = "@izleyici", MessageText = "Ürün", Code = "SK1", Price = 250m,
                    AddedAt = now, PrintedAt = now, UpdatedAt = now,
                });
                await db.SaveChangesAsync();
            }

            // Varsayılan ve açık broadcast: üç yayın, gün değeri boş; pencere günlerle dolmaz.
            foreach (var query in new[]
                     {
                         "take=5", "take=5&kind=broadcast", "take=5&view=orders", "take=5&view=orders&kind=broadcast",
                     })
            {
                var rows = await GetJsonAsync(owner, $"/api/panel/sessions?{query}");
                Ids(rows).Should().Equal(broadcasts, query);
                rows.EnumerateArray().Select(r => r.GetProperty("offBroadcastDay").ValueKind)
                    .Should().OnlyContain(k => k == JsonValueKind.Null, query);
            }

            // kind=all: en yeni beş satır yayın dışı günlerdir, gün yyyy-MM-dd.
            foreach (var query in new[] { "take=5&kind=all", "take=5&view=orders&kind=all" })
            {
                var rows = await GetJsonAsync(owner, $"/api/panel/sessions?{query}");
                Ids(rows).Should().Equal(dayIds.Take(5), query);
                rows.EnumerateArray().Select(r => r.GetProperty("offBroadcastDay").GetString()).Should().Equal(
                    days.Take(5).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), query);
                var newest = rows[0];
                newest.GetProperty("title").GetString().Should().Be(OffBroadcastCalendar.Title(today));
                newest.GetProperty("orderCount").GetInt32().Should().Be(1);
                newest.GetProperty("totalAmount").GetDecimal().Should().Be(250m);
            }

            var everything = await GetJsonAsync(owner, "/api/panel/sessions?take=100&view=orders&kind=all");
            Ids(everything).Should().Equal(dayIds.Concat(broadcasts));
            everything.EnumerateArray().Skip(days.Count).Select(r => r.GetProperty("offBroadcastDay").ValueKind)
                .Should().OnlyContain(k => k == JsonValueKind.Null);

            // Rapor görünümü kind ne olursa olsun yalnız yayın; alan kümesi değişmez.
            foreach (var query in new[] { "take=5&view=reports", "take=5&view=reports&kind=all", "take=100&view=reports&kind=all" })
            {
                var rows = await GetJsonAsync(owner, $"/api/panel/sessions?{query}");
                Ids(rows).Should().Equal(broadcasts, query);
                foreach (var row in rows.EnumerateArray())
                    row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(ReportSessionFields, query);
            }

            // Sipariş ayrıntısı yayın dışı günde de çalışır.
            var detail = await GetJsonAsync(owner, $"/api/panel/sessions/{dayIds[0]}/orders?view=orders");
            Ids(detail).Should().Equal(saleId);

            // Bilinmeyen, boş veya tekrarlı kind 400.
            foreach (var query in new[]
                     {
                         "kind=", "kind=live", "kind=All", "kind=all,broadcast", "kind=all&kind=all",
                         "kind=broadcast&kind=all", "view=orders&kind=offbroadcast", "view=reports&kind=offbroadcast",
                     })
            {
                using var resp = await owner.GetAsync($"/api/panel/sessions?{query}");
                var raw = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, query);
                using var doc = JsonDocument.Parse(raw);
                doc.RootElement.GetProperty("title").GetString().Should().Be("invalid-kind", query);
            }
        }

        private static IEnumerable<Guid> Ids(JsonElement rows)
            => rows.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();

        private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
        {
            using var resp = await client.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {raw}");
            return JsonSerializer.Deserialize<JsonElement>(raw, Web);
        }
    }
}
