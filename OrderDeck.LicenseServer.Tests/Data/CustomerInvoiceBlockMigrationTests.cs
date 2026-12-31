using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// CustomerInvoiceBlock göçü gerçek SQL Server'da, DOLU bir tabloya karşı (<see cref="IntakeCompanyInvoiceMigrationTests"/>
/// deseni): hedeften bir önceki göçe kadar kur → eski şemaya bir müşteri satırı yaz → yalnız hedefi uygula. Göç yalnız
/// genişletir (spec 2026-12-23 §9): fatura bloğunun sekiz parçası ve damgası nullable ve varsayılansız eklenir, şifreli vergi
/// no kolonu <c>TcknProtector.ProtectedMaxLength</c> genişliğinde (şifreli metin kırpılmaz), il ve ilçe
/// <c>CustomerFieldMerge.CityMax</c>; mevcut satırlar bloksuz ve damgasız kalır.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CustomerInvoiceBlockMigrationTests
{
    /// <summary>Kolon → (SQL tipi, karakter uzunluğu; bit ve datetimeoffset için null).</summary>
    private static readonly (string Column, string DataType, int? MaxLength)[] InvoiceColumns =
    {
        ("InvoiceTitle", "nvarchar", 200),
        ("InvoiceTaxNumberProtected", "nvarchar", 512),
        ("InvoiceTaxOffice", "nvarchar", 100),
        ("InvoiceEInvoiceDeclared", "bit", null),
        ("InvoiceAddressSameAsShipping", "bit", null),
        ("InvoiceCity", "nvarchar", 64),
        ("InvoiceDistrict", "nvarchar", 64),
        ("InvoiceAddress", "nvarchar", 500),
        ("InvoiceChangedAt", "datetimeoffset", null),
    };

    private readonly SqlServerContainerFixture _sql;

    public CustomerInvoiceBlockMigrationTests(SqlServerContainerFixture sql) => _sql = sql;

    [Fact]
    public async Task Dokuz_kolon_nullable_eklenir_mevcut_satirlar_bos_kalir()
    {
        var connectionString = await _sql.CreateDatabaseAsync();
        await using var db = new LicenseDbContext(
            new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);

        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_CustomerInvoiceBlock"));
        await migrator.MigrateAsync(all[all.IndexOf(target) - 1]);

        // Göç yalnız WpfCustomerProjections'a kolon ekliyor: müşteri ve lisans bugünkü modelle eski şemaya yazılabilir.
        // Projeksiyon satırı ise ham SQL ile — bugünkü model yeni kolonları da yazmaya çalışırdı.
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"musteri-{Guid.NewGuid():N}@example.test",
            Name = "Fatura Bloğu Göç Testi",
            PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var license = new License
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            LicenseKey = $"LDK-GOC-{Guid.NewGuid():N}",
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        await db.SaveChangesAsync();

        var projectionId = Guid.NewGuid();
        await using (var conn = new SqlConnection(connectionString))
        {
            await conn.OpenAsync();

            // Testin kendini kanıtlaması: aşağıdaki "kolon var ve boş" iddiası ancak kolonun BURADA olmadığı
            // gösterilerek anlam kazanıyor.
            foreach (var (column, _, _) in InvoiceColumns)
                (await ColumnAsync(conn, column)).Should().BeNull($"göç henüz uygulanmadı ({column})");

            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                INSERT INTO WpfCustomerProjections
                    (Id, LicenseId, Platform, Username, IdentityKey, FullName, RecipientPaysActive,
                     WhatsAppConsent, SmsConsent, IsBlacklisted, CreatedByShopper, UpdatedAt)
                VALUES
                    (@id, @licenseId, @platform, @username, @username, @fullName, 0, 1, 0, 0, 0, @now)
                """;
            insert.Parameters.AddWithValue("@id", projectionId);
            insert.Parameters.AddWithValue("@licenseId", license.Id);
            insert.Parameters.AddWithValue("@platform", "instagram");
            insert.Parameters.AddWithValue("@username", "goc_fatura");
            insert.Parameters.AddWithValue("@fullName", "Göç Testi Müşteri");
            insert.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow);
            await insert.ExecuteNonQueryAsync();
        }

        await migrator.MigrateAsync(target);

        await using (var conn = new SqlConnection(connectionString))
        {
            await conn.OpenAsync();

            foreach (var (column, dataType, maxLength) in InvoiceColumns)
            {
                var info = await ColumnAsync(conn, column);
                info.Should().NotBeNull($"{column} eklenmeli");
                info!.Value.Nullable.Should().Be("YES", $"{column} genişletme: nullable");
                info.Value.DataType.Should().Be(dataType, column);
                info.Value.MaxLength.Should().Be(maxLength, column);
                info.Value.Default.Should().BeNull($"{column} varsayılan değersiz eklenir");
            }

            await using var select = conn.CreateCommand();
            select.CommandText = $"""
                SELECT {string.Join(", ", InvoiceColumns.Select(c => c.Column))}, FullName, WhatsAppConsent
                FROM WpfCustomerProjections WHERE Id = @id
                """;
            select.Parameters.AddWithValue("@id", projectionId);
            await using var reader = await select.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue("göç satırı silmemeli");
            for (var i = 0; i < InvoiceColumns.Length; i++)
                reader.IsDBNull(i).Should().BeTrue($"mevcut satıra blok ve damga uydurulmaz ({InvoiceColumns[i].Column})");
            reader.GetString(InvoiceColumns.Length).Should().Be("Göç Testi Müşteri", "mevcut kolonlar dokunulmadan kalmalı");
            reader.GetBoolean(InvoiceColumns.Length + 1).Should().BeTrue();
        }
    }

    private static async Task<(string Nullable, string DataType, int? MaxLength, string? Default)?> ColumnAsync(
        SqlConnection conn, string column)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT IS_NULLABLE, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, COLUMN_DEFAULT
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_NAME = 'WpfCustomerProjections' AND COLUMN_NAME = @column
            """;
        cmd.Parameters.AddWithValue("@column", column);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return (reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }
}
