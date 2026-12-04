using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Uçuştaki karar yazımı RCSI açık veritabanında (tasarım §2.4: "<c>Decision</c> yazan her yol <c>PaymentMatch.UpdatedAt</c>'i
/// ilerletir"; S3a planı Görev 12, Karar 2). Prod'da RCSI açık (27.11): kilidin açık <c>Decision</c> denetimi (K1 eşleştiricinin
/// yeniden hesabı, K2 bağdaştırıcının bayat seçim denetimi, K4b aynı IBAN'ın yeniden değerlendirme sayacı) satırı düz okur, commit
/// olmamış karar yazımını beklemez ve satırın eski sürümünü (<c>None</c>) görür. Uçuştaki kararı yalnız jeton yakalar: arka plan
/// yazısının UPDATE'i satırın kilidinde bekler, commit'ten sonra WHERE'deki <c>UpdatedAt</c> tutmaz, kayıt reddedilir ve yeniden
/// deneme taze satırı karar katmanında bulur. Karar yazımı ayrı ham bağlantıda açık işlemle kurulur (<c>Awaiting</c>, revizyon 1,
/// jeton ilerler; commit yok); arka plan yazısı ayrı görevde başlar ve onun karar yazımının kilidinde beklediği görülene dek
/// (<see cref="BlockedRequestProbe"/>) işlem commit edilmez: sabit süre beklenmez. Sonuç önce, bekleme en sonda iddia edilir.
/// Kanıtlanan, kararın jetonu ilerletme sözleşmesidir, S2b'nin kilidi değil: ham UPDATE <c>UpdatedAt</c>'i yazmasaydı üç yazım da
/// commit'ten sonra geçerdi (öneri ezilir, <c>Awaiting</c> satıra dekont bağlanır, yeniden değerlendirme sayılır). Sunucu kodunda
/// küme tabanlı <c>Decision</c> yazımı olmadığını <see cref="DecisionWriteConventionTests"/> korur. RCSI kapalı veritabanında düz
/// okuma da kilitte bekler ve testler boşuna geçerdi: önkoşul her testin başında sınanır. Değerler üretilir. Testcontainers
/// kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankDecisionTokenRcsiRelationalTests : IAsyncLifetime
{
    // Arka plan yazısının karar yazımının kilidinde beklediğinin görülmesi için üst sınır: bu sürede ne bekleyen ne biten yazı
    // testi düşürür.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    public BankDecisionTokenRcsiRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>K1: eşleştirici satırı düz okur (eski sürüm, <c>None</c>), kullanıcı adının müşterisini hesaplar ve kaydı karar
    /// yazımının kilidinde bekler. Commit'ten sonra jeton kaydı reddeder; eşleştiricinin yeniden denemesi taze satırı karar
    /// katmanında bulur ve dokunmaz: öneri ve kanıt kararınki (eski hesap) kalır.</summary>
    [Fact]
    public async Task Ucustaki_karar_yazimi_golge_yeniden_hesabi_bekletir_jeton_dusurur()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var computedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-3), "HAVALE ornek_musteri34", hash: null);
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            // Satır düzeyi eşleştiricinin eski hesabı (sürüm boş): yeniden hesap kullanıcı adının müşterisini önerir, sürüm 2 yazardı.
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", CreatedAt = computedAt, UpdatedAt = computedAt,
            });
            await db.SaveChangesAsync();
        }
        var decidedAt = DateTimeOffset.UtcNow;
        await using var decision = await InFlightDecision.StartAsync(_connStr, tx.Id, decidedAt);

        var match = Task.Run(async () =>
        {
            await using var db = NewDb();
            return await Matcher(db).MatchAsync(tx, CancellationToken.None);
        });
        var waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, decision.Session, match, WaitLimit);
        await decision.CommitAsync();
        var returned = await match.WaitAsync(WaitLimit);

        var stored = await RowAsync(tx.Id);
        foreach (var m in new[] { returned, stored })
            (m.Decision, m.DecisionRevision, m.Status, m.ProposedWpfCustomerId, m.Evidence, m.UpdatedAt, m.MatcherVersion).Should().Be(
                (PaymentMatchDecision.Awaiting, 1, PaymentMatchStatus.NoProposal, (Guid?)null, (string?)"no-signal", decidedAt,
                    (int?)null),
                "jeton eşleştiricinin kaydını reddetti; taze satır karar katmanında, K1 dokunmadı");
        waited.Should().BeTrue("eşleştiricinin kaydı uçuştaki karar yazımının satır kilidinde bekledi");
    }

    /// <summary>K2: bağdaştırıcının aday seçimi ve satır okuması düz okumadır (eski sürüm): hareket önerinin müşterisinin dekontuna tek
    /// aday, bayat seçim denetimi <c>None</c> görür ve bağ kaydı karar yazımının kilidinde bekler. Commit'ten sonra jeton kaydı
    /// reddeder; yeniden denemenin seçimi hareketi karar katmanında görür (<c>taken</c>, K3), dekont gap'e düşer, satıra bağ
    /// yazılmaz.</summary>
    [Fact]
    public async Task Ucustaki_karar_yazimi_dekont_baglamasini_bekletir_gap_yazilir()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var computedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-3), "HAVALE ornek_musteri34", hash: null);
        var receipt = Receipt(s, 450m, tx.OccurredAt.AddMinutes(10));
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            // Öneri dekontun müşterisi: bağ doğrulanmış olurdu (ConfirmedByHuman).
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
                ProposedWpfCustomerId = s.CustomerId, Layer = PaymentMatchLayer.UsernameInDescription,
                Confidence = PaymentMatcher.UsernameConfidence, Evidence = "username=ornekmusteri34",
                MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = computedAt, UpdatedAt = computedAt,
            });
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var decidedAt = DateTimeOffset.UtcNow;
        await using var decision = await InFlightDecision.StartAsync(_connStr, tx.Id, decidedAt);

        var approve = Task.Run(async () =>
        {
            await using var db = NewDb();
            await Recon(db).ReconcileApprovalAsync(receipt, CancellationToken.None);
        });
        var waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, decision.Session, approve, WaitLimit);
        await decision.CommitAsync();
        await approve.WaitAsync(WaitLimit);

        var row = await RowAsync(tx.Id);
        (row.PaymentId, row.ActualWpfCustomerId, row.DecidedAt).Should().Be(((Guid?)null, (Guid?)null, (DateTimeOffset?)null),
            "karar katmanındaki havaleye dekont bağlanmaz");
        (row.Decision, row.DecisionRevision, row.Status, row.ProposedWpfCustomerId, row.Evidence, row.UpdatedAt).Should().Be(
            (PaymentMatchDecision.Awaiting, 1, PaymentMatchStatus.Proposed, (Guid?)s.CustomerId, (string?)"username=ornekmusteri34",
                decidedAt), "satır kararın bıraktığı gibi");
        var gap = (await GapsAsync()).Should()
            .ContainSingle("jeton bağı reddetti; yeniden denemenin taken'ı (K3) hareketi eler, dekont gap'e düşer").Subject;
        (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be((receipt.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null));
        waited.Should().BeTrue("bağın kaydı uçuştaki karar yazımının satır kilidinde bekledi");
    }

    /// <summary>K4b: aynı IBAN'ın yeniden değerlendirmesi satırı düz okur (eski sürüm), bağdan öneri hesaplar ve kaydı karar yazımının
    /// kilidinde bekler. Commit'ten sonra jeton kaydı reddeder; döngünün taze denemesi satırı karar katmanında bulur, eşleştirici
    /// dokunmaz ve satır yeniden değerlendirilmiş sayılmaz (<c>null</c>).</summary>
    [Fact]
    public async Task Ucustaki_karar_yazimi_yeniden_degerlendirmeyi_bekletir_sayilmaz()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var computedAt = now.AddDays(-1);
        var tx = Incoming(s.LicenseId, 140m, now.AddDays(-2), "EFT GELEN", s.Hash);
        await using (var db = NewDb())
        {
            db.BankTransactions.Add(tx);
            // Hafızasız hesaplanmış satır; bağ ondan sonra kuruldu: yeniden hesap öneriyi IBAN hafızasından yazardı.
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                CreatedAt = computedAt, UpdatedAt = computedAt,
            });
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.CustomerId, IbanHash = s.Hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = now.AddHours(-2), LastConfirmedAt = now.AddHours(-2),
            });
            await db.SaveChangesAsync();
        }
        var decidedAt = DateTimeOffset.UtcNow;
        await using var decision = await InFlightDecision.StartAsync(_connStr, tx.Id, decidedAt);

        var reevaluate = Task.Run(async () =>
        {
            await using var db = NewDb();
            return await Recon(db).ReevaluateUndecidedAsync(tx, CancellationToken.None);
        });
        var waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, decision.Session, reevaluate, WaitLimit);
        await decision.CommitAsync();
        var result = await reevaluate.WaitAsync(WaitLimit);

        result.Should().BeNull("jeton kaydı reddetti; taze deneme satırı karar katmanında buldu, yeniden değerlendirilmiş sayılmaz");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.DecisionRevision, row.Status, row.ProposedWpfCustomerId, row.Evidence, row.UpdatedAt).Should().Be(
            (PaymentMatchDecision.Awaiting, 1, PaymentMatchStatus.NoProposal, (Guid?)null, (string?)"no-signal", decidedAt),
            "öneri ezilmez, satır kararın bıraktığı gibi");
        waited.Should().BeTrue("yeniden değerlendirmenin kaydı uçuştaki karar yazımının satır kilidinde bekledi");
    }

    private sealed record Seeded(Guid LicenseId, Guid ShopperId, Guid CustomerId, string Hash);

    private LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr).Options);

    private static PaymentMatcher Matcher(LicenseDbContext db)
        => new(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance);

    private static PaymentMatchReconciler Recon(LicenseDbContext db)
        => new(db, Matcher(db), Options.Create(new BankOptions()), NullLogger<PaymentMatchReconciler>.Instance);

    /// <summary>Önkoşul: kilidin denetimi satır sürümlü okur; RCSI kapalı veritabanında test bir şey kanıtlamaz.</summary>
    private async Task RcsiShouldBeOnAsync()
        => (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    private async Task<PaymentMatch> RowAsync(Guid transactionId)
    {
        await using var db = NewDb();
        return await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == transactionId);
    }

    private async Task<List<PaymentMatchGap>> GapsAsync()
    {
        await using var db = NewDb();
        return await db.PaymentMatchGaps.AsNoTracking().ToListAsync();
    }

    /// <summary>Lisans (bağlantısız: bugünkü gibi eşleştirilir), shopper'ı bağlı müşteri ve bir IBAN özeti. Kimlik alanları,
    /// telefon ve özet üretilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"rt-{Guid.NewGuid():N}@example.com", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"rt-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = "ornek_musteri34",
            FullName = "Ornek Musteri", UpdatedAt = now,
        };
        await using var db = NewDb();
        db.Customers.Add(owner);
        db.Licenses.Add(license);
        db.Shoppers.Add(shopper);
        db.WpfCustomerProjections.Add(customer);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "youtube", Username = "ornek_musteri34",
            WpfCustomerId = customer.Id, JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return new Seeded(license.Id, shopper.Id, customer.Id, $"{Guid.NewGuid():N}{Guid.NewGuid():N}");
    }

    private static BankTransaction Incoming(Guid licenseId, decimal amount, DateTimeOffset at, string description, string? hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
        Description = description, TransactionCode = "FT", FetchedAt = at,
        // KVKK Ö-7 kesmesinden sonraki çekim: özet geçerli IBAN'dan.
        CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
    };

    /// <summary>Shopper'ın onaylı dekontu (gönderen adı açıklamada geçmez).</summary>
    private static Payment Receipt(Seeded s, decimal amount, DateTimeOffset paidAt) => new()
    {
        Id = Guid.NewGuid(), LicenseId = s.LicenseId, ShopperId = s.ShopperId, PayerName = "DEKONT GONDEREN", Amount = amount,
        PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovedAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// Uçuştaki karar yazımı: ayrı ham bağlantıda açık işlem satırı karar katmanına alır (<c>Awaiting</c>, revizyon 1, jeton
    /// ilerler), commit etmez. İşlem satırın kilidini tutar; RCSI'da düz okumalar onu beklemez, satırın eski sürümünü görür, satıra
    /// yazmak isteyen UPDATE ise bekler. Kapatılınca commit edilmemiş işlem geri alınır.
    /// </summary>
    private sealed class InFlightDecision : IAsyncDisposable
    {
        /// <summary>Karar yazımı: dize değer, revizyon ve jeton (tasarım §2.4).</summary>
        private const string Sql = "UPDATE [PaymentMatches] SET [Decision] = N'Awaiting', [DecisionRevision] = 1, [UpdatedAt] = @at "
            + "WHERE [BankTransactionId] = @tx";

        private readonly SqlConnection _connection;
        private readonly SqlTransaction _transaction;

        private InFlightDecision(SqlConnection connection, SqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        /// <summary>Karar yazımını yapan oturum: arka plan yazısı bunun kilidinde bekler.</summary>
        public int Session => _connection.ServerProcessId;

        public static async Task<InFlightDecision> StartAsync(string connectionString, Guid transactionId, DateTimeOffset at)
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = Sql;
                cmd.Parameters.AddWithValue("@at", at);
                cmd.Parameters.AddWithValue("@tx", transactionId);
                (await cmd.ExecuteNonQueryAsync()).Should().Be(1, "ön koşul: karar yazımı satırı buldu");
            }
            return new InFlightDecision(connection, transaction);
        }

        public Task CommitAsync() => _transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
