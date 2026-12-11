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
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;
using S2a = OrderDeck.LicenseServer.Tests.Data.BankDecisionsS2aMigrationScenario;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// BankFeedAlertsS3c göçü (banka havalesi onayı S3c; spec 2026-10-10 §14 "Gözlem"; S3c planı Karar 8) gerçek SQL Server'da:
/// hedeften bir önceki göçe (<c>_BankShippingStepsS3d</c>) kadar kur → yalnız hedefi uygula. Göç yalnız genişletir: yeni boş
/// <c>BankFeedAlerts</c> tablosu, birincil anahtarı (lisans, neden), lisansa kaskad FK. Deploy'un otomatik geri alması göçü geri
/// ALMAZ: önceki imaj tabloyu bilmez, okumaz, yazmaz. Yalnız Developer'da koşar (ONLINE yokluğunu betik testi sınar). Değerler
/// üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankFeedAlertsS3cMigrationTests
{
    private readonly SqlServerContainerFixture _sql;
    private readonly ITestOutputHelper _output;

    public BankFeedAlertsS3cMigrationTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    {
        _sql = sql;
        _output = output;
    }

    [Fact]
    public async Task Goc_tabloyu_ekler_lisans_silinince_satirlar_gider()
        => await BankFeedAlertsS3cMigrationScenario.RunAsync(await _sql.CreateDatabaseAsync(), _output);
}

/// <summary>Göçün işlemleri ve betiği — bağlantı açmaz, Docker'sız koşar.</summary>
public sealed class BankFeedAlertsS3cMigrationScriptTests
{
    private static readonly IReadOnlyList<MigrationOperation> Up = new BankFeedAlertsS3c().UpOperations;

    [Fact]
    public void Yalniz_BankFeedAlerts_tablosunu_ekler()
    {
        Up.Should().NotContain(o => o.GetType().Name.StartsWith("Drop", StringComparison.Ordinal)
            || o.GetType().Name.StartsWith("Alter", StringComparison.Ordinal)
            || o.GetType().Name.StartsWith("Rename", StringComparison.Ordinal)
            || o is SqlOperation, "yalnız genişletir, elle SQL yok");

        var create = Up.Should().ContainSingle("göç yalnız bekçinin tablosunu ekler")
            .Which.Should().BeOfType<CreateTableOperation>().Subject;
        create.Name.Should().Be(BankFeedAlertsS3cMigrationScenario.Table);
        create.PrimaryKey!.Columns.Should().Equal("LicenseId", "Reason");

        var fk = create.ForeignKeys.Should().ContainSingle().Subject;
        (fk.PrincipalTable, fk.OnDelete).Should().Be(("Licenses", ReferentialAction.Cascade));
        fk.Columns.Should().Equal("LicenseId");
        fk.PrincipalColumns.Should().Equal("Id");

        var reason = create.Columns.Single(c => c.Name == "Reason");
        (reason.ColumnType, reason.IsNullable).Should().Be(("nvarchar(16)", false));
        create.Columns.Select(c => c.Name).Should().BeEquivalentTo(BankFeedAlertsS3cMigrationScenario.Columns);
    }

    [Fact]
    public void Betikte_ONLINE_yok_tek_CREATE_TABLE()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=betik-uretimi;Database=yok").Options);
        var (previous, target) = BankFeedAlertsS3cMigrationScenario.Migrations(db);
        previous.Should().EndWith("_BankShippingStepsS3d", "göç S3d şemasında koşar");

        var script = db.GetService<IMigrator>().GenerateScript(previous, target);

        Regex.IsMatch(script, @"\bONLINE\b", RegexOptions.IgnoreCase).Should().BeFalse("prod Express");
        Regex.Matches(script, @"\bCREATE\s+TABLE\s+(\S+)", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value)
            .Should().ContainSingle("göç yalnız bekçinin tablosunu kurar")
            .Which.Should().Be($"[{BankFeedAlertsS3cMigrationScenario.Table}]");
        Regex.IsMatch(script, @"\b(DROP|ALTER\s+TABLE|CREATE\s+(UNIQUE\s+)?INDEX)\b", RegexOptions.IgnoreCase)
            .Should().BeFalse("var olan sütun ya da indeks değişmez; FK'nın indeksi birincil anahtarın önüdür");
        script.Should().Contain("[Reason] nvarchar(16) NOT NULL");
    }
}

/// <summary>Senaryo testten ayrı (desen <see cref="BankDecisionsS2aMigrationScenario"/>; bağlantı yardımcıları oradan).</summary>
internal static class BankFeedAlertsS3cMigrationScenario
{
    internal const string Table = "BankFeedAlerts";
    internal static readonly string[] Columns = ["LicenseId", "Reason", "LastSentAt"];

    private sealed record ForeignKeyInfo(string Column, string Referenced, string OnDelete);

    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_BankFeedAlertsS3c", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }

    public static async Task RunAsync(string connectionString, ITestOutputHelper output)
    {
        await using var db = S2a.NewDb(connectionString);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = Migrations(db);
        previous.Should().EndWith("_BankShippingStepsS3d", "göç S3d şemasında koşar");
        await migrator.MigrateAsync(previous);

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        (await S2a.ColumnsAsync(conn, Table)).Should().BeEmpty("önceki şemada tablo yok");

        var watch = Stopwatch.StartNew();
        await migrator.MigrateAsync(target);
        watch.Stop();
        output.WriteLine(
            $"BankFeedAlertsS3c göçü: {await S2a.ScalarAsync<string>(conn, "SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(128))")} " +
            $"→ {watch.ElapsedMilliseconds} ms");

        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(target);

        // 1. Tablo ve kolonlar; birincil anahtar (lisans, neden); tek FK lisansa kaskad.
        (await S2a.ColumnsAsync(conn, Table)).Should().BeEquivalentTo(Columns);
        (await S2a.IndexAsync(conn, Table, $"PK_{Table}"))
            .Should().Be(new S2a.IndexInfo("LicenseId,Reason", null, true));
        (await ForeignKeysAsync(conn)).Should().Equal(new ForeignKeyInfo("LicenseId", "Licenses", "CASCADE"));
        (await S2a.CountAsync(conn, Table)).Should().Be(0, "göç geri doldurmaz");

        // 2. Lisans ve iki neden; aynı (lisans, neden) ikinci satır birincil anahtarda düşer.
        var account = await S2a.InsertAccountAsync(conn);
        var license = await S2a.InsertPreS2aLicenseAsync(conn, account);
        var at = DateTimeOffset.UtcNow;
        await InsertAsync(conn, license, "Stale", at);
        await InsertAsync(conn, license, "Connection", at);
        var duplicate = await S2a.SqlErrorAsync(() => InsertAsync(conn, license, "Stale", at.AddHours(1)));
        duplicate.Number.Should().Be(2627);
        duplicate.Message.Should().Contain($"'PK_{Table}'");
        (await S2a.CountAsync(conn, $"{Table} WHERE LicenseId = @license", ("@license", license))).Should().Be(2);

        // 3. Lisans silinince satırlar DB kaskadıyla gider (KVKK silmesi lisansı siler).
        (await S2a.ExecAsync(conn, "DELETE FROM Licenses WHERE Id = @license", ("@license", license))).Should().Be(1);
        (await S2a.CountAsync(conn, $"{Table} WHERE LicenseId = @license", ("@license", license))).Should().Be(0);
    }

    private static async Task InsertAsync(SqlConnection conn, Guid license, string reason, DateTimeOffset at) =>
        (await S2a.ExecAsync(conn,
                $"INSERT INTO {Table} (LicenseId, Reason, LastSentAt) VALUES (@license, @reason, @at)",
                ("@license", license), ("@reason", reason), ("@at", at)))
            .Should().Be(1);

    private static async Task<List<ForeignKeyInfo>> ForeignKeysAsync(SqlConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.name, OBJECT_NAME(k.referenced_object_id), k.delete_referential_action_desc
            FROM sys.foreign_keys k
            JOIN sys.foreign_key_columns kc ON kc.constraint_object_id = k.object_id
            JOIN sys.columns c ON c.object_id = kc.parent_object_id AND c.column_id = kc.parent_column_id
            WHERE k.parent_object_id = OBJECT_ID(@t)
            """;
        cmd.Parameters.AddWithValue("@t", Table);
        var keys = new List<ForeignKeyInfo>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            keys.Add(new ForeignKeyInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return keys;
    }
}
