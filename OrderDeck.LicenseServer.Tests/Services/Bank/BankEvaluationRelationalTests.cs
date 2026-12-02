using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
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
/// Değerlendirme dekont onayının bağdaştırmasıyla yarışır: değerlendirme önce commit ederse eşleştiricinin satırı 2601'le
/// kazananı döner, bağdaştırıcının bayat seçimi (K2) bir kez yeniden denenir ve <c>taken</c> (K3) hareketi eler, dekont gap'e
/// düşer. (4) Taramanın 1b kuyruğu (<see cref="BankEvaluationQueue.Pending"/>) SQL'e çevrilir. Yarışlar sıraya dayanır
/// (<see cref="RaceSaveHook"/>): paylaşımlı karar kilitleri birbirini beklemez. Testcontainers kullanır; CI ubuntu işinde koşar.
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

    [Fact]
    public async Task Degerlendirme_ile_onay_bagdastirmasi_yarisinda_dekont_gape_duser()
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
        BankEvaluationOutcome? evaluated = null;
        race.Once(async () =>
        {
            await using var sinkDb = NewDb();
            evaluated = await BankServiceGraph.Build(sinkDb, _bank).Decisions
                .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        });
        var matcherLog = new LogRecorder<PaymentMatcher>();
        var reconcilerLog = new LogRecorder<PaymentMatchReconciler>();
        await using var jobDb = NewDb(race);
        var reconciler = new PaymentMatchReconciler(jobDb, new PaymentMatcher(jobDb, Options.Create(_bank), matcherLog),
            Options.Create(_bank), reconcilerLog);

        await reconciler.ReconcileApprovalAsync(receipt, CancellationToken.None);

        evaluated.Should().Be(BankEvaluationOutcome.Awaiting, "değerlendirme bağdaştırmanın kaydından önce commit etti");
        matcherLog.Entries.Should().Contain(e => e.Message.Contains("eşzamanlı başka bir çağrı yazdı"),
            "MatchAsync 2601: kazananın satırı döner");
        reconcilerLog.Entries.Where(e => e.Message.Contains("yeniden deneniyor")).Should().ContainSingle()
            .Which.Message.Should().Contain("StaleCandidateException", "K2: kazanan satır karar katmanında");
        await using var verify = NewDb();
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync();
        (row.Decision, row.PaymentId, row.ActualWpfCustomerId, row.DecidedAt).Should().Be(
            (PaymentMatchDecision.Awaiting, (Guid?)null, (Guid?)null, (DateTimeOffset?)null), "soruya dekont bağlanmaz");
        var gap = (await verify.PaymentMatchGaps.AsNoTracking().ToListAsync())
            .Should().ContainSingle("K3: yeniden denemenin seçimi hareketi aday saymaz, dekont gap'e düşer").Subject;
        (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be(
            (receipt.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null));
        (await verify.BankDecisionEvents.AsNoTracking().CountAsync()).Should().Be(1);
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
}
