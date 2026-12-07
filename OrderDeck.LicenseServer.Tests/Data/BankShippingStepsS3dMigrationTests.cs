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
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;
using S2a = OrderDeck.LicenseServer.Tests.Data.BankDecisionsS2aMigrationScenario;
using S3a = OrderDeck.LicenseServer.Tests.Data.BankExpectationsS3aMigrationScenario;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// BankShippingStepsS3d göçü (banka havalesi onayı S3d; spec 2026-10-10 §4.6.2-3, §14, §15 Testler "Göç") gerçek SQL Server'da,
/// DOLU tabloya karşı: hedeften bir önceki göçe (<c>_BankSharedIbanS3b</c>) kadar kur → S3b imajının kolon listesiyle ham SQL'le
/// adım ve iki adım siparişi yaz (biri boş <c>RecordId</c>'li) → yalnız hedefi uygula. Deploy'un otomatik geri alması göçü geri
/// ALMAZ: S3b imajı yeni şemada yazmayı (DEFAULT 0) ve okumayı sürdürür, S3d geri alınınca S3d'nin yazdığı <c>Excluded</c>
/// satırını da okur. Yalnız Developer'da koşar (ONLINE yokluğunu betik testi sınar). Değerler üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankShippingStepsS3dMigrationTests
{
    private readonly SqlServerContainerFixture _sql;
    private readonly ITestOutputHelper _output;

    public BankShippingStepsS3dMigrationTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    {
        _sql = sql;
        _output = output;
    }

    [Fact]
    public async Task Goc_eski_imajin_INSERTi_Excluded_0_alir_eski_imaj_okur_varsayilan_kisit_var()
        => await BankShippingStepsS3dMigrationScenario.RunAsync(await _sql.CreateDatabaseAsync(), _output);
}

/// <summary>Göçün işlemleri ve betiği — bağlantı açmaz, Docker'sız koşar.</summary>
public sealed class BankShippingStepsS3dMigrationScriptTests
{
    private static readonly IReadOnlyList<MigrationOperation> Up = new BankShippingStepsS3d().UpOperations;

    [Fact]
    public void Yalniz_Excluded_sutununu_ekler()
    {
        Up.Should().NotContain(o => o.GetType().Name.StartsWith("Drop", StringComparison.Ordinal)
            || o.GetType().Name.StartsWith("Rename", StringComparison.Ordinal)
            || o is SqlOperation, "yalnız genişletir, elle SQL yok");

        var add = Up.Should().ContainSingle("göç yalnız Excluded sütununu ekler")
            .Which.Should().BeOfType<AddColumnOperation>().Subject;
        (add.Table, add.Name, add.ClrType, add.ColumnType, add.IsNullable, add.DefaultValue).Should().Be(
            (BankShippingStepsS3dMigrationScenario.StepOrders, "Excluded", typeof(bool), "bit", false, (object)false),
            "geri alınan imajın INSERT'i sütunu vermez: NOT NULL sütunun kalıcı DB varsayılanı olmalı");
    }

    [Fact]
    public void Betikte_ONLINE_yok_Excluded_bit_NOT_NULL_DEFAULT()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=betik-uretimi;Database=yok").Options);
        var (previous, target) = BankShippingStepsS3dMigrationScenario.Migrations(db);
        previous.Should().EndWith("_BankSharedIbanS3b", "göç S3b şemasında koşar");

        var script = db.GetService<IMigrator>().GenerateScript(previous, target);

        Regex.IsMatch(script, @"\bONLINE\b", RegexOptions.IgnoreCase).Should().BeFalse("prod Express");
        script.Should().Contain("[Excluded] bit NOT NULL DEFAULT");
    }
}

/// <summary>Senaryo testten ayrı (desen <see cref="BankDecisionsS2aMigrationScenario"/>; bağlantı yardımcıları oradan).</summary>
internal static class BankShippingStepsS3dMigrationScenario
{
    internal const string StepOrders = "PaymentShipmentStepOrders";

    /// <summary>Eski imajın lisansı, adımı ve iki adım siparişi: isteği seçmiş satır (<paramref name="Record"/>) ve boş
    /// <c>RecordId</c>'li kart satırı, ikisi de bağlı.</summary>
    private sealed record OldImage(Guid License, Guid Step, Guid WithRecord, Guid Record, Guid CardRow);

    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_BankShippingStepsS3d", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }

    public static async Task RunAsync(string connectionString, ITestOutputHelper output)
    {
        await using var db = S2a.NewDb(connectionString);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = Migrations(db);
        previous.Should().EndWith("_BankSharedIbanS3b", "göç S3b şemasında koşar");
        await migrator.MigrateAsync(previous);

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        (await S2a.ColumnsAsync(conn, StepOrders)).Should().BeEquivalentTo(S3a.PreS3aStepOrderColumns,
            "S3b adım siparişine dokunmadı: S3b imajının kolon listesi S3a'nınkidir");

        var seed = await SeedOldImageAsync(conn, DateTimeOffset.UtcNow.AddDays(-1));

        var watch = Stopwatch.StartNew();
        await migrator.MigrateAsync(target);
        watch.Stop();
        output.WriteLine(
            $"BankShippingStepsS3d göçü: {await S2a.ScalarAsync<string>(conn, "SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(128))")}, " +
            $"{StepOrders}={await S2a.CountAsync(conn, StepOrders)} → {watch.ElapsedMilliseconds} ms");

        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(target);

        // 1. Yalnız Excluded eklendi: NOT NULL ve kalıcı DB varsayılanıyla (EF'in DEFAULT CAST(0 AS bit)'i SQL Server'da böyle
        // okunur; deploy sonrası D1 aynısını bekler).
        (await S2a.ColumnsAsync(conn, StepOrders)).Should().BeEquivalentTo([.. S3a.PreS3aStepOrderColumns, "Excluded"]);
        (await S2a.ScalarAsync<string>(conn, """
                SELECT d.definition FROM sys.columns c
                JOIN sys.default_constraints d ON d.parent_object_id = c.object_id AND d.parent_column_id = c.column_id
                WHERE c.object_id = OBJECT_ID(@t) AND c.name = N'Excluded' AND c.is_nullable = 0
                """, ("@t", StepOrders)))
            .Should().Be("(CONVERT([bit],(0)))");

        // 2. Eski satırlar 0 aldı: geri doldurma yok, değeri DEFAULT verdi.
        (await S2a.CountAsync(conn, $"{StepOrders} WHERE StepId = @step AND Excluded = 0", ("@step", seed.Step)))
            .Should().Be(2);

        // 3. Otomatik geri alma: S3b imajı göçten sonra da kendi kolon listesiyle yazar, satır 0 alır.
        var after = Guid.NewGuid();
        await InsertOldImageStepOrderAsync(conn, seed, after, seed.Record, bound: false);
        (await S2a.CountAsync(conn, $"{StepOrders} WHERE StepId = @step AND OrderId = @order AND Excluded = 0",
                ("@step", seed.Step), ("@order", after)))
            .Should().Be(1);

        // 4. S3d'nin (güncel modelin) yazdığı Excluded satırı: S3d geri alınınca S3b imajı kendi kolon listesiyle hepsini düşmeden
        // okur, boş RecordId'li ve Excluded satır dahil.
        var excluded = Guid.NewGuid();
        await using (var write = S2a.NewDb(connectionString))
        {
            write.PaymentShipmentStepOrders.Add(new PaymentShipmentStepOrder
            {
                StepId = seed.Step, OrderId = excluded, LicenseId = seed.License, RecordId = seed.Record, PriceAtApproval = 100m,
                Excluded = true,
            });
            await write.SaveChangesAsync();
        }

        (await OldImageReadAsync(conn, seed.Step)).Should().BeEquivalentTo(
            [
                (seed.WithRecord, (Guid?)seed.Record), (seed.CardRow, (Guid?)null), (after, (Guid?)seed.Record),
                (excluded, (Guid?)seed.Record),
            ]);

        // 5. Güncel model dört satırı düşmeden okur; yalnız S3d'nin yazdığı satır Excluded.
        await using var read = S2a.NewDb(connectionString);
        (await read.PaymentShipmentStepOrders.AsNoTracking().Where(o => o.StepId == seed.Step).ToListAsync())
            .Select(o => (o.OrderId, o.RecordId, o.Excluded)).Should().BeEquivalentTo(
            [
                (seed.WithRecord, (Guid?)seed.Record, false), (seed.CardRow, (Guid?)null, false),
                (after, (Guid?)seed.Record, false), (excluded, (Guid?)seed.Record, true),
            ]);
    }

    /// <summary>Eski imajın satırları ham SQL'le: ödeme ve adım S3d'de değişmez, yalnız zorunlu kolonlarıyla; adım siparişleri
    /// S3b imajının TAM kolon listesiyle.</summary>
    private static async Task<OldImage> SeedOldImageAsync(SqlConnection conn, DateTimeOffset at)
    {
        var account = await S2a.InsertAccountAsync(conn);
        var license = await S2a.InsertPreS2aLicenseAsync(conn, account);
        var seed = new OldImage(license, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var payment = Guid.NewGuid();
        await S2a.ExecAsync(conn, """
            INSERT INTO Payments (Id, LicenseId, PayerName, Amount, PaidAt, ReferansNo, Status, CreatedAt, UpdatedAt,
                                  ShipmentDirective, FraudFlags, ParserConfidence)
            VALUES (@id, @license, N'Göç Testi', 200, @at, @ref, 1, @at, @at, 0, N'', N'Unknown')
            """, ("@id", payment), ("@license", license), ("@at", at), ("@ref", $"r-{Guid.NewGuid():N}"));
        await S2a.ExecAsync(conn, """
            INSERT INTO PaymentShipmentSteps (Id, PaymentId, LicenseId, CustomerKey, State, Attempts, Version, CreatedAt,
                                              StateChangedAt)
            VALUES (@id, @payment, @license, @customer, N'Bound', 0, 1, @at, @at)
            """, ("@id", seed.Step), ("@payment", payment), ("@license", license), ("@customer", $"{Guid.NewGuid():N}"),
            ("@at", at));
        await InsertOldImageStepOrderAsync(conn, seed, seed.WithRecord, seed.Record, bound: true);
        await InsertOldImageStepOrderAsync(conn, seed, seed.CardRow, record: null, bound: true);
        return seed;
    }

    /// <summary>S3b imajının adım siparişi yazımı: kolon listesinin tamamı, ham SQL; bağlıysa yeni bir dosya ve şimdiki an.</summary>
    private static async Task InsertOldImageStepOrderAsync(
        SqlConnection conn, OldImage seed, Guid order, Guid? record, bool bound)
    {
        var at = DateTimeOffset.UtcNow;
        var values = new Dictionary<string, object>
        {
            ["StepId"] = seed.Step, ["OrderId"] = order, ["LicenseId"] = seed.License,
            ["RecordId"] = (object?)record ?? DBNull.Value, ["PriceAtApproval"] = 100m,
            ["BoundShipmentId"] = bound ? (object)Guid.NewGuid() : DBNull.Value,
            ["BoundSetAt"] = bound ? (object)at : DBNull.Value,
        };
        values.Keys.Should().BeEquivalentTo(S3a.PreS3aStepOrderColumns, "eski imaj kolon listesinin tamamını yazar");

        var columns = S3a.PreS3aStepOrderColumns;
        (await S2a.ExecAsync(conn,
                $"INSERT INTO {StepOrders} ({string.Join(", ", columns)}) " +
                $"VALUES ({string.Join(", ", columns.Select(c => "@" + c))})",
                columns.Select(c => ("@" + c, values[c])).ToArray()))
            .Should().Be(1);
    }

    /// <summary>S3b imajının okuması: sütunları adıyla seçer (EF), göçün eklediği sütunu görmez.</summary>
    private static async Task<List<(Guid OrderId, Guid? RecordId)>> OldImageReadAsync(SqlConnection conn, Guid step)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {string.Join(", ", S3a.PreS3aStepOrderColumns)} FROM {StepOrders} WHERE StepId = @step";
        cmd.Parameters.AddWithValue("@step", step);
        var rows = new List<(Guid OrderId, Guid? RecordId)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        var (orderAt, recordAt) = (reader.GetOrdinal("OrderId"), reader.GetOrdinal("RecordId"));
        while (await reader.ReadAsync())
            rows.Add((reader.GetGuid(orderAt), reader.IsDBNull(recordAt) ? (Guid?)null : reader.GetGuid(recordAt)));
        return rows;
    }
}
