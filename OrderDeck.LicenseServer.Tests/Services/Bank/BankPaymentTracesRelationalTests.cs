using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// <see cref="BankPaymentTraces"/>'in sorguları ve <see cref="SalesModeGate.AutoApproveReadyAsync"/> GERÇEK SQL Server'da
/// (S3a planı Görev 5; Aynı/Ayrı araması S3b Görev 16): InMemory sorguyu C#'ta koşar, kilitli okumayı da atlar; alt sorgu, boş
/// değerli karşılaştırma, listede arama ve ham kaynağın üstüne kurulan sorgu SQL'e çevrilemezse ancak burada düşer. Aynı senaryo (Id'ler ve anlar bir kez üretilir) iki sağlayıcıya yazılır; SQL'in sonucu
/// beklenene, InMemory'ninki SQL'inkine eşit. Senaryo <see cref="BankPaymentTracesTests"/>'in kollarını birlikte taşır.
/// Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankPaymentTracesRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    public BankPaymentTracesRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewSqlDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Iz_sorgulari_SQLe_cevrilir()
    {
        var s = new Scenario();
        await using (var seed = NewSqlDb()) await s.SeedAsync(seed);
        await using var memory = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"bank-traces-sql-{Guid.NewGuid():N}").Options);
        await s.SeedAsync(memory);

        await using var sql = NewSqlDb();
        var fromSql = await s.RunAsync(sql);
        var fromMemory = await s.RunAsync(memory);

        AssertSame(fromSql, s.Expected());
        AssertSame(fromMemory, fromSql);
    }

    private LicenseDbContext NewSqlDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr).Options);

    private static void AssertSame(Results actual, Results expected)
    {
        actual.Customers.Should().BeEquivalentTo(expected.Customers);
        AssertSame(actual.WithPerson, expected.WithPerson);
        AssertSame(actual.Unproposed, expected.Unproposed);
        actual.Unallocated.Should().Equal(expected.Unallocated);
        actual.Ready.Should().Equal(expected.Ready);
        actual.BankLikeForPerson.Should().Equal(expected.BankLikeForPerson);
        actual.BankLikeForUnknown.Should().Equal(expected.BankLikeForUnknown);
    }

    private static void AssertSame(TransferTraces actual, TransferTraces expected)
    {
        (actual.PendingReceipt, actual.UnlinkedApprovedPayment)
            .Should().Be((expected.PendingReceipt, expected.UnlinkedApprovedPayment));
        actual.Receipts.Should().Equal(expected.Receipts);
    }

    /// <summary>Okumaların sonucu: bütün ödemelerin müşterisi, öneri kişisinin ve önerisiz havalenin izleri, yayın
    /// başından beri tahsissiz onaylı ödemeler, dört lisansın hazırlığı ve dekont onayının Aynı/Ayrı araması (kişisi çözülen
    /// ve çözülemeyen dekont için).</summary>
    private sealed record Results(
        IReadOnlyDictionary<Guid, Guid?> Customers,
        TransferTraces WithPerson,
        TransferTraces Unproposed,
        IReadOnlyList<Guid> Unallocated,
        IReadOnlyList<bool> Ready,
        IReadOnlyList<BankApprovedCandidate> BankLikeForPerson,
        IReadOnlyList<BankApprovedCandidate> BankLikeForUnknown);

    /// <param name="Resolves">Okuyucunun bu ödemeye vermesi beklenen müşteri (null = bilinmeyen).</param>
    private sealed record PaymentSpec(
        Guid Id, Guid? Stored, Guid? Resolves, PaymentStatus Status, decimal Amount, DateTimeOffset PaidAt,
        DateTimeOffset? ApprovedAt, Guid? ShopperId, Guid? BankTransactionId, PaymentSource Source = PaymentSource.Receipt,
        PaymentApprovalSource? ApprovalSource = null);

    /// <summary>
    /// Kişi {IG, TT} (aynı üretilmiş <c>GroupId</c>), başka kişi, P ve P'ye birleştirilmiş geçici kopya Kp, IG'nin geçici
    /// olmayan kopyası, TT'nin geçici kopyası; Kp'yi kanıtlayan ve kanıtlamayan iki shopper. (a)/(b) ödemeleri havalenin
    /// tutarında (380), (c) ödemeleri başka tutarda (500). Silinen müşterinin "Evet"le onaylanmış banka satırı (S3b planı
    /// Karar 22: müşterisi boş, ShopperId kalır; hareketi silinmiş, alan FK'sız kalır) (b) izi değildir, Aynı/Ayrı aramasında
    /// yalnız kişisi çözülemeyen dekonta adaydır (Karar 11 b). Ana lisans hazır; ayrıca mod Off, eski etkinleştirmeli ve
    /// <c>featureLevel</c> 2 kopyalı üç lisans. <see cref="SeedAsync"/> her çağrıda yeni varlıklar kurar.
    /// </summary>
    private sealed class Scenario
    {
        private const decimal Amount = 380m;
        private const decimal OtherAmount = 500m;
        private const string MinVersion = "0.9.11";

        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _license = Guid.NewGuid();
        private readonly Guid _offLicense = Guid.NewGuid();
        private readonly Guid _oldClientLicense = Guid.NewGuid();
        private readonly Guid _lowLevelLicense = Guid.NewGuid();
        private readonly Guid _ig = Guid.NewGuid();
        private readonly Guid _tt = Guid.NewGuid();
        private readonly Guid _other = Guid.NewGuid();
        private readonly Guid _p = Guid.NewGuid();
        private readonly Guid _kp = Guid.NewGuid();
        private readonly Guid _copyOfIg = Guid.NewGuid();
        private readonly Guid _provisionalOfTt = Guid.NewGuid();
        private readonly Guid _stranger = Guid.NewGuid();
        private readonly Guid _prover = Guid.NewGuid();
        private readonly Guid _matchTransaction = Guid.NewGuid();
        private readonly long _obifinId = Random.Shared.NextInt64(1, 1_000_000_000);
        private readonly string _group = $"G-{Guid.NewGuid():N}";
        private readonly string _pPhone = TestPhone.NewE164();
        private readonly string _strangerPhone = TestPhone.NewE164();
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        private readonly SalesSyncOptions _options = new() { MinClientVersion = MinVersion };
        private readonly List<PaymentSpec> _payments = [];
        private readonly PaymentSpec _unknownPending, _unlinked, _ttPending, _kpUnproven, _edge, _matchLinked;
        private readonly PaymentSpec _atStart, _counted, _viaCopy, _reversed, _allocated, _purgedBank;

        /// <summary>Aynı/Ayrı aramasının dışladığı (onaylanmakta olan) dekont; satırı yok.</summary>
        private readonly Guid _approvingReceipt = Guid.NewGuid();

        public Scenario()
        {
            var occurred = OccurredAt;
            var window = PaymentMatchReconciler.CandidateWindow;
            var beforeStream = Since.AddHours(-1);
            _ttPending = Add(_tt, _tt, PaymentStatus.Pending, Amount, occurred.AddHours(1));
            _unknownPending = Add(null, null, PaymentStatus.Pending, Amount, occurred.AddHours(-1));
            Add(_other, _other, PaymentStatus.Pending, Amount, occurred.AddMinutes(10));
            _edge = Add(_ig, _ig, PaymentStatus.Pending, Amount, occurred + window);
            Add(_ig, _ig, PaymentStatus.Pending, Amount, occurred + window + TimeSpan.FromMinutes(1));
            _unlinked = Add(_tt, _tt, PaymentStatus.Approved, Amount, occurred.AddMinutes(30), beforeStream);
            Add(_tt, _tt, PaymentStatus.Approved, Amount, occurred.AddMinutes(40), beforeStream,
                bankTransactionId: Guid.NewGuid());
            _matchLinked = Add(_tt, _tt, PaymentStatus.Approved, Amount, occurred.AddMinutes(50), beforeStream);
            Add(_tt, _tt, PaymentStatus.Rejected, Amount, occurred.AddMinutes(20));
            Add(_tt, _tt, PaymentStatus.Pending, Amount + 1m, occurred.AddMinutes(15));
            _kpUnproven = Add(_kp, null, PaymentStatus.Pending, Amount, occurred.AddHours(3), shopperId: _stranger);
            Add(_kp, _p, PaymentStatus.Pending, Amount, occurred.AddHours(4), shopperId: _prover);
            _purgedBank = Add(null, null, PaymentStatus.Approved, Amount, occurred.AddMinutes(45), beforeStream,
                shopperId: _stranger, bankTransactionId: Guid.NewGuid(), source: PaymentSource.Bank,
                approvalSource: PaymentApprovalSource.BankHuman);

            _counted = Add(_tt, _tt, PaymentStatus.Approved, OtherAmount, occurred, Since.AddHours(1));
            _atStart = Add(_ig, _ig, PaymentStatus.Approved, OtherAmount, occurred, Since);
            _viaCopy = Add(_copyOfIg, _ig, PaymentStatus.Approved, OtherAmount, occurred, Since.AddHours(2));
            _reversed = Add(_tt, _tt, PaymentStatus.Approved, OtherAmount, occurred, Since.AddHours(3));
            Add(_tt, _tt, PaymentStatus.Approved, OtherAmount, occurred, Since.AddMinutes(-1));
            Add(null, null, PaymentStatus.Approved, OtherAmount, occurred, Since.AddHours(1));
            Add(_provisionalOfTt, null, PaymentStatus.Approved, OtherAmount, occurred, Since.AddHours(1), shopperId: _stranger);
            _allocated = Add(_ig, _ig, PaymentStatus.Approved, OtherAmount, occurred, Since.AddHours(1));
            Add(_other, _other, PaymentStatus.Approved, OtherAmount, occurred, Since.AddHours(1));
        }

        private DateTimeOffset OccurredAt => _now.AddHours(-1);

        /// <summary>Kişinin açık beklentilerinden birinin yayın başlangıcı (§5-6(c)).</summary>
        private DateTimeOffset Since => _now.AddHours(-6);

        private PersonRef Person => new(PaymentPersonKey.ForCanonical(_ig, _group), new HashSet<Guid> { _ig, _tt });

        private PaymentSpec Add(Guid? stored, Guid? resolves, PaymentStatus status, decimal amount, DateTimeOffset paidAt,
            DateTimeOffset? approvedAt = null, Guid? shopperId = null, Guid? bankTransactionId = null,
            PaymentSource source = PaymentSource.Receipt, PaymentApprovalSource? approvalSource = null)
        {
            var spec = new PaymentSpec(Guid.NewGuid(), stored, resolves, status, amount, paidAt,
                status == PaymentStatus.Approved ? approvedAt ?? _now : null, shopperId, bankTransactionId, source,
                approvalSource);
            _payments.Add(spec);
            return spec;
        }

        public Results Expected() => new(
            _payments.ToDictionary(p => p.Id, p => p.Resolves),
            new TransferTraces(true, true,
                [
                    Candidate(_unknownPending), Candidate(_unlinked), Candidate(_ttPending), Candidate(_kpUnproven),
                    Candidate(_edge),
                ]),
            new TransferTraces(true, false, [Candidate(_unknownPending), Candidate(_kpUnproven)]),
            [_atStart.Id, _counted.Id, _viaCopy.Id, _reversed.Id],
            [true, false, false, false],
            [],
            [new BankApprovedCandidate(_purgedBank.Id, _purgedBank.Amount, _purgedBank.PaidAt, PaymentApprovalSource.BankHuman)]);

        private static ReceiptCandidate Candidate(PaymentSpec p) => new(p.Id, p.Status, p.Amount, p.PaidAt, p.Resolves);

        public async Task<Results> RunAsync(LicenseDbContext db)
        {
            var traces = new BankPaymentTraces(db);
            var payments = await db.Payments.AsNoTracking().Where(p => p.LicenseId == _license).ToListAsync();
            var ready = new List<bool>();
            foreach (var license in new[] { _license, _offLicense, _oldClientLicense, _lowLevelLicense })
                ready.Add(await SalesModeGate.AutoApproveReadyAsync(db, license, _options, _now, CancellationToken.None));
            var receiptPaidAt = OccurredAt.AddHours(2);
            return new Results(
                await traces.CustomersOfAsync(_license, payments, CancellationToken.None),
                await traces.ForTransferAsync(_license, Person, Amount, OccurredAt, CancellationToken.None),
                await traces.ForTransferAsync(_license, null, Amount, OccurredAt, CancellationToken.None),
                await traces.UnallocatedApprovedAsync(_license, Person, Since, CancellationToken.None),
                ready,
                await traces.BankApprovedLikeAsync(_license, Person, Amount, receiptPaidAt, _approvingReceipt,
                    CancellationToken.None),
                await traces.BankApprovedLikeAsync(_license, null, Amount, receiptPaidAt, _approvingReceipt,
                    CancellationToken.None));
        }

        /// <summary>Senaryonun satırları; kimlik alanları üretilmiştir, kişisel veri yok.</summary>
        public async Task SeedAsync(LicenseDbContext db)
        {
            db.Customers.Add(new Customer { Id = _tenant, Email = $"t-{_tenant:N}@example.invalid", CreatedAt = _now });
            AddLicense(db, _license, SalesSyncMode.On, MinVersion, featureLevel: 3);
            AddLicense(db, _offLicense, SalesSyncMode.Off, MinVersion, featureLevel: 3);
            AddLicense(db, _oldClientLicense, SalesSyncMode.On, "0.9.10", featureLevel: 3);
            AddLicense(db, _lowLevelLicense, SalesSyncMode.On, MinVersion, featureLevel: 2);

            AddCustomer(db, _ig, "instagram", _group);
            AddCustomer(db, _tt, "tiktok", _group);
            AddCustomer(db, _other, "instagram", group: null);
            AddCustomer(db, _p, "youtube", group: null, phone: _pPhone);
            AddCustomer(db, _kp, "youtube", group: null, mergedInto: _p, provisional: true);
            AddCustomer(db, _copyOfIg, "instagram", group: null, mergedInto: _ig);
            AddCustomer(db, _provisionalOfTt, "tiktok", group: null, mergedInto: _tt, provisional: true);
            AddShopper(db, _stranger, _strangerPhone);
            AddShopper(db, _prover, _pPhone);

            foreach (var p in _payments)
                db.Payments.Add(new Payment
                {
                    Id = p.Id, LicenseId = _license, WpfCustomerId = p.Stored, ShopperId = p.ShopperId, Amount = p.Amount,
                    PaidAt = p.PaidAt, ReferansNo = $"r-{p.Id:N}", Status = p.Status, ApprovedAt = p.ApprovedAt,
                    BankTransactionId = p.BankTransactionId, Source = p.Source, ApprovalSource = p.ApprovalSource,
                    CreatedAt = _now, UpdatedAt = _now,
                });
            db.BankTransactions.Add(new BankTransaction
            {
                Id = _matchTransaction, LicenseId = _license, ObifinId = _obifinId, ObifinAccountId = 1, BankaKodu = "qnb",
                Direction = BankTransactionDirection.Incoming, Amount = Amount, Currency = "TL", OccurredAt = OccurredAt,
                FetchedAt = OccurredAt,
            });
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = _license, BankTransactionId = _matchTransaction,
                Status = PaymentMatchStatus.ConfirmedByHuman, PaymentId = _matchLinked.Id, DecidedAt = OccurredAt,
                CreatedAt = OccurredAt, UpdatedAt = OccurredAt,
            });
            Allocate(db, _reversed, reversedAt: Since.AddHours(4));
            Allocate(db, _allocated, reversedAt: null);
            await db.SaveChangesAsync();
        }

        /// <summary>Lisans, son 14 günde görülmüş bir etkinleştirmesi ve bir kopyası (protokol 2, geri doldurma ve ödeme
        /// geçmişi tamam, parmak izi çakışması yok).</summary>
        private void AddLicense(LicenseDbContext db, Guid id, SalesSyncMode mode, string appVersion, byte featureLevel)
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = _tenant, LicenseKey = $"bt-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = _now.AddDays(-60), ExpiresAt = _now.AddDays(30), SalesSyncMode = mode,
            });
            db.Activations.Add(new Activation
            {
                Id = Guid.NewGuid(), LicenseId = id, HardwareFingerprint = $"hw-{Guid.NewGuid():N}",
                ActivatedAt = _now.AddDays(-60), LastSeenAt = _now.AddDays(-2), AppVersion = appVersion,
            });
            db.WpfReplicas.Add(new WpfReplica
            {
                LicenseId = id, ReplicaId = Guid.NewGuid(), Protocol = 2, FeatureLevel = featureLevel,
                FirstSeenAt = _now.AddDays(-40), LastSeenAt = _now.AddHours(-1),
                BackfillCompletedAt = _now.AddDays(-30), PaymentHistoryCompletedAt = _now.AddDays(-30),
            });
        }

        private void AddCustomer(LicenseDbContext db, Guid id, string platform, string? group, Guid? mergedInto = null,
            bool provisional = false, string? phone = null) =>
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = _license, Platform = platform, Username = $"u_{id:N}", GroupId = group,
                MergedIntoId = mergedInto, CreatedByShopper = provisional, Phone = phone, UpdatedAt = _now,
            });

        private void AddShopper(LicenseDbContext db, Guid id, string phone) =>
            db.Shoppers.Add(new Shopper
            {
                Id = id, Phone = phone, PhoneVerifiedAt = _now.AddDays(-1), CreatedAt = _now, UpdatedAt = _now,
            });

        private void Allocate(LicenseDbContext db, PaymentSpec payment, DateTimeOffset? reversedAt) =>
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = _license, PaymentId = payment.Id, ExpectationId = Guid.NewGuid(),
                Kind = PaymentAllocationKind.Payment, Amount = payment.Amount, CreatedAt = payment.ApprovedAt!.Value,
                ReversedAt = reversedAt,
            });
    }
}
