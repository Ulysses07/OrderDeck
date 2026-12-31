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
/// IntakeCompanyInvoice göçü gerçek SQL Server'da, DOLU bir tabloya karşı (<see cref="IntakeKvkkAcknowledgementMigrationTests"/>
/// deseni): hedeften bir önceki göçe kadar kur → eski şemaya bir gönderim yaz → yalnız hedefi uygula. Göç yalnız genişletir
/// (spec 2026-12-23 §7): şirket adına faturanın sekiz kolonu nullable ve varsayılansız eklenir, şifreli vergi no kolonu
/// <c>TcknProtector.ProtectedMaxLength</c> genişliğinde (şifreli metin kırpılmaz); eski gönderimler faturasız kalır.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class IntakeCompanyInvoiceMigrationTests
{
    /// <summary>Kolon → (SQL tipi, karakter uzunluğu; bit için null).</summary>
    private static readonly (string Column, string DataType, int? MaxLength)[] InvoiceColumns =
    {
        ("InvoiceTitle", "nvarchar", 200),
        ("InvoiceTaxNumberProtected", "nvarchar", 512),
        ("InvoiceTaxOffice", "nvarchar", 100),
        ("InvoiceEInvoiceDeclared", "bit", null),
        ("InvoiceAddressSameAsShipping", "bit", null),
        ("InvoiceCity", "nvarchar", 50),
        ("InvoiceDistrict", "nvarchar", 50),
        ("InvoiceAddress", "nvarchar", 500),
    };

    private readonly SqlServerContainerFixture _sql;

    public IntakeCompanyInvoiceMigrationTests(SqlServerContainerFixture sql) => _sql = sql;

    [Fact]
    public async Task Eski_kayitlar_bos_kalir_sekiz_kolon_nullable_eklenir()
    {
        var connectionString = await _sql.CreateDatabaseAsync();
        await using var db = new LicenseDbContext(
            new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);

        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_IntakeCompanyInvoice"));
        await migrator.MigrateAsync(all[all.IndexOf(target) - 1]);

        // Göç yalnız IntakeFormSubmissions'a kolon ekliyor: müşteri ve form ayarı bugünkü modelle eski şemaya
        // yazılabilir. Gönderim satırı ise ham SQL ile — bugünkü model yeni kolonları da yazmaya çalışırdı.
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"musteri-{Guid.NewGuid():N}@example.test",
            Name = "Fatura Göç Testi",
            PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var config = new IntakeFormConfig
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Slug = $"g-{Guid.NewGuid():N}"[..10],
            WhatsAppPhone = TestPhone.NewE164(),
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Customers.Add(customer);
        db.IntakeFormConfigs.Add(config);
        await db.SaveChangesAsync();

        var submissionId = Guid.NewGuid();
        await using (var conn = new SqlConnection(connectionString))
        {
            await conn.OpenAsync();

            // Testin kendini kanıtlaması: aşağıdaki "kolon var ve boş" iddiası ancak kolonun BURADA olmadığı
            // gösterilerek anlam kazanıyor.
            foreach (var (column, _, _) in InvoiceColumns)
                (await ColumnAsync(conn, column)).Should().BeNull($"göç henüz uygulanmadı ({column})");

            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                INSERT INTO IntakeFormSubmissions
                    (Id, IntakeFormConfigId, Username, FullName, Address,
                     WhatsAppConsent, SmsConsent, SubmittedAt)
                VALUES
                    (@id, @configId, @username, @fullName, @address, 1, 0, @now)
                """;
            insert.Parameters.AddWithValue("@id", submissionId);
            insert.Parameters.AddWithValue("@configId", config.Id);
            insert.Parameters.AddWithValue("@username", "gocfatura");
            insert.Parameters.AddWithValue("@fullName", "Göç Testi Müşteri");
            insert.Parameters.AddWithValue("@address", "Göç Testi Adres");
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
                SELECT {string.Join(", ", InvoiceColumns.Select(c => c.Column))}, WhatsAppConsent
                FROM IntakeFormSubmissions WHERE Id = @id
                """;
            select.Parameters.AddWithValue("@id", submissionId);
            await using var reader = await select.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue("göç satırı silmemeli");
            for (var i = 0; i < InvoiceColumns.Length; i++)
                reader.IsDBNull(i).Should().BeTrue($"eski kayda fatura bilgisi uydurulmaz ({InvoiceColumns[i].Column})");
            reader.GetBoolean(InvoiceColumns.Length).Should().BeTrue("mevcut izin kolonu dokunulmadan kalmalı");
        }
    }

    private static async Task<(string Nullable, string DataType, int? MaxLength, string? Default)?> ColumnAsync(
        SqlConnection conn, string column)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT IS_NULLABLE, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, COLUMN_DEFAULT
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_NAME = 'IntakeFormSubmissions' AND COLUMN_NAME = @column
            """;
        cmd.Parameters.AddWithValue("@column", column);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return (reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }
}
