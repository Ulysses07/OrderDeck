using System.Data.Common;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Data;

// Motor gerekmez. Express'te zamanladığımız komutun kapsamını üretilen SQL'den de denetle.
public sealed class StockFixMigrationTestsScript
{
    [Fact]
    public void S12_Betik_EskiHareketleriGuncellemeden_FiltreliIndeksOlusturur()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer().Options);
        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(StockFixDatabase.Refresh, StockFixDatabase.Request);
        up.Should().Contain("ADD [RequestId] uniqueidentifier NULL")
            .And.Contain("CREATE UNIQUE INDEX [IX_StockMovements_LicenseId_RequestId] ON [StockMovements] " +
                         "([LicenseId], [RequestId]) WHERE [RequestId] IS NOT NULL")
            .And.NotContainEquivalentOf("ONLINE").And.NotContainEquivalentOf("UPDATE [StockMovements]");
    }
}

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class StockFixMigrationTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    [Fact]
    public async Task BosSema_S04_S12_IkinciGocDegistirmez()
    {
        await using var db = StockFixDatabase.Open(await sql.CreateDatabaseAsync());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        await StockFixDatabase.AssertSchemaAsync(db);
        await migrator.MigrateAsync();
        await StockFixDatabase.AssertSchemaAsync(db);
        (await db.StockMovements.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DoluSema_Yukselt_GeriDon_TekrarYukselt()
    {
        var connection = await sql.CreateDatabaseAsync();
        var seed = await StockFixDatabase.RunUpgradeAsync(connection);
        await using var db = StockFixDatabase.Open(connection);
        var first = await db.Database.GetAppliedMigrationsAsync();
        // Geri dönüş penceresinde eski okuyucunun gördüğü defter, şema geniş kalarak tekrar açılır.
        var legacy = await OldMovement.ReadAsync(db, seed.ProductId);
        legacy.Should().HaveCount(4);
        legacy.Sum(m => m.Quantity).Should().Be(7);
        await db.GetService<IMigrator>().MigrateAsync();
        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(first);
        await seed.AssertOriginalAsync(db);
        await using var factory = new RelationalApiFactory(connection);
        using var scope = factory.Services.CreateScope();
        var api = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        api.Database.IsSqlServer().Should().BeTrue();
        api.Database.GetDbConnection().Database.Should().Be(db.Database.GetDbConnection().Database);
        await StockFixDatabase.AssertSchemaAsync(api);
        await seed.AssertOriginalAsync(api);
        (await OldMovement.ReadAsync(api, seed.ProductId)).Should().Equal(legacy);
        var movements = await api.StockMovements.CountAsync();
        var orders = await api.Orders.CountAsync();
        var balance = await api.StockMovements.SumAsync(m => m.Quantity);
        output.WriteLine($"İkinci göç ve sunucu açılışı sonrası SQL'de {movements} hareket, {orders} sipariş, bakiye {balance}.");
        (movements, orders, balance).Should().Be((4, 3, 7));
    }

    [Fact]
    public async Task EskiYazici_YeniSemayaYazar()
    {
        var connection = await sql.CreateDatabaseAsync();
        var seed = await StockFixDatabase.RunUpgradeAsync(connection);
        await using var db = StockFixDatabase.Open(connection);
        var product = seed.NewProduct("SK00002");
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var entry = seed.OldEntry(product.Id, null, 5);
        await entry.InsertAsync(db);
        (await OldMovement.ReadAsync(db, product.Id)).Should().Equal(entry);
        (await db.StockMovements.SingleAsync(m => m.Id == entry.Id)).RequestId.Should().BeNull();
        (await db.StockMovements.CountAsync()).Should().Be(5);
        await seed.AssertOriginalAsync(db);
    }
}

[Collection(SqlServerExpressCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class StockFixMigrationTestsExpress(SqlServerExpressContainerFixture sql, ITestOutputHelper output)
{
    [Fact]
    public async Task Express_DoluTabloda_FiltreliIndeksSuresi()
    {
        const int extra = 30_000;
        var timer = new IndexTimer();
        await using var db = StockFixDatabase.Open(await sql.CreateDatabaseAsync(), timer);
        var edition = await db.Database.SqlQuery<string>($"""
            SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS [Value]
            """).SingleAsync();
        edition.Should().StartWith("Express");
        var seed = await StockFixDatabase.PrepareAsync(db);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(StockFixDatabase.Refresh);
        await db.Database.ExecuteSqlAsync($"""
            WITH digits(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n))
            INSERT INTO StockMovements (Id, LicenseId, ProductId, Quantity, Reason, OccurredAt, CreatedAt)
            SELECT TOP ({extra}) NEWID(), {seed.LicenseId}, {seed.ProductId}, 1, {(int)StockMovementReason.Entry},
                   SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET()
            FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d CROSS JOIN digits e
            """);
        var count = await db.StockMovements.CountAsync();
        count.Should().Be(extra + 4);

        var watch = Stopwatch.StartNew();
        await migrator.MigrateAsync(StockFixDatabase.Request);
        watch.Stop();
        var elapsed = timer.Durations.Should().ContainSingle().Which;
        output.WriteLine($"{edition}, {count} hareket. CREATE UNIQUE INDEX {elapsed.TotalMilliseconds:F3} ms, " +
                         $"StockEntryRequestId göçü {watch.Elapsed.TotalMilliseconds:F3} ms.");
        await StockFixDatabase.AssertSchemaAsync(db, latest: false);
        await seed.AssertOriginalAsync(db);
        (await db.StockMovements.CountAsync(m => m.RequestId == null)).Should().Be(count);
        (await db.StockMovements.SumAsync(m => m.Quantity)).Should().Be(extra + 7);
    }

    private sealed class IndexTimer : DbCommandInterceptor
    {
        public List<TimeSpan> Durations { get; } = [];

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("CREATE UNIQUE INDEX [IX_StockMovements_LicenseId_RequestId]"))
                Durations.Add(eventData.Duration);
            return ValueTask.FromResult(result);
        }
    }
}
