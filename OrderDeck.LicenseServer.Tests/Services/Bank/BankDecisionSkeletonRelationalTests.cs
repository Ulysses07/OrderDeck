using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Karar iskeletinin kilit sonrası okuması GERÇEK SQL Server'da, RCSI açık (S4 planı Görev 1, Karar 2 "Koşul" ve Karar 3): bir
/// silme, durdurma ya da kill switch lisansın karar kilidini özel alıp yazar ve commit etmeden tutar; karar yazarı hareketi ve hâli
/// kilitten önce (RCSI'da eski sürümüyle) okur, paylaşımlı kilitte bekler (<see cref="AppLockWaiterProbe"/>), sonra tutan commit
/// eder. (1) Açıklaması silinen hareket kilitten sonra silinmiş görülür: kanıt ve öneri yazılmaz (Karar 4(3) dalı). (2) Durdurulan
/// bağlantıda "Evet" kilit altı kapıda 409 <c>matching-stopped</c> alır, ödeme, bağ, IBAN durumu ve olay yok. (3) Bayrağı kapanan
/// lisansta değerlendirme satır yazmaz (<see cref="BankEvaluationOutcome.GaveUp"/>). (4) Dekont onayı kilitte beklerken dekont
/// kilitsiz yoldan reddedilir: kilitten sonraki ayrı (izlemesiz) okuma reddi görür, onay hiçbir şey yazmaz. Önce sonuç, en sonda
/// bekleme iddia edilir. (5) Kilitsiz: onay bağdaştırmasının aday seçimi onayı kaldırılmış hesabın hareketini eler (yüklemin SQL
/// çevirisi; S4 kontrolcü kararı 24). (6) Bayrağı kilit beklenirken kapanan lisansta gecikmeli bağdaştırma yazmaz (kilit altı
/// kapının questions-off kolu). Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankDecisionSkeletonRelationalTests : IAsyncLifetime
{
    /// <summary>Tutanın özel kilit sınırı ve probun üst sınırı: tam paketin yükü altında da bekleyenin görülmesine yeter.</summary>
    private static readonly TimeSpan WaiterWait = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    public BankDecisionSkeletonRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Kilit_beklerken_aciklamasi_silinen_hareket_silinmis_gorulur_kanit_ve_oneri_yok()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: RCSI açık (prod gibi)");
        var s = await SeedAsync();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        tx.CounterpartyName = "ORNEK MUSTERI";
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            await db.SaveChangesAsync();
        }

        await using var holder = NewDb();
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireExclusiveAsync(holder, s.LicenseId, WaiterWait, CancellationToken.None);
        var purgedAt = DateTimeOffset.UtcNow;
        await holder.BankTransactions.Where(t => t.Id == tx.Id).ExecuteUpdateAsync(u => u
            .SetProperty(t => t.Description, (string?)null)
            .SetProperty(t => t.CounterpartyName, (string?)null)
            .SetProperty(t => t.DescriptionPurgedAt, (DateTimeOffset?)purgedAt));
        await using var evaluator = NewDb();
        var evaluation = BankServiceGraph.Build(evaluator, _bank).Decisions
            .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaiterWait, CancellationToken.None);
        await held.CommitAsync();

        var outcome = await evaluation;

        outcome.Should().Be(BankEvaluationOutcome.Unmatched, "kilitten sonra okunan hareketin açıklaması silinmiş: Karar 4(3)");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.Evidence, row.ProposedWpfCustomerId, row.Status).Should().Be((PaymentMatchDecision.Unmatched,
            (string?)null, (Guid?)null, PaymentMatchStatus.NoProposal), "silinmiş açıklamanın metninden kanıt ve öneri yazılmaz");
        var evaluated = (await EventsAsync(s.LicenseId)).Should().ContainSingle().Subject;
        (evaluated.Action, evaluated.WpfCustomerId).Should().Be((BankDecisionActions.Evaluated, (Guid?)null));
        waited.Should().BeTrue("değerlendirme silmenin özel kilidinde bekledi");
    }

    [Fact]
    public async Task Kilit_beklerken_durdurulan_baglantida_Evet_matching_stopped_odeme_yok()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: RCSI açık (prod gibi)");
        var s = await SeedAsync();
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash);
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(Awaiting(s.LicenseId, tx, s.CustomerId));
            await db.SaveChangesAsync();
        }
        var before = await RowAsync(tx.Id);

        await using var holder = NewDb();
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireExclusiveAsync(holder, s.LicenseId, WaiterWait, CancellationToken.None);
        await holder.ObifinConnections.Where(c => c.LicenseId == s.LicenseId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, ObifinConnectionStatus.Disabled));
        await using var confirmer = NewDb();
        var confirm = BankServiceGraph.Build(confirmer, _bank).Decisions.ConfirmAsync(s.LicenseId, tx.Id,
            new BankConfirmInput(s.CustomerId, 1, Guid.NewGuid(), null, null, []),
            new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), s.OwnerId, DataDestruction.AdminActor,
            CancellationToken.None);
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaiterWait, CancellationToken.None);
        await held.CommitAsync();

        var reply = await confirm;

        reply.Kind.Should().Be(BankDecisionReplyKind.MatchingStopped, "kilit altı kapı durdurmayı görür (K-6)");
        await using (var verify = NewDb())
        {
            (await verify.Payments.AsNoTracking().CountAsync(p => p.LicenseId == s.LicenseId && p.Source == PaymentSource.Bank))
                .Should().Be(0, "banka satırı yazılmaz");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
            (await verify.BankIbanStates.AsNoTracking().CountAsync(x => x.LicenseId == s.LicenseId)).Should().Be(0);
        }
        (await EventsAsync(s.LicenseId)).Should().NotContain(e => e.Action == BankDecisionActions.Confirmed);
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), "satır değişmez");
        waited.Should().BeTrue("\"Evet\" durdurmanın özel kilidinde bekledi");
    }

    [Fact]
    public async Task Kilit_beklerken_bayrak_kapanan_lisansta_degerlendirme_karar_satiri_yazmaz()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: RCSI açık (prod gibi)");
        var s = await SeedAsync();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            await db.SaveChangesAsync();
        }

        await using var holder = NewDb();
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireExclusiveAsync(holder, s.LicenseId, WaiterWait, CancellationToken.None);
        await holder.Licenses.Where(l => l.Id == s.LicenseId)
            .ExecuteUpdateAsync(u => u.SetProperty(l => l.BankQuestionsEnabled, false));
        await using var evaluator = NewDb();
        var evaluation = BankServiceGraph.Build(evaluator, _bank).Decisions
            .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaiterWait, CancellationToken.None);
        await held.CommitAsync();

        var outcome = await evaluation;

        outcome.Should().Be(BankEvaluationOutcome.GaveUp, "kilit altı kapı bayrağın kapandığını görür; 1b ve gölge yolu telafi eder");
        await using (var verify = NewDb())
            (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.BankTransactionId == tx.Id)).Should().Be(0,
                "karar satırı yazılmaz");
        (await EventsAsync(s.LicenseId)).Should().BeEmpty("Evaluated yazılmaz");
        waited.Should().BeTrue("değerlendirme kill switch'in özel kilidinde bekledi");
    }

    [Fact]
    public async Task Dekont_onayi_kilit_beklerken_kilitsiz_ret_commit_ederse_onay_yazilmaz_dekont_Rejected()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: RCSI açık (prod gibi)");
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        // Dekontun kişisine önerili tek açık soru: aynı tutar, pencere içinde. Onay yazsaydı soru dekontla kapanırdı.
        var question = Incoming(s.LicenseId, 450m, now.AddHours(-2), "EFT GELEN", hash: null);
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ShopperId = s.ShopperId, WpfCustomerId = s.CustomerId,
            PayerName = "DEKONT GONDEREN", Amount = 450m, PaidAt = now.AddHours(-1), ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = PaymentStatus.Pending, CreatedAt = now, UpdatedAt = now,
        };
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(question);
            db.PaymentMatches.Add(Awaiting(s.LicenseId, question, s.CustomerId));
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var questionBefore = await RowAsync(question.Id);

        await using var holder = NewDb();
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireExclusiveAsync(holder, s.LicenseId, WaiterWait, CancellationToken.None);
        await using var approver = NewDb();
        var approval = BankServiceGraph.Build(approver, _bank).Decisions.ApproveReceiptAsync(receipt.Id, s.OwnerId, choice: null,
            new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.ReceiptApproval), CancellationToken.None);
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaiterWait, CancellationToken.None);
        // Kilitsiz karar (düz dekont reddi): karar kilidini almaz, onay kilitte beklerken commit eder.
        await using (var rejecter = NewDb())
        {
            var r = await rejecter.Payments.SingleAsync(p => p.Id == receipt.Id);
            r.Status = PaymentStatus.Rejected;
            r.RejectedAt = DateTimeOffset.UtcNow;
            r.RejectedByCustomerId = s.OwnerId;
            r.RejectReason = "Dekont okunamadi";
            r.UpdatedAt = DateTimeOffset.UtcNow;
            await rejecter.SaveChangesAsync();
        }
        await held.RollbackAsync();

        var result = await approval;

        // Kilitten sonraki ayrı (izlemesiz) okuma reddi görür ve hiçbir şey yazmadan döner: yeniden denenecek bir çakışma doğmaz.
        result.Outcome.Should().Be(PaymentDecisionOutcome.NotPending, "kilitten sonra dekont beklemede değil");
        await using (var verify = NewDb())
        {
            var stored = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
            (stored.Status, stored.ApprovedAt, stored.ApprovalSource).Should().Be((PaymentStatus.Rejected, (DateTimeOffset?)null,
                (PaymentApprovalSource?)null), "ret kalır, onay ezmez");
            (await verify.PaymentExpectationAllocations.AsNoTracking().CountAsync(a => a.PaymentId == receipt.Id)).Should().Be(0,
                "tahsis yok");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0, "bağ yok");
        }
        (await RowAsync(question.Id)).Should().BeEquivalentTo(questionBefore, o => o.Excluding(m => m.BankTransaction),
            "soru kapanmaz");
        (await EventsAsync(s.LicenseId)).Should().NotContain(e => e.Action == BankDecisionActions.ReceiptClosed);
        waited.Should().BeTrue("dekont onayı tutanın özel kilidinde bekledi");
    }

    [Fact]
    public async Task Kilit_beklerken_bayrak_kapanan_lisansta_onay_bagdastirmasi_yazmaz()
    {
        // Gecikmeli bağdaştırmanın kilit altı kapısının questions-off kolu (S4 planı Karar 3): onaylı dekontun tek adayı var, kilitten
        // önceki kapı enabled görür ve bağdaştırma paylaşımlı kilitte bekler; kilidi tutan kill switch commit eder. Kilit altı kapı
        // bayrağın kapandığını görür: dal yazmaz (false), ClosedByReceipt satırı, HumanApproval bağı ve olay yok. Kapı olmasa plan
        // bayrağa bakmaz, dal yazardı.
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: RCSI açık (prod gibi)");
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var tx = Incoming(s.LicenseId, 450m, now.AddHours(-2), "HAVALE ornek_musteri34", $"{Guid.NewGuid():N}{Guid.NewGuid():N}");
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ShopperId = s.ShopperId, WpfCustomerId = s.CustomerId,
            PayerName = "DEKONT GONDEREN", Amount = 450m, PaidAt = tx.OccurredAt.AddMinutes(10), ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = PaymentStatus.Approved, ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
        };
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }

        await using var holder = NewDb();
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireExclusiveAsync(holder, s.LicenseId, WaiterWait, CancellationToken.None);
        await holder.Licenses.Where(l => l.Id == s.LicenseId)
            .ExecuteUpdateAsync(u => u.SetProperty(l => l.BankQuestionsEnabled, false));
        await using var reconciling = NewDb();
        var reconcile = BankServiceGraph.Build(reconciling, _bank).Decisions
            .ReconcileReceiptAsync(receipt.Id, CancellationToken.None);
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaiterWait, CancellationToken.None);
        await held.CommitAsync();

        var written = await reconcile;

        written.Should().BeFalse("kilit altı kapı bayrağın kapandığını görür (questions-off): dal yazmaz");
        await using (var verify = NewDb())
        {
            (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.BankTransactionId == tx.Id)).Should().Be(0,
                "ClosedByReceipt satırı yok");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0,
                "HumanApproval bağı yok");
        }
        (await EventsAsync(s.LicenseId)).Should().BeEmpty("olay yok");
        waited.Should().BeTrue("bağdaştırma kill switch'in özel kilidinde bekledi");
    }

    /// <summary>(5) Onay bağdaştırmasının aday seçimi onayı kaldırılmış hesabın hareketini SQL'de eler (S4 kontrolcü kararı 24, K-6):
    /// dekontla aynı tutar ve pencerede iki hareket, biri onayı kaldırılmış hesabın (lisansın <see cref="BankAccount"/> satırı,
    /// <c>ApprovedAt</c> boş), öbürü onaylı hesabın. Başka lisansta onaylı hesapla aynı <c>ObifinAccountId</c>'li onaysız satır var.
    /// Gölge yolu tek adayı, onaylı hesabın hareketini bağlar; onayı kaldırılmış hesabın hareketine bağ yok, gap yok. Eleme olmasa iki
    /// aday belirsizlik gap'i yazardı; yüklem lisanssız olsa onaylı hesap da elenir, gap yazılırdı.</summary>
    [Fact]
    public async Task Onay_bagdastirmasi_onayi_kaldirilmis_hesabin_hareketini_aday_saymaz()
    {
        var s = await SeedAsync();
        var other = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var revoked = Incoming(s.LicenseId, 450m, now.AddHours(-2), "EFT GELEN", hash: null);
        var approved = Incoming(s.LicenseId, 450m, now.AddHours(-2), "EFT GELEN", hash: null);
        approved.ObifinAccountId = revoked.ObifinAccountId + 1;
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ShopperId = s.ShopperId, WpfCustomerId = s.CustomerId,
            PayerName = "DEKONT GONDEREN", Amount = 450m, PaidAt = now.AddHours(-1), ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = PaymentStatus.Approved, ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
        };
        await using (var db = NewDb())
        {
            db.BankTransactions.AddRange(revoked, approved);
            db.Payments.Add(receipt);
            db.BankAccounts.AddRange(Account(s.LicenseId, revoked.ObifinAccountId, isApproved: false),
                Account(s.LicenseId, approved.ObifinAccountId, isApproved: true),
                Account(other.LicenseId, approved.ObifinAccountId, isApproved: false));
            await db.SaveChangesAsync();
        }

        await using (var db = NewDb())
            await BankServiceGraph.Build(db, _bank).Reconciler.ReconcileApprovalAsync(
                await db.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id), CancellationToken.None);

        await using var verify = NewDb();
        (await verify.PaymentMatches.AsNoTracking().Where(m => m.PaymentId == receipt.Id).Select(m => m.BankTransactionId)
            .ToListAsync()).Should().Equal(new[] { approved.Id }, "tek aday onaylı hesabın hareketi");
        (await verify.PaymentMatchGaps.AsNoTracking().CountAsync(g => g.PaymentId == receipt.Id)).Should().Be(0, "gap yok");
    }

    private static BankAccount Account(Guid licenseId, long obifinAccountId, bool isApproved)
    {
        var now = DateTimeOffset.UtcNow;
        return new BankAccount
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ObifinAccountId = obifinAccountId, BankaKodu = "qnb", IbanMasked = "TR..",
            Active = true, RefreshedAt = now, ApprovedAt = isApproved ? now.AddDays(-10) : null,
        };
    }

    private sealed record Seeded(Guid LicenseId, Guid OwnerId, Guid CustomerId, Guid ShopperId);

    private LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr).Options);

    /// <summary>Lisans (bayrak açık, <c>Since</c> hareketlerden önce), eşleştirmeye açık Obifin bağlantısı, müşteri ve onun shopper
    /// bağı (<c>BankEvaluationRelationalTests</c>'in tohumundan). Kimlik alanları ve telefon üretilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"bs-{Guid.NewGuid():N}@example.test", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"bs-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true,
            BankQuestionsSince = now.AddDays(-3),
        };
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = "ornek_musteri34",
            FullName = "Ornek Musteri", UpdatedAt = now,
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        await using var db = NewDb();
        db.Customers.Add(owner);
        db.Licenses.Add(license);
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://example.invalid", UserCode = $"u-{Guid.NewGuid():N}@x",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        db.WpfCustomerProjections.Add(customer);
        db.Shoppers.Add(shopper);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "youtube",
            Username = "ornek_musteri34", WpfCustomerId = customer.Id, JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return new Seeded(license.Id, owner.Id, customer.Id, shopper.Id);
    }

    private static BankTransaction Incoming(Guid licenseId, decimal amount, DateTimeOffset at, string description, string? hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
        Description = description, TransactionCode = "FT", FetchedAt = at,
        // KVKK Ö-7 kesmesinden sonraki çekim: özet geçerli IBAN'dan.
        CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
    };

    /// <summary>Hareketin bekleyen sorusu: öneri verilen müşteri (kullanıcı adı katmanı), revizyon 1.</summary>
    private static PaymentMatch Awaiting(Guid licenseId, BankTransaction tx, Guid customer) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
        ProposedWpfCustomerId = customer, Layer = PaymentMatchLayer.UsernameInDescription,
        Confidence = PaymentMatcher.UsernameConfidence, Evidence = "username=ornekmusteri34",
        MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
        AskReasons = "UsernameOnly", DecidedVia = BankDecisionSurface.Sink, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    private async Task<PaymentMatch> RowAsync(Guid transactionId)
    {
        await using var db = NewDb();
        return await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == transactionId);
    }

    private async Task<List<BankDecisionEvent>> EventsAsync(Guid licenseId)
    {
        await using var db = NewDb();
        return await db.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == licenseId).ToListAsync();
    }
}
