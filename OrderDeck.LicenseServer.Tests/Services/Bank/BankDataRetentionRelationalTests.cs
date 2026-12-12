using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>BankDataRetentionJob gerçek SQL Server'da (göçlerle kurulmuş şema, FK'ler, CHECK kısıtları, eşzamanlılık jetonu):
/// saklama tablosu uygulanır, her imha partisi kaydını aynı işlemde yazar. Bu iş her gece prod verisi siler; alt sorgular
/// ("eşleşmeyen" = bağlı eşleşmesi olmayan; gerekçe metni için hareket üzerinde EXISTS), <c>COALESCE(LastConfirmedAt,
/// CreatedAt)</c>, çekim alt sınırı ve jetonlu eşleşme silmesi InMemory'de SQL'e çevrilmez.</summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankDataRetentionRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;
    public BankDataRetentionRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());
        _ = _factory.Services; // göçleri şimdi kur
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Saklama_tablosu_gercek_SQL_Serverda_uygulanir_ve_imha_kaydi_yazar()
    {
        var now = DateTimeOffset.UtcNow;
        var lic = Guid.NewGuid();
        long obifinId = 1;
        BankTransaction Tx(int ageDays, int? fetchedAgeDays = null) => new()
        {
            Id = Guid.NewGuid(), LicenseId = lic, ObifinId = obifinId++, ObifinAccountId = 6, BankaKodu = "qnb",
            Direction = BankTransactionDirection.Incoming, Amount = 10m, Currency = "TL", OccurredAt = now.AddDays(-ageDays),
            FetchedAt = now.AddDays(-(fetchedAgeDays ?? ageDays)), Description = "aciklama", CounterpartyName = "ad", RawJson = "{}",
        };
        PaymentMatch Match(BankTransaction tx, Guid? actual) => new()
        {
            Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id, ActualWpfCustomerId = actual, Evidence = "kanıt",
            DecidedAt = actual is null ? null : now, Layer = PaymentMatchLayer.NameAmount,
            Status = actual is null ? PaymentMatchStatus.Proposed : PaymentMatchStatus.ManualOnly,
            CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
        };
        CustomerIbanMemory Memory(DateTimeOffset createdAt, DateTimeOffset? lastConfirmedAt) => new()
        {
            Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = Guid.NewGuid(), IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = createdAt,
            LastConfirmedAt = lastConfirmedAt,
        };
        var expired = Tx(181); var unmatched = Tx(31); var linked = Tx(31); var young = Tx(10);
        var lateFetched = Tx(200, fetchedAgeDays: 1);
        // İşlem tarihi 40, çekim 10 gün önce: alt sınır geçti, çekimden 30 gün dolmadı. Süre çekim anına dönerse SQL'de de düşer.
        var unmatchedFetchedLater = Tx(40, fetchedAgeDays: 10); var linkedFetchedLater = Tx(40, fetchedAgeDays: 10);
        var expiredMatch = Match(expired, Guid.NewGuid()); var unmatchedMatch = Match(unmatched, null);
        unmatchedMatch.CreatedAt = now; // geç oluşturulmuş satır: gerekçe metni hareketin tarihine bağlı
        var linkedMatch = Match(linked, Guid.NewGuid());
        var unmatchedFetchedLaterMatch = Match(unmatchedFetchedLater, null);
        var linkedFetchedLaterMatch = Match(linkedFetchedLater, Guid.NewGuid());
        var staleConfirmed = Memory(now.AddMonths(-20), now.AddMonths(-12).AddDays(-1));
        var staleNeverConfirmed = Memory(now.AddMonths(-12).AddDays(-1), null);
        var fresh = Memory(now.AddMonths(-20), now.AddMonths(-1));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var customer = new Customer { Id = Guid.NewGuid(), Email = $"br-{Guid.NewGuid():N}@example.test", Name = "Saklama",
                PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now };
            db.Customers.Add(customer);
            db.Licenses.Add(new License { Id = lic, CustomerId = customer.Id, LicenseKey = "br-" + Guid.NewGuid().ToString("N")[..12],
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1) });
            db.BankTransactions.AddRange(expired, unmatched, linked, young, lateFetched, unmatchedFetchedLater, linkedFetchedLater);
            db.PaymentMatches.AddRange(expiredMatch, unmatchedMatch, linkedMatch, unmatchedFetchedLaterMatch, linkedFetchedLaterMatch);
            db.PaymentMatchGaps.Add(new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = lic, PaymentId = Guid.NewGuid(),
                CreatedAt = now.AddDays(-181) });
            db.CustomerIbanMemories.AddRange(staleConfirmed, staleNeverConfirmed, fresh);
            await db.SaveChangesAsync();
        }

        BankRetentionResult r;
        using (var scope = _factory.Services.CreateScope())
            r = await scope.ServiceProvider.GetRequiredService<BankDataRetentionJob>().RunAsync(CancellationToken.None);

        (r.TransactionsDeleted, r.MatchesDeleted, r.GapsDeleted, r.IbanMemoriesDeleted).Should().Be((1, 1, 1, 2));
        r.UnmatchedDescriptionsPurged.Should().Be(2, "öneri eşleşme değildir; bağlı olanın açıklaması kalır");
        (r.RawPurged, r.EvidencePurged).Should().Be((4, 2));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.BankTransactions.AnyAsync(t => t.Id == expired.Id)).Should().BeFalse();
            (await db.PaymentMatches.AnyAsync(m => m.Id == expiredMatch.Id)).Should().BeFalse();
            var u = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == unmatched.Id);
            (u.Description, u.CounterpartyName, u.RawJson).Should().Be(((string?)null, (string?)null, (string?)null));
            (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == unmatchedMatch.Id)).Evidence
                .Should().BeNull("gerekçe metni hareketin açıklamasıyla gider");
            var l = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == linked.Id);
            l.Description.Should().Be("aciklama");
            l.RawJson.Should().BeNull("ham kayıt 30 günde gider");
            (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == linkedMatch.Id)).Evidence.Should().Be("kanıt");
            (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == young.Id)).RawJson.Should().Be("{}");
            var late = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == lateFetched.Id);
            (late.RawJson, late.Description).Should().Be(("{}", "aciklama"), "çekimden 7 gün geçmeden dokunulmaz");
            var uf = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == unmatchedFetchedLater.Id);
            (uf.RawJson, uf.Description, uf.CounterpartyName).Should().Be(((string?)null, (string?)null, (string?)null),
                "süre çekim anından değil işlem tarihinden");
            uf.DescriptionPurgedAt.Should().NotBeNull();
            (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == unmatchedFetchedLaterMatch.Id)).Evidence.Should().BeNull();
            var lf = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == linkedFetchedLater.Id);
            (lf.RawJson, lf.Description, lf.DescriptionPurgedAt).Should().Be(((string?)null, "aciklama", (DateTimeOffset?)null));
            (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == linkedFetchedLaterMatch.Id)).Evidence.Should().Be("kanıt");
            (await db.CustomerIbanMemories.Select(m => m.Id).ToListAsync()).Should().BeEquivalentTo(new[] { fresh.Id });
            var records = await db.DataDestructionRecords.AsNoTracking().ToListAsync();
            records.Should().OnlyContain(x => x.Trigger == DataDestruction.Triggers.Retention);
            records.Where(x => x.Action != DataDestruction.Actions.RunCompleted).Should().OnlyContain(x => x.LicenseId == lic);
            records.Where(x => x.Action != DataDestruction.Actions.RunCompleted).Select(x => (x.Target, x.RowCount))
                .Should().BeEquivalentTo(new[]
                {
                    ("BankTransactions", 1), ("PaymentMatches", 1), ("PaymentMatchGaps", 1), ("BankTransactions.RawJson", 4),
                    ("BankTransactions.Description+CounterpartyName", 2), ("PaymentMatches.Evidence", 2), ("CustomerIbanMemories", 2),
                });
            records.Should().ContainSingle(x => x.Action == DataDestruction.Actions.RunCompleted && x.Target == BankDataRetentionJob.JobId);
        }
    }

    /// <summary>Lisans ve sahibi (lisans FK'lı tablolar için).</summary>
    private static Guid SeedLicense(LicenseDbContext db, DateTimeOffset now)
    {
        var customer = new Customer { Id = Guid.NewGuid(), Email = $"br-{Guid.NewGuid():N}@example.test", Name = "Saklama",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now };
        var licenseId = Guid.NewGuid();
        db.Customers.Add(customer);
        db.Licenses.Add(new License { Id = licenseId, CustomerId = customer.Id, LicenseKey = "br-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1) });
        return licenseId;
    }

    [Fact]
    public async Task Hareket_180_gunde_silinince_banka_odemesi_tahsis_bakiye_olay_ve_kargo_adimi_kalir_soru_duser()
    {
        // (koruma; spec §12 "180. gün ... silmeleri reddedilmez", §15 S4 test listesi) gerçek FK'larla: hareket ve bekleyen soru
        // gider; banka ödemesi, tahsisi (Payment'a kaskad), bakiye satırı (projeksiyona FK), olay ve kargo adımı (Payment'a
        // kaskad) aynen kalır. Kaskad ya da FK düşüşü burada kırmızı olurdu.
        var now = DateTimeOffset.UtcNow;
        var txId = Guid.NewGuid(); var paymentId = Guid.NewGuid(); var questionId = Guid.NewGuid();
        var allocationId = Guid.NewGuid(); var balanceId = Guid.NewGuid(); var eventId = Guid.NewGuid(); var stepId = Guid.NewGuid();
        var occurred = now.AddDays(-181);
        Guid lic, customerId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            lic = SeedLicense(db, now);
            var customer = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = $"m-{Guid.NewGuid():N}",
                FullName = "Saklama Musteri", UpdatedAt = now,
            };
            customerId = customer.Id;
            db.WpfCustomerProjections.Add(customer);
            db.BankTransactions.Add(new BankTransaction
            {
                Id = txId, LicenseId = lic, ObifinId = 1, ObifinAccountId = 6, BankaKodu = "qnb",
                Direction = BankTransactionDirection.Incoming, Amount = 10m, Currency = "TL", OccurredAt = occurred,
                FetchedAt = occurred, Description = "aciklama", CounterpartyName = "ad", RawJson = "{}",
            });
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = questionId, LicenseId = lic, BankTransactionId = txId, Evidence = "kanıt", Layer = PaymentMatchLayer.NameAmount,
                Status = PaymentMatchStatus.Proposed, Decision = PaymentMatchDecision.Awaiting, CreatedAt = occurred,
                UpdatedAt = occurred,
            });
            db.Payments.Add(new Payment
            {
                Id = paymentId, LicenseId = lic, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
                ApprovalSource = PaymentApprovalSource.BankHuman, Amount = 10m, PaidAt = occurred, PayerName = "",
                ReferansNo = $"bank:{txId:N}:1", ApprovedAt = occurred, BankTransactionId = txId, WpfCustomerId = customerId,
                CreatedAt = occurred, UpdatedAt = occurred,
            });
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = allocationId, LicenseId = lic, PaymentId = paymentId, ExpectationId = Guid.NewGuid(),
                Kind = PaymentAllocationKind.Payment, Amount = 10m, CreatedAt = occurred,
            });
            db.CustomerBalanceTransactions.Add(new CustomerBalanceTransaction
            {
                Id = balanceId, LicenseId = lic, WpfCustomerId = customerId, Amount = 5m, Kind = "manual-adjustment",
                CreatedByCustomerId = Guid.NewGuid(), CreatedAt = occurred,
            });
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = eventId, LicenseId = lic, CreatedAt = occurred, TxId = txId, PaymentId = paymentId,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel,
                Action = BankDecisionActions.Confirmed, RuleVersion = 1, WpfCustomerId = customerId,
            });
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = stepId, PaymentId = paymentId, LicenseId = lic, CustomerKey = $"{Guid.NewGuid():N}",
                State = PaymentShipmentStepState.Waiting, CreatedAt = occurred, StateChangedAt = occurred,
            });
            await db.SaveChangesAsync();
        }

        BankRetentionResult r;
        using (var scope = _factory.Services.CreateScope())
            r = await scope.ServiceProvider.GetRequiredService<BankDataRetentionJob>().RunAsync(CancellationToken.None);

        (r.TransactionsDeleted, r.MatchesDeleted).Should().Be((1, 1));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.BankTransactions.AnyAsync(t => t.Id == txId)).Should().BeFalse();
            (await db.PaymentMatches.AnyAsync(m => m.Id == questionId)).Should().BeFalse("bekleyen soru hareketle düşer");
            var p = await db.Payments.AsNoTracking().SingleAsync(x => x.Id == paymentId);
            (p.Status, p.BankTransactionId, p.WpfCustomerId, p.Amount).Should().Be((PaymentStatus.Approved, (Guid?)txId,
                (Guid?)customerId, 10m));
            (await db.PaymentExpectationAllocations.AsNoTracking().SingleAsync(x => x.Id == allocationId)).PaymentId
                .Should().Be(paymentId);
            (await db.CustomerBalanceTransactions.AsNoTracking().SingleAsync(x => x.Id == balanceId)).Amount.Should().Be(5m);
            var e = await db.BankDecisionEvents.AsNoTracking().SingleAsync(x => x.Id == eventId);
            (e.TxId, e.PaymentId, e.WpfCustomerId).Should().Be(((Guid?)txId, (Guid?)paymentId, (Guid?)customerId));
            (await db.PaymentShipmentSteps.AsNoTracking().SingleAsync(x => x.Id == stepId)).State
                .Should().Be(PaymentShipmentStepState.Waiting);
        }
    }

    [Fact]
    public async Task Kosu_kaydi_SQL_Serverda_yazilir_uzunluk_tasmaz()
    {
        // (koruma) Karar 13: ölçüt nvarchar(100) sütuna girer. Eski biçim iki yeni süreyle ≈ 112 karakter olurdu: SQL Server
        // yazımı reddeder (InMemory uzunluğu sınamaz) ve iş her gün düşerdi.
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            SeedLicense(db, now);
            await db.SaveChangesAsync();
        }

        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<BankDataRetentionJob>().RunAsync(CancellationToken.None);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var run = await db.DataDestructionRecords.AsNoTracking()
                .SingleAsync(x => x.Action == DataDestruction.Actions.RunCompleted && x.Target == BankDataRetentionJob.JobId);
            run.Criterion.Should().NotBeEmpty();
            run.Criterion.Length.Should().BeLessThanOrEqualTo(100);
            char.IsLetter(run.Criterion[0]).Should().BeTrue("CSV formül kuralı");
        }
    }
}
