using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Kargo adımının yarışları GERÇEK SQL Server'da, RCSI açık (banka havalesi spec'i 2026-10-10 §15 Testler "Kargo" ve "Sipariş seçimi",
/// §4.6.1-4/5/7, §4.6.2, §4.6.6-2/3; S3d planı Görev 13, Karar 9-11, 19-23; Review Focus 2-4): InMemory işlem, uygulama kilidi, satır
/// sürümlü okuma ve tekil indeks uygulamaz. Hakemler: müşteri satırının <c>ship</c> kilidi (koşucu, <c>decide</c>, <c>attach-shipment</c>
/// ve <c>shipment-decision</c> aynı adla alır; banka kararı ve geri alma almaz), adımın <c>Version</c>'ı, siparişin <c>SyncVersion</c>'ı,
/// dosyanın <c>Version</c>'ı, filtreli tekil <c>UX_PaymentShipmentSteps_Open</c> ve lisans satırının kilitli mod okuması. "Evet" ve geri
/// alma karar servisinin gerçek yolundan (DI), <c>decide</c> uçtan (WPF User-Agent'ıyla sahip), komutlar <c>sales/commands</c>'tan,
/// koşucu DI'dan; kart adımları ve "Evet" dışındaki ödemeler <see cref="RunnerSeed"/> ile tohumlanır.
///
/// <para>Fabrika <see cref="RaceFactory"/>: <c>PanelBankTransferConfirmConcurrencyTests</c>'in özel iç sınıfının (<c>DecisionApiFactory</c>)
/// deseni, aynı üç kanca: kayıttan hemen önce rakip (<see cref="RaceSaveHook"/>, jeton çakışmalarını sayar), verilen komuttan hemen önce
/// rakip (<see cref="ReadQueryHook"/>) ve düşen kayıtların SQL numaraları (<see cref="SaveFailureLog"/>); satış senkronunun ve banka
/// kapısının alt sürümü kitin User-Agent'ına ayarlı. Yarışlar sıraya dayanır, sabit süre yok: rakip ya kancada baştan sona koşup commit
/// eder ya da kancada başlatılır ve kilitte beklediği SQL Server'ın kendisinden görülür (<see cref="AppLockWaiterProbe"/>,
/// <see cref="BlockedRequestProbe"/>); önce sonuç, en sonda bekleme iddia edilir. Kilidi tutan taraf bırakmadan hemen önce rakibin
/// hâlâ beklediği bir kez daha yoklanır ve bekleme iddialarının ilki odur (kontrolcü eki d): kancada tutan işlemin commit'inden hemen
/// önce (<see cref="LockReleaseProbe"/>), testin tuttuğu kilitte geri almadan hemen önce. Denemeleri kilit bekleme sınırında tükenip
/// kilit bırakılmadan dönen sonuç (zaman aşımının 409 <c>stale</c>'i; <c>decide</c>'da kilit altındaki yeniden okumanınkiyle aynı
/// gövde) böylece dışarıda kalır; ilk denemesi zaman aşımına uğrayıp sonraki denemesi bekleyen rakibin sonucu yine kilit
/// bırakıldıktan sonradır. <c>disable</c> yarışının yoklaması zaten commit'in hemen öncesindedir (bekleme lisans satırının kilidinde,
/// uygulama kilidinin zaman aşımı yolu yok). Kanca koşulu tutan ilk kayıtta tetiklenir
/// (<see cref="BeforeSave(Func{DbContext, bool}, Func{Task})"/>: isteğin kalp atışı gibi ön kayıtlar onu tüketmez). Kilitte bekleyecek
/// rakip uç önce bir ısınma turundan geçer (<see cref="WarmUpDecideAsync"/>: jetonu tutmayan karar 409 <c>stale</c>, yazmaz): soğuk
/// istek hattı kilidi tutan tarafı beklemesin. Kimlik, kullanıcı adı ve istek kimlikleri üretilir. Testcontainers kullanır; CI ubuntu
/// işinde koşar.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ShippingStepRaceTests : IAsyncLifetime
{
    private const string Route = "/api/panel/bank-transfers/shipping-steps";
    private const string DecideUserAgent = "OrderDeck-WPF/0.9.14";

    /// <summary>Probların üst sınırı: tam paketin yükü altında da rakibin kilitte görülmesine yeter. Bekleme süresi iddia edilmez.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;
    private RaceFactory _factory = null!;
    private Kit _kit = null!;

    public ShippingStepRaceTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new RaceFactory(_connStr);
        _kit = await BankKitAsync();
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.Queries.Disarm();
        _factory.Release.Disarm();
        _kit.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    // ── Kargo ────────────────────────────────────────────────────────────────

    /// <summary>
    /// "Evet" ∥ "Evet": iki ödemenin adımı aynı kümeyi (aynı kaydın iki siparişi) taşır, koşucuları aynı müşterinin <c>ship</c> kilidinde
    /// sıralanır. Kazanan ("Evet"in kuruşu kuruşuna ödenen, nedensiz doğan adımı) kaydından hemen önce kaybedenin koşucusunu başlatır,
    /// kaybeden kilitte bekler (<see cref="AppLockWaiterProbe"/>); kazanan commit edince kaybeden kümeyi başka adımca bağlı bulur. Tek
    /// dosya; her sipariş bir kez bağlıdır; kaybedenin satırları bağsız kalır, <c>ShipmentBound</c>'ı yalnız düşenleri yazar
    /// (<c>dropped = {"boundelsewhere": 2}</c>). İki kol (sözleşme i): <c>kalan-odemesi</c>, kaybedenin ödemesinin kazananın satırıyla
    /// aynı kapsamda (aynı kayıt) geri alınmamış tahsisi var ve kazananın satırında <c>RecordId</c> dolu ⇒ kaybeden <c>Bound</c> (kalan
    /// ödemesi, bağlama yok); <c>tahsissiz</c>, kaybedenin tahsisi yok ⇒ <c>NeedsDecision(NothingToBind)</c>. İkinci ödemenin adımı ve
    /// tahsisi "Evet"in biçimiyle tohumlanır: aynı kayda ikinci "Evet" kapanmış kaydı seçemez (bayat ekran).
    /// </summary>
    [Theory]
    [InlineData("kalan-odemesi")]
    [InlineData("tahsissiz")]
    public async Task Iki_odemenin_kosucusu_ayni_kume_siparis_bir_kez_baglanir(string kol)
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new[]
        {
            await RunnerSeed.OrderAsync(_kit, session, customer, 100m), await RunnerSeed.OrderAsync(_kit, session, customer, 100m),
        };
        var record = await RunnerSeed.RequestAsync(_kit, customer, session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        var winner = (await ConfirmAsync(customer, 200m, record)).Steps.Should().ContainSingle().Subject;
        (winner.State, winner.Reason).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null),
            "ön koşul: kuruşu kuruşuna ödenen küme nedensiz doğar");
        winner.Orders.Should().OnlyContain(o => o.RecordId == record, "ön koşul: kazananın satırı kayıtlı");
        var second = await RunnerSeed.PaymentAsync(_kit, 200m);
        if (kol == "kalan-odemesi")
            await RunnerSeed.AllocateAsync(_kit, second, record, 200m, DateTimeOffset.UtcNow.AddMinutes(-30));
        var loser = await RunnerSeed.StepAsync(_kit, second, customer, orders.Select(o => new RunnerSeed.Row(o.Id, 100m, record)));
        Task<StepRunOutcome>? rival = null;
        var (waited, doneWhileHeld) = (false, true);
        BeforeSave(saving => WritesStep(saving, winner.Id), async saving =>
        {
            rival = Task.Run(() => RunAsync(loser));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
            doneWhileHeld = rival.IsCompleted;
            ProbeBeforeRelease(saving);
        });

        (await RunAsync(winner.Id)).Should().Be(StepRunOutcome.Bound);

        rival.Should().NotBeNull("kanca kaybedenin koşucusunu kazananın kaydından önce başlatmalı");
        var lost = await rival!;
        var file = (await _kit.OrderAsync(orders[0].Id)).ShipmentId;
        file.Should().NotBeNull();
        foreach (var order in orders)
            (await _kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new { ShipmentId = file, SyncVersion = 2 }, "sipariş bir kez bağlanır");
        (await _kit.ShipmentsOfAsync(customer)).Should().ContainSingle("tek dosya").Which.Id.Should().Be(file!.Value);
        (await RunnerSeed.LoadStepAsync(_kit, winner.Id)).Orders.Should().OnlyContain(o => o.BoundShipmentId == file);
        var lostStep = await RunnerSeed.LoadStepAsync(_kit, loser);
        lostStep.Orders.Should().OnlyContain(o => o.BoundShipmentId == null, "kaybeden bağlamaz");
        if (kol == "kalan-odemesi")
        {
            lost.Should().Be(StepRunOutcome.Bound, "kalan ödemesi: kazananın kayıtlı satırı, kaybedenin aynı kapsamda tahsisi");
            (lostStep.State, lostStep.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null));
        }
        else
        {
            lost.Should().Be(StepRunOutcome.NeedsDecision, "kaybedenin tahsisi yok: kalan ödemesi değil");
            (lostStep.State, lostStep.Reason).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind));
        }
        RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(_kit, loser)).Should()
                .ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound).Subject)
            .Should().BeEquivalentTo(new RunnerSeed.BoundDetails(null, 0, 0, new Dictionary<string, int> { ["boundelsewhere"] = 2 }));
        _factory.Release.StillWaiting.Should().BeTrue(
            "kaybeden kazananın kilidi bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse("kaybeden kazananın kilidi bırakılmadan bitmez");
        waited.Should().BeTrue("iki koşucu aynı ship kilidini ister");
    }

    /// <summary>
    /// Koşucu ∥ onayın geri alınması, iki sırada; geri alınmış ödemenin siparişi bağlı kalmaz (§4.6.6-2, Review Focus 1). Geri alma
    /// <c>ship</c> kilidi almaz, adımı <c>Reverting</c> yapar ve jetonunu artırır. <c>geri alma önce</c>: koşucunun kaydından hemen önce geri
    /// alma baştan sona koşup commit eder; koşucunun kaydı adımın jetonunda düşer, yeniden denemesi adımı <c>Reverting</c> bulur ve
    /// bağlamadan kapatır. <c>koşucu önce</c>: geri almanın kaydından hemen önce koşucu kümeyi bağlayıp commit eder; geri almanın kaydı
    /// adımın jetonunda düşer, yeniden denemesi <c>Bound</c> adımı <c>Reverting</c> yapar; koşucunun sonraki koşusu bağı çözer. İki sırada da
    /// son hâl: adım <c>Closed</c>, siparişler bağsız.
    /// </summary>
    [Theory]
    [InlineData("geri alma önce")]
    [InlineData("koşucu önce")]
    public async Task Kosucu_ile_geri_alma_iki_sira_geri_alinmis_odeme_bagli_kalmaz(string sira)
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new[]
        {
            await RunnerSeed.OrderAsync(_kit, session, customer, 100m), await RunnerSeed.OrderAsync(_kit, session, customer, 100m),
        };
        var record = await RunnerSeed.RequestAsync(_kit, customer, session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        var (tx, _, steps) = await ConfirmAsync(customer, 200m, record);
        var step = steps.Should().ContainSingle().Subject.Id;
        var fired = false;

        if (sira == "geri alma önce")
        {
            BankRevertReply? reverted = null;
            BeforeSave(saving => WritesStep(saving, step), async () =>
            {
                fired = true;
                reverted = await RevertTxAsync(tx);
            });

            (await RunAsync(step)).Should().Be(StepRunOutcome.Closed, "ikinci deneme adımı Reverting bulur ve kapatır");

            reverted.Should().NotBeNull();
            reverted!.Kind.Should().Be(BankDecisionReplyKind.Ok, sira);
            _factory.Hook.ConcurrencyFailures.Should().Be(1, "koşucunun kaydı adımın jetonunda düştü");
        }
        else
        {
            StepRunOutcome? ran = null;
            BeforeSave(saving => Adds(saving, BankDecisionActions.Reverted), async () =>
            {
                fired = true;
                ran = await RunAsync(step);
            });

            (await RevertTxAsync(tx)).Kind.Should().Be(BankDecisionReplyKind.Ok, sira);

            ran.Should().Be(StepRunOutcome.Bound, "kancada koşucu kümeyi bağladı");
            _factory.Hook.ConcurrencyFailures.Should().Be(1, "geri almanın kaydı adımın jetonunda düştü");
            (await RunnerSeed.LoadStepAsync(_kit, step)).State.Should().Be(PaymentShipmentStepState.Reverting,
                "yeniden deneme Bound adımı geri aldı");
            (await RunAsync(step)).Should().Be(StepRunOutcome.Closed);
        }

        fired.Should().BeTrue($"{sira}: kanca kaybedenin kaydında tetiklenmeli");
        (await RunnerSeed.LoadStepAsync(_kit, step)).State.Should().Be(PaymentShipmentStepState.Closed, sira);
        foreach (var order in orders)
            (await _kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull($"{sira}: geri alınmış ödemenin siparişi bağlı kalmaz");
    }

    /// <summary>
    /// Sözleşme (iv): koşucunun kaydından hemen önce müşteri birleşmesi commit edilir (adımın müşterisi kopyaya döner, siparişleri asıl
    /// kayda taşınır; <see cref="CustomerIdentityMerger"/>, birleştirme işinin ve müşteri senkronunun çekirdeği). Birleştirme siparişin
    /// <c>SyncVersion</c>'ını artırmaz: koşucunun kaydı jetona çarpmaz, dosyayı kopyada açardı. Kayıttan sonra, commit'ten önce müşteri bir
    /// kez daha çözülür: değişti, işlem geri alınır, deneme baştan; ikinci deneme asıl kaydın kilidiyle bağlar. Dosya asıl kaydındır,
    /// kopyada dosya kalmaz. InMemory'de işlem olmadığı için "geri al" yolunun tek gerçek testi budur.
    /// </summary>
    [Fact]
    public async Task Kosucu_birlestirmeyi_commit_oncesi_yeniden_cozumle_yakalar()
    {
        await RcsiShouldBeOnAsync();
        var copy = await CustomerAsync();
        var canonical = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new[]
        {
            await RunnerSeed.OrderAsync(_kit, session, copy, 100m), await RunnerSeed.OrderAsync(_kit, session, copy, 100m),
        };
        var step = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 200m), copy,
            orders.Select(o => new RunnerSeed.Row(o.Id, 100m)));
        var fired = false;
        BeforeSave(saving => WritesStep(saving, step), async () =>
        {
            fired = true;
            await MergeAsync(copy, canonical);
        });

        (await RunAsync(step)).Should().Be(StepRunOutcome.Bound);

        fired.Should().BeTrue("kanca birleştirmeyi koşucunun kaydından önce commit etmeli");
        var bound = await RunnerSeed.LoadStepAsync(_kit, step);
        var file = bound.Orders.Select(o => o.BoundShipmentId).Distinct().Should().ContainSingle().Subject;
        file.Should().NotBeNull();
        (await _kit.ShipmentAsync(file!.Value)).CustomerId.Should().Be(canonical, "ikinci deneme asıl kayıtta bağlar");
        foreach (var order in orders)
            (await _kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new { CustomerId = canonical, ShipmentId = file });
        (await _kit.ShipmentsOfAsync(copy)).Should().BeEmpty("ilk denemenin kopyada açtığı dosya geri alındı");
        (await _kit.ShipmentsOfAsync(canonical)).Should().ContainSingle();
        (await RunnerSeed.EventsAsync(_kit, step)).Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound,
            "geri alınan denemenin olayı da geri alındı");
    }

    /// <summary>
    /// Koşucunun ve <c>decide</c>'ın kilitli mod okuması (§4.6.1-7; <see cref="ReadCommittedLock"/>) uçuştaki <c>disable</c>'ın commit'ini
    /// bekler: <c>disable</c>'ın koşullu UPDATE'i (ilk adımı, aynı SQL) ayrı bağlantıda commit edilmeden tutulur, iş lisans satırının
    /// kilidinde bekler (<see cref="BlockedRequestProbe"/>), commit'ten sonra Off görür. Koşucu: <c>ModeOff</c> ile bekler (neden
    /// <c>ModeOff</c>, jeton + 1), bağlamaz, olay yok. <c>decide</c>: 409 <c>mode-off</c>, hiçbir şey yazılmaz. Satır sürümlü okuma
    /// beklemeden On'u görür ve bağ mod kapanırken On kipinde kurulurdu. Dar yarış bugünkü gibidir (belgeli, sınanmaz): kilitli okumadan
    /// SONRA commit eden <c>disable</c> işi durdurmaz; komutların mod okumasının penceresiyle aynıdır.
    /// </summary>
    [Theory]
    [InlineData("koşucu")]
    [InlineData("decide")]
    public async Task Kosucu_ve_decide_ile_disable_kilitli_mod_okumasi_ucustaki_disablei_bekler(string yol)
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(_kit, 100m);
        var stepId = yol == "koşucu"
            ? await RunnerSeed.StepAsync(_kit, payment, customer, [new(order.Id, 100m)])
            : await RunnerSeed.StepAsync(_kit, payment, customer, [], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.OrderSetUnknown));
        if (yol == "decide") await WarmUpDecideAsync(stepId);
        var before = await RunnerSeed.LoadStepAsync(_kit, stepId);
        await using var disabler = new SqlConnection(_connStr);
        await disabler.OpenAsync();
        await using var disable = (SqlTransaction)await disabler.BeginTransactionAsync();
        await using (var update = disabler.CreateCommand())
        {
            update.Transaction = disable;
            update.CommandText = """
                UPDATE Licenses SET SalesSyncMode = 0, SalesSyncModeChangedAt = SYSDATETIMEOFFSET()
                WHERE Id = @id AND SalesSyncMode = 1
                """;
            update.Parameters.AddWithValue("@id", _kit.LicenseId);
            (await update.ExecuteNonQueryAsync()).Should().Be(1, "ön koşul: disable'ın ilk adımı");
        }

        Task<StepRunOutcome>? ran = null;
        Task<HttpResponseMessage>? decided = null;
        Task work = yol == "koşucu"
            ? ran = Task.Run(() => RunAsync(stepId))
            : decided = Task.Run(() => DecideAsync(stepId, "normal", before.Version, orders: [(order.Id, order.SyncVersion)]));
        var waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, disabler.ServerProcessId, work, WaitLimit);
        await disable.CommitAsync();
        await work.WaitAsync(WaitLimit);

        var after = await RunnerSeed.LoadStepAsync(_kit, stepId);
        if (yol == "koşucu")
        {
            (await ran!).Should().Be(StepRunOutcome.ModeOff);
            (after.State, after.Reason, after.Version).Should().Be(
                (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)PaymentShipmentStepReason.ModeOff, before.Version + 1));
            after.Orders.Should().OnlyContain(o => o.BoundShipmentId == null);
        }
        else
        {
            await ShouldBeConflictAsync(await decided!, "mode-off", "mod kapanırken karar yazılmaz");
            after.Should().BeEquivalentTo(new { before.State, before.Reason, before.Version, LastRequestId = (Guid?)null });
            after.Orders.Should().BeEmpty();
        }
        (await _kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull($"{yol}: mod Off'ta bağ kurulmaz");
        (await _kit.ShipmentsOfAsync(customer)).Should().BeEmpty();
        (await RunnerSeed.EventsAsync(_kit, stepId)).Should().BeEmpty();
        waited.Should().BeTrue($"{yol}: mod okuması lisans satırının kilidinde commit'i bekler");
    }

    /// <summary>
    /// 500 + 80 isteğe 500'lük "Evet" <c>Shortage</c> sorusu doğurur; kalan 80'i kapatan ikinci "Evet" ∥ kartın <c>recipient-pays</c>
    /// kararı, iki sırada (Karar 19, 20; Review Focus 3). İkisi aynı adıma yazar, hakem adımın jetonudur (banka kararı <c>ship</c> kilidi
    /// almaz). <c>Evet önce</c>: kararın kaydından hemen önce "Evet" commit eder, soru kalkar (bağsız adım <c>Waiting</c>); kararın kaydı
    /// jetonda düşer, yeniden denemesi adımı soru beklemiyor bulur: 409 <c>stale</c>, dosya, karar ve <c>ShipmentDecided</c> yok.
    /// <c>decide önce</c>: "Evet"in kaydından hemen önce karar commit eder (küme bağlanır, dosya alıcı ödemeli, adım <c>Bound</c>);
    /// "Evet"in kaydı adımın jetonunda düşer, yeniden denemesinde kaldıracak soru yoktur: "Evet" yine yazar, adımın kararı ve dosyası
    /// kalır, kaldırma olayı yok.
    /// </summary>
    [Theory]
    [InlineData("Evet önce")]
    [InlineData("decide önce")]
    public async Task Ikinci_Evet_ile_decide_recipient_pays_iki_sira(string sira)
    {
        await RcsiShouldBeOnAsync();
        var (customer, record, asked) = await ShortageAsync();
        var tx = await TransferAsync(80m, customer);
        await WarmUpDecideAsync(asked.Id);
        var fired = false;

        if (sira == "Evet önce")
        {
            BankDecisionReply? confirmed = null;
            BeforeSave(saving => Adds(saving, BankDecisionActions.ShipmentDecided), async () =>
            {
                fired = true;
                confirmed = await ConfirmTxAsync(tx, customer, [record]);
            });

            var decided = await DecideAsync(asked.Id, "recipient-pays", asked.Version);

            confirmed.Should().NotBeNull();
            confirmed!.Kind.Should().Be(BankDecisionReplyKind.Ok, "kalan 80'i kapatan Evet yazdı");
            await ShouldBeConflictAsync(decided, "stale", "soru kalktı: kararın yeniden denemesi adımı soru beklemiyor bulur");
            _factory.Hook.ConcurrencyFailures.Should().Be(1, "kararın kaydı adımın jetonunda düştü");
            var step = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
            (step.State, step.Reason, step.Decision, step.LastRequestId).Should().Be(
                (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null, (Guid?)null),
                "Evet kaldırdı, karar yazmadı");
            (await _kit.ShipmentsOfAsync(customer)).Should().BeEmpty("alıcı ödemeli dosya açılmadı");
            (await RunnerSeed.EventsAsync(_kit, asked.Id)).Select(e => e.Action).Should()
                .Equal([BankDecisionActions.ShipmentStepChanged], "yalnız kaldırma");
        }
        else
        {
            HttpResponseMessage? decided = null;
            BeforeSave(saving => Adds(saving, BankDecisionActions.Confirmed), async () =>
            {
                fired = true;
                decided = await DecideAsync(asked.Id, "recipient-pays", asked.Version);
            });

            (await ConfirmTxAsync(tx, customer, [record])).Kind.Should().Be(BankDecisionReplyKind.Ok,
                "Evet'in yeniden denemesinde kaldıracak soru yok, ödeme yine yazılır");

            decided.Should().NotBeNull();
            var result = await OkAsync(decided!);
            (result.State, result.Decision).Should().Be(("bound", "recipient-pays"));
            _factory.Hook.ConcurrencyFailures.Should().Be(1, "Evet'in kaydı adımın jetonunda düştü");
            var step = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
            (step.State, step.Reason, step.Decision).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
                    (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.RecipientPays));
            (await _kit.ShipmentAsync(result.ShipmentId!.Value)).Status.Should().Be(ShipmentStatus.RecipientPays);
            (await RunnerSeed.EventsAsync(_kit, asked.Id)).Select(e => e.Action).Should()
                .Equal([BankDecisionActions.ShipmentDecided], "kaldırma olayı yok");
        }

        fired.Should().BeTrue($"{sira}: kanca kaybedenin kaydında tetiklenmeli");
    }

    /// <summary>
    /// Kart kararı <c>ship</c> kilidini beklerken "Evet" <c>Shortage</c>'ı kaldırırsa 409 <c>stale</c> (Karar 20; kontrolcü kararı 6
    /// inceltmesi): kilit testin kendi işleminde tutulur, <c>decide</c> ön denetimi geçip kilitte bekler (<see cref="AppLockWaiterProbe"/>),
    /// kalan 80'i kapatan "Evet" commit eder (soru kalkar, jeton + 1), kilit bırakılır. Kilit altındaki yeniden okuma adımı soru beklemiyor
    /// bulur (bu yol jetona da düşebilir: ikisi de 409 <c>stale</c>): <c>RecipientPays</c> yok, dosya açılmadı, <c>ShipmentDecided</c> ve
    /// <c>LastRequestId</c> yok. Kilit "Evet" sürerken de tutulur: geri almadan hemen önce kararın hâlâ beklediği yoklanır (kontrolcü eki
    /// d). İki denemesi de kilit bekleme sınırında tükenen karar kilit bırakılmadan aynı 409 <c>stale</c> gövdesiyle dönerdi; ilk denemesi
    /// zaman aşımına uğrayıp ikincisi bekliyorsa sonuç yine kilit bırakıldıktan sonraki yeniden okumadandır.
    /// </summary>
    [Fact]
    public async Task Decide_ship_kilidini_beklerken_Evet_Shortagei_kaldirirsa_409_stale()
    {
        await RcsiShouldBeOnAsync();
        var (customer, record, asked) = await ShortageAsync();
        var tx = await TransferAsync(80m, customer);
        await WarmUpDecideAsync(asked.Id);
        BankDecisionReply confirmed;
        HttpResponseMessage decided;
        bool waited, doneWhileHeld, stillWaiting;

        await using (var holder = NewDb())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await SalesCommandLock.AcquireAsync(holder, SalesCommandLock.ShipmentResource(_kit.LicenseId, customer),
                TimeSpan.FromSeconds(5), CancellationToken.None);
            var decide = Task.Run(() => DecideAsync(asked.Id, "recipient-pays", asked.Version));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
            confirmed = await ConfirmTxAsync(tx, customer, [record]);
            doneWhileHeld = decide.IsCompleted;
            stillWaiting = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
            await held.RollbackAsync();
            decided = await decide.WaitAsync(WaitLimit);
        }

        confirmed.Kind.Should().Be(BankDecisionReplyKind.Ok);
        await ShouldBeConflictAsync(decided, "stale", "kilit altındaki yeniden okuma soruyu kalkmış bulur");
        var step = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
        (step.State, step.Decision, step.LastRequestId).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepDecision?)null, (Guid?)null), "Evet kaldırdı, karar yazmadı");
        (await _kit.ShipmentsOfAsync(customer)).Should().BeEmpty("RecipientPays yok");
        (await RunnerSeed.EventsAsync(_kit, asked.Id)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecided);
        stillWaiting.Should().BeTrue("karar kilit bırakılmadan hemen önce hâlâ bekler: 409 zaman aşımından değil, yeniden okumadan");
        doneWhileHeld.Should().BeFalse("karar kilit bırakılmadan bitmez");
        waited.Should().BeTrue("karar ön denetimi geçip ship kilidinde bekler");
    }

    // ── Sipariş seçimi ───────────────────────────────────────────────────────

    /// <summary>
    /// Kart kararı (seçimli <c>NeedsDecision(OrderSetUnknown)</c>, bir siparişi seçer) ∥ "Elle gir"in işaretsiz <c>attach-shipment</c>'ı
    /// (bütün bağsız adaylar), iki sırada; ikisi aynı <c>ship</c> kilidini alır, önce giren kilidi tutarken öbürü bekler. <c>decide
    /// önce</c>: karar seçileni bağlar; attach'ın kümesi artık eşit değil: 409 <c>stale</c>, güncel küme yalnız öbür sipariş.
    /// <c>attach önce</c>: attach ikisini bağlar; kararın seçimi artık aday değil: 409 <c>stale</c>, kart değişmez. Tek dosya; sipariş
    /// iki dosyaya bağlanmaz.
    /// </summary>
    [Theory]
    [InlineData("decide önce")]
    [InlineData("attach önce")]
    public async Task Decide_ile_attach_iki_sira(string sira)
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var picked = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var other = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var card = await CardAsync(customer, 100m);
        await WarmUpDecideAsync(card);
        var proposed = Guid.NewGuid();
        var attachBody = _kit.AttachShipment(Guid.NewGuid(), customer, proposed, [picked, other]);
        Task<HttpResponseMessage>? rival = null;
        var (waited, doneWhileHeld) = (false, true);
        HttpResponseMessage decided, attach;

        if (sira == "decide önce")
        {
            BeforeSave(saving => Adds(saving, BankDecisionActions.ShipmentDecided), async saving =>
            {
                rival = Task.Run(() => _kit.SendAsync(attachBody));
                (waited, doneWhileHeld) = await WaitForLockAsync(rival);
                ProbeBeforeRelease(saving);
            });
            decided = await DecideAsync(card, "normal", 0, orders: [(picked.Id, picked.SyncVersion)]);
            rival.Should().NotBeNull();
            attach = await rival!;

            var result = await OkAsync(decided);
            result.State.Should().Be("bound");
            await ShouldBeConflictAsync(attach, "stale", "kararın bağı attach'ın kümesini değiştirdi");
            (await Kit.ProblemAsync(attach)).GetProperty("candidates").EnumerateArray()
                .Select(c => c.GetProperty("orderId").GetGuid()).Should().Equal([other.Id], "güncel küme yalnız seçilmeyen");
            (await _kit.OrderAsync(picked.Id)).ShipmentId.Should().Be(result.ShipmentId);
            (await _kit.OrderAsync(other.Id)).ShipmentId.Should().BeNull();
        }
        else
        {
            BeforeSave(LogsCommand, async saving =>
            {
                rival = Task.Run(() => DecideAsync(card, "normal", 0, orders: [(picked.Id, picked.SyncVersion)]));
                (waited, doneWhileHeld) = await WaitForLockAsync(rival);
                ProbeBeforeRelease(saving);
            });
            attach = await _kit.SendAsync(attachBody);
            rival.Should().NotBeNull();
            decided = await rival!;

            attach.StatusCode.Should().Be(HttpStatusCode.OK, await attach.Content.ReadAsStringAsync());
            await ShouldBeConflictAsync(decided, "stale", "seçilen sipariş artık aday değil");
            foreach (var order in new[] { picked, other })
                (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(proposed);
            (await RunnerSeed.LoadStepAsync(_kit, card)).Should().BeEquivalentTo(new
            {
                State = PaymentShipmentStepState.NeedsDecision, Version = 0, LastRequestId = (Guid?)null,
            }, "kart değişmez");
        }

        (await _kit.ShipmentsOfAsync(customer)).Should().ContainSingle($"{sira}: tek dosya");
        _factory.Release.StillWaiting.Should().BeTrue(
            $"{sira}: kaybeden kilit bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse($"{sira}: kaybeden önce girenin kilidi bırakılmadan bitmez");
        waited.Should().BeTrue($"{sira}: ikisi aynı ship kilidini ister");
    }

    /// <summary>
    /// Kart kararı ∥ aynı siparişi taşıyan başka bir ödemenin adımının koşucusu, iki sırada. Öbür adımın satırı kayıtlıdır ve ödemesinin
    /// o kapsamda tahsisi vardır: kalan ödemesinin istisnası yalnız kazananın satırına takılır. <c>decide önce</c>: kart siparişi kendi
    /// satırına (kart satırı, <c>RecordId</c> boş) bağlar; koşucu siparişi başka adımca bağlı bulur, kart satırı kalan ödemesi istisnasına
    /// girmez: <c>NeedsDecision(NothingToBind)</c>, düşen <c>boundelsewhere</c>. <c>koşucu önce</c>: koşucu bağlar; kararın seçimi aday
    /// değil: 409 <c>stale</c>, kart değişmez. Tek dosya.
    /// </summary>
    [Theory]
    [InlineData("decide önce")]
    [InlineData("koşucu önce")]
    public async Task Decide_ile_baska_adimin_kosucusu_iki_sira(string sira)
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(_kit, customer, session, [order], fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        var paid = await RunnerSeed.PaymentAsync(_kit, 100m);
        await RunnerSeed.AllocateAsync(_kit, paid, record, 100m, DateTimeOffset.UtcNow.AddHours(-2));
        var runnerStep = await RunnerSeed.StepAsync(_kit, paid, customer, [new(order.Id, 100m, record)]);
        var card = await CardAsync(customer, 100m);
        await WarmUpDecideAsync(card);
        Task<HttpResponseMessage>? decide = null;
        Task<StepRunOutcome>? runner = null;
        var (waited, doneWhileHeld) = (false, true);

        if (sira == "decide önce")
        {
            BeforeSave(saving => Adds(saving, BankDecisionActions.ShipmentDecided), async saving =>
            {
                runner = Task.Run(() => RunAsync(runnerStep));
                (waited, doneWhileHeld) = await WaitForLockAsync(runner);
                ProbeBeforeRelease(saving);
            });
            var result = await OkAsync(await DecideAsync(card, "normal", 0, orders: [(order.Id, order.SyncVersion)]));
            runner.Should().NotBeNull();

            (await runner!).Should().Be(StepRunOutcome.NeedsDecision);
            (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(result.ShipmentId);
            (await RunnerSeed.LoadStepAsync(_kit, card)).Orders.Should().ContainSingle()
                .Which.Should().BeEquivalentTo(new { OrderId = order.Id, RecordId = (Guid?)null, BoundShipmentId = result.ShipmentId },
                    "kart satırı kayıtsız");
            var lost = await RunnerSeed.LoadStepAsync(_kit, runnerStep);
            (lost.State, lost.Reason).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind),
                "kart satırı kalan ödemesi istisnasına girmez");
            RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(_kit, runnerStep)).Should()
                    .ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound).Subject).Dropped
                .Should().Equal(new Dictionary<string, int> { ["boundelsewhere"] = 1 });
        }
        else
        {
            BeforeSave(saving => WritesStep(saving, runnerStep), async saving =>
            {
                decide = Task.Run(() => DecideAsync(card, "normal", 0, orders: [(order.Id, order.SyncVersion)]));
                (waited, doneWhileHeld) = await WaitForLockAsync(decide);
                ProbeBeforeRelease(saving);
            });
            (await RunAsync(runnerStep)).Should().Be(StepRunOutcome.Bound);
            decide.Should().NotBeNull();

            await ShouldBeConflictAsync(await decide!, "stale", "koşucunun bağladığı sipariş aday değil");
            var unchanged = await RunnerSeed.LoadStepAsync(_kit, card);
            (unchanged.State, unchanged.Version, unchanged.Orders.Count).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, 0, 0), "kart değişmez");
            var file = (await _kit.OrderAsync(order.Id)).ShipmentId;
            file.Should().NotBeNull();
            (await RunnerSeed.LoadStepAsync(_kit, runnerStep)).Orders.Should().OnlyContain(r => r.BoundShipmentId == file);
        }

        (await _kit.ShipmentsOfAsync(customer)).Should().ContainSingle($"{sira}: tek dosya");
        _factory.Release.StillWaiting.Should().BeTrue(
            $"{sira}: kaybeden kilit bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse($"{sira}: kaybeden önce girenin kilidi bırakılmadan bitmez");
        waited.Should().BeTrue($"{sira}: ikisi aynı ship kilidini ister");
    }

    /// <summary>
    /// Kart kararı ∥ "Elle gir"in işaretli <c>attach-shipment</c>'ı (Karar 2: <c>subset: true</c>, yalnız seçileni bağlar). İşaretli attach
    /// kilidi tutarken karar bekler; attach yalnız kendi seçtiğini bağlar (yanıtın <c>changed</c>'i), kararın seçtiği sipariş aday kalır ve
    /// sürümü değişmez: karar 200, siparişi attach'ın açtığı (müşterinin en yeni türetilmiş açık) dosyaya bağlar. Hiçbirinin seçmediği
    /// sipariş bağsız kalır; tek dosya. İşaretsiz attach bütün adayları bağlar ve kararı 409'a düşürür (<c>Decide_ile_attach_iki_sira</c>).
    /// </summary>
    [Fact]
    public async Task Decide_ile_Elle_girin_isaretli_alt_kumesi()
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var decidedOrder = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var attached = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var untouched = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var card = await CardAsync(customer, 100m);
        await WarmUpDecideAsync(card);
        var proposed = Guid.NewGuid();
        Task<HttpResponseMessage>? decide = null;
        var (waited, doneWhileHeld) = (false, true);
        BeforeSave(LogsCommand, async saving =>
        {
            decide = Task.Run(() => DecideAsync(card, "normal", 0, orders: [(decidedOrder.Id, decidedOrder.SyncVersion)]));
            (waited, doneWhileHeld) = await WaitForLockAsync(decide);
            ProbeBeforeRelease(saving);
        });

        var attach = await _kit.SendAsync(_kit.Body(Guid.NewGuid(), "attach-shipment",
            new { customerId = customer, proposedShipmentId = proposed, subset = true }, [(attached.Id, attached.SyncVersion)]));

        attach.StatusCode.Should().Be(HttpStatusCode.OK, await attach.Content.ReadAsStringAsync());
        (await Kit.ReadAsync(attach)).Result.GetProperty("changed").EnumerateArray().Select(e => e.GetGuid())
            .Should().Equal([attached.Id], "işaretli attach yalnız seçileni bağlar");
        decide.Should().NotBeNull();
        var result = await OkAsync(await decide!);
        (result.State, result.ShipmentId).Should().Be(("bound", (Guid?)proposed), "karar attach'ın açtığı dosyaya bağlar");
        (await _kit.OrderAsync(decidedOrder.Id)).ShipmentId.Should().Be(proposed);
        (await _kit.OrderAsync(attached.Id)).ShipmentId.Should().Be(proposed);
        (await _kit.OrderAsync(untouched.Id)).ShipmentId.Should().BeNull("hiçbirinin seçmediği sipariş bağsız");
        (await _kit.ShipmentsOfAsync(customer)).Should().ContainSingle();
        _factory.Release.StillWaiting.Should().BeTrue("karar attach'ın kilidi bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse("karar attach'ın kilidi bırakılmadan bitmez");
        waited.Should().BeTrue("karar ve attach aynı ship kilidini ister");
    }

    /// <summary>
    /// IG kartında IG ve TT siparişinin seçimi (Karar 23, §4.6.6-3): karar yalnız kendi (IG) satırının <c>ship</c> kilidini alır, TT
    /// siparişini TT satırının bu ödemeye ait yeni adımına saklanan kararla yazar. (1) TT kilidi testin işleminde tutulurken karar biter:
    /// tek kilit. (2) TT koşucusu TT kilidiyle bağlar: TT'nin işaretli <c>attach-shipment</c>'ı kilidi tutarken koşucu bekler
    /// (<see cref="AppLockWaiterProbe"/>), attach commit edince koşucu TT siparişini attach'ın açtığı TT dosyasına bağlar. (3) Ödemenin
    /// TT satırında açık adımı varken IG kartında TT siparişi <c>blocked</c> gelir; seçilirse 409 <c>stale</c>, hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task IG_TT_seciminde_tek_kilit_TT_kosucusu_TT_kilidiyle()
    {
        await RcsiShouldBeOnAsync();
        var group = $"g-{Guid.NewGuid():N}";
        var ig = await CustomerAsync("instagram", group);
        var tt = await CustomerAsync("tiktok", group);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var igOrder = await RunnerSeed.OrderAsync(_kit, session, ig, 100m);
        var ttOrder = await RunnerSeed.OrderAsync(_kit, session, tt, 100m);
        var ttElse = await RunnerSeed.OrderAsync(_kit, session, tt, 100m);
        var payment = await RunnerSeed.PaymentAsync(_kit, 200m);
        var card = await RunnerSeed.StepAsync(_kit, payment, ig, [], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.OrderSetUnknown));
        await WarmUpDecideAsync(card);

        // (1) Tek kilit: TT kilidi tutulurken IG kartının kararı biter.
        ShippingDecideResultDto decided;
        await using (var holder = NewDb())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await SalesCommandLock.AcquireAsync(holder, SalesCommandLock.ShipmentResource(_kit.LicenseId, tt), TimeSpan.FromSeconds(5),
                CancellationToken.None);
            decided = await OkAsync(await DecideAsync(card, "normal", 0,
                orders: [(igOrder.Id, igOrder.SyncVersion), (ttOrder.Id, ttOrder.SyncVersion)]));
            await held.RollbackAsync();
        }
        decided.State.Should().Be("bound", "IG siparişi IG kilidiyle bağlandı");
        (await _kit.OrderAsync(igOrder.Id)).ShipmentId.Should().Be(decided.ShipmentId);
        var ttStep = (await StepsOfAsync(payment)).Should().ContainSingle(s => s.CustomerKey == tt).Subject;
        (ttStep.State, ttStep.Decision).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal),
            "TT siparişi TT satırının yeni adımına saklanan kararla");
        ttStep.Orders.Select(o => o.OrderId).Should().Equal([ttOrder.Id]);
        (await _kit.OrderAsync(ttOrder.Id)).ShipmentId.Should().BeNull("TT siparişini karar değil TT koşucusu bağlar");

        // (2) TT koşucusu TT kilidiyle: TT'nin işaretli attach'ı kilidi tutarken bekler.
        var ttFile = Guid.NewGuid();
        Task<StepRunOutcome>? runner = null;
        var (waited, doneWhileHeld) = (false, true);
        BeforeSave(LogsCommand, async saving =>
        {
            runner = Task.Run(() => RunAsync(ttStep.Id));
            (waited, doneWhileHeld) = await WaitForLockAsync(runner);
            ProbeBeforeRelease(saving);
        });
        var attach = await _kit.SendAsync(_kit.Body(Guid.NewGuid(), "attach-shipment",
            new { customerId = tt, proposedShipmentId = ttFile, subset = true }, [(ttElse.Id, ttElse.SyncVersion)]));
        attach.StatusCode.Should().Be(HttpStatusCode.OK, await attach.Content.ReadAsStringAsync());
        runner.Should().NotBeNull();
        (await runner!).Should().Be(StepRunOutcome.Bound);
        (await _kit.OrderAsync(ttOrder.Id)).ShipmentId.Should().Be(ttFile, "koşucu attach'ın commit ettiği TT dosyasına bağlar");
        (await _kit.OrderAsync(ttElse.Id)).ShipmentId.Should().Be(ttFile);
        _factory.Release.StillWaiting.Should().BeTrue("TT koşucusu TT kilidi bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse("TT koşucusu attach'ın TT kilidi bırakılmadan bitmez");
        waited.Should().BeTrue("TT koşucusu TT kilidini ister");

        // (3) Ödemenin TT satırında açık adım varken TT siparişi blocked; seçilirse 409.
        var nextPayment = await RunnerSeed.PaymentAsync(_kit, 200m);
        var nextCard = await RunnerSeed.StepAsync(_kit, nextPayment, ig, [],
            s => RunnerSeed.Ask(s, PaymentShipmentStepReason.OrderSetUnknown));
        await RunnerSeed.StepAsync(_kit, nextPayment, tt, []);
        var igNext = await RunnerSeed.OrderAsync(_kit, session, ig, 100m);
        var ttNext = await RunnerSeed.OrderAsync(_kit, session, tt, 100m);
        var candidates = await CandidatesAsync(nextCard);
        candidates.Orders.Single(o => o.Id == ttNext.Id).Blocked.Should().BeTrue("TT satırının bu ödemeye açık adımı var");
        candidates.Orders.Single(o => o.Id == igNext.Id).Blocked.Should().BeFalse();
        await ShouldBeConflictAsync(await DecideAsync(nextCard, "normal", 0,
                orders: [(igNext.Id, igNext.SyncVersion), (ttNext.Id, ttNext.SyncVersion)]),
            "stale", "blocked sipariş seçilemez");
        (await _kit.OrderAsync(igNext.Id)).ShipmentId.Should().BeNull("409'da hiçbir şey yazılmaz");
        (await RunnerSeed.LoadStepAsync(_kit, nextCard)).Version.Should().Be(0);
    }

    /// <summary>
    /// Aynı ödemenin iki kartı (IG ve YT satırları) eşzamanlı karar verir, ikisi de TT siparişi seçer: ikisi de TT satırının bu ödemeye
    /// ait yeni adımını yazar (Karar 23). Kilitleri ayrıdır (iki satır), hakem filtreli tekil <c>UX_PaymentShipmentSteps_Open</c>'dır:
    /// ikinci kararın kaydından hemen önce birincisi commit eder; ikincinin kaydı tekil indekse çarpar (2601,
    /// <see cref="SaveFailureLog"/>), yeniden denemesinde TT siparişi <c>blocked</c>: 409 <c>stale</c>. Ödemenin TT satırında tek açık
    /// adım; kaybedenin hiçbir yazımı kalmaz.
    /// </summary>
    [Fact]
    public async Task Iki_decide_ayni_satira_yeni_adim_2601_409_stale()
    {
        await RcsiShouldBeOnAsync();
        var group = $"g-{Guid.NewGuid():N}";
        var ig = await CustomerAsync("instagram", group);
        var yt = await CustomerAsync("youtube", group);
        var tt = await CustomerAsync("tiktok", group);
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var igOrder = await RunnerSeed.OrderAsync(_kit, session, ig, 100m);
        var ytOrder = await RunnerSeed.OrderAsync(_kit, session, yt, 100m);
        var ttFirst = await RunnerSeed.OrderAsync(_kit, session, tt, 100m);
        var ttSecond = await RunnerSeed.OrderAsync(_kit, session, tt, 100m);
        var payment = await RunnerSeed.PaymentAsync(_kit, 400m);
        var igCard = await RunnerSeed.StepAsync(_kit, payment, ig, [], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.OrderSetUnknown));
        var ytCard = await RunnerSeed.StepAsync(_kit, payment, yt, [], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.OrderSetUnknown));
        await WarmUpDecideAsync(ytCard);
        HttpResponseMessage? winner = null;
        BeforeSave(saving => Adds(saving, BankDecisionActions.ShipmentDecided), async () =>
            winner = await DecideAsync(ytCard, "normal", 0, orders: [(ytOrder.Id, ytOrder.SyncVersion), (ttSecond.Id, ttSecond.SyncVersion)]));

        var loser = await DecideAsync(igCard, "normal", 0, orders: [(igOrder.Id, igOrder.SyncVersion), (ttFirst.Id, ttFirst.SyncVersion)]);

        winner.Should().NotBeNull("kanca öbür kararı ilkinin kaydından önce koşturmalı");
        (await OkAsync(winner!)).State.Should().Be("bound");
        await ShouldBeConflictAsync(loser, "stale", "yeni adım tekile çarptı, yeniden denemede TT siparişi blocked");
        _factory.Failures.Numbers.Should().Contain(2601, "kaybedenin kaydı UX_PaymentShipmentSteps_Open'a çarptı");
        var ttSteps = (await StepsOfAsync(payment)).Where(s => s.CustomerKey == tt).ToList();
        ttSteps.Should().ContainSingle("ödemenin TT satırında tek açık adım")
            .Which.Orders.Select(o => o.OrderId).Should().Equal([ttSecond.Id]);
        (await _kit.OrderAsync(igOrder.Id)).ShipmentId.Should().BeNull("kaybedenin bağı geri alındı");
        (await RunnerSeed.LoadStepAsync(_kit, igCard)).Should().BeEquivalentTo(new
        {
            State = PaymentShipmentStepState.NeedsDecision, Version = 0, LastRequestId = (Guid?)null,
        }, "kaybedenin hiçbir yazımı kalmaz");
    }

    /// <summary>
    /// Onaydan sonraki iptal, <c>normal</c> karar ve geri alma (Karar 21 b, 23, §4.6.5; sözleşme ii). İki siparişli istek kuruşu
    /// kuruşuna ödenir ("Evet"), adım nedensiz doğar; adımın doğuşundan sonra bir sipariş iptal komutuyla iptal edilir (kalan −100:
    /// ödenmiş ürün iptal edildi). Koşucu kalanı bağlar, iptal soruyu doğurur: <c>BoundNeedsDecision(OrdersChanged)</c> (seçimsiz).
    /// <c>decide(normal)</c> dosyanın sürümüyle adımı <c>Bound</c> yapar. Onay geri alınınca koşucu adımın kurduğu bağı çözer, adım
    /// <c>Closed</c>; satırlar silinmez, hiçbiri <c>Excluded</c> değil (seçimsiz kararda <c>Excluded</c> yazılmaz).
    /// </summary>
    [Fact]
    public async Task OrdersChanged_normal_sonra_geri_alma_adimin_baglarini_cozer_satir_silinmez()
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var kept = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var cancelled = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(_kit, customer, session, [kept, cancelled], fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        var (tx, _, steps) = await ConfirmAsync(customer, 200m, record);
        var step = steps.Should().ContainSingle().Subject;
        (step.State, step.Reason).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null), "ön koşul");
        var cancel = await _kit.SendAsync(_kit.Cancel(Guid.NewGuid(), "customer", cancelled));
        cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        (await _kit.OrderAsync(cancelled.Id)).CancelSetAt.Should().BeAfter(step.CreatedAt, "ön koşul: iptal adımın doğuşundan sonra");

        (await RunAsync(step.Id)).Should().Be(StepRunOutcome.NeedsDecision);
        var asked = await RunnerSeed.LoadStepAsync(_kit, step.Id);
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            "ödenmiş ürün onaydan sonra iptal edildi (kalan −100)");
        var file = (await _kit.OrderAsync(kept.Id)).ShipmentId!.Value;
        await WarmUpDecideAsync(step.Id);

        var decided = await OkAsync(await DecideAsync(step.Id, "normal", asked.Version,
            shipmentVersion: (await _kit.ShipmentAsync(file)).Version));
        (decided.State, decided.ShipmentId).Should().Be(("bound", (Guid?)file));
        (await RevertTxAsync(tx)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        (await RunAsync(step.Id)).Should().Be(StepRunOutcome.Closed);

        var closed = await RunnerSeed.LoadStepAsync(_kit, step.Id);
        (closed.State, closed.Decision).Should().Be((PaymentShipmentStepState.Closed, (PaymentShipmentStepDecision?)null));
        closed.Orders.Select(o => (o.OrderId, o.Excluded)).Should().BeEquivalentTo(new[] { (kept.Id, false), (cancelled.Id, false) },
            "satır silinmez, seçimsiz kararda Excluded yok");
        (await _kit.OrderAsync(kept.Id)).ShipmentId.Should().BeNull("adımın kurduğu bağ çözüldü");
        (await RunnerSeed.EventsAsync(_kit, step.Id)).Select(e => e.Action).Should().Equal(
            BankDecisionActions.ShipmentBound, BankDecisionActions.ShipmentDecided, BankDecisionActions.ShipmentUnbound);
    }

    /// <summary>
    /// Canlı (devredilmemiş) siparişin sürümü yayın sahibinin push'uyla değişince kart kararı 409 almaz (§4.6.2: canlı siparişte yalnız
    /// üyelik ve bağsızlık; Karar 10): kart adayları okuduktan sonra sahip fiyatı düzeltir (sürüm + 1), karar eski sürümle gelir ve
    /// saklanır (<c>Waiting/SessionLive</c>). Saklanan seçim devirden önce düşerse (sahip siparişi iptal eder, sonra yayını kapatıp
    /// devreder) koşucu bağlanacak sipariş bulamaz: <c>NeedsDecision(NothingToBind)</c>, saklı karar düşer, düşen <c>cancelled</c>.
    /// </summary>
    [Fact]
    public async Task Canli_siparisin_surumu_pushla_degisince_decide_409_almaz_saklanan_secim_duserse_NothingToBind()
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Live);
        var order = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var card = await CardAsync(customer, 100m);
        var seen = (await CandidatesAsync(card)).Orders.Should().ContainSingle(o => o.Id == order.Id).Subject;
        (seen.Live, seen.Version).Should().Be((true, order.SyncVersion), "ön koşul: canlı aday");

        await PushOkAsync(order, item => item with { Price = 120m });
        (await _kit.OrderAsync(order.Id)).SyncVersion.Should().BeGreaterThan(seen.Version, "ön koşul: push sürümü ilerletti");

        var stored = await OkAsync(await DecideAsync(card, "normal", 0, orders: [(order.Id, seen.Version)]));
        (stored.State, stored.Reason, stored.Stored).Should().Be(("waiting", "sessionlive", true), "canlı siparişte sürüm istenmez");
        await PushOkAsync(await _kit.OrderAsync(order.Id),
            item => item with { CancelledAt = DateTimeOffset.UtcNow, CancelReason = "customer" });
        await CloseAsync(session);

        (await RunAsync(card)).Should().Be(StepRunOutcome.NeedsDecision);

        var step = await RunnerSeed.LoadStepAsync(_kit, card);
        (step.State, step.Reason, step.Decision).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind,
                (PaymentShipmentStepDecision?)null), "saklanan seçim düştü, saklı karar düşer");
        (await _kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull();
        RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(_kit, card)).Should()
                .ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound).Subject)
            .Should().BeEquivalentTo(new RunnerSeed.BoundDetails(null, 0, 0, new Dictionary<string, int> { ["cancelled"] = 1 }));
    }

    /// <summary>
    /// Başka PC'nin canlı yayınından seçilen siparişler (Karar 10, 21 b, 23; sözleşme ii): kart iki canlı siparişi seçer, karar saklanır
    /// (<c>Waiting/SessionLive</c>, satırlar kart satırı). Devirden önce yayın sahibi birini iptal eder (kartın kararından sonra), sonra
    /// yayını kapatıp devreder. Koşucu kalanı bağlar; iptal edilen kart satırı soruyu yeniden doğurur:
    /// <c>BoundNeedsDecision(OrdersChanged)</c>, bağlanan 1, düşen <c>cancelled</c> 1.
    /// </summary>
    [Fact]
    public async Task Baska_PCnin_canli_yayinindan_secilen_devirde_baglanir_devirden_once_iptalde_yeniden_sorulur()
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Live);
        var kept = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var cancelled = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var card = await CardAsync(customer, 200m);

        var stored = await OkAsync(await DecideAsync(card, "normal", 0,
            orders: [(kept.Id, kept.SyncVersion), (cancelled.Id, cancelled.SyncVersion)]));
        (stored.State, stored.Reason, stored.Stored).Should().Be(("waiting", "sessionlive", true));
        var decidedAt = (await RunnerSeed.EventsAsync(_kit, card)).Single(e => e.Action == BankDecisionActions.ShipmentDecided).CreatedAt;
        await PushOkAsync(cancelled, item => item with { CancelledAt = DateTimeOffset.UtcNow, CancelReason = "customer" });
        var cancelSetAt = (await _kit.OrderAsync(cancelled.Id)).CancelSetAt;
        (cancelSetAt is null || cancelSetAt > decidedAt).Should().BeTrue(
            "ön koşul: iptal kartın kararından sonra (damgasız iptal sonra sayılır)");
        await CloseAsync(session);

        (await RunAsync(card)).Should().Be(StepRunOutcome.NeedsDecision);

        var step = await RunnerSeed.LoadStepAsync(_kit, card);
        (step.State, step.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            "devirden önce iptal edilen kart satırı yeniden sorar");
        var file = (await _kit.OrderAsync(kept.Id)).ShipmentId;
        file.Should().NotBeNull("devirde bağlanır");
        (await _kit.OrderAsync(cancelled.Id)).ShipmentId.Should().BeNull();
        RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(_kit, card)).Should()
                .ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound).Subject)
            .Should().BeEquivalentTo(new RunnerSeed.BoundDetails(file, 1, 0, new Dictionary<string, int> { ["cancelled"] = 1 }));
    }

    // ── S1b'nin bıraktığı shipment-decision yarışı ───────────────────────────

    /// <summary>
    /// Kart kararı ∥ masaüstünün <c>shipment-decision</c>'ı aynı dosyada: komut <c>ship</c> kilidini tutarken karar (eşik kartı, dosyanın
    /// listedeki sürümüyle) bekler; komut dosyayı kargolar (sürüm + 1). Kararın kilit altındaki dosya yolu sürümü tutmaz: 409
    /// <c>stale</c>, adım değişmez, karar yazılmaz.
    /// </summary>
    [Fact]
    public async Task Decide_ile_shipment_decision_ayni_dosya()
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var stepId = await RunnerSeed.BoundStepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), customer, Guid.NewGuid(), [order],
            DateTimeOffset.UtcNow.AddHours(-1));
        var file = (await _kit.OrderAsync(order.Id)).ShipmentId!.Value;
        await _kit.WithDbAsync(async db =>
        {
            var step = await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId);
            (step.State, step.Reason, step.NextAttemptAt) =
                (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold, null);
            (await db.Shipments.SingleAsync(s => s.Id == file)).CumulativeAmount = 100m;
        });
        var before = await RunnerSeed.LoadStepAsync(_kit, stepId);
        var version = (await _kit.ShipmentAsync(file)).Version;
        await WarmUpDecideAsync(stepId);
        Task<HttpResponseMessage>? decide = null;
        var (waited, doneWhileHeld) = (false, true);
        BeforeSave(LogsCommand, async saving =>
        {
            decide = Task.Run(() => DecideAsync(stepId, "hold", before.Version, shipmentVersion: version));
            (waited, doneWhileHeld) = await WaitForLockAsync(decide);
            ProbeBeforeRelease(saving);
        });

        var command = await _kit.SendAsync(_kit.ShipmentDecision(Guid.NewGuid(), file, "ship-now", version));

        command.StatusCode.Should().Be(HttpStatusCode.OK, await command.Content.ReadAsStringAsync());
        decide.Should().NotBeNull();
        await ShouldBeConflictAsync(await decide!, "stale", "dosyanın sürümü kilit altında tutmaz");
        var shipped = await _kit.ShipmentAsync(file);
        shipped.Status.Should().Be(ShipmentStatus.Shipped, "komut kazandı");
        shipped.Version.Should().BeGreaterThan(version);
        (await RunnerSeed.LoadStepAsync(_kit, stepId)).Should().BeEquivalentTo(new
        {
            before.State, before.Reason, before.Version, Decision = (PaymentShipmentStepDecision?)null, LastRequestId = (Guid?)null,
        }, "kaybeden karar yazmaz");
        (await RunnerSeed.EventsAsync(_kit, stepId)).Should().BeEmpty();
        _factory.Release.StillWaiting.Should().BeTrue(
            "karar komutun kilidi bırakılmadan hemen önce hâlâ bekler: 409 zaman aşımından değil, kilit altındaki dosya yolundan");
        doneWhileHeld.Should().BeFalse("karar komutun kilidi bırakılmadan bitmez");
        waited.Should().BeTrue("karar ve shipment-decision aynı ship kilidini ister");
    }

    // ── Kontrolcü eki (E2): tahsis ile başka birimin geri alınması ─────────────

    /// <summary>
    /// Kontrolcü eki (E2; <c>ShortageTrackerTests.Tahsisin_bayat_okumasi_baska_birimin_geri_alinmasini_kacirmaz</c>'ın gerçek eşzamanlı
    /// hâli; Karar 19 "Version koşulsuz + 1"). Kişinin eski isteği (5×100 + 80) ve yeni isteği (100 + 80); ilk ödeme (100) ikisini seçer,
    /// <c>Shortage</c>; adım bağlıyken sorulur (geri almayla yeniden sorulan <c>BoundNeedsDecision(Shortage)</c> biçimi,
    /// <see cref="RunnerSeed.BindWhileAskingAsync"/>): ödemenin bekleyen bağı yoktur, kaldırma kararı yalnız düz okumaya dayanır (bağsız
    /// soran adımın kendi satırları bekleyen bağdır, öngörülü okuma da taze okur ve bayat düz okumayı örterdi). Eski birimi 480'lik ikinci
    /// "Evet" kapatır (yeni birim 180 eksik, soru sürer). Sonra yeni birimi kapatan 180'lik üçüncü "Evet" ∥ ikinci ödemenin geri alınması
    /// (eski birim 480 açılır), iki sırada. <c>geri alma önce</c>: "Evet" kişiyi işlemin başında okumuştur; tahsisin kaldırma kararı
    /// bekleyen adımı yüklemeden hemen önce geri alma commit eder (<see cref="ReadQueryHook"/>); karar jetondan sonraki taze okumayla
    /// verilir (eski birim 480): soru kalır. <c>Evet önce</c>: geri almanın kaydından hemen önce "Evet" commit eder ve soruyu kaldırır
    /// (iki birim de 0, adım <c>Bound</c>); geri almanın kaydı adımın jetonunda düşer, yeniden denemesi eski birimin büyüdüğünü görür ve
    /// yeniden sorar. İki sırada da son hâl son veriyle tutarlı: adım <c>BoundNeedsDecision(Shortage)</c> (eski birim 480 açık, yeni birim
    /// 0). 1205 çıkarsa yolun yeniden denemesi yakalar (<see cref="SaveFailureLog"/>), son hâl yine tutarlı.
    /// </summary>
    [Theory]
    [InlineData("geri alma önce")]
    [InlineData("Evet önce")]
    public async Task Evet_tahsisi_ile_baska_birimin_geri_alinmasi_iki_sira(string sira)
    {
        await RcsiShouldBeOnAsync();
        var customer = await CustomerAsync();
        var older = await RequestOfAsync(customer, count: 5, at: DateTimeOffset.UtcNow.AddHours(-6));
        var newer = await RequestOfAsync(customer, count: 1, at: DateTimeOffset.UtcNow.AddHours(-5));
        var asked = (await ConfirmAsync(customer, 100m, older, newer)).Steps.Should().ContainSingle().Subject;
        asked.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 100 < 580 + 180");
        await RunnerSeed.BindWhileAskingAsync(_kit, asked.Id);
        var closing = await ConfirmAsync(customer, 480m, older);
        (await RunnerSeed.RemainingAsync(_factory, _kit, customer, older)).Should().Be(0m, "ön koşul: ikinci Evet eski birimi kapattı");
        (await RunnerSeed.RemainingAsync(_factory, _kit, customer, newer)).Should().Be(180m, "ön koşul: yeni birim eksik");
        var before = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
        (before.State, before.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
            "ön koşul: bağlı adımın sorusu sürer");
        var third = await TransferAsync(180m, customer);
        var fired = false;

        if (sira == "geri alma önce")
        {
            BankRevertReply? reverted = null;
            _factory.Queries.Arm(IsAllocationLiftQuery, async () =>
            {
                fired = true;
                reverted = await RevertTxAsync(closing.Tx);
            });
            BankDecisionReply confirmed;
            try
            {
                confirmed = await ConfirmTxAsync(third, customer, [newer]);
            }
            finally
            {
                _factory.Queries.Disarm();
            }

            confirmed.Kind.Should().Be(BankDecisionReplyKind.Ok);
            reverted.Should().NotBeNull();
            reverted!.Kind.Should().Be(BankDecisionReplyKind.Ok);
        }
        else
        {
            BankDecisionReply? confirmed = null;
            BeforeSave(saving => Adds(saving, BankDecisionActions.Reverted), async () =>
            {
                fired = true;
                confirmed = await ConfirmTxAsync(third, customer, [newer]);
            });

            (await RevertTxAsync(closing.Tx)).Kind.Should().Be(BankDecisionReplyKind.Ok, sira);

            confirmed.Should().NotBeNull();
            confirmed!.Kind.Should().Be(BankDecisionReplyKind.Ok);
            (await ChangesAsync(asked.Id)).Select(c => c.Cause).Should().Contain(ShortageTracker.SettledCause,
                $"{sira}: Evet önce soruyu kaldırdı");
            _factory.Hook.ConcurrencyFailures.Should().BeGreaterThanOrEqualTo(1, "geri almanın kaydı adımın jetonunda düştü");
        }

        fired.Should().BeTrue($"{sira}: kanca rakibi koşturmalı");
        _factory.Failures.Numbers.Where(n => n != 1205).Should().BeEmpty(
            $"{sira}: düşen kayıt varsa yalnız kilitlenme kurbanıdır, yolun yeniden denemesi yakalar");
        (await RunnerSeed.RemainingAsync(_factory, _kit, customer, older)).Should().Be(480m, $"{sira}: geri alma eski birimi açtı");
        (await RunnerSeed.RemainingAsync(_factory, _kit, customer, newer)).Should().Be(0m, $"{sira}: üçüncü Evet yeni birimi kapattı");
        var after = await RunnerSeed.LoadStepAsync(_kit, asked.Id);
        (after.State, after.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
            $"{sira}: eski birim 480 açık; soru son veriyle tutarlı");
        after.Version.Should().BeGreaterThan(before.Version, $"{sira}: geri alma jetonu koşulsuz artırır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary><c>ShipmentStepChanged</c> olayının ayrıntısı: önceki ve yeni hâl ve neden, değişimin nedeni.</summary>
    private sealed record StepChange(string FromState, string? FromReason, string State, string? Reason, string Cause);

    /// <summary>Önkoşul: karar okumaları satır sürümlüdür (prod'da RCSI açık); kapalı veritabanında yarışlar bir şey kanıtlamaz.</summary>
    private async Task RcsiShouldBeOnAsync() =>
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık (prod gibi)");

    /// <summary>Kitin lisansı <c>enabled</c> (soru bayrağı, <c>Since</c> üç gün önce, doğrulanmış bağlantı: "Evet" yazar, banka lisansı);
    /// bugünkü kargo ayarı eşik 1000, ücret 80; satış senkronu mod On.</summary>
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

    /// <summary>Müşteri projeksiyonu (kaydeder); "N" Id'si (adımın ve siparişin müşteri anahtarı biçimi). Kullanıcı adı üretilir.</summary>
    private async Task<string> CustomerAsync(string platform = "instagram", string? group = null)
    {
        var id = Guid.NewGuid();
        await _kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = _kit.LicenseId, Platform = platform, Username = $"alici_{Guid.NewGuid():N}", GroupId = group,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        return id.ToString("N");
    }

    /// <summary>Seçimli kart: kendi ödemesinin <c>NeedsDecision(OrderSetUnknown)</c> adımı, satırsız (jeton 0).</summary>
    private async Task<Guid> CardAsync(string customer, decimal amount) =>
        await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, amount), customer, [],
            s => RunnerSeed.Ask(s, PaymentShipmentStepReason.OrderSetUnknown));

    /// <summary>500 + 80'lik isteğe (beş 100'lük sipariş) 500'lük "Evet": bağsız <c>NeedsDecision(Shortage)</c> adımı (ön koşul).</summary>
    private async Task<(string Customer, Guid Record, PaymentShipmentStep Asked)> ShortageAsync()
    {
        var customer = await CustomerAsync();
        var record = await RequestOfAsync(customer, count: 5, at: DateTimeOffset.UtcNow.AddHours(-5));
        var asked = (await ConfirmAsync(customer, 500m, record)).Steps.Should().ContainSingle().Subject;
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage),
            "ön koşul: 500 < 580");
        return (customer, record, asked);
    }

    /// <summary>Devredilmiş yeni bir yayında <paramref name="count"/> 100'lük sipariş ve onları 80 kargoyla isteyen kira kaydı
    /// (<see cref="RunnerSeed.RequestAsync"/>).</summary>
    private async Task<Guid> RequestOfAsync(string customer, int count, DateTimeOffset at)
    {
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new List<Order>();
        for (var i = 0; i < count; i++) orders.Add(await RunnerSeed.OrderAsync(_kit, session, customer, 100m));
        return await RunnerSeed.RequestAsync(_kit, customer, session, orders, fee: 80m, at);
    }

    /// <summary>"Evet": havale ve <c>Awaiting</c> satırı (öneri müşteri), karar servisinden (DI; sahip, panel), kayıtlar bugünkü
    /// sürümleriyle; hareket, ödeme ve doğan adımlar (müşteri satırına göre).</summary>
    private async Task<(Guid Tx, Guid Payment, IReadOnlyList<PaymentShipmentStep> Steps)> ConfirmAsync(string customer, decimal amount,
        params Guid[] records)
    {
        var tx = await TransferAsync(amount, customer);
        (await ConfirmTxAsync(tx, customer, records)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet");
        var payment = await _kit.ReadDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == tx).Select(p => p.Id).SingleAsync());
        return (tx, payment, await StepsOfAsync(payment));
    }

    /// <summary>Karar servisinin "Evet"i (DI'ın yeni kapsamı; sahip, panel): revizyon 1, kayıtlar okuma anındaki sürümleriyle.</summary>
    private async Task<BankDecisionReply> ConfirmTxAsync(Guid tx, string customer, IReadOnlyCollection<Guid> records)
    {
        var ids = records.ToList();
        var versions = await _kit.ReadDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Version));
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(_kit.LicenseId, tx,
            new BankConfirmInput(Guid.ParseExact(customer, "N"), Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null,
                ReceiptStatus: null, Requests: ids.Select(r => new RecordToken(r, versions[r])).ToList()),
            OwnerAtPanel, _kit.CustomerId, DataDestruction.AdminActor, CancellationToken.None);
    }

    /// <summary>Karar servisinin geri alması (DI'ın yeni kapsamı; sahip, panel, yanlış müşteri; "Evet"ten sonra revizyon 2).</summary>
    private async Task<BankRevertReply> RevertTxAsync(Guid tx)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().RevertAsync(_kit.LicenseId, tx,
            BankRevertReason.WrongCustomer, revision: 2, Guid.NewGuid(), OwnerAtPanel, DataDestruction.AdminActor, CancellationToken.None);
    }

    /// <summary>Gelen havale ve <c>Awaiting</c> satırı (revizyon 1, ad katmanında öneri: müşteri); hareketin Id'si.</summary>
    private async Task<Guid> TransferAsync(decimal amount, string customer)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = $"EFT {Guid.NewGuid():N}", TransactionCode = "FT", FetchedAt = at,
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

    /// <summary>Ödemenin adımları, satırlarıyla, müşteri satırı sırasıyla.</summary>
    private Task<List<PaymentShipmentStep>> StepsOfAsync(Guid payment) =>
        _kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .Where(s => s.PaymentId == payment).OrderBy(s => s.CustomerKey).ToListAsync());

    /// <summary>Koşucuyu DI'ın yeni bir kapsamından çözüp adımı koşturur (işin ve tetiğin yaptığı gibi).</summary>
    private async Task<StepRunOutcome> RunAsync(Guid stepId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    /// <summary>Kartın kararı uçtan, WPF User-Agent'ıyla (sahip); istek kimliği üretilir, verilmeyen alan <c>null</c> gider.</summary>
    private async Task<HttpResponseMessage> DecideAsync(Guid stepId, string decision, int stepVersion, int? shipmentVersion = null,
        IReadOnlyList<(Guid Id, int Version)>? orders = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["decision"] = decision,
            ["stepVersion"] = stepVersion,
            ["shipmentVersion"] = shipmentVersion,
            ["requestId"] = Guid.NewGuid(),
            ["orderIds"] = orders?.Select(o => new { id = o.Id, version = o.Version }).ToList(),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{stepId}/decide") { Content = JsonContent.Create(body) };
        request.Headers.UserAgent.ParseAdd(DecideUserAgent);
        return await _kit.Client.SendAsync(request);
    }

    /// <summary>Isınma turu (<c>PanelBankTransferConfirmConcurrencyTests.Iki_PCden_ayni_anda_Evet_tek_odeme</c>'nin deseni): jetonu tutmayan
    /// karar 409 <c>stale</c> alır, yazmaz; kararın istek hattı ısınır, yarışta kilitte bekleyecek rakip soğuk hattı beklemez.</summary>
    private async Task WarmUpDecideAsync(Guid stepId) =>
        await ShouldBeConflictAsync(await DecideAsync(stepId, "normal", stepVersion: 99, orders: []), "stale",
            "ısınma turu: jetonu tutmayan karar yazmaz");

    /// <summary>Sipariş seçme kartının adayları (uçtan).</summary>
    private async Task<ShippingCandidatesDto> CandidatesAsync(Guid stepId)
    {
        var resp = await _kit.Client.GetAsync($"{Route}/{stepId}/candidates");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<ShippingCandidatesDto>(Web))!;
    }

    /// <summary>Yayın sahibinin (PC-A) v2 push'u, siparişin bugünkü satırından (<c>baseVersion</c> onun sürümü); 200 beklenir.</summary>
    private async Task PushOkAsync(Order order, Func<Item, Item> change)
    {
        var item = change(new Item(
            Id: order.Id, SessionId: order.SessionId, CustomerId: order.CustomerId, Platform: order.Platform, Username: order.Username,
            DisplayName: order.DisplayName, MessageText: order.MessageText, Code: order.Code, Price: order.Price, AddedAt: order.AddedAt,
            PrintedAt: order.PrintedAt, CancelledAt: order.CancelledAt, CancelReason: order.CancelReason,
            IsShippingFee: order.IsShippingFee, IsBackupPromoted: order.IsBackupPromoted, IsTentativeBackup: order.IsTentativeBackup,
            BaseVersion: order.SyncVersion));
        var resp = await _kit.SendToAsync($"/api/v1/licenses/{_kit.LicenseId}/orders/sync", new
        {
            orders = new[] { item }, format = 2, replicaId = _kit.OwnerReplicaId, protocol = 2, seenMode = 1,
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Yayın sahibinin kapanışı ve devri (<c>sessions/sync</c>, etiket kuyruğu boş).</summary>
    private async Task CloseAsync(Guid session)
    {
        var resp = await _kit.SendToAsync(_kit.SessionsUrl, _kit.OwnerClose(session, DateTimeOffset.UtcNow, release: true));
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await _kit.SessionAsync(session)).ReleasedAt.Should().NotBeNull("ön koşul: yayın devredildi");
    }

    /// <summary>Müşteri birleşmesi, ayrı bağlamda ve kendi işleminde (birleştirme işinin ve müşteri senkronunun çekirdeği): kopyanın
    /// projeksiyonu asıl kayda yönlenir, siparişleri ve dosyaları asıl kayda taşınır (<see cref="CustomerIdentityMerger"/>).</summary>
    private async Task MergeAsync(string copy, string canonical)
    {
        await using var db = NewDb();
        await using var tx = await db.Database.BeginTransactionAsync();
        var (from, to) = (Guid.ParseExact(copy, "N"), Guid.ParseExact(canonical, "N"));
        var row = await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == _kit.LicenseId && p.Id == from);
        row.MergedIntoId = to;
        (await new CustomerIdentityMerger(db).RepointReferencesAsync(_kit.LicenseId, from, to, CancellationToken.None)).Orders
            .Should().BeGreaterThan(0, "ön koşul: kopyanın siparişleri taşınır");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>Adımın <c>ShipmentStepChanged</c> olayları, yazılış sırasıyla.</summary>
    private async Task<List<StepChange>> ChangesAsync(Guid stepId) =>
        (await RunnerSeed.EventsAsync(_kit, stepId))
        .Where(e => e.Action == BankDecisionActions.ShipmentStepChanged)
        .Select(e => JsonSerializer.Deserialize<StepChange>(e.DetailsJson!, Web)!)
        .ToList();

    /// <summary>
    /// Kayıttan hemen önce bir kez, koşulu tutan ilk kayıtta (<see cref="RaceSaveHook.Once(Func{DbContext, Task})"/>): tutmayan kayıtta kanca
    /// yeniden kurulur; isteğin kalp atışı ya da başka bir ön kayıt onu tüketmez. Kanca gövdesi sürerken başka kayıt onu tetiklemez.
    /// </summary>
    private void BeforeSave(Func<DbContext, bool> when, Func<Task> action) => BeforeSave(when, _ => action());

    /// <summary><see cref="BeforeSave(Func{DbContext, bool}, Func{Task})"/>; eylem kaydedilmekte olan bağlamı görür: kilidi tutan
    /// işlemin bağlamıdır (<see cref="ProbeBeforeRelease"/>).</summary>
    private void BeforeSave(Func<DbContext, bool> when, Func<DbContext, Task> action) =>
        _factory.Hook.Once(async saving =>
        {
            if (when(saving)) await action(saving);
            else BeforeSave(when, action);
        });

    /// <summary>Rakip kilitte bekliyor mu (<see cref="AppLockWaiterProbe"/>) ve görüldüğü anda bitmiş mi (kilidi tutan bırakmadan
    /// bitmemeli).</summary>
    private async Task<(bool Waited, bool DoneWhileHeld)> WaitForLockAsync(Task rival)
    {
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        return (waited, rival.IsCompleted);
    }

    /// <summary>Kanca gövdesinden (kontrolcü eki d): kilit kancanın dönüşünde değil, tutan işlemin commit'inde bırakılır; o commit'ten
    /// hemen önce rakibin hâlâ kilitte beklediği yoklanır (<see cref="LockReleaseProbe"/>, sonuç
    /// <c>_factory.Release.StillWaiting</c>).</summary>
    /// <param name="holder">Kancayı tetikleyen kaydın bağlamı: kilidi tutan işlemin bağlamı.</param>
    private void ProbeBeforeRelease(DbContext holder) => _factory.Release.Arm(holder, _connStr, WaitLimit);

    /// <summary>Kaydedilmekte olan bağlamda verilen adlı olay ekleniyor mu: kancanın hangi kayıtta tetiklendiğini belirler.</summary>
    private static bool Adds(DbContext saving, string action) =>
        saving.ChangeTracker.Entries<BankDecisionEvent>().Any(e => e.State == EntityState.Added && e.Entity.Action == action);

    /// <summary>Kaydedilmekte olan bağlam satış komutunun günlük satırını ekliyor mu (komutun asıl kaydı; kalp atışı değil).</summary>
    private static bool LogsCommand(DbContext saving) =>
        saving.ChangeTracker.Entries<SalesCommandLog>().Any(e => e.State == EntityState.Added);

    /// <summary>Kaydedilmekte olan bağlam verilen adımı yazıyor mu (koşucunun kaydı).</summary>
    private static bool WritesStep(DbContext saving, Guid stepId) =>
        saving.ChangeTracker.Entries<PaymentShipmentStep>().Any(e => e.Entity.Id == stepId && e.State == EntityState.Modified);

    /// <summary>Tahsisin kaldırma kararının bekleyen adım okuması (<see cref="ShortageTracker.LiftOnAllocationAsync"/>): başka ödemelerin
    /// <c>Shortage</c> soran adımları.</summary>
    private static bool IsAllocationLiftQuery(string sql) =>
        sql.Contains("FROM [PaymentShipmentSteps]", StringComparison.Ordinal)
        && sql.Contains("N'Shortage'", StringComparison.Ordinal)
        && sql.Contains("[PaymentId] <>", StringComparison.Ordinal);

    private static async Task<ShippingDecideResultDto> OkAsync(HttpResponseMessage resp)
    {
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<ShippingDecideResultDto>(body, Web)!;
    }

    /// <summary>409 ve beklenen başlık.</summary>
    private static async Task ShouldBeConflictAsync(HttpResponseMessage response, string title, string because)
    {
        var json = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because}: {json}");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{because}: {json}");
    }

    /// <summary>Fabrikanın kancalarından bağımsız bağlam (birleştirme ve tutulan kilit).</summary>
    private LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr).Options);

    /// <summary><see cref="RelationalApiFactory"/> + ortak yarış kancaları (<c>DecisionApiFactory</c>'nin deseni): kayıttan hemen önce
    /// rakip (<see cref="RaceSaveHook"/>), verilen komuttan hemen önce rakip (<see cref="ReadQueryHook"/>), düşen kayıtların SQL
    /// numaraları (<see cref="SaveFailureLog"/>) ve kilidi tutan işlemin commit'inden hemen önceki yoklama
    /// (<see cref="LockReleaseProbe"/>); satış senkronunun ve banka kapısının (<c>attach-shipment</c>, Karar 3) alt sürümü kitin
    /// User-Agent'ına ayarlı. Uygulamanın her bağlamına bağlanır; kurulmamışken şeffaftır.</summary>
    private sealed class RaceFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public RaceSaveHook Hook { get; } = new();

        public ReadQueryHook Queries { get; } = new();

        public SaveFailureLog Failures { get; } = new();

        public LockReleaseProbe Release { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["OrderDeck:Bank:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(Hook, Queries, Failures, Release);
    }
}
