using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Masaüstünün kargo kararı ve sipariş seçimi (<c>POST /api/panel/bank-transfers/shipping-steps/{stepId}/decide</c>; banka havalesi
/// spec'i 2026-10-10 §4.6.2 "Karar" ve "Sipariş seçimi", §6; S3d planı Görev 11, Karar 13, 17 a/d, 18, 20-23; kontrolcü kararı 6
/// inceltmesi), InMemory, uç üzerinden (WPF User-Agent'ıyla sahip). Geçerlilik ve doğrulama (aday kümesinin alt kümesi, devredilmiş
/// siparişte sürüm, <c>blocked</c>), seçimli yazım (decide fiyatı, <c>RecordId</c> kuralı, <c>Excluded</c>, başka satırın yeni adımı,
/// canlı siparişte saklama), seçimsiz dosya yolu (bağlı küme, kısmen bağlı, <c>NothingToBind</c>, geri alınan adımın bağı, kargolanmış
/// ya da alıcı ödemeli dosya ve kalanı, listenin dosyasıyla tek kural), eşik, fark, <c>Shortage</c>'ın yeniden okunması (Karar 20 ve
/// Belirsiz), idempotens, etiket ve olayın kaydı (<c>effects</c>, <c>recipientPaysFlagBefore</c>). Kapanmış dosyanın öbür kuralları
/// (kalanın dosyasında eşik ve U12, kalansız alıcı ödemeli dosya, yaş ve sıra bağımlılıkları), devir beklemesi ve Belirsiz'in kalansız
/// istisnası (kontrolcü kararı 10) <c>ShippingStepDecideTests.ClosedFile.cs</c>'te. "Evet" karar servisinden (uç olmadan); adım, ödeme,
/// kayıt, tahsis ve <c>Confirmed</c> olayı gereken yerde doğrudan tohumlanır (<see cref="RunnerSeed"/>). Lisansın bugünkü kargo ayarı
/// eşik 1000, ücret 80. Kimlik uç teli ve yetki
/// <see cref="PanelShippingStepsControllerTests"/>'te, aynı <c>requestId</c>'li eşzamanlı iki karar
/// <see cref="PanelShippingStepsRelationalTests"/>'te (SQL Server). Tohumlar üretilir (kimlik, kullanıcı adı).
/// </summary>
public sealed partial class ShippingStepDecideTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers/shipping-steps";
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.14";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

    private readonly BankTransfersApiFactory _factory;

    public ShippingStepDecideTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>
    /// Geçerlilik ve doğrulama (§4.6.2 "Geçerlilik", "Doğrulama (H4)"; Karar 22). Kartın seçimi aday kümesinin alt kümesi olmalı:
    /// aday olmayan, sürümü değişmiş devredilmiş, başka kişinin, iptal edilmiş, bağlı ve yedek sipariş ile <c>blocked</c> sipariş (TT
    /// satırının bu ödemeye açık adımı varken IG kartında TT siparişi) 409 <c>stale</c>. Seçimsiz nedende <c>orderIds</c> 400
    /// <c>orders-not-allowed</c>; seçimli nedende <c>orderIds</c> yoksa, Id yineleniyorsa ya da tavan aşılıyorsa 400
    /// <c>invalid-request</c>; boş seçimde <c>hold</c> ve eşikte <c>normal</c> 400 <c>invalid-decision</c>; <c>Waiting</c>,
    /// <c>Reverting</c> ve <c>RetryExhausted</c> adım 409 <c>stale</c>; satış senkronu kapalı 409 <c>mode-off</c>. Hiçbirinde yazım yok
    /// (adım, satırlar ve siparişler aynı, olay yok). Gövdedeki bilinmeyen <c>"all": true</c> yok sayılır: seçim yine <c>orderIds</c>'tir
    /// (istek şeması "hepsi" taşımaz), seçilmeyen aday bağsız kalır.
    /// </summary>
    [Theory]
    [InlineData("aday-disi")]
    [InlineData("surumu-degismis-devredilmis")]
    [InlineData("baska-kisinin")]
    [InlineData("iptal")]
    [InlineData("bagli")]
    [InlineData("yedek")]
    [InlineData("blocked")]
    [InlineData("secimsizde-orderIds")]
    [InlineData("secimlide-orderIds-yok")]
    [InlineData("yinelenen")]
    [InlineData("tavan")]
    [InlineData("bos-secimde-hold")]
    [InlineData("esikte-normal")]
    [InlineData("waiting")]
    [InlineData("reverting")]
    [InlineData("retry-exhausted")]
    [InlineData("mode-off")]
    [InlineData("all")]
    public async Task Decide_dogrulamasi(string vaka)
    {
        var kit = await BankKitAsync();
        var group = $"g-{Guid.NewGuid():N}";
        var customer = await CustomerAsync(kit, group: group);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var free = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var other = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 280m);
        var stepId = vaka switch
        {
            "secimsizde-orderIds" => await RunnerSeed.StepAsync(kit, payment, customer, [new(free.Id, 100m)],
                s => RunnerSeed.Ask(s, PaymentShipmentStepReason.RecipientPays)),
            "esikte-normal" => (await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.Threshold)).Step,
            "waiting" => await RunnerSeed.StepAsync(kit, payment, customer, []),
            "reverting" => await RunnerSeed.StepAsync(kit, payment, customer, [],
                s => (s.State, s.NextAttemptAt) = (PaymentShipmentStepState.Reverting, null)),
            "retry-exhausted" => await RunnerSeed.StepAsync(kit, payment, customer, [],
                s => s.Reason = PaymentShipmentStepReason.RetryExhausted),
            _ => await CardAsync(kit, payment, customer),
        };

        IEnumerable<(Guid Id, int Version)>? tokens = [(free.Id, free.SyncVersion)];
        var decision = "normal";
        switch (vaka)
        {
            case "aday-disi":
                tokens = [(Guid.NewGuid(), 1)];
                break;
            case "surumu-degismis-devredilmis":
                tokens = [(free.Id, free.SyncVersion + 1)];
                break;
            case "baska-kisinin":
                var stranger = await RunnerSeed.OrderAsync(kit, session, await CustomerAsync(kit), 100m);
                tokens = [(stranger.Id, stranger.SyncVersion)];
                break;
            case "iptal":
                var cancelled = await RunnerSeed.OrderAsync(kit, session, customer, 100m, o =>
                {
                    o.CancelledAt = DateTimeOffset.UtcNow.AddHours(-1);
                    o.CancelSetAt = o.CancelledAt;
                });
                tokens = [(cancelled.Id, cancelled.SyncVersion)];
                break;
            case "bagli":
                var file = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, DateTimeOffset.UtcNow.AddHours(-1));
                var bound = await RunnerSeed.OrderAsync(kit, session, customer, 100m,
                    o => (o.ShipmentId, o.ShipmentSetAt) = (file, DateTimeOffset.UtcNow.AddHours(-1)));
                tokens = [(bound.Id, bound.SyncVersion)];
                break;
            case "yedek":
                var backup = await RunnerSeed.OrderAsync(kit, session, customer, 100m, o => o.IsTentativeBackup = true);
                tokens = [(backup.Id, backup.SyncVersion)];
                break;
            case "blocked":
                var tt = await CustomerAsync(kit, "tiktok", group);
                var ttOrder = await RunnerSeed.OrderAsync(kit, session, tt, 100m);
                await RunnerSeed.StepAsync(kit, payment, tt, [new(ttOrder.Id, 100m)]);
                tokens = [(ttOrder.Id, ttOrder.SyncVersion)];
                break;
            case "secimsizde-orderIds":
                tokens = [];
                break;
            case "secimlide-orderIds-yok":
            case "esikte-normal":
            case "waiting":
            case "reverting":
            case "retry-exhausted":
                tokens = null;
                break;
            case "yinelenen":
                tokens = [(free.Id, free.SyncVersion), (free.Id, free.SyncVersion)];
                break;
            case "tavan":
                tokens = Enumerable.Range(0, SalesCommandService.MaxSetOrders + 1).Select(_ => (Guid.NewGuid(), 1)).ToList();
                break;
            case "bos-secimde-hold":
                tokens = [];
                decision = "hold";
                break;
            case "mode-off":
                await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);
                break;
        }

        var before = await RunnerSeed.LoadStepAsync(kit, stepId);
        var body = Body(decision, before.Version, tokens: tokens);
        if (vaka == "all") body["all"] = true;

        var resp = await DecideAsync(kit, stepId, body);

        var (status, title) = vaka switch
        {
            "secimsizde-orderIds" => (HttpStatusCode.BadRequest, "orders-not-allowed"),
            "secimlide-orderIds-yok" or "yinelenen" or "tavan" => (HttpStatusCode.BadRequest, "invalid-request"),
            "bos-secimde-hold" or "esikte-normal" => (HttpStatusCode.BadRequest, "invalid-decision"),
            "mode-off" => (HttpStatusCode.Conflict, "mode-off"),
            "all" => (HttpStatusCode.OK, (string?)null),
            _ => (HttpStatusCode.Conflict, "stale"),
        };
        resp.StatusCode.Should().Be(status, $"{vaka}: {await resp.Content.ReadAsStringAsync()}");
        if (title is not null) (await TitleAsync(resp)).Should().Be(title, vaka);

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        if (vaka == "all")
        {
            (await kit.OrderAsync(free.Id)).ShipmentId.Should().NotBeNull("seçim orderIds'tir");
            (await kit.OrderAsync(other.Id)).ShipmentId.Should().BeNull("bilinmeyen \"all\" yok sayılır, seçilmeyen aday bağlanmaz");
            after.Orders.Select(o => o.OrderId).Should().Equal(free.Id);
            return;
        }

        (after.State, after.Reason, after.Decision, after.Version, after.LastRequestId).Should().Be(
            (before.State, before.Reason, before.Decision, before.Version, before.LastRequestId), $"{vaka}: yazım yok");
        after.Orders.Select(o => (o.OrderId, o.Excluded, o.PriceAtApproval)).Should().BeEquivalentTo(
            before.Orders.Select(o => (o.OrderId, o.Excluded, o.PriceAtApproval)), vaka);
        (await RunnerSeed.EventsAsync(kit, stepId)).Should().BeEmpty(vaka);
        foreach (var order in new[] { free, other }) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull(vaka);
    }

    /// <summary>
    /// Seçimli yazım (Karar 23; §4.6.2 "Yazım"): kendi satırının seçilenleri adımın satırlarına decide anındaki fiyatla yazılır, var
    /// olan donmuş satırınki de (r1 onaydan sonra 90'a indi: satırın onay fiyatı 90); yeni satırın <c>RecordId</c>'si onayda seçilen
    /// kayıtlardan siparişi içeren en yenisi (r3 eski ve yeni kayıtta: yenisi), seçimde olmayan siparişte (x) boş. Aday olup seçilmeyen
    /// donmuş satır (r2) <c>Excluded</c>, silinmez, bağlanmaz. Seçilenler yeni dosyaya bağlanır, satırlar bağı taşır; adım
    /// <c>Bound</c>, karar <c>normal</c>; olayın <c>orders</c>'ı seçilenler (decide fiyatıyla).
    /// </summary>
    [Fact]
    public async Task Secimli_karar_satirlara_decide_fiyatiyla_yazar_RecordId_kurali_secilmeyen_aday_Excluded_donmus_satir_silinmez()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var r1 = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var r2 = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var r3 = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var x = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var older = await RunnerSeed.RequestAsync(kit, customer, session, [r3], fee: 80m, DateTimeOffset.UtcNow.AddHours(-8));
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [r1, r2, r3], fee: 80m, DateTimeOffset.UtcNow.AddHours(-5));
        var payment = await RunnerSeed.PaymentAsync(kit, 380m);
        await ConfirmedAsync(kit, payment, older, record);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(r1.Id, 100m, record), new(r2.Id, 100m, record)],
            s => RunnerSeed.Ask(s, PaymentShipmentStepReason.OrdersChanged));
        await RunnerSeed.SetPriceAsync(kit, r1.Id, 90m);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        r1 = await kit.OrderAsync(r1.Id);
        var requestId = Guid.NewGuid();

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, requestId, orders: [r1, r3, x])));

        var file = (await kit.OrderAsync(r1.Id)).ShipmentId;
        file.Should().NotBeNull("seçilenler bağlandı");
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        var rows = after.Orders.ToDictionary(o => o.OrderId);
        rows.Keys.Should().BeEquivalentTo(new[] { r1.Id, r2.Id, r3.Id, x.Id }, "donmuş satır silinmez");
        (rows[r1.Id].PriceAtApproval, rows[r1.Id].RecordId, rows[r1.Id].Excluded, rows[r1.Id].BoundShipmentId).Should().Be(
            (90m, (Guid?)record, false, file), "var olan donmuş satırın onay fiyatı decide anındaki fiyat");
        (rows[r3.Id].PriceAtApproval, rows[r3.Id].RecordId, rows[r3.Id].Excluded, rows[r3.Id].BoundShipmentId).Should().Be(
            (100m, (Guid?)record, false, file), "seçimdeki kayıtlardan siparişi içeren en yenisi");
        (rows[x.Id].PriceAtApproval, rows[x.Id].RecordId, rows[x.Id].Excluded, rows[x.Id].BoundShipmentId).Should().Be(
            (100m, (Guid?)null, false, file), "hiçbir seçili kayıtta değil: RecordId boş");
        (rows[r2.Id].PriceAtApproval, rows[r2.Id].Excluded, rows[r2.Id].BoundShipmentId).Should().Be((100m, true, (Guid?)null),
            "aday olup seçilmeyen donmuş satır Excluded");
        (await kit.OrderAsync(r2.Id)).ShipmentId.Should().BeNull();
        foreach (var order in new[] { r3, x }) (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file);
        foreach (var row in new[] { rows[r1.Id], rows[r3.Id], rows[x.Id] })
            row.BoundSetAt.Should().Be((await kit.OrderAsync(row.OrderId)).ShipmentSetAt, "satır siparişin bağını taşır");

        (after.State, after.Reason, after.Decision, after.LastRequestId, after.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal,
                (Guid?)requestId, step.Version + 1));
        (result.State, result.Reason, result.Stored, result.Shipped, result.ShipmentId, result.Decision).Should().Be(
            ("bound", (string?)null, false, false, file, "normal"));
        var details = DetailsOf((await DecidedAsync(kit, stepId)).Should().ContainSingle().Subject);
        OrdersOf(details).Should().BeEquivalentTo(new[] { (r1.Id, 90m, true), (r3.Id, 100m, true), (x.Id, 100m, true) });
    }

    /// <summary>
    /// Boş seçim (Karar 13; §4.6.2 "boş seçim hiçbir şey bağlamaz, <c>normal</c> adımı kapatır"): <c>normal</c> + <c>orderIds: []</c>
    /// adımı <c>Bound</c> yapar (<c>Closed</c> geri almanın sonudur), hiçbir şey bağlanmaz, dosya açılmaz; aday olan donmuş satır
    /// <c>Excluded</c>. Olay seçimsiz kart kararıdır: <c>orders</c> ve <c>effects</c> boş.
    /// </summary>
    [Fact]
    public async Task Bos_secimde_normal_adimi_Bound_yapar_hicbir_sey_baglamaz()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var frozen = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var loose = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var stepId = await CardAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, PaymentShipmentStepReason.OrdersChanged,
            [new(frozen.Id, 100m)]);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, tokens: [])));

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason, after.Decision, after.Version).Should().Be((PaymentShipmentStepState.Bound,
            (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal, step.Version + 1));
        after.Orders.Should().ContainSingle().Which.Excluded.Should().BeTrue("aday olup seçilmeyen donmuş satır");
        foreach (var order in new[] { frozen, loose }) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull();
        (await kit.ShipmentsOfAsync(customer)).Should().BeEmpty("dosya açılmaz");
        (result.State, result.ShipmentId, result.ShipmentVersion, result.Stored).Should().Be(("bound", (Guid?)null, (int?)null, false));
        var details = DetailsOf((await DecidedAsync(kit, stepId)).Should().ContainSingle().Subject);
        OrdersOf(details).Should().BeEmpty();
        details.GetProperty("effects").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// Satır başına kilit (§4.6.2 "Satır başına kilit"; Karar 23): IG kartında seçilen TT siparişi (TT satırının bu ödemeye açık adımı
    /// yok) o satırın bu ödemeye ait yeni adımına donmuş satır olarak saklanan kararla yazılır: <c>Waiting</c>, neden boş, sıradaki deneme
    /// kararın anı (vadesi gelmiş: 5 dakikalık iş de alır), satırın onay fiyatı decide anındaki fiyat, <c>RecordId</c> boş; sipariş bu
    /// işlemde bağlanmaz (TT'nin kilidi alınmaz), yeni adım commit sonrası tetiğe girer. IG siparişi IG dosyasına bağlanır, karar
    /// (<c>hold</c>) ona uygulanır. Olayın <c>orders</c>'ı kartın bütün seçimidir. Koşucu TT adımını kendi kilidiyle bağlar ve saklı
    /// kararı uygular.
    /// </summary>
    [Fact]
    public async Task Baska_satirin_secilen_siparisi_o_satirin_yeni_adimina_saklanan_kararla_yazilir()
    {
        var kit = await BankKitAsync();
        var group = $"g-{Guid.NewGuid():N}";
        var ig = await CustomerAsync(kit, group: group);
        var tt = await CustomerAsync(kit, "tiktok", group);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var igOrder = await RunnerSeed.OrderAsync(kit, session, ig, 100m);
        var ttOrder = await RunnerSeed.OrderAsync(kit, session, tt, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 360m);
        var stepId = await CardAsync(kit, payment, ig);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);

        var started = DateTimeOffset.UtcNow;
        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", step.Version, orders: [igOrder, ttOrder])));
        var ended = DateTimeOffset.UtcNow;

        var igFile = (await kit.OrderAsync(igOrder.Id)).ShipmentId;
        igFile.Should().NotBeNull();
        (await kit.ShipmentAsync(igFile!.Value)).Status.Should().Be(ShipmentStatus.Held, "karar seçimin bağlandığı dosyaya");
        (await RunnerSeed.LoadStepAsync(kit, stepId)).Orders.Select(o => o.OrderId).Should().Equal(igOrder.Id);
        (result.State, result.Decision, result.ShipmentId).Should().Be(("bound", "hold", igFile));

        var sibling = await kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .SingleAsync(s => s.PaymentId == payment && s.CustomerKey == tt));
        (sibling.State, sibling.Reason, sibling.Decision, sibling.Attempts).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold, 0));
        sibling.NextAttemptAt.Should().NotBeNull().And.BeOnOrAfter(started).And.BeOnOrBefore(ended);
        sibling.Orders.Select(o => (o.OrderId, o.PriceAtApproval, o.RecordId, o.BoundShipmentId)).Should().Equal(
            (ttOrder.Id, 100m, (Guid?)null, (Guid?)null));
        (await kit.OrderAsync(ttOrder.Id)).ShipmentId.Should().BeNull("başka satırın kilidi bu işlemde alınmaz");
        StepRuns([sibling.Id]).Should().ContainSingle("yeni adım commit sonrası tetiğe girer");
        OrdersOf(DetailsOf((await DecidedAsync(kit, stepId)).Single())).Select(o => o.Id)
            .Should().BeEquivalentTo(new[] { igOrder.Id, ttOrder.Id });

        (await RunAsync(sibling.Id)).Should().Be(StepRunOutcome.Bound, "koşucu TT satırının kilidiyle bağlar");
        var ttFile = (await kit.OrderAsync(ttOrder.Id)).ShipmentId;
        ttFile.Should().NotBeNull();
        (await kit.ShipmentAsync(ttFile!.Value)).Status.Should().Be(ShipmentStatus.Held, "saklı karar uygulandı");
    }

    /// <summary>
    /// Canlı yayın (§4.6.2 "Canlı yayın", Karar 10, 23): seçilen bir sipariş devredilmemiş yayındaysa hiçbir şey bağlanmaz (devredilmiş
    /// seçilen de): karar ve seçim adımda saklanır, adım <c>Waiting</c>/<c>SessionLive</c>, sıradaki deneme <c>LiveDelay</c> sonra,
    /// deneme sayısı 0, commit sonrası tetik. Canlı siparişte sürüm istenmez (bayat sürüm 409 değildir). Olay <c>stored</c>,
    /// <c>effects</c> boş (dosya değişmedi), <c>recipient-pays</c>'te kişinin önceki bayrağı.
    /// </summary>
    [Fact]
    public async Task Canli_siparis_secilince_karar_ve_secim_saklanir_SessionLive_surum_istenmez()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var r = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var l = await RunnerSeed.OrderAsync(kit, live, customer, 120m);
        var stepId = await CardAsync(kit, await RunnerSeed.PaymentAsync(kit, 300m), customer);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);

        var started = DateTimeOffset.UtcNow;
        var result = await OkAsync(await DecideAsync(kit, stepId,
            Body("recipient-pays", step.Version, tokens: [(l.Id, l.SyncVersion + 7), (r.Id, r.SyncVersion)])));
        var ended = DateTimeOffset.UtcNow;

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason, after.Decision, after.Attempts, after.Version).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.SessionLive,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, 0, step.Version + 1));
        after.NextAttemptAt.Should().NotBeNull().And.BeOnOrAfter(started + PaymentShipmentStepRunner.LiveDelay)
            .And.BeOnOrBefore(ended + PaymentShipmentStepRunner.LiveDelay);
        after.Orders.Select(o => (o.OrderId, o.PriceAtApproval, o.BoundShipmentId)).Should().BeEquivalentTo(new[]
        {
            (l.Id, 120m, (Guid?)null), (r.Id, 100m, (Guid?)null),
        }, "seçim saklandı");
        foreach (var order in new[] { l, r }) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("hiçbir şey bağlanmaz");
        (result.State, result.Reason, result.Stored, result.Decision, result.ShipmentId).Should().Be(
            ("waiting", "sessionlive", true, "recipient-pays", (Guid?)null));
        StepRuns([stepId]).Should().ContainSingle();
        var details = DetailsOf((await DecidedAsync(kit, stepId)).Single());
        (details.GetProperty("stored").GetBoolean(), details.GetProperty("effects").GetArrayLength(),
            details.GetProperty("recipientPaysFlagBefore").GetBoolean()).Should().Be((true, 0, false));
    }

    /// <summary>
    /// Dosya kargolanmışsa (§4.6.2; Ç13) <c>decide</c> karar yazmaz: dosya ve durumu aynı, adım <c>Bound</c>, yanıt 200
    /// <c>shipped: true</c> ve uygulanan karar boş; adımın kararı yazılmaz (koşucunun kapanmış dosya kuralıyla hizalı, kontrolcü notu v:
    /// uygulanmamış karar uygulanmış okunmasın), <c>LastRequestId</c> ve jeton yazılır. Olay <c>shipped</c>, <c>effects</c> boş,
    /// <c>recipientPaysFlagBefore</c> yok (masaüstü bayrağı kurmaz).
    /// </summary>
    [Theory]
    [InlineData(PaymentShipmentStepReason.OrdersChanged, "recipient-pays")]
    [InlineData(PaymentShipmentStepReason.Threshold, "ship-now")]
    public async Task Kargolanmis_dosyada_karar_yazmaz_Bound_200_shipped(PaymentShipmentStepReason reason, string decision)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (stepId, file, _) = await BoundAskingAsync(kit, customer, reason, ShipmentStatus.Shipped);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var shipped = await kit.ShipmentAsync(file);
        var requestId = Guid.NewGuid();

        var result = await OkAsync(await DecideAsync(kit, stepId,
            Body(decision, step.Version, requestId, shipmentVersion: shipped.Version)));

        (result.State, result.Stored, result.Shipped, result.ShipmentId, result.ShipmentVersion, result.Decision).Should().Be(
            ("bound", false, true, (Guid?)file, (int?)shipped.Version, (string?)null));
        result.ShippedPool.Should().BeNull("bu istek dosyayı kargoya vermedi");
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason, after.Decision, after.LastRequestId, after.Version).Should().Be((PaymentShipmentStepState.Bound,
            (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null, (Guid?)requestId, step.Version + 1));
        var now = await kit.ShipmentAsync(file);
        (now.Status, now.Version, now.CommandedAt).Should().Be((ShipmentStatus.Shipped, shipped.Version, shipped.CommandedAt));
        var details = DetailsOf((await DecidedAsync(kit, stepId)).Single());
        (details.GetProperty("shipped").GetBoolean(), details.GetProperty("effects").GetArrayLength()).Should().Be((true, 0));
        details.TryGetProperty("recipientPaysFlagBefore", out _).Should().BeFalse("karar uygulanmadı: masaüstü bayrağı kurmaz");
    }

    /// <summary><c>Held</c> dosya <c>normal</c> kararında <c>Held</c> kalır (§4.6.6-5): seçimsiz bağlı adımda (onaydan sonraki iptalin
    /// sorusu) <c>normal</c> çekirdeği çağırmaz; adım <c>Bound</c>, karar <c>normal</c>, havuz eşiğin altında: eşik sorulmaz.</summary>
    [Fact]
    public async Task Normal_kararda_Held_dosya_Held_kalir()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (stepId, file, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.OrdersChanged, ShipmentStatus.Held);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var held = await kit.ShipmentAsync(file);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, shipmentVersion: held.Version)));

        var now = await kit.ShipmentAsync(file);
        (now.Status, now.HeldAt, now.CommandedAt).Should().Be((ShipmentStatus.Held, held.HeldAt, held.CommandedAt));
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Decision).Should().Be((PaymentShipmentStepState.Bound,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal));
        (result.State, result.ShipmentId, result.Decision).Should().Be(("bound", (Guid?)file, "normal"));
        DetailsOf((await DecidedAsync(kit, stepId)).Single()).GetProperty("effects").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// Eşik havuz başınadır (§4.6.2): <c>Threshold</c> kararı aynı işlemde müşteri satırının öbür <c>Threshold</c> adımlarını
    /// <c>Bound</c> yapar (jeton + 1); karar (<c>hold</c>) U12 ile satırın açık dosyalarının hepsine uyar. Başka müşterinin eşik adımı
    /// değişmez.
    /// </summary>
    [Fact]
    public async Task Esik_karari_satirin_obur_esik_adimlarini_Bound_yapar()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (decided, fileA, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.Threshold, price: 600m);
        var (sibling, fileB, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.Threshold, price: 500m);
        var (stranger, _, _) = await BoundAskingAsync(kit, await CustomerAsync(kit), PaymentShipmentStepReason.Threshold, price: 1200m);
        var step = await RunnerSeed.LoadStepAsync(kit, decided);
        var siblingBefore = await RunnerSeed.LoadStepAsync(kit, sibling);
        var strangerBefore = await RunnerSeed.LoadStepAsync(kit, stranger);

        var result = await OkAsync(await DecideAsync(kit, decided,
            Body("hold", step.Version, shipmentVersion: (await kit.ShipmentAsync(fileA)).Version)));

        result.State.Should().Be("bound");
        var closed = await RunnerSeed.LoadStepAsync(kit, sibling);
        (closed.State, closed.Reason, closed.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, siblingBefore.Version + 1), "aynı satırın eşik sorusu");
        var untouched = await RunnerSeed.LoadStepAsync(kit, stranger);
        (untouched.State, untouched.Reason, untouched.Version).Should().Be(
            (strangerBefore.State, strangerBefore.Reason, strangerBefore.Version), "başka müşterinin havuzu");
        foreach (var file in new[] { fileA, fileB }) (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Held);
    }

    /// <summary>Eşik (§4.6.2 "Eşik", §4.6.1-6): seçimli <c>normal</c> kararla bağlanan adımda havuz eşiğe ulaştıysa (açık türetilmiş
    /// 900'lük dosyaya 200 bağlandı: 1100 ≥ 1000) adım <c>BoundNeedsDecision(Threshold)</c>.</summary>
    [Fact]
    public async Task Secimli_kararla_havuz_esige_ulasinca_Threshold()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var file = await RunnerSeed.FileWithOrdersAsync(kit, session, customer, 900m);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 200m);
        var stepId = await CardAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, orders: [order])));

        (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file, "en yeni türetilmiş açık dosya");
        (result.State, result.Reason, result.Pool, result.ShipmentId).Should().Be(
            ("boundneedsdecision", "threshold", (decimal?)1100m, (Guid?)file));
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason).Should().Be((PaymentShipmentStepState.BoundNeedsDecision,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold));
    }

    /// <summary>
    /// Eşik yeni bağ olmasa da sorulur (kontrolcü notu iii; §4.6.1-6): koşucunun iptal sorusu (Karar 21 b) eşiğin yerine geçer, eşik
    /// sorusu onun ardında kalır. Seçimsiz <c>BoundNeedsDecision(OrdersChanged)</c> adımın kümesi kendi bağıyla bağlı: <c>normal</c>
    /// bağlama yapmaz, ama müşteri satırının havuzu eşikteyse (iki 600'lük sipariş: 1200 ≥ 1000) adım
    /// <c>BoundNeedsDecision(Threshold)</c> olur; eşiği yalnız yeni bağdan sonra soran kural ücretsiz kargo sorusunu sessizce kaybederdi.
    /// Dosya ve bağlar değişmez (<c>normal</c> çekirdeği çağırmaz), olayın <c>effects</c>'i boş.
    /// </summary>
    [Fact]
    public async Task Secimsiz_BoundNeedsDecision_OrdersChanged_normal_kararinda_yeni_bag_olmasa_da_esik_sorulur()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (stepId, file, orders) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.OrdersChanged, count: 2,
            price: 600m);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var before = await kit.ShipmentAsync(file);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, shipmentVersion: before.Version)));

        (result.State, result.Reason, result.Pool, result.ShipmentId, result.Decision).Should().Be(
            ("boundneedsdecision", "threshold", (decimal?)1200m, (Guid?)file, "normal"));
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason, after.Decision, after.Version).Should().Be((PaymentShipmentStepState.BoundNeedsDecision,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal, step.Version + 1));
        var fileAfter = await kit.ShipmentAsync(file);
        (fileAfter.Status, fileAfter.Version, fileAfter.CommandedAt).Should().Be(
            (ShipmentStatus.Pending, before.Version, before.CommandedAt), "normal çekirdeği çağırmaz");
        foreach (var order in orders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file, "bağ değişmedi");
        after.Orders.Should().OnlyContain(o => o.BoundShipmentId == file, "yeni bağ yok");
        DetailsOf((await DecidedAsync(kit, stepId)).Single()).GetProperty("effects").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// <c>decide</c> kalanı yeniden okur (Karar 20; §4.6.1-3): 5×100 + 80'e 500 ⇒ <c>NeedsDecision(Shortage)</c>; sonra bir sipariş
    /// iptal edildi (küme kurala uyarak küçüldü, etkin 480): kalan −20. Ekrandaki eski karar uygulanmaz: adım izleyicinin kuralıyla
    /// kalkar (bağsız: <c>Waiting</c>, jeton + 1, <c>ShipmentStepChanged</c> <c>shortage-settled</c>), yazım commit edilir, commit
    /// sonrası tetik, yanıt 409 <c>stale</c>; <c>LastRequestId</c> ve <c>ShipmentDecided</c> yazılmaz, hiçbir şey bağlanmaz.
    /// </summary>
    [Fact]
    public async Task Shortage_kalani_sifirsa_karari_uygulamaz_kaldirir_409_stale_LastRequestId_yok()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (orders, record) = await RequestAsync(kit, session, customer);
        var step = (await ConfirmAsync(kit, customer, 500m, record)).Should().ContainSingle().Subject;
        step.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 500 < 580");
        await RunnerSeed.CancelAsync(kit, orders[0].Id, DateTimeOffset.UtcNow.AddMinutes(-5), stamped: true);
        (await RunnerSeed.RemainingAsync(_factory, kit, customer, record)).Should().Be(-20m, "ön koşul: küme küçüldü");

        var resp = await DecideAsync(kit, step.Id, Body("recipient-pays", step.Version));

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("stale");
        var after = await RunnerSeed.LoadStepAsync(kit, step.Id);
        (after.State, after.Reason, after.Decision, after.LastRequestId, after.Version).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null, (Guid?)null, step.Version + 1));
        var events = await RunnerSeed.EventsAsync(kit, step.Id);
        events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentStepChanged)
            .Which.DetailsJson.Should().Contain(ShortageTracker.SettledCause);
        events.Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecided);
        StepRuns([step.Id]).Should().ContainSingle("kalkan bağsız adım koşucuya verilir");
        foreach (var order in orders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("karar uygulanmadı");
    }

    /// <summary>
    /// Fark (§4.6.2 "Fark", Karar 21 a): kart kararının olayı ödemeyi, seçilen kümenin borcunu (ürün toplamı + <c>FeeToRequest</c>,
    /// bugünkü ayar) ve ham farkı yazar; Onaylananlar'ın okuduğu <c>shownDifference</c> ödeme düzeyindedir (ödeme − bu ödemenin
    /// tahsisleri − canlı adımların en yeni kart kararlarının tahsis kayıtlarında olmayan seçimlerinin borcu, kart başına). 280, kartta
    /// 2×100 + 80 ⇒ fark 0; 3×100 + 80 ⇒ −100 (eksik 100). Bakiye satırı yazılmaz (§4.3). Eşik kararının olayı <c>shownDifference</c>
    /// yazmaz (seçimsiz karar farkı doğurmaz). IG ve TT kartı ayrı kararlanınca ikincinin <c>shownDifference</c>'ı iki kartın seçimini
    /// sayar (280 − 180 − 180), birincininki yalnız kendisini.
    /// </summary>
    [Theory]
    [InlineData(140, 1, 60, false)]
    [InlineData(280, 2, 100, false)]
    [InlineData(140, 1, 60, true)]
    [InlineData(280, 2, 100, true)]
    public async Task KartKarari_SaklamaSonrasiIadeMatrahiDegismez(int received, int count, int expected, bool legacy)
    {
        var kit = await BankKitAsync();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        for (var i = 0; i < count; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, 100m));
        var stepId = await CardAsync(kit, await RunnerSeed.PaymentAsync(kit, received), customer);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, orders: orders)));

        async Task VerifyAsync()
        {
            var ids = orders.Select(o => o.Id).ToArray();
            var paid = await kit.ReadDbAsync(async db =>
            {
                var bound = await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id)).ToListAsync();
                return await new ReturnPaymentEvidence(db, new CustomerIdResolver(db))
                    .ReadAsync(kit.LicenseId, bound, default);
            });
            paid.Should().HaveCount(count);
            paid.Values.Should().OnlyContain(p => p.EligibleAmount == expected);
        }

        await kit.WithDbAsync(async db =>
        {
            var current = await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId);
            current.ReturnCardJson.Should().NotBeNull();
            if (legacy) current.ReturnCardJson = null;
            (await db.BankDecisionEvents.SingleAsync(e => e.StepId == stepId && e.Action == BankDecisionActions.ShipmentDecided))
                .CreatedAt = DateTimeOffset.UtcNow.AddYears(-3);
        });
        await VerifyAsync();
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BankDataRetentionJob>().RunAsync();
        (await DecidedAsync(kit, stepId)).Should().BeEmpty();
        await VerifyAsync();
    }

    [Fact]
    public async Task Fark_olayi_odeme_borc_fark_bakiyeye_yazilmaz()
    {
        var kit = await BankKitAsync();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);

        async Task<JsonElement> CardDecisionAsync(int selected)
        {
            var customer = await CustomerAsync(kit);
            var orders = new List<Order>();
            for (var i = 0; i < 3; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, 100m));
            var stepId = await CardAsync(kit, await RunnerSeed.PaymentAsync(kit, 280m), customer);
            var step = await RunnerSeed.LoadStepAsync(kit, stepId);
            await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, orders: orders.Take(selected))));
            var ids = orders.Take(selected).Select(o => o.Id).ToArray();
            var paid = await kit.ReadDbAsync(async db =>
            {
                var bound = await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id)).ToListAsync();
                var evidence = new ReturnPaymentEvidence(db, new CustomerIdResolver(db));
                return await evidence.ReadAsync(kit.LicenseId, bound, default);
            });
            paid.Should().HaveCount(selected);
            paid.Values.Should().OnlyContain(p => p.EligibleAmount == (selected == 2 ? 100m : 0m));
            return DetailsOf((await DecidedAsync(kit, stepId)).Single());
        }

        var exact = await CardDecisionAsync(2);
        Amounts(exact).Should().Be((280m, (decimal?)280m, (decimal?)80m, (decimal?)null, (decimal?)0m, (decimal?)0m),
            "2×100 + 80 = 280");
        var shortBy = await CardDecisionAsync(3);
        Amounts(shortBy).Should().Be((280m, (decimal?)380m, (decimal?)80m, (decimal?)100m, (decimal?)-100m, (decimal?)-100m),
            "3×100 + 80 = 380");
        (await kit.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking().CountAsync(t => t.LicenseId == kit.LicenseId)))
            .Should().Be(0, "fark bakiyeye yazılmaz");

        var (threshold, file, _) = await BoundAskingAsync(kit, await CustomerAsync(kit), PaymentShipmentStepReason.Threshold);
        var thresholdStep = await RunnerSeed.LoadStepAsync(kit, threshold);
        await OkAsync(await DecideAsync(kit, threshold,
            Body("ship-now", thresholdStep.Version, shipmentVersion: (await kit.ShipmentAsync(file)).Version)));
        var thresholdDetails = DetailsOf((await DecidedAsync(kit, threshold)).Single());
        thresholdDetails.TryGetProperty("shownDifference", out _).Should().BeFalse("eşik kararı fark doğurmaz");
        thresholdDetails.GetProperty("difference").ValueKind.Should().Be(JsonValueKind.Null);

        var group = $"g-{Guid.NewGuid():N}";
        var ig = await CustomerAsync(kit, group: group);
        var tt = await CustomerAsync(kit, "tiktok", group);
        var igOrder = await RunnerSeed.OrderAsync(kit, session, ig, 100m);
        var ttOrder = await RunnerSeed.OrderAsync(kit, session, tt, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 280m);
        var igCard = await CardAsync(kit, payment, ig);
        var ttCard = await CardAsync(kit, payment, tt);
        await OkAsync(await DecideAsync(kit, igCard, Body("normal", 0, orders: [igOrder])));
        await OkAsync(await DecideAsync(kit, ttCard, Body("normal", 0, orders: [ttOrder])));
        DetailsOf((await DecidedAsync(kit, igCard)).Single()).GetProperty("shownDifference").GetDecimal().Should().Be(100m,
            "ilk kart yalnız kendi seçimini sayar: 280 − 180");
        DetailsOf((await DecidedAsync(kit, ttCard)).Single()).GetProperty("shownDifference").GetDecimal().Should().Be(-80m,
            "ikinci kart iki kartın seçimini sayar: 280 − 180 − 180");
    }

    /// <summary>Seçimsiz <c>BoundNeedsDecision(OrdersChanged)</c> (onaydan sonraki iptalin sorusu; §4.6.2): karar yalnız dosyaya
    /// uygulanır (bağlı siparişi çözmek ya da yenisini eklemek seçimin işi değildir); <c>shipmentVersion</c> dosyanınki; adım
    /// <c>Bound</c>, karar <c>hold</c>; olayın <c>effects</c>'i dosyanın önce/sonra hâli.</summary>
    [Fact]
    public async Task Secimsiz_BoundNeedsDecision_OrdersChanged_karari_dosyaya_uygular()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (stepId, file, orders) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.OrdersChanged, count: 2);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var before = await kit.ShipmentAsync(file);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", step.Version, shipmentVersion: before.Version)));

        var after = await kit.ShipmentAsync(file);
        after.Status.Should().Be(ShipmentStatus.Held);
        foreach (var order in orders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file, "bağ değişmedi");
        var decided = await RunnerSeed.LoadStepAsync(kit, stepId);
        (decided.State, decided.Decision).Should().Be((PaymentShipmentStepState.Bound,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold));
        (result.ShipmentId, result.ShipmentVersion).Should().Be(((Guid?)file, (int?)after.Version));
        var effect = EffectsOf(DetailsOf((await DecidedAsync(kit, stepId)).Single())).Should().ContainSingle().Subject;
        effect.Should().Be(new Effect(file, "pending", null, before.CommandedAt, "held", after.HeldAt, after.CommandedAt));
        OrdersOf(DetailsOf((await DecidedAsync(kit, stepId)).Single())).Select(o => o.Id)
            .Should().BeEquivalentTo(orders.Select(o => o.Id));
    }

    /// <summary>
    /// Seçimsiz kararın üç kümesi (Karar 23): (bagli) 380'lik istek 200 + 100 ⇒ iki <c>Shortage</c> adımı; ilkine <c>normal</c> kümeyi
    /// bağlar; ikincisinin kümesi ilk adımın bağıyla bağlı: bağlama yok, karar o dosyaya (<c>hold</c> ⇒ <c>Held</c>),
    /// <c>shipmentVersion</c> zorunlu: eksik ya da eskiyse 409 <c>stale</c>, yazım yok. (kismen) A ilk ödemenin adımıyla bağlı, ikinci
    /// ödemenin A + B <c>Shortage</c> adımı: B bağlanır (en yeni türetilmiş açık dosya: A'nınki), karar A'nın dosyasına. (bos)
    /// <c>RecipientPays</c> kümesinin hepsi "Elle gir"le bağlanmış: bağlanabilir ve adımca bağlı sipariş yok ⇒ karar uygulanmaz, adım
    /// <c>NeedsDecision(NothingToBind)</c>, kararı düşer, yazım commit edilir, 409 <c>stale</c>, <c>LastRequestId</c> ve olay yok.
    /// </summary>
    [Theory]
    [InlineData("bagli")]
    [InlineData("kismen")]
    [InlineData("bos")]
    public async Task Secimsiz_kararda_kume_bagli_kismen_bagli_ya_da_bos(string vaka)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        switch (vaka)
        {
            case "bagli":
            {
                var (orders, record) = await RequestAsync(kit, session, customer, count: 3);
                var first = (await ConfirmAsync(kit, customer, 200m, record)).Single();
                var second = (await ConfirmAsync(kit, customer, 100m, record)).Single();
                (first.Reason, second.Reason).Should().Be(
                    ((PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
                    "ön koşul: 380'in 300'ü ödendi");
                await OkAsync(await DecideAsync(kit, first.Id, Body("normal", first.Version)));
                var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
                var bound = await kit.ShipmentAsync(file);

                foreach (int? version in new int?[] { null, bound.Version - 1 })
                {
                    var stale = await DecideAsync(kit, second.Id, Body("hold", second.Version, shipmentVersion: version));
                    stale.StatusCode.Should().Be(HttpStatusCode.Conflict, $"shipmentVersion {version?.ToString() ?? "eksik"}");
                    (await TitleAsync(stale)).Should().Be("stale");
                    (await RunnerSeed.LoadStepAsync(kit, second.Id)).Version.Should().Be(second.Version, "yazım yok");
                }

                var result = await OkAsync(await DecideAsync(kit, second.Id, Body("hold", second.Version, shipmentVersion: bound.Version)));
                (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Held, "karar kümenin bağlı olduğu dosyaya");
                var decided = await RunnerSeed.LoadStepAsync(kit, second.Id);
                (decided.State, decided.Decision).Should().Be((PaymentShipmentStepState.Bound,
                    (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold));
                decided.Orders.Should().OnlyContain(o => o.BoundShipmentId == null, "bağlama yok: bağ ilk adımın");
                result.ShipmentId.Should().Be(file);
                break;
            }
            case "kismen":
            {
                var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
                var b = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
                var record = await RunnerSeed.RequestAsync(kit, customer, session, [a, b], fee: 80m, DateTimeOffset.UtcNow.AddHours(-5));
                var firstPayment = await RunnerSeed.PaymentAsync(kit, 100m);
                await RunnerSeed.AllocateAsync(kit, firstPayment, record, 100m, DateTimeOffset.UtcNow.AddHours(-4));
                await RunnerSeed.BoundStepAsync(kit, firstPayment, customer, record, [a], DateTimeOffset.UtcNow.AddHours(-4));
                var fileA = (await kit.OrderAsync(a.Id)).ShipmentId!.Value;
                var secondPayment = await RunnerSeed.PaymentAsync(kit, 100m);
                await RunnerSeed.AllocateAsync(kit, secondPayment, record, 100m, DateTimeOffset.UtcNow.AddHours(-3));
                var stepId = await RunnerSeed.StepAsync(kit, secondPayment, customer,
                    [new(a.Id, 100m, record), new(b.Id, 100m, record)], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.Shortage));
                var step = await RunnerSeed.LoadStepAsync(kit, stepId);

                var result = await OkAsync(await DecideAsync(kit, stepId,
                    Body("hold", step.Version, shipmentVersion: (await kit.ShipmentAsync(fileA)).Version)));

                (await kit.OrderAsync(b.Id)).ShipmentId.Should().Be(fileA, "bağlanabilir kalan bağlanır");
                (await kit.ShipmentAsync(fileA)).Status.Should().Be(ShipmentStatus.Held, "karar A'nın dosyasına");
                var rows = (await RunnerSeed.LoadStepAsync(kit, stepId)).Orders.ToDictionary(o => o.OrderId);
                (rows[a.Id].BoundShipmentId, rows[b.Id].BoundShipmentId).Should().Be(((Guid?)null, (Guid?)fileA),
                    "A'nın bağı ilk adımın, B'ninki bu adımın");
                result.ShipmentId.Should().Be(fileA);
                break;
            }
            default:
            {
                var orders = new List<Order>();
                var elle = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, DateTimeOffset.UtcNow.AddHours(-1));
                for (var i = 0; i < 2; i++)
                    orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, 100m,
                        o => (o.ShipmentId, o.ShipmentSetAt) = (elle, DateTimeOffset.UtcNow.AddHours(-1))));
                var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
                    orders.Select(o => new RunnerSeed.Row(o.Id, 100m)), s => RunnerSeed.Ask(s, PaymentShipmentStepReason.RecipientPays));
                var step = await RunnerSeed.LoadStepAsync(kit, stepId);

                var resp = await DecideAsync(kit, stepId, Body("recipient-pays", step.Version));

                resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await TitleAsync(resp)).Should().Be("stale");
                var after = await RunnerSeed.LoadStepAsync(kit, stepId);
                (after.State, after.Reason, after.Decision, after.LastRequestId, after.Version).Should().Be(
                    (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind,
                        (PaymentShipmentStepDecision?)null, (Guid?)null, step.Version + 1));
                (await RunnerSeed.EventsAsync(kit, stepId)).Should().BeEmpty();
                (await kit.ShipmentAsync(elle)).Status.Should().Be(ShipmentStatus.Pending, "karar uygulanmadı");
                break;
            }
        }
    }

    /// <summary>
    /// Seçimsiz kararda düşen siparişin bağı geri alınan adımınsa (Karar 14; koşucunun kilit altındaki tamamlayıcısıyla ortak kural,
    /// <see cref="PaymentShipmentStepRunner"/>, "Aynı müşteride önce <c>Reverting</c>"): ilk ödemenin adımı kümeyi bağlamış, onayı geri
    /// alındı (adım <c>Reverting</c>, koşucusu henüz koşmadı); ikinci ödemenin <c>RecipientPays</c> kartı aynı kümeyi taşır. Bağlanabilir
    /// ve canlı adımca bağlı sipariş yok, ama bağ devirle bu karta gelecek: <c>NothingToBind</c> yazılmaz (yazılsaydı kart seçimli olur,
    /// devredilen bağın dosyasına seçimsiz karar verilemezdi), 409 <c>stale</c>, yazım yok (hâl, neden, karar, jeton,
    /// <c>LastRequestId</c> aynı; olay yok; dosya aynı). Geri alınan adım koşunca bağ karta geçer, kartın hâli değişmez; aynı kartın
    /// kararı dosya yolundan verilir: <c>shipmentVersion</c> dosyanınki, karar dosyaya, adım <c>Bound</c>.
    /// </summary>
    [Fact]
    public async Task Secimsiz_kararda_bag_geri_alinan_adiminsa_NothingToBind_yazilmaz_devirden_sonra_dosya_yolu()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new List<Order>();
        for (var i = 0; i < 2; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, 100m));
        var reverting = await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer, Guid.NewGuid(), orders,
            DateTimeOffset.UtcNow.AddHours(-1));
        await kit.WithDbAsync(async db =>
            PaymentShipmentSteps.Revert([await db.PaymentShipmentSteps.SingleAsync(s => s.Id == reverting)], DateTimeOffset.UtcNow));
        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            orders.Select(o => new RunnerSeed.Row(o.Id, 100m)), s => RunnerSeed.Ask(s, PaymentShipmentStepReason.RecipientPays));
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var fileBefore = await kit.ShipmentAsync(file);

        var stale = await DecideAsync(kit, stepId, Body("hold", step.Version, shipmentVersion: fileBefore.Version));

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        (await TitleAsync(stale)).Should().Be("stale");
        var unchanged = await RunnerSeed.LoadStepAsync(kit, stepId);
        (unchanged.State, unchanged.Reason, unchanged.Decision, unchanged.Version, unchanged.LastRequestId).Should().Be(
            (step.State, step.Reason, step.Decision, step.Version, step.LastRequestId), "NothingToBind yazılmadı: yazım yok");
        (await RunnerSeed.EventsAsync(kit, stepId)).Should().BeEmpty();
        var fileNow = await kit.ShipmentAsync(file);
        (fileNow.Status, fileNow.Version).Should().Be((fileBefore.Status, fileBefore.Version), "karar uygulanmadı");

        (await RunAsync(reverting)).Should().Be(StepRunOutcome.Closed, "ön koşul: geri alınan adım kapandı");
        var moved = await RunnerSeed.LoadStepAsync(kit, stepId);
        (moved.State, moved.Reason).Should().Be((step.State, step.Reason), "devir hedefin hâlini değiştirmez (Karar 14)");
        moved.Orders.Should().OnlyContain(o => o.BoundShipmentId == file, "bağ karta devredildi");
        var shipment = await kit.ShipmentAsync(file);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", moved.Version, shipmentVersion: shipment.Version)));

        (result.State, result.Decision, result.ShipmentId).Should().Be(("bound", "hold", (Guid?)file));
        (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Held, "seçimsiz neden dosya yolundan karar verir");
        (await RunnerSeed.LoadStepAsync(kit, stepId)).State.Should().Be(PaymentShipmentStepState.Bound);
    }

    /// <summary>
    /// Seçimsiz kararda dosya yolunun dosyası kapanmış (kargolanmış ya da alıcı ödemeli), kümenin bağlanacak kalanı var (Karar 23:
    /// "bağlanabilir kalan bağlanır"; §4.6.6-6; kontrolcü kararı 7, 10): A ilk ödemenin adımıyla bağlandığı dosya kargolandı ya da
    /// masaüstünde "Alıcı öder" yapıldı, B bağsız; ikinci ödemenin A + B <c>Shortage</c> kartına listenin dosyasının (A'nınki) sürümüyle
    /// <c>hold</c>. Kapanmış dosyaya karar yazılmaz (durumu, sürümü ve komut damgası aynı: masaüstünün "Alıcı öder"i ezilmez); karar bağla
    /// birlikte kalanın dosyasına iner (koşucunun kapanmış dosya kuralı). (baglanabilir) B yeni dosyaya bağlanır (kapanmış dosya bağ
    /// almaz), dosya <c>Held</c>, adım <c>Bound</c>, yanıt <c>shipped</c> değil ve kalanın dosyasını taşır. (canli) B devredilmemiş
    /// yayında: karar saklanır (<c>Waiting</c>/<c>SessionLive</c>), B bağsız; yayın devredilince koşucu B'yi bağlar, saklı kararı B'nin
    /// dosyasına uygular: karar devirden önce de sonra da kalanın dosyasına iner. Erken çıkılsaydı adım <c>Bound</c> olur, koşucu ve iş
    /// <c>Bound</c> adımı işlemez: ödenmiş B hiçbir listede görünmeden bağsız kalırdı.
    /// </summary>
    [Theory]
    [InlineData("baglanabilir", ShipmentStatus.Shipped)]
    [InlineData("canli", ShipmentStatus.Shipped)]
    [InlineData("baglanabilir", ShipmentStatus.RecipientPays)]
    [InlineData("canli", ShipmentStatus.RecipientPays)]
    public async Task Secimsiz_kararda_kargolanmis_dosyada_kalan_baglanir_karar_kalanin_dosyasina(string vaka, ShipmentStatus kapali)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(vaka == "canli" ? Kit.Phase.Live : Kit.Phase.Released);
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var b = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [a, b], fee: 80m, DateTimeOffset.UtcNow.AddHours(-5));
        var firstPayment = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, firstPayment, record, 100m, DateTimeOffset.UtcNow.AddHours(-4));
        await RunnerSeed.BoundStepAsync(kit, firstPayment, customer, record, [a], DateTimeOffset.UtcNow.AddHours(-4));
        var fileA = (await kit.OrderAsync(a.Id)).ShipmentId!.Value;
        await RunnerSeed.SetFileStatusAsync(kit, fileA, kapali);
        var secondPayment = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, secondPayment, record, 100m, DateTimeOffset.UtcNow.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, secondPayment, customer,
            [new(a.Id, 100m, record), new(b.Id, 100m, record)], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.Shortage));
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var shipped = await kit.ShipmentAsync(fileA);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        (listed!.Id, listed.Status).Should().Be((fileA, kapali.ToString().ToLowerInvariant()),
            "ön koşul: listenin dosyası A'nın kapanmış dosyası");
        var requestId = Guid.NewGuid();

        var result = await OkAsync(await DecideAsync(kit, stepId,
            Body("hold", step.Version, requestId, shipmentVersion: listed.Version)));

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.Decision, after.LastRequestId, after.Version).Should().Be(
            ((PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold, (Guid?)requestId, step.Version + 1));
        DetailsOf((await DecidedAsync(kit, stepId)).Single()).GetProperty("shipped").GetBoolean()
            .Should().BeFalse("karar kalanın dosyasına iner");
        if (vaka == "canli")
        {
            (after.State, after.Reason).Should().Be(
                (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)PaymentShipmentStepReason.SessionLive));
            (result.State, result.Reason, result.Stored, result.Shipped, result.Decision).Should().Be(
                ("waiting", "sessionlive", true, false, "hold"));
            (await kit.OrderAsync(b.Id)).ShipmentId.Should().BeNull("canlı kalan devirde bağlanır");
            StepRuns([stepId]).Should().ContainSingle("saklanan karar tetiğe girer");

            await RunnerSeed.ReleaseAsync(kit, session);
            (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, "koşucu devirde kalanı bağlar");
        }
        else
            (after.State, after.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null));

        var bFile = (await kit.OrderAsync(b.Id)).ShipmentId;
        bFile.Should().NotBeNull("bağlanabilir kalan bağlanır (Karar 23)").And.NotBe(fileA, "kapanmış dosya hedef olmaz");
        (await kit.ShipmentAsync(bFile!.Value)).Status.Should().Be(ShipmentStatus.Held, "karar bağla birlikte kalanın dosyasına");
        var rows = (await RunnerSeed.LoadStepAsync(kit, stepId)).Orders.ToDictionary(o => o.OrderId);
        (rows[a.Id].BoundShipmentId, rows[b.Id].BoundShipmentId).Should().Be(((Guid?)null, bFile),
            "A'nın bağı ilk adımın, B'ninki bu adımın");
        if (vaka == "baglanabilir")
            (result.State, result.Stored, result.Shipped, result.ShipmentId, result.Decision).Should().Be(
                ("bound", false, false, bFile, "hold"));
        var fileNow = await kit.ShipmentAsync(fileA);
        (fileNow.Status, fileNow.Version, fileNow.CommandedAt).Should().Be(
            (kapali, shipped.Version, shipped.CommandedAt), "kapanmış dosyaya karar yazılmaz");
    }

    /// <summary>
    /// Seçimsiz kararın dosyası listenin <c>shipment</c>'ıdır (Karar 22: "doluysa seçimsiz nedende <c>decide</c>
    /// <c>shipmentVersion</c> ister"; tek kural <see cref="PaymentShipmentSteps.StepFilesAsync"/>): masaüstü sürümü listeden alır;
    /// liste ile <c>decide</c> ayrı dosya seçseydi kart her denemede 409 <c>stale</c> alır, listede takılı kalırdı. Öbür dosyanın sürümü
    /// ayrıştırılır (eşit sürüm ayrı seçimi gizlerdi). (elle-gir) ikinci ödemenin A + B <c>RecipientPays</c> kartı: A ilk ödemenin
    /// adımıyla kargolanmış dosyada, B "Elle gir"le daha yeni açık dosyada; liste kümenin bugünkü dosyalarından açık olanı (B'ninki)
    /// gösterir, karar ona uygulanır. (kendi-bagi-kargolanmis) onaydan sonraki iptalin bağlı <c>OrdersChanged</c> kartı: adımın kendi
    /// bağı kargolanmış dosyada, kümenin öbür siparişi başka canlı adımın bağıyla daha yeni açık dosyada; liste adımın kendi dosyasını
    /// gösterir: karar yazılmaz (200 <c>shipped</c>). İkisinde de öbür dosyaya dokunulmaz.
    /// </summary>
    [Theory]
    [InlineData("elle-gir")]
    [InlineData("kendi-bagi-kargolanmis")]
    public async Task Secimsiz_kararin_dosyasi_listenin_shipmenti(string vaka)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var first = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        Guid stepId, listedFile, otherFile;
        if (vaka == "elle-gir")
        {
            await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, Guid.NewGuid(), [first],
                DateTimeOffset.UtcNow.AddHours(-4));
            otherFile = (await kit.OrderAsync(first.Id)).ShipmentId!.Value;
            await RunnerSeed.SetFileStatusAsync(kit, otherFile, ShipmentStatus.Shipped);
            listedFile = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, DateTimeOffset.UtcNow.AddHours(-1));
            await RunnerSeed.BindAsync(kit, second.Id, listedFile, DateTimeOffset.UtcNow.AddHours(-1));
            stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
                [new(first.Id, 100m), new(second.Id, 100m)], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.RecipientPays));
        }
        else
        {
            var boundAt = DateTimeOffset.UtcNow.AddHours(-2);
            listedFile = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Shipped, boundAt);
            await RunnerSeed.BindAsync(kit, first.Id, listedFile, boundAt);
            await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, Guid.NewGuid(), [second],
                DateTimeOffset.UtcNow.AddHours(-1));
            otherFile = (await kit.OrderAsync(second.Id)).ShipmentId!.Value;
            stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
                [new(first.Id, 100m, BoundShipmentId: listedFile, BoundSetAt: boundAt), new(second.Id, 100m)], s =>
                {
                    (s.State, s.Reason, s.NextAttemptAt) =
                        (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged, null);
                });
        }

        await kit.WithDbAsync(async db => (await db.Shipments.SingleAsync(s => s.Id == otherFile)).Version = 5);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var other = await kit.ShipmentAsync(otherFile);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        listed!.Id.Should().Be(listedFile, "ön koşul: listenin dosyası");

        var result = await OkAsync(await DecideAsync(kit, stepId,
            Body(vaka == "elle-gir" ? "recipient-pays" : "hold", step.Version, shipmentVersion: listed.Version)));

        result.ShipmentId.Should().Be(listedFile, "karar listenin dosyasınadır");
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        if (vaka == "elle-gir")
        {
            (after.State, after.Decision, result.Shipped, result.Decision).Should().Be((PaymentShipmentStepState.Bound,
                (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, false, "recipient-pays"));
            (await kit.ShipmentAsync(listedFile)).Status.Should().Be(ShipmentStatus.RecipientPays);
        }
        else
        {
            (after.State, after.Decision, result.Shipped, result.Decision).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)null, true, (string?)null));
            (await kit.ShipmentAsync(listedFile)).Status.Should().Be(ShipmentStatus.Shipped);
        }

        var otherNow = await kit.ShipmentAsync(otherFile);
        (otherNow.Status, otherNow.Version).Should().Be((other.Status, other.Version), "öbür dosyaya dokunulmadı");
    }

    /// <summary>
    /// Seçimli nedende dosya yolu yoktur (Karar 23): <c>NothingToBind</c> adımın donmuş satırı devirle bu adıma geçmiş bağla kargolanmış
    /// dosyada; x seçilir ⇒ x bağlanır (kargolanmış dosya hedef olmaz: yeni dosya), karar x'in dosyasına uygulanır,
    /// <c>shipmentVersion</c> istenmez, yanıt <c>shipped</c> değil. Adımın kendi bağını taşıyan satırın onay fiyatı korunur (kontrolcü
    /// notu vii: ezilseydi geri almada bayat <c>PaidPrice</c> kalırdı); bağı ve kargolanmış dosya aynı kalır.
    /// </summary>
    [Fact]
    public async Task Secimli_nedende_kargolanmis_dosya_erken_cikis_degil_secim_baglanir()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var boundAt = DateTimeOffset.UtcNow.AddHours(-2);
        var shipped = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Shipped, boundAt);
        var frozen = await RunnerSeed.OrderAsync(kit, session, customer, 120m, o => (o.ShipmentId, o.ShipmentSetAt) = (shipped, boundAt));
        var x = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var stepId = await CardAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, PaymentShipmentStepReason.NothingToBind,
            [new(frozen.Id, 100m, BoundShipmentId: shipped, BoundSetAt: boundAt)]);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", step.Version, orders: [x])));

        var file = (await kit.OrderAsync(x.Id)).ShipmentId;
        file.Should().NotBeNull().And.NotBe(shipped, "kargolanmış dosya hedef olmaz");
        (await kit.ShipmentAsync(file!.Value)).Status.Should().Be(ShipmentStatus.Held, "karar seçimin bağlandığı dosyaya");
        (result.Shipped, result.ShipmentId, result.State).Should().Be((false, file, "bound"));
        (await kit.ShipmentAsync(shipped)).Status.Should().Be(ShipmentStatus.Shipped);
        var rows = (await RunnerSeed.LoadStepAsync(kit, stepId)).Orders.ToDictionary(o => o.OrderId);
        (rows[frozen.Id].PriceAtApproval, rows[frozen.Id].BoundShipmentId, rows[frozen.Id].BoundSetAt, rows[frozen.Id].Excluded)
            .Should().Be((100m, (Guid?)shipped, (DateTimeOffset?)boundAt, false), "adımın kendi bağını taşıyan satır olduğu gibi kalır");
        (await kit.OrderAsync(frozen.Id)).ShipmentId.Should().Be(shipped);
    }

    /// <summary>
    /// Soru 7 = 1'in S3d hâli (Karar 18; <c>Waived</c> S5'te): <c>Shortage</c> adımının <c>hold</c>'u da <c>recipient-pays</c>'i de
    /// tahsis ve kapanış yazmaz, kalan açık kalır (80). Olay <c>fee</c> 80 ve <c>shortBy</c> 80'i yazar (borç Görev 10'un birim
    /// kuralıyla). Bekleyen bağın sonucu değiştirmediği (ödemenin tek adımı, fiyatlar değişmedi) <c>Shortage</c> kararı bugünkü gibidir
    /// (kontrolcü kararı 6 inceltmesi d): kalan açık ⇒ donmuş küme bağlanır, karar dosyaya uygulanır.
    /// </summary>
    [Fact]
    public async Task Shortage_karari_kalan_acik_kalir_tahsis_yazmaz()
    {
        var kit = await BankKitAsync();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        foreach (var (decision, status) in new[] { ("hold", ShipmentStatus.Held), ("recipient-pays", ShipmentStatus.RecipientPays) })
        {
            var customer = await CustomerAsync(kit);
            var (orders, record) = await RequestAsync(kit, session, customer);
            var step = (await ConfirmAsync(kit, customer, 500m, record)).Single();
            step.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul");
            var allocations = await AllocationCountAsync(kit);

            var result = await OkAsync(await DecideAsync(kit, step.Id, Body(decision, step.Version)));

            var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId;
            file.Should().NotBeNull($"{decision}: donmuş küme bağlandı");
            foreach (var order in orders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file);
            (await kit.ShipmentAsync(file!.Value)).Status.Should().Be(status, decision);
            (result.State, result.Decision, result.Stored).Should().Be(("bound", decision, false));
            (await AllocationCountAsync(kit)).Should().Be(allocations, $"{decision}: tahsis yazılmaz");
            (await RunnerSeed.RemainingAsync(_factory, kit, customer, record)).Should().Be(80m, $"{decision}: kalan açık kalır");
            var details = DetailsOf((await DecidedAsync(kit, step.Id)).Single());
            (details.GetProperty("fee").GetDecimal(), details.GetProperty("shortBy").GetDecimal(), details.GetProperty("debt").GetDecimal())
                .Should().Be((80m, 80m, 80m), decision);
            (await RunnerSeed.EventsAsync(kit, step.Id)).Single(e => e.Action == BankDecisionActions.ShipmentDecided).ReasonCode
                .Should().Be(nameof(PaymentShipmentStepReason.Shortage));
        }
    }

    /// <summary>
    /// İdempotens (Karar 22; S3a Karar 6'nın sırası): aynı <c>requestId</c> 200 ve ilk yanıtı alır (bayt bayt aynı), ikinci yazım ve
    /// olay yok, jeton bir kez artar; satış senkronu sonradan kapansa da (yeniden oynatma moddan önce) aynı yanıt. Yanıtın
    /// <c>customerKey</c>'i adımın asıl kaydından; olayın <c>DetailsJson</c>'ında müşteri anahtarı yok (Karar 27).
    /// </summary>
    [Fact]
    public async Task Ayni_requestId_200_ilk_yanit_ikinci_yazim_ve_olay_yok()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (stepId, file, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.OrdersChanged);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var body = Body("hold", step.Version, shipmentVersion: (await kit.ShipmentAsync(file)).Version);

        var first = await DecideAsync(kit, stepId, body);
        var firstBody = await first.Content.ReadAsStringAsync();
        first.StatusCode.Should().Be(HttpStatusCode.OK, firstBody);
        var second = await DecideAsync(kit, stepId, body);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        (await second.Content.ReadAsStringAsync()).Should().Be(firstBody, "ilk yanıt");
        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);
        var third = await DecideAsync(kit, stepId, body);
        third.StatusCode.Should().Be(HttpStatusCode.OK, "yeniden oynatma moddan önce");
        (await third.Content.ReadAsStringAsync()).Should().Be(firstBody);

        (await DecidedAsync(kit, stepId)).Should().ContainSingle("ikinci olay yok");
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.Version, after.LastRequestId).Should().Be((step.Version + 1, (Guid?)body["requestId"]));
        JsonSerializer.Deserialize<ShippingDecideResultDto>(firstBody, Web)!.CustomerKey.Should().Be(customer);
        var details = (await DecidedAsync(kit, stepId)).Single().DetailsJson!;
        details.Should().NotContain(customer).And.NotContain(Guid.ParseExact(customer, "N").ToString("D"));
    }

    [Fact]
    public async Task Ship_now_yaniti_U12_ile_kargolanan_iki_dosyanin_toplamini_dondurur()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (stepId, file, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.Threshold, price: 600m);
        var other = await kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 500m, derived: false);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var body = Body("ship-now", step.Version, shipmentVersion: (await kit.ShipmentAsync(file)).Version);

        using var response = await DecideAsync(kit, stepId, body);
        var first = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, first);
        var target = await kit.ShipmentAsync(file);
        var sibling = await kit.ShipmentAsync(other.Id);
        (target.Status, target.CumulativeAmount).Should().Be((ShipmentStatus.Shipped, 600m));
        (sibling.Status, sibling.CumulativeAmount).Should().Be((ShipmentStatus.Shipped, 500m));

        using var json = JsonDocument.Parse(first);
        var result = json.RootElement;
        result.GetProperty("decision").GetString().Should().Be("ship-now");
        result.GetProperty("shipped").GetBoolean().Should().BeFalse("dosya bu istekten önce kargolanmamıştı");
        result.GetProperty("pool").GetDecimal().Should().Be(0m, "açık dosya kalmadı");
        Number(result, "shippedPool").Should().Be(1100m, "bu karar iki dosyayı kargoya verdi");

        var decided = (await DecidedAsync(kit, stepId)).Should().ContainSingle().Subject;
        Number(DetailsOf(decided).GetProperty("response"), "shippedPool").Should().Be(1100m);
        var newOpen = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 200m, derived: false);
        using var replay = await DecideAsync(kit, stepId, body);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replay.Content.ReadAsStringAsync()).Should().Be(first, "yeni açık dosya kayıtlı yanıtı değiştirmez");

        await kit.WithDbAsync(async db =>
        {
            var recorded = await db.BankDecisionEvents.SingleAsync(e => e.Id == decided.Id);
            var details = JsonNode.Parse(recorded.DetailsJson!)!;
            details["response"]!.AsObject().Remove("shippedPool").Should().BeTrue();
            recorded.DetailsJson = details.ToJsonString();
        });

        using var legacyReplay = await DecideAsync(kit, stepId, body);
        var legacy = await OkAsync(legacyReplay);
        (legacy.Decision, legacy.Pool, legacy.ShippedPool).Should().Be(("ship-now", (decimal?)0m, (decimal?)null),
            "eski kaydın HTTP 200 yanıtında tutar kanıtı yoktur");
        (await kit.ShipmentAsync(newOpen.Id)).Status.Should().Be(ShipmentStatus.Pending);
        (await DecidedAsync(kit, stepId)).Should().ContainSingle("oynatma ikinci karar yazmaz");
    }

    /// <summary>Durum değişince (§4.6.2) commit'ten sonra <c>ShipmentStatusChanged</c> etiket kuralı uygulanır (komut hattıyla eşlik);
    /// yanıt havuzu (müşteri satırının açık dosyaları, karardan sonra) ve müşteri satırını (asıl kayıt) taşır.</summary>
    [Fact]
    public async Task Durum_degisince_commit_sonrasi_ShipmentStatusChanged_etiketi_yanit_havuz_ve_musteri()
    {
        var kit = await BankKitAsync();
        var (customer, conversation) = await RunnerSeed.LabelRuleAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        await RunnerSeed.FileWithOrdersAsync(kit, session, customer, 50m);
        var (stepId, file, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.OrdersChanged, price: 150m,
            session: session);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);

        var result = await OkAsync(await DecideAsync(kit, stepId,
            Body("hold", step.Version, shipmentVersion: (await kit.ShipmentAsync(file)).Version)));

        (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Held);
        (result.Pool, result.CustomerKey).Should().Be(((decimal?)200m, customer), "havuz: iki açık dosya (U12 ile ikisi de Held)");
        (await kit.ReadDbAsync(db => db.WaConversationLabels.CountAsync(x => x.ConversationId == conversation))).Should().Be(1,
            "Pending → Held: commit sonrası etiket");
    }

    /// <summary>
    /// Kararın kaydı (Karar 17 a): <c>Shortage</c>'da <c>hold</c> bağlarken <c>ShipmentDecided.effects</c> bağ hedefinin ve U12 açık
    /// dosyalarının önce/sonra üçlüsünü taşır: aynı kapsamda açılan hedefin öncesi <c>pending</c>/boş/boş, kabul edilmiş açık dosyanınki
    /// kendi hâli; sonrası <c>held</c>, bekletme ve komut anı kapsamın anı. Bağ yapan <c>normal</c> yalnız <c>CommandedAt</c>'i değişen
    /// etkiyi yazar (hedef türetilmiş açık dosya). Saklanan kararda ve kargolanmış dosyada <c>effects</c> boş. Aynı <c>requestId</c>'nin
    /// oynatması yanıtı değiştirmez.
    /// </summary>
    [Fact]
    public async Task Decide_etkileri_olaya_yazar_bag_hedefi_ve_U12_dosyalari()
    {
        var kit = await BankKitAsync();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);

        var customer = await CustomerAsync(kit);
        var (orders, record) = await RequestAsync(kit, session, customer);
        var accepted = await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 50m, derived: false);
        var step = (await ConfirmAsync(kit, customer, 500m, record)).Single();
        var body = Body("hold", step.Version);
        var started = DateTimeOffset.UtcNow;
        var resp = await DecideAsync(kit, step.Id, body);
        var ended = DateTimeOffset.UtcNow;
        var firstBody = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, firstBody);

        var target = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        target.Should().NotBe(accepted.Id, "kabul edilmiş dosya hedef olmaz");
        var at = (await RunnerSeed.LoadStepAsync(kit, step.Id)).StateChangedAt;
        at.Should().BeOnOrAfter(started).And.BeOnOrBefore(ended);
        EffectsOf(DetailsOf((await DecidedAsync(kit, step.Id)).Single())).Should().BeEquivalentTo(new[]
        {
            new Effect(target, "pending", null, null, "held", at, at),
            new Effect(accepted.Id, "pending", null, null, "held", at, at),
        }, "bağ hedefi ve U12 açık dosyası");
        var replay = await DecideAsync(kit, step.Id, body);
        (await replay.Content.ReadAsStringAsync()).Should().Be(firstBody, "oynatma yanıtı değiştirmez");

        var normalCustomer = await CustomerAsync(kit);
        var open = await RunnerSeed.FileWithOrdersAsync(kit, session, normalCustomer, 100m);
        var openBefore = await kit.ShipmentAsync(open);
        var (normalOrders, normalRecord) = await RequestAsync(kit, session, normalCustomer);
        var normalStep = (await ConfirmAsync(kit, normalCustomer, 500m, normalRecord)).Single();
        await OkAsync(await DecideAsync(kit, normalStep.Id, Body("normal", normalStep.Version)));
        (await kit.OrderAsync(normalOrders[0].Id)).ShipmentId.Should().Be(open, "ön koşul: türetilmiş açık dosyaya bağlandı");
        var normalAt = (await RunnerSeed.LoadStepAsync(kit, normalStep.Id)).StateChangedAt;
        EffectsOf(DetailsOf((await DecidedAsync(kit, normalStep.Id)).Single())).Should().Equal(
            new Effect(open, "pending", null, openBefore.CommandedAt, "pending", null, normalAt));

        var liveCustomer = await CustomerAsync(kit);
        var liveOrder = await RunnerSeed.OrderAsync(kit, await kit.SeedSessionAsync(Kit.Phase.Live), liveCustomer, 100m);
        var card = await CardAsync(kit, await RunnerSeed.PaymentAsync(kit, 180m), liveCustomer);
        await OkAsync(await DecideAsync(kit, card, Body("hold", 0, orders: [liveOrder])));
        DetailsOf((await DecidedAsync(kit, card)).Single()).GetProperty("effects").GetArrayLength().Should().Be(0, "saklanan karar");

        var (shippedStep, shippedFile, _) = await BoundAskingAsync(kit, await CustomerAsync(kit), PaymentShipmentStepReason.OrdersChanged,
            ShipmentStatus.Shipped);
        await OkAsync(await DecideAsync(kit, shippedStep, Body("hold", (await RunnerSeed.LoadStepAsync(kit, shippedStep)).Version,
            shipmentVersion: (await kit.ShipmentAsync(shippedFile)).Version)));
        DetailsOf((await DecidedAsync(kit, shippedStep)).Single()).GetProperty("effects").GetArrayLength().Should().Be(0,
            "kargolanmış dosya");
    }

    /// <summary>
    /// <c>recipientPaysFlagBefore</c> (Karar 17 d): <c>recipient-pays</c>'te kişinin alıcı-öder bayrağının yazımdan önceki değeri
    /// (Karar 6'nın okuması: kişinin herhangi bir asıl kaydı). Bayraksız kişi ⇒ false; bayrak kişinin öbür (IG) satırında, karar TT
    /// satırının adımında ⇒ true. <c>hold</c> ve <c>normal</c> anahtarı yazmaz.
    /// </summary>
    [Fact]
    public async Task Decide_alici_oder_kisinin_onceki_bayragini_yazar()
    {
        var kit = await BankKitAsync();

        async Task<JsonElement> DecidedOnAsync(string customer, string decision)
        {
            var (stepId, file, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.OrdersChanged);
            var step = await RunnerSeed.LoadStepAsync(kit, stepId);
            await OkAsync(await DecideAsync(kit, stepId,
                Body(decision, step.Version, shipmentVersion: (await kit.ShipmentAsync(file)).Version)));
            return DetailsOf((await DecidedAsync(kit, stepId)).Single());
        }

        (await DecidedOnAsync(await CustomerAsync(kit), "recipient-pays")).GetProperty("recipientPaysFlagBefore").GetBoolean()
            .Should().BeFalse("bayraksız kişi");
        var group = $"g-{Guid.NewGuid():N}";
        await CustomerAsync(kit, group: group, recipientPays: true);
        var tt = await CustomerAsync(kit, "tiktok", group);
        (await DecidedOnAsync(tt, "recipient-pays")).GetProperty("recipientPaysFlagBefore").GetBoolean()
            .Should().BeTrue("bayrak kişinin öbür satırında");
        foreach (var decision in new[] { "hold", "normal" })
            (await DecidedOnAsync(await CustomerAsync(kit), decision)).TryGetProperty("recipientPaysFlagBefore", out _)
                .Should().BeFalse(decision);
    }

    /// <summary>
    /// Kontrolcü kararı 6 inceltmesi (a): iki müşteri satırlı ödeme (IG ve TT; TT onaydan önce 80'e inip sonra 100'e döndü; 480 + 60
    /// ödendi), IG bağsız <c>NeedsDecision(Shortage)</c> kartı, TT kardeşi bağlanmayı bekliyor (yayın devredildi): düz okumada kalan 40,
    /// öngörülü okumada 0 ⇒ Belirsiz. Karar uygulanmaz ve kaldırılmaz, saklanır: adım <c>Waiting</c>, neden boş (canlı yayın değil),
    /// sıradaki deneme kararın anı, deneme 0, karar saklı, jeton + 1, <c>LastRequestId</c>; hiçbir şey bağlanmaz, dosya açılmaz;
    /// <c>ShipmentDecided</c> <c>stored: true</c>, <c>effects</c> boş, yanıtlanan neden <c>Shortage</c>; commit sonrası tetik. Koşucu TT'yi
    /// bağladıktan sonra IG'nin saklı kararını olgu üzerinden verir: kalan 0, karar düşer.
    /// </summary>
    [Fact]
    public async Task Shortage_karari_kardesin_bekleyen_bagiyla_Belirsizse_saklanir()
    {
        var kit = await BankKitAsync();
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        await kit.WithDbAsync(async db =>
            RunnerSeed.Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
        await RunnerSeed.ReleaseAsync(kit, s.Session);
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(40m, "ön koşul: düz okuma, TT bağsız");
        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        var requestId = Guid.NewGuid();

        var started = DateTimeOffset.UtcNow;
        var result = await OkAsync(await DecideAsync(kit, s.IgStep, Body("recipient-pays", step.Version, requestId)));
        var ended = DateTimeOffset.UtcNow;

        (result.State, result.Reason, result.Stored, result.Shipped, result.Decision, result.ShipmentId).Should().Be(
            ("waiting", (string?)null, true, false, "recipient-pays", (Guid?)null));
        var after = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (after.State, after.Reason, after.Decision, after.Attempts, after.Version, after.LastRequestId).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
                (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, 0, step.Version + 1, (Guid?)requestId));
        after.NextAttemptAt.Should().NotBeNull().And.BeOnOrAfter(started).And.BeOnOrBefore(ended);
        foreach (var order in s.IgOrders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("hiçbir şey bağlanmaz");
        (await kit.ShipmentsOfAsync(s.Ig)).Should().BeEmpty("dosyaya dokunulmadı");
        var decided = (await DecidedAsync(kit, s.IgStep)).Single();
        decided.ReasonCode.Should().Be(nameof(PaymentShipmentStepReason.Shortage));
        var details = DetailsOf(decided);
        (details.GetProperty("stored").GetBoolean(), details.GetProperty("shipped").GetBoolean(),
            details.GetProperty("effects").GetArrayLength()).Should().Be((true, false, 0));
        StepRuns([s.IgStep]).Should().ContainSingle("koşucu kardeşin bağıyla karar verir");

        (await RunAsync(s.TtStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: kardeş bağlandı");
        (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Bound);
        (await RunnerSeed.LoadStepAsync(kit, s.IgStep)).Decision.Should().BeNull("TT'nin bağıyla kalan 0: Shortage'ın kararı düşer");
    }

    /// <summary>
    /// Kontrolcü kararı 6 inceltmesinin canlı alt kolu (Karar 23'ün canlı kuralı; koşucuda da canlı önce gelir): (a)'nın kurulumu, yayın
    /// devredilmeden (IG'nin donmuş siparişleri ve kardeş TT'ninkiler canlı: TT bağlanmayı bekliyor, düz okumada kalan 40). Karar
    /// saklanır, neden <c>SessionLive</c>, sıradaki deneme kararın anı + <see cref="PaymentShipmentStepRunner.LiveDelay"/> (Belirsiz kolu
    /// canlılığı yok saysaydı neden boş, sıradaki deneme kararın anı olurdu); hiçbir şey bağlanmaz.
    /// </summary>
    [Fact]
    public async Task Shortage_karari_Belirsizken_canli_siparis_varsa_SessionLive_ile_saklanir()
    {
        var kit = await BankKitAsync();
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        await kit.WithDbAsync(async db =>
            RunnerSeed.Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(40m, "ön koşul: düz okuma, TT bağsız");
        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);

        var started = DateTimeOffset.UtcNow;
        var result = await OkAsync(await DecideAsync(kit, s.IgStep, Body("recipient-pays", step.Version)));
        var ended = DateTimeOffset.UtcNow;

        (result.State, result.Reason, result.Stored, result.ShipmentId).Should().Be(("waiting", "sessionlive", true, (Guid?)null));
        var after = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (after.State, after.Reason, after.Decision).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.SessionLive,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays));
        after.NextAttemptAt.Should().NotBeNull().And.BeOnOrAfter(started + PaymentShipmentStepRunner.LiveDelay)
            .And.BeOnOrBefore(ended + PaymentShipmentStepRunner.LiveDelay);
        foreach (var order in s.IgOrders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("hiçbir şey bağlanmaz");
        (await kit.ShipmentsOfAsync(s.Ig)).Should().BeEmpty("dosyaya dokunulmadı");
    }

    /// <summary>
    /// Kontrolcü kararı 6 inceltmesi (b): tek adımlı ödemede de öngörülü okuma izlenen adımın kendi bağsız satırını öngörür: x onaydan
    /// önce 50'ye inmişti (satırın onay fiyatı 50), sonra 100'e döndü; 300 + 30 ödendi. Düz okumada (satırlar bağsız) etkin 380, kalan
    /// 50; öngörülü okumada (x'in onay fiyatı sayılır) 330, kalan 0 ⇒ Belirsiz: karar saklanır (adım <c>Waiting</c>, neden boş), hiçbir
    /// şey bağlanmaz.
    /// </summary>
    [Fact]
    public async Task Tek_adimda_kendi_bagsiz_satirinin_onay_fiyati_farkliysa_Belirsiz_saklanir()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new List<Order>();
        for (var i = 0; i < 3; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, 100m));
        var record = await RunnerSeed.RequestAsync(kit, customer, session, orders, fee: 80m, DateTimeOffset.UtcNow.AddHours(-5));
        await RunnerSeed.SetPriceAsync(kit, orders[0].Id, 50m);
        var payment = await RunnerSeed.PaymentAsync(kit, 300m);
        await RunnerSeed.AllocateAsync(kit, payment, record, 300m, DateTimeOffset.UtcNow.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer,
            [new(orders[0].Id, 50m, record), new(orders[1].Id, 100m, record), new(orders[2].Id, 100m, record)],
            s => RunnerSeed.Ask(s, PaymentShipmentStepReason.Shortage));
        await RunnerSeed.SetPriceAsync(kit, orders[0].Id, 100m);
        await RunnerSeed.AllocateAsync(kit, await RunnerSeed.PaymentAsync(kit, 30m), record, 30m, DateTimeOffset.UtcNow.AddHours(-2));
        (await RunnerSeed.RemainingAsync(_factory, kit, customer, record)).Should().Be(50m, "ön koşul: düz okuma");
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", step.Version)));

        (result.State, result.Reason, result.Stored).Should().Be(("waiting", (string?)null, true));
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason, after.Decision).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold));
        after.NextAttemptAt.Should().NotBeNull();
        foreach (var order in orders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull();
    }

    /// <summary>
    /// Kontrolcü kararı 6 inceltmesi (c): bağlı <c>BoundNeedsDecision(Shortage)</c> adım (IG; ücretsiz istek, kardeş TT canlı yayında
    /// bağlanmayı bekliyor): düz okumada kalan 0, öngörülü okumada 40 ⇒ Belirsiz. Bağlı adım saklı karar tutmaz (Karar 13): 409
    /// <c>sibling-pending</c> ("Siparişlerin bir kısmı henüz kargo dosyasına bağlanmadı; birazdan yeniden deneyin."); adım ve dosya
    /// değişmez, olay ve <c>LastRequestId</c> yok. Yayın devredilip TT bağlandıktan sonra aynı <c>requestId</c>'yle yeniden decide
    /// normal işler: kalan 40 (Açık), karar dosyaya uygulanır.
    /// </summary>
    [Fact]
    public async Task Bagli_Shortage_kardes_bekliyorsa_409_sibling_pending_kardes_baglaninca_ayni_requestIdle_isler()
    {
        var kit = await BankKitAsync();
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 480m, more: 20m,
            step => step.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1));
        await kit.WithDbAsync(async db =>
            RunnerSeed.Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
        await RunnerSeed.BindWhileAskingAsync(kit, s.IgStep);
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(0m, "ön koşul: düz okuma, TT bağsız");
        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        var file = step.Orders.Select(o => o.BoundShipmentId).Distinct().Single()!.Value;
        var fileBefore = await kit.ShipmentAsync(file);
        var body = Body("hold", step.Version, shipmentVersion: fileBefore.Version);

        var pending = await DecideAsync(kit, s.IgStep, body);

        pending.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using (var problem = JsonDocument.Parse(await pending.Content.ReadAsStringAsync()))
            (problem.RootElement.GetProperty("title").GetString(), problem.RootElement.GetProperty("detail").GetString()).Should().Be(
                ("sibling-pending", "Siparişlerin bir kısmı henüz kargo dosyasına bağlanmadı; birazdan yeniden deneyin."));
        var unchanged = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (unchanged.State, unchanged.Reason, unchanged.Version, unchanged.LastRequestId, unchanged.Decision).Should().Be(
            (step.State, step.Reason, step.Version, (Guid?)null, step.Decision), "yazım yok");
        var fileNow = await kit.ShipmentAsync(file);
        (fileNow.Status, fileNow.Version).Should().Be((fileBefore.Status, fileBefore.Version));
        (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().BeEmpty();

        await RunnerSeed.ReleaseAsync(kit, s.Session);
        (await RunAsync(s.TtStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: kardeş bağlandı");
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(40m, "ön koşul: TT'nin onay fiyatı sayılır");

        var result = await OkAsync(await DecideAsync(kit, s.IgStep, body));

        (result.State, result.Decision, result.ShipmentId).Should().Be(("bound", "hold", (Guid?)file));
        (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Held);
        (await RunnerSeed.LoadStepAsync(kit, s.IgStep)).LastRequestId.Should().Be((Guid)body["requestId"]!);
        (await DecidedAsync(kit, s.IgStep)).Should().ContainSingle();
    }

    /// <summary>
    /// <c>Shortage</c> kararı devir bekleyen bağda Belirsiz'dir (S3d kontrolcü kararı 11; <c>decide</c>'ın kolları kontrolcü kararı
    /// 10'daki gibi). Örnek 1'in sayıları (IG ve TT; 3 IG + 2 TT × 100 + 80, TT onaydan önce 80; 480 + 60 ödendi; yayın devredildi). TT
    /// siparişleri başka bir ödemenin, onayı geri alınmış TT adımının bağında (onay fiyatı 100); TT kardeşi bağsız <c>Waiting</c> (onay
    /// fiyatı 80). Düz okumada kalan 40, devirden sonra 0: okumanın TT siparişleri devir bekliyor, kalan − devirli siparişlerin istek
    /// fiyatları 0'ın altında (kesin Açık değil). (bağsız) IG <c>NeedsDecision(Shortage)</c>, kendi siparişleri bağlanabilir (kalan var):
    /// "Alıcı öder" saklanır (200, <c>stored</c>, <c>waiting</c>; adım <c>Waiting</c>, karar saklı, sıradaki deneme kararın anı;
    /// <c>ShipmentDecided</c> <c>stored: true</c>, <c>effects</c> boş; hiçbir şey bağlanmaz, dosya açılmaz). Geri alınan adım koşunca bağ
    /// TT kardeşine geçer; IG'nin koşusu kalan 0 okur, karar düşer (adım <c>Bound</c>, dosya <c>Pending</c>,
    /// <c>ShipmentDecisionApplied</c> yok). (bağlı) IG <c>BoundNeedsDecision(Shortage)</c> (kendi bağıyla, dosyası açık): bağlı adım saklı
    /// karar tutmaz, 409 <c>sibling-pending</c>, yazım ve olay yok; devirden sonra aynı <c>requestId</c>'yle karar 409 <c>stale</c>
    /// (Karar 20: kalan 0, soru kalktı, adım <c>Bound</c>). Kısa devre olmasaydı iki kolda da karar bayat okumayla uygulanırdı (IG dosyası
    /// alıcı ödemeli, müşteri kargo dahil ödemişken kargoyu kapıda bir daha öder).
    /// </summary>
    [Theory]
    [InlineData("bağsız")]
    [InlineData("bağlı")]
    public async Task Shortage_karari_devir_bekleyen_bagda_bagsizda_saklanir_baglida_409_sibling_pending(string vaka)
    {
        var kit = await BankKitAsync();
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        await kit.WithDbAsync(async db =>
            RunnerSeed.Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
        var bound = vaka == "bağlı";
        if (bound) await RunnerSeed.BindWhileAskingAsync(kit, s.IgStep);
        await RunnerSeed.ReleaseAsync(kit, s.Session);
        var (reverted, _) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: true);
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(40m,
            "ön koşul: geri alınan adımın satırı canlı değil, kardeşin satırı bağsız");
        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);

        if (!bound)
        {
            var started = DateTimeOffset.UtcNow;
            var result = await OkAsync(await DecideAsync(kit, s.IgStep, Body("recipient-pays", step.Version)));
            var ended = DateTimeOffset.UtcNow;

            (result.State, result.Reason, result.Stored, result.Shipped, result.Decision, result.ShipmentId).Should().Be(
                ("waiting", (string?)null, true, false, "recipient-pays", (Guid?)null), "devir bekleyen bağda Belirsiz, kalan var: saklanır");
            var stored = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            (stored.State, stored.Reason, stored.Decision).Should().Be((PaymentShipmentStepState.Waiting,
                (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays));
            stored.NextAttemptAt.Should().NotBeNull().And.BeOnOrAfter(started).And.BeOnOrBefore(ended);
            foreach (var order in s.IgOrders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("hiçbir şey bağlanmaz");
            (await kit.ShipmentsOfAsync(s.Ig)).Should().BeEmpty("dosyaya dokunulmadı");
            var details = DetailsOf((await DecidedAsync(kit, s.IgStep)).Single());
            (details.GetProperty("stored").GetBoolean(), details.GetProperty("effects").GetArrayLength()).Should().Be((true, 0));

            (await RunAsync(reverted)).Should().Be(StepRunOutcome.Closed, "ön koşul: geri alınan adım kapandı, bağ TT kardeşine geçti");
            (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Bound, "devralınan bağla kalan 0: saklı karar düşer");
            var settled = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            (settled.State, settled.Decision).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)null));
            var file = settled.Orders.Select(o => o.BoundShipmentId).Distinct().Should().ContainSingle().Subject!.Value;
            (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Pending);
            (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied);
            return;
        }

        var ownFile = step.Orders.Select(o => o.BoundShipmentId).Distinct().Single()!.Value;
        var fileBefore = await kit.ShipmentAsync(ownFile);
        var body = Body("recipient-pays", step.Version, shipmentVersion: fileBefore.Version);

        await SiblingPendingAsync(await DecideAsync(kit, s.IgStep, body));

        var unchanged = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (unchanged.State, unchanged.Reason, unchanged.Decision, unchanged.Version, unchanged.LastRequestId).Should().Be(
            (step.State, step.Reason, step.Decision, step.Version, step.LastRequestId), "bağlı adım saklı karar tutmaz: yazım yok");
        (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().BeEmpty();
        var fileNow = await kit.ShipmentAsync(ownFile);
        (fileNow.Status, fileNow.Version).Should().Be((fileBefore.Status, fileBefore.Version));

        (await RunAsync(reverted)).Should().Be(StepRunOutcome.Closed, "ön koşul: geri alınan adım kapandı, bağ TT kardeşine geçti");

        var stale = await DecideAsync(kit, s.IgStep, body);

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        (await TitleAsync(stale)).Should().Be("stale", "Karar 20: devralınan bağla kalan 0, soru kalktı");
        var lifted = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (lifted.State, lifted.Reason, lifted.LastRequestId).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (Guid?)null));
        (await DecidedAsync(kit, s.IgStep)).Should().BeEmpty();
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Olaydaki bir etki (Karar 17 a): dosya, önce ve sonra (durum küçük harf kod, bekletme anı, komut damgası).</summary>
    private sealed record Effect(Guid Id, string BeforeStatus, DateTimeOffset? BeforeHeldAt, DateTimeOffset? BeforeCommandedAt,
        string AfterStatus, DateTimeOffset? AfterHeldAt, DateTimeOffset? AfterCommandedAt);

    /// <summary>Kitin lisansı <c>enabled</c> (soru bayrağı, <c>Since</c>, doğrulanmış bağlantı: "Evet" yazar; banka lisansı); bugünkü
    /// kargo ayarı eşik 1000, ücret 80; satış senkronu mod On.</summary>
    private async Task<Kit> BankKitAsync()
    {
        var kit = await Kit.CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        await kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
            license.BankQuestionsEnabled = true;
            license.BankQuestionsSince = now.AddDays(-3);
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
        });
        await RunnerSeed.ShippingAsync(kit, threshold: 1000m, fee: 80m);
        return kit;
    }

    /// <summary>Müşteri projeksiyonu (kaydeder); "N" Id'si (adımın ve siparişin müşteri anahtarı biçimi).</summary>
    private static async Task<string> CustomerAsync(Kit kit, string platform = "instagram", string? group = null,
        bool recipientPays = false)
    {
        var id = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = kit.LicenseId, Platform = platform, Username = $"alici_{Guid.NewGuid():N}", GroupId = group,
                RecipientPaysActive = recipientPays, UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        return id.ToString("N");
    }

    /// <summary>Seçimli kart: kendi ödemesinin <c>NeedsDecision</c> adımı (varsayılan <c>OrderSetUnknown</c>, verilen satırlarla; jeton
    /// 0).</summary>
    private static Task<Guid> CardAsync(Kit kit, Guid payment, string customer,
        PaymentShipmentStepReason reason = PaymentShipmentStepReason.OrderSetUnknown, IEnumerable<RunnerSeed.Row>? rows = null) =>
        RunnerSeed.StepAsync(kit, payment, customer, rows ?? [], s => RunnerSeed.Ask(s, reason));

    /// <summary>Kendi ödemesiyle seçimsiz bağlı adım (<c>BoundNeedsDecision</c> + neden): siparişleri devredilmiş yayında, adımın
    /// kurduğu bağla yeni bir dosyada (sürüm 1, verilen durumda, tutar siparişlerin toplamı); adım, dosya ve siparişler.</summary>
    private static async Task<(Guid Step, Guid File, List<Order> Orders)> BoundAskingAsync(Kit kit, string customer,
        PaymentShipmentStepReason reason, ShipmentStatus status = ShipmentStatus.Pending, int count = 1, decimal price = 100m,
        Guid? session = null)
    {
        session ??= await kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new List<Order>();
        for (var i = 0; i < count; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, price));
        var stepId = await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, count * price), customer, Guid.NewGuid(),
            orders, DateTimeOffset.UtcNow.AddHours(-1));
        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        await kit.WithDbAsync(async db =>
        {
            var step = await db.PaymentShipmentSteps.SingleAsync(x => x.Id == stepId);
            (step.State, step.Reason, step.NextAttemptAt) = (PaymentShipmentStepState.BoundNeedsDecision, reason, null);
            var shipment = await db.Shipments.SingleAsync(x => x.Id == file);
            shipment.Status = status;
            shipment.CumulativeAmount = count * price;
            shipment.HeldAt = status == ShipmentStatus.Held ? DateTimeOffset.UtcNow.AddMinutes(-40) : null;
            shipment.ShippedAt = status == ShipmentStatus.Shipped ? DateTimeOffset.UtcNow.AddMinutes(-40) : null;
        });
        return (stepId, file, orders);
    }

    /// <summary>Müşterinin yayında 100'lük siparişleri ve onları isteyen kira kaydı (<see cref="RunnerSeed.RequestAsync"/>; varsayılan
    /// beş sipariş ve 80 kargo, beş saat önce).</summary>
    private static async Task<(List<Order> Orders, Guid Record)> RequestAsync(Kit kit, Guid session, string customer, int count = 5,
        decimal fee = 80m)
    {
        var orders = new List<Order>();
        for (var i = 0; i < count; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, 100m));
        return (orders, await RunnerSeed.RequestAsync(kit, customer, session, orders, fee, DateTimeOffset.UtcNow.AddHours(-5)));
    }

    /// <summary>"Evet" karar servisinden (sahip, panel; uç yok): havale ve <c>Awaiting</c> satırı yazılır, kayıtlar bugünkü
    /// sürümleriyle seçilir; doğan adımlar (müşteri satırına göre).</summary>
    private async Task<IReadOnlyList<PaymentShipmentStep>> ConfirmAsync(Kit kit, string customer, decimal amount, params Guid[] records)
    {
        var tx = await TransferAsync(kit, amount);
        var versions = await kit.ReadDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => records.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Version));
        BankDecisionReply reply;
        using (var scope = _factory.Services.CreateScope())
            reply = await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(kit.LicenseId, tx,
                new BankConfirmInput(Guid.ParseExact(customer, "N"), 1, Guid.NewGuid(), null, null,
                    records.Select(r => new RecordToken(r, versions[r])).ToList()),
                OwnerAtPanel, kit.CustomerId, DataDestruction.AdminActor, CancellationToken.None);
        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet");
        var payment = await kit.ReadDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == tx).Select(p => p.Id).SingleAsync());
        return await kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .Where(s => s.PaymentId == payment).OrderBy(s => s.CustomerKey).ToListAsync());
    }

    /// <summary>Gelen havale ve <c>Awaiting</c> eşleşme satırı (revizyon 1, öneri yok); hareketin Id'si.</summary>
    private static async Task<Guid> TransferAsync(Kit kit, decimal amount)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = $"EFT {Guid.NewGuid():N}", TransactionCode = "FT", FetchedAt = at,
        };
        await kit.WithDbAsync(db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                DecidedVia = BankDecisionSurface.Sink, MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = at, UpdatedAt = at,
            });
            return Task.CompletedTask;
        });
        return tx.Id;
    }

    /// <summary>Ödemenin <c>Confirmed</c> olayı (Karar 1: onayda seçilen kayıtlar <c>expectations[].id</c>'de), üç saat önce.</summary>
    private static Task ConfirmedAsync(Kit kit, Guid payment, params Guid[] records) =>
        kit.WithDbAsync(db =>
        {
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, CreatedAt = DateTimeOffset.UtcNow.AddHours(-3), PaymentId = payment,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel, Action = BankDecisionActions.Confirmed,
                RuleVersion = BankAutoApproveRule.Version,
                DetailsJson = JsonSerializer.Serialize(new { expectations = records.Select(r => new { id = r, version = 1 }).ToList() }, Web),
            });
            return Task.CompletedTask;
        });

    /// <summary>Kararın gövdesi: verilmeyen alan <c>null</c> gider (yok sayılır); <paramref name="orders"/> siparişlerin bugünkü
    /// sürümleriyle, <paramref name="tokens"/> verilen sürümlerle (ikisi de yoksa <c>orderIds</c> boş değil, yok).</summary>
    private static Dictionary<string, object?> Body(string decision, int stepVersion, Guid? requestId = null, int? shipmentVersion = null,
        IEnumerable<Order>? orders = null, IEnumerable<(Guid Id, int Version)>? tokens = null) =>
        new()
        {
            ["decision"] = decision,
            ["stepVersion"] = stepVersion,
            ["shipmentVersion"] = shipmentVersion,
            ["requestId"] = requestId ?? Guid.NewGuid(),
            ["orderIds"] = (orders?.Select(o => (o.Id, o.SyncVersion)) ?? tokens)?.Select(t => new { id = t.Item1, version = t.Item2 })
                .ToList(),
        };

    /// <summary>Kararı uçtan, WPF User-Agent'ıyla gönderir.</summary>
    private static async Task<HttpResponseMessage> DecideAsync(Kit kit, Guid stepId, Dictionary<string, object?> body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{stepId}/decide") { Content = JsonContent.Create(body) };
        request.Headers.UserAgent.ParseAdd(WpfUserAgent);
        return await kit.Client.SendAsync(request);
    }

    /// <summary>Listenin (<c>?state=pending</c>) adım için gösterdiği dosya (<c>shipment</c>): masaüstünün <c>shipmentVersion</c>'ı
    /// buradan.</summary>
    private static async Task<ShippingStepShipmentDto?> ListedShipmentAsync(Kit kit, Guid stepId)
    {
        var resp = await kit.Client.GetAsync($"{Route}?state=pending");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<ShippingStepListDto>(Web))!.Items.Single(i => i.Id == stepId).Shipment;
    }

    private static async Task<ShippingDecideResultDto> OkAsync(HttpResponseMessage resp)
    {
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<ShippingDecideResultDto>(body, Web)!;
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("title").GetString();
    }

    /// <summary>Adımın <c>ShipmentDecided</c> olayları.</summary>
    private static async Task<List<BankDecisionEvent>> DecidedAsync(Kit kit, Guid stepId) =>
        (await RunnerSeed.EventsAsync(kit, stepId)).Where(e => e.Action == BankDecisionActions.ShipmentDecided).ToList();

    private static JsonElement DetailsOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        return document.RootElement.Clone();
    }

    /// <summary>Olayın <c>orders</c>'ı: sipariş, fiyat ve farka girip girmediği.</summary>
    private static List<(Guid Id, decimal Price, bool Counted)> OrdersOf(JsonElement details) =>
        details.GetProperty("orders").EnumerateArray()
            .Select(o => (o.GetProperty("id").GetGuid(), o.GetProperty("price").GetDecimal(), o.GetProperty("counted").GetBoolean()))
            .ToList();

    /// <summary>Olayın <c>effects</c>'i.</summary>
    private static List<Effect> EffectsOf(JsonElement details) =>
        details.GetProperty("effects").EnumerateArray()
            .Select(e => new Effect(e.GetProperty("id").GetGuid(),
                e.GetProperty("before").GetProperty("status").GetString()!, At(e.GetProperty("before"), "heldAt"),
                At(e.GetProperty("before"), "commandedAt"),
                e.GetProperty("after").GetProperty("status").GetString()!, At(e.GetProperty("after"), "heldAt"),
                At(e.GetProperty("after"), "commandedAt")))
            .ToList();

    private static DateTimeOffset? At(JsonElement state, string name) =>
        state.GetProperty(name) is { ValueKind: JsonValueKind.Null } ? null : state.GetProperty(name).GetDateTimeOffset();

    /// <summary>Olayın tutarları: ödeme, borç, ücret, eksik, ham fark ve gösterilen fark.</summary>
    private static (decimal Payment, decimal? Debt, decimal? Fee, decimal? ShortBy, decimal? Difference, decimal? Shown) Amounts(
        JsonElement details) =>
        (details.GetProperty("payment").GetDecimal(), Number(details, "debt"), Number(details, "fee"), Number(details, "shortBy"),
            Number(details, "difference"), Number(details, "shownDifference"));

    private static decimal? Number(JsonElement details, string name) =>
        details.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetDecimal() : null;

    private static Task<int> AllocationCountAsync(Kit kit) =>
        kit.ReadDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking().CountAsync(a => a.LicenseId == kit.LicenseId));

    private async Task<StepRunOutcome> RunAsync(Guid stepId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    /// <summary>Kuyruktaki kargo koşucusu işlerinin adım Id'leri: verilen adımlardan birini taşıyanlar, iş başına bir dizi.</summary>
    private List<Guid[]> StepRuns(IReadOnlyCollection<Guid> stepIds) =>
        _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi().EnqueuedJobs("default", 0, 1000)
            .Select(j => j.Value.Job)
            .Where(job => job is not null && job.Type == typeof(PaymentShipmentStepJob)
                          && job.Method.Name == nameof(PaymentShipmentStepJob.RunStepsAsync))
            .Select(job => (Guid[])job.Args[0])
            .Where(ids => ids.Any(stepIds.Contains))
            .ToList();
}
