using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>Yazım düzeltmesi göçünün (<c>CustomerUsernameFix</c>) ve bir öncekinin adı.</summary>
internal static class CustomerUsernameFixUpgrade
{
    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_CustomerUsernameFix", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }
}

/// <summary>
/// Yanlış yazılmış adı düzelt (spec 2026-12-22 §9, §10, §13, §17): takma ad, düzeltme kaydı ve kaydın gönderim listesi
/// eklemeli göçle gelir. Var olan sütun, indeks ve satırlara dokunulmaz; projeksiyonun yeni eşzamanlılık jetonu
/// (<c>MergedIntoId</c>) şemaya yansımaz. Lisans, platform ve anahtar başına tek kaldırılmamış takma adı SQL koyar,
/// kaldırılmış satır yeni takma adı engellemez. <c>MergedIntoId</c>'yi değiştiren kayıt, aynı satırı ondan önce okumuş
/// bayat yazımı eşzamanlılık hatasına düşürür. Gerçek SQL Server şart: InMemory süzgeçli tekil indeksi uygulamaz.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CustomerUsernameFixMigrationTests(SqlServerContainerFixture sql)
{
    private const string Platform = "instagram";

    private sealed record RowCounts(int Licenses, int Customers);

    [Fact]
    public async Task Goc_uc_tabloyu_ve_suzgecli_tekil_indeksi_kurar()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var db = StockFixDatabase.Open(connection);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = CustomerUsernameFixUpgrade.Migrations(db);

        // Göç yalnız ekler: satır doldurmaz, silmez, var olan tabloyu (projeksiyon dahil) değiştirmez.
        var script = migrator.GenerateScript(previous, target);
        script.Should().NotContain("DROP ").And.NotContain("UPDATE ").And.NotContain("DELETE FROM")
            .And.NotContain("ALTER TABLE").And.NotContainEquivalentOf("DEFAULT");
        db.Database.HasPendingModelChanges().Should().BeFalse("model, jeton dahil, göçlerle aynı");

        await migrator.MigrateAsync(previous);
        var schemaBefore = await SchemaAsync(db);
        schemaBefore.Should().NotContain(line => line.StartsWith("CustomerUsername", StringComparison.Ordinal));

        // Önceki şemanın satırları: lisans, asıl kayıt ve kopyası.
        var (licenseId, wrong, real) = await SeedPairAsync(db, connection);
        var before = await RowCountsAsync(db);

        await migrator.MigrateAsync(target);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(target);
        // Eklenenler bu göçün şemasında ölçülür: sonraki göçlerin tabloları bu kümeye girmez.
        var schemaAtTarget = await SchemaAsync(db);
        await migrator.MigrateAsync();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();

        // Var olan sütun, indeks ve yabancı anahtarlar aynen; eklenenler tam bu küme. Projeksiyona yabancı anahtar ve
        // gönderim tablosuna bağ yok.
        schemaAtTarget.Should().Contain(schemaBefore);
        schemaAtTarget.Except(schemaBefore).Should().BeEquivalentTo(ExpectedAdditions);

        // Satırlar aynen, yeni tablolar boş.
        before.Should().Be(new RowCounts(Licenses: 1, Customers: 2));
        (await RowCountsAsync(db)).Should().Be(before);
        (await db.CustomerUsernameAliases.CountAsync()).Should().Be(0);
        (await db.CustomerUsernameFixRecords.CountAsync()).Should().Be(0);
        (await db.CustomerUsernameFixSubmissions.CountAsync()).Should().Be(0);
        var stored = await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.LicenseId == licenseId).ToDictionaryAsync(p => p.Id);
        stored[wrong.Id].MergedIntoId.Should().Be(real.Id);
        stored[real.Id].Phone.Should().Be(real.Phone);
    }

    [Fact]
    public async Task Ayni_anahtarda_ikinci_etkin_takma_ad_reddedilir_kaldirilmis_olan_engellemez()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var db = StockFixDatabase.Open(connection);
        await db.GetService<IMigrator>().MigrateAsync();
        var (licenseId, wrong, real) = await SeedPairAsync(db, connection);

        var first = Alias(wrong, real.Id);
        db.CustomerUsernameAliases.Add(first);
        await db.SaveChangesAsync();

        // Aynı anahtarda ikinci etkin takma ad: süzgeçli tekil indeks reddeder, uygulama ihlali adıyla tanır.
        db.CustomerUsernameAliases.Add(Alias(wrong, real.Id));
        var duplicate = (await FluentActions.Invoking(() => db.SaveChangesAsync())
            .Should().ThrowAsync<DbUpdateException>()).Which;
        CustomerUsernameAliasIndex.IsViolation(duplicate).Should().BeTrue();
        duplicate.InnerException.Should().BeOfType<SqlException>()
            .Which.Should().Match<SqlException>(e => CustomerUsernameAliasIndex.IsViolation(e));
        CustomerIdentityIndex.IsViolation(duplicate).Should().BeFalse("projeksiyonun kimlik indeksiyle karışmaz");
        db.ChangeTracker.Clear();

        // Kaldırılmış takma ad engellemez: aynı anahtar yeniden alınır.
        var removed = await db.CustomerUsernameAliases.SingleAsync(a => a.Id == first.Id);
        removed.RemovedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var second = Alias(wrong, real.Id);
        db.CustomerUsernameAliases.Add(second);
        await db.SaveChangesAsync();

        // Okuyucunun sorguları SQL'e çevrilir: etkin olan bulunur, kaldırılmış olan yalnız geçmişte.
        db.ChangeTracker.Clear();
        var reader = new UsernameAliasReader(db);
        var hits = await reader.FindActiveAsync(licenseId, [(wrong.Platform, wrong.IdentityKey)], default);
        hits.Should().ContainSingle().Which.Value.Should()
            .Be(new UsernameAliasHit(second.Id, wrong.Id, real.Id, real.Phone));
        var history = await reader.OfTargetsAsync([licenseId], [real.Id], includeRemoved: true, default);
        history[real.Id].Select(a => a.Id).Should().BeEquivalentTo([first.Id, second.Id]);
    }

    [Fact]
    public async Task Ikinci_DbContext_MergedIntoId_degistirince_eski_yazim_cakisir()
    {
        var connection = await sql.CreateDatabaseAsync();
        Guid wrongId, realId;
        await using (var setup = StockFixDatabase.Open(connection))
        {
            await setup.GetService<IMigrator>().MigrateAsync();
            var (_, real, wrong) = await SeedCanonicalPairAsync(setup, connection);
            (wrongId, realId) = (wrong.Id, real.Id);
        }

        // İki bağlam aynı satırı asıl kayıt olarak okur: biri düzeltme, öbürü onu okumuş bir itiş.
        await using var fix = StockFixDatabase.Open(connection);
        await using var push = StockFixDatabase.Open(connection);
        var wrongAsFix = await fix.WpfCustomerProjections.SingleAsync(p => p.Id == wrongId);
        var wrongAsPush = await push.WpfCustomerProjections.SingleAsync(p => p.Id == wrongId);

        wrongAsFix.MergedIntoId = realId;
        await fix.SaveChangesAsync();

        wrongAsPush.Phone = TestPhone.NewE164();
        await FluentActions.Invoking(() => push.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();

        // Bayat yazım kopyaya hiçbir şey yazmadı.
        await using var check = StockFixDatabase.Open(connection);
        var stored = await check.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(p => p.Id == wrongId);
        stored.MergedIntoId.Should().Be(realId);
        stored.Phone.Should().BeNull();
    }

    private static readonly string[] ExpectedAdditions =
    [
        "CustomerUsernameAliases.Id uniqueidentifier NOT NULL",
        "CustomerUsernameAliases.LicenseId uniqueidentifier NOT NULL",
        "CustomerUsernameAliases.Platform nvarchar(32) NOT NULL",
        "CustomerUsernameAliases.IdentityKey nvarchar(128) NOT NULL BIN2",
        "CustomerUsernameAliases.Username nvarchar(128) NOT NULL",
        "CustomerUsernameAliases.SourceCustomerId uniqueidentifier NOT NULL",
        "CustomerUsernameAliases.TargetCustomerId uniqueidentifier NOT NULL",
        "CustomerUsernameAliases.CreatedAt datetimeoffset NOT NULL",
        "CustomerUsernameAliases.CreatedByCustomerId uniqueidentifier NOT NULL",
        "CustomerUsernameAliases.CreatedByOperatorId uniqueidentifier NULL",
        "CustomerUsernameAliases.RemovedAt datetimeoffset NULL",
        "CustomerUsernameAliases.RemovedByOperatorId uniqueidentifier NULL",
        "CustomerUsernameAliases.ConflictSeenAt datetimeoffset NULL",
        "CustomerUsernameAliases.ConflictSubmissionId uniqueidentifier NULL",
        "CustomerUsernameAliases index PK_CustomerUsernameAliases UNIQUE (Id)",
        $"CustomerUsernameAliases index {CustomerUsernameAliasIndex.Name} UNIQUE (LicenseId,Platform,IdentityKey) " +
        "WHERE ([RemovedAt] IS NULL)",
        "CustomerUsernameAliases index IX_CustomerUsernameAliases_LicenseId_TargetCustomerId (LicenseId,TargetCustomerId)",
        "CustomerUsernameAliases fk (LicenseId) -> Licenses (Id) CASCADE",
        "CustomerUsernameFixRecords.Id uniqueidentifier NOT NULL",
        "CustomerUsernameFixRecords.LicenseId uniqueidentifier NOT NULL",
        "CustomerUsernameFixRecords.WrongCustomerId uniqueidentifier NOT NULL",
        "CustomerUsernameFixRecords.RealCustomerId uniqueidentifier NOT NULL",
        "CustomerUsernameFixRecords.ActorCustomerId uniqueidentifier NOT NULL",
        "CustomerUsernameFixRecords.ActorOperatorId uniqueidentifier NULL",
        "CustomerUsernameFixRecords.At datetimeoffset NOT NULL",
        "CustomerUsernameFixRecords.Orders int NOT NULL",
        "CustomerUsernameFixRecords.Shipments int NOT NULL",
        "CustomerUsernameFixRecords.Links int NOT NULL",
        "CustomerUsernameFixRecords.BalanceTransactions int NOT NULL",
        "CustomerUsernameFixRecords.Balances int NOT NULL",
        "CustomerUsernameFixRecords.IbanMemories int NOT NULL",
        "CustomerUsernameFixRecords.PaymentMatches int NOT NULL",
        "CustomerUsernameFixRecords.WaConversations int NOT NULL",
        "CustomerUsernameFixRecords.Payments int NOT NULL",
        "CustomerUsernameFixRecords index PK_CustomerUsernameFixRecords UNIQUE (Id)",
        "CustomerUsernameFixRecords index IX_CustomerUsernameFixRecords_LicenseId_RealCustomerId (LicenseId,RealCustomerId)",
        "CustomerUsernameFixRecords index IX_CustomerUsernameFixRecords_LicenseId_WrongCustomerId (LicenseId,WrongCustomerId)",
        "CustomerUsernameFixRecords fk (LicenseId) -> Licenses (Id) CASCADE",
        "CustomerUsernameFixSubmissions.FixRecordId uniqueidentifier NOT NULL",
        "CustomerUsernameFixSubmissions.IntakeFormSubmissionId uniqueidentifier NOT NULL",
        "CustomerUsernameFixSubmissions index PK_CustomerUsernameFixSubmissions UNIQUE (FixRecordId,IntakeFormSubmissionId)",
        "CustomerUsernameFixSubmissions index IX_CustomerUsernameFixSubmissions_IntakeFormSubmissionId (IntakeFormSubmissionId)",
        "CustomerUsernameFixSubmissions fk (FixRecordId) -> CustomerUsernameFixRecords (Id) CASCADE",
    ];

    /// <summary>T'nin takma adı; anahtar <c>Username</c>'den türer.</summary>
    private static CustomerUsernameAlias Alias(WpfCustomerProjection wrong, Guid targetId) => new()
    {
        Id = Guid.NewGuid(), LicenseId = wrong.LicenseId, Platform = wrong.Platform, Username = wrong.Username,
        SourceCustomerId = wrong.Id, TargetCustomerId = targetId,
        CreatedAt = DateTimeOffset.UtcNow, CreatedByCustomerId = Guid.NewGuid(),
    };

    /// <summary>Lisans (SQL ile, hesabıyla) ve aynı kişinin iki satırı: telefonlu asıl kayıt R ve ona yönlenmiş T. Satırlar
    /// fatura bloğu öncesi sütunlarla, SQL ile: göç testi onları önceki şemaya yazar, bugünkü model sonraki göçün
    /// (CustomerInvoiceBlock) sütunlarını da yazardı. Son şemada da aynı satırı verir.</summary>
    private static async Task<(Guid LicenseId, WpfCustomerProjection Wrong, WpfCustomerProjection Real)> SeedPairAsync(
        LicenseDbContext db, string connectionString)
    {
        var licenseId = await LicenseAsync(connectionString);
        var real = Row(licenseId, "ornek_hesap", TestPhone.NewE164());
        var wrong = Row(licenseId, "ornekhesap");
        wrong.MergedIntoId = real.Id;
        await PreInvoiceBlockRows.InsertProjectionAsync(db, real);
        await PreInvoiceBlockRows.InsertProjectionAsync(db, wrong);
        return (licenseId, wrong, real);
    }

    /// <summary>Lisans ve iki asıl kayıt: telefonlu R ve telefonsuz T (henüz birleşmemiş).</summary>
    private static async Task<(Guid LicenseId, WpfCustomerProjection Real, WpfCustomerProjection Wrong)>
        SeedCanonicalPairAsync(LicenseDbContext db, string connectionString)
    {
        var licenseId = await LicenseAsync(connectionString);
        var real = Row(licenseId, "ornek_hesap", TestPhone.NewE164());
        var wrong = Row(licenseId, "ornekhesap");
        db.WpfCustomerProjections.AddRange(real, wrong);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (licenseId, real, wrong);
    }

    private static WpfCustomerProjection Row(Guid licenseId, string username, string? phone = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Platform = Platform, Username = username, Phone = phone,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task<Guid> LicenseAsync(string connectionString)
    {
        var now = DateTimeOffset.UtcNow;
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        var account = await OperatorScopeSeed.CustomerAsync(conn, now);
        return await OperatorScopeSeed.LicenseAsync(conn, account, now.AddDays(-1), now.AddYears(1), bank: false);
    }

    private static Task<RowCounts> RowCountsAsync(LicenseDbContext db) => db.Database.SqlQuery<RowCounts>($"""
        SELECT (SELECT COUNT(*) FROM [Licenses]) AS [Licenses],
               (SELECT COUNT(*) FROM [WpfCustomerProjections]) AS [Customers]
        """).SingleAsync();

    /// <summary>Şemanın karşılaştırılabilir dökümü: sütunlar (BIN2 harmanı işaretli), indeksler, kısıtlar ve yabancı
    /// anahtarlar (<c>OrderReturnsMigrationTests</c> deseni).</summary>
    private static async Task<List<string>> SchemaAsync(LicenseDbContext db)
    {
        var columns = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(t.name, '.', c.name, ' ', TYPE_NAME(c.user_type_id),
                          CASE WHEN TYPE_NAME(c.user_type_id) = 'decimal' THEN CONCAT('(', c.precision, ',', c.scale, ')')
                               WHEN TYPE_NAME(c.user_type_id) = 'nvarchar'
                                    THEN CONCAT('(', IIF(c.max_length = -1, 'max', CAST(c.max_length / 2 AS varchar(10))), ')')
                               WHEN TYPE_NAME(c.user_type_id) IN ('varchar', 'varbinary', 'binary')
                                    THEN CONCAT('(', IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(10))), ')')
                               ELSE '' END,
                          IIF(c.is_nullable = 1, ' NULL', ' NOT NULL'), IIF(c.default_object_id <> 0, ' DEFAULT', ''),
                          IIF(c.is_computed = 1, ' COMPUTED', ''),
                          IIF(c.collation_name LIKE '%[_]BIN2', ' BIN2', '')) AS [Value]
            FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id
            """).ToListAsync();
        var indexes = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(t.name, ' index ', i.name, IIF(i.is_unique = 1, ' UNIQUE', ''), ' (',
                          STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal), ')',
                          IIF(i.has_filter = 1, CONCAT(' WHERE ', i.filter_definition), ''),
                          IIF(i.is_disabled = 1, ' DISABLED', '')) AS [Value]
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            GROUP BY t.name, i.name, i.is_unique, i.has_filter, i.filter_definition, i.is_disabled
            """).ToListAsync();
        var checks = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(OBJECT_NAME(parent_object_id), ' check ', name, ' ', definition,
                          IIF(is_disabled = 1 OR is_not_trusted = 1, ' UNTRUSTED', '')) AS [Value]
            FROM sys.check_constraints
            """).ToListAsync();
        var foreignKeys = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(OBJECT_NAME(f.parent_object_id), ' fk (',
                          STRING_AGG(COL_NAME(k.parent_object_id, k.parent_column_id), ',')
                              WITHIN GROUP (ORDER BY k.constraint_column_id), ') -> ',
                          OBJECT_NAME(f.referenced_object_id), ' (',
                          STRING_AGG(COL_NAME(k.referenced_object_id, k.referenced_column_id), ',')
                              WITHIN GROUP (ORDER BY k.constraint_column_id), ') ', f.delete_referential_action_desc,
                          IIF(f.is_disabled = 1 OR f.is_not_trusted = 1, ' UNTRUSTED', '')) AS [Value]
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
            GROUP BY f.object_id, f.parent_object_id, f.referenced_object_id, f.delete_referential_action_desc,
                     f.is_disabled, f.is_not_trusted
            """).ToListAsync();
        return [.. columns.Concat(indexes).Concat(checks).Concat(foreignKeys).Order(StringComparer.Ordinal)];
    }
}
