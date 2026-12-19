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
/// D13 (plan 2026-12-18, tasarım §6 "Panel ucu ve tekrar güvencesi"): müşteri kartından yayın dışı satış
/// (<c>POST api/panel/customers/{customerId}/off-broadcast-sales</c>) ve kargoya çıkmamış satırların toplu iptali
/// (<c>POST …/order-cancellations</c>). İki uç yalnız <c>orders</c> ister; kiracı denetimi ve lisans
/// <c>LocateForTenantAsync</c>'tendir. Panelin <c>requestId</c>'si komut kimliğidir: aynı kimlik ve içerik ilk sonucu alır.
/// Komut yükünün müşterisi rotadaki ham kimliktir, asıl kayıt komut uygulanırken çözülür; iki deneme arasında müşteri
/// birleştirilse de tekrar aynı özeti üretir. Satış ve iptal gün kilidi, ürün kilidi ve kargo kilidi altında yazılır;
/// bunlar InMemory'de kanıtlanamaz: gerçek SQL Server, her senaryoda ayrı veritabanı.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelOffBroadcastSalesControllerTests(SqlServerContainerFixture sql)
{
    private const string OffBroadcastMin = "0.9.20";
    private const string CustomerNotSynced = "customer-not-synced";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    private static readonly string[] SaleFields = ["requestId", "sessionId", "sessionTitle", "orders"];
    private static readonly string[] SaleOrderFields = ["id", "code", "messageText", "price"];
    private static readonly string[] CancelFields = ["requestId", "cancelled"];
    private static readonly string[] CurrentFields = ["id", "version", "cancelled"];

    /// <summary>Retin üyeleri: ProblemDetails'in standartları ve panele izin verilen ekler (PA-01).</summary>
    private static readonly string[] ProblemFields =
        ["type", "title", "status", "detail", "instance", "traceId", "orderIds", "productIds", "orderId", "current"];

    private enum Phase { Live, Released }

    private sealed class Factory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
            ["OffBroadcast:MinClientVersion"] = OffBroadcastMin,
        };
    }

    /// <summary>
    /// "Ürün ekle" yalnız <c>orders</c> ister: sahip ve yalnız <c>orders</c> açık eleman 200 alır ve satış günün yayın dışı
    /// oturumuna yazılır; yalnız <c>customers</c>, yalnız <c>returns</c> ve boş seçim 403 <c>section-forbidden</c>, anonim
    /// 401, başka hesabın müşterisi 404, GUID olmayan müşteri 409 <c>customer-not-synced</c>, boş <c>requestId</c> 400.
    /// Aynı istek kimliği aynı gövdeyle ikinci kez 200 ve aynı yanıtı alır, ikinci satış yazılmaz. Reddedilen istekler
    /// hiçbir şey yazmaz.
    /// </summary>
    [Fact]
    public async Task UrunEkle_IzinVeKapsam()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account);
        var customer = await AddProjectionAsync(factory, license);
        var product = await AddProductAsync(factory, license);
        var ordersOnly = await OperatorClientAsync(factory, license, PanelSection.Orders);

        var (_, foreignAccount, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignLicense = await AddLicenseAsync(factory, foreignAccount);
        var foreignCustomer = await AddProjectionAsync(factory, foreignLicense);

        var sold = new List<Guid>();
        foreach (var client in new[] { owner, ordersOnly })
        {
            var requestId = Guid.NewGuid();
            var newOrderId = Guid.NewGuid();
            var body = SaleBody(requestId, newOrderId, product.Id, 149.90m);

            var (status, raw) = await PostAsync(client, SalePath(customer), body);
            status.Should().Be(HttpStatusCode.OK, raw);
            var result = Parse(raw);
            FieldsOf(result).Should().BeEquivalentTo(SaleFields);
            result.GetProperty("requestId").GetGuid().Should().Be(requestId);
            var orders = result.GetProperty("orders").EnumerateArray().ToList();
            orders.Should().ContainSingle();
            FieldsOf(orders[0]).Should().BeEquivalentTo(SaleOrderFields);
            orders[0].GetProperty("id").GetGuid().Should().Be(newOrderId);
            orders[0].GetProperty("code").GetString().Should().Be(product.Code);
            orders[0].GetProperty("messageText").GetString().Should().Be(product.Name);
            orders[0].GetProperty("price").GetDecimal().Should().Be(149.90m);

            var sessionId = result.GetProperty("sessionId").GetGuid();
            var session = await ReadAsync(factory, db => db.StreamSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId));
            session.LicenseId.Should().Be(license);
            session.OffBroadcastDay.Should().NotBeNull("satış günün yayın dışı oturumuna yazılır");
            result.GetProperty("sessionTitle").GetString().Should().Be(session.Title);
            var order = await ReadAsync(factory, db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == newOrderId));
            order.SessionId.Should().Be(sessionId);
            order.CustomerId.Should().Be(customer.ToString("N"));

            // Aynı istek kimliği, aynı gövde: kayıtlı sonuç, ikinci satış yok.
            var (again, rawAgain) = await PostAsync(client, SalePath(customer), body);
            again.Should().Be(HttpStatusCode.OK, rawAgain);
            rawAgain.Should().Be(raw, "aynı istek ilk yanıtı alır");
            sold.Add(newOrderId);
        }
        (await FootprintAsync(factory, license)).Should().Be(new Footprint(2, 1, 2), "iki satış, tek gün oturumu");

        foreach (var sections in new[] { PanelSection.Customers, PanelSection.Returns, PanelSection.None })
        {
            var denied = await OperatorClientAsync(factory, license, sections);
            var (status, raw) = await PostAsync(denied, SalePath(customer),
                SaleBody(Guid.NewGuid(), Guid.NewGuid(), product.Id, 10m));
            status.Should().Be(HttpStatusCode.Forbidden, $"{sections}: {raw}");
            TitleOf(raw).Should().Be(PanelAccessFilter.SectionForbiddenTitle, sections.ToString());
        }

        using (var anonymous = factory.CreateClient())
        {
            var (status, _) = await PostAsync(anonymous, SalePath(customer),
                SaleBody(Guid.NewGuid(), Guid.NewGuid(), product.Id, 10m));
            status.Should().Be(HttpStatusCode.Unauthorized);
        }

        foreach (var client in new[] { owner, ordersOnly })
        {
            var (foreign, raw) = await PostAsync(client, SalePath(foreignCustomer),
                SaleBody(Guid.NewGuid(), Guid.NewGuid(), product.Id, 10m));
            foreign.Should().Be(HttpStatusCode.NotFound, $"başka hesabın müşterisi: {raw}");

            var (unsynced, rawUnsynced) = await PostAsync(client,
                $"/api/panel/customers/eski-{Guid.NewGuid():N}/off-broadcast-sales",
                SaleBody(Guid.NewGuid(), Guid.NewGuid(), product.Id, 10m));
            unsynced.Should().Be(HttpStatusCode.Conflict, rawUnsynced);
            TitleOf(rawUnsynced).Should().Be(CustomerNotSynced);

            var (empty, rawEmpty) = await PostAsync(client, SalePath(customer),
                SaleBody(Guid.Empty, Guid.NewGuid(), product.Id, 10m));
            empty.Should().Be(HttpStatusCode.BadRequest, rawEmpty);
        }

        (await FootprintAsync(factory, license)).Should().Be(new Footprint(2, 1, 2), "retler hiçbir şey yazmaz");
        (await FootprintAsync(factory, foreignLicense)).Should().Be(new Footprint(0, 0, 0));
        (await ReadAsync(factory, db => db.Orders.AsNoTracking().Where(o => o.LicenseId == license)
                .Select(o => o.Id).ToListAsync()))
            .Should().BeEquivalentTo(sold);
    }

    /// <summary>
    /// İlk satıştan sonra müşteri başka bir kayda birleştirilir. Panel yanıtını kaybettiği isteği aynı kimlik, aynı
    /// gövde ve aynı (artık kopya olan) müşteri rotasıyla yeniden gönderir: yük ham kimliği taşıdığı için özet aynıdır,
    /// istek 200 ve ilk sonucu alır, <c>content-conflict</c> yoktur, ikinci satış yazılmaz.
    /// </summary>
    [Fact]
    public async Task Tekrar_BirlesmeArasi_AyniSonuc()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account);
        var customer = await AddProjectionAsync(factory, license);
        var product = await AddProductAsync(factory, license);
        var body = SaleBody(Guid.NewGuid(), Guid.NewGuid(), product.Id, 75m);

        var (first, rawFirst) = await PostAsync(owner, SalePath(customer), body);
        first.Should().Be(HttpStatusCode.OK, rawFirst);

        // Masaüstü müşteriyi başka bir kayda birleştirdi; projeksiyon kopyaya döndü.
        var survivor = await AddProjectionAsync(factory, license);
        await WithDbAsync(factory, async db =>
            (await db.WpfCustomerProjections.SingleAsync(p => p.Id == customer)).MergedIntoId = survivor);

        var (second, rawSecond) = await PostAsync(owner, SalePath(customer), body);
        second.Should().Be(HttpStatusCode.OK, rawSecond);
        TitleOf(rawSecond).Should().NotBe("content-conflict");
        rawSecond.Should().Be(rawFirst, "tekrar ilk sonucu alır");
        (await FootprintAsync(factory, license)).Should().Be(new Footprint(1, 1, 1), "ikinci satış yazılmaz");
    }

    /// <summary>
    /// Toplu iptalin retleri ProblemDetails'tir: <c>title</c> komutun kodu (<c>selection-changed</c>, <c>stale</c>,
    /// <c>session-live</c>, <c>mode-off</c>), 409. Retin <c>current</c>'ı yalnız sipariş kimliği, sürüm ve iptal durumu
    /// taşır; ad, kullanıcı adı ve mesaj metni yanıtın hiçbir yerinde yoktur (seçimdeki başka müşterinin satırı dahil).
    /// Başarı <c>{requestId, cancelled}</c>; aynı istek ilk yanıtı alır. Ucun kuralları "Ürün ekle"ninkiyle aynıdır:
    /// yalnız <c>customers</c>, yalnız <c>returns</c> ve boş seçim 403 <c>section-forbidden</c>, anonim 401, başka hesabın
    /// müşterisi 404, GUID olmayan müşteri 409 <c>customer-not-synced</c>, boş <c>requestId</c> 400; hiçbiri yazmaz.
    /// </summary>
    [Fact]
    public async Task TopluIptal_RetBicimi()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account);
        var customer = await AddProjectionAsync(factory, license);
        var other = await AddProjectionAsync(factory, license);
        var person = customer.ToString("N");
        var released = await AddSessionAsync(factory, license, Phase.Released);
        var live = await AddSessionAsync(factory, license, Phase.Live);
        var shipped = await AddShipmentAsync(factory, license, person, ShipmentStatus.Shipped);

        var open = NewOrder(license, released, person);
        var inShipped = NewOrder(license, released, person, o => o.ShipmentId = shipped);
        var foreign = NewOrder(license, released, other.ToString("N"));
        var onAir = NewOrder(license, live, person);
        var spare = NewOrder(license, released, person);
        var all = new[] { open, inShipped, foreign, onAir, spare };
        await WithDbAsync(factory, db =>
        {
            db.Orders.AddRange(all);
            return Task.CompletedTask;
        });
        var personal = all.SelectMany(o => new[] { o.DisplayName!, o.Username, o.MessageText }).ToList();
        var path = CancelPath(customer);

        // Başarı: kargoya çıkmamış satır iptal edilir; tekrar ilk yanıtı alır.
        var requestId = Guid.NewGuid();
        var cancel = CancelBody(requestId, (open.Id, open.SyncVersion));
        var (ok, rawOk) = await PostAsync(owner, path, cancel);
        ok.Should().Be(HttpStatusCode.OK, rawOk);
        var result = Parse(rawOk);
        FieldsOf(result).Should().BeEquivalentTo(CancelFields);
        result.GetProperty("requestId").GetGuid().Should().Be(requestId);
        result.GetProperty("cancelled").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(open.Id);
        var (okAgain, rawOkAgain) = await PostAsync(owner, path, cancel);
        okAgain.Should().Be(HttpStatusCode.OK, rawOkAgain);
        rawOkAgain.Should().Be(rawOk);
        var cancelledVersion = await ReadAsync(factory, db => db.Orders.AsNoTracking()
            .Where(o => o.Id == open.Id).Select(o => o.SyncVersion).SingleAsync());
        cancelledVersion.Should().BeGreaterThan(open.SyncVersion);

        // stale: eski sürüm; current güncel sürümü ve iptal durumunu verir.
        var stale = await RejectedAsync(owner, path, "stale", personal, (open.Id, open.SyncVersion));
        CurrentOf(stale).Should().Equal((open.Id, cancelledVersion, true));

        // selection-changed: Shipped dosyadaki satır.
        var changed = await RejectedAsync(owner, path, "selection-changed", personal,
            (inShipped.Id, inShipped.SyncVersion));
        CurrentOf(changed).Should().Equal((inShipped.Id, inShipped.SyncVersion, false));

        // selection-changed: seçimde başka müşterinin satırı; current onu da yalnız kimlik ve sürümle verir.
        var mixed = await RejectedAsync(owner, path, "selection-changed", personal,
            (inShipped.Id, inShipped.SyncVersion), (foreign.Id, foreign.SyncVersion));
        CurrentOf(mixed).Should().BeEquivalentTo(new[]
        {
            (inShipped.Id, inShipped.SyncVersion, false), (foreign.Id, foreign.SyncVersion, false),
        });

        // session-live: canlı yayındaki satır. Masaüstünün ekleri (yayının sahibi bilgisayarın adı, son sinyali, yayın
        // kimliği) panele taşınmaz (PA-01).
        var onAirProblem = await RejectedAsync(owner, path, "session-live", personal, (onAir.Id, onAir.SyncVersion));
        FieldsOf(onAirProblem).Should().NotContain(["machine", "ownerLastSeenAt", "sessionId"]);

        // Ucun kuralları: aksi hâlde iptal edilebilir satır (spare) hiçbir retle yazılmaz.
        var spareLine = (spare.Id, spare.SyncVersion);
        foreach (var sections in new[] { PanelSection.Customers, PanelSection.Returns, PanelSection.None })
        {
            var denied = await OperatorClientAsync(factory, license, sections);
            var (status, raw) = await PostAsync(denied, path, CancelBody(Guid.NewGuid(), spareLine));
            status.Should().Be(HttpStatusCode.Forbidden, $"{sections}: {raw}");
            TitleOf(raw).Should().Be(PanelAccessFilter.SectionForbiddenTitle, sections.ToString());
        }
        using (var anonymous = factory.CreateClient())
        {
            var (status, _) = await PostAsync(anonymous, path, CancelBody(Guid.NewGuid(), spareLine));
            status.Should().Be(HttpStatusCode.Unauthorized);
        }
        var (_, foreignAccount, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignCustomer = await AddProjectionAsync(factory, await AddLicenseAsync(factory, foreignAccount));
        var (notFound, rawNotFound) = await PostAsync(owner, CancelPath(foreignCustomer),
            CancelBody(Guid.NewGuid(), spareLine));
        notFound.Should().Be(HttpStatusCode.NotFound, $"başka hesabın müşterisi: {rawNotFound}");
        var (unsynced, rawUnsynced) = await PostAsync(owner,
            $"/api/panel/customers/eski-{Guid.NewGuid():N}/order-cancellations", CancelBody(Guid.NewGuid(), spareLine));
        unsynced.Should().Be(HttpStatusCode.Conflict, rawUnsynced);
        TitleOf(rawUnsynced).Should().Be(CustomerNotSynced);
        var (empty, rawEmpty) = await PostAsync(owner, path, CancelBody(Guid.Empty, spareLine));
        empty.Should().Be(HttpStatusCode.BadRequest, rawEmpty);

        // mode-off: satış senkronu kapalı.
        await WithDbAsync(factory, async db =>
            (await db.Licenses.SingleAsync(l => l.Id == license)).SalesSyncMode = SalesSyncMode.Off);
        await RejectedAsync(owner, path, "mode-off", personal, (inShipped.Id, inShipped.SyncVersion));

        var rows = await ReadAsync(factory, db => db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == license).ToDictionaryAsync(o => o.Id));
        rows.Values.Where(o => o.CancelledAt is not null).Select(o => o.Id).Should().Equal(open.Id);
        rows[inShipped.Id].SyncVersion.Should().Be(inShipped.SyncVersion, "retler yazmaz");
        rows[foreign.Id].SyncVersion.Should().Be(foreign.SyncVersion);
        rows[onAir.Id].SyncVersion.Should().Be(onAir.SyncVersion);
        rows[spare.Id].SyncVersion.Should().Be(spare.SyncVersion, "ucun retleri yazmaz");
    }

    // ---- kurulum ----

    private static void ExpectSqlServer(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    private static async Task WithDbAsync(ApiFactory factory, Func<LicenseDbContext, Task> action)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        await action(db);
        await db.SaveChangesAsync();
    }

    private static async Task<T> ReadAsync<T>(ApiFactory factory, Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    /// <summary>Satış senkronu On, yayın dışı satış açık (damga dolu, alt sürüm ayarlı), eleman kutucukları açık.</summary>
    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid account)
    {
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = account, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 2, IssuedAt = now, ExpiresAt = now.AddDays(30),
            SalesSyncMode = SalesSyncMode.On, SalesSyncModeChangedAt = now.AddDays(-1),
            OperatorSectionsEnabledAt = now, OffBroadcastSalesEnabledAt = now.AddDays(-1),
        };
        await WithDbAsync(factory, db =>
        {
            db.Licenses.Add(license);
            return Task.CompletedTask;
        });
        return license.Id;
    }

    private static async Task<Guid> AddProjectionAsync(ApiFactory factory, Guid licenseId)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "instagram", Username = $"u-{Guid.NewGuid():N}",
                DisplayName = $"ad-{Guid.NewGuid():N}", UpdatedAt = T0,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Eksensiz katalog ürünü.</summary>
    private static async Task<Product> AddProductAsync(ApiFactory factory, Guid licenseId)
    {
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = "SK" + Guid.NewGuid().ToString("N")[..8],
            Name = "Yayın Dışı Ürün", NameSearch = "yayin disi urun", DefaultPrice = 120m,
            CreatedAt = T0, UpdatedAt = T0,
        };
        await WithDbAsync(factory, db =>
        {
            db.Products.Add(product);
            return Task.CompletedTask;
        });
        return product;
    }

    private static async Task<Guid> AddSessionAsync(ApiFactory factory, Guid licenseId, Phase phase)
    {
        var session = new StreamSession
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Title = "Akşam yayını", StartedAt = T0.AddHours(-2),
            EndedAt = phase == Phase.Live ? null : T0.AddHours(-1),
            ReleasedAt = phase == Phase.Released ? T0.AddHours(-1) : null,
            Platforms = "instagram", UpdatedAt = T0, OwnerReplicaId = Guid.NewGuid(), OwnerMachineName = "PC-A",
        };
        await WithDbAsync(factory, db =>
        {
            db.StreamSessions.Add(session);
            return Task.CompletedTask;
        });
        return session.Id;
    }

    private static async Task<Guid> AddShipmentAsync(
        ApiFactory factory, Guid licenseId, string customerId, ShipmentStatus status)
    {
        var shipment = new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customerId, Status = status,
            CumulativeAmount = 0m, CreatedAt = T0, UpdatedAt = T0, Version = 1,
            ShippedAt = status == ShipmentStatus.Shipped ? T0 : null,
        };
        await WithDbAsync(factory, db =>
        {
            db.Shipments.Add(shipment);
            return Task.CompletedTask;
        });
        return shipment.Id;
    }

    private static Order NewOrder(Guid licenseId, Guid sessionId, string customerId, Action<Order>? shape = null)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, SessionId = sessionId, CustomerId = customerId,
            Platform = "instagram", Username = $"u-{Guid.NewGuid():N}", DisplayName = $"ad-{Guid.NewGuid():N}",
            MessageText = $"ürün-{Guid.NewGuid():N}", Code = "A1", Price = 100m, AddedAt = T0, UpdatedAt = T0,
            PrintedAt = T0, SyncVersion = 1, OriginReplicaId = Guid.NewGuid(), SessionReleasedAt = T0.AddHours(-1),
        };
        shape?.Invoke(order);
        return order;
    }

    /// <summary>Lisansın yazım izi: siparişler, yayın dışı oturumlar, komut günlüğü.</summary>
    private sealed record Footprint(int Orders, int OffBroadcastSessions, int Logs);

    private static Task<Footprint> FootprintAsync(ApiFactory factory, Guid licenseId) =>
        ReadAsync(factory, async db => new Footprint(
            await db.Orders.CountAsync(o => o.LicenseId == licenseId),
            await db.StreamSessions.CountAsync(s => s.LicenseId == licenseId && s.OffBroadcastDay != null),
            await db.SalesCommandLogs.CountAsync(c => c.LicenseId == licenseId)));

    /// <summary>Verilen bölümlerle eleman açar (lisansın kutucukları açık) ve güncel panel başlığıyla giriş yapar.</summary>
    private static async Task<HttpClient> OperatorClientAsync(ApiFactory factory, Guid licenseId, PanelSection sections)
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
                PasswordHash = hasher.Hash(girisDegeri), Role = OperatorRoles.Staff, SectionMask = (int)sections,
                CreatedAt = DateTimeOffset.UtcNow,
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

    // ---- istek ----

    private static string SalePath(Guid customerId) => $"/api/panel/customers/{customerId:N}/off-broadcast-sales";

    private static string CancelPath(Guid customerId) => $"/api/panel/customers/{customerId:N}/order-cancellations";

    /// <summary>Panelin gönderdiği biçim (<c>AddOffBroadcastSaleRequest</c>): tek eksensiz satır.</summary>
    private static object SaleBody(Guid requestId, Guid newOrderId, Guid productId, decimal price) => new
    {
        requestId,
        lines = new[]
        {
            new { newOrderId, productId, productVariantId = (Guid?)null, price, zeroPriceConfirmed = false },
        },
    };

    /// <summary>Panelin gönderdiği biçim (<c>CancelOrdersRequest</c>): satırlar okunan sürümleriyle.</summary>
    private static object CancelBody(Guid requestId, params (Guid OrderId, int Version)[] lines) => new
    {
        requestId,
        lines = lines.Select(l => new { orderId = l.OrderId, version = l.Version }).ToArray(),
        reason = "musteri-vazgecti",
    };

    private static async Task<(HttpStatusCode Status, string Raw)> PostAsync(HttpClient client, string path, object body)
    {
        using var resp = await client.PostAsJsonAsync(path, body, Web);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Yeni istek kimliğiyle iptal gönderir; 409 ve beklenen <c>title</c> ister. Yanıtta kişisel metin yoktur, üyeleri
    /// <see cref="ProblemFields"/>'tandır; varsa <c>current</c>'ın her öğesi yalnız <see cref="CurrentFields"/> taşır.
    /// </summary>
    private static async Task<JsonElement> RejectedAsync(
        HttpClient client, string path, string title, IReadOnlyList<string> personal,
        params (Guid OrderId, int Version)[] lines)
    {
        var (status, raw) = await PostAsync(client, path, CancelBody(Guid.NewGuid(), lines));
        status.Should().Be(HttpStatusCode.Conflict, raw);
        TitleOf(raw).Should().Be(title, raw);
        foreach (var text in personal) raw.Should().NotContain(text, $"{title}: ad ve mesaj metni yanıtta yok");
        var problem = Parse(raw);
        FieldsOf(problem).Should().BeSubsetOf(ProblemFields, $"{title}: yalnız izinli ekler");
        if (problem.TryGetProperty("current", out var current))
            foreach (var row in current.EnumerateArray())
                FieldsOf(row).Should().BeEquivalentTo(CurrentFields, title);
        return problem;
    }

    // ---- yanıt ----

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

    private static List<(Guid Id, int Version, bool Cancelled)> CurrentOf(JsonElement problem) =>
        problem.GetProperty("current").EnumerateArray()
            .Select(r => (r.GetProperty("id").GetGuid(), r.GetProperty("version").GetInt32(),
                r.GetProperty("cancelled").GetBoolean()))
            .ToList();

    private static IEnumerable<string> FieldsOf(JsonElement element)
        => element.EnumerateObject().Select(p => p.Name).ToList();

    private static string? TitleOf(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }
}
