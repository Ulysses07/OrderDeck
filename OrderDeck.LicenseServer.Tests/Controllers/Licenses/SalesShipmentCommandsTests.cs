using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// <see cref="SalesSyncConfiguredApiFactory"/>'nin satış senkronu ayarları + banka kapısının alt sınırı
/// (<c>OrderDeck:Bank:MinClientVersion</c> = <see cref="BankMinClientVersion"/>, B-W1'in yerine; S3d planı Karar 3) ve
/// uygulamanın günlükleri (<see cref="Log"/>). Kitin varsayılan User-Agent'ı (<c>SalesCommandTestKit.WpfUserAgent</c>,
/// 0.9.11) satış kapısını geçer, banka kapısını geçmez.
/// </summary>
public class BankGateApiFactory : ApiFactory
{
    public const string BankMinClientVersion = "0.9.20";

    public LogRecorderProvider Log { get; } = new();

    /// <summary>Banka kapısının alt sınırı; null ise anahtar hiç yazılmaz (tanımsız).</summary>
    protected virtual string? BankMin => BankMinClientVersion;

    protected override IDictionary<string, string?> ExtraConfig
    {
        get
        {
            var config = new Dictionary<string, string?>
            {
                ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
                ["SalesSync:ScrubOrderTextOnPurge"] = "true",
            };
            if (BankMin is { } min) config["OrderDeck:Bank:MinClientVersion"] = min;
            return config;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureLogging(l => l.AddProvider(Log));
    }
}

/// <summary><see cref="BankGateApiFactory"/>, banka kapısının alt sınırı tanımsız (B-W1 yayımlanmadan önceki prod).</summary>
public sealed class BankGateUnsetApiFactory : BankGateApiFactory
{
    protected override string? BankMin => null;
}

/// <summary>
/// Sunucuya ait kargo komutları — spec 2026-10-13 §4.6 (<c>attach-shipment</c>, <c>shipment-decision</c>), §7.1–§7.3
/// (sahip kararı Y5 ve sayısal örnek), DM7, M13, M22, U12, §10.2 (InMemory). Eşzamanlılık (§10.1-6, -7), kargoya verme
/// ve onarım işi (§10.1-19) ve kabul edilmiş dosya (§10.1-27) gerçek SQL Server'da
/// (<see cref="SalesCommandsRelationalTests"/>). "Elle gir"in işaretli alt kümesi ve <c>Bank:MinClientVersion</c> kapısı
/// spec 2026-10-10 §4.6.7'den (S3d planı Karar 2-3).
/// </summary>
public sealed class SalesShipmentCommandsTests
    : IClassFixture<SalesSyncConfiguredApiFactory>, IClassFixture<BankGateApiFactory>
{
    private static readonly DateTimeOffset StartedAt = Kit.StartedAt;

    private readonly SalesSyncConfiguredApiFactory _factory;
    private readonly BankGateApiFactory _bank;

    public SalesShipmentCommandsTests(SalesSyncConfiguredApiFactory factory, BankGateApiFactory bank)
    {
        _factory = factory;
        _bank = bank;
    }

    // ── attach-shipment ──────────────────────────────────────────────────────

    /// <summary>
    /// Açık dosyası olmayan müşteri (§4.6, yerel <c>GetOrCreateOpenShipment</c> + <c>AttachLabels</c>): komut
    /// <c>proposedShipmentId</c> ile tek bir türetilmiş dosya açar — Pending, sunucu saatiyle oluşum ve türetme anı, kaynak
    /// kopya çağıran, müşteri asıl kayıt — ve adayları bağlar (kargo ücreti satırı dahil; damga <c>ShipmentSetAt</c>,
    /// sürüm bir artar). Tutar bağlardan türetilir (DM7), dosyanın sürümü bir kez artar, <c>CommandedAt</c> basılır.
    /// Sonuç dosya ve havuz; yanıtın <c>shipments</c>'ı havuzun dosyaları. Yeniden oynatma ikinci dosya açmaz.
    /// </summary>
    [Fact]
    public async Task Attach_acik_dosyasi_olmayan_musteriye_turetilmis_tek_dosya_acar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var k1 = await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.Price = 300m; });
        var fee = await kit.SeedOrderAsync(session, o =>
        {
            o.CustomerId = customer;
            o.Price = 60m;
            o.IsShippingFee = true;
            o.PrintedAt = null;
        });
        var proposed = Guid.NewGuid();
        var body = kit.AttachShipment(Guid.NewGuid(), customer, proposed, [k1, fee]);
        var before = DateTimeOffset.UtcNow;

        var resp = await kit.SendAsync(body);

        var after = DateTimeOffset.UtcNow;
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        reply.Status.Should().Be("applied");
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(360m);
        Guids(reply.Result, "poolShipmentIds").Should().Equal(proposed);
        Guids(reply.Result, "changed").Should().BeEquivalentTo([k1.Id, fee.Id]);
        reply.Orders.Should().OnlyContain(o => o.ShipmentId == proposed && o.Version == 2 && o.ShipmentSetAt != null);
        var item = reply.Shipments.Should().ContainSingle().Subject;
        item.Should().BeEquivalentTo(new
        {
            Id = proposed,
            CustomerId = customer,
            Status = "pending",
            CumulativeAmount = 360m,
            Version = 1,
            OriginReplicaId = (Guid?)kit.ReplicaId,
        });

        var saved = await kit.ShipmentAsync(proposed);
        saved.LicenseId.Should().Be(kit.LicenseId);
        saved.CreatedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        saved.AmountDerivedAt.Should().Be(saved.CreatedAt);
        saved.CommandedAt.Should().Be(saved.CreatedAt);
        saved.UpdatedAt.Should().Be(saved.CreatedAt);
        saved.HeldAt.Should().BeNull();
        saved.ShippedAt.Should().BeNull();
        foreach (var order in new[] { k1, fee })
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new
            {
                ShipmentId = (Guid?)proposed,
                ShipmentSetAt = saved.CommandedAt,
                SyncVersion = 2,
                CancelledAt = (DateTimeOffset?)null,
            });
        var log = (await kit.LogsAsync()).Should().ContainSingle().Subject;
        log.Kind.Should().Be("attach-shipment");
        log.Status.Should().Be("applied");

        var replay = await kit.SendAsync(body);

        replay.StatusCode.Should().Be(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        var replayed = await Kit.ReadAsync(replay);
        replayed.Result.GetRawText().Should().Be(reply.Result.GetRawText());
        replayed.Shipments.Select(s => s.Id).Should().Equal(proposed);
        (await kit.ShipmentsOfAsync(customer)).Should().ContainSingle("yeniden oynatma ikinci dosya açmaz");
        (await kit.ShipmentAsync(proposed)).Version.Should().Be(1);
    }

    /// <summary>
    /// Hedef, müşterinin en yeni TÜRETİLMİŞ açık (Pending/Held) dosyasıdır — masaüstündeki sıra: <c>CreatedAt</c> azalan,
    /// eşitlikte "N" biçimli Id azalan. Daha yeni olsa da kabul edilmiş (türetilmemiş, §4.10-6), kargolanmış ya da alıcı
    /// ödemeli dosya seçilmez; önerilen Id kullanılmaz. Havuz bütün Pending/Held dosyalardır: kabul edilmiş dosya saklanan
    /// tutarıyla girer; kargolanmış ve alıcı ödemeli girmez. Seçilmeyen dosyalar değişmez.
    /// </summary>
    [Fact]
    public async Task Attach_en_yeni_turetilmis_acik_dosyayi_kullanir_kabul_edilmis_ve_kapali_dosyalari_secmez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var older = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 100m, derived: true,
            createdAt: StartedAt.AddHours(3));
        await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.ShipmentId = older.Id; });
        var tied = new List<Shipment>();
        for (var i = 0; i < 2; i++)
            tied.Add(await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 0m, derived: true,
                createdAt: StartedAt.AddHours(4)));
        var accepted = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 500m, derived: false,
            createdAt: StartedAt.AddHours(6));
        var shipped = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 70m, derived: true,
            createdAt: StartedAt.AddHours(7));
        var recipientPays = await kit.SeedShipmentAsync(customer, ShipmentStatus.RecipientPays, 80m, derived: true,
            createdAt: StartedAt.AddHours(8));
        var k1 = await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.Price = 300m; });
        var proposed = Guid.NewGuid();
        var target = tied.OrderByDescending(s => s.Id.ToString("N"), StringComparer.Ordinal).First();
        var otherTied = tied.Single(s => s.Id != target.Id);

        var resp = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, proposed, [k1]));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(target.Id);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(100m + 0m + 300m + 500m);
        Guids(reply.Result, "poolShipmentIds").Should().Equal(accepted.Id, target.Id, otherTied.Id, older.Id);
        reply.Shipments.Select(s => s.Id).Should().BeEquivalentTo([accepted.Id, target.Id, otherTied.Id, older.Id]);
        (await kit.OrderAsync(k1.Id)).ShipmentId.Should().Be(target.Id);
        (await kit.ShipmentAsync(target.Id)).Should().BeEquivalentTo(
            new { CumulativeAmount = 300m, Version = 2, Status = ShipmentStatus.Pending });
        (await kit.ShipmentAsync(target.Id)).CommandedAt.Should().NotBeNull();
        foreach (var untouched in new[] { older, otherTied, accepted, shipped, recipientPays })
            (await kit.ShipmentAsync(untouched.Id)).Should().BeEquivalentTo(
                new { untouched.CumulativeAmount, untouched.Version, CommandedAt = (DateTimeOffset?)null });
        (await kit.ShipmentsOfAsync(customer)).Should().NotContain(s => s.Id == proposed);
    }

    /// <summary>
    /// Aday süzgeci (§4.6, M22, §4.6 adım 3): bağsız, iptal edilmemiş, geçici yedek olmayan ve kargo bağı bilinen
    /// (<c>OriginReplicaId</c> dolu) siparişler; yayını devredilmiş ya da çağıranın kendi yayını (canlı olsa da). İptal
    /// edilmiş, geçici yedek, başka dosyaya bağlı, kaynaksız, başka kopyanın canlı ya da devrediliyor yayınındaki,
    /// yayınsız ve başka müşterinin siparişi aday değildir ve dokunulmaz.
    /// </summary>
    [Fact]
    public async Task Attach_aday_suzgeci_cagiranin_canli_yayinini_alir_obur_satirlari_disarida_birakir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var callerLive = await kit.SeedSessionAsync(Kit.Phase.Live, owner: kit.ReplicaId);
        var otherLive = await kit.SeedSessionAsync(Kit.Phase.Live);
        var otherHandingOver = await kit.SeedSessionAsync(Kit.Phase.HandingOver);
        var shipped = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 100m, derived: true);
        var included = new[]
        {
            await kit.SeedOrderAsync(released, o => o.CustomerId = customer),
            await kit.SeedOrderAsync(callerLive, o => { o.CustomerId = customer; o.PrintedAt = null; }),
        };
        var excluded = new[]
        {
            await kit.SeedOrderAsync(released, o =>
            {
                o.CustomerId = customer;
                o.CancelledAt = StartedAt.AddHours(1);
                o.CancelReason = "customer";
            }),
            await kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.IsTentativeBackup = true; }),
            await kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.ShipmentId = shipped.Id; }),
            await kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.OriginReplicaId = null; }),
            await kit.SeedOrderAsync(otherLive, o => o.CustomerId = customer),
            await kit.SeedOrderAsync(otherHandingOver, o => o.CustomerId = customer),
            await kit.SeedOrderAsync(null, o => o.CustomerId = customer),
            await kit.SeedOrderAsync(released),
        };

        var resp = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), included));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var shipmentId = (await Kit.ReadAsync(resp)).Result.GetProperty("shipmentId").GetGuid();
        foreach (var order in included)
            (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(shipmentId);
        foreach (var order in excluded)
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(
                new { order.ShipmentId, SyncVersion = 1, ShipmentSetAt = (DateTimeOffset?)null });
        (await kit.ShipmentAsync(shipmentId)).CumulativeAmount.Should().Be(200m);
    }

    /// <summary>
    /// Aday kümesi (Id ve sürüm) <c>expected</c>'den farklıysa — eksik, aday olmayan fazla bir satır ya da bayat sürüm —
    /// 409 <c>stale</c>: yanıt sunucunun güncel kümesini (<c>candidates</c>) ve adayların ve beklenen satırların güncel
    /// hâlini (<c>current</c>) taşır. Hiçbir şey yazılmaz: dosya açılmaz, bağ ve günlük yok.
    /// </summary>
    [Fact]
    public async Task Attach_aday_kumesi_beklenenden_farkliysa_409_stale_guncel_kume_yazim_yok()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a = await kit.SeedOrderAsync(session, o => o.CustomerId = customer);
        var b = await kit.SeedOrderAsync(session, o => o.CustomerId = customer);
        var cancelled = await kit.SeedOrderAsync(session, o =>
        {
            o.CustomerId = customer;
            o.CancelledAt = StartedAt.AddHours(1);
        });
        var expectedSets = new (string Why, object Body)[]
        {
            ("eksik", kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [a])),
            ("aday olmayan fazla", kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [a, b, cancelled])),
            ("bayat sürüm", kit.Body(Guid.NewGuid(), "attach-shipment",
                new { customerId = customer, proposedShipmentId = Guid.NewGuid() }, [(a.Id, 0), (b.Id, 1)])),
        };

        foreach (var (why, body) in expectedSets)
        {
            var resp = await kit.SendAsync(body);

            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, why);
            var problem = await Kit.ProblemAsync(resp);
            problem.GetProperty("title").GetString().Should().Be("stale", why);
            problem.GetProperty("candidates").EnumerateArray()
                .Select(c => (c.GetProperty("orderId").GetGuid(), c.GetProperty("version").GetInt32()))
                .Should().Equal(new[] { (a.Id, 1), (b.Id, 1) }.OrderBy(c => c.Item1), why);
            problem.GetProperty("current").EnumerateArray().Select(o => o.GetProperty("id").GetGuid())
                .Should().Contain([a.Id, b.Id], why);
        }

        (await kit.ShipmentsOfAsync(customer)).Should().BeEmpty();
        foreach (var order in new[] { a, b })
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(
                new { ShipmentId = (Guid?)null, SyncVersion = 1 });
        (await kit.LogsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Bağlanacak aday yoksa ve istemci de boş küme gördüyse komut etkisizdir (<c>unchanged</c>): dosya açılmaz, önerilen
    /// Id kullanılmaz. Sonuç yine havuzu (kabul edilmiş dosya saklanan tutarıyla) ve dosyalarını taşır.
    /// </summary>
    [Fact]
    public async Task Attach_aday_yoksa_etkisiz_dosya_acilmaz_havuz_doner()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var accepted = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 200m, derived: false);
        var proposed = Guid.NewGuid();

        var resp = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, proposed, []));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        reply.Status.Should().Be("unchanged");
        reply.Result.TryGetProperty("shipmentId", out _).Should().BeFalse("dosya açılmadı");
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(200m);
        Guids(reply.Result, "poolShipmentIds").Should().Equal(accepted.Id);
        reply.Shipments.Select(s => s.Id).Should().Equal(accepted.Id);
        reply.Orders.Should().BeEmpty();
        (await kit.ShipmentsOfAsync(customer)).Select(s => s.Id).Should().Equal(accepted.Id);
        (await kit.ShipmentAsync(accepted.Id)).Version.Should().Be(accepted.Version);
        (await kit.LogsAsync()).Should().ContainSingle().Which.Status.Should().Be("unchanged");
    }

    /// <summary>
    /// Küme eşitliği isteyen komutun beklenen küme tavanı (§4.6): aday kümesi 500'ü aşan müşteri (aylarca dekontsuz
    /// ödenmiş etiketler; Ws geri doldurması geçmişi aday yapar) bağlanabilir — küme eksiksiz gönderilir, komut kalıcı
    /// bir 400/409 döngüsüne girmez. Sunucunun kümesi tavanı da aşarsa ayrı ve yeniden denenmeyen 409
    /// <c>too-many-candidates</c> döner (sayı ve tavanla, satır taşımadan); hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task Attach_500u_asan_aday_kumesini_baglar_tavani_asan_kumede_409_too_many_candidates()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var candidates = await kit.SeedOrdersAsync(session, 600, o => { o.CustomerId = customer; o.Price = 10m; });
        var proposed = Guid.NewGuid();

        var resp = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, proposed, candidates));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        Guids(reply.Result, "changed").Should().HaveCount(600);
        (await kit.ShipmentAsync(proposed)).CumulativeAmount.Should().Be(6000m);

        var crowded = NewCustomer();
        var max = SalesCommandService.MaxSetOrders;
        var many = await kit.SeedOrdersAsync(session, max + 1, o => o.CustomerId = crowded);

        var tooMany = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), crowded, Guid.NewGuid(), many.Take(max)));

        tooMany.StatusCode.Should().Be(HttpStatusCode.Conflict, await tooMany.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(tooMany);
        problem.GetProperty("title").GetString().Should().Be("too-many-candidates");
        problem.GetProperty("count").GetInt32().Should().Be(max + 1);
        problem.GetProperty("max").GetInt32().Should().Be(max);
        problem.TryGetProperty("current", out _).Should().BeFalse("küme satır taşımayacak kadar büyük");
        (await kit.ShipmentsOfAsync(crowded)).Should().BeEmpty();
        (await kit.OrderAsync(many[0].Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)null, SyncVersion = 1 });
    }

    /// <summary>
    /// §7.1 (eşik havuzdan değerlendirilir), §4.6 adım 2: yanıttaki havuz günlükteki değerden değil, yanıt anındaki
    /// güncel dosyalardan hesaplanır ve yanıtın <c>shipments</c>'ıyla tutarlıdır. Yanıtı kaybolan komut yeniden
    /// gönderilince, arada başka bilgisayarın iptaliyle yeniden türetilen öbür açık dosya havuza güncel tutarıyla girer
    /// — kayıttaki bayat havuz yanlış "ücretsiz kargo" teklif ettirirdi.
    /// </summary>
    [Fact]
    public async Task Attach_havuzu_yanit_anindaki_guncel_dosyalardan_hesaplar_yeniden_oynatmada_da()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var older = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 250m, derived: true,
            createdAt: StartedAt.AddHours(3));
        var k5 = await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.ShipmentId = older.Id; o.Price = 250m; });
        var newest = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 300m, derived: true,
            createdAt: StartedAt.AddHours(5));
        await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.ShipmentId = newest.Id; o.Price = 300m; });
        var k6 = await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.Price = 100m; });
        var body = kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [k6]);

        var first = await Kit.ReadAsync(await kit.SendAsync(body));
        first.Result.GetProperty("shipmentId").GetGuid().Should().Be(newest.Id);
        first.Result.GetProperty("pool").GetDecimal().Should().Be(400m + 250m);

        (await kit.SendAsync(kit.Body(Guid.NewGuid(), "cancel", new { items = new[] { k5.Id }, reason = "customer" },
                [(k5.Id, k5.SyncVersion)], replicaId: Guid.NewGuid())))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var replay = await kit.SendAsync(body);

        replay.StatusCode.Should().Be(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        var replayed = await Kit.ReadAsync(replay);
        replayed.Result.GetProperty("pool").GetDecimal().Should().Be(400m, "öbür dosya iptalle 0'a türetildi");
        replayed.Shipments.Where(s => s.Status is "pending" or "held").Sum(s => s.CumulativeAmount)
            .Should().Be(400m, "havuz yanıtın dosyalarıyla tutarlı");
        (await kit.LogsAsync()).Count(l => l.Kind == "attach-shipment").Should().Be(1);
    }

    /// <summary>
    /// Birleştirilmiş kopyanın Id'siyle gelen komut asıl kayda çözülür (<c>CustomerIdResolver</c>): asıl kaydın dosyası
    /// ve siparişleri kullanılır; açılan ya da seçilen dosyanın müşterisi asıl kayıttır.
    /// </summary>
    [Fact]
    public async Task Attach_birlestirilmis_kopya_Id_si_asil_kaydin_dosyasina_cozulur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var canonical = Guid.NewGuid();
        var alias = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(alias, mergedInto: canonical);
        var customer = canonical.ToString("N");
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 100m, derived: true);
        await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.ShipmentId = file.Id; });
        var k1 = await kit.SeedOrderAsync(session, o => o.CustomerId = customer);

        var resp = await kit.SendAsync(
            kit.AttachShipment(Guid.NewGuid(), alias.ToString("N"), Guid.NewGuid(), [k1]));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await Kit.ReadAsync(resp)).Result.GetProperty("shipmentId").GetGuid().Should().Be(file.Id);
        (await kit.OrderAsync(k1.Id)).ShipmentId.Should().Be(file.Id);
        (await kit.ShipmentAsync(file.Id)).CumulativeAmount.Should().Be(200m);
        (await kit.ShipmentsOfAsync(alias.ToString("N"))).Should().BeEmpty();
    }

    [Fact]
    public async Task Attach_BirlestirilmisMusteri_GercekVeSahteAyniAdaylar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var canonical = Guid.NewGuid();
        var alias = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(alias, mergedInto: canonical);
        var customer = canonical.ToString("N");
        var copy = alias.ToString("N");
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await kit.SeedOrderAsync(session, o => o.CustomerId = customer);
        var leftover = await kit.SeedOrderAsync(session, o => o.CustomerId = copy);
        var oldFile = await kit.SeedShipmentAsync(copy, ShipmentStatus.Held, 100m, derived: true);
        await kit.SeedOrderAsync(session, o => { o.CustomerId = copy; o.ShipmentId = oldFile.Id; });

        using var stale = await kit.SendAsync(AttachSubset(kit, Guid.NewGuid(), customer, Guid.NewGuid(),
            [(leftover.Id, leftover.SyncVersion)]));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await Kit.ProblemAsync(stale);
        problem.GetProperty("title").GetString().Should().Be("stale");
        problem.GetProperty("candidates").EnumerateArray().Single().GetProperty("orderId").GetGuid().Should().Be(order.Id);

        var proposed = Guid.NewGuid();
        using var success = await kit.SendAsync(AttachSubset(kit, Guid.NewGuid(), copy, proposed, [(order.Id, order.SyncVersion)]));
        success.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await Kit.ReadAsync(success)).Result;
        result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        result.GetProperty("pool").GetDecimal().Should().Be(order.Price);
        (await kit.OrderAsync(leftover.Id)).ShipmentId.Should().BeNull();
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(proposed);
    }

    /// <summary>
    /// Açılacak dosyanın Id'si sunucuda zaten varsa — başka lisansta ya da bu lisansta (ör. kabul edilmiş dosya; seçilmez,
    /// §4.10-6) — 409 <c>content-conflict</c>, 500 değil (Shipments'ın birincil anahtarı yalnız Id). Hiçbir şey yazılmaz;
    /// öbür satır değişmez.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Attach_onerilen_dosya_Id_si_varsa_409_content_conflict(bool otherLicense)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var owner = otherLicense ? await kit.SecondLicenseAsync() : kit;
        var existing = await owner.SeedShipmentAsync(
            otherLicense ? NewCustomer() : customer, ShipmentStatus.Pending, 400m, derived: false);
        var k1 = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released), o => o.CustomerId = customer);

        var resp = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, existing.Id, [k1]));

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(resp);
        problem.GetProperty("title").GetString().Should().Be("content-conflict");
        problem.GetProperty("shipmentId").GetGuid().Should().Be(existing.Id);
        (await kit.OrderAsync(k1.Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)null, SyncVersion = 1 });
        (await owner.ShipmentAsync(existing.Id)).Should().BeEquivalentTo(
            new { existing.LicenseId, existing.CustomerId, CumulativeAmount = 400m, existing.Version });
        (await kit.LogsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Açık dosya yalnız kabul edilmiş (türetilmemiş) olduğunda birleştirilmiş kopyanın Id'siyle gelen komut yeni dosyayı
    /// asıl kaydın adına açar; kaynağı çağıran kopyadır (siparişlerin kaynağı değil). Havuzda yeni dosya başta, kabul
    /// edilmiş dosya ardındadır; kabul edilmiş dosyaya dokunulmaz.
    /// </summary>
    [Fact]
    public async Task Attach_kabul_edilmis_dosyanin_yanina_asil_kaydin_dosyasini_acar_havuzda_basta()
    {
        var kit = await Kit.CreateAsync(_factory);
        var canonical = Guid.NewGuid();
        var alias = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(alias, mergedInto: canonical);
        var customer = canonical.ToString("N");
        var caller = Guid.NewGuid();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var accepted = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 400m, derived: false);
        var k1 = await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.Price = 300m; });
        var proposed = Guid.NewGuid();

        var resp = await kit.SendAsync(
            kit.AttachShipment(Guid.NewGuid(), alias.ToString("N"), proposed, [k1], replicaId: caller));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(700m);
        Guids(reply.Result, "poolShipmentIds").Should().Equal(proposed, accepted.Id);
        (await kit.ShipmentAsync(proposed)).Should().BeEquivalentTo(new
        {
            CustomerId = customer,
            Status = ShipmentStatus.Pending,
            CumulativeAmount = 300m,
            Version = 1,
            OriginReplicaId = (Guid?)caller,
        });
        (await kit.ShipmentAsync(accepted.Id)).Should().BeEquivalentTo(
            new { CumulativeAmount = 400m, accepted.Version, CommandedAt = (DateTimeOffset?)null });
    }

    /// <summary>§10.2: <c>attach-shipment</c> bildirim üretmez — durum değişmez, etiket kuralı uygulanmaz, push yok.</summary>
    [Fact]
    public async Task Attach_bildirim_uretmez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var (customer, conversationId) = await SeedLabelRuleAsync(kit);
        var k1 = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released), o => o.CustomerId = customer);

        (await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [k1])))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await LabelCountAsync(kit, conversationId)).Should().Be(0);
        _factory.Push.Sent.Where(n => n.CustomerId == kit.CustomerId).Should().BeEmpty();
    }

    // ── attach-shipment: işaretli alt küme (S3d planı Karar 2) ───────────────

    /// <summary>
    /// İşaretli yük (<c>subset: true</c>; B-W1'in "Elle gir" seçim listesi, spec 2026-10-10 §4.6.7): <c>expected</c> aday
    /// kümesinin alt kümesiyse ve sürümleri tutuyorsa yalnız o bağlanır; yanıtın <c>changed</c>'i bağlananlardır. Aday
    /// olup seçilmeyen sipariş ve kargo ücreti satırı bağsız kalır, sürümü değişmez.
    /// </summary>
    [Fact]
    public async Task Isaretli_attach_yalniz_secilenleri_baglar_yanit_baglananlari_doner()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a = await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.Price = 300m; });
        var b = await kit.SeedOrderAsync(session, o => { o.CustomerId = customer; o.Price = 200m; });
        var fee = await kit.SeedOrderAsync(session, o =>
        {
            o.CustomerId = customer;
            o.Price = 60m;
            o.IsShippingFee = true;
            o.PrintedAt = null;
        });
        var proposed = Guid.NewGuid();

        var resp = await kit.SendAsync(AttachSubset(kit, Guid.NewGuid(), customer, proposed, [(a.Id, a.SyncVersion)]));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        reply.Status.Should().Be("applied");
        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        Guids(reply.Result, "changed").Should().Equal(a.Id);
        reply.Result.GetProperty("pool").GetDecimal().Should().Be(300m);
        reply.Orders.Select(o => o.Id).Should().Equal(a.Id);
        (await kit.OrderAsync(a.Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)proposed, SyncVersion = 2 });
        foreach (var order in new[] { b, fee })
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(
                new { ShipmentId = (Guid?)null, SyncVersion = 1, ShipmentSetAt = (DateTimeOffset?)null });
        (await kit.ShipmentAsync(proposed)).CumulativeAmount.Should().Be(300m);
        (await kit.LogsAsync()).Should().ContainSingle().Which.Status.Should().Be("applied");
    }

    /// <summary>
    /// İşaretli yükte aday olmayan (iptal edilmiş) ya da sürümü tutmayan Id 409 <c>stale</c>: yanıt işaretsiz yükteki gibi
    /// sunucunun güncel kümesini (<c>candidates</c>) ve adayların ve beklenen satırların güncel hâlini (<c>current</c>)
    /// taşır. Hiçbir şey yazılmaz: dosya açılmaz, bağ ve günlük yok.
    /// </summary>
    [Fact]
    public async Task Isaretli_attach_aday_olmayan_ya_da_bayat_surumlu_Id_409_stale_candidates_ve_current_korunur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a = await kit.SeedOrderAsync(session, o => o.CustomerId = customer);
        var b = await kit.SeedOrderAsync(session, o => o.CustomerId = customer);
        var cancelled = await kit.SeedOrderAsync(session, o =>
        {
            o.CustomerId = customer;
            o.CancelledAt = StartedAt.AddHours(1);
        });
        var cases = new (string Why, (Guid Id, int Version)[] Expected)[]
        {
            ("aday olmayan", [(a.Id, 1), (cancelled.Id, 1)]),
            ("bayat sürüm", [(a.Id, 0)]),
        };

        foreach (var (why, expected) in cases)
        {
            var resp = await kit.SendAsync(AttachSubset(kit, Guid.NewGuid(), customer, Guid.NewGuid(), expected));

            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, why);
            var problem = await Kit.ProblemAsync(resp);
            problem.GetProperty("title").GetString().Should().Be("stale", why);
            problem.GetProperty("candidates").EnumerateArray()
                .Select(c => (c.GetProperty("orderId").GetGuid(), c.GetProperty("version").GetInt32()))
                .Should().Equal(new[] { (a.Id, 1), (b.Id, 1) }.OrderBy(c => c.Item1), why);
            problem.GetProperty("current").EnumerateArray().Select(o => o.GetProperty("id").GetGuid())
                .Should().Contain(new[] { a.Id, b.Id }.Concat(expected.Select(e => e.Id)), why);
        }

        (await kit.ShipmentsOfAsync(customer)).Should().BeEmpty();
        foreach (var order in new[] { a, b, cancelled })
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(
                new { ShipmentId = (Guid?)null, SyncVersion = 1 });
        (await kit.LogsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// İşaretli yükte boş <c>expected</c> alt küme sayılmaz, eşitlik kuralına düşer: aday varken 409 <c>stale</c> (hiçbir
    /// şey bağlanmaz), aday yokken komut etkisizdir (<c>unchanged</c>, dosya açılmaz).
    /// </summary>
    [Fact]
    public async Task Isaretli_bos_expected_esitlik_kuralinda()
    {
        var kit = await Kit.CreateAsync(_factory);
        var withCandidate = NewCustomer();
        var a = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released), o => o.CustomerId = withCandidate);

        var stale = await kit.SendAsync(AttachSubset(kit, Guid.NewGuid(), withCandidate, Guid.NewGuid(), []));

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(stale);
        problem.GetProperty("title").GetString().Should().Be("stale");
        problem.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("orderId").GetGuid())
            .Should().Equal(a.Id);
        (await kit.OrderAsync(a.Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)null, SyncVersion = 1 });
        (await kit.ShipmentsOfAsync(withCandidate)).Should().BeEmpty();

        var withoutCandidate = NewCustomer();

        var unchanged = await kit.SendAsync(AttachSubset(kit, Guid.NewGuid(), withoutCandidate, Guid.NewGuid(), []));

        unchanged.StatusCode.Should().Be(HttpStatusCode.OK, await unchanged.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(unchanged);
        reply.Status.Should().Be("unchanged");
        reply.Result.TryGetProperty("shipmentId", out _).Should().BeFalse("dosya açılmadı");
        (await kit.ShipmentsOfAsync(withoutCandidate)).Should().BeEmpty();
    }

    /// <summary>
    /// İşaret kanonik yüke yalnız true iken girer: işaretsiz yükün özeti bugünkü istemcinin gönderdiği yükünkiyle aynıdır
    /// (deploy sınırındaki yeniden gönderim yeniden oynatılır, content-conflict olmaz). İşaretli yükün özeti farklıdır.
    /// </summary>
    [Fact]
    public void Isaretsiz_yukun_ozeti_degismez()
    {
        var customer = NewCustomer();
        var proposed = Guid.NewGuid();
        var replica = Guid.NewGuid();
        IReadOnlyList<SalesCommandExpected> expected = [new(Guid.NewGuid(), 1), new(Guid.NewGuid(), 2)];
        var today = SalesCommandHash.Compute(AttachShipmentCommandHandler.KindName, replica,
            new { customerId = customer, proposedShipmentId = proposed }, expected);

        SalesCommandHash.Compute(AttachShipmentCommandHandler.KindName, replica,
                new AttachShipmentCommandHandler.Payload(customer, proposed), expected)
            .Should().Equal(today);
        SalesCommandHash.Compute(AttachShipmentCommandHandler.KindName, replica,
                new AttachShipmentCommandHandler.Payload(customer, proposed, Subset: true), expected)
            .Should().NotEqual(today);
    }

    // ── attach-shipment: Bank:MinClientVersion kapısı (S3d planı Karar 3) ───

    /// <summary>
    /// Havale soruları bir kez açılmış lisansta (<c>BankQuestionsSince</c> dolu) <c>attach-shipment</c>, User-Agent sürümü
    /// <c>OrderDeck:Bank:MinClientVersion</c>'dan (testte 0.9.20) eski istemciye 409 <c>client-update-required</c> döner
    /// (Information logu), metin satış kapısınınki (bugünkü WPF tanır); ayar tanımsızsa yeni istemciye de (kapalı-hata,
    /// Error logu). Hiçbir şey yazılmaz: dosya, bağ ve günlük yok. Since boş lisansta (bugünkü hâl) ve
    /// <c>shipment-decision</c>'da kapı yoktur; mod Off'un 409 <c>mode-off</c>'u kapıdan önce gelir (koruma).
    /// "UA yok" da koruma vakasıdır, banka kapısına ulaşmaz: eksik User-Agent'ı satış kapısı
    /// (<c>SalesSync:MinClientVersion</c>) banka kapısından önce aynı kod ve metinle reddeder, banka kapısının logu
    /// yazılmaz. Satış kapısını geçen her istemcinin sürümü okunabildiği için banka kapısının "sürüm okunamıyor" kolu
    /// (kapalı-hata savunması) HTTP'den sınanamaz.
    /// </summary>
    [Theory]
    [InlineData("Since dolu, UA 0.9.11")]
    [InlineData("UA yok")]
    [InlineData("ayar tanımsız")]
    [InlineData("UA 0.9.20")]
    [InlineData("Since boş, UA 0.9.11")]
    [InlineData("shipment-decision, Since dolu, UA 0.9.11")]
    [InlineData("mod Off")]
    public async Task Banka_kapisi(string vaka)
    {
        await using var unset = vaka == "ayar tanımsız" ? new BankGateUnsetApiFactory() : null;
        var factory = unset ?? _bank;
        var kit = await Kit.CreateAsync(factory, vaka == "mod Off" ? SalesSyncMode.Off : SalesSyncMode.On);
        if (vaka != "Since boş, UA 0.9.11") await OpenBankQuestionsAsync(kit);
        var userAgent = vaka switch
        {
            "UA yok" => null,
            "ayar tanımsız" or "UA 0.9.20" => $"OrderDeck-WPF/{BankGateApiFactory.BankMinClientVersion}",
            _ => Kit.WpfUserAgent,
        };
        var customer = NewCustomer();
        var order = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released), o => o.CustomerId = customer);

        if (vaka.StartsWith("shipment-decision", StringComparison.Ordinal))
        {
            var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 100m, derived: true);

            var decided = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "hold", 1), userAgent);

            decided.StatusCode.Should().Be(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
            (await kit.ShipmentAsync(file.Id)).Status.Should().Be(ShipmentStatus.Held);
            return;
        }

        var resp = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [order]), userAgent);

        if (vaka is "UA 0.9.20" or "Since boş, UA 0.9.11")
        {
            resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
            (await kit.OrderAsync(order.Id)).ShipmentId.Should().NotBeNull();
            return;
        }

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(resp);
        if (vaka == "mod Off")
        {
            problem.GetProperty("title").GetString().Should().Be("mode-off");
        }
        else
        {
            problem.GetProperty("title").GetString().Should().Be("client-update-required");
            problem.GetProperty("detail").GetString().Should().Be("Bu işlem için uygulamanın güncel sürümü gerekiyor.");
        }
        (await kit.ShipmentsOfAsync(customer)).Should().BeEmpty();
        (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(
            new { ShipmentId = (Guid?)null, SyncVersion = 1, ShipmentSetAt = (DateTimeOffset?)null });
        (await kit.LogsAsync()).Should().BeEmpty();
        if (vaka == "ayar tanımsız")
            unset!.Log.Entries.Should().Contain(e => e.Level == LogLevel.Error
                && e.Message.Contains("Bank:MinClientVersion") && e.Message.Contains(kit.LicenseId.ToString()));
        if (vaka == "Since dolu, UA 0.9.11")
            _bank.Log.Entries.Should().Contain(e => e.Level == LogLevel.Information
                && e.Message.Contains("Bank:MinClientVersion") && e.Message.Contains(kit.LicenseId.ToString()));
        if (vaka == "UA yok")
            _bank.Log.Entries.Should().NotContain(
                e => e.Message.Contains("Bank:MinClientVersion") && e.Message.Contains(kit.LicenseId.ToString()),
                "eksik User-Agent'ı satış kapısı reddeder, istek banka kapısına ulaşmaz");
    }

    /// <summary>
    /// Kapı yeniden oynatmadan SONRA gelir: sorular açılmadan uygulanmış komutun yinelenmesi, sorular açıldıktan sonra eski
    /// istemciden gelse de yazmaz ve ilk yanıtını alır (200). Aynı istemcinin yeni komutu kapıya takılır.
    /// </summary>
    [Fact]
    public async Task Banka_kapisi_yeniden_oynatmadan_sonra_ilk_yanit_doner()
    {
        var kit = await Kit.CreateAsync(_bank);
        var customer = NewCustomer();
        var order = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released), o => o.CustomerId = customer);
        var proposed = Guid.NewGuid();
        var body = kit.AttachShipment(Guid.NewGuid(), customer, proposed, [order]);
        var first = await kit.SendAsync(body);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        var applied = await Kit.ReadAsync(first);
        await OpenBankQuestionsAsync(kit);

        var replay = await kit.SendAsync(body);

        replay.StatusCode.Should().Be(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        var replayed = await Kit.ReadAsync(replay);
        replayed.Status.Should().Be("applied");
        replayed.Result.GetRawText().Should().Be(applied.Result.GetRawText());
        (await kit.ShipmentsOfAsync(customer)).Select(s => s.Id).Should().Equal(proposed);
        (await kit.LogsAsync()).Should().ContainSingle();

        var fresh = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), []));

        fresh.StatusCode.Should().Be(HttpStatusCode.Conflict, await fresh.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(fresh)).GetProperty("title").GetString().Should().Be("client-update-required");
        (await kit.LogsAsync()).Should().ContainSingle();
    }

    // ── shipment-decision ────────────────────────────────────────────────────

    /// <summary>
    /// <c>hold</c> (yerel <c>Decide</c>): Held, <c>HeldAt</c> yalnız ilk bekletmede yazılır, sonraki bekletme korur.
    /// Kararın uygulandığı dosyada sürüm her komutta bir artar (durum değişmese de), <c>CommandedAt</c> ve
    /// <c>UpdatedAt</c> sunucu saati. Sonuç kararın dosyalarını sürüm ve tutarıyla taşır; yanıtın <c>shipments</c>'ı
    /// onlardır.
    /// </summary>
    [Fact]
    public async Task Decision_hold_HeldAt_i_yalniz_ilk_bekletmede_yazar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 300m, derived: true);
        var before = DateTimeOffset.UtcNow;

        var first = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "hold", 1));

        var after = DateTimeOffset.UtcNow;
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(first);
        reply.Status.Should().Be("applied");
        reply.Orders.Should().BeEmpty();
        reply.Shipments.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Id = file.Id, Status = "held", Version = 2, CumulativeAmount = 300m });
        var decided = reply.Result.GetProperty("decided").EnumerateArray().Should().ContainSingle().Subject;
        decided.GetProperty("id").GetGuid().Should().Be(file.Id);
        decided.GetProperty("version").GetInt32().Should().Be(2);
        decided.GetProperty("amount").GetDecimal().Should().Be(300m);
        var held = await kit.ShipmentAsync(file.Id);
        held.Status.Should().Be(ShipmentStatus.Held);
        held.HeldAt.Should().NotBeNull().And.BeOnOrAfter(before).And.BeOnOrBefore(after);
        held.CommandedAt.Should().Be(held.HeldAt);
        held.UpdatedAt.Should().Be(held.HeldAt!.Value);

        var again = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "hold", 2));

        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
        var heldAgain = await kit.ShipmentAsync(file.Id);
        heldAgain.HeldAt.Should().Be(held.HeldAt, "HeldAt yalnız ilk bekletmede");
        heldAgain.Version.Should().Be(3);
        heldAgain.CommandedAt.Should().BeOnOrAfter(held.CommandedAt!.Value);
        heldAgain.CumulativeAmount.Should().Be(300m);
    }

    /// <summary>
    /// U12: hedef karardan önce açıksa (Pending/Held) müşterinin öbür açık dosyaları da aynı karara uyar; kapalı dosyalar
    /// (alıcı ödemeli, kargolanmış) ve başka müşterinin dosyası değişmez. Hedef açık değilse (alıcı ödemeli) karar yalnız
    /// ona uygulanır.
    /// </summary>
    [Fact]
    public async Task Decision_U12_karar_musterinin_obur_acik_dosyalarina_uygulanir_hedef_aciksa()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var target = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 100m, derived: true,
            createdAt: StartedAt.AddHours(5));
        var otherOpen = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 200m, derived: false);
        var closed = await kit.SeedShipmentAsync(customer, ShipmentStatus.RecipientPays, 50m, derived: true);
        var shipped = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 70m, derived: true);
        var stranger = await kit.SeedShipmentAsync(NewCustomer(), ShipmentStatus.Pending, 90m, derived: true);

        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), target.Id, "recipient-pays", 1));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        reply.Result.GetProperty("decided").EnumerateArray().Select(d => d.GetProperty("id").GetGuid())
            .Should().Equal(target.Id, otherOpen.Id);
        reply.Shipments.Select(s => s.Id).Should().BeEquivalentTo([target.Id, otherOpen.Id]);
        foreach (var file in new[] { target, otherOpen })
        {
            var saved = await kit.ShipmentAsync(file.Id);
            saved.Status.Should().Be(ShipmentStatus.RecipientPays);
            saved.Version.Should().Be(file.Version + 1);
            saved.CommandedAt.Should().NotBeNull();
            saved.CumulativeAmount.Should().Be(file.CumulativeAmount);
        }
        foreach (var file in new[] { closed, shipped, stranger })
            (await kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(
                new { file.Status, file.Version, CommandedAt = (DateTimeOffset?)null });

        // Açık olmayan hedef: öbür açık dosya karara uymaz.
        var customer2 = NewCustomer();
        var notOpen = await kit.SeedShipmentAsync(customer2, ShipmentStatus.RecipientPays, 40m, derived: true);
        var open2 = await kit.SeedShipmentAsync(customer2, ShipmentStatus.Held, 60m, derived: true);

        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), notOpen.Id, "ship-now", 1)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await kit.ShipmentAsync(notOpen.Id)).Status.Should().Be(ShipmentStatus.Shipped);
        (await kit.ShipmentAsync(open2.Id)).Should().BeEquivalentTo(
            new { Status = ShipmentStatus.Held, open2.Version, CommandedAt = (DateTimeOffset?)null });
    }

    /// <summary>Kargolanmış dosyaya karar 409 <c>shipment-shipped</c> (Shipped son durum, §7.1); ret dosyanın güncel
    /// hâlini taşır, hiçbir şey yazılmaz.</summary>
    [Fact]
    public async Task Decision_kargolanmis_dosyada_409_shipment_shipped()
    {
        var kit = await Kit.CreateAsync(_factory);
        var file = await kit.SeedShipmentAsync(NewCustomer(), ShipmentStatus.Shipped, 300m, derived: true);

        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "hold", file.Version));

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(resp);
        problem.GetProperty("title").GetString().Should().Be("shipment-shipped");
        var current = problem.GetProperty("currentShipments").EnumerateArray().Should().ContainSingle().Subject;
        current.GetProperty("id").GetGuid().Should().Be(file.Id);
        current.GetProperty("status").GetString().Should().Be("shipped");
        (await kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(
            new { Status = ShipmentStatus.Shipped, file.Version, HeldAt = (DateTimeOffset?)null });
        (await kit.LogsAsync()).Should().BeEmpty();
    }

    /// <summary>Bayat <c>expectedVersion</c> → 409 <c>stale</c> ve dosyanın güncel hâli (<c>currentShipments</c>);
    /// hiçbir şey yazılmaz.</summary>
    [Fact]
    public async Task Decision_bayat_expectedVersion_409_stale_guncel_dosya()
    {
        var kit = await Kit.CreateAsync(_factory);
        var file = await kit.SeedShipmentAsync(NewCustomer(), ShipmentStatus.Pending, 300m, derived: true, version: 3);

        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", 2));

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(resp);
        problem.GetProperty("title").GetString().Should().Be("stale");
        var current = problem.GetProperty("currentShipments").EnumerateArray().Should().ContainSingle().Subject;
        current.GetProperty("version").GetInt32().Should().Be(3);
        current.GetProperty("status").GetString().Should().Be("pending");
        (await kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(
            new { Status = ShipmentStatus.Pending, Version = 3, ShippedAt = (DateTimeOffset?)null });
        (await kit.LogsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Kargoya verme (§7.2, M13): kargolanan her dosyada (hedef ve U12 ile öbür açık dosya) bağlı ve ŞU ANDA iptal
    /// edilmiş siparişlerin bağı çözülür — yayını başka kopyada canlı olsa da (K4) — damga <c>ShipmentSetAt</c>, sürüm
    /// bir artar. Tutar onlarsız türetilip donar (DM7; saklanan bayat tutar değil); iptali geri alınmış bağ kalır.
    /// Dosyanın sürümü türetmeye rağmen bir kez artar. Yanıt bağı çözülen siparişleri taşır.
    /// </summary>
    [Fact]
    public async Task Decision_ship_now_su_anda_iptal_edilmis_baglari_cozer_tutar_onlarsiz_donar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 999m, derived: true,
            createdAt: StartedAt.AddHours(5));
        var other = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 120m, derived: true);
        var kept = await kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.ShipmentId = file.Id; o.Price = 300m; });
        var uncancelled = await kit.SeedOrderAsync(released, o =>
        {
            o.CustomerId = customer;
            o.ShipmentId = file.Id;
            o.Price = 50m;
            o.CancelSetAt = StartedAt.AddHours(4);
        });
        var cancelledReleased = await kit.SeedOrderAsync(released, o =>
        {
            o.CustomerId = customer;
            o.ShipmentId = file.Id;
            o.Price = 250m;
            o.CancelledAt = StartedAt.AddHours(4);
            o.CancelSetAt = StartedAt.AddHours(4);
            o.PaidPrice = 250m;
        });
        var cancelledLive = await kit.SeedOrderAsync(live, o =>
        {
            o.CustomerId = customer;
            o.ShipmentId = file.Id;
            o.Price = 100m;
            o.CancelledAt = StartedAt.AddHours(4);
        });
        var cancelledOther = await kit.SeedOrderAsync(released, o =>
        {
            o.CustomerId = customer;
            o.ShipmentId = other.Id;
            o.Price = 80m;
            o.CancelledAt = StartedAt.AddHours(4);
        });
        await kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.ShipmentId = other.Id; o.Price = 120m; });

        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", 1));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        var unlinked = new[] { cancelledReleased.Id, cancelledLive.Id, cancelledOther.Id };
        Guids(reply.Result, "changed").Should().BeEquivalentTo(unlinked);
        reply.Orders.Select(o => o.Id).Should().BeEquivalentTo(unlinked);
        reply.Orders.Should().OnlyContain(o => o.ShipmentId == null && o.ShipmentSetAt != null && o.Version == 2);
        reply.Shipments.Should().OnlyContain(s => s.Status == "shipped");

        var shipped = await kit.ShipmentAsync(file.Id);
        shipped.Status.Should().Be(ShipmentStatus.Shipped);
        shipped.ShippedAt.Should().NotBeNull();
        shipped.CumulativeAmount.Should().Be(350m, "bağlı, iptal edilmemiş siparişler: 300 + 50");
        shipped.Version.Should().Be(2, "türetme ve karar aynı komutta tek sürüm");
        shipped.CommandedAt.Should().Be(shipped.ShippedAt);
        (await kit.ShipmentAsync(other.Id)).Should().BeEquivalentTo(
            new { Status = ShipmentStatus.Shipped, CumulativeAmount = 120m, Version = 2 });
        foreach (var id in unlinked)
            (await kit.OrderAsync(id)).Should().BeEquivalentTo(
                new { ShipmentId = (Guid?)null, ShipmentSetAt = shipped.CommandedAt, SyncVersion = 2 });
        (await kit.OrderAsync(cancelledReleased.Id)).PaidPrice.Should().Be(250m, "yalnız bağ çözülür");
        foreach (var order in new[] { kept, uncancelled })
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(
                new { ShipmentId = (Guid?)file.Id, SyncVersion = 1, ShipmentSetAt = (DateTimeOffset?)null });
    }

    [Fact]
    public async Task Decision_ship_now_iade_kurali_acikken_sevk_oncesi_iptalin_bagini_geri_kurmaz()
    {
        var kit = await Kit.CreateAsync(_factory);
        await kit.WithDbAsync(async db =>
        {
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt = StartedAt;
        });
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var product = await kit.SeedProductAsync();
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 100m, derived: true);
        var order = await kit.SeedOrderAsync(session, o =>
        {
            o.CustomerId = customer;
            o.ProductId = product;
            o.ShipmentId = file.Id;
            o.ShipmentSetAt = file.CreatedAt;
        });
        await kit.SeedSaleMovementAsync(order);

        using var cancel = await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "customer", order));
        cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        var cancelled = await kit.OrderAsync(order.Id);
        cancelled.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        cancelled.ShipmentId.Should().Be(file.Id);

        var version = (await kit.ShipmentAsync(file.Id)).Version;
        using var ship = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", version));
        ship.StatusCode.Should().Be(HttpStatusCode.OK, await ship.Content.ReadAsStringAsync());
        var saved = await kit.OrderAsync(order.Id);
        saved.ShipmentId.Should().BeNull();
        saved.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await Kit.ReadAsync(ship)).Orders.Should().ContainSingle().Which.ShipmentId.Should().BeNull();
        (await kit.MovementsAsync(order.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);
    }

    /// <summary>
    /// §7.2, §4.10-6: kargoya verirken iptalli bağ yalnız TÜRETİLMİŞ dosyada çözülür. Kabul edilmiş (türetilmemiş,
    /// <c>--accept-shipment</c>) dosyanın saklanan tutarı iptalle düşmez, o siparişi de içerir; bağı çözülseydi sipariş
    /// iptali geri alınınca bağsız kalır, sonraki dosyaya girer ve aynı tutar iki dosyada sayılırdı. Kabul edilmiş
    /// dosyada bağ kalır ve tutar saklanan değeriyle donar; aynı kararda (U12) kargolanan türetilmiş dosyanın iptalli
    /// bağı yine çözülür.
    /// </summary>
    [Fact]
    public async Task Decision_ship_now_kabul_edilmis_dosyada_iptalli_bagi_cozmez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var accepted = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 550m, derived: false,
            createdAt: StartedAt.AddHours(5));
        var derived = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 80m, derived: true);
        var cancelledAccepted = await kit.SeedOrderAsync(released, o =>
        {
            o.CustomerId = customer;
            o.ShipmentId = accepted.Id;
            o.Price = 250m;
            o.CancelledAt = StartedAt.AddHours(4);
            o.CancelSetAt = StartedAt.AddHours(4);
        });
        var cancelledDerived = await kit.SeedOrderAsync(released, o =>
        {
            o.CustomerId = customer;
            o.ShipmentId = derived.Id;
            o.Price = 80m;
            o.CancelledAt = StartedAt.AddHours(4);
        });

        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), accepted.Id, "ship-now", 1));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        Guids((await Kit.ReadAsync(resp)).Result, "changed").Should().Equal(cancelledDerived.Id);
        (await kit.ShipmentAsync(accepted.Id)).Should().BeEquivalentTo(new
        {
            Status = ShipmentStatus.Shipped,
            CumulativeAmount = 550m,
            AmountDerivedAt = (DateTimeOffset?)null,
        }, "kabul edilmiş dosya saklanan tutarıyla donar");
        (await kit.OrderAsync(cancelledAccepted.Id)).Should().BeEquivalentTo(
            new { ShipmentId = (Guid?)accepted.Id, SyncVersion = 1, ShipmentSetAt = (DateTimeOffset?)null },
            "kabul edilmiş dosyanın tutarı bu siparişi içeriyor; bağ kalır");
        (await kit.OrderAsync(cancelledDerived.Id)).Should().BeEquivalentTo(
            new { ShipmentId = (Guid?)null, SyncVersion = 2 }, "türetilmiş dosyada iptalli bağ çözülür");
        (await kit.ShipmentAsync(derived.Id)).Should().BeEquivalentTo(
            new { Status = ShipmentStatus.Shipped, CumulativeAmount = 0m });
    }

    /// <summary>
    /// §10.2, §4.6: <c>ShipmentStatusChanged</c> etiket kuralı yalnız bir dosyanın durumu GERÇEKTEN değişen kararda,
    /// çağrı başına bir kez uygulanır (U12 ile iki dosya değişse de tek etiket); hiçbir dosyanın durumunu değiştirmeyen
    /// karar (iki Held dosyada bekletme; sürüm yine ilerler) kuralı tetiklemez. Push yok.
    /// </summary>
    [Fact]
    public async Task Decision_etiket_kurali_durum_degisen_cagrida_bir_kez_degismeyen_kararda_hic()
    {
        var kit = await Kit.CreateAsync(_factory);
        var (customer, conversationId) = await SeedLabelRuleAsync(kit);
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 300m, derived: true,
            createdAt: StartedAt.AddHours(5));
        var other = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 100m, derived: true);

        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "hold", 1)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await LabelCountAsync(kit, conversationId)).Should().Be(0, "Held → Held durum değişikliği değil");
        (await kit.ShipmentAsync(other.Id)).Version.Should().Be(2, "U12: öbür açık dosya da karara uydu");

        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", 2)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await LabelCountAsync(kit, conversationId)).Should().Be(1, "iki dosya kargolandı, tek etiket");
        (await kit.ShipmentAsync(other.Id)).Status.Should().Be(ShipmentStatus.Shipped);
        await kit.WithDbAsync(async db =>
            db.WaConversationLabels.RemoveRange(
                await db.WaConversationLabels.Where(x => x.ConversationId == conversationId).ToListAsync()));
        var third = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 50m, derived: true);

        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), third.Id, "hold", 1)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await LabelCountAsync(kit, conversationId)).Should().Be(1, "Pending → Held durum değişikliği");
        _factory.Push.Sent.Where(n => n.CustomerId == kit.CustomerId).Should().BeEmpty();
    }

    /// <summary>Durum değişikliği hangi dosyada olursa olsun (yalnız hedefte ya da yalnız U12 dosyasında) etiket kuralı
    /// uygulanır.</summary>
    [Theory]
    [InlineData(ShipmentStatus.Pending, ShipmentStatus.Held)]
    [InlineData(ShipmentStatus.Held, ShipmentStatus.Pending)]
    public async Task Decision_tek_dosyanin_durumu_degisse_de_etiket_kurali_uygulanir(
        ShipmentStatus targetStatus, ShipmentStatus otherStatus)
    {
        var kit = await Kit.CreateAsync(_factory);
        var (customer, conversationId) = await SeedLabelRuleAsync(kit);
        var target = await kit.SeedShipmentAsync(customer, targetStatus, 300m, derived: true,
            createdAt: StartedAt.AddHours(5));
        await kit.SeedShipmentAsync(customer, otherStatus, 100m, derived: true);

        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), target.Id, "hold", 1)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await LabelCountAsync(kit, conversationId)).Should().Be(1);
    }

    /// <summary>§7.2: bağ yalnız kargoya verirken çözülür. Bekletme ve alıcı ödemeli kararı bağlı, iptal edilmiş siparişe
    /// dokunmaz ve tutarı yeniden türetmez (saklanan değer kalır).</summary>
    [Theory]
    [InlineData("hold", ShipmentStatus.Held)]
    [InlineData("recipient-pays", ShipmentStatus.RecipientPays)]
    public async Task Decision_ship_now_disinda_iptalli_bagi_cozmez_tutari_turetmez(
        string decision, ShipmentStatus expected)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 999m, derived: true);
        await kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.ShipmentId = file.Id; o.Price = 300m; });
        var cancelled = await kit.SeedOrderAsync(released, o =>
        {
            o.CustomerId = customer;
            o.ShipmentId = file.Id;
            o.Price = 250m;
            o.CancelledAt = StartedAt.AddHours(4);
        });

        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, decision, 1));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(resp);
        Guids(reply.Result, "changed").Should().BeEmpty();
        reply.Orders.Should().BeEmpty();
        (await kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(new
        {
            Status = expected,
            CumulativeAmount = 999m,
            Version = 2,
            ShippedAt = (DateTimeOffset?)null,
        });
        (await kit.OrderAsync(cancelled.Id)).Should().BeEquivalentTo(
            new { ShipmentId = (Guid?)file.Id, SyncVersion = 1, ShipmentSetAt = (DateTimeOffset?)null });
    }

    /// <summary>
    /// U12, birleştirilmiş kopya: hedef henüz taşınmamış bir kopyanın dosyasıysa karar hem kopyanın hem asıl kaydın öbür
    /// açık dosyalarına uyar. Kararın sırası hedef (en eskisi olsa da), sonra en yenisi başta öbürleri.
    /// </summary>
    [Fact]
    public async Task Decision_kopyadaki_dosyada_asil_kaydin_acik_dosyalarina_da_uyar_hedef_basta()
    {
        var kit = await Kit.CreateAsync(_factory);
        var canonical = Guid.NewGuid();
        var alias = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(alias, mergedInto: canonical);
        var target = await kit.SeedShipmentAsync(alias.ToString("N"), ShipmentStatus.Pending, 10m, derived: true,
            createdAt: StartedAt.AddHours(3));
        var older = await kit.SeedShipmentAsync(canonical.ToString("N"), ShipmentStatus.Held, 20m, derived: true,
            createdAt: StartedAt.AddHours(4));
        var newer = await kit.SeedShipmentAsync(canonical.ToString("N"), ShipmentStatus.Pending, 30m, derived: true,
            createdAt: StartedAt.AddHours(5));
        var aliasSibling = await kit.SeedShipmentAsync(alias.ToString("N"), ShipmentStatus.Pending, 40m, derived: true,
            createdAt: StartedAt.AddHours(6));

        var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), target.Id, "hold", 1));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await Kit.ReadAsync(resp)).Result.GetProperty("decided").EnumerateArray()
            .Select(d => d.GetProperty("id").GetGuid())
            .Should().Equal(target.Id, aliasSibling.Id, newer.Id, older.Id);
        foreach (var file in new[] { target, older, newer, aliasSibling })
            (await kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(
                new { Status = ShipmentStatus.Held, Version = 2, file.CumulativeAmount, file.CustomerId });
    }

    /// <summary>Karar yalnız kendi anını yazar: alıcı ödemeli ve kargoya verme ilk bekletmenin <c>HeldAt</c>'ini korur,
    /// alıcı ödemeli <c>ShippedAt</c> yazmaz.</summary>
    [Fact]
    public async Task Decision_obur_kararin_anina_dokunmaz()
    {
        var kit = await Kit.CreateAsync(_factory);
        var file = await kit.SeedShipmentAsync(NewCustomer(), ShipmentStatus.Pending, 300m, derived: true);

        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "hold", 1)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var heldAt = (await kit.ShipmentAsync(file.Id)).HeldAt;
        heldAt.Should().NotBeNull();
        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "recipient-pays", 2)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(new
        {
            Status = ShipmentStatus.RecipientPays,
            HeldAt = heldAt,
            ShippedAt = (DateTimeOffset?)null,
        });

        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", 3)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var shipped = await kit.ShipmentAsync(file.Id);
        shipped.Should().BeEquivalentTo(new { Status = ShipmentStatus.Shipped, HeldAt = heldAt, Version = 4 });
        shipped.ShippedAt.Should().NotBeNull().And.Be(shipped.CommandedAt);
    }

    /// <summary>Bu lisansta olmayan dosya (başka lisansın dosyası dahil) 400 <c>unknown-shipment</c>; geçersiz karar ve
    /// sipariş sürümü taşıyan zarf 400 <c>invalid-payload</c>.</summary>
    [Fact]
    public async Task Decision_bilinmeyen_dosya_400_gecersiz_yuk_400()
    {
        var kit = await Kit.CreateAsync(_factory);
        var foreign = await (await kit.SecondLicenseAsync())
            .SeedShipmentAsync(NewCustomer(), ShipmentStatus.Pending, 10m, derived: true);
        var file = await kit.SeedShipmentAsync(NewCustomer(), ShipmentStatus.Pending, 10m, derived: true);
        var order = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released));

        foreach (var id in new[] { Guid.NewGuid(), foreign.Id })
        {
            var resp = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), id, "hold", 1));
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Kit.ProblemAsync(resp)).GetProperty("title").GetString().Should().Be("unknown-shipment");
        }

        var invalid = new[]
        {
            kit.ShipmentDecision(Guid.NewGuid(), file.Id, "later", 1),
            kit.ShipmentDecision(Guid.NewGuid(), file.Id, "hold", -1),
            kit.Body(Guid.NewGuid(), "shipment-decision",
                new { shipmentId = file.Id, decision = "hold", expectedVersion = 1 }, [(order.Id, 1)]),
        };
        foreach (var body in invalid)
        {
            var resp = await kit.SendAsync(body);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Kit.ProblemAsync(resp)).GetProperty("title").GetString().Should().Be("invalid-payload");
        }
        (await kit.ShipmentAsync(file.Id)).Version.Should().Be(1);
    }

    // ── §7.2 sayısal örnek (sahip kararı Y5), mod On ─────────────────────────

    /// <summary>
    /// §7.2 sayısal örneği: K1 300 bağlanır → F1 = 300, havuz 300; F1 bekletilir; K5 250 bağlanır → aynı dosya, 550;
    /// K5 iptal edilir → bağ kalır, F1 = 300 (eşiğin altına iner); iptal geri alınır → F1 yeniden 550, K5 yine F1'e bağlı
    /// ("Ödendi" işareti), ödenen fiyat yerinde.
    /// </summary>
    [Fact]
    public async Task Y5_sayisal_ornek_iptal_bagi_cozmez_tutari_dusurur_geri_alma_dondurur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = NewCustomer();
        var s1 = await kit.SeedSessionAsync(Kit.Phase.Released);
        var s2 = await kit.SeedSessionAsync(Kit.Phase.Released);
        var k1 = await kit.SeedOrderAsync(s1, o => { o.CustomerId = customer; o.Price = 300m; });
        var f1 = Guid.NewGuid();

        var attach1 = await Kit.ReadAsync(await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, f1, [k1])));
        attach1.Result.GetProperty("shipmentId").GetGuid().Should().Be(f1);
        attach1.Result.GetProperty("pool").GetDecimal().Should().Be(300m);
        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), f1, "hold", 1)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var k5 = await kit.SeedOrderAsync(s2, o => { o.CustomerId = customer; o.Price = 250m; o.Code = "K5"; });
        var attach2 = await Kit.ReadAsync(
            await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [k5])));
        attach2.Result.GetProperty("shipmentId").GetGuid().Should().Be(f1, "bekletilen türetilmiş dosya");
        attach2.Result.GetProperty("pool").GetDecimal().Should().Be(550m);
        (await kit.ShipmentAsync(f1)).Status.Should().Be(ShipmentStatus.Held);
        await kit.WithDbAsync(async db => (await db.Orders.SingleAsync(o => o.Id == k5.Id)).PaidPrice = 250m);

        (await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "customer", await kit.OrderAsync(k5.Id))))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await kit.ShipmentAsync(f1)).CumulativeAmount.Should().Be(300m);
        (await kit.OrderAsync(k5.Id)).ShipmentId.Should().Be(f1, "iptal bağı çözmez");

        (await kit.SendAsync(kit.Uncancel(Guid.NewGuid(), await kit.OrderAsync(k5.Id))))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await kit.ShipmentAsync(f1)).Should().BeEquivalentTo(
            new { CumulativeAmount = 550m, Status = ShipmentStatus.Held });
        (await kit.OrderAsync(k5.Id)).Should().BeEquivalentTo(
            new { ShipmentId = (Guid?)f1, PaidPrice = (decimal?)250m, CancelledAt = (DateTimeOffset?)null });
        (await kit.ShipmentsOfAsync(customer)).Should().ContainSingle();
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string NewCustomer() => Guid.NewGuid().ToString("N");

    /// <summary>İşaretli <c>attach-shipment</c> (<c>subset: true</c>, B-W1'in yükü); <c>expected</c> seçilen Id ve
    /// sürümler.</summary>
    private static object AttachSubset(
        Kit kit, Guid commandId, string customerId, Guid proposedShipmentId,
        IEnumerable<(Guid Id, int Version)> expected) =>
        kit.Body(commandId, "attach-shipment", new { customerId, proposedShipmentId, subset = true }, expected);

    /// <summary>Havale soruları bir kez açılmış lisans: kapı yalnız <c>BankQuestionsSince</c>'e bakar (bayrak kapalı
    /// kalabilir; kapatmak Since'i sıfırlamaz).</summary>
    private static Task OpenBankQuestionsAsync(Kit kit) =>
        kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).BankQuestionsSince =
            DateTimeOffset.UtcNow.AddDays(-1));

    /// <summary>
    /// <c>ShipmentStatusChanged</c> kuralı ve müşterinin WhatsApp sohbeti (telefon projeksiyonda). Kişisel alanlar
    /// üretilir.
    /// </summary>
    private static async Task<(string Customer, Guid ConversationId)> SeedLabelRuleAsync(Kit kit)
    {
        var wpfCustomerId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            var now = DateTimeOffset.UtcNow;
            var phone = TestPhone.NewE164();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = wpfCustomerId, LicenseId = kit.LicenseId, Platform = "youtube",
                Username = $"u-{Guid.NewGuid():N}", Phone = phone, UpdatedAt = now,
            });
            db.WaConversations.Add(new WaConversation
            {
                Id = conversationId, LicenseId = kit.LicenseId, CustomerPhone = phone[1..], PhoneNumberId = "PNID_1",
                Status = "open", CreatedAt = now,
            });
            var label = new WaLabel
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, Name = "Kargo", Color = "#eab308", CreatedAt = now,
            };
            db.WaLabels.Add(label);
            db.WaLabelRules.Add(new WaLabelRule
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, EventKey = WaLabelEvent.ShipmentStatusChanged,
                WaLabelId = label.Id, CreatedAt = now,
            });
            return Task.CompletedTask;
        });
        return (wpfCustomerId.ToString("N"), conversationId);
    }

    private static Task<int> LabelCountAsync(Kit kit, Guid conversationId) =>
        kit.ReadDbAsync(db => db.WaConversationLabels.CountAsync(x => x.ConversationId == conversationId));

    private static List<Guid> Guids(JsonElement result, string property) =>
        result.GetProperty(property).EnumerateArray().Select(e => e.GetGuid()).ToList();
}
