using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// <c>attach-shipment</c> ve <c>shipment-decision</c> kişi kapsamında, gerçek SQL Server'da (birleşik müşteri spec'i 2026-12-21
/// §7.1, §8; plan Görev 2, 3).
/// Kişi: açılan anahtarın asıl kaydı ve aynı <c>GroupId</c>'yi taşıyan bütün asıl kayıtlar (gruplu kişide silinmişler
/// dahil, A3) ve kopyaları. Adaylar ve açık dosyalar kişiden okunur; her sipariş kendi üyesinin dosyasına bağlanır (dosya
/// satırda, havuz kişinin), sunucu boş dosya açmaz; karar kişinin bütün açık dosyalarına uygulanır. Kişi kapsamı yalnız 0.9.16+
/// masaüstüne ve
/// <c>CustomerPersonScope:Enabled</c> açıkken uygulanır; aksi bugünkü satır kapsamı.
/// </summary>
public sealed partial class SalesCommandsRelationalTests
{
    private const string PersonUa = "OrderDeck-WPF/0.9.16";
    private const string RowUa = "OrderDeck-WPF/0.9.15";

    private static string N(Guid id) => id.ToString("N");

    private static string NewGroup() => $"g-{Guid.NewGuid():N}";

    /// <summary>Bir müşteri projeksiyonu; kişisel alanlar üretilir.</summary>
    private static async Task<Guid> SeedMemberAsync(
        Kit kit, string? groupId, string? phone = null, bool purged = false, Guid? mergedInto = null)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = kit.LicenseId, Platform = "instagram", Username = $"p{Guid.NewGuid():N}",
                GroupId = groupId, Phone = phone, UpdatedAt = now, MergedIntoId = mergedInto,
                PurgedAt = purged ? now.AddMinutes(-30) : null,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static async Task<List<Order>> SeedCustomerOrdersAsync(Kit kit, Guid session, string customer, params decimal[] prices)
    {
        var orders = new List<Order>();
        foreach (var price in prices)
            orders.Add(await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.Price = price; }));
        return orders;
    }

    private static async Task<List<Order>> ReloadAsync(Kit kit, IEnumerable<Order> orders)
    {
        var list = new List<Order>();
        foreach (var order in orders) list.Add(await kit.OrderAsync(order.Id));
        return list;
    }

    private static List<Guid> PoolIds(Kit.CommandResponse reply) =>
        reply.Result.GetProperty("poolShipmentIds").EnumerateArray().Select(e => e.GetGuid()).ToList();

    private static bool HasShipmentId(Kit.CommandResponse reply) =>
        reply.Result.TryGetProperty("shipmentId", out var value) && value.ValueKind != JsonValueKind.Null;

    private async Task<Kit.CommandResponse> AttachOkAsync(
        Kit kit, string customer, Guid proposed, IEnumerable<Order> expected, string userAgent = PersonUa)
    {
        var resp = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, proposed, expected), userAgent);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return await Kit.ReadAsync(resp);
    }

    // ── Olay: A'dan (0 sipariş) kargo ────────────────────────────────────────

    [Fact]
    public async Task Attach_A_dan_gonderilince_B_nin_siparisleri_B_nin_dosyasina_baglanir()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = await SeedCustomerOrdersAsync(_kit, session, N(b), 100m, 150m, 250m);
        var proposed = Guid.NewGuid();

        var reply = await AttachOkAsync(_kit, N(a), proposed, orders);

        (await _kit.ShipmentsOfAsync(N(b))).Should().ContainSingle().Which.Id.Should().Be(proposed,
            "ilk yeni dosya önerilen Id'yi alır");
        (await _kit.ShipmentsOfAsync(N(a))).Should().BeEmpty("A'ya boş dosya açılmaz");
        (await ReloadAsync(_kit, orders)).Should().OnlyContain(o => o.ShipmentId == proposed);
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(500m);
        PoolIds(reply).Should().Equal(proposed);
    }

    [Fact]
    public async Task Iki_uyenin_siparisi_kendi_dosyalarina_onerilen_Id_acilan_uyeye()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var ofA = await SeedCustomerOrdersAsync(_kit, session, N(a), 100m);
        var ofB = await SeedCustomerOrdersAsync(_kit, session, N(b), 200m, 300m);
        var proposed = Guid.NewGuid();

        var reply = await AttachOkAsync(_kit, N(a), proposed, ofA.Concat(ofB));

        var fileA = (await _kit.ShipmentsOfAsync(N(a))).Should().ContainSingle().Subject;
        var fileB = (await _kit.ShipmentsOfAsync(N(b))).Should().ContainSingle().Subject;
        fileA.Id.Should().Be(proposed, "açılan üyeye dosya açılıyorsa önerilen Id onundur");
        fileB.Id.Should().NotBe(proposed);
        fileA.CumulativeAmount.Should().Be(100m);
        fileB.CumulativeAmount.Should().Be(500m);
        (await ReloadAsync(_kit, ofA)).Should().OnlyContain(o => o.ShipmentId == fileA.Id);
        (await ReloadAsync(_kit, ofB)).Should().OnlyContain(o => o.ShipmentId == fileB.Id);
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(fileA.Id);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(600m);
        PoolIds(reply).Should().Equal(fileA.Id, fileB.Id);
        reply.Shipments.Select(s => s.Id).Should().Contain([fileA.Id, fileB.Id], "yanıt bağlanan bütün dosyaları taşır");
    }

    [Fact]
    public async Task Kiside_baglanacak_siparis_yoksa_sunucu_dosya_acmaz()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);

        var reply = await AttachOkAsync(_kit, N(a), Guid.NewGuid(), []);

        (await _kit.ShipmentsOfAsync(N(a))).Should().BeEmpty();
        (await _kit.ShipmentsOfAsync(N(b))).Should().BeEmpty();
        HasShipmentId(reply).Should().BeFalse();
        PoolIds(reply).Should().BeEmpty();
    }

    [Fact]
    public async Task Baglanacak_siparis_yoksa_havuz_kisinin_acik_dosyalaridir()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var fileB = await _kit.SeedShipmentAsync(N(b), ShipmentStatus.Held, 250m, derived: true);
        await _kit.SeedOrderAsync(session, o => { o.CustomerId = N(b); o.ShipmentId = fileB.Id; o.Price = 250m; });

        var reply = await AttachOkAsync(_kit, N(a), Guid.NewGuid(), []);

        (await _kit.ShipmentsOfAsync(N(a))).Should().BeEmpty("bağlanacak sipariş yok: yeni dosya yok");
        (await _kit.ShipmentsOfAsync(N(b))).Should().ContainSingle();
        HasShipmentId(reply).Should().BeFalse();
        PoolIds(reply).Should().Equal(fileB.Id);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(250m);
    }

    // ── Sürüm kapısı ve stale ─────────────────────────────────────────────────

    [Fact]
    public async Task Kisi_kumesini_bilmeyen_016_istemci_stale_alir_ve_kisi_kumesini_gorur()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var ofB = await SeedCustomerOrdersAsync(_kit, session, N(b), 100m, 100m, 100m);

        var resp = await _kit.SendAsync(_kit.AttachShipment(Guid.NewGuid(), N(a), Guid.NewGuid(), []), PersonUa);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(resp);
        problem.GetProperty("title").GetString().Should().Be("stale");
        problem.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("orderId").GetGuid())
            .Should().BeEquivalentTo(ofB.Select(o => o.Id));
    }

    [Fact]
    public async Task Surum_0915_istemci_bugunku_satir_kapsamini_alir()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var ofB = await SeedCustomerOrdersAsync(_kit, session, N(b), 100m, 100m, 100m);

        var reply = await AttachOkAsync(_kit, N(a), Guid.NewGuid(), [], RowUa);

        HasShipmentId(reply).Should().BeFalse("B'nin siparişleri eski masaüstünde aday değil");
        (await ReloadAsync(_kit, ofB)).Should().OnlyContain(o => o.ShipmentId == null);
        (await _kit.ShipmentsOfAsync(N(b))).Should().BeEmpty();
    }

    [Fact]
    public async Task Gruplu_kiside_silinmis_uyenin_kilidi_de_alinir()
    {
        // A3: açılan anahtar grubun silinmiş üyesi B; kilit kümesi canlı A'yı da içerir. A'nın kilidi başka işlemde
        // tutulurken komut onu bekler.
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g, purged: true);
        var limit = TimeSpan.FromSeconds(4);
        HttpResponseMessage resp;
        bool waited;

        await using (var holder = NewDb())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await SalesCommandLock.AcquireAsync(holder, SalesCommandLock.ShipmentResource(_kit.LicenseId, N(a)),
                TimeSpan.FromSeconds(5), CancellationToken.None);
            var attach = Task.Run(() => _kit.SendAsync(
                _kit.AttachShipment(Guid.NewGuid(), N(b), Guid.NewGuid(), []), PersonUa));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connectionString, limit, CancellationToken.None);
            await held.RollbackAsync();
            resp = await attach.WaitAsync(TimeSpan.FromSeconds(30));
        }

        waited.Should().BeTrue("komut grubun bütün üyelerinin ship kilidini alır, silinmiş üyeden açılsa da");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Kilit_altinda_yeni_kopya_acilirsa_stale()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var ofB = await SeedCustomerOrdersAsync(_kit, session, N(b), 100m);
        // Ön okuma kilitsizdir; kilit altındaki yeniden okumanın (HOLDLOCK) hemen öncesinde B'ye kopya eklenir.
        _factory.Queries.Arm(
            after: sql => sql.Contains("WpfCustomerProjections", StringComparison.Ordinal),
            when: sql => sql.Contains("WITH (HOLDLOCK)", StringComparison.Ordinal),
            before: () => SeedMemberAsync(_kit, groupId: null, mergedInto: b));

        var resp = await _kit.SendAsync(_kit.AttachShipment(Guid.NewGuid(), N(a), Guid.NewGuid(), ofB), PersonUa);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(resp);
        problem.GetProperty("title").GetString().Should().Be("stale");
        problem.GetProperty("detail").GetString().Should().Be("Kişinin hesapları bu arada değişti.",
            "aday kümesi tutuyor; ret kilit altındaki kapsam anahtarından");
        (await ReloadAsync(_kit, ofB)).Should().OnlyContain(o => o.ShipmentId == null, "ret hiçbir şey yazmaz");
        (await _kit.ShipmentsOfAsync(N(b))).Should().BeEmpty();
    }

    // ── Anahtarlar ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Kopya_Id_li_siparis_asil_uyenin_dosyasina_baglanir()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var c = await SeedMemberAsync(_kit, groupId: null, mergedInto: b);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = (await SeedCustomerOrdersAsync(_kit, session, N(c), 120m)).Single();
        var proposed = Guid.NewGuid();

        await AttachOkAsync(_kit, N(a), proposed, [order]);

        (await _kit.ShipmentAsync(proposed)).CustomerId.Should().Be(N(b), "kopya anahtarlı sipariş asıl üyenin dosyasına");
        (await _kit.ShipmentsOfAsync(N(c))).Should().BeEmpty("kopya anahtarlı yeni dosya açılmaz");
        (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(proposed);
    }

    [Fact]
    public async Task Buyuk_harfli_anahtarli_siparis_dogru_uyeye_baglanir()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = (await SeedCustomerOrdersAsync(_kit, session, N(b).ToUpperInvariant(), 80m)).Single();
        var proposed = Guid.NewGuid();

        await AttachOkAsync(_kit, N(a), proposed, [order]);

        (await _kit.ShipmentAsync(proposed)).CustomerId.Should().Be(N(b));
        (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(proposed);
    }

    // ── Silinmiş üye (A3) ve Ayır ─────────────────────────────────────────────

    [Fact]
    public async Task Silinmis_uyenin_siparisi_gruplu_kiside_kendi_dosyasina_baglanir_ve_havuza_girer()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g, purged: true);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var ofB = await SeedCustomerOrdersAsync(_kit, session, N(b), 70m, 90m);
        var proposed = Guid.NewGuid();

        var reply = await AttachOkAsync(_kit, N(a), proposed, ofB);

        (await _kit.ShipmentAsync(proposed)).CustomerId.Should().Be(N(b), "dosya silinmiş üyenin satırında");
        (await _kit.ShipmentsOfAsync(N(a))).Should().BeEmpty();
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(160m);
        (await ReloadAsync(_kit, ofB)).Should().OnlyContain(o => o.ShipmentId == proposed);
    }

    [Fact]
    public async Task Tek_uyeli_silinmis_musterinin_siparisi_bugunku_gibi_baglanir()
    {
        var a = await SeedMemberAsync(_kit, groupId: null, purged: true);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = (await SeedCustomerOrdersAsync(_kit, session, N(a), 60m)).Single();
        var proposed = Guid.NewGuid();

        var reply = await AttachOkAsync(_kit, N(a), proposed, [order]);

        (await _kit.ShipmentAsync(proposed)).CustomerId.Should().Be(N(a));
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(60m);
    }

    [Fact]
    public async Task Ayir_sonrasi_attach_yalniz_kendi_satirini_baglar()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var ofB = await SeedCustomerOrdersAsync(_kit, session, N(b), 100m);
        await _kit.WithDbAsync(async db =>
        {
            foreach (var row in await db.WpfCustomerProjections.Where(p => p.LicenseId == _kit.LicenseId && p.GroupId == g)
                         .ToListAsync())
                row.GroupId = null;
        });

        var reply = await AttachOkAsync(_kit, N(a), Guid.NewGuid(), []);

        HasShipmentId(reply).Should().BeFalse();
        (await ReloadAsync(_kit, ofB)).Should().OnlyContain(o => o.ShipmentId == null, "Ayır'dan sonra B ayrı kişi");
        (await _kit.ShipmentsOfAsync(N(b))).Should().BeEmpty();
    }

    [Fact]
    public async Task Anahtar_kapaliyken_bugunku_davranis()
    {
        using var off = new ScopeOffFactory(_connectionString);
        var kit = await Kit.CreateAsync(off);
        var g = NewGroup();
        var a = await SeedMemberAsync(kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(kit, g);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var ofB = await SeedCustomerOrdersAsync(kit, session, N(b), 100m);

        var reply = await AttachOkAsync(kit, N(a), Guid.NewGuid(), []);

        HasShipmentId(reply).Should().BeFalse("anahtar kapalı: A'dan attach B'yi görmez");
        (await ReloadAsync(kit, ofB)).Should().OnlyContain(o => o.ShipmentId == null);
        kit.Client.Dispose();
    }

    // ── shipment-decision kişi havuzunda (plan Görev 3) ─────────────────────────

    private async Task<Kit.CommandResponse> DecideOkAsync(
        Kit kit, Guid shipmentId, string decision, string userAgent = PersonUa)
    {
        var version = (await kit.ShipmentAsync(shipmentId)).Version;
        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), shipmentId, decision, version), userAgent);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return await Kit.ReadAsync(resp);
    }

    private static List<Guid> DecidedIds(Kit.CommandResponse reply) =>
        reply.Result.GetProperty("decided").EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();

    [Fact]
    public async Task Karar_kisinin_butun_uyelerinin_acik_dosyalarina_uygulanir()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var fileA = await _kit.SeedShipmentAsync(N(a), ShipmentStatus.Pending, 100m, derived: true);
        var fileB = await _kit.SeedShipmentAsync(N(b), ShipmentStatus.Pending, 200m, derived: true);

        var reply = await DecideOkAsync(_kit, fileA.Id, ShipmentDecisionCommandHandler.Hold);

        (await _kit.ShipmentAsync(fileA.Id)).Status.Should().Be(ShipmentStatus.Held);
        (await _kit.ShipmentAsync(fileB.Id)).Status.Should().Be(ShipmentStatus.Held, "havuz kişinindir: B'nin dosyası da");
        DecidedIds(reply).Should().BeEquivalentTo([fileA.Id, fileB.Id]);
    }

    [Fact]
    public async Task Silinmis_uyenin_dosyasi_havuza_girer_ve_kararla_kargolanir()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g, purged: true);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var fileA = await _kit.SeedShipmentAsync(N(a), ShipmentStatus.Pending, 50m, derived: true);
        await _kit.SeedOrderAsync(session, o => { o.CustomerId = N(a); o.ShipmentId = fileA.Id; o.Price = 50m; });
        var fileB = await _kit.SeedShipmentAsync(N(b), ShipmentStatus.Pending, 160m, derived: true);
        await _kit.SeedOrderAsync(session, o => { o.CustomerId = N(b); o.ShipmentId = fileB.Id; o.Price = 70m; });
        await _kit.SeedOrderAsync(session, o => { o.CustomerId = N(b); o.ShipmentId = fileB.Id; o.Price = 90m; });

        var reply = await DecideOkAsync(_kit, fileA.Id, ShipmentDecisionCommandHandler.ShipNow);

        (await _kit.ShipmentAsync(fileA.Id)).Status.Should().Be(ShipmentStatus.Shipped);
        var shippedB = await _kit.ShipmentAsync(fileB.Id);
        shippedB.Status.Should().Be(ShipmentStatus.Shipped, "A3: silinmiş üyenin dosyası kişinin havuzunda");
        shippedB.CustomerId.Should().Be(N(b), "dosya satırda kalır");
        DecidedIds(reply).Should().Contain(fileB.Id);
    }

    [Fact]
    public async Task Silinmis_uyenin_dosyasina_karar_kisinin_butun_kilitlerini_alir()
    {
        // A3: hedef silinmiş B'nin dosyası; kilit kümesi canlı A'yı da içerir. A'nın kilidi başka işlemde tutulurken komut
        // onu bekler.
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g, purged: true);
        var fileB = await _kit.SeedShipmentAsync(N(b), ShipmentStatus.Pending, 100m, derived: true);
        var limit = TimeSpan.FromSeconds(4);
        HttpResponseMessage resp;
        bool waited;

        await using (var holder = NewDb())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await SalesCommandLock.AcquireAsync(holder, SalesCommandLock.ShipmentResource(_kit.LicenseId, N(a)),
                TimeSpan.FromSeconds(5), CancellationToken.None);
            var decide = Task.Run(() => _kit.SendAsync(
                _kit.ShipmentDecision(Guid.NewGuid(), fileB.Id, ShipmentDecisionCommandHandler.Hold, fileB.Version), PersonUa));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connectionString, limit, CancellationToken.None);
            await held.RollbackAsync();
            resp = await decide.WaitAsync(TimeSpan.FromSeconds(30));
        }

        waited.Should().BeTrue("karar kişinin bütün üyelerinin ship kilidini alır, hedef silinmiş üyenin dosyası olsa da");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await _kit.ShipmentAsync(fileB.Id)).Status.Should().Be(ShipmentStatus.Held);
    }

    [Fact]
    public async Task Ayir_sonrasi_karar_yalniz_kendi_satirinin_dosyalarina()
    {
        // Review Focus 5: iki üyenin açık dosyası birlikte Beklet'e alındı, sonra Ayır.
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var fileA = await _kit.SeedShipmentAsync(N(a), ShipmentStatus.Pending, 100m, derived: true);
        var fileB = await _kit.SeedShipmentAsync(N(b), ShipmentStatus.Pending, 200m, derived: true);
        await DecideOkAsync(_kit, fileA.Id, ShipmentDecisionCommandHandler.Hold);
        (await _kit.ShipmentAsync(fileB.Id)).Status.Should().Be(ShipmentStatus.Held, "ön koşul: birlikte bekletildi");
        await _kit.WithDbAsync(async db =>
        {
            foreach (var row in await db.WpfCustomerProjections.Where(p => p.LicenseId == _kit.LicenseId && p.GroupId == g)
                         .ToListAsync())
                row.GroupId = null;
        });

        var reply = await DecideOkAsync(_kit, fileA.Id, ShipmentDecisionCommandHandler.ShipNow);

        (await _kit.ShipmentAsync(fileA.Id)).Status.Should().Be(ShipmentStatus.Shipped);
        (await _kit.ShipmentAsync(fileB.Id)).Status.Should().Be(ShipmentStatus.Held, "Ayır'dan sonra B ayrı kişi");
        DecidedIds(reply).Should().Equal(fileA.Id);
    }

    [Fact]
    public async Task Surum_0915_karari_satir_kapsaminda()
    {
        var g = NewGroup();
        var a = await SeedMemberAsync(_kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(_kit, g);
        var fileA = await _kit.SeedShipmentAsync(N(a), ShipmentStatus.Pending, 100m, derived: true);
        var fileB = await _kit.SeedShipmentAsync(N(b), ShipmentStatus.Pending, 200m, derived: true);

        var reply = await DecideOkAsync(_kit, fileA.Id, ShipmentDecisionCommandHandler.Hold, RowUa);

        (await _kit.ShipmentAsync(fileA.Id)).Status.Should().Be(ShipmentStatus.Held);
        (await _kit.ShipmentAsync(fileB.Id)).Status.Should().Be(ShipmentStatus.Pending, "eski masaüstü: yalnız hedefin satırı");
        DecidedIds(reply).Should().Equal(fileA.Id);
    }

    [Fact]
    public async Task Anahtar_kapaliyken_karar_satir_kapsaminda()
    {
        using var off = new ScopeOffFactory(_connectionString);
        var kit = await Kit.CreateAsync(off);
        var g = NewGroup();
        var a = await SeedMemberAsync(kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(kit, g);
        var fileA = await kit.SeedShipmentAsync(N(a), ShipmentStatus.Pending, 100m, derived: true);
        var fileB = await kit.SeedShipmentAsync(N(b), ShipmentStatus.Pending, 200m, derived: true);

        await DecideOkAsync(kit, fileA.Id, ShipmentDecisionCommandHandler.Hold);

        (await kit.ShipmentAsync(fileB.Id)).Status.Should().Be(ShipmentStatus.Pending, "anahtar kapalı: bugünkü satır havuzu");
        kit.Client.Dispose();
    }

    /// <summary>Kişi kapsamı kapalı (<c>CustomerPersonScope:Enabled=false</c>) fabrika, aynı veritabanında.</summary>
    private sealed class ScopeOffFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["CustomerPersonScope:Enabled"] = "false",
        };
    }
}
