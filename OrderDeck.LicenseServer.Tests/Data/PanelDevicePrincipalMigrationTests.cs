using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>Y18 göçünün (<c>PanelDevicePrincipal</c>) ve bir öncekinin adı.</summary>
internal static class PanelDevicePrincipalUpgrade
{
    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_PanelDevicePrincipal", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }
}

// Motor gerekmez: göç yalnız ekler, hiçbir satırı doldurmaz veya silmez.
public sealed class PanelDevicePrincipalMigrationTestsScript
{
    [Fact]
    public void PanelDevicePrincipal_BetikYalnizEkler_SatirDoldurmaz()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer().Options);
        var (previous, target) = PanelDevicePrincipalUpgrade.Migrations(db);
        var script = db.GetService<IMigrator>().GenerateScript(previous, target);

        script.Should().Contain("ALTER TABLE [PushDevices] ADD [RegisteredAsOwner] bit NULL;")
            .And.Contain("ALTER TABLE [PushDevices] ADD [OperatorId] uniqueidentifier NULL;")
            .And.Contain("ALTER TABLE [PushDevices] ADD [BindingId] uniqueidentifier NULL;")
            .And.Contain("CREATE UNIQUE INDEX [IX_PushDevices_PushToken_Bound] ON [PushDevices] ([PushToken]) "
                + "WHERE [RegisteredAsOwner] IS NOT NULL;")
            .And.Contain("CONSTRAINT [CK_PushDevices_Principal] CHECK")
            // CHECK, NULL'dan doğan bilinmeyen sonucu kabul sayar: her dal sahip alanını açıkça sınar.
            .And.Contain("([RegisteredAsOwner] IS NOT NULL AND [RegisteredAsOwner] = 1 AND [OperatorId] IS NULL)")
            .And.Contain("([RegisteredAsOwner] IS NOT NULL AND [RegisteredAsOwner] = 0 AND [OperatorId] IS NOT NULL)")
            .And.NotContain("DROP ").And.NotContain("UPDATE [PushDevices]").And.NotContain("DELETE FROM [PushDevices]")
            .And.NotContainEquivalentOf("DEFAULT");
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}

/// <summary>
/// Y18: cihaz bağı eski yazıcıyla uyumlu genişletilir. Göç öncesi şemaya yalnız eski sütunlarla yazılan cihazlar —
/// iki hesapta aynı adres dahil, yani ortak Android'in bugünkü hâli — göçten sonra aynen kalır ve pasiftir. Eski
/// yazıcı ve eski okuyucu yeni şemada çalışır. Yeni yazıcıda adres başına tek etkin bağ ve bağ alanlarının tutarlılığı
/// SQL'de zorunludur.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelDevicePrincipalMigrationTests(SqlServerContainerFixture sql)
{
    private sealed record LegacyRow(Guid Id, Guid CustomerId, string DeviceId, string Platform, string PushToken,
        DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt);

    private sealed record BindingRow(Guid Id, bool? RegisteredAsOwner, Guid? OperatorId, Guid? BindingId);

    private sealed record ColumnRow(string Name, string Type, bool Nullable, int DefaultId);

    [Fact]
    public async Task EskiCihazlar_GoctenSonraPasif_EskiYaziciUyumlu()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var db = StockFixDatabase.Open(connection);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = PanelDevicePrincipalUpgrade.Migrations(db);
        await migrator.MigrateAsync(previous);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(previous);
        (await NewColumnsAsync(db)).Should().BeEmpty("önceki göçte sütunlar yok");

        // Eski yazıcı: iki hesap, ortak Android kurulumu iki hesapta aynı adresle, bir de iOS.
        var now = DateTimeOffset.UtcNow;
        Guid a, b;
        await using (var conn = await OpenAsync(connection))
        {
            a = await OperatorScopeSeed.CustomerAsync(conn, now);
            b = await OperatorScopeSeed.CustomerAsync(conn, now);
        }
        var sharedDevice = $"dev-{Guid.NewGuid():N}";
        var sharedToken = $"fcm-{Guid.NewGuid():N}";
        var legacy = new[]
        {
            new LegacyRow(Guid.NewGuid(), a, sharedDevice, "android", sharedToken, now.AddDays(-3), now.AddDays(-2)),
            new LegacyRow(Guid.NewGuid(), b, sharedDevice, "android", sharedToken, now.AddDays(-1), now),
            new LegacyRow(Guid.NewGuid(), a, $"dev-{Guid.NewGuid():N}", "ios", $"apns-{Guid.NewGuid():N}", now, now),
        };
        foreach (var row in legacy) await InsertLegacyAsync(db, row);
        (await ReadLegacyAsync(db)).Should().BeEquivalentTo(legacy);

        await migrator.MigrateAsync(target);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(target);
        (await db.Database.GetPendingMigrationsAsync()).Should()
            .Equal(db.Database.GetMigrations().SkipWhile(m => m != target).Skip(1));
        (await NewColumnsAsync(db)).Should().BeEquivalentTo(new[]
        {
            new ColumnRow("BindingId", "uniqueidentifier", true, 0),
            new ColumnRow("OperatorId", "uniqueidentifier", true, 0),
            new ColumnRow("RegisteredAsOwner", "bit", true, 0),
        });
        (await db.Database.SqlQuery<string>($"""
            SELECT name AS [Value] FROM sys.check_constraints
            WHERE name = {PushDevice.PrincipalCheck} AND parent_object_id = OBJECT_ID('PushDevices')
              AND is_disabled = 0 AND is_not_trusted = 0
            """).ToListAsync()).Should().ContainSingle();
        (await db.Database.SqlQuery<string>($"""
            SELECT filter_definition AS [Value] FROM sys.indexes
            WHERE name = {PushDevice.BoundTokenIndex} AND object_id = OBJECT_ID('PushDevices')
              AND is_unique = 1 AND has_filter = 1
            """).ToListAsync()).Should().ContainSingle().Which.Should().Be("([RegisteredAsOwner] IS NOT NULL)");

        // Mevcut satırlar aynen kalır ve pasiftir: kimin kaydettiği bilinmez, hiçbir oturuma bağlanmaz.
        (await ReadLegacyAsync(db)).Should().BeEquivalentTo(legacy);
        (await ReadBindingsAsync(db)).Should().OnlyContain(r =>
            r.RegisteredAsOwner == null && r.OperatorId == null && r.BindingId == null);

        // Eski yazıcı yeni şemaya eski sütunlarla yazar; satırı pasif kalır. Eski okuyucu hepsini okur.
        var lateLegacy = new LegacyRow(Guid.NewGuid(), b, $"dev-{Guid.NewGuid():N}", "android", sharedToken, now, now);
        await InsertLegacyAsync(db, lateLegacy);
        (await ReadLegacyAsync(db)).Should().BeEquivalentTo(legacy.Append(lateLegacy));
        (await ReadBindingsAsync(db)).Single(r => r.Id == lateLegacy.Id)
            .Should().Be(new BindingRow(lateLegacy.Id, null, null, null));

        // Yeni yazıcı: eski kopyalardan birini sahip bağına çevirir; aynı adreste ikinci etkin bağ reddedilir.
        var owner = await db.PushDevices.SingleAsync(d => d.Id == legacy[0].Id);
        owner.RegisteredAsOwner = true;
        owner.BindingId = Guid.NewGuid();
        await db.SaveChangesAsync();
        var duplicate = await db.PushDevices.SingleAsync(d => d.Id == legacy[1].Id);
        duplicate.RegisteredAsOwner = false;
        duplicate.OperatorId = Guid.NewGuid();
        duplicate.BindingId = Guid.NewGuid();
        var conflict = await FluentActions.Invoking(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        conflict.Which.InnerException.Should().BeOfType<SqlException>()
            .Which.Number.Should().BeOneOf(2601, 2627);
        conflict.Which.InnerException!.Message.Should().Contain(PushDevice.BoundTokenIndex);
        db.ChangeTracker.Clear();

        // Bağ alanları tutarlı olmalı: sahip satırında eleman, eleman satırında boş eleman, pasifte bağ değeri yok.
        var ios = legacy[2].Id;
        foreach (var (owned, operatorId, binding, because) in new (bool?, Guid?, Guid?, string)[]
                 {
                     (true, Guid.NewGuid(), null, "sahip satırında eleman"),
                     (false, null, Guid.NewGuid(), "eleman satırında boş eleman"),
                     (null, null, Guid.NewGuid(), "pasif satırda bağ"),
                     (null, Guid.NewGuid(), null, "pasif satırda eleman"),
                 })
        {
            Func<Task> write = () => db.Database.ExecuteSqlAsync($"""
                UPDATE [PushDevices] SET [RegisteredAsOwner] = {owned}, [OperatorId] = {operatorId},
                                         [BindingId] = {binding}
                WHERE [Id] = {ios}
                """);
            var error = await write.Should().ThrowAsync<SqlException>(because);
            error.Which.Number.Should().Be(547, because);
            error.Which.Message.Should().Contain(PushDevice.PrincipalCheck, because);
        }

        // Pasif kopya aynı adreste kalabilir; geçerli sahip ve eleman bağları yazılır.
        (await db.Database.ExecuteSqlAsync($"""
            UPDATE [PushDevices] SET [RegisteredAsOwner] = 1, [OperatorId] = NULL, [BindingId] = NULL WHERE [Id] = {ios}
            """)).Should().Be(1);
        (await ReadBindingsAsync(db)).Where(r => r.RegisteredAsOwner != null).Select(r => r.Id)
            .Should().BeEquivalentTo([legacy[0].Id, ios]);
        (await ReadLegacyAsync(db)).Should().BeEquivalentTo(legacy.Append(lateLegacy), "eski sütunlar değişmez");
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString)
    {
        var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static Task<int> InsertLegacyAsync(LicenseDbContext db, LegacyRow row) => db.Database.ExecuteSqlAsync($"""
        INSERT INTO [PushDevices] ([Id], [CustomerId], [DeviceId], [Platform], [PushToken], [CreatedAt], [LastSeenAt])
        VALUES ({row.Id}, {row.CustomerId}, {row.DeviceId}, {row.Platform}, {row.PushToken}, {row.CreatedAt},
                {row.LastSeenAt})
        """);

    private static Task<LegacyRow[]> ReadLegacyAsync(LicenseDbContext db) => db.Database.SqlQuery<LegacyRow>($"""
        SELECT [Id], [CustomerId], [DeviceId], [Platform], [PushToken], [CreatedAt], [LastSeenAt] FROM [PushDevices]
        """).ToArrayAsync();

    private static Task<BindingRow[]> ReadBindingsAsync(LicenseDbContext db) => db.Database.SqlQuery<BindingRow>($"""
        SELECT [Id], [RegisteredAsOwner], [OperatorId], [BindingId] FROM [PushDevices]
        """).ToArrayAsync();

    private static Task<List<ColumnRow>> NewColumnsAsync(LicenseDbContext db) => db.Database.SqlQuery<ColumnRow>($"""
        SELECT c.name AS [Name], TYPE_NAME(c.user_type_id) AS [Type], c.is_nullable AS [Nullable],
               c.default_object_id AS [DefaultId]
        FROM sys.columns c
        WHERE c.object_id = OBJECT_ID('PushDevices')
          AND c.name IN ('RegisteredAsOwner', 'OperatorId', 'BindingId')
        """).ToListAsync();
}
