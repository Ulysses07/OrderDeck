using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>Ürün barkodu göçünün (<c>AddProductTargetBarcodes</c>) ve bir öncekinin adı.</summary>
internal static class ProductTargetBarcodesUpgrade
{
    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_AddProductTargetBarcodes", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }
}

public sealed class ProductTargetBarcodesMigrationTestsModel
{
    [Fact]
    public void Goc_YalnizTabloVeIndeksEkler_GeriAlmaTabloyuSiler()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer().Options);
        var (previous, target) = ProductTargetBarcodesUpgrade.Migrations(db);
        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(previous, target);
        up.Should().Contain("CREATE TABLE [ProductTargetBarcodes]").And.Contain("COLLATE Latin1_General_100_BIN2")
            .And.Contain($"CREATE UNIQUE INDEX [{ProductTargetBarcode.BarcodeIndex}]")
            .And.Contain($"CREATE UNIQUE INDEX [{ProductTargetBarcode.TargetIndex}]")
            .And.Contain("REFERENCES [Products] ([Id]) ON DELETE CASCADE");
        up.Should().NotContain("DROP ").And.NotContain("UPDATE ").And.NotContain("DELETE FROM").And.NotContain("ALTER ")
            .And.NotContain("REFERENCES [Licenses]");
        migrator.GenerateScript(target, previous).Should().Contain("DROP TABLE [ProductTargetBarcodes]");
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ProductTargetBarcodesMigrationTests(SqlServerContainerFixture sql)
{
    [Fact]
    public async Task OncekiSemadanYukseltme_EskiSatirKalir_AdOrdinal_TekillikVeKaskad()
    {
        var (licenseId, productId) = (Guid.NewGuid(), Guid.NewGuid());
        await using var db = StockFixDatabase.Open(await sql.CreateDatabaseAsync());
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = ProductTargetBarcodesUpgrade.Migrations(db);
        await migrator.MigrateAsync(previous);
        // Önceki şemaya önceki şemanın sütunlarıyla ham SQL (güncel model sonraki göçlerin sütunlarını ister): hesap
        // OperatorScopeSeed.CustomerAsync, lisans LegacyLicenseRows.InsertLicenseAsync (anahtar $"lisans-{Guid.NewGuid():N}"),
        // tek ExecuteSqlAsync'te "Örnek Etek" (Axis1Name "Renk", Axis1Role (int)AxisRole.Seller) ve Kırmızı varyantı: LegacyWrite'ın
        // iki sütun listesi artı Axis1Role; varyant barkodu $"v-{Guid.NewGuid():N}", normlar SearchNormalizer.Normalize ile.
        var now = DateTimeOffset.UtcNow.AddHours(-1);
        Guid account;
        await using (var conn = new SqlConnection(db.Database.GetConnectionString()))
        {
            await conn.OpenAsync();
            account = await OperatorScopeSeed.CustomerAsync(conn, now);
        }
        await LegacyLicenseRows.InsertLicenseAsync(db, licenseId, account, $"lisans-{Guid.NewGuid():N}",
            now.AddDays(-30), now.AddYears(1));
        var (productName, colorValue) = ("Örnek Etek", "Kırmızı");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO [Products] ([Id], [LicenseId], [Code], [Name], [NameSearch], [DefaultPrice], [IsArchived],
                                    [Axis1Name], [Axis1Role], [CreatedAt], [UpdatedAt])
            VALUES ({productId}, {licenseId}, {"SK00001"}, {productName}, {SearchNormalizer.Normalize(productName)}, {100m},
                    {false}, {"Renk"}, {(int)AxisRole.Seller}, {now}, {now});
            INSERT INTO [ProductVariants] ([Id], [ProductId], [LicenseId], [Barcode], [Axis1Value], [Axis1ValueNorm],
                                           [Axis2ValueNorm], [IsActive], [CreatedAt], [UpdatedAt])
            VALUES ({Guid.NewGuid()}, {productId}, {licenseId}, {$"v-{Guid.NewGuid():N}"}, {colorValue},
                    {SearchNormalizer.Normalize(colorValue)}, {SearchNormalizer.Normalize(null)}, {true}, {now}, {now});
            """);
        await migrator.MigrateAsync(target);
        (await db.Products.AsNoTracking().CountAsync(p => p.Id == productId)).Should().Be(1);
        (await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(name, ' ', collation_name) AS [Value] FROM sys.columns
            WHERE object_id = OBJECT_ID('ProductTargetBarcodes') AND name IN ('SellerAxisName', 'SellerAxisValueNorm')
            """).ToListAsync()).Should().BeEquivalentTo("SellerAxisName Latin1_General_100_BIN2", "SellerAxisValueNorm Latin1_General_100_BIN2");
        await migrator.MigrateAsync();                                           // EF yazımları en son şemada (aynı gerekçe)
        ProductTargetBarcode Row(string name, string? value, int n) => new() { LicenseId = licenseId, ProductId = productId,
            SellerAxisName = name, SellerAxisValue = value, Barcode = BarcodeAllocator.Format(n), CreatedAt = DateTimeOffset.UtcNow };
        db.ProductTargetBarcodes.AddRange(Row("Renk", "Kırmızı", 1), Row("renk", "Kırmızı", 2));
        await db.SaveChangesAsync();                                             // BIN2: harf farkı ayrı anahtar
        async Task<string> ViolationAsync(ProductTargetBarcode row)
        {
            db.ChangeTracker.Clear(); db.ProductTargetBarcodes.Add(row);
            var thrown = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            var inner = thrown.Which.InnerException.Should().BeOfType<SqlException>().Subject;
            return inner.Number is 2601 or 2627 ? inner.Message : throw new InvalidOperationException(inner.Message);
        }
        (await ViolationAsync(Row("Model", "Mavi", 1))).Should().Contain($"'{ProductTargetBarcode.BarcodeIndex}'");
        (await ViolationAsync(Row("Renk", "KIRMIZI", 3))).Should().Contain($"'{ProductTargetBarcode.TargetIndex}'");
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlAsync($"DELETE FROM Products WHERE Id = {productId}");
        (await db.ProductTargetBarcodes.CountAsync(t => t.ProductId == productId)).Should().Be(0);
    }
}
