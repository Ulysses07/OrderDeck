using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının koşucusu, geri alma kolu (banka havalesi spec'i 2026-10-10 §4.6.5, §4.6.1-4, §11.2; S3d planı Görev 8, Karar 13-17;
/// soru 8 = 2, sahip kararı 05.12.2026), InMemory: <c>Reverting</c> adımın kurduğu ve kargoya verilmemiş bağ çözülür ya da siparişi
/// kapsayan en eski canlı adıma devredilir, kargolanmış dosyada bağ kalır; adımın uyguladığı kargo kararı (olaydaki kayıt, Karar 17
/// a) kargolanmamış ve kararın bıraktığı hâldeki (<c>Status</c> + <c>CommandedAt</c>) dosyada önceki hâline döner, dokunulmuş ya da
/// kargolanmış dosyada kalır; adım <c>Closed</c>. Geri almanın adım kısmı karar servisinin sırasıyla kurulur
/// (<see cref="RevertStepsAsync"/>: yanıtın kargo alanları <see cref="PaymentShipmentSteps.RevertEffectsAsync"/> ile
/// <see cref="PaymentShipmentSteps.Revert"/>'ten ÖNCE); uçtan uca yanıt ve olay <see cref="BankRevertTests"/>'te, hareketi silinmiş
/// onay karar servisinden. Kart kararı (<c>decide</c>) Görev 11'de gelir: onun bırakacağı hâl (dosyanın hâli ve
/// <c>ShipmentDecided {decision, effects, recipientPaysFlagBefore}</c>) <see cref="DecideAsync"/> ile tohumlanır; saklı kararın
/// devirde uygulanması koşucunun gerçek yoludur (<c>ShipmentDecisionApplied</c>). Masaüstünün dokunuşları gerçek komutlardır
/// (<c>shipment-decision</c>, <c>attach-shipment</c>, <c>cancel</c>, <c>set-code-price</c>); mod Off push'u ve birleştirici
/// doğrudan yazılır (yazdıkları alanlarla). İşlem, kilit ve gerçek yarış SQL Server'da
/// (<see cref="Controllers.Panel.PanelBankTransferRevertConcurrencyTests"/>). Tohumlar üretilir (kimlik, kullanıcı adı, telefon).
/// </summary>
public sealed class PaymentShipmentStepRevertTests : IClassFixture<ShippingJobApiFactory>
{
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ShippingJobApiFactory _factory;

    public PaymentShipmentStepRevertTests(ShippingJobApiFactory factory) => _factory = factory;

    /// <summary>
    /// Çözme (§4.6.5, Karar 15): koşucu adımın kurduğu (satırın bağı siparişinkine eşit) ve kargoya verilmemiş bağı çözer:
    /// <c>ShipmentId</c> boş, <c>ShipmentSetAt</c> sunucu saati (damga hiç silinmez, ileri gider), <c>SyncVersion</c> + 1; dosya
    /// yeniden türetilir (silinmez, <c>Pending</c> kalır, komut damgası basılmaz), adım <c>Closed</c> (neden, karar ve sıradaki deneme
    /// boş, jeton + 1, hâl anı çözmenin anı). Satır silinmez, bağ alanları iz olarak kalır. Olay <c>ShipmentUnbound</c>
    /// (<c>{shipmentId, orders}</c>; koşucunun aktörü, yalnız Id ve sayı). Kapanmış adım bir daha işlenmez.
    /// </summary>
    [Fact]
    public async Task Cozme_yalniz_adimin_kurdugu_kargolanmamis_bagi_cozer_damga_ilerler()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var bound = await BoundAsync(kit, customer, session, null, 100m, 200m);
        var boundAt = (await kit.OrderAsync(bound.Orders[0])).ShipmentSetAt!.Value;
        var fileBefore = await kit.ShipmentAsync(bound.File);
        fileBefore.CumulativeAmount.Should().Be(300m, "ön koşul");

        (await RevertStepsAsync(kit, bound.Payment)).Should().Be(new RevertEffects(false, false, false),
            "kararsız adım, kargolanmamış dosya");
        var reverting = await RunnerSeed.LoadStepAsync(kit, bound.Step);
        (reverting.State, reverting.Reason).Should().Be((PaymentShipmentStepState.Reverting, (PaymentShipmentStepReason?)null));

        var before = DateTimeOffset.UtcNow;
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Closed);
        var after = DateTimeOffset.UtcNow;

        foreach (var id in bound.Orders)
        {
            var order = await kit.OrderAsync(id);
            order.ShipmentId.Should().BeNull("adımın kurduğu kargolanmamış bağ çözülür");
            order.ShipmentSetAt.Should().NotBeNull("damga hiç silinmez").And.BeOnOrAfter(before).And.BeOnOrBefore(after)
                .And.BeAfter(boundAt, "damga ileri gider");
            order.SyncVersion.Should().Be(3, "bağ alanları komutla aynı: SyncVersion + 1 (bağlama, çözme)");
        }
        var file = await kit.ShipmentAsync(bound.File);
        file.Should().BeEquivalentTo(new
        {
            Status = ShipmentStatus.Pending,
            CumulativeAmount = 0m,
            Version = fileBefore.Version + 1,
            fileBefore.CommandedAt,
        }, "eski dosya yeniden türetilir (K7), silinmez; türetme komut damgası basmaz");
        var closed = await RunnerSeed.LoadStepAsync(kit, bound.Step);
        (closed.State, closed.Reason, closed.Decision, closed.NextAttemptAt, closed.Attempts, closed.Version).Should().Be(
            (PaymentShipmentStepState.Closed, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null,
                (DateTimeOffset?)null, 0, reverting.Version + 1));
        closed.StateChangedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        closed.Orders.Should().HaveCount(2, "satır silinmez")
            .And.OnlyContain(o => o.BoundShipmentId == bound.File && o.BoundSetAt == boundAt, "satırın bağı iz olarak kalır");

        var unbound = (await RunnerSeed.EventsAsync(kit, bound.Step))
            .Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentUnbound).Subject;
        (unbound.PaymentId, unbound.TxId, unbound.WpfCustomerId, unbound.ActorKind, unbound.Surface).Should().Be(
            ((Guid?)bound.Payment, (Guid?)null, (Guid?)null, BankDecisionActorKind.System, BankDecisionSurface.Runner));
        CountOf(unbound).Should().Be((bound.File, 2));
        unbound.DetailsJson.Should().NotContain(customer, "olay müşteri anahtarı taşımaz (Karar 27)");
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Skipped, "kapanmış adım işlenmez");
    }

    /// <summary>
    /// Yalnız adımın kurduğu bağ çözülür (§4.6.5): "Elle gir"in sonradan aynı dosyaya bağladığı sipariş (adımın kümesinde yok) ve
    /// adımın siparişine başka bilgisayarın sonradan kurduğu bağ (sipariş başka dosyada, damgası satırınkinden farklı) korunur;
    /// adımın kendi bağı çözülür, dosya kalan bağla türetilir. Olay yalnız çözülen bağın dosyasını sayar.
    /// </summary>
    [Fact]
    public async Task Elle_gir_ve_baska_PCnin_sonradan_kurdugu_bag_korunur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var bound = await BoundAsync(kit, customer, session, null, 100m, 100m);
        var (own, rebound) = (bound.Orders[0], bound.Orders[1]);
        var manual = await RunnerSeed.OrderAsync(kit, session, customer, 50m);
        var attach = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [manual]));
        attach.StatusCode.Should().Be(HttpStatusCode.OK, await attach.Content.ReadAsStringAsync());
        (await kit.OrderAsync(manual.Id)).ShipmentId.Should().Be(bound.File, "ön koşul: Elle gir adımın dosyasına bağladı");
        var other = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, DateTimeOffset.UtcNow.AddMinutes(-1));
        var otherAt = DateTimeOffset.UtcNow.AddSeconds(-30);
        await kit.WithDbAsync(async db =>
        {
            var order = await db.Orders.SingleAsync(o => o.Id == rebound);
            order.ShipmentId = other;
            order.ShipmentSetAt = otherAt;
            order.SyncVersion++;
        });
        var manualBefore = await kit.OrderAsync(manual.Id);

        await RevertStepsAsync(kit, bound.Payment);
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Closed);

        (await kit.OrderAsync(own)).ShipmentId.Should().BeNull("adımın kendi bağı çözülür");
        (await kit.OrderAsync(manual.Id)).Should().BeEquivalentTo(new
        {
            ShipmentId = (Guid?)bound.File, manualBefore.ShipmentSetAt, manualBefore.SyncVersion,
        }, "Elle gir'in bağı korunur");
        (await kit.OrderAsync(rebound)).Should().BeEquivalentTo(new
        {
            ShipmentId = (Guid?)other, ShipmentSetAt = (DateTimeOffset?)otherAt,
        }, "başka bilgisayarın sonradan kurduğu bağ korunur");
        (await kit.ShipmentAsync(bound.File)).CumulativeAmount.Should().Be(50m, "dosya kalan bağla türetilir");
        var events = await RunnerSeed.EventsAsync(kit, bound.Step);
        CountOf(events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentUnbound).Subject)
            .Should().Be((bound.File, 1));
    }

    /// <summary>
    /// Bağ devri (§4.6.5, Karar 14): siparişi <c>Excluded</c> olmayan ve bağsız satırında taşıyan canlı başka adım varsa bağ çözülmez,
    /// <c>CreatedAt</c>'i en eski olana geçer: o satıra siparişin <c>ShipmentId</c>/<c>ShipmentSetAt</c>'i yazılır, hedefin jetonu + 1,
    /// hâli değişmez. Boş seçimle <c>Bound</c> olmuş <c>NothingToBind</c> adımı (<c>normal</c>) canlıdır, hedef olur. <c>Excluded</c>
    /// satır (kartta seçilmeyen) daha eski olsa da hedef olmaz; <c>Reverting</c> ve <c>Closed</c> adım hedef olmaz. Sipariş ve dosya
    /// değişmez (aynı damga, aynı sürüm). Olay <c>ShipmentBondMoved</c> (<c>{shipmentId, toStepId, orders}</c>).
    /// </summary>
    [Fact]
    public async Task Bag_kapsayan_en_eski_canli_adima_gecer_Excluded_satira_gecmez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var bound = await BoundAsync(kit, customer, session, null, 100m, 100m);
        var (x, y) = (bound.Orders[0], bound.Orders[1]);
        var now = DateTimeOffset.UtcNow;
        async Task<Guid> CoveringAsync(IEnumerable<RunnerSeed.Row> rows, PaymentShipmentStepState state,
            PaymentShipmentStepReason? reason, DateTimeOffset createdAt, PaymentShipmentStepDecision? decision = null) =>
            await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, rows, s =>
            {
                s.State = state;
                s.Reason = reason;
                s.Decision = decision;
                s.CreatedAt = s.StateChangedAt = createdAt;
                s.NextAttemptAt = state == PaymentShipmentStepState.Reverting ? now.AddHours(1) : null;
            });
        var closedStep = await CoveringAsync([new(x, 100m)], PaymentShipmentStepState.Closed, null, now.AddHours(-10));
        var revertingStep = await CoveringAsync([new(x, 100m)], PaymentShipmentStepState.Reverting, null, now.AddHours(-10));
        var excluded = await CoveringAsync([new(x, 100m, Excluded: true)], PaymentShipmentStepState.NeedsDecision,
            PaymentShipmentStepReason.OrdersChanged, now.AddHours(-9));
        var emptySelection = await CoveringAsync([new(x, 100m)], PaymentShipmentStepState.Bound, null, now.AddHours(-8),
            PaymentShipmentStepDecision.Normal);
        var newer = await CoveringAsync([new(x, 100m), new(y, 100m)], PaymentShipmentStepState.NeedsDecision,
            PaymentShipmentStepReason.OrdersChanged, now.AddHours(-1));
        var xBefore = await kit.OrderAsync(x);
        var yBefore = await kit.OrderAsync(y);
        var fileBefore = await kit.ShipmentAsync(bound.File);

        await RevertStepsAsync(kit, bound.Payment);
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Closed);

        (await kit.OrderAsync(x)).Should().BeEquivalentTo(new { xBefore.ShipmentId, xBefore.ShipmentSetAt, xBefore.SyncVersion },
            "bağ çözülmez, devredilir");
        (await kit.OrderAsync(y)).Should().BeEquivalentTo(new { yBefore.ShipmentId, yBefore.ShipmentSetAt, yBefore.SyncVersion });
        (await kit.ShipmentAsync(bound.File)).Should().BeEquivalentTo(new { fileBefore.Version, fileBefore.CumulativeAmount },
            "sipariş değişmedi, dosya türetilmez");
        var target = await RunnerSeed.LoadStepAsync(kit, emptySelection);
        (target.State, target.Reason, target.Decision, target.Version).Should().Be((PaymentShipmentStepState.Bound,
            (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal, 1),
            "boş seçimle Bound olmuş adım hedef: hâli aynı, jeton + 1");
        target.Orders.Single().Should().BeEquivalentTo(new
        {
            BoundShipmentId = (Guid?)bound.File, BoundSetAt = xBefore.ShipmentSetAt,
        }, "x en eski canlı kapsayan adıma geçti");
        var newerStep = await RunnerSeed.LoadStepAsync(kit, newer);
        (newerStep.State, newerStep.Reason, newerStep.Version).Should().Be((PaymentShipmentStepState.NeedsDecision,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged, 1), "y'nin tek hedefi; hâli değişmez");
        newerStep.Orders.Single(o => o.OrderId == y).Should().BeEquivalentTo(new
        {
            BoundShipmentId = (Guid?)bound.File, BoundSetAt = yBefore.ShipmentSetAt,
        });
        newerStep.Orders.Single(o => o.OrderId == x).BoundShipmentId.Should().BeNull("x daha eski adıma geçti");
        foreach (var (stepId, why) in new[]
                 {
                     (excluded, "Excluded satır hedef olmaz"), (closedStep, "Closed hedef olmaz"),
                     (revertingStep, "Reverting hedef olmaz"),
                 })
        {
            var untouched = await RunnerSeed.LoadStepAsync(kit, stepId);
            untouched.Version.Should().Be(0, why);
            untouched.Orders.Should().OnlyContain(o => o.BoundShipmentId == null, why);
        }

        var moved = (await RunnerSeed.EventsAsync(kit, bound.Step)).Where(e => e.Action == BankDecisionActions.ShipmentBondMoved)
            .Select(MovedOf).ToList();
        moved.Should().BeEquivalentTo(new[] { (bound.File, emptySelection, 1), (bound.File, newer, 1) });
        (await RunnerSeed.EventsAsync(kit, bound.Step)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentUnbound);
    }

    /// <summary>
    /// Kargolanmış dosyada geri alma (§4.6.5, Karar 16): bağ kalır (damga ve sürüm aynı), olay <c>ShipmentKeptShipped</c>, adım
    /// <c>Closed</c>; yanıtın <c>shipped</c>'i doğru. İsteğin kalanı açık görünür: geri alma tahsisi kaldırdı (karar servisinin işi,
    /// burada tohum) ve okuyucu <c>Closed</c> adımın kurduğu bağı saymaz (<c>CountsAsBound</c>): kayıt "ödenmiş görünüyor" değil,
    /// kalanı istenen tutar.
    /// </summary>
    [Fact]
    public async Task Kargolanmis_dosyada_bag_kalir_ShipmentKeptShipped_kalan_acik_gorunur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var b = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [a, b], fee: 0m, now.AddHours(-5));
        var payment = await RunnerSeed.PaymentAsync(kit, 200m);
        await RunnerSeed.AllocateAsync(kit, payment, record, 200m, now.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(a.Id, 100m, record), new(b.Id, 100m, record)]);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, "ön koşul");
        var file = (await kit.OrderAsync(a.Id)).ShipmentId!.Value;
        var shipped = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file, "ship-now",
            (await kit.ShipmentAsync(file)).Version));
        shipped.StatusCode.Should().Be(HttpStatusCode.OK, await shipped.Content.ReadAsStringAsync());
        var aBefore = await kit.OrderAsync(a.Id);
        var fileBefore = await kit.ShipmentAsync(file);

        (await RevertStepsAsync(kit, payment)).Should().Be(new RevertEffects(false, true, false),
            "adımın bağının dosyası kargolanmış; kararsız adımda karar yok");
        await kit.WithDbAsync(async db =>
            (await db.PaymentExpectationAllocations.SingleAsync(x => x.PaymentId == payment)).ReversedAt = DateTimeOffset.UtcNow);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Closed);

        foreach (var id in new[] { a.Id, b.Id })
            (await kit.OrderAsync(id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)file, aBefore.ShipmentSetAt },
                "kargolanmış dosyada bağ kalır");
        (await kit.ShipmentAsync(file)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Shipped, fileBefore.Version });
        (await RunnerSeed.LoadStepAsync(kit, stepId)).State.Should().Be(PaymentShipmentStepState.Closed);
        var events = await RunnerSeed.EventsAsync(kit, stepId);
        CountOf(events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentKeptShipped).Subject)
            .Should().Be((file, 2));
        events.Should().NotContain(e => e.Action == BankDecisionActions.ShipmentUnbound);

        using var scope = _factory.Services.CreateScope();
        var read = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(kit.LicenseId,
            Guid.ParseExact(customer, "N"), 0m, DateTimeOffset.UtcNow, CancellationToken.None);
        read.Rows.Single(r => r.RecordId == record).Should().BeEquivalentTo(new { Remaining = (decimal?)200m, PaidLooking = false },
            "okuyucu Closed adımın bağını saymaz: isteğin kalanı açık görünür");
    }

    /// <summary>
    /// Hiç bağlanmamış adım doğrudan <c>Closed</c> (§4.6.5): devri bekleyen (canlı yayının) seçimi ve saklanan kararı (decide'ın
    /// <c>hold</c>'u, dosyaya yazılmamış) düşer: karar boşalır, satır silinmez ama yayın devredilince de bağlanmaz (adım kapalı).
    /// Dosyaya yazım, kararın geri çevrilmesi ve bağ olayı yok; yanıtta karar durmuyor (saklı karar sayılmaz, Karar 13).
    /// </summary>
    [Fact]
    public async Task Hic_baglanmamis_adim_dogrudan_Closed_saklanan_karar_ve_secim_duser()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var waiting = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(waiting.Id, 100m)]);
        await DecideAsync(kit, stepId, PaymentShipmentStepDecision.Hold, target: null, DateTimeOffset.UtcNow.AddMinutes(-5),
            PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Waiting, "ön koşul: devir bekliyor");

        (await RevertStepsAsync(kit, payment)).Should().Be(new RevertEffects(false, false, false), "saklı karar sayılmaz");
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Closed);

        var closed = await RunnerSeed.LoadStepAsync(kit, stepId);
        (closed.State, closed.Decision, closed.Reason).Should().Be((PaymentShipmentStepState.Closed,
            (PaymentShipmentStepDecision?)null, (PaymentShipmentStepReason?)null), "saklanan karar düşer");
        closed.Orders.Should().ContainSingle("satır silinmez").Which.BoundShipmentId.Should().BeNull();
        (await kit.ShipmentsOfAsync(customer)).Should().BeEmpty("dosya açılmaz");
        (await RunnerSeed.EventsAsync(kit, stepId)).Should().NotContain(e =>
            e.Action == BankDecisionActions.ShipmentUnbound || e.Action == BankDecisionActions.ShipmentBondMoved
            || e.Action == BankDecisionActions.ShipmentKeptShipped || e.Action == BankDecisionActions.ShipmentDecisionReverted);

        await RunnerSeed.ReleaseAsync(kit, live);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Skipped);
        (await kit.OrderAsync(waiting.Id)).ShipmentId.Should().BeNull("devri bekleyen seçim düştü: devirde de bağlanmaz");
    }

    /// <summary>
    /// <c>PaidPrice</c> (Karar 15): çözülen siparişte <c>PaidPrice</c> yalnız adımın yazdığıysa (<c>PriceSetAt == BoundSetAt</c> ∧
    /// <c>PaidPrice == PriceAtApproval</c>; devredilen bağda zincirin ilk adımının onay fiyatı da sayılır, kontrolcü kararı 3:
    /// <see cref="Devredilen_bagin_cozulmesinde_ilk_adimin_yazdigi_odenen_fiyat_silinir"/>) silinir ve <c>PriceSetAt</c> çözmenin
    /// anını alır. Önceden dolu <c>PaidPrice</c>, sonradan fiyat damgası basılmış ya da sonradan değiştirilmiş ödenen fiyat kalır
    /// (başka adımda aynı bağı taşıyan satır yok); fiyatı değişmemiş siparişe yazılmamıştı, yazılmaz.
    /// </summary>
    [Fact]
    public async Task PaidPrice_yalniz_adimin_yazdigi_ise_silinir_PriceSetAt_cozme_ani()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var earlier = Kit.StartedAt.AddHours(1);
        var written = await RunnerSeed.OrderAsync(kit, session, customer, 120m);
        var preset = await RunnerSeed.OrderAsync(kit, session, customer, 130m, o =>
        {
            o.PaidPrice = 90m;
            o.PriceSetAt = earlier;
        });
        var unchanged = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var restamped = await RunnerSeed.OrderAsync(kit, session, customer, 120m);
        var repaid = await RunnerSeed.OrderAsync(kit, session, customer, 120m);
        var payment = await RunnerSeed.PaymentAsync(kit, 500m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer,
            new[] { written, preset, unchanged, restamped, repaid }.Select(o => new RunnerSeed.Row(o.Id, 100m)));
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, "ön koşul");
        var boundAt = (await kit.OrderAsync(written.Id)).ShipmentSetAt!.Value;
        (await kit.OrderAsync(written.Id)).Should().BeEquivalentTo(new { PaidPrice = (decimal?)100m, PriceSetAt = (DateTimeOffset?)boundAt },
            "ön koşul: koşucu onay fiyatını yazdı");
        var restampedAt = boundAt.AddSeconds(30);
        await kit.WithDbAsync(async db =>
        {
            (await db.Orders.SingleAsync(o => o.Id == restamped.Id)).PriceSetAt = restampedAt;
            (await db.Orders.SingleAsync(o => o.Id == repaid.Id)).PaidPrice = 95m;
        });

        await RevertStepsAsync(kit, payment);
        var before = DateTimeOffset.UtcNow;
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Closed);
        var after = DateTimeOffset.UtcNow;

        var cleared = await kit.OrderAsync(written.Id);
        cleared.PaidPrice.Should().BeNull("adımın yazdığı ödenen fiyat silinir");
        cleared.PriceSetAt.Should().NotBeNull().And.BeOnOrAfter(before).And.BeOnOrBefore(after, "birim damgası çözme anını alır");
        (await kit.OrderAsync(preset.Id)).Should().BeEquivalentTo(new { PaidPrice = (decimal?)90m, PriceSetAt = (DateTimeOffset?)earlier },
            "önceden dolu PaidPrice kalır");
        (await kit.OrderAsync(unchanged.Id)).Should().BeEquivalentTo(new { PaidPrice = (decimal?)null, PriceSetAt = (DateTimeOffset?)null });
        (await kit.OrderAsync(restamped.Id)).Should().BeEquivalentTo(
            new { PaidPrice = (decimal?)100m, PriceSetAt = (DateTimeOffset?)restampedAt }, "sonradan damga basılmış: kalır");
        (await kit.OrderAsync(repaid.Id)).Should().BeEquivalentTo(
            new { PaidPrice = (decimal?)95m, PriceSetAt = (DateTimeOffset?)boundAt }, "ödenen fiyat sonradan değişmiş: kalır");
        foreach (var order in new[] { written, preset, unchanged, restamped, repaid })
            (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("hepsinin bağı çözülür");
    }

    /// <summary>
    /// Devredilen bağın çözülmesinde ödenen fiyat (kontrolcü kararı 3, Karar 15'e ek; Görev 8 karşı denetiminin bulgu 2'si): A (onay
    /// fiyatı 100) iki siparişi fiyat 120'deyken bağlar: <c>PaidPrice</c> 100, <c>PriceSetAt</c> bağ anı. Birinin fiyat damgası sonra
    /// yeniden basılır (push). B aynı siparişleri bağsız, <c>Excluded</c> olmayan satırlarında onay fiyatı 120 ile taşır. A geri alınınca
    /// bağ B'nin satırlarına geçer (Karar 14, <c>ShipmentBondMoved</c>; devrin kaynak satırı bağ alanlarını korur), siparişler değişmez.
    /// B geri alınınca bağ çözülür: B'nin onay fiyatı (120) <c>PaidPrice</c>'a eşit değil, ama ödenen fiyatı aynı bağı (sipariş, dosya,
    /// bağ anı) taşıyan zincirin ilk satırı (A'nın, <c>Closed</c>) yazdı: <c>PaidPrice</c> silinir, <c>PriceSetAt</c> çözme anı.
    /// Silinmeseydi ödemesiz ve bağsız siparişte bayat 100 kalır, sonraki fiyat düzeltmesinin "ödendi, fark" hesabı onu kullanırdı.
    /// Damgası yeniden basılmış siparişin <c>PaidPrice</c>'ı zincirde de kalır (<c>PriceSetAt == BoundSetAt</c> koşulu düşmez).
    /// </summary>
    [Fact]
    public async Task Devredilen_bagin_cozulmesinde_ilk_adimin_yazdigi_odenen_fiyat_silinir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var written = await RunnerSeed.OrderAsync(kit, session, customer, 120m);
        var restamped = await RunnerSeed.OrderAsync(kit, session, customer, 120m);
        var firstPayment = await RunnerSeed.PaymentAsync(kit, 200m);
        var first = await RunnerSeed.StepAsync(kit, firstPayment, customer, [new(written.Id, 100m), new(restamped.Id, 100m)]);
        (await RunAsync(first)).Should().Be(StepRunOutcome.Bound, "ön koşul: A bağladı");
        var bond = await kit.OrderAsync(written.Id);
        (bond.PaidPrice, bond.PriceSetAt).Should().Be(((decimal?)100m, bond.ShipmentSetAt),
            "ön koşul: A onay fiyatını ödenen fiyat olarak yazdı, damga bağ anı");
        var file = bond.ShipmentId!.Value;
        var restampedAt = bond.ShipmentSetAt!.Value.AddSeconds(30);
        await kit.WithDbAsync(async db => (await db.Orders.SingleAsync(o => o.Id == restamped.Id)).PriceSetAt = restampedAt);
        var secondPayment = await RunnerSeed.PaymentAsync(kit, 240m);
        var second = await RunnerSeed.StepAsync(kit, secondPayment, customer, [new(written.Id, 120m), new(restamped.Id, 120m)]);

        await RevertStepsAsync(kit, firstPayment);
        (await RunAsync(first)).Should().Be(StepRunOutcome.Closed);

        (await kit.OrderAsync(written.Id)).Should().BeEquivalentTo(new
        {
            ShipmentId = (Guid?)file, bond.ShipmentSetAt, PaidPrice = (decimal?)100m, bond.PriceSetAt,
        }, "bağ çözülmez, B'ye devredilir: sipariş değişmez");
        MovedOf((await RunnerSeed.EventsAsync(kit, first)).Single(e => e.Action == BankDecisionActions.ShipmentBondMoved))
            .Should().Be((file, second, 2));
        (await RunnerSeed.LoadStepAsync(kit, second)).Orders.Should().OnlyContain(o =>
                o.BoundShipmentId == file && o.BoundSetAt == bond.ShipmentSetAt && o.PriceAtApproval == 120m,
            "ön koşul: bağ B'nin satırlarına geçti; B'nin onay fiyatı ödenen fiyattan farklı");

        await RevertStepsAsync(kit, secondPayment);
        var before = DateTimeOffset.UtcNow;
        (await RunAsync(second)).Should().Be(StepRunOutcome.Closed);
        var after = DateTimeOffset.UtcNow;

        var cleared = await kit.OrderAsync(written.Id);
        cleared.ShipmentId.Should().BeNull("devredilen bağ çözülür");
        cleared.PaidPrice.Should().BeNull("ödenen fiyatı zincirin ilk adımı (A) yazdı: bağla birlikte silinir");
        cleared.PriceSetAt.Should().Be(cleared.ShipmentSetAt, "birim damgası çözme anını alır")
            .And.BeOnOrAfter(before).And.BeOnOrBefore(after);
        (await kit.OrderAsync(restamped.Id)).Should().BeEquivalentTo(new
        {
            ShipmentId = (Guid?)null, PaidPrice = (decimal?)100m, PriceSetAt = (DateTimeOffset?)restampedAt,
        }, "damgası sonradan basılmış: zincirde de kalır");
        CountOf((await RunnerSeed.EventsAsync(kit, second)).Single(e => e.Action == BankDecisionActions.ShipmentUnbound))
            .Should().Be((file, 2));
    }

    /// <summary>
    /// Kart seçiminin bağı (§4.6.5, §4.6.2): <c>decide</c>'ın kartta seçilip bağladığı satırlar adımın satırlarında durur, kayıtsız
    /// (<c>RecordId</c> boş) olan dahil aynı kuralla çözülür; satır silinmez (<c>RecordId</c>'si boş kalır).
    /// </summary>
    [Fact]
    public async Task Kart_seciminin_bagi_bos_RecordIdli_satir_dahil_cozulur_satir_silinmez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var requested = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var picked = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [requested], fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        var payment = await RunnerSeed.PaymentAsync(kit, 200m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(requested.Id, 100m, record), new(picked.Id, 100m)]);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, "ön koşul: kart satırı dahil bağlı");
        var file = (await kit.OrderAsync(picked.Id)).ShipmentId!.Value;

        await RevertStepsAsync(kit, payment);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Closed);

        (await kit.OrderAsync(requested.Id)).ShipmentId.Should().BeNull();
        (await kit.OrderAsync(picked.Id)).ShipmentId.Should().BeNull("kayıtsız kart satırının bağı da çözülür");
        var rows = (await RunnerSeed.LoadStepAsync(kit, stepId)).Orders;
        rows.Should().HaveCount(2, "satır silinmez");
        rows.Single(o => o.OrderId == picked.Id).RecordId.Should().BeNull();
        CountOf((await RunnerSeed.EventsAsync(kit, stepId)).Single(e => e.Action == BankDecisionActions.ShipmentUnbound))
            .Should().Be((file, 2));
    }

    /// <summary>
    /// Mod Off (§4.6.1-7, Karar 17 c): geri alınan adım <c>Reverting</c>/<c>ModeOff</c> ile bekler (bekleyen sayılır), sıradaki deneme
    /// 4 dk sonra (5 dakikalık iş onu her tıkta yeniden seçmez), jeton + 1. Kararın geri çevrilmesi de bekler: dosya yazılmaz, bağ
    /// kalır, olay yok. Mod On'a dönünce bağ çözülür, karar geri çevrilir, adım <c>Closed</c>.
    /// </summary>
    [Fact]
    public async Task Mod_Offta_Reverting_ModeOff_bekler()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var bound = await BoundAsync(kit, customer, session, PaymentShipmentStepDecision.Hold, 100m);
        (await kit.ShipmentAsync(bound.File)).Status.Should().Be(ShipmentStatus.Held, "ön koşul: saklı hold devirde uygulandı");
        await RevertStepsAsync(kit, bound.Payment);
        var reverting = await RunnerSeed.LoadStepAsync(kit, bound.Step);
        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);
        var fileBefore = await kit.ShipmentAsync(bound.File);

        var before = DateTimeOffset.UtcNow;
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.ModeOff);
        var after = DateTimeOffset.UtcNow;

        var waiting = await RunnerSeed.LoadStepAsync(kit, bound.Step);
        (waiting.State, waiting.Reason, waiting.Version).Should().Be((PaymentShipmentStepState.Reverting,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.ModeOff, reverting.Version + 1));
        waiting.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.RetryDelay)
            .And.BeAfter(DateTimeOffset.UtcNow, "vadesi ileri alındı: iş onu her 5 dakikada yeniden seçmez");
        PaymentShipmentStepRules.IsPending(waiting).Should().BeTrue("Reverting + ModeOff bekleyen sayılır (§4.6.3)");
        (await kit.ShipmentAsync(bound.File)).Should().BeEquivalentTo(new
        {
            fileBefore.Status, fileBefore.HeldAt, fileBefore.CommandedAt, fileBefore.Version,
        }, "kararın geri çevrilmesi de bekler");
        (await kit.OrderAsync(bound.Orders[0])).ShipmentId.Should().Be(bound.File, "mod Off'ta çözülmez");
        (await RunnerSeed.EventsAsync(kit, bound.Step)).Should().NotContain(e =>
            e.Action == BankDecisionActions.ShipmentDecisionReverted || e.Action == BankDecisionActions.ShipmentUnbound);

        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.On);
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Closed);

        (await kit.ShipmentAsync(bound.File)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, HeldAt = (DateTimeOffset?)null },
            "mod On'a dönünce karar geri çevrilir");
        (await kit.OrderAsync(bound.Orders[0])).ShipmentId.Should().BeNull();
        var closed = await RunnerSeed.LoadStepAsync(kit, bound.Step);
        (closed.State, closed.Reason).Should().Be((PaymentShipmentStepState.Closed, (PaymentShipmentStepReason?)null));
    }

    /// <summary>
    /// Hareketi silinmiş onayın adımı da çözülür (S3b Görev 13'ün yolu; tasarım §11.2, §13): banka hareketi (saklama, hesap reddi,
    /// "Kaldır ve sil") karar satırıyla silinmiş, ödeme kalmış; geri alma karar servisinin hareketsiz ödeme yolundan adımı
    /// <c>Reverting</c> yapar, koşucu hareket okumadan (adım ve ödemenin Id'siyle) bağı çözer, adım <c>Closed</c>.
    /// </summary>
    [Fact]
    public async Task Hareketi_silinmis_onayin_adimi_da_cozulur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var canonical = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        var customer = canonical.ToString("N");
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var txId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        var approvedAt = DateTimeOffset.UtcNow.AddHours(-2);
        await kit.WithDbAsync(db =>
        {
            db.Payments.Add(new Payment
            {
                Id = paymentId, LicenseId = kit.LicenseId, Amount = 100m, PaidAt = approvedAt.AddHours(-1),
                ReferansNo = $"bank:{txId:N}:1", Status = PaymentStatus.Approved, Source = PaymentSource.Bank,
                ApprovalSource = PaymentApprovalSource.BankHuman, ApprovedAt = approvedAt, BankTransactionId = txId,
                WpfCustomerId = canonical, CreatedAt = approvedAt, UpdatedAt = approvedAt,
            });
            return Task.CompletedTask;
        });
        var stepId = await RunnerSeed.StepAsync(kit, paymentId, customer, [new(order.Id, 100m)]);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, "ön koşul");
        (await kit.ReadDbAsync(db => db.BankTransactions.AnyAsync(t => t.Id == txId))).Should().BeFalse("ön koşul: hareket silinmiş");

        BankRevertReply reply;
        using (var scope = _factory.Services.CreateScope())
            reply = await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().RevertAsync(kit.LicenseId, txId,
                BankRevertReason.WrongCustomer, revision: null, Guid.NewGuid(),
                new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), DataDestruction.AdminActor,
                CancellationToken.None);
        (reply.Kind, reply.Decision, reply.PaymentStatus).Should().Be(
            (BankDecisionReplyKind.Ok, (PaymentMatchDecision?)null, (PaymentStatus?)PaymentStatus.Rejected), "hareketsiz ödeme yolu");
        (await RunnerSeed.LoadStepAsync(kit, stepId)).State.Should().Be(PaymentShipmentStepState.Reverting);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Closed, "koşucu hareket okumaz");

        (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull();
    }

    /// <summary>
    /// Kararın dosyası önceki hâline döner (soru 8 = 2, Karar 17 b-c): dosya kargolanmamış ve <c>Status</c> + <c>CommandedAt</c>'i
    /// kararın bıraktığı hâlde ise koşucu onu en eski çözülen etkinin <c>before</c>'una çeker (<c>Status</c>, <c>HeldAt</c>; önceki
    /// <c>CommandedAt</c>, boşsa geri çevirmenin anı), sürüm artar; olay <c>ShipmentDecisionReverted {files:[{id, outcome, status}]}</c>
    /// (yalnız durumu bir etkiyle değişmiş dosyalar), commit'ten sonra <c>ShipmentStatusChanged</c> etiketi; yanıtın
    /// <c>shipmentDecisionKept</c>'i yanlış. Vakalar: decide <c>hold</c> (PC'ler çeker, dosyaya yazım yok) ⇒ <c>Pending</c>,
    /// <c>HeldAt</c> boş; çözmeyle boşalan dosya <c>Pending</c> kalır, silinmez; <c>Held</c>'den <c>recipient-pays</c> ⇒ <c>Held</c>,
    /// <c>HeldAt</c> korunur; U12: müşterinin öbür açık dosyası da döner, kararla durumu değişmemiş <c>Held</c> dosyanın <c>Status</c>
    /// ve <c>HeldAt</c>'i aynı (damgası önceki değerine ya da geri çevirmenin anına); bağlamasız seçimsiz karar (Karar 23: kümesi öbür
    /// adımın bağıyla bağlı ikinci ödemenin <c>hold</c>'u) ⇒ dosya <c>Pending</c>, öbür adımın bağı durur; bağ kapsayan adıma
    /// devredilse de dosya döner (dosya kuralı bağdan bağımsız); araya giren fiyat ve iptal türetmesi (komut damgası basmaz) dönüşü
    /// engellemez.
    /// </summary>
    [Theory]
    [InlineData("hold")]
    [InlineData("held-recipient-pays")]
    [InlineData("u12")]
    [InlineData("baglamasiz")]
    [InlineData("devir")]
    [InlineData("fiyat-iptal")]
    public async Task Geri_almada_kararin_dosyasi_onceki_hale_doner(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var (customer, conversation) = await RunnerSeed.LabelRuleAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var bound = await BoundAsync(kit, customer, session, null, 100m, 100m);
        var boundAt = (await kit.ShipmentAsync(bound.File)).CommandedAt;
        boundAt.Should().Be((await kit.OrderAsync(bound.Orders[0])).ShipmentSetAt, "ön koşul: bağ dosyaya komut damgası bastı");
        var reverted = bound;
        Guid? sibling = null;
        Guid? heldSibling = null;
        var heldSiblingAt = Kit.StartedAt.AddHours(2);
        DateTimeOffset? earlierHeldAt = null;
        DateTimeOffset? earlierCommandedAt = null;
        Guid? coveringStep = null;
        DateTimeOffset decidedAt;
        switch (vaka)
        {
            case "held-recipient-pays":
                var held = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), bound.File, "hold",
                    (await kit.ShipmentAsync(bound.File)).Version));
                held.StatusCode.Should().Be(HttpStatusCode.OK, await held.Content.ReadAsStringAsync());
                var heldFile = await kit.ShipmentAsync(bound.File);
                (earlierHeldAt, earlierCommandedAt) = (heldFile.HeldAt, heldFile.CommandedAt);
                decidedAt = DateTimeOffset.UtcNow;
                await DecideAsync(kit, bound.Step, PaymentShipmentStepDecision.RecipientPays, bound.File, decidedAt, flagBefore: true);
                break;
            case "u12":
                sibling = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, Kit.StartedAt.AddHours(1));
                heldSibling = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Held, Kit.StartedAt.AddHours(1), heldSiblingAt);
                decidedAt = DateTimeOffset.UtcNow;
                await DecideAsync(kit, bound.Step, PaymentShipmentStepDecision.Hold, bound.File, decidedAt);
                break;
            case "baglamasiz":
                // İkinci ödemenin seçimsiz kararı: kümesi öbür adımın bağıyla bağlı, bağlama yok, karar o dosyaya (Karar 23).
                var second = await RunnerSeed.PaymentAsync(kit, 100m);
                var secondStep = await RunnerSeed.StepAsync(kit, second, customer, bound.Orders.Select(o => new RunnerSeed.Row(o, 100m)),
                    s => Ask(s, PaymentShipmentStepReason.Shortage));
                decidedAt = DateTimeOffset.UtcNow;
                await DecideAsync(kit, secondStep, PaymentShipmentStepDecision.Hold, bound.File, decidedAt);
                reverted = new BoundStep(secondStep, second, bound.File, bound.Orders);
                break;
            case "devir":
                coveringStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
                    bound.Orders.Select(o => new RunnerSeed.Row(o, 100m)), s => Ask(s, PaymentShipmentStepReason.OrdersChanged));
                decidedAt = DateTimeOffset.UtcNow;
                await DecideAsync(kit, bound.Step, PaymentShipmentStepDecision.Hold, bound.File, decidedAt);
                break;
            default:
                decidedAt = DateTimeOffset.UtcNow;
                await DecideAsync(kit, bound.Step, PaymentShipmentStepDecision.Hold, bound.File, decidedAt);
                break;
        }
        if (vaka == "fiyat-iptal")
        {
            var priced = await kit.SendAsync(kit.SetCodePrice(Guid.NewGuid(), session, "A1", 150m,
                [await kit.OrderAsync(bound.Orders[0]), await kit.OrderAsync(bound.Orders[1])]));
            priced.StatusCode.Should().Be(HttpStatusCode.OK, await priced.Content.ReadAsStringAsync());
            var cancelled = await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "customer", await kit.OrderAsync(bound.Orders[1])));
            cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await cancelled.Content.ReadAsStringAsync());
            (await kit.ShipmentAsync(bound.File)).Should().BeEquivalentTo(new
            {
                Status = ShipmentStatus.Held, CommandedAt = (DateTimeOffset?)decidedAt, CumulativeAmount = 150m,
            }, "ön koşul: fiyat ve iptal dosyayı türetti, komut damgası basmadı");
        }
        var fileBefore = await kit.ShipmentAsync(bound.File);
        await ClearLabelsAsync(kit, conversation);

        (await RevertStepsAsync(kit, reverted.Payment)).ShipmentDecisionKept.Should().BeFalse($"{vaka}: karar geri dönecek");
        var before = DateTimeOffset.UtcNow;
        (await RunAsync(reverted.Step)).Should().Be(StepRunOutcome.Closed, vaka);
        var after = DateTimeOffset.UtcNow;

        var file = await kit.ShipmentAsync(bound.File);
        file.Version.Should().BeGreaterThan(fileBefore.Version, $"{vaka}: dosya yazıldı");
        var expected = vaka == "held-recipient-pays"
            ? new { Status = ShipmentStatus.Held, HeldAt = earlierHeldAt, CommandedAt = earlierCommandedAt }
            : new { Status = ShipmentStatus.Pending, HeldAt = (DateTimeOffset?)null, CommandedAt = (DateTimeOffset?)boundAt };
        file.Should().BeEquivalentTo(expected, $"{vaka}: önceki hâl (komut damgası önceki değer)");
        var events = await RunnerSeed.EventsAsync(kit, reverted.Step);
        var files = RevertedFilesOf(events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentDecisionReverted)
            .Subject);
        var restored = vaka == "held-recipient-pays" ? "held" : "pending";
        if (vaka == "u12")
        {
            files.Should().BeEquivalentTo(new[] { (bound.File, "restored", (string?)"pending"), (sibling!.Value, "restored", (string?)"pending") },
                "durumu bir etkiyle değişmiş dosyalar");
            (await kit.ShipmentAsync(sibling!.Value)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, HeldAt = (DateTimeOffset?)null });
            var untouchedHeld = await kit.ShipmentAsync(heldSibling!.Value);
            (untouchedHeld.Status, untouchedHeld.HeldAt).Should().Be((ShipmentStatus.Held, (DateTimeOffset?)heldSiblingAt),
                "kararla durumu değişmemiş Held dosya aynı kalır");
            untouchedHeld.CommandedAt.Should().NotBeNull("damga düşmez: önceki değer boştu, geri çevirmenin anı")
                .And.BeOnOrAfter(before).And.BeOnOrBefore(after);
        }
        else
            files.Should().Equal([(bound.File, "restored", restored)], vaka);

        (await kit.ReadDbAsync(db => db.WaConversationLabels.CountAsync(x => x.ConversationId == conversation)))
            .Should().Be(1, $"{vaka}: durum değişti, commit sonrası ShipmentStatusChanged");
        switch (vaka)
        {
            case "baglamasiz":
                foreach (var id in bound.Orders)
                    (await kit.OrderAsync(id)).ShipmentId.Should().Be(bound.File, "öbür adımın bağı durur");
                (await RunnerSeed.LoadStepAsync(kit, bound.Step)).State.Should().Be(PaymentShipmentStepState.Bound);
                break;
            case "devir":
                foreach (var id in bound.Orders)
                    (await kit.OrderAsync(id)).ShipmentId.Should().Be(bound.File, "bağ kapsayan adıma devredildi");
                MovedOf(events.Single(e => e.Action == BankDecisionActions.ShipmentBondMoved))
                    .Should().Be((bound.File, coveringStep!.Value, 2));
                break;
            default:
                foreach (var id in bound.Orders)
                    (await kit.OrderAsync(id)).ShipmentId.Should().BeNull();
                (await kit.ShipmentsOfAsync(customer)).Should().Contain(s => s.Id == bound.File && s.CumulativeAmount == 0m,
                    "çözmeyle boşalan dosya silinmez, Pending kalır");
                break;
        }
    }

    /// <summary>
    /// Dokunulmuş ya da kargolanmış dosyada karar kalır (Karar 17 b, 16): kararın bıraktığı hâlden sonra dosyaya kurulan her komut
    /// damgası ve mod Off push'unun değiştirdiği durum kararı durdurur: dosyaya dokunulmaz, olayın sonucu <c>kept</c>, yanıtın
    /// <c>shipmentDecisionKept</c>'i doğru. Vakalar: WPF <c>shipment-decision</c> (aynı türden <c>hold</c> ya da <c>recipient-pays</c>);
    /// "Elle gir" ya da başka ödemenin koşucusu bekletilmiş dosyaya bağlar; mod Off push'u durumu değiştirir. Karardan sonra
    /// <c>ship-now</c> ⇒ sonuç <c>shipped</c>, kept ve shipped doğru, bağ kalır. Mod Off'ta durumu aynı yeniden push (<c>HeldAt</c>
    /// saniyeye yuvarlı, damga yok) dönüşü engellemez: <c>HeldAt</c> ölçüt değildir.
    /// </summary>
    [Theory]
    [InlineData("ayni-tur-hold")]
    [InlineData("recipient-pays")]
    [InlineData("elle-gir")]
    [InlineData("baska-odeme-kosucusu")]
    [InlineData("mod-off-push")]
    [InlineData("ship-now")]
    [InlineData("mod-off-ayni-push")]
    public async Task Geri_almada_dokunulmus_ya_da_kargolanmis_dosyada_karar_kalir(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var bound = await BoundAsync(kit, customer, session, PaymentShipmentStepDecision.Hold, 100m);
        var decidedFile = await kit.ShipmentAsync(bound.File);
        decidedFile.Status.Should().Be(ShipmentStatus.Held, "ön koşul: saklı hold devirde uygulandı (ShipmentDecisionApplied)");
        Order? added = null;
        switch (vaka)
        {
            case "ayni-tur-hold" or "recipient-pays" or "ship-now":
                var wire = vaka == "ayni-tur-hold" ? "hold" : vaka;
                var decided = await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), bound.File, wire, decidedFile.Version));
                decided.StatusCode.Should().Be(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
                break;
            case "elle-gir":
                added = await RunnerSeed.OrderAsync(kit, session, customer, 50m);
                var attach = await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [added]));
                attach.StatusCode.Should().Be(HttpStatusCode.OK, await attach.Content.ReadAsStringAsync());
                break;
            case "baska-odeme-kosucusu":
                added = await RunnerSeed.OrderAsync(kit, session, customer, 50m);
                var otherStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 50m), customer,
                    [new(added.Id, 50m)]);
                (await RunAsync(otherStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: başka ödemenin koşucusu bağladı");
                break;
            case "mod-off-push" or "mod-off-ayni-push":
                await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);
                await kit.WithDbAsync(async db =>
                {
                    // Mod Off push'unun WPF yetkili dalı (LicensesShipmentsSyncController): durum, HeldAt (WPF'in saniyelik değeri),
                    // sürüm; komut damgası basmaz.
                    var pushed = await db.Shipments.SingleAsync(s => s.Id == bound.File);
                    var heldAt = pushed.HeldAt!.Value;
                    pushed.Status = vaka == "mod-off-push" ? ShipmentStatus.RecipientPays : ShipmentStatus.Held;
                    pushed.HeldAt = new DateTimeOffset(heldAt.Ticks - heldAt.Ticks % TimeSpan.TicksPerSecond, heldAt.Offset);
                    pushed.UpdatedAt = DateTimeOffset.UtcNow;
                    pushed.Version++;
                });
                await RunnerSeed.SetModeAsync(kit, SalesSyncMode.On);
                break;
        }
        if (added is not null)
            (await kit.OrderAsync(added.Id)).ShipmentId.Should().Be(bound.File, "ön koşul: bekletilmiş dosyaya bağlandı");
        var touched = await kit.ShipmentAsync(bound.File);
        var kept = vaka != "mod-off-ayni-push";
        var shipped = vaka == "ship-now";

        (await RevertStepsAsync(kit, bound.Payment)).Should().Be(new RevertEffects(kept, shipped, false), vaka);
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Closed, vaka);

        var file = await kit.ShipmentAsync(bound.File);
        var files = RevertedFilesOf((await RunnerSeed.EventsAsync(kit, bound.Step))
            .Single(e => e.Action == BankDecisionActions.ShipmentDecisionReverted));
        if (!kept)
        {
            file.Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, HeldAt = (DateTimeOffset?)null },
                "HeldAt ölçüt değil: durumu aynı yeniden push dönüşü engellemez");
            files.Should().Equal([(bound.File, "restored", "pending")]);
            return;
        }

        (file.Status, file.HeldAt, file.CommandedAt).Should().Be((touched.Status, touched.HeldAt, touched.CommandedAt),
            $"{vaka}: dosyaya dokunulmaz, karar kalır");
        files.Should().Equal([(bound.File, shipped ? "shipped" : "kept", ShipmentDecisionEffects.StatusCode(touched.Status))], vaka);
        (await kit.OrderAsync(bound.Orders[0])).ShipmentId.Should().Be(shipped ? bound.File : null,
            shipped ? "kargolanmış dosyada bağ kalır" : "adımın bağı yine çözülür");
        if (added is not null)
            (await kit.OrderAsync(added.Id)).ShipmentId.Should().Be(bound.File, "başkasının bağı korunur");
    }

    /// <summary>
    /// Aynı adımın iki kararı yeniden eskiye geri alınır (Karar 17 b): koşucu (c) saklı <c>recipient-pays</c>'i uyguladı (T1,
    /// <c>ShipmentDecisionApplied</c>), sonra Karar 21 (b)'nin sorusunda decide <c>hold</c> (T2, <c>ShipmentDecided</c>), aynı dosya ⇒
    /// <c>Held</c> → <c>RecipientPays</c> → <c>Pending</c>, olayda dosya bir kez <c>restored</c>. Adımın kendi <c>normal</c> kararıyla
    /// bekletilmiş dosyasına bağlaması (yalnız komut damgası) zinciri koparmaz: dosya <c>Pending</c>'e döner, iki bağ çözülür.
    /// </summary>
    [Fact]
    public async Task Ayni_adimin_iki_karari_yeniden_eskiye_geri_alinir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = RunnerSeed.NewCustomer();
        var bound = await BoundAsync(kit, customer, session, PaymentShipmentStepDecision.RecipientPays, 100m);
        (await kit.ShipmentAsync(bound.File)).Status.Should().Be(ShipmentStatus.RecipientPays, "ön koşul: T1");
        await DecideAsync(kit, bound.Step, PaymentShipmentStepDecision.Hold, bound.File, DateTimeOffset.UtcNow);
        (await kit.ShipmentAsync(bound.File)).Status.Should().Be(ShipmentStatus.Held, "ön koşul: T2");

        (await RevertStepsAsync(kit, bound.Payment)).ShipmentDecisionKept.Should().BeFalse();
        var before = DateTimeOffset.UtcNow;
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Closed);
        var after = DateTimeOffset.UtcNow;

        var file = await kit.ShipmentAsync(bound.File);
        (file.Status, file.HeldAt).Should().Be((ShipmentStatus.Pending, (DateTimeOffset?)null), "iki karar yeniden eskiye çözüldü");
        file.CommandedAt.Should().NotBeNull("damga düşmez: dosyayı koşucunun bağı açtı, önceki değer boş")
            .And.BeOnOrAfter(before).And.BeOnOrBefore(after);
        RevertedFilesOf((await RunnerSeed.EventsAsync(kit, bound.Step))
                .Single(e => e.Action == BankDecisionActions.ShipmentDecisionReverted))
            .Should().Equal([(bound.File, "restored", "pending")], "dosya bir kez");

        var other = RunnerSeed.NewCustomer();
        var held = await BoundAsync(kit, other, session, PaymentShipmentStepDecision.Hold, 100m);
        var later = await RunnerSeed.OrderAsync(kit, session, other, 100m);
        await DecideAsync(kit, held.Step, PaymentShipmentStepDecision.Normal, held.File, DateTimeOffset.UtcNow, bind: [later.Id]);
        (await kit.ShipmentAsync(held.File)).Status.Should().Be(ShipmentStatus.Held, "ön koşul: normal bağlama durumu değiştirmez");

        (await RevertStepsAsync(kit, held.Payment)).ShipmentDecisionKept.Should().BeFalse("kendi damgası zinciri koparmaz");
        (await RunAsync(held.Step)).Should().Be(StepRunOutcome.Closed);

        (await kit.ShipmentAsync(held.File)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, HeldAt = (DateTimeOffset?)null });
        foreach (var id in held.Orders.Append(later.Id))
            (await kit.OrderAsync(id)).ShipmentId.Should().BeNull("adımın iki bağı da çözülür");
    }

    /// <summary>
    /// Aynı dosyada iki geri alınan onayın kararı (Karar 17 c, belgeli kalıntı): S1 <c>hold</c> (T1), S2 bağlamasız
    /// <c>recipient-pays</c> (T2). Önce S1 geri alınırsa S2'nin kararı S1'inkini durdurmuştur: dosyaya dokunulmaz (<c>kept</c>), bağ
    /// S2'ye geçer; sonra S2 geri alınınca dosya S1'in (geri alınmış) kararının hâline, <c>Held</c>'e döner. Ters sırada ikisi de döner,
    /// dosya <c>Pending</c>.
    /// </summary>
    [Fact]
    public async Task Ayni_dosyada_iki_onayin_karari_once_verilen_kalir_belgeli()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        async Task<(BoundStep First, BoundStep Second, DateTimeOffset? HeldAt)> TwoDecisionsAsync()
        {
            var customer = RunnerSeed.NewCustomer();
            var first = await BoundAsync(kit, customer, session, PaymentShipmentStepDecision.Hold, 100m);
            var payment = await RunnerSeed.PaymentAsync(kit, 100m);
            var secondStep = await RunnerSeed.StepAsync(kit, payment, customer, first.Orders.Select(o => new RunnerSeed.Row(o, 100m)),
                s => Ask(s, PaymentShipmentStepReason.RecipientPays));
            var heldAt = (await kit.ShipmentAsync(first.File)).HeldAt;
            await DecideAsync(kit, secondStep, PaymentShipmentStepDecision.RecipientPays, first.File, DateTimeOffset.UtcNow,
                flagBefore: true);
            return (first, new BoundStep(secondStep, payment, first.File, first.Orders), heldAt);
        }

        var (s1, s2, heldAt) = await TwoDecisionsAsync();
        (await RevertStepsAsync(kit, s1.Payment)).ShipmentDecisionKept.Should().BeTrue("S2'nin kararı S1'inkini durdurdu");
        (await RunAsync(s1.Step)).Should().Be(StepRunOutcome.Closed);
        (await kit.ShipmentAsync(s1.File)).Status.Should().Be(ShipmentStatus.RecipientPays, "S1 önce: dosyaya dokunulmaz");
        RevertedFilesOf((await RunnerSeed.EventsAsync(kit, s1.Step)).Single(e => e.Action == BankDecisionActions.ShipmentDecisionReverted))
            .Should().Equal([(s1.File, "kept", "recipientpays")]);
        (await kit.OrderAsync(s1.Orders[0])).ShipmentId.Should().Be(s1.File, "bağ S2'ye geçti");

        (await RevertStepsAsync(kit, s2.Payment)).ShipmentDecisionKept.Should().BeFalse();
        (await RunAsync(s2.Step)).Should().Be(StepRunOutcome.Closed);
        (await kit.ShipmentAsync(s1.File)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Held, HeldAt = heldAt },
            "sonra S2: dosya S1'in (geri alınmış) kararının hâline döner (belgeli kalıntı)");
        (await kit.OrderAsync(s1.Orders[0])).ShipmentId.Should().BeNull("devredilen bağ S2 ile çözülür");

        var (r1, r2, _) = await TwoDecisionsAsync();
        await RevertStepsAsync(kit, r2.Payment);
        (await RunAsync(r2.Step)).Should().Be(StepRunOutcome.Closed);
        (await kit.ShipmentAsync(r1.File)).Status.Should().Be(ShipmentStatus.Held, "ters sıra: önce S2 döner");
        (await RevertStepsAsync(kit, r1.Payment)).ShipmentDecisionKept.Should().BeFalse();
        (await RunAsync(r1.Step)).Should().Be(StepRunOutcome.Closed);
        (await kit.ShipmentAsync(r1.File)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, HeldAt = (DateTimeOffset?)null },
            "ters sırada ikisi de döner");
    }

    /// <summary>
    /// Saklanan karar geri almada dosyaya dokunmaz (Karar 13, 17 d): <c>Waiting</c>/<c>SessionLive</c> adımda saklı
    /// <c>recipient-pays</c> (devredilen kısım bağlandı, karar devir bekliyor) ⇒ dosya yazılmaz (yalnız çözülen bağla türetilir),
    /// <c>ShipmentDecisionReverted</c> yok, <c>shipmentDecisionKept</c> yanlış; masaüstü bayrağı decide başarısında kurduğu için
    /// <c>recipientPaysFlagSet</c> doğru (bayrağın önceki değeri yanlış). Saklı <c>hold</c> ⇒ <c>recipientPaysFlagSet</c> yanlış.
    /// </summary>
    [Fact]
    public async Task Saklanan_karar_geri_almada_dosyaya_dokunmaz_bayrak_ipucu_kalir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        foreach (var (decision, flagSet) in new[]
                 {
                     (PaymentShipmentStepDecision.RecipientPays, true), (PaymentShipmentStepDecision.Hold, false),
                 })
        {
            var customer = RunnerSeed.NewCustomer();
            var handed = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
            var waiting = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
            var payment = await RunnerSeed.PaymentAsync(kit, 200m);
            var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(handed.Id, 100m), new(waiting.Id, 100m)]);
            await DecideAsync(kit, stepId, decision, target: null, DateTimeOffset.UtcNow.AddMinutes(-5),
                PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive,
                flagBefore: decision == PaymentShipmentStepDecision.RecipientPays ? false : null);
            (await RunAsync(stepId)).Should().Be(StepRunOutcome.Waiting, "ön koşul: devredilen kısım bağlandı, karar bekliyor");
            var file = (await kit.OrderAsync(handed.Id)).ShipmentId!.Value;
            var fileBefore = await kit.ShipmentAsync(file);
            fileBefore.Status.Should().Be(ShipmentStatus.Pending, "ön koşul: saklı karar uygulanmadı");

            (await RevertStepsAsync(kit, payment)).Should().Be(new RevertEffects(false, false, flagSet), decision.ToString());
            (await RunAsync(stepId)).Should().Be(StepRunOutcome.Closed);

            (await kit.ShipmentAsync(file)).Should().BeEquivalentTo(new
            {
                fileBefore.Status, fileBefore.HeldAt, fileBefore.CommandedAt,
            }, $"{decision}: saklı karar dosyaya dokunmaz");
            (await RunnerSeed.EventsAsync(kit, stepId)).Should().NotContain(
                e => e.Action == BankDecisionActions.ShipmentDecisionReverted, decision.ToString());
        }
    }

    /// <summary>
    /// Eşik yeniden sorulmaz (Karar 17 e): yanlış ödemenin bağlamadan sonra sorulan eşiğine verilen <c>hold</c> geri alınınca dosya
    /// <c>Pending</c>'e döner; öbür ödemenin <c>Bound</c> adımı <c>Bound</c> kalır (açılmaz), havuz eşikte olsa da soru doğmaz.
    /// </summary>
    [Fact]
    public async Task Geri_donen_dosyada_esik_yeniden_sorulmaz()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var right = await BoundAsync(kit, customer, session, null, 100m, 100m);
        await RunnerSeed.ShippingAsync(kit, threshold: 150m, fee: 50m);
        var wrongOrder = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var wrongPayment = await RunnerSeed.PaymentAsync(kit, 100m);
        var wrongStep = await RunnerSeed.StepAsync(kit, wrongPayment, customer, [new(wrongOrder.Id, 100m)]);
        (await RunAsync(wrongStep)).Should().Be(StepRunOutcome.NeedsDecision, "ön koşul: havuz 300 eşikte, Threshold");
        await DecideAsync(kit, wrongStep, PaymentShipmentStepDecision.Hold, right.File, DateTimeOffset.UtcNow);
        var rightBefore = await RunnerSeed.LoadStepAsync(kit, right.Step);

        await RevertStepsAsync(kit, wrongPayment);
        (await RunAsync(wrongStep)).Should().Be(StepRunOutcome.Closed);

        var file = await kit.ShipmentAsync(right.File);
        (file.Status, file.CumulativeAmount).Should().Be((ShipmentStatus.Pending, 200m), "eşik kararı döndü, havuz hâlâ eşikte");
        var rightAfter = await RunnerSeed.LoadStepAsync(kit, right.Step);
        (rightAfter.State, rightAfter.Reason, rightAfter.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, rightBefore.Version), "öbür ödemenin adımı açılmaz");
        (await RunnerSeed.EventsAsync(kit, right.Step)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentStepChanged);
        (await RunnerSeed.LoadStepAsync(kit, wrongStep)).Reason.Should().BeNull("kapanan adım eşik sormaz");
    }

    /// <summary>
    /// Birleştirmeden sonra karar aynı kilitle geri alınır (Karar 17 c): karar ile geri alma arasında kopya asıl kayda birleşir,
    /// birleştirici dosyayı asıl kayda taşır; koşucu kilidi ve dosyanın müşterisini aynı asıl kayda çözer: <c>restored</c>. Müşterisi
    /// kilidin asıl kaydına çözülmeyen dosya (savunma: sunucu dosya silmez, birleştirici asıl kayda taşır) hâlsiz sayılır:
    /// <c>kept</c>, yazım yok; yanıt kararın durduğunu söyler.
    /// </summary>
    [Fact]
    public async Task Birlestirmeden_sonra_karar_ayni_kilitle_geri_alinir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var canonical = Guid.NewGuid();
        var copy = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(copy);
        var merged = await BoundAsync(kit, copy.ToString("N"), session, PaymentShipmentStepDecision.Hold, 100m);
        await kit.WithDbAsync(async db =>
        {
            (await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == copy)).MergedIntoId = canonical;
            (await db.Shipments.SingleAsync(s => s.Id == merged.File)).CustomerId = canonical.ToString("N");
        });

        (await RevertStepsAsync(kit, merged.Payment)).ShipmentDecisionKept.Should().BeFalse("dosya kilidin asıl kaydında");
        (await RunAsync(merged.Step)).Should().Be(StepRunOutcome.Closed);
        (await kit.ShipmentAsync(merged.File)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, HeldAt = (DateTimeOffset?)null });
        RevertedFilesOf((await RunnerSeed.EventsAsync(kit, merged.Step)).Single(e => e.Action == BankDecisionActions.ShipmentDecisionReverted))
            .Should().Equal([(merged.File, "restored", "pending")]);

        var customer = RunnerSeed.NewCustomer();
        var stray = await BoundAsync(kit, customer, session, PaymentShipmentStepDecision.Hold, 100m);
        await kit.WithDbAsync(async db =>
            (await db.Shipments.SingleAsync(s => s.Id == stray.File)).CustomerId = RunnerSeed.NewCustomer());
        var strayBefore = await kit.ShipmentAsync(stray.File);

        (await RevertStepsAsync(kit, stray.Payment)).ShipmentDecisionKept.Should().BeTrue("hâlsiz dosyada karar durur");
        (await RunAsync(stray.Step)).Should().Be(StepRunOutcome.Closed);
        var file = await kit.ShipmentAsync(stray.File);
        (file.Status, file.HeldAt, file.CommandedAt).Should().Be((strayBefore.Status, strayBefore.HeldAt, strayBefore.CommandedAt),
            "asıl kaydı kilidinkine çözülmeyen dosyaya yazılmaz");
        RevertedFilesOf((await RunnerSeed.EventsAsync(kit, stray.Step)).Single(e => e.Action == BankDecisionActions.ShipmentDecisionReverted))
            .Should().Equal([(stray.File, "kept", "held")]);
    }

    /// <summary>
    /// Aynı müşteride önce <c>Reverting</c> (§4.6.1-4; plan Görev 8 Step 3): koşucu bir <c>Waiting</c> adımdan önce aynı asıl
    /// müşterinin <c>Reverting</c> adımlarını veritabanından okur (tetik yalnız yeni adımı verse, vadeleri gelmemiş olsa da) ve ayrı
    /// işlemde önce onları koşar: eski adımın bağı yeni adıma geçer, yeni adım <c>NothingToBind</c>'e düşmeden kendi bağıyla
    /// <c>Bound</c>. Eski adım bitmezse (deneme düşmesi: yarış kancası kapanışın kaydını jetonla düşürür) yeni adım o koşuda bağlamaz
    /// ve koşusu sayılır (kontrolcü kararı 2, Karar 9'a ek): deneme sayısı 1, neden değişmez, sıradaki denemesi 4 dk sonra, sonuç
    /// <see cref="StepRunOutcome.Retried"/>; eski adım bitince yeni adım bağlanır, deneme 0.
    /// </summary>
    [Fact]
    public async Task Waiting_adimdan_once_ayni_musterinin_Reverting_adimi_kosar_bitmezse_dort_dakika_bekler()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        async Task<(BoundStep Old, Guid Fresh)> ReconfirmedAsync()
        {
            var customer = RunnerSeed.NewCustomer();
            var old = await BoundAsync(kit, customer, session, null, 100m);
            await RevertStepsAsync(kit, old.Payment);
            await kit.WithDbAsync(async db =>
                (await db.PaymentShipmentSteps.SingleAsync(s => s.Id == old.Step)).NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(4));
            var fresh = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer,
                [new(old.Orders[0], 100m)]);
            return (old, fresh);
        }

        var (old, fresh) = await ReconfirmedAsync();
        (await RunAsync(fresh)).Should().Be(StepRunOutcome.Bound, "eski adım önce koştu, bağ yeni adıma geçti");
        (await RunnerSeed.LoadStepAsync(kit, old.Step)).State.Should().Be(PaymentShipmentStepState.Closed);
        var bound = await RunnerSeed.LoadStepAsync(kit, fresh);
        (bound.State, bound.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null),
            "NothingToBind'e düşmedi");
        var order = await kit.OrderAsync(old.Orders[0]);
        bound.Orders.Single().Should().BeEquivalentTo(new { BoundShipmentId = order.ShipmentId, BoundSetAt = order.ShipmentSetAt });
        order.ShipmentId.Should().Be(old.File, "bağ çözülmedi, devredildi");

        var (stuck, waiting) = await ReconfirmedAsync();
        var waitingBefore = await RunnerSeed.LoadStepAsync(kit, waiting);
        void Arm() => _factory.Hook.Once(context =>
        {
            Arm();
            return context.ChangeTracker.Entries<PaymentShipmentStep>()
                .Any(e => e.Entity.Id == stuck.Step && e.Entity.State == PaymentShipmentStepState.Closed)
                ? throw new DbUpdateConcurrencyException("Eşzamanlı yazım (test kancası).")
                : Task.CompletedTask;
        });
        Arm();
        StepRunOutcome deferred;
        DateTimeOffset before, after;
        try
        {
            before = DateTimeOffset.UtcNow;
            deferred = await RunAsync(waiting);
            after = DateTimeOffset.UtcNow;
        }
        finally
        {
            _factory.Hook.Disarm();
        }

        deferred.Should().Be(StepRunOutcome.Retried, "eski adım bitmedi: yeni adım bu koşuda bağlamaz, koşusu sayılır");
        (await RunnerSeed.LoadStepAsync(kit, stuck.Step)).Should().BeEquivalentTo(new
        {
            State = PaymentShipmentStepState.Reverting, Attempts = 1,
        }, "eski adımın denemeleri düştü, sayıldı");
        var deferredStep = await RunnerSeed.LoadStepAsync(kit, waiting);
        (deferredStep.State, deferredStep.Reason, deferredStep.Attempts, deferredStep.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, 1, waitingBefore.Version + 1),
            "ertelenen adımın koşusu sayıldı, neden değişmedi");
        deferredStep.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.RetryDelay);
        deferredStep.Orders.Single().BoundShipmentId.Should().BeNull("bağlamadı");

        (await RunAsync(waiting)).Should().Be(StepRunOutcome.Bound, "eski adım bitince yeni adım bağlanır");
        (await RunnerSeed.LoadStepAsync(kit, stuck.Step)).State.Should().Be(PaymentShipmentStepState.Closed);
        (await RunnerSeed.LoadStepAsync(kit, waiting)).Attempts.Should().Be(0, "başarıda deneme 0");
    }

    /// <summary>
    /// Geri alınan adımın ardında ertelenen adım da sayılır (kontrolcü kararı 2, Karar 9'a ek): eski adım deneme düşmesiyle bitmezse
    /// ertelenen <c>Waiting</c> adımın koşusu deneme sınırının kuralıyla sayılır; on ikinci sayımda neden <c>RetryExhausted</c>,
    /// sıradaki deneme 1 sa sonra, sonuç <see cref="StepRunOutcome.Exhausted"/>. Adım bekleyen sayılır (listede ve günlük uyarıda
    /// görünür), bağlamaz; eski bağ yerinde kalır.
    /// </summary>
    [Fact]
    public async Task Ayni_musterinin_Reverting_adimi_bitmezse_ertelenen_adim_12de_RetryExhausted_bekler()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = RunnerSeed.NewCustomer();
        var stuck = await BoundAsync(kit, customer, session, null, 100m);
        await RevertStepsAsync(kit, stuck.Payment);
        var waiting = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer,
            [new(stuck.Orders[0], 100m)], s => s.Attempts = PaymentShipmentStepRunner.ExhaustAfter - 1);
        var waitingBefore = await RunnerSeed.LoadStepAsync(kit, waiting);
        void Arm() => _factory.Hook.Once(context =>
        {
            Arm();
            return context.ChangeTracker.Entries<PaymentShipmentStep>()
                .Any(e => e.Entity.Id == stuck.Step && e.Entity.State == PaymentShipmentStepState.Closed)
                ? throw new DbUpdateConcurrencyException("Eşzamanlı yazım (test kancası).")
                : Task.CompletedTask;
        });
        Arm();
        StepRunOutcome outcome;
        DateTimeOffset before, after;
        try
        {
            before = DateTimeOffset.UtcNow;
            outcome = await RunAsync(waiting);
            after = DateTimeOffset.UtcNow;
        }
        finally
        {
            _factory.Hook.Disarm();
        }

        outcome.Should().Be(StepRunOutcome.Exhausted, "eski adım bitmedi; ertelenen adımın on ikinci sayımı");
        (await RunnerSeed.LoadStepAsync(kit, stuck.Step)).Should().BeEquivalentTo(new
        {
            State = PaymentShipmentStepState.Reverting, Attempts = 1,
        }, "eski adımın denemeleri düştü, sayıldı");
        var exhausted = await RunnerSeed.LoadStepAsync(kit, waiting);
        (exhausted.State, exhausted.Reason, exhausted.Attempts, exhausted.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)PaymentShipmentStepReason.RetryExhausted,
                PaymentShipmentStepRunner.ExhaustAfter, waitingBefore.Version + 1));
        exhausted.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.ExhaustedDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.ExhaustedDelay);
        PaymentShipmentStepRules.IsPending(exhausted).Should().BeTrue(
            "Waiting + RetryExhausted bekleyen sayılır (§4.6.3): listede ve günlük uyarıda görünür");
        exhausted.Orders.Single().BoundShipmentId.Should().BeNull("bağlamadı");
        (await kit.OrderAsync(stuck.Orders[0])).ShipmentId.Should().Be(stuck.File, "eski bağ yerinde kalır");
    }

    /// <summary>
    /// Aynı müşteride önce <c>Reverting</c>, mod Off (§4.6.1-4, §4.6.1-7): eski adım önce koşar ve <c>Reverting</c>/<c>ModeOff</c> ile
    /// bekler; ardındaki <c>Waiting</c> adım o koşuda bağlamaz ve kendi denemesi koşmasa da <c>ModeOff</c> ile bekler (adım
    /// <c>ModeOff</c> ile listede kalır: bekleyen sayılır, iş masaüstünde "Elle gir" ile yapılır), sıradaki deneme 4 dk sonra, jeton
    /// + 1; koşusu sayılmaz (deneme sayısı 0: kontrolcü kararı 2'nin mod Off istisnası). Mod On'a dönünce eski adım önce kapanır, bağ
    /// yeni adıma geçer, neden kalkar.
    /// </summary>
    [Fact]
    public async Task Mod_Offta_ayni_musterinin_Reverting_adiminin_ardindaki_Waiting_adim_ModeOff_bekler()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = RunnerSeed.NewCustomer();
        var old = await BoundAsync(kit, customer, session, null, 100m);
        await RevertStepsAsync(kit, old.Payment);
        var fresh = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer,
            [new(old.Orders[0], 100m)]);
        var freshBefore = await RunnerSeed.LoadStepAsync(kit, fresh);
        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);

        var before = DateTimeOffset.UtcNow;
        (await RunAsync(fresh)).Should().Be(StepRunOutcome.ModeOff, "eski adım mod Off'ta bitmedi: yeni adım bağlamaz, ModeOff ile bekler");
        var after = DateTimeOffset.UtcNow;

        (await RunnerSeed.LoadStepAsync(kit, old.Step)).Should().BeEquivalentTo(new
        {
            State = PaymentShipmentStepState.Reverting, Reason = (PaymentShipmentStepReason?)PaymentShipmentStepReason.ModeOff,
        }, "eski adım önce koştu, mod Off'ta bekler");
        var waiting = await RunnerSeed.LoadStepAsync(kit, fresh);
        (waiting.State, waiting.Reason, waiting.Attempts, waiting.Version).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.ModeOff, 0, freshBefore.Version + 1), "mod Off'ta koşu sayılmaz");
        waiting.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.RetryDelay);
        PaymentShipmentStepRules.IsPending(waiting).Should().BeTrue(
            "Waiting + ModeOff bekleyen sayılır (§4.6.3): adım ModeOff ile listede kalır (§4.6.1-7)");
        waiting.Orders.Single().BoundShipmentId.Should().BeNull("bağlamadı");
        (await kit.OrderAsync(old.Orders[0])).ShipmentId.Should().Be(old.File, "mod Off'ta eski bağ çözülmez");

        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.On);
        (await RunAsync(fresh)).Should().Be(StepRunOutcome.Bound, "mod On'a dönünce eski adım önce kapanır, bağ yeni adıma geçer");
        (await RunnerSeed.LoadStepAsync(kit, old.Step)).State.Should().Be(PaymentShipmentStepState.Closed);
        var bound = await RunnerSeed.LoadStepAsync(kit, fresh);
        (bound.State, bound.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null), "neden kalktı");
    }

    /// <summary>
    /// Aynı müşteride önce <c>Reverting</c>, kalıcı hata (kontrolcü kararı, Karar 9'a ek): eski adımın koşusu yeniden denenemeyen
    /// istisnayla düşerse (yarış kancası kapanışın kaydını <see cref="InvalidOperationException"/> ile düşürür; deneme sayısının ve
    /// ertelemenin küçük kayıtları geçer) eski adımın koşusu sayılır, ardındaki <c>Waiting</c> adım o koşuda bağlamaz, onun koşusu da
    /// sayılır (kontrolcü kararı 2: deneme sayısı 1, sıradaki denemesi 4 dk sonra, jeton + 1, neden değişmez), sonra özgün istisna
    /// aynen yeniden fırlar (işin adım yalıtımı onu loglar). Eski adım bitince yeni adım bağlanır.
    /// </summary>
    [Fact]
    public async Task Ayni_musterinin_Reverting_adimi_kalici_hatayla_duserse_Waiting_adim_dort_dakika_bekler_istisna_yine_firlar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = RunnerSeed.NewCustomer();
        var stuck = await BoundAsync(kit, customer, session, null, 100m);
        await RevertStepsAsync(kit, stuck.Payment);
        var waiting = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer,
            [new(stuck.Orders[0], 100m)]);
        var waitingBefore = await RunnerSeed.LoadStepAsync(kit, waiting);
        void Arm() => _factory.Hook.Once(context =>
        {
            Arm();
            return context.ChangeTracker.Entries<PaymentShipmentStep>()
                .Any(e => e.Entity.Id == stuck.Step && e.Entity.State == PaymentShipmentStepState.Closed)
                ? throw new InvalidOperationException("Kalıcı hata (test kancası).")
                : Task.CompletedTask;
        });
        Arm();
        DateTimeOffset before, after;
        try
        {
            before = DateTimeOffset.UtcNow;
            var run = () => RunAsync(waiting);
            (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("Kalıcı hata (test kancası).",
                "özgün istisna aynen fırlar");
            after = DateTimeOffset.UtcNow;
        }
        finally
        {
            _factory.Hook.Disarm();
        }

        (await RunnerSeed.LoadStepAsync(kit, stuck.Step)).Should().BeEquivalentTo(new
        {
            State = PaymentShipmentStepState.Reverting, Attempts = 1,
        }, "eski adımın koşusu kalıcı hatayla düştü, sayıldı");
        var deferred = await RunnerSeed.LoadStepAsync(kit, waiting);
        (deferred.State, deferred.Reason, deferred.Attempts, deferred.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, 1, waitingBefore.Version + 1),
            "yeni adım bu koşuda bağlamaz, koşusu sayılır, neden değişmez");
        deferred.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.RetryDelay);
        deferred.Orders.Single().BoundShipmentId.Should().BeNull("bağlamadı");
        (await kit.OrderAsync(stuck.Orders[0])).ShipmentId.Should().Be(stuck.File, "düşen denemenin yazımı kalmaz");

        (await RunAsync(waiting)).Should().Be(StepRunOutcome.Bound, "eski adım bitince yeni adım bağlanır");
        (await RunnerSeed.LoadStepAsync(kit, stuck.Step)).State.Should().Be(PaymentShipmentStepState.Closed);
    }

    /// <summary>
    /// Bozuk kayıt (Görev 2'nin sözleşmesi; <see cref="PaymentShipmentSteps.ShippingRecordsAsync"/>): kararın olayındaki etki bozuksa
    /// (<see cref="ShipmentDecisionEffects.TryRead"/> <see cref="JsonException"/> atar) olay kayıtsız sayılır, geri alma düşmez: yanıt
    /// kayıtsız adımın yedeğiyle (<c>Bound</c> + <c>hold</c> ⇒ karar duruyor), koşucu dosyaya dokunmaz (bağı yine çözer), günlüğe
    /// Error yazılır: yalnız olay ve adım Id'si.
    /// </summary>
    [Fact]
    public async Task Bozuk_karar_kaydi_kayitsiz_sayilir_Error_loglanir_geri_alma_dusmez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var bound = await BoundAsync(kit, customer, session, null, 100m);
        await DecideAsync(kit, bound.Step, PaymentShipmentStepDecision.Hold, bound.File, DateTimeOffset.UtcNow);
        var broken = await kit.ReadDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .SingleAsync(e => e.StepId == bound.Step && e.Action == BankDecisionActions.ShipmentDecided));
        await kit.WithDbAsync(async db =>
            (await db.BankDecisionEvents.SingleAsync(e => e.Id == broken.Id)).DetailsJson =
            JsonSerializer.Serialize(new { decision = "hold", effects = new[] { new { id = bound.File } } }, DetailsJsonOptions));
        var fileBefore = await kit.ShipmentAsync(bound.File);

        (await RevertStepsAsync(kit, bound.Payment)).ShipmentDecisionKept.Should().BeTrue("kayıtsız adımın yedeği: Bound + hold");
        (await RunAsync(bound.Step)).Should().Be(StepRunOutcome.Closed, "bozuk kayıt geri almayı düşürmez");

        var file = await kit.ShipmentAsync(bound.File);
        (file.Status, file.HeldAt, file.CommandedAt).Should().Be((fileBefore.Status, fileBefore.HeldAt, fileBefore.CommandedAt),
            "kayıtsız dosyaya dokunulmaz");
        (await kit.OrderAsync(bound.Orders[0])).ShipmentId.Should().BeNull("bağ yine çözülür");
        (await RunnerSeed.EventsAsync(kit, bound.Step)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionReverted);
        var error = _factory.Log.Entries.Should().ContainSingle(e => e.Category == typeof(PaymentShipmentStepRunner).FullName
            && e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains(broken.Id.ToString())).Subject;
        error.Message.Should().Contain(bound.Step.ToString()).And.NotContain(customer, "yalnız olay ve adım Id'si");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Koşucunun bağladığı adım: adım, ödemesi, dosya ve siparişler (verilen sırayla).</summary>
    private sealed record BoundStep(Guid Step, Guid Payment, Guid File, IReadOnlyList<Guid> Orders);

    private Task<StepRunOutcome> RunAsync(Guid stepId) => RunAsync(_factory, stepId);

    /// <summary>Adım karar bekler (bağlanmamış; sıradaki deneme boş).</summary>
    private static void Ask(PaymentShipmentStep step, PaymentShipmentStepReason reason)
    {
        step.State = PaymentShipmentStepState.NeedsDecision;
        step.Reason = reason;
        step.NextAttemptAt = null;
    }

    /// <summary>Koşucuyu DI'ın yeni bir kapsamından çözüp adımı koşturur (işin yaptığı gibi).</summary>
    private static async Task<StepRunOutcome> RunAsync(ApiFactory factory, Guid stepId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    /// <summary>
    /// Müşterinin devredilmiş yayındaki siparişleri (verilen fiyatlarla), ödemesi ve nedensiz <c>Waiting</c> adımı (onay fiyatı
    /// siparişin fiyatı; <paramref name="stored"/> saklı karar); koşucu bağlar (saklı kararı devirde uygular). Siparişler tek dosyada.
    /// </summary>
    private async Task<BoundStep> BoundAsync(Kit kit, string customer, Guid session, PaymentShipmentStepDecision? stored,
        params decimal[] prices)
    {
        var orders = new List<Order>();
        foreach (var price in prices) orders.Add(await RunnerSeed.OrderAsync(kit, session, customer, price));
        var payment = await RunnerSeed.PaymentAsync(kit, prices.Sum());
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, orders.Select(o => new RunnerSeed.Row(o.Id, o.Price)),
            s => s.Decision = stored);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, "ön koşul: koşucu bağladı");
        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        return new BoundStep(stepId, payment, file, orders.Select(o => o.Id).ToList());
    }

    /// <summary>
    /// Geri almanın adım kısmı, karar servisinin sırasıyla (<c>RevertPaymentAsync</c>): ödemenin açık adımları izlenerek okunur,
    /// yanıtın kargo alanları <see cref="PaymentShipmentSteps.Revert"/>'ten ÖNCE (<see cref="PaymentShipmentSteps.RevertEffectsAsync"/>),
    /// sonra adımlar <c>Reverting</c>; kaydeder. Ödeme, tahsis ve olay karar servisinindir (uçtan uca <see cref="BankRevertTests"/>).
    /// </summary>
    private async Task<RevertEffects> RevertStepsAsync(Kit kit, Guid payment)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var steps = await db.PaymentShipmentSteps
            .Where(s => s.LicenseId == kit.LicenseId && s.PaymentId == payment
                        && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
            .OrderBy(s => s.CustomerKey)
            .ToListAsync();
        var effects = await PaymentShipmentSteps.RevertEffectsAsync(db, steps, NullLogger.Instance, CancellationToken.None);
        PaymentShipmentSteps.Revert(steps, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        return effects;
    }

    /// <summary>
    /// Kart kararı (<c>decide</c>; Görev 11'de gelir): decide'ın bırakacağı hâl tohumlanır (kaydeder). Hedef verilirse karar ona ve
    /// hedef açıksa müşterisinin öbür açık dosyalarına (U12) <c>ShipmentDecisionCore</c>'un kuralıyla uygulanır (<c>hold</c>:
    /// <c>Held</c>, <c>HeldAt</c> yalnız ilk bekletmede; <c>recipient-pays</c>: <c>RecipientPays</c>; her dosyada komut damgası, sürüm
    /// + 1); <paramref name="bind"/>'in siparişleri önce hedefe adımın yeni satırıyla bağlanır (<c>ShipmentBindCore</c>: komut
    /// damgası). Etkiler (Karar 17 a) ve <c>recipient-pays</c>'te kişi bayrağının önceki değeri <c>ShipmentDecided</c>'a yazılır;
    /// adımın kararı, hâli ve nedeni verilir. Hedef yoksa karar saklanır: dosyaya yazım yok, <c>effects</c> boş.
    /// </summary>
    private static Task DecideAsync(Kit kit, Guid stepId, PaymentShipmentStepDecision decision, Guid? target, DateTimeOffset at,
        PaymentShipmentStepState state = PaymentShipmentStepState.Bound, PaymentShipmentStepReason? reason = null,
        bool? flagBefore = null, IReadOnlyList<Guid>? bind = null) =>
        kit.WithDbAsync(async db =>
        {
            var step = await db.PaymentShipmentSteps.Include(s => s.Orders).SingleAsync(s => s.Id == stepId);
            var effects = new List<ShipmentEffect>();
            if (target is { } id)
            {
                var file = await db.Shipments.SingleAsync(s => s.Id == id);
                var decided = new List<Shipment> { file };
                if (decision != PaymentShipmentStepDecision.Normal && file.Status is ShipmentStatus.Pending or ShipmentStatus.Held)
                    decided.AddRange(await db.Shipments
                        .Where(s => s.LicenseId == kit.LicenseId && s.CustomerId == file.CustomerId && s.Id != id
                                    && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
                        .ToListAsync());
                var before = decided.ToDictionary(s => s.Id, s => new ShipmentFileState(s.Status, s.HeldAt, s.CommandedAt));
                foreach (var orderId in bind ?? [])
                {
                    var order = await db.Orders.SingleAsync(o => o.Id == orderId);
                    order.ShipmentId = id;
                    order.ShipmentSetAt = at;
                    order.SyncVersion++;
                    step.Orders.Add(new PaymentShipmentStepOrder
                    {
                        StepId = stepId, OrderId = orderId, LicenseId = kit.LicenseId, PriceAtApproval = order.Price,
                        BoundShipmentId = id, BoundSetAt = at,
                    });
                    file.CommandedAt = at;
                }
                foreach (var shipment in decided)
                {
                    switch (decision)
                    {
                        case PaymentShipmentStepDecision.Hold:
                            shipment.Status = ShipmentStatus.Held;
                            shipment.HeldAt ??= at;
                            break;
                        case PaymentShipmentStepDecision.RecipientPays:
                            shipment.Status = ShipmentStatus.RecipientPays;
                            break;
                        case PaymentShipmentStepDecision.ShipNow:
                            shipment.Status = ShipmentStatus.Shipped;
                            shipment.ShippedAt = at;
                            break;
                    }
                    if (decision != PaymentShipmentStepDecision.Normal) shipment.CommandedAt = at;
                    var after = new ShipmentFileState(shipment.Status, shipment.HeldAt, shipment.CommandedAt);
                    if (after == before[shipment.Id]) continue;
                    shipment.Version++;
                    shipment.UpdatedAt = at;
                    effects.Add(new ShipmentEffect(shipment.Id, before[shipment.Id], after));
                }
            }
            step.Decision = decision;
            step.State = state;
            step.Reason = reason;
            step.NextAttemptAt = state == PaymentShipmentStepState.Waiting ? at : null;
            step.StateChangedAt = at;
            step.Version++;
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, CreatedAt = at, PaymentId = step.PaymentId, StepId = stepId,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Wpf,
                Action = BankDecisionActions.ShipmentDecided, RequestId = Guid.NewGuid(), RuleVersion = BankAutoApproveRule.Version,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    decision = PaymentShipmentStepRules.Wire(decision),
                    effects = ShipmentDecisionEffects.ToDetails(effects),
                    recipientPaysFlagBefore = flagBefore,
                }, DetailsJsonOptions),
            });
        });

    /// <summary>Müşterinin sohbetinin etiketleri silinir (kaydeder): commit sonrası etiketin bu koşuda yazıldığı ayırt edilsin.</summary>
    private static Task ClearLabelsAsync(Kit kit, Guid conversation) =>
        kit.WithDbAsync(async db =>
            db.WaConversationLabels.RemoveRange(
                await db.WaConversationLabels.Where(x => x.ConversationId == conversation).ToListAsync()));

    /// <summary><c>ShipmentUnbound</c> ya da <c>ShipmentKeptShipped</c> olayının ayrıntısı; anahtarlar telin sırasıyla sabit.</summary>
    private static (Guid ShipmentId, int Orders) CountOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("shipmentId", "orders");
        return (root.GetProperty("shipmentId").GetGuid(), root.GetProperty("orders").GetInt32());
    }

    /// <summary><c>ShipmentBondMoved</c> olayının ayrıntısı (devredilen bağın dosyası, hedef adım, sipariş sayısı); anahtarlar
    /// sabit.</summary>
    private static (Guid ShipmentId, Guid ToStepId, int Orders) MovedOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("shipmentId", "toStepId", "orders");
        return (root.GetProperty("shipmentId").GetGuid(), root.GetProperty("toStepId").GetGuid(),
            root.GetProperty("orders").GetInt32());
    }

    /// <summary><c>ShipmentDecisionReverted</c> olayının dosyaları (<c>{files:[{id, outcome, status}]}</c>; Karar 17 d), yazılış
    /// sırasıyla; durum ve sonuç küçük harf kod, bulunmayan dosyada durum boş.</summary>
    private static IReadOnlyList<(Guid Id, string Outcome, string? Status)> RevertedFilesOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("files");
        return root.GetProperty("files").EnumerateArray()
            .Select(f =>
            {
                f.EnumerateObject().Select(p => p.Name).Should().Equal("id", "outcome", "status");
                return (f.GetProperty("id").GetGuid(), f.GetProperty("outcome").GetString()!, f.GetProperty("status").GetString());
            })
            .ToList();
    }
}
