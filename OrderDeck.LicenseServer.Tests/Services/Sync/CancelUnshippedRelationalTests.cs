using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sales;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// D11 (plan 2026-12-18, tasarım §6 "Toplu iptalin sunucu yolu"): <c>cancel-unshipped</c> kişinin kargoya çıkmamış
/// satırlarını müşterinin <c>ship:</c> kilidi altında, tek işlemde, hepsini ya da hiçbirini iptal eder; gerçek SQL
/// Server'da. Kilit <c>shipment-decision</c> ile aynı addır: kargo kararı ve toplu iptal aynı müşteride sırayla koşar.
/// Satırlar ve dosyalar kilit altında yeniden okunur; biri bile iptal edilebilir değilse (D10 kuralı,
/// <see cref="UnshippedCancellation.IsEligible"/>) 409 <c>selection-changed</c> ve sıfır yazım. Birim değişikliği
/// <c>cancel</c> ile aynıdır: iptal alanları, K7 dosya türetmesi, stok +1. Kilit, eşzamanlı yazım ve geri alma
/// InMemory'de kanıtlanamaz.
///
/// <para>İptal panel girişinden (<see cref="SalesCommandService.ExecutePanelAsync"/>, kopya <see cref="Guid.Empty"/>)
/// gönderilir; kargo kararı masaüstünün <c>POST sales/commands</c>'ından. Yarışlar sırayla kurulur: bir komutun
/// kaydetmesi diske inmeden hemen önce kanca öbür komutu başlatır ve onun uygulama kilidinde beklediğini SQL Server'dan
/// görür (<see cref="AppLockWaiterProbe"/>). Her senaryoda ayrı veritabanı.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CancelUnshippedRelationalTests : IAsyncLifetime
{
    private const string Reason = "customer";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private string _connection = null!;
    private CancelFactory _factory = null!;
    private Kit _kit = null!;

    public CancelUnshippedRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connection = await _sql.CreateDatabaseAsync();
        _factory = new CancelFactory(_connection);
        _kit = await Kit.CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _kit.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Panel kişinin üç iptal edilebilir satırını sürümleriyle okur (D10 kuralı). Okumadan sonra birinin dosyası
    /// masaüstünden <c>shipment-decision</c> ile kargoya verilir; kararın dokunmadığı satırların sürümü değişmez. Okunan
    /// seçimle gelen iptal, kilit altında dosyayı Shipped bulur: 409 <c>selection-changed</c>, uymayan satır
    /// (<c>orderIds</c>) ve seçimin güncel hâli (<c>current</c>). Üç satırın iptal alanları, sürümleri, dosyanın donmuş
    /// tutarı ve stok hareketleri değişmez; günlüğe satır girmez.
    /// </summary>
    [Fact]
    public async Task Iptal_KargoKarariArada_TumSecimReddedilir()
    {
        await AssertSqlServerAsync();
        var (canonical, _) = await SeedPersonAsync();
        var person = canonical.ToString("N");
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var file = await _kit.SeedShipmentAsync(person, ShipmentStatus.Pending, 300m, derived: true);
        var linked = await SeedSoldAsync(session, person, 300m, file.Id);
        var loose = await SeedSoldAsync(session, person, 200m);
        var other = await SeedSoldAsync(session, person, 150m);

        var read = await ReadCancellableAsync(canonical);
        read.Select(r => r.Id).Should().BeEquivalentTo([linked.Id, loose.Id, other.Id], "ön koşul: üç satır iptal edilebilir");

        var decision = await _kit.SendAsync(_kit.ShipmentDecision(Guid.NewGuid(), file.Id, "ship-now", file.Version));
        decision.StatusCode.Should().Be(HttpStatusCode.OK, await decision.Content.ReadAsStringAsync());
        var shipped = await _kit.ShipmentAsync(file.Id);
        shipped.Status.Should().Be(ShipmentStatus.Shipped, "ön koşul: dosya okumadan sonra kargoya verildi");
        var before = await SnapshotAsync();

        var reply = await CancelAsync(Guid.NewGuid(), person, read);

        var failed = Failed(reply, SalesCommandRejection.CodeSelectionChanged);
        failed.Extensions["orderIds"].Should().BeAssignableTo<IEnumerable<Guid>>()
            .Which.Should().Equal([linked.Id], "yalnız kargoya çıkan satır uymuyor");
        failed.Extensions["current"].Should().BeAssignableTo<IEnumerable<SalesOrderItem>>()
            .Which.Select(o => (o.Id, o.Version, o.CancelledAt)).Should()
            .BeEquivalentTo(read.Select(r => (r.Id, r.Version, (DateTimeOffset?)null)));
        (await SnapshotAsync()).Should().BeEquivalentTo(before, "seçimin tamamı reddedilir, hiçbir şey yazılmaz");
        foreach (var order in new[] { linked, loose, other })
        {
            (await _kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new
            {
                CancelledAt = (DateTimeOffset?)null,
                CancelReason = (string?)null,
                CancelSetAt = (DateTimeOffset?)null,
                SyncVersion = 1,
            });
            (await _kit.MovementsAsync(order.Id)).Select(m => m.Quantity).Should().Equal(-1);
        }
        (await _kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(
            new { Status = ShipmentStatus.Shipped, CumulativeAmount = 300m, shipped.Version });
        (await _kit.LogsAsync()).Should().NotContain(l => l.Kind == CancelUnshippedCommandHandler.KindName);
    }

    /// <summary>
    /// Aynı müşteri için toplu iptal ve kargo kararı eşzamanlı. Kişinin iki açık dosyası var; iptal eskisindeki iki
    /// satırı seçer, karar yenisini kargoya verir (U12: öbür açık dosya da kargoya çıkar). Kilit ikisini sıraya koyar:
    /// <list type="bullet">
    ///   <item>İptal önce kilidi alır, karar onun commit'ini kilitte bekler. İkisi de başarılı: her iptal anı kargoya
    ///   veriliş anından önce, iptalli satırların bağı kargoya verilirken çözülür ve eski dosyanın donmuş tutarı
    ///   iptalleri içermez.</item>
    ///   <item>Karar önce kilidi alır, iptal onun commit'ini kilitte bekler, dosyayı Shipped okur ve 409
    ///   <c>selection-changed</c> alır. Kararın etkisi tam kalır: donmuş tutar seçilen satırları içerir, satırlar
    ///   iptalsiz ve bağlı, stoka +1 yazılmaz.</item>
    /// </list>
    /// "İptal anı kargoya veriliş anından önce" kilitlerin alındığı sıra için geçerlidir: servis komutun anını kilidi
    /// beklemeden ÖNCE okur. Anını önce okuyan karar kilidi sonra alırsa <c>ShippedAt</c> birkaç milisaniye
    /// <c>CancelledAt</c>'ten erken olabilir; donmuş tutar ve bağın çözülmesi yine doğrudur, çünkü karar iptalli
    /// satırları kilit altında taze okur. Buradaki birinci tur kararı iptal anını okuduktan sonra başlatır.
    /// </summary>
    [Fact]
    public async Task Iptal_KargoKarariEsZamanli_KilitSiralar()
    {
        await AssertSqlServerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);

        // İptal önce.
        var first = await SeedRaceAsync(session);
        Task<HttpResponseMessage>? decisionTask = null;
        var decisionWaited = false;
        _factory.Hook.Arm(CancelUnshippedCommandHandler.KindName, async () =>
        {
            decisionTask = _kit.SendAsync(
                _kit.ShipmentDecision(Guid.NewGuid(), first.Newer.Id, "ship-now", first.Newer.Version));
            decisionWaited = await WaitForLockWaiterAsync();
        });

        Succeeded(await CancelAsync(Guid.NewGuid(), first.Person, first.Selected));

        decisionTask.Should().NotBeNull("kanca kararı iptalin kaydetmesinde başlatır");
        var decision = await decisionTask!;
        decision.StatusCode.Should().Be(HttpStatusCode.OK, await decision.Content.ReadAsStringAsync());
        decisionWaited.Should().BeTrue("karar müşterinin ship kilidinde iptalin commit'ini beklemeli");
        var older = await _kit.ShipmentAsync(first.Older.Id);
        older.Status.Should().Be(ShipmentStatus.Shipped);
        foreach (var order in first.Selected)
        {
            var saved = await _kit.OrderAsync(order.Id);
            saved.CancelledAt.Should().NotBeNull().And.BeBefore(older.ShippedAt!.Value, "iptal kargodan önce");
            saved.ShipmentId.Should().BeNull("kargoya verilirken iptalli bağ çözülür");
        }
        older.CumulativeAmount.Should().Be(first.Kept.Price, "donmuş tutar iptalleri içermez");
        (await _kit.DerivedAmountInDbAsync(first.Older.Id)).Should().Be(older.CumulativeAmount);

        // Karar önce.
        var second = await SeedRaceAsync(session);
        Task<SalesCommandReply>? cancelTask = null;
        var cancelWaited = false;
        _factory.Hook.Arm(ShipmentDecisionCommandHandler.KindName, async () =>
        {
            cancelTask = CancelAsync(Guid.NewGuid(), second.Person, second.Selected);
            cancelWaited = await WaitForLockWaiterAsync();
        });

        var decided = await _kit.SendAsync(
            _kit.ShipmentDecision(Guid.NewGuid(), second.Newer.Id, "ship-now", second.Newer.Version));

        decided.StatusCode.Should().Be(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        cancelTask.Should().NotBeNull("kanca iptali kararın kaydetmesinde başlatır");
        Failed(await cancelTask!, SalesCommandRejection.CodeSelectionChanged);
        cancelWaited.Should().BeTrue("iptal müşterinin ship kilidinde kararın commit'ini beklemeli");
        var frozen = await _kit.ShipmentAsync(second.Older.Id);
        frozen.Status.Should().Be(ShipmentStatus.Shipped);
        frozen.CumulativeAmount.Should().Be(second.Selected.Sum(o => o.Price) + second.Kept.Price,
            "kararın donmuş tutarı seçilen satırları içerir");
        foreach (var order in second.Selected)
        {
            (await _kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new
            {
                CancelledAt = (DateTimeOffset?)null,
                ShipmentId = (Guid?)second.Older.Id,
                SyncVersion = 1,
            });
            (await _kit.MovementsAsync(order.Id)).Select(m => m.Quantity).Should().Equal(-1);
        }
        (await _kit.LogsAsync()).Count(l => l.Kind == CancelUnshippedCommandHandler.KindName)
            .Should().Be(1, "yalnız ilk turun iptali yazıldı");
    }

    /// <summary>
    /// İki eleman kesişen seçimleri aynı anda iptal eder: biri <c>{A, B}</c>, öbürü <c>{B, C}</c>. İlki kaydetmenin
    /// eşiğindeyken ikincisi başlar ve müşterinin kilidinde bekler; ilki commit edince satırları kilit altında taze okur,
    /// kesişen satırın sürümü ilerlemiştir: 409 <c>stale</c>, hiçbir şey yazmaz. Biri 200, öbürü 409; her sipariş bir
    /// kez iptal edilir (sürüm bir artar), her ürün için tek +1 yazılır, dosya bir kez türetilir.
    /// </summary>
    [Fact]
    public async Task IkiEleman_KesisenIptal_TekKazanan()
    {
        await AssertSqlServerAsync();
        var (canonical, copy) = await SeedPersonAsync();
        var person = canonical.ToString("N");
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var file = await _kit.SeedShipmentAsync(person, ShipmentStatus.Pending, 450m, derived: true);
        var a = await SeedSoldAsync(session, person, 100m);
        var b = await SeedSoldAsync(session, copy.ToString("N"), 200m, file.Id);
        var c = await SeedSoldAsync(session, person, 250m, file.Id);
        Task<SalesCommandReply>? rival = null;
        var rivalWaited = false;
        _factory.Hook.Arm(CancelUnshippedCommandHandler.KindName, async () =>
        {
            rival = CancelAsync(Guid.NewGuid(), person, [b, c]);
            rivalWaited = await WaitForLockWaiterAsync();
        });

        var winner = await CancelAsync(Guid.NewGuid(), person, [a, b]);

        rival.Should().NotBeNull("kanca ikinci elemanın iptalini ilkinin kaydetmesinde başlatır");
        var loser = await rival!;
        Succeeded(winner);
        Failed(loser, SalesCommandRejection.CodeStale, "kesişen satırın sürümü ilerledi");
        rivalWaited.Should().BeTrue("ikinci iptal müşterinin kilidinde ilkinin commit'ini beklemeli");

        foreach (var order in new[] { a, b })
        {
            var saved = await _kit.OrderAsync(order.Id);
            saved.CancelledAt.Should().NotBeNull();
            saved.SyncVersion.Should().Be(2, "bir kez iptal edildi");
            (await _kit.MovementsAsync(order.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);
        }
        (await _kit.OrderAsync(c.Id)).Should().BeEquivalentTo(
            new { CancelledAt = (DateTimeOffset?)null, SyncVersion = 1 });
        (await _kit.MovementsAsync(c.Id)).Select(m => m.Quantity).Should().Equal(-1);
        (await _kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(
            new { CumulativeAmount = 250m, Version = file.Version + 1 }, "dosya bir kez türetildi");
        (await _kit.DerivedAmountInDbAsync(file.Id)).Should().Be(250m);
        (await _kit.LogsAsync()).Should().ContainSingle(l => l.Kind == CancelUnshippedCommandHandler.KindName);
    }

    /// <summary>
    /// Aynı <c>CommandId</c>'nin iki kopyası aynı anda (çift dokunuş ya da yanıt kaybı). İkisi de günlüğü boş bulur;
    /// ikincisi müşterinin kilidinde birincinin commit'ini bekler, satırları kilit altında taze okur ve sürümlerini
    /// ilerlemiş bulur. Servis retten sonra günlüğü yeniden okur ve birincinin sonucunu oynatır: iki istek de 200 ve aynı
    /// sonucu alır. Her satır bir kez iptal edilir, her ürün için tek +1 yazılır, dosya bir kez türetilir, günlükte tek
    /// satır.
    /// </summary>
    [Fact]
    public async Task AyniKomut_EsZamanliIkiKopya_IlkSonucuDoner()
    {
        await AssertSqlServerAsync();
        var (canonical, _) = await SeedPersonAsync();
        var person = canonical.ToString("N");
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var file = await _kit.SeedShipmentAsync(person, ShipmentStatus.Pending, 350m, derived: true);
        var a = await SeedSoldAsync(session, person, 100m, file.Id);
        var b = await SeedSoldAsync(session, person, 200m, file.Id);
        var kept = await SeedSoldAsync(session, person, 50m, file.Id);
        var commandId = Guid.NewGuid();
        Task<SalesCommandReply>? copy = null;
        var copyWaited = false;
        _factory.Hook.Arm(CancelUnshippedCommandHandler.KindName, async () =>
        {
            copy = CancelAsync(commandId, person, [a, b]);
            copyWaited = await WaitForLockWaiterAsync();
        });

        var first = Succeeded(await CancelAsync(commandId, person, [a, b]));

        copy.Should().NotBeNull("kanca ikinci kopyayı ilkinin kaydetmesinde başlatır");
        var second = Succeeded(await copy!);
        copyWaited.Should().BeTrue("ikinci kopya müşterinin kilidinde ilkinin commit'ini beklemeli");
        second.Status.Should().Be(first.Status);
        second.Result.GetRawText().Should().Be(first.Result.GetRawText());
        second.Orders.Select(o => (o.Id, o.Version)).Should().Equal(first.Orders.Select(o => (o.Id, o.Version)));

        foreach (var order in new[] { a, b })
        {
            var saved = await _kit.OrderAsync(order.Id);
            saved.CancelledAt.Should().NotBeNull();
            saved.SyncVersion.Should().Be(2, "bir kez iptal edildi");
            (await _kit.MovementsAsync(order.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);
        }
        (await _kit.OrderAsync(kept.Id)).CancelledAt.Should().BeNull();
        (await _kit.ShipmentAsync(file.Id)).Should().BeEquivalentTo(
            new { CumulativeAmount = 50m, Version = file.Version + 1 }, "dosya bir kez türetildi");
        (await _kit.LogsAsync()).Should().ContainSingle(l => l.Kind == CancelUnshippedCommandHandler.KindName);
    }

    /// <summary>
    /// Başarılı toplu iptal, kopya kaydın ham kimliğiyle: biri kopya kaydın dosyaya bağlı yayın satırı, öbürü asıl kaydın
    /// yayın dışı gün satırı. İptal alanları komutun anıyla dolar (<c>CancelledAt</c>, <c>CancelReason</c>,
    /// <c>CancelSetAt</c>), sürüm bir artar; kargo bağı kalır ve türetilmiş dosyanın tutarı iptal kadar düşer; her
    /// satıra +1 iade hareketi yazılır; akış iptali ve dosyanın yeni tutarını verir. Canlı yayındaki satır seçime girince
    /// 409 <c>session-live</c>, başka müşterinin satırı girince 409 <c>selection-changed</c>; ikisinde de sıfır yazım.
    /// </summary>
    [Fact]
    public async Task Iptal_StokDosyaVeAkis()
    {
        await AssertSqlServerAsync();
        var (canonical, copy) = await SeedPersonAsync();
        var person = canonical.ToString("N");
        var broadcast = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var day = await SeedOffBroadcastSessionAsync(new DateOnly(2026, 12, 17));
        var file = await _kit.SeedShipmentAsync(person, ShipmentStatus.Pending, 550m, derived: true);
        var linked = await SeedSoldAsync(broadcast, copy.ToString("N"), 300m, file.Id);
        var kept = await SeedSoldAsync(broadcast, person, 250m, file.Id);
        var offBroadcast = await SeedSoldAsync(day, person, 120m);
        var cursor = (await ChangesAsync(0)).NextAfterSeq;

        var started = DateTimeOffset.UtcNow;
        var response = Succeeded(await CancelAsync(Guid.NewGuid(), copy.ToString("N"), [linked, offBroadcast]));
        var finished = DateTimeOffset.UtcNow;

        var cancelled = new[] { linked.Id, offBroadcast.Id };
        response.Result.GetProperty("changed").EnumerateArray().Select(e => e.GetGuid()).Should()
            .BeEquivalentTo(cancelled);
        foreach (var order in new[] { linked, offBroadcast })
        {
            var saved = await _kit.OrderAsync(order.Id);
            saved.CancelledAt.Should().NotBeNull().And.BeOnOrAfter(started).And.BeOnOrBefore(finished);
            saved.CancelSetAt.Should().Be(saved.CancelledAt);
            saved.CancelReason.Should().Be(Reason);
            saved.SyncVersion.Should().Be(2);
            saved.ShipmentId.Should().Be(order.ShipmentId, "kargo bağı iptalle kalır");
            var movements = await _kit.MovementsAsync(order.Id);
            movements.Select(m => (m.Quantity, m.Reason)).Should()
                .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
            movements[1].OccurredAt.Should().Be(saved.CancelledAt!.Value);
        }
        (await _kit.MovementsAsync(kept.Id)).Select(m => m.Quantity).Should().Equal(-1);
        (await _kit.OrderAsync(kept.Id)).CancelledAt.Should().BeNull();
        var derived = await _kit.ShipmentAsync(file.Id);
        derived.Should().BeEquivalentTo(new
        {
            Status = ShipmentStatus.Pending, CumulativeAmount = 250m, Version = file.Version + 1,
        });

        var page = await ChangesAsync(cursor);
        var fed = page.Items.Where(i => i.Kind == SalesChangeItem.KindOrder).Select(i => i.Order!).ToList();
        fed.Select(o => o.Id).Should().BeEquivalentTo(cancelled);
        fed.Should().OnlyContain(o => o.CancelledAt != null && o.CancelSetAt == o.CancelledAt
                                      && o.CancelReason == Reason && o.Version == 2);
        page.Items.Where(i => i.Kind == SalesChangeItem.KindShipment).Select(i => i.Shipment!).Should()
            .ContainSingle().Which.Should().BeEquivalentTo(new { Id = file.Id, CumulativeAmount = 250m });

        var live = await _kit.SeedSessionAsync(Kit.Phase.Live);
        var liveOrder = await SeedSoldAsync(live, person, 90m);
        var stranger = await SeedSoldAsync(broadcast, Guid.NewGuid().ToString("N"), 80m);
        var before = await SnapshotAsync();

        Failed(await CancelAsync(Guid.NewGuid(), person, [kept, liveOrder]), SalesCommandRejection.CodeSessionLive);
        (await SnapshotAsync()).Should().BeEquivalentTo(before, "canlı yayındaki satır seçimi sıfır yazımla reddeder");

        var foreign = Failed(
            await CancelAsync(Guid.NewGuid(), person, [kept, stranger]), SalesCommandRejection.CodeSelectionChanged);
        foreign.Extensions["orderIds"].Should().BeAssignableTo<IEnumerable<Guid>>()
            .Which.Should().Equal([stranger.Id]);
        (await SnapshotAsync()).Should().BeEquivalentTo(before, "kişiye ait olmayan satır seçimi sıfır yazımla reddeder");
    }

    /// <summary>
    /// Birleşik müşteri (spec 2026-12-21 §7.3, plan Görev 6): A ve B aynı <c>GroupId</c>'de. A'nın kartından gelen toplu
    /// iptal B'nin satırını iptal eder (kişinin eylem sipariş anahtarları; bugün 409 <c>selection-changed</c> alırdı).
    /// İptal siparişin kendi satırında kalır: müşterisi B, kargo bağı yerinde, stoka +1.
    /// </summary>
    [Fact]
    public async Task Toplu_iptal_A_dan_B_nin_satirini_iptal_eder()
    {
        await AssertSqlServerAsync();
        var g = $"g-{Guid.NewGuid():N}";
        var a = await SeedMemberAsync(g);
        var b = await SeedMemberAsync(g);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var bFile = await _kit.SeedShipmentAsync(b.ToString("N"), ShipmentStatus.Pending, 300m, derived: true);
        var bOrder = await SeedSoldAsync(session, b.ToString("N"), 300m, bFile.Id);
        var aOrder = await SeedSoldAsync(session, a.ToString("N"), 200m);

        var response = Succeeded(await CancelAsync(Guid.NewGuid(), a.ToString("N"), [bOrder, aOrder]));

        response.Result.GetProperty("changed").EnumerateArray().Select(e => e.GetGuid()).Should()
            .BeEquivalentTo([bOrder.Id, aOrder.Id]);
        var saved = await _kit.OrderAsync(bOrder.Id);
        saved.CancelledAt.Should().NotBeNull();
        saved.CustomerId.Should().Be(b.ToString("N"), "iptal siparişin kendi satırında kalır");
        saved.ShipmentId.Should().Be(bFile.Id);
        (await _kit.MovementsAsync(bOrder.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);
        (await _kit.ShipmentAsync(bFile.Id)).CumulativeAmount.Should().Be(0m, "B'nin dosyası iptal kadar düşer");
    }

    /// <summary>
    /// A3 (spec 2026-12-21 §5): gruplu kişide silinmiş üye eylemlere katılır. B silinmiş; A'nın kartından gelen toplu
    /// iptal B'nin satırını da iptal eder.
    /// </summary>
    [Fact]
    public async Task Toplu_iptal_gruplu_kiside_silinmis_uyenin_satirini_da_iptal_eder()
    {
        await AssertSqlServerAsync();
        var g = $"g-{Guid.NewGuid():N}";
        var a = await SeedMemberAsync(g);
        var b = await SeedMemberAsync(g, purged: true);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var bOrder = await SeedSoldAsync(session, b.ToString("N"), 150m);

        var response = Succeeded(await CancelAsync(Guid.NewGuid(), a.ToString("N"), [bOrder]));

        response.Result.GetProperty("changed").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(bOrder.Id);
        var saved = await _kit.OrderAsync(bOrder.Id);
        saved.CancelledAt.Should().NotBeNull();
        saved.CustomerId.Should().Be(b.ToString("N"));
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Gruplu bir üye (asıl kayıt); kişisel alanlar üretilir.</summary>
    private async Task<Guid> SeedMemberAsync(string groupId, bool purged = false)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await _kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = _kit.LicenseId, Platform = "instagram", Username = $"p{Guid.NewGuid():N}",
                GroupId = groupId, UpdatedAt = now, PurgedAt = purged ? now.AddMinutes(-30) : null,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private async Task AssertSqlServerAsync() =>
        (await _kit.ReadDbAsync(db => Task.FromResult(db.Database.IsSqlServer()))).Should().BeTrue();

    /// <summary>Toplu iptali panel girişinden, kendi DI kapsamında gönderir; beklenen sürümler satırlardan.</summary>
    private Task<SalesCommandReply> CancelAsync(Guid commandId, string customerId, IEnumerable<Order> orders) =>
        CancelAsync(commandId, customerId, orders.Select(o => (o.Id, o.SyncVersion)).ToList());

    private async Task<SalesCommandReply> CancelAsync(
        Guid commandId, string customerId, IReadOnlyList<(Guid Id, int Version)> lines)
    {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesCommandService>();
        var payload = new { customerId, items = lines.Select(l => l.Id).ToArray(), reason = Reason };
        return await service.ExecutePanelAsync(
            _kit.LicenseId, commandId, CancelUnshippedCommandHandler.KindName,
            JsonSerializer.SerializeToElement(payload, WebJson),
            lines.Select(l => new SalesCommandExpectedDto(l.Id, l.Version)).ToList(), default);
    }

    private static SalesCommandResponse Succeeded(SalesCommandReply reply) =>
        reply.Should().BeOfType<SalesCommandSucceeded>(
            reply is SalesCommandFailed f ? $"{f.StatusCode} {f.Code}: {f.Detail}" : "").Subject.Response;

    private static SalesCommandFailed Failed(SalesCommandReply reply, string code, string because = "")
    {
        var failed = reply.Should().BeOfType<SalesCommandFailed>(because).Subject;
        failed.StatusCode.Should().Be(StatusCodes.Status409Conflict, because);
        failed.Code.Should().Be(code, because);
        return failed;
    }

    /// <summary>Panelin kart okuması (D10 kuralı, <see cref="UnshippedCancellation.Candidates"/>): kişinin devredilmiş
    /// yayındaki iptal edilebilir satırları, sürümleriyle.</summary>
    private Task<List<(Guid Id, int Version)>> ReadCancellableAsync(Guid canonical) =>
        _kit.ReadDbAsync(async db =>
        {
            var copies = await db.WpfCustomerProjections.IgnoreQueryFilters()
                .Where(p => p.LicenseId == _kit.LicenseId && p.MergedIntoId == canonical)
                .Select(p => p.Id)
                .ToListAsync();
            var person = copies.Prepend(canonical).Select(id => id.ToString("N")).ToList();
            var rows = await UnshippedCancellation.Candidates(db, _kit.LicenseId, person).AsNoTracking()
                .Where(o => o.Session!.ReleasedAt != null)
                .Select(o => new { o.Id, o.SyncVersion })
                .ToListAsync();
            return rows.Select(r => (Id: r.Id, Version: r.SyncVersion)).ToList();
        });

    /// <summary>Asıl kayıt ve ona birleştirilmiş bir kopya.</summary>
    private async Task<(Guid Canonical, Guid Copy)> SeedPersonAsync()
    {
        var canonical = Guid.NewGuid();
        var copy = Guid.NewGuid();
        await _kit.SeedProjectionAsync(canonical);
        await _kit.SeedProjectionAsync(copy, mergedInto: canonical);
        return (canonical, copy);
    }

    /// <summary>Ürünü bilinen, stoktan düşmüş (−1) bir satış; isteğe bağlı kargo bağıyla.</summary>
    private async Task<Order> SeedSoldAsync(Guid sessionId, string customerId, decimal price, Guid? shipmentId = null)
    {
        var productId = await _kit.SeedProductAsync();
        var order = await _kit.SeedOrderAsync(sessionId, o =>
        {
            o.CustomerId = customerId;
            o.Price = price;
            o.ShipmentId = shipmentId;
            o.ProductId = productId;
        });
        await _kit.SeedSaleMovementAsync(order);
        return order;
    }

    /// <summary>Sunucunun açtığı biçimde bir yayın dışı gün oturumu (D03): sahipsiz, devredilmiş, gün penceresiyle.</summary>
    private async Task<Guid> SeedOffBroadcastSessionAsync(DateOnly day)
    {
        var (start, end) = OffBroadcastCalendar.Window(day);
        var session = new StreamSession
        {
            Id = Guid.NewGuid(),
            LicenseId = _kit.LicenseId,
            Title = OffBroadcastCalendar.Title(day),
            StartedAt = start,
            EndedAt = end,
            Platforms = "",
            UpdatedAt = start.AddHours(10),
            ReleasedAt = start.AddHours(10),
            OffBroadcastDay = day,
        };
        await _kit.WithDbAsync(db =>
        {
            db.StreamSessions.Add(session);
            return Task.CompletedTask;
        });
        return session.Id;
    }

    /// <summary>Yarış senaryosu: yeni bir kişinin iki açık dosyası. Eskisinde iptal edilecek iki satır ve kalan bir
    /// satır, yenisinde bir satır.</summary>
    private sealed record Race(string Person, Shipment Older, Shipment Newer, IReadOnlyList<Order> Selected, Order Kept);

    private async Task<Race> SeedRaceAsync(Guid session)
    {
        var (canonical, _) = await SeedPersonAsync();
        var person = canonical.ToString("N");
        var older = await _kit.SeedShipmentAsync(person, ShipmentStatus.Pending, 600m, derived: true,
            createdAt: Kit.StartedAt.AddHours(3));
        var newer = await _kit.SeedShipmentAsync(person, ShipmentStatus.Held, 50m, derived: true,
            createdAt: Kit.StartedAt.AddHours(5));
        var selected = new[]
        {
            await SeedSoldAsync(session, person, 300m, older.Id),
            await SeedSoldAsync(session, person, 200m, older.Id),
        };
        var kept = await SeedSoldAsync(session, person, 100m, older.Id);
        await SeedSoldAsync(session, person, 50m, newer.Id);
        return new Race(person, older, newer, selected, kept);
    }

    private sealed record OrderState(
        Guid Id, int Version, DateTimeOffset? CancelledAt, string? CancelReason, DateTimeOffset? CancelSetAt,
        Guid? ShipmentId);

    private sealed record ShipmentState(Guid Id, int Version, decimal Amount, ShipmentStatus Status);

    /// <summary>Lisansın iptalle değişebilecek bütün izi.</summary>
    private sealed record Snapshot(
        List<OrderState> Orders, List<ShipmentState> Shipments, List<Guid> Movements, int Logs);

    private Task<Snapshot> SnapshotAsync()
    {
        var licenseId = _kit.LicenseId;
        return _kit.ReadDbAsync(async db => new Snapshot(
            await db.Orders.AsNoTracking().Where(o => o.LicenseId == licenseId).OrderBy(o => o.Id)
                .Select(o => new OrderState(o.Id, o.SyncVersion, o.CancelledAt, o.CancelReason, o.CancelSetAt,
                    o.ShipmentId))
                .ToListAsync(),
            await db.Shipments.AsNoTracking().Where(s => s.LicenseId == licenseId).OrderBy(s => s.Id)
                .Select(s => new ShipmentState(s.Id, s.Version, s.CumulativeAmount, s.Status))
                .ToListAsync(),
            await db.StockMovements.AsNoTracking().Where(m => m.LicenseId == licenseId).OrderBy(m => m.Id)
                .Select(m => m.Id)
                .ToListAsync(),
            await db.SalesCommandLogs.CountAsync(c => c.LicenseId == licenseId)));
    }

    private async Task<SalesChangesPage> ChangesAsync(long afterSeq)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/licenses/{_kit.LicenseId}/sales/changes?afterSeq={afterSeq}&take=500");
        request.Headers.UserAgent.ParseAdd(Kit.WpfUserAgent);
        var response = await _kit.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<SalesChangesPage>())!;
    }

    /// <summary>Bu veritabanında bir uygulama kilidinde bekleyen istek görülene kadar (en çok kilidin bekleme sınırı)
    /// bekler.</summary>
    private Task<bool> WaitForLockWaiterAsync() =>
        AppLockWaiterProbe.WaitForWaiterAsync(_connection, SalesCommandLock.DefaultTimeout, default);

    /// <summary>
    /// Verilen türün komut günlüğü satırını kaydeden İLK <c>SaveChanges</c>'i, verilen iş bitene dek kaydetmenin eşiğinde
    /// tutar (işlem açık, kilitler tutuluyor, satırlar yazılmadı). Öbür kaydetmeler beklemeden geçer.
    /// </summary>
    private sealed class KindSaveHook : SaveChangesInterceptor
    {
        private string? _kind;
        private Func<Task>? _onFirst;
        private int _fired;

        public void Arm(string kind, Func<Task> onFirst)
        {
            _fired = 0;
            _kind = kind;
            _onFirst = onFirst;
        }

        public void Disarm() => _onFirst = null;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_onFirst is { } onFirst
                && eventData.Context!.ChangeTracker.Entries<SalesCommandLog>()
                    .Any(e => e.State == EntityState.Added && e.Entity.Kind == _kind)
                && Interlocked.Exchange(ref _fired, 1) == 0)
                await onFirst();
            return result;
        }
    }

    /// <summary>Gerçek SQL Server; satış senkronu alt sürümü dolu (masaüstünün kargo kararı); bütün bağlamlarda
    /// <see cref="KindSaveHook"/>.</summary>
    private sealed class CancelFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public KindSaveHook Hook { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }
}
