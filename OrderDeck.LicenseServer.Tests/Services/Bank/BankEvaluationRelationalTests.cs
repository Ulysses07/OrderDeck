using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Havalenin değerlendirmesi GERÇEK SQL Server'da (S3a planı Görev 10, Karar 2-3; tasarım §3 "tek SaveChanges", §15 "tarama ∥
/// sink"): InMemory işlem, uygulama kilidi ve tekil indeks uygulamaz. (1) Olay yazılamazsa (sütuna sığmaz) satır, karar ve IBAN
/// durumu da yazılmaz: tek kayıt, tek işlem. (2) Sink ile tarama aynı hareketi değerlendirir: rakip önce commit eder, hareket
/// başına tek satır indeksi (2601) kaydı reddeder, yeniden deneme taze satırı karar katmanında bulur; tek satır, tek olay. (3)
/// Değerlendirme dekont onayının bağdaştırma işiyle yarışır (S3b planı Görev 11, Karar 12: <c>enabled</c> lisansta iş
/// <c>Since</c>'ten yeni doğrulanmış tek adayı kararla aynı kayıtta kapatır), iki sırada; kaybedenin kaydı hareket başına tek satır
/// indeksinde (2601) düşer. Değerlendirme önce commit ederse işin yeniden denemesinin planı hareketi alınmış sayar (<c>taken</c>,
/// K3), iş gölge yola düşer, dekont gap'e düşer; iş önce commit ederse değerlendirmenin yeniden denemesi satırı karar katmanında
/// bulur (<c>AlreadyDecided</c>). Yarış planın tek adayını başka bir havaleye çevirirse ya da adayı silerse iş gölge yola düşmez,
/// kapıyı ve planı yeni aday için baştan okur, Karar 12'yi onda uygular; iki denemede de çakışırsa hiçbir şey yazılmaz, istisna
/// işten çıkar (Hangfire yeniden dener), yeniden koşu kapatır (plan dışı, Görev 11 incelemesi). (4) Taramanın 1b kuyruğu
/// (<see cref="BankEvaluationQueue.Pending"/>) SQL'e çevrilir. Yarışlar sıraya dayanır (<see cref="RaceSaveHook"/>): paylaşımlı
/// karar kilitleri birbirini beklemez. (5) Dekont ve havale (tasarım §15 Testler, §3 "önceden dekonta bağlanmış None satır", §4.4;
/// S3a planı Görev 11, Karar 4(4)): bayrak kapalıyken dekonta bağlanan satır bayrak açılınca tarama 1b'de soru ve ödeme olmadan
/// kapanır; yalnız tutar ve zamanla bağlanmış başka kişinin satırı aynı işlemde çözülür (gap, satır ve olay) ve sorulur; sink
/// düşerse onay işi satırı kararla aynı kayıtta kapatır, tarama dokunmaz (S3b planı Görev 11). (6) <c>Unmatched → Awaiting</c> (S3a
/// planı Görev 12, Karar 15): yeniden değerlendirmenin kaydından önce yayıncının kapatması commit ederse jeton kaydı reddeder,
/// yeniden deneme satırı <c>Unmatched</c> bulmaz ve dokunmaz, <c>Reevaluated</c> yazılmaz. (7) Onay işinin canlı yüzeyi (S3b planı
/// Karar 12, Review Focus 5; plan dışı, Görev 11 incelemesi): <c>enabled</c> olmayan lisansta karar servisi işlem açmaz ve kapının
/// ötesini okumaz, iş bugünkü gölge yolunu koşar. Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankEvaluationRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    public BankEvaluationRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Olay_yazilamazsa_karar_satiri_da_yazilmaz()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var tx = Incoming(s.LicenseId, 450m, now.AddHours(-1), "HAVALE ornek_musteri34", hash);
        // Başka müşterinin onaylı dekontu ve gap'i: aynı tutar, pencere içinde.
        var receipt = Receipt(s.LicenseId, s.OtherShopperId, 450m, tx.OccurredAt.AddMinutes(10));
        var gap = new PaymentMatchGap
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, PaymentId = receipt.Id, Reason = PaymentMatchGapReason.NoCandidate,
            CreatedAt = now.AddMinutes(-5),
        };
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, IbanHash = hash, LastTransferAt = now.AddDays(-2),
                UpdatedAt = now.AddDays(-2),
            });
            db.Payments.Add(receipt);
            db.PaymentMatchGaps.Add(gap);
            await db.SaveChangesAsync();
        }
        var stateBefore = await StateAsync(s.LicenseId, hash);
        var gapBefore = await GapAsync(gap.Id);
        var oversize = new OversizedEventAction();
        await using var evaluator = NewDb(oversize);
        var decisions = BankServiceGraph.Build(evaluator, _bank).Decisions;

        var act = () => decisions.EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.InnerException.Should().BeOfType<SqlException>()
            .Which.Number.Should().Be(2628, "olayın adı sütuna sığmadı");
        oversize.Fired.Should().Be(1, "kalıcı hata yeniden denenmez");
        await using (var verify = NewDb())
        {
            (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.BankTransactionId == tx.Id))
                .Should().Be(0, "olay yazılamazsa karar satırı da yazılmaz");
            (await verify.BankDecisionEvents.AsNoTracking().CountAsync()).Should().Be(0);
        }
        (await StateAsync(s.LicenseId, hash)).Should().BeEquivalentTo(stateBefore, o => o.Excluding(x => x.License),
            "IBAN durumu aynı kayıttaydı");
        (await GapAsync(gap.Id)).Should().BeEquivalentTo(gapBefore, o => o.Excluding(x => x.License));
        evaluator.ChangeTracker.Entries().Should().BeEmpty("düşen deneme izleyicide iz bırakmaz");

        oversize.Armed = false;
        (await decisions.EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None))
            .Should().Be(BankEvaluationOutcome.Awaiting);

        await using var after = NewDb();
        var row = await after.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id);
        (row.Decision, row.DecisionRevision).Should().Be((PaymentMatchDecision.Awaiting, 1));
        (await after.BankDecisionEvents.AsNoTracking().SingleAsync()).TxId.Should().Be(tx.Id, "satır ve olay birlikte yazılır");
        (await StateAsync(s.LicenseId, hash)).LastTransferAt.Should().Be(tx.OccurredAt, "IBAN durumu aynı kayıtta ilerler");
    }

    [Fact]
    public async Task Sink_ve_tarama_ayni_hareketi_tek_satir_tek_olayla_bitirir()
    {
        var s = await SeedAsync();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            await db.SaveChangesAsync();
        }
        var race = new RaceSaveHook();
        var failures = new FailedSaves();
        BankEvaluationOutcome? sweepOutcome = null;
        race.Once(async () =>
        {
            await using var sweepDb = NewDb();
            sweepOutcome = await BankServiceGraph.Build(sweepDb, _bank).Decisions
                .EvaluateAsync(tx, BankDecisionSurface.Sweep, CancellationToken.None);
        });
        await using var sinkDb = NewDb(race, failures);

        var sinkOutcome = await BankServiceGraph.Build(sinkDb, _bank).Decisions
            .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);

        sweepOutcome.Should().Be(BankEvaluationOutcome.Awaiting, "rakip sink'in kaydından önce commit etti");
        failures.Numbers.Should().Equal(new int?[] { 2601 }, "hareket başına tek satır indeksi sink'in kaydını reddetti");
        sinkOutcome.Should().Be(BankEvaluationOutcome.AlreadyDecided, "yeniden deneme taze satırı karar katmanında buldu");
        await using var verify = NewDb();
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync();
        (row.BankTransactionId, row.Decision, row.DecisionRevision, row.DecidedVia).Should().Be(
            (tx.Id, PaymentMatchDecision.Awaiting, 1, (BankDecisionSurface?)BankDecisionSurface.Sweep));
        (await verify.BankDecisionEvents.AsNoTracking().ToListAsync()).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new
            {
                TxId = (Guid?)tx.Id, Action = BankDecisionActions.Evaluated, Surface = BankDecisionSurface.Sweep,
            });
        sinkDb.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Should().BeEmpty();
    }

    /// <summary>(3) Değerlendirme ile dekont onayının bağdaştırma işi aynı harekette (S3b planı Görev 11, Karar 12), iki sırada.
    /// Hareketin satırı yok, tek aday <c>Since</c>'ten yeni ve bağ doğrulanmış (öneri dekontun müşterisi): iş onu kararla aynı kayıtta
    /// kapatır, değerlendirme soru yazar; kaybedenin kaydı hareket başına tek satır indeksinde (2601) düşer. Değerlendirme önce: işin
    /// yeniden denemesinin planı hareketi alınmış sayar (<c>taken</c>, K3), iş gölge yola düşer, dekont gap'e düşer, soruya dekont
    /// bağlanmaz. İş önce: değerlendirmenin yeniden denemesi satırı karar katmanında bulur (<c>AlreadyDecided</c>); dekont bağlı, gap
    /// yok, tek olay işin <c>Evaluated</c>'ı.</summary>
    [Theory]
    [InlineData("degerlendirme-once")]
    [InlineData("is-once")]
    public async Task Degerlendirme_ile_onay_bagdastirmasi_yarisinda_dekont_gape_duser(string sira)
    {
        var s = await SeedAsync();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        // Önerinin müşterisinin dekontu: tek tutar ve zaman adayı bu hareket.
        var receipt = Receipt(s.LicenseId, s.ShopperId, 450m, tx.OccurredAt.AddMinutes(10));
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var race = new RaceSaveHook();
        var failures = new FailedSaves();
        BankEvaluationOutcome? evaluated = null;
        if (sira == "degerlendirme-once")
        {
            race.Once(async () =>
            {
                await using var sinkDb = NewDb();
                evaluated = await BankServiceGraph.Build(sinkDb, _bank).Decisions
                    .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
            });
            await using var jobDb = NewDb(race, failures);
            await BankServiceGraph.Build(jobDb, _bank).Job.RunAsync(receipt.Id, CancellationToken.None);
        }
        else
        {
            race.Once(async () =>
            {
                await using var jobDb = NewDb();
                await BankServiceGraph.Build(jobDb, _bank).Job.RunAsync(receipt.Id, CancellationToken.None);
            });
            await using var sinkDb = NewDb(race, failures);
            evaluated = await BankServiceGraph.Build(sinkDb, _bank).Decisions
                .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        }

        failures.Numbers.Should().Equal(new int?[] { 2601 }, "hareket başına tek satır indeksi kaybedenin kaydını reddetti");
        await using var verify = NewDb();
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync();
        var gaps = await verify.PaymentMatchGaps.AsNoTracking().ToListAsync();
        var events = await verify.BankDecisionEvents.AsNoTracking().ToListAsync();
        if (sira == "degerlendirme-once")
        {
            evaluated.Should().Be(BankEvaluationOutcome.Awaiting, "değerlendirme işin kaydından önce commit etti");
            (row.Decision, row.PaymentId, row.ActualWpfCustomerId, row.DecidedAt).Should().Be(
                (PaymentMatchDecision.Awaiting, (Guid?)null, (Guid?)null, (DateTimeOffset?)null), "soruya dekont bağlanmaz");
            var gap = gaps.Should().ContainSingle("K3: yeniden denemenin planı hareketi aday saymaz, iş gölge yolda dekontu gap'e "
                + "düşürür").Subject;
            (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be(
                (receipt.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null));
            events.Should().ContainSingle().Which.Surface.Should().Be(BankDecisionSurface.Sink, "tek olay değerlendirmenin");
        }
        else
        {
            evaluated.Should().Be(BankEvaluationOutcome.AlreadyDecided, "iş değerlendirmenin kaydından önce kapattı");
            (row.Decision, row.DecisionRevision, row.DecidedVia, row.PaymentId, row.ActualWpfCustomerId).Should().Be(
                (PaymentMatchDecision.ClosedByReceipt, 1, (BankDecisionSurface?)BankDecisionSurface.ReceiptApproval,
                    (Guid?)receipt.Id, (Guid?)s.CustomerId), "iş doğrulanmış bağı kararla aynı kayıtta kapattı");
            gaps.Should().BeEmpty("dekont bağlı");
            var closed = events.Should().ContainSingle("tek olay işin").Subject;
            closed.Should().BeEquivalentTo(new
            {
                Action = BankDecisionActions.Evaluated,
                ActorKind = BankDecisionActorKind.System,
                Surface = BankDecisionSurface.ReceiptApproval,
            });
            using var details = JsonDocument.Parse(closed.DetailsJson!);
            details.RootElement.EnumerateObject().First().Name.Should().Be("decision", "karar ilk anahtar (S3c planı Karar 9 c)");
            details.RootElement.GetProperty("decision").GetString().Should().Be("closedbyreceipt",
                "onay bağdaştırmasının Evaluated'ı satırın vardığı kararı taşır");
        }
    }

    /// <summary>(3) Plan dışı (Görev 11 incelemesi; Karar 12: "kapı ve plan her denemede yeniden okunur", tasarım §4.4: "<c>enabled</c>
    /// iken … doğrulanmamışsa bağ kurmaz"). Sink'i düşmüş iki havale (satırsız, <c>Since</c>'ten yeni, aynı tutar); dekontun gönderen
    /// adı yalnız ilkinin açıklamasında, plan ad daraltmasıyla ilkini seçer. İşin kaydından önce değerlendirme ilkini karar katmanına
    /// alır, işin kaydı hareket başına tek satır indeksinde (2601) düşer; yeniden denemenin planında tek aday ikincisidir. İş gölge yola
    /// düşmez: kapıyı ve planı ikinci aday için baştan okur, Karar 12'yi onda uygular. Doğrulanmamış adaya bağ kurulmaz, satırı
    /// yazılmaz, dekont <c>AmbiguousCandidates</c> gap'ine düşer; doğrulanmış aday (öneri dekontun müşterisi) kararla aynı kayıtta
    /// kapanır. İki kolda da karar katmanının dışında dekonta bağlı satır (ara <c>None</c>) yok.</summary>
    [Theory]
    [InlineData("dogrulanmamis")]
    [InlineData("dogrulanmis")]
    public async Task Yaris_planin_tek_adayini_degistirirse_is_yeni_adayi_dalda_isler_ara_None_satiri_yok(string kol)
    {
        var s = await SeedAsync();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var receipt = Receipt(s.LicenseId, s.ShopperId, 450m, at.AddMinutes(10));
        var first = Incoming(s.LicenseId, 450m, at, $"HAVALE {receipt.PayerName}", hash: null);
        var second = Incoming(s.LicenseId, 450m, at.AddMinutes(5),
            kol == "dogrulanmis" ? "HAVALE ornek_musteri34" : $"EFT GELEN {Guid.NewGuid():N}", hash: null);
        await using (var db = NewDb())
        {
            db.BankTransactions.AddRange(first, second);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var race = new RaceSaveHook();
        var failures = new FailedSaves();
        BankEvaluationOutcome? evaluated = null;
        race.Once(async () =>
        {
            await using var sinkDb = NewDb();
            evaluated = await BankServiceGraph.Build(sinkDb, _bank).Decisions
                .EvaluateAsync(first, BankDecisionSurface.Sink, CancellationToken.None);
        });

        await using (var jobDb = NewDb(race, failures))
            await BankServiceGraph.Build(jobDb, _bank).Job.RunAsync(receipt.Id, CancellationToken.None);

        failures.Numbers.Should().Equal(new int?[] { 2601 }, "hareket başına tek satır indeksi işin ilk adaydaki kaydını reddetti");
        evaluated.Should().Be(BankEvaluationOutcome.Unmatched, "değerlendirme işin kaydından önce ilk adayı karar katmanına aldı");
        (await RowAsync(first.Id)).PaymentId.Should().BeNull("karar katmanındaki havaleye dekont bağlanmaz");
        var events = await EventsAsync();
        if (kol == "dogrulanmamis")
        {
            (await CountAsync(db => db.PaymentMatches.Where(m => m.BankTransactionId == second.Id)))
                .Should().Be(0, "doğrulanmamış yeni adaya bağ kurulmaz, satırını değerlendirme yazar (gölge None satırı yok)");
            var gap = (await GapsAsync()).Should().ContainSingle("dekont gap'e düşer").Subject;
            (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be(
                (receipt.Id, PaymentMatchGapReason.AmbiguousCandidates, (DateTimeOffset?)null));
            events.Should().ContainSingle("tek olay değerlendirmenin").Which.TxId.Should().Be(first.Id);
        }
        else
        {
            var row = await RowAsync(second.Id);
            (row.Decision, row.DecisionRevision, row.DecidedVia, row.PaymentId, row.ActualWpfCustomerId).Should().Be(
                (PaymentMatchDecision.ClosedByReceipt, 1, (BankDecisionSurface?)BankDecisionSurface.ReceiptApproval,
                    (Guid?)receipt.Id, (Guid?)s.CustomerId), "doğrulanmış yeni aday kararla aynı kayıtta kapanır");
            (await GapsAsync()).Should().BeEmpty("dekont bağlı");
            events.Select(e => (e.TxId, e.Surface)).Should().BeEquivalentTo(new[]
            {
                ((Guid?)first.Id, BankDecisionSurface.Sink), ((Guid?)second.Id, BankDecisionSurface.ReceiptApproval),
            });
        }
    }

    /// <summary>(3) Plan dışı (Görev 11 incelemesi; Karar 12): planın tek adayı işin kaydından önce silinir (saklama işi ya da gölge
    /// sıfırlaması), kayıt yabancı anahtarda (547) düşer, yeniden denemede hareket yoktur. İş gölge yola düşmez: kapıyı ve planı baştan
    /// okur, kalan tek adayda Karar 12'yi uygular. Kalan aday doğrulanmamış: bağ ve satır yok, dekont <c>AmbiguousCandidates</c>
    /// gap'ine düşer.</summary>
    [Fact]
    public async Task Planin_tek_adayi_silinirse_is_kalan_adayi_dalda_isler()
    {
        var s = await SeedAsync();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var receipt = Receipt(s.LicenseId, s.ShopperId, 450m, at.AddMinutes(10));
        var first = Incoming(s.LicenseId, 450m, at, $"HAVALE {receipt.PayerName}", hash: null);
        var second = Incoming(s.LicenseId, 450m, at.AddMinutes(5), $"EFT GELEN {Guid.NewGuid():N}", hash: null);
        await using (var db = NewDb())
        {
            db.BankTransactions.AddRange(first, second);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var race = new RaceSaveHook();
        var failures = new FailedSaves();
        race.Once(async () =>
        {
            await using var retention = NewDb();
            await retention.BankTransactions.Where(t => t.Id == first.Id).ExecuteDeleteAsync();
        });

        await using (var jobDb = NewDb(race, failures))
            await BankServiceGraph.Build(jobDb, _bank).Job.RunAsync(receipt.Id, CancellationToken.None);

        failures.Numbers.Should().Equal(new int?[] { 547 }, "silinen adayın satırı yabancı anahtarda düştü");
        (await CountAsync(db => db.PaymentMatches)).Should().Be(0,
            "silinen adayın satırı yazılmadı; doğrulanmamış kalan adaya bağ kurulmaz (gölge None satırı yok)");
        var gap = (await GapsAsync()).Should().ContainSingle("dekont gap'e düşer").Subject;
        (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be(
            (receipt.Id, PaymentMatchGapReason.AmbiguousCandidates, (DateTimeOffset?)null));
        (await EventsAsync()).Should().BeEmpty();
    }

    /// <summary>(3) Plan dışı (Görev 11 incelemesi; Karar 12, S3a Karar 2: kilitsiz yazılan satırı eşzamanlı sıfırlama kaskadla jetonsuz
    /// silerdi; tasarım §4.4). Tek aday <c>Since</c>'ten yeni, gölge satırı duruyor (bayrak kapalıyken gelmiş); işin iki denemesi de
    /// satırın jetonunda düşer (saklama işinin kanıt boşaltması her kayıttan önce commit eder). İş kilitsiz gölge yola düşmez: hiçbir şey
    /// yazılmaz, istisna işten çıkar ve Hangfire yeniden dener (<c>[AutomaticRetry]</c>); yeniden koşu satırı kararla aynı kayıtta
    /// kapatır.</summary>
    [Fact]
    public async Task Iki_denemede_de_cakisan_is_golge_yola_dusmez_hicbir_sey_yazmaz_yeniden_kosu_kapatir()
    {
        var s = await SeedAsync();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        var receipt = Receipt(s.LicenseId, s.ShopperId, 450m, tx.OccurredAt.AddMinutes(10));
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(Row(s.LicenseId, tx, PaymentMatchDecision.None));
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var before = await RowAsync(tx.Id);
        var race = new RaceSaveHook();
        var touches = 0;
        race.Always(async () =>
        {
            if (++touches > 2) return;
            await using var retention = NewDb();
            var stored = await retention.PaymentMatches.SingleAsync(m => m.BankTransactionId == tx.Id);
            stored.Evidence = null;
            stored.UpdatedAt = DateTimeOffset.UtcNow;
            await retention.SaveChangesAsync();
        });

        await using (var jobDb = NewDb(race))
        {
            var run = () => BankServiceGraph.Build(jobDb, _bank).Job.RunAsync(receipt.Id, CancellationToken.None);
            await run.Should().ThrowAsync<ReceiptReconcileConflictException>("iş başarısız olur, Hangfire yeniden dener");
        }

        race.ConcurrencyFailures.Should().Be(2, "iki deneme de satırın jetonunda düştü");
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(before,
            o => o.Excluding(m => m.Evidence).Excluding(m => m.UpdatedAt).Excluding(m => m.BankTransaction),
            "gölge bağ yok: satır aynı, yalnız kanıt boşaltması yazıldı");
        (await GapsAsync()).Should().BeEmpty();
        (await EventsAsync()).Should().BeEmpty();

        await ApproveAsync(receipt); // Hangfire'ın yeniden denemesi

        var closed = await RowAsync(tx.Id);
        (closed.Decision, closed.DecisionRevision, closed.PaymentId).Should().Be(
            (PaymentMatchDecision.ClosedByReceipt, 1, (Guid?)receipt.Id), "yeniden koşu kararla aynı kayıtta kapatır");
        (await EventsAsync()).Should().ContainSingle().Which.Surface.Should().Be(BankDecisionSurface.ReceiptApproval);
    }

    [Fact]
    public async Task Bekleme_kuyrugu_SQLe_cevrilir()
    {
        var now = DateTimeOffset.UtcNow;
        var s = await SeedAsync(since: now.AddDays(-60));
        var off = await SeedAsync(enabled: false);
        // 1. aşamanın 30 günlük penceresinin dışında, satırı yok.
        var noRow = Incoming(s.LicenseId, 100m, now.AddDays(-40), "EFT GELEN", hash: null);
        var noneRow = Incoming(s.LicenseId, 110m, now.AddDays(-2), "EFT GELEN", hash: null);
        var decided = Incoming(s.LicenseId, 120m, now.AddDays(-2), "EFT GELEN", hash: null);
        var beforeSince = Incoming(s.LicenseId, 130m, now.AddDays(-61), "EFT GELEN", hash: null);
        var outgoing = Incoming(s.LicenseId, 140m, now.AddDays(-2), "EFT GIDEN", hash: null);
        outgoing.Direction = BankTransactionDirection.Outgoing;
        var zero = Incoming(s.LicenseId, 0m, now.AddDays(-2), "EFT GELEN", hash: null);
        var freshlyFetched = Incoming(s.LicenseId, 150m, now.AddHours(-1), "EFT GELEN", hash: null);
        freshlyFetched.FetchedAt = now.AddMinutes(-1);
        var flagOff = Incoming(off.LicenseId, 160m, now.AddDays(-2), "EFT GELEN", hash: null);
        await using (var db = NewDb())
        {
            db.BankTransactions.AddRange(noRow, noneRow, decided, beforeSince, outgoing, zero, freshlyFetched, flagOff);
            db.PaymentMatches.AddRange(
                Row(s.LicenseId, noneRow, PaymentMatchDecision.None),
                Row(s.LicenseId, decided, PaymentMatchDecision.Awaiting));
            await db.SaveChangesAsync();
        }

        await using var query = NewDb();
        (await BankEvaluationQueue.Pending(query, _bank, now).Select(t => t.Id).ToListAsync())
            .Should().BeEquivalentTo(new[] { noRow.Id, noneRow.Id },
                "enabled lisansta Since'ten yeni, satırı olmayan ya da None, çekimi FetchGrace'ten eski gelen hareketler");
        (await BankEvaluationQueue.Pending(query, _bank, now).OrderBy(t => t.OccurredAt).ThenBy(t => t.Id).Take(1)
                .Select(t => t.Id).ToListAsync())
            .Should().Equal(new[] { noRow.Id }, "tarama en eskiden başlar");
        (await BankEvaluationQueue.Pending(query, new BankOptions(), now).CountAsync())
            .Should().Be(0, "anahtar geçersizse hiçbir lisans enabled değil");
    }

    [Fact]
    public async Task Bayrak_kapaliyken_dekonta_baglanan_satir_bayrak_acilinca_soru_ve_odeme_olmadan_kapanir()
    {
        var s = await SeedAsync(enabled: false);
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        // Önerinin müşterisinin dekontu: bağ doğrulanmış (ConfirmedByHuman).
        var receipt = Receipt(s.LicenseId, s.ShopperId, 450m, tx.OccurredAt.AddMinutes(10));
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        await using (var sinkDb = NewDb())
            (await BankServiceGraph.Build(sinkDb, _bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None))
                .Should().Be(BankEvaluationOutcome.Shadow, "bayrak kapalı: sink gölgede yazar");
        await ApproveAsync(receipt);
        var linked = await RowAsync(tx.Id);
        (linked.PaymentId, linked.Status, linked.Decision).Should().Be(
            ((Guid?)receipt.Id, PaymentMatchStatus.ConfirmedByHuman, PaymentMatchDecision.None), "ön koşul: onay işi bağladı");
        var payments = await CountAsync(db => db.Payments);
        await EnableAsync(s.LicenseId);

        await SweepAsync();

        var row = await RowAsync(tx.Id);
        row.Should().BeEquivalentTo(linked, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.Decision)
            .Excluding(m => m.DecisionRevision).Excluding(m => m.DecidedVia).Excluding(m => m.UpdatedAt), "bağ kalır");
        (row.Decision, row.DecisionRevision, row.DecidedVia, row.AskReasons).Should().Be((PaymentMatchDecision.ClosedByReceipt, 1,
            (BankDecisionSurface?)BankDecisionSurface.Sweep, (string?)null), "tarama 1b doğrulanmış bağı soru olmadan kapatır");
        var evaluated = (await EventsAsync()).Should().ContainSingle().Subject;
        (evaluated.TxId, evaluated.Surface, evaluated.WouldAutoApprove, evaluated.AskReasons).Should().Be(
            ((Guid?)tx.Id, BankDecisionSurface.Sweep, (bool?)false, (string?)null));
        (await CountAsync(db => db.Payments)).Should().Be(payments, "ikinci ödeme yazılmaz");
        (await CountAsync(db => db.PaymentMatchGaps)).Should().Be(0, "dekont gap'e dönmez");
    }

    [Fact]
    public async Task Yalniz_tutar_ve_zamanla_baglanmis_baska_kisinin_satiri_cozulur_sorulur()
    {
        var s = await SeedAsync(enabled: false);
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        // Başka kişinin dekontu: tek tutar ve zaman adayı bu hareket, gönderen adı açıklamada yok.
        var receipt = Receipt(s.LicenseId, s.OtherShopperId, 450m, tx.OccurredAt.AddMinutes(10));
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        await using (var sinkDb = NewDb())
            (await BankServiceGraph.Build(sinkDb, _bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None))
                .Should().Be(BankEvaluationOutcome.Shadow);
        await ApproveAsync(receipt);
        var linked = await RowAsync(tx.Id);
        (linked.PaymentId, linked.ActualWpfCustomerId, linked.Status, linked.Decision).Should().Be(
            ((Guid?)receipt.Id, (Guid?)s.OtherCustomerId, PaymentMatchStatus.Contradicted, PaymentMatchDecision.None),
            "ön koşul: yalnız tutar ve zamanla bağ");
        var payments = await CountAsync(db => db.Payments);
        await EnableAsync(s.LicenseId);

        await SweepAsync();

        var row = await RowAsync(tx.Id);
        row.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 1,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Sweep,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            IbanConfirmedAt = (DateTimeOffset?)null,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)s.CustomerId,
        }, "doğrulanmamış bağ çözülür, satır sorulur");
        BankAskReasons.Parse(row.AskReasons).Should().Contain(BankAskReason.ReceiptOtherCustomer);
        var gap = (await GapsAsync()).Should().ContainSingle("dekont gap'e döner").Subject;
        (gap.PaymentId, gap.Reason, gap.ResolvedAt, gap.ResolvedBankTransactionId).Should().Be(
            (receipt.Id, PaymentMatchGapReason.UnlinkedByAdmin, (DateTimeOffset?)null, (Guid?)null));
        var evaluated = (await EventsAsync()).Should().ContainSingle().Subject;
        ReceiptOf(evaluated).Should().Be(((Guid?)receipt.Id, (Guid?)gap.Id), "dekont aday, onu tutan gap olayda");
        (await CountAsync(db => db.Payments)).Should().Be(payments);
    }

    /// <summary>(5) Sink düştü (hareketin satırı yok), dekont onaylandı (S3b planı Görev 11, Karar 12; tasarım §4.4: "<c>enabled</c>
    /// iken … doğrulanmış bağda <c>Decision = ClosedByReceipt</c>'i aynı SaveChanges'te yazar"): onay işi tek adayı (<c>Since</c>'ten
    /// yeni, öneri dekontun müşterisi) kararla aynı kayıtta kapatır, ara <c>None</c> satırı yok (S3a'da iş bağlıyor, tarama 1b
    /// kapatıyordu). Tarama karar katmanındaki satıra dokunmaz: satır, olay ve gap aynı kalır.</summary>
    [Fact]
    public async Task Sink_duserse_onay_isi_kapatir_tarama_dokunmaz()
    {
        var s = await SeedAsync();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        var receipt = Receipt(s.LicenseId, s.ShopperId, 450m, tx.OccurredAt.AddMinutes(10));
        // Sink düştü: hareketin satırı yok.
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        await ApproveAsync(receipt);
        var closed = await RowAsync(tx.Id);
        (closed.PaymentId, closed.Status, closed.Decision, closed.DecisionRevision, closed.DecidedVia).Should().Be(
            ((Guid?)receipt.Id, PaymentMatchStatus.ConfirmedByHuman, PaymentMatchDecision.ClosedByReceipt, 1,
                (BankDecisionSurface?)BankDecisionSurface.ReceiptApproval),
            "ön koşul: onay işi satırı kararla aynı kayıtta kapattı");
        var evaluated = (await EventsAsync()).Should().ContainSingle().Subject;
        (evaluated.Action, evaluated.ActorKind, evaluated.Surface, evaluated.TxId).Should().Be((BankDecisionActions.Evaluated,
            BankDecisionActorKind.System, BankDecisionSurface.ReceiptApproval, (Guid?)tx.Id));
        closed.CreatedAt.Should().Be(evaluated.CreatedAt, "ara None satırı yok: satır olayla aynı kayıtta doğdu");

        await SweepAsync();

        (await RowAsync(tx.Id)).Should().BeEquivalentTo(closed, o => o.Excluding(m => m.BankTransaction),
            "tarama karar katmanındaki satıra dokunmaz");
        (await EventsAsync()).Should().ContainSingle("tarama olay yazmaz");
        (await CountAsync(db => db.PaymentMatchGaps)).Should().Be(0);
    }

    [Fact]
    public async Task Unmatched_yeniden_degerlendirmesi_araya_giren_kapatmayla_carpisinca_dokunmaz()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var tx = Incoming(s.LicenseId, 450m, now.AddHours(-2), "EFT GELEN", hash);
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            // Değerlendirmede öneri ve aday yoktu (Unmatched); bağ ondan sonra kuruldu ve öneri üretir.
            db.PaymentMatches.Add(Row(s.LicenseId, tx, PaymentMatchDecision.Unmatched));
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.CustomerId, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.BankConfirm, CreatedAt = now.AddMinutes(-30), LastConfirmedAt = now.AddMinutes(-30),
            });
            await db.SaveChangesAsync();
        }
        var race = new RaceSaveHook();
        race.Once(async saving =>
        {
            // Kanca soruya döndüren kayıtta olmalı: kurulum öneri üretmeseydi "yalnız kanıt" kaydı da jetonla reddedilir, aşağıdaki
            // iddialar Reevaluated yolu hiç koşmadan tutardı.
            saving.ChangeTracker.Entries<BankDecisionEvent>().Should().Contain(
                e => e.State == EntityState.Added && e.Entity.Action == BankDecisionActions.Reevaluated,
                "kanca yeniden değerlendirmenin Reevaluated kaydında tetiklenmeli");
            // Yayıncı aynı anda "Müşteri ödemesi değil" der (Görev 17'nin dismiss'i; Karar 2: izlenen satır ve olay tek kayıtta,
            // jeton ilerler) ve yeniden değerlendirmenin kaydından önce commit eder.
            await using var panel = NewDb();
            var row = await panel.PaymentMatches.SingleAsync(m => m.BankTransactionId == tx.Id);
            row.Decision = PaymentMatchDecision.Dismissed;
            row.DecisionRevision++;
            row.DismissReason = BankDismissReason.OwnTransfer;
            row.DecidedVia = BankDecisionSurface.Panel;
            panel.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, CreatedAt = DateTimeOffset.UtcNow, TxId = tx.Id,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel, Action = BankDecisionActions.Dismissed,
                ReasonCode = BankDismissReason.OwnTransfer.ToString(), RuleVersion = BankAutoApproveRule.Version,
            });
            await panel.SaveChangesAsync();
        });
        await using var reevaluator = NewDb(race);

        var reasked = await BankServiceGraph.Build(reevaluator, _bank).Decisions
            .ReevaluateUnmatchedAsync(tx.Id, BankDecisionSurface.Sweep, CancellationToken.None);

        reasked.Should().BeFalse("kapatma commit etti; yeniden deneme satırı Unmatched bulmadı");
        race.ConcurrencyFailures.Should().Be(1, "jeton yeniden değerlendirmenin kaydını reddetti");
        var stored = await RowAsync(tx.Id);
        (stored.Decision, stored.DecisionRevision, stored.DismissReason, stored.Status, stored.ProposedWpfCustomerId, stored.Evidence)
            .Should().Be((PaymentMatchDecision.Dismissed, 2, (BankDismissReason?)BankDismissReason.OwnTransfer,
                PaymentMatchStatus.NoProposal, (Guid?)null, (string?)"no-signal"),
                "satır kapatmanın bıraktığı gibi; yeniden değerlendirmenin hesabı yazılmadı");
        (await EventsAsync()).Select(e => e.Action).Should().Equal(new[] { BankDecisionActions.Dismissed }, "Reevaluated yazılmaz");
        reevaluator.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Should().BeEmpty();
    }

    /// <summary>S4 planı Karar 7: <c>Evaluated</c> ve <c>Reevaluated</c>'ın <c>DetailsJson</c>'ında ilk anahtar <c>decision</c>, ikinci
    /// <c>proposed</c> (satırın önerisi yazıldı mı; olayın <c>WpfCustomerId</c>'siyle aynı kaynak, KVKK silmesi o alanı boşaltınca
    /// ölçüm buradan okur). Kullanıcı adlı havale önerili (<c>true</c>), sinyalsiz havale önerisiz (<c>false</c>); IBAN bağı sonradan
    /// kurulan <c>Unmatched</c> satırın yeniden değerlendirmesi önerili <c>Reevaluated</c> yazar (<c>true</c>).</summary>
    [Fact]
    public async Task Evaluated_ve_Reevaluated_proposed_anahtari_ikinci_sirada_onerinin_varligi()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var proposedTx = Incoming(s.LicenseId, 450m, now.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        var silentTx = Incoming(s.LicenseId, 450m, now.AddHours(-1), $"EFT GELEN {Guid.NewGuid():N}", hash: null);
        var unmatchedTx = Incoming(s.LicenseId, 450m, now.AddHours(-2), "EFT GELEN", hash);
        await using (var db = NewDb())
        {
            db.BankTransactions.AddRange(proposedTx, silentTx, unmatchedTx);
            // Değerlendirmede öneri ve aday yoktu (Unmatched); bağ ondan sonra kuruldu ve öneri üretir.
            db.PaymentMatches.Add(Row(s.LicenseId, unmatchedTx, PaymentMatchDecision.Unmatched));
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.CustomerId, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.BankConfirm, CreatedAt = now.AddMinutes(-30), LastConfirmedAt = now.AddMinutes(-30),
            });
            await db.SaveChangesAsync();
        }

        await using (var db = NewDb())
        {
            var decisions = BankServiceGraph.Build(db, _bank).Decisions;
            (await decisions.EvaluateAsync(proposedTx, BankDecisionSurface.Sink, CancellationToken.None))
                .Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: kullanıcı adı önerisi");
        }
        await using (var db = NewDb())
        {
            var decisions = BankServiceGraph.Build(db, _bank).Decisions;
            (await decisions.EvaluateAsync(silentTx, BankDecisionSurface.Sink, CancellationToken.None))
                .Should().Be(BankEvaluationOutcome.Unmatched, "ön koşul: sinyal yok");
        }
        await using (var db = NewDb())
            (await BankServiceGraph.Build(db, _bank).Decisions
                    .ReevaluateUnmatchedAsync(unmatchedTx.Id, BankDecisionSurface.Sweep, CancellationToken.None))
                .Should().BeTrue("ön koşul: IBAN bağı öneri üretti, satır soruya döndü");

        var events = await EventsAsync();
        var cases = new[]
        {
            (Tx: proposedTx.Id, Action: BankDecisionActions.Evaluated, Decision: "awaiting", Proposed: true),
            (Tx: silentTx.Id, Action: BankDecisionActions.Evaluated, Decision: "unmatched", Proposed: false),
            (Tx: unmatchedTx.Id, Action: BankDecisionActions.Reevaluated, Decision: "awaiting", Proposed: true),
        };
        foreach (var c in cases)
        {
            var e = events.Should().ContainSingle(x => x.TxId == c.Tx && x.Action == c.Action, c.Action).Subject;
            e.WpfCustomerId.HasValue.Should().Be(c.Proposed, "proposed olayın WpfCustomerId'siyle aynı kaynaktan");
            using var details = JsonDocument.Parse(e.DetailsJson!);
            details.RootElement.EnumerateObject().Select(p => p.Name).Take(2).Should().Equal(new[] { "decision", "proposed" },
                $"{c.Action}: karar ilk, önerinin varlığı ikinci anahtar");
            details.RootElement.GetProperty("decision").GetString().Should().Be(c.Decision, c.Action);
            details.RootElement.GetProperty("proposed").GetBoolean().Should().Be(c.Proposed, c.Action);
        }
    }

    /// <summary>(7) Plan dışı (Görev 11 incelemesi; kontrolcü notu, Review Focus 5: merge'le canlı yüzey). Dekont onayının işi prod'da
    /// her onaydan sonra koşar ve önce karar servisine sorar (<see cref="BankPaymentDecisionService.ReconcileReceiptAsync"/>); prod'da
    /// hiçbir lisans <c>enabled</c> değildir. Bayrağı kapalı lisansta (<c>Since</c> ve eşleştirmeye açık bağlantı duruyor) servis yalnız
    /// dekontu ve kapıyı okuyup false döner: işlem açmaz (paylaşımlı karar kilidinin <c>sp_getapplock</c>'u yalnız açık işlemde alınır),
    /// plan, satır ve hareket okunmaz. Ardından iş bugünkü gölge yolunu koşar: dekont tek adaya karar katmanının dışında bağlanır, olay
    /// yok. Aday Karar 12'nin dalındadır (<c>Since</c>'ten yeni, öneri dekontun müşterisi): kapı plandan sonra okunsaydı plan okunur,
    /// işlemin içinde okunsaydı işlem açılırdı. InMemory koruması
    /// (<c>PaymentMatchReconcileJobTests.Since_oncesi_aday_ve_enabled_olmayan_lisans_golge_yolu</c>) yalnız sonucu sabitler: orada işlem
    /// ve kilit hiç yoktur.</summary>
    [Fact]
    public async Task Enabled_olmayan_lisansta_onay_isinin_sorusu_islem_acmaz_kapinin_otesini_okumaz()
    {
        var s = await SeedAsync(enabled: false);
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        // Önerinin müşterisinin dekontu: tek tutar ve zaman adayı bu hareket.
        var receipt = Receipt(s.LicenseId, s.ShopperId, 450m, tx.OccurredAt.AddMinutes(10));
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var probe = new CommandProbe();

        await using (var db = NewDb(probe))
            (await BankServiceGraph.Build(db, _bank).Decisions.ReconcileReceiptAsync(receipt.Id, CancellationToken.None))
                .Should().BeFalse("enabled olmayan lisans dalın hâli değil: iş bugünkü gölge yolunu koşar");

        probe.Transactions.Should().Be(0, "işlem açılmaz: paylaşımlı karar kilidi yalnız açık işlemde alınır");
        probe.Commands.Should().HaveCount(2, "kapı okumasının ötesinde sorgu yok: dekont ve lisansın soru hâli");
        probe.Tables.Should().BeEquivalentTo(new[] { "Payments", "Licenses" }, "plan, satır ve hareket okunmaz");

        await ApproveAsync(receipt);

        var row = await RowAsync(tx.Id);
        (row.PaymentId, row.Decision, row.DecisionRevision).Should().Be(((Guid?)receipt.Id, PaymentMatchDecision.None, 0),
            "iş gölge yolunu koştu: bağ karar katmanının dışında");
        (await EventsAsync()).Should().BeEmpty("gölge yolu olay yazmaz");
        (await GapsAsync()).Should().BeEmpty();
    }

    private sealed record Seeded(Guid LicenseId, Guid CustomerId, Guid ShopperId, Guid OtherCustomerId, Guid OtherShopperId);

    private LicenseDbContext NewDb(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptors.Length > 0) options.AddInterceptors(interceptors);
        return new LicenseDbContext(options.Options);
    }

    /// <summary>Lisans (bayrak, <c>Since</c>), eşleştirmeye açık Obifin bağlantısı, iki müşteri ve ikisinin shopper bağı. Kimlik
    /// alanları ve telefonlar üretilir.</summary>
    private async Task<Seeded> SeedAsync(bool enabled = true, DateTimeOffset? since = null)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"be-{Guid.NewGuid():N}@example.com", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"be-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = enabled,
            BankQuestionsSince = since ?? now.AddDays(-3),
        };
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = "ornek_musteri34",
            FullName = "Ornek Musteri", UpdatedAt = now,
        };
        var other = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = "mehmet_k", UpdatedAt = now,
        };
        var shopper = NewShopper("Ornek Musteri", now);
        var otherShopper = NewShopper("Baska Musteri", now);
        await using var db = NewDb();
        db.Customers.Add(owner);
        db.Licenses.Add(license);
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://example.invalid", UserCode = $"u-{Guid.NewGuid():N}@x",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        db.WpfCustomerProjections.AddRange(customer, other);
        db.Shoppers.AddRange(shopper, otherShopper);
        db.ShopperBroadcasterLinks.AddRange(
            new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "youtube",
                Username = "ornek_musteri34", WpfCustomerId = customer.Id, JoinedAt = now,
            },
            new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = otherShopper.Id, LicenseId = license.Id, Platform = "youtube",
                Username = "mehmet_k", WpfCustomerId = other.Id, JoinedAt = now,
            });
        await db.SaveChangesAsync();
        return new Seeded(license.Id, customer.Id, shopper.Id, other.Id, otherShopper.Id);
    }

    private static Shopper NewShopper(string fullName, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), FullName = fullName, Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
        Address = "-", CreatedAt = now, UpdatedAt = now,
    };

    private static BankTransaction Incoming(Guid licenseId, decimal amount, DateTimeOffset at, string description, string? hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
        Description = description, TransactionCode = "FT", FetchedAt = at,
        // KVKK Ö-7 kesmesinden sonraki çekim: özet geçerli IBAN'dan.
        CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
    };

    /// <summary>Shopper'ın onaylı dekontu (gönderen adı açıklamalarda geçmez).</summary>
    private static Payment Receipt(Guid licenseId, Guid shopperId, decimal amount, DateTimeOffset paidAt) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ShopperId = shopperId, PayerName = "DEKONT GONDEREN", Amount = amount,
        PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovedAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Hareketin satırı: öneri yok, verilen karar.</summary>
    private static PaymentMatch Row(Guid licenseId, BankTransaction tx, PaymentMatchDecision decision) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
        Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
        Decision = decision, DecisionRevision = decision == PaymentMatchDecision.None ? 0 : 1,
        CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    private async Task<BankIbanState> StateAsync(Guid licenseId, string hash)
    {
        await using var db = NewDb();
        return await db.BankIbanStates.AsNoTracking().SingleAsync(x => x.LicenseId == licenseId && x.IbanHash == hash);
    }

    private async Task<PaymentMatchGap> GapAsync(Guid id)
    {
        await using var db = NewDb();
        return await db.PaymentMatchGaps.AsNoTracking().SingleAsync(g => g.Id == id);
    }

    private async Task<List<PaymentMatchGap>> GapsAsync()
    {
        await using var db = NewDb();
        return await db.PaymentMatchGaps.AsNoTracking().ToListAsync();
    }

    private async Task<PaymentMatch> RowAsync(Guid transactionId)
    {
        await using var db = NewDb();
        return await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == transactionId);
    }

    private async Task<List<BankDecisionEvent>> EventsAsync()
    {
        await using var db = NewDb();
        return await db.BankDecisionEvents.AsNoTracking().ToListAsync();
    }

    private async Task<int> CountAsync<T>(Func<LicenseDbContext, IQueryable<T>> set)
    {
        await using var db = NewDb();
        return await set(db).CountAsync();
    }

    /// <summary>Dekont onayının bağdaştırma işi, kendi bağlamında (<see cref="PaymentMatchReconcileJob"/>, S3b planı Görev 11:
    /// <c>enabled</c> lisansta <c>Since</c>'ten yeni tek adayda karar servisi, öbür hâllerde gölge yolu
    /// <see cref="PaymentMatchReconciler.ReconcileApprovalAsync"/>).</summary>
    private async Task ApproveAsync(Payment receipt)
    {
        await using var db = NewDb();
        await BankServiceGraph.Build(db, _bank).Job.RunAsync(receipt.Id, CancellationToken.None);
    }

    /// <summary>Lisansın soru bayrağını açar; <c>Since</c> değişmez (bayrağı kapatıp açmak onu sıfırlamaz, tasarım §3).</summary>
    private async Task EnableAsync(Guid licenseId)
    {
        await using var db = NewDb();
        await db.Licenses.Where(l => l.Id == licenseId).ExecuteUpdateAsync(u => u.SetProperty(l => l.BankQuestionsEnabled, true));
    }

    /// <summary>Telafi taraması kendi bağlamında (1b: <see cref="BankEvaluationQueue.Pending"/>).</summary>
    private async Task SweepAsync()
    {
        await using var db = NewDb();
        await BankServiceGraph.Build(db, _bank).Sweep.RunAsync(CancellationToken.None);
    }

    /// <summary>Olayın <c>DetailsJson</c>'ındaki dekont adayı ve onu tutan gap.</summary>
    private static (Guid? ReceiptPaymentId, Guid? GapId) ReceiptOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        static Guid? GuidOrNull(JsonElement x) => x.ValueKind == JsonValueKind.Null ? null : x.GetGuid();
        return (GuidOrNull(document.RootElement.GetProperty("receiptPaymentId")),
            GuidOrNull(document.RootElement.GetProperty("gapId")));
    }

    /// <summary>Kurulduğu sürece eklenmeyi bekleyen her olayın adını sütun sınırının (32) bir fazlasına uzatır: olayın kaydı SQL
    /// Server'da 2628 ile düşer.</summary>
    private sealed class OversizedEventAction : SaveChangesInterceptor
    {
        public bool Armed { get; set; } = true;
        public int Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed)
                foreach (var entry in eventData.Context!.ChangeTracker.Entries<BankDecisionEvent>()
                             .Where(e => e.State == EntityState.Added))
                {
                    entry.Entity.Action = entry.Entity.Action.PadRight(33, '_');
                    Fired++;
                }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Düşen kayıtların SQL Server hata numaralarını toplar (jeton çakışması bu olaya uğramaz).</summary>
    private sealed class FailedSaves : SaveChangesInterceptor
    {
        public List<int?> Numbers { get; } = new();

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Numbers.Add((eventData.Exception.InnerException as SqlException)?.Number);
            return Task.CompletedTask;
        }
    }

    /// <summary>Bağlamın EF komutlarını (okuma, yazma, skaler) ve başlattığı işlemleri sayar. Ham ADO.NET komutu (ör. karar kilidinin
    /// <c>sp_getapplock</c>'u, <see cref="BankDecisionAppLock"/>) görünmez; kilit yalnız açık işlemde alınır, işlem sayısı onu da
    /// kapsar.</summary>
    private sealed class CommandProbe : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();
        private int _transactions;

        public IReadOnlyList<string> Commands => _commands.ToArray();

        /// <summary>Komutların okuduğu tablolar (<c>FROM</c> ve <c>JOIN</c> adları), tekil.</summary>
        public IReadOnlyList<string> Tables => _commands
            .SelectMany(c => Regex.Matches(c, @"(?:FROM|JOIN) \[(\w+)\]").Select(m => m.Groups[1].Value))
            .Distinct().ToList();

        public int Transactions => Volatile.Read(ref _transactions);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData,
            DbTransaction result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _transactions);
            return ValueTask.FromResult(result);
        }
    }
}
