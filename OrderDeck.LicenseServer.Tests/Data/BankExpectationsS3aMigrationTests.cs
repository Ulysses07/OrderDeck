using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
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
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;
using S2a = OrderDeck.LicenseServer.Tests.Data.BankDecisionsS2aMigrationScenario;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// BankExpectationsS3a göçü (banka havalesi onayı S3a; spec 2026-10-10 §4.6.1-2, §14) gerçek SQL Server'da, DOLU tablolara karşı:
/// hedeften bir önceki göçe (<c>_BankPersonMatchingS2b</c>) kadar kur → eski imajın kolon listeleriyle ham SQL'le satır yaz →
/// yalnız hedefi uygula. Deploy'un otomatik geri alması göçü geri ALMAZ: S2b imajı yeni şemada yazmayı sürdürür, S3d geri
/// alınınca S3a imajı boş <c>RecordId</c>'li adım siparişini okur. Yalnız Developer'da koşar (ONLINE yokluğunu betik testi
/// sınar). Değerler üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankExpectationsS3aMigrationTests
{
    private readonly SqlServerContainerFixture _sql;
    private readonly ITestOutputHelper _output;

    public BankExpectationsS3aMigrationTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    {
        _sql = sql;
        _output = output;
    }

    [Fact]
    public async Task Goc_genisletir_eski_imaj_yazar_ve_okur_bos_RecordId_okunur()
        => await BankExpectationsS3aMigrationScenario.RunAsync(await _sql.CreateDatabaseAsync(), _output);
}

/// <summary>Göçün işlemleri ve betiği — bağlantı açmaz, Docker'sız koşar.</summary>
public sealed class BankExpectationsS3aMigrationScriptTests
{
    private static readonly IReadOnlyList<MigrationOperation> Up = new BankExpectationsS3a().UpOperations;

    [Fact]
    public void Yalniz_genisletir_tek_AlterColumn_RecordId_bosa()
    {
        Up.Should().NotContain(o => o.GetType().Name.StartsWith("Drop", StringComparison.Ordinal)
            || o.GetType().Name.StartsWith("Rename", StringComparison.Ordinal)
            || o is DeleteDataOperation || o is SqlOperation, "yalnız genişletir, elle SQL yok");

        Up.OfType<AddColumnOperation>().Select(c => (c.Table, c.Name, c.ColumnType)).Should().BeEquivalentTo(new[]
        {
            ("PaymentRequestRecordOrders", "PriceAtRequest", "decimal(18,2)"),
            ("PaymentRequestRecords", "ShippingThresholdAtRequest", "decimal(18,2)"),
            ("PaymentRequestRecords", "ShippingFeeAtRequest", "decimal(18,2)"),
            ("PaymentRequestRecords", "RecipientPaysAtRequest", "bit"),
        });
        Up.OfType<AddColumnOperation>().Should().OnlyContain(c => c.IsNullable,
            "geri alınan imajın INSERT'i sütunu vermez; geri doldurma yok (S3a öncesi kayıtta değer bilinemez)");

        var alter = Up.OfType<AlterColumnOperation>().Should().ContainSingle().Subject;
        (alter.Table, alter.Name, alter.IsNullable, alter.OldColumn.IsNullable)
            .Should().Be(("PaymentShipmentStepOrders", "RecordId", true, false), "boş RecordId'yi S3d yazar");
    }

    [Fact]
    public void Betikte_ONLINE_yok_RecordId_NULL()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=betik-uretimi;Database=yok").Options);
        var (previous, target) = BankExpectationsS3aMigrationScenario.Migrations(db);

        var script = db.GetService<IMigrator>().GenerateScript(previous, target);

        Regex.IsMatch(script, @"\bONLINE\b", RegexOptions.IgnoreCase).Should().BeFalse("prod Express");
        Regex.IsMatch(script, "DROP INDEX|DROP COLUMN|DROP TABLE", RegexOptions.IgnoreCase).Should().BeFalse("yalnız genişletir");
        // EF'in varsayılan kısıt bloğu (DROP CONSTRAINT) kalır; kısıt olmadığını senaryo sınar.
        script.Should().Contain("ALTER COLUMN [RecordId] uniqueidentifier NULL");
    }
}

/// <summary>Senaryo testten ayrı (desen <see cref="BankDecisionsS2aMigrationScenario"/>; bağlantı yardımcıları oradan).</summary>
internal static class BankExpectationsS3aMigrationScenario
{
    private const string Records = "PaymentRequestRecords";
    private const string RecordOrders = "PaymentRequestRecordOrders";
    private const string StepOrders = "PaymentShipmentStepOrders";

    // S3a öncesi imajın (S2b) bu tablolara yazdığı TAM kolon listeleri. Senaryo bunları göç öncesi şemayla karşılaştırır: liste
    // eksik kalırsa "eski imaj yazabiliyor" iddiası boşa düşerdi. Bugünkü model bu üç tabloya eski şemada yazamaz.
    internal static readonly string[] PreS3aRecordColumns =
    [
        "Id", "LicenseId", "PersonKey", "PersonKeyHash", "ScopeKey", "OwnerWpfCustomerId", "ReplicaId", "MachineName", "Kind",
        "State", "ProductTotal", "TotalBeforeBalance", "NetAmount", "AppliedAmount", "FullyFromBalance", "ShippingSettingsVersion",
        "RequestHash", "StartedAt", "LeaseUntil", "FinishedAt", "Version",
    ];

    internal static readonly string[] PreS3aRecordOrderColumns = ["RecordId", "OrderId", "LicenseId"];

    internal static readonly string[] PreS3aStepOrderColumns =
        ["StepId", "OrderId", "LicenseId", "RecordId", "PriceAtApproval", "BoundShipmentId", "BoundSetAt"];

    /// <summary>Eski imajın bir teslim edilmiş kirası (iki siparişli), ödemesi, adımı ve <c>RecordId</c>'li adım siparişi.</summary>
    private sealed record OldImage(Guid Record, Guid OrderA, Guid OrderB, Guid Step, Guid StepOrder);

    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_BankExpectationsS3a", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }

    public static async Task RunAsync(string connectionString, ITestOutputHelper output)
    {
        await using var db = S2a.NewDb(connectionString);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = Migrations(db);
        previous.Should().EndWith("_BankPersonMatchingS2b", "göç S2b şemasında koşar");
        await migrator.MigrateAsync(previous);

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        (await S2a.ColumnsAsync(conn, Records)).Should().BeEquivalentTo(PreS3aRecordColumns);
        (await S2a.ColumnsAsync(conn, RecordOrders)).Should().BeEquivalentTo(PreS3aRecordOrderColumns);
        (await S2a.ColumnsAsync(conn, StepOrders)).Should().BeEquivalentTo(PreS3aStepOrderColumns);

        var account = await S2a.InsertAccountAsync(conn);
        var license = await S2a.InsertPreS2aLicenseAsync(conn, account);
        var before = await SeedOldImageAsync(conn, license, DateTimeOffset.UtcNow.AddDays(-2));

        var watch = Stopwatch.StartNew();
        await migrator.MigrateAsync(target);
        watch.Stop();
        output.WriteLine(
            $"BankExpectationsS3a göçü: {await S2a.ScalarAsync<string>(conn, "SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(128))")}, " +
            $"{Records}={await S2a.CountAsync(conn, Records)}, {RecordOrders}={await S2a.CountAsync(conn, RecordOrders)}, " +
            $"{StepOrders}={await S2a.CountAsync(conn, StepOrders)} → {watch.ElapsedMilliseconds} ms");

        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(target);

        // 1. Eski satırlarda yeni dört sütun NULL (geri doldurma yok); adım siparişinin kaydı yerinde.
        await AssertOldImageRowsAsync(conn, before);

        // 2. Otomatik geri alma: S2b imajı göçten sonra da kendi kolon listesiyle yazar, yeni sütunlar NULL kalır.
        var after = await SeedOldImageAsync(conn, license, DateTimeOffset.UtcNow);
        await AssertOldImageRowsAsync(conn, after);

        // 3. S3d geri alındı: S3d'nin yazdığı boş RecordId'li adım siparişi şemaya girer.
        var unbound = Guid.NewGuid();
        await InsertAsync(conn, StepOrders, PreS3aStepOrderColumns,
            ("StepId", after.Step), ("OrderId", unbound), ("LicenseId", license), ("PriceAtApproval", 80m));

        // 4. S3a modeli üç tabloyu düşmeden okur: kayıt siparişleriyle, adım siparişleri boş RecordId dahil.
        await using (var read = S2a.NewDb(connectionString))
        {
            var records = await read.PaymentRequestRecords.AsNoTracking().Include(r => r.RecordOrders)
                .Where(r => r.LicenseId == license).ToListAsync();
            records.Select(r => r.Id).Should().BeEquivalentTo([before.Record, after.Record]);
            records.Should().OnlyContain(r =>
                r.ShippingThresholdAtRequest == null && r.ShippingFeeAtRequest == null && r.RecipientPaysAtRequest == null);
            records.SelectMany(r => r.RecordOrders).Select(o => (o.OrderId, o.PriceAtRequest)).Should().BeEquivalentTo(
                [
                    (before.OrderA, (decimal?)null), (before.OrderB, (decimal?)null),
                    (after.OrderA, (decimal?)null), (after.OrderB, (decimal?)null),
                ]);

            // Yalnız gereken sütunlar: veritabanı S3a'da durur, tam varlık sonraki göçün (S3d) Excluded'ını seçip düşerdi.
            (await read.PaymentShipmentStepOrders.AsNoTracking().Where(o => o.LicenseId == license)
                    .Select(o => new { o.OrderId, o.RecordId }).ToListAsync())
                .Select(o => (o.OrderId, o.RecordId)).Should().BeEquivalentTo(
                [
                    (before.StepOrder, (Guid?)before.Record), (after.StepOrder, (Guid?)after.Record), (unbound, (Guid?)null),
                ]);
        }

        // 5. RecordId'de varsayılan kısıt yok: EF'in kısıt bloğu boş geçti, NOT NULL → NULL dönüşü kısıt eklemez.
        (await S2a.CountAsync(conn, """
                sys.default_constraints d
                JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
                WHERE d.parent_object_id = OBJECT_ID(@t) AND c.name = N'RecordId'
                """, ("@t", StepOrders)))
            .Should().Be(0);
    }

    /// <summary>Kaydın yeni üç sütunu ve iki siparişinin fiyatı NULL; adım siparişinin <c>RecordId</c>'si yerinde.</summary>
    private static async Task AssertOldImageRowsAsync(SqlConnection conn, OldImage seed)
    {
        (await S2a.CountAsync(conn,
                $"{Records} WHERE Id = @id AND ShippingThresholdAtRequest IS NULL AND ShippingFeeAtRequest IS NULL AND RecipientPaysAtRequest IS NULL",
                ("@id", seed.Record)))
            .Should().Be(1);
        (await S2a.CountAsync(conn, $"{RecordOrders} WHERE RecordId = @id AND PriceAtRequest IS NULL", ("@id", seed.Record)))
            .Should().Be(2);
        (await S2a.CountAsync(conn, $"{StepOrders} WHERE StepId = @step AND OrderId = @order AND RecordId = @record",
                ("@step", seed.Step), ("@order", seed.StepOrder), ("@record", seed.Record)))
            .Should().Be(1, "AlterColumn veriye dokunmaz");
    }

    /// <summary>Eski imajın satırları ham SQL'le: değişen üç tabloya eski kolon listeleriyle; ödeme ve adım S3a'da değişmez,
    /// yalnız zorunlu kolonlarıyla.</summary>
    private static async Task<OldImage> SeedOldImageAsync(SqlConnection conn, Guid licenseId, DateTimeOffset at)
    {
        var customer = $"{Guid.NewGuid():N}";
        var personKey = $"c:{customer}";
        var seed = new OldImage(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await InsertAsync(conn, Records, PreS3aRecordColumns,
            ("Id", seed.Record), ("LicenseId", licenseId), ("PersonKey", personKey),
            ("PersonKeyHash", SHA256.HashData(Encoding.UTF8.GetBytes(personKey))), ("ScopeKey", $"session:{Guid.NewGuid():N}"),
            ("OwnerWpfCustomerId", customer), ("ReplicaId", Guid.NewGuid()), ("MachineName", "PC-A"),
            ("Kind", (byte)PaymentRequestKind.Lease), ("State", (byte)PaymentRequestState.Delivered), ("ProductTotal", 200m),
            ("TotalBeforeBalance", 240m), ("NetAmount", 240m), ("AppliedAmount", 0m), ("FullyFromBalance", false),
            ("ShippingSettingsVersion", 1), ("RequestHash", SHA256.HashData(seed.Record.ToByteArray())), ("StartedAt", at),
            ("LeaseUntil", at.AddSeconds(120)), ("FinishedAt", at.AddSeconds(30)), ("Version", 1));
        foreach (var order in new[] { seed.OrderA, seed.OrderB })
            await InsertAsync(conn, RecordOrders, PreS3aRecordOrderColumns,
                ("RecordId", seed.Record), ("OrderId", order), ("LicenseId", licenseId));

        var payment = Guid.NewGuid();
        await S2a.ExecAsync(conn, """
            INSERT INTO Payments (Id, LicenseId, PayerName, Amount, PaidAt, ReferansNo, Status, CreatedAt, UpdatedAt,
                                  ShipmentDirective, FraudFlags, ParserConfidence)
            VALUES (@id, @license, N'Göç Testi', 240, @at, @ref, 1, @at, @at, 0, N'', N'Unknown')
            """, ("@id", payment), ("@license", licenseId), ("@at", at), ("@ref", $"r-{Guid.NewGuid():N}"));
        await S2a.ExecAsync(conn, """
            INSERT INTO PaymentShipmentSteps (Id, PaymentId, LicenseId, CustomerKey, State, Attempts, Version, CreatedAt,
                                              StateChangedAt)
            VALUES (@id, @payment, @license, @customer, N'Bound', 0, 1, @at, @at)
            """, ("@id", seed.Step), ("@payment", payment), ("@license", licenseId), ("@customer", customer), ("@at", at));
        await InsertAsync(conn, StepOrders, PreS3aStepOrderColumns,
            ("StepId", seed.Step), ("OrderId", seed.StepOrder), ("LicenseId", licenseId), ("RecordId", seed.Record),
            ("PriceAtApproval", 120m), ("BoundShipmentId", Guid.NewGuid()), ("BoundSetAt", at));
        return seed;
    }

    /// <summary>Listedeki HER kolonu veren INSERT; değeri verilmeyen kolon NULL (emsal S2a senaryosunun yardımcısı).</summary>
    private static async Task InsertAsync(
        SqlConnection conn, string table, string[] columns, params (string Column, object? Value)[] values)
    {
        var given = values.Where(v => v.Value is not null).ToDictionary(v => v.Column, v => v.Value!);
        given.Keys.Should().BeSubsetOf(columns, "eski imaj yalnız kendi kolonlarını yazar");
        var affected = await S2a.ExecAsync(conn,
            $"INSERT INTO {table} ({string.Join(", ", columns)}) " +
            $"VALUES ({string.Join(", ", columns.Select(c => given.ContainsKey(c) ? "@" + c : "NULL"))})",
            given.Select(v => ("@" + v.Key, v.Value)).ToArray());
        affected.Should().Be(1);
    }
}
