using System.Text.Json;
using FluentAssertions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// <c>Shortage</c> kargo sorusu isteğin kalanını izler (banka havalesi spec'i 2026-10-10 §4.6.1-3 son paragrafı, §18.10; S3d planı
/// Görev 9, Karar 19; Görev 6 karşı denetiminin sözleşmeleri), InMemory. "Evet" ve bayrak açıkken dekont onayının tahsisi kalanı
/// kapatan birimde bekleyen soruyu aynı kayıtta kaldırır: bağsız adım <c>Waiting</c> (commit sonrası tetik), bağlı adım
/// <c>Bound</c> ya da havuz lisansın eşiğindeyse <c>BoundNeedsDecision(Threshold)</c>; olay <c>ShipmentStepChanged</c>
/// (<c>cause: shortage-settled</c>). Kümenin değişmesiyle (iptal) kapanan kalanı 5 dakikalık iş kaldırır. Onayın ya da tek tahsisin
/// geri alınması kalanı 0'ın üstüne büyütünce o birimi seçmiş başka ödemenin, dosyası kargolanmamış canlı adımı <c>Shortage</c> ile
/// yeniden sorulur (<c>cause: shortage-reopened</c>). Koşucu <c>Shortage</c>'a verilmiş saklı kararı uygulamadan önce kalanı yeniden
/// okur, bu denemenin bellekteki bağlarıyla (bindirme, kontrolcü kararı 4). Her karar aynı ödemenin kardeş adımlarının bağlanma
/// sırasından bağımsızdır (kontrolcü kararı 6: düz ve öngörülü okuma; Belirsiz'de koşucu erteler, öbür yollar kaldırmaz, yeniden sorma
/// iki okumadan birine bakar) ve geri alınan adımın bağ devrinden de (kontrolcü kararı 11: okumanın siparişi devir bekliyorsa
/// Belirsiz, kesin Açık'ta tekdüze bekçi, yalnız okumanın siparişleri; yeniden sormada B okuması, ücret tavanı ve bağlanan birimin
/// genişlemesi). Kalan her yolda adımın jetonundan sonra okunur (tahsisin
/// bayat okuması aradaki geri almayı kaçırmaz). Kalkınca öbür nedenler
/// yeniden bakılır (alıcı ödemeli kişide <c>RecipientPays</c>; bağlı adımda dosyası açıkken). "Evet", geri alma, dekont onayı ve tek
/// tahsisin geri alınması karar servisinden (uç olmadan), izleyici, koşucu ve iş DI'dan; adım, ödeme, tahsis ve saklı karar gereken
/// yerde doğrudan tohumlanır (<see cref="RunnerSeed"/>; kart kararı <c>decide</c> Görev 11'de:
/// saklı kararın olayı <c>ShipmentDecided</c>, yanıtlanan neden <c>ReasonCode</c>'da). Varsayılan istek 5×100 + 80 (net 580), lisansın
/// bugünkü kargo ayarı eşik 1000 / ücret 80. İşi koşturan testler kendi fabrikasında (iş bütün lisansları tarar). Tohumlar üretilir
/// (kimlik, kullanıcı adı).
/// </summary>
public sealed class ShortageTrackerTests : IClassFixture<ShippingJobApiFactory>
{
    /// <summary><c>ShipmentStepChanged</c>'in kaldırma nedeni.</summary>
    private const string Settled = "shortage-settled";

    /// <summary><c>ShipmentStepChanged</c>'in yeniden sorma nedeni.</summary>
    private const string Reopened = "shortage-reopened";

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

    private static readonly BankActor OwnerApproving = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.ReceiptApproval);

    private readonly ShippingJobApiFactory _factory;

    public ShortageTrackerTests(ShippingJobApiFactory factory) => _factory = factory;

    /// <summary>
    /// "Evet"in tahsisi soruyu aynı kayıtta kaldırır (Karar 19): 500 + 80 isteğinde 500 ⇒ ilk adım <c>NeedsDecision(Shortage)</c>; 80
    /// ⇒ kalan 0, ilk adım <c>Waiting</c> (bağsız: koşucu bağlar), jeton + 1, sıradaki deneme ve hâl anı onayın anı,
    /// <c>ShipmentStepChanged</c> (<c>needsdecision/shortage → waiting</c>), ikinci adımla aynı commit sonrası işte kuyruklanır. Bağlı
    /// adım (geri almayla yeniden sorulmuş biçim) kalkınca koşucunun (d) kuralıyla <c>Bound</c>; havuz lisansın eşiğindeyse
    /// <c>BoundNeedsDecision(Threshold)</c>; koşucuya verilmez. 380 → 280 (bir iptal, kurala uyarak küçülmüş): 100 ⇒ <c>Shortage</c>
    /// (kalan 180); 180 ⇒ güncel borç 180 (80 değil: nedensiz doğar), soru kalkar, kalan 0. Alıcı ödemeli kişinin kargo istenmemiş
    /// isteğinde (500, eşiğin altında) 400 ⇒ <c>Shortage</c> (alıcı-öderden önce gelir); 100 ⇒ kalkınca öbür nedenler yeniden bakılır:
    /// <c>NeedsDecision(RecipientPays)</c>, bağlıda dosyası açıkken <c>BoundNeedsDecision(RecipientPays)</c>; bağlı adımın dosyası
    /// kapanmışsa (alıcı ödemeli ya da kargolanmış) karar ona uygulanamaz, alıcı-öder sorulmaz, (d) ile <c>Bound</c>; koşucuya verilmez.
    /// </summary>
    [Fact]
    public async Task Ikinci_Evet_ilk_adimin_Shortage_sorusunu_ayni_kayitta_kaldirir()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);

        var customer = await CustomerAsync(kit);
        var (_, record) = await SeedRequestAsync(kit, session, customer);
        var asked = (await ConfirmAsync(_factory, kit, customer, 500m, record)).Steps.Should().ContainSingle().Subject;
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage), "ön koşul: 500 < 580");

        var before = DateTimeOffset.UtcNow;
        var second = await ConfirmAsync(_factory, kit, customer, 80m, record);
        var after = DateTimeOffset.UtcNow;

        var fresh = second.Steps.Should().ContainSingle().Subject;
        (fresh.State, fresh.Reason).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null),
            "ikinci ödeme kalanı kuruşu kuruşuna kapatır: nedensiz");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), record)).Should().Be(0m);
        var lifted = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        (lifted.State, lifted.Reason, lifted.Version, lifted.Attempts, lifted.Decision).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, asked.Version + 1, 0, (PaymentShipmentStepDecision?)null),
            "bağsız adım Waiting: koşucu bağlar");
        lifted.NextAttemptAt.Should().NotBeNull().And.BeOnOrAfter(before).And.BeOnOrBefore(after, "vadesi gelmiş");
        lifted.StateChangedAt.Should().Be(lifted.NextAttemptAt!.Value, "hâl anı kaldırmanın anı");
        var change = (await RunnerSeed.EventsAsync(kit, asked.Id)).Should()
            .ContainSingle(e => e.Action == BankDecisionActions.ShipmentStepChanged).Subject;
        ChangeOf(change).Should().Be(new StepChange("needsdecision", "shortage", "waiting", null, Settled));
        (change.PaymentId, change.CreatedAt).Should().Be(((Guid?)asked.PaymentId, lifted.StateChangedAt));
        change.DetailsJson.Should().NotContain(Hex(customer), "olay müşteri anahtarı taşımaz (Karar 27)");
        StepRuns(_factory, [asked.Id]).Should().ContainSingle("aynı kaydın commit sonrası tetiği")
            .Which.Should().BeEquivalentTo(new[] { fresh.Id, asked.Id });

        // Bağlı adım: kalkınca koşucunun (d) kuralı; havuz lisansın eşiğindeyse (1000) eşik sorulur. Koşucuya verilmez.
        foreach (var (why, extra, state, reason) in new (string, decimal, PaymentShipmentStepState, PaymentShipmentStepReason?)[]
                 {
                     ("havuz eşiğin altında", 0m, PaymentShipmentStepState.Bound, null),
                     ("havuz eşikte", 600m, PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold),
                 })
        {
            var c = await CustomerAsync(kit);
            if (extra > 0m) await RunnerSeed.FileWithOrdersAsync(kit, session, Hex(c), extra);
            var (_, r) = await SeedRequestAsync(kit, session, c);
            var s = (await ConfirmAsync(_factory, kit, c, 500m, r)).Steps.Single();
            await BindWhileAskingAsync(kit, s.Id);
            var bound = await RunnerSeed.LoadStepAsync(kit, s.Id);

            await ConfirmAsync(_factory, kit, c, 80m, r);

            var settled = await RunnerSeed.LoadStepAsync(kit, s.Id);
            (settled.State, settled.Reason, settled.Version, settled.NextAttemptAt).Should().Be(
                (state, reason, bound.Version + 1, (DateTimeOffset?)null), why);
            ChangeOf((await RunnerSeed.EventsAsync(kit, s.Id)).Single(e => e.Action == BankDecisionActions.ShipmentStepChanged))
                .Should().Be(new StepChange("boundneedsdecision", "shortage", Code(state), reason is { } rr ? Code(rr) : null, Settled), why);
            StepRuns(_factory, [s.Id]).Should().BeEmpty($"{why}: bağlı adım koşucuya verilmez (koşucu Bound adımı işlemez)");
        }

        // 380 → 280: 100 ⇒ Shortage (kalan 180); 180 ⇒ güncel borç 180 (80 değil), soru kalkar, kalan 0.
        var shrunk = await CustomerAsync(kit);
        var (three, shrunkRecord) = await SeedRequestAsync(kit, session, shrunk, count: 3);
        await RunnerSeed.CancelAsync(kit, three[2].Id, DateTimeOffset.UtcNow.AddHours(-4), stamped: true);
        var shortStep = (await ConfirmAsync(_factory, kit, shrunk, 100m, shrunkRecord)).Steps.Single();
        shortStep.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 100 < 280");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(shrunk), shrunkRecord)).Should().Be(180m, "ön koşul: etkin 280 − 100");

        var rest = await ConfirmAsync(_factory, kit, shrunk, 180m, shrunkRecord);

        rest.Steps.Single().Reason.Should().BeNull("güncel borç 180: kuruşu kuruşuna; 80 sanılsaydı OrdersChanged doğardı");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(shrunk), shrunkRecord)).Should().Be(0m);
        var shrunkLifted = await RunnerSeed.LoadStepAsync(kit, shortStep.Id);
        (shrunkLifted.State, shrunkLifted.Reason, shrunkLifted.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, shortStep.Version + 1));

        // Alıcı ödemeli kişi, kargo istenmemiş istek (5×100, net 500; lisansın eşiğinin altında): kalkınca öbür nedenler yeniden
        // bakılır (Karar 19, 6), alıcı-öder sorulur: bağsızda NeedsDecision, bağlıda dosyası açıkken BoundNeedsDecision. Bağlı adımın
        // dosyası kapanmışsa (alıcı ödemeli: geri almanın yeniden sorması yalnız kargolanmış dosyayı atlar; ya da sonradan kargolanmış)
        // karar o dosyaya uygulanamaz: alıcı-öder sorulmaz, (d) gibi Bound. Soru bekleyen adım da bağlı adım da koşucuya verilmez.
        foreach (var (why, bind, closedAs) in new (string, bool, ShipmentStatus?)[]
                 {
                     ("bağsız adım", false, null),
                     ("bağlı adım", true, null),
                     ("bağlı adım, dosyası alıcı ödemeli", true, ShipmentStatus.RecipientPays),
                     ("bağlı adım, dosyası kargolanmış", true, ShipmentStatus.Shipped),
                 })
        {
            var c = await CustomerAsync(kit);
            await SetRecipientPaysAsync(kit, c);
            var (_, r) = await SeedRequestAsync(kit, session, c, fee: 0m);
            var s = (await ConfirmAsync(_factory, kit, c, 400m, r)).Steps.Single();
            s.Reason.Should().Be(PaymentShipmentStepReason.Shortage, $"ön koşul ({why}): 400 < 500; Shortage alıcı-öderden önce gelir");
            if (bind) await BindWhileAskingAsync(kit, s.Id);
            var asking = await RunnerSeed.LoadStepAsync(kit, s.Id);
            if (closedAs is { } status)
                await RunnerSeed.SetFileStatusAsync(kit, asking.Orders.Select(o => o.BoundShipmentId!.Value).Distinct().Single(), status);

            await ConfirmAsync(_factory, kit, c, 100m, r);

            (await RunnerSeed.RemainingAsync(_factory, kit, Hex(c), r)).Should().Be(0m, why);
            var state = !bind ? PaymentShipmentStepState.NeedsDecision
                : closedAs is null ? PaymentShipmentStepState.BoundNeedsDecision
                : PaymentShipmentStepState.Bound;
            PaymentShipmentStepReason? reason = state == PaymentShipmentStepState.Bound ? null : PaymentShipmentStepReason.RecipientPays;
            var reasked = await RunnerSeed.LoadStepAsync(kit, s.Id);
            (reasked.State, reasked.Reason, reasked.Version, reasked.NextAttemptAt).Should().Be(
                (state, reason, asking.Version + 1, (DateTimeOffset?)null),
                closedAs is null
                    ? $"{why}: Shortage kalktı, alıcı-öder sorusu tutuyor"
                    : $"{why}: Shortage kalktı; kapanmış dosyaya karar uygulanamaz, alıcı-öder sorulmaz, (d) ile Bound");
            ChangeOf((await RunnerSeed.EventsAsync(kit, s.Id)).Single(e => e.Action == BankDecisionActions.ShipmentStepChanged))
                .Should().Be(new StepChange(Code(asking.State), "shortage", Code(state), reason is { } code ? Code(code) : null, Settled),
                    why);
            StepRuns(_factory, [s.Id]).Should().BeEmpty($"{why}: soru bekleyen ve bağlı adım koşucuya verilmez");
        }
    }

    /// <summary>
    /// Kalan hâlâ 0'ın üstündeyse soru kalır (Karar 19): 500 + 80'e 500 ve 50 ⇒ kalan 30; ilk adım <c>NeedsDecision(Shortage)</c>, jeton
    /// aynı, olay yok, tetik yok. İkinci ödemenin adımı da eksiktir (<c>Shortage</c>).
    /// </summary>
    [Fact]
    public async Task Kalan_hala_pozitifse_soru_kalir()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (_, record) = await SeedRequestAsync(kit, session, customer);
        var asked = (await ConfirmAsync(_factory, kit, customer, 500m, record)).Steps.Single();

        var partial = await ConfirmAsync(_factory, kit, customer, 50m, record);

        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), record)).Should().Be(30m, "ön koşul: 580 − 550");
        var kept = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        (kept.State, kept.Reason, kept.Version).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, asked.Version),
            "kalan 0'ın üstünde: soru kalır, yazım yok");
        (await RunnerSeed.EventsAsync(kit, asked.Id)).Should().BeEmpty();
        StepRuns(_factory, [asked.Id]).Should().BeEmpty();
        partial.Steps.Single().Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ikinci ödeme de eksik (50 < 80)");
    }

    /// <summary>
    /// Dekont onayının tahsisi soruyu kaldırır (Karar 19; tahsisi yalnız bayrak açıkken yazar, §2.7): 500 + 80'e 500 ⇒
    /// <c>Shortage</c>; müşterinin 80'lik dekontu onaylanınca <c>enabled</c> ve <c>stopped</c>'ta tahsis kalanı kapatır, soru aynı
    /// kayıtta kalkar (<c>Waiting</c>, jeton + 1, olay) ve commit'ten sonra kuyruklanır; <c>off</c>'ta düz dekont onayı (prod'daki canlı
    /// yol) tahsis yazmaz, soru kalır.
    /// </summary>
    [Theory]
    [InlineData("enabled")]
    [InlineData("stopped")]
    [InlineData("off")]
    public async Task Dekont_tahsisi_Shortagei_kaldirir(string hal)
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (_, record) = await SeedRequestAsync(kit, session, customer);
        var asked = (await ConfirmAsync(_factory, kit, customer, 500m, record)).Steps.Single();
        if (hal == "stopped")
            await kit.WithDbAsync(async db =>
                db.ObifinConnections.RemoveRange(await db.ObifinConnections.Where(c => c.LicenseId == kit.LicenseId).ToListAsync()));
        if (hal == "off")
            await kit.WithDbAsync(async db => (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).BankQuestionsEnabled = false);
        (await GateAsync(_factory, kit.LicenseId)).Should().Be(hal switch
        {
            "enabled" => BankQuestionState.Enabled,
            "stopped" => BankQuestionState.Stopped,
            _ => BankQuestionState.Off,
        }, "ön koşul");
        var receipt = await ReceiptAsync(kit, customer, 80m);

        await ApproveReceiptAsync(_factory, kit, receipt);

        var allocations = await kit.ReadDbAsync(db =>
            db.PaymentExpectationAllocations.AsNoTracking().Where(a => a.PaymentId == receipt).ToListAsync());
        var step = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        if (hal == "off")
        {
            allocations.Should().BeEmpty("bayrak kapalı: düz dekont onayı tahsis yazmaz");
            (step.State, step.Reason, step.Version).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, asked.Version),
                "tahsis yok: soru kalır");
            StepRuns(_factory, [asked.Id]).Should().BeEmpty();
            return;
        }

        allocations.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { ExpectationId = record, Amount = 80m, Kind = PaymentAllocationKind.Payment }, $"{hal}: dekont kalana yazıldı");
        (step.State, step.Reason, step.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, asked.Version + 1), $"{hal}: tahsis soruyu aynı kayıtta kaldırır");
        ChangeOf((await RunnerSeed.EventsAsync(kit, asked.Id)).Should().ContainSingle().Subject)
            .Should().Be(new StepChange("needsdecision", "shortage", "waiting", null, Settled), hal);
        StepRuns(_factory, [asked.Id]).Should().ContainSingle($"{hal}: commit sonrası tetik").Which.Should().Equal(asked.Id);
    }

    /// <summary>
    /// Kümenin değişmesiyle sıfıra inen kalanda soruyu 5 dakikalık iş kaldırır (§4.6.1-3, §18.10; Karar 19): 3×100 + 80'lik istekte
    /// 280 ödenmiş (<c>Shortage</c>, kalan 100), bir iptal ⇒ etkin 280, kalan 0: iş soruyu kaldırır (<c>Waiting</c>), aynı koşunun vadeli
    /// taraması bağlar (kalan 0: onaydan sonraki iptal sorulmaz, Karar 21 b) ⇒ <c>Bound</c>. 200 ödenmiş + iptal ⇒ kalan 80, soru sürer.
    /// </summary>
    [Fact]
    public async Task Kumenin_kuculmesiyle_sifira_inen_kalanda_is_kaldirir()
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await BankKitAsync(factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var seeded = new Dictionary<decimal, (Guid Customer, Guid Record, List<Order> Orders, PaymentShipmentStep Step)>();
        foreach (var amount in new[] { 280m, 200m })
        {
            var customer = await CustomerAsync(kit);
            var (orders, record) = await SeedRequestAsync(kit, session, customer, count: 3);
            var step = (await ConfirmAsync(factory, kit, customer, amount, record)).Steps.Single();
            step.Reason.Should().Be(PaymentShipmentStepReason.Shortage, $"ön koşul: {amount} < 380");
            await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow, stamped: true);
            seeded[amount] = (customer, record, orders, step);
        }
        (await RunnerSeed.RemainingAsync(factory, kit, Hex(seeded[280m].Customer), seeded[280m].Record)).Should().Be(0m,
            "ön koşul: bir iptal, etkin 280");
        (await RunnerSeed.RemainingAsync(factory, kit, Hex(seeded[200m].Customer), seeded[200m].Record)).Should().Be(80m);

        await RunJobAsync(factory);

        var (_, _, paidOrders, asked) = seeded[280m];
        var events = await RunnerSeed.EventsAsync(kit, asked.Id);
        events.Select(e => e.Action).Should().Equal(BankDecisionActions.ShipmentStepChanged, BankDecisionActions.ShipmentBound);
        ChangeOf(events[0]).Should().Be(new StepChange("needsdecision", "shortage", "waiting", null, Settled), "iş soruyu kaldırdı");
        var bound = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        (bound.State, bound.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null),
            "aynı koşunun vadeli taraması bağladı; kalan 0: onaydan sonraki iptal sorulmaz");
        foreach (var order in paidOrders.Take(2))
            (await kit.OrderAsync(order.Id)).ShipmentId.Should().NotBeNull().And.Be(bound.ProposedShipmentId);
        (await kit.OrderAsync(paidOrders[2].Id)).ShipmentId.Should().BeNull("iptal edilen bağlanmaz");

        var still = await RunnerSeed.LoadStepAsync(kit, seeded[200m].Step.Id);
        (still.State, still.Reason, still.Version).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, seeded[200m].Step.Version),
            "kalan 80: soru sürer");
        (await RunnerSeed.EventsAsync(kit, seeded[200m].Step.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// Geri almayla <c>BoundNeedsDecision(Shortage)</c> olan adımda iptal kalanı eksiye indirince iş kaldırır (Karar 19): 500 + 80 iki
    /// ödemeyle kapandı, ilk adım kendi bağıyla <c>Bound</c>; 80'in geri alınması soruyu yeniden açar (kalan 80); bir iptal etkin tutarı
    /// 480'e indirir (kalan −20): iş soruyu kaldırır, bağlı adım havuz eşiğin altında ⇒ <c>Bound</c>, jeton + 1, olay.
    /// </summary>
    [Fact]
    public async Task Geri_almayla_BoundNeedsDecision_Shortage_olan_adimda_iptal_kalani_eksiye_indirince_is_kaldirir_Bound()
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await BankKitAsync(factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var paid = await PaidInTwoAsync(factory, kit, session);
        await RevertAsync(factory, kit, paid.Second.TxId);
        var asked = await RunnerSeed.LoadStepAsync(kit, paid.FirstStep);
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
            "ön koşul: geri alma kalanı 80'e büyüttü");
        await RunnerSeed.CancelAsync(kit, paid.Orders[4].Id, DateTimeOffset.UtcNow, stamped: true);
        (await RunnerSeed.RemainingAsync(factory, kit, Hex(paid.Customer), paid.Record)).Should().Be(-20m,
            "ön koşul: etkin 480, ödenen 500");

        await RunJobAsync(factory);

        var settled = await RunnerSeed.LoadStepAsync(kit, paid.FirstStep);
        (settled.State, settled.Reason, settled.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, asked.Version + 1),
            "kalan 0'ın altında: iş kaldırır; havuz eşiğin altında");
        (await ChangesAsync(kit, paid.FirstStep)).Last().Should().Be(
            new StepChange("boundneedsdecision", "shortage", "bound", null, Settled));
    }

    /// <summary>
    /// Geri alma kalanı büyütünce o birimi seçmiş adım yeniden sorulur (Karar 19; §4.6.1-3, §4.6.5): 500 + 80 iki ödemeyle kapandı. (1)
    /// İkincinin geri alınması ⇒ kalan 80, ilk adım (kendi bağıyla <c>Bound</c>) <c>BoundNeedsDecision(Shortage)</c>, jeton + 1, olay
    /// (<c>shortage-reopened</c>). (2) Onun yerine ilkinin geri alınması ⇒ kalan 500, ikinci adım (kalan ödemesiyle <c>Bound</c>,
    /// satırları bağsız; dosyası kümenin dosyası) <c>BoundNeedsDecision(Shortage)</c>; koşucu ilk adımın bağını ona devreder (Karar 14),
    /// hâli değişmez. (3) Dosyası kargolanmış adım sorulmaz. (4) <c>OrdersChanged</c> ve <c>NothingToBind</c> bekleyen korunur;
    /// zaten <c>Shortage</c> soran adımın jetonu koşulsuz + 1 (olay yok); <c>Waiting</c> adımın saklı kararı düşer, soru
    /// <c>NeedsDecision(Shortage)</c>. (5) Kalanı 0'ın altında bırakan geri alma (−100 → −20) sormaz. (6) <c>Threshold</c>'un yerine
    /// geçer; <c>Shortage</c> yeniden ödenip kalkınca havuz hâlâ eşikteyse <c>Threshold</c> yeniden sorulur.
    /// </summary>
    [Fact]
    public async Task Geri_alma_kalani_buyutunce_secmis_adim_yeniden_sorulur()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);

        // (1) İkincinin (80) geri alınması.
        var second = await PaidInTwoAsync(_factory, kit, session);
        var bound = await RunnerSeed.LoadStepAsync(kit, second.FirstStep);
        (bound.State, bound.Orders.All(o => o.BoundShipmentId == second.File)).Should().Be((PaymentShipmentStepState.Bound, true),
            "ön koşul: ilk adım kendi bağıyla Bound");
        await RevertAsync(_factory, kit, second.Second.TxId);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(second.Customer), second.Record)).Should().Be(80m);
        var reopened = await RunnerSeed.LoadStepAsync(kit, second.FirstStep);
        (reopened.State, reopened.Reason, reopened.Version, reopened.NextAttemptAt).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                bound.Version + 1, (DateTimeOffset?)null), "kalan 80: bağlı adım yeniden sorulur");
        var change = (await RunnerSeed.EventsAsync(kit, second.FirstStep)).Last(e => e.Action == BankDecisionActions.ShipmentStepChanged);
        ChangeOf(change).Should().Be(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
        change.CreatedAt.Should().Be(reopened.StateChangedAt);

        // (2) İlkinin (500) geri alınması.
        var first = await PaidInTwoAsync(_factory, kit, session);
        var rest = await RunnerSeed.LoadStepAsync(kit, first.SecondStep);
        (rest.State, rest.Orders.All(o => o.BoundShipmentId == null)).Should().Be((PaymentShipmentStepState.Bound, true),
            "ön koşul: kalan ödemesiyle Bound, satırları bağsız");
        await RevertAsync(_factory, kit, first.First.TxId);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(first.Customer), first.Record)).Should().Be(500m);
        var asked = await RunnerSeed.LoadStepAsync(kit, first.SecondStep);
        (asked.State, asked.Reason, asked.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, rest.Version + 1),
            "kümenin dosyası kargolanmamış: kalan ödemesinin adımı yeniden sorulur");
        (await ChangesAsync(kit, first.SecondStep)).Should().Equal(
            new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
        (await RunAsync(_factory, first.FirstStep)).Should().Be(StepRunOutcome.Closed, "geri alınan adım kapanır");
        var moved = await RunnerSeed.LoadStepAsync(kit, first.SecondStep);
        (moved.State, moved.Reason, moved.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, asked.Version + 1),
            "koşucu bağı ona devreder (Karar 14), hâli değişmez");
        moved.Orders.Should().OnlyContain(o => o.BoundShipmentId == first.File, "devredilen bağ satırlarında");
        (await kit.OrderAsync(first.Orders[0].Id)).ShipmentId.Should().Be(first.File, "bağ çözülmedi, devredildi");

        // (3) Dosyası kargolanmış adım sorulmaz.
        var shipped = await PaidInTwoAsync(_factory, kit, session);
        await RunnerSeed.SetFileStatusAsync(kit, shipped.File, ShipmentStatus.Shipped);
        var shippedBefore = await RunnerSeed.LoadStepAsync(kit, shipped.FirstStep);
        await RevertAsync(_factory, kit, shipped.Second.TxId);
        var shippedAfter = await RunnerSeed.LoadStepAsync(kit, shipped.FirstStep);
        (shippedAfter.State, shippedAfter.Reason, shippedAfter.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, shippedBefore.Version), "dosyası kargolanmış: sorulmaz");
        (await ChangesAsync(kit, shipped.FirstStep)).Should().NotContain(c => c.Cause == Reopened);

        // (4) Korunan sipariş soruları, koşulsuz jeton, saklı kararın düşmesi.
        var kept = await PaidInTwoAsync(_factory, kit, session);
        async Task<Guid> OtherAsync(Action<PaymentShipmentStep> shape) =>
            await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), Hex(kept.Customer),
                [new(kept.Orders[0].Id, 100m, kept.Record)], shape);
        var ordersChanged = await OtherAsync(s => Ask(s, PaymentShipmentStepReason.OrdersChanged));
        var nothing = await OtherAsync(s => Ask(s, PaymentShipmentStepReason.NothingToBind));
        var alreadyShort = await OtherAsync(s => Ask(s, PaymentShipmentStepReason.Shortage));
        var stored = await OtherAsync(s =>
        {
            s.Reason = PaymentShipmentStepReason.SessionLive;
            s.Decision = PaymentShipmentStepDecision.Hold;
        });

        await RevertAsync(_factory, kit, kept.Second.TxId);

        foreach (var (stepId, reason, why) in new[]
                 {
                     (ordersChanged, PaymentShipmentStepReason.OrdersChanged, "sipariş sorusu Shortage'tan önce gelir"),
                     (nothing, PaymentShipmentStepReason.NothingToBind, "NothingToBind'in donmuş kümesi zaten düşmüştür"),
                 })
        {
            var untouched = await RunnerSeed.LoadStepAsync(kit, stepId);
            (untouched.State, untouched.Reason, untouched.Version).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)reason, 0), why);
            (await RunnerSeed.EventsAsync(kit, stepId)).Should().BeEmpty(why);
        }
        var bumped = await RunnerSeed.LoadStepAsync(kit, alreadyShort);
        (bumped.State, bumped.Reason, bumped.Version).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, 1),
            "hâl değişmez, jeton koşulsuz + 1: işin bayat okumayla kaldırması jetonda düşer");
        (await RunnerSeed.EventsAsync(kit, alreadyShort)).Should().BeEmpty("hâl değişmedi: olay yok");
        var dropped = await RunnerSeed.LoadStepAsync(kit, stored);
        (dropped.State, dropped.Reason, dropped.Decision, dropped.NextAttemptAt, dropped.Version).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                (PaymentShipmentStepDecision?)null, (DateTimeOffset?)null, 1), "bağsız adım NeedsDecision, saklı karar düşer");
        (await ChangesAsync(kit, stored)).Should().Equal(new StepChange("waiting", "sessionlive", "needsdecision", "shortage", Reopened));
        (await RunnerSeed.LoadStepAsync(kit, kept.FirstStep)).Reason.Should().Be(PaymentShipmentStepReason.Shortage);

        // (5) −100 → −20: kalanı 0'ın altında bırakan geri alma sormaz.
        var over = await CustomerAsync(kit);
        var (three, overRecord) = await SeedRequestAsync(kit, session, over, count: 3);
        var overFirst = await ConfirmAsync(_factory, kit, over, 300m, overRecord);
        var overSecond = await ConfirmAsync(_factory, kit, over, 80m, overRecord);
        (await RunAsync(_factory, overFirst.Steps.Single().Id)).Should().Be(StepRunOutcome.Bound, "ön koşul");
        (await RunAsync(_factory, overSecond.Steps.Single().Id)).Should().Be(StepRunOutcome.Bound, "ön koşul: kalan ödemesi");
        await RunnerSeed.CancelAsync(kit, three[2].Id, DateTimeOffset.UtcNow, stamped: true);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(over), overRecord)).Should().Be(-100m, "ön koşul: etkin 280, ödenen 380");
        var overBound = await RunnerSeed.LoadStepAsync(kit, overFirst.Steps.Single().Id);
        await RevertAsync(_factory, kit, overSecond.TxId);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(over), overRecord)).Should().Be(-20m);
        var overAfter = await RunnerSeed.LoadStepAsync(kit, overFirst.Steps.Single().Id);
        (overAfter.State, overAfter.Reason, overAfter.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, overBound.Version), "−20 eksik değildir: sorulmaz");

        // (6) Threshold'un yerine geçer; Shortage kalkınca havuz hâlâ eşikteyse eşik yeniden sorulur.
        var pooled = await PaidInTwoAsync(_factory, kit, session, extraOpen: 600m);
        var threshold = await RunnerSeed.LoadStepAsync(kit, pooled.FirstStep);
        (threshold.State, threshold.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold),
            "ön koşul: havuz 1100, lisansın eşiği 1000");
        await RevertAsync(_factory, kit, pooled.Second.TxId);
        (await RunnerSeed.LoadStepAsync(kit, pooled.FirstStep)).Reason.Should().Be(PaymentShipmentStepReason.Shortage,
            "Shortage eşiğin yerine geçer");
        (await ChangesAsync(kit, pooled.FirstStep)).Last().Should().Be(
            new StepChange("boundneedsdecision", "threshold", "boundneedsdecision", "shortage", Reopened));
        await ConfirmAsync(_factory, kit, pooled.Customer, 80m, pooled.Record);
        var again = await RunnerSeed.LoadStepAsync(kit, pooled.FirstStep);
        (again.State, again.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold),
            "Shortage kalkınca havuz hâlâ eşikte: eşik yeniden sorulur");
        (await ChangesAsync(kit, pooled.FirstStep)).Last().Should().Be(
            new StepChange("boundneedsdecision", "shortage", "boundneedsdecision", "threshold", Settled));
    }

    /// <summary>
    /// Tek tahsisin geri alınması da yeniden sordurur (Karar 19; S3b Görev 14'ün ucu): 500 + 80'e 500 ⇒ <c>Shortage</c>; müşterinin 80'lik
    /// dekontu (bayrak açık) kalanı kapatır, soru kalkar, koşucu bağlar (<c>Bound</c>). Dekontun tahsisi tek başına geri alınınca kalan
    /// 80: adım <c>BoundNeedsDecision(Shortage)</c>, jeton + 1, olay.
    /// </summary>
    [Fact]
    public async Task Tek_tahsisin_geri_alinmasi_da_yeniden_sordurur()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (_, record) = await SeedRequestAsync(kit, session, customer);
        var asked = (await ConfirmAsync(_factory, kit, customer, 500m, record)).Steps.Single();
        var receipt = await ReceiptAsync(kit, customer, 80m);
        await ApproveReceiptAsync(_factory, kit, receipt);
        (await RunnerSeed.LoadStepAsync(kit, asked.Id)).State.Should().Be(PaymentShipmentStepState.Waiting,
            "ön koşul: dekont tahsisi soruyu kaldırdı");
        (await RunAsync(_factory, asked.Id)).Should().Be(StepRunOutcome.Bound, "ön koşul: koşucu bağladı");
        var bound = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        var allocation = await kit.ReadDbAsync(db =>
            db.PaymentExpectationAllocations.AsNoTracking().SingleAsync(a => a.PaymentId == receipt));

        AllocationReverseReply reply;
        using (var scope = _factory.Services.CreateScope())
            reply = await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ReverseAllocationAsync(
                kit.CustomerId, allocation.Id, Guid.NewGuid(), OwnerAtPanel, CancellationToken.None);

        reply.Kind.Should().Be(AllocationReverseKind.Ok);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), record)).Should().Be(80m);
        var reopened = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        (reopened.State, reopened.Reason, reopened.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, bound.Version + 1));
        (await ChangesAsync(kit, asked.Id)).Last().Should().Be(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
    }

    /// <summary>
    /// İptalin geri alınması soru doğurmaz (Karar 19): 380 → 280 (bir iptal), 100 + 180 ödendi, iki adım bağlandı; iptal geri alınınca
    /// küme H1'e döner, kalan 100 olur; geri alma (onay ya da tahsis) değildir: iş adımlara dokunmaz, yeniden sorma yok.
    /// </summary>
    [Fact]
    public async Task Iptalin_geri_alinmasi_soru_dogurmaz()
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await BankKitAsync(factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, session, customer, count: 3);
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddHours(-4), stamped: true);
        var hundred = (await ConfirmAsync(factory, kit, customer, 100m, record)).Steps.Single();
        var rest = (await ConfirmAsync(factory, kit, customer, 180m, record)).Steps.Single();
        (await RunAsync(factory, hundred.Id)).Should().Be(StepRunOutcome.Bound, "ön koşul");
        (await RunAsync(factory, rest.Id)).Should().Be(StepRunOutcome.Bound, "ön koşul: kalan ödemesi");
        var before = new[] { await RunnerSeed.LoadStepAsync(kit, hundred.Id), await RunnerSeed.LoadStepAsync(kit, rest.Id) };
        await kit.WithDbAsync(async db =>
        {
            var order = await db.Orders.SingleAsync(o => o.Id == orders[2].Id);
            order.CancelledAt = null;
            order.CancelReason = null;
            order.CancelSetAt = DateTimeOffset.UtcNow;
        });
        (await RunnerSeed.RemainingAsync(factory, kit, Hex(customer), record)).Should().Be(100m,
            "ön koşul: iptal geri alındı, etkin 380, ödenen 280");

        await RunJobAsync(factory);

        foreach (var step in before)
        {
            var after = await RunnerSeed.LoadStepAsync(kit, step.Id);
            (after.State, after.Reason, after.Version).Should().Be((step.State, step.Reason, step.Version), "iptalin geri alınması sormaz");
            (await ChangesAsync(kit, step.Id)).Should().NotContain(c => c.Cause == Reopened);
        }
    }

    /// <summary>
    /// Kalkan <c>Shortage</c>'ın saklanmış kararı düşer, başka nedenin kararı kalır (Karar 19; Görev 6 karşı denetiminin F1'i:
    /// <c>ShortageTracker</c> saklı kararın her uygulanışını korur). 500 + 80 isteğinde 500 ödendi, canlı yayında "Alıcı öder"
    /// saklandı (adım <c>Waiting</c>/<c>SessionLive</c>, kart kararının olayı <c>ReasonCode</c> <c>Shortage</c>); bekleyen sayılmayan
    /// bu adımı ikinci "Evet"in tahsisi taramaz. Devirde: ikinci "Evet" 80 (kalan 0) ⇒ koşucu kararı uygulamaz, normal bağ (<c>Bound</c>,
    /// karar boş, dosya <c>Pending</c>, <c>ShipmentDecisionApplied</c> yok); aynısı nedensiz 80'in adımı kümeyi önce bağlarsa da (kalan
    /// ödemesi yolu: (a)); 100'lük iptal (kalan −20) ⇒ karar düşer, normal bağ, onaydan sonraki iptal sorulur
    /// (<c>BoundNeedsDecision(OrdersChanged)</c>, Karar 21 b). <c>RecipientPays</c>'e verilmiş saklı karar kalır; okunmayan birimde
    /// (okuyucunun 20 kapsam ve süre sınırı dışında) karar uygulanır. Alıcı ödemeli kişinin kargo istenmemiş isteğinde (500, eşiğin
    /// altında; 400 ödendi, ikinci "Evet" 100, kişi bayrağı ikinci ödemenin adımı nedensiz doğduktan sonra açılır) karar düşünce
    /// "kalkınca" dalı öbür nedenlere bakar: (c)'de de (a)'da da <c>BoundNeedsDecision(RecipientPays)</c>, dosya <c>Pending</c>,
    /// <c>ShipmentDecisionApplied</c> yok.
    /// </summary>
    [Theory]
    [InlineData("ikinci Evet")]
    [InlineData("ikinci Evet, kalan ödemesi önce bağlar")]
    [InlineData("iptal")]
    [InlineData("RecipientPays nedeni")]
    [InlineData("okunmayan birim")]
    [InlineData("ikinci Evet, alıcı ödemeli kişi")]
    [InlineData("ikinci Evet, kalan ödemesi önce bağlar, alıcı ödemeli kişi")]
    public async Task Kalkan_Shortagein_saklanmis_karari_duser_baska_nedeninki_kalir(string yol)
    {
        var kit = await BankKitAsync(_factory);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var now = DateTimeOffset.UtcNow;
        var unread = yol == "okunmayan birim";
        var recipientPays = yol.EndsWith("alıcı ödemeli kişi", StringComparison.Ordinal);
        var restFirst = yol.StartsWith("ikinci Evet, kalan ödemesi önce bağlar", StringComparison.Ordinal);
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, live, customer, at: unread ? now.AddDays(-30) : now.AddHours(-5),
            fee: recipientPays ? 0m : 80m);
        var paidAmount = unread ? 580m : recipientPays ? 400m : 500m;
        var payment = await RunnerSeed.PaymentAsync(kit, paidAmount);
        await RunnerSeed.AllocateAsync(kit, payment, record, paidAmount, unread ? now.AddDays(-29) : now.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, Hex(customer), orders.Select(o => new RunnerSeed.Row(o.Id, 100m, record)),
            s =>
            {
                s.Reason = PaymentShipmentStepReason.SessionLive;
                s.Decision = PaymentShipmentStepDecision.RecipientPays;
            });
        await DecidedAsync(kit, stepId, payment,
            yol == "RecipientPays nedeni" ? PaymentShipmentStepReason.RecipientPays : PaymentShipmentStepReason.Shortage,
            PaymentShipmentStepDecision.RecipientPays, now.AddHours(-1));
        var stored = await RunnerSeed.LoadStepAsync(kit, stepId);
        Guid? restStep = null;
        if (yol is "ikinci Evet" or "ikinci Evet, kalan ödemesi önce bağlar" or "RecipientPays nedeni" || recipientPays)
        {
            restStep = (await ConfirmAsync(_factory, kit, customer, recipientPays ? 100m : 80m, record)).Steps.Single().Id;
            (await RunnerSeed.LoadStepAsync(kit, stepId)).Should().BeEquivalentTo(
                new { stored.State, stored.Reason, stored.Decision, stored.Version },
                "bekleyen sayılmayan adımı tahsis taramaz: saklı karar yalnız uygulanırken etkilidir");
        }
        // Bayrak ikinci ödemenin adımı nedensiz doğduktan sonra (alıcı ödemeli kişide doğum RecipientPays sorardı, kalan ödemesi
        // kümeyi bağlayamazdı); kalkınca dalı onu koşuda okur.
        if (recipientPays) await SetRecipientPaysAsync(kit, customer);
        if (yol == "iptal") await RunnerSeed.CancelAsync(kit, orders[4].Id, now.AddMinutes(-30), stamped: true);
        if (unread) await CrowdOutAsync(kit, customer);
        else
            (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), record)).Should().Be(yol == "iptal" ? -20m : 0m,
                $"ön koşul ({yol})");
        await RunnerSeed.ReleaseAsync(kit, live);
        if (restFirst)
            (await RunAsync(_factory, restStep!.Value)).Should().Be(StepRunOutcome.Bound,
                "ön koşul: nedensiz ikinci ödemenin adımı kümeyi bağlar");

        var outcome = await RunAsync(_factory, stepId);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var applied = (await RunnerSeed.EventsAsync(kit, stepId))
            .Where(e => e.Action == BankDecisionActions.ShipmentDecisionApplied).ToList();
        var file = await kit.ShipmentAsync((await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value);
        switch (yol)
        {
            case "RecipientPays nedeni":
            case "okunmayan birim":
                outcome.Should().Be(StepRunOutcome.Bound, yol);
                (step.State, step.Decision).Should().Be(
                    (PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays),
                    $"{yol}: saklı karar uygulanır");
                applied.Should().ContainSingle(yol);
                file.Status.Should().Be(ShipmentStatus.RecipientPays, yol);
                break;
            case "iptal":
                outcome.Should().Be(StepRunOutcome.NeedsDecision);
                (step.State, step.Reason, step.Decision).Should().Be(
                    (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged,
                        (PaymentShipmentStepDecision?)null),
                    "kalan −20: karar düşer, normal bağ; ödenmiş ürün onaydan sonra iptal edildi (Karar 21 b)");
                applied.Should().BeEmpty("karar uygulanmadı");
                file.Status.Should().Be(ShipmentStatus.Pending);
                foreach (var order in orders.Take(4))
                    (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file.Id, "siparişler bağlı");
                (await kit.OrderAsync(orders[4].Id)).ShipmentId.Should().BeNull("iptal edilen bağlanmaz");
                break;
            case "ikinci Evet, alıcı ödemeli kişi":
            case "ikinci Evet, kalan ödemesi önce bağlar, alıcı ödemeli kişi":
                outcome.Should().Be(StepRunOutcome.NeedsDecision, yol);
                (step.State, step.Reason, step.Decision).Should().Be(
                    (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.RecipientPays,
                        (PaymentShipmentStepDecision?)null),
                    $"{yol}: kalan 0, karar düşer; kalkınca öbür nedenler yeniden bakılır, alıcı-öder sorusu tutuyor (Karar 19)");
                applied.Should().BeEmpty($"{yol}: saklı karar uygulanmadı");
                file.Status.Should().Be(ShipmentStatus.Pending, yol);
                break;
            default:
                outcome.Should().Be(StepRunOutcome.Bound, yol);
                (step.State, step.Reason, step.Decision).Should().Be(
                    (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null),
                    $"{yol}: kalan 0, karar düşer, normal bağ");
                applied.Should().BeEmpty($"{yol}: ödenmiş kargo yeniden istenmez");
                file.Status.Should().Be(ShipmentStatus.Pending, yol);
                break;
        }
    }

    /// <summary>
    /// Koşucunun kalan okuması bu denemenin bağlarını görür (kontrolcü kararı 4; Karar 19'a ek). (c) yolunda deneme adımın
    /// satırlarını bellekte bağlar, saklı karar ilk kayıttan önce okunur (Karar 17 a); okuyucu adımın satırlarını bindirmeyle
    /// bellekten okur, bağlı satırın onay fiyatı etkin tutara girer (Karar 8e). Kalan: 5×100 + 80'lik istekte X onaydan önce 80'e
    /// indi; 480 ödendi (adım <c>Shortage</c>, X'in satırının onay fiyatı 80), canlı yayında "Alıcı öder" saklandı
    /// (<c>Waiting</c>/<c>SessionLive</c>); X yeniden 100 oldu; ikinci "Evet" 80: bağsız okumada kalan 20, bağlı okumada 0. Koşucu
    /// birinci adımı (c) yolundan bağlar (ikinci ödemenin adımı önce bağlasaydı kalan ödemesi, (a) olurdu; önce birinci koşar): karar
    /// uygulanmaz, "kalkınca" dalı (alıcı-öder ve eşik sorulmaz) ⇒ <c>Bound</c>, karar boş, dosya <c>Pending</c>,
    /// <c>ShipmentDecisionApplied</c> yok; yoksa müşteri ödediği kargoyu kapıda bir daha öderdi. Alıcı-öder sorusu da aynı okumayı
    /// kullanır: kargo istenmemiş istekte (5×100, net 500, istekteki eşik 500) 400 ödendi, X aynı yoldan geçti, ikinci "Evet" 100
    /// (kalan iki okumada da 0); kişi alıcı ödemeli. Bağlı okumada X'in onay fiyatı sayılan toplamı eşiğin altına indirir, ücret doğar
    /// (istenip ödenmiş sayılır, Karar 6): "Alıcı öder" sorulmaz, <c>Bound</c>; bağsız okumada ücret yoktur, soru sorulurdu.
    /// </summary>
    [Theory]
    [InlineData("kalan")]
    [InlineData("alıcı-öder sorusu")]
    public async Task Kosucunun_kalan_okumasi_bu_denemenin_baglarini_gorur(string vaka)
    {
        var kit = await BankKitAsync(_factory);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var now = DateTimeOffset.UtcNow;
        var recipientPays = vaka == "alıcı-öder sorusu";
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, live, customer, fee: recipientPays ? 0m : 80m);
        var repriced = orders[4];
        await RunnerSeed.SetPriceAsync(kit, repriced.Id, 80m);
        var firstAmount = recipientPays ? 400m : 480m;
        var payment = await RunnerSeed.PaymentAsync(kit, firstAmount);
        await RunnerSeed.AllocateAsync(kit, payment, record, firstAmount, now.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, Hex(customer),
            orders.Select(o => new RunnerSeed.Row(o.Id, o.Id == repriced.Id ? 80m : 100m, record)),
            s =>
            {
                s.Reason = PaymentShipmentStepReason.SessionLive;
                s.Decision = PaymentShipmentStepDecision.RecipientPays;
            });
        await DecidedAsync(kit, stepId, payment, PaymentShipmentStepReason.Shortage, PaymentShipmentStepDecision.RecipientPays,
            now.AddHours(-1));
        await RunnerSeed.SetPriceAsync(kit, repriced.Id, 100m);
        await ConfirmAsync(_factory, kit, customer, recipientPays ? 100m : 80m, record);
        // Bayrak ikinci ödemenin adımı doğduktan sonra (Kalkan_ testindeki gibi): kalkınca dalı onu koşuda okur.
        if (recipientPays) await SetRecipientPaysAsync(kit, customer);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(recipientPays ? ((decimal?)0m, 0m) : ((decimal?)20m, 80m),
            $"ön koşul ({vaka}): bağsız okuma (X'in onay fiyatı sayılmaz)");
        await RunnerSeed.ReleaseAsync(kit, live);

        var outcome = await RunAsync(_factory, stepId);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        var bound = RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(kit, stepId))
            .Single(e => e.Action == BankDecisionActions.ShipmentBound));
        (bound.ShipmentId, bound.Bound, bound.Live).Should().Be(((Guid?)file, 5, 0),
            $"yol (c) ({vaka}): adım kümeyi bu koşuda bağladı");
        step.Orders.Should().OnlyContain(o => o.BoundShipmentId == file, "satırlar bu koşunun bağını taşır");
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)0m, 80m),
            $"{vaka}: bağlı okuma (X'in onay fiyatı 80 sayılır)");
        outcome.Should().Be(StepRunOutcome.Bound, vaka);
        (step.State, step.Reason, step.Decision).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null),
            $"{vaka}: kalan bu denemenin bağıyla 0, karar düşer; kalkınca dalında alıcı-öder ve eşik sorulmaz");
        (await RunnerSeed.EventsAsync(kit, stepId)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied,
            $"{vaka}: saklı karar uygulanmadı");
        (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Pending, vaka);
    }

    /// <summary>
    /// Okunmayan birimde soru kalkmaz (Karar 19: okuyucunun 20 kapsam ve süre sınırı dışındaki birim bilinmiyor sayılır, temkinli): tam
    /// ödenmiş (580) eski ve süresi geçmiş isteğin <c>Shortage</c> sorusu kişinin 20 yeni kapsamı varken iş geçince kalır (jeton aynı,
    /// olay yok); aynı kayıt sınır içindeyse (yeni kapsam yok) kalan 0 okunur, soru kalkar.
    /// </summary>
    [Fact]
    public async Task Okunmayan_birimde_soru_kalkmaz()
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await BankKitAsync(factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var steps = new Dictionary<string, Guid>();
        foreach (var vaka in new[] { "okunmayan", "okunan" })
        {
            var customer = await CustomerAsync(kit);
            var (orders, record) = await SeedRequestAsync(kit, session, customer, at: now.AddDays(-30));
            var payment = await RunnerSeed.PaymentAsync(kit, 580m);
            await RunnerSeed.AllocateAsync(kit, payment, record, 580m, now.AddDays(-29));
            steps[vaka] = await RunnerSeed.StepAsync(kit, payment, Hex(customer),
                orders.Select(o => new RunnerSeed.Row(o.Id, 100m, record)), s => Ask(s, PaymentShipmentStepReason.Shortage));
            if (vaka == "okunmayan") await CrowdOutAsync(kit, customer);
        }

        await RunJobAsync(factory);

        var kept = await RunnerSeed.LoadStepAsync(kit, steps["okunmayan"]);
        (kept.State, kept.Reason, kept.Version).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, 0),
            "kapsam okuyucunun sınırı dışında: kalan bilinmiyor, soru kalkmaz");
        (await RunnerSeed.EventsAsync(kit, steps["okunmayan"])).Should().BeEmpty();
        (await ChangesAsync(kit, steps["okunan"])).First().Should().Be(
            new StepChange("needsdecision", "shortage", "waiting", null, Settled), "sınır içinde kalan 0 okunur, soru kalkar");
    }

    /// <summary>
    /// Tahsisin kaldırması kalanı adımın jetonundan SONRA okur (Karar 19: "Version koşulsuz + 1 (işin bayat okumayla kaldırması
    /// jetonda düşer)"; 5 dakikalık işin sırası). "Evet" ödeyen kişiyi işlemin başında okur, bekleyen adımı tahsisten sonra yükler;
    /// karar kilidi paylaşımlıdır. Arada başka birimin geri alınması commit ederse (o birimin kalanı 0'ın üstüne çıkar, onu seçmiş adım
    /// hâli aynı yeniden sorulur, jetonu + 1) adım yeni jetonla yüklenir: bayat okumayla karar verilseydi kayıt jetonda düşmez, soru
    /// kalkar, koşucu ödenmemiş birimin siparişlerini bağlardı (yeniden soran yol kalmaz). Sıra belirlenimli kurulur: izleyiciye
    /// geri almadan önce alınmış ödeme öncesi okuma verilir. İlk ödemenin adımı eski isteğin (5×100 + 80) ve yeni isteğin
    /// (100 + 80) birimlerini seçer; 100 ⇒ <c>Shortage</c>; eski birimi 480'lik ikinci ödeme kapatır (yeni birim 180 eksik, soru
    /// sürer); "Evet"in okuması alınır; ikinci ödeme geri alınır (eski birim 480 açık); yeni birimi kapatan 180'lik tahsis soruyu
    /// kaldırmaz: hâl, neden ve jeton geri almanınki, kaldırma olayı yok, tetik yok.
    /// </summary>
    [Fact]
    public async Task Tahsisin_bayat_okumasi_baska_birimin_geri_alinmasini_kacirmaz()
    {
        var kit = await BankKitAsync(_factory);
        var customer = await CustomerAsync(kit);
        var (_, olderRecord) = await SeedRequestAsync(kit, await kit.SeedSessionAsync(Kit.Phase.Released), customer,
            at: DateTimeOffset.UtcNow.AddHours(-6));
        var (_, newerRecord) = await SeedRequestAsync(kit, await kit.SeedSessionAsync(Kit.Phase.Released), customer, count: 1);
        var asked = (await ConfirmAsync(_factory, kit, customer, 100m, olderRecord, newerRecord)).Steps.Single();
        asked.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 100 < 580 + 180");
        var closing = await ConfirmAsync(_factory, kit, customer, 480m, olderRecord);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), olderRecord)).Should().Be(0m, "ön koşul: ikinci ödeme kapattı");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), newerRecord)).Should().Be(180m, "ön koşul: yeni birim eksik");
        (await RunnerSeed.LoadStepAsync(kit, asked.Id)).Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: soru sürer");

        PersonExpectations stale;
        using (var scope = _factory.Services.CreateScope())
            stale = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
                kit.LicenseId, customer, 180m, DateTimeOffset.UtcNow, CancellationToken.None);
        await RevertAsync(_factory, kit, closing.TxId);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), olderRecord)).Should().Be(480m, "ön koşul: geri alma açtı");
        var reasked = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        (reasked.State, reasked.Reason, reasked.Version).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, asked.Version + 1),
            "ön koşul: geri alma hâli aynı yeniden sordu, jeton + 1");

        IReadOnlyList<Guid> waiting;
        using (var scope = _factory.Services.CreateScope())
        {
            var lines = PaymentExpectationMath.AllocateConfirm(PaymentAllocationWriter.ConfirmUnits(stale, [newerRecord]), 180m);
            lines.Should().Equal(new[] { new AllocationLine(newerRecord, 180m) }, "ön koşul: tahsis yeni birimi kapatır");
            waiting = await scope.ServiceProvider.GetRequiredService<ShortageTracker>().LiftOnAllocationAsync(
                kit.LicenseId, stale, lines, Guid.NewGuid(), DateTimeOffset.UtcNow, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().SaveChangesAsync();
        }

        waiting.Should().BeEmpty("soru kalkmadı: tetik yok");
        var kept = await RunnerSeed.LoadStepAsync(kit, asked.Id);
        (kept.State, kept.Reason, kept.Version).Should().Be((reasked.State, reasked.Reason, reasked.Version),
            "eski birimin 480'lik kalanı adımın jetonundan sonra okunur: soru kalır");
        (await ChangesAsync(kit, asked.Id)).Should().BeEmpty("kaldırma olayı yok");
    }

    /// <summary>
    /// <c>Shortage</c> kararı aynı ödemenin kardeş adımlarının bağlanma sırasından bağımsızdır (kontrolcü kararı 6, Örnek 1: indirim
    /// yönü). Aynı kişinin IG ve TT satırı; 3 IG + 2 TT siparişi × 100 + 80 kargo (580); TT onaydan önce 80'e indi, 480 ödendi (etkin
    /// 540, <c>Shortage</c>; adımlar IG onay fiyatı 100, TT 80); iki karta oturum canlıyken "Alıcı öder" saklandı; TT yeniden 100; 60
    /// daha ödendi (540). Bağsız TT'yle kalan 40, bağlı TT'yle 0: doğru sonuç iki kararın da düşmesidir. Bugünkü kodda IG önce koşarsa
    /// TT'yi bağsız okur, kararı uygular, IG dosyası alıcı ödemeli olur (müşteri kargo dahil ödemişken kargoyu kapıda bir daha öder).
    /// IG'nin ilk koşusu ertelenir: düz okumada kalan 40, öngörülü okumada (TT'nin bekleyen bağıyla) 0; bu denemenin bağları kaydedilir
    /// (IG siparişleri bağlı, <c>ShipmentBound</c>), adım <c>Waiting</c> kalır, karar aynı, neden boş, deneme 0, sıradaki deneme dört
    /// dakika sonra, hâl anı aynı, jeton + 1, sonuç <see cref="StepRunOutcome.Waiting"/>. TT koşunca bekleyen bağ kalmaz, karar düşer;
    /// IG'nin sonraki denemesi de düşürür. TT önce koşarsa iki karar da hemen düşer. İki sırada da son hâl <c>Bound</c>,
    /// <c>ShipmentDecisionApplied</c> yok, iki dosya <c>Pending</c> (kişi alıcı ödemeli değil, havuz eşiğin altında: soru yok).
    /// </summary>
    [Theory]
    [InlineData("IG önce")]
    [InlineData("TT önce")]
    public async Task Shortage_karari_kardes_adimlarin_baglanma_sirasindan_bagimsiz_indirim_yonu(string sira)
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(40m, "ön koşul: TT bağsız, onay fiyatı sayılmaz");

        if (sira == "IG önce")
        {
            var before = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            var started = DateTimeOffset.UtcNow;
            var deferred = await RunAsync(_factory, s.IgStep);
            var ended = DateTimeOffset.UtcNow;

            deferred.Should().Be(StepRunOutcome.Waiting, "düz okumada kalan 40, öngörülü okumada 0: Belirsiz, karar ertelenir");
            var waiting = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            (waiting.State, waiting.Reason, waiting.Decision, waiting.Attempts, waiting.Version, waiting.StateChangedAt).Should().Be(
                (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
                    (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, 0, before.Version + 1, before.StateChangedAt),
                "hâl değişmedi: karar aynı, neden boş, deneme 0 (erteleme sayılmaz), jeton + 1");
            waiting.NextAttemptAt.Should().BeOnOrAfter(started + PaymentShipmentStepRunner.RetryDelay)
                .And.BeOnOrBefore(ended + PaymentShipmentStepRunner.RetryDelay);
            var file = (await kit.OrderAsync(s.IgOrders[0].Id)).ShipmentId;
            file.Should().NotBeNull("bu denemenin bağları kaydedildi");
            foreach (var order in s.IgOrders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file);
            waiting.Orders.Should().OnlyContain(o => o.BoundShipmentId == file, "satırlar bu denemenin bağını taşır");
            var events = await RunnerSeed.EventsAsync(kit, s.IgStep);
            RunnerSeed.BoundOf(events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound).Subject)
                .Should().BeEquivalentTo(new { ShipmentId = file, Bound = 3, Live = 0 });
            events.Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied, "saklı karar uygulanmadı");
            (await kit.ShipmentAsync(file!.Value)).Status.Should().Be(ShipmentStatus.Pending);

            (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "TT'nin bağıyla kalan 0, bekleyen bağ kalmadı");
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, "sonraki deneme: kalan 0, karar düşer");
        }
        else
        {
            (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "TT'nin bağıyla kalan iki okumada da 0");
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound);
        }

        await SiblingsSettledAsync(kit, s, decision: null, ShipmentStatus.Pending, $"{sira}: kalan 0, iki karar da düşer");
        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(0m, "hepsi bağlandı: TT'nin onay fiyatı sayılır");
    }

    /// <summary>
    /// Örnek 2, ücretsiz istek yönü (kontrolcü kararı 6): bağlı kardeşin onay fiyatı ürünleri eşiğin altına indirir, ücret doğar, kalan
    /// büyür. İstek 4 IG + 2 TT siparişi × 100 (600, eşik 500: ücretsiz); bir IG siparişi onaydan önce iptal edildi; TT onaydan önce
    /// 80'e indi, 480 ödendi; iki karta "Alıcı öder" saklandı; TT yeniden 100; 20 daha ödendi (500). Bağsız TT'yle ürünler 500 (eşikte,
    /// ücret yok, kalan 0), bağlı TT'yle 460 + 80 = 540 (kalan 40): doğru sonuç iki kararın da uygulanmasıdır (iki dosya alıcı ödemeli,
    /// iki <c>ShipmentDecisionApplied</c>). Bugünkü kodda IG önce koşarsa kalan 0 okunur, IG'nin kararı düşer (IG kargosunu satıcı öder),
    /// TT'ninki uygulanır. IG'nin ilk koşusu ertelenir (düz 0, öngörülü 40); TT önce koşarsa iki okuma da 40, karar uygulanır.
    /// Kontrolcünün Örnek 2'si (istek 500) okuyucunun tavanına (etkin tutar en çok istenen tutar) takılır, kalan iki okumada da 0 olurdu:
    /// istek 600'e çıkarıldı, iptal edilen IG siparişi ürünleri istenenin altında tutar.
    /// </summary>
    [Theory]
    [InlineData("IG önce")]
    [InlineData("TT önce")]
    public async Task Shortage_karari_kardes_adimlarin_baglanma_sirasindan_bagimsiz_ucretsiz_istek_yonu(string sira)
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 480m, more: 20m);
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)0m, 0m),
            "ön koşul: TT bağsız, ürünler 500 (eşikte), ücret yok");

        if (sira == "IG önce")
        {
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Waiting, "düz okumada kalan 0, öngörülü okumada 40: ertelenir");
            (await RunnerSeed.LoadStepAsync(kit, s.IgStep)).Decision.Should().Be(PaymentShipmentStepDecision.RecipientPays,
                "karar aynı kalır");
            (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "TT'nin bağıyla kalan 40: karar uygulanır");
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, "sonraki deneme: kalan 40, karar uygulanır");
        }
        else
        {
            (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "TT'nin bağıyla kalan iki okumada da 40");
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound);
        }

        await SiblingsSettledAsync(kit, s, PaymentShipmentStepDecision.RecipientPays, ShipmentStatus.RecipientPays,
            $"{sira}: kalan 40, iki karar da uygulanır");
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)40m, 80m),
            "hepsi bağlandı: TT'nin onay fiyatı ürünleri 460'a indirir, ücret doğar");
    }

    /// <summary>
    /// Kapandı, kalkınca alıcı-öder sorusunun cevabı iki okumada aynıysa sayılır (kontrolcü kararı 6). Kontrolcünün Örnek 2 sayıları:
    /// istek 3 IG + 2 TT × 100 (500, ücretsiz); TT onaydan önce 80, 480 ödendi; iki karta "Alıcı öder" saklandı; TT yeniden 100; 20 daha
    /// ödendi (500); kişi alıcı ödemeli (lisansın eşiği 1000). Kalan iki okumada da 0 (etkin tutar istenen tutarda tavanlanır), ama
    /// bağsız TT'yle ücret yok (alıcı-öder sorulurdu), bağlı TT'yle ücret doğup ödenmiş (Karar 6: sorulmaz). Bugünkü kodda IG önce koşarsa
    /// "kalkınca" dalı TT'yi bağsız okur, IG <c>BoundNeedsDecision(RecipientPays)</c> olur, TT ise sorulmadan <c>Bound</c>. IG'nin ilk
    /// koşusu ertelenir (cevaplar ayrışıyor: Belirsiz); iki sırada da son hâl <c>Bound</c>, karar düşer, alıcı-öder sorulmaz.
    /// </summary>
    [Theory]
    [InlineData("IG önce")]
    [InlineData("TT önce")]
    public async Task Kalkinca_alici_oder_cevabi_kardesin_bagina_bagliysa_karar_ertelenir(string sira)
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 0m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 20m);
        var person = Guid.ParseExact(s.Ig, "N");
        await SetRecipientPaysAsync(kit, Guid.ParseExact(s.Tt, "N"));
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)0m, 0m), "ön koşul: TT bağsız, ücret yok");

        if (sira == "IG önce")
        {
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Waiting,
                "kalan iki okumada da 0, ama alıcı-öder cevabı ayrışıyor: Belirsiz, ertelenir");
            (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound);
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound);
        }
        else
        {
            (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "iki okumada da ücret doğmuş: cevap aynı");
            (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound);
        }

        await SiblingsSettledAsync(kit, s, decision: null, ShipmentStatus.Pending,
            $"{sira}: kalan 0, karar düşer; doğup ödenen kargo istenip ödenmiş sayılır, alıcı-öder sorulmaz");
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)0m, 80m), "hepsi bağlandı: ücret doğdu");
    }

    /// <summary>
    /// Belirsiz'de 5 dakikalık iş kaldırmaz (kontrolcü kararı 6, çağıranlar (2)): ödemenin IG adımı kendi bağıyla
    /// <c>BoundNeedsDecision(Shortage)</c>, TT kardeşi bağsız <c>Waiting</c> (yayın canlı, vadesi gelmemiş: bekleyen bağ). Ücretsiz
    /// istekte (Örnek 2'nin sayıları) düz okumada kalan 0, öngörülü okumada 40: iş soruyu kaldırmaz (bugünkü kod kaldırırdı); TT
    /// bağlanınca kalan 40, soru doğru olarak kalır. İndirim yönünde (Örnek 1'in sayıları) düz okumada kalan 40, öngörülü okumada 0: iş
    /// kaldırmaz; TT bağlanınca kalan 0, sonraki tık kaldırır (<c>Bound</c>, <c>shortage-settled</c>).
    /// </summary>
    [Fact]
    public async Task Belirsizde_is_Shortage_sorusunu_kaldirmaz_kardes_baglaninca_dogru_karar()
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await BankKitAsync(factory);
        var seeded = new Dictionary<string, (RunnerSeed.Siblings Siblings, PaymentShipmentStep Asked)>();
        foreach (var (vaka, fee, igOrders, cancelledIg, more, remaining) in new[]
                 {
                     ("ücretsiz istek", 0m, 4, 1, 20m, 0m),
                     ("indirim", 80m, 3, 0, 60m, 40m),
                 })
        {
            var s = await RunnerSeed.SiblingsAsync(kit, fee, igOrders, cancelledIg, 480m, more,
                step => step.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1));
            await kit.WithDbAsync(async db =>
                Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
            await BindWhileAskingAsync(kit, s.IgStep);
            (await AmountsAsync(factory, kit, Guid.ParseExact(s.Ig, "N"), s.Record)).Remaining.Should().Be(remaining,
                $"ön koşul ({vaka}): düz okuma, TT bağsız");
            seeded[vaka] = (s, await RunnerSeed.LoadStepAsync(kit, s.IgStep));
        }

        await RunJobAsync(factory);

        foreach (var (vaka, (s, asked)) in seeded)
        {
            var kept = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            (kept.State, kept.Reason, kept.Version).Should().Be(
                (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, asked.Version),
                $"{vaka}: iki okuma ayrışıyor (Belirsiz), iş kaldırmaz");
            (await ChangesAsync(kit, s.IgStep)).Should().BeEmpty(vaka);
        }

        foreach (var (s, _) in seeded.Values)
        {
            await RunnerSeed.ReleaseAsync(kit, s.Session);
            (await RunAsync(factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: kardeş bağlandı");
        }

        await RunJobAsync(factory);

        var (free, freeAsked) = seeded["ücretsiz istek"];
        var still = await RunnerSeed.LoadStepAsync(kit, free.IgStep);
        (still.State, still.Reason, still.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, freeAsked.Version),
            "kardeş bağlandı: kalan 40, soru doğru olarak kalır");
        (await AmountsAsync(factory, kit, Guid.ParseExact(free.Ig, "N"), free.Record)).Remaining.Should().Be(40m);
        var (cut, cutAsked) = seeded["indirim"];
        var lifted = await RunnerSeed.LoadStepAsync(kit, cut.IgStep);
        (lifted.State, lifted.Reason, lifted.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, cutAsked.Version + 1),
            "kardeş bağlandı: kalan 0, sonraki tık kaldırır; havuz eşiğin altında");
        (await ChangesAsync(kit, cut.IgStep)).Should().Equal(new StepChange("boundneedsdecision", "shortage", "bound", null, Settled));
    }

    /// <summary>
    /// Belirsiz'de tahsis kaldırmaz (kontrolcü kararı 6; bu yazımın farkı iki okumaya da eklenir): ücretsiz istekte (Örnek 2'nin
    /// sayıları) IG ve TT adımı <c>NeedsDecision(Shortage)</c> (480 &lt; 540; TT onaydan önce 80'di, yeniden 100): düz okumada kalan 20,
    /// öngörülü okumada (iki adımın bekleyen bağıyla) 60. 20'lik "Evet" farkı düz okumada kapatır, öngörülü okumada kapatmaz (kalan
    /// 40): iki soru da kalır (jeton aynı, olay ve tetik yok). Bugünkü kod ikisini de kaldırırdı.
    /// </summary>
    [Fact]
    public async Task Belirsizde_tahsis_Shortage_sorusunu_kaldirmaz()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 480m, more: 0m,
            step => Ask(step, PaymentShipmentStepReason.Shortage));
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(20m, "ön koşul: düz okumada etkin 500");

        await ConfirmAsync(_factory, kit, person, 20m, s.Record);

        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(0m, "düz okumada fark kalanı kapatır");
        foreach (var stepId in new[] { s.IgStep, s.TtStep })
        {
            var kept = await RunnerSeed.LoadStepAsync(kit, stepId);
            (kept.State, kept.Reason, kept.Version).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, 0),
                "öngörülü okumada kalan 40: Belirsiz, tahsis kaldırmaz");
            (await ChangesAsync(kit, stepId)).Should().BeEmpty();
        }
        StepRuns(_factory, [s.IgStep, s.TtStep]).Should().BeEmpty("kalkan adım yok: tetik yok");
    }

    /// <summary>
    /// <c>decide</c>'ın yolu (<see cref="ShortageTracker.LiftIfSettledAsync"/>'in <c>Waiting</c> olmayan dalı; Görev 11) Belirsiz'de
    /// hiçbir şey yazmaz (kontrolcü kararı 6, çağıranlar (2)): IG adımı izlenen <c>NeedsDecision(Shortage)</c>, TT kardeşi de; indirim
    /// yönünde (Örnek 1'in sayıları) düz okumada kalan 40, öngörülü okumada (izlenen adımın kendi bağsız satırları da öngörülür) 0 ⇒
    /// <see cref="ShortageLift.Undetermined"/>, izleyicide değişiklik yok; adım ve olaylar aynı.
    /// </summary>
    [Fact]
    public async Task Decide_yolu_Belirsizde_Undetermined_doner_hicbir_sey_yazmaz()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m,
            step => Ask(step, PaymentShipmentStepReason.Shortage));
        (await AmountsAsync(_factory, kit, Guid.ParseExact(s.Ig, "N"), s.Record)).Remaining.Should().Be(40m, "ön koşul: düz okuma");
        var before = await RunnerSeed.LoadStepAsync(kit, s.IgStep);

        ShortageLiftResult result;
        bool changed;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var tracked = await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep);
            result = await scope.ServiceProvider.GetRequiredService<ShortageTracker>().LiftIfSettledAsync(tracked,
                DateTimeOffset.UtcNow, CancellationToken.None);
            changed = db.ChangeTracker.HasChanges();
            await db.SaveChangesAsync();
        }

        result.Outcome.Should().Be(ShortageLift.Undetermined, "düz okumada kalan 40, öngörülü okumada 0");
        changed.Should().BeFalse("Belirsiz'de hiçbir şey yazılmaz");
        var after = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (after.State, after.Reason, after.Version).Should().Be((before.State, before.Reason, before.Version));
        (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().BeEmpty();
    }

    /// <summary>
    /// Yeniden sorma öngörülü okumaya da bakar (kontrolcü kararı 6, çağıranlar (3)): ücretsiz istekte (Örnek 2'nin sayıları) IG ve TT
    /// adımı yayın devrini bekliyor (<c>Waiting</c>/<c>SessionLive</c>), 480 + 20 ödendi. Üçüncü ödemenin 50'lik "Evet"i (küçülme
    /// payına) geri alınınca düz okumada kalan 0 (bugünkü kural sormaz), öngörülü okumada (iki adımın bekleyen bağıyla) 40: iki adım
    /// <c>Shortage</c> ile sorulur (<c>NeedsDecision</c>, jeton + 1, <c>shortage-reopened</c>).
    /// </summary>
    [Fact]
    public async Task Yeniden_sorma_ongorulu_okumaya_da_bakar()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 480m, more: 20m,
            step => step.Reason = PaymentShipmentStepReason.SessionLive);
        var person = Guid.ParseExact(s.Ig, "N");
        var third = await ConfirmAsync(_factory, kit, person, 50m, s.Record);
        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(-50m, "ön koşul: 50 küçülme payına yazıldı");
        var before = new Dictionary<Guid, PaymentShipmentStep>
        {
            [s.IgStep] = await RunnerSeed.LoadStepAsync(kit, s.IgStep),
            [s.TtStep] = await RunnerSeed.LoadStepAsync(kit, s.TtStep),
        };

        await RevertAsync(_factory, kit, third.TxId);

        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(0m, "düz okumada kalan 0");
        foreach (var (stepId, prior) in before)
        {
            var asked = await RunnerSeed.LoadStepAsync(kit, stepId);
            (asked.State, asked.Reason, asked.Version, asked.NextAttemptAt).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, prior.Version + 1,
                    (DateTimeOffset?)null),
                "öngörülü okumada kalan 40: yeniden sorulur");
            (await ChangesAsync(kit, stepId)).Should().Equal(
                new StepChange("waiting", "sessionlive", "needsdecision", "shortage", Reopened));
        }
    }

    /// <summary>
    /// Yeniden sormanın öngörülü okuması bekleyen kardeş adımı bütün satırlarıyla bindirir (kontrolcü kararı 9'un 2. eki; koruma):
    /// bindirme okuyucuda adımın veritabanındaki satırlarının tamamının yerine geçer, bekleyen adımın bağlı satırı bindirmeden düşerse
    /// onay fiyatı öngörülü okumada kaybolur. Ücretsiz istek: 4 IG + 2 TT siparişi × 100 (600, istekteki eşik 500); TT onaydan önce
    /// 40'taydı (TT adımının iki satırının onay fiyatı 40), 480 + 60 ödendi, TT yeniden 100. IG adımı bağlandı (<c>Bound</c>); TT adımı
    /// bekliyor (<c>Waiting</c>): ikinci TT siparişinin satırı önceki denemenin bağını taşır, ilki bağsız ve bağlanabilir (bekleyen bağ).
    /// 50'lik dekont da kayda tahsis edildi (kalan −50). Dekontun tahsisi tek başına geri alınınca düz okumada ürünler 400 + 100 + 40 =
    /// 540 (eşiğin üstünde, ücret yok), kalan 0; öngörülü okumada ilk TT siparişinin onay fiyatıyla 480, 80 ücret doğar, kalan 20: iki
    /// adım <c>Shortage</c> ile sorulur (IG <c>BoundNeedsDecision</c>, TT <c>NeedsDecision</c>; jeton + 1, <c>shortage-reopened</c>).
    /// Bindirme yalnız bekleyen satırı taşısaydı bağlı satır bugünkü fiyatıyla (100) sayılır, öngörülü okuma da 540 okur, soru kaçardı.
    /// </summary>
    [Fact]
    public async Task Yeniden_sorma_ongorulu_okumasi_bekleyen_adimin_bagli_satirini_da_tasir()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 0, paid: 480m, more: 60m,
            step => step.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1));
        var boundAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var file = await RunnerSeed.FileAsync(kit, s.Tt, ShipmentStatus.Pending, boundAt);
        await RunnerSeed.BindAsync(kit, s.TtOrders[1].Id, file, boundAt);
        await kit.WithDbAsync(async db =>
        {
            foreach (var row in await db.PaymentShipmentStepOrders.Where(o => o.StepId == s.TtStep).ToListAsync())
            {
                row.PriceAtApproval = 40m;
                if (row.OrderId != s.TtOrders[1].Id) continue;
                row.BoundShipmentId = file;
                row.BoundSetAt = boundAt;
            }
        });
        await RunnerSeed.ReleaseAsync(kit, s.Session);
        (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: IG adımı bağlandı");
        var receipt = await RunnerSeed.PaymentAsync(kit, 50m);
        await RunnerSeed.AllocateAsync(kit, receipt, s.Record, 50m, DateTimeOffset.UtcNow.AddHours(-1));
        var allocation = await kit.ReadDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.PaymentId == receipt).Select(a => a.Id).SingleAsync());
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)-50m, 0m),
            "ön koşul: bağlı TT satırının onay fiyatıyla ürünler 540 (eşiğin üstünde), 590 ödendi");
        var before = new Dictionary<Guid, PaymentShipmentStep>
        {
            [s.IgStep] = await RunnerSeed.LoadStepAsync(kit, s.IgStep),
            [s.TtStep] = await RunnerSeed.LoadStepAsync(kit, s.TtStep),
        };

        AllocationReverseReply reply;
        using (var scope = _factory.Services.CreateScope())
            reply = await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ReverseAllocationAsync(
                kit.CustomerId, allocation, Guid.NewGuid(), OwnerAtPanel, CancellationToken.None);

        reply.Kind.Should().Be(AllocationReverseKind.Ok);
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)0m, 0m), "düz okumada kalan 0, ücret yok");
        foreach (var (stepId, state, fromState) in new[]
                 {
                     (s.IgStep, PaymentShipmentStepState.BoundNeedsDecision, "bound"),
                     (s.TtStep, PaymentShipmentStepState.NeedsDecision, "waiting"),
                 })
        {
            var asked = await RunnerSeed.LoadStepAsync(kit, stepId);
            (asked.State, asked.Reason, asked.Version).Should().Be(
                (state, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, before[stepId].Version + 1),
                "öngörülü okumada bağlı TT satırının onay fiyatı da sayılır: kalan 20, yeniden sorulur");
            (await ChangesAsync(kit, stepId)).Last().Should().Be(new StepChange(fromState, null, Code(state), "shortage", Reopened));
        }
    }

    /// <summary>
    /// Düşmüş sınıflı kardeş satırı bekleyen bağ değildir, karar ertelenmez (kontrolcü kararı 6, tanım (iii); koruma): Örnek 1'de TT
    /// siparişleri koşudan önce iptal edildiyse (etkin 380, kalan −160) IG adımının kararı ilk koşuda düşer; "Elle gir"le başka dosyaya
    /// bağlandıysa (<c>BoundElsewhere</c>; TT'nin onay fiyatı hiç sayılmaz, kalan 40) karar ilk koşuda uygulanır. "Elle gir"de satır
    /// bekleyen sayılsaydı öngörülü okuma 0 okur, karar ertelenirdi.
    /// </summary>
    [Theory]
    [InlineData("iptal")]
    [InlineData("Elle gir")]
    public async Task Dusmus_sinifli_kardes_satiri_bekleyen_degildir_karar_ertelenmez(string vaka)
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        if (vaka == "iptal")
            foreach (var order in s.TtOrders) await RunnerSeed.CancelAsync(kit, order.Id, DateTimeOffset.UtcNow, stamped: true);
        else
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-10);
            var manual = await RunnerSeed.FileAsync(kit, s.Tt, ShipmentStatus.Pending, at);
            foreach (var order in s.TtOrders) await RunnerSeed.BindAsync(kit, order.Id, manual, at);
        }
        (await AmountsAsync(_factory, kit, Guid.ParseExact(s.Ig, "N"), s.Record)).Remaining.Should().Be(vaka == "iptal" ? -160m : 40m,
            $"ön koşul ({vaka})");

        (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, $"{vaka}: kardeşin satırı düşmüş, bekleyen değil");

        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        var file = step.Orders.Select(o => o.BoundShipmentId).Distinct().Should().ContainSingle().Subject!.Value;
        var applied = (await RunnerSeed.EventsAsync(kit, s.IgStep)).Count(e => e.Action == BankDecisionActions.ShipmentDecisionApplied);
        if (vaka == "iptal")
        {
            (step.State, step.Decision, applied).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)null, 0),
                "kalan −160: karar düşer");
            (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Pending);
        }
        else
        {
            (step.State, step.Decision, applied).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, 1),
                "kalan 40: karar uygulanır");
            (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.RecipientPays);
        }
    }

    /// <summary>
    /// İki saklı kararlı kardeş aynı anda vadeli (kontrolcü kararı 6: döngü sonsuz değildir): Örnek 1'de iş IG adımını önce alır
    /// (vadesi daha erken): karar ertelenir (bağları kaydedilir, sıradaki deneme ileride); aynı tıkta TT adımı karar verir (bekleyen bağ
    /// kalmadı: kalan 0, karar düşer, <c>Bound</c>). IG'nin vadesi gelince (saat ilerletilerek) sonraki tık onun da kararını düşürür.
    /// Hiçbiri öbürünü sonsuza dek bekletmez; <c>ShipmentDecisionApplied</c> yok, iki dosya <c>Pending</c>.
    /// </summary>
    [Fact]
    public async Task Iki_sakli_kararli_kardes_ayni_anda_vadeli_biri_ertelenir_ikisi_de_karar_verir()
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await BankKitAsync(factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        await kit.WithDbAsync(async db =>
            (await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.TtStep)).NextAttemptAt = DateTimeOffset.UtcNow.AddHours(-1));

        await RunJobAsync(factory);

        var deferred = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (deferred.State, deferred.Reason, deferred.Decision).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
                (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays),
            "önce alınan IG ertelendi: TT'nin bağı bekleniyor");
        deferred.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow, "sıradaki deneme ileride");
        deferred.Orders.Should().OnlyContain(o => o.BoundShipmentId != null, "ertelenen denemenin bağları kaydedildi");
        var decided = await RunnerSeed.LoadStepAsync(kit, s.TtStep);
        (decided.State, decided.Decision).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)null),
            "aynı tıkta TT karar verdi: bekleyen bağ kalmadı, kalan 0");

        await kit.WithDbAsync(async db =>
            (await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep)).NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1));
        await RunJobAsync(factory);

        await SiblingsSettledAsync(kit, s, decision: null, ShipmentStatus.Pending, "IG'nin sonraki denemesi de kararı düşürdü");
    }

    /// <summary>
    /// Kalan ödemesi yolunda ((a)) da Belirsiz'de saklı karar ertelenir (kontrolcü kararı 6; E incelemesinin bulgu 4'ü). Örnek 1'in
    /// sayıları (3 IG + 2 TT × 100 + 80; TT onaydan önce 80, 480 ödendi, iki karta "Alıcı öder" saklandı, TT yeniden 100); ikinci
    /// ödemenin (60) IG siparişlerini kapsayan adımı onları önce bağlar. Birinci ödemenin IG adımı koşunca satırlarının hepsi o bağla düşer
    /// (kalan ödemesi: bağlama yok, karar kümenin dosyasına uygulanacaktır); düz okumada kalan 40 (TT bağsız), öngörülü okumada 0 (TT'nin
    /// bekleyen bağıyla): Belirsiz, karar ertelenir. Bu dalda bağ yoktur: <c>ShipmentBound</c> yazılmaz; adım <c>Waiting</c>, karar
    /// aynı, neden boş, deneme 0, sıradaki deneme dört dakika sonra, jeton + 1, hâl anı aynı (Karar 21 b sorulmaz: bağlı hâl doğmaz);
    /// <c>ShipmentDecisionApplied</c> yok, kümenin dosyası <c>Pending</c>. TT koşunca bekleyen bağ kalmaz (kalan 0), TT'nin kararı
    /// düşer; IG'nin sonraki denemesi de düşürür, adım kümenin dosyasıyla <c>Bound</c>.
    /// </summary>
    [Fact]
    public async Task Kalan_odemesi_yolunda_da_Belirsizde_sakli_karar_ertelenir()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 0m);
        var rest = await RunnerSeed.PaymentAsync(kit, 60m);
        await RunnerSeed.AllocateAsync(kit, rest, s.Record, 60m, DateTimeOffset.UtcNow.AddHours(-2));
        var restStep = await RunnerSeed.StepAsync(kit, rest, s.Ig, s.IgOrders.Select(o => new RunnerSeed.Row(o.Id, 100m, s.Record)));
        (await RunAsync(_factory, restStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: ikinci ödemenin adımı IG siparişlerini bağlar");
        var cluster = (await kit.OrderAsync(s.IgOrders[0].Id)).ShipmentId!.Value;
        (await AmountsAsync(_factory, kit, Guid.ParseExact(s.Ig, "N"), s.Record)).Remaining.Should().Be(40m, "ön koşul: TT bağsız");
        var before = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        var started = DateTimeOffset.UtcNow;

        var deferred = await RunAsync(_factory, s.IgStep);

        var ended = DateTimeOffset.UtcNow;
        deferred.Should().Be(StepRunOutcome.Waiting, "kalan ödemesi; düz okumada kalan 40, öngörülü okumada 0: Belirsiz, ertelenir");
        var waiting = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (waiting.State, waiting.Reason, waiting.Decision, waiting.Attempts, waiting.Version, waiting.StateChangedAt).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
                (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, 0, before.Version + 1, before.StateChangedAt),
            "hâl değişmedi: karar aynı, neden boş, deneme 0 (erteleme sayılmaz), jeton + 1; Karar 21 b sorulmadı");
        waiting.NextAttemptAt.Should().BeOnOrAfter(started + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(ended + PaymentShipmentStepRunner.RetryDelay);
        waiting.Orders.Should().OnlyContain(o => o.BoundShipmentId == null, "kalan ödemesi: bu adım bağlamadı");
        (await RunnerSeed.EventsAsync(kit, s.IgStep)).Select(e => e.Action).Should().Equal(
            new[] { BankDecisionActions.ShipmentDecided },
            "yalnız kart kararı: bağ yok ve hâl Waiting, ShipmentBound yok; karar uygulanmadı, ShipmentDecisionApplied yok");
        (await kit.ShipmentAsync(cluster)).Status.Should().Be(ShipmentStatus.Pending, "saklı karar kümenin dosyasına inmedi");

        (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "TT'nin bağıyla kalan 0, bekleyen bağ kalmadı");
        (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, "sonraki deneme: kalan 0, karar düşer");

        var settled = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (settled.State, settled.Reason, settled.Decision).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null), "karar düştü");
        (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied,
            "saklı karar hiç uygulanmadı");
        (await kit.ShipmentAsync(cluster)).Status.Should().Be(ShipmentStatus.Pending);
    }

    /// <summary>
    /// Saklı karar geri alınan adımın bağ devrinden bağımsızdır (S3d kontrolcü kararı 11; son düzeltme turu (a), M2). Örnek 1'in
    /// sayıları (<see cref="RunnerSeed.StoredSiblingsAsync"/>: 3 IG + 2 TT × 100 + 80, TT onaydan önce 80; 480 + 60 ödendi; iki karta
    /// "Alıcı öder" saklandı, yayın devredildi). TT siparişleri başka bir ödemenin TT adımının bağında (onay fiyatı 100), o ödemenin onayı
    /// geri alındı (adım <c>Reverting</c>, koşucusu henüz koşmadı); TT kardeşinin satırları bağsız (onay fiyatı 80). Geri alınan adımın
    /// satırı canlı değil, kardeşin satırı bağsız: kalan 40. Geri alınan adım koşunca bağ Karar 14'le kardeşin satırına geçer, onay fiyatı
    /// 80 sayılır, kalan 0: doğru sonuç iki kararın da düşmesidir. Kısa devre olmasaydı IG önce koşunca karar uygulanır (IG dosyası alıcı
    /// ödemeli, müşteri kargo dahil ödemişken kargoyu kapıda bir daha öder), geri alınan adım önce koşunca düşerdi. IG önce: ilk koşu
    /// ertelenir (okumanın TT siparişleri devir bekliyor: Belirsiz; bu denemenin bağları kaydedilir, <c>Waiting</c>, karar aynı, neden
    /// boş, deneme 0, jeton + 1, hâl anı aynı; <c>ShipmentDecisionApplied</c> yok, IG dosyası <c>Pending</c>); geri alınan adım kapanır
    /// (<c>ShipmentBondMoved</c>'un hedefi TT kardeşi), TT kardeşi ve IG'nin sonraki denemesi kararı düşürür. Geri alınan önce: devirden
    /// sonra iki karar da hemen düşer. İki sırada da son hâl iki adım <c>Bound</c>, karar boş, dosyalar <c>Pending</c>, kalan 0.
    /// </summary>
    [Theory]
    [InlineData("IG önce")]
    [InlineData("geri alınan önce")]
    public async Task Sakli_karar_geri_alinan_adimin_bag_devrinden_bagimsiz(string sira)
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        var (reverted, _) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: true);
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(40m,
            "ön koşul: geri alınan adımın satırı canlı değil, kardeşin satırı bağsız");

        if (sira == "IG önce")
        {
            var before = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            var started = DateTimeOffset.UtcNow;
            var deferred = await RunAsync(_factory, s.IgStep);
            var ended = DateTimeOffset.UtcNow;

            deferred.Should().Be(StepRunOutcome.Waiting, "okumanın TT siparişleri devir bekliyor: Belirsiz, karar ertelenir");
            var waiting = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            (waiting.State, waiting.Reason, waiting.Decision, waiting.Attempts, waiting.Version, waiting.StateChangedAt).Should().Be(
                (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
                    (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, 0, before.Version + 1, before.StateChangedAt),
                "karar aynı, neden boş, deneme 0 (erteleme sayılmaz), jeton + 1, hâl anı aynı");
            waiting.NextAttemptAt.Should().BeOnOrAfter(started + PaymentShipmentStepRunner.RetryDelay)
                .And.BeOnOrBefore(ended + PaymentShipmentStepRunner.RetryDelay);
            var file = (await kit.OrderAsync(s.IgOrders[0].Id)).ShipmentId;
            file.Should().NotBeNull("bu denemenin bağları kaydedildi");
            foreach (var order in s.IgOrders) (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file);
            (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().NotContain(
                e => e.Action == BankDecisionActions.ShipmentDecisionApplied, "saklı karar uygulanmadı");
            (await kit.ShipmentAsync(file!.Value)).Status.Should().Be(ShipmentStatus.Pending);
        }

        (await RunAsync(_factory, reverted)).Should().Be(StepRunOutcome.Closed, "geri alınan adım kapanır");
        var moved = (await RunnerSeed.EventsAsync(kit, reverted)).Should()
            .ContainSingle(e => e.Action == BankDecisionActions.ShipmentBondMoved).Subject;
        using (var details = JsonDocument.Parse(moved.DetailsJson!))
            details.RootElement.GetProperty("toStepId").GetGuid().Should().Be(s.TtStep, "bağ Karar 14'le TT kardeşinin satırına geçer");
        (await RunAsync(_factory, s.TtStep)).Should().Be(StepRunOutcome.Bound, "devralınan bağla kalan 0");
        (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, "kalan 0: karar düşer");

        await SiblingsSettledAsync(kit, s, decision: null, ShipmentStatus.Pending, $"{sira}: kalan 0, iki karar da düşer");
        (await AmountsAsync(_factory, kit, person, s.Record)).Remaining.Should().Be(0m, "devralınan bağın onay fiyatı sayılır");
    }

    /// <summary>
    /// Devir bekleyen bağda 5 dakikalık iş ve tahsis <c>Shortage</c> sorusunu kaldırmaz (S3d kontrolcü kararı 11). Örnek 2'nin sayıları
    /// (ücretsiz istek: 4 IG + 2 TT × 100, bir IG onaydan önce iptal, TT onaydan önce 80; 480 ödendi): IG adımı kendi bağıyla
    /// <c>BoundNeedsDecision(Shortage)</c>; TT siparişleri başka bir ödemenin, onayı geri alınmış TT adımının bağında (onay fiyatı 100); TT
    /// kardeşi bağsız <c>Waiting</c> (onay fiyatı 80, vadesi ileride). Düz okumada ürünler 500 (eşikte, ücret yok); devirden sonra TT'nin
    /// onay fiyatıyla 460 + 80 ücret. İş: 20 daha ödendi, düz okumada kalan 0, devirden sonra 40: ilk tık soruyu kaldırmaz (hâl, neden ve
    /// jeton aynı, <c>ShipmentStepChanged</c> yok); aynı tıkın vadeli taraması geri alınan adımı kapatır, bağ TT kardeşine geçer; ikinci
    /// tıkta soru yine kalır (kalan 40). Tahsis: 20'lik "Evet" farkı düz okumada kalanı kapatır (20 → 0), devirden sonra 40 kalır:
    /// kaldırmaz (<see cref="ShortageTracker.LiftOnAllocationAsync"/> boş döner, soru ve jeton aynı). Kısa devre olmasaydı ikisi de soruyu
    /// kaldırırdı (müşteri 40 eksik ödemişken; yeniden soran yol yok).
    /// </summary>
    [Theory]
    [InlineData("iş")]
    [InlineData("tahsis")]
    public async Task Devir_bekleyen_bagda_is_ve_tahsis_Shortage_sorusunu_kaldirmaz(string yol)
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await BankKitAsync(factory);
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 480m, more: yol == "iş" ? 20m : 0m,
            step => step.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1));
        await kit.WithDbAsync(async db =>
            Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
        await BindWhileAskingAsync(kit, s.IgStep);
        var (reverted, file) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: true);
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(factory, kit, person, s.Record)).Remaining.Should().Be(yol == "iş" ? 0m : 20m,
            $"ön koşul ({yol}): düz okuma; geri alınan adımın satırı canlı değil, kardeşin satırı bağsız");
        var asked = await RunnerSeed.LoadStepAsync(kit, s.IgStep);

        async Task KeptAsync(string because)
        {
            var kept = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
            (kept.State, kept.Reason, kept.Version).Should().Be(
                (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, asked.Version),
                because);
            (await ChangesAsync(kit, s.IgStep)).Should().BeEmpty(because);
        }

        if (yol == "iş")
        {
            await RunJobAsync(factory);

            await KeptAsync("ilk tık: okumanın TT siparişleri devir bekliyor (Belirsiz), iş kaldırmaz");
            (await RunnerSeed.LoadStepAsync(kit, reverted)).State.Should().Be(PaymentShipmentStepState.Closed,
                "aynı tıkın vadeli taraması geri alınan adımı kapattı");
            (await RunnerSeed.LoadStepAsync(kit, s.TtStep)).Orders.Should().OnlyContain(o => o.BoundShipmentId == file,
                "bağ TT kardeşine geçti (Karar 14)");

            await RunJobAsync(factory);

            await KeptAsync("ikinci tık: devralınan bağla kalan 40, soru doğru olarak kalır");
            (await AmountsAsync(factory, kit, person, s.Record)).Remaining.Should().Be(40m);
        }
        else
        {
            IReadOnlyList<Guid> waiting;
            using (var scope = factory.Services.CreateScope())
            {
                var now = DateTimeOffset.UtcNow;
                var read = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
                    kit.LicenseId, person, 20m, now, CancellationToken.None);
                var lines = PaymentExpectationMath.AllocateConfirm(PaymentAllocationWriter.ConfirmUnits(read, [s.Record]), 20m);
                lines.Should().Equal(new[] { new AllocationLine(s.Record, 20m) }, "ön koşul: tahsis kaydın birimine");
                waiting = await scope.ServiceProvider.GetRequiredService<ShortageTracker>().LiftOnAllocationAsync(
                    kit.LicenseId, read, lines, Guid.NewGuid(), now, CancellationToken.None);
                await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().SaveChangesAsync();
            }

            waiting.Should().BeEmpty("kalkan adım yok");
            await KeptAsync("düz okumada fark kalanı kapatır, okumanın TT siparişleri devir bekliyor: tahsis kaldırmaz");
        }
    }

    /// <summary>
    /// Yeniden sormada geri alınan ödemenin bağı devir bekler, büyüme mümkünse sorar (S3d kontrolcü kararı 11 eki (iv); son düzeltme turu
    /// (a')). Yeniden sorma geri alınan ödemenin adımları <c>Reverting</c> yazılmadan çağrılır: düz okuma onların bağlı satırlarını canlı
    /// ve onay fiyatlı sayar; devir varken (kaldırılan birimin temsilcisinde siparişi geri alınan adımın bağında) B okuması o satırları
    /// canlı değil okur. İzleyiciye doğrudan, karar servisinin sırasıyla (<see cref="ReaskRevertedAsync"/>). (indirimli bağ geri alınır)
    /// 5×100 + 80 isteği; X'in adımı beşini bağlamış (A'nın onay fiyatı 20), P'nin adımı aynı satırlarla bağsız <c>Bound</c> (onay fiyatı
    /// 100; kalan ödemesi); tahsisler P 500, X 30. Düz okumada (X canlı) X'siz kalan 0: bugünkü kural sormazdı. B okumasında kalan 80
    /// (devirle bağ P'nin satırına geçer, A'nın onay fiyatı 100): P'nin adımı <c>BoundNeedsDecision(Shortage)</c>, jeton + 1,
    /// <c>shortage-reopened</c>. (bağlayan geri alınır, fazla ödeme) 3×100 + 80 isteği; X bağlamış (onay fiyatları 100), P bağsız
    /// <c>Bound</c>; tahsisler P 300, X 80; bir sipariş iptal edildi (kalan −100). X geri alınınca B'de −20, istekte ücret istenmiş:
    /// tavan yok, sorulmaz (adım <c>Bound</c>, jeton aynı, olay yok).
    /// </summary>
    [Theory]
    [InlineData("indirimli bağ geri alınır")]
    [InlineData("bağlayan geri alınır, fazla ödeme")]
    public async Task Yeniden_sormada_geri_alinan_odemenin_bagi_devir_bekler_buyume_mumkunse_sorar(string vaka)
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var discounted = vaka == "indirimli bağ geri alınır";
        var (orders, record) = await SeedRequestAsync(kit, session, customer, count: discounted ? 5 : 3);
        var x = await PaymentWithStepAsync(kit, customer, record, discounted ? 30m : 80m,
            orders.Select((o, i) => (o, discounted && i == 0 ? 20m : 100m)).ToList(), bound: true);
        var p = await PaymentWithStepAsync(kit, customer, record, discounted ? 500m : 300m,
            orders.Select(o => (o, 100m)).ToList(), bound: false);
        if (!discounted) await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), record)).Should().Be(discounted ? -30m : -100m,
            "ön koşul: X canlı, onay fiyatı sayılır");
        var before = await RunnerSeed.LoadStepAsync(kit, p.Step);

        await ReaskRevertedAsync(_factory, kit, x.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p.Step);
        if (discounted)
        {
            (after.State, after.Reason, after.Version).Should().Be(
                (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                    before.Version + 1),
                "B okumasında kalan 80: devirle A'nın onay fiyatı 100 sayılır, sorulur");
            (await ChangesAsync(kit, p.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
        }
        else
        {
            (after.State, after.Reason, after.Version).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, before.Version),
                "B okumasında −20 eksik değildir; istekte ücret istenmiş, tavan yok: sorulmaz");
            (await ChangesAsync(kit, p.Step)).Should().BeEmpty();
        }
    }

    /// <summary>
    /// Ücretsiz istekte devir ücret doğurabiliyorsa yeniden sorma sorar (S3d kontrolcü kararı 11 eki (iv), ücret tavanı; iki çürütücünün
    /// major'ı). Örnek 2'nin sayıları: 4 IG + 2 TT × 100 (600, istekteki eşik 500, ücret 80: ücretsiz), bir IG onaydan önce iptal; P'nin
    /// IG ve TT adımı bağsız <c>Waiting</c> (TT onay fiyatı 80); X'in TT adımı TT siparişlerini onay fiyatı 100 ile bağlamış. Tahsisler P
    /// 500, X 20 (kalan −20). X geri alınınca düz okumada da B okumasında da kalan 0 (ürünler 500, eşikte, ücret yok); ama devir bağı P'nin
    /// TT satırına geçirecek (Karar 14'ün adayı, onay fiyatı 80 &lt; 100): en küçük aday onay fiyatıyla ürünler 460, eşiğin altında, 80
    /// ücret doğar. En küçük düşüş 100 − 80 = 20 (kontrolcü kararı 13): tavan min(600, max(500, min(500, 500 − 20) + 80)) = 560, kalan 60:
    /// P'nin iki adımı <c>Shortage</c> ile sorulur (<c>NeedsDecision</c>, jeton + 1, <c>shortage-reopened</c>). Gerçek son hâl: kalan 40.
    /// Tavan olmasaydı soru kaybolurdu (yeniden soran yol yok).
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_ucretsiz_istekte_devir_ucret_dogurabiliyorsa_sorar()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 500m, more: 0m);
        var (xStep, _) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: false);
        var x = (await RunnerSeed.LoadStepAsync(kit, xStep)).PaymentId;
        await RunnerSeed.AllocateAsync(kit, x, s.Record, 20m, DateTimeOffset.UtcNow.AddHours(-1));
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)-20m, 0m),
            "ön koşul: X canlı (TT onay fiyatı 100), ürünler 500, ücret yok");
        var before = new Dictionary<Guid, PaymentShipmentStep>
        {
            [s.IgStep] = await RunnerSeed.LoadStepAsync(kit, s.IgStep),
            [s.TtStep] = await RunnerSeed.LoadStepAsync(kit, s.TtStep),
        };

        await ReaskRevertedAsync(_factory, kit, x);

        foreach (var (stepId, prior) in before)
        {
            var asked = await RunnerSeed.LoadStepAsync(kit, stepId);
            (asked.State, asked.Reason, asked.Version).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, prior.Version + 1),
                "tavanın kalanı 60: devir ürünleri eşiğin altına indirip ücret doğurabilir");
            (await ChangesAsync(kit, stepId)).Should().Equal(new StepChange("waiting", null, "needsdecision", "shortage", Reopened));
        }
    }

    /// <summary>
    /// Ücretsiz istekte devir sayılanı eşiğin altına indiremiyorsa yeniden sorma sormaz: −100 → −20 eksik değildir (Karar 19; S3d
    /// kontrolcü kararı 11 eki (iv), tavanın daraltılması; iki çürütücünün major'ı). 6×100 (600, istekteki eşik 500, ücret 80: ücretsiz);
    /// X (80) altı siparişi onay fiyatı 100 ile bağlamış; P (520) kalan ödemesiyle <c>Bound</c>, satırları bağsız (onay fiyatı 100); bir
    /// sipariş iptal edildi (ürünler 500, kalan −100). X geri alınınca B okumasında −20; Karar 14'ün adaylarından (P'nin satırları, onay
    /// fiyatı 100) hiçbiri sayılanı düşürmez: tavan yok, sorulmaz (adım <c>Bound</c>, jeton aynı, olay yok). Daraltılmamış tavan (istekte
    /// ücret yok, okumada ücret yok ⇒ etkin + ücret) 580 okur, tam ödemiş müşteriye sahte soru doğururdu.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_ucretsiz_istekte_devir_sayilani_esigin_altina_indiremiyorsa_sormaz()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, session, customer, count: 6, fee: 0m);
        var x = await PaymentWithStepAsync(kit, customer, record, 80m, orders.Select(o => (o, 100m)).ToList(), bound: true);
        var p = await PaymentWithStepAsync(kit, customer, record, 520m, orders.Select(o => (o, 100m)).ToList(), bound: false);
        await RunnerSeed.CancelAsync(kit, orders[5].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-100m, 0m), "ön koşul: ürünler 500, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p.Step);

        await ReaskRevertedAsync(_factory, kit, x.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p.Step);
        (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            before.Version), "−100 → −20 eksik değildir; devir sayılanı düşüremez, tavan yok");
        (await ChangesAsync(kit, p.Step)).Should().BeEmpty();
    }

    /// <summary>
    /// Ücretsiz istekte ücret B okumasında zaten doğmuşsa yeniden sorma tavan kurmaz (S3d kontrolcü kararı 11 eki (iv), tavanın
    /// dayanağı: devir sayılanı yalnız düşürür, etkini B'ninkinin üstüne yalnız ücret doğumu çıkarır; Karar 19: −100 → −20 eksik
    /// değildir). 6×100 (600, istekteki eşik 500, ücret 80: ücretsiz); X (30) altı siparişi onay fiyatı 100 ile bağlamış; P (480) kalan
    /// ödemesiyle <c>Bound</c>, satırları bağsız (onay fiyatı 90); iki sipariş iptal edildi (ürünler 400, eşiğin altında: ücret 80
    /// doğmuş, etkin 480, kalan −30). X geri alınınca B okumasında kalan 0. Karar 14'ün adayı (P'nin satırı, onay fiyatı 90) sayılanı
    /// 360'a düşürebilir ama ücret zaten doğmuştur, ikinci kez doğmaz: gerçek son hâl etkin 440, kalan −40. Tavan yok, sorulmaz (adım
    /// <c>Bound</c>, jeton aynı, olay yok). B'deki ücreti sınamayan tavan sayılan_B'yi etkin_B'den 480 okur (gerçeği 400; kontrolcü kararı
    /// 13): min(600, max(480, min(500, 480 − 10) + 80)) = 550, kalan 70, fazla ödemiş müşteriye sahte soru doğururdu.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_ucretsiz_istekte_ucret_B_okumasinda_dogmussa_tavan_yok_sormaz()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, session, customer, count: 6, fee: 0m);
        var x = await PaymentWithStepAsync(kit, customer, record, 30m, orders.Select(o => (o, 100m)).ToList(), bound: true);
        var p = await PaymentWithStepAsync(kit, customer, record, 480m, orders.Select(o => (o, 90m)).ToList(), bound: false);
        foreach (var order in orders.Skip(4))
            await RunnerSeed.CancelAsync(kit, order.Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-30m, 80m),
            "ön koşul: ürünler 400, eşiğin altında, ücret B'den önce doğmuş");
        var before = await RunnerSeed.LoadStepAsync(kit, p.Step);

        await ReaskRevertedAsync(_factory, kit, x.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p.Step);
        (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            before.Version), "ücret B'de doğmuş, devir onu ikinci kez doğuramaz: tavan yok, B'de kalan 0, sorulmaz");
        (await ChangesAsync(kit, p.Step)).Should().BeEmpty();
    }

    /// <summary>
    /// Ücretsiz istekte devrin ücret tavanı en küçük olası düşüşle sınırlanır (S3d kontrolcü kararı 13; bütün dal incelemesinin
    /// shortage-1'i; Karar 19: fazla ödemiş müşteriye sahte soru yok, eksik ödemiş müşteri sorulur). Devir sayılanı sürekli değil, devirli
    /// siparişi Karar 14 adayının onay fiyatına indirerek düşürür. Bulgunun sayıları: istekteki eşik 760, ücret 80 (ücretsiz istek); A 500,
    /// B 300, C 300 (istenen 1100). Pr (300) üçünü onay fiyatlarıyla bağlamış; P1 (800) kalan ödemesiyle <c>Bound</c>, satırları bağsız
    /// (A 500, C 300; B'ninki vakaya göre); C iptal edildi (ürünler 800, eşikte, ücret yok; kalan −300). Pr geri alınınca B okumasında
    /// kalan 0; B'nin Karar 14 adayı P1'in satırıdır. (düşüş ücretten büyük) B'nin onay fiyatı 50: en küçük düşüş 250, ücretin doğduğu her
    /// sonuçta etkin tutar en çok min(760, 800 − 250) + 80 = 630; tavan min(1100, max(800, 630)) = 800, kalan 0: sorulmaz (adım
    /// <c>Bound</c>, jeton aynı, olay yok). Gerçek sonuçlar: devirle 630 (kalan −170), devirsiz 800 (kalan 0). Düşüşü saymayan tavan
    /// min(1100, max(800, 760 + 80)) = 840 okur, kalan 40: fazla ödemiş müşteriye sahte soru. (düşüş ücretten küçük) B'nin onay fiyatı 250:
    /// düşüş 50, tavan min(1100, max(800, min(760, 750) + 80)) = 830, kalan 30: P1'in adımı <c>BoundNeedsDecision(Shortage)</c>, jeton
    /// + 1, <c>shortage-reopened</c>. Devirle gerçek sonuç 750 + 80 = 830, kalan 30: eksik ödemiş müşteri sorulur.
    /// </summary>
    [Theory]
    [InlineData("düşüş ücretten büyük")]
    [InlineData("düşüş ücretten küçük")]
    public async Task Yeniden_sormada_ucretsiz_istekte_tavan_en_kucuk_devir_dususuyle_sinirlanir(string vaka)
    {
        var kit = await BankKitAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 760m, fee: 80m);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), price));
        var record = await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = 760m);
        var steep = vaka == "düşüş ücretten büyük";
        var pr = await PaymentWithStepAsync(kit, customer, record, 300m, orders.Select(o => (o, o.Price)).ToList(), bound: true);
        var p1 = await PaymentWithStepAsync(kit, customer, record, 800m,
            [(orders[0], 500m), (orders[1], steep ? 50m : 250m), (orders[2], 300m)], bound: false);
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-300m, 0m),
            "ön koşul: Pr canlı, ürünler 800, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p1.Step);

        await ReaskRevertedAsync(_factory, kit, pr.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p1.Step);
        if (steep)
        {
            (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
                before.Version), "en küçük düşüş (250) ücretten büyük: ücret doğarsa etkin en çok 630, tavan etkin_B; sorulmaz");
            (await ChangesAsync(kit, p1.Step)).Should().BeEmpty();
        }
        else
        {
            (after.State, after.Reason, after.Version).Should().Be(
                (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                    before.Version + 1),
                "düşüş (50) ücretten küçük: devirle etkin 830, kalan 30; sorulur");
            (await ChangesAsync(kit, p1.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
        }
    }

    /// <summary>
    /// Tavanın düşüşü siparişin B okumasındaki sayılanından ölçülür (S3d kontrolcü kararı 13; okuyucunun kuralı, Karar 8e: canlı adımın
    /// bağ alanları dolu satırının onay fiyatı sayılana girer, <c>Excluded</c>'a bakılmaz). Önceki testin verisi, iki farkla: başka bir
    /// ödemenin <c>Bound</c> adımının B satırı <c>Excluded</c> ve bayat bağlı (onay fiyatı 260), P1'in B satırının onay fiyatı 200, P1'in
    /// tahsisi 770. B okumasında B'nin sayılanı 260 (ürünler 760, eşikte, ücret yok; etkin 760, kalan −10). Devirle B 200'e iner: ürünler
    /// 700, ücret 80 doğar, etkin 780, kalan 10: eksik ödemiş müşteri. Düşüş 260 − 200 = 60, tavan min(1100, max(760, min(760, 700) + 80))
    /// = 780, kalan 10: P1'in adımı <c>BoundNeedsDecision(Shortage)</c>, jeton + 1, <c>shortage-reopened</c>. Düşüş min(fiyat, istek
    /// fiyatı)'ndan (300) ölçülseydi 100 olur, tavan 760'ta kalır, soru kaybolurdu; aday sorgusu <c>Excluded</c> satırı görmez.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_tavanin_dususu_siparisin_B_okumasindaki_sayilanindan_olculur()
    {
        var kit = await BankKitAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 760m, fee: 80m);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), price));
        var record = await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = 760m);
        var staleAt = DateTimeOffset.UtcNow.AddHours(-4);
        var stale = await RunnerSeed.FileAsync(kit, Hex(customer), ShipmentStatus.Pending, staleAt);
        await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 260m), Hex(customer),
            [new RunnerSeed.Row(orders[1].Id, 260m, Excluded: true, BoundShipmentId: stale, BoundSetAt: staleAt)],
            s => s.State = PaymentShipmentStepState.Bound);
        var pr = await PaymentWithStepAsync(kit, customer, record, 300m, orders.Select(o => (o, o.Price)).ToList(), bound: true);
        var p1 = await PaymentWithStepAsync(kit, customer, record, 770m,
            [(orders[0], 500m), (orders[1], 200m), (orders[2], 300m)], bound: false);
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-310m, 0m),
            "ön koşul: B'nin sayılanı Excluded bağlı satırın onay fiyatı 260; ürünler 760, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p1.Step);

        await ReaskRevertedAsync(_factory, kit, pr.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p1.Step);
        (after.State, after.Reason, after.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                before.Version + 1),
            "düşüş B'deki sayılandan (260 − 200 = 60) ücretten küçük: devirle etkin 780, kalan 10; sorulur");
        (await ChangesAsync(kit, p1.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
    }

    /// <summary>
    /// Tavanın düşüşü siparişin m_o'sundan küçük en büyük adaydan, birimin düşüşü siparişlerin en küçüğünden ölçülür (S3d kontrolcü
    /// kararı 13; bütün dal düzeltmesinin doğruluk incelemesi, bulgu 3). İki seçim de düşüşü büyütüp tavanı küçültseydi eksik ödemiş
    /// müşteri sorulmadan kalırdı. <see cref="Yeniden_sormada_ucretsiz_istekte_tavan_en_kucuk_devir_dususuyle_sinirlanir"/>'ın verisi
    /// (A 500, B 300, C 300; istenen 1100, ücretsiz istek; Pr (300) üçünü bağlamış; P1 (800) kalan ödemesiyle <c>Bound</c>, satırları
    /// bağsız; C iptal; Pr geri alınınca B okumasında kalan 0); B'nin bir adayı da tahsissiz başka bir ödemenin, P1'inkinden yeni
    /// <c>Bound</c> adımının bağsız kart satırıdır (onay fiyatı 50). Karar 14'ün hedefi en eski adayın, P1'in satırıdır. (aynı siparişe
    /// iki aday) eşik 760; P1'in satırları A 500, B 250: B'nin adayları {250, 50}, m 300, en yakın alt aday 250, düşüş 50; tavan
    /// min(1100, max(800, min(760, 750) + 80)) = 830, kalan 30: P1'in adımı <c>BoundNeedsDecision(Shortage)</c>, jeton + 1,
    /// <c>shortage-reopened</c>; devirle gerçek sonuç 750 + 80 = 830, kalan 30. En küçük aday (50) alınsaydı düşüş 250, tavan 800, kalan 0:
    /// sorulmazdı. (farklı düşüşlü iki sipariş) eşik 790; P1'in satırları A 480, B 300: A'nın düşüşü 20, B'nin (adayları {300, 50}) 250;
    /// en küçüğü 20, tavan min(1100, max(800, min(790, 780) + 80)) = 860, kalan 60: sorulur; devirle gerçek sonuç 780 + 80 = 860, kalan
    /// 60. Siparişlerin en büyük düşüşü alınsaydı tavan 800, kalan 0: sorulmazdı.
    /// </summary>
    [Theory]
    [InlineData("aynı siparişe iki aday")]
    [InlineData("farklı düşüşlü iki sipariş")]
    public async Task Yeniden_sormada_tavanin_dususu_en_yakin_alt_adaydan_ve_en_kucuk_siparisten_olculur(string vaka)
    {
        var twoCandidates = vaka == "aynı siparişe iki aday";
        var threshold = twoCandidates ? 760m : 790m;
        var kit = await BankKitAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: threshold, fee: 80m);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), price));
        var record = await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = threshold);
        var pr = await PaymentWithStepAsync(kit, customer, record, 300m, orders.Select(o => (o, o.Price)).ToList(), bound: true);
        var p1 = await PaymentWithStepAsync(kit, customer, record, 800m,
            [(orders[0], twoCandidates ? 500m : 480m), (orders[1], twoCandidates ? 250m : 300m), (orders[2], 300m)], bound: false);
        await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 50m), Hex(customer), [new RunnerSeed.Row(orders[1].Id, 50m)],
            s =>
            {
                s.State = PaymentShipmentStepState.Bound;
                s.CreatedAt = s.StateChangedAt = DateTimeOffset.UtcNow.AddHours(-1);
            });
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-300m, 0m),
            $"{vaka}: ön koşul: Pr canlı, ürünler 800, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p1.Step);

        await ReaskRevertedAsync(_factory, kit, pr.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p1.Step);
        (after.State, after.Reason, after.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                before.Version + 1),
            twoCandidates
                ? "B'nin düşüşü en yakın alt adaydan (300 − 250 = 50) ücretten küçük: devirle etkin 830, kalan 30; sorulur"
                : "birimin düşüşü siparişlerin en küçüğü (A: 500 − 480 = 20): devirle etkin 860, kalan 60; sorulur");
        (await ChangesAsync(kit, p1.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
    }

    /// <summary>
    /// Yeniden sormada geri alınan ödemenin tahsis vermediği ama bağladığı birim de yargılanır (S3d kontrolcü kararı 11 eki (v); iki
    /// çürütücünün minor'ı). Kişinin iki yayını: U1 (100, ücretsiz) ve U2 (2×100 + 80). X (100) U1'e tahsis edildi ama adımı U2'nin
    /// siparişlerini bağladı (A'nın onay fiyatı 50, B 100); P (230) U2'ye tahsis edildi, adımı kalan ödemesiyle <c>Bound</c> (satırları
    /// bağsız, onay fiyatı 100). X canlıyken U2'nin kalanı 0. X geri alınınca kaldırılan birim yalnız U1'dir; U2 farkı 0'la yargılanır:
    /// düz okumada (X canlı) kalan 0, B okumasında (devirle A'nın onay fiyatı 100) 50: geçiş, P'nin adımı
    /// <c>BoundNeedsDecision(Shortage)</c>, jeton + 1, <c>shortage-reopened</c>. Genişleme olmasaydı U2 hiç okunmaz, soru kaybolurdu.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_geri_alinan_odemenin_tahsis_vermedigi_ama_bagladigi_birim_de_yargilanir()
    {
        var kit = await BankKitAsync(_factory);
        var customer = await CustomerAsync(kit);
        var (u1Orders, u1) = await SeedRequestAsync(kit, await kit.SeedSessionAsync(Kit.Phase.Released), customer, count: 1, fee: 0m,
            at: DateTimeOffset.UtcNow.AddHours(-6));
        var (u2Orders, u2) = await SeedRequestAsync(kit, await kit.SeedSessionAsync(Kit.Phase.Released), customer, count: 2);
        var x = await PaymentWithStepAsync(kit, customer, u1, 100m, [(u2Orders[0], 50m), (u2Orders[1], 100m)], bound: true,
            stepRecord: u2);
        var p = await PaymentWithStepAsync(kit, customer, u2, 230m, u2Orders.Select(o => (o, 100m)).ToList(), bound: false);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), u2)).Should().Be(0m, "ön koşul: X canlı, A'nın onay fiyatı 50");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), u1)).Should().Be(0m, "ön koşul: X U1'i kapattı");
        u1Orders.Should().ContainSingle();
        var before = await RunnerSeed.LoadStepAsync(kit, p.Step);

        await ReaskRevertedAsync(_factory, kit, x.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p.Step);
        (after.State, after.Reason, after.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, before.Version + 1),
            "U2 geçiş yapar: düz okumada 0, B okumasında 50");
        (await ChangesAsync(kit, p.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
    }

    /// <summary>
    /// Yeniden sormanın genişlemesi birimin temsilci kaydına bakar (S3d kontrolcü kararı 11 eki (v): temsilci siparişleri ∩ geri alınacak
    /// adımların bağlı siparişleri; kontrolcü kararı 11 incelemesi). Kişinin iki yayını: U ve U' (100, ücretsiz). U'nun iki okunan
    /// kaydı var: teslim edilmiş D (6×100, ücretsiz, istekteki eşik 500) ve ondan sonraki onaylanmamış hatırlatma H (tek sipariş, D'de
    /// yok); ikisi de U'nun birimindedir. X (100) U''ne tahsis edildi, adımı H'nin siparişini bağladı; D'nin ilk siparişi Y'nin onayı geri
    /// alınmış (<c>Reverting</c>) adımının bağında (onay fiyatı 100); P (500) D'ye tahsis edildi (P'nin temsilcisi D), adımı kalan
    /// ödemesiyle <c>Bound</c>, satırları bağsız (ilk siparişin onay fiyatı 80, öbürleri 100); D'nin bir siparişi iptal edildi (ürünler 500,
    /// eşikte, ücret yok, kalan 0). X geri alınınca kaldırılan birim yalnız U' (P onu seçmemiş); P'nin U'daki temsilcisi (D) X'in bağladığı
    /// siparişi taşımaz, X'in devri P'nin kalanına dokunmaz: U yargılanmaz, P'nin adımı <c>Bound</c> kalır (jeton aynı, olay yok).
    /// Genişleme birimin herhangi bir okunan kaydına (H) baksaydı U yargılanır, D Y'nin bağıyla dolar, ücret tavanı (Karar 14'ün adayı
    /// P'nin satırı, onay fiyatı 80: ürünler 480, ücret 80 doğar; düşüş 20, tavan min(600, max(500, min(500, 480) + 80)) = 560, kalan 60)
    /// geçiş ölçütüyle sorardı: X'in geri alınmasıyla ilgisiz bir devir için soru.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_genisleme_birimin_temsilci_kaydina_bakar()
    {
        var kit = await BankKitAsync(_factory);
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (orders, delivered) = await SeedRequestAsync(kit, session, customer, count: 6, fee: 0m,
            at: DateTimeOffset.UtcNow.AddHours(-7));
        var (reminderOrders, reminder) = await SeedRequestAsync(kit, session, customer, count: 1, fee: 0m);
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == reminder)).State = PaymentRequestState.Unconfirmed);
        var (_, other) = await SeedRequestAsync(kit, await kit.SeedSessionAsync(Kit.Phase.Released), customer, count: 1, fee: 0m,
            at: DateTimeOffset.UtcNow.AddHours(-6));
        var x = await PaymentWithStepAsync(kit, customer, other, 100m, [(reminderOrders[0], 100m)], bound: true, stepRecord: reminder);
        await RunnerSeed.OtherPaymentBondAsync(kit, Hex(customer), [orders[0]], revert: true);
        var p = await PaymentWithStepAsync(kit, customer, delivered, 500m,
            orders.Select((o, i) => (o, i == 0 ? 80m : 100m)).ToList(), bound: false);
        await RunnerSeed.CancelAsync(kit, orders[5].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, delivered)).Should().Be(((decimal?)0m, 0m),
            "ön koşul: Y geri alınmış (onay fiyatı sayılmaz), P'nin satırı bağsız; ürünler 500, eşikte, ücret yok");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), other)).Should().Be(0m, "ön koşul: X U''ni kapattı");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var read = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
                kit.LicenseId, customer, 0m, DateTimeOffset.UtcNow, CancellationToken.None);
            var rows = read.Allocation.Where(r => r.RecordId == delivered || r.RecordId == reminder).ToList();
            rows.Should().HaveCount(2, "ön koşul: D ve H okunur");
            rows.Select(r => r.UnitKey).Distinct().Should().ContainSingle("ön koşul: D ve H aynı birimde");
        }
        var before = await RunnerSeed.LoadStepAsync(kit, p.Step);

        await ReaskRevertedAsync(_factory, kit, x.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p.Step);
        (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            before.Version), "P'nin U'daki temsilcisi (D) X'in bağladığı siparişi taşımaz: U yargılanmaz");
        (await ChangesAsync(kit, p.Step)).Should().BeEmpty();
    }

    /// <summary>
    /// Devir kısa devresi yalnız geri alınan adımın bugünkü bağındadır (S3d kontrolcü kararı 11; koruma). Örnek 1'in verisi (<see
    /// cref="Sakli_karar_geri_alinan_adimin_bag_devrinden_bagimsiz"/>), üç varyasyon: TT siparişleri geri alınan adımın satırının bağında
    /// değil ("Elle gir" onları başka dosyaya bağladı); geri alınan adımın satırları <c>Excluded</c>; adım kapandı (dosya kargolanmış, bağ
    /// orada kaldı; hâl anı kararın başından önce). Üçünde de devir beklenmez: TT'nin onay fiyatı sayılmaz, kalan 40, IG'nin saklı kararı
    /// ilk koşuda uygulanır (adım <c>Bound</c>, karar <c>RecipientPays</c>, bir <c>ShipmentDecisionApplied</c>, IG dosyası alıcı ödemeli).
    /// Devir kümesi bağ eşitliğini, <c>Excluded</c>'ı ya da <c>Reverting</c> hâlini sınamasaydı ilk koşu ertelenirdi.
    /// </summary>
    [Theory]
    [InlineData("Elle gir yeniden bağladı")]
    [InlineData("satır Excluded")]
    [InlineData("geri alınan adım kapandı")]
    public async Task Devir_kisa_devresi_yalniz_geri_alinan_adimin_bugunku_baginda(string vaka)
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        var closed = vaka == "geri alınan adım kapandı";
        var (other, file) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: !closed);
        switch (vaka)
        {
            case "Elle gir yeniden bağladı":
                var at = DateTimeOffset.UtcNow.AddMinutes(-10);
                var manual = await RunnerSeed.FileAsync(kit, s.Tt, ShipmentStatus.Pending, at);
                foreach (var order in s.TtOrders) await RunnerSeed.BindAsync(kit, order.Id, manual, at);
                break;
            case "satır Excluded":
                await kit.WithDbAsync(async db =>
                {
                    foreach (var row in await db.PaymentShipmentStepOrders.Where(o => o.StepId == other).ToListAsync()) row.Excluded = true;
                });
                break;
            default:
                await RunnerSeed.SetFileStatusAsync(kit, file, ShipmentStatus.Shipped);
                await RunnerSeed.SetStateAsync(kit, other, PaymentShipmentStepState.Closed);
                break;
        }
        (await AmountsAsync(_factory, kit, Guid.ParseExact(s.Ig, "N"), s.Record)).Remaining.Should().Be(40m,
            $"ön koşul ({vaka}): TT'nin onay fiyatı sayılmaz");

        (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, $"{vaka}: devir beklenmez, karar ilk koşuda uygulanır");

        await StoredDecisionAppliedAsync(kit, s.IgStep, vaka);
    }

    /// <summary>
    /// Devir kısa devresi okumanın siparişleriyle sınırlıdır (S3d kontrolcü kararı 11, Ω; kapsam çürütücüsünün minor'ı): başka bir kişinin
    /// siparişlerini bağlamış, onayı geri alınmış adım lisansta dururken kişinin saklı kararı ertelenmez. 3×100 + 80 isteği, saklı "Alıcı
    /// öder" (<c>Shortage</c>'a verilmiş). (kalan açık) 300 ödendi: karar ilk koşuda uygulanır. (kalan kapandı) 380 ödendi: karar ilk
    /// koşuda düşer. Kısa devre lisansın bütün devirlerine baksaydı ilgisiz ve takılı tek bir geri alınan adım lisanstaki bütün saklı
    /// kararları, kaldırmaları ve bağlı kart kararlarını bekletirdi (kalan kapandı kolunda ilk koşu ertelenirdi; kalan açık kolunu bekçi
    /// örter: başka kişinin siparişi temsilcide yok, kalan kesin Açık).
    /// </summary>
    [Theory]
    [InlineData("kalan açık")]
    [InlineData("kalan kapandı")]
    public async Task Devir_kisa_devresi_baska_kisinin_geri_alinan_adimini_beklemez(string vaka)
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, session, customer, count: 3);
        var open = vaka == "kalan açık";
        var paid = open ? 300m : 380m;
        var payment = await RunnerSeed.PaymentAsync(kit, paid);
        await RunnerSeed.AllocateAsync(kit, payment, record, paid, DateTimeOffset.UtcNow.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, Hex(customer), orders.Select(o => new RunnerSeed.Row(o.Id, 100m, record)),
            s => s.Decision = PaymentShipmentStepDecision.RecipientPays);
        await DecidedAsync(kit, stepId, payment, PaymentShipmentStepReason.Shortage, PaymentShipmentStepDecision.RecipientPays,
            DateTimeOffset.UtcNow.AddHours(-1));
        var other = await CustomerAsync(kit);
        var otherOrders = new List<Order>
        {
            await RunnerSeed.OrderAsync(kit, session, Hex(other), 100m), await RunnerSeed.OrderAsync(kit, session, Hex(other), 100m),
        };
        await RunnerSeed.OtherPaymentBondAsync(kit, Hex(other), otherOrders, revert: true);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), record)).Should().Be(open ? 80m : 0m, $"ön koşul ({vaka})");

        (await RunAsync(_factory, stepId)).Should().Be(StepRunOutcome.Bound, $"{vaka}: başka kişinin devri beklenmez");

        if (open)
            await StoredDecisionAppliedAsync(kit, stepId, vaka);
        else
        {
            var step = await RunnerSeed.LoadStepAsync(kit, stepId);
            (step.State, step.Decision).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)null), "kalan 0: düşer");
            (await RunnerSeed.EventsAsync(kit, stepId)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied);
            var file = step.Orders.Select(o => o.BoundShipmentId).Distinct().Should().ContainSingle().Subject!.Value;
            (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Pending);
        }
    }

    /// <summary>
    /// Takılan geri alınan adım kesin Açık kararda saklı kararı bekletmez (S3d kontrolcü kararı 11 eki (iii), tekdüze bekçi; kapsam
    /// çürütücüsünün minor'ı). Örnek 1'in IG ve TT adımları, 300 ödendi; TT siparişleri başka bir ödemenin, onayı geri alınmış ve deneme
    /// sınırını aşmış (<c>RetryExhausted</c>) TT adımının bağında. Düz okumada kalan 280 (TT'nin onay fiyatı sayılmaz); devir sayılanı en
    /// çok TT siparişlerinin istek fiyatı kadar (200) düşürür, ücret yalnız düşüşte doğar: kalan en az 80, sonuç kesin Açık. IG'nin saklı
    /// "Alıcı öder"i ilk koşuda uygulanır (adım <c>Bound</c>, bir <c>ShipmentDecisionApplied</c>, IG dosyası alıcı ödemeli). Bekçi olmasaydı
    /// karar geri alınan adım bitene dek (takılıysa süresiz) ertelenir, dosya bekletilmeden kargolanabilirdi.
    /// </summary>
    [Fact]
    public async Task Takilan_geri_alinan_adim_kesin_Acik_kararda_sakli_karari_bekletmez()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 300m, more: 0m);
        var (stuck, _) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: true);
        await kit.WithDbAsync(async db =>
        {
            var step = await db.PaymentShipmentSteps.SingleAsync(x => x.Id == stuck);
            step.Reason = PaymentShipmentStepReason.RetryExhausted;
            step.Attempts = PaymentShipmentStepRunner.ExhaustAfter;
            step.NextAttemptAt = DateTimeOffset.UtcNow + PaymentShipmentStepRunner.ExhaustedDelay;
        });
        (await AmountsAsync(_factory, kit, Guid.ParseExact(s.Ig, "N"), s.Record)).Remaining.Should().Be(280m,
            "ön koşul: TT'nin onay fiyatı sayılmaz");

        (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, "kalan − devirli siparişlerin istek fiyatları > 0: kesin Açık");

        await StoredDecisionAppliedAsync(kit, s.IgStep, "kesin Açık");
        (await RunnerSeed.LoadStepAsync(kit, stuck)).State.Should().Be(PaymentShipmentStepState.Reverting, "geri alınan adım takılı kaldı");
    }

    /// <summary>
    /// Takılan geri alınan adım kalanı bilinmeyen birimde saklı kararı bekletmez (S3d kontrolcü kararı 11 eki (iii), tekdüze bekçi).
    /// <see cref="Takilan_geri_alinan_adim_kesin_Acik_kararda_sakli_karari_bekletmez"/>'in verisi, kaydın istenen tutarı boş (net tutar
    /// ve bakiyeden önceki tutar boş: etkin tutar, dolayısıyla kalan bilinmez). Etkin tutarın boşluğu adım satırlarına bağlı değildir:
    /// devir ne getirirse getirsin kalan bilinmez, Kapandı hiç tutmaz, sonuç kesin Açık. IG'nin saklı "Alıcı öder"i ilk koşuda uygulanır.
    /// Bekçi bilinmeyen kalanı kesin Açık saymasaydı karar takılı geri alınan adım bitene dek (süresiz) ertelenirdi.
    /// </summary>
    [Fact]
    public async Task Takilan_geri_alinan_adim_kalani_bilinmeyen_birimde_sakli_karari_bekletmez()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.StoredSiblingsAsync(kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 300m, more: 0m);
        var (stuck, _) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: true);
        await kit.WithDbAsync(async db =>
        {
            var step = await db.PaymentShipmentSteps.SingleAsync(x => x.Id == stuck);
            step.Reason = PaymentShipmentStepReason.RetryExhausted;
            step.Attempts = PaymentShipmentStepRunner.ExhaustAfter;
            step.NextAttemptAt = DateTimeOffset.UtcNow + PaymentShipmentStepRunner.ExhaustedDelay;
            var request = await db.PaymentRequestRecords.SingleAsync(r => r.Id == s.Record);
            request.NetAmount = null;
            request.TotalBeforeBalance = null;
        });
        (await AmountsAsync(_factory, kit, Guid.ParseExact(s.Ig, "N"), s.Record)).Remaining.Should().BeNull(
            "ön koşul: istenen tutar boş, kalan bilinmez");

        (await RunAsync(_factory, s.IgStep)).Should().Be(StepRunOutcome.Bound, "kalan bilinmiyor: Kapandı hiç tutmaz, kesin Açık");

        await StoredDecisionAppliedAsync(kit, s.IgStep, "kalan bilinmiyor");
        (await RunnerSeed.LoadStepAsync(kit, stuck)).State.Should().Be(PaymentShipmentStepState.Reverting, "geri alınan adım takılı kaldı");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>"Evet"in sonucu: hareket, ödeme ve ödemenin adımları (müşteri satırına göre).</summary>
    private sealed record Confirmed(Guid TxId, Guid PaymentId, IReadOnlyList<PaymentShipmentStep> Steps);

    /// <summary><c>ShipmentStepChanged</c> olayının ayrıntısı: önceki ve yeni hâl ile neden (küçük harf kod) ve değişimin nedeni.</summary>
    private sealed record StepChange(string FromState, string? FromReason, string State, string? Reason, string Cause);

    /// <summary>500 + 80 iki "Evet"le ödendi: ilk adım <c>Shortage</c> doğdu, ikinci ödeme soruyu kaldırdı; koşucu önce ilkini (kümeyi
    /// bağlar), sonra ikincisini (kalan ödemesiyle <c>Bound</c>, satırları bağsız) koşturdu.</summary>
    private sealed record PaidInTwo(Guid Customer, Guid Record, IReadOnlyList<Order> Orders, Confirmed First, Confirmed Second, Guid File)
    {
        public Guid FirstStep => First.Steps.Single().Id;

        public Guid SecondStep => Second.Steps.Single().Id;
    }

    /// <summary>Kitin lisansı <c>enabled</c> (soru bayrağı, <c>Since</c> üç gün önce, eşleştirmeye açık bağlantı); bugünkü kargo ayarı
    /// eşik 1000, ücret 80. Kapının gerçek hâli iddia edilir.</summary>
    private static async Task<Kit> BankKitAsync(ApiFactory factory)
    {
        var kit = await Kit.CreateAsync(factory);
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
        (await GateAsync(factory, kit.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        await RunnerSeed.ShippingAsync(kit, threshold: 1000m, fee: 80m);
        return kit;
    }

    /// <summary>Müşteri ("Evet" asıl kaydı ister: projeksiyonuyla); Id'si.</summary>
    private static async Task<Guid> CustomerAsync(Kit kit)
    {
        var id = Guid.NewGuid();
        await kit.SeedProjectionAsync(id);
        return id;
    }

    private static string Hex(Guid customer) => customer.ToString("N");

    /// <summary>Müşterinin yayında 100'lük siparişleri ve onları isteyen kira kaydı (<see cref="RunnerSeed.RequestAsync"/>: istenen
    /// kargo <paramref name="fee"/>, varsayılan 80; 0 kargo istenmemiş istektir; varsayılan beş sipariş, beş saat önce).</summary>
    private static async Task<(List<Order> Orders, Guid Record)> SeedRequestAsync(
        Kit kit, Guid session, Guid customer, int count = 5, DateTimeOffset? at = null, decimal fee = 80m)
    {
        var orders = new List<Order>();
        for (var i = 0; i < count; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), 100m));
        return (orders, await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee,
            at ?? DateTimeOffset.UtcNow.AddHours(-5)));
    }

    /// <summary>Müşterinin alıcı ödemeli bayrağı (masaüstünün yapışkan bayrağı, kendi damgasıyla; Karar 6'nın kişi bayrağı).</summary>
    private static Task SetRecipientPaysAsync(Kit kit, Guid customer) =>
        kit.WithDbAsync(async db =>
        {
            var projection = await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == customer);
            projection.RecipientPaysActive = true;
            projection.RecipientPaysChangedAt = DateTimeOffset.UtcNow;
        });

    /// <summary>Kişinin <see cref="PaymentExpectationReader.MaxScopes"/> yeni kapsamı (her biri kendi yayınında, siparişsiz, bir saat
    /// önce): eski ve süresi geçmiş kapsam okuyucunun sınırı dışında kalır.</summary>
    private static async Task CrowdOutAsync(Kit kit, Guid customer)
    {
        for (var i = 0; i < PaymentExpectationReader.MaxScopes; i++)
            await RunnerSeed.RequestAsync(kit, Hex(customer), Guid.NewGuid(), [], fee: 0m, DateTimeOffset.UtcNow.AddHours(-1));
    }

    /// <summary>"Evet" karar servisinden (sahip, panel; uç yok): havale ve <c>Awaiting</c> satırı yazılır, kayıtlar bugünkü
    /// sürümleriyle seçilir; yanıt <c>Ok</c>.</summary>
    private static async Task<Confirmed> ConfirmAsync(ApiFactory factory, Kit kit, Guid customer, decimal amount, params Guid[] records)
    {
        var tx = await TransferAsync(kit, amount);
        var versions = await kit.ReadDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => records.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Version));
        BankDecisionReply reply;
        using (var scope = factory.Services.CreateScope())
            reply = await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(kit.LicenseId, tx,
                new BankConfirmInput(customer, 1, Guid.NewGuid(), null, null,
                    records.Select(r => new RecordToken(r, versions[r])).ToList()),
                OwnerAtPanel, kit.CustomerId, DataDestruction.AdminActor, CancellationToken.None);
        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet");
        var payment = await kit.ReadDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == tx).Select(p => p.Id).SingleAsync());
        var steps = await kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .Where(s => s.PaymentId == payment).OrderBy(s => s.CustomerKey).ToListAsync());
        return new Confirmed(tx, payment, steps);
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

    /// <summary>Onayın geri alınması karar servisinden (sahip, panel, yanlış müşteri), satırın bugünkü revizyonuyla; yanıt
    /// <c>Ok</c>.</summary>
    private static async Task RevertAsync(ApiFactory factory, Kit kit, Guid txId)
    {
        var revision = await kit.ReadDbAsync(db => db.PaymentMatches.AsNoTracking()
            .Where(m => m.BankTransactionId == txId).Select(m => m.DecisionRevision).SingleAsync());
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().RevertAsync(kit.LicenseId, txId,
                BankRevertReason.WrongCustomer, revision, Guid.NewGuid(), OwnerAtPanel, DataDestruction.AdminActor,
                CancellationToken.None))
            .Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: geri alma");
    }

    /// <summary>Müşterinin bekleyen dekontu (kaydeder); Id'si.</summary>
    private static async Task<Guid> ReceiptAsync(Kit kit, Guid customer, decimal amount)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        await kit.WithDbAsync(db =>
        {
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = kit.LicenseId, Amount = amount, PaidAt = at, ReferansNo = $"r-{Guid.NewGuid():N}",
                Status = PaymentStatus.Pending, WpfCustomerId = customer, CreatedAt = at, UpdatedAt = at,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Dekont onayı karar servisinden (sahip, dekont onayı yüzeyi, seçimsiz); sonuç <c>Decided</c>.</summary>
    private static async Task ApproveReceiptAsync(ApiFactory factory, Kit kit, Guid receipt)
    {
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ApproveReceiptAsync(receipt, kit.CustomerId, null,
                OwnerApproving, CancellationToken.None))
            .Outcome.Should().Be(PaymentDecisionOutcome.Decided, "ön koşul: dekont onayı");
    }

    /// <summary>
    /// 500 + 80 iki "Evet"le (<see cref="PaidInTwo"/>): ilk adım <c>Shortage</c> doğar, ikinci ödeme soruyu kaldırır (ön koşul); koşucu
    /// önce ilkini, sonra ikincisini koşturur. <paramref name="extraOpen"/> doluysa müşterinin o tutarda türetilmiş açık dosyası önceden
    /// vardır (ilk adım ona bağlar; havuz eşiğe ulaşabilir).
    /// </summary>
    private static async Task<PaidInTwo> PaidInTwoAsync(ApiFactory factory, Kit kit, Guid session, decimal extraOpen = 0m)
    {
        var customer = await CustomerAsync(kit);
        if (extraOpen > 0m) await RunnerSeed.FileWithOrdersAsync(kit, session, Hex(customer), extraOpen);
        var (orders, record) = await SeedRequestAsync(kit, session, customer);
        var first = await ConfirmAsync(factory, kit, customer, 500m, record);
        first.Steps.Should().ContainSingle().Which.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 500 < 580");
        var second = await ConfirmAsync(factory, kit, customer, 80m, record);
        (await RunnerSeed.LoadStepAsync(kit, first.Steps.Single().Id)).State.Should().Be(PaymentShipmentStepState.Waiting,
            "ön koşul: ikinci ödeme soruyu kaldırdı");
        await RunAsync(factory, first.Steps.Single().Id);
        (await RunAsync(factory, second.Steps.Single().Id)).Should().Be(StepRunOutcome.Bound, "ön koşul: kalan ödemesi");
        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        return new PaidInTwo(customer, record, orders, first, second, file);
    }

    /// <summary>Karar bekleyen adımı bağlıyken sorulmuş biçime getirir (<see cref="RunnerSeed.BindWhileAskingAsync"/>: kaydeder, donmuş
    /// siparişler yeni <c>Pending</c> dosyaya adımın bağıyla bağlanır, <c>BoundNeedsDecision</c>; jeton değişmez).</summary>
    private static Task BindWhileAskingAsync(Kit kit, Guid stepId) => RunnerSeed.BindWhileAskingAsync(kit, stepId);

    /// <summary>Ödeme (tutarı kayda tahsis edildi, iki saat önce) ve onun <c>Bound</c> adımı, verilen satırlarla (sipariş, onay fiyatı;
    /// kayıt <paramref name="stepRecord"/>, yoksa tahsisin kaydı): <paramref name="bound"/> ise siparişler yeni açık dosyaya adımın bağıyla
    /// bağlanır, değilse satırlar bağsız (kalan ödemesiyle bağlı adım). Ödeme ve adım.</summary>
    private static async Task<(Guid Payment, Guid Step)> PaymentWithStepAsync(Kit kit, Guid customer, Guid record, decimal amount,
        IReadOnlyList<(Order Order, decimal Approval)> rows, bool bound, Guid? stepRecord = null)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        var payment = await RunnerSeed.PaymentAsync(kit, amount);
        await RunnerSeed.AllocateAsync(kit, payment, record, amount, at);
        Guid? file = null;
        if (bound)
        {
            file = await RunnerSeed.FileAsync(kit, Hex(customer), ShipmentStatus.Pending, at);
            foreach (var (order, _) in rows) await RunnerSeed.BindAsync(kit, order.Id, file.Value, at);
        }

        var step = await RunnerSeed.StepAsync(kit, payment, Hex(customer),
            rows.Select(r => new RunnerSeed.Row(r.Order.Id, r.Approval, stepRecord ?? record, BoundShipmentId: file,
                BoundSetAt: bound ? at : null)),
            s => s.State = PaymentShipmentStepState.Bound);
        return (payment, step);
    }

    /// <summary>Onayın geri alınmasının yeniden sorması, izleyiciden doğrudan (<see cref="RunnerSeed.ReaskRevertedAsync"/>).</summary>
    private static Task ReaskRevertedAsync(ApiFactory factory, Kit kit, Guid payment) => RunnerSeed.ReaskRevertedAsync(factory, kit, payment);

    /// <summary>Saklı "Alıcı öder" uygulandı: adım <c>Bound</c>, karar <c>RecipientPays</c>, tek <c>ShipmentDecisionApplied</c>, adımın
    /// bağlarının tek dosyası alıcı ödemeli.</summary>
    private static async Task StoredDecisionAppliedAsync(Kit kit, Guid stepId, string because)
    {
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Decision).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays), because);
        (await RunnerSeed.EventsAsync(kit, stepId)).Count(e => e.Action == BankDecisionActions.ShipmentDecisionApplied)
            .Should().Be(1, because);
        var file = step.Orders.Select(o => o.BoundShipmentId).Distinct().Should().ContainSingle(because).Subject!.Value;
        (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.RecipientPays, because);
    }

    /// <summary>Kart kararının olayı (<see cref="RunnerSeed.DecidedAsync"/>: yanıtlanan neden <c>ReasonCode</c>'da, karar kebab, etki
    /// boş), verilen anla.</summary>
    private static Task DecidedAsync(Kit kit, Guid stepId, Guid payment, PaymentShipmentStepReason answered,
        PaymentShipmentStepDecision decision, DateTimeOffset at) =>
        RunnerSeed.DecidedAsync(kit, stepId, payment, answered, decision, at);

    /// <summary>Adım karar bekler (<see cref="RunnerSeed.Ask"/>: bağlanmamış; sıradaki deneme boş).</summary>
    private static void Ask(PaymentShipmentStep step, PaymentShipmentStepReason reason) => RunnerSeed.Ask(step, reason);

    /// <summary>Koşucuyu DI'ın yeni bir kapsamından çözüp adımı koşturur (işin yaptığı gibi).</summary>
    private static async Task<StepRunOutcome> RunAsync(ApiFactory factory, Guid stepId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    /// <summary>İşin vadeli taramasını DI'ın yeni bir kapsamında koşturur (Hangfire'ın yaptığı gibi).</summary>
    private static async Task RunJobAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepJob>().RunAsync(CancellationToken.None);
    }

    /// <summary>Kaydın biriminin kalanı ve etkin tutarının ücreti, okuyucudan (veritabanının bugünkü hâli, bindirmesiz), fabrikanın
    /// yeni bir kapsamında.</summary>
    private static async Task<(decimal? Remaining, decimal Fee)> AmountsAsync(ApiFactory factory, Kit kit, Guid customer, Guid record)
    {
        using var scope = factory.Services.CreateScope();
        var read = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
            kit.LicenseId, customer, 0m, DateTimeOffset.UtcNow, CancellationToken.None);
        return (read.Allocation.Single(r => r.RecordId == record).Remaining, read.Facts[record].Amounts.Fee);
    }

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla.</summary>
    private static async Task<BankQuestionState> GateAsync(ApiFactory factory, Guid license)
    {
        using var scope = factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license, bank,
            CancellationToken.None)).State;
    }

    /// <summary>Kuyruktaki kargo koşucusu işlerinin (<c>PaymentShipmentStepJob.RunStepsAsync</c>) adım Id'leri: verilen adımlardan
    /// birini taşıyanlar, iş başına bir dizi.</summary>
    private static List<Guid[]> StepRuns(ApiFactory factory, IReadOnlyCollection<Guid> stepIds) =>
        factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi().EnqueuedJobs("default", 0, 1000)
            .Select(j => j.Value.Job)
            .Where(job => job is not null && job.Type == typeof(PaymentShipmentStepJob)
                          && job.Method.Name == nameof(PaymentShipmentStepJob.RunStepsAsync))
            .Select(job => (Guid[])job.Args[0])
            .Where(ids => ids.Any(stepIds.Contains))
            .ToList();

    /// <summary>Kardeş adımların son hâli (<see cref="RunnerSeed.SiblingsSettledAsync"/>: ikisi de <c>Bound</c>, neden boş, karar
    /// <paramref name="decision"/>, uygulandıysa adım başına bir <c>ShipmentDecisionApplied</c>; dosya tek, durumu
    /// <paramref name="status"/>).</summary>
    private static Task SiblingsSettledAsync(Kit kit, RunnerSeed.Siblings s, PaymentShipmentStepDecision? decision,
        ShipmentStatus status, string because) =>
        RunnerSeed.SiblingsSettledAsync(kit, s, decision, status, because);

    /// <summary>Adımın <c>ShipmentStepChanged</c> olaylarının ayrıntıları, yazılış sırasıyla.</summary>
    private static async Task<List<StepChange>> ChangesAsync(Kit kit, Guid stepId) =>
        (await RunnerSeed.EventsAsync(kit, stepId))
        .Where(e => e.Action == BankDecisionActions.ShipmentStepChanged)
        .Select(ChangeOf)
        .ToList();

    /// <summary><c>ShipmentStepChanged</c> olayının ayrıntısı; koşucunun aktörü, hareket ve müşteri boş; anahtarlar telin sırasıyla
    /// sabit (5 dakikalık işin <c>shipment-closed</c> olayıyla aynı biçim).</summary>
    private static StepChange ChangeOf(BankDecisionEvent e)
    {
        e.Action.Should().Be(BankDecisionActions.ShipmentStepChanged);
        (e.ActorKind, e.Surface, e.TxId, e.WpfCustomerId).Should().Be(
            (BankDecisionActorKind.System, BankDecisionSurface.Runner, (Guid?)null, (Guid?)null));
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("fromState", "fromReason", "state", "reason", "cause");
        return new StepChange(root.GetProperty("fromState").GetString()!, root.GetProperty("fromReason").GetString(),
            root.GetProperty("state").GetString()!, root.GetProperty("reason").GetString(), root.GetProperty("cause").GetString()!);
    }

    /// <summary>Hâlin ya da nedenin küçük harf kodu (olayların tel kuralı).</summary>
    private static string Code(Enum value) => value.ToString().ToLowerInvariant();
}
