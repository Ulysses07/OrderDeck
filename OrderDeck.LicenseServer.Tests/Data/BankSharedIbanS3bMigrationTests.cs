using System.Diagnostics;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Data.Migrations;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;
using S2a = OrderDeck.LicenseServer.Tests.Data.BankDecisionsS2aMigrationScenario;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// BankSharedIbanS3b göçü (banka havalesi onayı S3b; spec 2026-10-10 §2.5, §14; S3b planı Karar 20) gerçek SQL Server'da, DOLU
/// tabloya karşı: hedeften bir önceki göçe (<c>_BankExpectationsS3a</c>) kadar kur → iki IBAN bağı ve onları öğreten kararları yaz →
/// yalnız hedefi uygula. Göç gevşetir: deploy'un otomatik geri alması göçü geri ALMAZ, S3a imajı dar tekilsiz şemada aynı özete
/// ikinci müşteriyi yazar; aynı müşteriye ikinci bağı geniş tekil yine reddeder. Yalnız Developer'da koşar (ONLINE yokluğunu betik
/// testi sınar). Değerler üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankSharedIbanS3bMigrationTests
{
    private readonly SqlServerContainerFixture _sql;
    private readonly ITestOutputHelper _output;

    public BankSharedIbanS3bMigrationTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    {
        _sql = sql;
        _output = output;
    }

    [Fact]
    public async Task Goc_dar_tekili_dusurur_eski_imaj_ikinci_musteriye_yazar_ayni_musteride_genis_tekil_2601()
        => await BankSharedIbanS3bMigrationScenario.RunAsync(await _sql.CreateDatabaseAsync(), _output);
}

/// <summary>Göçün işlemleri ve betiği — bağlantı açmaz, Docker'sız koşar.</summary>
public sealed class BankSharedIbanS3bMigrationScriptTests
{
    private static readonly IReadOnlyList<MigrationOperation> Up = new BankSharedIbanS3b().UpOperations;

    [Fact]
    public void Yalniz_dar_IBAN_tekilini_dusurur()
    {
        var drop = Up.Should().ContainSingle("ReversedAt jetonu şema işlemi üretmez")
            .Which.Should().BeOfType<DropIndexOperation>().Subject;
        (drop.Name, drop.Table).Should().Be(
            (BankSharedIbanS3bMigrationScenario.NarrowIbanIndex, BankSharedIbanS3bMigrationScenario.Table));
    }

    [Fact]
    public void Betikte_ONLINE_yok_tek_DROP_INDEX()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=betik-uretimi;Database=yok").Options);
        var (previous, target) = BankSharedIbanS3bMigrationScenario.Migrations(db);

        var script = db.GetService<IMigrator>().GenerateScript(previous, target);

        Regex.IsMatch(script, @"\bONLINE\b", RegexOptions.IgnoreCase).Should().BeFalse("prod Express");
        Regex.Matches(script, @"\bDROP\b[^;]*", RegexOptions.IgnoreCase).Select(m => m.Value.Trim())
            .Should().ContainSingle("göç yalnız dar indeksi düşürür")
            .Which.Should().Be($"DROP INDEX [{BankSharedIbanS3bMigrationScenario.NarrowIbanIndex}] " +
                $"ON [{BankSharedIbanS3bMigrationScenario.Table}]");
    }
}

/// <summary>Senaryo testten ayrı (desen <see cref="BankDecisionsS2aMigrationScenario"/>; bağlantı yardımcıları oradan).</summary>
internal static class BankSharedIbanS3bMigrationScenario
{
    internal const string Table = "CustomerIbanMemories";
    internal const string NarrowIbanIndex = "IX_CustomerIbanMemories_LicenseId_IbanHash";
    private const string WideIbanIndex = "IX_CustomerIbanMemories_LicenseId_IbanHash_WpfCustomerId";

    // S3b öncesi imajın (S3a, LearnIbanAsync) bu tabloya yazdığı TAM kolon listesi; göç kolonlara dokunmaz. Senaryo listeyi göçten
    // önce ve sonra şemayla karşılaştırır: eksik kalırsa "eski imaj yazabiliyor" iddiası boşa düşerdi.
    internal static readonly string[] PreS3bIbanColumns =
    [
        "Id", "LicenseId", "WpfCustomerId", "IbanHash", "IbanMasked", "LearnedFrom", "SourceBankTransactionId", "CreatedAt",
        "LastConfirmedAt",
    ];

    /// <summary>Lisans ve iki müşteri; A'nın bağının özeti <paramref name="HashA"/>, B'nin bağı başka özette.</summary>
    private sealed record Seed(Guid License, Guid A, Guid B, string HashA);

    private sealed record BondRow(Guid WpfCustomerId, string IbanHash, string IbanMasked, IbanMemorySource LearnedFrom,
        Guid? SourceBankTransactionId, DateTimeOffset CreatedAt, DateTimeOffset? LastConfirmedAt);

    private sealed record DecisionRow(Guid BankTransactionId, Guid? Proposed, Guid? Actual, PaymentMatchStatus Status,
        PaymentMatchDecision Decision, DateTimeOffset? IbanConfirmedAt, DateTimeOffset UpdatedAt);

    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_BankSharedIbanS3b", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }

    public static async Task RunAsync(string connectionString, ITestOutputHelper output)
    {
        await using var db = S2a.NewDb(connectionString);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = Migrations(db);
        previous.Should().EndWith("_BankExpectationsS3a", "göç S3a şemasında koşar");
        await migrator.MigrateAsync(previous);

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        (await S2a.ColumnsAsync(conn, Table)).Should().BeEquivalentTo(PreS3bIbanColumns);
        (await S2a.IndexAsync(conn, Table, NarrowIbanIndex))
            .Should().Be(new S2a.IndexInfo("LicenseId,IbanHash", null, true), "S3a şemasında dar tekil durur");

        var seed = await SeedAsync(connectionString, conn);
        var bondsBefore = await BondsAsync(connectionString, seed.License);
        var decisionsBefore = await DecisionsAsync(connectionString, seed.License);

        // Ön koşul: dar tekil dururken S3a imajı aynı özete ikinci müşteriyi yazamaz.
        var narrow = await S2a.SqlErrorAsync(() => InsertOldImageBondAsync(conn, seed.License, seed.B, seed.HashA));
        narrow.Number.Should().Be(2601);
        narrow.Message.Should().Contain($"'{NarrowIbanIndex}'");

        var watch = Stopwatch.StartNew();
        await migrator.MigrateAsync(target);
        watch.Stop();
        output.WriteLine(
            $"BankSharedIbanS3b göçü: {await S2a.ScalarAsync<string>(conn, "SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(128))")}, " +
            $"{Table}={await S2a.CountAsync(conn, Table)} → {watch.ElapsedMilliseconds} ms");

        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(target);

        // 1. Dar tekil yok, geniş tekil duruyor; göç kolonlara dokunmadı.
        (await S2a.IndexAsync(conn, Table, NarrowIbanIndex)).Should().BeNull();
        (await S2a.IndexAsync(conn, Table, WideIbanIndex))
            .Should().Be(new S2a.IndexInfo("LicenseId,IbanHash,WpfCustomerId", null, true));
        (await S2a.ColumnsAsync(conn, Table)).Should().BeEquivalentTo(PreS3bIbanColumns);

        // 2. Var olan bağlar ve onları öğreten kararlar aynı: göç tekilleştirmez, bağa ve karara dokunmaz.
        (await BondsAsync(connectionString, seed.License)).Should().Equal(bondsBefore);
        (await DecisionsAsync(connectionString, seed.License)).Should().Equal(decisionsBefore);

        // 3. Otomatik geri alma: S3a imajı aynı özete ikinci müşteriyi yazar; aynı müşteriye ikinci bağı geniş tekil reddeder.
        var shared = await InsertOldImageBondAsync(conn, seed.License, seed.B, seed.HashA);
        var wide = await S2a.SqlErrorAsync(() => InsertOldImageBondAsync(conn, seed.License, seed.A, seed.HashA));
        wide.Number.Should().Be(2601);
        wide.Message.Should().Contain($"'{WideIbanIndex}'", "aynı müşteriye ikinci bağı geniş tekil reddeder");

        // 4. Güncel model aynı özetin iki bağını düşmeden okur: tohumlanan ve S3a imajının ham yazdığı.
        await using var read = S2a.NewDb(connectionString);
        (await read.CustomerIbanMemories.AsNoTracking().Where(m => m.LicenseId == seed.License && m.IbanHash == seed.HashA)
                .ToListAsync())
            .Select(m => (m.Id, m.WpfCustomerId, m.LearnedFrom)).Should().BeEquivalentTo(
                [
                    (bondsBefore.Single(b => b.Value.IbanHash == seed.HashA).Key, seed.A, IbanMemorySource.HumanApproval),
                    (shared, seed.B, IbanMemorySource.HumanApproval),
                ]);
    }

    /// <summary>EF tohumu: göç öncesi şema bugünkü modelin havale, bağ ve karar kolonlarını taşır (S3b yalnız indeks düşürür);
    /// projeksiyon fatura bloğu öncesi kolonlarla, hemen (sonraki bir göç, CustomerInvoiceBlock, ona kolon ekledi). Her
    /// müşterinin ayrı özette bir bağı ve onu öğreten karar (öneri = karar = müşteri, IBAN'ı doğrulamış); bağ ve karar aynı
    /// SaveChanges'te (<c>LearnIbanAsync</c>).</summary>
    private static async Task<Seed> SeedAsync(string connectionString, SqlConnection conn)
    {
        var account = await S2a.InsertAccountAsync(conn);
        var license = await S2a.InsertPreS2aLicenseAsync(conn, account);
        var t0 = DateTimeOffset.UtcNow.AddDays(-10);

        await using var db = S2a.NewDb(connectionString);
        Guid Customer()
        {
            var row = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = license, Platform = "tiktok", Username = $"m{Guid.NewGuid():N}", UpdatedAt = t0,
            };
            PreInvoiceBlockRows.InsertProjection(db, row);
            return row.Id;
        }

        var obifinId = 0L;
        string Teach(Guid customer)
        {
            var hash = S2a.NewHash();
            obifinId++;
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = license, ObifinId = obifinId, ObifinAccountId = 1, BankaKodu = "test",
                Direction = BankTransactionDirection.Incoming, Amount = 100m + obifinId, Currency = "TL", OccurredAt = t0,
                FetchedAt = t0, CounterpartyIbanHash = hash, CounterpartyIbanMasked = "TR**", CounterpartyIbanHashValid = true,
            };
            var bond = S2a.Memory(license, customer, hash, tx.Id);
            bond.LastConfirmedAt = t0;
            db.BankTransactions.Add(tx);
            db.CustomerIbanMemories.Add(bond);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, ProposedWpfCustomerId = customer,
                ActualWpfCustomerId = customer, Layer = PaymentMatchLayer.IbanMemory, Confidence = PaymentMatcher.IbanConfidence,
                Evidence = "iban-memory", Status = PaymentMatchStatus.ConfirmedByHuman, DecidedAt = t0.AddHours(1),
                IbanConfirmedAt = t0, CreatedAt = t0, UpdatedAt = t0.AddHours(1),
            });
            return hash;
        }

        Guid a = Customer(), b = Customer();
        var hashA = Teach(a);
        Teach(b);
        await db.SaveChangesAsync();
        return new Seed(license, a, b, hashA);
    }

    /// <summary>S3a imajının bağ yazımı (<c>LearnIbanAsync</c>): kolon listesinin tamamı, ham SQL. Bağın Id'sini döner.</summary>
    private static async Task<Guid> InsertOldImageBondAsync(SqlConnection conn, Guid licenseId, Guid customer, string hash)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        (await S2a.ExecAsync(conn, $"""
                INSERT INTO {Table} ({string.Join(", ", PreS3bIbanColumns)})
                VALUES (@id, @license, @customer, @hash, N'TR**', N'HumanApproval', @source, @at, @at)
                """,
                ("@id", id), ("@license", licenseId), ("@customer", customer), ("@hash", hash), ("@source", Guid.NewGuid()),
                ("@at", at)))
            .Should().Be(1);
        return id;
    }

    private static async Task<Dictionary<Guid, BondRow>> BondsAsync(string connectionString, Guid licenseId)
    {
        await using var db = S2a.NewDb(connectionString);
        return await db.CustomerIbanMemories.AsNoTracking().Where(m => m.LicenseId == licenseId)
            .ToDictionaryAsync(m => m.Id, m => new BondRow(m.WpfCustomerId, m.IbanHash, m.IbanMasked, m.LearnedFrom,
                m.SourceBankTransactionId, m.CreatedAt, m.LastConfirmedAt));
    }

    private static async Task<Dictionary<Guid, DecisionRow>> DecisionsAsync(string connectionString, Guid licenseId)
    {
        await using var db = S2a.NewDb(connectionString);
        return await db.PaymentMatches.AsNoTracking().Where(m => m.LicenseId == licenseId)
            .ToDictionaryAsync(m => m.Id, m => new DecisionRow(m.BankTransactionId, m.ProposedWpfCustomerId,
                m.ActualWpfCustomerId, m.Status, m.Decision, m.IbanConfirmedAt, m.UpdatedAt));
    }
}
