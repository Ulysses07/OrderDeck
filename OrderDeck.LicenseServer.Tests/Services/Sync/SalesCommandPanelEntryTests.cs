using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// D05 (plan 2026-12-18, tasarım §6 "Panel ucu ve tekrar güvencesi", "Eski masaüstü uyumu"): komut hattının panel girişi
/// (<see cref="SalesCommandService.ExecutePanelAsync"/>) ve yayın dışı satışın açılış kapısı
/// (<see cref="OffBroadcastGate"/>), InMemory. Panel girişi zarfı, kalp atışını ve masaüstü sürüm kapısını atlar, kopyası
/// <see cref="SalesCommandService.PanelReplicaId"/>'dir ve yalnız <c>add-sale</c> ile <c>cancel-unshipped</c>'i kabul
/// eder. <c>add-sale</c> iki girişte de yeniden oynatmadan SONRA kapıya takılır: lisans On, açılış damgası dolu,
/// <c>OffBroadcast:MinClientVersion</c> ayrıştırılabilir; masaüstünden gelen ayrıca o sürümü ister.
///
/// <para>Kapıların ötesi bu sınıfın konusu değil: fabrika <c>add-sale</c>'in DI'daki işleyicisini, ayrıştırmasını koruyup
/// uygulamada hiçbir şey yazmayan bir sarmalayıcıyla (<see cref="GatesOnly"/>) değiştirir (satışın yazımı D06). Henüz
/// işleyicisi olmayan <c>cancel-unshipped</c> (D11) her yükü kabul eden bir yoklamayla durur; D11 işleyicisi kaydedilince
/// de yerini yoklama alır.</para>
/// </summary>
public sealed class SalesCommandPanelEntryTests : IClassFixture<SalesCommandPanelEntryTests.EntryFactory>
{
    /// <summary>Yayın dışı satışın masaüstü alt sürümü (fabrika ayarı); satış senkronununki (0.9.11) daha eski.</summary>
    private const string OffBroadcastMin = "0.9.20";

    private const string CancelUnshipped = CancelUnshippedCommandHandler.KindName;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly EntryFactory _factory;

    public SalesCommandPanelEntryTests(EntryFactory factory) => _factory = factory;

    /// <summary>
    /// Panel girişi yalnız iki türü kabul eder: masaüstünün türleri (işleyicisi kayıtlı <c>cancel</c> ve
    /// <c>mark-printed</c> dahil) ve bilinmeyen tür 400 <c>unknown-kind</c>, hiçbir şey yazılmaz. <c>add-sale</c> ve
    /// <c>cancel-unshipped</c> uygulanır; günlük satırının kopyası <see cref="Guid.Empty"/>'dir ve hiçbir
    /// <c>WpfReplicas</c> satırı açılmaz.
    /// </summary>
    [Fact]
    public async Task PanelGirisi_YalnizIkiTur()
    {
        SalesCommandService.PanelReplicaId.Should().Be(Guid.Empty);
        var kit = await Kit.CreateAsync(_factory);
        await OpenOffBroadcastAsync(kit);
        var order = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released));
        IReadOnlyList<SalesCommandExpectedDto> orderVersion = [new(order.Id, order.SyncVersion)];

        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesCommandService>();

        var refused = new (string Kind, object Payload, IReadOnlyList<SalesCommandExpectedDto>? Expected)[]
        {
            ("cancel", new { items = new[] { order.Id }, reason = "customer" }, orderVersion),
            ("mark-printed",
                new { batchId = Guid.NewGuid().ToString("N"), items = new[] { new { orderId = order.Id, seq = 1 } } },
                orderVersion),
            ("yok-boyle-bir-tur", new { items = new[] { order.Id } }, null),
        };
        foreach (var (kind, payload, expected) in refused)
        {
            var reply = await service.ExecutePanelAsync(
                kit.LicenseId, Guid.NewGuid(), kind, Json(payload), expected, default);
            var failed = reply.Should().BeOfType<SalesCommandFailed>(kind).Subject;
            failed.StatusCode.Should().Be(StatusCodes.Status400BadRequest, kind);
            failed.Code.Should().Be(SalesCommandService.CodeUnknownKind, kind);
        }
        (await kit.LogsAsync()).Should().BeEmpty();
        var untouched = await kit.OrderAsync(order.Id);
        untouched.CancelledAt.Should().BeNull();
        untouched.SyncVersion.Should().Be(order.SyncVersion);

        var addSaleId = Guid.NewGuid();
        (await service.ExecutePanelAsync(kit.LicenseId, addSaleId, AddSaleCommandHandler.KindName, Json(SalePayload()),
            null, default)).Should().BeOfType<SalesCommandSucceeded>();
        var cancelId = Guid.NewGuid();
        (await service.ExecutePanelAsync(kit.LicenseId, cancelId, CancelUnshipped, Json(CancelUnshippedPayload(order)),
            orderVersion, default)).Should().BeOfType<SalesCommandSucceeded>();

        var logs = await kit.LogsAsync();
        logs.Select(l => (l.CommandId, l.Kind)).Should()
            .BeEquivalentTo(new[] { (addSaleId, AddSaleCommandHandler.KindName), (cancelId, CancelUnshipped) });
        logs.Should().OnlyContain(l => l.ReplicaId == SalesCommandService.PanelReplicaId);
        (await ReplicaCountAsync(kit)).Should().Be(0, "panel bir masaüstü kopyası değildir");
    }

    /// <summary>
    /// Mod Off lisansta panel girişinin iki türü 409 <c>mode-off</c> alır: sipariş, günlük ve kopya satırı yazılmaz. Kip
    /// yeniden oynatmadan ÖNCE denetlenir (masaüstü girişiyle aynı): On iken uygulanmış isteğin tekrarı da Off'ta
    /// <c>mode-off</c> alır; panel bu yüzden niyeti bırakmaz. Açılış kapısı da kendi başına okunduğunda (kartın
    /// <c>offBroadcastReady</c>'si) damga dolu ve alt sürüm geçerliyken Mod Off lisansı hazır saymaz.
    /// </summary>
    [Fact]
    public async Task ModOff_HicbirSeyYazmaz()
    {
        var off = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await OpenOffBroadcastAsync(off);

        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesCommandService>();
        (await OffBroadcastGate.IsReadyAsync(Db(scope.ServiceProvider), off.LicenseId, GateOptions(OffBroadcastMin), default))
            .Should().BeFalse("kapı lisansın On olmasını ister");

        foreach (var (kind, payload) in new[]
                 {
                     (AddSaleCommandHandler.KindName, SalePayload()),
                     (CancelUnshipped, CancelUnshippedPayload(null)),
                 })
        {
            var reply = await service.ExecutePanelAsync(off.LicenseId, Guid.NewGuid(), kind, Json(payload), null, default);
            var failed = reply.Should().BeOfType<SalesCommandFailed>(kind).Subject;
            failed.StatusCode.Should().Be(StatusCodes.Status409Conflict, kind);
            failed.Code.Should().Be(SalesCommandService.CodeModeOff, kind);
        }
        (await off.ReadDbAsync(db => db.Orders.CountAsync(o => o.LicenseId == off.LicenseId))).Should().Be(0);
        (await off.LogsAsync()).Should().BeEmpty();
        (await ReplicaCountAsync(off)).Should().Be(0);

        // Kip yeniden oynatmadan önce: On'da uygulanan istek, mod kapandıktan sonra tekrarlanınca mode-off alır.
        var on = await Kit.CreateAsync(_factory);
        await OpenOffBroadcastAsync(on);
        var commandId = Guid.NewGuid();
        var sale = Json(SalePayload());
        (await service.ExecutePanelAsync(on.LicenseId, commandId, AddSaleCommandHandler.KindName, sale, null, default))
            .Should().BeOfType<SalesCommandSucceeded>();
        await on.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == on.LicenseId)).SalesSyncMode = SalesSyncMode.Off);

        var replay = await service.ExecutePanelAsync(
            on.LicenseId, commandId, AddSaleCommandHandler.KindName, sale, null, default);
        replay.Should().BeOfType<SalesCommandFailed>().Which.Code.Should().Be(SalesCommandService.CodeModeOff);
    }

    /// <summary>
    /// Açılış kapısı: damga boşken ya da <c>OffBroadcast:MinClientVersion</c> boş veya bozukken <c>add-sale</c> 409
    /// <c>off-broadcast-not-ready</c> alır ve günlüğe yazılmaz; <c>cancel-unshipped</c> aynı durumlarda kapıya takılmaz.
    /// Damga dolu ve alt sürüm ayrıştırılabilirken satış kapıyı geçer. Kapı yeniden oynatmadan SONRA gelir: uygulanmış
    /// isteğin tekrarı, kapı sonradan kapansa da ilk sonucunu alır.
    /// </summary>
    [Fact]
    public async Task AcilisDamgasiYok_UrunEklenemez()
    {
        var kit = await Kit.CreateAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        // Damga boş; alt sürüm fabrikada dolu.
        await ExpectNotReadyAsync(services.GetRequiredService<SalesCommandService>(), kit, "damga boş");
        (await OffBroadcastGate.IsReadyAsync(Db(services), kit.LicenseId, GateOptions(OffBroadcastMin), default))
            .Should().BeFalse("damga boş");

        // Damga dolu; alt sürüm boş ya da bozuk.
        await OpenOffBroadcastAsync(kit);
        foreach (var min in new[] { null, "", "  ", "abc", "0.9.x", "0.9.20-" })
        {
            await ExpectNotReadyAsync(ServiceWith(services, min), kit, $"alt sürüm '{min}'");
            (await OffBroadcastGate.IsReadyAsync(Db(services), kit.LicenseId, GateOptions(min), default))
                .Should().BeFalse($"alt sürüm '{min}'");
        }
        (await kit.LogsAsync()).Should().OnlyContain(l => l.Kind == CancelUnshipped, "reddedilen satış günlüğe yazılmaz");

        // Damga dolu, alt sürüm ayrıştırılabilir: kapı açık.
        (await OffBroadcastGate.IsReadyAsync(Db(services), kit.LicenseId, GateOptions(OffBroadcastMin), default))
            .Should().BeTrue();
        var commandId = Guid.NewGuid();
        var sale = Json(SalePayload());
        (await services.GetRequiredService<SalesCommandService>().ExecutePanelAsync(
            kit.LicenseId, commandId, AddSaleCommandHandler.KindName, sale, null, default))
            .Should().BeOfType<SalesCommandSucceeded>();

        // Kapı sonradan kapansa da (alt sürüm boşaltıldı) uygulanmış isteğin tekrarı ilk sonucunu alır.
        (await ServiceWith(services, null).ExecutePanelAsync(
            kit.LicenseId, commandId, AddSaleCommandHandler.KindName, sale, null, default))
            .Should().BeOfType<SalesCommandSucceeded>("tekrar kapıdan önce oynatılır");
        (await kit.LogsAsync()).Where(l => l.Kind == AddSaleCommandHandler.KindName).Should().ContainSingle();
    }

    /// <summary>
    /// Kapının nedeni (kartın <c>offBroadcastReason</c>'ı): kapı kapalıyken açılış sırasında İLK tutmayan koşulun kodu,
    /// açıkken null; <see cref="OffBroadcastGate.IsReadyAsync"/> aynı hükmü verir. Sıra: satış senkronu On değil
    /// <c>sales-sync-off</c>; <c>OffBroadcast:MinClientVersion</c> boş ya da bozuk <c>desktop-version-pending</c> (damga da
    /// boşken: alt sınır yazılmadan açılış yapılamaz, bugünkü prod hâli); damga boş <c>not-enabled-for-license</c>.
    /// Lisans yoksa kapı kapalı kalır.
    /// </summary>
    [Fact]
    public async Task KapiNedeni_IlkTutmayanKosul()
    {
        var kit = await Kit.CreateAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope.ServiceProvider);

        var cases = new (SalesSyncMode Mode, string? Min, bool Stamped, string? Reason)[]
        {
            (SalesSyncMode.Off, OffBroadcastMin, true, "sales-sync-off"),
            (SalesSyncMode.Off, null, false, "sales-sync-off"),
            (SalesSyncMode.On, null, false, "desktop-version-pending"),
            (SalesSyncMode.On, "0.9.x", true, "desktop-version-pending"),
            (SalesSyncMode.On, OffBroadcastMin, false, "not-enabled-for-license"),
            (SalesSyncMode.On, OffBroadcastMin, true, null),
        };
        foreach (var (mode, min, stamped, reason) in cases)
        {
            var license = await kit.SecondLicenseAsync(mode);
            if (stamped) await OpenOffBroadcastAsync(license);
            var because = $"mod {mode}, alt sürüm '{min}', damga {(stamped ? "dolu" : "boş")}";

            (await OffBroadcastGate.NotReadyReasonAsync(db, license.LicenseId, GateOptions(min), default))
                .Should().Be(reason, because);
            (await OffBroadcastGate.IsReadyAsync(db, license.LicenseId, GateOptions(min), default))
                .Should().Be(reason is null, because);
        }

        (await OffBroadcastGate.NotReadyReasonAsync(db, Guid.NewGuid(), GateOptions(OffBroadcastMin), default))
            .Should().NotBeNull("lisans yoksa kapı kapalı");
    }

    /// <summary>
    /// Masaüstünden (<c>POST sales/commands</c>) gelen <c>add-sale</c>, <c>User-Agent</c> sürümü
    /// <c>OffBroadcast:MinClientVersion</c>'ın altındaysa 409 <c>client-update-required</c> alır ve yazılmaz; o sürüm ve
    /// üstü geçer. <c>SalesSync:MinClientVersion</c> kapısı ve öbür türler değişmez: 0.9.11'in <c>cancel</c>'ı uygulanır,
    /// 0.9.10 her türde reddedilir. Uygulanmış satışın tekrarı sürüm kapısına takılmaz.
    /// </summary>
    [Fact]
    public async Task WpfSurumu_AltSinirAltinda_UrunEklemez()
    {
        var kit = await Kit.CreateAsync(_factory);
        await OpenOffBroadcastAsync(kit);
        var order = await kit.SeedOrderAsync(await kit.SeedSessionAsync(Kit.Phase.Released));

        foreach (var userAgent in new[]
                 {
                     Kit.WpfUserAgent, "OrderDeck-WPF/0.9.19", "OrderDeck-WPF/0.9.20-rc1", "OrderDeck-WPF/0.9.10",
                     "Mozilla/5.0", null,
                 })
        {
            var resp = await kit.SendAsync(
                kit.Body(Guid.NewGuid(), AddSaleCommandHandler.KindName, SalePayload(), []), userAgent);
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, userAgent ?? "UA yok");
            (await Kit.ProblemAsync(resp)).GetProperty("title").GetString()
                .Should().Be(SalesCommandService.CodeClientUpdateRequired, userAgent ?? "UA yok");
        }
        (await kit.LogsAsync()).Should().BeEmpty();

        // Satış senkronunun kapısı değişmedi: 0.9.10'un cancel'ı reddedilir, 0.9.11'inki uygulanır.
        var oldCancel = await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "customer", order), "OrderDeck-WPF/0.9.10");
        oldCancel.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Kit.ProblemAsync(oldCancel)).GetProperty("title").GetString()
            .Should().Be(SalesCommandService.CodeClientUpdateRequired);
        (await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "customer", order), Kit.WpfUserAgent))
            .StatusCode.Should().Be(HttpStatusCode.OK, "öbür türler yayın dışı alt sürümüne bakmaz");

        // Alt sınırı karşılayan masaüstü satışı yazar; günlüğün kopyası masaüstününkidir.
        var commandId = Guid.NewGuid();
        var sale = kit.Body(commandId, AddSaleCommandHandler.KindName, SalePayload(), []);
        (await kit.SendAsync(sale, "OrderDeck-WPF/0.9.20")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.SendAsync(kit.Body(Guid.NewGuid(), AddSaleCommandHandler.KindName, SalePayload(), []),
            "OrderDeck-WPF/0.9.21")).StatusCode.Should().Be(HttpStatusCode.OK);
        var log = (await kit.LogsAsync()).Single(l => l.CommandId == commandId);
        log.ReplicaId.Should().Be(kit.ReplicaId);

        // Uygulanmış satışın tekrarı yayın dışı sürüm kapısından önce oynatılır.
        (await kit.SendAsync(sale, Kit.WpfUserAgent)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.LogsAsync()).Count(l => l.Kind == AddSaleCommandHandler.KindName).Should().Be(2);
    }

    // ── Yardımcılar ──────────────────────────────────────────────────────────────

    private static async Task ExpectNotReadyAsync(SalesCommandService service, Kit kit, string because)
    {
        var reply = await service.ExecutePanelAsync(
            kit.LicenseId, Guid.NewGuid(), AddSaleCommandHandler.KindName, Json(SalePayload()), null, default);
        var failed = reply.Should().BeOfType<SalesCommandFailed>(because).Subject;
        failed.StatusCode.Should().Be(StatusCodes.Status409Conflict, because);
        failed.Code.Should().Be(SalesCommandService.CodeOffBroadcastNotReady, because);

        (await service.ExecutePanelAsync(kit.LicenseId, Guid.NewGuid(), CancelUnshipped,
                Json(CancelUnshippedPayload(null)), null, default))
            .Should().BeOfType<SalesCommandSucceeded>($"toplu iptal açılış kapısına bakmaz ({because})");
    }

    /// <summary>Yayın dışı satışı lisansta açar (<c>sales-sync off-broadcast enable</c>'ın yazdığı damga, D15).</summary>
    private static Task OpenOffBroadcastAsync(Kit kit) =>
        kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).OffBroadcastSalesEnabledAt =
            DateTimeOffset.UtcNow.AddMinutes(-1));

    private static Task<int> ReplicaCountAsync(Kit kit) =>
        kit.ReadDbAsync(db => db.WpfReplicas.CountAsync(r => r.LicenseId == kit.LicenseId));

    /// <summary>Panelin gönderdiği biçimde bir satış: ham müşteri kimliği ve tek satır (ürün yazılmaz, D06).</summary>
    private static object SalePayload() => new
    {
        customerId = Guid.NewGuid().ToString("N"),
        items = new[]
        {
            new
            {
                newOrderId = Guid.NewGuid(), productId = Guid.NewGuid(), productVariantId = (Guid?)null,
                price = 150m, zeroPriceConfirmed = false,
            },
        },
    };

    private static object CancelUnshippedPayload(Order? order) => new
    {
        customerId = order?.CustomerId ?? Guid.NewGuid().ToString("N"),
        items = new[] { order?.Id ?? Guid.NewGuid() },
        reason = "customer",
    };

    private static JsonElement Json(object payload) => JsonSerializer.SerializeToElement(payload, WebJson);

    private static OffBroadcastOptions GateOptions(string? min) => new() { MinClientVersion = min };

    private static LicenseDbContext Db(IServiceProvider services) => services.GetRequiredService<LicenseDbContext>();

    /// <summary>Fabrikanın işleyicileriyle, verilen yayın dışı alt sürümüyle bir servis.</summary>
    private static SalesCommandService ServiceWith(IServiceProvider services, string? min) =>
        ActivatorUtilities.CreateInstance<SalesCommandService>(
            services, EntryFactory.Handlers(services), Options.Create(GateOptions(min)));

    /// <summary>
    /// Satış senkronu (0.9.11) ve yayın dışı satış (<see cref="OffBroadcastMin"/>) alt sürümleri dolu; komut servisi
    /// <see cref="Handlers"/>'ın listesiyle kurulur.
    /// </summary>
    public sealed class EntryFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["OffBroadcast:MinClientVersion"] = OffBroadcastMin,
        };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<SalesCommandService>();
                services.AddScoped(sp => ActivatorUtilities.CreateInstance<SalesCommandService>(sp, Handlers(sp)));
            });
        }

        /// <summary>
        /// DI'daki işleyiciler; <c>add-sale</c>'in kayıtlı işleyicisi (yoksa hata: kayıt D05'in parçası)
        /// <see cref="GatesOnly"/> ile sarılır, <c>cancel-unshipped</c> her yükü kabul eden yoklamadır.
        /// </summary>
        public static List<ISalesCommandHandler> Handlers(IServiceProvider services)
        {
            var registered = services.GetServices<ISalesCommandHandler>().ToList();
            var addSale = registered.OfType<AddSaleCommandHandler>().Single();
            return registered
                .Where(h => h.Kind is not (AddSaleCommandHandler.KindName or CancelUnshipped))
                .Append(new GatesOnly(addSale))
                .Append(new GatesOnly(new AnyPayload(CancelUnshipped)))
                .ToList();
        }
    }

    /// <summary>İç işleyicinin ayrıştırması ve kanonik yükü; uygulamada hiçbir şey yazmaz.</summary>
    private sealed class GatesOnly(ISalesCommandHandler inner) : ISalesCommandHandler
    {
        public string Kind => inner.Kind;

        public int MaxExpected => inner.MaxExpected;

        public bool TryParse(
            JsonElement payload,
            IReadOnlyList<SalesCommandExpected> expected,
            [NotNullWhen(true)] out ISalesCommand? command,
            [NotNullWhen(false)] out string? error)
        {
            command = null;
            if (!inner.TryParse(payload, expected, out var parsed, out error)) return false;
            command = new Command(parsed);
            return true;
        }

        private sealed class Command(ISalesCommand parsed) : ISalesCommand
        {
            public object CanonicalPayload => parsed.CanonicalPayload;

            public IReadOnlyList<Guid> OrderIds => parsed.OrderIds;

            public Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct) =>
                Task.FromResult(new SalesCommandOutcome([], []));
        }
    }

    /// <summary>Her yükü kabul eden tür; kanonik yük ham metindir.</summary>
    private sealed class AnyPayload(string kind) : ISalesCommandHandler
    {
        public string Kind => kind;

        public bool TryParse(
            JsonElement payload,
            IReadOnlyList<SalesCommandExpected> expected,
            [NotNullWhen(true)] out ISalesCommand? command,
            [NotNullWhen(false)] out string? error)
        {
            error = null;
            command = new Command(payload.ValueKind == JsonValueKind.Undefined ? "" : payload.GetRawText());
            return true;
        }

        private sealed class Command(string raw) : ISalesCommand
        {
            public object CanonicalPayload => raw;

            public IReadOnlyList<Guid> OrderIds => [];

            public Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct) =>
                throw new InvalidOperationException("Yoklama yalnız GatesOnly içinde kullanılır.");
        }
    }
}
