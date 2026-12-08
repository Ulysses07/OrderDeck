using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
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
/// bekleme iddia edilir. Bağlama kolunun kuralları <see cref="PaymentShipmentStepRunnerTests"/>'te (InMemory). Tohumlar üretilir.
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PaymentShipmentStepRunnerRelationalTests : IAsyncLifetime
{
    /// <summary>Probun üst sınırı: tam paketin yükü altında da koşucunun kilitte görülmesine yeter. Bekleme süresi iddia
    /// edilmez.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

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

    private async Task<StepRunOutcome> RunAsync(Guid stepId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    /// <summary>Gerçek SQL Server fabrikası + satış senkronunun alt sürümü (kitin User-Agent'ı geçer) + kayıt kancası.</summary>
    private sealed class RunnerFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public PredicateSaveHook Hook { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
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
