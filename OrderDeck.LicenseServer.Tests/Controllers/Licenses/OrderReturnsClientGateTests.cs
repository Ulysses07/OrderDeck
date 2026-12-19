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
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;
using SessionItem = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesBackfillTests.SessionItem;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// İade kuralı açık lisansta (<see cref="License.StockCancellationEnabledAt"/> dolu) beş satış yazım yolunun masaüstü sürüm
/// kapısı (iade planı 2026-12-16 G15), gerçek SQL Server'da. <c>sessions/sync</c>, <c>orders/sync</c>,
/// <c>shipments/sync</c>, <c>sales/backfill</c> ve <c>sales/commands</c> isteğin <c>User-Agent</c> sürümünü
/// <c>OrderReturns:MinClientVersion</c> ile karşılaştırır; sipariş ve geri doldurma ayrıca <c>CatalogAware=true</c>, komut
/// açık <c>false</c> olmamasını ister. Uyumsuz istek kalp atışından, boş yanıttan, komut tekrarından ve ilk yazımdan önce
/// 409 <c>client-update-required</c> alır: devir, kargo, sipariş, komut kaydı, kopya kaydı ve stok değişmez. Damga boşken
/// stok tabanının davranışı sürer. Test verisi koşumda üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OrderReturnsClientGateTests(SqlServerContainerFixture sql) : IAsyncLifetime
{
    /// <summary>İade kuralının masaüstü alt sınırı (testte).</summary>
    private const string Min = "0.9.16";

    private const string CurrentAgent = "OrderDeck-WPF/0.9.16";
    private const string NewerAgent = "OrderDeck-WPF/0.9.17";
    private const string OldAgent = "OrderDeck-WPF/0.9.15";
    private const string BrokenAgent = "OrderDeck-WPF/x.y";

    /// <summary>Eski, eksik ve bozuk istek sürümü.</summary>
    private static readonly string?[] RefusedAgents = [OldAgent, null, BrokenAgent];

    private static readonly DateTimeOffset CancelledAt = Kit.StartedAt.AddHours(1);

    private string _connection = null!;
    private GateFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _connection = await sql.CreateDatabaseAsync();
        _factory = new GateFactory(_connection, Min);
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>
    /// Mod On ve Off'ta iade kuralı açık lisansın sahibi: oturum, sipariş ve kargo v1 ve v2 ile, geri doldurma ve komut
    /// geçerli v2 zarfıyla. Eski, eksik ya da bozuk istek sürümü, boş ya da bozuk alt sınır her yolda 409
    /// <c>client-update-required</c> alır ve hiçbir satır, kopya kaydı ya da protokolsüz istek izi yazılmaz. Güncel
    /// sürümde sipariş ve geri doldurmada eksik ya da <c>false</c> katalog alanı da reddedilir; <c>true</c> eski sürümü
    /// geçirmez. Alt sınıra eşit ve daha yeni sürümde mevcut kurallar geçerlidir: Mod Off'ta uyumlu komut yine
    /// <c>mode-off</c> alır. Damgası boş ikinci lisansta eski sürüm bugünkü gibi yazar ve satış stoktan düşer.
    /// </summary>
    [Fact]
    public async Task GuncellemeGerekli_BesSatisYolu_AtomikRet()
    {
        await using var unset = new GateFactory(_connection, "");
        await using var broken = new GateFactory(_connection, "bozuk");

        foreach (var mode in new[] { SalesSyncMode.Off, SalesSyncMode.On })
        {
            var kit = await Kit.CreateAsync(_factory, mode);
            await EnableAsync(kit);
            using var unsetClient = ClientOf(unset, kit);
            using var brokenClient = ClientOf(broken, kit);

            foreach (var probe in await ProbesAsync(kit, mode))
            {
                foreach (var agent in RefusedAgents)
                    await RefusedAsync(kit, kit.Client, probe, agent, catalogAware: true);
                await RefusedAsync(kit, unsetClient, probe, CurrentAgent, catalogAware: true);
                await RefusedAsync(kit, brokenClient, probe, CurrentAgent, catalogAware: true);
                if (probe.Catalog == CatalogRule.Required)
                {
                    await RefusedAsync(kit, kit.Client, probe, CurrentAgent, catalogAware: null);
                    await RefusedAsync(kit, kit.Client, probe, CurrentAgent, catalogAware: false);
                }
                if (probe.Catalog == CatalogRule.ExplicitFalseRefused)
                    await RefusedAsync(kit, kit.Client, probe, CurrentAgent, catalogAware: false);

                foreach (var agent in new[] { CurrentAgent, NewerAgent })
                    await AcceptedAsync(kit.Client, probe, agent, mode);
            }

            // Damgası boş lisans: stok tabanı, eski sürüm bugünkü gibi yazar.
            var legacy = await kit.SecondLicenseAsync(mode);
            foreach (var probe in await ProbesAsync(legacy, mode))
                await AcceptedAsync(legacy.Client, probe, OldAgent, mode);
            var sales = await legacy.ReadDbAsync(db => db.StockMovements.AsNoTracking()
                .Where(m => m.LicenseId == legacy.LicenseId).ToListAsync());
            sales.Should().HaveCount(3, "sipariş v1, v2 ve geri doldurma birer satış düşer").And
                .OnlyContain(m => m.Quantity == -1 && m.Reason == StockMovementReason.Sale);
        }
    }

    /// <summary>
    /// Eski masaüstü yayını devredemez, kargo dosyasını gönderemez. Mod On'da sahibi kayıtlı, iptali kuyrukta olan yayının
    /// v1 ve v2 kapanışı; Mod Off'ta <see cref="StockCancellation.AwaitingShipment"/> iptalinin ilk Pending dosyası v1 ile;
    /// Mod On açılış penceresinde (kip değişiminden önce kayıtlı, kipi görmemiş kopya, <c>SeenMode=0</c>) aynı dosya v2
    /// ile. Hepsi 409 <c>client-update-required</c>: <c>EndedAt</c>, <c>ReleasedAt</c>, <c>SessionReleasedAt</c>, kopya
    /// kaydı, dosya, karar, sipariş sürümü ve stok değişmez. Güncel masaüstü aynı kuyrukta iptal onaylandıktan sonra
    /// yayını devreder; dosyası kabul edilir ve yalnız kabulden sonra bekleyen iptal kargodan önce sayılır, +1 iki
    /// gönderimde bir kez yazılır (G16).
    /// </summary>
    [Fact]
    public async Task EskiKapanisVeKargo_DevirVeStokDegismez()
    {
        // Mod On: sahibi kayıtlı canlı yayın, satışın iptali kuyrukta.
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.On);
        await EnableAsync(kit);
        await kit.SeedReplicaAsync(kit.OwnerReplicaId, DateTimeOffset.UtcNow.AddMinutes(-1));
        var session = await kit.SeedSessionAsync(Kit.Phase.Live);
        var product = await kit.SeedProductAsync();
        var sold = await kit.SeedOrderAsync(session, o => o.ProductId = product);
        await kit.SeedSaleMovementAsync(sold);
        var endedAt = Kit.StartedAt.AddHours(2);

        var legacyClose = new
        {
            sessions = new[] { new SessionItem(session, "Akşam yayını", Kit.StartedAt, endedAt, "youtube", null) },
        };
        await RefusedBodyAsync(kit, kit.Client, kit.SessionsUrl, legacyClose, OldAgent, "eski v1 kapanış");
        await RefusedBodyAsync(kit, kit.Client, kit.SessionsUrl, kit.OwnerClose(session, endedAt, release: true),
            OldAgent, "eski v2 kapanış");
        var live = await kit.SessionAsync(session);
        live.EndedAt.Should().BeNull();
        live.ReleasedAt.Should().BeNull();
        (await kit.OrderAsync(sold.Id)).SessionReleasedAt.Should().BeNull();

        // Güncel masaüstü: önce iptal onaylanır, kuyruk boşalınca yayın devredilir.
        var cancel = ItemOf(sold) with { CancelledAt = CancelledAt, CancelReason = "customer" };
        using (var pushed = await SendAsync(kit.Client, OrdersUrl(kit),
                   PushBody(kit.OwnerReplicaId, seenMode: 1, cancel), CurrentAgent))
        {
            pushed.StatusCode.Should().Be(HttpStatusCode.OK, await pushed.Content.ReadAsStringAsync());
            (await pushed.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!.Single().Status
                .Should().Be("applied");
        }
        using (var released = await SendAsync(kit.Client, kit.SessionsUrl,
                   kit.OwnerClose(session, endedAt, release: true), CurrentAgent))
            released.StatusCode.Should().Be(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        (await kit.SessionAsync(session)).ReleasedAt.Should().NotBeNull("güncel sürüm iptalden sonra devreder");
        var handedOver = await kit.OrderAsync(sold.Id);
        handedOver.CancelledAt.Should().NotBeNull();
        handedOver.SessionReleasedAt.Should().NotBeNull();

        // Mod Off: kargo kararı bekleyen iptalin ilk Pending dosyası eski v1 ile gelir.
        var off = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        await EnableAsync(off);
        var (offFile, offWaiting) = await AwaitingShipmentAsync(off);
        var offBody = new { shipments = new[] { offFile } };
        await RefusedBodyAsync(off, off.Client, ShipmentsUrl(off), offBody, OldAgent, "Mod Off eski v1 dosya");
        await CheckWaitingAsync(off, offFile, offWaiting);
        for (var round = 0; round < 2; round++)
        {
            using (var accepted = await SendAsync(off.Client, ShipmentsUrl(off), offBody, CurrentAgent))
                accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
            (await off.ShipmentAsync(offFile.Id)).Status.Should().Be(ShipmentStatus.Pending,
                "güncel sürümün dosyası kabul edilir");
            await CheckResolvedAsync(off, offWaiting);
        }

        // Mod On açılış penceresi: kip değişiminden önce kayıtlı, Mod On'u görmemiş kopya eski v2 ile gönderir.
        var on = await kit.SecondLicenseAsync(SalesSyncMode.On);
        await EnableAsync(on);
        var window = Guid.NewGuid();
        await on.SeedReplicaAsync(window, DateTimeOffset.UtcNow.AddDays(-2));
        var (onFile, onWaiting) = await AwaitingShipmentAsync(on);
        var onBody = new { shipments = new[] { onFile }, replicaId = window, protocol = 2, seenMode = 0 };
        await RefusedBodyAsync(on, on.Client, ShipmentsUrl(on), onBody, OldAgent, "açılış penceresi eski v2 dosya");
        await CheckWaitingAsync(on, onFile, onWaiting);
        for (var round = 0; round < 2; round++)
        {
            using (var accepted = await SendAsync(on.Client, ShipmentsUrl(on), onBody, CurrentAgent))
                accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
            (await on.ShipmentAsync(onFile.Id)).Status.Should().Be(ShipmentStatus.Pending, "pencerenin kararı alınır");
            await CheckResolvedAsync(on, onWaiting);
        }
    }

    /// <summary>
    /// Eski masaüstünün iptali, geri alması, yedeğin ilk onayı ve ilk gelişinde kesin v2 yedek eklemesi (push ve geri
    /// doldurmayla ayrı) onaylanmaz: başka bir geçerli satış içeren parti de tümüyle reddedilir; sipariş, bağ, sürüm, stok
    /// hareketi ve komut günlüğü değişmez, başarılı satır yanıtı yoktur. Güncel sürüm aynı kuyruğu gönderince asıl
    /// kargodan önce iptal edildiği için yedekle net −1 olur; tekrarda hareket sayısı sabittir.
    /// </summary>
    [Theory]
    [InlineData("onay", false)]
    [InlineData("ekleme", false)]
    [InlineData("ekleme", true)]
    public async Task EskiPaket_Onaylanmaz_GuncelTekrarBirKez(string backupEvent, bool backfill)
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await EnableAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (product, variant) = await kit.SeedVariantAsync();
        var parent = OrderSyncV2Tests.NewItem(session) with { ProductId = product, ProductVariantId = variant };
        var tentative = OrderSyncV2Tests.NewItem(session) with
        {
            IsBackupPromoted = true, IsTentativeBackup = true, ParentOrderId = parent.Id,
        };
        var backup = tentative with { IsTentativeBackup = false };
        var other = OrderSyncV2Tests.NewItem(session) with { ProductId = product, ProductVariantId = variant };
        var replica = kit.OwnerReplicaId;

        await PushAcceptedAsync(kit, replica, backupEvent == "onay" ? [parent, tentative] : [parent]);
        (await kit.MovementsAsync(parent.Id)).Select(m => m.Quantity).Should().Equal(-1);

        var cancelled = parent with { CancelledAt = CancelledAt, CancelReason = "customer" };
        await RefusedBodyAsync(kit, kit.Client, OrdersUrl(kit), PushBody(replica, 0, cancelled, other), OldAgent,
            "eski iptal");
        await PushAcceptedAsync(kit, replica, [cancelled]);
        (await kit.OrderAsync(parent.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        await RefusedBodyAsync(kit, kit.Client, OrdersUrl(kit), PushBody(replica, 0, parent, other), OldAgent,
            "eski geri alma");

        object Batch() => backfill
            ? SalesBackfillTests.Body(replica, [], [backup, other], [], catalogAware: true)
            : PushBody(replica, 0, backup, other);
        var url = backfill ? BackfillUrl(kit) : OrdersUrl(kit);
        await RefusedBodyAsync(kit, kit.Client, url, Batch(), OldAgent, $"eski yedek {backupEvent}");

        for (var round = 0; round < 2; round++)
        {
            using (var response = await SendAsync(kit.Client, url, Batch(), CurrentAgent))
                response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var saved = await kit.OrderAsync(backup.Id);
            saved.IsTentativeBackup.Should().BeFalse();
            saved.ParentOrderId.Should().Be(parent.Id);
            saved.ProductId.Should().Be(product);
            (await kit.MovementsAsync(parent.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);
            (await kit.MovementsAsync(backup.Id)).Select(m => m.Quantity).Should().Equal(-1);
            (await kit.MovementsAsync(other.Id)).Select(m => m.Quantity).Should().Equal(-1);
            var all = await kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
                .Where(m => m.LicenseId == kit.LicenseId).ToListAsync());
            all.Should().HaveCount(4, "tekrarda hareket sayısı sabit");
            all.Where(m => m.OrderId == parent.Id || m.OrderId == backup.Id).Sum(m => m.Quantity)
                .Should().Be(-1, "asıl kargodan önce iptal edildi: yedekle net −1");
        }
    }

    /// <summary>
    /// Komutun katalog beyanı. Mevcut masaüstü <c>CatalogAware</c> göndermez: alt sınıra eşit sürümde kabul edilir. Aynı
    /// zarfta eski ya da bilinmeyen sürüm ve açıkça <c>false</c> gönderen, kayıtlı <c>CommandId</c> tekrarında bile
    /// reddedilir; güncel tekrar ilk sonucu alır. <c>true</c> eski sürümü geçirmez. Operatör beş yolda da 403 alır.
    /// Uyumlu komut başka bir nedenle 409 aldığında (<c>mode-off</c>) kopyanın kalp atışı korunur; uyumsuz komut kopya
    /// kaydı açmaz.
    /// </summary>
    [Fact]
    public async Task Komut_SurumVeKatalogBeyani()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.On);
        await EnableAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var first = await kit.SeedOrderAsync(session);
        var second = await kit.SeedOrderAsync(session);
        var commandId = Guid.NewGuid();

        JsonElement result;
        using (var applied = await SendAsync(kit.Client, kit.Url,
                   CancelCommand(kit.ReplicaId, commandId, first, catalogAware: null, seenMode: 1), CurrentAgent))
        {
            applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
            var body = await Kit.ReadAsync(applied);
            body.Status.Should().Be("applied");
            result = body.Result;
        }
        (await kit.OrderAsync(first.Id)).CancelledAt.Should().NotBeNull();

        foreach (var (agent, catalogAware) in new (string?, bool?)[]
                 {
                     (OldAgent, null), (OldAgent, true), (null, null), (BrokenAgent, null), (CurrentAgent, false),
                 })
            await RefusedBodyAsync(kit, kit.Client, kit.Url,
                CancelCommand(kit.ReplicaId, commandId, first, catalogAware, seenMode: 1), agent,
                $"kayıtlı komutun tekrarı, UA {agent ?? "yok"}, catalogAware {catalogAware?.ToString() ?? "yok"}");

        foreach (var catalogAware in new bool?[] { null, true })
        {
            using var replay = await SendAsync(kit.Client, kit.Url,
                CancelCommand(kit.ReplicaId, commandId, first, catalogAware, seenMode: 1), CurrentAgent);
            replay.StatusCode.Should().Be(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
            var body = await Kit.ReadAsync(replay);
            body.Status.Should().Be("applied");
            body.Result.GetRawText().Should().Be(result.GetRawText(), "güncel tekrar ilk sonucu alır");
        }
        (await kit.LogsAsync()).Should().ContainSingle();

        var next = Guid.NewGuid();
        await RefusedBodyAsync(kit, kit.Client, kit.Url,
            CancelCommand(kit.ReplicaId, next, second, catalogAware: false, seenMode: 1), CurrentAgent, "açık false");
        await RefusedBodyAsync(kit, kit.Client, kit.Url,
            CancelCommand(kit.ReplicaId, next, second, catalogAware: true, seenMode: 1), OldAgent, "true eski sürümde");
        using (var accepted = await SendAsync(kit.Client, kit.Url,
                   CancelCommand(kit.ReplicaId, next, second, catalogAware: true, seenMode: 1), CurrentAgent))
            accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());

        // S21: operatör masaüstü satış yollarına giremez, sürüm kapısına varmadan 403.
        using var staff = await PanelOperatorHelper.StaffClientAsync(_factory, kit.Client);
        foreach (var probe in await ProbesAsync(kit, SalesSyncMode.On))
        {
            using var response = await SendAsync(staff, probe.Url, await probe.Body(true), CurrentAgent);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, probe.Name);
        }

        // Uyumlu komut mode-off ile reddedilse de kalp atışı kalır; uyumsuz komut kopya kaydı açmaz.
        var off = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        await EnableAsync(off);
        var offOrder = await off.SeedOrderAsync(await off.SeedSessionAsync(Kit.Phase.Released));
        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        using (var modeOff = await SendAsync(off.Client, off.Url,
                   CancelCommand(off.ReplicaId, Guid.NewGuid(), offOrder, catalogAware: null, seenMode: 0), CurrentAgent))
        {
            modeOff.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await Kit.ProblemAsync(modeOff)).GetProperty("title").GetString().Should().Be("mode-off");
        }
        (await off.ReplicaAsync(off.ReplicaId))!.LastSeenAt.Should().BeOnOrAfter(startedAt);
        var stranger = Guid.NewGuid();
        await RefusedBodyAsync(off, off.Client, off.Url,
            CancelCommand(stranger, Guid.NewGuid(), offOrder, catalogAware: null, seenMode: 0), OldAgent,
            "uyumsuz komut");
        (await off.ReplicaAsync(stranger)).Should().BeNull("uyumsuz istek kalp atışı yazmaz");
    }

    // ── Beş yol ───────────────────────────────────────────────────────────────

    internal enum CatalogRule
    {
        /// <summary>Zarfta katalog alanı yok (oturum ve kargo): yalnız sürüm.</summary>
        None,

        /// <summary>Sipariş ve geri doldurma: <c>CatalogAware=true</c> zorunlu.</summary>
        Required,

        /// <summary>Komut: alan yoksa sürüm eşiği yeter, açık <c>false</c> reddedilir.</summary>
        ExplicitFalseRefused,
    }

    /// <summary>Beş satış yolundan biri. Gövde her çağrıda taze kimliklerle kurulur; <c>catalogAware</c> null ise alan
    /// gönderilmez.</summary>
    internal sealed record Probe(string Name, string Url, CatalogRule Catalog, Func<bool?, Task<object>> Body)
    {
        public bool IsCommand => Catalog == CatalogRule.ExplicitFalseRefused;
    }

    internal static async Task<IReadOnlyList<Probe>> ProbesAsync(Kit kit, SalesSyncMode mode)
    {
        var seenMode = mode == SalesSyncMode.On ? 1 : 0;
        var product = await kit.SeedProductAsync();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var envelope = new Dictionary<string, object?>
        {
            ["replicaId"] = kit.ReplicaId, ["protocol"] = 2, ["seenMode"] = seenMode,
        };

        static Task<object> Done(Dictionary<string, object?> body) => Task.FromResult<object>(body);
        Dictionary<string, object?> With(Dictionary<string, object?> body, bool v2, bool? catalogAware)
        {
            if (v2)
                foreach (var (key, value) in envelope)
                    body[key] = value;
            if (catalogAware is { } claim) body["catalogAware"] = claim;
            return body;
        }
        Item Sale() => OrderSyncV2Tests.NewItem(null) with { ProductId = product };

        var sessions = $"/api/v1/licenses/{kit.LicenseId}/sessions/sync";
        return
        [
            new("sessions/sync v1", sessions, CatalogRule.None,
                _ => Done(new() { ["sessions"] = new[] { NewSession() } })),
            new("sessions/sync v2", sessions, CatalogRule.None,
                _ => Done(With(new() { ["sessions"] = new[] { NewSession() } }, v2: true, null))),
            new("orders/sync v1", OrdersUrl(kit), CatalogRule.Required,
                c => Done(With(new() { ["orders"] = new[] { Sale() } }, v2: false, c))),
            new("orders/sync v2", OrdersUrl(kit), CatalogRule.Required,
                c => Done(With(new() { ["orders"] = new[] { Sale() }, ["format"] = 2 }, v2: true, c))),
            new("shipments/sync v1", ShipmentsUrl(kit), CatalogRule.None,
                _ => Done(new() { ["shipments"] = new[] { NewFile() } })),
            new("shipments/sync v2", ShipmentsUrl(kit), CatalogRule.None,
                _ => Done(With(new() { ["shipments"] = new[] { NewFile() } }, v2: true, null))),
            new("sales/backfill", BackfillUrl(kit), CatalogRule.Required,
                c => Done(With(new()
                {
                    ["sessions"] = new[] { NewSession() }, ["orders"] = new[] { Sale() },
                    ["shipments"] = Array.Empty<object>(),
                }, v2: true, c))),
            new("sales/commands", kit.Url, CatalogRule.ExplicitFalseRefused, async c =>
                CancelCommand(kit.ReplicaId, Guid.NewGuid(), await kit.SeedOrderAsync(session), c, seenMode)),
        ];
    }

    /// <summary>409 <c>client-update-required</c> ve hiçbir değişiklik: gövde (komutta tohum satırı) ölçümden önce
    /// kurulur.</summary>
    private static async Task RefusedAsync(Kit kit, HttpClient client, Probe probe, string? agent, bool? catalogAware)
    {
        var body = await probe.Body(catalogAware);
        await RefusedBodyAsync(kit, client, probe.Url, body, agent,
            $"{probe.Name}, UA {agent ?? "yok"}, catalogAware {catalogAware?.ToString() ?? "yok"}");
    }

    private static async Task RefusedBodyAsync(
        Kit kit, HttpClient client, string url, object body, string? agent, string because)
    {
        var before = await FingerprintAsync(kit);
        using var response = await SendAsync(client, url, body, agent);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because}: {await response.Content.ReadAsStringAsync()}");
        (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be("client-update-required", because);
        (await FingerprintAsync(kit)).Should().Be(before, because);
    }

    /// <summary>Mevcut kurallar: Mod Off'ta komut <c>mode-off</c>, gerisi 200.</summary>
    private static async Task AcceptedAsync(HttpClient client, Probe probe, string agent, SalesSyncMode mode)
    {
        using var response = await SendAsync(client, probe.Url,
            await probe.Body(probe.Catalog == CatalogRule.Required ? true : null), agent);
        var because = $"{probe.Name}, UA {agent}, mod {mode}: {await response.Content.ReadAsStringAsync()}";
        if (probe.IsCommand && mode == SalesSyncMode.Off)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, because);
            (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be("mode-off", because);
        }
        else
            response.StatusCode.Should().Be(HttpStatusCode.OK, because);
    }

    // ── Gövdeler ──────────────────────────────────────────────────────────────

    private sealed record FileItem(
        Guid Id, string CustomerId, string Status, decimal CumulativeAmount, DateTimeOffset CreatedAt,
        DateTimeOffset? HeldAt, DateTimeOffset? ShippedAt);

    private static FileItem NewFile(string? customerId = null) => new(
        Guid.NewGuid(), customerId ?? Guid.NewGuid().ToString("N"), "pending", 100m, Kit.StartedAt.AddHours(3), null, null);

    private static SessionItem NewSession() =>
        new(Guid.NewGuid(), "Akşam yayını", Kit.StartedAt, Kit.StartedAt.AddHours(2), "youtube", null);

    private static Dictionary<string, object?> CancelCommand(
        Guid replicaId, Guid commandId, Order order, bool? catalogAware, int seenMode)
    {
        var body = new Dictionary<string, object?>
        {
            ["commandId"] = commandId,
            ["replicaId"] = replicaId,
            ["protocol"] = 2,
            ["seenMode"] = seenMode,
            ["kind"] = "cancel",
            ["payload"] = new { items = new[] { order.Id }, reason = "customer" },
            ["expected"] = new[] { new { orderId = order.Id, version = order.SyncVersion } },
        };
        if (catalogAware is { } claim) body["catalogAware"] = claim;
        return body;
    }

    private static object PushBody(Guid replicaId, int seenMode, params Item[] orders) =>
        new { orders, catalogAware = true, replicaId, protocol = 2, seenMode, format = 2 };

    private static async Task PushAcceptedAsync(Kit kit, Guid replicaId, Item[] orders)
    {
        using var response = await SendAsync(kit.Client, OrdersUrl(kit), PushBody(replicaId, 0, orders), CurrentAgent);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!
            .Should().OnlyContain(r => r.Status != "rejected");
    }

    private static Item ItemOf(Order o) => new(
        o.Id, o.SessionId, o.CustomerId, o.Platform, o.Username, o.DisplayName, o.MessageText, o.Code, o.Price,
        o.AddedAt, o.PrintedAt, o.CancelledAt, o.CancelReason, o.IsShippingFee, o.IsBackupPromoted, o.IsTentativeBackup,
        o.ProductId, o.ProductVariantId, BaseVersion: o.SyncVersion, ShipmentId: o.ShipmentId);

    private static string OrdersUrl(Kit kit) => $"/api/v1/licenses/{kit.LicenseId}/orders/sync";

    private static string ShipmentsUrl(Kit kit) => $"/api/v1/licenses/{kit.LicenseId}/shipments/sync";

    private static string BackfillUrl(Kit kit) => $"/api/v1/licenses/{kit.LicenseId}/sales/backfill";

    // ── Kurulum ve okuma ──────────────────────────────────────────────────────

    /// <summary>Lisansın iade kuralını açar (G38'in tek yazımının yerine).</summary>
    private static Task EnableAsync(Kit kit) => kit.WithDbAsync(async db =>
        (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
            DateTimeOffset.UtcNow.AddMinutes(-1));

    /// <summary>Kargo kararı bekleyen iptal (<see cref="StockCancellation.AwaitingShipment"/>): satış düşmüş, bağlı dosya
    /// henüz sunucuda yok. Dönen dosya, bağın ilk Pending gönderimidir.</summary>
    private static async Task<(FileItem File, Order Waiting)> AwaitingShipmentAsync(Kit kit)
    {
        var product = await kit.SeedProductAsync();
        var customer = Guid.NewGuid().ToString("N");
        var file = NewFile(customer);
        var waiting = await kit.SeedOrderAsync(null, o =>
        {
            o.CustomerId = customer;
            o.ProductId = product;
            o.ShipmentId = file.Id;
            o.CancelledAt = CancelledAt;
            o.CancelReason = "customer";
            o.StockCancellation = StockCancellation.AwaitingShipment;
        });
        await kit.SeedSaleMovementAsync(waiting);
        return (file, waiting);
    }

    private static async Task CheckWaitingAsync(Kit kit, FileItem file, Order waiting)
    {
        (await kit.ShipmentsOfAsync(file.CustomerId)).Should().BeEmpty("eski sürümün dosyası yazılmaz");
        var after = await kit.OrderAsync(waiting.Id);
        after.StockCancellation.Should().Be(StockCancellation.AwaitingShipment);
        after.SyncVersion.Should().Be(waiting.SyncVersion);
        (await kit.MovementsAsync(waiting.Id)).Select(m => m.Quantity).Should().Equal(-1);
    }

    /// <summary>Güncel sürümün dosyası kabul edildi (iade planı G16): dosyanın ilk Pending durumu bekleyen iptali kargodan
    /// önce sayar. Karar <see cref="StockCancellation.BeforeShipment"/>, bağ kalır, sürüm bir kez ilerler ve tek +1 yazılır;
    /// dosyanın tekrarı hiçbirini değiştirmez.</summary>
    private static async Task CheckResolvedAsync(Kit kit, Order waiting)
    {
        var after = await kit.OrderAsync(waiting.Id);
        after.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        after.ShipmentId.Should().Be(waiting.ShipmentId);
        after.SyncVersion.Should().Be(waiting.SyncVersion + 1);
        (await kit.MovementsAsync(waiting.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
    }

    /// <summary>Lisansın satış, kargo, oturum, defter, komut günlüğü, kopya kaydı ve protokolsüz istek izi.</summary>
    internal static Task<string> FingerprintAsync(Kit kit) => kit.ReadDbAsync(async db =>
    {
        var id = kit.LicenseId;
        var orders = await db.Orders.AsNoTracking().Where(o => o.LicenseId == id).OrderBy(o => o.Id)
            .Select(o => new
            {
                o.Id, o.SyncVersion, o.CancelledAt, o.ShipmentId, o.StockCancellation, o.OriginReplicaId,
                o.SessionReleasedAt, o.IsTentativeBackup, o.ParentOrderId, o.ProductId, o.ProductVariantId,
            })
            .ToListAsync();
        var sessions = await db.StreamSessions.AsNoTracking().Where(s => s.LicenseId == id).OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.EndedAt, s.ReleasedAt, s.OwnerReplicaId, s.UnsentLabelCount, s.UpdatedAt })
            .ToListAsync();
        var shipments = await db.Shipments.AsNoTracking().Where(s => s.LicenseId == id).OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.Status, s.Version, s.OriginReplicaId })
            .ToListAsync();
        var movements = await db.StockMovements.AsNoTracking().Where(m => m.LicenseId == id).OrderBy(m => m.Id)
            .Select(m => new { m.Id, m.Quantity })
            .ToListAsync();
        var logs = await db.SalesCommandLogs.AsNoTracking().Where(c => c.LicenseId == id).OrderBy(c => c.CommandId)
            .Select(c => c.CommandId)
            .ToListAsync();
        var replicas = await db.WpfReplicas.AsNoTracking().Where(r => r.LicenseId == id).OrderBy(r => r.ReplicaId)
            .Select(r => new { r.ReplicaId, r.LastSeenAt, r.SeenModeOnAt, r.ClientVersion })
            .ToListAsync();
        var traces = await db.SalesLegacyTraces.AsNoTracking().Where(t => t.LicenseId == id)
            .Select(t => t.LastLegacySalesPushAt)
            .ToListAsync();
        return JsonSerializer.Serialize(new { orders, sessions, shipments, movements, logs, replicas, traces });
    });

    /// <summary>Aynı veritabanına bağlı başka bir sunucunun istemcisi, sahibin oturumuyla.</summary>
    private static HttpClient ClientOf(GateFactory factory, Kit kit)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = kit.Client.DefaultRequestHeaders.Authorization;
        return client;
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, object body, string? agent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, body.GetType()) };
        if (agent is not null) request.Headers.UserAgent.ParseAdd(agent);
        return await client.SendAsync(request);
    }

    /// <summary>Gerçek SQL Server; satış senkronu alt sınırı kitin sürümü, iade kuralı alt sınırı verilen değer ve
    /// operatör testi için panel eşiği.</summary>
    private sealed class GateFactory(string connection, string? orderReturnsMin) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            [OrderReturnsConfiguredApiFactory.ConfigKey] = orderReturnsMin,
            [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
        };
    }
}

/// <summary>
/// <see cref="ApiFactory"/> + iade kuralının masaüstü alt sınırı (<c>OrderReturns:MinClientVersion</c>) kitin WPF
/// sürümünde (<see cref="SalesCommandTestKit.WpfUserAgent"/>): iade kuralı açık lisans örnekleri (G14 ve sonrası) güncel
/// masaüstü başlığıyla geçer. Başka hiçbir varsayılanı değiştirmez.
/// </summary>
public sealed class OrderReturnsConfiguredApiFactory : ApiFactory
{
    public const string ConfigKey = "OrderReturns:MinClientVersion";

    protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
    {
        [ConfigKey] = SalesSyncConfiguredApiFactory.MinClientVersion,
    };
}
