using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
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
/// Kargo adımının koşucusu gerçek SQL Server'da (banka havalesi spec'i 2026-10-10 §4.6.1-4/5/6, §4.6.6-3; S3d planı Görev 6, Karar 10,
/// 11): koşucunun sorguları SQL'e çevrilir ve müşteri değeri sorguya parametreyle girer (adımın <c>CustomerKey</c>'i BIN2, siparişin ve
/// dosyanın müşterisi varsayılan harmanda: SQL'de karşılaştırılsaydı 468); <c>ship</c> kilidi <c>attach-shipment</c>'ınkiyle aynı
/// addadır, tutulan kilit koşucuyu bekletir. Bekleme <see cref="AppLockWaiterProbe"/> ile görülür, sabit süre yok; önce sonuç, en sonda
/// bekleme iddia edilir. Ön geçişten sonra commit eden banka geri alması (Görev 8 karşı denetiminin bulgu 1'i, RCSI açık): sıra
/// <see cref="ReadQueryHook"/> ile, geri alma karar servisinin gerçek yolundan (<see cref="BankServiceGraph"/>; kitin lisansı banka
/// kararına açılır). Kardeş adımın bağı <see cref="ShortageTracker"/>'ın kararı sürerken commit edilirse (kontrolcü kararı 6, E
/// incelemesinin bulgu 1'i): sıra yine <see cref="ReadQueryHook"/> ile, kardeşin koşusu ayrı bağlam ve işlemde. Kardeşin bağı yeniden
/// sorma sürerken commit edilirse (kontrolcü kararı 9): tek tahsisin geri alınması karar servisinden, DI'ın kancalı kapsamında; kanca
/// kardeşin koşusunu bekleyen bağ ön sorgusunun, düz ve öngörülü okumanın adım satırlarının ya da ödeme kümesi sorgusunun hemen
/// öncesinde koşturur. Geri alma ya da devir saklı karar sürerken commit edilirse (kontrolcü kararı 11): kanca geri almayı ve geri alınan
/// adımın koşusunu düz okumanın adım satırlarından ya da devrin son görüntüsünden hemen önce, ayrı bağlam ve işlemde koşturur.
/// <see cref="ShortageTracker"/>'ın
/// dört girişinin (tahsis, geri alma, kalanın yeniden okunması, 5 dakikalık iş) sorguları gerçek veride çevrilir (S3d Görev 13'ün
/// kontrolcü eki E1); yeniden sormanın devir yolununkiler de (B okuması, Karar 14 adayları, ücret tavanı; kontrolcü kararı 11; tavanın
/// aday sorgusundan sonra commit eden devir, kontrolcü kararı 13). Bağlama
/// kolunun kuralları <see cref="PaymentShipmentStepRunnerTests"/>'te (InMemory). Tohumlar üretilir.
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PaymentShipmentStepRunnerRelationalTests : IAsyncLifetime
{
    /// <summary>Probun üst sınırı: tam paketin yükü altında da koşucunun kilitte görülmesine yeter. Bekleme süresi iddia
    /// edilmez.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

    /// <summary>Geçerli banka anahtarı (32 bayttan uzun), üretilir: bayraklı ve bağlantılı lisans <c>enabled</c> olur.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    private readonly SqlServerContainerFixture _sql;
    private string _connectionString = null!;
    private RunnerFactory _factory = null!;
    private Kit _kit = null!;

    public PaymentShipmentStepRunnerRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connectionString = await _sql.CreateDatabaseAsync();
        _factory = new RunnerFactory(_connectionString);
        _kit = await Kit.CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Before = null;
        _factory.Queries.Disarm();
        _kit.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Koşucunun bütün sorguları SQL Server'da çevrilir, müşteri parametreyle girer (468 yok). Üç adım dalları dolaşır: (A) GUID'li
    /// müşteride bağlanan sipariş, onaydan sonra iptal edilip kalanı eksiye inen satır (okuyucu ve kart kararı sorgusu), kartta seçilmeyen
    /// satır ve saklı <c>hold</c> (çekirdek, etki ve olay) ⇒ <c>BoundNeedsDecision(OrdersChanged)</c>, dosya <c>Held</c>; (B) GUID'siz yerel
    /// müşteride (ham anahtar: kilit, açık dosya ve süzgeç ordinal) var olan açık dosyaya bağ ve eşikte havuz (kargo ayarı) ⇒
    /// <c>BoundNeedsDecision(Threshold)</c>; (C) A'nın bağladığı siparişte kalan ödemesi (öbür adımın satırı, kayıt kapsamı ve tahsis
    /// sorguları) ⇒ <c>Bound</c>.
    /// </summary>
    [Fact]
    public async Task Kosucu_sorgulari_SQLe_cevrilir_musteri_parametreyle_468_yok()
    {
        await RunnerSeed.ShippingAsync(_kit, threshold: 300m, fee: 50m);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;

        var customer = RunnerSeed.NewCustomer();
        var kept = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var cancelled = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var excluded = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(_kit, customer, session, [kept, cancelled], fee: 80m, now.AddHours(-5));
        var paid = await RunnerSeed.PaymentAsync(_kit, 280m);
        await RunnerSeed.AllocateAsync(_kit, paid, record, 280m, now.AddHours(-3));
        var first = await RunnerSeed.StepAsync(_kit, paid, customer,
            [new(kept.Id, 100m, record), new(cancelled.Id, 100m, record), new(excluded.Id, 100m, Excluded: true)],
            s =>
            {
                s.CreatedAt = s.StateChangedAt = now.AddHours(-2);
                s.Decision = PaymentShipmentStepDecision.Hold;
            });
        await RunnerSeed.CancelAsync(_kit, cancelled.Id, now.AddHours(-1), stamped: true);

        (await RunAsync(first)).Should().Be(StepRunOutcome.NeedsDecision);

        var firstStep = await RunnerSeed.LoadStepAsync(_kit, first);
        (firstStep.State, firstStep.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            "ödenmiş ürün onaydan sonra iptal edildi (kalan −100)");
        var file = (await _kit.OrderAsync(kept.Id)).ShipmentId;
        file.Should().Be(firstStep.ProposedShipmentId);
        (await _kit.ShipmentAsync(file!.Value)).Status.Should().Be(ShipmentStatus.Held, "saklı hold uygulandı");
        (await _kit.OrderAsync(excluded.Id)).ShipmentId.Should().BeNull("kartta seçilmeyen satır bağlanmaz");
        (await RunnerSeed.EventsAsync(_kit, first)).Select(e => e.Action).Should().BeEquivalentTo(
            new[] { BankDecisionActions.ShipmentBound, BankDecisionActions.ShipmentDecisionApplied });

        var local = $"yerel-{Guid.NewGuid():N}";
        var openFile = await RunnerSeed.FileWithOrdersAsync(_kit, session, local, 250m);
        var raw = await RunnerSeed.OrderAsync(_kit, session, local, 100m);
        var second = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), local, [new(raw.Id, 100m)]);

        (await RunAsync(second)).Should().Be(StepRunOutcome.NeedsDecision);

        var secondStep = await RunnerSeed.LoadStepAsync(_kit, second);
        (secondStep.State, secondStep.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold),
            "havuz 350 eşikte");
        (await _kit.OrderAsync(raw.Id)).ShipmentId.Should().Be(openFile, "ham müşterinin açık dosyasına bağlanır");

        var rest = await RunnerSeed.PaymentAsync(_kit, 80m);
        await RunnerSeed.AllocateAsync(_kit, rest, record, 80m, now.AddMinutes(-30));
        var third = await RunnerSeed.StepAsync(_kit, rest, customer, [new(kept.Id, 100m, record)]);

        (await RunAsync(third)).Should().Be(StepRunOutcome.Bound, "kalan ödemesi: A'nın bağı ve bu ödemenin tahsisi");

        (await RunnerSeed.LoadStepAsync(_kit, third)).State.Should().Be(PaymentShipmentStepState.Bound);
    }

    /// <summary>
    /// Koşucu <c>ship</c> kilidini <c>attach-shipment</c> ile aynı adla alır (Karar 11; §4.6.6-3): "Elle gir"in işaretli
    /// <c>attach-shipment</c>'ı aynı müşterinin başka bir siparişini bağlarken (kilidi tutarken, kaydından hemen önce) koşucu başlar
    /// ve kilitte bekler; attach commit olunca koşucu adımın kümesini attach'ın açtığı dosyaya bağlar.
    /// </summary>
    [Fact]
    public async Task Kosucu_ship_kilidini_attach_ile_ayni_adla_alir()
    {
        var customer = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var picked = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var first = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 200m), customer,
            [new(first.Id, 100m), new(second.Id, 100m)]);
        var proposed = Guid.NewGuid();
        Task<StepRunOutcome>? runner = null;
        var waited = false;
        var doneWhileHeld = true;
        _factory.Hook.When = db => db.ChangeTracker.Entries<SalesCommandLog>().Any(e => e.State == EntityState.Added);
        _factory.Hook.Before = async () =>
        {
            runner = Task.Run(() => RunAsync(stepId));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connectionString, WaitLimit, CancellationToken.None);
            doneWhileHeld = runner.IsCompleted;
        };

        var attach = await _kit.SendAsync(_kit.Body(Guid.NewGuid(), "attach-shipment",
            new { customerId = customer, proposedShipmentId = proposed, subset = true }, [(picked.Id, picked.SyncVersion)]));

        attach.StatusCode.Should().Be(HttpStatusCode.OK, await attach.Content.ReadAsStringAsync());
        runner.Should().NotBeNull("kanca koşucuyu attach'ın kaydından önce başlatmalı");
        (await runner!).Should().Be(StepRunOutcome.Bound);
        foreach (var order in new[] { picked, first, second })
            (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(proposed, "koşucu attach'ın commit ettiği dosyaya bağlar");
        doneWhileHeld.Should().BeFalse("koşucu attach'ın tuttuğu kilit bırakılmadan bitmez");
        waited.Should().BeTrue("koşucu ship kilidini attach ile aynı adla ister ve bekler");
    }

    /// <summary>
    /// Onaydan sonraki iptalin kalanı koşunun kendi bağlarını görür (Karar 21 b; §4.6.1-5 "adım bağlandıktan sonra"): kalan, bağlar
    /// kaydedildikten sonra aynı işlemde okunur; okuyucu işlemin commit olmamış bağlarını ve onay fiyatlarını görür. İstek X 100 +
    /// Y 100 + Z 50 + 80, X onaydan önce 20'ye indi (250 ödendi, onay fiyatı 20), onaydan sonra Z iptal edildi ve X 100'e döndü:
    /// bağsızken kalan +30, bağdan sonra −50 ⇒ <c>BoundNeedsDecision(OrdersChanged)</c>; bağ ve hâl birlikte commit olur.
    /// </summary>
    [Fact]
    public async Task Onaydan_sonraki_iptalin_kalani_islemin_kendi_baglarini_gorur()
    {
        var seeded = await RunnerSeed.RepricedThenCancelledAsync(_kit);
        (await RunnerSeed.RemainingAsync(_factory, _kit, seeded.Customer, seeded.Record)).Should().Be(30m,
            "ön koşul: bağsız satırın onay fiyatı (20) sayılmaz");

        (await RunAsync(seeded.Step)).Should().Be(StepRunOutcome.NeedsDecision);

        var step = await RunnerSeed.LoadStepAsync(_kit, seeded.Step);
        (step.State, step.Reason, step.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged, 1),
            "kalan bağdan sonra okundu (−50); hâl aynı işlemde, jeton bir kez");
        (await _kit.OrderAsync(seeded.Repriced)).ShipmentId.Should().Be(step.ProposedShipmentId);
        (await RunnerSeed.RemainingAsync(_factory, _kit, seeded.Customer, seeded.Record)).Should().Be(-50m);
    }

    /// <summary>
    /// Aynı müşteride önce <c>Reverting</c>'in kilit altındaki tamamlayıcısı (Görev 8 karşı denetiminin bulgu 1'i; §4.6.1-4, Karar 14):
    /// koşucunun ön geçişi kilitten ve işlemden önce okur, banka yolunun geri alması (<see cref="PaymentShipmentSteps.Revert"/>)
    /// <c>ship</c> kilidi almadan <c>Reverting</c> yazar. İki ödeme aynı kümeyi kapsar: P1'in ("Evet") adımı kümeyi bağlamış
    /// (<c>Bound</c>); P2'nin adımı <c>Waiting</c> (neden <c>ModeOff</c>: önceki koşusu mod Off'u gördü, mod artık On; saklı
    /// <c>hold</c>; deneme 1: üçü de varsayılandan farklı, korundukları ayırt edilir; ödemesinin kayda tahsisi var, geri alma onu
    /// <c>Shortage</c> ile yeniden sormaz) ve kümesinin hepsi P1'in bağıyla düşer. P2'nin koşusu ön geçişten geçmiş ve kilidi almışken,
    /// kalan ödemesi sorgusundan hemen önce P1'in onayı karar servisinin gerçek yolundan, ayrı bağlam ve işlemde geri alınır ve commit
    /// edilir. Kalan ödemesi <c>Reverting</c> adımın bağını saymaz; yine de P2 <c>NothingToBind</c>'e düşmez: düşen siparişin bağı geri
    /// alınan adımın satırının bağıdır, adım bekler (neden, saklı karar ve deneme sayısı değişmez, sıradaki deneme 4 dk sonra, jeton
    /// + 1, olay yok). P1'in adımı koşunca bağ P2'ye geçer; P2'nin sonraki koşusu kendi bağıyla <c>Bound</c>, saklı karar dosyaya iner.
    /// </summary>
    [Fact]
    public async Task Geri_alma_on_gecisten_sonra_commit_edilirse_adim_bos_karta_dusmez_bekler()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connectionString)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");
        var customer = RunnerSeed.NewCustomer();
        await EnableBankAsync(customer);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var first = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(_kit, customer, session, [first, second], fee: 0m, now.AddHours(-5));
        var tx = await AwaitingAsync(200m, customer);
        (await ConfirmAsync(tx, customer, record)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: P1'in Evet'i");
        var p1 = await _kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.Payment.BankTransactionId == tx).Select(s => s.Id).SingleAsync());
        (await RunAsync(p1)).Should().Be(StepRunOutcome.Bound, "ön koşul: P1'in adımı kümeyi bağladı");
        var bond = await _kit.OrderAsync(first.Id);
        bond.ShipmentId.Should().NotBeNull("ön koşul");
        var payment = await RunnerSeed.PaymentAsync(_kit, 200m);
        await RunnerSeed.AllocateAsync(_kit, payment, record, 200m, now.AddHours(-1));
        var p2 = await RunnerSeed.StepAsync(_kit, payment, customer, [new(first.Id, 100m, record), new(second.Id, 100m, record)],
            s =>
            {
                s.Reason = PaymentShipmentStepReason.ModeOff;
                s.Decision = PaymentShipmentStepDecision.Hold;
                s.Attempts = 1;
            });
        var before = await RunnerSeed.LoadStepAsync(_kit, p2);
        before.Reason.Should().NotBeNull("ön koşul: dolu neden; boş olsaydı aşağıdaki neden iddiası ayırt etmezdi");
        BankRevertReply? reverted = null;
        _factory.Queries.Arm(
            sql => sql.Contains("FROM [PaymentShipmentStepOrders]", StringComparison.Ordinal)
                   && sql.Contains("[RecordId] IS NOT NULL", StringComparison.Ordinal),
            async () => reverted = await RevertAsync(tx));

        StepRunOutcome outcome;
        DateTimeOffset started, ended;
        try
        {
            started = DateTimeOffset.UtcNow;
            outcome = await RunAsync(p2);
            ended = DateTimeOffset.UtcNow;
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        reverted.Should().NotBeNull("kanca P2'nin kalan ödemesi sorgusundan hemen önce tetiklenmeli");
        reverted!.Kind.Should().Be(BankDecisionReplyKind.Ok, "P1'in onayı geri alındı");
        (await RunnerSeed.LoadStepAsync(_kit, p1)).State.Should().Be(PaymentShipmentStepState.Reverting,
            "ön koşul: geri alma ön geçişten sonra commit etti, P1'in adımı henüz koşmadı");
        outcome.Should().Be(StepRunOutcome.Waiting, "düşen siparişin bağı geri alınan adımın: boş karta düşmez, bekler");
        var waiting = await RunnerSeed.LoadStepAsync(_kit, p2);
        (waiting.State, waiting.Reason, waiting.Decision, waiting.Attempts, waiting.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, before.Reason, before.Decision, before.Attempts, before.Version + 1),
            "neden, saklı karar ve deneme sayısı değişmez (koşu sayılmaz); jeton + 1");
        waiting.NextAttemptAt.Should().BeOnOrAfter(started + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(ended + PaymentShipmentStepRunner.RetryDelay);
        waiting.Orders.Should().OnlyContain(o => o.BoundShipmentId == null, "bağlamadı");
        (await RunnerSeed.EventsAsync(_kit, p2)).Should().BeEmpty("NothingToBind yazılmadı: ShipmentBound ya da başka olay yok");

        (await RunAsync(p1)).Should().Be(StepRunOutcome.Closed, "geri alınan adım kapanır");
        (await RunnerSeed.LoadStepAsync(_kit, p2)).Orders.Should().OnlyContain(
            o => o.BoundShipmentId == bond.ShipmentId && o.BoundSetAt == bond.ShipmentSetAt, "bağ bekleyen adıma devredildi (Karar 14)");

        (await RunAsync(p2)).Should().Be(StepRunOutcome.Bound, "sonraki deneme kendi bağını görür");
        var bound = await RunnerSeed.LoadStepAsync(_kit, p2);
        (bound.State, bound.Reason, bound.Attempts).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, 0));
        foreach (var order in new[] { first, second })
            (await _kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new { bond.ShipmentId, bond.ShipmentSetAt },
                "bağ çözülmedi, devredildi");
        (await _kit.ShipmentAsync(bond.ShipmentId!.Value)).Status.Should().Be(ShipmentStatus.Held,
            "saklı hold düşmedi, devirden sonra kümenin dosyasına uygulandı");
    }

    /// <summary>
    /// Devredilen bağın çözülmesinde ödenen fiyatın zincir okuması (kontrolcü kararı 3, Karar 15'e ek) SQL Server'da çevrilir ve
    /// zinciri bulur: A (onay fiyatı 100) fiyat 120'deyken bağlar (<c>PaidPrice</c> 100, <c>PriceSetAt</c> bağ anı); A geri alınınca bağ
    /// B'nin satırına (onay fiyatı 120) geçer; B geri alınınca çözme aynı bağı taşıyan A'nın (<c>Closed</c>) satırını bulur,
    /// <c>PaidPrice</c> silinir, damga çözme anı. Adımlar üretimin <see cref="PaymentShipmentSteps.Revert"/>'iyle geri alınır. Kurallar
    /// <see cref="PaymentShipmentStepRevertTests"/>'te (InMemory).
    /// </summary>
    [Fact]
    public async Task Devredilen_bagin_cozulmesinde_odenen_fiyatin_zincir_okumasi_SQLe_cevrilir()
    {
        var customer = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(_kit, session, customer, 120m);
        var first = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), customer, [new(order.Id, 100m)]);
        (await RunAsync(first)).Should().Be(StepRunOutcome.Bound, "ön koşul: A bağladı");
        var bond = await _kit.OrderAsync(order.Id);
        (bond.PaidPrice, bond.PriceSetAt).Should().Be(((decimal?)100m, bond.ShipmentSetAt), "ön koşul: A onay fiyatını yazdı");
        var second = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 120m), customer, [new(order.Id, 120m)]);
        Task RevertStepAsync(Guid stepId) => _kit.WithDbAsync(async db => PaymentShipmentSteps.Revert(
            await db.PaymentShipmentSteps.Where(s => s.Id == stepId).ToListAsync(), DateTimeOffset.UtcNow));

        await RevertStepAsync(first);
        (await RunAsync(first)).Should().Be(StepRunOutcome.Closed);
        (await RunnerSeed.LoadStepAsync(_kit, second)).Orders.Single().Should().BeEquivalentTo(new
        {
            BoundShipmentId = bond.ShipmentId, BoundSetAt = bond.ShipmentSetAt,
        }, "ön koşul: bağ B'nin satırına geçti (Karar 14)");
        await RevertStepAsync(second);
        (await RunAsync(second)).Should().Be(StepRunOutcome.Closed);

        var cleared = await _kit.OrderAsync(order.Id);
        (cleared.ShipmentId, cleared.PaidPrice).Should().Be(((Guid?)null, (decimal?)null),
            "ödenen fiyatı zincirin ilk adımı yazdı: bağla birlikte silinir");
        cleared.PriceSetAt.Should().Be(cleared.ShipmentSetAt, "birim damgası çözme anını alır");
    }

    /// <summary>
    /// Kardeş adımların bekleyen bağ okuması SQL Server'da çevrilir (kontrolcü kararı 6): bekleyen bağ sorgusu, süzgecin girdileri
    /// (siparişler, yayınlar, asıl kayıt) ve çok adımlı bindirme (okuyucunun tek <c>Contains</c> süzgeci). Örnek 1'in IG-önce vakası:
    /// IG adımının ilk koşusu ertelenir (düz okumada kalan 40, öngörülü okumada 0; bağları kaydedilir, <c>Waiting</c>, karar aynı),
    /// TT koşunca karar düşer, IG'nin ikinci koşusu da düşürür; iki adım <c>Bound</c>, karar boş, <c>ShipmentDecisionApplied</c> yok,
    /// iki dosya <c>Pending</c>. Kurallar <see cref="ShortageTrackerTests"/>'te (InMemory).
    /// </summary>
    [Fact]
    public async Task Kardes_adimlarin_bekleyen_bag_okumasi_SQLe_cevrilir_ertelenen_karar_sonra_duser()
    {
        var s = await RunnerSeed.StoredSiblingsAsync(_kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(40m, "ön koşul: TT bağsız");

        (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Waiting, "düz okumada kalan 40, öngörülü okumada 0: ertelenir");

        var deferred = await RunnerSeed.LoadStepAsync(_kit, s.IgStep);
        (deferred.State, deferred.Reason, deferred.Decision, deferred.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
                (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays, 1),
            "karar aynı, neden boş, jeton + 1");
        deferred.Orders.Should().OnlyContain(o => o.BoundShipmentId != null, "bu denemenin bağları kaydedildi");

        (await RunAsync(s.TtStep)).Should().Be(StepRunOutcome.Bound, "TT'nin bağıyla kalan 0");
        (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Bound, "sonraki deneme: kalan 0");

        foreach (var stepId in new[] { s.IgStep, s.TtStep })
        {
            var step = await RunnerSeed.LoadStepAsync(_kit, stepId);
            (step.State, step.Reason, step.Decision).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null), "karar düştü");
            var file = step.Orders.Select(o => o.BoundShipmentId).Distinct().Should().ContainSingle().Subject;
            (await _kit.ShipmentAsync(file!.Value)).Status.Should().Be(ShipmentStatus.Pending);
            (await RunnerSeed.EventsAsync(_kit, stepId)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied);
        }
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(0m, "hepsi bağlandı");
    }

    /// <summary>
    /// Kardeşin bağı kararın okumaları sürerken commit edilse de saklı karar bayat okumayla uygulanmaz (kontrolcü kararı 6; E
    /// incelemesinin bulgu 1'i, RCSI açık): izleyici bekleyen bağ sorgusunu düz okumadan ÖNCE yapar (<see cref="ShortageTracker"/>,
    /// "Okuma sırası"). Örnek 1'in IG-önce vakası; TT'nin adımı IG'nin koşusu sürerken, verilen sorgunun hemen öncesinde ayrı bağlam ve
    /// işlemde koşar ve commit eder (<see cref="ReadQueryHook"/>; iki adımın <c>ship</c> kilidi ayrı asıl kayıtlarındır). Bekleyen bağ
    /// sorgusundan önce: sorgu da düz okuma da TT'yi bağlı görür (kalan 0), karar düşer. Sorgu düz okumadan sonra olsaydı düz okuma TT'yi
    /// bağsız (kalan 40), sorgu bağlı görür, bekleyen bağ yok sayılır, karar bayat okumayla uygulanırdı: IG dosyası alıcı ödemeli olur,
    /// müşteri kargo dahil ödemişken kargoyu kapıda bir daha öderdi. Düz okumanın adım satırlarından önce: sorgu TT'yi bekleyen görmüştür,
    /// iki okuma da 0 okur, karar düşer. Öngörülü okumanın adım satırlarından önce: düz okuma TT'yi bağsız (40), öngörülü okuma 0 okur,
    /// Belirsiz: karar ertelenir, sonraki deneme düşürür. Her anda <c>ShipmentDecisionApplied</c> yok; son hâl iki adım <c>Bound</c>,
    /// karar boş, iki dosya <c>Pending</c>.
    /// </summary>
    [Theory]
    [InlineData("bekleyen bağ sorgusundan önce")]
    [InlineData("düz okumanın adım satırlarından önce")]
    [InlineData("öngörülü okumanın adım satırlarından önce")]
    public async Task Karar_surerken_baglanan_kardes_sakli_karari_bayat_okumaya_birakmaz(string an)
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connectionString)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");
        var s = await RunnerSeed.StoredSiblingsAsync(_kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(40m, "ön koşul: TT bağsız");
        var readings = 0;
        Func<string, bool> when = an switch
        {
            "bekleyen bağ sorgusundan önce" => IsPendingQuery,
            "düz okumanın adım satırlarından önce" => sql => IsReaderStepQuery(sql) && ++readings == 1,
            _ => sql => IsReaderStepQuery(sql) && ++readings == 2,
        };
        StepRunOutcome? sibling = null;
        _factory.Queries.Arm(when, async () => sibling = await RunAsync(s.TtStep));

        StepRunOutcome first;
        try
        {
            first = await RunAsync(s.IgStep);
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        sibling.Should().Be(StepRunOutcome.Bound, $"{an}: kanca TT'yi IG'nin kararı sürerken bağlamalı (TT'nin kalanı 0)");
        (await RunnerSeed.EventsAsync(_kit, s.IgStep)).Should().NotContain(
            e => e.Action == BankDecisionActions.ShipmentDecisionApplied, $"{an}: saklı karar bayat okumayla uygulanmadı");
        if (an == "öngörülü okumanın adım satırlarından önce")
        {
            first.Should().Be(StepRunOutcome.Waiting, "düz okuma TT'yi bağsız (40), öngörülü okuma 0: Belirsiz, karar ertelenir");
            (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Bound, "sonraki deneme: TT bağlı, kalan 0, karar düşer");
        }
        else
            first.Should().Be(StepRunOutcome.Bound, $"{an}: okumalar TT'yi bağlı görür (kalan 0), karar düşer");

        await RunnerSeed.SiblingsSettledAsync(_kit, s, decision: null, ShipmentStatus.Pending, $"{an}: kalan 0, iki karar da düşer");
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(0m, "hepsi bağlandı");
    }

    /// <summary>
    /// Kardeşin bağı kararın okumaları sürerken commit edilse de 5 dakikalık iş ve tahsis <c>Shortage</c> sorusunu bayat okumayla
    /// kaldırmaz (kontrolcü kararı 6; E incelemesinin bulgu 1'i, RCSI açık). Ücretsiz istek yönü (Örnek 2'nin sayıları: 4 IG + 2 TT × 100,
    /// bir IG onaydan önce iptal, TT onaydan önce 80, 480 ödendi, TT yeniden 100): IG adımı kendi bağıyla
    /// <c>BoundNeedsDecision(Shortage)</c>, TT kardeşi bağsız <c>Waiting</c> (yayın devredildi, vadesi ileride). Bağsız TT'yle ürünler 500
    /// (ücret yok), bağlı TT'yle 460 + 80. İş: 20 daha ödendi, düz okumada kalan 0, bağlı TT'yle 40. Tahsis: 20'lik "Evet" farkı düz
    /// okumada kalanı kapatır (20 → 0), bağlı TT'yle 40 kalır. TT'nin adımı bekleyen bağ sorgusunun hemen öncesinde ayrı bağlam ve işlemde
    /// koşar ve commit eder: sorgu ve düz okuma TT'yi bağlı görür, soru kalır (hâl, neden ve jeton aynı; kaldırma olayı yok). Sorgu düz
    /// okumadan sonra olsaydı düz okuma TT'yi bağsız okur, sorgu bağlı görür, bekleyen bağ yok sayılır, soru bayat okumayla kalkardı
    /// (müşteri 40 eksik ödemişken; yeniden soran yol yok).
    /// </summary>
    [Theory]
    [InlineData("iş")]
    [InlineData("tahsis")]
    public async Task Karar_surerken_baglanan_kardes_Shortage_sorusunu_bayat_okumayla_kaldirtmaz(string yol)
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connectionString)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");
        var s = await RunnerSeed.SiblingsAsync(_kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 480m, more: yol == "iş" ? 20m : 0m,
            step => step.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1));
        await _kit.WithDbAsync(async db =>
            RunnerSeed.Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
        await RunnerSeed.BindWhileAskingAsync(_kit, s.IgStep);
        await RunnerSeed.ReleaseAsync(_kit, s.Session);
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(yol == "iş" ? 0m : 20m,
            $"ön koşul ({yol}): düz okuma, TT bağsız");
        var asked = await RunnerSeed.LoadStepAsync(_kit, s.IgStep);
        StepRunOutcome? sibling = null;
        _factory.Queries.Arm(IsPendingQuery, async () => sibling = await RunAsync(s.TtStep));

        try
        {
            if (yol == "iş") await RunJobAsync();
            else await LiftOnConfirmAsync(s, 20m);
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        sibling.Should().Be(StepRunOutcome.Bound, $"{yol}: kanca TT'yi karar sürerken bağlamalı");
        var kept = await RunnerSeed.LoadStepAsync(_kit, s.IgStep);
        (kept.State, kept.Reason, kept.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, asked.Version),
            $"{yol}: bağlı TT'yle kalan 40, soru kalır");
        (await RunnerSeed.EventsAsync(_kit, s.IgStep)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentStepChanged,
            $"{yol}: kaldırma olayı yok");
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(yol == "iş" ? 40m : 60m,
            $"{yol}: TT bağlandı, onay fiyatı ürünleri 460'a indirir, ücret doğar");
    }

    /// <summary>
    /// Kardeşin bağı yeniden sorma sürerken commit edilse de <c>Shortage</c> sorusu kaçmaz (kontrolcü kararı 9; son düzeltme turu (b),
    /// RCSI açık): yeniden sorma bekleyen bağları bütün kişi okumalarından ÖNCE, lisans genelinden okur (<see cref="ShortageTracker"/>,
    /// "Okuma sırası"). Ücretsiz istek yönü (Örnek 2'nin sayıları: 4 IG + 2 TT × 100, bir IG onaydan önce iptal, TT onaydan önce 80,
    /// 480 + 20 ödendi, TT yeniden 100; lisansın bugünkü ayarı 1000/80, eşik sorusu doğmaz): IG adımı koşucuyla bağlandı (<c>Bound</c>),
    /// TT kardeşi bağsız <c>Waiting</c> (yayın devredildi, vadesi ileride); 50'lik dekont da kayda tahsis edildi (kalan −50). Dekontun
    /// tahsisi karar servisinden tek başına geri alınır (DI'ın kancalı kapsamı): TT bağsızken kalan 0, bağlıyken 40 (onay fiyatı ürünleri
    /// 460'a indirir, 80 ücret doğar). TT'nin adımı verilen sorgunun hemen öncesinde ayrı bağlam ve işlemde koşar ve commit eder
    /// (<see cref="ReadQueryHook"/>). Bekleyen bağ ön sorgusundan önce: ön sorgu TT'yi bekleyen görmez, düz okuma 40. Düz okumanın adım
    /// satırlarından önce: düz okuma 40. Öngörülü okumanın adım satırlarından önce: düz okuma 0, öngörülü okuma ön sorgunun bekleyen bağıyla
    /// 40; TT'nin jetonu bayat, ilk kayıt düşer, ikinci deneme taze okur (yanıtın <c>Ok</c>'u bunu da sabitler). Düz okumadan sonra, ödeme
    /// kümesi sorgusundan önce: düz okuma 0, ön sorgu TT'yi düz okumadan önce bekleyen gördü, öngörülü okuma 40. Her anda iki adım
    /// <c>BoundNeedsDecision(Shortage)</c>, son nedenleri <c>shortage-reopened</c>, kalan 40, tahsis geri alındı. Bekleyen bağlar düz
    /// okumadan sonra okunsaydı ilk ve son anda düz okuma TT'yi bağsız (0), sorgu bağlı görür, bekleyen bağ yok sayılır, soru kaçardı:
    /// sipariş 40 eksik ödemeyle kargoya çıkardı (yeniden soran yol yok).
    /// </summary>
    [Theory]
    [InlineData("bekleyen bağ ön sorgusundan önce")]
    [InlineData("düz okumanın adım satırlarından önce")]
    [InlineData("öngörülü okumanın adım satırlarından önce")]
    [InlineData("düz okumadan sonra, ödeme kümesinden önce")]
    public async Task Yeniden_sorma_surerken_baglanan_kardes_Shortage_sorusunu_kacirtmaz(string an)
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connectionString)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");
        await RunnerSeed.ShippingAsync(_kit, threshold: 1000m, fee: 80m);
        var s = await RunnerSeed.SiblingsAsync(_kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 480m, more: 20m,
            step => step.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1));
        await RunnerSeed.ReleaseAsync(_kit, s.Session);
        (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: IG adımı bağlandı");
        var receipt = await RunnerSeed.PaymentAsync(_kit, 50m);
        await RunnerSeed.AllocateAsync(_kit, receipt, s.Record, 50m, DateTimeOffset.UtcNow.AddHours(-1));
        var allocation = await _kit.ReadDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.PaymentId == receipt).Select(a => a.Id).SingleAsync());
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(-50m, "ön koşul: TT bağsız, 550 ödendi");
        var readings = 0;
        var readingsAtHook = -1;
        Func<string, bool> when = an switch
        {
            "bekleyen bağ ön sorgusundan önce" => IsPendingQuery,
            "düz okumanın adım satırlarından önce" => sql => IsReaderStepQuery(sql) && ++readings == 1,
            "öngörülü okumanın adım satırlarından önce" => sql => IsReaderStepQuery(sql) && ++readings == 2,
            _ => sql =>
            {
                if (IsReaderStepQuery(sql)) readings++;
                return IsPaymentSetQuery(sql);
            },
        };
        StepRunOutcome? sibling = null;
        _factory.Queries.Arm(when, async () =>
        {
            readingsAtHook = readings;
            sibling = await RunAsync(s.TtStep);
        });

        AllocationReverseReply reply;
        try
        {
            reply = await ReverseAllocationAsync(allocation);
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        sibling.Should().Be(StepRunOutcome.Bound, $"{an}: kanca TT'yi yeniden sorma sürerken bağlamalı");
        if (an == "düz okumadan sonra, ödeme kümesinden önce")
            readingsAtHook.Should().Be(1, "dördüncü an düz okumanın adım satırlarından sonra, öngörülü okumadan önce");
        reply.Kind.Should().Be(AllocationReverseKind.Ok, $"{an}: geri alma commit etti");
        foreach (var stepId in new[] { s.IgStep, s.TtStep })
        {
            var asked = await RunnerSeed.LoadStepAsync(_kit, stepId);
            (asked.State, asked.Reason).Should().Be(
                (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
                $"{an}: bağlı TT'yle kalan 40, iki adım yeniden sorulur");
            (await CausesAsync(stepId)).LastOrDefault().Should().Be(ShortageTracker.ReopenedCause, an);
        }
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(40m,
            $"{an}: TT bağlandı, onay fiyatı ürünleri 460'a indirir, ücret doğar; dekontun tahsisi geri alındı");
        (await _kit.ReadDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.Id == allocation).Select(a => a.ReversedAt).SingleAsync())).Should().NotBeNull(an);
    }

    /// <summary>
    /// Geri alma ya da devir saklı karar sürerken commit edilse de karar bayat okumayla uygulanmaz (S3d kontrolcü kararı 11, RCSI açık):
    /// izleyici devir bekleyen bağı iki kez okur, bekleyen bağ sorgusundan önce (ön görüntü) ve düz okumadan sonra (son görüntü; ön
    /// görüntünün anından sonra kapanan adımların satırları dahil: eki (i)). Örnek 1'in IG-önce vakası
    /// (<see cref="RunnerSeed.StoredSiblingsAsync"/>); TT siparişleri başka bir ödemenin TT adımının bağında (onay fiyatı 100), TT
    /// kardeşinin satırları bağsız (onay fiyatı 80): devirden önce kalan 40, devirden sonra 0, doğru sonuç kararın düşmesidir. Sıra
    /// <see cref="ReadQueryHook"/> ile; geri alma ve koşusu ayrı bağlam ve işlemde (TT'nin <c>ship</c> kilidi IG'ninkinden ayrı), sabit
    /// bekleme yok. (1) Düz okumadan önce geri alma: adım başta canlı; kanca düz okumanın ilk adım satırı deyiminden hemen önce onayı geri
    /// alır (A→B). Düz okuma bayat (geri alınan adımın satırı canlı değil, kardeşinki bağsız: kalan 40), son görüntü geri alınan adımı
    /// görür. (2) Düz okumadan sonra devir: adım başta geri alınmış; kanca son görüntüden hemen önce onu koşturur (B→C) ve koşunun hâl
    /// anını kararın başından önceye çeker (koşucunun hâl anı denemesinin başıdır: deneme ön görüntüden önce başlayıp düz okumadan sonra
    /// commit edebilir). Düz okuma bayat (40); son görüntü kapanan adımı ekine almaz, ön görüntü yakalar. (3) Ön görüntü ile düz okuma
    /// arasında geri alma ve koşusu: kanca düz okumanın ilk adım satırı deyiminden önce ikisini de commit eder; düz okuma devirden
    /// sonrakini okur, son görüntünün kapanmış adım eki devri görür: karar ertelenir. (4) Düz okuma ile son görüntü arasında geri alma ve
    /// koşusu: düz okuma geri almadan öncekini okur (adım canlı, onay fiyatı 100: kalan 40, bayat); ön görüntü adımı canlı, son görüntü
    /// kapanmış görür, yalnız kapanmış adım eki yakalar. Dördünde de kanca koşar, IG'nin ilk koşusu ertelenir (<c>Waiting</c>, karar aynı,
    /// <c>ShipmentDecisionApplied</c> yok); kalan adımlar koşunca son hâl iki adım <c>Bound</c>, karar boş, dosyalar <c>Pending</c>, kalan
    /// 0.
    /// </summary>
    [Theory]
    [InlineData("düz okumadan önce geri alma")]
    [InlineData("düz okumadan sonra devir")]
    [InlineData("ön görüntü ile düz okuma arasında geri alma ve koşusu")]
    [InlineData("düz okuma ile son görüntü arasında geri alma ve koşusu")]
    public async Task Karar_surerken_geri_alma_ya_da_devir_sakli_karari_bayat_okumaya_birakmaz(string an)
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connectionString)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");
        var s = await RunnerSeed.StoredSiblingsAsync(_kit, fee: 80m, igOrders: 3, cancelledIg: 0, paid: 480m, more: 60m);
        var revertedAtStart = an == "düz okumadan sonra devir";
        var (other, _) = await RunnerSeed.OtherPaymentBondAsync(_kit, s.Tt, s.TtOrders, revert: revertedAtStart);
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(40m, "ön koşul: TT kardeşinin satırı bağsız");
        var started = DateTimeOffset.UtcNow;
        var readings = 0;
        var snapshots = 0;
        Func<string, bool> when = an is "düz okumadan önce geri alma" or "ön görüntü ile düz okuma arasında geri alma ve koşusu"
            ? sql => IsReaderStepQuery(sql) && ++readings == 1
            : sql =>
            {
                // Son görüntünün deyimi: ikinci devir sorgusu ya da kapanmış adım ekini taşıyan.
                if (!IsDevolvingStepsQuery(sql)) return false;
                snapshots++;
                return snapshots == 2 || sql.Contains("[StateChangedAt]", StringComparison.Ordinal);
            };
        var fired = false;
        StepRunOutcome? ran = null;
        _factory.Queries.Arm(when, async () =>
        {
            fired = true;
            if (!revertedAtStart) await RevertStepAsync(other);
            if (an == "düz okumadan önce geri alma") return;
            ran = await RunAsync(other);
            if (revertedAtStart) await BackdateStateChangeAsync(other, started - TimeSpan.FromMinutes(1));
        });

        StepRunOutcome first;
        try
        {
            first = await RunAsync(s.IgStep);
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        fired.Should().BeTrue($"{an}: kanca IG'nin kararı sürerken koşmalı");
        if (an != "düz okumadan önce geri alma") ran.Should().Be(StepRunOutcome.Closed, $"{an}: geri alınan adım kanca içinde kapandı");
        first.Should().Be(StepRunOutcome.Waiting, $"{an}: okumanın TT siparişleri devir bekliyor (Belirsiz), karar ertelenir");
        var deferred = await RunnerSeed.LoadStepAsync(_kit, s.IgStep);
        (deferred.State, deferred.Decision).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays), an);
        (await RunnerSeed.EventsAsync(_kit, s.IgStep)).Should().NotContain(
            e => e.Action == BankDecisionActions.ShipmentDecisionApplied, $"{an}: saklı karar bayat okumayla uygulanmadı");

        if (an == "düz okumadan önce geri alma") (await RunAsync(other)).Should().Be(StepRunOutcome.Closed, "geri alınan adım kapanır");
        (await RunAsync(s.TtStep)).Should().Be(StepRunOutcome.Bound, $"{an}: devralınan bağla kalan 0");
        (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Bound, $"{an}: kalan 0, karar düşer");
        await RunnerSeed.SiblingsSettledAsync(_kit, s, decision: null, ShipmentStatus.Pending, $"{an}: kalan 0, iki karar da düşer");
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(0m, "devralınan bağın onay fiyatı sayılır");
    }

    /// <summary>
    /// Yeniden sormanın devir sorguları SQL Server'da çevrilir ve karar verir (S3d kontrolcü kararı 11 eki (iv); E1'in eşi): geri
    /// alınacak adımları taşıyan devir görüntüleri, B okumasının bindirme satırları, B-öngörülü okuma (bekleyen bağla birleşik bindirme),
    /// Karar 14 adaylarının koşucuyla ortak yüklemi, ücret tavanının sayılan_min okuması (adımsız yer tutucu satır) ve en küçük düşüşün
    /// bağlı satır sorgusu (kontrolcü kararı 13). Verisi
    /// <c>ShortageTrackerTests.Yeniden_sormada_ucretsiz_istekte_devir_ucret_dogurabiliyorsa_sorar</c>'ınki: ücretsiz istek (4 IG + 2 TT ×
    /// 100, bir IG iptal, eşik 500), X'in TT adımı TT siparişlerini onay fiyatı 100 ile bağlamış, P'nin TT satırları onay fiyatı 80
    /// (bağsız), tahsisler P 500 + X 20. X'in onayı geri alınınca (izleyiciye doğrudan, karar servisinin sırasıyla) tavanın kalanı 60:
    /// P'nin iki adımı <c>Shortage</c> ile sorulur, X'in adımı <c>Reverting</c>.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormanin_devir_sorgulari_SQL_Serverda_cevrilir_ve_karar_verir()
    {
        var s = await RunnerSeed.SiblingsAsync(_kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 500m, more: 0m);
        var (xStep, _) = await RunnerSeed.OtherPaymentBondAsync(_kit, s.Tt, s.TtOrders, revert: false);
        var x = (await RunnerSeed.LoadStepAsync(_kit, xStep)).PaymentId;
        await RunnerSeed.AllocateAsync(_kit, x, s.Record, 20m, DateTimeOffset.UtcNow.AddHours(-1));
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(-20m, "ön koşul: X canlı, ürünler 500, ücret yok");

        await RunnerSeed.ReaskRevertedAsync(_factory, _kit, x);

        foreach (var stepId in new[] { s.IgStep, s.TtStep })
        {
            var asked = await RunnerSeed.LoadStepAsync(_kit, stepId);
            (asked.State, asked.Reason).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
                "tavanın kalanı 60: devir ürünleri eşiğin altına indirip ücret doğurabilir");
            (await CausesAsync(stepId)).Should().Equal(ShortageTracker.ReopenedCause);
        }
        (await RunnerSeed.LoadStepAsync(_kit, xStep)).State.Should().Be(PaymentShipmentStepState.Reverting);
    }

    /// <summary>
    /// Yeniden sormanın ikinci okumasında birim yoksa büyüme görülmez, geri alma hata vermez (S3d kontrolcü kararı 11 incelemesi; sınıf
    /// özeti, "Kişi ve birimler"; RCSI açık). Düz okuma ile B okuması ayrı deyimlerdir, B okumasının birimleri düz okumanın birim
    /// haritasıyla kurulur: arada kişinin kayıt kümesi değişirse birim B'de olmayabilir. Verisi
    /// <see cref="Yeniden_sormanin_devir_sorgulari_SQL_Serverda_cevrilir_ve_karar_verir"/>'inki; kanca yeniden sormanın ödeme kümesi
    /// sorgusundan hemen önce (düz okumadan sonra, B okumasından önce) kaydı ayrı bağlamda ve kendi işleminde vazgeçilmiş yapar: B
    /// okumasında kapsam yok, birim düz okumanın haritasında kalır. Birim B'de, B-öngörülüde ve tavanda bulunmaz (kalanı bilinmeyen
    /// birim, birimler eksik): P'nin iki adımı sorulmaz (<c>Waiting</c>, jeton aynı, olay yok), X'in adımı <c>Reverting</c>, geri alma
    /// kaydedilir. Birim seçimi okumada birimi olmayan anahtarı atlamasaydı yeniden sorma <see cref="InvalidOperationException"/> ile
    /// düşer, onayın geri alınması hata verirdi.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormanin_ikinci_okumasinda_birim_yoksa_buyume_gorulmez_hata_vermez()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connectionString)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");
        var s = await RunnerSeed.SiblingsAsync(_kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 500m, more: 0m);
        var (xStep, _) = await RunnerSeed.OtherPaymentBondAsync(_kit, s.Tt, s.TtOrders, revert: false);
        var x = (await RunnerSeed.LoadStepAsync(_kit, xStep)).PaymentId;
        await RunnerSeed.AllocateAsync(_kit, x, s.Record, 20m, DateTimeOffset.UtcNow.AddHours(-1));
        (await RunnerSeed.RemainingAsync(_factory, _kit, s.Ig, s.Record)).Should().Be(-20m, "ön koşul: X canlı, ürünler 500, ücret yok");
        var before = new Dictionary<Guid, PaymentShipmentStep>
        {
            [s.IgStep] = await RunnerSeed.LoadStepAsync(_kit, s.IgStep),
            [s.TtStep] = await RunnerSeed.LoadStepAsync(_kit, s.TtStep),
        };
        var fired = false;
        _factory.Queries.Arm(IsPaymentSetQuery, async () =>
        {
            fired = true;
            await using var db = NewDb();
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == s.Record)).State = PaymentRequestState.Abandoned;
            await db.SaveChangesAsync();
        });

        try
        {
            await RunnerSeed.ReaskRevertedAsync(_factory, _kit, x);
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        fired.Should().BeTrue("kanca düz okumadan sonra, B okumasından önce koşmalı");
        foreach (var (stepId, prior) in before)
        {
            var kept = await RunnerSeed.LoadStepAsync(_kit, stepId);
            (kept.State, kept.Reason, kept.Version).Should().Be((prior.State, prior.Reason, prior.Version),
                "birim B okumasında yok: büyüme görülmez, sorulmaz");
            (await CausesAsync(stepId)).Should().BeEmpty();
        }
        (await RunnerSeed.LoadStepAsync(_kit, xStep)).State.Should().Be(PaymentShipmentStepState.Reverting, "geri alma kaydedildi");
    }

    /// <summary>
    /// Yeniden sormanın ücret tavanı aday sorgusundan sonra commit eden devri kaçırmaz (S3d kontrolcü kararı 13; bütün dal
    /// düzeltmesinin doğruluk incelemesi, bulgu 1; RCSI açık). Geri alma <c>ship</c> kilidi almaz: başka bir ödemenin geri alınan
    /// adımının koşusu (Karar 14 devri) tavan sürerken commit edebilir. Devir hedef satıra siparişin bugünkü bağını yazar: satır artık
    /// aday değildir, bağlı satır sorgusuna girer. Bağlı satırlar adaylardan sonra okunsaydı hedefin onay fiyatı siparişin B'deki
    /// sayılanına (m_o) girer, kendi düşüşünü siler, tavan kurulmaz, eksik ödemiş müşteri sorulmazdı (sormama yazımsızdır, jeton
    /// korumaz). Bağlı satırlar adaylardan önce okunur; açık pencere B okuması ile aday sorgusu arasıdır (<see cref="ShortageTracker"/>,
    /// "Bilinen boşluklar" (5)). Veri: eşik 760, ücret 80; A 500, B 300, C 300 (istenen 1100, ücretsiz istek; C iptal). Q'nun geri
    /// alınan (<c>Reverting</c>) adımı B'yi, Pr'nin (300) adımı A ve C'yi bağlamış; P1 (800) kalan ödemesiyle <c>Bound</c>, satırları
    /// bağsız (A 500, C 300); tahsissiz başka bir ödemenin <c>Bound</c> adımının bağsız kart satırı B'nin adayıdır (onay fiyatı 250). Pr
    /// geri alınınca B okumasında kalan 0. Kanca aday sorgusundan sonraki ilk sorgudan hemen önce Q'nun koşusunu taklit eder (ayrı bağlam
    /// ve işlem): B'nin bağı kart satırına geçer, hedef adımın jetonu + 1, Q <c>Closed</c>. Düşüş 50, tavan min(1100, max(800, min(760,
    /// 750) + 80)) = 830, kalan 30: P1'in adımı <c>BoundNeedsDecision(Shortage)</c>, <c>shortage-reopened</c>; gerçek son hâl de kalan 30
    /// (B 250, ürünler 750, ücret 80).
    /// </summary>
    [Fact]
    public async Task Yeniden_sormanin_tavani_aday_sorgusundan_sonra_commit_eden_devri_kacirmaz()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connectionString)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");
        await RunnerSeed.ShippingAsync(_kit, threshold: 760m, fee: 80m);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = RunnerSeed.NewCustomer();
        await _kit.SeedProjectionAsync(Guid.ParseExact(customer, "N"));
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(_kit, session, customer, price));
        var (a, b, c) = (orders[0], orders[1], orders[2]);
        var record = await RunnerSeed.RequestAsync(_kit, customer, session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await _kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = 760m);
        var (qStep, _) = await RunnerSeed.OtherPaymentBondAsync(_kit, customer, [b], revert: true);
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        var pr = await RunnerSeed.PaymentAsync(_kit, 300m);
        await RunnerSeed.AllocateAsync(_kit, pr, record, 300m, at);
        var prStep = await RunnerSeed.BoundStepAsync(_kit, pr, customer, record, [a, c], at);
        var p1 = await RunnerSeed.PaymentAsync(_kit, 800m);
        await RunnerSeed.AllocateAsync(_kit, p1, record, 800m, at);
        var p1Step = await RunnerSeed.StepAsync(_kit, p1, customer, [new(a.Id, 500m, record), new(c.Id, 300m, record)],
            s => s.State = PaymentShipmentStepState.Bound);
        var targetStep = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 250m), customer, [new(b.Id, 250m)],
            s => s.State = PaymentShipmentStepState.Bound);
        await RunnerSeed.CancelAsync(_kit, c.Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await RunnerSeed.RemainingAsync(_factory, _kit, customer, record)).Should().Be(-300m,
            "ön koşul: Pr canlı, ürünler 800, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(_kit, p1Step);
        var targetsRead = false;
        var fired = false;
        _factory.Queries.Arm(sql =>
        {
            if (targetsRead) return true;
            targetsRead = IsBondTargetQuery(sql);
            return false;
        }, async () =>
        {
            fired = true;
            await using var db = NewDb();
            var bond = await db.Orders.Where(o => o.Id == b.Id).Select(o => new { o.ShipmentId, o.ShipmentSetAt }).SingleAsync();
            var target = await db.PaymentShipmentStepOrders.Include(o => o.Step)
                .SingleAsync(o => o.StepId == targetStep && o.OrderId == b.Id);
            target.BoundShipmentId = bond.ShipmentId;
            target.BoundSetAt = bond.ShipmentSetAt;
            target.Step.Version++;
            var reverting = await db.PaymentShipmentSteps.SingleAsync(s => s.Id == qStep);
            reverting.State = PaymentShipmentStepState.Closed;
            reverting.StateChangedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });

        try
        {
            await RunnerSeed.ReaskRevertedAsync(_factory, _kit, pr);
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        fired.Should().BeTrue("kanca aday sorgusundan sonraki ilk sorgudan hemen önce koşmalı");
        var asked = await RunnerSeed.LoadStepAsync(_kit, p1Step);
        (asked.State, asked.Reason, asked.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                before.Version + 1),
            "devir B'yi 250'ye indirir: ürünler 750, ücret 80, etkin 830, kalan 30; sorulur");
        (await CausesAsync(p1Step)).Should().Equal(ShortageTracker.ReopenedCause);
        (await RunnerSeed.LoadStepAsync(_kit, prStep)).State.Should().Be(PaymentShipmentStepState.Reverting, "geri alma kaydedildi");
        (await RunnerSeed.RemainingAsync(_factory, _kit, customer, record)).Should().Be(30m,
            "gerçek hâl: devrin onay fiyatı sayılır, Pr'nin tahsisi geri alındı; eksik ödemiş müşteri");
    }

    /// <summary>
    /// Kontrolcü eki (E1; Görev 9'un endişesi): <see cref="ShortageTracker"/>'ın derin sorguları SQL Server'da çevrilir ve gerçek veride
    /// karar verir; dört giriş en az birer kez, her birinin hâl iddiasıyla. Kişi A: 3×100 + 80 (380) isteğe 300'lük "Evet"
    /// <c>NeedsDecision(Shortage)</c> doğurur. (1) Tahsiste kalkma (<see cref="ShortageTracker.LiftOnAllocationAsync"/>): kalan 80'i kapatan
    /// ikinci "Evet" soruyu kaldırır; ödemenin bekleyen bağı (adımın kendi bağsız satırları, seçimsiz soru) süzgecin girdileriyle (sipariş,
    /// yayın, asıl kayıt) okunur, öngörülü okuma da kapanır: adım <c>Waiting</c>, olay <c>shortage-settled</c>. Koşucu kümeyi bağlar.
    /// (2) Geri almada yeniden sorma (<see cref="ShortageTracker.ReaskOnReversalAsync"/>): ikinci "Evet" geri alınınca birimin kalanı 80'e
    /// büyür, bağlı adım <c>BoundNeedsDecision(Shortage)</c> (navigasyonlu <c>Contains</c>: ödemelerin adım satırları, kayıt kapsamı;
    /// adımın dosyası). (3) <c>decide</c>'ın ve koşucunun okuması (<see cref="ShortageTracker.LiftIfSettledAsync"/>): bir sipariş iptal
    /// edilince kalan −20, soru kalkar; bağlı adım (d)'nin kuralıyla <c>Bound</c> (adımın dosyası <c>StepFile</c>/<c>StepFilesAsync</c>, havuz).
    /// (4) 5 dakikalık iş (<see cref="PaymentShipmentStepJob"/> → <see cref="ShortageTracker.LiftSettledAsync"/>): kişi B'nin 2×100 + 80
    /// isteğine 200'lük "Evet" sorusu, bir siparişin iptaliyle kapanan kalan; işin taraması sayfa dolunca anahtar kümesi (keyset)
    /// sorgusunu da koşar (aynı ödemenin 200 dolgu sorusu, kalanı bilinmeyen: kalkmaz). B'nin sorusu kalkar (<c>shortage-settled</c>),
    /// aynı koşunun vadeli taraması bağlar, onaydan sonraki iptalin sorusu doğar (Karar 21 b); A'nın geri alınan adımı kapanır.
    /// </summary>
    [Fact]
    public async Task Shortage_izleyicisinin_sorgulari_SQL_Serverda_cevrilir_ve_karar_verir()
    {
        var a = RunnerSeed.NewCustomer();
        await EnableBankAsync(a);
        await RunnerSeed.ShippingAsync(_kit, threshold: 1000m, fee: 80m);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var aOrders = new List<Order>();
        for (var i = 0; i < 3; i++) aOrders.Add(await RunnerSeed.OrderAsync(_kit, session, a, 100m));
        var aRecord = await RunnerSeed.RequestAsync(_kit, a, session, aOrders, fee: 80m, now.AddHours(-5));
        (await ConfirmAsync(await AwaitingAsync(300m, a), a, aRecord)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        var asked = await StepOfTxAsync(a, payment: 300m);
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage), "ön koşul: 300 < 380");

        // (1) Tahsiste kalkma: kalan 80'i kapatan ikinci "Evet".
        var closingTx = await AwaitingAsync(80m, a);
        (await ConfirmAsync(closingTx, a, aRecord, version: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var lifted = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
        (lifted.State, lifted.Reason, lifted.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, asked.Version + 1), "(1) tahsis soruyu kaldırdı");
        (await CausesAsync(asked.Id)).Should().Equal(ShortageTracker.SettledCause);
        (await RunAsync(asked.Id)).Should().Be(StepRunOutcome.Bound, "kalkan adım bağlanır");
        var file = (await _kit.OrderAsync(aOrders[0].Id)).ShipmentId;
        file.Should().NotBeNull();

        // (2) Geri almada yeniden sorma: ikinci "Evet" geri alınır, birimin kalanı 80'e büyür.
        (await RevertAsync(closingTx)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var reasked = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
        (reasked.State, reasked.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
            "(2) bağlı adım yeniden soruldu");
        (await CausesAsync(asked.Id)).Should().Equal(ShortageTracker.SettledCause, ShortageTracker.ReopenedCause);
        (await RunnerSeed.RemainingAsync(_factory, _kit, a, aRecord)).Should().Be(80m);

        // (3) Kalanın yeniden okunması: bir sipariş iptal edilince kalan −20, soru kalkar.
        await RunnerSeed.CancelAsync(_kit, aOrders[2].Id, DateTimeOffset.UtcNow, stamped: true);
        ShortageLiftResult read;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var tracked = await db.PaymentShipmentSteps.SingleAsync(s => s.Id == asked.Id);
            read = await scope.ServiceProvider.GetRequiredService<ShortageTracker>().LiftIfSettledAsync(tracked, DateTimeOffset.UtcNow,
                CancellationToken.None);
            await db.SaveChangesAsync();
        }
        read.Outcome.Should().Be(ShortageLift.Lifted, "(3) kalan −20");
        var settled = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
        (settled.State, settled.Reason, settled.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, reasked.Version + 1),
            "(3) bağlı adım (d)'nin kuralıyla: dosya açık, havuz eşiğin altında");
        (await CausesAsync(asked.Id)).Should().Equal(
            ShortageTracker.SettledCause, ShortageTracker.ReopenedCause, ShortageTracker.SettledCause);

        // (4) 5 dakikalık iş: B'nin sorusu bir siparişin iptaliyle kapanır; dolgu soruları taramayı ikinci sayfaya taşır.
        var b = RunnerSeed.NewCustomer();
        await _kit.SeedProjectionAsync(Guid.ParseExact(b, "N"));
        var bOrders = new List<Order>
        {
            await RunnerSeed.OrderAsync(_kit, session, b, 100m), await RunnerSeed.OrderAsync(_kit, session, b, 100m),
        };
        var bRecord = await RunnerSeed.RequestAsync(_kit, b, session, bOrders, fee: 80m, now.AddHours(-4));
        (await ConfirmAsync(await AwaitingAsync(200m, b), b, bRecord)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var bAsked = await StepOfTxAsync(b, payment: 200m);
        bAsked.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 200 < 280");
        await RunnerSeed.CancelAsync(_kit, bOrders[1].Id, DateTimeOffset.UtcNow, stamped: true);
        await SeedShortageFillersAsync(PaymentShipmentStepJob.BatchSize);
        var revertedStep = await _kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.LicenseId == _kit.LicenseId && s.State == PaymentShipmentStepState.Reverting).Select(s => s.Id).SingleAsync());

        await RunJobAsync();

        (await CausesAsync(bAsked.Id)).Should().Equal([ShortageTracker.SettledCause], "(4) iş soruyu kaldırdı");
        var bStep = await RunnerSeed.LoadStepAsync(_kit, bAsked.Id);
        (bStep.State, bStep.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            "(4) aynı koşunun vadeli taraması bağladı; onaydan sonra iptal edilen ödenmiş ürün soruyu doğurur (kalan −20)");
        (await _kit.OrderAsync(bOrders[0].Id)).ShipmentId.Should().NotBeNull();
        (await RunnerSeed.LoadStepAsync(_kit, revertedStep)).State.Should().Be(PaymentShipmentStepState.Closed,
            "geri alınan ikinci ödemenin adımı da kapandı");
        (await _kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking()
                .CountAsync(s => s.LicenseId == _kit.LicenseId && s.Reason == PaymentShipmentStepReason.Shortage)))
            .Should().Be(PaymentShipmentStepJob.BatchSize, "dolgu soruları kalanı bilinmediği için kalkmaz");
    }

    private async Task<StepRunOutcome> RunAsync(Guid stepId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    /// <summary>Müşterinin verilen tutarlı (banka) ödemesinin tek adımı, satırlarıyla.</summary>
    private Task<PaymentShipmentStep> StepOfTxAsync(string customer, decimal payment) =>
        _kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .SingleAsync(s => s.LicenseId == _kit.LicenseId && s.CustomerKey == customer && s.Payment.Amount == payment
                              && s.Payment.BankTransactionId != null));

    /// <summary>Adımın <c>ShipmentStepChanged</c> olaylarının nedeni (<c>cause</c>), yazılış sırasıyla.</summary>
    private async Task<List<string>> CausesAsync(Guid stepId) =>
        (await RunnerSeed.EventsAsync(_kit, stepId))
        .Where(e => e.Action == BankDecisionActions.ShipmentStepChanged)
        .Select(e =>
        {
            using var document = System.Text.Json.JsonDocument.Parse(e.DetailsJson!);
            return document.RootElement.GetProperty("cause").GetString()!;
        })
        .ToList();

    /// <summary>
    /// İşin <c>Shortage</c> taramasını ikinci sayfaya taşıyan dolgu soruları (kaydeder): tek ödemenin <paramref name="count"/> bağsız
    /// <c>NeedsDecision(Shortage)</c> adımı, her biri ayrı (projeksiyonsuz, kayıtsız) müşteri satırında, satırsız: birimleri yok, kalan
    /// bilinmiyor, kalkmaz. Hâl anları eskidir: ilk sayfa onlarla dolar.
    /// </summary>
    private async Task SeedShortageFillersAsync(int count)
    {
        var payment = await RunnerSeed.PaymentAsync(_kit, 1m);
        var at = DateTimeOffset.UtcNow.AddDays(-2);
        await _kit.WithDbAsync(db =>
        {
            for (var i = 0; i < count; i++)
                db.PaymentShipmentSteps.Add(new PaymentShipmentStep
                {
                    Id = Guid.NewGuid(), PaymentId = payment, LicenseId = _kit.LicenseId, CustomerKey = RunnerSeed.NewCustomer(),
                    State = PaymentShipmentStepState.NeedsDecision, Reason = PaymentShipmentStepReason.Shortage, CreatedAt = at,
                    StateChangedAt = at.AddSeconds(i),
                });
            return Task.CompletedTask;
        });
    }

    /// <summary>5 dakikalık işin vadeli taraması, fabrikanın yeni bir kapsamında (Hangfire'ın yaptığı gibi).</summary>
    private async Task RunJobAsync()
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepJob>().RunAsync(CancellationToken.None);
    }

    /// <summary>"Evet"in tahsiste kaldırması, izleyiciden doğrudan (karar servisinin çağırdığı gibi; <see cref="ShortageTrackerTests"/>'in
    /// bayat okuma testindeki kalıp): ödeyen kişinin ödeme öncesi okuması, kaydın birimine <paramref name="amount"/>'lık tahsis satırı,
    /// başka bir ödemenin adına; izleyicinin yazımı kaydedilir (tahsis yazılmaz).</summary>
    private async Task LiftOnConfirmAsync(RunnerSeed.Siblings s, decimal amount)
    {
        using var scope = _factory.Services.CreateScope();
        var now = DateTimeOffset.UtcNow;
        var person = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
            _kit.LicenseId, Guid.ParseExact(s.Ig, "N"), amount, now, CancellationToken.None);
        var lines = PaymentExpectationMath.AllocateConfirm(PaymentAllocationWriter.ConfirmUnits(person, [s.Record]), amount);
        lines.Should().Equal(new[] { new AllocationLine(s.Record, amount) }, "ön koşul: tahsis kaydın birimine");
        await scope.ServiceProvider.GetRequiredService<ShortageTracker>().LiftOnAllocationAsync(
            _kit.LicenseId, person, lines, Guid.NewGuid(), now, CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().SaveChangesAsync();
    }

    /// <summary>İzleyicinin bekleyen bağ sorgusu (<see cref="ShortageTracker"/>): adım satırları, adımın müşteri satırıyla
    /// (<c>CustomerKey</c> yalnız adımda, <c>Excluded</c> yalnız satırda).</summary>
    private static bool IsPendingQuery(string sql) =>
        sql.Contains("FROM [PaymentShipmentStepOrders]", StringComparison.Ordinal)
        && sql.Contains("[CustomerKey]", StringComparison.Ordinal)
        && sql.Contains("[Excluded]", StringComparison.Ordinal);

    /// <summary>Okuyucunun adım satırı sorgusu (<see cref="PaymentExpectationReader"/>): onay fiyatlı, <c>Excluded</c>'sız.</summary>
    private static bool IsReaderStepQuery(string sql) =>
        sql.Contains("FROM [PaymentShipmentStepOrders]", StringComparison.Ordinal)
        && sql.Contains("[PriceAtApproval]", StringComparison.Ordinal)
        && !sql.Contains("[Excluded]", StringComparison.Ordinal);

    /// <summary>Yeniden sormanın ödeme kümesi sorgusu (<see cref="ShortageTracker.ReaskOnReversalAsync"/>): birimlerin kayıtlarını
    /// taşıyan adım satırlarının ödemeleri, tekil (<c>DISTINCT</c>: ödemelerin kayıtlarının sorgusu da kayıtlı satırları okur, tekilliği
    /// bellekte kurar).</summary>
    private static bool IsPaymentSetQuery(string sql) =>
        sql.Contains("FROM [PaymentShipmentStepOrders]", StringComparison.Ordinal)
        && sql.Contains("DISTINCT", StringComparison.Ordinal)
        && sql.Contains("[RecordId] IS NOT NULL", StringComparison.Ordinal);

    /// <summary>İzleyicinin devir anlık görüntüsünün adım sorgusu (<c>ShippingStepBinding.RevertingBondsAsync</c>; S3d kontrolcü kararı
    /// 11): adımlar, geri alınan hâl, müşteri satırı yok (koşucunun ön geçişi <c>CustomerKey</c>'i de okur). Son görüntünün sorgusu ayrıca
    /// kapanmış adım ekini (<c>[StateChangedAt]</c>) taşır.</summary>
    private static bool IsDevolvingStepsQuery(string sql) =>
        sql.Contains("FROM [PaymentShipmentSteps]", StringComparison.Ordinal)
        && sql.Contains("N'Reverting'", StringComparison.Ordinal)
        && !sql.Contains("[CustomerKey]", StringComparison.Ordinal);

    /// <summary>Karar 14'ün aday satırı sorgusu (<c>ShippingStepBinding.BondTargetRows</c>; yeniden sormanın ücret tavanında da): canlı
    /// adımların (<c>Reverting</c>/<c>Closed</c> değil) <c>Excluded</c> olmayan satırları, onay fiyatı ve bağ alanlarıyla; müşteri
    /// satırı ve kayıt yok (bekleyen bağ sorgusu <c>CustomerKey</c>'i, okuyucunun ve B bindirmesinin satır sorguları
    /// <c>RecordId</c>'yi okur; devrin satır sorgusu adımın hâline bakmaz).</summary>
    private static bool IsBondTargetQuery(string sql) =>
        sql.Contains("FROM [PaymentShipmentStepOrders]", StringComparison.Ordinal)
        && sql.Contains("[Excluded]", StringComparison.Ordinal)
        && sql.Contains("N'Reverting'", StringComparison.Ordinal)
        && sql.Contains("[PriceAtApproval]", StringComparison.Ordinal)
        && !sql.Contains("[CustomerKey]", StringComparison.Ordinal)
        && !sql.Contains("[RecordId]", StringComparison.Ordinal);

    /// <summary>Adımın onayı geri alınır, fabrikanın kancalarından bağımsız bağlamda ve kendi kaydıyla (üretimin
    /// <see cref="PaymentShipmentSteps.Revert"/>'i: <c>Reverting</c>, jeton + 1).</summary>
    private async Task RevertStepAsync(Guid stepId)
    {
        await using var db = NewDb();
        PaymentShipmentSteps.Revert([await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId)], DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    /// <summary>Adımın hâl anı verilen ana çekilir, fabrikanın kancalarından bağımsız bağlamda (jeton değişmez): koşunun denemesi o
    /// anda başlamış sayılır.</summary>
    private async Task BackdateStateChangeAsync(Guid stepId, DateTimeOffset at)
    {
        await using var db = NewDb();
        (await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId)).StateChangedAt = at;
        await db.SaveChangesAsync();
    }

    /// <summary>Fabrikanın kancalarından bağımsız bağlam (karar servisinin ayrı bağlamı ve işlemi).</summary>
    private LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connectionString).Options);

    /// <summary>Kitin lisansını banka kararına açar (bayrak, <c>Since</c> üç gün önce, eşleştirmeye açık Obifin bağlantısı) ve müşteriyi
    /// lisansın projeksiyonuna yazar: "Evet" ve geri alma karar servisinin gerçek yolundan geçer. Kimlik alanları üretilir.</summary>
    private async Task EnableBankAsync(string customer)
    {
        await _kit.WithDbAsync(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            var license = await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId);
            license.BankQuestionsEnabled = true;
            license.BankQuestionsSince = now.AddDays(-3);
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, BaseUrl = "https://example.invalid",
                UserCode = $"u-{Guid.NewGuid():N}@x", Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
        });
        await _kit.SeedProjectionAsync(Guid.ParseExact(customer, "N"));
    }

    /// <summary>Soru (kaydeder): gelen havale (iki saat önce, dışlanmamış kod, TL) ve satırı, öneri müşteri, <c>Awaiting</c>,
    /// revizyon 1.</summary>
    private async Task<Guid> AwaitingAsync(decimal amount, string customer)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = at,
        };
        await _kit.WithDbAsync(db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
                ProposedWpfCustomerId = Guid.ParseExact(customer, "N"), Layer = PaymentMatchLayer.NameAmount,
                Confidence = PaymentMatcher.NameConfidence, Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1, CreatedAt = at, UpdatedAt = at,
            });
            return Task.CompletedTask;
        });
        return tx.Id;
    }

    /// <summary>Karar servisinin "Evet"i, ayrı bağlamda (sahip, panel): kayıt verilen sürümüyle (varsayılan 1) seçilir.</summary>
    private async Task<BankDecisionReply> ConfirmAsync(Guid txId, string customer, Guid record, int version = 1)
    {
        await using var db = NewDb();
        return await BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(_kit.LicenseId, txId,
            new BankConfirmInput(Guid.ParseExact(customer, "N"), Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null,
                ReceiptStatus: null, Requests: [new RecordToken(record, version)]),
            OwnerAtPanel, _kit.CustomerId, DataDestruction.AdminActor, CancellationToken.None);
    }

    /// <summary>Karar servisinin tek tahsis geri alması, DI'ın yeni kapsamında (fabrikanın kancalarıyla: <c>ShippingStepRaceTests</c>'in
    /// deseni; kiracı kitin müşterisi, sahip, panel), kendi işleminde.</summary>
    private async Task<AllocationReverseReply> ReverseAllocationAsync(Guid allocationId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ReverseAllocationAsync(_kit.CustomerId,
            allocationId, Guid.NewGuid(), OwnerAtPanel, CancellationToken.None);
    }

    /// <summary>Karar servisinin geri alması, ayrı bağlamda ve kendi işleminde (sahip, panel, gerekçe yanlış müşteri; "Evet"ten
    /// sonra revizyon 2): ödemenin açık adımları <see cref="PaymentShipmentSteps.Revert"/> ile <c>Reverting</c>, commit.</summary>
    private async Task<BankRevertReply> RevertAsync(Guid txId)
    {
        await using var db = NewDb();
        return await BankServiceGraph.Build(db, _bank).Decisions.RevertAsync(_kit.LicenseId, txId, BankRevertReason.WrongCustomer,
            revision: 2, Guid.NewGuid(), OwnerAtPanel, DataDestruction.AdminActor, CancellationToken.None);
    }

    /// <summary>Gerçek SQL Server fabrikası + satış senkronunun alt sürümü (kitin User-Agent'ı geçer) + kayıt ve okuma
    /// kancaları.</summary>
    private sealed class RunnerFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public PredicateSaveHook Hook { get; } = new();

        public ReadQueryHook Queries { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook, Queries);
    }

    /// <summary>Yalnız <see cref="When"/>'i tutan kaydetmenin hemen öncesinde bir kez koşar; kanca gövdesi sürerken öbür kayıtlar
    /// (koşucununki dahil) onu tetiklemez.</summary>
    private sealed class PredicateSaveHook : SaveChangesInterceptor
    {
        private int _running;

        public Func<DbContext, bool>? When { get; set; }

        public Func<Task>? Before { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Before is not { } hook || When is not { } when || Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                return result;
            try
            {
                if (when(eventData.Context!))
                {
                    Before = null;
                    await hook();
                }
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
            return result;
        }
    }
}
