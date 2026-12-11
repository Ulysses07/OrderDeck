using System.Data.Common;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Geri almanın (<c>BankPaymentDecisionService.RevertAsync</c>; banka havalesi spec'i 2026-10-10 §11.2, §5.3, §4.4, §4.6.3; S3b planı
/// Görev 12, Karar 13, Review Focus 1 ve 3) yarışları ve şema kısıtları GERÇEK SQL Server'da, RCSI açık: InMemory işlem, satır kilidi,
/// uygulama kilidi ve tekil indeks uygulamaz. (1) Geri alma ile aynı kişi×kapsamdaki "Evet" kayıt jetonunda çarpışır: "Evet"in okuduğu
/// sürümü geri alma artırır, "Evet" bayat ekranla tahsis yazamaz (409 <c>stale</c>), tek kazanan. (2) Aynı revizyonla iki eşzamanlı
/// geri almadan biri yazar; öbürü kazananın kilidinde commit'i bekler, yeniden denemede satırı kararlı bulur: 409
/// <c>already-decided</c>, tek olay (bekleme noktası sınanmaz). (3) Geri alma ile dekont onayının "Aynı ödeme"si banka ödemesinin
/// satırında <c>UPDLOCK</c>'la sıralanır, iki sırada da dekont dayanaksız <c>Rejected</c> kalmaz: "Aynı" önce ⇒ geri alma onun
/// kilidinde bekler, "Aynı ödeme" olaylarını commit'ten sonra okur ve dekontu açar (geri almanın <c>UPDLOCK</c>'unu bu sıra
/// kanıtlar); geri alma önce ⇒ "Aynı" 409 <c>stale</c>.
/// (4) Geri alınan "Evet" dekontunun adımı <c>Reverting</c>'te beklerken aynı dekonta yeniden "Evet" yeni adım yazar (filtreli tekil
/// <c>UX_PaymentShipmentSteps_Open</c>); tetiğin işi yalnız yeni adımla koşsa da koşucu önce eski adımı işler, bağ yeni adıma geçer
/// (S3d planı Görev 8). (5) Geri almadan sonra başka müşteriye onayın banka satırı <c>bank:{tx:N}:2</c> gerçek tekil
/// indeksten geçer. (6) Geri alınmış havale dekont onayıyla kapanmaz (bağdaştırıcı karar katmanındaki hareketi aday saymaz;
/// <see cref="PanelBankTransferDecisionConcurrencyTests"/>'in "Hayır" ikizi). (7) Geri alma ile saklama işinin 180. gün silmesi
/// (S3b planı Görev 13, Karar 15), iki sırada: silme önce ⇒ ilk deneme jetonda düşer, ikinci deneme hareketsiz ödeme yolunda; geri
/// alma önce ⇒ silme jetonda düşer, sonraki koşu siler. (8) Silme iskeletin hareket okumasından sonra, geri almanın satır okumasından
/// önce commit ederse ilk deneme satırı da hareketi de bulamaz, yeniden denenir; ikinci deneme hareketsiz ödeme yolunda. Son inceleme
/// bulgusu: (9) geri alma ödemelerin <c>UpdatedAt</c>'ini kilit beklemesinden sonra, kayıt anında damgalar (WPF'in ters senkron
/// imleci). Yarışlar sıraya dayanır (<see cref="RaceSaveHook"/>, <see cref="ReadQueryHook"/>, commit kancası), bekleme
/// <see cref="BlockedRequestProbe"/> ile; sabit süre yok, sonuç önce, bekleme en sonda iddia edilir. Değerler üretilir. Testcontainers
/// kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelBankTransferRevertConcurrencyTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
    private static readonly BankActor OwnerApproving = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.ReceiptApproval);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;
    private RelationalApiFactory _factory = null!;

    /// <summary>Geçerli banka anahtarı (32 bayttan uzun), üretilir: bayraklı ve bağlantılı lisans <c>enabled</c> olur.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    public PanelBankTransferRevertConcurrencyTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new RelationalApiFactory(_connStr);
        // Sunucu açılışı göçleri uygular; doğrudan bağlamlar aynı şemayı kullanır.
        _ = _factory.Services;
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>(1) Review Focus 1 (aynı borca çift tahsis yok): kişinin 300'lük kaydının 100'ü bir "Evet"le ödendi; aynı kayda 300'lük
    /// ikinci "Evet" kaydın okuduğu sürümüyle (2) yazmak üzereyken ilk onay geri alınır (kapsam jetonu 3). "Evet"in kaydı kayıt
    /// jetonunda düşer, yeniden denemesi seçilen kaydın sürümünü değişmiş bulur: 409 <c>stale</c>, banka satırı, tahsis ve olay yok.
    /// Kayıtta etkin tahsis kalmaz (kalan 300; bayat kalanla 200 yazılıp 100 kaybolmadı). Geri alma tek kazanan.</summary>
    [Fact]
    public async Task Geri_alma_ile_Evet_ayni_kisi_kapsaminda_tek_kazanan()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var stream = await AddStreamAsync(s.LicenseId, now.AddHours(-8));
        var record = await AddLeaseAsync(s.LicenseId, s.Customer, stream,
            [await AddOrderAsync(s.LicenseId, s.Customer, stream, 300m)], now.AddHours(-7));
        var first = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 100m, s.Customer);
        var second = await AddAwaitingAsync(s.LicenseId, now.AddHours(-2), 300m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, first, s.Customer, requests: [new RecordToken(record, 1)])).Kind
                .Should().Be(BankDecisionReplyKind.Ok, "ön koşul: kaydın 100'ü ödendi");
        (await VersionAsync(record)).Should().Be(2, "ön koşul");
        var firstPayment = (await BankPaymentsOfAsync(first.Id)).Single();
        var hook = new RaceSaveHook();
        BankRevertReply? reverted = null;
        hook.Once(async () =>
        {
            await using var db = NewDb();
            reverted = await RevertAsync(db, s, first, revision: 2);
        });

        BankDecisionReply confirmed;
        await using (var confirming = NewDb(hook))
            confirmed = await ConfirmAsync(confirming, s, second, s.Customer, requests: [new RecordToken(record, 2)]);

        reverted.Should().NotBeNull("kanca Evet'in kaydında tetiklenmeli");
        reverted!.Kind.Should().Be(BankDecisionReplyKind.Ok, "geri alma kazandı");
        confirmed.Kind.Should().Be(BankDecisionReplyKind.Stale, "Evet'in okuduğu kayıt sürümü değişti: bayat ekran tahsis yazmaz");
        hook.ConcurrencyFailures.Should().Be(1, "Evet'in kaydı kayıt jetonunda düştü");
        (await BankPaymentsOfAsync(second.Id)).Should().BeEmpty("kaybeden Evet ödeme yazmaz");
        (await TransferEventsAsync(second.Id)).Should().BeEmpty();
        (await RowAsync(second.Id)).Should().BeEquivalentTo(new { Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1 });
        var allocations = await RecordAllocationsAsync(record);
        allocations.Where(a => a.ReversedAt is null).Should().BeEmpty("geri alınan tahsis dışında etkin tahsis yok");
        allocations.Should().ContainSingle().Which.PaymentId.Should().Be(firstPayment.Id);
        (await VersionAsync(record)).Should().Be(3, "jetonu yalnız geri alma artırdı");
    }

    /// <summary>(2) Aynı revizyonla iki eşzamanlı geri alma (iki PC): ilki yazar ve commit'i tutulur; ikincisi satırı (RCSI'da eski
    /// sürümüyle, onaylı) okur ve ilkinin kilidinde bekler. İlki commit edince ikincinin denemesi çakışmayla düşer, temiz izleyiciyle
    /// yeniden kurulur, taze satır revizyonu tutmaz: 409 <c>already-decided</c> (<c>unmatched</c>, 3). Tek <c>Reverted</c> olayı;
    /// ödeme bir kez reddedildi, adım ve tahsis bir kez geri alındı. Bekleme noktası sınanmaz: <see cref="BlockedRequestProbe"/> yalnız
    /// kazananın oturumunda beklendiğini görür. Bugün kaybeden banka ödemesinin <c>UPDLOCK</c>'lu okumasında bekler; kilit kalksa
    /// kaydın ilk UPDATE'inde bekler, jetonda düşer ve bu testin iddiaları yine tutardı. Geri almanın <c>UPDLOCK</c>'unun kanıtı
    /// <see cref="Geri_alma_ile_Ayni_odeme_sirali"/>'nin <c>ayni-once</c> sırasıdır.</summary>
    [Fact]
    public async Task Iki_eszamanli_geri_almadan_biri_200_oburu_already_decided()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var stream = await AddStreamAsync(s.LicenseId, now.AddHours(-8));
        var record = await AddLeaseAsync(s.LicenseId, s.Customer, stream,
            [await AddOrderAsync(s.LicenseId, s.Customer, stream, 450m)], now.AddHours(-7));
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-2), 450m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer, requests: [new RecordToken(record, 1)])).Kind
                .Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        var payment = (await BankPaymentsOfAsync(tx.Id)).Single();
        var stepBefore = (await StepsAsync(payment.Id)).Single();
        var pause = new CommitPause();
        Task<BankRevertReply>? winner = null;
        Task<BankRevertReply>? loser = null;
        bool waited;
        try
        {
            winner = Task.Run(async () =>
            {
                await using var db = NewDb(pause);
                return await RevertAsync(db, s, tx, revision: 2);
            });
            var session = await pause.Paused.WaitAsync(WaitLimit);
            loser = Task.Run(async () =>
            {
                await using var db = NewDb();
                return await RevertAsync(db, s, tx, revision: 2);
            });
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, loser, WaitLimit);
        }
        finally
        {
            pause.Release();
        }
        var first = await winner!.WaitAsync(WaitLimit);
        var second = await loser!.WaitAsync(WaitLimit);

        first.Kind.Should().Be(BankDecisionReplyKind.Ok);
        (second.Kind, second.Decision, second.DecisionRevision).Should().Be(
            (BankDecisionReplyKind.AlreadyDecided, (PaymentMatchDecision?)PaymentMatchDecision.Unmatched, (int?)3),
            "kaybeden kazananın commit'ini bekledi, yeniden denemede satırı kararlı buldu");
        (await TransferEventsAsync(tx.Id)).Count(e => e.Action == BankDecisionActions.Reverted).Should().Be(1, "tek olay");
        (await PaymentAsync(payment.Id)).Status.Should().Be(PaymentStatus.Rejected);
        (await StepsAsync(payment.Id)).Single().Version.Should().Be(stepBefore.Version + 1, "adım bir kez geri alındı");
        (await RecordAllocationsAsync(record)).Should().ContainSingle().Which.ReversedAt.Should().NotBeNull();
        (await VersionAsync(record)).Should().Be(3, "kapsam jetonu bir kez arttı");
        waited.Should().BeTrue("kaybeden kazananın kilidinde bekledi");
    }

    /// <summary>(3) Geri alma ile "Aynı ödeme" aynı banka ödemesinde sıralanır (Karar 11 d ve 13; Review Focus 3). <c>ayni-once</c>:
    /// dekont onayının "Aynı"sı banka ödemesini <c>UPDLOCK</c>'la okudu, dekontu reddetti, olayı yazdı, commit'i tutuluyor; geri alma
    /// aynı satırı aynı kilitle okurken onda bekler ve "Aynı ödeme" olaylarını commit'ten sonra okur: dekont açılır (<c>Pending</c>),
    /// dayanaksız <c>Rejected</c> kalmaz. <c>geri-alma-once</c>: geri alma banka ödemesini reddetti, commit'i tutuluyor; "Aynı"nın
    /// aday araması (kilitli okuma) onda bekler, commit'ten sonra ödemeyi aday görmez: 409 <c>stale</c>, dekont bekler, olay yok.</summary>
    [Theory]
    [InlineData("ayni-once")]
    [InlineData("geri-alma-once")]
    public async Task Geri_alma_ile_Ayni_odeme_sirali(string sira)
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 450m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: banka ödemesi");
        var bank = (await BankPaymentsOfAsync(tx.Id)).Single();
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, PaymentStatus.Pending, 450m, now.AddHours(-2));
        var pause = new CommitPause();
        Task<ReceiptApprovalResult>? approve = null;
        Task<BankRevertReply>? revert = null;
        var choice = new ReceiptBankChoice(Same: true, BankPaymentIds: [bank.Id]);
        bool waited;
        try
        {
            if (sira == "ayni-once")
            {
                approve = Task.Run(async () =>
                {
                    await using var db = NewDb(pause);
                    return await ApproveAsync(db, s, receipt.Id, choice);
                });
                var session = await pause.Paused.WaitAsync(WaitLimit);
                revert = Task.Run(async () =>
                {
                    await using var db = NewDb();
                    return await RevertAsync(db, s, tx, revision: 2);
                });
                waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, revert, WaitLimit);
            }
            else
            {
                revert = Task.Run(async () =>
                {
                    await using var db = NewDb(pause);
                    return await RevertAsync(db, s, tx, revision: 2);
                });
                var session = await pause.Paused.WaitAsync(WaitLimit);
                approve = Task.Run(async () =>
                {
                    await using var db = NewDb();
                    return await ApproveAsync(db, s, receipt.Id, choice);
                });
                waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, approve, WaitLimit);
            }
        }
        finally
        {
            pause.Release();
        }
        var reverted = await revert!.WaitAsync(WaitLimit);
        var approved = await approve!.WaitAsync(WaitLimit);

        reverted.Kind.Should().Be(BankDecisionReplyKind.Ok, sira);
        (await PaymentAsync(bank.Id)).Status.Should().Be(PaymentStatus.Rejected, sira);
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Pending, $"{sira}: dekont dayanaksız Rejected kalmaz");
        var revertedEvent = (await TransferEventsAsync(tx.Id)).Single(e => e.Action == BankDecisionActions.Reverted);
        if (sira == "ayni-once")
        {
            approved.Outcome.Should().Be(PaymentDecisionOutcome.SameAsBank, "ön koşul: Aynı ödeme yazıldı");
            (await SameAsBankEventsAsync(bank.Id)).Should().ContainSingle().Which.PaymentId.Should().Be(receipt.Id);
            revertedEvent.DetailsJson.Should().Contain(receipt.Id.ToString(), "geri alma Aynı'nın olayını commit'ten sonra okudu");
            waited.Should().BeTrue("geri almanın kilitli okuması Aynı'nın UPDLOCK'unda bekledi");
        }
        else
        {
            approved.Outcome.Should().Be(PaymentDecisionOutcome.Conflict, "geri alınmış ödemeye Aynı denmez: 409 stale");
            (await SameAsBankEventsAsync(bank.Id)).Should().BeEmpty("olay yazılmaz");
            waited.Should().BeTrue("Aynı'nın aday araması geri almanın satır kilidinde bekledi");
        }
    }

    /// <summary>(4) Geri alınan "Evet" dekontunun adımı <c>Reverting</c>'te beklerken aynı dekonta yeniden "Bu dekontu onayla": aynı ödeme
    /// ve müşteri satırına yeni açık adım yazılır. Tekil adım indeksi (<c>UX_PaymentShipmentSteps_Open</c>) <c>Reverting</c>'i süzer, açık
    /// adımı süzmez: geri alma adımı gerçekten <c>Reverting</c> yazmasaydı yeni adım 2601 ile düşer, "Evet" 409 <c>stale</c> alırdı.
    /// S3d planı Görev 8 genişletir (tasarım §4.6.1-4 "aynı müşteride önce <c>Reverting</c>"): istek seçilmiş onay nedensiz doğar, koşucu
    /// bağlar; geri almadan sonra eski adımın koşusu kilit zaman aşımıyla ertelenmiştir (düşen koşunun izi tohumlanır: deneme 1, sıradaki
    /// deneme 4 dk sonra, vadesi gelmemiş) ve dekont yeniden onaylanır. Commit sonrası tetiğin işi yalnız yeni adımın Id'siyle koşar
    /// (<see cref="PaymentShipmentStepJob.RunStepsAsync"/>, DI kapsamından): koşucu önce aynı asıl müşterinin eski adımını ayrı işlemde
    /// işler, bağ yeni adıma geçer (sipariş aynı dosyada, damgası aynı); yeni adım <c>NothingToBind</c>'e düşmeden kendi bağıyla
    /// <c>Bound</c>.</summary>
    [Fact]
    public async Task Reverting_surerken_ayni_dekonta_Evet_yeni_adim()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var stream = await AddStreamAsync(s.LicenseId, now.AddHours(-8));
        var order = await AddOrderAsync(s.LicenseId, s.Customer, stream, 450m);
        var record = await AddLeaseAsync(s.LicenseId, s.Customer, stream, [order], now.AddHours(-7));
        await using (var db = NewDb())
        {
            // Koşucunun bağlayabileceği küme: mod On, yayın devredilmiş, siparişin kaynağı bilinen.
            var license = await db.Licenses.SingleAsync(l => l.Id == s.LicenseId);
            license.SalesSyncMode = SalesSyncMode.On;
            license.SalesSyncModeChangedAt = now.AddDays(-1);
            var session = await db.StreamSessions.SingleAsync(x => x.Id == stream);
            session.EndedAt = session.ReleasedAt = now.AddHours(-6);
            session.OwnerReplicaId = Guid.NewGuid();
            (await db.Orders.SingleAsync(o => o.Id == order)).OriginReplicaId = session.OwnerReplicaId;
            await db.SaveChangesAsync();
        }
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-2), 450m, s.Customer);
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, PaymentStatus.Pending, 450m, now.AddHours(-3));
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer, requests: [new RecordToken(record, 1)], receipt: receipt.Id,
                receiptStatus: PaymentStatus.Pending)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Bu dekontu onayla");
        var firstStep = (await StepsAsync(receipt.Id)).Single();
        (firstStep.State, firstStep.Reason).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null),
            "ön koşul: istek seçildi, nedensiz");
        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(firstStep.Id, CancellationToken.None))
                .Should().Be(StepRunOutcome.Bound, "ön koşul: koşucu bağladı");
        var bound = await OrderAsync(order);
        bound.ShipmentId.Should().NotBeNull("ön koşul");
        await using (var db = NewDb())
            (await RevertAsync(db, s, tx, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        (await StepsAsync(receipt.Id)).Single().State.Should().Be(PaymentShipmentStepState.Reverting, "ön koşul");
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Pending, "ön koşul: dekont incelemeye döndü");
        await using (var db = NewDb())
        {
            // Eski adımın koşusu kilit zaman aşımıyla düştü: deneme sayısı yazıldı, sıradaki deneme 4 dk sonra (vadesi gelmedi).
            var deferred = await db.PaymentShipmentSteps.SingleAsync(x => x.Id == firstStep.Id);
            deferred.Attempts = 1;
            deferred.NextAttemptAt = DateTimeOffset.UtcNow + PaymentShipmentStepRunner.RetryDelay;
            deferred.Version++;
            await db.SaveChangesAsync();
        }

        BankDecisionReply again;
        await using (var db = NewDb())
            again = await ConfirmAsync(db, s, tx, s.Customer, revision: 3, requests: [new RecordToken(record, await VersionAsync(record))],
                receipt: receipt.Id, receiptStatus: PaymentStatus.Pending);

        again.Kind.Should().Be(BankDecisionReplyKind.Ok, "Reverting adım tekil indekse takılmaz");
        var steps = await StepsAsync(receipt.Id);
        steps.Should().HaveCount(2);
        steps.Single(x => x.Id == firstStep.Id).State.Should().Be(PaymentShipmentStepState.Reverting, "eski adım bekler");
        var fresh = steps.Single(x => x.Id != firstStep.Id);
        (fresh.State, fresh.Reason, fresh.PaymentId, fresh.CustomerKey).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, receipt.Id, firstStep.CustomerKey),
            "aynı ödeme ve müşteri satırına yeni açık adım (eski adımın bağı sayılmaz, küme değişmemiş)");
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Approved);

        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepJob>().RunStepsAsync([fresh.Id], CancellationToken.None);

        var after = await StepsAsync(receipt.Id);
        after.Single(x => x.Id == firstStep.Id).State.Should().Be(PaymentShipmentStepState.Closed,
            "koşucu önce aynı müşterinin Reverting adımını işledi");
        var freshAfter = after.Single(x => x.Id == fresh.Id);
        (freshAfter.State, freshAfter.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null),
            "yeni adım NothingToBind'e düşmedi");
        (await OrderAsync(order)).Should().BeEquivalentTo(new { bound.ShipmentId, bound.ShipmentSetAt },
            "bağ çözülmedi, yeni adıma geçti");
        await using (var db = NewDb())
            (await db.PaymentShipmentStepOrders.AsNoTracking().SingleAsync(o => o.StepId == fresh.Id)).Should().BeEquivalentTo(new
            {
                BoundShipmentId = bound.ShipmentId, BoundSetAt = bound.ShipmentSetAt,
            }, "yeni adımın satırı devredilen bağı taşır");
    }

    /// <summary>(5) Geri almadan sonra başka müşteriye onay (tasarım §2.3, §11.2): geri alınmış banka satırı <c>Rejected</c> kalır ve
    /// n'e sayılır; yeni satır <c>bank:{tx:N}:2</c> gerçek <c>(LicenseId, ReferansNo)</c> tekilinden geçer.</summary>
    [Fact]
    public async Task Geri_al_sonra_baska_musteriye_onay_gercek_tekil_indeksle_n_arti_bir()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var tx = await AddAwaitingAsync(s.LicenseId, DateTimeOffset.UtcNow.AddHours(-1), 450m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        await using (var db = NewDb())
            (await RevertAsync(db, s, tx, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        BankDecisionReply again;
        await using (var db = NewDb())
            again = await ConfirmAsync(db, s, tx, s.Other, revision: 3);

        again.Kind.Should().Be(BankDecisionReplyKind.Ok);
        (await BankPaymentsOfAsync(tx.Id)).Select(p => (p.ReferansNo, p.Status, p.WpfCustomerId)).Should().BeEquivalentTo(new[]
        {
            ($"bank:{tx.Id:N}:1", PaymentStatus.Rejected, (Guid?)s.Customer),
            ($"bank:{tx.Id:N}:2", PaymentStatus.Approved, (Guid?)s.Other),
        });
    }

    /// <summary>(6) Geri alınmış havale dekont onayıyla kapanmaz (<see cref="PanelBankTransferDecisionConcurrencyTests"/>'in
    /// <c>Hayir_denmis_havale_dekont_onayiyla_kapanmaz</c>'ının ikizi): satır <c>Reverted</c> olaylı <c>Unmatched</c>; aynı tutarlı
    /// dekontun onay işi onu aday saymaz, dekont gap'e düşer. Kontrol: karar katmanına girmemiş, doğrulanmış tek adaya dekont bağlanır.</summary>
    [Fact]
    public async Task Geri_alinmis_havale_dekont_onayiyla_kapanmaz()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-2), 450m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        await using (var db = NewDb())
            (await RevertAsync(db, s, tx, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, PaymentStatus.Approved, 450m, tx.OccurredAt.AddMinutes(10),
            shopper: s.Shopper);
        var payer = $"Alici {Letters(8)}";
        var control = await AddIncomingAsync(s.LicenseId, now.AddHours(-1), 470m, $"EFT GELEN {payer}");
        var controlReceipt = await AddReceiptAsync(s.LicenseId, s.Customer, PaymentStatus.Approved, 470m,
            control.OccurredAt.AddMinutes(10), shopper: s.Shopper, payerName: payer);

        await RunReconcileJobAsync(receipt.Id);
        await RunReconcileJobAsync(controlReceipt.Id);

        (await RowAsync(control.Id)).PaymentId.Should().Be(controlReceipt.Id,
            "ön koşul: karar katmanına girmemiş, doğrulanmış tek adaya dekont bağlanır");
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Unmatched,
            DecisionRevision = 3,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
        }, "geri alınmış havale dekont onayıyla kapanmaz: bağdaştırıcı karar katmanındaki hareketi aday saymaz");
        await using var verify = NewDb();
        var gap = await verify.PaymentMatchGaps.AsNoTracking().SingleAsync(g => g.PaymentId == receipt.Id);
        (gap.Reason, gap.ResolvedAt, gap.ResolvedBankTransactionId).Should().Be(
            (PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null, (Guid?)null), "dekont gap'e düşer");
        (await TransferEventsAsync(tx.Id)).Select(e => e.Action)
            .Should().Equal(BankDecisionActions.Confirmed, BankDecisionActions.Reverted);
    }

    /// <summary>(7) Geri alma ile saklama işinin silmesi (S3b planı Görev 13, Karar 15; tasarım §11.2, §12, §13). Hareketin işlem anı
    /// 181 gün önce: saklama işi onu ve karar satırını siler, ödeme ve olaylar kalır (FK'sız). <c>silme-once</c>: geri almanın ilk
    /// denemesi hareketi ve satırı okudu (hareket yolu, revizyonla); kaydından hemen önce saklama işi ikisini silip commit eder. Kayıt
    /// satırın jetonunda düşer, iskeletin ikinci denemesi hareketi bulamaz ve aynı işlem, kilit ve yeniden deneme kuralıyla ödeme
    /// yolunda geri alır: 200, karar ve revizyon boş, ödeme <c>Rejected</c>. <c>geri-alma-once</c>: geri alma hareket duruyorken yazdı,
    /// commit'i tutuluyor; saklama işinin silmesi karar satırının kilidinde bekler (<see cref="BlockedRequestProbe"/>), commit'ten sonra
    /// satırın jetonunda düşer (iş hata verir, hiçbir şey silinmez), sonraki koşu siler. Ardından başka istek kimliğiyle geri alma
    /// hareketsiz yolda kaybedendir: ödeme artık onaylı değil, hareketin <c>Reverted</c> olayı bulunur, 409 <c>already-decided</c>. İki
    /// sırada da tek <c>Reverted</c> olayı.</summary>
    [Theory]
    [InlineData("silme-once")]
    [InlineData("geri-alma-once")]
    public async Task Geri_alma_ile_saklama_silmesi_iki_sira(string sira)
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var tx = await AddAwaitingAsync(s.LicenseId, DateTimeOffset.UtcNow.AddHours(-2), 450m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: banka ödemesi");
        var payment = (await BankPaymentsOfAsync(tx.Id)).Single();
        await ExpireAsync(tx.Id);
        // Yalnız geri-alma-once'de ölçülür; iddiası sonuçlardan sonra, en sonda.
        bool? waited = null;

        if (sira == "silme-once")
        {
            var hook = new RaceSaveHook();
            hook.Once(RunRetentionAsync);
            BankRevertReply reverted;
            await using (var db = NewDb(hook))
                reverted = await RevertAsync(db, s, tx, revision: 2);

            reverted.Should().BeEquivalentTo(new
            {
                Kind = BankDecisionReplyKind.Ok, Decision = (PaymentMatchDecision?)null, DecisionRevision = (int?)null,
                PaymentStatus = (PaymentStatus?)PaymentStatus.Rejected,
            }, "ikinci deneme hareketi bulamadı, ödeme yolunda geri aldı");
            hook.ConcurrencyFailures.Should().Be(1, "ilk deneme (hareket yolu) karar satırının jetonunda düştü");
            (await TransactionExistsAsync(tx.Id)).Should().BeFalse("saklama işi hareketi sildi");
        }
        else
        {
            var pause = new CommitPause();
            Task<BankRevertReply>? revert = null;
            Task? retention = null;
            try
            {
                revert = Task.Run(async () =>
                {
                    await using var db = NewDb(pause);
                    return await RevertAsync(db, s, tx, revision: 2);
                });
                var session = await pause.Paused.WaitAsync(WaitLimit);
                retention = Task.Run(RunRetentionAsync);
                waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, retention, WaitLimit);
            }
            finally
            {
                pause.Release();
            }
            var reverted = await revert!.WaitAsync(WaitLimit);
            var firstRun = async () => await retention!.WaitAsync(WaitLimit);

            await firstRun.Should().ThrowAsync<DbUpdateConcurrencyException>(
                "silme geri almanın commit ettiği karar satırının jetonunda düştü");
            (reverted.Kind, reverted.Decision, reverted.DecisionRevision).Should().Be(
                (BankDecisionReplyKind.Ok, (PaymentMatchDecision?)PaymentMatchDecision.Unmatched, (int?)3),
                "geri alma hareket yolunda yazdı");
            (await TransactionExistsAsync(tx.Id)).Should().BeTrue("düşen silme hiçbir şey silmedi");

            await RunRetentionAsync();

            (await TransactionExistsAsync(tx.Id)).Should().BeFalse("saklama işi sonraki koşuda siler");
            BankRevertReply late;
            await using (var db = NewDb())
                late = await RevertAsync(db, s, tx, revision: 3);
            (late.Kind, late.Decision, late.DecisionRevision, late.DecidedVia).Should().Be(
                (BankDecisionReplyKind.AlreadyDecided, (PaymentMatchDecision?)null, (int?)null,
                    (BankDecisionSurface?)BankDecisionSurface.Panel),
                "hareketsiz yolda kaybeden: ödeme onaylı değil, hareketin Reverted olayı bulunur");
        }
        (await PaymentAsync(payment.Id)).Status.Should().Be(PaymentStatus.Rejected, sira);
        (await TransferEventsAsync(tx.Id)).Where(e => e.Action == BankDecisionActions.Reverted)
            .Should().ContainSingle(sira).Which.PaymentId.Should().Be(payment.Id);
        if (sira == "geri-alma-once")
            waited.Should().BeTrue("saklama işinin silmesi geri almanın satır kilidinde bekledi");
    }

    /// <summary>(8) Geri alma ile saklama silmesinin (7)'deki <c>silme-once</c>'nin erken penceresi (S3b planı Görev 13, Karar 15:
    /// silme önce commit ederse ikinci deneme ödeme yolundadır): saklama işi karar kilidini almaz, silme iskeletin hareket
    /// okumasından SONRA, geri almanın satır okumasından ÖNCE commit eder. İlk deneme hareket yolundadır ama satırı bulamaz; hareketi
    /// işlem içinde yeniden okur, o da yoktur: deneme yeniden denenebilir hatayla çıkar, iskeletin ikinci denemesi hareketi bulamaz ve
    /// ödeme yolunda geri alır (200, karar ve revizyon boş, ödeme <c>Rejected</c>, tek <c>Reverted</c> olayı). Satırsız deneme
    /// <c>stale</c> dönseydi geri alma 409 alır, ödeme onaylı kalırdı. Sıra <see cref="ReadQueryHook"/> ile: silme ilk
    /// <c>PaymentMatches</c> okumasından (geri almanın satır okuması, yalnız hareket yolunda) hemen önce.</summary>
    [Fact]
    public async Task Saklama_silmesi_satir_okumasindan_once_commit_ederse_geri_alma_odeme_yolunda()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var tx = await AddAwaitingAsync(s.LicenseId, DateTimeOffset.UtcNow.AddHours(-2), 450m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: banka ödemesi");
        var payment = (await BankPaymentsOfAsync(tx.Id)).Single();
        await ExpireAsync(tx.Id);
        var hook = new ReadQueryHook();
        var deleted = false;
        hook.Arm(sql => sql.Contains("FROM [PaymentMatches]", StringComparison.Ordinal), async () =>
        {
            await RunRetentionAsync();
            deleted = true;
        });

        BankRevertReply reverted;
        await using (var db = NewDb(hook))
            reverted = await RevertAsync(db, s, tx, revision: 2);

        reverted.Should().BeEquivalentTo(new
        {
            Kind = BankDecisionReplyKind.Ok, Decision = (PaymentMatchDecision?)null, DecisionRevision = (int?)null,
            PaymentStatus = (PaymentStatus?)PaymentStatus.Rejected,
        }, "ilk deneme satırı da hareketi de bulamadı, ikinci deneme ödeme yolunda geri aldı");
        deleted.Should().BeTrue("silme hareket yolundaki satır okumasından hemen önce commit etti");
        (await TransactionExistsAsync(tx.Id)).Should().BeFalse("saklama işi hareketi sildi");
        (await PaymentAsync(payment.Id)).Status.Should().Be(PaymentStatus.Rejected);
        (await TransferEventsAsync(tx.Id)).Where(e => e.Action == BankDecisionActions.Reverted)
            .Should().ContainSingle().Which.PaymentId.Should().Be(payment.Id);
    }

    /// <summary>(9) Son inceleme bulgusu B2 (uyuyan yüzey): geri alma anını banka ödemesinin <c>UPDLOCK</c>'lu okumasından önce alır;
    /// kilit uzun beklerse commit o andan WPF'in kararlılık ufkundan
    /// (<see cref="OrderDeck.LicenseServer.Services.Sync.ReverseSyncCursor.StabilityHorizon"/>, 5 sn) sonra olabilir. Ödemenin <c>UpdatedAt</c>'i işlemin başındaki an olsaydı satır <c>payments/since</c> imlecinin gerisine düşer,
    /// masaüstü geri almayı hiç görmezdi (kendiliğinden onarılmaz). Rakip "Aynı ödeme" banka ödemesini <c>UPDLOCK</c>'la okudu, kaydı
    /// tutuluyor (<see cref="RaceSaveHook"/>); geri alma aynı satırın kilidinde bekler (<see cref="BlockedRequestProbe"/>). Test bırakma
    /// anını (T) kaydedip kancayı bırakır: kayıttan sonra banka ödemesinin ve açılan "Aynı ödeme" dekontunun <c>UpdatedAt</c>'i T'den
    /// önce değildir. Ret anı ve olayın anı geri almanın anı kalır (T'den önce: an beklemeden önce alındı).</summary>
    [Fact]
    public async Task Geri_alma_odemelerin_UpdatedAtini_kilit_beklemesinden_sonra_kayit_aninda_damgalar()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 450m, s.Customer);
        await using (var db = NewDb())
            (await ConfirmAsync(db, s, tx, s.Customer)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: banka ödemesi");
        var bank = (await BankPaymentsOfAsync(tx.Id)).Single();
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, PaymentStatus.Pending, 450m, now.AddHours(-2));
        var held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new RaceSaveHook();
        hook.Once(async saving =>
        {
            // "Aynı" banka ödemesini UPDLOCK'la okudu (kilit commit'e dek tutulur); kaydı burada, yazmadan önce tutulur.
            held.TrySetResult(((SqlConnection)saving.Database.GetDbConnection()).ServerProcessId);
            await release.Task;
        });
        Task<ReceiptApprovalResult>? approve = null;
        Task<BankRevertReply>? revert = null;
        DateTimeOffset released;
        bool waited;
        try
        {
            approve = Task.Run(async () =>
            {
                await using var db = NewDb(hook);
                return await ApproveAsync(db, s, receipt.Id, new ReceiptBankChoice(Same: true, BankPaymentIds: [bank.Id]));
            });
            // Rakip kayıtta tutulmadan biterse (kanca tetiklenmedi ya da rakip düştü) hatası burada yüzeye çıkar.
            if (await Task.WhenAny(held.Task, approve).WaitAsync(WaitLimit) == approve) await approve;
            var session = await held.Task;
            revert = Task.Run(async () =>
            {
                await using var db = NewDb();
                return await RevertAsync(db, s, tx, revision: 2);
            });
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, revert, WaitLimit);
        }
        finally
        {
            released = DateTimeOffset.UtcNow;
            release.TrySetResult();
        }
        var approved = await approve!.WaitAsync(WaitLimit);
        var reverted = await revert!.WaitAsync(WaitLimit);

        approved.Outcome.Should().Be(PaymentDecisionOutcome.SameAsBank, "ön koşul: Aynı ödeme yazıldı");
        reverted.Kind.Should().Be(BankDecisionReplyKind.Ok);
        var revertedEvent = (await TransferEventsAsync(tx.Id)).Single(e => e.Action == BankDecisionActions.Reverted);
        revertedEvent.CreatedAt.Should().BeBefore(released, "ön koşul: geri almanın anı kilit beklemesinden önce alındı");
        var bankAfter = await PaymentAsync(bank.Id);
        (bankAfter.Status, bankAfter.RejectedAt).Should().Be((PaymentStatus.Rejected, (DateTimeOffset?)revertedEvent.CreatedAt),
            "ret anı geri almanın anı kalır");
        bankAfter.UpdatedAt.Should().BeOnOrAfter(released,
            "banka ödemesi kayıt anında damgalanır: commit ufkun ötesinde olsa da satır imlecin gerisine düşmez");
        var receiptAfter = await PaymentAsync(receipt.Id);
        receiptAfter.Status.Should().Be(PaymentStatus.Pending, "ön koşul: Aynı ödeme dekontu açıldı");
        receiptAfter.UpdatedAt.Should().BeOnOrAfter(released, "açılan dekont da kayıt anında damgalanır");
        waited.Should().BeTrue("geri almanın kilitli okuması Aynı'nın UPDLOCK'unda bekledi");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Seeded(Guid OwnerId, Guid LicenseId, Guid Customer, Guid Other, Guid Shopper);

    private LicenseDbContext NewDb(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptors.Length > 0) options.AddInterceptors(interceptors);
        return new LicenseDbContext(options.Options);
    }

    /// <summary>Önkoşul: karar okumaları satır sürümlüdür; RCSI kapalı veritabanında yarışlar bir şey kanıtlamaz.</summary>
    private async Task RcsiShouldBeOnAsync() =>
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    private static string Letters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Kiracı, <c>enabled</c> lisansı (bayrak, <c>Since</c> üç gün önce, eşleştirmeye açık bağlantı), iki ayrı kişi (grupsuz iki
    /// müşteri) ve ilk müşterinin shopper bağlantısı. Kimlik alanları üretilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        var license = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var other = Guid.NewGuid();
        var shopper = Guid.NewGuid();
        await using var db = NewDb();
        db.Customers.Add(new Customer
        {
            Id = owner, Email = $"rv-{Guid.NewGuid():N}@example.com", Name = "Yayinci", PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = now,
        });
        db.Licenses.Add(new License
        {
            Id = license, CustomerId = owner, LicenseKey = $"rv-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
        });
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license, BaseUrl = "https://example.invalid", UserCode = $"u-{Guid.NewGuid():N}@x",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        foreach (var id in new[] { customer, other })
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = "youtube", Username = $"u{Guid.NewGuid():N}"[..16], UpdatedAt = now,
            });
        db.Shoppers.Add(new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = shopper, FullName = $"Alici {Letters(6)}", Phone = TestPhone.NewE164(), Address = "-", CreatedAt = now,
            UpdatedAt = now,
        });
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper, LicenseId = license, Platform = "youtube", Username = $"u_{shopper:N}",
            WpfCustomerId = customer, JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return new Seeded(owner, license, customer, other, shopper);
    }

    /// <summary>Gelen hareket (kaydeder), satırsız; özetsiz, dışlanmamış kod, TL.</summary>
    private async Task<BankTransaction> AddIncomingAsync(Guid licenseId, DateTimeOffset at, decimal amount, string description)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = description, TransactionCode = "FT", FetchedAt = at,
        };
        await using var db = NewDb();
        db.BankTransactions.Add(tx);
        await db.SaveChangesAsync();
        return tx;
    }

    /// <summary>Soru (kaydeder): gelen havale ve satırı, öneri <paramref name="proposed"/>, <c>Awaiting</c>, revizyon 1.</summary>
    private async Task<BankTransaction> AddAwaitingAsync(Guid licenseId, DateTimeOffset at, decimal amount, Guid proposed)
    {
        var tx = await AddIncomingAsync(licenseId, at, amount, $"EFT GELEN {Letters(6)}");
        await using var db = NewDb();
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = proposed, Layer = PaymentMatchLayer.NameAmount, Confidence = PaymentMatcher.NameConfidence,
            Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink, CreatedAt = at, UpdatedAt = at,
        });
        await db.SaveChangesAsync();
        return tx;
    }

    /// <summary>Dekont (kaydeder): müşterisi <paramref name="customer"/>; onaylı dekont bugünkü düz onayın damgasıyla.</summary>
    private async Task<Payment> AddReceiptAsync(Guid licenseId, Guid customer, PaymentStatus status, decimal amount,
        DateTimeOffset paidAt, Guid? shopper = null, string payerName = "")
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = customer, ShopperId = shopper, PayerName = payerName,
            Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}", Status = status,
            ApprovalSource = status == PaymentStatus.Approved ? PaymentApprovalSource.ReceiptHuman : null,
            ApprovedAt = status == PaymentStatus.Approved ? paidAt.AddMinutes(5) : null, CreatedAt = paidAt, UpdatedAt = paidAt,
        };
        await using var db = NewDb();
        db.Payments.Add(receipt);
        await db.SaveChangesAsync();
        return receipt;
    }

    private async Task<Guid> AddStreamAsync(Guid licenseId, DateTimeOffset startedAt)
    {
        var id = Guid.NewGuid();
        await using var db = NewDb();
        db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = licenseId, StartedAt = startedAt, UpdatedAt = startedAt });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi (kaydeder).</summary>
    private async Task<Guid> AddOrderAsync(Guid licenseId, Guid customer, Guid stream, decimal price)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-9);
        await using var db = NewDb();
        db.Orders.Add(new Order
        {
            Id = id, LicenseId = licenseId, SessionId = stream, CustomerId = customer.ToString("N"), Platform = "youtube",
            Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Teslim edilmiş kira (kaydeder): kişi tek kayıt, istenen Σ fiyat, istekteki fiyatlar siparişlerin bugünkü fiyatı;
    /// sürüm 1.</summary>
    private async Task<Guid> AddLeaseAsync(Guid licenseId, Guid customer, Guid stream, IReadOnlyList<Guid> orders,
        DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        var hex = customer.ToString("N");
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var personKey = PaymentPersonKey.ForCanonical(customer, null);
        await using var db = NewDb();
        var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
        var total = prices.Values.Sum();
        db.PaymentRequestRecords.Add(new PaymentRequestRecord
        {
            Id = id, LicenseId = licenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
            ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
            State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
            ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
            RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
            FinishedAt = at.AddMinutes(1),
            Members = [new PaymentRequestMember { LicenseId = licenseId, WpfCustomerId = hex, ScopeKey = scope }],
            RecordOrders = orders
                .Select(o => new PaymentRequestRecordOrder { LicenseId = licenseId, OrderId = o, PriceAtRequest = prices[o] })
                .ToList(),
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Karar servisinin "Evet"i verilen bağlamda (sahip, panel).</summary>
    private Task<BankDecisionReply> ConfirmAsync(LicenseDbContext db, Seeded s, BankTransaction tx, Guid customer,
        int revision = 1, IReadOnlyList<RecordToken>? requests = null, Guid? receipt = null, PaymentStatus? receiptStatus = null) =>
        BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(s.LicenseId, tx.Id,
            new BankConfirmInput(customer, revision, Guid.NewGuid(), receipt, receiptStatus, requests ?? []),
            OwnerAtPanel, s.OwnerId, DataDestruction.AdminActor, CancellationToken.None);

    /// <summary>Karar servisinin geri alması verilen bağlamda (sahip, panel, gerekçe yanlış müşteri).</summary>
    private Task<BankRevertReply> RevertAsync(LicenseDbContext db, Seeded s, BankTransaction tx, int revision) =>
        BankServiceGraph.Build(db, _bank).Decisions.RevertAsync(s.LicenseId, tx.Id, BankRevertReason.WrongCustomer, revision,
            Guid.NewGuid(), OwnerAtPanel, DataDestruction.AdminActor, CancellationToken.None);

    /// <summary>Karar servisinin dekont onayı verilen bağlamda (sahip, dekont onayı yüzeyi).</summary>
    private Task<ReceiptApprovalResult> ApproveAsync(LicenseDbContext db, Seeded s, Guid receiptId, ReceiptBankChoice? choice) =>
        BankServiceGraph.Build(db, _bank).Decisions.ApproveReceiptAsync(receiptId, s.OwnerId, choice, OwnerApproving,
            CancellationToken.None);

    /// <summary>Dekont onayının bağdaştırma işi, kendi kapsamında, üretimin DI'ından (S3b planı Görev 11: <c>enabled</c> lisansta
    /// <c>Since</c>'ten yeni tek adayda karar servisi, öbür hâllerde gölge yolu).</summary>
    private async Task RunReconcileJobAsync(Guid receiptId)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentMatchReconcileJob>().RunAsync(receiptId, CancellationToken.None);
    }

    /// <summary>Hareketin işlem ve çekim anını 181 gün geriye çeker (kaydeder): saklama işinin 180 gün kuralı onu siler.</summary>
    private async Task ExpireAsync(Guid txId)
    {
        await using var db = NewDb();
        var tx = await db.BankTransactions.SingleAsync(t => t.Id == txId);
        var expired = DateTimeOffset.UtcNow.AddDays(-181);
        (tx.OccurredAt, tx.FetchedAt) = (expired, expired);
        await db.SaveChangesAsync();
    }

    /// <summary>Saklama işinin bir koşusu (<see cref="BankDataRetentionJob"/>), kendi kapsamında, üretimin DI'ından; kodu değişmez,
    /// test yalnız senaryoyu kurar.</summary>
    private async Task RunRetentionAsync()
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BankDataRetentionJob>().RunAsync(CancellationToken.None);
    }

    private async Task<bool> TransactionExistsAsync(Guid txId)
    {
        await using var db = NewDb();
        return await db.BankTransactions.AsNoTracking().AnyAsync(t => t.Id == txId);
    }

    private async Task<Payment> PaymentAsync(Guid paymentId)
    {
        await using var db = NewDb();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
    }

    private async Task<Order> OrderAsync(Guid orderId)
    {
        await using var db = NewDb();
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
    }

    private async Task<PaymentMatch> RowAsync(Guid txId)
    {
        await using var db = NewDb();
        return await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId);
    }

    /// <summary>Hareketi onaylatan banka satırları.</summary>
    private async Task<List<Payment>> BankPaymentsOfAsync(Guid txId)
    {
        await using var db = NewDb();
        return await db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync();
    }

    private async Task<List<BankDecisionEvent>> TransferEventsAsync(Guid txId)
    {
        await using var db = NewDb();
        return await db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync();
    }

    private async Task<List<BankDecisionEvent>> SameAsBankEventsAsync(Guid bankPaymentId)
    {
        await using var db = NewDb();
        return await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.Action == BankDecisionActions.SameAsBankPayment && e.RelatedPaymentId == bankPaymentId).ToListAsync();
    }

    private async Task<List<PaymentShipmentStep>> StepsAsync(Guid paymentId)
    {
        await using var db = NewDb();
        return await db.PaymentShipmentSteps.AsNoTracking().Where(x => x.PaymentId == paymentId).ToListAsync();
    }

    private async Task<List<PaymentExpectationAllocation>> RecordAllocationsAsync(Guid recordId)
    {
        await using var db = NewDb();
        return await db.PaymentExpectationAllocations.AsNoTracking().Where(a => a.ExpectationId == recordId).ToListAsync();
    }

    private async Task<int> VersionAsync(Guid recordId)
    {
        await using var db = NewDb();
        return await db.PaymentRequestRecords.AsNoTracking().Where(r => r.Id == recordId).Select(r => r.Version).SingleAsync();
    }

    /// <summary>Commit'i tutan işlem kancası: bağlamın ilk commit'i başlarken oturumunu bildirir ve <see cref="Release"/>'e dek
    /// bekler; işlem açık, yazımlarının ve kilitli okumalarının kilitleri tutulur.</summary>
    private sealed class CommitPause : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource<int> _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Commit'i tutulan oturum (SQL Server oturum Id'si).</summary>
        public Task<int> Paused => _paused.Task;

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            _paused.TrySetResult(((SqlConnection)transaction.Connection!).ServerProcessId);
            await _release.Task;
            return result;
        }
    }
}
