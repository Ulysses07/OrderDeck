using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sales;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>D02 göçünün (<c>OffBroadcastSessions</c>) ve bir öncekinin adı.</summary>
internal static class OffBroadcastUpgrade
{
    /// <summary>Lisans ve gün başına tek yayın dışı oturumu zorlayan süzgeçli tekil indeks.</summary>
    public const string DayIndex = "IX_StreamSessions_LicenseId_OffBroadcastDay";

    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_OffBroadcastSessions", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }
}

/// <summary>
/// D02: yayın dışı günü ve açılış damgası eklemeli göçle gelir. Göç öncesi şemaya yalnız eski sütunlarla yazılan
/// lisans, yayın ve sipariş aynen kalır; yeni sütunlar boştur. Lisans ve İstanbul günü başına ikinci yayın dışı
/// oturumu SQL reddeder; başka lisansın aynı günü ve günü boş yayınlar bu kurala girmez.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OffBroadcastMigrationTests(SqlServerContainerFixture sql)
{
    private sealed record ColumnRow(string Name, string Type, bool Nullable, int DefaultId);

    private sealed record IndexRow(string Name, bool IsUnique, string? Filter, string KeyColumns);

    private sealed record RowCounts(int Licenses, int Sessions, int Orders);

    [Fact]
    public async Task GunlukOturum_AyniGunIkinciSatirReddedilir()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var db = StockFixDatabase.Open(connection);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = OffBroadcastUpgrade.Migrations(db);

        // Göç yalnız ekler: veri doldurmaz, mevcut indeks ve sütunlara dokunmaz.
        var script = migrator.GenerateScript(previous, target);
        script.Should().NotContain("DROP ").And.NotContain("UPDATE ").And.NotContain("DELETE ");
        db.Database.HasPendingModelChanges().Should().BeFalse();

        await migrator.MigrateAsync(previous);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(previous);
        (await NewColumnsAsync(db)).Should().BeEmpty("önceki göçte sütunlar yok");

        // Göç öncesi şema: iki lisans, her birinde devredilmiş bir yayın ve bir sipariş, yalnız eski sütunlarla.
        var now = DateTimeOffset.UtcNow;
        Guid first, second;
        await using (var conn = await OpenAsync(connection))
        {
            var account = await OperatorScopeSeed.CustomerAsync(conn, now);
            first = await OperatorScopeSeed.LicenseAsync(conn, account, now.AddDays(-30), now.AddYears(1), bank: false);
            second = await OperatorScopeSeed.LicenseAsync(conn, account, now.AddDays(-30), now.AddYears(1), bank: false);
        }
        var broadcasts = new Dictionary<Guid, Guid> { [first] = Guid.NewGuid(), [second] = Guid.NewGuid() };
        foreach (var (license, session) in broadcasts)
            await InsertLegacyBroadcastAsync(db, license, session, now);
        var before = await RowCountsAsync(db);
        before.Should().Be(new RowCounts(2, 2, 2));
        var indexesBefore = await StreamSessionIndexesAsync(db);
        indexesBefore.Select(i => i.Name).Should().NotContain(OffBroadcastUpgrade.DayIndex);

        await migrator.MigrateAsync(target);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(target);
        (await db.Database.GetPendingMigrationsAsync()).Should()
            .Equal(db.Database.GetMigrations().SkipWhile(m => m != target).Skip(1));
        await migrator.MigrateAsync();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();

        (await NewColumnsAsync(db)).Should().BeEquivalentTo(new[]
        {
            new ColumnRow("OffBroadcastDay", "date", true, 0),
            new ColumnRow("OffBroadcastSalesEnabledAt", "datetimeoffset", true, 0),
        });
        var indexesAfter = await StreamSessionIndexesAsync(db);
        indexesAfter.Where(i => i.Name != OffBroadcastUpgrade.DayIndex)
            .Should().BeEquivalentTo(indexesBefore, "mevcut indeksler değişmez");
        indexesAfter.Should().ContainSingle(i => i.Name == OffBroadcastUpgrade.DayIndex).Which.Should()
            .Be(new IndexRow(OffBroadcastUpgrade.DayIndex, true, "([OffBroadcastDay] IS NOT NULL)", "LicenseId,OffBroadcastDay"));
        (await RowCountsAsync(db)).Should().Be(before, "göç satır eklemez, silmez");

        // Uygulama modeli gerçek SQL Server'da: eski satırlarda iki yeni sütun boş.
        var day = OffBroadcastCalendar.DayOf(now);
        await using var factory = new RelationalApiFactory(connection);
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            (await app.StreamSessions.AsNoTracking().ToListAsync())
                .Should().HaveCount(2).And.OnlyContain(s => s.OffBroadcastDay == null);
            (await app.Licenses.AsNoTracking().ToListAsync())
                .Should().HaveCount(2).And.OnlyContain(l => l.OffBroadcastSalesEnabledAt == null);
            (await app.Orders.AsNoTracking().CountAsync()).Should().Be(2);

            app.StreamSessions.Add(OffBroadcast(first, day, now));
            await app.SaveChangesAsync();
        }

        // Aynı lisans ve günde ikinci yayın dışı oturum reddedilir.
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            app.StreamSessions.Add(OffBroadcast(first, day, now));
            var conflict = await FluentActions.Invoking(() => app.SaveChangesAsync())
                .Should().ThrowAsync<DbUpdateException>();
            conflict.Which.InnerException.Should().BeOfType<SqlException>()
                .Which.Number.Should().BeOneOf(2601, 2627);
            conflict.Which.InnerException!.Message.Should().Contain(OffBroadcastUpgrade.DayIndex);
        }

        // Başka lisansın aynı günü ve günü boş birden çok yayın geçer.
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            app.StreamSessions.Add(OffBroadcast(second, day, now));
            app.StreamSessions.Add(Broadcast(first, now));
            app.StreamSessions.Add(Broadcast(first, now));
            await app.SaveChangesAsync();
        }

        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            var sessions = await app.StreamSessions.AsNoTracking().ToListAsync();
            sessions.Where(s => s.OffBroadcastDay != null).Select(s => (s.LicenseId, s.OffBroadcastDay))
                .Should().BeEquivalentTo(new (Guid, DateOnly?)[] { (first, day), (second, day) });
            sessions.Count(s => s.LicenseId == first && s.OffBroadcastDay == null).Should().Be(3);
            sessions.Count(s => s.LicenseId == second && s.OffBroadcastDay == null).Should().Be(1);
        }
    }

    private static StreamSession OffBroadcast(Guid licenseId, DateOnly day, DateTimeOffset now)
    {
        var (start, end) = OffBroadcastCalendar.Window(day);
        return new StreamSession
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Title = OffBroadcastCalendar.Title(day),
            StartedAt = start, EndedAt = end, ReleasedAt = now, UpdatedAt = now, OffBroadcastDay = day,
        };
    }

    private static StreamSession Broadcast(Guid licenseId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Title = $"yayin-{Guid.NewGuid():N}", StartedAt = now,
        Platforms = "tiktok", UpdatedAt = now,
    };

    private static LicenseDbContext SqlDb(IServiceScope scope)
    {
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        return db;
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString)
    {
        var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        return conn;
    }

    /// <summary>Göç öncesi imajın yazdığı kadar: devredilmiş yayın ve ona bağlı bir sipariş, yeni sütunlar olmadan.
    /// Metinler sentetiktir.</summary>
    private static async Task InsertLegacyBroadcastAsync(
        LicenseDbContext db, Guid licenseId, Guid sessionId, DateTimeOffset now)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO [StreamSessions] ([Id], [LicenseId], [Title], [StartedAt], [EndedAt], [Platforms],
                                          [UpdatedAt], [ReleasedAt])
            VALUES ({sessionId}, {licenseId}, {$"yayin-{Guid.NewGuid():N}"}, {now.AddHours(-3)}, {now.AddHours(-1)},
                    {"tiktok"}, {now}, {now})
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO [Orders] ([Id], [LicenseId], [SessionId], [CustomerId], [Platform], [Username], [MessageText],
                                  [Code], [Price], [AddedAt], [IsShippingFee], [IsBackupPromoted], [IsTentativeBackup],
                                  [UpdatedAt], [SyncVersion])
            VALUES ({Guid.NewGuid()}, {licenseId}, {sessionId}, {$"c-{Guid.NewGuid():N}"}, {"tiktok"},
                    {$"kullanici-{Guid.NewGuid():N}"}, {"A1"}, {"A1"}, {100.00m}, {now.AddHours(-2)}, {false}, {false},
                    {false}, {now}, {1})
            """);
    }

    private static Task<RowCounts> RowCountsAsync(LicenseDbContext db) => db.Database.SqlQuery<RowCounts>($"""
        SELECT (SELECT COUNT(*) FROM [Licenses]) AS [Licenses], (SELECT COUNT(*) FROM [StreamSessions]) AS [Sessions],
               (SELECT COUNT(*) FROM [Orders]) AS [Orders]
        """).SingleAsync();

    private static Task<List<ColumnRow>> NewColumnsAsync(LicenseDbContext db) => db.Database.SqlQuery<ColumnRow>($"""
        SELECT c.name AS [Name], TYPE_NAME(c.user_type_id) AS [Type], c.is_nullable AS [Nullable],
               c.default_object_id AS [DefaultId]
        FROM sys.columns c
        WHERE (c.object_id = OBJECT_ID('StreamSessions') AND c.name = 'OffBroadcastDay')
           OR (c.object_id = OBJECT_ID('Licenses') AND c.name = 'OffBroadcastSalesEnabledAt')
        """).ToListAsync();

    private static Task<List<IndexRow>> StreamSessionIndexesAsync(LicenseDbContext db) => db.Database.SqlQuery<IndexRow>($"""
        SELECT i.name AS [Name], i.is_unique AS [IsUnique], i.filter_definition AS [Filter],
               STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal) AS [KeyColumns]
        FROM sys.indexes i
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                                 AND ic.is_included_column = 0
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE i.object_id = OBJECT_ID('StreamSessions')
        GROUP BY i.name, i.is_unique, i.filter_definition
        """).ToListAsync();
}
