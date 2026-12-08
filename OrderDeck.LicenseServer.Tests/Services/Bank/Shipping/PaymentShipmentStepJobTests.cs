using System.Text.Json;
using FluentAssertions;
using Hangfire;
using Hangfire.MemoryStorage;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Observability;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının 5 dakikalık işi, commit sonrası tetiği ve günlük uyarısı (banka havalesi spec'i 2026-10-10 §4.6.1-4/5, §4.6.2,
/// §4.6.3, §14 "Gözlem", §2.7; S3d planı Görev 7, Karar 7, 8, 9, 25, 26), InMemory: iş DI'ın yeni bir kapsamından çözülüp doğrudan
/// çağrılır (<c>Testing</c>'de Hangfire sunucusu yok). İş vadesi gelen adımları bütün lisanslarda tarar: boş tablo, uyarının sayımı ve
/// hata yalıtımı kendi fabrikalarında koşar; öbür testler adımlarını işin işleyeceği ya da hiç dokunmayacağı hâlde bırakır. Saatin
/// ilerlemesi adımın vadesi geri çekilerek kurulur (iş ve koşucu sunucu saatini okur). Adım, ödeme ve dosya
/// <see cref="RunnerSeed"/>'le, lisans, yayın ve sipariş <see cref="SalesCommandTestKit"/>'le; "Evet"in commit sonrası kuyruğu
/// <see cref="BankConfirmTests"/>'te. Tohumlar üretilir (kimlik, adres).
/// </summary>
public sealed class PaymentShipmentStepJobTests : IClassFixture<ShippingJobApiFactory>
{
    /// <summary>İşin aralığı (<see cref="PaymentShipmentStepJob.Cron"/>: 5 dakikada bir).</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);

    private readonly ShippingJobApiFactory _factory;

    public PaymentShipmentStepJobTests(ShippingJobApiFactory factory) => _factory = factory;

    /// <summary>
    /// Merge'le canlı olan (Review Focus 5, Görev 7'nin Prod satırı): prod'da adım yok. Boş tabloda 5 dakikalık iş ve günlük uyarı hiçbir
    /// şey yazmaz, e-posta göndermez; işin günlüğüne satır düşmez (5 dakikada bir boş tarama sessizdir).
    /// </summary>
    [Fact]
    public async Task Is_bos_tabloda_yazmaz_uyari_gondermez()
    {
        using var factory = new ShippingJobApiFactory();

        await RunJobAsync(factory);
        await AlertJobAsync(factory);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.PaymentShipmentSteps.CountAsync()).Should().Be(0);
        (await db.BankDecisionEvents.CountAsync()).Should().Be(0, "boş tabloda olay yazılmaz");
        factory.Email.Sent.Should().BeEmpty("bir günü geçen adım yok: uyarı e-postası gitmez");
        factory.Log.Entries.Where(e => e.Category == typeof(PaymentShipmentStepJob).FullName)
            .Should().BeEmpty("boş tarama günlüğe yazmaz");
    }

    /// <summary>
    /// Tetik düştüyse (süreç commit'ten sonra kuyruğa almadan çöktü) vadesi gelen nedensiz <c>Waiting</c> adımı 5 dakikalık iş bağlar
    /// (§4.6.1-4, Karar 7): adım <c>Bound</c>, sipariş dosyaya bağlı. Vadesi gelmemiş <c>Waiting</c> adım ve koşucunun almadığı karar
    /// bekleyen adım bu koşuda işlenmez (jeton aynı, sipariş bağsız).
    /// </summary>
    [Fact]
    public async Task Cokmeden_sonra_vadesi_gelen_Waiting_adimi_is_baglar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = RunnerSeed.NewCustomer();
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var due = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)]);
        var laterCustomer = RunnerSeed.NewCustomer();
        var laterOrder = await RunnerSeed.OrderAsync(kit, session, laterCustomer, 100m);
        var later = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), laterCustomer,
            [new(laterOrder.Id, 100m)], s => s.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(10));
        var askingCustomer = RunnerSeed.NewCustomer();
        var askingOrder = await RunnerSeed.OrderAsync(kit, session, askingCustomer, 100m);
        var asking = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), askingCustomer,
            [new(askingOrder.Id, 100m)], s =>
            {
                s.State = PaymentShipmentStepState.NeedsDecision;
                s.Reason = PaymentShipmentStepReason.OrdersChanged;
                s.NextAttemptAt = null;
            });
        (await RunnerSeed.LoadStepAsync(kit, due)).NextAttemptAt.Should().BeBefore(DateTimeOffset.UtcNow,
            "ön koşul: tetik düştü, vade geçti");

        await RunJobAsync(_factory);

        var bound = await RunnerSeed.LoadStepAsync(kit, due);
        (bound.State, bound.Reason, bound.NextAttemptAt).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (DateTimeOffset?)null));
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().NotBeNull().And.Be(bound.ProposedShipmentId, "iş bağladı");
        foreach (var (stepId, orderId, why) in new[]
                 {
                     (later, laterOrder.Id, "vadesi gelmemiş"),
                     (asking, askingOrder.Id, "karar bekleyen adımı koşucu almaz"),
                 })
        {
            var untouched = await RunnerSeed.LoadStepAsync(kit, stepId);
            (untouched.Version, untouched.Attempts).Should().Be((0, 0), why);
            (await kit.OrderAsync(orderId)).ShipmentId.Should().BeNull(why);
        }
    }

    /// <summary>
    /// Yayın devri tetik değildir; devri 5 dakikalık iş yakalar (§4.6.1-5, Karar 8): <c>SessionLive</c> adımın sıradaki denemesi
    /// koşunun anından 4 dk sonra, yani işin bir sonraki tıkında (5 dk) vadeli; aynı tıkta yeniden işlenmez. Her tıkta işlenir (jeton
    /// artar, vade yeniden +4 dk); devirden sonraki ilk tık siparişi bağlar, adım <c>Bound</c>.
    /// </summary>
    [Fact]
    public async Task SessionLive_adim_her_tikta_islenir_devirden_sonra_baglanir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var order = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)]);

        var tick = DateTimeOffset.UtcNow;
        await RunJobAsync(_factory);
        var after = DateTimeOffset.UtcNow;

        var waiting = await RunnerSeed.LoadStepAsync(kit, stepId);
        (waiting.State, waiting.Reason, waiting.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)PaymentShipmentStepReason.SessionLive, 1));
        waiting.NextAttemptAt.Should().BeOnOrAfter(tick + PaymentShipmentStepRunner.LiveDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.LiveDelay)
            .And.BeBefore(tick + Tick, "sıradaki tıkta vadeli: +5 dk her seferinde bir tık kaçırırdı (Karar 8)");

        await RunJobAsync(_factory);
        (await RunnerSeed.LoadStepAsync(kit, stepId)).Version.Should().Be(1, "aynı tıkta vadesi gelmedi, işlenmez");

        await NextTickAsync(kit, stepId);
        await RunJobAsync(_factory);

        var again = await RunnerSeed.LoadStepAsync(kit, stepId);
        (again.State, again.Reason, again.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)PaymentShipmentStepReason.SessionLive, 2),
            "her tıkta işlenir");
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("yayın devredilmedi");

        await RunnerSeed.ReleaseAsync(kit, live);
        await NextTickAsync(kit, stepId);
        await RunJobAsync(_factory);

        var bound = await RunnerSeed.LoadStepAsync(kit, stepId);
        (bound.State, bound.Reason, bound.NextAttemptAt).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (DateTimeOffset?)null));
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().NotBeNull().And.Be(bound.ProposedShipmentId,
            "devirden sonraki ilk tık bağlar");
    }

    /// <summary>
    /// Deneme sınırı aşılan adım bırakılmaz, saatte bir denenir (Karar 9; §4.6.1-5): <c>RetryExhausted</c> (bekleyen sayılır) adımın
    /// sıradaki denemesi bir saat sonra. Vadesi gelmeden iş ona dokunmaz; gelince vadeli tarama onu da alır (neden süzülmez), koşucu
    /// yeniden dener, başarıda adım <c>Bound</c>, deneme 0, neden yeni hâlden.
    /// </summary>
    [Fact]
    public async Task RetryExhausted_adim_saatte_bir_denenir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var exhaustedAt = DateTimeOffset.UtcNow.AddMinutes(-20);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)], s =>
        {
            s.Reason = PaymentShipmentStepReason.RetryExhausted;
            s.Attempts = PaymentShipmentStepRunner.ExhaustAfter;
            s.NextAttemptAt = exhaustedAt + PaymentShipmentStepRunner.ExhaustedDelay;
        });
        PaymentShipmentStepRules.IsPending(await RunnerSeed.LoadStepAsync(kit, stepId)).Should().BeTrue("ön koşul: bekleyen");

        await RunJobAsync(_factory);

        var waiting = await RunnerSeed.LoadStepAsync(kit, stepId);
        (waiting.Version, waiting.Reason, waiting.Attempts).Should().Be(
            (0, (PaymentShipmentStepReason?)PaymentShipmentStepReason.RetryExhausted, PaymentShipmentStepRunner.ExhaustAfter),
            "saati dolmadan denenmez");
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull();

        await kit.WithDbAsync(async db =>
            (await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId)).NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1));
        await RunJobAsync(_factory);

        var bound = await RunnerSeed.LoadStepAsync(kit, stepId);
        (bound.State, bound.Reason, bound.Attempts).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, 0), "saat doldu: yeniden denendi, bağlandı");
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().NotBeNull().And.Be(bound.ProposedShipmentId);
    }

    /// <summary>
    /// <c>Threshold</c> ya da <c>Shortage</c> bekleyen bağlı adımın dosyası artık <c>Pending</c> ya da <c>Held</c> değilse ("Elle gir"
    /// ya da başka adımın kararı kapatmış) 5 dakikalık iş adımı <c>Bound</c> yapar (§4.6.2): neden boşalır, hâl anı koşunun anı, jeton
    /// + 1, olay <c>ShipmentStepChanged</c> (koşucunun aktörü, yalnız kod). Adımın dosyası kurduğu bağın dosyasıdır; satırları bağsız
    /// (kalan ödemesiyle bağlı) adımda kümenin bağlı olduğu dosya. <c>OrdersChanged</c> operatör görmeden kapanmaz; dosyası açık
    /// (<c>Held</c>) adım ve bağlı olmayan (<c>NeedsDecision</c>) <c>Shortage</c> sorusu da kalır.
    /// </summary>
    [Fact]
    public async Task Esik_ya_da_Shortage_bekleyen_bagli_adimin_dosyasi_kapandiysa_Bound_OrdersChanged_kalir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var threshold = await AskingBoundStepAsync(kit, session, PaymentShipmentStepReason.Threshold, ShipmentStatus.Shipped);
        var shortage = await AskingBoundStepAsync(kit, session, PaymentShipmentStepReason.Shortage, ShipmentStatus.RecipientPays);
        var ordersChanged = await AskingBoundStepAsync(kit, session, PaymentShipmentStepReason.OrdersChanged, ShipmentStatus.Shipped);
        var stillOpen = await AskingBoundStepAsync(kit, session, PaymentShipmentStepReason.Threshold, ShipmentStatus.Held);

        // Kalan ödemesiyle bağlı adım: sipariş başka adımın bağıyla kapanmış dosyada, kendi satırı bağsız.
        var settledCustomer = RunnerSeed.NewCustomer();
        var settledOrder = await RunnerSeed.OrderAsync(kit, session, settledCustomer, 100m);
        var otherStep = await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), settledCustomer, Guid.NewGuid(),
            [settledOrder], DateTimeOffset.UtcNow.AddHours(-2));
        await RunnerSeed.SetFileStatusAsync(kit, (await kit.OrderAsync(settledOrder.Id)).ShipmentId!.Value, ShipmentStatus.Shipped);
        var settledPayment = await RunnerSeed.PaymentAsync(kit, 100m);
        var settled = await RunnerSeed.StepAsync(kit, settledPayment, settledCustomer, [new(settledOrder.Id, 100m, Guid.NewGuid())],
            s => AskWhileBound(s, PaymentShipmentStepReason.Shortage));

        var unboundCustomer = RunnerSeed.NewCustomer();
        var unboundOrder = await RunnerSeed.OrderAsync(kit, session, unboundCustomer, 100m);
        var unbound = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), unboundCustomer,
            [new(unboundOrder.Id, 100m, Guid.NewGuid())], s =>
            {
                s.State = PaymentShipmentStepState.NeedsDecision;
                s.Reason = PaymentShipmentStepReason.Shortage;
                s.NextAttemptAt = null;
            });

        var before = DateTimeOffset.UtcNow;
        await RunJobAsync(_factory);

        foreach (var (stepId, payment, wire, why) in new[]
                 {
                     (threshold.Step, threshold.Payment, "threshold", "eşik: dosya kargolandı"),
                     (shortage.Step, shortage.Payment, "shortage", "kargo eksik: dosya alıcı ödemeli"),
                     (settled, settledPayment, "shortage", "satırları bağsız adım: kümenin dosyası kargolandı"),
                 })
        {
            var closed = await RunnerSeed.LoadStepAsync(kit, stepId);
            (closed.State, closed.Reason, closed.Version, closed.NextAttemptAt).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, 1, (DateTimeOffset?)null), why);
            closed.StateChangedAt.Should().BeOnOrAfter(before, why);
            var changed = (await RunnerSeed.EventsAsync(kit, stepId)).Should().ContainSingle(why).Subject;
            (changed.Action, changed.PaymentId, changed.TxId, changed.WpfCustomerId, changed.ActorKind, changed.Surface,
                    changed.CreatedAt)
                .Should().Be((BankDecisionActions.ShipmentStepChanged, (Guid?)payment, (Guid?)null, (Guid?)null,
                    BankDecisionActorKind.System, BankDecisionSurface.Runner, closed.StateChangedAt), why);
            using var document = JsonDocument.Parse(changed.DetailsJson!);
            var root = document.RootElement;
            root.EnumerateObject().Select(p => p.Name).Should().Equal(
                new[] { "fromState", "fromReason", "state", "reason", "cause" }, why);
            (root.GetProperty("fromState").GetString(), root.GetProperty("fromReason").GetString(),
                    root.GetProperty("state").GetString(), root.GetProperty("reason").ValueKind, root.GetProperty("cause").GetString())
                .Should().Be(("boundneedsdecision", wire, "bound", JsonValueKind.Null, "shipment-closed"), why);
        }

        foreach (var (stepId, state, reason, why) in new[]
                 {
                     (ordersChanged.Step, PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged,
                         "OrdersChanged operatör görmeden kapanmaz"),
                     (stillOpen.Step, PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold,
                         "dosya hâlâ açık (Held)"),
                     (unbound, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.Shortage, "bağlı adım değil"),
                 })
        {
            var kept = await RunnerSeed.LoadStepAsync(kit, stepId);
            (kept.State, kept.Reason, kept.Version).Should().Be((state, (PaymentShipmentStepReason?)reason, 0), why);
            (await RunnerSeed.EventsAsync(kit, stepId)).Should().BeEmpty(why);
        }
        (await RunnerSeed.LoadStepAsync(kit, otherStep)).Version.Should().Be(0, "bağı kuran öbür adıma dokunulmaz");
    }

    /// <summary>
    /// Hata yalıtımı (<c>BankMatchSweepJob</c>'ın kalıbı): bir adımın koşusu yeniden denenmeyen bir hatayla düşerse hata adımın Id'siyle
    /// günlüğe yazılır, sıradaki adım yine koşar ve bağlanır; iş sonda istisnayla biter (Hangfire koşuyu <c>Failed</c> gösterir). Düşen
    /// adımın yazımı kalmaz, sonraki koşu onu yeniden alır.
    /// </summary>
    [Fact]
    public async Task Bir_adimin_hatasi_siradakini_bekletmez_is_sonda_istisnayla_biter()
    {
        using var factory = new ShippingJobApiFactory();
        var kit = await Kit.CreateAsync(factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var failingCustomer = RunnerSeed.NewCustomer();
        var failingOrder = await RunnerSeed.OrderAsync(kit, session, failingCustomer, 100m);
        var failing = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), failingCustomer,
            [new(failingOrder.Id, 100m)], s => s.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(-3));
        var nextCustomer = RunnerSeed.NewCustomer();
        var nextOrder = await RunnerSeed.OrderAsync(kit, session, nextCustomer, 100m);
        var next = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), nextCustomer,
            [new(nextOrder.Id, 100m)], s => s.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(-1));
        void Arm() => factory.Hook.Once(context =>
        {
            Arm();
            if (context.ChangeTracker.Entries<PaymentShipmentStep>()
                .Any(e => e.Entity.Id == failing && e.State == EntityState.Modified))
                throw new InvalidOperationException("Kalıcı hata (test kancası).");
            return Task.CompletedTask;
        });
        Arm();

        var run = () => RunJobAsync(factory);

        var thrown = (await run.Should().ThrowAsync<AggregateException>()).Which;
        factory.Hook.Disarm();
        thrown.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
        (await RunnerSeed.LoadStepAsync(kit, next)).State.Should().Be(PaymentShipmentStepState.Bound, "sıradaki adım koştu");
        var dropped = await RunnerSeed.LoadStepAsync(kit, failing);
        (dropped.State, dropped.Version).Should().Be((PaymentShipmentStepState.Waiting, 0), "düşen adımın yazımı kalmaz");
        (await kit.OrderAsync(failingOrder.Id)).ShipmentId.Should().BeNull();
        factory.Log.Entries.Should().Contain(e => e.Category == typeof(PaymentShipmentStepJob).FullName
            && e.Level == LogLevel.Error && e.Message.Contains(failing.ToString()), "hata adımın Id'siyle günlükte");
    }

    /// <summary>
    /// Günlük uyarı (Karar 25; §14 "Gözlem", §4.6.3): bir günü geçen (<c>StateChangedAt</c>) bekleyen adım ve bir günü geçen
    /// <c>Waiting</c>/<c>SessionLive</c> adım lisans başına sayılır, yöneticiye tek e-posta; sorular kapalıyken de (iş bayrağa bakmaz).
    /// Bekleyen: <c>NeedsDecision</c>, <c>BoundNeedsDecision</c>, <c>ModeOff</c>/<c>RetryExhausted</c> ile <c>Waiting</c> ya da
    /// <c>Reverting</c>. Bir günü geçmemiş, <c>Bound</c> ve nedensiz <c>Waiting</c> adım sayılmaz; böyle adımı olmayan lisans yazılmaz.
    /// Gövdede yalnız lisans Id'si ve iki sayı: müşteri anahtarı, ödeme ve adım Id'si yok.
    /// </summary>
    [Fact]
    public async Task Uyari_bir_gunu_gecen_bekleyen_ve_SessionLive_adimi_lisans_basina_sayar_kisisel_veri_yok_sorular_kapaliyken_de()
    {
        using var factory = new ShippingJobApiFactory();
        var first = await Kit.CreateAsync(factory);
        var second = await first.SecondLicenseAsync();
        var quiet = await first.SecondLicenseAsync();
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        var young = DateTimeOffset.UtcNow.AddHours(-20);
        var leaks = new List<string>();
        async Task SeedAsync(Kit kit, PaymentShipmentStepState state, PaymentShipmentStepReason? reason, DateTimeOffset changedAt)
        {
            var customer = RunnerSeed.NewCustomer();
            var payment = await RunnerSeed.PaymentAsync(kit, 100m);
            var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [], s =>
            {
                s.State = state;
                s.Reason = reason;
                s.CreatedAt = s.StateChangedAt = changedAt;
                s.NextAttemptAt = state is PaymentShipmentStepState.Waiting or PaymentShipmentStepState.Reverting
                    ? DateTimeOffset.UtcNow.AddMinutes(30)
                    : null;
            });
            leaks.AddRange([customer, payment.ToString(), stepId.ToString()]);
        }

        await SeedAsync(first, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged, old);
        await SeedAsync(first, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.ModeOff, old);
        await SeedAsync(first, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive, old);
        await SeedAsync(first, PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold, young);
        await SeedAsync(first, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive, young);
        await SeedAsync(first, PaymentShipmentStepState.Bound, null, old);
        await SeedAsync(first, PaymentShipmentStepState.Waiting, null, old);
        await SeedAsync(second, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive, old);
        await SeedAsync(second, PaymentShipmentStepState.Reverting, PaymentShipmentStepReason.RetryExhausted, old);
        await SeedAsync(quiet, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.Shortage, young);
        foreach (var kit in new[] { first, second })
            (await GateAsync(factory, kit.LicenseId)).Should().Be(BankQuestionState.Off, "ön koşul: sorular kapalı");

        await AlertJobAsync(factory);

        // Kitin hesap açılışı doğrulama e-postası da gönderir: uyarı konusuyla süzülür.
        var mail = factory.Email.Sent.Where(m => m.Subject == PaymentShipmentStepJob.AlertSubject)
            .Should().ContainSingle("lisans başına satır, tek e-posta").Subject;
        mail.ToEmail.Should().Be(factory.AlertEmail);
        var lines = mail.PlainBody.Split('\n');
        lines.Single(l => l.Contains(first.LicenseId.ToString()))
            .Should().Be($"lisans {first.LicenseId}: 2 bekleyen, 1 yayın devri bekleyen");
        lines.Single(l => l.Contains(second.LicenseId.ToString()))
            .Should().Be($"lisans {second.LicenseId}: 1 bekleyen, 1 yayın devri bekleyen");
        mail.PlainBody.Should().NotContain(quiet.LicenseId.ToString(), "bir günü geçen adımı olmayan lisans yazılmaz");
        foreach (var leaked in leaks)
            mail.PlainBody.Should().NotContain(leaked, "gövdede müşteri anahtarı, ödeme ve adım Id'si yok");
    }

    /// <summary>
    /// Takvim (Karar 26; §2.7): <c>ScheduleShippingStepJobs</c> iki işi UTC'de kaydeder: <c>shipping-steps</c> <c>1-59/5 * * * *</c>
    /// (vadeli tarama, <see cref="PaymentShipmentStepJob.RunAsync"/>) ve <c>shipping-steps-alert</c> <c>23 5 * * *</c> (günlük uyarı,
    /// <see cref="PaymentShipmentStepJob.AlertAsync"/>). Kayıt banka anahtarından bağımsızdır: anahtarsız açılışın banka takvimi
    /// (<c>ScheduleBankJobs(enabled: false)</c>, Obifin işlerini siler) iki işe dokunmaz.
    /// </summary>
    [Fact]
    public void Takvim_anahtarsiz_da_iki_isi_UTC_kaydeder()
    {
        var storage = new MemoryStorage();
        var manager = new RecurringJobManager(storage);

        Program.ScheduleShippingStepJobs(manager);
        Program.ScheduleBankJobs(manager, enabled: false);

        using var connection = storage.GetConnection();
        connection.GetRecurringJobs()
            .Where(j => j.Id.StartsWith("shipping-steps", StringComparison.Ordinal))
            .Select(j => (j.Id, j.Cron, j.TimeZoneId, j.Job.Type, j.Job.Method.Name))
            .Should().BeEquivalentTo(new[]
            {
                ("shipping-steps", "1-59/5 * * * *", "UTC", typeof(PaymentShipmentStepJob), nameof(PaymentShipmentStepJob.RunAsync)),
                ("shipping-steps-alert", "23 5 * * *", "UTC", typeof(PaymentShipmentStepJob),
                    nameof(PaymentShipmentStepJob.AlertAsync)),
            });
        (PaymentShipmentStepJob.JobId, PaymentShipmentStepJob.Cron, PaymentShipmentStepJob.AlertJobId, PaymentShipmentStepJob.AlertCron)
            .Should().Be(("shipping-steps", "1-59/5 * * * *", "shipping-steps-alert", "23 5 * * *"));
    }

    /// <summary>
    /// Hangfire işi kapsamdan çözer (Karar 7, 26): iş, tetik, koşucu ve tetiği kurucusunda taşıyan karar servisi banka anahtarı
    /// olmayan sunucuda da çözülür (<see cref="BankHasher"/> istemezler).
    /// </summary>
    [Fact]
    public void Is_ve_servisler_DI_kapsamindan_HashKey_olmadan_cozulur()
    {
        using var factory = new KeylessJobApiFactory();
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var resolveHasher = () => sp.GetRequiredService<BankHasher>();
        resolveHasher.Should().Throw<InvalidOperationException>().WithMessage(BankHasher.DisabledMessage, "ön koşul: anahtarsız");

        sp.GetRequiredService<PaymentShipmentStepJob>().Should().NotBeNull("Hangfire işi kapsamdan çözer");
        sp.GetRequiredService<ShippingStepTrigger>().Should().NotBeNull();
        sp.GetRequiredService<PaymentShipmentStepRunner>().Should().NotBeNull();
        sp.GetRequiredService<BankPaymentDecisionService>().Should().NotBeNull("tetik karar servisinin kurucusunda");
        sp.GetRequiredService<AdminJobAlerts>().Should().NotBeNull();
    }

    /// <summary>
    /// Tetik kuyruğa alamazsa (Hangfire deposu yazılamadı) hata yutulur ve günlüğe yazılır, karar kalır (Karar 7): "Evet" commit
    /// edilmiştir, yanıt <c>Ok</c>, satır <c>Approved</c>, nedensiz adım vadesi gelmiş <c>Waiting</c> olarak durur. Günlükte adımın Id'si
    /// ve hatanın türü, istisnanın iletisi yok. 5 dakikalık iş telafi eder: sonraki koşu adımı bağlar.
    /// </summary>
    [Fact]
    public async Task Tetik_kuyruga_alamazsa_log_karar_kalir()
    {
        using var factory = new FailingQueueApiFactory();
        var kit = await Kit.CreateAsync(factory);

        var confirmed = await ConfirmWithWaitingStepAsync(factory, kit);

        (confirmed.Reply.Kind, confirmed.Reply.Replayed).Should().Be((BankDecisionReplyKind.Ok, false),
            "kuyruk düşse de karar commit edildi");
        (await kit.ReadDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == confirmed.TxId)))
            .Decision.Should().Be(PaymentMatchDecision.Approved, "karar kalır");
        var step = (await StepsOfAsync(kit, confirmed.PaymentId)).Should().ContainSingle().Subject;
        (step.State, step.Reason).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null));
        step.NextAttemptAt.Should().NotBeNull().And.BeOnOrBefore(DateTimeOffset.UtcNow, "vadesi gelmiş: 5 dakikalık iş alır");
        var warning = factory.Log.Entries.Should().ContainSingle(e => e.Category == typeof(ShippingStepTrigger).FullName).Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain(step.Id.ToString()).And.Contain(nameof(InvalidOperationException))
            .And.NotContain(FailingJobClient.Message, "istisnanın iletisi değer taşıyabilir: yalnız tür adı");
        warning.Exception.Should().BeNull("istisna nesnesi de günlüğe konmaz");

        await RunJobAsync(factory);

        (await StepsOfAsync(kit, confirmed.PaymentId)).Single().State.Should().Be(PaymentShipmentStepState.Bound,
            "5 dakikalık iş telafi eder");
        (await kit.OrderAsync(confirmed.Order)).ShipmentId.Should().NotBeNull();
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>İşin vadeli taramasını DI'ın yeni bir kapsamında koşturur (Hangfire'ın yaptığı gibi).</summary>
    private static async Task RunJobAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepJob>().RunAsync(CancellationToken.None);
    }

    /// <summary>İşin günlük uyarısını DI'ın yeni bir kapsamında koşturur.</summary>
    private static async Task AlertJobAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepJob>().AlertAsync(CancellationToken.None);
    }

    /// <summary>Saat bir tık ilerler: adımın vadesi işin aralığı kadar geri çekilir.</summary>
    private static Task NextTickAsync(Kit kit, Guid stepId) =>
        kit.WithDbAsync(async db => (await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId)).NextAttemptAt -= Tick);

    /// <summary>Adımı bağlıyken karar bekletir (bağ alanları ve satırlar olduğu gibi; sıradaki deneme boş).</summary>
    private static void AskWhileBound(PaymentShipmentStep step, PaymentShipmentStepReason reason)
    {
        step.State = PaymentShipmentStepState.BoundNeedsDecision;
        step.Reason = reason;
        step.NextAttemptAt = null;
    }

    /// <summary>Siparişini kendi bağıyla bir dosyaya bağlamış, <paramref name="reason"/> ile karar bekleyen adım; dosyanın durumu
    /// <paramref name="fileStatus"/> (masaüstünün kararı). Adım, ödemesi ve dosya döner.</summary>
    private static async Task<(Guid Step, Guid Payment, Guid File)> AskingBoundStepAsync(
        Kit kit, Guid session, PaymentShipmentStepReason reason, ShipmentStatus fileStatus)
    {
        var customer = RunnerSeed.NewCustomer();
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 100m);
        var stepId = await RunnerSeed.BoundStepAsync(kit, payment, customer, Guid.NewGuid(), [order], DateTimeOffset.UtcNow.AddHours(-1));
        await kit.WithDbAsync(async db => AskWhileBound(await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId), reason));
        var file = (await kit.OrderAsync(order.Id)).ShipmentId!.Value;
        await RunnerSeed.SetFileStatusAsync(kit, file, fileStatus);
        return (stepId, payment, file);
    }

    private static Task<List<PaymentShipmentStep>> StepsOfAsync(Kit kit, Guid paymentId) =>
        kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Where(s => s.PaymentId == paymentId).ToListAsync());

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla.</summary>
    private static async Task<BankQuestionState> GateAsync(ApiFactory factory, Guid license)
    {
        using var scope = factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license, bank,
            CancellationToken.None)).State;
    }

    /// <summary>
    /// "Evet" karar servisinden (uç olmadan, sahip, panel): kitin lisansı <c>enabled</c> yapılır (soru bayrağı, <c>Since</c> üç gün
    /// önce, eşleştirmeye açık bağlantı); müşteri projeksiyonu, devredilmiş yayında 100'lük sipariş ve onu isteyen kira kaydı (sürüm 1),
    /// kaydın tutarında bekleyen havale. Neden yok: adım nedensiz <c>Waiting</c> doğar.
    /// </summary>
    private static async Task<(BankDecisionReply Reply, Guid TxId, Guid PaymentId, Guid Order)> ConfirmWithWaitingStepAsync(
        ApiFactory factory, Kit kit)
    {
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
        var customer = Guid.NewGuid();
        await kit.SeedProjectionAsync(customer);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer.ToString("N"), 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer.ToString("N"), session, [order], fee: 0m, now.AddHours(-5));
        var occurredAt = now.AddHours(-1);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 100m, Currency = "TL", OccurredAt = occurredAt,
            Description = $"EFT {Guid.NewGuid():N}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        await kit.WithDbAsync(db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                DecidedVia = BankDecisionSurface.Sink, MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt,
                UpdatedAt = occurredAt,
            });
            return Task.CompletedTask;
        });

        BankDecisionReply reply;
        using (var scope = factory.Services.CreateScope())
            reply = await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(kit.LicenseId, tx.Id,
                new BankConfirmInput(customer, 1, Guid.NewGuid(), null, null, [new RecordToken(record, 1)]),
                new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), kit.CustomerId,
                DataDestruction.AdminActor, CancellationToken.None);
        var paymentId = await kit.ReadDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == tx.Id).Select(p => p.Id).SingleAsync());
        return (reply, tx.Id, paymentId, order.Id);
    }

    /// <summary>Banka anahtarı olmayan sunucu: banka modülü kapalı açılır (<see cref="BankHasher"/> çözülmez).</summary>
    private sealed class KeylessJobApiFactory : ShippingJobApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?>(base.ExtraConfig) { ["OrderDeck:Bank:HashKey"] = "" };
    }

    /// <summary>Hangfire istemcisi kuyruğa alamaz: tetiğin hatası.</summary>
    private sealed class FailingQueueApiFactory : ShippingJobApiFactory
    {
        protected override IBackgroundJobClient? JobClient { get; } = new FailingJobClient();
    }

    /// <summary>Her yazımda düşen Hangfire istemcisi (deposu yazılamıyor).</summary>
    private sealed class FailingJobClient : IBackgroundJobClient
    {
        public const string Message = "Hangfire deposuna yazılamadı (test)";

        public string Create(Hangfire.Common.Job job, IState state) => throw new InvalidOperationException(Message);

        public bool ChangeState(string jobId, IState state, string expectedState) => throw new InvalidOperationException(Message);
    }
}

/// <summary>
/// Kargo işi testlerinin fabrikası: satış senkronu ayarlı (<see cref="SalesSyncConfiguredApiFactory"/>'nin alt sürümü), yöneticinin
/// uyarı adresi üretilmiş (işin günlük uyarısı e-postayla görünür), uygulamanın günlük satırları toplanır (tetiğin ve işin hatası),
/// bağlamın kayıtlarında paylaşılan yarış kancası (boşken şeffaf). Türetilen fabrika Hangfire istemcisini değiştirebilir.
/// </summary>
public class ShippingJobApiFactory : ApiFactory
{
    public LogRecorderProvider Log { get; } = new();

    public RaceSaveHook Hook { get; } = new();

    /// <summary>Yöneticinin uyarı adresi (<see cref="AdminJobAlerts.AlertEmailKey"/>), üretilir.</summary>
    public string AlertEmail { get; } = $"ops-{Guid.NewGuid():N}@example.test";

    /// <summary>Doluysa uygulamanın <see cref="IBackgroundJobClient"/>'ı bununla değişir.</summary>
    protected virtual IBackgroundJobClient? JobClient => null;

    protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
    {
        ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        [AdminJobAlerts.AlertEmailKey] = AlertEmail,
    };

    protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureLogging(l => l.AddProvider(Log));
        if (JobClient is { } client)
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBackgroundJobClient>();
                services.AddSingleton(client);
            });
    }
}
