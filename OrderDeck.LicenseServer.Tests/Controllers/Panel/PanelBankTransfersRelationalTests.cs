using System.Collections.Concurrent;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Pagination;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// <see cref="BankTransferReader"/>'ın liste ve sayaç sorguları GERÇEK SQL Server'da (S3a planı Görev 15; S3b planı Görev 15): InMemory
/// sorguyu C#'ta koşar; birleşim, sol birleşim, imleç karşılaştırması (<c>Guid.CompareTo</c>), boş değerli tarih penceresi, alt sorgu
/// (EXISTS) ve listede arama SQL'e çevrilemezse ancak burada düşer. Aynı senaryo (Id'ler ve anlar bir kez üretilir) iki sağlayıcıya
/// yazılır; SQL'in sonucu beklenene, InMemory'ninki SQL'inkine eşit. Eşit anlı iki sorunun Id'leri iki sağlayıcının sırasında da aynı
/// sırada üretilir (SQL Server <c>uniqueidentifier</c>'ı .NET'ten farklı sıralar); liste 1'lik sayfalarla okunur, sınır aralarına
/// düşer. S3b: Onaylananlar'ın iki kaynağının (banka ödemesi, <c>ClosedByReceipt</c>) bellekteki birleşimi sağlayıcının Guid
/// sırasıyladır (Karar 18): eşit anlı banka ödemesi ve kapanışın Id'leri bilerek iki sağlayıcıda ters sıralanır, her sağlayıcının
/// sayfaları kendi sırasıyla beklenir (birleşim <c>Guid.CompareTo</c> ile yapılsaydı SQL'de sayfa sınırında öğe kaybolurdu). Arama
/// (sahibin isteği 25.12) aynı ikilinin işlem anını da eşit tutar: aramanın iki kaynağının (karar satırları, banka ödemeleri)
/// bellekteki birleşimi ve imlecinin eşitlik kolu da SQL Server'da sınanır. Panel lisansının banka ödemesi kolu bir EXISTS'tir:
/// komut metni ve iki banka ödemeli lisansın tek dönmesi bunu gösterir. S3d (planı Görev 12): Onaylananlar'ın kargo nedeni ve kart
/// kararının farkı sayfa başına toplu okumalarla (adımlar; ödemelerin <c>shownDifference</c> taşıyan <c>ShipmentDecided</c> olayları:
/// <c>PaymentId</c> listesi ve <c>DetailsJson</c> üzerinde <c>LIKE</c>), JSON bellekte ayrıştırılır; ayrıntısı bozuk olay iki
/// sağlayıcıda da tek <c>Error</c> günlüğüyle (yalnız ödeme ve olay Id'si) yok sayılır. Testcontainers kullanır; CI ubuntu işinde
/// koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelBankTransfersRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private readonly ITestOutputHelper _output;
    private string _connStr = null!;

    public PanelBankTransfersRelationalTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    {
        _sql = sql;
        _output = output;
    }

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewSqlDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Liste_ve_sayac_sorgulari_SQLe_cevrilir()
    {
        var s = new Scenario();
        await using (var seed = NewSqlDb()) await s.SeedAsync(seed);
        await using var memory = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"bank-transfers-sql-{Guid.NewGuid():N}").Options);
        await s.SeedAsync(memory);

        await using var sql = NewSqlDb();
        var sqlLog = new LogRecorder<BankTransferReader>();
        var memoryLog = new LogRecorder<BankTransferReader>();
        var fromSql = await s.RunAsync(sql, sqlLog);
        var fromMemory = await s.RunAsync(memory, memoryLog);

        s.AssertExpected(fromSql);
        fromMemory.Should().BeEquivalentTo(fromSql, o => o.WithStrictOrdering().Excluding(r => r.MergeApproved));
        s.AssertMerged(fromSql.MergeApproved, relational: true);
        s.AssertMerged(fromMemory.MergeApproved, relational: false);
        s.AssertBrokenDetailsLogged(sqlLog.Entries, "SQL Server");
        s.AssertBrokenDetailsLogged(memoryLog.Entries, "InMemory");

        // Panel lisansının banka ödemesi kolu (S3b Karar 18; kontrolcü notu c): satır çoğaltan birleşim değil EXISTS, yüklemi filtreli
        // indeksinkini (LicenseId, BankTransactionId) WHERE BankTransactionId IS NOT NULL içerir.
        var probe = new CommandProbe();
        await using (var probed = NewSqlDb(probe))
            (await Scenario.NewReader(probed).BankLicenseAsync(s.PaymentOnlyTenant, CancellationToken.None))
                .Should().Be(s.PaymentOnlyLicense);
        var command = probe.Commands.Should().ContainSingle("panel lisansı tek sorgudur").Subject;
        command.Should().MatchRegex(@"EXISTS \(\s*SELECT 1\s+FROM \[Payments\] AS \[\w+\]\s+WHERE [^)]*\[BankTransactionId\] IS NOT NULL",
            "banka ödemesi kolu filtreli indeksin yüklemiyle bir EXISTS");
        command.Should().NotContain("JOIN", "lisansı banka ödemesi sayısınca çoğaltan birleşim yok");

        // Arama (sahibin isteği 25.12): öğeler listedekinin aynısı. İkinci kiracının eşit anlı banka satırı ve kapanışı (iki kaynak)
        // sağlayıcının Guid sırasıyla birleşir, 1'lik sayfalarda sınır aralarına düşer; öbür sonuçlar iki sağlayıcıda aynı.
        var searchSql = await s.SearchAsync(sql);
        var searchMemory = await s.SearchAsync(memory);
        s.AssertSearch(searchSql, fromSql.MergeApproved, relational: true);
        s.AssertSearch(searchMemory, fromMemory.MergeApproved, relational: false);
        searchMemory.Should().BeEquivalentTo(searchSql,
            o => o.WithStrictOrdering().Excluding(r => r.Merged).Excluding(r => r.MergedPages));

        // Pencere yalnız gösterilen sütunları okur; bağlı müşterilerin adları tek sorguda, Id listesi tek JSON parametresi (OPENJSON;
        // EF Core 10'un varsayılanı Id başına parametredir, dolu pencerede SQL Server'ın 2100 sınırını aşardı). Sonuçlar kapanış:
        // önerisiz sorunun eşleştirici okuması (hareketin tamamı) bu sayfada yok.
        var searchProbe = new CommandProbe();
        await using (var probed = NewSqlDb(searchProbe))
            (await s.SearchClosuresAsync(probed)).Items.Should().HaveCount(3, "ön koşul: sahibin penceresindeki üç kapanış");
        searchProbe.Commands.Should().NotContain(
            c => c.Contains("[CounterpartyName]") || c.Contains("[RawJson]") || c.Contains("[CounterpartyIbanHash]")
                 || c.Contains("[CounterpartyTaxIdHash]"),
            "gönderen adı, IBAN ve vergi özeti ve RawJson aramanın sorgusuna girmez");
        searchProbe.Commands.Should().Contain(c => c.Contains("[WpfCustomerProjections]") && c.Contains("OPENJSON"),
            "bağlı müşterilerin Id listesi tek JSON parametresi");
    }

    /// <summary>Aramanın penceresinin ölçümü (sahibin isteği 25.12; <see cref="BankTransferReader.SearchWindow"/>), gerçek SQL
    /// Server'da: pencereden bir fazla soru satırı (açıklaması ~120 karakterlik harf metni, her birinin önerisi 600 müşteriden biri);
    /// arama beş kez koşar, süreler test çıktısına yazılır (görmek için ayrıntılı konsol günlükçüsü). Süre iddia edilmez (yük altında
    /// düşer); iddialar: pencere doldu, en eski satır eşleşse de aranmadı, öbür eşleşmeler en yeniden döndü.</summary>
    [Fact]
    public async Task Arama_penceresi_olcumu_dolu_pencerede_en_eski_aranmaz()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = Guid.NewGuid();
        var license = Guid.NewGuid();
        var tag = Scenario.Letters(12);
        var window = BankTransferReader.SearchWindow;
        var matching = new List<Guid>();
        await using (var seed = NewSqlDb())
        {
            seed.Customers.Add(new Customer { Id = tenant, Email = $"t-{tenant:N}@example.invalid", CreatedAt = now });
            seed.Licenses.Add(new License
            {
                Id = license, CustomerId = tenant, LicenseKey = $"bt-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now.AddDays(-10), ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true,
                BankQuestionsSince = now.AddDays(-3),
            });
            seed.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, LastPolledAt = now.AddMinutes(-10), CreatedAt = now, UpdatedAt = now,
            });
            var customers = Enumerable.Range(0, 600).Select(_ => new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = license, Platform = "instagram", Username = $"alici_{Scenario.Letters(10)}",
                FullName = $"Örnek {Scenario.Letters(8)}", DisplayName = $"Görünen {Scenario.Letters(8)}", UpdatedAt = now,
            }).ToList();
            seed.WpfCustomerProjections.AddRange(customers);
            for (var i = 0; i <= window; i++)
            {
                var id = Guid.NewGuid();
                var hit = i % 100 == 0;
                if (hit) matching.Add(id);
                var words = string.Join(' ', Enumerable.Range(0, 10).Select(_ => Scenario.Letters(10)));
                seed.BankTransactions.Add(new BankTransaction
                {
                    Id = id, LicenseId = license, ObifinId = i + 1, ObifinAccountId = 1, BankaKodu = "qnb",
                    Direction = BankTransactionDirection.Incoming, Amount = 100m + i, Currency = "TL",
                    OccurredAt = now.AddMinutes(-1 - i), Description = $"HAVALE {(hit ? tag : Scenario.Letters(12))} {words}",
                    TransactionCode = "FT", FetchedAt = now.AddMinutes(-1 - i),
                });
                seed.PaymentMatches.Add(new PaymentMatch
                {
                    Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = id, Status = PaymentMatchStatus.Proposed,
                    Layer = PaymentMatchLayer.UsernameInDescription,
                    Decision = (i % 3) switch
                    {
                        0 => PaymentMatchDecision.Awaiting,
                        1 => PaymentMatchDecision.Unmatched,
                        _ => PaymentMatchDecision.Dismissed,
                    },
                    DismissReason = i % 3 == 2 ? BankDismissReason.Other : null,
                    DecisionRevision = 1, ProposedWpfCustomerId = customers[i % customers.Count].Id,
                    MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = now, UpdatedAt = now,
                });
            }
            await seed.SaveChangesAsync();
        }

        var owner = new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
        async Task<T> TimeAsync<T>(string what, Func<BankTransferReader, Task<T>> read)
        {
            var times = new List<double>();
            T last = default!;
            for (var run = 0; run < 5; run++)
            {
                await using var db = NewSqlDb();
                var reader = Scenario.NewReader(db);
                var watch = Stopwatch.StartNew();
                last = await read(reader);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            _output.WriteLine($"{what}: {window + 1} satır, 600 müşteri, 5 koşu (ms): "
                              + string.Join(", ", times.Select(t => t.ToString("F0", CultureInfo.InvariantCulture)))
                              + $"; medyan {times.Order().ElementAt(2).ToString("F0", CultureInfo.InvariantCulture)}");
            return last;
        }

        var ct = CancellationToken.None;
        var result = await TimeAsync("Arama, 20 sonuç", r => r.SearchAsync(license, tag, null, 50, owner, ct));
        var none = Scenario.Letters(12);
        (await TimeAsync("Arama, sonuçsuz (yalnız pencere)", r => r.SearchAsync(license, none, null, 50, owner, ct)))
            .OlderNotSearched.Should().BeTrue();
        await TimeAsync("Arama, sonuçsuz, 1000'lik pencere", r => r.SearchAsync(license, none, null, 50, owner, ct, window: 1000));
        await TimeAsync("Liste, Onay bekleyen ilk sayfa (karşılaştırma)", r => r.ListAsync(license, "awaiting", null, 50, owner, ct));

        result.OlderNotSearched.Should().BeTrue("pencereden bir fazla satır var");
        result.Items.Select(h => h.Transfer.Id).Should().Equal(matching.SkipLast(1),
            "en eski eşleşme pencerenin dışında: aranmadı; öbürleri en yeniden");
        result.NextCursor.Should().BeNull("eşleşmeler bir sayfaya sığar");
    }

    private LicenseDbContext NewSqlDb(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new LicenseDbContext(options.Options);
    }

    /// <summary>Bağlamın okuma komutlarının metni (EF'in ürettiği SQL).</summary>
    private sealed class CommandProbe : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public IReadOnlyList<string> Commands => _commands.ToArray();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Okumaların sonucu: panel lisansı, iki rolün sayacı, iki lisansın <c>sales/state</c> sayacı, sayfalar ve yazılan
    /// okuma denetimleri (durum, aktör, listelenen Id'ler; an hariç). S3b: ikinci kiracının Onaylananlar sayfaları (1'lik; sırası
    /// sağlayıcınınki, iki sağlayıcı arasında karşılaştırılmaz) ve sayacı; üçüncü kiracının yalnız banka ödemesiyle banka lisansı olan
    /// lisansı, sayacı ve paylaşılan tanımın (<see cref="BankTransferReader.BankLicenses"/>) o kiracıda döndürdüğü lisanslar.</summary>
    private sealed record Results(
        Guid? BankLicense,
        BankCountDto OwnerCount,
        BankCountDto StaffCount,
        BankCountDto? BanklessLicenseCount,
        BankCountDto? OwnLicenseCount,
        IReadOnlyList<BankTransferPage> Awaiting,
        BankTransferPage Unmatched,
        IReadOnlyList<BankTransferPage> Dismissed,
        IReadOnlyList<BankTransferPage> OwnerApproved,
        BankTransferPage StaffApproved,
        IReadOnlyList<ViewedEvent> Viewed,
        IReadOnlyList<BankTransferPage> MergeApproved,
        BankCountDto MergeCount,
        Guid? PaymentOnlyBankLicense,
        BankCountDto? PaymentOnlyCount,
        IReadOnlyList<Guid> PaymentOnlyLicenses);

    private sealed record ViewedEvent(string? ReasonCode, BankDecisionActorKind Actor, Guid? OperatorId, BankDecisionSurface Surface,
        IReadOnlyList<Guid> TxIds);

    /// <summary>Aramanın okumaları (<see cref="Scenario.SearchAsync"/>): banka lisansında A'nın kullanıcı adı ve "dekontlu"nun iki
    /// sayfası; ikinci kiracının banka lisansında müşterinin kullanıcı adı, tek sayfa ve 1'lik sayfalarla (bu ikisinin sırası
    /// sağlayıcınınki, iki sağlayıcı arasında karşılaştırılmaz).</summary>
    private sealed record SearchResults(BankTransferSearchResult ByName, BankTransferSearchResult Closures,
        BankTransferSearchResult Rest, BankTransferSearchResult Merged, IReadOnlyList<BankTransferSearchResult> MergedPages);

    /// <summary>
    /// Kiracının üç lisansı: bankasız en eski, banka lisansı (enabled; panel lisansı), daha yeni <c>Since</c>'li. Banka lisansında
    /// A (kullanıcı adı, istek kaydı) ve B (IBAN bağı); üç soru (öneri A'lı, önerisiz çelişki, açıklaması silinmiş; ikisi eşit
    /// anlı), "Hayır" denmiş bir eşleşmeyen, iki kapatılan, dört dekonta bağlı kapanmış (−47 sa, −49 sa, −29 gün, −31 gün), iki
    /// takılı hareket (satırsız ve <c>None</c>), dekontlar ve iki bekleyen kargo adımı. S3b (Görev 15): ikinci kiracının banka
    /// lisansında Onaylananlar'ın iki kaynağı: T+1 sa otomatik onayın hareketi silinmiş banka satırı, T'de eşit anlı banka satırı
    /// (hareketi duruyor; aynı hareketin geri alınmış eski satırı da var) ve dekonta bağlı kapanış (Id'leri iki sağlayıcıda ters
    /// sıralı; işlem anları da eşit, aramanın birleşimi için), T−1 sa ödemesiz kapanış, pencere dışında (−31 gün) banka satırı;
    /// üçüncü kiracının bağlantısız, <c>Since</c>'siz,
    /// iki geri alınmış banka satırı olan lisansı. <see cref="SeedAsync"/> her çağrıda yeni varlıklar kurar.
    /// </summary>
    private sealed class Scenario
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _bankless = Guid.NewGuid();
        private readonly Guid _license = Guid.NewGuid();
        private readonly Guid _newer = Guid.NewGuid();
        private readonly Guid _operator = Guid.NewGuid();
        private readonly Guid _a = Guid.NewGuid();
        private readonly Guid _b = Guid.NewGuid();
        private readonly string _usernameA = $"alici_{Letters(10)}";
        private readonly string _usernameB = $"alici_{Letters(10)}";
        private readonly string _hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        private readonly Guid _stream = Guid.NewGuid();
        private readonly Guid _order = Guid.NewGuid();
        private readonly Guid _record = Guid.NewGuid();
        private readonly Guid _proposed = Guid.NewGuid();
        private readonly Guid _conflict;
        private readonly Guid _purged;
        private readonly Guid _declined = Guid.NewGuid();
        private readonly Guid _ownTransfer = Guid.NewGuid();
        private readonly Guid _otherDismissal = Guid.NewGuid();
        private readonly Guid _h47 = Guid.NewGuid();
        private readonly Guid _h49 = Guid.NewGuid();
        private readonly Guid _d29 = Guid.NewGuid();
        private readonly Guid _d31 = Guid.NewGuid();
        private readonly Guid _unrowed = Guid.NewGuid();
        private readonly Guid _shadow = Guid.NewGuid();
        private readonly Guid _othersApproved = Guid.NewGuid();
        private readonly Guid _aPending = Guid.NewGuid();
        private readonly Guid _bPending = Guid.NewGuid();
        private readonly Guid _unknownForConflict = Guid.NewGuid();
        private readonly Guid _bForDeclined = Guid.NewGuid();
        private readonly Guid _unknownForDeclined = Guid.NewGuid();
        private readonly Guid _stepPayment = Guid.NewGuid();
        private readonly string _iban = BankHasherTests.TestIban();

        // S3b (Görev 15): ikinci kiracının banka lisansı (Onaylananlar'ın iki kaynağı) ve üçüncü kiracının banka ödemeli lisansı.
        private readonly Guid _tenant2 = Guid.NewGuid();
        private readonly Guid _merge = Guid.NewGuid();
        private readonly Guid _mergeCustomer = Guid.NewGuid();
        private readonly string _mergeUsername = $"alici_{Letters(10)}";
        private readonly Guid _mergeBank;
        private readonly Guid _mergeClosed;
        private readonly Guid _mergeDeleted = Guid.NewGuid();
        private readonly Guid _mergeOlder = Guid.NewGuid();
        private readonly Guid _mergeStale = Guid.NewGuid();
        private readonly Guid _mergeBankPayment = Guid.NewGuid();
        private readonly Guid _mergeRejectedPayment = Guid.NewGuid();
        private readonly Guid _mergeReceipt = Guid.NewGuid();
        private readonly Guid _mergeDeletedPayment = Guid.NewGuid();
        private readonly Guid _mergeBrokenDecided = Guid.NewGuid();
        private readonly Guid _tenant3 = Guid.NewGuid();
        private readonly Guid _paymentOnly = Guid.NewGuid();

        public Scenario()
        {
            // Eşit anlı iki sorunun Id'leri iki sağlayıcının sırasında da aynı sırada.
            Guid first, second;
            do
            {
                first = Guid.NewGuid();
                second = Guid.NewGuid();
            } while (first.CompareTo(second) >= 0 || new SqlGuid(first).CompareTo(new SqlGuid(second)) >= 0);
            (_conflict, _purged) = (first, second);

            // Onaylananlar'ın eşit anlı banka satırı ve kapanışı iki sağlayıcıda TERS sırada (S3b Karar 18): .NET'te banka satırının
            // Id'si küçük, SQL Server'ın uniqueidentifier sırasında büyük. Birleşim sağlayıcının sırasıyla yapılmazsa SQL'de sayfa
            // sınırında öğe kaybolur; aynı sırada üretilselerdi iki sıra ayrılmaz, yanlış birleşim de geçerdi. İşlem anları da eşit:
            // aramanın iki kaynağının birleşimi için aynı ders.
            do
            {
                first = Guid.NewGuid();
                second = Guid.NewGuid();
            } while (first.CompareTo(second) >= 0 || new SqlGuid(first).CompareTo(new SqlGuid(second)) <= 0);
            (_mergeBank, _mergeClosed) = (first, second);
        }

        /// <summary>Üçüncü kiracı: yalnız banka ödemesiyle banka lisansı olan lisansın sahibi.</summary>
        public Guid PaymentOnlyTenant => _tenant3;

        /// <summary>Üçüncü kiracının bağlantısız, <c>Since</c>'siz, banka ödemeli lisansı.</summary>
        public Guid PaymentOnlyLicense => _paymentOnly;

        private DateTimeOffset ProposedAt => _now.AddHours(-5);
        private DateTimeOffset TieAt => _now.AddHours(-3);
        private DateTimeOffset DeclinedAt => _now.AddHours(-2);
        private DateTimeOffset LastSync => _now.AddMinutes(-20);
        private DateTimeOffset MergeAt => _now.AddHours(-2);

        public static string Letters(int length) =>
            new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

        public async Task SeedAsync(LicenseDbContext db)
        {
            db.Customers.Add(new Customer { Id = _tenant, Email = $"t-{_tenant:N}@example.invalid", CreatedAt = _now });
            AddLicense(db, _bankless, _now.AddDays(-300), flag: false, since: null);
            AddLicense(db, _license, _now.AddDays(-200), flag: true, since: _now.AddDays(-3));
            AddLicense(db, _newer, _now.AddDays(-100), flag: true, since: _now.AddDays(-3));
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = _license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, LastPolledAt = _now.AddMinutes(-10), CreatedAt = _now, UpdatedAt = _now,
            });
            AddAccount(db, 1, active: true, LastSync);
            AddAccount(db, 2, active: true, _now.AddMinutes(-5));
            AddAccount(db, 3, active: false, _now.AddDays(-5));
            AddCustomer(db, _a, _usernameA, "instagram");
            AddCustomer(db, _b, _usernameB, "tiktok");
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = _license, WpfCustomerId = _b, IbanHash = _hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = _now.AddDays(-1), LastConfirmedAt = _now.AddDays(-1),
            });
            AddLease(db);

            // Sorular: öneri A'lı (açıklamada IBAN, maskeli döner), önerisiz çelişki ve açıklaması silinmiş (eşit anlı).
            AddTransfer(db, _proposed, ProposedAt, 150m, PaymentMatchDecision.Awaiting, $"HAVALE {_usernameA} {_iban}",
                m =>
                {
                    m.ProposedWpfCustomerId = _a;
                    m.Status = PaymentMatchStatus.Proposed;
                    m.Layer = PaymentMatchLayer.UsernameInDescription;
                    m.AskReasons = "UsernameOnly,AmountMismatch,ReceiptOtherCustomer";
                },
                t => t.CounterpartyIbanMasked = BankHasher.MaskIban(_iban));
            AddEvaluation(db, _proposed, BankDecisionActions.Evaluated, _now.AddHours(-4.9), _a, requested: 250m, receipt: null);
            AddEvaluation(db, _proposed, BankDecisionActions.Reevaluated, _now.AddHours(-4.8), _a, requested: 300m,
                receipt: _othersApproved);
            AddTransfer(db, _conflict, TieAt, 300m, PaymentMatchDecision.Awaiting, $"HAVALE {_usernameA}",
                m => m.AskReasons = nameof(BankAskReason.IbanOtherCustomer),
                t =>
                {
                    t.CounterpartyIbanHash = _hash;
                    t.CounterpartyIbanHashValid = true;
                });
            AddTransfer(db, _purged, TieAt, 320m, PaymentMatchDecision.Awaiting, null, null,
                t => t.DescriptionPurgedAt = _now.AddHours(-1));

            // "Hayır" denmiş eşleşmeyen: olayın dekontu B'nin bekleyen dekontu.
            AddTransfer(db, _declined, DeclinedAt, 250m, PaymentMatchDecision.Unmatched, $"HAVALE {_usernameA}",
                m => m.DecisionRevision = 2);
            AddEvaluation(db, _declined, BankDecisionActions.Evaluated, _now.AddHours(-1.9), _a, requested: null,
                receipt: _bForDeclined);
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = _license, CreatedAt = _now.AddHours(-1.5), TxId = _declined,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel, Action = BankDecisionActions.Declined,
                RuleVersion = BankAutoApproveRule.Version, WpfCustomerId = _a,
            });

            AddTransfer(db, _ownTransfer, _now.AddHours(-1), 90m, PaymentMatchDecision.Dismissed, "KENDI HESABIM",
                m => m.DismissReason = BankDismissReason.OwnTransfer);
            AddTransfer(db, _otherDismissal, _now.AddHours(-6), 80m, PaymentMatchDecision.Dismissed, "PAZARYERI",
                m =>
                {
                    m.DismissReason = BankDismissReason.Other;
                    m.DismissNote = $"not {Letters(5)}";
                });
            foreach (var (id, hours) in new[] { (_h47, 47d), (_h49, 49d), (_d29, 29d * 24), (_d31, 31d * 24) })
                AddTransfer(db, id, _now.AddHours(-hours - 1), 110m, PaymentMatchDecision.ClosedByReceipt, "DEKONTLU",
                    m =>
                    {
                        m.DecidedAt = _now.AddHours(-hours);
                        m.Status = PaymentMatchStatus.ConfirmedByHuman;
                    });

            // Takılı iki hareket: satırsız ve None satırlı (FetchGrace'ten eski).
            AddTx(db, _unrowed, _now.AddMinutes(-40), 70m, "EFT", fetchedAt: _now.AddMinutes(-30));
            AddTransfer(db, _shadow, _now.AddHours(-1), 60m, PaymentMatchDecision.None, "EFT", null,
                t => t.FetchedAt = _now.AddMinutes(-50));

            // Dekontlar: öneri sorusunun tutarında B'nin onaylı (olayın), A'nın ve B'nin bekleyen dekontu; çelişkinin tutarında
            // müşterisi bilinmeyen; "Hayır"ın tutarında B'nin bekleyen (olayın) ve müşterisi bilinmeyen.
            AddPayment(db, _othersApproved, _b, 150m, ProposedAt.AddMinutes(-30), PaymentStatus.Approved);
            AddPayment(db, _aPending, _a, 150m, ProposedAt.AddMinutes(30), PaymentStatus.Pending);
            AddPayment(db, _bPending, _b, 150m, ProposedAt.AddMinutes(40), PaymentStatus.Pending);
            AddPayment(db, _unknownForConflict, null, 300m, TieAt.AddMinutes(10), PaymentStatus.Pending);
            AddPayment(db, _bForDeclined, _b, 250m, DeclinedAt.AddMinutes(-20), PaymentStatus.Pending);
            AddPayment(db, _unknownForDeclined, null, 250m, DeclinedAt.AddMinutes(20), PaymentStatus.Pending);

            AddPayment(db, _stepPayment, null, 500m, _now.AddDays(-10), PaymentStatus.Approved);
            AddStep(db, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged);
            AddStep(db, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.RetryExhausted);
            AddStep(db, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive);
            AddStep(db, PaymentShipmentStepState.Closed, PaymentShipmentStepReason.ModeOff);
            SeedApprovedSources(db);
            await db.SaveChangesAsync();
        }

        /// <summary>S3b (Görev 15): ikinci kiracının banka lisansında Onaylananlar'ın iki kaynağı ve üçüncü kiracının banka ödemeli
        /// lisansı (sınıf özeti). İlk kiracının verisine dokunmaz: S3a'nın beklentileri aynı kalır.</summary>
        private void SeedApprovedSources(LicenseDbContext db)
        {
            db.Customers.Add(new Customer { Id = _tenant2, Email = $"t-{_tenant2:N}@example.invalid", CreatedAt = _now });
            db.Licenses.Add(new License
            {
                Id = _merge, CustomerId = _tenant2, LicenseKey = $"bt-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = _now.AddDays(-50), ExpiresAt = _now.AddDays(30), BankQuestionsEnabled = true,
                BankQuestionsSince = _now.AddDays(-3),
            });
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = _merge, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, LastPolledAt = _now.AddMinutes(-10), CreatedAt = _now, UpdatedAt = _now,
            });
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = _mergeCustomer, LicenseId = _merge, Platform = "instagram", Username = _mergeUsername, UpdatedAt = _now,
            });

            // T'de banka satırı, hareketi duruyor: aynı hareketin geri alınmış eski satırı (Rejected) ve onaylı yenisi; karar satırı
            // Approved, ödemesi yenisi. Onaylayan sahip (Confirmed), kargo adımlarının en acili Waiting.
            AddMergeTransfer(db, _mergeBank, MergeAt.AddMinutes(-30), 210m, PaymentMatchDecision.Approved, MergeAt, _mergeBankPayment,
                m =>
                {
                    m.ProposedWpfCustomerId = _mergeCustomer;
                    m.Status = PaymentMatchStatus.ConfirmedByHuman;
                    m.Layer = PaymentMatchLayer.UsernameInDescription;
                    m.ActualWpfCustomerId = _mergeCustomer;
                    m.DecisionRevision = 4;
                });
            AddBankPayment(db, _mergeRejectedPayment, _mergeBank, 210m, MergeAt.AddMinutes(-30), _mergeCustomer,
                PaymentApprovalSource.BankHuman, PaymentStatus.Rejected, MergeAt.AddMinutes(-20), 1);
            AddBankPayment(db, _mergeBankPayment, _mergeBank, 210m, MergeAt.AddMinutes(-30), _mergeCustomer,
                PaymentApprovalSource.BankHuman, PaymentStatus.Approved, MergeAt, 2);
            AddMergeEvent(db, _mergeBank, BankDecisionActions.Confirmed, BankDecisionActorKind.Owner, MergeAt);
            // S3d (Görev 12): en acil adım canlı yayının devrini bekliyor (waiting/sessionlive); onun saklanmış kart kararının farkı
            // (−40) görünür, geri alınan adımın daha yeni kart kararı sayılmaz.
            var reverting = AddMergeStep(db, _mergeBankPayment, PaymentShipmentStepState.Reverting);
            var live = AddMergeStep(db, _mergeBankPayment, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive);
            AddMergeDecided(db, _mergeBankPayment, live, MergeAt.AddMinutes(10),
                Json(new { decision = "hold", difference = -40m, shownDifference = -40m, stored = true }));
            AddMergeDecided(db, _mergeBankPayment, reverting, MergeAt.AddMinutes(20),
                Json(new { decision = "normal", difference = 99m, shownDifference = 99m }));

            // T'de dekonta bağlı kapanış (değerlendirme kapattı: onaylayan sistem), dekontu düz onaylı. İşlem anı da banka satırınınkiyle
            // eşit: arama iki kaynağı (karar satırları, banka ödemeleri) işlem anına göre birleştirir, eşitlik orada da Guid sırasındadır.
            AddMergeTransfer(db, _mergeClosed, MergeAt.AddMinutes(-30), 220m, PaymentMatchDecision.ClosedByReceipt, MergeAt,
                _mergeReceipt, m =>
                {
                    m.Status = PaymentMatchStatus.ConfirmedByHuman;
                    m.ActualWpfCustomerId = _mergeCustomer;
                });
            db.Payments.Add(new Payment
            {
                Id = _mergeReceipt, LicenseId = _merge, WpfCustomerId = _mergeCustomer, PayerName = "", Amount = 220m,
                PaidAt = MergeAt.AddMinutes(-60), ReferansNo = $"r-{_mergeReceipt:N}", Status = PaymentStatus.Approved,
                ApprovalSource = PaymentApprovalSource.ReceiptHuman, ApprovedAt = MergeAt.AddMinutes(-50),
                CreatedAt = MergeAt.AddMinutes(-60), UpdatedAt = MergeAt.AddMinutes(-50),
            });
            AddMergeEvent(db, _mergeClosed, BankDecisionActions.Evaluated, BankDecisionActorKind.System, MergeAt);

            // T+1 sa otomatik onay, hareketi silinmiş (hareket, karar satırı ve hareketin olayı yok), müşteri bağı boş; adımların en
            // acili Bound.
            AddBankPayment(db, _mergeDeletedPayment, _mergeDeleted, 230m, MergeAt.AddMinutes(30), null, PaymentApprovalSource.BankAuto,
                PaymentStatus.Approved, MergeAt.AddHours(1), 1);
            // S3d (Görev 12): bağlı adımın kart kararı farkı 25 (ham fark 10 okunmaz); sonraki eşik kararı (shownDifference yok) ve bozuk
            // ayrıntılı olay farkı değiştirmez, kapanmış adımın kararı sayılmaz. Bağlı adımın müşteri anahtarı kiracının
            // müşterisininki: bozuk olayın Error günlüğü ne onu ne kullanıcı adını taşır (yalnız ödeme ve olay Id'si).
            var closed = AddMergeStep(db, _mergeDeletedPayment, PaymentShipmentStepState.Closed);
            var bound = AddMergeStep(db, _mergeDeletedPayment, PaymentShipmentStepState.Bound,
                customerKey: _mergeCustomer.ToString("N"));
            AddMergeDecided(db, _mergeDeletedPayment, bound, MergeAt.AddMinutes(40),
                Json(new { decision = "normal", difference = 10m, shownDifference = 25m }));
            AddMergeDecided(db, _mergeDeletedPayment, bound, MergeAt.AddMinutes(50),
                Json(new { decision = "hold", reason = "threshold", difference = (decimal?)null }));
            AddMergeDecided(db, _mergeDeletedPayment, bound, MergeAt.AddMinutes(60), "{\"decision\":\"normal\",\"shownDifference\":",
                _mergeBrokenDecided);
            AddMergeDecided(db, _mergeDeletedPayment, closed, MergeAt.AddMinutes(70),
                Json(new { decision = "hold", shownDifference = 77m }));

            // T−1 sa ödemesiz kapanış; pencere dışında (−31 gün) onaylı banka satırı.
            AddMergeTransfer(db, _mergeOlder, MergeAt.AddHours(-1.5), 240m, PaymentMatchDecision.ClosedByReceipt, MergeAt.AddHours(-1),
                null, m => m.Status = PaymentMatchStatus.ConfirmedByHuman);
            var staleAt = _now.AddDays(-31);
            AddMergeTransfer(db, _mergeStale, staleAt.AddMinutes(-30), 250m, PaymentMatchDecision.Approved, staleAt, null, null);
            AddBankPayment(db, Guid.NewGuid(), _mergeStale, 250m, staleAt.AddMinutes(-30), _mergeCustomer,
                PaymentApprovalSource.BankHuman, PaymentStatus.Approved, staleAt, 1);

            // Üçüncü kiracı: bağlantısız, Since'siz, bayrağı kapalı; iki geri alınmış banka satırı (BankTransactionId dolu).
            db.Customers.Add(new Customer { Id = _tenant3, Email = $"t-{_tenant3:N}@example.invalid", CreatedAt = _now });
            db.Licenses.Add(new License
            {
                Id = _paymentOnly, CustomerId = _tenant3, LicenseKey = $"bt-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = _now.AddDays(-40), ExpiresAt = _now.AddDays(30), BankQuestionsEnabled = false, BankQuestionsSince = null,
            });
            foreach (var n in new[] { 1, 2 })
            {
                var payment = Guid.NewGuid();
                db.Payments.Add(new Payment
                {
                    Id = payment, LicenseId = _paymentOnly, Source = PaymentSource.Bank, Status = PaymentStatus.Rejected,
                    ApprovalSource = PaymentApprovalSource.BankHuman, Amount = 100m * n, PaidAt = _now.AddDays(-n), PayerName = "",
                    ReferansNo = $"bank:{payment:N}:1", BankTransactionId = Guid.NewGuid(), ApprovedAt = _now.AddDays(-n),
                    RejectedAt = _now.AddDays(-n).AddHours(1), CreatedAt = _now.AddDays(-n), UpdatedAt = _now.AddDays(-n),
                });
            }
        }

        private void AddMergeTransfer(LicenseDbContext db, Guid id, DateTimeOffset occurredAt, decimal amount,
            PaymentMatchDecision decision, DateTimeOffset decidedAt, Guid? paymentId, Action<PaymentMatch>? row)
        {
            db.BankTransactions.Add(new BankTransaction
            {
                Id = id, LicenseId = _merge, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
                OccurredAt = occurredAt, Description = $"HAVALE {_mergeUsername}", TransactionCode = "FT", FetchedAt = occurredAt,
                CounterpartyName = $"Gonderen {Letters(6)}", RawJson = $"{{\"r\":\"{Letters(8)}\"}}",
            });
            var match = new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = _merge, BankTransactionId = id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = 1, DecidedAt = decidedAt, PaymentId = paymentId,
                DecidedVia = BankDecisionSurface.Panel, MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt,
                UpdatedAt = decidedAt,
            };
            row?.Invoke(match);
            db.PaymentMatches.Add(match);
        }

        private void AddBankPayment(LicenseDbContext db, Guid id, Guid txId, decimal amount, DateTimeOffset paidAt, Guid? customer,
            PaymentApprovalSource source, PaymentStatus status, DateTimeOffset approvedAt, int n) =>
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = _merge, Source = PaymentSource.Bank, Status = status, ApprovalSource = source, Amount = amount,
                PaidAt = paidAt, PayerName = "", ReferansNo = $"bank:{txId:N}:{n}", WpfCustomerId = customer, BankTransactionId = txId,
                ApprovedAt = approvedAt, RejectedAt = status == PaymentStatus.Rejected ? approvedAt.AddMinutes(5) : null,
                CreatedAt = approvedAt, UpdatedAt = approvedAt,
            });

        private void AddMergeEvent(LicenseDbContext db, Guid txId, string action, BankDecisionActorKind actor, DateTimeOffset at) =>
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = _merge, CreatedAt = at, TxId = txId, ActorKind = actor,
                Surface = actor == BankDecisionActorKind.System ? BankDecisionSurface.Sink : BankDecisionSurface.Panel, Action = action,
                RuleVersion = BankAutoApproveRule.Version,
            });

        /// <summary>Ödemenin kargo adımı; müşteri anahtarı verilmezse üretilir.</summary>
        private Guid AddMergeStep(LicenseDbContext db, Guid paymentId, PaymentShipmentStepState state,
            PaymentShipmentStepReason? reason = null, string? customerKey = null)
        {
            var id = Guid.NewGuid();
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = id, PaymentId = paymentId, LicenseId = _merge, CustomerKey = customerKey ?? Guid.NewGuid().ToString("N"),
                State = state, Reason = reason, CreatedAt = _now, StateChangedAt = _now,
            });
            return id;
        }

        /// <summary>Adımın kargo kararı olayı (<c>ShipmentDecided</c>; S3d Görev 11'in biçimi: ödeme ve adım dolu, hareket boş), verilen
        /// ayrıntıyla; Id verilmezse üretilir.</summary>
        private void AddMergeDecided(LicenseDbContext db, Guid paymentId, Guid stepId, DateTimeOffset at, string detailsJson,
            Guid? id = null) =>
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = id ?? Guid.NewGuid(), LicenseId = _merge, CreatedAt = at, PaymentId = paymentId, StepId = stepId,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Wpf, Action = BankDecisionActions.ShipmentDecided,
                RequestId = Guid.NewGuid(), RuleVersion = BankAutoApproveRule.Version, DetailsJson = detailsJson,
            });

        /// <summary>Olay ayrıntısı, servislerin biçimiyle (Web, camelCase).</summary>
        private static string Json(object details) =>
            JsonSerializer.Serialize(details, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        /// <summary>Sağlayıcının ürettiği okuyucu (üretimin bileşenleriyle; banka anahtarı üretilir); günlüğü verilmezse
        /// yazılmaz.</summary>
        public static BankTransferReader NewReader(LicenseDbContext db, ILogger<BankTransferReader>? log = null)
        {
            var bank = Options.Create(new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" });
            var ids = new CustomerIdResolver(db);
            var traces = new BankPaymentTraces(db);
            return new BankTransferReader(db, new PaymentMatcher(db, bank, NullLogger<PaymentMatcher>.Instance), traces,
                new PaymentExpectationReader(db, new PaymentPersonResolver(db, ids), ids, traces, bank), bank,
                log ?? NullLogger<BankTransferReader>.Instance);
        }

        /// <summary>Senaryonun okumaları, okuyucunun günlüğü <paramref name="log"/>'a.</summary>
        public async Task<Results> RunAsync(LicenseDbContext db, ILogger<BankTransferReader> log)
        {
            var bank = Options.Create(new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" });
            var reader = NewReader(db, log);
            var ct = CancellationToken.None;
            (await BankQuestionGate.ReadAsync(db, _license, bank.Value, ct)).State
                .Should().Be(BankQuestionState.Enabled, "ön koşul");
            (await BankQuestionGate.ReadAsync(db, _merge, bank.Value, ct)).State
                .Should().Be(BankQuestionState.Enabled, "ön koşul");
            var owner = new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
            var staff = new BankActor(BankDecisionActorKind.Staff, _operator, BankDecisionSurface.Panel);

            async Task<IReadOnlyList<BankTransferPage>> PagesAsync(Guid license, string state, int take, BankActor actor)
            {
                var pages = new List<BankTransferPage> { await reader.ListAsync(license, state, null, take, actor, ct) };
                while (pages[^1].NextCursor is { } cursor && pages.Count < 20)
                    pages.Add(await reader.ListAsync(license, state, cursor, take, actor, ct));
                return pages;
            }

            var results = new Results(
                await reader.BankLicenseAsync(_tenant, ct),
                await reader.CountAsync(_license, staff: false, _now, ct),
                await reader.CountAsync(_license, staff: true, _now, ct),
                await reader.LicenseCountAsync(_bankless, _now, ct),
                await reader.LicenseCountAsync(_license, _now, ct),
                await PagesAsync(_license, "awaiting", 1, owner),
                await reader.ListAsync(_license, "unmatched", null, 50, owner, ct),
                await PagesAsync(_license, "dismissed", 1, owner),
                await PagesAsync(_license, "approved", 2, owner),
                await reader.ListAsync(_license, "approved", null, 50, staff, ct),
                [],
                await PagesAsync(_merge, "approved", 1, owner),
                await reader.CountAsync(_merge, staff: false, _now, ct),
                await reader.BankLicenseAsync(_tenant3, ct),
                await reader.LicenseCountAsync(_paymentOnly, _now, ct),
                await BankTransferReader.BankLicenses(db).Where(l => l.CustomerId == _tenant3).Select(l => l.Id).ToListAsync(ct));
            var viewed = (await db.BankDecisionEvents.AsNoTracking()
                    .Where(e => e.LicenseId == _license && e.Action == BankDecisionActions.ListViewed)
                    .ToListAsync())
                .OrderBy(e => e.CreatedAt)
                .Select(e => new ViewedEvent(e.ReasonCode, e.ActorKind, e.OperatorId, e.Surface,
                    JsonDocument.Parse(e.DetailsJson!).RootElement.GetProperty("txIds").EnumerateArray()
                        .Select(x => x.GetGuid()).ToList()))
                .ToList();
            return results with { Viewed = viewed };
        }

        public void AssertExpected(Results r)
        {
            var expectedCount = new BankCountDto(Enabled: true, Stopped: false, Revertable: true, Awaiting: 3, Unmatched: 1,
                LastBankDataAt: LastSync, StuckCount: 2, ShippingPending: 2, FeedStale: true);
            r.BankLicense.Should().Be(_license, "kiracının bağlantılı ya da Since'li en eski lisansı");
            r.OwnerCount.Should().Be(expectedCount);
            r.StaffCount.Should().Be(expectedCount, "−47 saatlik kapanış personelin penceresinde");
            r.BanklessLicenseCount.Should().BeNull("bağlantısız ve Since'siz lisans");
            r.OwnLicenseCount.Should().Be(expectedCount);

            // En yeniden (sahibin kararı 25.12): eşit anlı iki soru sağlayıcının Guid sırasında azalan. 1'lik sayfalar: ilk sayfa sınırı
            // eşit anlı iki sorunun arasına düşer (imlecin eşitlik kolu: Id'si küçük olan sonraki sayfada gelir, büyük olan yinelenmez),
            // ikincisi eşit anlı ikiliyle daha eski soru arasına.
            r.Awaiting.Select(p => p.Items.Select(i => i.Id)).Should().BeEquivalentTo(
                new[] { new[] { _purged }, new[] { _conflict }, new[] { _proposed } }, o => o.WithStrictOrdering());
            r.Awaiting[0].NextCursor.Should().Be(TickCursor.Encode(TieAt, _purged));
            r.Awaiting[1].NextCursor.Should().Be(TickCursor.Encode(TieAt, _conflict));
            r.Awaiting[2].NextCursor.Should().BeNull();
            var refA = new BankCustomerRef(_a.ToString("N"), _usernameA, "instagram");
            var refB = new BankCustomerRef(_b.ToString("N"), _usernameB, "tiktok");
            var awaiting = r.Awaiting.SelectMany(p => p.Items).ToDictionary(i => i.Id);

            var proposed = awaiting[_proposed];
            proposed.Description.Should().Be(BankDescriptionMasker.Mask($"HAVALE {_usernameA} {_iban}")).And.NotContain(_iban);
            proposed.IbanMasked.Should().Be(BankHasher.MaskIban(_iban));
            proposed.Proposal.Should().Be(refA);
            proposed.Layer.Should().Be("usernameindescription");
            proposed.Candidates.Should().BeEmpty();
            proposed.AskReasons.Should().Equal(
                new BankAskReasonDto("usernameonly", BankAskReasonTexts.Text(BankAskReason.UsernameOnly, null, 0m, null)),
                new BankAskReasonDto("amountmismatch", "İstenen 300,00 ₺, gelen 150,00 ₺"),
                new BankAskReasonDto("receiptothercustomer", $"{_usernameB} adlı müşterinin dekontuyla aynı tutar"));
            proposed.Requests!.Rows.Select(x => (x.RecordId, x.Remaining)).Should().Equal((_record, (decimal?)300m));
            proposed.Requests.Receipts.Select(x => (x.PaymentId, x.Status, x.Customer)).Should().Equal(
                (_othersApproved, "approved", refB), (_aPending, "pending", refA));

            var conflict = awaiting[_conflict];
            conflict.Proposal.Should().BeNull();
            conflict.Candidates.Should().Equal(refA, refB);
            conflict.Requests!.Rows.Should().BeEmpty();
            conflict.Requests.Receipts.Select(x => (x.PaymentId, x.Customer))
                .Should().Equal((_unknownForConflict, (BankCustomerRef?)null));

            var purged = awaiting[_purged];
            (purged.Description, purged.DescriptionPurged).Should().Be(((string?)null, true));

            var declined = r.Unmatched.Items.Should().ContainSingle().Subject;
            (declined.Id, declined.DecisionRevision).Should().Be((_declined, (int?)2));
            declined.Candidates.Should().BeEmpty();
            declined.Requests!.Rows.Should().BeEmpty();
            declined.Requests.Receipts.Select(x => (x.PaymentId, x.Customer)).Should().Equal(
                (_bForDeclined, (BankCustomerRef?)refB), (_unknownForDeclined, null));

            r.Dismissed.Select(p => p.Items.Select(i => (i.Id, i.DismissReason))).Should().BeEquivalentTo(
                new[] { new[] { (_ownTransfer, (string?)"own-transfer") }, new[] { (_otherDismissal, (string?)"other") } },
                o => o.WithStrictOrdering());
            r.OwnerApproved.Select(p => p.Items.Select(i => i.Id)).Should().BeEquivalentTo(
                new[] { new[] { _h47, _h49 }, new[] { _d29 } }, o => o.WithStrictOrdering());
            r.StaffApproved.Items.Select(i => i.Id).Should().Equal(_h47);

            r.Viewed.Select(e => (e.ReasonCode, e.Actor, e.OperatorId)).Should().Equal(
                ("awaiting", BankDecisionActorKind.Owner, (Guid?)null), ("awaiting", BankDecisionActorKind.Owner, null),
                ("awaiting", BankDecisionActorKind.Owner, null), ("unmatched", BankDecisionActorKind.Owner, null),
                ("dismissed", BankDecisionActorKind.Owner, null), ("dismissed", BankDecisionActorKind.Owner, null),
                ("approved", BankDecisionActorKind.Owner, null), ("approved", BankDecisionActorKind.Owner, null),
                ("approved", BankDecisionActorKind.Staff, _operator));
            r.Viewed[0].TxIds.Should().Equal(_purged);
            r.Viewed[1].TxIds.Should().Equal(_conflict);
            r.Viewed[8].TxIds.Should().Equal(_h47);

            // S3b (Görev 15): panel lisansının banka ödemesi kolu, Onaylananlar'ın sayacı.
            r.PaymentOnlyBankLicense.Should().Be(_paymentOnly, "bağlantısız ve Since'siz, banka ödemeli lisans banka lisansıdır");
            r.PaymentOnlyLicenses.Should().Equal(new[] { _paymentOnly }, "EXISTS: iki banka ödemesi lisansı çoğaltmaz");
            r.PaymentOnlyCount.Should().Be(new BankCountDto(Enabled: false, Stopped: false, Revertable: false, Awaiting: 0,
                Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false),
                "geri alınmış banka satırları Onaylananlar'da yok");
            (r.MergeCount.Enabled, r.MergeCount.Revertable).Should().Be((true, true));
        }

        /// <summary>Onaylananlar'ın iki kaynağının birleşimi (S3b Karar 18), bir sağlayıcının sonucu: T+1 sa hareketi silinmiş otomatik
        /// onay, T'de eşit anlı banka satırı ve kapanış SAĞLAYICININ Guid sırasıyla (SQL Server'da banka satırı önce, .NET'te kapanış),
        /// T−1 sa ödemesiz kapanış; 1'lik sayfalarda kayıp ve tekrar yok, imleç (onay anı, hareket Id'si). Pencere dışı ve geri alınmış
        /// banka satırı yok; aynı hareketin eski satırı öğeyi çoğaltmaz (sol birleşimler hareket ve karar satırı başına tek). S3d
        /// (Görev 12): kargo hâli ve nedeni en acil adımdan, fark canlı adımların en yeni kart kararından (seçimsiz karar, bozuk ayrıntı ve
        /// geri alınmış ya da kapanmış adımın kararı sayılmaz).</summary>
        public void AssertMerged(IReadOnlyList<BankTransferPage> pages, bool relational)
        {
            var tied = relational ? new[] { _mergeBank, _mergeClosed } : new[] { _mergeClosed, _mergeBank };
            var expected = new[] { _mergeDeleted }.Concat(tied).Append(_mergeOlder).ToList();
            var because = relational ? "SQL Server'ın uniqueidentifier sırası" : "InMemory'nin Guid.CompareTo sırası";
            pages.SelectMany(p => p.Items.Select(i => i.Id)).Should().Equal(expected, "{0}; sayfa sınırında kayıp ve tekrar yok",
                because);
            pages.Should().HaveCount(4).And.AllSatisfy(p => p.Items.Should().ContainSingle());
            foreach (var page in pages.SkipLast(1))
                page.NextCursor.Should().Be(TickCursor.Encode(page.Items[0].DecidedAt!.Value, page.Items[0].Id));
            pages[^1].NextCursor.Should().BeNull();

            var items = pages.SelectMany(p => p.Items).ToDictionary(i => i.Id);
            var customer = new BankCustomerRef(_mergeCustomer.ToString("N"), _mergeUsername, "instagram");
            var description = BankDescriptionMasker.Mask($"HAVALE {_mergeUsername}");
            items[_mergeDeleted].Should().BeEquivalentTo(new BankTransferItem(_mergeDeleted, null, "autoapproved", 230m,
                MergeAt.AddMinutes(30), IbanMasked: null, Description: null, DescriptionPurged: false, Proposal: null,
                ManualCustomer: null, Layer: null, Candidates: [], AskReasons: [], Requests: null, DismissReason: null,
                DecidedAt: MergeAt.AddHours(1), ApprovalSource: "bankauto", ApprovedBy: null, PaymentId: _mergeDeletedPayment,
                Customer: null, TransactionDeleted: true, ShipmentState: "bound", ShipmentReason: null, ShipmentDifference: 25m),
                "hareketi silinmiş: yalnız ödeme alanları");
            items[_mergeBank].Should().BeEquivalentTo(new BankTransferItem(_mergeBank, 4, "approved", 210m,
                MergeAt.AddMinutes(-30), IbanMasked: null, Description: description, DescriptionPurged: false, Proposal: customer,
                ManualCustomer: null, Layer: "usernameindescription", Candidates: [], AskReasons: [], Requests: null,
                DismissReason: null, DecidedAt: MergeAt, ApprovalSource: "bankhuman", ApprovedBy: "owner",
                PaymentId: _mergeBankPayment, Customer: customer, TransactionDeleted: false, ShipmentState: "waiting",
                ShipmentReason: "sessionlive", ShipmentDifference: -40m));
            items[_mergeClosed].Should().BeEquivalentTo(new BankTransferItem(_mergeClosed, 1, "closedbyreceipt", 220m,
                MergeAt.AddMinutes(-30), IbanMasked: null, Description: description, DescriptionPurged: false, Proposal: null,
                ManualCustomer: null, Layer: null, Candidates: [], AskReasons: [], Requests: null, DismissReason: null,
                DecidedAt: MergeAt, ApprovalSource: "receipthuman", ApprovedBy: "system", PaymentId: _mergeReceipt,
                Customer: customer, TransactionDeleted: false, ShipmentState: null, ShipmentReason: null, ShipmentDifference: null));
            items[_mergeOlder].Should().BeEquivalentTo(new
            {
                DecisionRevision = (int?)1, Decision = "closedbyreceipt", Amount = 240m, DecidedAt = (DateTimeOffset?)MergeAt.AddHours(-1),
                ApprovalSource = (string?)null, ApprovedBy = (string?)null, PaymentId = (Guid?)null, Customer = (BankCustomerRef?)null,
                TransactionDeleted = false, ShipmentState = (string?)null, ShipmentReason = (string?)null,
                ShipmentDifference = (decimal?)null,
            });
        }

        /// <summary>Okuyucunun günlüğü, bir sağlayıcının koşusu (S3d Görev 12;
        /// <see cref="PaymentShipmentSteps.ShippingRecordsAsync"/>'in kuralı): ayrıntısı bozuk kart kararı olayı yok sayılır, sayfa
        /// düşmez, tek <c>Error</c> yazılır: olayın ve ödemenin Id'si; adımın müşteri anahtarı ve kullanıcı adı yok.</summary>
        public void AssertBrokenDetailsLogged(IReadOnlyList<(LogLevel Level, string Message)> log, string provider)
        {
            var error = log.Should().ContainSingle(e => e.Level == LogLevel.Error, "{0}: tek bozuk ayrıntı", provider).Subject;
            error.Message.Should()
                .Contain(_mergeBrokenDecided.ToString(), "{0}: bozuk olayın Id'si", provider)
                .And.Contain(_mergeDeletedPayment.ToString(), "{0}: ödemenin Id'si", provider)
                .And.NotContain(_mergeCustomer.ToString("N"), "{0}: yalnız olay ve ödeme Id'si", provider)
                .And.NotContain(_mergeUsername, "{0}: yalnız olay ve ödeme Id'si", provider);
        }

        /// <summary>Aramanın okumaları (sahibin isteği 25.12), sahip olarak: banka lisansında A'nın kullanıcı adı, "dekontlu" 2'lik
        /// sayfalarla (ikinci sayfa ilkinin imleciyle, sorgu büyük harfle), ikinci kiracının banka lisansında müşterinin kullanıcı
        /// adı tek sayfa ve 1'lik sayfalarla (her sayfa öncekinin imleciyle). RunAsync'ten sonra koşar: okuma denetimleri onun
        /// sonucuna girmez.</summary>
        public async Task<SearchResults> SearchAsync(LicenseDbContext db)
        {
            var reader = NewReader(db);
            var owner = new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
            var ct = CancellationToken.None;
            var byName = await reader.SearchAsync(_license, _usernameA, null, 50, owner, ct);
            var closures = await reader.SearchAsync(_license, "dekontlu", null, 2, owner, ct);
            var rest = await reader.SearchAsync(_license, "DEKONTLU", closures.NextCursor, 2, owner, ct);
            var merged = await reader.SearchAsync(_merge, _mergeUsername, null, 50, owner, ct);
            var mergedPages = new List<BankTransferSearchResult> { await reader.SearchAsync(_merge, _mergeUsername, null, 1, owner, ct) };
            while (mergedPages[^1].NextCursor is { } cursor && mergedPages.Count < 10)
                mergedPages.Add(await reader.SearchAsync(_merge, _mergeUsername, cursor, 1, owner, ct));
            return new SearchResults(byName, closures, rest, merged, mergedPages);
        }

        /// <summary>Banka lisansında "dekontlu" araması, tek sayfa (komut sınaması).</summary>
        public Task<BankTransferSearchResult> SearchClosuresAsync(LicenseDbContext db) =>
            NewReader(db).SearchAsync(_license, "dekontlu", null, 50,
                new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), CancellationToken.None);

        /// <summary>Aramanın beklenen sonucu, bir sağlayıcınınki (<see cref="SearchAsync"/>): A'nın adı açıklamada ve önerisinde
        /// geçen iki soru ve "Hayır" denmiş eşleşmeyen, en yeniden, hâlleriyle (eşit anlı, açıklaması silinmiş soru eşleşmez);
        /// sahibin penceresindeki üç kapanış, imleçle iki sayfada (−31 günlük dışarıda); ikinci kiracıda banka ödemesi ve iki kapanış
        /// (hareketi silinmiş, müşterisiz otomatik onay eşleşmez), öğeleri Onaylananlar'daki öğelerin aynısı. İşlem anı eşit banka
        /// satırı (banka ödemesi kaynağı) ve kapanış (karar satırı kaynağı) SAĞLAYICININ Guid sırasıyla birleşir (SQL Server'da banka
        /// satırı önce, .NET'te kapanış); 1'lik sayfalarda sınır aralarına düşer, kayıp ve tekrar yok, imleç (işlem anı, hareket
        /// Id'si). Birleşim ya da imleç süzgeci başka sırayla yapılsaydı SQL'de sayfa sınırında öğe kaybolurdu (Onaylananlar'ın
        /// birleşimiyle aynı ders, <see cref="AssertMerged"/>). Pencere dolmadı.</summary>
        public void AssertSearch(SearchResults r, IReadOnlyList<BankTransferPage> mergeApproved, bool relational)
        {
            r.ByName.Items.Select(h => (h.State, h.Transfer.Id)).Should().Equal(
                ("unmatched", _declined), ("awaiting", _conflict), ("awaiting", _proposed));
            r.ByName.Items[2].Transfer.Description.Should().Be(BankDescriptionMasker.Mask($"HAVALE {_usernameA} {_iban}"))
                .And.NotContain(_iban);
            r.Closures.Items.Select(h => (h.State, h.Transfer.Id)).Should().Equal(("approved", _h47), ("approved", _h49));
            r.Closures.NextCursor.Should().NotBeNull();
            r.Rest.Items.Select(h => (h.State, h.Transfer.Id)).Should().Equal(("approved", _d29));
            r.Rest.NextCursor.Should().BeNull();

            var tied = relational ? new[] { _mergeBank, _mergeClosed } : new[] { _mergeClosed, _mergeBank };
            var expected = tied.Append(_mergeOlder).ToList();
            var because = relational ? "SQL Server'ın uniqueidentifier sırası" : "InMemory'nin Guid.CompareTo sırası";
            r.Merged.Items.Select(h => (h.State, h.Transfer.Id)).Should().Equal(expected.Select(id => ("approved", id)), because);
            r.MergedPages.SelectMany(p => p.Items.Select(h => h.Transfer.Id)).Should().Equal(expected,
                "{0}; sayfa sınırında kayıp ve tekrar yok", because);
            r.MergedPages.Should().HaveCount(expected.Count).And.AllSatisfy(p => p.Items.Should().ContainSingle());
            foreach (var page in r.MergedPages.SkipLast(1))
                page.NextCursor.Should().Be(TickCursor.Encode(page.Items[0].Transfer.OccurredAt, page.Items[0].Transfer.Id));
            r.MergedPages[^1].NextCursor.Should().BeNull();
            var listed = mergeApproved.SelectMany(p => p.Items).ToDictionary(i => i.Id);
            foreach (var hit in r.Merged.Items)
                hit.Transfer.Should().BeEquivalentTo(listed[hit.Transfer.Id], "Onaylananlar'daki öğenin aynısı");
            new[] { r.ByName, r.Closures, r.Rest, r.Merged }.Concat(r.MergedPages)
                .Should().OnlyContain(page => !page.OlderNotSearched, "pencere dolmadı");
        }

        private void AddLicense(LicenseDbContext db, Guid id, DateTimeOffset issuedAt, bool flag, DateTimeOffset? since) =>
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = _tenant, LicenseKey = $"bt-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = issuedAt, ExpiresAt = _now.AddDays(30), BankQuestionsEnabled = flag, BankQuestionsSince = since,
            });

        private void AddAccount(LicenseDbContext db, long obifinAccountId, bool active, DateTimeOffset? lastBankSyncAt) =>
            db.BankAccounts.Add(new BankAccount
            {
                Id = Guid.NewGuid(), LicenseId = _license, ObifinAccountId = obifinAccountId, BankaKodu = "qnb", IbanMasked = "TR..",
                Active = active, LastBankSyncAt = lastBankSyncAt, RefreshedAt = _now,
            });

        private void AddCustomer(LicenseDbContext db, Guid id, string username, string platform) =>
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = _license, Platform = platform, Username = username, UpdatedAt = _now,
            });

        /// <summary>A'nın teslim edilmiş kirası: tek sipariş 300, değişmemiş küme.</summary>
        private void AddLease(LicenseDbContext db)
        {
            var at = _now.AddHours(-8);
            var scope = $"{PaymentRequestRules.SessionScopePrefix}{_stream:N}";
            var hex = _a.ToString("N");
            var personKey = PaymentPersonKey.ForCanonical(_a, null);
            db.StreamSessions.Add(new StreamSession { Id = _stream, LicenseId = _license, StartedAt = at.AddHours(-1), UpdatedAt = at });
            db.Orders.Add(new Order
            {
                Id = _order, LicenseId = _license, SessionId = _stream, CustomerId = hex, Platform = "instagram",
                Username = $"u_{_order:N}", Price = 300m, AddedAt = at.AddMinutes(-30), PrintedAt = at.AddMinutes(-30),
                UpdatedAt = at.AddMinutes(-30),
            });
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = _record, LicenseId = _license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(_record.ToByteArray()), StartedAt = at,
                Version = 1, ProductTotal = 300m, TotalBeforeBalance = 300m, NetAmount = 300m, AppliedAmount = 0m,
                FullyFromBalance = false, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = _license, WpfCustomerId = hex, ScopeKey = scope }],
                RecordOrders = [new PaymentRequestRecordOrder { LicenseId = _license, OrderId = _order, PriceAtRequest = 300m }],
            });
        }

        private void AddTx(LicenseDbContext db, Guid id, DateTimeOffset occurredAt, decimal amount, string? description,
            DateTimeOffset? fetchedAt = null, Action<BankTransaction>? shape = null)
        {
            var tx = new BankTransaction
            {
                Id = id, LicenseId = _license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
                OccurredAt = occurredAt, Description = description, TransactionCode = "FT", FetchedAt = fetchedAt ?? occurredAt,
                CounterpartyName = $"Gonderen {Letters(6)}", RawJson = $"{{\"r\":\"{Letters(8)}\"}}",
            };
            shape?.Invoke(tx);
            db.BankTransactions.Add(tx);
        }

        private void AddTransfer(LicenseDbContext db, Guid id, DateTimeOffset occurredAt, decimal amount,
            PaymentMatchDecision decision, string? description, Action<PaymentMatch>? row = null,
            Action<BankTransaction>? tx = null)
        {
            AddTx(db, id, occurredAt, amount, description, shape: tx);
            var match = new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = _license, BankTransactionId = id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = decision == PaymentMatchDecision.None ? 0 : 1,
                MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt, UpdatedAt = occurredAt,
            };
            row?.Invoke(match);
            db.PaymentMatches.Add(match);
        }

        /// <summary>Değerlendirme olayı, servisin <c>DetailsJson</c> biçimiyle (boş alanlar açık null).</summary>
        private void AddEvaluation(LicenseDbContext db, Guid txId, string action, DateTimeOffset at, Guid proposal,
            decimal? requested, Guid? receipt) =>
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = _license, CreatedAt = at, TxId = txId, ActorKind = BankDecisionActorKind.System,
                Surface = BankDecisionSurface.Sink, Action = action, RuleVersion = BankAutoApproveRule.Version,
                WpfCustomerId = proposal,
                DetailsJson = JsonSerializer.Serialize(
                    new { expectations = Array.Empty<object>(), requested, receiptPaymentId = receipt, gapId = (Guid?)null },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            });

        private void AddPayment(LicenseDbContext db, Guid id, Guid? customer, decimal amount, DateTimeOffset paidAt,
            PaymentStatus status) =>
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = _license, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = paidAt,
                ReferansNo = $"r-{id:N}", Status = status, ApprovedAt = status == PaymentStatus.Approved ? paidAt : null,
                CreatedAt = paidAt, UpdatedAt = paidAt,
            });

        private void AddStep(LicenseDbContext db, PaymentShipmentStepState state, PaymentShipmentStepReason reason) =>
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = Guid.NewGuid(), PaymentId = _stepPayment, LicenseId = _license, CustomerKey = Guid.NewGuid().ToString("N"),
                State = state, Reason = reason, CreatedAt = _now, StateChangedAt = _now,
            });
    }
}
