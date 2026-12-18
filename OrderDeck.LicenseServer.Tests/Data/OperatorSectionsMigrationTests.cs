using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Data.Migrations;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>Y02 göçünün (<c>OperatorSections</c>) adları ve tekrar için yayımlanan doldurma komutu.</summary>
internal static class OperatorSectionsUpgrade
{
    public const string BackfillScriptPath = "deploy/scripts/operator-sections-backfill.sql";

    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_OperatorSections", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }

    /// <summary>Tekrar dosyasının yorumsuz deyimi.</summary>
    public static string BackfillStatement()
    {
        var text = File.ReadAllText(OperatorScopePreflight.FindRepoFile(BackfillScriptPath));
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !l.TrimStart().StartsWith("--"));
        return string.Join("\n", lines).Trim();
    }

    public static string Squash(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();
}

// Motor gerekmez: göç yalnız ekler ve doldurma deyimi tekrar dosyasıyla birebir aynıdır.
public sealed class OperatorSectionsMigrationTestsScript
{
    [Fact]
    public void OperatorSections_BetikYalnizEkler_TekrarDosyasiylaAyniDoldurur()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer().Options);
        var (previous, target) = OperatorSectionsUpgrade.Migrations(db);
        var script = db.GetService<IMigrator>().GenerateScript(previous, target);

        script.Should().Contain("ALTER TABLE [OperatorUsers] ADD [SectionMask] int NULL;")
            .And.Contain("ALTER TABLE [Licenses] ADD [OperatorSectionsEnabledAt] datetimeoffset NULL;")
            .And.Contain("CONSTRAINT [CK_OperatorUsers_SectionMask] CHECK ([SectionMask] IS NULL OR ([SectionMask] >= 0 AND [SectionMask] <= 511))")
            .And.NotContain("DROP ").And.NotContain("UPDATE [Licenses]").And.NotContainEquivalentOf("DEFAULT");
        var statement = OperatorSectionsUpgrade.BackfillStatement();
        statement.Should().StartWith("UPDATE o");
        OperatorSectionsUpgrade.Squash(OperatorSections.BackfillSql).Should().Be(OperatorSectionsUpgrade.Squash(statement));
        OperatorSectionsUpgrade.Squash(script).Should().Contain(OperatorSectionsUpgrade.Squash(statement));
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}

/// <summary>
/// Y02: bölüm maskesi eski yazıcıyla uyumlu genişletilir. Göç öncesi şemaya yalnız eski sütunlarla yazılan
/// çok lisanslı veri taşınır; sonra eski yazıcı, eski okuyucu, yeni yazıcı ve doldurmanın tekrarı aynı
/// veritabanında denenir. Plan "İnceleme odağı": yeniden yükseltme bilerek sıfırlanmış satırı eski role göre
/// açmamalı.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OperatorSectionsMigrationTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    private sealed record OperatorRow(Guid Id, Guid LicenseId, string Email, string Name, string PasswordHash,
        string Role, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? RevokedAt);

    private sealed record LicenseRow(Guid Id, Guid CustomerId, string LicenseKey, DateTimeOffset IssuedAt,
        DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? BankQuestionsSince);

    private sealed record SessionRow(Guid Id, Guid OperatorId, Guid LicenseId, Guid CustomerId, DateTimeOffset? RevokedAt);

    private sealed record TokenRow(string TokenHash, Guid SessionId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
        DateTimeOffset? ConsumedAt, DateTimeOffset? RevokedAt);

    private sealed record MaskRow(Guid Id, int? SectionMask);

    private sealed record ColumnRow(string Name, string Type, bool Nullable, int DefaultId);

    private sealed record Upgrade(OperatorScopeSeed? Seed, IReadOnlyList<string> Applied);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EskiSema_OncekiYazici_SifirTekrarAcilmaz(bool dolu)
    {
        var connection = await sql.CreateDatabaseAsync();
        var upgrade = await RunUpgradeAsync(connection, dolu);
        await using var raw = StockFixDatabase.Open(connection);
        var now = DateTimeOffset.UtcNow;

        // Eski yazıcı (geri dönüşteki X imajı) yeni şemaya eski sütunlarla hesap, iki lisans ve eleman ekler.
        Guid account, open, enabled, oldStaff, oldStock, oldOwner, oldInEnabled;
        await using (var conn = await OpenAsync(connection))
        {
            account = await OperatorScopeSeed.CustomerAsync(conn, now);
            open = await OperatorScopeSeed.LicenseAsync(conn, account, now.AddDays(-2), now.AddYears(1), bank: false);
            enabled = await OperatorScopeSeed.LicenseAsync(conn, account, now.AddDays(-1), now.AddYears(1), bank: false);
            oldStaff = await OperatorScopeSeed.OperatorAsync(conn, open, OperatorRoles.Staff, now, revoked: false);
            oldStock = await OperatorScopeSeed.OperatorAsync(conn, open, OperatorRoles.Stock, now, revoked: false);
            oldOwner = await OperatorScopeSeed.OperatorAsync(conn, open, OperatorRoles.Owner, now, revoked: false);
            oldInEnabled = await OperatorScopeSeed.OperatorAsync(conn, enabled, OperatorRoles.Staff, now, revoked: false);
        }

        // Eski okuyucu: eski sütun listesi yeni şemada bütün satırları okur; eski yazıcının satırı null kalır.
        var legacyRows = await ReadOperatorsAsync(raw);
        legacyRows.Select(r => r.Id).Should().Contain([oldStaff, oldStock, oldOwner, oldInEnabled]);
        (await MasksAsync(raw)).Where(m => m.SectionMask == null).Select(m => m.Id)
            .Should().BeEquivalentTo([oldStaff, oldStock, oldOwner, oldInEnabled]);

        // Yeni yazıcı (gerçek uygulama modeli): açılışta göç tekrarlanır ve hiçbir şey değiştirmez; sıfır dahil
        // değeri açıkça yazar, bir lisansın kutucuklarını açar ve dolu şemada personeli bilerek sıfırlar.
        var zeroInvite = Guid.NewGuid();
        var enabledAt = DateTimeOffset.UtcNow;
        await using var factory = new RelationalApiFactory(connection);
        using (var scope = factory.Services.CreateScope())
        {
            var db = SqlDb(scope);
            (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(upgrade.Applied);
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = zeroInvite, LicenseId = open, Email = $"{Guid.NewGuid():N}@example.test",
                Name = Guid.NewGuid().ToString("N"), PasswordHash = $"hash-{Guid.NewGuid():N}",
                Role = OperatorRoles.Staff, SectionMask = 0, CreatedAt = now
            });
            (await db.Licenses.SingleAsync(l => l.Id == enabled)).OperatorSectionsEnabledAt = enabledAt;
            if (upgrade.Seed is { } seed)
            {
                var staff = await db.OperatorUsers.SingleAsync(o => o.Id == seed.StaffOnL1);
                staff.SectionMask.Should().Be(511);
                staff.SectionMask = 0;
            }
            await db.SaveChangesAsync();
        }

        var beforeRepeat = (await MasksAsync(raw)).ToDictionary(m => m.Id, m => m.SectionMask);
        beforeRepeat[zeroInvite].Should().Be(0, "yeni yazıcı sıfırı null değil, sayı olarak yazar");
        if (upgrade.Seed is { } zeroed) beforeRepeat[zeroed.StaffOnL1].Should().Be(0);
        var operatorsBefore = await ReadOperatorsAsync(raw);
        var licensesBefore = await ReadLicensesAsync(raw);

        // Null satır erişim vermez: ön kontrol onu sayar ve geçişi durdurur.
        var nulls = await PreflightAsync(connection);
        nulls.Metrics["a-kaynagi"].Should().Be(1);
        nulls.Metrics["gecerli-null-maske"].Should().Be(3);
        nulls.Metrics["durdur"].Should().Be(1);
        nulls.Candidate.Select(k => k.OperatorId).Should().NotIntersectWith([oldStaff, oldStock, oldInEnabled]);

        // Doldurmanın tekrarı (yayın sırası 3): yalnız eski yazıcının null satırları, yalnız açılmamış lisansta.
        (await RunBackfillAsync(connection)).Should().Be(3);
        var after = (await MasksAsync(raw)).ToDictionary(m => m.Id, m => m.SectionMask);
        after[oldStaff].Should().Be(511);
        after[oldStock].Should().Be(12);
        after[oldOwner].Should().Be(0);
        after[oldInEnabled].Should().BeNull("açılmış lisansta seçim sahibindir; rolden doldurulmaz");
        after[zeroInvite].Should().Be(0);
        if (upgrade.Seed is { } kept) after[kept.StaffOnL1].Should().Be(0, "bilerek sıfırlanan satır yeniden açılmaz");
        after.Where(m => m.Key != oldStaff && m.Key != oldStock && m.Key != oldOwner)
            .Should().BeEquivalentTo(beforeRepeat.Where(m => m.Key != oldStaff && m.Key != oldStock && m.Key != oldOwner));
        (await ReadOperatorsAsync(raw)).Should().BeEquivalentTo(operatorsBefore);
        (await ReadLicensesAsync(raw)).Should().BeEquivalentTo(licensesBefore);
        (await EnabledAtAsync(raw)).Should().BeEquivalentTo(new Dictionary<Guid, DateTimeOffset?>(
            licensesBefore.Select(l => KeyValuePair.Create(l.Id, l.Id == enabled ? enabledAt : (DateTimeOffset?)null))));
        (await RunBackfillAsync(connection)).Should().Be(0, "ikinci tekrar hiçbir satırı değiştirmez");
        (await PreflightAsync(connection)).Metrics["gecerli-null-maske"].Should().Be(1);

        // SQL sınırı: −1 ve 512 reddedilir, 0 ve 511 kabul edilir.
        foreach (var bad in new[] { -1, 512 })
        {
            Func<Task> write = () => raw.Database.ExecuteSqlAsync(
                $"UPDATE [OperatorUsers] SET [SectionMask] = {bad} WHERE [Id] = {oldStaff}");
            var error = await write.Should().ThrowAsync<SqlException>();
            error.Which.Number.Should().Be(547);
            error.Which.Message.Should().Contain("CK_OperatorUsers_SectionMask");
        }
        foreach (var ok in new[] { 0, 511 })
            (await raw.Database.ExecuteSqlAsync(
                $"UPDATE [OperatorUsers] SET [SectionMask] = {ok} WHERE [Id] = {oldStaff}")).Should().Be(1);

        // Yeni okuyucu aynı değerleri görür.
        using (var scope = factory.Services.CreateScope())
        {
            var db = SqlDb(scope);
            var ids = new[] { oldStaff, oldStock, oldOwner, oldInEnabled, zeroInvite };
            (await db.OperatorUsers.AsNoTracking().Where(o => ids.Contains(o.Id))
                    .ToDictionaryAsync(o => o.Id, o => o.SectionMask))
                .Should().BeEquivalentTo(new Dictionary<Guid, int?>
                {
                    [oldStaff] = 511, [oldStock] = 12, [oldOwner] = 0, [oldInEnabled] = null, [zeroInvite] = 0,
                });
            (await db.Licenses.AsNoTracking().SingleAsync(l => l.Id == enabled)).OperatorSectionsEnabledAt
                .Should().Be(enabledAt);
            (await db.Licenses.AsNoTracking().SingleAsync(l => l.Id == open)).OperatorSectionsEnabledAt
                .Should().BeNull();
        }
    }

    /// <summary>
    /// Hedeften bir önceki göçe kadar kurar, sütunların yokluğunu doğrular, <paramref name="populated"/> ise Y00
    /// çok lisanslı verisini ve bir yenileme oturumunu yalnız eski sütunlarla yazar, sonra yalnız hedef göçü
    /// uygular. Eski kayıtlar, yenileme kayıtları ve Y00 lisans kümeleri aynı kalmalı; maske rolden dolmalı,
    /// açılış zamanı boş kalmalı.
    /// </summary>
    private async Task<Upgrade> RunUpgradeAsync(string connectionString, bool populated)
    {
        await using var db = StockFixDatabase.Open(connectionString);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = OperatorSectionsUpgrade.Migrations(db);
        await migrator.MigrateAsync(previous);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(previous);
        (await NewColumnsAsync(db)).Should().BeEmpty("önceki göçte sütunlar yok");

        OperatorScopeSeed? seed = null;
        PreflightRun? x = null;
        OperatorRow[] operators = [];
        LicenseRow[] licenses = [];
        SessionRow[] sessions = [];
        TokenRow[] tokens = [];
        if (populated)
        {
            await using (var conn = await OpenAsync(connectionString))
                seed = await OperatorScopeSeed.InsertAsync(conn);
            var session = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var hash = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()).PadRight(64, '0');
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO [OperatorRefreshSessions] ([Id], [OperatorId], [LicenseId], [CustomerId])
                VALUES ({session}, {seed.StaffOnL1}, {seed.L1}, {seed.Account});
                INSERT INTO [OperatorRefreshTokens] ([TokenHash], [SessionId], [CreatedAt], [ExpiresAt])
                VALUES ({hash}, {session}, {now}, {now.AddDays(1)});
                """);
            x = await PreflightAsync(connectionString);
            x.Metrics["a-kaynagi"].Should().Be(0);
            x.Metrics["durdur"].Should().Be(0);
            x.Reference.Should().BeEquivalentTo(seed.ExpectedReference);
            operators = await ReadOperatorsAsync(db);
            licenses = await ReadLicensesAsync(db);
            sessions = await ReadSessionsAsync(db);
            tokens = await ReadTokensAsync(db);
            operators.Should().HaveCount(9);
        }

        await migrator.MigrateAsync(target);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(target);
        // Sonraki göçler (Y18 PanelDevicePrincipal vb.) bu tablolara dokunmaz; uygulamanın açılıştaki şemasına getir.
        (await db.Database.GetPendingMigrationsAsync()).Should()
            .Equal(db.Database.GetMigrations().SkipWhile(m => m != target).Skip(1));
        await migrator.MigrateAsync();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await NewColumnsAsync(db)).Should().BeEquivalentTo(new[]
        {
            new ColumnRow("OperatorSectionsEnabledAt", "datetimeoffset", true, 0),
            new ColumnRow("SectionMask", "int", true, 0),
        });
        (await db.Database.SqlQuery<string>($"""
            SELECT definition AS [Value] FROM sys.check_constraints
            WHERE name = 'CK_OperatorUsers_SectionMask' AND parent_object_id = OBJECT_ID('OperatorUsers')
              AND is_disabled = 0 AND is_not_trusted = 0
            """).ToListAsync()).Should().ContainSingle();

        (await ReadOperatorsAsync(db)).Should().BeEquivalentTo(operators);
        (await ReadLicensesAsync(db)).Should().BeEquivalentTo(licenses);
        (await ReadSessionsAsync(db)).Should().BeEquivalentTo(sessions);
        (await ReadTokensAsync(db)).Should().BeEquivalentTo(tokens);
        var enabledAt = await EnabledAtAsync(db);
        enabledAt.Should().HaveCount(licenses.Length);
        enabledAt.Values.Where(v => v != null).Should().BeEmpty("maskeyi taşımak kutucukları açmaz");

        if (seed != null)
        {
            // Birebir rol eşleşmesi: 'staff' 511, 'stock' 12; 'owner', 'Staff', 'stock ' 0. İptal edilmiş ve
            // süresi bitmiş bağdaki satır da rolünü alır; erişimi S05 keser.
            var masks = (await MasksAsync(db)).ToDictionary(m => m.Id, m => m.SectionMask);
            masks.Should().HaveCount(operators.Length);
            foreach (var op in operators)
                masks[op.Id].Should().Be(op.Role switch { "staff" => 511, "stock" => 12, _ => 0 }, op.Role);
            masks.Values.Count(m => m == 0).Should().Be(3);

            var a = await PreflightAsync(connectionString);
            output.WriteLine(string.Join(", ", a.Metrics.Select(m => $"{m.Key}={m.Value}")));
            a.Metrics["a-kaynagi"].Should().Be(1);
            a.Reference.Should().BeEquivalentTo(x!.Reference, "X kümesi göçle değişmez");
            a.Candidate.Should().BeEquivalentTo(x.Reference, "511 ve 12 için eksilen ya da eklenen lisans yok");
            a.Metrics.Should().Contain(new Dictionary<string, int>
            {
                ["gecerli-null-maske"] = 0,
                ["maske-esleme-hatasi"] = 0,
                ["eksilen"] = 0,
                ["eklenen"] = 0,
                ["etkin-olmayan-erisim"] = 0,
                ["yabanci-erisim"] = 0,
                ["durdur"] = 0,
            });
        }

        return new Upgrade(seed, applied);
    }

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

    // Betik oturumda NOCOUNT bırakır; her koşu kendi bağlantısında.
    private static async Task<PreflightRun> PreflightAsync(string connectionString)
    {
        await using var conn = await OpenAsync(connectionString);
        return await OperatorScopePreflight.RunAsync(conn);
    }

    private static async Task<int> RunBackfillAsync(string connectionString)
    {
        await using var conn = await OpenAsync(connectionString);
        await using var cmd = new SqlCommand(OperatorSectionsUpgrade.BackfillStatement(), conn);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static Task<List<ColumnRow>> NewColumnsAsync(LicenseDbContext db) => db.Database.SqlQuery<ColumnRow>($"""
        SELECT c.name AS [Name], TYPE_NAME(c.user_type_id) AS [Type], c.is_nullable AS [Nullable],
               c.default_object_id AS [DefaultId]
        FROM sys.columns c
        WHERE (c.object_id = OBJECT_ID('OperatorUsers') AND c.name = 'SectionMask')
           OR (c.object_id = OBJECT_ID('Licenses') AND c.name = 'OperatorSectionsEnabledAt')
        """).ToListAsync();

    private static Task<OperatorRow[]> ReadOperatorsAsync(LicenseDbContext db) => db.Database.SqlQuery<OperatorRow>($"""
        SELECT Id, LicenseId, Email, Name, PasswordHash, Role, CreatedAt, LastLoginAt, RevokedAt FROM OperatorUsers
        """).ToArrayAsync();

    private static Task<LicenseRow[]> ReadLicensesAsync(LicenseDbContext db) => db.Database.SqlQuery<LicenseRow>($"""
        SELECT Id, CustomerId, LicenseKey, IssuedAt, ExpiresAt, RevokedAt, BankQuestionsSince FROM Licenses
        """).ToArrayAsync();

    private static Task<SessionRow[]> ReadSessionsAsync(LicenseDbContext db) => db.Database.SqlQuery<SessionRow>($"""
        SELECT Id, OperatorId, LicenseId, CustomerId, RevokedAt FROM OperatorRefreshSessions
        """).ToArrayAsync();

    private static Task<TokenRow[]> ReadTokensAsync(LicenseDbContext db) => db.Database.SqlQuery<TokenRow>($"""
        SELECT TokenHash, SessionId, CreatedAt, ExpiresAt, ConsumedAt, RevokedAt FROM OperatorRefreshTokens
        """).ToArrayAsync();

    private static Task<MaskRow[]> MasksAsync(LicenseDbContext db) => db.Database.SqlQuery<MaskRow>($"""
        SELECT Id, SectionMask FROM OperatorUsers
        """).ToArrayAsync();

    private static async Task<Dictionary<Guid, DateTimeOffset?>> EnabledAtAsync(LicenseDbContext db) =>
        (await db.Database.SqlQuery<EnabledRow>($"""
            SELECT Id, OperatorSectionsEnabledAt FROM Licenses
            """).ToListAsync()).ToDictionary(r => r.Id, r => r.OperatorSectionsEnabledAt);

    private sealed record EnabledRow(Guid Id, DateTimeOffset? OperatorSectionsEnabledAt);
}
