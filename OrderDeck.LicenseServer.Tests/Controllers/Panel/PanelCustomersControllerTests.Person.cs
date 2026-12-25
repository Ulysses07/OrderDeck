using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Panel müşteri listesi ve kartı kişi kapsamında (spec 2026-12-21 §6, plan Görev 5). Olay fikstürü: A form satırı,
/// telefonlu (temsil satırı), siparişsiz; B sohbet satırı, telefonsuz, siparişli; aynı <c>GroupId</c>. Liste kişi başına
/// tek satır (Id = temsil satırı, toplam kişinin), kart herhangi bir üyeden ya da kopyadan aynı kişiyi açar; kartın
/// bakiye anahtarı her girişte temsil satırıdır (A2b).
/// </summary>
public partial class PanelCustomersControllerTests
{
    private static string N(Guid id) => id.ToString("N");

    private static string NewGroup() => $"g{Guid.NewGuid():N}";

    private static string NewUsername() => $"u{Guid.NewGuid():N}"[..14];

    /// <summary>Kişi fikstürü: A temsil satırı (geçerli cep), B telefonsuz; aynı grup.</summary>
    private sealed record Person(Guid LicenseId, Guid A, Guid B, string AUsername, string BUsername, string Group);

    private static async Task<(HttpClient Client, Guid LicenseId)> NewLicenseAsync(ApiFactory factory)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-K-" + Guid.NewGuid().ToString("N")[..20],
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return (client, license.Id);
    }

    private static async Task WithDbAsync(ApiFactory factory, Action<LicenseDbContext> seed)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private static WpfCustomerProjection Projection(Guid licenseId, Guid id, string username, string platform,
        string? groupId, string? phone = null, string? fullName = null, bool purged = false, Guid? mergedInto = null)
        => new()
        {
            Id = id, LicenseId = licenseId, Platform = platform, Username = username,
            FullName = fullName, GroupId = groupId, Phone = phone, MergedIntoId = mergedInto,
            PurgedAt = purged ? DateTimeOffset.UtcNow.AddMinutes(-30) : null,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    /// <summary>Olay fikstürü: A (telefonlu, "Örnek Ad") ve B (telefonsuz) aynı grupta; sipariş yok.</summary>
    private static async Task<Person> SeedPersonAsync(ApiFactory factory, Guid licenseId,
        string aPlatform = "youtube", string bPlatform = "youtube")
    {
        var person = new Person(licenseId, Guid.NewGuid(), Guid.NewGuid(), NewUsername(), NewUsername(), NewGroup());
        await WithDbAsync(factory, db => db.WpfCustomerProjections.AddRange(
            Projection(licenseId, person.A, person.AUsername, aPlatform, person.Group, TestPhone.NewE164(), "Örnek Ad"),
            Projection(licenseId, person.B, person.BUsername, bPlatform, person.Group)));
        return person;
    }

    private static Task AddOrdersAsync(ApiFactory factory, Guid licenseId, string customerKey, string platform,
        string username, int count, decimal price = 100m)
        => WithDbAsync(factory, db =>
        {
            for (var i = 0; i < count; i++)
                db.Orders.Add(MakeListOrder(licenseId, customerKey, platform, username, "Takma " + i, price,
                    DateTimeOffset.UtcNow.AddDays(-1).AddMinutes(-i)));
        });

    private static async Task<JsonElement> ListAsync(HttpClient client, string query = "")
    {
        var resp = await client.GetAsync("/api/panel/customers" + query);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("customers").Clone();
    }

    private static async Task<JsonElement> CardAsync(HttpClient client, string key)
    {
        var resp = await client.GetAsync($"/api/panel/customers/{key}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    // ── Liste ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Liste_olay_fiksturunu_tek_satir_toplamla_doner()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId);
        await AddOrdersAsync(_factory, licenseId, N(p.B), "youtube", p.BUsername, 3);

        var customers = await ListAsync(client);

        customers.GetArrayLength().Should().Be(1);
        var row = customers[0];
        row.GetProperty("id").GetString().Should().Be(N(p.A));
        row.GetProperty("orderCount").GetInt32().Should().Be(3);
        row.GetProperty("totalSpent").GetDecimal().Should().Be(300m);
        row.GetProperty("memberCount").GetInt32().Should().Be(2);
        row.GetProperty("displayName").GetString().Should().Be("Örnek Ad");
        row.GetProperty("username").GetString().Should().Be(p.AUsername);
    }

    [Fact]
    public async Task Min_siparis_suzgeci_kisi_toplamina_uygulanir()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId);
        await AddOrdersAsync(_factory, licenseId, N(p.A), "youtube", p.AUsername, 1);
        await AddOrdersAsync(_factory, licenseId, N(p.B), "youtube", p.BUsername, 2);

        var customers = await ListAsync(client, "?minOrders=3");

        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be(N(p.A));
        customers[0].GetProperty("orderCount").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task Platform_suzgeci_aciksa_grup_haritasi_yine_tamdir()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId, aPlatform: "youtube", bPlatform: "instagram");
        await AddOrdersAsync(_factory, licenseId, N(p.A), "youtube", p.AUsername, 1);
        await AddOrdersAsync(_factory, licenseId, N(p.B), "instagram", p.BUsername, 2);

        var customers = await ListAsync(client, "?platforms=instagram");

        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be(N(p.A), "Id temsil satırıdır, süzgeç onu elese de");
        customers[0].GetProperty("orderCount").GetInt32().Should().Be(2, "platform süzgeci siparişe uygulanır");
    }

    [Fact]
    public async Task Liste_kopya_anahtarli_siparisi_kisinin_satirina_toplar()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId);
        var copy = Guid.NewGuid();
        await WithDbAsync(_factory, db => db.WpfCustomerProjections.Add(
            Projection(licenseId, copy, p.BUsername, "youtube", null, mergedInto: p.B)));
        await AddOrdersAsync(_factory, licenseId, N(p.B), "youtube", p.BUsername, 1);
        await AddOrdersAsync(_factory, licenseId, N(copy).ToUpperInvariant(), "youtube", p.BUsername, 1);

        var customers = await ListAsync(client);

        customers.GetArrayLength().Should().Be(1);
        customers[0].GetProperty("id").GetString().Should().Be(N(p.A));
        customers[0].GetProperty("orderCount").GetInt32().Should().Be(2);
    }

    // ── Kart ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Kart_B_den_ve_kopyadan_acilinca_ayni_kisi()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId);
        var copy = Guid.NewGuid();
        await WithDbAsync(_factory, db => db.WpfCustomerProjections.Add(
            Projection(licenseId, copy, p.BUsername, "youtube", null, mergedInto: p.B)));
        await AddOrdersAsync(_factory, licenseId, N(p.B), "youtube", p.BUsername, 2);
        await AddOrdersAsync(_factory, licenseId, N(copy), "youtube", p.BUsername, 1);

        foreach (var key in new[] { N(p.B), N(copy), N(p.A) })
        {
            var card = await CardAsync(client, key);
            card.GetProperty("orderCount").GetInt32().Should().Be(3, "kopya anahtarlı sipariş de kişinindir ({0})", key);
            card.GetProperty("customerId").GetString().Should().Be(N(p.A));
            card.GetProperty("displayName").GetString().Should().Be("Örnek Ad");
            var identities = card.GetProperty("identities");
            identities.GetArrayLength().Should().Be(2);
            identities.EnumerateArray().Select(i => i.GetProperty("customerId").GetString())
                .Should().BeEquivalentTo([N(p.A), N(p.B)]);
        }
    }

    [Fact]
    public async Task Kart_A_dan_acilinca_B_nin_aktif_kargolarini_gosterir()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId);
        await AddOrdersAsync(_factory, licenseId, N(p.B), "youtube", p.BUsername, 1);
        await WithDbAsync(_factory, db => db.Shipments.Add(new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = N(p.B), Status = ShipmentStatus.Held,
            CumulativeAmount = 100m, CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
            HeldAt = DateTimeOffset.UtcNow.AddHours(-2), UpdatedAt = DateTimeOffset.UtcNow,
        }));

        var card = await CardAsync(client, N(p.A));

        card.GetProperty("activeShipments").GetArrayLength().Should().Be(1);
        card.GetProperty("activeShipmentCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Kart_bakiye_anahtari_temsil_satiri()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId);
        var copy = Guid.NewGuid();
        await WithDbAsync(_factory, db => db.WpfCustomerProjections.Add(
            Projection(licenseId, copy, p.BUsername, "youtube", null, mergedInto: p.B)));
        await AddOrdersAsync(_factory, licenseId, N(p.B), "youtube", p.BUsername, 1);

        (await CardAsync(client, N(p.B))).GetProperty("wpfCustomerProjectionId").GetString().Should().Be(p.A.ToString());
        (await CardAsync(client, N(copy))).GetProperty("wpfCustomerProjectionId").GetString().Should().Be(p.A.ToString());

        // Sıfır siparişli kişide de.
        var empty = await SeedPersonAsync(_factory, licenseId);
        var card = await CardAsync(client, N(empty.B));
        card.GetProperty("orderCount").GetInt32().Should().Be(0);
        card.GetProperty("customerId").GetString().Should().Be(N(empty.A));
        card.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(empty.A.ToString());
        card.GetProperty("identities").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Kart_B_den_acilinca_Bakiye_Ekle_temsil_satirina_yazar()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId);
        await AddOrdersAsync(_factory, licenseId, N(p.B), "youtube", p.BUsername, 1);
        await WithDbAsync(_factory, db => db.CustomerBalances.Add(new CustomerBalance
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = p.B, Balance = 40m,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-3),
        }));

        var card = await CardAsync(client, N(p.B));
        var balanceKey = card.GetProperty("wpfCustomerProjectionId").GetGuid();
        var resp = await client.PostAsJsonAsync($"/api/panel/customers/{balanceKey}/balance/refund-full",
            new { Amount = 100m, Reason = "Hatalı ürün" });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var balances = await db.CustomerBalances.AsNoTracking()
                .Where(b => b.LicenseId == licenseId)
                .ToDictionaryAsync(b => b.WpfCustomerId, b => b.Balance);
            balances[p.A].Should().Be(100m, "Bakiye Ekle temsil satırına yazar (A2b)");
            balances[p.B].Should().Be(40m, "B'nin eski bakiyesi yerinde durur");
        }

        var details = await client.GetAsync($"/api/panel/customers/{balanceKey}/balance");
        using var doc = JsonDocument.Parse(await details.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("members").EnumerateArray()
            .Should().Contain(m => m.GetProperty("wpfCustomerId").GetGuid() == p.B
                                   && m.GetProperty("balance").GetDecimal() == 40m);
    }

    [Fact]
    public async Task Anahtar_kapaliyken_kart_bakiye_anahtari_acilan_kayit()
    {
        using var factory = new ScopeOffApiFactory();
        var (client, licenseId) = await NewLicenseAsync(factory);
        var p = await SeedPersonAsync(factory, licenseId);
        await AddOrdersAsync(factory, licenseId, N(p.A), "youtube", p.AUsername, 2);
        await AddOrdersAsync(factory, licenseId, N(p.B), "youtube", p.BUsername, 1);

        var card = await CardAsync(client, N(p.B));

        card.GetProperty("customerId").GetString().Should().Be(N(p.B));
        card.GetProperty("orderCount").GetInt32().Should().Be(1);
        card.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(p.B.ToString());

        var customers = await ListAsync(client);
        customers.GetArrayLength().Should().Be(2, "anahtar kapalıyken her satır kendi kişisidir");
    }

    [Fact]
    public async Task Projeksiyonu_olmayan_GUID_kartinda_bakiye_anahtari_null()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var unknown = Guid.NewGuid();
        await AddOrdersAsync(_factory, licenseId, N(unknown), "youtube", NewUsername(), 2);

        var card = await CardAsync(client, N(unknown));

        card.GetProperty("orderCount").GetInt32().Should().Be(2);
        card.GetProperty("customerId").GetString().Should().Be(N(unknown));
        card.GetProperty("wpfCustomerProjectionId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task GUID_siz_sipariste_bulunan_projeksiyon_temsil_satirina_cevrilir()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var p = await SeedPersonAsync(_factory, licenseId, aPlatform: "youtube", bPlatform: "instagram");
        var localKey = $"yerel-{Guid.NewGuid():N}";
        await AddOrdersAsync(_factory, licenseId, localKey, "instagram", p.BUsername, 1);

        var card = await CardAsync(client, localKey);

        card.GetProperty("customerId").GetString().Should().Be(localKey);
        card.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(p.A.ToString());
    }

    [Fact]
    public async Task Kart_silinmis_uyenin_tanitici_gostermez()
    {
        var (client, licenseId) = await NewLicenseAsync(_factory);
        var group = NewGroup();
        var live = Guid.NewGuid();
        var purged = Guid.NewGuid();
        var liveUser = NewUsername();
        var purgedUser = NewUsername();
        await WithDbAsync(_factory, db => db.WpfCustomerProjections.AddRange(
            Projection(licenseId, live, liveUser, "youtube", group, fullName: "Canlı Ad"),
            Projection(licenseId, purged, purgedUser, "youtube", group, TestPhone.NewE164(), purged: true)));
        await AddOrdersAsync(_factory, licenseId, N(purged), "youtube", purgedUser, 1);

        var resp = await client.GetAsync($"/api/panel/customers/{N(purged)}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var card = doc.RootElement;

        card.GetProperty("customerId").GetString().Should().Be(N(live), "canlı üye varsa temsil satırı canlıdır");
        card.GetProperty("displayName").GetString().Should().Be("Canlı Ad");
        card.GetProperty("orderCount").GetInt32().Should().Be(1, "silinmiş üyenin siparişi kişinindir (A3)");
        var gone = card.GetProperty("identities").EnumerateArray()
            .Single(i => i.GetProperty("customerId").GetString() == N(purged));
        gone.GetProperty("purged").GetBoolean().Should().BeTrue();
        gone.GetProperty("handle").ValueKind.Should().Be(JsonValueKind.Null);
        body.Should().NotContain(purgedUser, "silinmiş üyenin hesabı karta taşınmaz");
    }

    /// <summary>Kişi kapsamı kapalı (<c>CustomerPersonScope:Enabled=false</c>) fabrika.</summary>
    private sealed class ScopeOffApiFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["CustomerPersonScope:Enabled"] = "false",
        };
    }
}

/// <summary>
/// Panel müşteri listesi ve kartının kişi okumaları gerçek SQL Server'da (plan Görev 5 Step 3): <c>(LicenseId,
/// CustomerId)</c> gruplaması, süzgeçsiz grup haritası, kopya eşlemesi (<c>IgnoreQueryFilters</c>) ve kartın
/// <c>List.Contains</c> okumaları çevrilir. Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelCustomersControllerRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;

    public PanelCustomersControllerRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() => _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static string N(Guid id) => id.ToString("N");

    [Fact]
    public async Task Liste_gercek_SQL_de_cevrilir()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = Guid.NewGuid();
        var group = $"g{Guid.NewGuid():N}";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var copy = Guid.NewGuid();
        var spaced = Guid.NewGuid();
        var aUser = $"u{Guid.NewGuid():N}"[..14];
        var bUser = $"u{Guid.NewGuid():N}"[..14];
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Licenses.Add(new License
            {
                Id = licenseId, CustomerId = customerId, LicenseKey = "LDK-K-" + Guid.NewGuid().ToString("N")[..20],
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            });
            var now = DateTimeOffset.UtcNow;
            db.WpfCustomerProjections.AddRange(
                new WpfCustomerProjection
                {
                    Id = a, LicenseId = licenseId, Platform = "youtube", Username = aUser, FullName = "Örnek Ad",
                    GroupId = group, Phone = TestPhone.NewE164(), UpdatedAt = now,
                },
                new WpfCustomerProjection
                {
                    Id = b, LicenseId = licenseId, Platform = "instagram", Username = bUser, GroupId = group,
                    UpdatedAt = now,
                },
                new WpfCustomerProjection
                {
                    Id = copy, LicenseId = licenseId, Platform = "instagram", Username = bUser, MergedIntoId = b,
                    UpdatedAt = now,
                },
                new WpfCustomerProjection
                {
                    Id = spaced, LicenseId = licenseId, Platform = "youtube", Username = $"u{Guid.NewGuid():N}"[..14],
                    GroupId = group + " ", UpdatedAt = now,
                });
            foreach (var (key, platform, user) in new[]
                     {
                         (N(b), "instagram", bUser), (N(b), "instagram", bUser), (N(copy), "instagram", bUser),
                         (N(a), "youtube", aUser),
                     })
                db.Orders.Add(new Order
                {
                    Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = key, Platform = platform,
                    Username = user, DisplayName = "Takma", MessageText = "test", Price = 100m,
                    AddedAt = now.AddDays(-1), PrintedAt = now.AddDays(-1), UpdatedAt = now.AddDays(-1),
                });
            await db.SaveChangesAsync();
        }

        async Task<JsonElement> List(string query)
        {
            var resp = await client.GetAsync("/api/panel/customers" + query);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("customers").Clone();
        }

        var all = await List("");
        all.EnumerateArray().Select(c => c.GetProperty("id").GetString())
            .Should().BeEquivalentTo([N(a), N(spaced)], "sondaki boşluklu numara ayrı kişidir");
        var person = all.EnumerateArray().Single(c => c.GetProperty("id").GetString() == N(a));
        person.GetProperty("orderCount").GetInt32().Should().Be(4);
        person.GetProperty("memberCount").GetInt32().Should().Be(2);

        var instagram = await List("?platforms=instagram&minOrders=3&sort=name");
        instagram.GetArrayLength().Should().Be(1);
        instagram[0].GetProperty("id").GetString().Should().Be(N(a));
        instagram[0].GetProperty("orderCount").GetInt32().Should().Be(3);

        var cardResp = await client.GetAsync($"/api/panel/customers/{N(copy)}");
        cardResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var card = JsonDocument.Parse(await cardResp.Content.ReadAsStringAsync());
        card.RootElement.GetProperty("customerId").GetString().Should().Be(N(a));
        card.RootElement.GetProperty("orderCount").GetInt32().Should().Be(4);
        card.RootElement.GetProperty("wpfCustomerProjectionId").GetString().Should().Be(a.ToString());
    }
}
