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
/// D10 (plan 2026-12-18, tasarım §6 "Toplu iptalin sunucu yolu"): müşteri kartının iptal okuması
/// (<c>GET api/panel/customers/{customerId}/sales-actions</c>). Kişinin asıl ve kopya kayıtlarındaki, kargoya çıkmamış,
/// devredilmiş yayındaki BÜTÜN satırlar gelir (kartın son 20 siparişi yetmez); canlı ve devrediliyor yayındaki satırlar
/// yalnız sayılır. Kural <c>UnshippedCancellation.IsEligible</c>'dır, toplu iptal (D11) de onu kullanır. Uç yalnız
/// <c>orders</c> ister. Sorgunun SQL çevirisi (kopya kimlikleri, kargo alt sorgusu, oturum birleşimi) InMemory'de
/// kanıtlanamaz: gerçek SQL Server, her senaryoda ayrı veritabanı.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelSalesActionsTests(SqlServerContainerFixture sql)
{
    private const string OffBroadcastMin = "0.9.20";
    private const string CustomerNotSynced = "customer-not-synced";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    private static readonly string[] Fields =
        ["modeOn", "offBroadcastReady", "orders", "liveOrderCount", "truncated", "offBroadcastReason"];

    /// <summary>Mod On'da sona satış hesabı eklenir (birleşik müşteri spec'i 2026-12-21 §7.2); mod Off'ta alan yok.</summary>
    private static readonly string[] FieldsOn = [.. Fields, "saleCustomerId"];

    private static readonly string[] OrderFields =
    [
        "id", "version", "code", "messageText", "price", "addedAt", "printed", "sessionTitle", "offBroadcast",
        "shipmentStatus",
    ];

    private enum Phase { Live, HandingOver, Released }

    /// <summary>Panelin beklediği satır; karşılaştırma için tohumdan kurulur.</summary>
    private sealed record Row(
        Guid Id, int Version, string? Code, string MessageText, decimal Price, DateTimeOffset AddedAt, bool Printed,
        string? SessionTitle, bool OffBroadcast, string? ShipmentStatus);

    /// <param name="offBroadcastMin">Yayın dışı satışın masaüstü alt sürümü; boş = tanımsız (bugünkü prod hâli).</param>
    private sealed class Factory(string connection, string offBroadcastMin = OffBroadcastMin)
        : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
            ["OffBroadcast:MinClientVersion"] = offBroadcastMin,
        };
    }

    /// <summary>
    /// Üç devredilmiş oturumda (biri yayın dışı gün) 45 uygun satır 45 olarak, en yenisi önde gelir. Kopya kaydın
    /// satırları dahildir; başka müşterinin, Shipped dosyadaki, iptal edilmiş, kargo ücreti ve geçici yedek satırları
    /// gelmez. Pending, Held ve RecipientPays dosyadakiler ile bağsızlar gelir. Canlı ve devrediliyor yayındaki satırlar
    /// listede değil <c>liveOrderCount</c> içindedir. Kopya kimliğiyle istek aynı listeyi verir. Uygun satır 500'ü aşınca
    /// en yeni 500 ve <c>truncated=true</c>.
    /// </summary>
    [Fact]
    public async Task Liste_SonYirmiyleSinirliDegil()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account, SalesSyncMode.On, offBroadcastEnabledAt: T0.AddDays(-1));
        var canonical = await AddProjectionAsync(factory, license);
        var copy = await AddProjectionAsync(factory, license, mergedInto: canonical);
        var other = await AddProjectionAsync(factory, license);
        var person = canonical.ToString("N");

        var monday = await AddSessionAsync(factory, license, "Pazartesi yayını", Phase.Released);
        var wednesday = await AddSessionAsync(factory, license, "Çarşamba yayını", Phase.Released);
        var day = await AddSessionAsync(factory, license, "Yayın dışı satışlar — 01.12", Phase.Released,
            offBroadcastDay: new DateOnly(2026, 12, 1));
        var live = await AddSessionAsync(factory, license, "Canlı yayın", Phase.Live);
        var handingOver = await AddSessionAsync(factory, license, "Devrediliyor", Phase.HandingOver);

        var pending = await AddShipmentAsync(factory, license, person, ShipmentStatus.Pending);
        var held = await AddShipmentAsync(factory, license, person, ShipmentStatus.Held);
        var recipientPays = await AddShipmentAsync(factory, license, person, ShipmentStatus.RecipientPays);
        var shipped = await AddShipmentAsync(factory, license, person, ShipmentStatus.Shipped);

        var sessions = new[] { monday, wednesday, day };
        var files = new (Shipment? File, string? Status)[]
            { (null, null), (pending, "pending"), (held, "held"), (recipientPays, "recipientpays") };
        var expected = new List<Row>();
        var eligible = new List<Order>();
        for (var i = 0; i < 45; i++)
        {
            var (session, title, offBroadcast) = sessions[i / 15];
            var (file, status) = files[i % 4];
            var order = NewOrder(license, session, i % 5 == 0 ? copy.ToString("N") : person, T0.AddMinutes(i),
                o =>
                {
                    o.ShipmentId = file?.Id;
                    o.PrintedAt = i % 2 == 0 ? o.AddedAt : null;
                    o.SyncVersion = 1 + i % 3;
                    o.Price = 100m + i;
                    o.Code = $"SK{i}";
                });
            eligible.Add(order);
            expected.Add(new Row(order.Id, order.SyncVersion, order.Code, order.MessageText, order.Price, order.AddedAt,
                order.PrintedAt is not null, title, offBroadcast, status));
        }

        var excluded = new[]
        {
            NewOrder(license, monday.Id, person, T0.AddHours(5), o => o.ShipmentId = shipped.Id),
            NewOrder(license, monday.Id, person, T0.AddHours(5), o => o.CancelledAt = o.AddedAt),
            NewOrder(license, monday.Id, person, T0.AddHours(5), o => o.IsShippingFee = true),
            NewOrder(license, monday.Id, person, T0.AddHours(5), o => o.IsTentativeBackup = true),
            NewOrder(license, monday.Id, other.ToString("N"), T0.AddHours(5)),
        };
        var liveRows = new[]
        {
            NewOrder(license, live.Id, person, T0.AddHours(6)),
            NewOrder(license, live.Id, copy.ToString("N"), T0.AddHours(6)),
            NewOrder(license, handingOver.Id, person, T0.AddHours(6), o => o.ShipmentId = pending.Id),
            // Canlı yayında da iptal edilmiş veya Shipped dosyadaki satır sayılmaz.
            NewOrder(license, live.Id, person, T0.AddHours(6), o => o.CancelledAt = o.AddedAt),
            NewOrder(license, handingOver.Id, person, T0.AddHours(6), o => o.ShipmentId = shipped.Id),
        };
        await AddOrdersAsync(factory, eligible.Concat(excluded).Concat(liveRows));

        var byCanonical = await GetActionsAsync(owner, canonical);
        FieldsOf(byCanonical).Should().BeEquivalentTo(FieldsOn);
        byCanonical.GetProperty("saleCustomerId").GetString().Should().Be(person, "tek hesaplı kişinin satış hesabı");
        byCanonical.GetProperty("modeOn").GetBoolean().Should().BeTrue();
        byCanonical.GetProperty("offBroadcastReady").GetBoolean().Should().BeTrue("damga dolu, alt sürüm ayarlı");
        byCanonical.GetProperty("offBroadcastReason").ValueKind.Should().Be(JsonValueKind.Null, "kapı açıkken neden yok");
        byCanonical.GetProperty("truncated").GetBoolean().Should().BeFalse();
        byCanonical.GetProperty("liveOrderCount").GetInt32().Should().Be(3, "canlı ve devrediliyor yayındaki satırlar");

        var orders = byCanonical.GetProperty("orders").EnumerateArray().ToList();
        orders.Should().HaveCount(45, "son 20 ile sınırlı değil");
        FieldsOf(orders[0]).Should().BeEquivalentTo(OrderFields);
        orders.Select(ToRow).Should().Equal(expected.OrderByDescending(r => r.AddedAt), "en yeni önde");

        var byCopy = await GetActionsAsync(owner, copy);
        byCopy.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetGuid())
            .Should().Equal(orders.Select(o => o.GetProperty("id").GetGuid()), "kopya kimliği asıl kayda çözülür");
        byCopy.GetProperty("liveOrderCount").GetInt32().Should().Be(3);
        byCopy.GetProperty("saleCustomerId").GetString().Should().Be(person, "kopya kimliği asıl kayda çözülür");

        // 500'ü aşan uygun satır: en yeni 500, en eski beşi dışarıda.
        var newer = Enumerable.Range(0, 460)
            .Select(j => NewOrder(license, wednesday.Id, person, T0.AddDays(2).AddMinutes(j)))
            .ToList();
        await AddOrdersAsync(factory, newer);

        var capped = await GetActionsAsync(owner, canonical);
        capped.GetProperty("truncated").GetBoolean().Should().BeTrue();
        capped.GetProperty("liveOrderCount").GetInt32().Should().Be(3);
        var newest = newer.Concat(eligible).OrderByDescending(o => o.AddedAt).Take(500).Select(o => o.Id).ToList();
        capped.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetGuid())
            .Should().Equal(newest);
        newest.Should().NotIntersectWith(eligible.Take(5).Select(o => o.Id));
    }

    /// <summary>
    /// Uç yalnız <c>orders</c> ister: sahip ve yalnız <c>orders</c> açık eleman 200 alır; yalnız <c>customers</c>, yalnız
    /// <c>returns</c> ve boş seçim 403 <c>section-forbidden</c>, anonim 401, başka hesabın müşterisi 404, GUID olmayan
    /// müşteri kimliği 409 <c>customer-not-synced</c>. Yanıt önbelleğe alınmaz. Mod Off'ta <c>modeOn=false</c> ve boş
    /// liste döner.
    /// </summary>
    [Fact]
    public async Task SatisIslemleri_YalnizSiparisIzni()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account, SalesSyncMode.On, offBroadcastEnabledAt: null);
        var customer = await AddProjectionAsync(factory, license);
        var session = await AddSessionAsync(factory, license, "Akşam yayını", Phase.Released);
        var order = NewOrder(license, session.Id, customer.ToString("N"), T0);

        var (foreignOwner, foreignAccount, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignLicense = await AddLicenseAsync(factory, foreignAccount, SalesSyncMode.On, offBroadcastEnabledAt: null);
        var foreignCustomer = await AddProjectionAsync(factory, foreignLicense);
        var foreignSession = await AddSessionAsync(factory, foreignLicense, "Akşam yayını", Phase.Released);
        await AddOrdersAsync(factory,
            [order, NewOrder(foreignLicense, foreignSession.Id, foreignCustomer.ToString("N"), T0)]);

        var ordersOnly = await OperatorClientAsync(factory, license, PanelSection.Orders);
        var path = PathOf(customer);

        foreach (var client in new[] { owner, ordersOnly })
        {
            using var resp = await client.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            resp.Headers.CacheControl.Should().NotBeNull();
            resp.Headers.CacheControl!.NoStore.Should().BeTrue("sürümler iptalde geri gönderilir");
            var body = JsonSerializer.Deserialize<JsonElement>(raw, Web);
            body.GetProperty("modeOn").GetBoolean().Should().BeTrue();
            body.GetProperty("offBroadcastReady").GetBoolean().Should().BeFalse("açılış damgası yok");
            body.GetProperty("offBroadcastReason").GetString().Should()
                .Be("not-enabled-for-license", "alt sürüm ayarlı, lisansın açılış damgası yok");
            body.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetGuid())
                .Should().Equal(order.Id);
        }

        foreach (var sections in new[] { PanelSection.Customers, PanelSection.Returns, PanelSection.None })
        {
            var denied = await OperatorClientAsync(factory, license, sections);
            using var resp = await denied.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{sections}: {raw}");
            TitleOf(raw).Should().Be(PanelAccessFilter.SectionForbiddenTitle, sections.ToString());
        }

        using (var anonymous = factory.CreateClient())
        using (var resp = await anonymous.GetAsync(path))
            resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        foreach (var client in new[] { owner, ordersOnly })
        {
            using var resp = await client.GetAsync(PathOf(foreignCustomer));
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound, "başka hesabın müşterisi");
        }
        using (var resp = await foreignOwner.GetAsync(PathOf(foreignCustomer)))
            resp.StatusCode.Should().Be(HttpStatusCode.OK, "yabancı hesabın sahibi kendi müşterisini okur");

        foreach (var client in new[] { owner, ordersOnly })
        {
            using var resp = await client.GetAsync($"/api/panel/customers/eski-{Guid.NewGuid():N}/sales-actions");
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
            TitleOf(raw).Should().Be(CustomerNotSynced);
        }

        // Mod Off: sunucu satırların yazıcısı değil; liste boş, sayaç sıfır.
        await WithDbAsync(factory, async db =>
            (await db.Licenses.SingleAsync(l => l.Id == license)).SalesSyncMode = SalesSyncMode.Off);
        foreach (var client in new[] { owner, ordersOnly })
        {
            using var resp = await client.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            resp.Headers.CacheControl.Should().NotBeNull();
            resp.Headers.CacheControl!.NoStore.Should().BeTrue("sürümler iptalde geri gönderilir");
            var body = JsonSerializer.Deserialize<JsonElement>(raw, Web);
            FieldsOf(body).Should().BeEquivalentTo(Fields);
            body.GetProperty("modeOn").GetBoolean().Should().BeFalse();
            body.GetProperty("offBroadcastReady").GetBoolean().Should().BeFalse();
            body.GetProperty("offBroadcastReason").GetString().Should().Be("sales-sync-off");
            body.GetProperty("orders").GetArrayLength().Should().Be(0);
            body.GetProperty("liveOrderCount").GetInt32().Should().Be(0);
            body.GetProperty("truncated").GetBoolean().Should().BeFalse();
        }
    }

    /// <summary>
    /// "Ürün ekle"nin kapalılık nedeni <c>offBroadcastReason</c>'tadır, <c>offBroadcastReady</c> eski panel için kalır.
    /// <c>OffBroadcast:MinClientVersion</c> tanımsızken (bugünkü prod hâli) lisansın açılış damgası da boş olsa neden
    /// <c>desktop-version-pending</c>'dir: alt sınır yazılmadan lisans açılamaz. Damga boş ve alt sürüm ayarlıyken
    /// <c>not-enabled-for-license</c>, Mod Off'ta <c>sales-sync-off</c> (<see cref="SatisIslemleri_YalnizSiparisIzni"/>);
    /// kapı açıkken null (<see cref="Liste_SonYirmiyleSinirliDegil"/>).
    /// </summary>
    [Fact]
    public async Task AltSurumTanimsizken_NedenMasaustuSurumu()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync(), offBroadcastMin: "");
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account, SalesSyncMode.On, offBroadcastEnabledAt: null);
        var customer = await AddProjectionAsync(factory, license);

        var body = await GetActionsAsync(owner, customer);
        FieldsOf(body).Should().BeEquivalentTo(FieldsOn);
        body.GetProperty("modeOn").GetBoolean().Should().BeTrue();
        body.GetProperty("offBroadcastReady").GetBoolean().Should().BeFalse();
        body.GetProperty("offBroadcastReason").GetString().Should()
            .Be("desktop-version-pending", "alt sınır yazılmadan açılış damgası yazılamaz");
    }

    /// <summary>
    /// Birleşik müşteri (spec 2026-12-21 §7.2, plan Görev 6): A ve B aynı <c>GroupId</c>'de. A'nın kartı B'nin iptal
    /// edilebilir satırlarını da verir (kişinin eylem sipariş anahtarları); birden çok hesaplı kişide her satır sahibi
    /// hesabın tanıtıcısını taşır. Satış hesabı son siparişi en yeni canlı üyedir: B. Kart B'den açılsa da aynı yanıt.
    /// </summary>
    [Fact]
    public async Task Sales_actions_A_dan_B_nin_iptal_edilebilir_satirlarini_ve_saleCustomerId_B_yi_doner()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account, SalesSyncMode.On, offBroadcastEnabledAt: null);
        var g = $"g-{Guid.NewGuid():N}";
        var (a, aHandle) = await AddMemberAsync(factory, license, g, phone: TestPhone.NewE164());
        var (b, bHandle) = await AddMemberAsync(factory, license, g);
        var session = await AddSessionAsync(factory, license, "Akşam yayını", Phase.Released);
        var bFile = await AddShipmentAsync(factory, license, b.ToString("N"), ShipmentStatus.Pending);

        var aOrder = NewOrder(license, session.Id, a.ToString("N"), T0);
        var bOrders = new[]
        {
            NewOrder(license, session.Id, b.ToString("N"), T0.AddMinutes(5), o => o.ShipmentId = bFile.Id),
            NewOrder(license, session.Id, b.ToString("N"), T0.AddMinutes(9)),
        };
        await AddOrdersAsync(factory, bOrders.Prepend(aOrder));

        foreach (var opened in new[] { a, b })
        {
            var body = await GetActionsAsync(owner, opened);
            FieldsOf(body).Should().BeEquivalentTo(FieldsOn);
            body.GetProperty("saleCustomerId").GetString().Should().Be(b.ToString("N"), "son siparişi en yeni hesap");
            var rows = body.GetProperty("orders").EnumerateArray()
                .Select(o => (Id: o.GetProperty("id").GetGuid(), Handle: o.GetProperty("handle").GetString()))
                .ToList();
            rows.Should().Equal(
                [(bOrders[1].Id, bHandle), (bOrders[0].Id, bHandle), (aOrder.Id, aHandle)], "en yeni önde, hesabıyla");
        }
    }

    /// <summary>
    /// A3 (spec 2026-12-21 §5, §7.2): gruplu kişide silinmiş üyenin iptal edilebilir satırı da gelir; satırın tanıtıcısı
    /// <c>(silinmiş hesap)</c>dır, B'nin kullanıcı adı yanıtta yoktur. Silinmiş üye satış hesabı olmaz: siparişi daha yeni
    /// olsa da satış A'ya.
    /// </summary>
    [Fact]
    public async Task Sales_actions_gruplu_kiside_silinmis_uyenin_satiri_silinmis_hesap_ile_gelir()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account, SalesSyncMode.On, offBroadcastEnabledAt: null);
        var g = $"g-{Guid.NewGuid():N}";
        var (a, aHandle) = await AddMemberAsync(factory, license, g);
        var (b, bHandle) = await AddMemberAsync(factory, license, g, purged: true);
        var session = await AddSessionAsync(factory, license, "Akşam yayını", Phase.Released);
        var aOrder = NewOrder(license, session.Id, a.ToString("N"), T0);
        var bOrder = NewOrder(license, session.Id, b.ToString("N"), T0.AddHours(1));
        await AddOrdersAsync(factory, [aOrder, bOrder]);

        using var resp = await owner.GetAsync(PathOf(a));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        raw.Should().NotContain(bHandle, "silinmiş üyenin kimliği taşınmaz");
        var body = JsonSerializer.Deserialize<JsonElement>(raw, Web);
        body.GetProperty("saleCustomerId").GetString().Should().Be(a.ToString("N"), "silinmiş üye satış hesabı olmaz");
        body.GetProperty("orders").EnumerateArray()
            .Select(o => (Id: o.GetProperty("id").GetGuid(), Handle: o.GetProperty("handle").GetString()))
            .Should().Equal([(bOrder.Id, "(silinmiş hesap)"), (aOrder.Id, aHandle)]);
    }

    // ---- kurulum ----

    /// <summary>Gruplu bir üye (asıl kayıt); kullanıcı adı üretilir ve döner (Instagram: tanıtıcı kullanıcı adıdır).</summary>
    private static async Task<(Guid Id, string Handle)> AddMemberAsync(
        ApiFactory factory, Guid licenseId, string groupId, string? phone = null, bool purged = false)
    {
        var id = Guid.NewGuid();
        var username = $"@m{Guid.NewGuid():N}"[..14];
        await WithDbAsync(factory, db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "instagram", Username = username, GroupId = groupId,
                Phone = phone, UpdatedAt = T0, PurgedAt = purged ? T0.AddMinutes(-30) : null,
            });
            return Task.CompletedTask;
        });
        return (id, username);
    }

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

    private static async Task<Guid> AddLicenseAsync(
        ApiFactory factory, Guid account, SalesSyncMode mode, DateTimeOffset? offBroadcastEnabledAt)
    {
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = account, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 2, IssuedAt = now, ExpiresAt = now.AddDays(30),
            SalesSyncMode = mode, SalesSyncModeChangedAt = mode == SalesSyncMode.On ? now.AddDays(-1) : null,
            OperatorSectionsEnabledAt = now, OffBroadcastSalesEnabledAt = offBroadcastEnabledAt,
        };
        await WithDbAsync(factory, db =>
        {
            db.Licenses.Add(license);
            return Task.CompletedTask;
        });
        return license.Id;
    }

    private static async Task<Guid> AddProjectionAsync(ApiFactory factory, Guid licenseId, Guid? mergedInto = null)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "instagram", Username = $"@u{Guid.NewGuid():N}"[..14],
                MergedIntoId = mergedInto, UpdatedAt = T0,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static async Task<(Guid Id, string Title, bool OffBroadcast)> AddSessionAsync(
        ApiFactory factory, Guid licenseId, string title, Phase phase, DateOnly? offBroadcastDay = null)
    {
        var session = new StreamSession
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Title = title, StartedAt = T0.AddHours(-2),
            EndedAt = phase == Phase.Live ? null : T0.AddHours(-1),
            ReleasedAt = phase == Phase.Released ? T0.AddHours(-1) : null,
            Platforms = offBroadcastDay is null ? "instagram" : "", UpdatedAt = T0,
            OwnerReplicaId = offBroadcastDay is null ? Guid.NewGuid() : null,
            OwnerMachineName = offBroadcastDay is null ? "PC-A" : null,
            OffBroadcastDay = offBroadcastDay,
        };
        await WithDbAsync(factory, db =>
        {
            db.StreamSessions.Add(session);
            return Task.CompletedTask;
        });
        return (session.Id, title, offBroadcastDay is not null);
    }

    private static async Task<Shipment> AddShipmentAsync(
        ApiFactory factory, Guid licenseId, string customerId, ShipmentStatus status)
    {
        var shipment = new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customerId, Status = status,
            CumulativeAmount = 0m, CreatedAt = T0, UpdatedAt = T0, Version = 1,
            HeldAt = status == ShipmentStatus.Held ? T0 : null,
            ShippedAt = status == ShipmentStatus.Shipped ? T0 : null,
        };
        await WithDbAsync(factory, db =>
        {
            db.Shipments.Add(shipment);
            return Task.CompletedTask;
        });
        return shipment;
    }

    private static Order NewOrder(
        Guid licenseId, Guid sessionId, string customerId, DateTimeOffset at, Action<Order>? shape = null)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, SessionId = sessionId, CustomerId = customerId,
            Platform = "instagram", Username = $"u-{Guid.NewGuid():N}", DisplayName = $"ad-{Guid.NewGuid():N}",
            MessageText = $"ürün-{Guid.NewGuid():N}", Code = "A1", Price = 100m, AddedAt = at, UpdatedAt = at,
            SyncVersion = 1, OriginReplicaId = Guid.NewGuid(),
        };
        shape?.Invoke(order);
        return order;
    }

    private static Task AddOrdersAsync(ApiFactory factory, IEnumerable<Order> orders) =>
        WithDbAsync(factory, db =>
        {
            db.Orders.AddRange(orders);
            return Task.CompletedTask;
        });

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

    // ---- yanıt ----

    private static string PathOf(Guid customerId) => $"/api/panel/customers/{customerId:N}/sales-actions";

    private static async Task<JsonElement> GetActionsAsync(HttpClient client, Guid customerId)
    {
        using var resp = await client.GetAsync(PathOf(customerId));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        resp.Headers.CacheControl.Should().NotBeNull();
        resp.Headers.CacheControl!.NoStore.Should().BeTrue("sürümler iptalde geri gönderilir");
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    private static Row ToRow(JsonElement o) => new(
        o.GetProperty("id").GetGuid(),
        o.GetProperty("version").GetInt32(),
        o.GetProperty("code").GetString(),
        o.GetProperty("messageText").GetString()!,
        o.GetProperty("price").GetDecimal(),
        o.GetProperty("addedAt").GetDateTimeOffset(),
        o.GetProperty("printed").GetBoolean(),
        o.GetProperty("sessionTitle").GetString(),
        o.GetProperty("offBroadcast").GetBoolean(),
        o.GetProperty("shipmentStatus").GetString());

    private static IEnumerable<string> FieldsOf(JsonElement element)
        => element.EnumerateObject().Select(p => p.Name).ToList();

    private static string? TitleOf(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }
}
